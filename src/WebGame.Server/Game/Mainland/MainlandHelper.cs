using System.Runtime.CompilerServices;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>大陆进入事实、十八大陆子任务和两种觉醒投资，全部来源于固定客户端配置。</summary>
internal static class MainlandHelper
{
    private static readonly ConditionalWeakTable<GameConfig, MainlandPublicState> publicStates = new();

    /// <summary>新宿主接入玩家前从本服数据库重新恢复公共实体，不沿用上一宿主的不明提交缓存。</summary>
    /// <param name="config">当前宿主配置。</param><param name="serverId">当前服务器编号。</param>
    public static void Initialize(GameConfig config, int serverId)
    {
        // 开服阶段旧宿主已退出；先完整恢复再替换，数据库读取失败不能发布空状态。
        MainlandPublicState restored = new(serverId);
        publicStates.Remove(config);
        publicStates.Add(config, restored);
    }

    /// <summary>取得本宿主公共事实；缺少初始化直接失败，不能伪造空公共状态。</summary>
    /// <param name="config">宿主配置。</param><returns>公共状态服务。</returns>
    public static MainlandPublicState PublicState(GameConfig config) =>
        publicStates.TryGetValue(config, out MainlandPublicState? state) ? state :
            throw new InvalidOperationException("大陆公共状态尚未初始化。");

    /// <summary>读取柱子是否达到配置数量上限。</summary>
    /// <param name="config">固定配置。</param><param name="id">柱子编号。</param>
    /// <returns>已唤醒且服务已初始化时为真。</returns>
    public static bool IsPillarFinished(GameConfig config, int id) =>
        publicStates.TryGetValue(config, out MainlandPublicState? state) &&
        config.TryEntry("LandPreheatRewardConfig", id, out JsonElement pillar) &&
        state.Progress(id) >= Int(pillar, "allCount");

    /// <summary>真实切图成功候选内登记到访大陆，累计最高大陆事实不因回城降低。</summary>
    /// <param name="role">切图候选。</param><param name="config">固定地图目录。</param>
    public static void OnMapEntered(RoleInfo role, GameConfig config)
    {
        foreach (JsonProperty property in config.Table("WorldMapConfig").EnumerateObject())
        {
            JsonElement map = property.Value;
            if (Int(map, "fbId") != role.InstanceId || Int(map, "sceneId") != role.MapId)
                continue;
            int land = int.Parse(property.Name, System.Globalization.CultureInfo.InvariantCulture);
            // 重塑神龙地图配置编号25仍属于十八大陆。
            if (role.InstanceId == 50020 && role.MapId == 7020)
                land = 18;
            if (land is < 1 or > 18)
                continue;
            role.Game.Counters["mainland:land"] = Math.Max(land,
                role.Game.Counters.GetValueOrDefault("mainland:land"));
            role.Game.Counters[$"mainland:entered:{land}"] = 1;
            GameplayEventHelper.OnEvent(role, config,
                new GameplayEvent("mainland-enter", role.InstanceId, 1, role.MapId));
            break;
        }
    }

    /// <summary>将十八大陆真实子系统完成事实投影为主线进度，不消费客户端进度。</summary>
    /// <param name="role">权威角色。</param><param name="config">固定配置。</param>
    /// <param name="chapter">当前章。</param><returns>该章完成进度。</returns>
    public static int TaskProgress(RoleInfo role, GameConfig config, int chapter)
    {
        JsonElement entry = config.Table("LandMainlineTaskEnterConfig").EnumerateObject()
            .Select(value => value.Value).FirstOrDefault(value => Int(value, "chapter") == chapter);
        if (entry.ValueKind != JsonValueKind.Object)
            return 0;
        int type = Int(entry, "type"), merge = Int(entry, "type1");
        if (type > 0)
        {
            int level = role.Game.Counters.GetValueOrDefault($"mainland:level:{type}");
            JsonElement rows = config.Entry("LandMainlineLvConfig", type);
            return !rows.TryGetProperty((level + 1).ToString(), out _) ? 1 : 0;
        }
        if (merge > 0)
            return role.Game.Counters.GetValueOrDefault($"mainland:merge:{merge}") > 0 ? 1 : 0;
        return chapter == 59 ? role.Game.Counters.GetValueOrDefault("mainland:body-progress") >= 100 ? 1 : 0 :
            chapter == 61 && role.Game.Counters.GetValueOrDefault("mainland:choice") > 0 ? 1 : 0;
    }

    /// <summary>升级主线专属子系统，按当前行扣费发奖；保底项累计到配置次数才晋级。</summary>
    /// <param name="role">经济候选。</param><param name="config">固定配置。</param><param name="type">真实type。</param>
    /// <returns>本次是否晋级。</returns>
    public static bool Upgrade(RoleInfo role, GameConfig config, int type)
    {
        RequireCurrent(role, config, "type", type);
        JsonElement rows = config.Entry("LandMainlineLvConfig", type);
        int level = role.Game.Counters.GetValueOrDefault($"mainland:level:{type}");
        if (!rows.TryGetProperty(level.ToString(), out JsonElement row) ||
            !rows.TryGetProperty((level + 1).ToString(), out _))
            throw new GameplayException("该大陆任务已达到最高阶段。");
        if (row.TryGetProperty("cond", out JsonElement conditions))
            GameplayConditionHelper.Require(role, config, conditions);
        if (row.TryGetProperty("cost", out JsonElement costs))
            RewardHelper.Consume(role, config, RewardHelper.Read(costs));
        int count = checked(role.Game.Counters.GetValueOrDefault($"mainland:attempt:{type}") + 1);
        int guaranteed = Int(row, "guaranteedCount");
        role.Game.Counters[$"mainland:attempt:{type}"] = count;
        bool upgraded = guaranteed <= 1 || count >= guaranteed;
        if (upgraded)
        {
            // 未恢复原服概率时明确采用配置保底，不编造成功率；次数保留于角色存档。
            role.Game.Counters[$"mainland:level:{type}"] = level + 1;
            role.Game.Counters[$"mainland:attempt:{type}"] = 0;
            if (row.TryGetProperty("reward", out JsonElement rewards))
                RewardHelper.Apply(role, config, RewardHelper.Read(rewards));
        }
        return upgraded;
    }

    /// <summary>单次完成某种觉醒投资，准确三项分别持久化且不能重复扣材。</summary>
    /// <param name="role">候选角色。</param><param name="config">固定配置。</param>
    /// <param name="index">觉醒配方。</param><param name="part">投资位置。</param>
    public static void Invest(RoleInfo role, GameConfig config, int index, int part)
    {
        RequireCurrent(role, config, "type1", index);
        JsonElement row = config.Entry("LandMainlineMergeConfig", index);
        string key = $"mainland:invest:{index}:{part}";
        if (role.Game.Claims.Contains(key))
            return;
        if (part is < 1 or > 3 || !row.GetProperty("invest").TryGetProperty(part.ToString(),
            out JsonElement cost))
            throw new GameplayException("觉醒投资位置无效。");
        RewardHelper.Consume(role, config,
            [new RewardInfo(Int(cost, "type"), Int(cost, "id"), Int(cost, "count"))]);
        role.Game.Claims.Add(key);
    }

    /// <summary>按当前UI觉醒配方消耗旧装备并发新一阶装备，准确退还配置材料。</summary>
    /// <param name="role">候选角色。</param><param name="config">固定配置。</param>
    /// <param name="index">配方。</param><param name="selected">旧装备对应的准确配方索引。</param>
    public static void Merge(RoleInfo role, GameConfig config, int index, int selected)
    {
        RequireCurrent(role, config, "type1", index);
        if (role.Game.Counters.GetValueOrDefault($"mainland:merge:{index}") > 0)
            return;
        JsonElement row = config.Entry("LandMainlineMergeConfig", index);
        for (int part = 1; part <= 3; part++)
            if (!role.Game.Claims.Contains($"mainland:invest:{index}:{part}"))
                throw new GameplayException("请先完成三项觉醒投资。");
        GameplayConditionHelper.Require(role, config, row.GetProperty("cond"));
        if (selected <= 0 || !row.GetProperty("cost").TryGetProperty(selected.ToString(), out JsonElement cost) ||
            !row.GetProperty("reward").TryGetProperty(selected.ToString(), out JsonElement reward))
            throw new GameplayException("觉醒配方选择无效。");
        // 仅补足背包缺少的已穿戴成本；合成直接销毁旧件，不要求临时腾出背包格。
        RewardInfo[] costs = RewardHelper.Read(cost);
        bool alreadyActivatedOrigin = index == 2 && selected == 1 &&
            role.Game.Counters.GetValueOrDefault("doom-sphere:id") == 2;
        if (index == 2 && selected == 1)
        {
            // 伏魔鼎是DoomSphere虚拟法宝，原生合成不创建背包实例；起源已激活则不重复给激活物品。
            if (costs.Length != 1 || costs[0] != new RewardInfo(1, 21136, 1) ||
                role.Game.Counters.GetValueOrDefault("doom-sphere:id") is not (1 or 2) ||
                !alreadyActivatedOrigin && role.Game.Counters.GetValueOrDefault("doom-sphere:level") < 30)
                throw new GameplayException("鬼域伏魔鼎尚未达到觉醒条件。");
            costs = [];
            role.Game.Claims.Add("doom-sphere:consumed-for-origin");
        }
        List<RewardInfo> remaining = costs.Where(value => value.Type != 1).ToList();
        foreach (var group in costs.Where(value => value.Type == 1).GroupBy(value => value.Id))
        {
            long required = group.Sum(value => value.Count);
            // 先合计统一扣物器可用的两个容器，避免乾坤袋已有材料却误删身上装备。
            long available = role.Game.Items.Where(item => item.ItemId == group.Key &&
                item.EquipSlot < 0 && item.BagType is 1 or 8).Sum(item => (long)item.Count);
            long shortage = Math.Max(0, required - available);
            foreach (ItemInfo equipped in role.Game.Items.Where(item => item.ItemId == group.Key &&
                         item.EquipSlot >= 0).OrderBy(item => item.EquipSlot).ToArray())
            {
                int taken = (int)Math.Min(shortage, equipped.Count);
                equipped.Count -= taken;
                shortage -= taken;
                required -= taken;
                if (equipped.Count == 0) role.Game.Items.Remove(equipped);
                if (shortage == 0) break;
            }
            if (required > 0) remaining.Add(new RewardInfo(1, group.Key, required));
        }
        RewardHelper.Consume(role, config, remaining);
        if (!alreadyActivatedOrigin)
            RewardHelper.Apply(role, config, RewardHelper.Read(reward));
        if (row.TryGetProperty("returnItems", out JsonElement returns) &&
            returns.TryGetProperty(selected.ToString(), out JsonElement refunded))
            RewardHelper.Apply(role, config, RewardHelper.Read(refunded));
        role.Game.Counters[$"mainland:merge:{index}"] = selected;
    }

    /// <summary>推进镇狱神躯，门槛和材料来自当前UI配置。</summary>
    /// <param name="role">候选。</param><param name="config">配置。</param>
    public static void ImproveBody(RoleInfo role, GameConfig config)
    {
        RequireChapter(role, config, 59);
        JsonElement row = config.Table("LandMainlineMiscConfig");
        GameplayConditionHelper.Require(role, config, row.GetProperty("shenQuCond"));
        int progress = role.Game.Counters.GetValueOrDefault("mainland:body-progress");
        if (progress >= 100)
            throw new GameplayException("镇狱神躯已经完成。");
        RewardHelper.Consume(role, config, RewardHelper.Read(row.GetProperty("shenQuCost")));
        role.Game.Counters["mainland:body-progress"] = Math.Min(100, progress + 1);
    }

    /// <summary>选择创世或灭界传承，一旦选择不能通过重发请求改变。</summary>
    /// <param name="role">候选。</param><param name="config">配置。</param><param name="choice">1或2。</param>
    public static void Choose(RoleInfo role, GameConfig config, int choice)
    {
        RequireChapter(role, config, 61);
        if (choice is not (1 or 2) || role.Game.Counters.GetValueOrDefault("mainland:choice") > 0)
            throw new GameplayException("传承选择无效或已经完成。");
        GameplayConditionHelper.Require(role, config,
            config.Table("LandMainlineMiscConfig").GetProperty($"option{choice}Cond"));
        role.Game.Counters["mainland:choice"] = choice;
    }

    /// <summary>领取所选传承奖励，选择事实与奖励领取事实分离且持久幂等。</summary>
    /// <param name="role">候选。</param><param name="config">配置。</param><param name="choice">奖励分支。</param>
    public static void ClaimChoice(RoleInfo role, GameConfig config, int choice)
    {
        int selected = role.Game.Counters.GetValueOrDefault("mainland:choice");
        if (choice is not (1 or 2) || selected != choice && selected != 3)
            throw new GameplayException("尚未选择该传承。");
        if (!role.Game.Claims.Add($"mainland:choice-reward:{choice}"))
            return;
        RewardHelper.Apply(role, config, RewardHelper.Read(
            config.Table("LandMainlineMiscConfig").GetProperty($"option{choice}Reward")));
    }

    /// <summary>消费准确创灭同修龙魂并将单线选择扩展为双线，不重复扣物品或重复授予属性。</summary>
    /// <param name="role">独立候选。</param><param name="config">固定配置。</param>
    public static void OpenTogether(RoleInfo role, GameConfig config)
    {
        if (role.Game.Counters.GetValueOrDefault("mainland:choice") == 3)
            throw new GameplayException("创灭同修已经激活。");
        if (!role.Game.OpenSystems.Contains(1079))
            throw new GameplayException("创世灭界尚未开放。");
        JsonElement item = config.Table("ItemConfig").GetProperty("800205");
        if (Int(item, "useType") != 97)
            throw new InvalidDataException("创灭同修龙魂配置不一致。");
        RewardHelper.Consume(role, config, [new RewardInfo(1, 800205, 1)]);
        role.Game.Counters["mainland:choice"] = 3;
    }

    /// <summary>收集已完成投资和子系统贡献；采用当前已获得等级对应的配置行。</summary>
    /// <param name="role">已学事实。</param><param name="config">配置。</param>
    /// <returns>未包含Buff的常驻来源。</returns>
    public static IReadOnlyList<KeyValuePair<int, double>> GetAttributes(RoleInfo role, GameConfig config)
    {
        List<KeyValuePair<int, double>> result = [];
        foreach ((int type, double value) in MainlandSupportHelper.Attributes(role, config))
            result.Add(new(type, value));
        if (role.Game.Counters.GetValueOrDefault("mainland:choice") == 3)
        {
            JsonElement attrs = config.Table("ItemConfig").GetProperty("800205").GetProperty("attr");
            foreach (string branch in new[] { "0", role.Job.ToString() }.Distinct())
                if (attrs.TryGetProperty(branch, out JsonElement values)) AddAttributes(result, values);
        }
        foreach (JsonProperty merge in config.Table("LandMainlineMergeConfig").EnumerateObject())
        {
            JsonElement arrays = merge.Value.GetProperty("investAttr");
            for (int part = 1; part <= arrays.GetArrayLength(); part++)
                if (role.Game.Claims.Contains($"mainland:invest:{merge.Name}:{part}"))
                    AddAttributes(result, arrays[part - 1]);
        }
        foreach (JsonProperty system in config.Table("LandMainlineLvConfig").EnumerateObject())
        {
            int level = role.Game.Counters.GetValueOrDefault($"mainland:level:{system.Name}");
            if (level > 0 && system.Value.TryGetProperty((level - 1).ToString(), out JsonElement row) &&
                row.TryGetProperty("attr", out JsonElement attrs))
                foreach (string branch in new[] { "0", role.Job.ToString() })
                    if (attrs.TryGetProperty(branch, out JsonElement values))
                        AddAttributes(result, values);
        }
        return result;
    }

    /// <summary>汇总原始属性数组，不在此提前展开或合并百分比的计算顺序。</summary>
    /// <param name="result">结果来源。</param><param name="attrs">原始属性。</param>
    private static void AddAttributes(List<KeyValuePair<int, double>> result, JsonElement attrs)
    {
        foreach (JsonElement attr in attrs.EnumerateArray())
        {
            int type = Int(attr, "type");
            result.Add(new(type, attr.GetProperty("value").GetDouble()));
        }
    }

    /// <summary>要求子系统确实对应当前主线，不能提前消耗未来阶段的道具。</summary>
    /// <param name="role">角色。</param><param name="config">配置。</param><param name="field">type或type1。</param>
    /// <param name="value">对应编号。</param>
    private static void RequireCurrent(RoleInfo role, GameConfig config, string field, int value)
    {
        JsonElement entry = config.Table("LandMainlineTaskEnterConfig").EnumerateObject()
            .Select(pair => pair.Value).FirstOrDefault(row => Int(row, field) == value && value > 0);
        if (entry.ValueKind != JsonValueKind.Object)
            throw new GameplayException("大陆子系统配置不存在。");
        RequireChapter(role, config, Int(entry, "chapter"));
    }

    /// <summary>核对当前主线章与完整taskCond，防止脱离公共唤醒前置操作。</summary>
    /// <param name="role">角色。</param><param name="config">配置。</param><param name="chapter">章节。</param>
    private static void RequireChapter(RoleInfo role, GameConfig config, int chapter)
    {
        TaskConfigCache catalog = TaskConfigCache.For(config);
        if (TaskHelper.CurrentChapter(role, catalog) != chapter ||
            !catalog.MainTasks.Values.Any(task => task.Chapter == chapter &&
                TaskHelper.IsAssigned(role, config, task)))
            throw new GameplayException("该大陆主线阶段尚未开放。");
    }

    /// <summary>读取可选整数。</summary><param name="row">对象。</param><param name="name">字段。</param>
    /// <returns>配置整数或零。</returns>
    private static int Int(JsonElement row, string name) => TaskConfigCache.Int(row, name);
}
