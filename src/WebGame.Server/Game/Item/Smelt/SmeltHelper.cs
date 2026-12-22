using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>背包熔炼的固定材料折算及选择事实，与普通回收和创灭吞噬保持独立。</summary>
internal static class SmeltHelper
{
    internal const int RecycleType = 2;
    internal const string ChoicePrefix = "smelt:choice:";
    internal const string AutoKey = "smelt:auto";

    /// <summary>在独立角色候选内核对实例、扣除指定数量并发放真实熔炼材料。</summary>
    /// <param name="role">尚未提交的角色候选。</param><param name="config">固定客户端配置。</param>
    /// <param name="bag">主背包一或已激活乾坤袋八。</param><param name="type">原生回收类型，背包熔炼为二。</param>
    /// <param name="requests">不超过五十个唯一实例及本次消费数量。</param>
    /// <param name="offline">只消费离线待领区，材料保存在同一待领区。</param>
    /// <returns>已发放并合并的固定奖励，供保存成功后显示。</returns>
    internal static RewardInfo[] Apply(RoleInfo role, GameConfig config, int bag, int type,
        IReadOnlyList<SmeltEntry> requests, bool offline = false)
    {
        if (bag is not (1 or 8) || type != RecycleType ||
            config.Table("PetBaseConfig").GetProperty("swallowRecycleType").GetInt32() != RecycleType)
            throw new GameplayException("该容器或熔炼类型尚未开放，物品已保留。");
        if (requests.Count is < 1 or > 50)
            throw new GameplayException("单次熔炼应为1至50件。");
        if (bag == 8 && BagHelper.Capacity(role, config, bag) <= 0)
            throw new GameplayException("乾坤袋尚未激活。");

        JsonElement rules = config.Table("ItemRecycleConf").GetProperty("2");
        HashSet<long> seen = [];
        List<(ItemInfo Item, int Count)> consumed = [];
        List<RewardInfo> rewards = [];
        foreach (SmeltEntry request in requests)
        {
            if (request.Uid <= 0 || request.Uid > BagHelper.MaximumExactInteger || !seen.Add(request.Uid))
                throw new GameplayException("熔炼物品编号无效或重复，物品已保留。");
            ItemInfo? item = (offline ? role.Game.OfflineHangup.Items : role.Game.Items)
                .FirstOrDefault(value => value.Uid == request.Uid &&
                    (offline || value.BagType == bag) && value.EquipSlot < 0);
            if (item is null || request.Count <= 0 || request.Count > item.Count)
                throw new GameplayException("熔炼物品不存在或数量不足。");
            if (!rules.TryGetProperty(item.ItemId.ToString(CultureInfo.InvariantCulture), out JsonElement rule))
                throw new GameplayException("该物品没有熔炼折算配置，物品已保留。");
            RequireGroup(role, config, item.ItemId);
            // 熔炼只采用独立awards，不借用ItemConfig的元宝回收价格，也不添加未知倍率。
            if (!rule.TryGetProperty("awards", out JsonElement awards) ||
                awards.ValueKind != JsonValueKind.Array || awards.GetArrayLength() == 0)
                throw new GameplayException("熔炼奖励配置缺失，物品已保留。");
            foreach (RewardInfo reward in RewardHelper.Read(awards))
                rewards.Add(reward with { Count = checked(reward.Count * request.Count) });
            consumed.Add((item, request.Count));
        }

        RewardInfo[] merged = rewards.GroupBy(reward => (reward.Type, reward.Id))
            .Select(group => new RewardInfo(group.Key.Type, group.Key.Id, group.Sum(reward => reward.Count)))
            .OrderBy(reward => reward.Type).ThenBy(reward => reward.Id).ToArray();
        if (merged.Any(reward => reward.Count <= 0 || reward.Count > int.MaxValue))
            throw new GameplayException("熔炼奖励超出客户端数量范围，物品已保留。");
        // 输入全部通过后再扣物；材料无法放入时由统一提交链丢弃整个候选。
        foreach ((ItemInfo item, int count) in consumed)
            if (offline)
            {
                item.Count -= count;
                if (item.Count == 0) role.Game.OfflineHangup.Items.Remove(item);
            }
            else BagHelper.Remove(role, item.Uid, count);
        if (offline) OfflineHangupHelper.ApplyRewards(role, config, merged);
        else RewardHelper.Apply(role, config, merged);
        return merged;
    }

    /// <summary>保存选择并清除普通回收偏好；仅回收目录存在的整类取消视为幂等空操作。</summary>
    /// <param name="role">独立角色候选。</param><param name="config">固定选择配置。</param>
    /// <param name="flag">零取消、一选中。</param><param name="type">PetSwallowConfig类别编号。</param>
    /// <param name="index">零表示整类，其余为itemList一基位置。</param>
    internal static void Select(RoleInfo role, GameConfig config, int flag, int type, int index)
    {
        // 快速回收会无条件附带同编号熔炼整类取消，不能将合法回收类别误报为熔炼配置缺失。
        string categoryKey = type.ToString(CultureInfo.InvariantCulture);
        if (flag == 0 && index == 0 &&
            !config.Table("PetSwallowConfig").TryGetProperty(categoryKey, out _) &&
            config.Table("ItemRecycleConfig").TryGetProperty(categoryKey, out _))
            return;
        JsonElement group = Category(config, type);
        JsonElement items = group.GetProperty("itemList");
        if (flag is not (0 or 1) || index < 0 || index > items.GetArrayLength())
            throw new GameplayException("熔炼选择参数无效。");
        int first = index == 0 ? 1 : index;
        int last = index == 0 ? items.GetArrayLength() : index;
        // 选择只是偏好；物品归属、开放条件和奖励仍在执行时重新核对。
        for (int position = first; position <= last; position++)
        {
            string key = ChoiceKey(type, position);
            if (flag == 0)
                role.Game.Counters.Remove(key);
            else
            {
                role.Game.Counters[key] = 1;
                int itemId = items[position - 1].GetInt32();
                if (config.Table("ItemRecycleChooseMexConfig").TryGetProperty(
                    itemId.ToString(CultureInfo.InvariantCulture), out _))
                    RecycleHelper.DeselectItem(role, config, itemId);
            }
        }
    }

    /// <summary>仅清除本方指定物品选择，供普通回收互斥使用，避免两模块递归修改。</summary>
    /// <param name="role">独立角色候选。</param><param name="config">固定熔炼选择目录。</param>
    /// <param name="itemId">需要取消的真实物品编号。</param>
    internal static void DeselectItem(RoleInfo role, GameConfig config, int itemId)
    {
        foreach (JsonProperty property in config.Table("PetSwallowConfig").EnumerateObject())
        {
            int type = int.Parse(property.Name, CultureInfo.InvariantCulture);
            JsonElement items = property.Value.GetProperty("itemList");
            for (int index = 0; index < items.GetArrayLength(); index++)
                if (items[index].GetInt32() == itemId)
                    role.Game.Counters.Remove(ChoiceKey(type, index + 1));
        }
    }

    /// <summary>沿客户端除三十三分组和有符号三十二位移位规则编码选择位图。</summary>
    /// <param name="role">已保存的选择事实。</param><param name="config">固定类别目录。</param>
    /// <param name="type">真实类别编号。</param>
    /// <returns>裁去尾部零的有符号整数位图；空选择保留单个零。</returns>
    internal static int[] Masks(RoleInfo role, GameConfig config, int type)
    {
        int length = Category(config, type).GetProperty("itemList").GetArrayLength();
        int[] masks = new int[length / 33 + 1];
        for (int index = 1; index <= length; index++)
            if (role.Game.Counters.GetValueOrDefault(ChoiceKey(type, index)) == 1)
                masks[index / 33] |= 1 << ((index - 1) & 31);
        // 两侧统一使用紧凑位图，保留原生除三十三分组及有符号位移，不改变选择事实。
        int count = masks.Length;
        while (count > 1 && masks[count - 1] == 0)
            count--;
        return masks[..count];
    }

    /// <summary>核对本物品所在熔炼类别的开放条件，未知目录不作为合法熔炼输入。</summary>
    /// <param name="role">候选角色事实。</param><param name="config">固定类别条件。</param>
    /// <param name="itemId">真实物品编号。</param>
    private static void RequireGroup(RoleInfo role, GameConfig config, int itemId)
    {
        foreach (JsonProperty property in config.Table("PetSwallowConfig").EnumerateObject())
        {
            JsonElement group = property.Value;
            if (!group.GetProperty("itemList").EnumerateArray().Any(value => value.GetInt32() == itemId))
                continue;
            if (group.TryGetProperty("cond", out JsonElement conditions))
                GameplayConditionHelper.Require(role, config, conditions);
            return;
        }
        throw new GameplayException("该物品不属于背包熔炼目录，物品已保留。");
    }

    /// <summary>只读取已配置类别，不允许请求构造新类别。</summary>
    /// <param name="config">固定熔炼配置。</param><param name="type">类别编号。</param>
    /// <returns>只读类别节点。</returns>
    private static JsonElement Category(GameConfig config, int type) =>
        config.TryEntry("PetSwallowConfig", type, out JsonElement group)
            ? group : throw new GameplayException("熔炼类别配置不存在。");

    /// <summary>使用明确类别和一基位置保存选择，不直接持久化客户端位图。</summary>
    /// <param name="type">类别编号。</param><param name="position">一基位置。</param><returns>稳定选择键。</returns>
    private static string ChoiceKey(int type, int position) =>
        $"{ChoicePrefix}{type.ToString(CultureInfo.InvariantCulture)}:{position.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>从真实二进制熔炼请求读取的实例引用及正数消费量。</summary>
/// <param name="Uid">可由客户端double无损表示的角色物品实例号。</param>
/// <param name="Count">本次实际消费数量。</param>
internal readonly record struct SmeltEntry(long Uid, int Count);
