using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>维护装扮衣柜、属性来源、授予技能、到期及成长事件。</summary>
internal static partial class DressHelper
{
    /// <summary>按统一实例状态移除过期条目并同步独立限时属性贡献。</summary>
    /// <param name="role">候选或已提交角色。</param><param name="config">固定配置。</param>
    public static void Refresh(RoleInfo role, GameConfig config)
    {
        DressStateInfo state = role.Game.Dress;
        AppearanceConfigCache cache = AppearanceConfigCache.For(config);
        Prune(role);
        foreach (int id in state.Activated.Keys)
        {
            if (!cache.Dresses.TryGetValue(id, out JsonElement entry))
                throw new InvalidDataException($"角色持有未配置的装扮 {id}。");
            _ = AppearanceConfigHelper.Level(config, false, id, state.Activated[id].Level);
            if (!state.Growth.TryGetValue(id, out Dictionary<int, AppearanceGrowthInfo>? growth))
                state.Growth[id] = growth = [];
            AppearanceConfigHelper.InitializeGrowth(config, entry, growth);
        }
        AppearanceConfigHelper.SynchronizeBuffs(role, "dress", TemporarySources(role, config));
        state.Validate();
    }

    /// <summary>移除到期装扮并清理已失效幻化位置，不触碰永久获得和成长事实。</summary>
    /// <param name="role">当前候选。</param><returns>持有事实或外观状态有变化。</returns>
    public static bool Prune(RoleInfo role)
    {
        DressStateInfo state = role.Game.Dress;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        int[] expired = state.Activated.Where(pair => pair.Value.ExpiresAt > 0 &&
            pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToArray();
        bool changed = expired.Length > 0;
        foreach (int id in expired)
        {
            state.Activated.Remove(id);
            state.PermanentActivatedIds.Remove(id);
            foreach (int position in state.WornByPosition.Where(pair => pair.Value == id)
                         .Select(pair => pair.Key).ToArray())
                state.WornByPosition.Remove(position);
        }
        foreach (int position in state.WornByPosition.Where(pair => !state.Activated.ContainsKey(pair.Value))
                     .Select(pair => pair.Key).ToArray())
        {
            state.WornByPosition.Remove(position);
            changed = true;
        }
        return changed;
    }

    /// <summary>收集当前激活衣柜属性与已兑换成长，不按是否幻化筛选永久属性。</summary>
    /// <param name="role">角色快照。</param><param name="config">固定配置。</param>
    /// <returns>独立原始属性行，百分比来源仍保留单项边界。</returns>
    public static KeyValuePair<int, double>[] GetAttributes(RoleInfo role, GameConfig config)
    {
        AppearanceConfigCache cache = AppearanceConfigCache.For(config);
        List<KeyValuePair<int, double>> result = [];
        foreach (int id in role.Game.Dress.PermanentActivatedIds.Order())
        {
            if (!role.Game.Dress.Activated.TryGetValue(id, out AppearanceActivationInfo? activation) ||
                !cache.Dresses.TryGetValue(id, out JsonElement entry))
                continue;
            JsonElement level = AppearanceConfigHelper.Level(config, false, id, activation.Level);
            if (!DragonGrowthHelper.IsPetMirror(config, id))
                result.AddRange(AppearanceConfigHelper.Attributes(role, entry, level));
            result.AddRange(AppearanceConfigHelper.GrowthAttributes(role, config, entry,
                role.Game.Dress.Growth.GetValueOrDefault(id)));
            result.AddRange(CollectionAttributes(role, config, entry));
        }
        result.AddRange(SuitAttributes(role, config, true));
        return result.ToArray();
    }

    /// <summary>提供限时激活外观的原始属性，最终由标准Buff层按绝对期限应用。</summary>
    /// <param name="role">角色快照。</param><param name="config">固定配置。</param>
    /// <returns>限时属性来源；不含永久项目和当前幻化状态。</returns>
    public static KeyValuePair<int, double>[] GetTemporaryAttributes(RoleInfo role, GameConfig config) =>
        TemporarySources(role, config).SelectMany(source => source.Attributes).ToArray();

    /// <summary>从当前有效衣柜与独立等级重建限时属性来源。</summary>
    /// <param name="role">角色快照。</param><param name="config">固定配置。</param>
    /// <returns>来源键、准确ID、到期秒和原始属性。</returns>
    private static IEnumerable<(string Key, int Id, long ExpiresAt, KeyValuePair<int, double>[] Attributes)>
        TemporarySources(RoleInfo role, GameConfig config)
    {
        AppearanceConfigCache cache = AppearanceConfigCache.For(config);
        foreach ((int id, AppearanceActivationInfo activation) in role.Game.Dress.Activated
                     .Where(pair => pair.Value.ExpiresAt > 0)
                     .OrderBy(pair => pair.Key))
        {
            if (!cache.Dresses.TryGetValue(id, out JsonElement entry))
                continue;
            JsonElement level = AppearanceConfigHelper.Level(config, false, id, activation.Level);
            List<KeyValuePair<int, double>> attributes =
                [.. AppearanceConfigHelper.Attributes(role, entry, level)];
            attributes.AddRange(AppearanceConfigHelper.GrowthAttributes(role, config, entry,
                role.Game.Dress.Growth.GetValueOrDefault(id)));
            attributes.AddRange(CollectionAttributes(role, config, entry));
            yield return ("base", id, activation.ExpiresAt, attributes.ToArray());
        }
        foreach (var source in TemporarySuitSources(role, config, false))
            yield return source;
    }

    /// <summary>将限时来源转换为标准Buff事实，保证过期及换装时仅删除本模块自身键。</summary>
    /// <param name="role">候选角色。</param><param name="config">固定配置。</param>
    public static void SynchronizeBuffs(RoleInfo role, GameConfig config) =>
        AppearanceConfigHelper.SynchronizeBuffs(role, "dress", TemporarySources(role, config));

    /// <summary>当前时刻是否持有准确激活装扮。</summary>
    /// <param name="role">角色快照。</param><param name="id">配置编号。</param>
    /// <returns>持有有效永久或限时激活时为true。</returns>
    public static bool IsActive(RoleInfo role, int id) =>
        role.Game.Dress.Activated.TryGetValue(id, out AppearanceActivationInfo? activation) &&
        (activation.ExpiresAt == 0 || activation.ExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    /// <summary>从当前有效衣柜生成准确授予技能，激活即生效，不要求外观穿戴。</summary>
    /// <param name="role">角色。</param><param name="config">固定配置。</param>
    /// <returns>去重排序的准确技能编号。</returns>
    public static int[] SkillIds(RoleInfo role, GameConfig config)
    {
        HashSet<int> result = [];
        AppearanceConfigCache cache = AppearanceConfigCache.For(config);
        foreach ((int id, AppearanceActivationInfo activation) in role.Game.Dress.Activated)
        {
            if (!IsActive(role, id) || !cache.Dresses.TryGetValue(id, out JsonElement entry))
                continue;
            JsonElement level = AppearanceConfigHelper.Level(config, false, id, activation.Level);
            JsonElement source = level.ValueKind == JsonValueKind.Object &&
                level.TryGetProperty("skillId", out _) ? level : entry;
            foreach (int skillId in AppearanceConfigHelper.Skills(role, source))
                if (config.Table("SkillsConfig").TryGetProperty(
                        skillId.ToString(CultureInfo.InvariantCulture), out _))
                    result.Add(skillId);
                else
                    throw new InvalidDataException($"装扮 {id} 引用了不存在的技能 {skillId}。");
        }
        return result.Order().ToArray();
    }

    /// <summary>将已激活位置映射到场景外观属性，不用衣柜未穿戴项目覆盖基础装备。</summary>
    /// <param name="role">角色。</param><param name="config">固定外观配置。</param>
    /// <returns>客户端Appearance type/value行。</returns>
    public static KeyValuePair<int, double>[] GetAppearance(RoleInfo role, GameConfig config)
    {
        AppearanceConfigCache cache = AppearanceConfigCache.For(config);
        return role.Game.Dress.WornByPosition.OrderBy(pair => pair.Key)
            .Where(pair => IsActive(role, pair.Value) && cache.Dresses.ContainsKey(pair.Value))
            .Select(pair => new KeyValuePair<int, double>(AppearanceType(pair.Key),
                AppearanceConfigHelper.Int(cache.Dresses[pair.Value], "appearanceId")))
            .Where(pair => pair.Key > 0 && pair.Value > 0).ToArray();
    }

    /// <summary>映射已有SubRoles appearance字段；未确认的装扮类别不伪造属性编号。</summary>
    /// <param name="position">ZhuangBanId.pos。</param><returns>客户端实体字段，零表示未支持表现。</returns>
    private static int AppearanceType(int position) => position switch
    {
        1 => 17, 2 => 18, 3 => 20, 6 => 140, 9 => 134, 15 => 149,
        10 => 151, 11 => 153, 13 => 159, 14 => 151, 17 => 192, 19 => 194, _ => 0
    };

    /// <summary>从已发放外观物品的权威ID激活；候选中原子扣除一种配置指定材料。</summary>
    /// <param name="role">独立候选。</param><param name="config">固定配置。</param>
    /// <param name="item">外层已经扣除的准确道具配置。</param><param name="count">使用数量。</param>
    public static void UseConsumedItem(RoleInfo role, GameConfig config, JsonElement item, int count)
    {
        int itemId = item.GetProperty("id").GetInt32();
        if (count != 1 || !AppearanceConfigCache.For(config).Items.TryGetValue(itemId, out var mapping) || mapping.Title)
            throw new GameplayException("该物品的装扮入口参数无效，物品已保留。");
        Activate(role, config, mapping.Id, itemId, true);
    }

    /// <summary>验证配置、扣除可选材料并记录一次唯一激活，限时按真实道具期限授予。</summary>
    /// <param name="role">独立候选。</param><param name="config">固定配置。</param>
    /// <param name="id">装扮编号。</param><param name="sourceItemId">0表示界面直接激活。</param>
    /// <param name="sourceConsumed">仅物品入口已经原子扣除来源时为true。</param>
    public static void Activate(RoleInfo role, GameConfig config, int id, int sourceItemId = 0,
        bool sourceConsumed = false)
    {
        AppearanceConfigCache cache = AppearanceConfigCache.For(config);
        if (!cache.Dresses.TryGetValue(id, out JsonElement entry))
            throw new GameplayException("装扮配置不存在。");
        // 六种UR只允许本轮实际选中的奇遇提供来源，不能通过无材料C44请求免费取得。
        if (id is >= 790 and <= 795 && !FlyingSwordAdventureHelper.Has(role, id - 720))
            throw new GameplayException("请先在本轮飞剑奇遇中选中对应幻化。");
        AppearanceConfigHelper.Check(role, config, entry);
        if (IsActive(role, id) && role.Game.Dress.Activated[id].ExpiresAt == 0)
            throw new DuplicateItemException();
        RewardInfo? cost = !sourceConsumed && entry.TryGetProperty("cost", out JsonElement costs)
            ? AppearanceConfigHelper.ChooseCost(role, costs) : null;
        if (!sourceConsumed && cost is null)
            RequireEquipmentSuit(role, config, entry);
        if (sourceItemId == 0 && cost is not null)
            sourceItemId = cost.Id;
        JsonElement item = sourceItemId > 0 ? BagHelper.ItemConfig(config, sourceItemId) : default;
        // 界面cost本身是权威消耗关系；旧外观材料可能没有useArg，不能据此拒绝界面激活。
        if (sourceConsumed && sourceItemId > 0 && (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("useArg", out JsonElement useArg) ||
            AppearanceConfigHelper.Int(useArg, "id") != id))
            throw new GameplayException("物品与装扮编号不匹配。");
        int duration = AppearanceConfigHelper.Duration(item, entry);
        if (cost is not null)
            RewardHelper.Consume(role, config, [cost]);
        bool first = AppearanceConfigHelper.Activate(role.Game.Dress.Activated,
            role.Game.Dress.PermanentActivatedIds, role.Game.Dress.AcquiredIds, id, duration);
        if (!role.Game.Dress.Growth.TryGetValue(id, out Dictionary<int, AppearanceGrowthInfo>? growth))
            role.Game.Dress.Growth[id] = growth = [];
        AppearanceConfigHelper.InitializeGrowth(config, entry, growth);
        if (first)
            GameplayEventHelper.OnEvent(role, config, new GameplayEvent("dress-acquire", id, 1, role.MapId));
        if (AppearanceConfigHelper.Int(entry, "autowear") > 0)
            Wear(role, config, id);
        Refresh(role, config);
    }

    /// <summary>升星至真实下一等级，当前等级配置价款与等级属性同次提交。</summary>
    /// <param name="role">候选角色。</param><param name="config">固定配置。</param><param name="id">装扮编号。</param>
    public static void LevelUp(RoleInfo role, GameConfig config, int id)
    {
        if (!IsActive(role, id) || !AppearanceConfigCache.For(config).Dresses.TryGetValue(id, out _))
            throw new GameplayException("装扮未激活或配置不存在。");
        AppearanceActivationInfo activation = role.Game.Dress.Activated[id];
        JsonElement rules = config.Table("ZhuangBanLevelUp");
        if (!rules.TryGetProperty(id.ToString(CultureInfo.InvariantCulture), out JsonElement rows) ||
            !rows.TryGetProperty(activation.Level.ToString(CultureInfo.InvariantCulture), out JsonElement current) ||
            !rows.TryGetProperty((activation.Level + 1).ToString(CultureInfo.InvariantCulture), out _))
            throw new GameplayException("该装扮已经达到最高等级。");
        if (!current.TryGetProperty("cost", out JsonElement costs))
            throw new GameplayException("装扮升级材料配置缺失。");
        RewardHelper.Consume(role, config, [AppearanceConfigHelper.ChooseCost(role, costs)]);
        activation.Level++;
        Refresh(role, config);
    }

    /// <summary>记录真实装扮获取事件，按配置的TaskTemplate门类更新成长进度。</summary>
    /// <param name="role">同事务候选。</param><param name="config">固定配置。</param>
    /// <param name="gameEvent">权威玩法事件。</param>
    public static void OnEvent(RoleInfo role, GameConfig config, GameplayEvent gameEvent)
    {
        if (gameEvent.Count <= 0)
            return;
        AppearanceConfigCache cache = AppearanceConfigCache.For(config);
        foreach (int id in role.Game.Dress.Activated.Keys.Order())
        {
            if (!cache.Dresses.TryGetValue(id, out JsonElement entry) ||
                !role.Game.Dress.Growth.TryGetValue(id, out Dictionary<int, AppearanceGrowthInfo>? growth))
                continue;
            if (IsActive(role, id))
                AppearanceGrowthHelper.OnEvent(role, config, entry, growth, gameEvent);
        }
    }

    /// <summary>核实已解锁的装扮成长层数并将属性奖励永久写入自身事实。</summary>
    /// <param name="role">候选角色。</param><param name="config">固定配置。</param>
    /// <param name="id">装扮ID。</param><param name="index">真实成长配置索引。</param>
    public static void ClaimGrowth(RoleInfo role, GameConfig config, int id, int index)
    {
        if (!IsActive(role, id) ||
            !role.Game.Dress.Growth.TryGetValue(id, out Dictionary<int, AppearanceGrowthInfo>? growth) ||
            !growth.TryGetValue(index, out AppearanceGrowthInfo? state))
            throw new GameplayException("装扮成长条件尚未满足。");
        JsonElement entry = AppearanceConfigCache.For(config).Dresses[id];
        int group = AppearanceConfigHelper.Int(entry, "index");
        AppearanceGrowthHelper.ClaimAttribute(AppearanceGrowthHelper.Rule(config, group, index), state);
    }

    /// <summary>领取旧装扮成长的待领取物品奖励，不把属性升级请求当作奖励领取。</summary>
    /// <param name="role">角色候选。</param><param name="config">配置。</param><param name="id">装扮ID。</param>
    public static void ClaimReward(RoleInfo role, GameConfig config, int id)
    {
        if (!IsActive(role, id) || !role.Game.Dress.Growth.TryGetValue(id, out var growth) ||
            !growth.TryGetValue(1, out AppearanceGrowthInfo? state))
            throw new GameplayException("该装扮没有可领取的成长奖励。");
        JsonElement entry = AppearanceConfigCache.For(config).Dresses[id];
        AppearanceGrowthHelper.ClaimReward(role, config, AppearanceGrowthHelper.Rule(config,
            AppearanceConfigHelper.Int(entry, "index"), 1), state);
    }

    /// <summary>客户端位置上装备外观；坐骑须已解锁骑乘，属性始终按激活衣柜计算。</summary>
    /// <param name="role">候选角色。</param><param name="config">固定配置。</param>
    /// <param name="id">装扮编号，零表示取消该编号外观。</param>
    public static void Wear(RoleInfo role, GameConfig config, int id)
    {
        AppearanceConfigCache cache = AppearanceConfigCache.For(config);
        if (!cache.Dresses.TryGetValue(id, out JsonElement entry) || !IsActive(role, id))
            throw new GameplayException("装扮尚未激活。");
        AppearanceConfigHelper.Check(role, config, entry);
        int position = AppearanceConfigHelper.Int(entry, "pos");
        if (position <= 0)
            throw new GameplayException("装扮位置无效。");
        // Dress.isStopWearMount与CompoundCC.isMountActive共用合成限制事实，不凭持有其他坐骑解锁。
        if (position == 15 && !CanRideMount(role, config))
            throw new GameplayException("请前往十二大陆激活神宠骑乘功能后再幻化坐骑。");
        role.Game.Dress.WornByPosition[position] = id;
    }

    /// <summary>按客户端坐骑配方列表判断骑乘解锁，不建立第二份激活标记。</summary>
    /// <param name="role">具有准确合成次数及共享组事实的角色。</param>
    /// <param name="config">固定ComposeBaseConfig与配方配置。</param>
    /// <returns>任一真实坐骑配方达到独立或共享次数上限时为真。</returns>
    internal static bool CanRideMount(RoleInfo role, GameConfig config)
    {
        foreach (JsonElement route in config.Table("ComposeBaseConfig")
                     .GetProperty("mountItemCompoundArr").EnumerateArray())
        {
            int type = route[1].GetInt32(), tab = route[2].GetInt32(), index = route[3].GetInt32();
            JsonElement recipe = CompoundHelper.Recipe(config, type, tab, index);
            // 客户端getIsCompoundLimit先检查共享组，再检查单配方；两条获取途径均能永久解锁。
            if (recipe.TryGetProperty("limitMergeGroup", out JsonElement group) &&
                role.Game.Counters.GetValueOrDefault(CompoundHelper.GroupKey(group[0].GetInt32())) >=
                    group[1].GetInt32())
                return true;
            int limit = AppearanceConfigHelper.Int(recipe, "limitMerge");
            if (limit > 0 && CompoundHelper.Count(role, type, tab, index) >= limit)
                return true;
        }
        return false;
    }

    /// <summary>按已穿戴外观取消指定位置；UI的激活事实和永久属性保持不变。</summary>
    /// <param name="role">候选角色。</param><param name="id">需要取消显示的装扮。</param>
    public static void TakeOff(RoleInfo role, int id)
    {
        if (role.Game.Dress.WornByPosition.GetValueOrDefault(12) == id)
            throw new GameplayException("入图宝物不支持取消幻化。");
        foreach (int position in role.Game.Dress.WornByPosition.Where(pair => pair.Value == id)
                     .Select(pair => pair.Key).ToArray())
            role.Game.Dress.WornByPosition.Remove(position);
    }

    /// <summary>检查背包中是否存在已激活对应装扮、可折算灵符的重复道具。</summary>
    /// <param name="role">角色事实。</param>
    /// <returns>存在可回收道具时为真。</returns>
    internal static bool HasRecyclableActivatedItems(RoleInfo role)
    {
        foreach (ItemInfo item in role.Game.Items)
            if (item.EquipSlot < 0 && item.BagType is 1 or 8 && IsActivatedSource(role, item.ItemId))
                return true;
        return false;
    }

    /// <summary>回收已激活装扮对应的重复道具，每件折算1万非流通灵符。</summary>
    /// <param name="role">独立角色候选。</param><param name="config">固定配置。</param>
    internal static void RecycleActivatedItems(RoleInfo role, GameConfig config)
    {
        long count = 0;
        // 倒序回收，避免统一扣物器修改集合后索引失效。
        for (int index = role.Game.Items.Count - 1; index >= 0; index--)
        {
            ItemInfo item = role.Game.Items[index];
            // 只回收主背包和乾坤袋中未装备、且对应装扮已激活的重复道具。
            if (item.EquipSlot >= 0 || item.BagType is not (1 or 8) ||
                !IsActivatedSource(role, item.ItemId))
                continue;
            count += item.Count;
            BagHelper.Remove(role, item.Uid, item.Count);
        }
        if (count > 0)
            RewardHelper.Apply(role, config, [new RewardInfo(0, 33, checked(10000L * count))]);
    }

    /// <summary>判断道具对应的装扮是否已经激活，激活后该道具即为重复来源。</summary>
    /// <param name="role">角色事实。</param><param name="itemId">真实道具编号。</param>
    /// <returns>对应装扮已激活时为真。</returns>
    private static bool IsActivatedSource(RoleInfo role, int itemId)
    {
        // 紫霄剑客福利时装只要拥有任一部件的永久外观即视为重复。
        if (itemId is 100032 or 100035)
            return HasWelfareDress(role);
        // 北冥道剑对应ZhuangBanId 564，已激活后再次使用必然是重复道具。
        if (itemId == 382061)
            return role.Game.Dress.Activated.ContainsKey(564);
        return false;
    }

    /// <summary>是否已拥有紫霄剑客任一部件的永久外观。</summary>
    /// <param name="role">角色事实。</param><returns>已拥有时为真。</returns>
    private static bool HasWelfareDress(RoleInfo role)
    {
        foreach (int id in role.Game.Dress.Activated.Keys)
            if (id is 216 or 259 or 957 or 958)
                return true;
        return false;
    }

    /// <summary>识别已有useType的真实装扮物品，供物品路由使用。</summary>
    /// <param name="config">固定配置。</param><param name="itemId">物品编号。</param>
    /// <returns>配置存在且为已索引道具时true。</returns>
    public static bool IsItem(GameConfig config, int itemId) =>
        AppearanceConfigCache.For(config).Items.TryGetValue(itemId, out var item) && !item.Title;

    /// <summary>验证无激活材料外观的明确装备套装来源，不能开放任意免费激活。</summary>
    /// <param name="role">当前装备事实。</param><param name="config">固定配置。</param>
    /// <param name="entry">含equipSuit的准确外观配置。</param>
    private static void RequireEquipmentSuit(RoleInfo role, GameConfig config, JsonElement entry)
    {
        if (!entry.TryGetProperty("equipSuit", out JsonElement requirement) ||
            requirement.ValueKind != JsonValueKind.Array || requirement.GetArrayLength() != 3)
            throw new GameplayException("该装扮需要通过配置指定的玩法获取。");
        int type = requirement[0].GetInt32(), rank = requirement[1].GetInt32(), count = requirement[2].GetInt32();
        JsonElement suit = config.Entry("EquipTypeSuitConfig", type);
        HashSet<int> positions = suit.GetProperty("range").EnumerateArray().Select(value => value.GetInt32()).ToHashSet();
        int eligible = role.Game.Items.Count(item => item.EquipSlot >= 0 && positions.Contains(item.EquipSlot) &&
            AppearanceConfigHelper.Int(BagHelper.ItemConfig(config, item.ItemId), "itemRank") >= rank);
        if (count <= 0 || eligible < count)
            throw new GameplayException("尚未满足该装扮要求的装备套装。");
    }
}
