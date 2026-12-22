using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>永久属性道具关联的配置成长，复用角色JSON中的准确type/id等级事实。</summary>
internal static class LevelGrowthHelper
{
    internal static readonly int[] Types = [11, 78, 133, 134, 136, 138, 139, 140, 141, 142, 143, 144, 145,
        146, 147, 148, 149, 150, 151, 152, 153, 154, 155, 156, 157, 158, 159, 160, 161,
        28, 162, 163, 164, 165, 167, 168, 169, 170, 171, 172, 173, 174, 175, 176, 179, 180,
        181, 182, 183, 184, 185, 186, 187, 188, 189, 190, 192, 193, 199, 200, 201, 202,
        203, 204, 207, 208, 209, 227, 228, 230, 231, 232, 233, 256, 257, 258, 259, 260, 261, 265];
    internal static readonly int[] DragonTypes = [146, 155, 163, 167, 179, 180, 228];
    internal static readonly Dictionary<int, int> Systems = new()
    {
        [28] = 331, [78] = 465, [133] = 641, [134] = 650, [156] = 683, [159] = 698, [160] = 699,
        [192] = 763, [193] = 764, [204] = 794, [208] = 878, [209] = 890,
        [146] = 656, [155] = 664, [163] = 704, [165] = 715, [167] = 715, [228] = 990,
        [230] = 1031, [231] = 1031, [232] = 1031, [233] = 1031,
        [257] = 1070, [258] = 1070, [259] = 1070, [260] = 1079, [261] = 1079, [265] = 1133
    };

    /// <summary>读取与转职试炼共用的持久等级键，不新增第二份成长状态。</summary>
    /// <param name="role">角色事实。</param><param name="type">配置成长类型。</param>
    /// <param name="id">准确成长分支。</param><returns>当前等级，缺省为零。</returns>
    internal static int Level(RoleInfo role, int type, int id) =>
        role.Game.Counters.GetValueOrDefault($"level-system:{type}:{id}");

    /// <summary>取得真实分支当前配置，损坏等级不能回退为零级重新发放属性。</summary>
    /// <param name="role">候选或已恢复角色。</param><param name="config">固定配置。</param>
    /// <param name="type">已开放类型。</param><param name="id">配置分支。</param>
    /// <returns>当前层配置。</returns>
    internal static JsonElement Current(RoleInfo role, GameConfig config, int type, int id)
    {
        if (!Types.Contains(type) || !Branches(config, type).TryGetProperty(
                id.ToString(CultureInfo.InvariantCulture), out JsonElement levels) ||
            !levels.TryGetProperty(Level(role, type, id).ToString(CultureInfo.InvariantCulture), out JsonElement value))
            throw new InvalidDataException($"成长 {type}/{id} 的等级事实超出固定配置。");
        return value;
    }

    /// <summary>枚举配置实际存在的分支，登录状态与升级入口使用相同目录。</summary>
    /// <param name="config">固定配置。</param><param name="type">已实现的成长类型。</param>
    /// <returns>该类型的id到等级配置。</returns>
    internal static JsonElement Branches(GameConfig config, int type) =>
        config.Entry("LevelTemplate" + type, type);

    /// <summary>校验配置中的全部已保存成长事实，不迁移、不忽略非法的负数或越界分支。</summary>
    /// <param name="role">待重算角色。</param><param name="config">固定配置。</param>
    internal static void Validate(RoleInfo role, GameConfig config)
    {
        foreach ((string key, int value) in role.Game.Counters.Where(pair =>
                     pair.Key.StartsWith("level-system:", StringComparison.Ordinal)))
        {
            string[] parts = key.Split(':');
            if (parts.Length != 3 || !int.TryParse(parts[1], out int type) ||
                !int.TryParse(parts[2], out int id) || value < 0)
                throw new InvalidDataException("成长等级存档键或数值无效。");
            if (Types.Contains(type))
                _ = Current(role, config, type, id);
        }
        AstrolabeHelper.Validate(role, config);
        SweepSkillHelper.Validate(role, config);
    }

    /// <summary>构造真实127/1列表，按已配置分支发送当前层率且不把成长次数逐层相加。</summary>
    /// <param name="role">角色等级事实。</param><param name="config">固定客户端配置。</param>
    /// <returns>各成长type对应的id、level及两种成功率。</returns>
    internal static Dictionary<int, int[]> States(RoleInfo role, GameConfig config)
    {
        Dictionary<int, int[]> result = [];
        foreach (int type in Types)
        {
            List<int> values = [];
            foreach (JsonProperty branch in Branches(config, type).EnumerateObject()
                         .OrderBy(property => int.Parse(property.Name, CultureInfo.InvariantCulture)))
            {
                int id = int.Parse(branch.Name, CultureInfo.InvariantCulture);
                int level = Level(role, type, id);
                JsonElement entry = Current(role, config, type, id);
                var rates = Rates(role, config, entry);
                values.AddRange([id, level, rates.First, 0, rates.Second]);
            }
            result[type] = values.ToArray();
        }
        return result;
    }

    /// <summary>返回两种原始成功率，额外概率读取特殊属性，绝不误用普通PK减伤属性94。</summary>
    /// <param name="role">当前候选。</param><param name="config">固定配置。</param>
    /// <param name="entry">当前成长层配置。</param><returns>万分比cost1/cost2概率。</returns>
    internal static (int First, int Second) Rates(RoleInfo role, GameConfig config, JsonElement entry)
    {
        int type = CombatEffectHelper.Number(entry, "type");
        int extraId = CombatEffectHelper.Number(entry, "rateAdd");
        int extra = extraId == 0 ? 0 : PrivilegeHelper.SpecialAttributes(role, config).GetValueOrDefault(extraId);
        bool guaranteed = PermanentItemRuleHelper.LevelUpgradeAlwaysSucceeds(role, type);
        return (guaranteed ? 10000 :
                Math.Clamp(CombatEffectHelper.Number(entry, "rate", 10000) + extra, 0, 10000),
            entry.TryGetProperty("cost2", out _) ?
                guaranteed ? 10000 :
                    Math.Clamp(CombatEffectHelper.Number(entry, "rate2", 10000) + extra, 0, 10000) : 0);
    }

    /// <summary>按当前层成本尝试一次升级，失败也与扣费同次保存，不虚构失败保底或概率累积。</summary>
    /// <param name="role">失败时整体丢弃的独立角色候选。</param><param name="config">固定配置。</param>
    /// <param name="type">真实成长类型。</param><param name="id">真实配置分支。</param>
    /// <param name="costType">客户端cost1或cost2选择。</param>
    /// <param name="selected">吞噬明确选材；缺省按同部位品阶自动选择。</param><returns>本次是否成功升级。</returns>
    internal static bool Upgrade(RoleInfo role, GameConfig config, int type, int id, int costType,
        IReadOnlyList<(long Uid, int Count)>? selected = null)
    {
        if (!Types.Contains(type) || costType is not (1 or 2) ||
            Systems.TryGetValue(type, out int system) &&
                !role.Game.OpenSystems.Contains(type == 163 && id == 2 ? 705 : system) ||
            type == 179 && !role.Game.OpenSystems.Contains(1081) && !role.Game.OpenSystems.Contains(730))
            throw new GameplayException("该成长入口尚未开启或消耗方式无效。");
        // 乾坤袋只能走配置中的主角色单分支升级，容量随真实成长变化。
        if (type == 227)
            UniverseBagHelper.RequireUpgrade(role, config, id, costType);
        if (type == 208)
        {
            FlyingSwordHelper.RequireOpen(role);
            // 本地服无第五剑的平台授权来源；不能只凭伪造127请求激活。
            if (id is < 1 or > 4 || costType != 1)
                throw new GameplayException("该飞剑分支或激活方式尚未开放。");
        }
        // 配置入口与手写例外共用系统事实，避免只在客户端隐藏入口却允许伪造请求。
        JsonElement baseConfig = config.Entry("LevelTypeBaseConfig", type);
        int sysLimit = CombatEffectHelper.Number(baseConfig, "sysLimit");
        if (sysLimit > 0 && !role.Game.OpenSystems.Contains(sysLimit))
            throw new GameplayException("该成长系统尚未开启。");
        if (baseConfig.TryGetProperty("unLockLimit", out JsonElement unlock))
            RequireLevels(role, unlock);
        // 横扫的官职条件只决定免费路线，不能被通用条件执行器当成付费升级的硬门槛。
        if (type == 134)
            return SweepSkillHelper.Upgrade(role, config, id, costType);
        if (type == 265)
        {
            if (id != 1 || costType != 1) throw new GameplayException("飞升成长分支或消耗方式无效。");
            AscensionHelper.RequireUnlocked(role, config);
        }
        if (type is >= 230 and <= 233)
            AstrolabeHelper.RequireGrowth(role, config, type, id, costType);
        // 创灭先校验准确传承和穿戴，专属天赋交由创灭执行器消费。
        if (type is >= 257 and <= 261)
            CreationGrowthHelper.RequireGrowth(role, config, type, id);
        // 肉身的部位规则由独立模块处理，仍复用同一127等级事实与结果通知。
        if (type == 165)
        {
            if (costType != 1)
                throw new GameplayException("肉身成长没有此种消耗方式。");
            MainlandSupportHelper.UpgradeBodyPart(role, config, id);
            return true;
        }
        JsonElement current = Current(role, config, type, id);
        int nextLevel = checked(Level(role, type, id) + 1);
        if (!Branches(config, type).GetProperty(id.ToString(CultureInfo.InvariantCulture))
                .TryGetProperty(nextLevel.ToString(CultureInfo.InvariantCulture), out JsonElement next))
            throw new GameplayException("该成长已达当前配置上限。");
        if (type == 179 && !ThanosSkillHelper.CanUpgrade(role, config, id, nextLevel))
            throw new GameplayException("该原石的下一层能力尚未具备完整执行条件。");
        RequireUpgrade(role, config, type, id, current, next);
        // 吞噬按真实部位和品阶选择背包实例；明确UID不得改成仅按展示道具号扣除。
        ConsumeDevour(role, config, current, selected);
        string costName = costType == 1 ? "cost1" : "cost2";
        if (!current.TryGetProperty(costName, out JsonElement costs))
            throw new GameplayException("该成长没有此种升级消耗。");
        var rates = Rates(role, config, current);
        int rate = costType == 1 ? rates.First : rates.Second;
        // 专属减耗只作用本系统；不足一份向上取整，免费解锁的零成本不送入支付器。
        double costMultiplier = PermanentItemRuleHelper.LevelCostMultiplier(role, type);
        int specType = CombatEffectHelper.Number(current, "specType");
        int reduction = specType == 0 ? 0 : PrivilegeHelper.SpecialAttributes(role, config).GetValueOrDefault(specType);
        JsonElement reductions = default;
        if (reduction > 0 && config.TryEntry("AttrPowerConfig", 2, out JsonElement specialPower) &&
            specialPower.TryGetProperty(specType.ToString(CultureInfo.InvariantCulture), out JsonElement power))
            power.TryGetProperty("reduceItem", out reductions);
        RewardHelper.Consume(role, config, RewardHelper.Read(costs).Select(cost =>
            new RewardInfo(cost.Type, cost.Id, checked((long)Math.Ceiling(cost.Count * costMultiplier *
                (reductions.ValueKind == JsonValueKind.Array && reductions.EnumerateArray().Any(row =>
                    CombatEffectHelper.Number(row, "id") == cost.Id &&
                    CombatEffectHelper.Number(row, "type") == cost.Type) ? Math.Max(0, 1 - reduction / 10000d) : 1)))))
            .Where(cost => cost.Count != 0));
        bool success = Random.Shared.Next(10000) < rate;
        if (success)
        {
            // 打造值属于部位，只扣当前层门槛；须在推进等级前读取成本。
            if (type == 260)
                CreationEquipmentHelper.ConsumeGrowthExperience(role, config, id);
            role.Game.Counters[$"level-system:{type}:{id}"] = nextLevel;
            // 等级与该层解锁道具同次保存，重复升级请求无法再次获得同层奖励。
            if (next.TryGetProperty("rewards", out JsonElement rewards))
                RewardHelper.Apply(role, config, RewardHelper.Read(rewards));
            GameplayEventHelper.OnEvent(role, config, new GameplayEvent("level-growth", type, 1, role.MapId));
        }
        return success;
    }

    /// <summary>识别固定九阶剑魂道具的准确目标等级，不把全部useType6开放成任意成长直升。</summary>
    /// <param name="entry">ItemConfig准确条目。</param><returns>属于已接通的剑魂道具时为真。</returns>
    internal static bool IsTargetItem(JsonElement entry)
    {
        int itemId = CombatEffectHelper.Number(entry, "id");
        return itemId is >= 213301 and <= 213309 && CombatEffectHelper.Number(entry, "useType") == 6 &&
            entry.TryGetProperty("useArg", out JsonElement arguments) && arguments.ValueKind == JsonValueKind.Array &&
            arguments.GetArrayLength() == 1 && arguments[0].ValueKind == JsonValueKind.Array &&
            arguments[0].GetArrayLength() == 3 && arguments[0][0].GetInt32() == 180 &&
            arguments[0][1].GetInt32() == 1 && arguments[0][2].GetInt32() == itemId - 213300;
    }

    /// <summary>使用已由外层扣除的剑魂道具，严格逐阶替换成长来源，不叠加物品展示镜像属性。</summary>
    /// <param name="role">失败整体丢弃的角色候选。</param><param name="config">固定配置。</param>
    /// <param name="entry">已核实物品。</param><param name="count">本次使用数量，剑魂只允许一件。</param>
    internal static void UseTargetItem(RoleInfo role, GameConfig config, JsonElement entry, int count)
    {
        if (count != 1 || !IsTargetItem(entry))
            throw new GameplayException("剑魂道具或使用数量无效。");
        int target = entry.GetProperty("useArg")[0][2].GetInt32();
        if (target != Level(role, 180, 1) + 1)
            throw new GameplayException("请按剑魂当前等阶依次激活，已激活等阶不能重复使用。");
        JsonElement current = Current(role, config, 180, 1);
        JsonElement next = Branches(config, 180).GetProperty("1").GetProperty(target.ToString(CultureInfo.InvariantCulture));
        RewardInfo[] costs = RewardHelper.Read(current.GetProperty("cost1")).ToArray();
        if (costs.Length != 1 || costs[0].Type != 1 || costs[0].Id != CombatEffectHelper.Number(entry, "id") ||
            costs[0].Count != count)
            throw new InvalidDataException("剑魂道具与当前成长成本不一致。");
        if (entry.TryGetProperty("cond", out JsonElement conditions))
            GameplayConditionHelper.Require(role, config, conditions);
        RequireUpgrade(role, config, 180, 1, current, next);
        // 本方法不再次扣物品；学习事实由调用方与原始使用消耗在同一角色快照保存。
        role.Game.Counters["level-system:180:1"] = target;
        GameplayEventHelper.OnEvent(role, config, new GameplayEvent("level-growth", 180, 1, role.MapId));
    }

    /// <summary>升级与精确道具激活共用前置和下一层技能校验，所有验证均在支付前执行。</summary>
    /// <param name="role">候选角色。</param><param name="config">固定配置。</param>
    /// <param name="type">成长类型。</param><param name="id">分支。</param>
    /// <param name="current">升级成本所在层。</param><param name="next">准备获得的下一层。</param>
    private static void RequireUpgrade(RoleInfo role, GameConfig config, int type, int id,
        JsonElement current, JsonElement next)
    {
        if (current.TryGetProperty("levelTypeLimit", out JsonElement requirements))
            RequireLevels(role, requirements);
        BagHelper.CheckPropertyLimits(role, current, config);
        if (current.TryGetProperty("posLimit", out JsonElement position))
        {
            int slot = position.ValueKind == JsonValueKind.Array ? position[role.Job - 1].GetInt32() : position.GetInt32();
            if (!role.Game.Items.Any(item => item.EquipSlot == slot))
                throw new GameplayException("请先穿戴该成长对应部位的装备。");
        }
        if (current.TryGetProperty("taskLimit", out JsonElement tasks) &&
            !GameplayConditionHelper.TaskLimitsSatisfied(role, config, tasks))
            throw new GameplayException("尚未完成该成长的前置任务。");
        JsonElement baseConfig = config.Entry("LevelTypeBaseConfig", type);
        int totalLimit = CombatEffectHelper.Number(baseConfig, "totalLvLimit");
        if (totalLimit > 0 && Branches(config, type).EnumerateObject().Sum(branch =>
                Level(role, type, int.Parse(branch.Name, CultureInfo.InvariantCulture))) >= totalLimit)
            throw new GameplayException("该成长的总分配等级已达上限。");
        if (config.TryEntry("LevelTypeIdConfig", type, out JsonElement ids) &&
            ids.TryGetProperty(id.ToString(CultureInfo.InvariantCulture), out JsonElement idConfig) &&
            idConfig.TryGetProperty("unLockLimit", out JsonElement unlock))
            RequireLevels(role, unlock);
        if (type is >= 200 and <= 203 && Level(role, 199, type - 199) <
            config.Table("MiscConfig").GetProperty("ThorBattleBodyCheckLv").GetInt32())
            throw new GameplayException("对应凝体尚未达到炼身开放等级。");
        // 末阶JSON重复了右足并漏掉两部位；UI明确全部部位同阶，按UI补足十个真实前置。
        if (type == 167 && Enumerable.Range(1, 10).Any(part =>
                Level(role, 165, part) < Level(role, type, id) + 1))
            throw new GameplayException("肉身全部十个部位尚未达到套装所需等阶。");
        if (current.TryGetProperty("cond", out JsonElement conditions))
            GameplayConditionHelper.Require(role, config, conditions);
        if (type == 179 || type is >= 257 and <= 261)
            return;
        // 当前层替换的技能必须均有脚本执行路径，不能支付后留下纯显示能力。
        if (next.TryGetProperty("skills", out JsonElement skills))
            foreach (string job in new[] { "0", role.Job.ToString(CultureInfo.InvariantCulture) }.Distinct())
                if (skills.TryGetProperty(job, out JsonElement values) &&
                    values.EnumerateArray().Any(value => !SkillRegistry.CanCreate(value.GetInt32(), config)))
                    throw new GameplayException("下一层技能能力尚未完整接入。");
    }

    /// <summary>读取当前层的普通属性来源，特殊属性category=2留给0/62单独同步。</summary>
    /// <param name="role">已经激活分支的角色。</param><param name="entry">当前层配置。</param>
    /// <returns>按通用和职业顺序排列的原始属性。</returns>
    internal static IEnumerable<KeyValuePair<int, double>> Attributes(RoleInfo role, JsonElement entry)
    {
        if (!entry.TryGetProperty("attrs", out JsonElement attributes) || attributes.ValueKind != JsonValueKind.Object)
            yield break;
        foreach (string key in new[] { "0", role.Job.ToString(CultureInfo.InvariantCulture) }.Distinct())
            if (attributes.TryGetProperty(key, out JsonElement rows))
                foreach (JsonElement row in rows.EnumerateArray())
                    if (CombatEffectHelper.Number(row, "category") != 2)
                        yield return new(CombatEffectHelper.Number(row, "type"),
                            row.GetProperty("value").GetDouble());
    }

    /// <summary>收集火龙成长当前有效的特殊属性，同一specAttr和attrs镜像只采用specAttr。</summary>
    /// <param name="role">角色成长事实。</param><param name="config">固定配置。</param>
    /// <returns>特殊属性编号和值。</returns>
    internal static IEnumerable<KeyValuePair<int, int>> SpecialAttributes(RoleInfo role, GameConfig config)
    {
        foreach (int type in Types.Where(type => !(type >= 257 && type <= 261) && type != 265))
            foreach (JsonProperty branch in Branches(config, type).EnumerateObject())
            {
                int id = int.Parse(branch.Name, CultureInfo.InvariantCulture);
                if (Level(role, type, id) <= 0) continue;
                JsonElement entry = Current(role, config, type, id);
                HashSet<int> explicitTypes = [];
                if (entry.TryGetProperty("specAttr", out JsonElement attributes))
                    foreach (JsonElement row in attributes.EnumerateArray())
                    {
                        int attributeType = CombatEffectHelper.Number(row, "type");
                        explicitTypes.Add(attributeType);
                        yield return new(attributeType, CombatEffectHelper.Number(row, "value"));
                    }
                if (!entry.TryGetProperty("attrs", out JsonElement ordinary))
                    continue;
                // category2只同步到特殊属性；specAttr已提供的同号镜像不能再贡献一次。
                foreach (string job in new[] { "0", role.Job.ToString(CultureInfo.InvariantCulture) }.Distinct())
                    if (ordinary.TryGetProperty(job, out JsonElement rows))
                        foreach (JsonElement row in rows.EnumerateArray())
                            if (CombatEffectHelper.Number(row, "category") == 2 &&
                                !explicitTypes.Contains(CombatEffectHelper.Number(row, "type")))
                                yield return new(CombatEffectHelper.Number(row, "type"),
                                    CombatEffectHelper.Number(row, "value"));
            }
    }

    /// <summary>读取成长当前层技能与最高剑修分身里程碑，升级替换前一层而非永久累积。</summary>
    /// <param name="role">已提交角色。</param><param name="config">固定配置。</param>
    /// <returns>当前有效技能编号。</returns>
    internal static IEnumerable<int> SkillIds(RoleInfo role, GameConfig config)
    {
        foreach (int type in Types.Where(type => type != 179 && (type is < 257 or > 261)))
            foreach (JsonProperty branch in Branches(config, type).EnumerateObject())
            {
                int id = int.Parse(branch.Name, CultureInfo.InvariantCulture);
                if (Level(role, type, id) <= 0) continue;
                JsonElement entry = Current(role, config, type, id);
                if (!entry.TryGetProperty("skills", out JsonElement skills)) continue;
                foreach (string job in new[] { "0", role.Job.ToString(CultureInfo.InvariantCulture) }.Distinct())
                    if (skills.TryGetProperty(job, out JsonElement values))
                        foreach (JsonElement value in values.EnumerateArray())
                            yield return value.GetInt32();
            }
        // UI里程碑才授予分身；24/27/30级逐阶替换，只加入当前最高档技能。
        int cloneSkill = DragonSwordHelper.CloneSkillId(role);
        if (cloneSkill > 0)
            yield return cloneSkill;
        // 原石被动拥有与通用效果不同的UI语义，只从专属执行模块取得能力列表。
        foreach (int skillId in ThanosSkillHelper.GetSkillIds(role, config))
            yield return skillId;
        foreach (JsonElement suit in GrowthSuits(role, config))
            if (suit.TryGetProperty("skill", out JsonElement skills))
                foreach (JsonElement value in skills.EnumerateArray())
                    yield return value.GetInt32();
    }

    /// <summary>按客户端件数门槛选择每组最高共鸣；不同件数组叠加，相同组低阶不重复贡献。</summary>
    /// <param name="role">真实成长事实。</param><param name="config">固定套装配置。</param>
    /// <returns>当前已激活的共鸣配置。</returns>
    internal static IEnumerable<JsonElement> GrowthSuits(RoleInfo role, GameConfig config)
    {
        foreach (int type in Types)
        {
            if (!config.TryEntry("LevelTypeSuitConfig", type, out JsonElement groups))
                continue;
            int[] levels = Branches(config, type).EnumerateObject().Select(branch =>
                Level(role, type, int.Parse(branch.Name, CultureInfo.InvariantCulture))).OrderDescending().ToArray();
            foreach (JsonProperty group in groups.EnumerateObject())
            {
                int number = int.Parse(group.Name, CultureInfo.InvariantCulture);
                if (number < 1 || number > levels.Length || levels[number - 1] <= 0) continue;
                JsonElement active = group.Value.EnumerateObject().Select(pair => pair.Value)
                    .Where(row => CombatEffectHelper.Number(row, "needLv") <= levels[number - 1])
                    .OrderByDescending(row => CombatEffectHelper.Number(row, "needLv")).FirstOrDefault();
                if (active.ValueKind == JsonValueKind.Object) yield return active;
            }
        }
    }

    /// <summary>验证准确的type/id/level三元组前置。</summary>
    /// <param name="role">当前事实。</param><param name="requirements">固定前置列表。</param>
    private static void RequireLevels(RoleInfo role, JsonElement requirements)
    {
        foreach (JsonElement requirement in requirements.EnumerateArray())
            if (requirement.ValueKind != JsonValueKind.Array || requirement.GetArrayLength() != 3 ||
                GameplayConditionHelper.Level(role, requirement[0].GetInt32(), requirement[1].GetInt32()) < requirement[2].GetInt32())
                throw new GameplayException("尚未达到该成长分支的前置等级。");
    }

    /// <summary>消费主背包或乾坤袋中的吞噬材料；选材仍验证部位、品阶、数量且不消费身上装备。</summary>
    /// <param name="role">失败整体丢弃的候选。</param><param name="config">固定配置。</param>
    /// <param name="current">当前成本层。</param><param name="selected">客户端明确选择，空时稳定自动选择。</param>
    private static void ConsumeDevour(RoleInfo role, GameConfig config, JsonElement current,
        IReadOnlyList<(long Uid, int Count)>? selected)
    {
        if (!current.TryGetProperty("cost4", out JsonElement costs) || costs.GetArrayLength() == 0)
        {
            if (selected is { Count: > 0 }) throw new GameplayException("该成长不接受吞噬选材。");
            return;
        }
        int slot = current.GetProperty("posLimit").GetInt32();
        Dictionary<long, int> remaining = selected is { Count: > 0 }
            ? selected.ToDictionary(value => value.Uid, value => value.Count) : [];
        if (remaining.Values.Any(value => value <= 0)) throw new GameplayException("吞噬数量无效。");
        foreach (JsonElement cost in costs.EnumerateArray())
        {
            int required = cost.GetProperty("count").GetInt32(), rank = CombatEffectHelper.Number(cost, "itemRank");
            // 显式UID和自动选材都可来自乾坤袋，仓库和已穿戴实例始终排除。
            foreach (ItemInfo item in role.Game.Items.Where(item => item.BagType is 1 or 8 && item.EquipSlot < 0)
                         .OrderBy(item => item.Uid).ToArray())
            {
                JsonElement entry = BagHelper.ItemConfig(config, item.ItemId);
                JsonElement description = config.Table("ItemDescConfig").GetProperty(entry.GetProperty("descIndex").GetInt32().ToString(CultureInfo.InvariantCulture));
                if (CombatEffectHelper.Number(entry, "itemRank") < rank ||
                    !description.TryGetProperty("pos", out JsonElement positions) ||
                    !positions.EnumerateArray().Any(position => position.GetInt32() == slot)) continue;
                int take = Math.Min(required, remaining.Count > 0 || selected is { Count: > 0 }
                    ? remaining.GetValueOrDefault(item.Uid) : item.Count);
                if (take <= 0 || take > item.Count) continue;
                BagHelper.Remove(role, item.Uid, take);
                if (selected is { Count: > 0 }) remaining[item.Uid] -= take;
                required -= take;
                if (required == 0) break;
            }
            if (required > 0) throw new GameplayException("符合部位与品阶的吞噬材料不足。");
        }
        if (remaining.Values.Any(value => value != 0)) throw new GameplayException("选中的吞噬材料不符合本层消耗。");
    }

    /// <summary>按客户端角色战斗属性条件执行组内AND，未知条件不作为满足处理。</summary>
    /// <param name="role">带完整面板的候选角色。</param><param name="group">一个OR分支。</param>
    /// <returns>组内所有条件已确认且均满足时为true。</returns>
    private static bool PassGroup(RoleInfo role, JsonElement group)
    {
        if (group.ValueKind != JsonValueKind.Array || group.GetArrayLength() == 0)
            return false;
        foreach (JsonElement condition in group.EnumerateArray())
        {
            if (CombatEffectHelper.Number(condition, "type") != 27 ||
                !condition.TryGetProperty("limit", out JsonElement limits))
                return false;
            foreach (JsonElement limit in limits.EnumerateArray())
            {
                int id = limit.GetProperty("id").GetInt32();
                double actual = id == 237 ? role.Game.Currencies
                    .Where(currency => currency.Type == 60).Sum(currency => (double)currency.Amount) :
                    role.Game.Attributes.GetValueOrDefault(id);
                double expected = limit.GetProperty("value").GetDouble();
                bool passed = limit.GetProperty("type").GetString() switch
                {
                    ">=" => actual >= expected, ">" => actual > expected, "<=" => actual <= expected,
                    "<" => actual < expected, "==" => actual == expected, "!=" => actual != expected,
                    _ => false
                };
                if (!passed) return false;
            }
        }
        return true;
    }
}
