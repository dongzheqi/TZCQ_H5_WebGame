using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>周天星盘的成长、星纹穿戴和已激活套装；永久事实复用角色JSON计数器。</summary>
internal static class AstrolabeHelper
{
    internal const string SuitPrefix = "astrolabe:suit:";
    internal const string ShowPrefix = "equip-suit:show:";

    /// <summary>以物品配置和装备表共同识别星盘专用装备，不按连续编号猜测。</summary>
    /// <param name="config">固定配置。</param><param name="itemId">真实物品编号。</param>
    /// <returns>专用星盘袋装备时为真。</returns>
    internal static bool IsItem(GameConfig config, int itemId) =>
        CombatEffectHelper.Number(BagHelper.ItemConfig(config, itemId), "bagType") == 18 &&
        config.TryEntry("EquipConfig", itemId, out _);

    /// <summary>识别固定客户端八个星宿的四十八个装备槽。</summary>
    /// <param name="position">原生装备部位。</param><returns>星盘部位时为真。</returns>
    internal static bool IsPosition(int position) => position is >= 1304 and <= 1351;

    /// <summary>识别已经按UI实时结算的十二项星盘技能，通用被动不能再次施加镜像效果。</summary>
    /// <param name="skillId">完整技能号。</param><returns>确认为星盘四组三档能力时为真。</returns>
    internal static bool IsCombatSkill(int skillId) =>
        skillId is >= 900001 and <= 900003 or >= 901001 and <= 901003 or
            >= 902001 and <= 902003 or >= 903001 and <= 903003;

    /// <summary>按星宿解锁事实开放槽位；核心穿戴条件另行校验，槽位本身不随卸装关闭。</summary>
    /// <param name="role">角色成长事实。</param><param name="config">固定星宿部位目录。</param>
    /// <param name="position">星盘部位。</param><returns>星宿已经解锁时为真。</returns>
    internal static bool SlotOpen(RoleInfo role, GameConfig config, int position)
    {
        if (!IsPosition(position)) return true;
        return SlotGroups(config).Any(group => group.Positions.Contains(position) &&
            LevelGrowthHelper.Level(role, 230, group.Id) > 0);
    }

    // 星宿槽位目录在进程内固定，缓存每个配置实例的组列表避免每次开放判断重扫整表。
    private static readonly ConditionalWeakTable<GameConfig, List<(int Id, int[] Positions)>> slotGroups = new();

    /// <summary>读取固定星宿配置分组，供单槽判断和整组开放集合复用。</summary>
    /// <param name="config">固定配置。</param>
    /// <returns>星宿成长编号及对应部位数组。</returns>
    private static List<(int Id, int[] Positions)> SlotGroups(GameConfig config) =>
        slotGroups.GetOrAdd(config, cfg => cfg.Table("ZtAstrolabeEquipConfig").EnumerateObject().Select(group => (
            CombatEffectHelper.Number(group.Value, "id"),
            group.Value.GetProperty("equipsPos").EnumerateArray().Select(slot => slot.GetInt32()).ToArray())).ToList());

    /// <summary>一次性收集当前角色已开放的星盘槽位，供差分和属性计算快速判断。</summary>
    /// <param name="role">角色事实。</param><param name="config">固定配置。</param>
    /// <returns>已开放星盘部位集合。</returns>
    internal static HashSet<int> OpenPositions(RoleInfo role, GameConfig config)
    {
        HashSet<int> open = [];
        foreach ((int id, int[] positions) in SlotGroups(config))
        {
            // 星宿成长未解锁时整组槽位不开放。
            if (LevelGrowthHelper.Level(role, 230, id) <= 0)
                continue;
            open.UnionWith(positions);
        }
        return open;
    }

    /// <summary>按当前五件紫品道则资格判断核心能力；非星盘装备保持有效。</summary>
    /// <param name="role">当前穿戴事实。</param><param name="config">固定物品和核心资格。</param>
    /// <param name="item">待计算的穿戴实例。</param><returns>该件当前可以贡献全部能力时为真。</returns>
    internal static bool IsEffectiveEquipment(RoleInfo role, GameConfig config, ItemInfo item) =>
        !IsPosition(item.EquipSlot) || SlotOpen(role, config, item.EquipSlot) &&
        CoreReady(role, config, item.EquipSlot);

    /// <summary>检查核心配置列出的准确前置部位和品阶，普通道则槽直接通过。</summary>
    /// <param name="role">当前角色。</param><param name="config">固定核心配置。</param>
    /// <param name="position">目标部位。</param><returns>前置五件均满足时为真。</returns>
    private static bool CoreReady(RoleInfo role, GameConfig config, int position)
    {
        if (!config.TryEntry("EquipTypeCoreEquipConfig", position, out JsonElement rule))
            return true;
        int rank = CombatEffectHelper.Number(rule, "unlockLv");
        return rule.GetProperty("relatedPos").EnumerateArray().All(slot =>
            role.Game.Items.Any(item => item.EquipSlot == slot.GetInt32() && item.Count == 1 &&
                SlotOpen(role, config, item.EquipSlot) &&
                CombatEffectHelper.Number(BagHelper.ItemConfig(config, item.ItemId), "itemRank") >= rank));
    }

    /// <summary>校验星盘存档与实例归属，不修补旧档、不把非法等级退回零级。</summary>
    /// <param name="role">正在重建的角色。</param><param name="config">固定星盘配置。</param>
    internal static void Validate(RoleInfo role, GameConfig config)
    {
        for (int id = 1; id <= 8; id++)
        {
            if (LevelGrowthHelper.Level(role, 231, id) > 0 && LevelGrowthHelper.Level(role, 230, id) <= 0)
                throw new InvalidDataException("星宿强化缺少对应解锁事实。");
        }
        foreach (ItemInfo item in role.Game.Items.Where(item => IsPosition(item.EquipSlot) || item.BagType == 18))
        {
            if (!IsItem(config, item.ItemId) || item.EquipSlot >= 0 &&
                (!IsPosition(item.EquipSlot) || item.Count != 1))
                throw new InvalidDataException("星盘物品归属或穿戴数量无效。");
            if (item.EquipSlot < 0) continue;
            JsonElement description = config.Table("ItemDescConfig").GetProperty(
                BagHelper.ItemConfig(config, item.ItemId).GetProperty("descIndex").GetInt32()
                    .ToString(CultureInfo.InvariantCulture));
            if (!description.GetProperty("pos").EnumerateArray().Any(slot => slot.GetInt32() == item.EquipSlot))
                throw new InvalidDataException("星盘穿戴实例与真实槽位不对应。");
        }
        // 激活档位必须可由当前固定配置解释；掉装与核心失效只暂停贡献，不判为坏档。
        _ = States(role, config).ToArray();
        foreach (var pair in role.Game.Counters.Where(pair => pair.Key.StartsWith(ShowPrefix, StringComparison.Ordinal)))
            if (pair.Value != 1 || !int.TryParse(pair.Key.AsSpan(ShowPrefix.Length), out int log) ||
                !IsShowLogValid(role, config, log))
                throw new InvalidDataException("套装展示日志无效。");
        int viewed = role.Game.Counters.GetValueOrDefault("astrolabe:gift-view");
        if (viewed < 0 || (viewed & ~GiftViewMask(config)) != 0)
            throw new InvalidDataException("星盘礼包查看位图无效。");
    }

    /// <summary>按固定礼包编号构造原生查看位图，编号直接作为左移位数。</summary>
    /// <param name="config">当前礼包目录。</param><returns>允许保存的全部查看位。</returns>
    internal static int GiftViewMask(GameConfig config)
    {
        int allowed = 0;
        foreach (var gift in config.Table("ZhouTianXingPanGiftConfig").EnumerateObject())
        {
            int id = int.Parse(gift.Name, CultureInfo.InvariantCulture);
            if (id is < 1 or > 30) throw new InvalidDataException("星盘礼包查看位超出原生整数范围。");
            // 固定bitMask按id直接左移；配置1、2、3对应2、4、8。
            allowed |= 1 << id;
        }
        return allowed;
    }

    /// <summary>验证四条成长线的真实前置，零级预览不能代替已解锁事实。</summary>
    /// <param name="role">独立候选角色。</param><param name="config">固定成长配置。</param>
    /// <param name="type">230至233。</param><param name="id">星宿或主分支。</param>
    /// <param name="costType">原生成本类型，仅cost1有效。</param>
    internal static void RequireGrowth(RoleInfo role, GameConfig config, int type, int id, int costType)
    {
        if (costType != 1 || type is < 230 or > 233 ||
            (type is 230 or 231 ? id is < 1 or > 8 : id != 1))
            throw new GameplayException("星盘成长分支或消耗方式无效。");
        if (type == 231 && LevelGrowthHelper.Level(role, 230, id) <= 0)
            throw new GameplayException("请先解锁对应星宿。");
        if (type is 232 or 233 && LevelGrowthHelper.Level(role, 230, 1) <= 0)
            throw new GameplayException("请先解锁破军星宿。");
        if (type != 230) return;
        JsonElement branches = LevelGrowthHelper.Branches(config, 230);
        bool free = branches.GetProperty(id.ToString(CultureInfo.InvariantCulture))
            .GetProperty("0").GetProperty("cost1").GetArrayLength() == 0;
        // 固定客户端按同成本类别寻找前一星；付费支线不额外要求免费支线全部完成。
        for (int previous = id - 1; previous >= 1; previous--)
            if ((branches.GetProperty(previous.ToString(CultureInfo.InvariantCulture))
                    .GetProperty("0").GetProperty("cost1").GetArrayLength() == 0) == free)
            {
                if (LevelGrowthHelper.Level(role, 230, previous) <= 0)
                    throw new GameplayException("请先解锁同类别的上一星宿。");
                break;
            }
    }

    /// <summary>在候选内完成星纹穿脱，堆叠来源只取一件并为拆出的穿戴件分配新UID。</summary>
    /// <param name="role">失败整体丢弃的候选。</param><param name="config">固定配置。</param>
    /// <param name="position">准确星宿槽位。</param><param name="uid">来源UID，零表示卸装。</param>
    /// <param name="bag">原生来源容器，只接受星盘袋18。</param>
    internal static void ChangeEquipment(RoleInfo role, GameConfig config, int position, long uid, int bag)
    {
        if (!IsPosition(position) || bag != 18)
            throw new GameplayException("星盘装备部位或来源容器无效。");
        ItemInfo? previous = role.Game.Items.SingleOrDefault(item => item.EquipSlot == position);
        if (uid == 0)
        {
            if (previous is not null) ReturnEquipment(role, config, previous);
            return;
        }
        if (previous?.Uid == uid) return;
        if (!role.Game.OpenSystems.Contains(1031) ||
            !SlotOpen(role, config, position) || !CoreReady(role, config, position))
            throw new GameplayException("该星宿未解锁，或核心所需的五件紫品星纹尚未齐全。");
        ItemInfo incoming = role.Game.Items.SingleOrDefault(item => item.Uid == uid &&
            item.BagType == 18 && item.EquipSlot < 0)
            ?? throw new GameplayException("星盘袋中没有对应装备。");
        if (!IsItem(config, incoming.ItemId) || incoming.Count <= 0)
            throw new GameplayException("来源不是有效的星盘装备。");
        JsonElement entry = BagHelper.ItemConfig(config, incoming.ItemId);
        JsonElement description = config.Table("ItemDescConfig").GetProperty(
            entry.GetProperty("descIndex").GetInt32().ToString(CultureInfo.InvariantCulture));
        if (!description.GetProperty("pos").EnumerateArray().Any(slot => slot.GetInt32() == position))
            throw new GameplayException("星纹与星宿装备部位不对应。");
        BagHelper.CheckPropertyLimits(role, entry, config);
        if (entry.TryGetProperty("cond", out JsonElement conditions))
            GameplayConditionHelper.Require(role, config, conditions);
        // 整件穿戴保留UID；堆叠穿戴保留来源堆并为取出的单件创建准确实例。
        if (incoming.Count > 1)
        {
            ItemInfo worn = incoming.Clone();
            worn.Uid = BagHelper.AllocateUid(role);
            worn.Count = 1;
            incoming.Count--;
            incoming = worn;
            role.Game.Items.Add(worn);
        }
        incoming.EquipSlot = position;
        incoming.Index = -1;
        if (previous is not null) ReturnEquipment(role, config, previous);
        GameplayEventHelper.OnEvent(role, config, new GameplayEvent("equip", incoming.ItemId, 1, role.MapId));
    }

    /// <summary>卸装回专用袋，优先并入同实例状态的堆；没有空位时保留已提交穿戴。</summary>
    /// <param name="role">独立候选。</param><param name="config">固定容量与堆叠规则。</param>
    /// <param name="item">待卸下的一件装备。</param>
    private static void ReturnEquipment(RoleInfo role, GameConfig config, ItemInfo item)
    {
        int overlay = BagHelper.Overlay(config, item.ItemId);
        ItemInfo? stack = role.Game.Items.Where(other => other != item && other.BagType == 18 &&
            other.EquipSlot < 0 && other.Count < overlay && BagHelper.CanStack(config, other, item))
            .OrderBy(other => other.Index).FirstOrDefault();
        if (stack is not null)
        {
            stack.Count++;
            role.Game.Items.Remove(item);
            return;
        }
        int index = BagHelper.FreeIndex(role, 18, BagHelper.Capacity(role, config, 18));
        item.EquipSlot = -1;
        item.BagType = 18;
        item.Index = index;
    }

    /// <summary>读取固定套装准确档位，拒绝客户端伪造档位或件数。</summary>
    /// <param name="config">固定套装配置。</param><param name="id">106至117。</param>
    /// <param name="level">真实品阶。</param><param name="point">3、6或12件。</param>
    /// <returns>准确配置行。</returns>
    private static JsonElement Suit(GameConfig config, int id, int level, int point)
    {
        if (id is < 106 or > 117 ||
            !config.TryEntry("EquipTypeSuitLevelConfig", id, out var levels) ||
            !levels.TryGetProperty(level.ToString(CultureInfo.InvariantCulture), out var points) ||
            !points.TryGetProperty(point.ToString(CultureInfo.InvariantCulture), out var rule))
            throw new GameplayException("星盘套装档位不存在。");
        return rule;
    }

    /// <summary>使用客户端准确公式构造展示日志编号。</summary>
    /// <param name="id">套装编号。</param><param name="level">品阶。</param><param name="point">件数。</param>
    /// <returns>可由原生int表示的日志号。</returns>
    internal static int ShowId(int id, int level, int point) => checked(id * 1000000 + point * 1000 + level);

    /// <summary>保存套装展示确认，只允许固定档位，且星盘必须已有对应激活事实。</summary>
    /// <param name="role">候选角色。</param><param name="config">固定套装表。</param>
    /// <param name="log">客户端套装日志号。</param><param name="state">零或一。</param>
    internal static void SetShowLog(RoleInfo role, GameConfig config, int log, int state)
    {
        if (state is not (0 or 1) || !IsShowLogValid(role, config, log))
            throw new GameplayException("套装展示确认参数或激活事实无效。");
        string key = ShowPrefix + log.ToString(CultureInfo.InvariantCulture);
        if (state == 0) role.Game.Counters.Remove(key);
        else role.Game.Counters[key] = 1;
    }

    /// <summary>只读核对展示日志的准确配置，星盘套装另须具备已保存激活事实。</summary>
    /// <param name="role">角色激活事实。</param><param name="config">固定套装档位。</param>
    /// <param name="log">客户端公式生成的日志号。</param><returns>日志可被当前配置解释时为真。</returns>
    private static bool IsShowLogValid(RoleInfo role, GameConfig config, int log)
    {
        if (log <= 0) return false;
        int id = log / 1000000, point = log % 1000000 / 1000, level = log % 1000;
        return config.TryEntry("EquipTypeSuitLevelConfig", id, out var levels) &&
            levels.TryGetProperty(level.ToString(CultureInfo.InvariantCulture), out var points) &&
            points.TryGetProperty(point.ToString(CultureInfo.InvariantCulture), out _) &&
            (id is < 106 or > 117 ||
             role.Game.Counters.GetValueOrDefault(SuitPrefix + log.ToString(CultureInfo.InvariantCulture)) == 1);
    }

    /// <summary>从当前有效装备判断套装件数；核心资格失效时不参与任何套装门槛。</summary>
    /// <param name="role">当前穿戴事实。</param><param name="config">固定套装配置。</param>
    /// <param name="rule">准确档位。</param><returns>有效件数满足时为真。</returns>
    private static bool Meets(RoleInfo role, GameConfig config, JsonElement rule)
    {
        int id = CombatEffectHelper.Number(rule, "id"), rank = CombatEffectHelper.Number(rule, "level");
        int[] positions = config.Entry("EquipTypeSuitConfig", id)
            .GetProperty("range").EnumerateArray().Select(slot => slot.GetInt32()).ToArray();
        return role.Game.Items.Count(item => positions.Contains(item.EquipSlot) &&
            IsEffectiveEquipment(role, config, item) &&
            CombatEffectHelper.Number(BagHelper.ItemConfig(config, item.ItemId), "itemRank") >= rank) >=
            CombatEffectHelper.Number(rule, "point");
    }

    /// <summary>激活事实只写一次；掉装暂停贡献，保留激活与已看展示事实。</summary>
    /// <param name="role">候选角色。</param><param name="config">固定套装配置。</param>
    /// <param name="id">套装编号。</param><param name="level">品阶。</param><param name="point">件数。</param>
    internal static void Activate(RoleInfo role, GameConfig config, int id, int level, int point)
    {
        JsonElement rule = Suit(config, id, level, point);
        string key = SuitPrefix + ShowId(id, level, point).ToString(CultureInfo.InvariantCulture);
        if (role.Game.Counters.GetValueOrDefault(key) == 1) return;
        if (!role.Game.OpenSystems.Contains(1031) || !Meets(role, config, rule))
            throw new GameplayException("当前有效星纹尚未满足该套装品阶和件数。");
        role.Game.Counters[key] = 1;
    }

    /// <summary>枚举永久激活事实，顺序与客户端三int结构一致。</summary>
    /// <param name="role">角色存档。</param><param name="config">固定档位。</param>
    /// <returns>套装编号、品阶与件数。</returns>
    internal static IEnumerable<(int Id, int Level, int Point)> States(RoleInfo role, GameConfig config)
    {
        foreach (var pair in role.Game.Counters.Where(pair => pair.Key.StartsWith(SuitPrefix, StringComparison.Ordinal))
                     .OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (pair.Value != 1 || !int.TryParse(pair.Key.AsSpan(SuitPrefix.Length), out int log))
                throw new InvalidDataException("星盘套装激活事实无效。");
            int id = log / 1000000, point = log % 1000000 / 1000, level = log % 1000;
            _ = Suit(config, id, level, point);
            yield return (id, level, point);
        }
    }

    /// <summary>同套装同件数仅取当前满足的最高已激活档，不累加历史低档。</summary>
    /// <param name="role">角色真实事实。</param><param name="config">固定套装配置。</param>
    /// <returns>可贡献属性与技能的当前档位。</returns>
    private static IEnumerable<JsonElement> Active(RoleInfo role, GameConfig config) =>
        States(role, config).Select(state => Suit(config, state.Id, state.Level, state.Point))
            .Where(rule => Meets(role, config, rule))
            .GroupBy(rule => (CombatEffectHelper.Number(rule, "id"), CombatEffectHelper.Number(rule, "point")))
            .Select(group => group.OrderByDescending(rule => CombatEffectHelper.Number(rule, "level")).First());

    /// <summary>汇总星纹UI基础、attrs/addAttr及套装属性；失效核心整件暂停贡献。</summary>
    /// <param name="role">当前穿戴事实。</param><param name="config">固定物品与套装表。</param>
    /// <returns>待统一面板计算的独立属性行。</returns>
    internal static IEnumerable<KeyValuePair<int, double>> Attributes(RoleInfo role, GameConfig config)
    {
        foreach (ItemInfo item in role.Game.Items.Where(item => IsPosition(item.EquipSlot) &&
                     IsEffectiveEquipment(role, config, item)).OrderBy(item => item.EquipSlot))
        {
            foreach (var attribute in BaseAttributes(config, item))
                yield return attribute;
            JsonElement entry = BagHelper.ItemConfig(config, item.ItemId);
            foreach (string field in new[] { "attrs", "addAttr" })
                if (entry.TryGetProperty(field, out JsonElement attributes))
                    foreach (string job in new[] { "0", role.Job.ToString(CultureInfo.InvariantCulture) }.Distinct())
                        if (attributes.TryGetProperty(job, out JsonElement rows))
                            foreach (JsonElement row in rows.EnumerateArray())
                                yield return new(CombatEffectHelper.Number(row, "type"), row.GetProperty("value").GetDouble());
        }
        foreach (JsonElement rule in Active(role, config))
            foreach (var attribute in LevelGrowthHelper.Attributes(role, rule))
                yield return attribute;
    }

    /// <summary>恢复固定36件物品UI明确列出的基础属性；不向原始EquipConfig注入或猜测其它装备。</summary>
    /// <param name="config">固定物品目录。</param><param name="item">真实星纹或核心。</param>
    /// <returns>UI三攻、双防和生命的原始固定行。</returns>
    private static IEnumerable<KeyValuePair<int, double>> BaseAttributes(GameConfig config, ItemInfo item)
    {
        int rank = CombatEffectHelper.Number(BagHelper.ItemConfig(config, item.ItemId), "itemRank");
        if (rank is < 1 or > 6 || item.ItemId is < 450001 or > 450056 ||
            item.ItemId % 10 != rank || (item.ItemId - 450000) / 10 is < 0 or > 5)
            throw new InvalidDataException("星纹基础属性超出本轮已核对的固定36件UI目录。");
        // EquipConfig只有id；以下逐档值来自ItemConfig.desc，五道则同档同值，核心另列。
        bool core = item.ItemId is >= 450051 and <= 450056;
        long[] attacks = core ? [80000, 160000, 320000, 800000, 1920000, 3840000] :
            [50000, 100000, 200000, 500000, 1200000, 2400000];
        long[] defenses = core ? [40000, 80000, 160000, 400000, 960000, 1920000] :
            [25000, 50000, 100000, 250000, 600000, 1200000];
        long[] health = core ? [3200000, 6400000, 12800000, 32000000, 76800000, 153600000] :
            [2000000, 4000000, 8000000, 20000000, 48000000, 96000000];
        for (int type = 4; type <= 9; type++) yield return new(type, attacks[rank - 1]);
        for (int type = 10; type <= 13; type++) yield return new(type, defenses[rank - 1]);
        yield return new(2, health[rank - 1]);
    }

    /// <summary>返回当前满足并已激活套装的真实技能，卸装后立即停止贡献。</summary>
    /// <param name="role">角色事实。</param><param name="config">固定套装配置。</param>
    /// <returns>去重后的十二种候选被动技能。</returns>
    internal static int[] SkillIds(RoleInfo role, GameConfig config) =>
        Active(role, config).Where(rule => rule.TryGetProperty("skills", out _))
            .SelectMany(rule => rule.GetProperty("skills").EnumerateArray())
            .Select(skill => skill.GetInt32()).Distinct().Order().ToArray();

    /// <summary>实时按UI结算低血及控制四种能力，不制造旧配置中反向目标的临时效果。</summary>
    /// <param name="source">实际玩家攻击者，怪物攻击时为空。</param><param name="target">玩家受击者，怪物受击时为空。</param>
    /// <param name="config">固定配置。</param><param name="targetHp">命中前实际生命。</param>
    /// <param name="targetHpMax">实际生命上限。</param><param name="targetControlled">本击前目标真实受控状态。</param>
    /// <returns>应作用于本次全部伤害的独立倍率。</returns>
    internal static decimal DamageMultiplier(RoleInfo? source, RoleInfo? target, GameConfig config,
        decimal targetHp, decimal targetHpMax, bool targetControlled)
    {
        int[] attack = source is null ? [] : SkillIds(source, config);
        int[] defend = target is null ? [] : SkillIds(target, config);
        decimal result = 1;
        if (targetHpMax > 0 && targetHp * 10 < targetHpMax * 3)
        {
            result *= 1 + Bonus(attack, 901000);
            result *= 1 - Bonus(defend, 900000);
        }
        if (targetControlled)
        {
            result *= 1 + Bonus(attack, 903000);
            result *= 1 - Bonus(defend, 902000);
        }
        return result;
    }

    /// <summary>准确三阶技能分别对应20%、30%、40%；同组只使用最高档。</summary>
    /// <param name="skills">当前有效套装技能。</param><param name="prefix">准确技能前缀。</param>
    /// <returns>零或UI明确的比例。</returns>
    private static decimal Bonus(IEnumerable<int> skills, int prefix) =>
        skills.Where(skill => skill > prefix && skill <= prefix + 3)
            .Select(skill => (skill - prefix + 1) / 10m).DefaultIfEmpty(0).Max();
}
