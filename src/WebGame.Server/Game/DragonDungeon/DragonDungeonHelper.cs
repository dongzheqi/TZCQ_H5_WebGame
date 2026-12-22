using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>法象、天穹与天道龙魂副本的准确配置目录和纯内存结算规则。</summary>
internal static class DragonDungeonHelper
{
    /// <summary>首次穿齐八件并确认解锁的永久事实，不随当前始祖之力或穿戴变化撤销。</summary>
    internal const string AncestralBossClaim = "fire-dragon:ancestral-boss";

    /// <summary>识别本模块负责的地图；公共法象仅开放当前23档，不放开旧403015。</summary>
    /// <param name="instanceId">模板副本号。</param><param name="sceneId">场景号。</param>
    /// <returns>是否为有明确玩法目录的地图。</returns>
    internal static bool IsMap(int instanceId, int sceneId) => instanceId == sceneId &&
        (instanceId is >= 31701 and <= 31716 || IsDharmaPublic(instanceId) ||
         IsPrivateMap(instanceId, sceneId));

    /// <summary>识别个人法象与龙魂殿，个人副本不能借公共地图入口进入。</summary>
    /// <param name="instanceId">副本号。</param><param name="sceneId">场景号。</param>
    /// <returns>是否需要按角色隔离的实例。</returns>
    internal static bool IsPrivateMap(int instanceId, int sceneId) =>
        instanceId == sceneId && IsPrivateMap(sceneId);

    /// <summary>识别固定配置中的个人场景号，不将主人归属写成客户端可修改字段。</summary>
    /// <param name="sceneId">场景号。</param><returns>是否为个人副本。</returns>
    internal static bool IsPrivateMap(int sceneId) =>
        sceneId is >= 31711 and <= 31716 ||
        sceneId is >= 403901 and <= 403924 && sceneId != 403915;

    /// <summary>返回角色个人场景归属，公共场景为零；运行实体不会跨玩家共享。</summary>
    /// <param name="role">服务端权威角色。</param><returns>个人场景主人编号。</returns>
    internal static long OwnerActorId(RoleInfo role) =>
        IsPrivateMap(role.InstanceId, role.MapId) ? role.ActorId : 0;

    /// <summary>在统一扣血入口验证个人挑战仍有效，期限之外不再消耗护盾或怪物生命。</summary>
    /// <param name="role">账号门内取得的真实主人状态，不使用召唤继承的属性快照。</param>
    /// <param name="instanceId">受击怪物的准确副本编号。</param>
    /// <param name="sceneId">受击怪物的准确场景编号。</param>
    /// <param name="ownerActorId">受击怪物的真实个人场景归属。</param>
    /// <param name="nowUnixMilliseconds">当前Unix毫秒。</param>
    /// <returns>非本模块个人场景，或当前主人尚未到期的有效挑战时为真。</returns>
    internal static bool CanDamage(RoleInfo role, int instanceId, int sceneId, long ownerActorId,
        long nowUnixMilliseconds)
    {
        if (!IsPrivateMap(instanceId, sceneId)) return true;
        DragonDungeonAttemptInfo? attempt = role.Game.DragonDungeons.Active;
        // 使用真实场景归属与角色挑战共同验证，旧实体或旧快照不能延长已经结束的挑战。
        return ownerActorId == role.ActorId &&
            role.InstanceId == instanceId && role.MapId == sceneId &&
            attempt is not null && !attempt.Completed &&
            attempt.InstanceId == instanceId && attempt.SceneId == sceneId &&
            attempt.ExpiresAt > nowUnixMilliseconds;
    }

    /// <summary>识别当前法象公共目录，不将旧版已移除层号一并放开。</summary>
    /// <param name="instanceId">副本号。</param><returns>是否为当前公共法象地图。</returns>
    internal static bool IsDharmaPublic(int instanceId) =>
        instanceId is >= 403001 and <= 403024 && instanceId != 403015;

    /// <summary>只在跨业务日时重置每日计数，永久首通和扫荡资格保持。</summary>
    /// <param name="state">独立候选副本状态。</param>
    internal static void RefreshDay(DragonDungeonStateInfo state)
    {
        int day = ItemUseCountHelper.CurrentDay();
        if (state.Day == day) return;
        state.Day = day;
        state.DharmaUsed = 0;
        state.SoulUsed = 0;
    }

    /// <summary>查询剩余法象奖励次数，特权521只增加上限。</summary>
    /// <param name="role">当前角色。</param><param name="config">固定配置。</param>
    /// <returns>当前可领取次数。</returns>
    internal static int DharmaRemaining(RoleInfo role, GameConfig config)
    {
        int maximum = CombatEffectHelper.Number(config.Table("BossRewardConfig").GetProperty("7"), "daily", 3);
        maximum = checked(maximum + PrivilegeHelper.SpecialAttributes(role, config).GetValueOrDefault(521));
        int used = role.Game.DragonDungeons.Day == ItemUseCountHelper.CurrentDay()
            ? role.Game.DragonDungeons.DharmaUsed : 0;
        return Math.Max(0, maximum - used);
    }

    /// <summary>查询龙魂殿每日剩余次数，单层首次免费入场资格由永久记录另行判断。</summary>
    /// <param name="role">当前角色。</param><param name="config">固定配置。</param>
    /// <returns>可消耗次数。</returns>
    internal static int SoulRemaining(RoleInfo role, GameConfig config) => Math.Max(0,
        CombatEffectHelper.Number(config.Table("DragonSoulFbBaseConfig"), "count", 1) -
        (role.Game.DragonDungeons.Day == ItemUseCountHelper.CurrentDay()
            ? role.Game.DragonDungeons.SoulUsed : 0));

    /// <summary>取得当前法象23档配置，与旧Dhrama表保持严格分离。</summary>
    /// <param name="config">固定配置。</param><param name="index">一至二十三的档号。</param>
    /// <returns>准确公共档配置。</returns>
    internal static JsonElement Dharma(GameConfig config, int index)
    {
        if (!config.Table("NewLeadBossConfig").GetProperty("3").TryGetProperty(
                index.ToString(CultureInfo.InvariantCulture), out JsonElement entry))
            throw new GameplayException("法象BOSS档位无效。");
        return entry;
    }

    /// <summary>取得个人法象实际成本与怪物，不使用公共地图展示模板替代。</summary>
    /// <param name="config">固定配置。</param><param name="kind">10普通或11高级。</param>
    /// <param name="index">真实档位。</param><returns>个人副本配置。</returns>
    internal static JsonElement Personal(GameConfig config, int kind, int index)
    {
        if (kind is not (10 or 11) ||
            !config.Entry("PersonalFbConfig", kind)
                .TryGetProperty(index.ToString(CultureInfo.InvariantCulture), out JsonElement entry))
            throw new GameplayException("个人法象BOSS类型或档位无效。");
        return entry;
    }

    /// <summary>取得龙魂殿真实层配置。</summary>
    /// <param name="config">固定配置。</param><param name="layer">一至六层。</param>
    /// <returns>准确副本配置。</returns>
    internal static JsonElement Soul(GameConfig config, int layer)
    {
        if (!config.Table("DragonSoulFbConfig").TryGetProperty(
                layer.ToString(CultureInfo.InvariantCulture), out JsonElement entry))
            throw new GameplayException("天道龙魂殿层号无效。");
        return entry;
    }

    /// <summary>按配置导航点建立刷新位置，缺位置或不可通行点使用用户确认的最近合法落点规则。</summary>
    /// <param name="config">含网格的配置。</param><param name="instanceId">准确副本。</param>
    /// <param name="sceneId">准确地图。</param><param name="owner">个人主人，公共为零。</param>
    /// <param name="role">个人主人快照，公共地图无需提供。</param>
    /// <returns>不与其他实例共享的刷新规则。</returns>
    internal static IReadOnlyList<MonsterSpawn> Spawns(GameConfig config, int instanceId, int sceneId,
        long owner, RoleInfo? role)
    {
        if (!IsMap(instanceId, sceneId)) return [];
        SceneInfo map = config.GetMap(instanceId, sceneId);
        List<MonsterSpawn> result = [];
        if (instanceId is >= 31701 and <= 31710)
        {
            JsonElement entry = config.Table("DragonGateConfig").GetProperty((instanceId - 31700).ToString());
            foreach (JsonElement point in entry.GetProperty("bossPos").EnumerateArray())
                Add(point.GetProperty("bossId").GetInt32(), point.GetProperty("index").GetInt32(),
                    point.GetProperty("x").GetInt32(), point.GetProperty("y").GetInt32(), 300,
                    $"DragonGateConfig/{instanceId - 31700}/bossPos");
        }
        else if (IsDharmaPublic(instanceId))
        {
            JsonElement entry = config.Table("NewLeadBossConfig").GetProperty("3").EnumerateObject()
                .Select(value => value.Value).Single(value => value.GetProperty("scene")[0][0].GetInt32() == instanceId);
            (int x, int y) = Anchor(map);
            // pos是UI模型偏移，不能作为地图坐标；仅第一层使用已确认实录位置。
            if (instanceId == 403001) (x, y) = (17, 18);
            Add(entry.GetProperty("bossId")[0].GetInt32(), 1, x, y,
                CombatEffectHelper.Number(entry, "refeshTime", 300), "NewLeadBossConfig/3");
        }
        else
        {
            DragonDungeonAttemptInfo? attempt = role?.Game.DragonDungeons.Active;
            if (owner == 0 || role is null || role.ActorId != owner || attempt is null ||
                attempt.InstanceId != instanceId || attempt.SceneId != sceneId || attempt.Completed)
                return [];
            if (attempt.Kind == 73)
            {
                foreach (JsonProperty value in config.Table("DragonSoulFbBossConfig")
                             .GetProperty(attempt.Index.ToString()).EnumerateObject())
                {
                    JsonElement point = value.Value;
                    Add(point.GetProperty("monsterId").GetInt32(), point.GetProperty("index").GetInt32(),
                        point.GetProperty("x").GetInt32(), point.GetProperty("y").GetInt32(), 0,
                        $"DragonSoulFbBossConfig/{attempt.Index}");
                }
            }
            else
            {
                JsonElement entry = Personal(config, attempt.Kind, attempt.Index);
                (int x, int y) = Anchor(map);
                Add(entry.GetProperty("monsterId").GetInt32(), 1, x, y, 0,
                    $"PersonalFbConfig/{attempt.Kind}/{attempt.Index}");
            }
            result.RemoveAll(value => attempt.Killed.Contains(value.Key));
        }
        return result;

        /// <summary>为准确导航点选择独立合法格，不把修正后的坐标声称为原服刷新点。</summary>
        void Add(int monsterId, int index, int x, int y, int seconds, string source)
        {
            (int X, int Y) point = Nearest(map, x, y,
                result.Select(value => (value.X, value.Y)).ToHashSet());
            result.Add(new MonsterSpawn(monsterId, point.X, point.Y, 0)
            {
                Key = $"dragon:{instanceId}:{index}", Source = source,
                SourceKind = "client-navigation-with-local-landing", RespawnSeconds = Math.Max(0, seconds)
            });
        }
    }

    /// <summary>选取地图入口作为本地锚点；无born0时读取区域内明确配置的born点。</summary>
    /// <param name="map">准确地图。</param><returns>待进一步校验的入口锚点。</returns>
    internal static (int X, int Y) Anchor(SceneInfo map)
    {
        if (map.HasDefaultBorn) return (map.BornX, map.BornY);
        if (map.Area.ValueKind == JsonValueKind.Object &&
            map.Area.TryGetProperty("born", out JsonElement born) && born.ValueKind == JsonValueKind.Array)
            foreach (JsonElement point in born.EnumerateArray()
                         .OrderBy(point => CombatEffectHelper.Number(point, "id")))
                if (point.TryGetProperty("posX", out JsonElement x) &&
                    point.TryGetProperty("posY", out JsonElement y) &&
                    x.TryGetInt32(out int px) && y.TryGetInt32(out int py))
                    return (px, py);
        // 没有真实出生点就拒绝，不能以地图中心替代未确认的入口。
        throw new GameplayException("该地图缺少明确的出生点。");
    }

    /// <summary>按距离、横坐标及纵坐标稳定选择最近通行格，不将实体堆在同一格。</summary>
    /// <param name="map">只读网格。</param><param name="x">配置锚点横坐标。</param>
    /// <param name="y">配置锚点纵坐标。</param><param name="occupied">本批已使用格。</param>
    /// <returns>合法落点；无格时明确拒绝进入。</returns>
    internal static (int X, int Y) Nearest(SceneInfo map, int x, int y, HashSet<(int X, int Y)>? occupied = null)
    {
        int bx = Math.Clamp(x, 0, Math.Max(0, map.Columns - 1));
        int by = Math.Clamp(y, 0, Math.Max(0, map.Rows - 1));
        for (int radius = 0; radius < Math.Max(map.Columns, map.Rows); radius++)
        {
            List<(int X, int Y)> ring = [];
            for (int px = Math.Max(0, bx - radius); px <= Math.Min(map.Columns - 1, bx + radius); px++)
                for (int py = Math.Max(0, by - radius); py <= Math.Min(map.Rows - 1, by + radius); py++)
                    if (Math.Max(Math.Abs(px - bx), Math.Abs(py - by)) == radius &&
                        map.IsWalkable(px, py) && (occupied is null || !occupied.Contains((px, py))))
                        ring.Add((px, py));
            if (ring.Count > 0)
                return ring.OrderBy(value => (long)(value.X - bx) * (value.X - bx) +
                        (long)(value.Y - by) * (value.Y - by))
                    .ThenBy(value => value.X).ThenBy(value => value.Y).First();
        }
        throw new GameplayException("目标副本没有可用通行格。");
    }

    /// <summary>按当前有效且未主动关闭的528特权决定两轮奖励，不增加门票或次数扣除。</summary>
    /// <param name="role">角色快照。</param><param name="config">固定配置。</param>
    /// <returns>一轮或两轮。</returns>
    internal static int DharmaRounds(RoleInfo role, GameConfig config) =>
        !role.Game.CancelledSpecialAttributes.Contains(528) &&
        PrivilegeHelper.SpecialAttributes(role, config).GetValueOrDefault(528) > 0 ? 2 : 1;

    /// <summary>只消耗一次法象奖励资格，实际奖励轮数与各特权UI附赠数量同次记录。</summary>
    /// <param name="role">事务候选。</param><param name="config">固定配置。</param>
    /// <param name="consumeCount">高级个人令不扣次数。</param><param name="rounds">一轮或双倍两轮。</param>
    /// <returns>按UI明确数量和实际轮数生成的特权附赠资源。</returns>
    internal static RewardInfo[] ConsumeDharma(RoleInfo role, GameConfig config, bool consumeCount, int rounds)
    {
        if (rounds is not (1 or 2))
            throw new InvalidDataException("法象奖励轮数无效。");
        Dictionary<int, int> special = PrivilegeHelper.SpecialAttributes(role, config);
        RefreshDay(role.Game.DragonDungeons);
        if (consumeCount)
        {
            // 刷新后的日键与计数是同一消费快照，不再跨午夜重复读取当前日期。
            int maximum = checked(CombatEffectHelper.Number(config.Table("BossRewardConfig")
                .GetProperty("7"), "daily", 3) + special.GetValueOrDefault(521));
            if (role.Game.DragonDungeons.DharmaUsed >= maximum)
                throw new GameplayException("今日法象BOSS奖励次数不足。");
            role.Game.DragonDungeons.DharmaUsed++;
        }
        role.Game.DragonDungeons.DharmaRewardRounds =
            checked(role.Game.DragonDungeons.DharmaRewardRounds + rounds);
        // TeQuanConfig的value=1是开关；发放数量读取21227..21229当前UI明确说明。
        return new[] { (Privilege: 287, Attribute: 518), (Privilege: 288, Attribute: 519),
                (Privilege: 289, Attribute: 520) }
            .Where(rule => special.GetValueOrDefault(rule.Attribute) > 0)
            .Select(rule => DharmaPrivilegeReward(rule.Privilege, rounds)).ToArray();
    }

    /// <summary>按准确特权配置及道具UI构建法象附赠，倍数不依赖特权开关字段数值。</summary>
    /// <param name="privilegeId">287送灵符、288送材料、289送仙玉。</param>
    /// <param name="rounds">已经成功获得奖励的轮数。</param><returns>准确资源及数量。</returns>
    internal static RewardInfo DharmaPrivilegeReward(int privilegeId, long rounds) => privilegeId switch
    {
        287 => new RewardInfo(0, 33, checked(100000L * rounds)),
        288 => new RewardInfo(1, 10084, checked(50L * rounds)),
        289 => new RewardInfo(1, 300014, checked(30L * rounds)),
        _ => throw new InvalidDataException("法象附赠特权编号无效。")
    };

    /// <summary>首次激活法象附赠时补齐历史奖励轮数；物品、特权与补发事实由同一候选提交。</summary>
    /// <param name="role">尚未提交的独立候选。</param><param name="config">固定资源配置。</param>
    /// <param name="privilegeId">准确新激活的附赠特权。</param>
    internal static void BackfillDharmaPrivilege(RoleInfo role, GameConfig config, int privilegeId)
    {
        DragonDungeonStateInfo state = role.Game.DragonDungeons;
        if (privilegeId is not (287 or 288 or 289) || !state.DharmaRetroactiveGranted.Add(privilegeId))
            return;
        if (state.DharmaRewardRounds > 0)
            RewardHelper.Apply(role, config, [DharmaPrivilegeReward(privilegeId, state.DharmaRewardRounds)]);
    }

    /// <summary>取得法象UI明确标记必爆的奖励，不把其他地图奖励预览解释为全部必得。</summary>
    /// <param name="config">固定配置。</param><param name="index">当前法象档。</param>
    /// <param name="rounds">用户确认的一次或两次结算。</param><returns>真实必爆资源。</returns>
    internal static RewardInfo[] DharmaRewards(GameConfig config, int index, int rounds) =>
        Dharma(config, index).GetProperty("rewards").EnumerateArray()
            .Where(value => value.TryGetProperty("marker", out JsonElement marker) &&
                marker.GetString() == "bibao")
            .Select(value => new RewardInfo(value.GetProperty("type").GetInt32(),
                value.GetProperty("id").GetInt32(), checked(value.GetProperty("count").GetInt64() * rounds)))
            .ToArray();

    /// <summary>抽取法象未标必爆的候选，明确必爆项已由独立路径发放，不能重复抽取。</summary>
    /// <param name="role">奖励归属。</param><param name="config">固定配置。</param>
    /// <param name="index">法象档位。</param><param name="monsterId">实际击杀模板。</param>
    /// <param name="rounds">独立抽取轮数。</param><returns>非必爆的实际命中资源。</returns>
    internal static RewardInfo[] DharmaRandomRewards(RoleInfo role, GameConfig config, int index,
        int monsterId, int rounds)
    {
        HashSet<(int Type, int Id)> guaranteed = DharmaRewards(config, index, 1)
            .Select(value => (value.Type, value.Id)).ToHashSet();
        List<RewardInfo> result = [];
        for (int round = 0; round < rounds; round++)
            result.AddRange(RollMonsterRewards(role, config, monsterId)
                .Where(value => !guaranteed.Contains((value.Type, value.Id))));
        return result.ToArray();
    }

    /// <summary>按现有本地掉落概率抽取怪物候选；UI预览不额外发奖。</summary>
    /// <param name="role">实际奖励归属角色。</param><param name="config">固定配置。</param>
    /// <param name="monsterId">准确击杀怪物。</param><returns>已抽中的资源，存档成功后才能发布。</returns>
    internal static RewardInfo[] RollMonsterRewards(RoleInfo role, GameConfig config, int monsterId)
    {
        JsonElement monster = config.Entry("MonstersConfig", monsterId);
        if (!monster.TryGetProperty("award", out JsonElement awards)) return [];
        List<RewardInfo> result = [];
        double bonus = role.Game.Attributes.GetValueOrDefault(70) / 10000d + BuffHelper.DropRateBonus(role);
        foreach (JsonElement award in awards.EnumerateArray())
        {
            if (!award.TryGetProperty("type", out JsonElement type) || type.GetInt32() != 1 ||
                !award.TryGetProperty("id", out JsonElement id) ||
                !award.TryGetProperty("count", out JsonElement count))
                continue;
            int itemId = id.GetInt32();
            JsonElement item = config.Entry("ItemConfig", itemId);
            // 本地概率规则：无品阶材料按一阶候选处理，不能因缺字段直接变成必得。
            int rank = CombatEffectHelper.Number(item, "itemRank", 1);
            int quality = CombatEffectHelper.Number(item, "quality");
            long raw = 1000L - (long)rank * quality;
            double permanentBonus =
                PermanentItemRuleHelper.DropRateBonus(role, config, new RewardInfo(1, itemId, count.GetInt64())) +
                OfficeHelper.ArtifactDropBonus(role, config, itemId);
            double chance = Math.Clamp((raw < 0 ? 1 : raw) * (1 + bonus + permanentBonus),
                0, 1000);
            if (Random.Shared.NextDouble() * 1000 < chance)
                result.Add(new RewardInfo(1, itemId, count.GetInt64()));
        }
        return result.ToArray();
    }
}
