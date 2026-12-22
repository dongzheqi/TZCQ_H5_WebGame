using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Google.Protobuf;
using WebGame.Server.StrongerWorldProtocol;

namespace WebGame.Server;

/// <summary>推荐打宝原生入口及状态同步；协议与资格分别按固定编解码和当前UI核对。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>仅保护三个隐藏入口的短期占用，不在锁中保存、等待或发送网络。</summary>
    private readonly object strongerTreasureEntranceGate = new();
    /// <summary>隐藏入口按本次小时关闭；玩家场景实体另按角色归属隔离。</summary>
    private readonly Dictionary<int, (long ActorId, long Until)> strongerTreasureEntrances = [];
    /// <summary>记录已同步业务日，避免每100ms发送相同日次数。</summary>
    private readonly ConcurrentDictionary<ClientSession, int> strongerTreasureDays = [];

    /// <summary>显式绑定FairylandCC的门票和已有资格入口，正文均为准确fbId单int。</summary>
    private void RegisterStrongerTreasureMapHandlers()
    {
        RegisterBinary(50, 1, EnterPaidStrongerTreasureAsync);
        RegisterBinary(50, 27, EnterFreeStrongerTreasureAsync);
        RegisterBinary(1, 67, EnterStrongerTreasureDoorAsync);
        RegisterStrongerWorldMapHandlers();
    }

    /// <summary>解析门票入场，不从消息号推断层号或消耗数量。</summary>
    /// <param name="session">持账号门的当前会话。</param><param name="body">准确4字节fbId。</param>
    /// <returns>扣费、位置和资格同次保存的入场任务。</returns>
    private Task EnterPaidStrongerTreasureAsync(ClientSession session, byte[] body) =>
        EnterStrongerTreasureAsync(session, ReadStrongerTreasureId(body), 1, 0);

    /// <summary>解析计时资格返回，不能用该消息获取新的免费或付费持续时间。</summary>
    /// <param name="session">持账号门的当前会话。</param><param name="body">准确4字节fbId。</param>
    /// <returns>资格复验和入场任务。</returns>
    private Task EnterFreeStrongerTreasureAsync(ClientSession session, byte[] body) =>
        EnterStrongerTreasureAsync(session, ReadStrongerTreasureId(body), 2, 0);

    /// <summary>严格读取原生单int，不接受截断或尾随任意参数。</summary>
    /// <param name="body">请求正文。</param><returns>固定配置中的副本编号。</returns>
    private static int ReadStrongerTreasureId(byte[] body)
    {
        if (body.Length != 4) throw new InvalidDataException("打宝入场请求必须包含单个fbId。");
        return BinaryPrimitives.ReadInt32LittleEndian(body);
    }

    /// <summary>核对1/68末字段的Fairyland源NPC，保留其他附加字段为零的严格限制。</summary>
    /// <param name="instanceId">副本号。</param><param name="sceneId">场景号。</param>
    /// <param name="body">准确40字节原生请求。</param><returns>是否为允许的专属参数布局。</returns>
    private bool ValidateStrongerTreasureEntryArguments(int instanceId, int sceneId, byte[] body)
    {
        if (StrongerWorldMapHelper.IsMap(instanceId, sceneId))
            return ValidateStrongerWorldEntryArguments(instanceId, sceneId, body);
        if (body.Length != 40 || !StrongerTreasureMapHelper.IsRecommendedFairylandMap(config,
                instanceId, sceneId) || body.AsSpan(16, 20).IndexOfAnyExcept((byte)0) >= 0)
            return false;
        int sourceNpc = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(36));
        if (sourceNpc == 0) return true;
        if (!config.TryEntry("NpcBaseConfig", sourceNpc,
                out JsonElement npc) || !npc.TryGetProperty("controlTarget", out JsonElement target) ||
            target.ValueKind != JsonValueKind.Array || target.GetArrayLength() < 3 ||
            target[0].ValueKind != JsonValueKind.String || target[2].ValueKind != JsonValueKind.Number)
            return false;
        // FairylandGuideNpcWin只负责城内走到入口，不能充当子地图授权参数。
        return target[0].GetString() is "FairylandNpcWin" or "FairylandNpcYmgyWin" or
            "FairylandPersonalNpcWin" && target[2].GetInt32() == sceneId;
    }

    /// <summary>接管1/68中的正常开放和子地图进入，必须先于普通公开地图校验。</summary>
    /// <param name="session">持账号门的会话。</param><param name="target">准确目标。</param>
    /// <param name="conditionIndex">原生条件组号。</param><returns>是否已接管目标。</returns>
    private async Task<bool> TryEnterStrongerTreasureMapAsync(ClientSession session, SceneInfo target,
        int conditionIndex)
    {
        if (await TryEnterStrongerWorldMapAsync(session, target, conditionIndex)) return true;
        if (!StrongerTreasureMapHelper.IsRecommendedFairylandMap(config, target.InstanceId, target.SceneId))
            return false;
        await EnterStrongerTreasureAsync(session, target.SceneId, 0, conditionIndex);
        return true;
    }

    /// <summary>先核对候选，再预留单人入口；实际消费和资格仍在位置保存候选内重新计算。</summary>
    /// <param name="session">持账号门的准确会话。</param><param name="sceneId">真实地图。</param>
    /// <param name="mode">0正常、1门票、2已有资格。</param><param name="conditionIndex">原生条件组。</param>
    /// <param name="landing">真实传送门的精确目标；其他入口使用真实出生点。</param>
    /// <returns>入场、实体与状态同步任务。</returns>
    private async Task EnterStrongerTreasureAsync(ClientSession session, int sceneId, int mode,
        int conditionIndex, (int X, int Y)? landing = null)
    {
        if (!StrongerTreasureMapHelper.IsRecommendedFairylandMap(config, sceneId, sceneId))
            throw new GameplayException("该Fairyland地图不属于当前已接通范围。");
        if (MainlandTrialIsActive(session))
            throw new GameplayException("渡劫期间不能进入打宝地图。");
        RoleInfo before = roles.Get(session);
        RoleInfo preview = before.Clone();
        long until = StrongerTreasureMapHelper.Admit(preview, config, sceneId, mode, conditionIndex,
            consumeCosts: false);
        SceneInfo target = config.GetMap(sceneId, sceneId);
        (int ax, int ay) = StrongerTreasureMapHelper.Anchor(target);
        if (landing is { } exact && !target.IsWalkable(exact.X, exact.Y))
            throw new GameplayException("传送门目标落点不可通行。");
        if (landing is null) _ = StrongerTreasureMapHelper.Nearest(target, ax, ay);
        if (before.InstanceId == sceneId && before.MapId == sceneId)
        {
            // 已在图中的重发不能新建个人怪物或重扣门票。
            await SendStrongerTreasureStateAsync(session, before);
            return;
        }
        bool hidden = StrongerTreasureMapHelper.IsHidden(sceneId);
        if (hidden)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            lock (strongerTreasureEntranceGate)
            {
                if (strongerTreasureEntrances.TryGetValue(sceneId, out var previous) && previous.Until > now)
                    throw new GameplayException("该血煞秘境入口已被发现，暂时无法再次进入。");
                // 只预留一个准确角色；不能持本锁等待另一个账号门或场景门。
                strongerTreasureEntrances[sceneId] = (before.ActorId, until);
            }
        }
        try
        {
            await TransferDragonDungeonAsync(session, target, candidate =>
            {
                StrongerTreasureMapHelper.Admit(candidate, config, sceneId, mode, conditionIndex);
            }, landing);
        }
        catch (SaveUncertainException)
        {
            // 保存结果不明仍保持入口预留，防止第二人创建可能已经提交的同一隐藏秘境。
            throw;
        }
        catch
        {
            // 通知失败发生在提交后，不能把已经保存的隐藏入场当成回滚重新开放入口。
            RoleInfo? current = roles.Find(before.ActorId);
            if (hidden && (current?.InstanceId != sceneId || current.MapId != sceneId))
                lock (strongerTreasureEntranceGate)
                    if (strongerTreasureEntrances.TryGetValue(sceneId, out var held) &&
                        held.ActorId == before.ActorId && held.Until == until)
                        strongerTreasureEntrances.Remove(sceneId);
            throw;
        }
        if (StrongerTreasureMapHelper.IsPrivateMap(before.InstanceId, before.MapId))
            await RemoveStrongerTreasureRuntimeAsync(before.ActorId, before.InstanceId, before.MapId);
        await SendStrongerTreasureStateAsync(session, roles.Get(session));
    }

    /// <summary>按FairylandCC.postInfo和postPersonaInfo的准确布局下发当前资格及每日击杀。</summary>
    /// <param name="session">当前连接。</param><param name="role">已保存角色。</param>
    /// <returns>S50/1二进制和S50/2 Protobuf同步任务。</returns>
    private async Task SendStrongerTreasureStateAsync(ClientSession session, RoleInfo role)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using GameByteWriter writer = new();
        // 第一段是开放标志数组，当前玩法不消费其语义，合法空列表不伪造未知状态。
        writer.Int(0);
        int[] maps = Enumerable.Range(52001, 12).Where(id =>
            StrongerTreasureMapHelper.IsRecommendedFairylandMap(config, id, id)).ToArray();
        writer.Int(maps.Length);
        foreach (int id in maps)
        {
            writer.Int(id);
            writer.Double(StrongerTreasureMapHelper.Deadline(role, id, now));
            // 固定解码只在末int为零时纳入可再次进入列表，不追加任何自定义字段。
            writer.Int(0);
        }
        await SendAsync(session, 50, 1, writer.ToArray());
        s2cFairylandsChallengeInfo challenge = new();
        challenge.ChallengeInfo.Add(new fairylandsChallengeProto
        {
            Id = 52009, Value = StrongerTreasureMapHelper.DailyKills(role, 52009)
        });
        await SendAsync(session, 50, 2, challenge.ToByteArray());
        await SendStrongerJourneyStateAsync(session, role);
        await SendStrongerTreasurePresentationAsync(session, role);
        strongerTreasureDays[session] = ItemUseCountHelper.CurrentDay();
    }

    /// <summary>事实变化时恢复原生资格及个人次数，背包扣费由现有角色差分同步。</summary>
    /// <param name="session">当前连接。</param><param name="before">提交前。</param>
    /// <param name="after">保存后。</param><returns>必要的打宝状态更新。</returns>
    private async Task SendStrongerTreasureChangesAsync(ClientSession session, RoleInfo before, RoleInfo after)
    {
        bool changed = !before.Game.Counters.Where(value => value.Key.StartsWith(
                StrongerTreasureMapHelper.Prefix, StringComparison.Ordinal)).OrderBy(value => value.Key)
            .SequenceEqual(after.Game.Counters.Where(value => value.Key.StartsWith(
                StrongerTreasureMapHelper.Prefix, StringComparison.Ordinal)).OrderBy(value => value.Key));
        if (changed) await SendStrongerTreasureStateAsync(session, after);
        await SendStrongerJourneyChangesAsync(session, before, after);
    }

    /// <summary>在真实地图原地复活分支核对限次、禁复活和准确DRCost，复活与消耗一起保存。</summary>
    /// <param name="session">持账号门的连接。</param><param name="method">1原地，其余交还原流程。</param>
    /// <returns>是否处理了Fairyland原地复活。</returns>
    private async Task<bool> TryReviveStrongerTreasureAsync(ClientSession session, int method)
    {
        RoleInfo role = roles.Get(session);
        if (method != 1 || !StrongerTreasureMapHelper.IsRecommendedFairylandMap(config,
                role.InstanceId, role.MapId)) return false;
        if (role.Hp > 0) return true;
        if (StrongerCombatHelper.Active(role, "revive:ban"))
            throw new GameplayException("当前状态禁止原地复活。");
        await CommitGameplayAsync(session, candidate =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (StrongerTreasureMapHelper.Deadline(candidate, candidate.MapId, now) <= now)
                throw new GameplayException("打宝资格已经结束，请回城复活。");
            JsonElement entry = config.Table("FairylandFbConfig").GetProperty(
                candidate.MapId.ToString(CultureInfo.InvariantCulture));
            int limit = CombatEffectHelper.Number(entry, "relive");
            string reviveKey = StrongerTreasureMapHelper.Prefix + "revives:" + candidate.MapId;
            int used = candidate.Game.Counters.GetValueOrDefault(reviveKey);
            if (limit > 0 && used >= limit) throw new GameplayException("本次副本原地复活次数已用完。");
            JsonElement cost = config.Table("SceneBaseConfig").GetProperty("DRCost");
            // 当前固定配置的DRCost是对象且金额为零；免费复活不能交给仅接受正数的消费器。
            long amount = cost.GetProperty("count").GetInt64();
            if (amount > 0)
                RewardHelper.Consume(candidate, config, [new RewardInfo(cost.GetProperty("type").GetInt32(),
                    cost.GetProperty("id").GetInt32(), amount)]);
            candidate.Game.Counters[reviveKey] = checked(used + 1);
            candidate.Hp = candidate.HpMax;
            candidate.Mp = candidate.MpMax;
        });
        deadTimes.TryRemove(role.ActorId, out _);
        return true;
    }
}
