using System.Buffers.Binary;
using Google.Protobuf;
using WebGame.Server.Protocol;

namespace WebGame.Server;

/// <summary>固定客户端PreheatCC和EighteenIslandTaskCC原生协议，不增加本地自造消息布局。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>显式登记四龙柱和十八大陆专属子任务协议。</summary>
    private void RegisterMainlandHandlers()
    {
        RegisterMainlandSupportHandlers();
        RegisterMainlandTrialHandlers();
        RegisterMainlandEngravingHandlers();
        RegisterCreationEquipmentHandlers();
        RegisterProtobuf(80, 183, c2sLandPreheatInfo.Parser, HandlePillarAsync);
        RegisterEmpty(80, 184, SendPillarRecordsAsync);
        RegisterBinary(66, 2, UpgradeMainlandAsync);
        RegisterBinary(66, 4, MergeMainlandAsync);
        RegisterBinary(66, 5, InvestMainlandAsync);
        RegisterEmpty(66, 8, ImproveMainlandBodyAsync);
        RegisterBinary(66, 9, ChooseMainlandAsync);
        RegisterBinary(66, 10, ClaimMainlandChoiceAsync);
        RegisterEmpty(66, 11, OpenMainlandTogetherAsync);
    }

    /// <summary>在账号门之后持公共门，预留后保存扣材；明确失败撤销，不明结果保留恢复凭据。</summary>
    /// <param name="session">准确账号会话。</param><param name="request">客户端可选柱子及数量。</param>
    /// <returns>完成公共提交并回传状态。</returns>
    private async Task HandlePillarAsync(ClientSession session, c2sLandPreheatInfo request)
    {
        MainlandPublicState store = MainlandHelper.PublicState(config);
        await store.Gate.WaitAsync();
        try
        {
            // 当前角色重新加载后先完成其遗留提交；冻结角色不得拿旧缓存撤销不确定扣费。
            RoleInfo role = roles.Get(session);
            if (roles.IsFrozen(session))
                throw new GameplayException("角色提交待确认，请先完成存档确认。");
            store.Resolve(role);
            if (request.Id > 0)
            {
                if (request.Count < 0)
                    throw new GameplayException("龙柱贡献数量不能为负数。");
                if (!config.TryEntry("LandPreheatRewardConfig", request.Id,
                    out System.Text.Json.JsonElement row))
                    throw new GameplayException("龙柱编号无效。");
                if (!role.Game.OpenSystems.Contains(1063))
                    throw new GameplayException("神龙大陆预热尚未开放。");
                foreach (System.Text.Json.JsonElement requirement in config.Table("LandPreheatBaseConfig")
                    .GetProperty("taskIds").EnumerateArray())
                    if (!TaskConfigCache.For(config).Achievements.TryGetValue(requirement[1].GetInt32(),
                            out TaskDefinition? task) ||
                        !role.Game.Claims.Contains(TaskHelper.ClaimKey(task)) &&
                        (!role.Game.Tasks.TryGetValue(task.Key, out TaskInfo? progress) || progress.State < 1))
                        throw new GameplayException("请先完成神龙纪元指引。");
                if (request.Count > 0)
                {
                    for (int id = 1; id < request.Id; id++)
                        if (!MainlandHelper.IsPillarFinished(config, id))
                            throw new GameplayException("请先唤醒前一根龙柱。");
                    MainlandPublicState.PendingOperation operation = store.Prepare(role, request.Id,
                        request.Count, row.GetProperty("allCount").GetInt32());
                    // 待确认日志已经存库，角色扣费和操作键现在作为同一保存事实提交。
                    RoleInfo saved;
                    try
                    {
                        saved = await CommitGameplayAsync(session, candidate =>
                        {
                            RewardInfo[] costs = RewardHelper.Read(row.GetProperty("costItemId"))
                                .Select(value => new RewardInfo(value.Type, value.Id,
                                    checked(value.Count * operation.Count))).ToArray();
                            RewardHelper.Consume(candidate, config, costs);
                        }, operation.Key);
                    }
                    catch
                    {
                        // 经济事实明确未提交才撤销；冻结角色必须等待数据库确认，不能使用旧缓存。
                        if (!roles.IsFrozen(session)) store.Resolve(role);
                        throw;
                    }
                    try { store.Resolve(saved); }
                    catch (Exception ex)
                    {
                        // 扣材已保存而公共确认失败，保留角色凭据交给统一存档确认及开服恢复。
                        roles.Freeze(saved);
                        session.Cancel();
                        throw new SaveUncertainException(saved, ex);
                    }
                }
                else
                {
                    if (!MainlandHelper.IsPillarFinished(config, request.Id))
                        throw new GameplayException("该龙柱尚未唤醒。");
                    await CommitGameplayAsync(session, candidate =>
                        RewardHelper.Apply(candidate, config, RewardHelper.Read(row.GetProperty("rewards"))),
                        $"mainland:pillar-reward:{request.Id}");
                }
            }
        }
        finally { store.Gate.Release(); }
        await SendPillarStateAsync(session, roles.Get(session));
    }

    /// <summary>按已确认角色行恢复公共贡献，不在公共门内获取其它账号门。</summary>
    /// <param name="saved">统一保存流程严格重载的权威角色。</param>
    private void ResolveMainlandRole(RoleInfo saved)
    {
        MainlandPublicState store = MainlandHelper.PublicState(config);
        store.Gate.Wait();
        try { store.Resolve(saved); }
        finally { store.Gate.Release(); }
    }

    /// <summary>编码四根公共柱子与个人领奖位，必填名字和进入人数保持真实协议字段。</summary>
    /// <param name="session">会话。</param><param name="role">已保存角色。</param><returns>80/183。</returns>
    private Task SendPillarStateAsync(ClientSession session, RoleInfo role)
    {
        MainlandPublicState store = MainlandHelper.PublicState(config);
        s2cLandPreheatInfo response = new()
            { Open = 1, Name = "", EnterCount = store.EntranceCount() };
        for (int id = 1; id <= 4; id++)
        {
            response.IdInfo.Add(store.Progress(id));
            response.IdReward.Add(role.Game.Claims.Contains($"mainland:pillar-reward:{id}") ? 1 : 0);
        }
        return SendAsync(session, 80, 183, response.ToByteArray());
    }

    /// <summary>切图提交后登记真实进入人数，保存公共数据后向在线客户端更新个人领取投影。</summary>
    /// <param name="session">持账号门的准确会话。</param><param name="role">已保存角色。</param>
    /// <returns>当前角色公共状态通知；其他角色查询时读取同一权威计数。</returns>
    private async Task RecordMainlandEntranceAsync(ClientSession session, RoleInfo role)
    {
        MainlandPublicState store = MainlandHelper.PublicState(config);
        await store.Gate.WaitAsync();
        bool changed;
        try { changed = store.RecordEntrance(role); }
        finally { store.Gate.Release(); }
        if (changed) await SendPillarStateAsync(session, role);
    }

    /// <summary>按固定key/value/param布局下发贡献日志，不泄露角色账号标识。</summary>
    /// <param name="session">会话。</param><returns>80/184。</returns>
    private Task SendPillarRecordsAsync(ClientSession session)
    {
        s2cLandPreheatRecord response = new();
        foreach (MainlandPublicState.ContributionRecord record in MainlandHelper.PublicState(config).Records())
            response.Record.Add(new mainlandContributionRecord
                { Key = record.Id, Value = record.Name, Param = record.Count });
        return SendAsync(session, 80, 184, response.ToByteArray());
    }

    /// <summary>读取一个int的实际子系统编号并提交升级。</summary>
    /// <param name="session">会话。</param><param name="body">type。</param><returns>原生四int升级回执。</returns>
    private async Task UpgradeMainlandAsync(ClientSession session, byte[] body)
    {
        int type = ReadMainlandInt(body);
        bool upgraded = false;
        RoleInfo role = await CommitGameplayAsync(session,
            candidate => upgraded = MainlandHelper.Upgrade(candidate, config, type));
        await SendAsync(session, 66, 2, Integers(type,
            role.Game.Counters.GetValueOrDefault($"mainland:level:{type}"), upgraded ? 1 : 0,
            role.Game.Counters.GetValueOrDefault($"mainland:attempt:{type}")));
    }

    /// <summary>解析真实配方与旧装备选项，成功后发布独立配方差异。</summary>
    /// <param name="session">会话。</param><param name="body">index及selected。</param><returns>角色保存。</returns>
    private Task MergeMainlandAsync(ClientSession session, byte[] body)
    {
        (int index, int selected) = ReadMainlandPair(body);
        return CommitGameplayAsync(session, role => MainlandHelper.Merge(role, config, index, selected));
    }

    /// <summary>解析实际觉醒配方和三项投资位置。</summary>
    /// <param name="session">会话。</param><param name="body">index及part。</param><returns>角色保存。</returns>
    private Task InvestMainlandAsync(ClientSession session, byte[] body)
    {
        (int index, int part) = ReadMainlandPair(body);
        return CommitGameplayAsync(session, role => MainlandHelper.Invest(role, config, index, part));
    }

    /// <summary>执行一次镇狱神躯提升并返回实际百分数。</summary>
    /// <param name="session">会话。</param><returns>66/8。</returns>
    private async Task ImproveMainlandBodyAsync(ClientSession session)
    {
        RoleInfo role = await CommitGameplayAsync(session, candidate => MainlandHelper.ImproveBody(candidate, config));
        await SendAsync(session, 66, 8, Integers(role.Game.Counters.GetValueOrDefault("mainland:body-progress")));
    }

    /// <summary>选择创世或灭界并返回已保存选择。</summary>
    /// <param name="session">会话。</param><param name="body">choice。</param><returns>66/9。</returns>
    private async Task ChooseMainlandAsync(ClientSession session, byte[] body)
    {
        int choice = ReadMainlandInt(body);
        RoleInfo role = await CommitGameplayAsync(session, candidate => MainlandHelper.Choose(candidate, config, choice));
        await SendAsync(session, 66, 9, Integers(role.Game.Counters.GetValueOrDefault("mainland:choice")));
    }

    /// <summary>按已保存选择领取相应传承奖励。</summary>
    /// <param name="session">会话。</param><param name="body">choice。</param><returns>角色保存。</returns>
    private Task ClaimMainlandChoiceAsync(ClientSession session, byte[] body)
    {
        int choice = ReadMainlandInt(body);
        return CommitGameplayAsync(session, role => MainlandHelper.ClaimChoice(role, config, choice));
    }

    /// <summary>处理原生空体66/11，客户端由useType97道具发起，同修事实和扣材一起提交。</summary>
    /// <param name="session">账号门内会话。</param><returns>角色提交与66/7同步。</returns>
    private Task OpenMainlandTogetherAsync(ClientSession session) =>
        CommitGameplayAsync(session, role => MainlandHelper.OpenTogether(role, config));

    /// <summary>登录提供真实五种子系统、两种配方、特殊进度与柱子状态。</summary>
    /// <param name="session">会话。</param><param name="role">权威角色。</param><returns>原生初始化序列。</returns>
    private async Task SendMainlandStateAsync(ClientSession session, RoleInfo role)
    {
        using GameByteWriter levels = new();
        levels.Int(5);
        for (int type = 1; type <= 5; type++)
        {
            levels.Int(type);
            levels.Int(role.Game.Counters.GetValueOrDefault($"mainland:level:{type}"));
            levels.Int(role.Game.Counters.GetValueOrDefault($"mainland:attempt:{type}"));
        }
        await SendAsync(session, 66, 1, levels.ToArray());
        using GameByteWriter merges = new();
        merges.Int(2);
        for (int index = 1; index <= 2; index++)
            WriteMainlandMerge(merges, role, index);
        await SendAsync(session, 66, 3, merges.ToArray());
        await SendAsync(session, 66, 7, Integers(
            role.Game.Counters.GetValueOrDefault("mainland:body-progress"),
            role.Game.Counters.GetValueOrDefault("mainland:choice"),
            role.Game.Claims.Contains("mainland:choice-reward:1") ? 1 : 0,
            role.Game.Claims.Contains("mainland:choice-reward:2") ? 1 : 0));
        await SendPillarStateAsync(session, role);
        await SendFiveSupremeAsync(session, role);
        await SendDoomAsync(session, role);
        await SendMainlandEngravingAsync(session, role);
        await SendCreationEquipmentAsync(session, role);
    }

    /// <summary>统一提交后同步变化的配方、特殊进度与吞噬法宝，晋级专属回执由请求处理器发送。</summary>
    /// <param name="session">会话。</param><param name="before">旧事实。</param>
    /// <param name="after">已提交事实。</param><returns>所需同步。</returns>
    private async Task SendMainlandChangesAsync(ClientSession session, RoleInfo before, RoleInfo after)
    {
        for (int index = 1; index <= 2; index++)
        {
            using GameByteWriter previous = new();
            using GameByteWriter current = new();
            WriteMainlandMerge(previous, before, index);
            WriteMainlandMerge(current, after, index);
            if (!previous.ToArray().SequenceEqual(current.ToArray()))
                await SendAsync(session, 66, 6, current.ToArray());
        }
        if (before.Game.Counters.GetValueOrDefault("mainland:choice") !=
                after.Game.Counters.GetValueOrDefault("mainland:choice") ||
            !before.Game.Claims.SetEquals(after.Game.Claims))
            await SendAsync(session, 66, 7, Integers(
                after.Game.Counters.GetValueOrDefault("mainland:body-progress"),
                after.Game.Counters.GetValueOrDefault("mainland:choice"),
                after.Game.Claims.Contains("mainland:choice-reward:1") ? 1 : 0,
                after.Game.Claims.Contains("mainland:choice-reward:2") ? 1 : 0));
        // 道具、怪物死亡及直接激活均走同一已保存事实，避免仅点击升阶时才刷新界面。
        if (new[] { "doom-sphere:id", "doom-sphere:level", "doom-sphere:exp" }.Any(key =>
                before.Game.Counters.GetValueOrDefault(key) != after.Game.Counters.GetValueOrDefault(key)))
            await SendDoomAsync(session, after);
        // 吞噬和260升阶都提交同一部位打造值，统一差分保证重登和普通操作一致。
        if (config.Table("DualWorldEquipPosConfig").EnumerateObject().Any(slot =>
                CreationEquipmentHelper.Experience(before, int.Parse(slot.Name,
                    System.Globalization.CultureInfo.InvariantCulture)) !=
                CreationEquipmentHelper.Experience(after, int.Parse(slot.Name,
                    System.Globalization.CultureInfo.InvariantCulture))))
            await SendCreationEquipmentAsync(session, after);
    }

    /// <summary>按EighteenIslandTaskCompoundData.parse顺序编码准确配方与投资位置。</summary>
    /// <param name="writer">正文写入器。</param><param name="role">角色事实。</param><param name="index">配方。</param>
    private static void WriteMainlandMerge(GameByteWriter writer, RoleInfo role, int index)
    {
        writer.Int(index);
        writer.Int(role.Game.Counters.GetValueOrDefault($"mainland:merge:{index}"));
        writer.Int(3);
        for (int part = 1; part <= 3; part++)
        {
            writer.Int(part);
            writer.Int(role.Game.Claims.Contains($"mainland:invest:{index}:{part}") ? 1 : 0);
        }
    }

    /// <summary>严格读取单int请求。</summary><param name="body">正文。</param><returns>准确整数。</returns>
    private static int ReadMainlandInt(byte[] body) => body.Length == 4
        ? BinaryPrimitives.ReadInt32LittleEndian(body) : throw new InvalidDataException("大陆请求长度无效。");

    /// <summary>严格读取双int请求。</summary><param name="body">正文。</param><returns>准确整数对。</returns>
    private static (int First, int Second) ReadMainlandPair(byte[] body) => body.Length == 8
        ? (BinaryPrimitives.ReadInt32LittleEndian(body), BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4)))
        : throw new InvalidDataException("大陆请求长度无效。");
}
