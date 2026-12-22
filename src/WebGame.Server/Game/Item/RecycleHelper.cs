using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>回收请求只提交实例引用，奖励和类别选择均由权威配置及角色事实确定。</summary>
internal static class RecycleHelper
{
    internal const string AutoKey = "recycle:auto";
    internal const string ChoicePrefix = "recycle:choice:";

    /// <summary>在同一候选快照内验证回收实例、扣物并发放配置奖励。</summary>
    /// <param name="role">独立事务候选。</param><param name="config">固定客户端配置。</param>
    /// <param name="bag">真实配置允许回收的容器。</param><param name="sort">打开背包时的一号整理分支，否则为零。</param>
    /// <param name="parameter">零为普通回收，一为仙玉页显式回收；1001为周天星盘专用回收。</param>
    /// <param name="requests">真实PB中每个物品的实例号和可选校验字段。</param>
    /// <param name="offline">只消费真实离线待领实例，奖励仍留待领区。</param>
    /// <returns>已经同次发放的普通与特权额外奖励，分别供原生结果页显示。</returns>
    public static RecycleResult Apply(RoleInfo role, GameConfig config, int bag, int sort, int parameter,
        IReadOnlyList<RecycleEntry> requests, bool offline = false)
    {
        if ((parameter is 0 or 1) && bag is not (1 or 8) || parameter == 1001 && bag != 18 ||
            parameter is not (0 or 1 or 1001) || sort is not (0 or 1) || offline && parameter == 1001)
            throw new GameplayException("回收容器或奖励参数无效，物品已保留。");
        if (parameter is 0 or 1 && BagHelper.Capacity(role, config, bag) <= 0)
            throw new GameplayException("回收容器尚未激活。");
        if (requests.Count is < 1 or > 50)
            throw new GameplayException("单次回收应为1至50件。");
        HashSet<long> seen = [];
        List<(ItemInfo Item, int Count)> consumed = [];
        List<RewardInfo> rewards = [];
        List<RewardInfo> additional = [];
        bool privileged = parameter == 0 &&
            PrivilegeHelper.SpecialAttributes(role, config).GetValueOrDefault(35) >= 1;
        foreach (RecycleEntry request in requests)
        {
            if (!double.IsFinite(request.Uid) || request.Uid <= 0 ||
                request.Uid > BagHelper.MaximumExactInteger || Math.Truncate(request.Uid) != request.Uid ||
                !seen.Add((long)request.Uid))
                throw new GameplayException("回收物品编号无效或重复，物品已保留。");
            ItemInfo? item = (offline ? role.Game.OfflineHangup.Items : role.Game.Items)
                .FirstOrDefault(value => value.Uid == (long)request.Uid &&
                    (offline || value.BagType == bag) && value.EquipSlot < 0);
            int count = request.Count ?? item?.Count ?? 0;
            if (item is null || count <= 0 || count > item.Count ||
                request.Id.HasValue && request.Id.Value != item.ItemId ||
                request.Type.HasValue && request.Type.Value != 1)
                throw new GameplayException("回收物品不存在、数量不足或参数不符。");
            JsonElement entry = BagHelper.ItemConfig(config, item.ItemId);
            if (!entry.TryGetProperty("recycle", out JsonElement category) || category.GetInt32() <= 0 ||
                category.GetInt32() == 85 ||
                !entry.TryGetProperty("recycleRewards", out JsonElement awards) ||
                awards.ValueKind != JsonValueKind.Array || awards.GetArrayLength() == 0)
                throw new GameplayException("该物品没有已确认的普通回收奖励。");
            if (parameter == 1)
                // 仙玉页有独立目录，不属于普通ItemRecycleConfig的三页选择列表。
                RequireXianYuItem(role, config, item.ItemId, awards);
            else
            {
                // 星盘只允许专用袋内、专用设置目录明确列出的蓝紫星纹，不能借param1001回收其它物品。
                if (parameter == 1001 && (!AstrolabeHelper.IsItem(config, item.ItemId) ||
                    !config.Table("ZtAstrolabeRecycleConfig").EnumerateObject()
                        .SelectMany(type => type.Value.EnumerateObject())
                        .SelectMany(group => group.Value.GetProperty("recycleList").EnumerateArray())
                        .Any(row => CombatEffectHelper.Number(row, "id") == category.GetInt32())))
                    throw new GameplayException("该星纹不在星盘专用回收目录中。");
                // 3/9不携带自动来源；普通分支不把客户端可坚持继续的提醒改成硬性门槛。
                JsonElement categoryConfig = Category(config, category.GetInt32());
                if (!categoryConfig.GetProperty("itemList").EnumerateArray()
                        .Any(value => value.GetInt32() == item.ItemId))
                    throw new GameplayException("物品不属于当前回收类别。");
                if (categoryConfig.TryGetProperty("cond", out JsonElement categoryConditions))
                    GameplayConditionHelper.Require(role, config, categoryConditions);
            }
            foreach (RewardInfo reward in RewardHelper.Read(awards))
                rewards.Add(reward with { Count = checked(reward.Count * count) });
            // 本服已明确的额外奖励规则只读取原值，不因十倍文案自行再乘十或生成概率。
            if (privileged && entry.TryGetProperty("secRecycleRewards", out JsonElement extra))
                foreach (RewardInfo reward in RewardHelper.Read(extra))
                    additional.Add(reward with { Count = checked(reward.Count * count) });
            consumed.Add((item, count));
        }
        // 刻印与官职均以同一基础元宝奖励计算加成，不连乘且不放大额外特权奖励。
        int yuanBaoBonus = checked(MainlandEngravingHelper.RecyclingBonus(role, config) +
            (parameter == 0 ? OfficeHelper.RecyclingBonus(role, config) : 0));
        RewardInfo[] merged = MergeRewards(rewards, yuanBaoBonus);
        RewardInfo[] extraMerged = MergeRewards(additional, 0);
        // 全部输入校验完成后才扣物；发奖失败由外层聚合事务整体丢弃。
        foreach ((ItemInfo item, int count) in consumed)
            if (offline)
            {
                item.Count -= count;
                if (item.Count == 0) role.Game.OfflineHangup.Items.Remove(item);
            }
            else BagHelper.Remove(role, item.Uid, count);
        if (offline) OfflineHangupHelper.ApplyRewards(role, config, merged.Concat(extraMerged));
        else RewardHelper.Apply(role, config, merged.Concat(extraMerged));
        if (sort == 1 && !offline)
            StorageHelper.Sort(role, config, bag);
        return new(merged, extraMerged);
    }

    /// <summary>判断物品是否可进入自动回收候选，不消费物品且不判断请求来源。</summary>
    /// <param name="role">权威角色及背包事实。</param><param name="config">固定物品与回收配置。</param>
    /// <param name="item">待判断的真实物品实例。</param>
    /// <returns>基础回收资格与已实现的自动保护均通过时为真。</returns>
    internal static bool CanAutoRecycle(RoleInfo role, GameConfig config, ItemInfo item)
    {
        if (item.EquipSlot >= 0 || item.BagType is not (1 or 8))
            return false;
        JsonElement entry = BagHelper.ItemConfig(config, item.ItemId);
        if (!entry.TryGetProperty("recycle", out JsonElement category) || category.GetInt32() <= 0 ||
            category.GetInt32() == 85 || !AllowsContainer(config, item.BagType) ||
            !entry.TryGetProperty("recycleRewards", out JsonElement rewards) ||
            rewards.ValueKind != JsonValueKind.Array || rewards.GetArrayLength() == 0 ||
            !config.Table("ItemRecycleConfig").TryGetProperty(
                category.GetInt32().ToString(CultureInfo.InvariantCulture), out JsonElement group) ||
            !group.GetProperty("itemList").EnumerateArray().Any(value => value.GetInt32() == item.ItemId))
            return false;

        // 客户端的回收提醒只是手动确认；自动候选在条件未满足时必须排除。
        if (entry.TryGetProperty("recycleCond", out JsonElement recycleCondition) &&
            !GameplayConditionHelper.Satisfied(role, config, recycleCondition))
            return false;
        if (IsProtected(role, config, item))
            return false;
        return true;
    }

    /// <summary>统一任务材料与优装保护，离线转换也不能绕过真实保留条件。</summary>
    /// <param name="role">角色和离线待领事实。</param><param name="config">固定配置。</param>
    /// <param name="item">真实实例。</param><returns>应保留该实例时为真。</returns>
    internal static bool IsProtected(RoleInfo role, GameConfig config, ItemInfo item)
    {
        if (IsRetainedForTask(role, config, BagHelper.ItemConfig(config, item.ItemId), item))
            return true;
        if (!IsBestRankInPosition(role, config, item))
            return false;
        if (!role.Game.OfflineHangup.Items.Any(value => value.Uid == item.Uid))
            return true;
        // 同编号优装只保留已经持有或最早拾取的一件，不能把重复掉落全部永久锁住。
        if (role.Game.Items.Any(value => value.ItemId == item.ItemId && value.EquipSlot < 0 &&
            value.BagType is 1 or 8))
            return false;
        return role.Game.OfflineHangup.Items.First(value => value.ItemId == item.ItemId).Uid == item.Uid;
    }

    /// <summary>按客户端retainNum规则保留任务未完成时主背包前N个同编号实例。</summary>
    /// <param name="role">候选角色。</param><param name="config">任务与物品配置。</param>
    /// <param name="entry">物品配置。</param><param name="item">自动回收候选实例。</param>
    /// <returns>实例仍处于任务保留范围时为真。</returns>
    private static bool IsRetainedForTask(RoleInfo role, GameConfig config, JsonElement entry, ItemInfo item)
    {
        if (!entry.TryGetProperty("retainNum", out JsonElement retain) ||
            !retain.TryGetProperty("count", out JsonElement countValue) ||
            countValue.ValueKind != JsonValueKind.Number || countValue.GetInt32() <= 0 ||
            !retain.TryGetProperty("cond", out JsonElement conditions) ||
            conditions.ValueKind != JsonValueKind.Array)
            return false;

        // task=29是客户端专属大陆武器合成任务类型；本地尚无其完成事实，未知时保持材料。
        bool finished = conditions.GetArrayLength() == 0;
        if (finished)
            return false;

        ItemInfo[] sameItems = role.Game.Items.Concat(role.Game.OfflineHangup.Items)
            .Where(value => value.BagType == 1 && value.EquipSlot < 0 &&
            value.ItemId == item.ItemId).OrderBy(value => value.Index).ThenBy(value => value.Uid).ToArray();
        int position = Array.FindIndex(sameItems, value => value.Uid == item.Uid);
        return position >= 0 && position < countValue.GetInt32();
    }

    /// <summary>对齐可还原的优装保护：同装备位置保留最高itemRank实例，避免评分能力缺失时误删。</summary>
    /// <param name="role">候选角色。</param><param name="config">装备目录。</param>
    /// <param name="item">自动回收候选实例。</param><returns>候选是所在位置最高品阶时为真。</returns>
    private static bool IsBestRankInPosition(RoleInfo role, GameConfig config, ItemInfo item)
    {
        if (!BagHelper.IsEquipment(config, item.ItemId))
            return false;
        JsonElement itemEntry = BagHelper.ItemConfig(config, item.ItemId);
        int descIndex = TaskConfigCache.Int(itemEntry, "descIndex");
        if (descIndex <= 0 || !config.Table("ItemDescConfig").TryGetProperty(
                descIndex.ToString(CultureInfo.InvariantCulture), out JsonElement description) ||
            !description.TryGetProperty("pos", out JsonElement positions) ||
            positions.ValueKind != JsonValueKind.Array || positions.GetArrayLength() == 0)
            return false;
        int rank = TaskConfigCache.Int(itemEntry, "itemRank");
        foreach (JsonElement position in positions.EnumerateArray())
        {
            int slot = position.GetInt32();
            foreach (ItemInfo other in role.Game.Items.Concat(role.Game.OfflineHangup.Items).Where(value => value.EquipSlot < 0 &&
                         value.ItemId != item.ItemId && value.BagType is 1 or 8))
            {
                JsonElement otherEntry = BagHelper.ItemConfig(config, other.ItemId);
                int otherDesc = TaskConfigCache.Int(otherEntry, "descIndex");
                if (otherDesc > 0 && config.Table("ItemDescConfig").TryGetProperty(
                        otherDesc.ToString(CultureInfo.InvariantCulture), out JsonElement otherDescription) &&
                    otherDescription.TryGetProperty("pos", out JsonElement otherPositions) &&
                    otherPositions.ValueKind == JsonValueKind.Array &&
                    otherPositions.EnumerateArray().Any(value => value.GetInt32() == slot) &&
                    TaskConfigCache.Int(otherEntry, "itemRank") > rank)
                    return false;
            }
            if (role.Game.Items.Any(value => value.EquipSlot == slot &&
                    TaskConfigCache.Int(BagHelper.ItemConfig(config, value.ItemId), "itemRank") >= rank))
                return false;
        }
        return true;
    }

    /// <summary>持久化玩家逐项或整类选择；仅熔炼目录存在的整类取消视为幂等空操作。</summary>
    /// <param name="role">独立候选角色。</param><param name="config">固定回收配置。</param>
    /// <param name="flag">零为取消，一为选择。</param><param name="type">回收类别。</param><param name="index">零为整类，否则为物品一基索引。</param>
    public static void Select(RoleInfo role, GameConfig config, int flag, int type, int index)
    {
        // 原生熔炼界面会附带同编号回收整类取消；两份目录并不完全重合。
        string categoryKey = type.ToString(CultureInfo.InvariantCulture);
        if (flag == 0 && index == 0 &&
            !config.Table("ItemRecycleConfig").TryGetProperty(categoryKey, out _) &&
            config.Table("PetSwallowConfig").TryGetProperty(categoryKey, out _))
            return;
        JsonElement group = Category(config, type);
        int length = group.GetProperty("itemList").GetArrayLength();
        if (flag is not (0 or 1) || index < 0 || index > length)
            throw new GameplayException("回收选择参数无效。");
        // 选择只记录偏好；勾选同一物品的回收会撤销熔炼偏好，避免自动路径竞争消耗。
        int first = index == 0 ? 1 : index;
        int last = index == 0 ? length : index;
        for (int position = first; position <= last; position++)
        {
            string key = ChoiceKey(type, position);
            if (flag == 0)
                role.Game.Counters.Remove(key);
            else
            {
                role.Game.Counters[key] = 1;
                int itemId = group.GetProperty("itemList")[position - 1].GetInt32();
                if (config.Table("ItemRecycleChooseMexConfig").TryGetProperty(
                    itemId.ToString(CultureInfo.InvariantCulture), out _))
                    SmeltHelper.DeselectItem(role, config, itemId);
            }
        }
    }

    /// <summary>取消一个物品的普通回收偏好，供互斥熔炼选择调用；不反向触发其它选择。</summary>
    /// <param name="role">候选角色。</param><param name="config">固定回收配置。</param>
    /// <param name="itemId">需要取消的真实物品编号。</param>
    public static void DeselectItem(RoleInfo role, GameConfig config, int itemId)
    {
        foreach (JsonProperty property in config.Table("ItemRecycleConfig").EnumerateObject())
        {
            int type = int.Parse(property.Name, CultureInfo.InvariantCulture);
            JsonElement items = property.Value.GetProperty("itemList");
            for (int index = 0; index < items.GetArrayLength(); index++)
                if (items[index].GetInt32() == itemId)
                    role.Game.Counters.Remove(ChoiceKey(type, index + 1));
        }
    }

    /// <summary>检查原生类别内的逐项自动偏好，不改变物品或选择事实。</summary>
    /// <param name="role">角色事实。</param><param name="config">固定配置。</param><param name="itemId">物品配置编号。</param>
    /// <returns>物品位于已勾选类别位置时为真。</returns>
    public static bool IsSelected(RoleInfo role, GameConfig config, int itemId)
    {
        JsonElement entry = BagHelper.ItemConfig(config, itemId);
        if (!entry.TryGetProperty("recycle", out JsonElement category) ||
            !config.Table("ItemRecycleConfig").TryGetProperty(category.GetInt32().ToString(CultureInfo.InvariantCulture),
                out JsonElement group))
            return false;
        JsonElement items = group.GetProperty("itemList");
        for (int index = 0; index < items.GetArrayLength(); index++)
            if (items[index].GetInt32() == itemId)
                return role.Game.Counters.GetValueOrDefault(ChoiceKey(category.GetInt32(), index + 1)) == 1;
        return false;
    }

    /// <summary>读取容器配置中的回收许可，仓库和快捷容器不借用主背包权限。</summary>
    /// <param name="config">固定配置。</param><param name="bag">真实容器编号。</param>
    /// <returns>配置明确标记recycle为正数时为真。</returns>
    internal static bool AllowsContainer(GameConfig config, int bag) =>
        config.TryEntry("BagCapacityConfig", bag, out JsonElement row) &&
        TaskConfigCache.Int(row, "recycle") > 0;

    /// <summary>按客户端除33分组及JS有符号32位移位规则生成double位图。</summary>
    /// <param name="role">角色选择事实。</param><param name="config">固定回收配置。</param><param name="type">真实回收类别。</param>
    /// <returns>裁去尾部零的有符号int位图；空选择始终只返回一个零。</returns>
    public static int[] Masks(RoleInfo role, GameConfig config, int type)
    {
        int length = Category(config, type).GetProperty("itemList").GetArrayLength();
        int[] masks = new int[length / 33 + 1];
        for (int index = 1; index <= length; index++)
            if (role.Game.Counters.GetValueOrDefault(ChoiceKey(type, index)) == 1)
                masks[index / 33] |= 1 << ((index - 1) & 31);
        // 全量解码仅将单个零识别为空选择，不能向四十项类别发送[0,0]。
        int count = masks.Length;
        while (count > 1 && masks[count - 1] == 0)
            count--;
        return masks[..count];
    }

    /// <summary>读取真实回收类别，不允许通过请求构造未配置类别。</summary>
    /// <param name="config">配置缓存。</param><param name="type">类别编号。</param><returns>只读类别节点。</returns>
    private static JsonElement Category(GameConfig config, int type) =>
        config.TryEntry("ItemRecycleConfig", type, out JsonElement group)
            ? group : throw new GameplayException("回收类别配置不存在。");

    /// <summary>构造稳定、独立于客户端位图布局的选择事实键。</summary>
    /// <param name="type">回收类别。</param><param name="position">物品一基位置。</param><returns>角色计数器键。</returns>
    private static string ChoiceKey(int type, int position) =>
        $"{ChoicePrefix}{type.ToString(CultureInfo.InvariantCulture)}:{position.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>核对仙玉页的物品、激活事实与显示奖励，禁止借param1绕过类别资格。</summary>
    /// <param name="role">候选角色。</param><param name="config">固定配置。</param>
    /// <param name="itemId">真实物品编号。</param><param name="awards">道具表真实回收奖励。</param>
    private static void RequireXianYuItem(RoleInfo role, GameConfig config, int itemId, JsonElement awards)
    {
        if (!role.Game.OpenSystems.Contains(924))
            throw new GameplayException("仙玉回收系统尚未开放。");
        foreach (JsonProperty type in config.Table("XianYuRecycleConfig").EnumerateObject())
            foreach (JsonProperty level in type.Value.EnumerateObject())
                foreach (JsonProperty row in level.Value.EnumerateObject())
                {
                    JsonElement entry = row.Value;
                    if (TaskConfigCache.Int(entry, "itemId") != itemId)
                        continue;
                    JsonElement relation = entry.GetProperty("relevancy");
                    bool activated = TaskConfigCache.Int(entry, "type") == 1
                        ? LevelGrowthHelper.Level(role, relation[0].GetInt32(), relation[1].GetInt32()) > 0
                        : StrongerAtlasHelper.Level(role, relation[0].GetInt32()) >= 0;
                    if (!activated)
                        throw new GameplayException("请先激活对应神宝或宝鉴，再回收多余物品。");
                    if (!RewardHelper.Read(awards).OrderBy(value => value.Type).ThenBy(value => value.Id)
                        .SequenceEqual(RewardHelper.Read(entry.GetProperty("reward"))
                            .OrderBy(value => value.Type).ThenBy(value => value.Id)))
                        throw new GameplayException("仙玉页与道具表回收奖励不一致，物品已保留。");
                    return;
                }
        throw new GameplayException("该物品不属于仙玉回收页。");
    }

    /// <summary>合并同类奖励并仅对元宝追加刻印及官职的基础奖励加成，校验原生int数量范围。</summary>
    /// <param name="source">待合并奖励。</param><param name="engravingBonus">元宝加成万分比。</param>
    /// <returns>稳定排序且可由原生结果包表示的奖励。</returns>
    private static RewardInfo[] MergeRewards(IEnumerable<RewardInfo> source, int engravingBonus)
    {
        RewardInfo[] result = source.GroupBy(value => (value.Type, value.Id))
            .Select(group => new RewardInfo(group.Key.Type, group.Key.Id, group.Sum(value => value.Count)))
            .Select(reward => reward.Type == 0 && reward.Id == 1
                ? reward with
                {
                    Count = checked(reward.Count + (long)decimal.Floor(
                        reward.Count * (decimal)engravingBonus / 10000m))
                } : reward)
            .OrderBy(value => value.Type).ThenBy(value => value.Id).ToArray();
        foreach (RewardInfo reward in result)
            if (reward.Count <= 0 || reward.Count > int.MaxValue || reward.Type is not (0 or 1) || reward.Id < 0)
            {
                throw new GameplayException("回收奖励超过原生协议范围或包含无效配置。");
            }
        return result;
    }
}

/// <summary>从真实回收PB提取的物品引用，optional字段保持存在性以便校验。</summary>
internal readonly record struct RecycleEntry(double Uid, int? Type, int? Id, int? Count);

/// <summary>已经同次保存的基础及特权额外奖励，保持S3/9的两个真实展示分组。</summary>
internal sealed record RecycleResult(RewardInfo[] Rewards, RewardInfo[] AdditionalRewards);
