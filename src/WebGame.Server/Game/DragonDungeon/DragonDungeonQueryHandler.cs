using Google.Protobuf;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>从服务端真实实体和领取事实构造原生副本查询及结算。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>场景门内复制的查询值；编码时不再访问可变怪物生命和仇恨字段。</summary>
    /// <param name="Spawn">不可变刷新点及当前坐标。</param><param name="Hp">查询时生命。</param>
    /// <param name="HpMax">查询时生命上限。</param><param name="RespawnAt">单调复生截止毫秒。</param>
    /// <param name="Belong">查询时有效仇恨角色名。</param>
    private sealed record DragonMonsterQueryInfo(MonsterSpawn Spawn, decimal Hp, decimal HpMax,
        long RespawnAt, string Belong);

    /// <summary>按普通、精英及法象的共同目录返回每个公共场景的真实存活数量，不授予入场资格。</summary>
    /// <param name="session">持账号门的会话。</param><param name="body">目录类型与准确档位两个int。</param>
    /// <returns>包含配置中全部场景的原生S32/57状态。</returns>
    private async Task QueryNewLeadBossListAsync(ClientSession session, byte[] body)
    {
        (int type, int index) = DragonTwoInts(body);
        if (type is not (1 or 2 or 3) ||
            !config.Table("NewLeadBossConfig").TryGetProperty(
                type.ToString(System.Globalization.CultureInfo.InvariantCulture), out JsonElement directory) ||
            !directory.TryGetProperty(index.ToString(System.Globalization.CultureInfo.InvariantCulture), out JsonElement entry))
            throw new GameplayException("BOSS查询类型或档位无效。");
        HashSet<int> bossIds = entry.GetProperty("bossId").EnumerateArray().Select(value => value.GetInt32()).ToHashSet();
        // 配置scene首项是场景号、次项是副本号；剑气长城两者不同，不能沿用法象的同号假设。
        var scenes = entry.GetProperty("scene").EnumerateArray()
            .Select(value => (Scene: value[0].GetInt32(), Instance: value[1].GetInt32())).Distinct().ToArray();
        using GameByteWriter writer = new();
        writer.Int(type); writer.Int(index); writer.Int(scenes.Length);
        foreach (var scene in scenes)
        {
            SceneInfo map = config.GetMap(scene.Instance, scene.Scene);
            IReadOnlyList<MonsterSpawn> configuredSpawns = type == 3
                ? DragonDungeonHelper.Spawns(config, scene.Instance, scene.Scene, 0, null)
                : type == 1 && MonsterWarrantHelper.IsMap(config, map)
                    ? MonsterWarrantHelper.Spawns(config, map) : map.Spawns;
            SemaphoreSlim gate = CombatGate(scene.Instance, scene.Scene);
            await gate.WaitAsync();
            try
            {
                // 目录查询不能为36张未进入地图启动怪物计时器；未激活场景按真实刷新配置汇总初始数量。
                if (!monsters.TryGetValue((scene.Instance, scene.Scene, 0), out List<MonsterInfo>? active))
                {
                    int configuredAlive = configuredSpawns.Where(spawn => bossIds.Contains(spawn.MonsterId))
                        .Sum(spawn => spawn.Count);
                    writer.Int(scene.Scene); writer.Int(scene.Instance); writer.Int(configuredAlive);
                    continue;
                }
                // 已激活场景只读取当前实体生命，不重建实例或按奖励预览推造数量。
                int alive = active.Count(monster => !monster.Removed && monster.Hp > 0 &&
                    bossIds.Contains(monster.Spawn.MonsterId));
                writer.Int(scene.Scene); writer.Int(scene.Instance); writer.Int(alive);
            }
            finally { gate.Release(); }
        }
        // 账号门到场景门的顺序不变；所有场景门释放后才发个人查询包。
        await SendAsync(session, 32, 57, writer.ToArray());
    }

    /// <summary>查询一个准确地图的BOSS血量与复生时间，不读取其他个人副本的实体。</summary>
    /// <param name="session">持账号门的会话。</param><param name="body">fbId与sceneId。</param>
    /// <returns>客户端S1/93复生快照。</returns>
    private async Task QueryDragonBossReviveAsync(ClientSession session, byte[] body)
    {
        (int fbId, int sceneId) = DragonTwoInts(body);
        List<DragonMonsterQueryInfo> list = (await DragonMonsterSnapshotAsync(roles.Get(session), fbId, sceneId))
            .Where(monster => IsBossMonster(monster.Spawn.MonsterId)).ToList();
        using GameByteWriter writer = new();
        writer.Int(fbId); writer.Int(sceneId); writer.Int(list.Count);
        long now = Environment.TickCount64;
        foreach (DragonMonsterQueryInfo monster in list)
        {
            writer.Int(monster.Spawn.MonsterId); writer.Int(monster.Spawn.X); writer.Int(monster.Spawn.Y);
            writer.Int(monster.HpMax > 0 ? (int)Math.Clamp(decimal.Ceiling(monster.Hp * 100 / monster.HpMax), 0, 100) : 0);
            // 原客户端按秒截止显示；单调运行截止仅在出包时换算为Unix秒。
            writer.Double(monster.RespawnAt == 0 ? 0 :
                DateTimeOffset.UtcNow.ToUnixTimeSeconds() + Math.Max(0, monster.RespawnAt - now) / 1000d);
            writer.Int(DragonSpawnIndex(monster.Spawn.Key));
        }
        await SendAsync(session, 1, 93, writer.ToArray());
    }

    /// <summary>返回天穹列表每种怪物类型的实际存活数量。</summary>
    /// <param name="session">持账号门的会话。</param><param name="body">准确副本与场景。</param>
    /// <returns>S1/155查询通知。</returns>
    private async Task QueryDragonMonsterCountsAsync(ClientSession session, byte[] body)
    {
        (int fbId, int sceneId) = DragonTwoInts(body);
        List<DragonMonsterQueryInfo> list = await DragonMonsterSnapshotAsync(roles.Get(session), fbId, sceneId);
        var groups = list.Where(value => value.Hp > 0).GroupBy(value =>
            config.Entry("MonstersConfig", value.Spawn.MonsterId)
                .GetProperty("type").GetInt32()).OrderBy(value => value.Key).ToArray();
        using GameByteWriter writer = new();
        writer.Int(fbId); writer.Int(sceneId); writer.Int(groups.Length);
        foreach (var group in groups) { writer.Int(group.Key); writer.Int(group.Count()); }
        await SendAsync(session, 1, 155, writer.ToArray());
    }

    /// <summary>返回法象BOSS当前血量和有效仇恨所属角色。</summary>
    /// <param name="session">持账号门的查询者。</param><param name="body">sub3与档位。</param>
    /// <returns>S1/177四字段列表。</returns>
    private async Task QueryDharmaBossBelongAsync(ClientSession session, byte[] body)
    {
        (int sub, int index) = DragonTwoInts(body);
        if (sub != 3) throw new GameplayException("法象归属查询类型无效。");
        JsonElement entry = DragonDungeonHelper.Dharma(config, index);
        int fbId = entry.GetProperty("scene")[0][0].GetInt32();
        int sceneId = entry.GetProperty("scene")[0][1].GetInt32();
        List<DragonMonsterQueryInfo> list = await DragonMonsterSnapshotAsync(roles.Get(session), fbId, sceneId);
        using GameByteWriter writer = new();
        writer.Int(sub); writer.Int(index); writer.Int(list.Count);
        foreach (DragonMonsterQueryInfo monster in list)
        {
            writer.Int(monster.Spawn.MonsterId);
            writer.Int(monster.HpMax > 0 ? (int)Math.Clamp(decimal.Ceiling(monster.Hp * 100 / monster.HpMax), 0, 100) : 0);
            writer.String(monster.Belong);
            writer.String("");
        }
        await SendAsync(session, 1, 177, writer.ToArray());
    }

    /// <summary>在准确场景门内复制怪物状态；个人查询只能指向自己正在挑战的场景。</summary>
    /// <param name="role">真实查询角色。</param><param name="fbId">副本号。</param>
    /// <param name="sceneId">场景号。</param><returns>不共享可变怪物字段的独立查询集合。</returns>
    private async Task<List<DragonMonsterQueryInfo>> DragonMonsterSnapshotAsync(RoleInfo role, int fbId, int sceneId)
    {
        if (!DragonDungeonHelper.IsMap(fbId, sceneId))
            throw new GameplayException("该场景没有已接通的火龙副本查询。");
        long owner = 0;
        if (DragonDungeonHelper.IsPrivateMap(fbId, sceneId))
        {
            if (role.InstanceId != fbId || role.MapId != sceneId ||
                role.Game.DragonDungeons.Active is null)
                throw new GameplayException("不能查询其他角色的个人副本。");
            owner = role.ActorId;
        }
        SemaphoreSlim gate = CombatGate(fbId, sceneId, owner);
        await gate.WaitAsync();
        try
        {
            EnsureMonsters(fbId, sceneId, owner);
            // decimal生命和Spawn替换均在场景门内复制，门外只序列化不可变值。
            return monsters.GetValueOrDefault((fbId, sceneId, owner))?.Where(monster => !monster.Removed)
                .Select(monster => new DragonMonsterQueryInfo(monster.Spawn, monster.Hp, monster.HpMax,
                    monster.RespawnAt, monster.TargetActorId == 0 ? "" :
                        roles.Find(monster.TargetActorId)?.Name ?? "")).ToList() ?? [];
        }
        finally { gate.Release(); }
    }

    /// <summary>同步真实奖励次数和龙魂每层首通/扫荡资格，登录及跨日使用同一来源。</summary>
    /// <param name="session">接收会话。</param><param name="role">已提交事实。</param>
    /// <returns>原生状态同步任务。</returns>
    private async Task SendDragonDungeonStateAsync(ClientSession session, RoleInfo role)
    {
        // BossRewardTimesData将count解释为剩余次数；不发送UI预览中的固定样本余额。
        await SendAsync(session, 1, 94, Integers(7, DragonDungeonHelper.DharmaRemaining(role, config), 0));
        DragonProtocol.s2cDragonSoulFbInfo result = new()
        {
            Count = DragonDungeonHelper.SoulRemaining(role, config)
        };
        foreach (JsonProperty property in config.Table("DragonSoulFbConfig").EnumerateObject())
        {
            int layer = property.Value.GetProperty("layer").GetInt32();
            int state = role.Game.DragonDungeons.SoulSweepUnlocked.Contains(layer) && HasDragonSoulSweepPrivilege(role)
                ? 2 : role.Game.DragonDungeons.SoulCleared.Contains(layer) ? 1 : 0;
            result.Challenge.Add(new DragonProtocol.dungeonKeyValueProto { Key = layer, Value = state });
        }
        await SendAsync(session, 50, 31, result.ToByteArray());
    }

    /// <summary>在角色自身秒事件同步该次龙魂殿存活BOSS数量。</summary>
    /// <param name="session">已持账号门的会话。</param><param name="role">准确角色。</param>
    /// <returns>原生S50/33同步任务。</returns>
    private async Task SendDragonSoulMonsterCountsAsync(ClientSession session, RoleInfo role)
    {
        DragonDungeonAttemptInfo? attempt = role.Game.DragonDungeons.Active;
        if (attempt?.Kind != 73 || attempt.InstanceId != role.InstanceId || attempt.SceneId != role.MapId) return;
        List<DragonMonsterQueryInfo> list = await DragonMonsterSnapshotAsync(role, role.InstanceId, role.MapId);
        DragonProtocol.s2cDragonSoulFbMonsterCount result = new() { Layer = attempt.Index };
        foreach (var group in list.Where(value => value.Hp > 0).GroupBy(value =>
                     config.Entry("MonstersConfig", value.Spawn.MonsterId)
                         .GetProperty("type").GetInt32()))
            result.MonsterCount.Add(new DragonProtocol.dungeonKeyValueProto { Key = group.Key, Value = group.Count() });
        await SendAsync(session, 50, 33, result.ToByteArray());
    }

    /// <summary>只展示已经持久化的掉落结果；客户端自行追加配置中的通关奖励展示。</summary>
    /// <param name="session">接收者。</param><param name="layer">准确层。</param>
    /// <param name="rewards">本次已入包的怪物掉落，不包含客户端另行展示的passReward。</param>
    /// <param name="success">本次是否成功通关。</param><param name="sweep">是否满足扫荡资格。</param>
    /// <returns>原生结算结果通知。</returns>
    private Task SendDragonSoulResultAsync(ClientSession session, int layer, IEnumerable<RewardInfo> rewards,
        bool success, bool sweep)
    {
        DragonProtocol.s2cDragonSoulFbResult result = new()
        {
            Success = success ? 1 : 0, Layer = layer, UnlockSweep = sweep ? 1 : 0
        };
        foreach (var reward in rewards.GroupBy(value => (value.Type, value.Id))
                     .Select(group => new RewardInfo(group.Key.Type, group.Key.Id, group.Sum(value => value.Count))))
            result.Rewards.Add(new DragonProtocol.dungeonRewardProto
            {
                Type = reward.Type, Id = reward.Id, Count = checked((int)reward.Count)
            });
        if (success)
            foreach (var group in config.Entry("DragonSoulFbBossConfig", layer)
                         .EnumerateObject().GroupBy(value => value.Value.GetProperty("monsterId").GetInt32()))
                result.Monsters.Add(new DragonProtocol.dungeonKeyValueProto { Key = group.Key, Value = group.Count() });
        return SendAsync(session, 50, 34, result.ToByteArray());
    }

    /// <summary>从本模块稳定刷新键恢复客户端导航索引。</summary>
    /// <param name="key">dragon:副本:index。</param><returns>一基导航索引。</returns>
    private static int DragonSpawnIndex(string key) =>
        int.TryParse(key.AsSpan(key.LastIndexOf(':') + 1), out int index) ? index : 1;
}
