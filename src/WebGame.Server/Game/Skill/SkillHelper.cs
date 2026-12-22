using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>沿真实职业、等级和消耗配置维护技能事实，不用旧版书名推断技能效果。</summary>
internal static partial class SkillHelper
{
    /// <summary>验证主角色逐级学习请求，在同一候选内扣除配置准确指定的技能书并更新学习事实。</summary>
    /// <param name="role">尚未提交的独立角色快照。</param><param name="config">固定客户端配置。</param>
    /// <param name="roleId">当前只支持主角色零。</param><param name="index">真实SkillLevelConfig技能位置。</param>
    /// <param name="level">必须是尚未学习的下一级，不能跳级或重复扣书。</param>
    /// <param name="job">当前职业，或配置明确允许的通用职业零。</param>
    /// <param name="subJob">当前转职分支，通用0/0技能允许传零。</param>
    /// <exception cref="GameplayException">配置、职业、顺序、前置条件或准确消耗无法核对时保留技能书。</exception>
    public static void Learn(RoleInfo role, GameConfig config, int roleId, int index, int level, int job, int subJob)
    {
        if (index is >= 669 and <= 671)
        {
            LearnFlyingSword(role, config, roleId, index, level, job, subJob);
            return;
        }
        if (roleId != 0 || job != 0 && job != role.Job ||
            (job == 0 ? subJob != 0 : subJob != role.Game.SubJob) || role.Job is < 1 or > 3)
            throw new GameplayException("技能书与当前角色职业不符。");
        int currentLevel = role.Game.Skills.TryGetValue(index, out RoleSkillInfo? current) ? current.Level : 0;
        // 已学会同级的技能书按1万非流通灵符回收，技能书本体从候选扣除。
        if (currentLevel >= level && level > 0)
        {
            JsonElement learned = LevelConfig(config, index, level, job, subJob);
            RewardInfo book = ReadBookCost(learned, "cost");
            RewardHelper.Consume(role, config, [book]);
            RewardHelper.Apply(role, config, [new RewardInfo(0, 33, 10000)]);
            return;
        }
        // 以客户端实际发送的目标等级核对消耗，不把重复请求当成继续升一级。
        if (index <= 0 || level <= 0 || (long)currentLevel + 1 != level)
            throw new GameplayException("需要先学习前一级，技能书已保留。");
        JsonElement entry = LevelConfig(config, index, level, job, subJob);
        CheckConditions(role, config, entry);
        if (entry.GetProperty("job").GetInt32() != job || entry.GetProperty("subJob").GetInt32() != subJob ||
            entry.GetProperty("id").GetInt32() != index || entry.GetProperty("lv").GetInt32() != level)
            throw new GameplayException("技能配置分支与请求不符，技能书已保留。");
        RewardInfo cost = ReadBookCost(entry, "cost");
        int itemId = cost.Id;
        JsonElement item = BagHelper.ItemConfig(config, itemId);
        bool ordinaryBook = item.TryGetProperty("useArg", out JsonElement arguments) &&
            arguments.ValueKind == JsonValueKind.Array && arguments.GetArrayLength() == 4 &&
            arguments[0].GetInt32() == index && arguments[1].GetInt32() == level &&
            arguments[2].GetInt32() == job && arguments[3].GetInt32() == subJob;
        bool branchBook = subJob > 0 && item.TryGetProperty("jumpUse", out JsonElement jump) &&
            jump.GetProperty("type").GetInt32() == 26 && jump.GetProperty("jump").GetInt32() == 1183 &&
            jump.GetProperty("id").GetInt32() == index;
        if (!ordinaryBook && !branchBook)
            throw new GameplayException("技能书配置不符合当前职业学习规则。");
        CheckConditions(role, config, item);
        // 描述类别51才是固定主包的职业书入口；旧useType26四元组不能统一解释为新版参数。
        if (!item.TryGetProperty("descIndex", out JsonElement descriptionId) ||
            !config.TryEntry("ItemDescConfig", descriptionId.GetInt32(), out JsonElement description) ||
            (!branchBook && description.GetProperty("type").GetInt32() != 51))
            throw new GameplayException("该道具不是当前客户端的技能书入口，物品已保留。");
        RewardHelper.Consume(role, config, [cost]);
        role.Game.Skills[index] = new RoleSkillInfo
        {
            Index = index, Level = level, IsGod = current?.IsGod ?? 0
        };
        GameplayEventHelper.OnEvent(role, config, new GameplayEvent("item-use", itemId, cost.Count, role.MapId));
    }

    /// <summary>学习准确的三本飞剑神技；购买只发书，本方法才消费书并产生学习事实。</summary>
    /// <param name="role">独立角色候选。</param><param name="config">真实技能配置。</param>
    /// <param name="roleId">仅主角色零。</param><param name="index">669至671。</param>
    /// <param name="level">仅一级。</param><param name="job">通用零或当前职业。</param>
    /// <param name="subJob">通用零。</param>
    private static void LearnFlyingSword(RoleInfo role, GameConfig config, int roleId, int index,
        int level, int job, int subJob)
    {
        int required = (index - 668) * 5;
        if (roleId != 0 || level != 1 || job != 0 && job != role.Job || subJob != 0 ||
            role.Game.Skills.TryGetValue(index, out RoleSkillInfo? learned) && learned.Level > 0 ||
            FlyingSwordHelper.Level(role) < required)
            throw new GameplayException($"飞剑神技需要达到{required}段且尚未学习，技能书已保留。");
        JsonElement entry = LevelConfig(config, index, 1, 0, 0);
        RewardInfo cost = ReadBookCost(entry, "cost");
        if (cost.Id != index + 20619 || cost.Count != 1)
            throw new InvalidDataException("飞剑神技书配置与学习入口不符。");
        // 只接通这三本通用书，不能借此放宽其他职业书的来源校验。
        RewardHelper.Consume(role, config, [cost]);
        role.Game.Skills[index] = new RoleSkillInfo { Index = index, Level = 1 };
        GameplayEventHelper.OnEvent(role, config, new GameplayEvent("item-use", cost.Id, 1, role.MapId));
    }

    /// <summary>提供客户端全量技能槽，包括尚未学习的零级条目，保证后续单条更新存在目标字典。</summary>
    /// <param name="role">已提交角色快照。</param><param name="config">固定客户端技能表。</param>
    /// <returns>按索引排序、没有共享可变记录的技能槽。</returns>
    public static RoleSkillInfo[] Entries(RoleInfo role, GameConfig config)
    {
        List<RoleSkillInfo> result = [];
        foreach (JsonProperty index in config.Table("SkillLevelConfig").EnumerateObject())
        {
            int key = int.Parse(index.Name, CultureInfo.InvariantCulture);
            // 客户端getBaseCfg同时包含当前职业与通用0/0槽，不应让通用书学成后没有显示位置。
            if (!TryLevelConfig(config, key, 1, role.Job, role.Game.SubJob, out _))
                continue;
            result.Add(role.Game.Skills.TryGetValue(key, out RoleSkillInfo? learned)
                ? learned.Clone() : new RoleSkillInfo { Index = key });
        }
        return result.OrderBy(skill => skill.Index).ToArray();
    }

    /// <summary>从已学技能等级配置生成可用技能池，保留原有普通攻击并排除被动技能。</summary>
    /// <param name="role">已提交角色。</param><param name="config">固定技能配置。</param>
    /// <returns>去重、稳定排序的真实战斗技能编号。</returns>
    public static int[] SkillIds(RoleInfo role, GameConfig config)
    {
        HashSet<int> ids = [];
        foreach (int value in AllSkillIds(role, config))
        {
            JsonElement template = config.Entry("SkillsConfig", value);
            if (!template.TryGetProperty("passive", out JsonElement passive) ||
                passive.ValueKind == JsonValueKind.Number && passive.TryGetInt32(out int flag) && flag == 0)
                ids.Add(value);
        }
        return ids.Order().ToArray();
    }

    /// <summary>读取真实已学及穿戴装备的完整技能来源，包含用于战斗被动检测的技能。</summary>
    /// <param name="role">角色快照。</param><param name="config">固定配置。</param>
    /// <returns>稳定、去重且包含被动的技能编号；龙卫分身仅保留当前全部来源中的最高档。</returns>
    public static int[] AllSkillIds(RoleInfo role, GameConfig config)
    {
        // 同一角色快照在一帧内会被多次询问技能池，命中缓存避免重复遍历八类来源。
        int signature = ReplacementSignature(role);
        if (allSkillIdsCache.TryGetValue(role, out SkillPoolCache? cached) && cached.Signature == signature)
            return cached.Ids;
        int[] computed = ComputeAllSkillIds(role, config);
        allSkillIdsCache.AddOrUpdate(role, new SkillPoolCache(computed, signature, computed.ToHashSet()));
        return computed;
    }

    /// <summary>返回共享只读技能池集合，供技能上下文复用，避免每次100ms时钟重建哈希集合。</summary>
    /// <param name="role">角色快照。</param><param name="config">固定技能配置。</param>
    /// <returns>随角色缓存回收的技能编号集合，调用方不得修改。</returns>
    public static HashSet<int> AllSkillIdSet(RoleInfo role, GameConfig config)
    {
        // 先走数组缓存刷新，确保签名变化时同步更新集合缓存。
        AllSkillIds(role, config);
        // 缓存条目与角色对象同生命周期，命中时直接复用集合。
        return allSkillIdsCache.TryGetValue(role, out SkillPoolCache? cached) ? cached.Set : [];
    }

    /// <summary>计算技能池来源签名，用于判断缓存是否仍然有效。</summary>
    /// <param name="role">角色快照。</param><returns>由已学技能与未过期替换技能共同决定的签名。</returns>
    private static int ReplacementSignature(RoleInfo role)
    {
        int signature = 0;
        long now = Environment.TickCount64;
        // 已学技能的等级与神技标记若被原地修改也必须失效缓存。
        foreach (RoleSkillInfo skill in role.Game.Skills.Values)
            signature = HashCode.Combine(signature, skill.Index, skill.Level, skill.IsGod);
        // 只有替换技能会改变战斗技能池，其他效果和运行时冷却不影响来源。
        foreach (CombatEffectInfo effect in role.Combat.Effects.Values)
            if (effect.ReplacementSkill > 0 && effect.ExpiresAt > now)
                signature = HashCode.Combine(signature, effect.ReplacementSkill, effect.StartedAt);
        return signature;
    }

    /// <summary>技能池缓存条目，随角色快照对象生命周期自动回收。</summary>
    /// <param name="Ids">已计算的技能编号。</param><param name="Signature">对应替换技能签名。</param>
    /// <param name="Set">共享只读技能编号集合。</param>
    private sealed record SkillPoolCache(int[] Ids, int Signature, HashSet<int> Set);

    private static readonly ConditionalWeakTable<RoleInfo, SkillPoolCache> allSkillIdsCache = new();

    /// <summary>按全部来源重建技能池，供缓存包装调用。</summary>
    /// <param name="role">角色快照。</param><param name="config">固定配置。</param>
    /// <returns>稳定、去重且包含被动的技能编号。</returns>
    private static int[] ComputeAllSkillIds(RoleInfo role, GameConfig config)
    {
        HashSet<int> ids = [10001];
        foreach (int id in EquipHelper.SkillIds(role, config))
            ids.Add(id);
        ids.UnionWith(DressHelper.SkillIds(role, config));
        ids.UnionWith(TitleHelper.SkillIds(role, config));
        ids.UnionWith(LevelGrowthHelper.SkillIds(role, config));
        ids.UnionWith(AscensionRoadHelper.SkillIds(role, config));
        ids.UnionWith(CelestialDharmakayaHelper.SkillIds(role, config));
        ids.UnionWith(StrongerPkMechanicsHelper.HeavenSkillIds(role, config));
        ids.UnionWith(MainlandEngravingHelper.SkillIds(role, config));
        // 特权332明确授予职业被动；没有替换ID的进化说明不能凭编号运算生成技能。
        ids.UnionWith(PermanentItemRuleHelper.AdditionalSkillIds(role, config));
        foreach (RoleSkillInfo skill in role.Game.Skills.Values.OrderBy(skill => skill.Index))
        {
            if (skill.Level <= 0)
                continue;
            JsonElement entry = LevelConfig(config, skill.Index, skill.Level, role.Job, role.Game.SubJob);
            // 客户端只有配置明确给出godskill才替换技能；基础神话实录仍保留原1971000。
            JsonElement skillIds = default;
            bool hasIds = skill.IsGod > 0 && entry.TryGetProperty("godskill", out skillIds) &&
                skillIds.ValueKind == JsonValueKind.Array && skillIds.GetArrayLength() > 0;
            if (!hasIds && !entry.TryGetProperty("skill", out skillIds))
                continue;
            if (skillIds.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException($"技能位置 {skill.Index} 的战斗技能清单格式错误。");
            foreach (JsonElement id in skillIds.EnumerateArray())
            {
                int value = id.GetInt32();
                _ = config.Entry("SkillsConfig", value);
                ids.Add(value);
            }
        }
        // 技能书与剑修可以同时授予分身；高级档替换低级档，不能绕过各档冷却轮流召唤。
        int cloneSkill = ids.Where(id => id is >= 20150000 and <= 20150002).DefaultIfEmpty().Max();
        if (cloneSkill > 0)
            ids.RemoveWhere(id => id is >= 20150000 and <= 20150002 && id != cloneSkill);
        long now = Environment.TickCount64;
        CombatEffectInfo? replacement = role.Combat.Effects.Values
            .Where(effect => effect.ReplacementSkill > 0 && effect.ExpiresAt > now)
            .OrderByDescending(effect => effect.StartedAt).FirstOrDefault();
        if (replacement != null)
        {
            // AIUtil.checkBuffChangeSkill只替换changeBuffSkill=1的技能，并采用最新type22。
            foreach (int id in ids.ToArray())
            {
                JsonElement template = config.Entry("SkillsConfig", id);
                int description = CombatEffectHelper.Number(template, "desc");
                if (config.TryEntry("SkillsDescConfig", description,
                        out JsonElement desc) && CombatEffectHelper.Number(desc, "changeBuffSkill") == 1)
                    ids.Remove(id);
            }
            ids.Add(replacement.ReplacementSkill);
        }
        return StrongerPkMechanicsHelper.HighestZhuxianOnly(ids).Order().ToArray();
    }

    /// <summary>沿客户端原始复合键读取等级，准确分支缺项时才取通用0/0配置。</summary>
    /// <param name="config">固定客户端配置。</param><param name="index">技能索引。</param>
    /// <param name="level">学习等级。</param><param name="job">角色职业。</param><param name="subJob">转职分支。</param>
    /// <returns>独立配置缓存中的只读技能条目。</returns>
    public static JsonElement LevelConfig(GameConfig config, int index, int level, int job, int subJob = 0) =>
        TryLevelConfig(config, index, level, job, subJob, out JsonElement entry)
            ? entry : throw new GameplayException("当前职业没有该技能等级配置，技能书已保留。");

    /// <summary>读取准确job/subJob或通用0/0配置，不回退到其他职业和转职分支。</summary>
    /// <param name="config">固定配置缓存。</param><param name="index">技能位置。</param>
    /// <param name="level">技能等级。</param><param name="job">当前或明确请求的职业。</param><param name="subJob">转职分支。</param>
    /// <param name="entry">找到的只读技能配置。</param><returns>存在准确分支或通用分支时返回true。</returns>
    public static bool TryLevelConfig(GameConfig config, int index, int level, int job, int subJob,
        out JsonElement entry)
    {
        entry = default;
        if (!config.TryEntry("SkillLevelConfig", index, out JsonElement levels) ||
            !levels.TryGetProperty(level.ToString(CultureInfo.InvariantCulture), out JsonElement jobs))
            return false;
        return jobs.TryGetProperty(job.ToString(CultureInfo.InvariantCulture), out JsonElement branches) &&
                branches.TryGetProperty(subJob.ToString(CultureInfo.InvariantCulture), out entry) ||
            jobs.TryGetProperty("0", out branches) && branches.TryGetProperty("0", out entry);
    }

    /// <summary>只读取已恢复的单本技能书成本，未知附加字段、免费脚本学习和多成本分支保留待接入。</summary>
    /// <param name="entry">技能等级配置。</param><param name="field">cost或godcost。</param>
    /// <returns>准确的物品成本。</returns><exception cref="GameplayException">成本格式或语义尚未支持。</exception>
    private static RewardInfo ReadBookCost(JsonElement entry, string field)
    {
        if (!entry.TryGetProperty(field, out JsonElement costs) || costs.ValueKind != JsonValueKind.Array ||
            costs.GetArrayLength() != 1)
            throw new GameplayException("该技能的学习来源尚未接通，技能书已保留。");
        JsonElement cost = costs[0];
        if (cost.ValueKind != JsonValueKind.Object ||
            cost.EnumerateObject().Any(property => property.Name is not ("type" or "id" or "count")) ||
            !cost.TryGetProperty("type", out JsonElement type) || type.GetInt32() != 1 ||
            !cost.TryGetProperty("id", out JsonElement id) || !id.TryGetInt32(out int itemId) || itemId <= 0 ||
            !cost.TryGetProperty("count", out JsonElement count) || !count.TryGetInt32(out int amount) || amount != 1)
            throw new GameplayException("该技能的消耗分支尚未恢复，技能书已保留。");
        return new RewardInfo(1, itemId, amount);
    }

    /// <summary>统一核对实体条件和已开启系统，未恢复的复合限制不能静默略过。</summary>
    /// <param name="role">尚未扣书的候选角色。</param>
    /// <param name="config">用于解析真实装备品阶等表现属性的固定配置。</param>
    /// <param name="entry">技能或书的真实配置。</param>
    private static void CheckConditions(RoleInfo role, GameConfig config, JsonElement entry)
    {
        // 品阶前置必须读取当前实穿装备，不能因调用方漏传配置而永久拒绝学习。
        BagHelper.CheckPropertyLimits(role, entry, config);
        foreach (string field in new[] { "cond", "useCond", "useCount", "levelTypeLimit", "levelTypeUp" })
            if (entry.TryGetProperty(field, out _))
                throw new GameplayException($"该技能的 {field} 条件尚未接通，技能书已保留。");
        if (entry.TryGetProperty("sysId", out JsonElement system) && system.GetInt32() > 0 &&
            !role.Game.OpenSystems.Contains(system.GetInt32()))
            throw new GameplayException("该技能所属系统尚未开放，技能书已保留。");
    }
}
