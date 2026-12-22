using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>奇遇经济奖励、修炼及成长的权威事件适配，不在查询中发奖。</summary>
internal static partial class FlyingSwordAdventureHelper
{
    /// <summary>在选定时创建该奇遇全部成长项，记录使用现代成长协议。</summary>
    /// <param name="role">候选角色。</param><param name="config">固定配置。</param>
    /// <param name="libId">准确奇遇编号。</param>
    private static void InitializeGrowth(RoleInfo role, GameConfig config, int libId)
    {
        if (!Row(config, "HDWPRandLibConfig", libId).TryGetProperty("taskIndex", out var indices)) return;
        foreach (JsonElement index in indices.EnumerateArray())
            role.Game.FlyingSword.Adventure.Growth.TryAdd(index.GetInt32(),
                new AppearanceGrowthInfo { Index = int.MaxValue });
    }

    /// <summary>处理即时奖励，调用前必须已经标记选择以防奖励事件再次兑现。</summary>
    /// <param name="role">独立候选。</param><param name="config">固定配置。</param>
    /// <param name="libId">准确奇遇编号。</param>
    private static void ApplyImmediateReward(RoleInfo role, GameConfig config, int libId)
    {
        RewardInfo[] rewards = libId switch
        {
            4 or 67 => [new(0, 33, 1000000)],
            68 or 69 => [new(0, 1, 100000000)],
            20 => [new(1, 300014, 100)],
            22 => [new(1, 300000, 20)],
            23 => [new(1, 395004, 20)],
            6 or 21 or 36 or 53 or 59 or 66 =>
                [new(1, RandomSeriesItem(role, config, libId == 21 ? "SSS" : libId is 36 or 53 ? "SR" : "S"), 1)],
            37 or 54 => [new(1, RandomPanguItem(role, config), 1)],
            45 or 55 => ChaosReward(role, config, libId == 45),
            _ => []
        };
        if (libId is 37 or 54)
            RewardHelper.Consume(role, config, [new RewardInfo(0, 33, Random.Shared.Next(1, 5000001))]);
        if (rewards.Length > 0) RewardHelper.Apply(role, config, rewards);
    }

    /// <summary>按明确本地等概率从混沌召唤的可用奖励中选一项。</summary>
    /// <param name="role">职业角色。</param><param name="config">固定配置。</param>
    /// <param name="includeJade">四选一版本包含仙玉。</param><returns>确定的一项奖励。</returns>
    private static RewardInfo[] ChaosReward(RoleInfo role, GameConfig config, bool includeJade) =>
        Random.Shared.Next(includeJade ? 4 : 3) switch
        {
            0 => [new(0, 33, 10000000)],
            1 => [new(1, RandomOtherworldItem(role, config), 1)],
            2 => [new(1, 20444, 30)],
            _ => [new(1, 300014, 500)]
        };

    /// <summary>先等概率选系列，再按品质权重选真实配置阶，最后等概率选物品。</summary>
    /// <param name="role">职业角色。</param><param name="config">固定配置。</param>
    /// <param name="quality">本地S/SSS/SR阶权重。</param><returns>配置白名单物品。</returns>
    private static int RandomSeriesItem(RoleInfo role, GameConfig config, string quality)
    {
        JsonElement series = Rules.GetProperty("randomSeriesBoxes");
        int[] boxes = series[Random.Shared.Next(series.GetArrayLength())].EnumerateArray()
            .Select(value => value.GetInt32()).ToArray();
        int[] weights = Rules.GetProperty("randomTierWeights").GetProperty(quality).EnumerateArray()
            .Select(value => value.GetInt32()).Take(boxes.Length).ToArray();
        int tier = WeightedValues(weights);
        int[] pool = Row(config, "ItemConfig", boxes[tier]).GetProperty("awardPreview").EnumerateArray()
            .Where(value => value.GetProperty("type").GetInt32() == 1)
            .Select(value => value.GetProperty("id").GetInt32()).Where(id => RewardItemAllowed(role, config, id))
            .Distinct().ToArray();
        return PickItem(pool);
    }

    /// <summary>在已核实盘古神装叶节点中按阶权重抽取，绝不构造不存在编号。</summary>
    /// <param name="role">职业角色。</param><param name="config">固定配置。</param>
    /// <returns>真实盘古神装物品。</returns>
    private static int RandomPanguItem(RoleInfo role, GameConfig config)
    {
        var groups = Enumerable.Range(2010701, 38).Where(id =>
                config.TryEntry("EquipConfig", id, out _) &&
                RewardItemAllowed(role, config, id) && ItemPosition(config, id) is >= 725 and <= 730)
            .GroupBy(id => AppearanceConfigHelper.Int(Row(config, "ItemConfig", id), "itemRank"))
            .OrderBy(group => group.Key).ToArray();
        int[] weights = Rules.GetProperty("randomTierWeights").GetProperty("SR").EnumerateArray()
            .Select(value => value.GetInt32()).Take(groups.Length).ToArray();
        return PickItem(groups[WeightedValues(weights)].ToArray());
    }

    /// <summary>递归展开真实任选箱，只把EquipConfig叶节点加入抽取白名单。</summary>
    /// <param name="role">职业角色。</param><param name="config">固定配置。</param>
    /// <returns>真实异界神装叶节点。</returns>
    private static int RandomOtherworldItem(RoleInfo role, GameConfig config)
    {
        HashSet<int> visited = [], leaves = [];
        Queue<int> pending = new(Rules.GetProperty("otherworldBoxes").EnumerateArray()
            .Select(value => value.GetInt32()));
        while (pending.TryDequeue(out int id))
        {
            if (!visited.Add(id)) continue;
            JsonElement item = Row(config, "ItemConfig", id);
            if (config.Table("EquipConfig").TryGetProperty(id.ToString(CultureInfo.InvariantCulture), out _) &&
                RewardItemAllowed(role, config, id))
                leaves.Add(id);
            else if (item.TryGetProperty("awardPreview", out var children))
                foreach (var child in children.EnumerateArray().Where(value =>
                             value.GetProperty("type").GetInt32() == 1))
                    pending.Enqueue(child.GetProperty("id").GetInt32());
        }
        return PickItem(leaves.ToArray());
    }

    /// <summary>按已有充值奖励相同的职业与性别字段筛选实际奖励。</summary>
    /// <param name="role">当前角色。</param><param name="config">固定配置。</param>
    /// <param name="id">物品编号。</param><returns>当前角色可以取得。</returns>
    private static bool RewardItemAllowed(RoleInfo role, GameConfig config, int id)
    {
        JsonElement item = Row(config, "ItemConfig", id);
        int job = AppearanceConfigHelper.Int(item, "job");
        return (job == 0 || job == role.Job || job == role.Job * 100 + role.Game.SubJob) &&
            (!item.TryGetProperty("sex", out var sex) || sex.GetInt32() < 0 || sex.GetInt32() == role.Sex);
    }

    /// <summary>在已校验非空的配置白名单中等概率抽取。</summary>
    /// <param name="items">准确物品编号。</param><returns>被选物品。</returns>
    private static int PickItem(int[] items) => items.Length > 0 ? items[Random.Shared.Next(items.Length)] :
        throw new InvalidDataException("飞剑奇遇奖励配置白名单为空。");

    /// <summary>按正整数权重选阶，空表或非法权重拒绝发奖。</summary>
    /// <param name="values">已按实际配置阶裁剪的权重。</param><returns>零基阶位置。</returns>
    private static int WeightedValues(int[] values)
    {
        if (values.Length == 0 || values.Any(value => value <= 0))
            throw new InvalidDataException("飞剑奇遇阶权重无效。");
        int number = Random.Shared.Next(values.Sum());
        for (int index = 0; index < values.Length; index++)
            if ((number -= values[index]) < 0) return index;
        throw new InvalidDataException("飞剑奇遇阶权重越界。");
    }

    /// <summary>判断五分钟修炼或等级奖励是否需要独立候选推进，纯查询无副作用。</summary>
    /// <param name="role">已发布角色。</param><param name="config">固定配置。</param>
    /// <returns>当前有待兑现修炼或成长奖励。</returns>
    internal static bool NeedsAdvance(RoleInfo role, GameConfig config)
    {
        _ = config;
        var state = role.Game.FlyingSword.Adventure;
        return TrainingRate(role) > 0 &&
            (state.LastTrainingAtUnixSeconds == 0 ||
                DateTimeOffset.UtcNow.ToUnixTimeSeconds() - state.LastTrainingAtUnixSeconds >= 300) ||
            state.Growth.Values.Any(value => value.RewardTimes > 0);
    }

    /// <summary>在保存候选内推进离线修炼和待发奖励，游标与奖励同次提交。</summary>
    /// <param name="role">独立候选。</param><param name="config">固定配置。</param>
    internal static void AdvanceOffline(RoleInfo role, GameConfig config)
    {
        var state = role.Game.FlyingSword.Adventure;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        int rate = TrainingRate(role);
        if (state.LastTrainingAtUnixSeconds == 0 || rate == 0)
            state.LastTrainingAtUnixSeconds = now;
        else
        {
            long seconds = Math.Max(0, now - state.LastTrainingAtUnixSeconds);
            if (seconds > 0)
            {
                long fraction = checked(seconds * rate + state.TrainingExperienceRemainder);
                state.LastTrainingAtUnixSeconds = now;
                state.TrainingExperienceRemainder = checked((int)(fraction % 60));
                FlyingSwordHelper.AddExperience(role, config, fraction / 60);
            }
        }
        RefreshGrowth(role, config);
        // 等级奖励客户端没有独立领奖按钮，按完成事实自动兑现并先清待领防重入。
        foreach (var pair in state.Growth.Where(pair => pair.Value.RewardTimes > 0).ToArray())
        {
            JsonElement rule = Row(config, "TaskTemplateAddUpConfig", pair.Key);
            if (!rule.TryGetProperty("rewards", out var rewards)) continue;
            int times = pair.Value.RewardTimes;
            pair.Value.RewardTimes = 0;
            pair.Value.Level = pair.Value.TotalFinish;
            RewardHelper.Apply(role, config, RewardHelper.Read(rewards).Select(reward =>
                new RewardInfo(reward.Type, reward.Id, checked(reward.Count * times))));
        }
    }

    /// <summary>叠加本轮已选择的三种修炼速度，不以离线机器人击杀冒充修炼。</summary>
    /// <param name="role">角色事实。</param><returns>每分钟真实经验。</returns>
    private static int TrainingRate(RoleInfo role) =>
        (Has(role, 12) ? 1 : 0) + (Has(role, 56) ? 2 : 0) + (Has(role, 57) ? 3 : 0);

    /// <summary>消费真实击杀、死亡或飞剑秒杀事实，并更新槽位及已选择成长。</summary>
    /// <param name="role">同一次事件候选。</param><param name="config">固定配置。</param>
    /// <param name="gameEvent">由真实玩法发布的事件。</param>
    internal static void OnEvent(RoleInfo role, GameConfig config, GameplayEvent gameEvent)
    {
        Refresh(role, config);
        var state = role.Game.FlyingSword.Adventure;
        if (gameEvent.Kind == "monster-kill")
        {
            foreach (var slot in state.Slots.Values)
            {
                JsonElement[] conditions = Row(config, "HDWPRandBaseConfig", slot.Id)
                    .GetProperty("cond").EnumerateArray().ToArray();
                for (int index = 0; index < conditions.Length; index++)
                    if (AppearanceConfigHelper.Int(conditions[index], "tasktype") == 119 &&
                        conditions[index].GetProperty("param").EnumerateArray()
                            .Any(value => value.GetInt32() == gameEvent.Id))
                        slot.TaskProgress[index] = Math.Min(conditions[index].GetProperty("target").GetDouble(),
                            slot.TaskProgress[index] + gameEvent.Count);
            }
        }
        bool boss = gameEvent.Kind == "monster-kill" &&
            AppearanceConfigHelper.Int(Row(config, "MonstersConfig", gameEvent.Id), "type") is 1 or 10 or 16 or 22 or 24;
        foreach (var pair in state.Growth.ToArray())
        {
            int index = pair.Key;
            bool matches = index == 28 ? gameEvent.Kind == "role-death" :
                index is 30 or 31 or 32 ? boss :
                index is 24 or 25 or 26 or >= 77 and <= 82 ? gameEvent.Kind == "monster-kill" && !boss : false;
            if (matches) AddGrowth(role, config, index, pair.Value, gameEvent.Count);
        }
        if (gameEvent.Kind == "flying-sword-instant-kill")
        {
            List<RewardInfo> rewards = [];
            for (long index = 0; index < gameEvent.Count; index++)
            {
                if (Has(role, 16) && Random.Shared.Next(100) < Rules.GetProperty("unknownEffectRate").GetInt32())
                    rewards.AddRange([new(0, 33, 100), new(0, 1, 500)]);
                if (Has(role, 58) && Random.Shared.Next(100) < Rules.GetProperty("unknownEffectRate").GetInt32())
                    rewards.AddRange([new(0, 33, 1000), new(0, 1, 50000)]);
            }
            if (rewards.Count > 0) RewardHelper.Apply(role, config, rewards);
        }
        RefreshGrowth(role, config);
    }

    /// <summary>按配置门槛累计进度，完成事实与可升级层数分开保存。</summary>
    /// <param name="role">角色候选。</param><param name="config">固定配置。</param>
    /// <param name="index">现代任务编号。</param><param name="state">任务状态。</param>
    /// <param name="count">新发生的可信数量。</param>
    private static void AddGrowth(RoleInfo role, GameConfig config, int index, AppearanceGrowthInfo state, long count)
    {
        _ = role;
        JsonElement rule = Row(config, "TaskTemplateAddUpConfig", index);
        int target = rule.GetProperty("target").GetInt32(), maximum = rule.GetProperty("maxCnt").GetInt32();
        long available = Math.Max(0, maximum - state.TotalFinish) * (long)target;
        long progress = Math.Min(available, state.Progress + Math.Max(0, count));
        int times = checked((int)(progress / target));
        state.Progress = checked((int)(progress % target));
        state.TotalFinish += times;
        int day = ItemUseCountHelper.CurrentDay();
        if (state.Day != day) { state.Day = day; state.TodayFinish = 0; }
        state.TodayFinish += times;
        if (rule.TryGetProperty("rewards", out _)) state.RewardTimes += times;
    }

    /// <summary>以真实累计充值、当前资产、攻击及穿戴快照核对绝对条件。</summary>
    /// <param name="role">角色事实。</param><param name="config">固定配置。</param>
    private static void RefreshGrowth(RoleInfo role, GameConfig config)
    {
        var adventure = role.Game.FlyingSword.Adventure;
        foreach (var pair in adventure.Growth.ToArray())
        {
            int index = pair.Key;
            JsonElement rule = Row(config, "TaskTemplateAddUpConfig", index);
            long actual = AppearanceConfigHelper.Int(rule, "bigType") switch
            {
                1 => Math.Max(0, ExpHelper.DisplayLevel(role) / 100 - adventure.LevelRewardBaseline) * 100L,
                3 => role.Game.Recharge.TotalCardAmount,
                4 => (long)Math.Max(role.Game.Attributes.GetValueOrDefault(5),
                    Math.Max(role.Game.Attributes.GetValueOrDefault(7), role.Game.Attributes.GetValueOrDefault(9))),
                5 => ItemAmount(role, index == 34 ? 300014 : 270085),
                6 => Currency(role, 33),
                7 => EquipmentTaskCount(role, config, index),
                _ => -1
            };
            if (actual < 0) continue;
            int target = rule.GetProperty("target").GetInt32();
            long observed = pair.Value.TotalFinish * (long)target + pair.Value.Progress;
            if (actual > observed) AddGrowth(role, config, index, pair.Value, actual - observed);
        }
    }

    /// <summary>读取真实背包及乾坤袋持有物品，已穿戴和仓库存放不冒充资产。</summary>
    /// <param name="role">角色事实。</param><param name="id">准确物品编号。</param>
    /// <returns>当前有效持有量。</returns>
    private static long ItemAmount(RoleInfo role, int id) => role.Game.Items
        .Where(value => value.ItemId == id && value.EquipSlot < 0 && value.BagType is 1 or 8)
        .Sum(value => (long)value.Count);

    /// <summary>枚举客户端S48需要的真实奇遇任务编号与状态。</summary>
    /// <param name="role">角色快照。</param><returns>现代成长状态。</returns>
    internal static IEnumerable<(int Index, AppearanceGrowthInfo State)> GrowthStates(RoleInfo role) =>
        role.Game.FlyingSword.Adventure.Growth.OrderBy(pair => pair.Key).Select(pair => (pair.Key, pair.Value));

    /// <summary>供已有C48/4入口兑现奇遇成长，不重复注册协议。</summary>
    /// <param name="role">角色候选。</param><param name="config">固定配置。</param>
    /// <param name="index">真实现代成长编号。</param><returns>属于奇遇时为真。</returns>
    internal static bool TryClaimGrowth(RoleInfo role, GameConfig config, int index)
    {
        RefreshGrowth(role, config);
        if (!role.Game.FlyingSword.Adventure.Growth.TryGetValue(index, out var state)) return false;
        JsonElement rule = Row(config, "TaskTemplateAddUpConfig", index);
        if (rule.TryGetProperty("rewards", out _))
        {
            AppearanceGrowthHelper.ClaimReward(role, config, rule, state);
            state.Level = state.TotalFinish;
        }
        else AppearanceGrowthHelper.ClaimAttribute(rule, state);
        return true;
    }

    /// <summary>重建已兑现成长与当前资产动态属性；装备基础倍率交给装备层执行一次。</summary>
    /// <param name="role">角色事实。</param><param name="config">固定配置。</param>
    /// <returns>当前有效原始属性。</returns>
    internal static IEnumerable<KeyValuePair<int, double>> Attributes(RoleInfo role, GameConfig config)
    {
        foreach (var pair in role.Game.FlyingSword.Adventure.Growth.Where(pair => pair.Value.Level > 0))
        {
            JsonElement rule = Row(config, "TaskTemplateAddUpConfig", pair.Key);
            if (AppearanceConfigHelper.Int(rule, "bigType") == 7) continue;
            if (rule.TryGetProperty("taskAttrs", out var attrs))
                foreach (var attr in AppearanceConfigHelper.ReadAttributes(role, attrs, pair.Value.Level))
                    yield return attr;
        }
        if (Has(role, 24) && Currency(role, 33) > 10000000)
            foreach (int type in new[] { 181, 60, 54 }) yield return new(type, 2500);
    }
}
