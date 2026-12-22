using System.Buffers.Binary;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>按ActivityType33CC实际布局处理首杀首获查询、逐项及批量领奖。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>注册原生首位目录查询和当前活动一键领取入口。</summary>
    private void RegisterFirstAchievementHandlers()
    {
        RegisterBinary(25, 27, QueryFirstAchievementsAsync);
        RegisterBinary(25, 32, ClaimAllFirstAchievementsAsync);
    }

    /// <summary>验证三int查询与固定配置一致后发送已提交本服赢家。</summary>
    /// <param name="session">准确角色会话。</param><param name="body">类型、活动号、系统号。</param>
    /// <returns>权威目录发送任务。</returns>
    private async Task QueryFirstAchievementsAsync(ClientSession session, byte[] body)
    {
        if (body.Length != 12) throw new InvalidDataException("首杀首获查询正文长度无效。");
        int type = BinaryPrimitives.ReadInt32LittleEndian(body);
        int id = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4));
        int system = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(8));
        if (!FirstAchievementHelper.IsOpen(roles.Get(session), config, id) ||
            !FirstAchievementHelper.Entries(config, id).EnumerateObject().Any(pair =>
                pair.Value.GetProperty("type").GetInt32() == type &&
                pair.Value.GetProperty("system").GetInt32() == system))
            throw new GameplayException("首杀首获活动、类型或系统无效。");
        await SendFirstAchievementWorldAsync(session, id, type, system);
    }

    /// <summary>接收通用C25/2中type33的十二字节布局，保存后再确认领取结果。</summary>
    /// <param name="session">准确角色会话。</param><param name="body">活动号、保留short、范围short、目标号。</param>
    /// <returns>奖励保存和成功响应任务。</returns>
    private async Task ClaimFirstAchievementAsync(ClientSession session, byte[] body)
    {
        if (body.Length != 12 || BinaryPrimitives.ReadInt16LittleEndian(body.AsSpan(4)) != 0)
            throw new InvalidDataException("首杀首获领奖正文无效。");
        int id = BinaryPrimitives.ReadInt32LittleEndian(body);
        int scope = BinaryPrimitives.ReadInt16LittleEndian(body.AsSpan(6));
        int target = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(8));
        await CommitGameplayAsync(session, role => FirstAchievementHelper.Claim(role, config, id, scope, target));
        using GameByteWriter writer = new();
        writer.Byte(1);
        writer.Int(id);
        writer.Short(0);
        writer.Int(target);
        writer.Int(1);
        await SendAsync(session, 25, 2, writer.ToArray());
    }

    /// <summary>在同一候选中领取当前活动全部合法目标，背包不足时整批不提交。</summary>
    /// <param name="session">准确角色会话。</param><param name="body">活动号与范围两个int。</param>
    /// <returns>保存及逐条领取结果通知任务。</returns>
    private async Task ClaimAllFirstAchievementsAsync(ClientSession session, byte[] body)
    {
        if (body.Length != 8) throw new InvalidDataException("首杀首获一键领奖正文长度无效。");
        int id = BinaryPrimitives.ReadInt32LittleEndian(body);
        int scope = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4));
        int[] claimed = [];
        await CommitGameplayAsync(session, role =>
        {
            if (!FirstAchievementHelper.IsOpen(role, config, id) || scope != (id == 77 ? 2 : 1))
                throw new GameplayException("首杀首获活动或领取范围无效。");
            FirstAchievementStateInfo state = role.Game.FirstAchievements;
            claimed = FirstAchievementHelper.Entries(config, id).EnumerateObject()
                .Select(pair => pair.Value.GetProperty("objId").GetInt32())
                .Where(target =>
                {
                    string key = FirstAchievementHelper.Key(id, target);
                    return state.Achieved.Contains(key) && !state.Claimed.Contains(key) &&
                        (scope == 1 || state.Winners.Contains(key));
                }).Order().ToArray();
            if (claimed.Length == 0) throw new GameplayException("暂无可领取的首杀首获奖励。");
            foreach (int target in claimed)
                FirstAchievementHelper.Claim(role, config, id, scope, target);
        });
        // 客户端updateList逐项读取short占位、目标号与状态。
        using GameByteWriter writer = new();
        writer.Int(id);
        writer.Int(claimed.Length);
        foreach (int target in claimed)
        {
            writer.Short(0);
            writer.Int(target);
            writer.Int(1);
        }
        await SendAsync(session, 25, 32, writer.ToArray());
    }

    /// <summary>从独立公共实体复制已提交赢家，网络发送不占用首位玩法门。</summary>
    /// <param name="session">目标连接。</param><param name="id">活动号。</param>
    /// <param name="type">配置首杀1或首获2。</param><param name="system">配置系统分类。</param>
    /// <param name="broadcast">归属或世界领奖变化时同步本服准确在线会话。</param>
    /// <returns>本服首位列表发送任务。</returns>
    private async Task SendFirstAchievementWorldAsync(ClientSession session, int id, int type, int system,
        bool broadcast = false)
    {
        byte[] payload;
        await firstAchievementGate.WaitAsync().ConfigureAwait(false);
        try
        {
            FirstAchievementPublicInfo state = FirstAchievementStore().Read();
            // 未确认预留不进入目录；其他目标仍可查询已经发布的归属快照。
            var entries = state.Winners.ToList().Where(entry =>
                entry.ActivityId == id &&
                FirstAchievementHelper.Entries(config, id).TryGetProperty(
                    entry.ObjectId.ToString(CultureInfo.InvariantCulture), out JsonElement rule) &&
                rule.GetProperty("type").GetInt32() == type &&
                rule.GetProperty("system").GetInt32() == system).OrderBy(entry => entry.ObjectId).ToArray();
            using GameByteWriter writer = new();
            writer.Int(0);
            writer.Int(type);
            writer.Int(id);
            writer.Int(system);
            writer.Int(entries.Length);
            foreach (FirstAchievementWinnerInfo entry in entries)
            {
                writer.Int(entry.ObjectId);
                writer.Double(entry.ActorId);
                // 75配置只有个人reward，赢家展示不能产生第二份本服可领奖励。
                writer.Int(id == 75 || entry.Claimed ? 1 : 0);
                writer.String(entry.Name);
            }
            payload = writer.ToArray();
        }
        finally { firstAchievementGate.Release(); }
        // 正文在共享门内形成快照，实际广播时不持竞争门、不获取其他账号门。
        ClientSession[] recipients = broadcast ? ChatRecipients() : [session];
        foreach (ClientSession recipient in recipients)
        {
            try
            {
                if (!recipient.Superseded)
                    await SendAsync(recipient, 25, 27, payload);
            }
            catch (Exception error) when (broadcast &&
                (error is WebSocketException or OperationCanceledException or IOException))
            {
                UIMessage.SendLogger($"首位目录接收方已断开：{recipient.ActorId}，{error.GetType().Name}");
            }
        }
    }

    /// <summary>保存成功后先广播新首位S25/31，再发送全量S25/27归属和领奖状态。</summary>
    /// <param name="session">提交角色会话。</param><param name="before">提交前角色。</param>
    /// <param name="after">已经保存发布的角色。</param><returns>必要状态刷新任务。</returns>
    private async Task SendFirstAchievementChangesAsync(ClientSession session, RoleInfo before, RoleInfo after)
    {
        FirstAchievementStateInfo a = before.Game.FirstAchievements, b = after.Game.FirstAchievements;
        // 三组事实完全一致时无需逐活动筛选前缀，击杀/拾取高频路径可直接返回。
        if (a.Achieved.SetEquals(b.Achieved) && a.Claimed.SetEquals(b.Claimed) && a.Winners.SetEquals(b.Winners))
            return;
        foreach (int id in FirstAchievementHelper.Ids)
        {
            string prefix = id.ToString(CultureInfo.InvariantCulture) + ":";
            bool changed = !a.Achieved.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order()
                    .SequenceEqual(b.Achieved.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order()) ||
                !a.Claimed.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order()
                    .SequenceEqual(b.Claimed.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order()) ||
                !a.Winners.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order()
                    .SequenceEqual(b.Winners.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order());
            if (!changed || !FirstAchievementHelper.IsOpen(after, config, id)) continue;
            await SendActivityAsync(session, after, id);
            bool worldChanged = !a.Winners.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order()
                .SequenceEqual(b.Winners.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order()) ||
                id == 77 && !a.Claimed.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order()
                .SequenceEqual(b.Claimed.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order());
            var groups = FirstAchievementHelper.Entries(config, id).EnumerateObject()
                .Select(pair => (Type: pair.Value.GetProperty("type").GetInt32(),
                    System: pair.Value.GetProperty("system").GetInt32())).Distinct().ToArray();
            if (worldChanged)
            {
                string[] newWinners = b.Winners.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))
                    .Except(a.Winners.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)))
                    .ToArray();
                foreach (string key in newWinners)
                {
                    _ = FirstAchievementHelper.TryKey(key, out _, out int target);
                    JsonElement rule = FirstAchievementHelper.Entries(config, id)
                        .GetProperty(target.ToString(CultureInfo.InvariantCulture));
                    await BroadcastFirstAchievementWinnerAsync(after, id, target,
                        rule.GetProperty("type").GetInt32(), rule.GetProperty("system").GetInt32(),
                        b.Claimed.Contains(key));
                }
            }
            foreach (var group in groups)
                await SendFirstAchievementWorldAsync(session, id, group.Type, group.System, worldChanged);
        }
    }

    /// <summary>按原生S25/31先告知刚确认的赢家，之后再由调用方下发S25/27完整目录。</summary>
    /// <param name="winner">已保存的真实赢家。</param><param name="id">首位活动号。</param>
    /// <param name="target">装备或怪物目标编号。</param><param name="type">客户端首杀或首获类型。</param>
    /// <param name="system">客户端系统分类。</param><param name="claimed">本角色奖励是否已领取。</param>
    /// <returns>本服有效在线会话的单条首位通知发送完成。</returns>
    private async Task BroadcastFirstAchievementWinnerAsync(RoleInfo winner, int id, int target, int type,
        int system, bool claimed)
    {
        using GameByteWriter writer = new();
        writer.Int(target);
        writer.Int(type);
        writer.Int(id);
        writer.Int(system);
        writer.Int(type);
        writer.Double(winner.ActorId);
        writer.Int(id == 75 || claimed ? 1 : 0);
        writer.String(winner.Name);
        byte[] payload = writer.ToArray();
        foreach (ClientSession recipient in ChatRecipients())
        {
            try
            {
                if (!recipient.Superseded)
                    await SendAsync(recipient, 25, 31, payload);
            }
            catch (Exception error) when (error is WebSocketException or OperationCanceledException or IOException)
            {
                UIMessage.SendLogger($"首位通知接收方已断开：{recipient.ActorId}，{error.GetType().Name}");
            }
        }
    }
}
