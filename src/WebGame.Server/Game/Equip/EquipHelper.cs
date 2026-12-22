using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>主角色常规装备穿脱，只移动同一个物品实例，不直接修改面板。</summary>
internal static class EquipHelper
{
    private static readonly HashSet<int> DragonSoulRateAttributeTypes =
        [2, .. Enumerable.Range(4, 18), 179, 180];

    internal static readonly int[] SupportedPositions =
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 12, 13, 14, 117, 118, 120, 121,
         135, 136, 137, 138, 139, 140, 141, 142, 143, 144, 145, 146,
         .. Enumerable.Range(227, 12), .. Enumerable.Range(632, 6), .. Enumerable.Range(648, 36),
         .. Enumerable.Range(712, 25), .. Enumerable.Range(738, 22), .. Enumerable.Range(780, 7), .. Enumerable.Range(852, 8),
         .. Enumerable.Range(861, 8), .. Enumerable.Range(870, 10), .. Enumerable.Range(928, 10),
         1296, 1297, 1298, 1299, 1300, 1301, 1302, 1303, .. Enumerable.Range(1304, 48),
         1475, 1476, 1477, 1478, 1479, 1480, 1481, 1482, 1483, 1484, 1485,
         1493, 1494, 1495, 1496, 1497, 1498, 1499, 1500, 1501, 1502, 1503, 1504];

    /// <summary>穿上、替换或卸下装备，保留UID及实例属性并校验表现属性门槛；背包满时仍允许等格替换。</summary>
    /// <param name="role">独立候选角色。</param><param name="config">固定客户端配置。</param>
    /// <param name="position">客户端EquipTypeConfig槽位。</param><param name="uid">物品实例；零表示卸下。</param>
    /// <param name="bag">请求来源容器；普通装备为主背包或乾坤袋，星盘槽仅允许专用袋18。</param>
    /// <exception cref="GameplayException">来源或目标容量不合法；调用方须丢弃尚未发布的候选，不能提交部分穿脱。</exception>
    public static void Change(RoleInfo role, GameConfig config, int position, long uid, int bag = 1)
    {
        // 星盘拥有专用袋、堆叠拆分及核心资格规则，仍在当前角色候选中提交。
        if (AstrolabeHelper.IsPosition(position))
        {
            AstrolabeHelper.ChangeEquipment(role, config, position, uid, bag);
            return;
        }
        if (!SupportedPositions.Contains(position))
            throw new GameplayException("该装备部位尚未开放。");
        JsonElement slot = config.Table("EquipTypeConfig").GetProperty(
            position.ToString(CultureInfo.InvariantCulture));
        BagHelper.CheckPropertyLimits(role, slot, config);
        // 入口资格只阻止穿戴；卸下不应因角色条件变化把装备锁在身上。
        int requiredSystem = slot.TryGetProperty("fnopenLimit", out JsonElement open)
            ? open.GetInt32() : position is >= 928 and <= 937 ? 852 : 0;
        if (uid != 0 && requiredSystem > 0 && !role.Game.OpenSystems.Contains(requiredSystem))
            throw new GameplayException("该装备部位的功能入口尚未开放。");
        if (uid != 0 && slot.TryGetProperty("taskLimit", out JsonElement tasks) &&
            !GameplayConditionHelper.TaskLimitsSatisfied(role, config, tasks))
            throw new GameplayException("尚未完成该装备部位的前置任务。");
        if (slot.TryGetProperty("cost", out _) || slot.TryGetProperty("cdLimitLv", out _))
            throw new GameplayException("该部位的解锁或穿脱规则尚未实现。");
        if (bag is not (1 or 8))
            throw new GameplayException("当前只支持从主背包或乾坤袋穿戴装备。");
        ItemInfo? previous = role.Game.Items.SingleOrDefault(item => item.EquipSlot == position);
        if (uid == 0)
        {
            if (previous is null)
                return;
            // 卸装优先尝试当前合法乾坤袋；没有容量或收纳资格时落回主背包。
            ReturnToInventory(role, config, previous, 8);
            return;
        }
        if (previous?.Uid == uid)
            return;
        // 上古圣体缴械只阻止重新穿戴武器；原装备仍可通过卸下分支处理。
        if (uid != 0 && position == 0 && StrongerCombatHelper.Active(role, "disarm"))
            throw new GameplayException("当前处于缴械状态，无法穿戴武器。");
        // 创灭神装必须具备准确传承；卸下始终可用，不能因入口变化把物品锁在槽内。
        if (position is >= 1493 and <= 1504)
            CreationEquipmentHelper.RequirePosition(role, config, position);
        // 龙魂装备的资格来自当前穿戴的觉醒神格，背包中的预览神格不开放该套装备。
        if (position is >= 1475 and <= 1485 && !HasGodhead(role, config))
            throw new GameplayException("请先穿戴天道神格。");
        ItemInfo? incoming = role.Game.Items.SingleOrDefault(item =>
            item.Uid == uid && item.BagType == bag && item.EquipSlot < 0);
        if (incoming is null || incoming.Count != 1 || !BagHelper.IsEquipment(config, incoming.ItemId))
            throw new GameplayException("来源容器中没有对应的单件装备。");
        if (bag == 8 && !BagHelper.CanStoreInUniverse(role, config, incoming.ItemId))
            throw new GameplayException("乾坤袋当前等级不能存放该装备。");
        JsonElement item = BagHelper.ItemConfig(config, incoming.ItemId);
        BagHelper.CheckPropertyLimits(role, item, config);
        if (item.TryGetProperty("cond", out JsonElement conditions))
            GameplayConditionHelper.Require(role, config, conditions);
        JsonElement description = config.Table("ItemDescConfig").GetProperty(
            item.GetProperty("descIndex").GetInt32().ToString(CultureInfo.InvariantCulture));
        if (!description.TryGetProperty("pos", out JsonElement positions) ||
            !positions.EnumerateArray().Any(value => value.GetInt32() == position))
            throw new GameplayException("装备部位不对应。");

        // 穿戴后旧装备优先复用来源容器的原格，避免主包满格阻止乾坤袋装备替换。
        int freed = incoming.Index;
        incoming.EquipSlot = position;
        incoming.Index = -1;
        if (previous is not null)
            ReturnToInventory(role, config, previous, bag, freed);
        GameplayEventHelper.OnEvent(role, config, new GameplayEvent("equip", incoming.ItemId, 1, role.MapId));
    }

    /// <summary>将穿脱装备放入指定容器，满格或乾坤袋不再收纳时回退到主背包。</summary>
    /// <param name="role">装备候选角色。</param><param name="config">固定物品配置。</param>
    /// <param name="item">待放回的唯一穿戴实例。</param><param name="preferredBag">优先容器。</param>
    /// <param name="preferredIndex">替换时来源空格；卸装时为零并寻找首个空格。</param>
    /// <exception cref="GameplayException">乾坤袋不可接收且主背包无空格；保留原已提交状态。</exception>
    private static void ReturnToInventory(RoleInfo role, GameConfig config, ItemInfo item,
        int preferredBag, int preferredIndex = 0)
    {
        int targetBag = preferredBag == 8 && BagHelper.CanStoreInUniverse(role, config, item.ItemId) &&
            BagHelper.CanReceive(role, config, item, 8) ? 8 : 1;
        int index = targetBag == preferredBag && preferredIndex > 0 &&
                    !role.Game.Items.Any(other => other != item && other.EquipSlot < 0 &&
                        other.BagType == targetBag && other.Index == preferredIndex)
            ? preferredIndex
            : BagHelper.FreeIndex(role, targetBag, BagHelper.Capacity(role, config, targetBag));
        item.EquipSlot = -1;
        item.BagType = targetBag;
        item.Index = index;
    }

    /// <summary>从当前穿戴实例重建基础、专属及实例属性，原始组合属性交给唯一属性入口展开。</summary>
    /// <param name="role">候选或已提交角色。</param><param name="config">固定装备配置。</param>
    /// <param name="dragonSoulBaseBonus">本轮全部常驻来源的587值；不使用上轮面板或Buff。</param>
    /// <returns>按装备槽和UID稳定排列的独立属性来源。</returns>
    public static KeyValuePair<int, double>[] GetAttributes(RoleInfo role, GameConfig config,
        double dragonSoulBaseBonus = 0)
    {
        List<KeyValuePair<int, double>> result = [];
        foreach (ItemInfo item in role.Game.Items.Where(item => item.EquipSlot >= 0 &&
                     AstrolabeHelper.IsEffectiveEquipment(role, config, item))
                     .OrderBy(item => item.EquipSlot).ThenBy(item => item.Uid))
        {
            double starMultiplier = CreationEquipmentHelper.StarMultiplier(config, item);
            // 奇遇的baseRateAttr只放大本组真实穿戴装备的基础属性，不影响词条和独立套装来源。
            double flyingSwordMultiplier = FlyingSwordAdventureHelper.EquipmentMultiplier(role, config, item.EquipSlot);
            JsonElement entry = config.Table("EquipConfig").GetProperty(
                item.ItemId.ToString(CultureInfo.InvariantCulture));
            if (entry.TryGetProperty("baseAttr", out JsonElement bases))
            {
                if (!bases.TryGetProperty(role.Job.ToString(CultureInfo.InvariantCulture), out JsonElement source))
                    bases.TryGetProperty("0", out source);
                // 剑甲觉醒和兵道只放大基础来源；盘古按说明放大该件全部属性，不波及其它装备。
                if (source.ValueKind == JsonValueKind.Array)
                    foreach (JsonElement row in source.EnumerateArray())
                    {
                        int type = row.GetProperty("type").GetInt32();
                        // 587只放大确认的固定战斗属性，不影响百分比、特殊属性或自身倍率值。
                        double dragonSoulFactor = item.EquipSlot is >= 1475 and <= 1485
                            && DragonSoulRateAttributeTypes.Contains(type)
                            ? 1 + dragonSoulBaseBonus / 10000d : 1;
                        result.Add(new(type, Math.Truncate(row.GetProperty("value").GetDouble() *
                            PermanentItemRuleHelper.EquipmentMultiplier(role, item.EquipSlot, type) *
                            dragonSoulFactor * starMultiplier * flyingSwordMultiplier)));
                    }
            }
            List<KeyValuePair<int, double>> configuredExclusive = [];
            if (entry.TryGetProperty("exclusiveAttr", out JsonElement extras))
                foreach (string key in new[] { "0", role.Job.ToString(CultureInfo.InvariantCulture) }.Distinct())
                    if (extras.TryGetProperty(key, out JsonElement source))
                        foreach (JsonElement row in source.EnumerateArray())
                        {
                            int type = row.GetProperty("type").GetInt32();
                            double value = Math.Truncate(row.GetProperty("value").GetDouble() *
                                PermanentItemRuleHelper.EquipmentMultiplier(role, item.EquipSlot, type, false) *
                                starMultiplier);
                            configuredExclusive.Add(new(type, value));
                            result.Add(new(type, value));
                        }
            // 装备词条可能存于ItemConfig；生肖的重复镜像只抵扣一次。
            result.AddRange(ConfiguredItemAttributes(role, config, item, starMultiplier, configuredExclusive));
            foreach ((int type, double value) in item.Attributes.OrderBy(pair => pair.Key))
                result.Add(new(type, Math.Truncate(value *
                    PermanentItemRuleHelper.EquipmentMultiplier(role, item.EquipSlot, type, false) *
                    starMultiplier)));
        }
        // 始祖法相只追加最高激活八件档，单件基础属性仍由上面的装备来源贡献。
        result.AddRange(DragonAncestralHelper.Attributes(role, config));
        result.AddRange(EquipSuitHelper.Attributes(role, config));
        result.AddRange(AstrolabeHelper.Attributes(role, config));
        return result.ToArray();
    }

    /// <summary>读取装备物品配置中的专属词条，并抵扣EquipConfig已提供的重复镜像。</summary>
    /// <param name="role">实际穿戴角色。</param><param name="config">固定物品配置。</param>
    /// <param name="item">真实穿戴实例。</param><param name="starMultiplier">当前装备星级倍率。</param>
    /// <param name="duplicates">已从EquipConfig计入的属性行。</param>
    /// <returns>当前职业适用且未重复计算的物品专属属性。</returns>
    private static IEnumerable<KeyValuePair<int, double>> ConfiguredItemAttributes(
        RoleInfo role, GameConfig config, ItemInfo item, double starMultiplier,
        List<KeyValuePair<int, double>> duplicates)
    {
        JsonElement itemConfig = BagHelper.ItemConfig(config, item.ItemId);
        foreach (string field in new[] { "attrs", "addAttr" })
        {
            if (!itemConfig.TryGetProperty(field, out JsonElement attributes) ||
                attributes.ValueKind != JsonValueKind.Object)
                continue;
            foreach (string job in new[] { "0", role.Job.ToString(CultureInfo.InvariantCulture) }.Distinct())
            {
                if (!attributes.TryGetProperty(job, out JsonElement rows) ||
                    rows.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (JsonElement row in rows.EnumerateArray())
                {
                    int type = row.GetProperty("type").GetInt32();
                    double multiplier = PermanentItemRuleHelper.EquipmentMultiplier(
                        role, item.EquipSlot, type, false) * starMultiplier;
                    double value = Math.Truncate(row.GetProperty("value").GetDouble() * multiplier);
                    int duplicate = duplicates.FindIndex(pair => pair.Key == type &&
                        Math.Abs(pair.Value - value) < 0.000001d);
                    if (duplicate >= 0)
                    {
                        duplicates.RemoveAt(duplicate);
                        continue;
                    }
                    yield return new(type, value);
                }
            }
        }
    }

    /// <summary>汇总全部已穿戴装备配置及实例中的587，供统一属性入口计算龙魂加成。</summary>
    /// <param name="role">角色快照。</param><param name="config">固定装备配置。</param>
    /// <returns>装备来源的587常驻值，衣柜、技能及其它常驻来源由调用方另行合计。</returns>
    public static double GetBaseRateBonus(RoleInfo role, GameConfig config) =>
        GetAttributes(role, config).Where(attribute => attribute.Key == 587).Sum(attribute => attribute.Value);

    /// <summary>判断槽10当前装备是否为真实觉醒神格，不以合成次数或当前地图代替穿戴事实。</summary>
    /// <param name="role">角色装备事实。</param><param name="config">固定物品配置。</param>
    /// <returns>当前穿戴ItemDesc12时为真。</returns>
    public static bool HasGodhead(RoleInfo role, GameConfig config)
    {
        ItemInfo? heart = role.Game.Items.SingleOrDefault(item => item.EquipSlot == 10);
        return heart is not null && BagHelper.ItemConfig(config, heart.ItemId)
            .GetProperty("descIndex").GetInt32() == 12;
    }

    /// <summary>取得正在穿戴装备的真实skills来源，卸下即失效，不写入永久已学技能。</summary>
    /// <param name="role">角色快照。</param><param name="config">固定装备表。</param>
    /// <returns>包含主动与被动的准确装备技能。</returns>
    public static int[] SkillIds(RoleInfo role, GameConfig config)
    {
        HashSet<int> result = [];
        foreach (ItemInfo item in role.Game.Items.Where(value => value.EquipSlot >= 0 &&
                     AstrolabeHelper.IsEffectiveEquipment(role, config, value)))
        {
            JsonElement entry = config.Table("EquipConfig").GetProperty(
                item.ItemId.ToString(CultureInfo.InvariantCulture));
            if (entry.TryGetProperty("skills", out JsonElement skills))
                foreach (JsonElement skill in skills.EnumerateArray())
                    result.Add(skill.GetInt32());
        }
        result.UnionWith(EquipSuitHelper.SkillIds(role, config));
        result.UnionWith(AstrolabeHelper.SkillIds(role, config));
        return result.Order().ToArray();
    }

    /// <summary>为装备及其已继承刻印授予的技能定位准确实例；永久已学和成长同号技能不依赖装备。</summary>
    /// <param name="role">施法者当前装备及学习事实。</param><param name="config">固定配置。</param>
    /// <param name="skillId">实际发动技能编号。</param>
    /// <returns>来源装备UID；非装备独占来源返回零。</returns>
    public static long ExclusiveSkillSourceUid(RoleInfo role, GameConfig config, int skillId)
    {
        // 衣柜、成长与永久特权也可授予同号技能，卸装不能撤销这些独立来源产生的效果。
        if (DressHelper.SkillIds(role, config).Contains(skillId) ||
            TitleHelper.SkillIds(role, config).Contains(skillId) ||
            LevelGrowthHelper.SkillIds(role, config).Contains(skillId) ||
            PermanentItemRuleHelper.AdditionalSkillIds(role, config).Contains(skillId) ||
            AstrolabeHelper.SkillIds(role, config).Contains(skillId))
            return 0;
        foreach (RoleSkillInfo skill in role.Game.Skills.Values.Where(value => value.Level > 0))
        {
            JsonElement level = SkillHelper.LevelConfig(config, skill.Index, skill.Level, role.Job, role.Game.SubJob);
            JsonElement ids = default;
            if (!(skill.IsGod > 0 && level.TryGetProperty("godskill", out ids) &&
                ids.ValueKind == JsonValueKind.Array && ids.GetArrayLength() > 0))
                level.TryGetProperty("skill", out ids);
            if (ids.ValueKind == JsonValueKind.Array && ids.EnumerateArray().Any(id => id.GetInt32() == skillId))
                return 0;
        }
        // 同号多件装备以稳定槽位和UID确定来源；刻印也须绑定本次真实穿戴实例。
        foreach (ItemInfo item in role.Game.Items.Where(item => item.EquipSlot >= 0)
                     .OrderBy(item => item.EquipSlot).ThenBy(item => item.Uid))
            if ((config.Entry("EquipConfig", item.ItemId)
                    .TryGetProperty("skills", out JsonElement ids) &&
                ids.EnumerateArray().Any(id => id.GetInt32() == skillId)) ||
                MainlandEngravingHelper.SkillIds(role, config, item.EquipSlot, item.Uid).Contains(skillId))
                return item.Uid;
        return 0;
    }

    /// <summary>复制原始属性行，不在装备模块提前合并百分比或展开组合属性。</summary>
    /// <param name="target">本次独立来源清单。</param><param name="source">准确职业属性数组。</param>
    private static void AppendAttributes(List<KeyValuePair<int, double>> target, JsonElement source)
    {
        if (source.ValueKind == JsonValueKind.Undefined)
            return;
        foreach (JsonElement row in source.EnumerateArray())
            target.Add(new(row.GetProperty("type").GetInt32(), row.GetProperty("value").GetDouble()));
    }
}
