using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using Google.Protobuf;
using WebGame.Server.StrongerWorldProtocol;

namespace WebGame.Server;

/// <summary>推荐打宝国内入口和异界征途的原生协议、真实死亡结算及生命周期。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>原生YiJieZhengTuCC使用60/2空Protobuf，只能挑战下一层。</summary>
    private void RegisterStrongerWorldMapHandlers() =>
        RegisterProtobuf(60, 2, c2sJourneyChallenge.Parser, StartStrongerJourneyAsync,
            rejectUnknownFields: true);

    /// <summary>检查固定GodWordNpcWin源NPC准确映射，禁止借来源字段改变目标。</summary>
    /// <param name="instance">准确副本。</param><param name="scene">准确场景。</param>
    /// <param name="body">原生40字节请求。</param><returns>附加布局是否明确支持。</returns>
    private bool ValidateStrongerWorldEntryArguments(int instance, int scene, byte[] body)
    {
        if (body.Length != 40 || !StrongerWorldMapHelper.IsMap(instance, scene) ||
            body.AsSpan(16, 20).IndexOfAnyExcept((byte)0) >= 0) return false;
        int npcId = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(36));
        if (npcId == 0) return true;
        if (!config.TryEntry("NpcBaseConfig", npcId,
                out JsonElement npc) || !npc.TryGetProperty("controlTarget", out JsonElement target) ||
            target.ValueKind != JsonValueKind.Array || target.GetArrayLength() < 3 ||
            target[0].ValueKind != JsonValueKind.String || target[2].ValueKind != JsonValueKind.Number ||
            target[0].GetString() != "GodWordNpcWin") return false;
        int group = target[2].GetInt32();
        return config.TryEntry("CommonNpcFbConfig", group,
            out JsonElement entries) && entries.EnumerateObject().Any(value =>
                CombatEffectHelper.Number(value.Value, "fbId") == instance &&
                CombatEffectHelper.Number(value.Value, "sceneId") == scene);
    }

    /// <summary>专属入口先于普通公开地图验证，国内条件、费用和位置一起保存。</summary>
    /// <param name="session">持账号门的会话。</param><param name="map">准确地图。</param>
    /// <param name="condition">原生条件组。</param><returns>是否已接管。</returns>
    private async Task<bool> TryEnterStrongerWorldMapAsync(ClientSession session, SceneInfo map, int condition)
    {
        if (StrongerWorldMapHelper.IsJourney(map.InstanceId, map.SceneId))
            throw new GameplayException("异界征途必须从专属挑战入口进入。");
        if (!StrongerWorldMapHelper.IsMap(map.InstanceId, map.SceneId)) return false;
        RoleInfo before = roles.Get(session);
        RoleInfo preview = before.Clone();
        StrongerWorldMapHelper.Admit(preview, config, map, condition, consumeCosts: false);
        if (before.InstanceId == map.InstanceId && before.MapId == map.SceneId) return true;
        await TransferDragonDungeonAsync(session, map,
            candidate => StrongerWorldMapHelper.Admit(candidate, config, map, condition));
        return true;
    }

    /// <summary>下一层请求先检查归属与材料，再与新位置同次持久化。</summary>
    /// <param name="session">账号门内会话。</param><param name="request">固定空消息。</param>
    /// <returns>入场与原生倒计时同步任务。</returns>
    private async Task StartStrongerJourneyAsync(ClientSession session, c2sJourneyChallenge request)
    {
        RoleInfo before = roles.Get(session);
        if (StrongerWorldMapHelper.ActiveInstance(before) != 0 &&
            !StrongerWorldMapHelper.Completed(before))
        {
            // 重复点击只补发当前倒计时，不重复收费或重建已死亡的怪物。
            if (StrongerWorldMapHelper.IsJourney(before.InstanceId, before.MapId))
            {
                await SendStrongerJourneyStateAsync(session, before);
                return;
            }
            throw new GameplayException("当前异界征途状态未结束，请先退出。");
        }
        JsonElement row = StrongerWorldMapHelper.Journey(config, StrongerWorldMapHelper.Cleared(before) + 1);
        RoleInfo preview = before.Clone();
        StrongerWorldMapHelper.StartJourney(preview, config, row, consumeCosts: false);
        SceneInfo map = config.GetMap(row.GetProperty("fbId").GetInt32(),
            row.GetProperty("sceneId").GetInt32());
        await TransferDragonDungeonAsync(session, map,
            candidate => StrongerWorldMapHelper.StartJourney(candidate, config, row));
        if (StrongerWorldMapHelper.IsJourney(before.InstanceId, before.MapId))
            await RemoveStrongerTreasureRuntimeAsync(before.ActorId, before.InstanceId, before.MapId);
        await SendStrongerJourneyStateAsync(session, roles.Get(session));
    }

    /// <summary>发送客户端真实curLayer/free字段和当前挑战倒计时，不添加自定义原生字段。</summary>
    /// <param name="session">准确会话。</param><param name="role">已提交角色。</param>
    /// <returns>60/1和必要1/13同步任务。</returns>
    private async Task SendStrongerJourneyStateAsync(ClientSession session, RoleInfo role)
    {
        await SendAsync(session, 60, 1, new s2cJourneyInfo
        {
            CurLayer = StrongerWorldMapHelper.Cleared(role), Free = 0
        }.ToByteArray());
        if (StrongerWorldMapHelper.IsJourney(role.InstanceId, role.MapId))
        {
            long until = StrongerTreasureMapHelper.Time(role, "world-journey-until");
            long started = StrongerTreasureMapHelper.Time(role, "world-journey-start");
            await SendAsync(session, 1, 13, Integers(role.InstanceId,
                checked((int)Math.Max(0, until - DateTimeOffset.UtcNow.ToUnixTimeSeconds())),
                checked((int)started)));
        }
    }

    /// <summary>只在真实首通差分发结果，回包不再触发任何经济变更。</summary>
    /// <param name="session">准确会话。</param><param name="before">提交前。</param>
    /// <param name="after">提交后。</param><returns>进度和已提交奖励显示。</returns>
    private async Task SendStrongerJourneyChangesAsync(ClientSession session, RoleInfo before, RoleInfo after)
    {
        if (StrongerWorldMapHelper.Cleared(before) == StrongerWorldMapHelper.Cleared(after) &&
            StrongerWorldMapHelper.ActiveInstance(before) == StrongerWorldMapHelper.ActiveInstance(after))
            return;
        await SendStrongerJourneyStateAsync(session, after);
        if (StrongerWorldMapHelper.Cleared(after) <= StrongerWorldMapHelper.Cleared(before)) return;
        JsonElement row = StrongerWorldMapHelper.Journey(config, StrongerWorldMapHelper.Cleared(after));
        s2cJourneyRewards result = new();
        foreach (RewardInfo reward in RewardHelper.Read(row.GetProperty("passReward")))
            result.WinRewards.Add(new rewardProto
            {
                Type = reward.Type, Id = reward.Id, Count = checked((int)reward.Count)
            });
        // 普通死亡掉落继续同步真实地物；未知掉落概率不冒充结果包内保证奖励。
        await SendAsync(session, 60, 3, result.ToByteArray());
    }

    /// <summary>原死亡提交调用此挂点，防止期限结束后的最后一击产生首通。</summary>
    /// <param name="candidate">同次角色候选。</param><param name="monster">真实死亡实例。</param>
    private void ApplyStrongerWorldMonsterKill(RoleInfo candidate, MonsterInfo monster)
    {
        if (monster.InstanceId == monster.SceneId && monster.SceneId is >= 37001 and <= 37005 &&
            (candidate.InstanceId != monster.InstanceId || candidate.MapId != monster.SceneId ||
             StrongerTreasureMapHelper.Time(candidate, "world-west:" + monster.SceneId) <=
             DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
            throw new GameplayException("西游大世界计时资格已经结束。");
        // 私有战斗实体留在网络引擎内，规则层只接收本次死亡的权威身份数据。
        StrongerWorldMapHelper.ApplyJourneyKill(candidate, config, monster.InstanceId, monster.SceneId,
            monster.SceneOwnerActorId, monster.Spawn.MonsterId);
    }

    /// <summary>复用角色时钟检查西游资格和异界挑战，不创建玩法Timer。</summary>
    /// <param name="session">持账号门的会话。</param><returns>到期或死亡退出任务。</returns>
    private async Task AdvanceStrongerWorldAsync(ClientSession session)
    {
        // 到期判定只读当前角色，不复制整份角色。
        RoleInfo role = roles.Peek(session);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool journey = StrongerWorldMapHelper.IsJourney(role.InstanceId, role.MapId);
        if (journey && (role.Hp <= 0 ||
            StrongerTreasureMapHelper.Time(role, "world-journey-until") <= now) ||
            role.InstanceId == role.MapId && role.MapId is >= 37001 and <= 37005 &&
            StrongerTreasureMapHelper.Time(role, "world-west:" + role.MapId) <= now)
            await TryExitStrongerWorldAsync(session);
    }

    /// <summary>国内图退出返回已确认主城，异界清理本次尝试而保留永久层数。</summary>
    /// <param name="session">持账号门的会话。</param><returns>是否接管退出。</returns>
    private async Task<bool> TryExitStrongerWorldAsync(ClientSession session)
    {
        RoleInfo role = roles.Get(session);
        bool journey = StrongerWorldMapHelper.IsJourney(role.InstanceId, role.MapId);
        if (!journey && !StrongerWorldMapHelper.IsMap(role.InstanceId, role.MapId)) return false;
        // 异界结果窗口的原生“确定”也返回此大陆主城。
        SceneInfo town = journey ? config.GetMap(50016, 7016) : config.GetMap(50003, 7003);
        await TransferDragonDungeonAsync(session, town, candidate =>
        {
            if (journey) StrongerWorldMapHelper.ClearJourney(candidate);
            if (candidate.Hp <= 0) { candidate.Hp = candidate.HpMax; candidate.Mp = candidate.MpMax; }
        });
        if (journey)
            await RemoveStrongerTreasureRuntimeAsync(role.ActorId, role.InstanceId, role.MapId);
        return true;
    }

    /// <summary>切图、断线、交接和停服只清准确角色的私有尝试运行实体。</summary>
    /// <param name="session">准确会话。</param><param name="force">强制停止，事实留给登录归一。</param>
    /// <returns>精确清理任务。</returns>
    private async Task CleanupStrongerWorldAsync(ClientSession session, bool force)
    {
        RoleInfo? role = roles.Find(session.ActorId);
        if (role is null) return;
        int active = StrongerWorldMapHelper.ActiveInstance(role);
        int scene = role.Game.Counters.GetValueOrDefault(StrongerWorldMapHelper.Prefix + "active-scene");
        if (!StrongerWorldMapHelper.IsJourney(active, scene)) return;
        if (!force && role.InstanceId == active && role.MapId == scene) return;
        await RemoveStrongerTreasureRuntimeAsync(role.ActorId, active, scene);
        if (!force && !stopping && !session.Superseded)
            await CommitGameplayAsync(session, StrongerWorldMapHelper.ClearJourney);
    }

    /// <summary>登录归一不重建上次失败或断线的怪物，已购买西游时间仍按原截止。</summary>
    /// <param name="role">尚未发布的登录候选。</param>
    private void NormalizeStrongerWorldLogin(RoleInfo role)
    {
        bool journey = StrongerWorldMapHelper.IsJourney(role.InstanceId, role.MapId);
        bool expired = role.InstanceId == role.MapId && role.MapId is >= 37001 and <= 37005 &&
            StrongerTreasureMapHelper.Time(role, "world-west:" + role.MapId) <=
            DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        StrongerWorldMapHelper.ClearJourney(role);
        if (!journey && !expired) return;
        SceneInfo town = config.GetMap(50003, 7003);
        (int ax, int ay) = StrongerTreasureMapHelper.Anchor(town);
        (int x, int y) = StrongerTreasureMapHelper.Nearest(town, ax, ay);
        role.InstanceId = town.InstanceId; role.MapId = town.SceneId;
        role.X = x; role.Y = y; role.Direction = 0;
    }
}
