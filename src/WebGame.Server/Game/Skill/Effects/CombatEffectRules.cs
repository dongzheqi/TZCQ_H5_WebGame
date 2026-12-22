using System.Text.Json;

namespace WebGame.Server;

/// <summary>集中执行本地效果规则；网络布局沿固定客户端，数值与叠加规则在同目录文档说明。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>读取配置周期；缺省层数控制器按实体100ms时钟推进，其他零周期保持瞬发语义。</summary>
    /// <param name="definition">效果定义。</param><returns>单次推进间隔毫秒。</returns>
    private static int CombatEffectInterval(JsonElement definition)
    {
        int interval = CombatEffectHelper.Number(definition, "interval");
        return interval > 0 ? interval :
            CombatEffectHelper.Number(definition, "type") is 15 or 16 or 21 ? 100 : 0;
    }

    /// <summary>对独立角色候选应用减伤和盾；调用方负责保存、生命变更与状态通知。</summary>
    /// <param name="target">已持目标账号门的角色候选。</param><param name="damage">非负伤害。</param>
    /// <returns>真正扣除生命的伤害。</returns>
    private decimal ApplyRoleCombatDefense(RoleInfo target, decimal damage) =>
        StrongerCombatHelper.LimitDamage(target, config, CombatEffectHelper.Defend(target.Combat, config, damage));

    /// <summary>对持场景门的怪物应用同一减伤和盾规则。</summary>
    /// <param name="target">目标实例。</param><param name="damage">非负伤害。</param>
    /// <returns>真正扣除生命的伤害。</returns>
    private decimal ApplyMonsterCombatDefense(MonsterInfo target, decimal damage)
    {
        // AttrPowerConfig[0][149]明确为受伤上限；破限效果277000提升同一属性，结束自然恢复。
        decimal limit = Math.Max(0, (decimal)CurrentMonsterAttribute(target, 149));
        return CombatEffectHelper.Defend(target.Combat, config, limit > 0 ? Math.Min(damage, limit) : damage);
    }

    /// <summary>从施法快照或目标面板计算效果分量，恢复最大生命一律读目标上限。</summary>
    /// <param name="source">来源角色快照。</param><param name="definition">效果配置。</param>
    /// <param name="target">目标属性快照。</param><param name="job">目标职业。</param>
    /// <returns>向下取整的非负伤害、恢复或盾额度。</returns>
    private static decimal EffectAmount(RoleInfo source, JsonElement definition,
        IReadOnlyDictionary<int, double> target, int job)
    {
        JsonElement args = definition.GetProperty("args");
        int attribute = CombatEffectHelper.Number(args, "b");
        int type = CombatEffectHelper.Number(definition, "type");
        bool useTarget = CombatEffectHelper.Number(args, "i", 0) == 1 ||
            type == 2 && attribute is 0 or 1 or 2 or 3;
        IReadOnlyDictionary<int, double> inputs = useTarget ? target : source.Game.Attributes;
        double value = CombatEffectHelper.Attribute(inputs, attribute, useTarget ? job : source.Job);
        double result = value * CombatEffectHelper.Value(args, "a") + CombatEffectHelper.Value(args, "c");
        return decimal.Floor(type == 1 ? Math.Abs(checked((decimal)result)) :
            Math.Max(0, checked((decimal)result)));
    }

    /// <summary>构造目标面板供普通效果解释器使用，生命上限保持怪物十进制运行值。</summary>
    /// <param name="monster">已持场景门的目标。</param><returns>独立的目标属性快照。</returns>
    private Dictionary<int, double> MonsterEffectAttributes(MonsterInfo monster)
    {
        Dictionary<int, double> result = [];
        JsonElement template = config.Entry("MonstersConfig", monster.Spawn.MonsterId);
        foreach (JsonElement attribute in template.GetProperty("attrs").EnumerateArray())
        {
            int type = attribute.GetProperty("type").GetInt32();
            result[type] = CurrentMonsterAttribute(monster, type);
        }
        result[0] = (double)monster.Hp;
        result[2] = (double)monster.HpMax;
        foreach ((int type, decimal value) in monster.Combat.Resources)
            result[type] = (double)value;
        return result;
    }

    /// <summary>根据目标面板初始化周期分量、护盾和减伤，刷新不重复获得已消费的叠层。</summary>
    /// <param name="effect">新效果。</param><param name="source">施法快照。</param>
    /// <param name="definition">真实效果配置。</param><param name="attributes">目标面板。</param>
    /// <param name="job">目标职业。</param>
    private static void PrepareEffect(CombatEffectInfo effect, RoleInfo source, JsonElement definition,
        IReadOnlyDictionary<int, double> attributes, int job)
    {
        int type = CombatEffectHelper.Number(definition, "type");
        JsonElement args = definition.GetProperty("args");
        if (type == 1)
        {
            effect.Damage = EffectAmount(source, definition, attributes, job);
            // 技能args.d作为本地万分比增强来源，持续伤害只在施加时读取一次。
            if (source.Game.Attributes.Count > 0 &&
                source.Game.Attributes.TryGetValue(756, out double poisonBonus) &&
                IsPeriodicPoisonDefinition(definition))
                effect.Damage = Math.Max(0, decimal.Floor(effect.Damage *
                    Math.Max(0, 1 + (decimal)poisonBonus / 10000m)));
        }
        if (type == 2)
            effect.Recovery = EffectAmount(source, definition, attributes, job);
        if (type == 6)
            effect.Reduction = Math.Clamp((decimal)(CombatEffectHelper.Value(args, "a") +
                CombatEffectHelper.Attribute(attributes, CombatEffectHelper.Number(args, "b"), job) *
                CombatEffectHelper.Value(args, "c") / 10000), 0, 1);
        // 现实原石的准确i3效果按当前UI免控；不能额外授予通用旧模板的30%减伤。
        if (type == 4 && CombatEffectHelper.Number(args, "i", -1) == 3 && effect.Id != 5001900)
            effect.Reduction = Math.Clamp((decimal)CombatEffectHelper.Value(args, "a", .3), 0, 1);
        if (type == 4 && CombatEffectHelper.Number(args, "i", -1) is 2 or 24)
        {
            int attribute = CombatEffectHelper.Number(args, "b", 2);
            double baseline = CombatEffectHelper.Attribute(attributes, attribute, job);
            effect.Shield = Math.Max(0, decimal.Floor((decimal)(baseline *
                CombatEffectHelper.Value(args, "a", 1) + CombatEffectHelper.Value(args, "c"))));
            effect.ShieldRatio = Math.Clamp((decimal)CombatEffectHelper.Value(args, "d", 1), 0, 1);
        }
        if (type == 27)
        {
            effect.Shield = Math.Max(0, decimal.Floor((decimal)(CombatEffectHelper.Attribute(
                attributes, 2, job) * CombatEffectHelper.Value(args, "a") / 10000)));
            effect.ShieldRatio = 1;
            effect.Reflection = Math.Clamp((decimal)CombatEffectHelper.Value(args, "d") / 10000m, 0, 1);
        }
        if (type == 4 && CombatEffectHelper.Number(args, "i", -1) == 29)
        {
            // 神女蔷薇之怒的c/e是配置占位和触发次数，不是生命护盾；d才是最终伤害反弹比例。
            effect.Reflection = Math.Clamp((decimal)CombatEffectHelper.Value(args, "d", 10000) / 10000m, 0, 1);
        }
    }

    /// <summary>仅对已有施毒技能组应用756增强，不扩大为所有持续伤害。</summary>
    /// <param name="definition">效果配置。</param><returns>是否为准确职业持续毒伤。</returns>
    private static bool IsPeriodicPoisonDefinition(JsonElement definition) =>
        CombatEffectHelper.Number(definition, "id") is 1994000 or 89040000 or 87040000 or 88040000 or
            88050000;

    /// <summary>按本地叠加表登记效果，重复刷新保留下一次周期而不饿死治疗或毒。</summary>
    /// <param name="state">目标实例状态。</param><param name="definition">新效果配置。</param>
    /// <param name="effect">新效果快照。</param><param name="removed">被替换的旧效果号。</param>
    /// <param name="targetAttributes">属性强度比较使用的同一目标面板。</param>
    /// <param name="targetJob">目标职业，用于展开综合属性。</param>
    /// <returns>本次是否实际登记。</returns>
    private bool StoreCombatEffect(RoleCombatState state, JsonElement definition,
        CombatEffectInfo effect, out int removed, IReadOnlyDictionary<int, double>? targetAttributes = null,
        int targetJob = 0)
    {
        removed = 0;
        int group = CombatEffectHelper.Number(definition, "group", effect.Id);
        // 心灵各等级配置使用不同组号，仍属于同一负面；较弱等级不能覆盖较强等级。
        if (ThanosSkillHelper.MindHits(effect.Skill) > 0)
        {
            KeyValuePair<int, CombatEffectInfo> activeMind = state.Effects
                .Where(pair => pair.Value.ExpiresAt > effect.StartedAt &&
                    ThanosSkillHelper.MindHits(pair.Value.Skill) > 0)
                .OrderByDescending(pair => pair.Value.Skill).FirstOrDefault();
            if (activeMind.Value is not null && activeMind.Value.Skill > effect.Skill)
                return false;
            if (activeMind.Value is not null && activeMind.Key != group)
            {
                state.Effects.Remove(activeMind.Key);
                removed = activeMind.Value.Id;
            }
        }
        // 蔓延技能只感染自己的毒色，固定五层不受普通直接施毒三层上限截断。
        bool spread = effect.Skill is 88080000 or 88081000 or 88082000 &&
            group == (effect.Skill == 88080000 ? 88050000 :
                effect.Skill == 88081000 ? 88060000 : 88100000);
        if (spread)
            effect.Stacks = 5;
        if (state.Effects.TryGetValue(group, out CombatEffectInfo? previous) &&
            previous.ExpiresAt > effect.StartedAt)
        {
            int overlay = CombatEffectHelper.Number(definition, "overlayType");
            if (overlay == 3)
                return false;
            if (overlay == 5)
            {
                JsonElement old = config.Entry("EffectsConfig", previous.Id);
                if (CombatEffectHelper.Number(old, "lvIndex", previous.Id) >
                    CombatEffectHelper.Number(definition, "lvIndex", effect.Id))
                    return false;
            }
            if (spread)
                effect.Stacks = 5;
            else if (group is 86050000 or 86050001)
                // 冰脉及其移速附属项共用五层边界，不能被overlay5重施覆盖回一层。
                effect.Stacks = Math.Min(5, previous.Stacks + 1);
            else if (group == 87010000)
                // 审判按自身施法计数，真实配置达到十五层（神十层）后由驱散子效果消费。
                effect.Stacks = Math.Min(15, previous.Stacks + 1);
            else if (effect.PoisonMaximumStacks > 0)
                effect.Stacks = previous.SourceActorId == effect.SourceActorId
                    ? Math.Min(Math.Max(effect.PoisonMaximumStacks, previous.Stacks), previous.Stacks + 1) : 1;
            else if (overlay is 1 or 2)
                effect.Stacks = Math.Min(100, previous.Stacks + 1);
            else if (overlay == 0 && effect.Id != SweepSkillHelper.PoisonEffect)
            {
                // 未声明叠层时只保留较强来源，不能让低面板重施覆盖仍有效的高面板效果。
                JsonElement old = config.Entry("EffectsConfig", previous.Id);
                int comparison = CompareCombatEffectStrength(effect, definition, previous, old,
                    targetAttributes, targetJob);
                if (comparison < 0)
                    return false;
                if (comparison == 0)
                    effect.Counter = previous.Counter;
            }
            // 横扫毒按最新施放快照刷新，不叠层、不因新快照较弱拒绝刷新；下一跳仍沿下方原计划。
            // 同组重施只延长有效期，保留首次计划时刻；不同效果周期由新配置继续推进。
            if (previous.NextTickAt != long.MaxValue && effect.NextTickAt != long.MaxValue)
                effect.NextTickAt = Math.Min(previous.NextTickAt, effect.NextTickAt);
            // 客户端同号addBuff会直接返回；先移除再加才能刷新其显示倒计时。
            removed = previous.Id;
        }
        state.Effects[group] = effect;
        return true;
    }

    /// <summary>比较缺省同组效果的实际分量；不为不同机制或互有优劣的效果猜测换算权重。</summary>
    /// <param name="incoming">已准备数值的新效果。</param><param name="definition">新效果定义。</param>
    /// <param name="previous">仍有效的旧效果。</param><param name="old">旧效果定义。</param>
    /// <param name="target">同一目标的面板；属性效果必须提供。</param>
    /// <param name="job">目标职业。</param>
    /// <returns>新效果全不弱时返回零或正数；较弱或不可比较时返回负数以保留旧效果。</returns>
    private int CompareCombatEffectStrength(CombatEffectInfo incoming, JsonElement definition,
        CombatEffectInfo previous, JsonElement old, IReadOnlyDictionary<int, double>? target, int job)
    {
        int type = CombatEffectHelper.Number(definition, "type");
        if (type != CombatEffectHelper.Number(old, "type"))
            return -1;
        JsonElement args = definition.GetProperty("args"), oldArgs = old.GetProperty("args");
        if (type is 1 or 2)
        {
            if ((CombatEffectHelper.Number(args, "b") is 1 or 3) !=
                (CombatEffectHelper.Number(oldArgs, "b") is 1 or 3))
                return -1;
            return (type == 1 ? incoming.Damage * incoming.Stacks : incoming.Recovery * incoming.Stacks)
                .CompareTo(type == 1 ? previous.Damage * previous.Stacks : previous.Recovery * previous.Stacks);
        }
        if (type is 3 or 7 or 21 or 23 or 25 or 28 or 32)
        {
            int output = type is 21 or 32 ? CombatEffectHelper.Number(args, "b") :
                CombatEffectHelper.Number(args, type is 23 or 25 ? "f" : "d",
                    CombatEffectHelper.Number(args, "b"));
            int oldOutput = type is 21 or 32 ? CombatEffectHelper.Number(oldArgs, "b") :
                CombatEffectHelper.Number(oldArgs, type is 23 or 25 ? "f" : "d",
                    CombatEffectHelper.Number(oldArgs, "b"));
            if (target is null || output != oldOutput)
                return -1;
            // 同一目标属性的增益和减益按绝对幅度比较，禁止跨属性相加当作强度。
            double next = CombatEffectHelper.AttributeDelta(incoming, definition, target, job, config);
            double before = CombatEffectHelper.AttributeDelta(previous, old, target, job, config);
            return Math.Sign(next) != Math.Sign(before) && next != 0 && before != 0
                ? -1 : Math.Abs(next).CompareTo(Math.Abs(before));
        }
        if (type is 4 or 6 or 27)
        {
            if (type == 4 && CombatEffectHelper.Number(args, "i", -1) !=
                CombatEffectHelper.Number(oldArgs, "i", -1))
                return -1;
            // 盾额度、吸收率和减伤不可互相换算；任何一项变弱都不覆盖旧效果。
            decimal[] next = [incoming.Shield, incoming.ShieldRatio,
                incoming.ShieldHits > 0 ? incoming.ShieldHits : decimal.MaxValue,
                incoming.Reduction, incoming.Reflection];
            decimal[] before = [previous.Shield, previous.ShieldRatio,
                previous.ShieldHits > 0 ? previous.ShieldHits : decimal.MaxValue,
                previous.Reduction, previous.Reflection];
            if (next.Where((value, index) => value < before[index]).Any())
                return -1;
            return next.Where((value, index) => value > before[index]).Any() ? 1 : 0;
        }
        // 无可量化分量的同号状态仅刷新；不同机制没有规则时保留原效果。
        return incoming.Id == previous.Id ? 0 : -1;
    }

    /// <summary>核对毒免疫、抗晕及指定效果免疫；不把未知mianyitype数字当成全负面免疫。</summary>
    /// <param name="state">目标状态。</param><param name="incoming">待施加的效果配置。</param>
    /// <returns>目标明确免疫此效果时为真。</returns>
    private bool IsEffectImmune(RoleCombatState state, JsonElement incoming)
    {
        int id = CombatEffectHelper.Number(incoming, "id");
        // 太祖施法保护仅屏蔽配置明确标为负面的效果，不误挡普通治疗或增益。
        if (state.UiProtections.Values.Any(value =>
                value.End > Environment.TickCount64 && value.DebuffImmune) &&
            CombatEffectHelper.Number(incoming, "isBuff", -1) == 0)
            return true;
        int type = CombatEffectHelper.Number(incoming, "type");
        int status = incoming.TryGetProperty("args", out JsonElement arguments)
            ? CombatEffectHelper.Number(arguments, "i", -1) : -1;
        foreach (CombatEffectInfo active in state.Effects.Values)
        {
            if (active.ExpiresAt <= Environment.TickCount64)
                continue;
            if (active.Id == 107031000 && IsKnownPoisonEffect(id))
                return true;
            JsonElement definition = config.Entry("EffectsConfig", active.Id);
            if (CombatEffectHelper.Number(definition, "type") != 4)
                continue;
            JsonElement args = definition.GetProperty("args");
            int immunity = CombatEffectHelper.Number(args, "i", -1);
            if (type == 4 && (immunity == 8 && (status is 1 or 9 or 39 or 53 or 69) ||
                active.Id == 5001900 && (status is 1 or 4 or 9 or 19 or 39 or 52 or 53 or 58 or 62 or 63 or 69)))
                return true;
            int excluded = CombatEffectHelper.Number(args, "d", -1);
            if (immunity == 25 && (excluded == id || excluded == type))
                return true;
        }
        return false;
    }

    /// <summary>执行驱散效果选择，i=0清负面、i=1清增益；b指定效果/组，c限制数量。</summary>
    /// <param name="state">目标状态。</param><param name="definition">驱散配置。</param>
    /// <param name="source">施法者资格快照；为空时保留配置数量。</param>
    /// <returns>实际删除的效果快照。</returns>
    private List<CombatEffectInfo> DisperseCombatEffects(RoleCombatState state, JsonElement definition,
        RoleInfo? source = null)
    {
        JsonElement args = definition.GetProperty("args");
        int type = CombatEffectHelper.Number(definition, "type");
        int selector = CombatEffectHelper.Number(args, "i");
        int exact = CombatEffectHelper.Number(args, "b");
        int count = CombatEffectHelper.Number(args, "c", -1);
        if (source is not null)
            count = SkillUiRuleHelper.DispelCount(source, config,
                CombatEffectHelper.Number(definition, "id"), count);
        List<CombatEffectInfo> removed = [];
        long now = Environment.TickCount64;
        // 先固定仍有效的候选，删除根效果后仍须清掉本轮已选中的附属负面。
        foreach ((int group, CombatEffectInfo active) in state.Effects
                     .Where(pair => pair.Value.ExpiresAt > now &&
                         CombatEffectHelper.HasParent(state, pair.Value))
                     .OrderBy(pair => pair.Value.StartedAt).ToArray())
        {
            JsonElement entry = config.Entry("EffectsConfig", active.Id);
            JsonElement activeArgs = entry.GetProperty("args");
            bool matches = type == 9
                ? CombatEffectHelper.Number(entry, "type") == 4 &&
                    CombatEffectHelper.Number(activeArgs, "i", -1) == selector
                : exact > 0 ? exact == active.Id || exact == group
                : CombatEffectHelper.Number(entry, "isBuff") == (selector == 0 ? 0 : 1);
            if (!matches || count == 0)
                continue;
            removed.Add(active.Clone());
            state.Effects.Remove(group);
            if (count > 0)
                count--;
        }
        return removed;
    }

    /// <summary>枚举联合及附带效果，不展开重复或循环引用。</summary>
    /// <param name="definition">根效果。</param><returns>配置顺序的子效果号。</returns>
    private static IEnumerable<int> LinkedCombatEffects(JsonElement definition)
    {
        // 冰脉配置以施加成功被动连接移速效果；只展开已确认的这一对依赖。
        int id = CombatEffectHelper.Number(definition, "id");
        if (id is 86050000 or 186050000)
            yield return id == 86050000 ? 86050001 : 186050001;
        foreach (string field in new[] { "unionBuff", "otherBuffs" })
            if (definition.TryGetProperty(field, out JsonElement children) &&
                children.ValueKind == JsonValueKind.Array)
                foreach (JsonElement child in children.EnumerateArray())
                    // type26的unionBuff是清理目录，不能将敌方减防或伤害施给形态自身。
                    if (child.TryGetInt32(out int id1) &&
                        CombatEffectHelper.Number(definition, "type") != 26)
                        yield return id1;
        if (CombatEffectHelper.Number(definition, "type") == 15 &&
            definition.TryGetProperty("args", out JsonElement args))
        {
            foreach (string field in new[] { "c", "d" })
            {
                int id2 = CombatEffectHelper.Number(args, field);
                if (id2 > 0)
                    yield return id2;
            }
        }
    }

    /// <summary>推进层数控制效果；增长和消耗只修改同一实体的配置目标组。</summary>
    /// <param name="state">所属实例。</param><param name="definition">控制器定义。</param>
    /// <param name="controller">控制器快照。</param><param name="ticks">本次到期周期数。</param>
    private bool AdvanceEffectController(RoleCombatState state, JsonElement definition,
        CombatEffectInfo controller, long ticks)
    {
        int type = CombatEffectHelper.Number(definition, "type");
        // 只有层数型控制器会改变效果属性面板，需要通知调用方全量重算。
        if (type == 21 || type == 3 && CombatEffectHelper.Number(definition.GetProperty("args"), "e") > 0)
        {
            int maximum = type == 21 ? 100 :
                Math.Clamp(CombatEffectHelper.Number(definition.GetProperty("args"), "e"), 1, 100);
            int next = (int)Math.Min(maximum, controller.Stacks + ticks);
            bool changed = next != controller.Stacks;
            controller.Stacks = next;
            return changed;
        }
        if (type is not (15 or 16))
            return false;
        JsonElement args = definition.GetProperty("args");
        int targetId = CombatEffectHelper.Number(args, type == 15 ? "c" : "b");
        int cadence = Math.Max(1, CombatEffectHelper.Number(args, "a", 1));
        long total = Math.Min(int.MaxValue, controller.Counter + ticks);
        int changes = (int)(total / cadence);
        controller.Counter = (int)(total % cadence);
        if (changes == 0)
            return false;
        foreach (CombatEffectInfo effect in state.Effects.Values.Where(value => value.Id == targetId))
        {
            int maximum = Math.Clamp(CombatEffectHelper.Number(args, "b", 100), 1, 100);
            effect.Stacks = type == 15
                ? Math.Min(maximum, effect.Stacks + changes)
                : Math.Max(0, effect.Stacks - changes);
            if (effect.Stacks == 0)
                effect.ExpiresAt = Environment.TickCount64;
        }
        return true;
    }

    /// <summary>更新独立创灭资源，不能把资源伤害冒充普通HP扣血或生成普通血字。</summary>
    /// <param name="state">目标状态。</param><param name="definition">资源效果定义。</param>
    /// <param name="attributes">目标面板快照。</param><param name="ticks">累计有效次数。</param>
    private static void ApplyCombatResourceEffect(RoleCombatState state, JsonElement definition,
        IReadOnlyDictionary<int, double> attributes, long ticks)
    {
        JsonElement args = definition.GetProperty("args");
        int type = CombatEffectHelper.Number(definition, "type");
        int maximumType = CombatEffectHelper.Number(args, "b", 867);
        if (maximumType < 2)
            maximumType = 867;
        int currentType = maximumType - 1;
        decimal maximum = (decimal)Math.Max(0, attributes.GetValueOrDefault(maximumType));
        if (maximum <= 0)
            return;
        decimal current = state.Resources.GetValueOrDefault(currentType,
            (decimal)Math.Clamp(attributes.GetValueOrDefault(currentType), 0, (double)maximum));
        decimal coefficient = (decimal)CombatEffectHelper.Value(args, "a");
        decimal amount = decimal.Floor(Math.Max(0, maximum * coefficient *
            (type == 33 ? .0001m : 1) + (decimal)CombatEffectHelper.Value(args, "c"))) * ticks;
        state.Resources[currentType] = Math.Clamp(type == 29 ? current + amount : current - amount, 0, maximum);
    }

    /// <summary>按角色目标递归施加已支持效果，最多32项，调用方已按账号升序和场景顺序持门。</summary>
    /// <param name="session">准确目标会话。</param><param name="source">施法快照。</param>
    /// <param name="skill">来源技能。</param><param name="id">效果号。</param><param name="now">单调毫秒。</param>
    /// <param name="visited">本次已访问编号。</param><param name="parent">联合根组。</param>
    /// <param name="sourceHandle">实际施法实体句柄，零代表角色。</param>
    /// <param name="peers">已锁定的场景账号。</param><param name="depth">事件递归深度。</param>
    /// <param name="origin">原施法上下文，保留联合地物的目标格和来源语义。</param>
    /// <returns>效果、属性和血字同步任务。</returns>
    private async Task AddRoleEffectTreeAsync(ClientSession session, RoleInfo source, int skill, int id,
        long now, HashSet<int> visited, int parent, long sourceHandle, ClientSession[] peers, int depth,
        SkillContext? origin = null)
    {
        // 目标账号门已锁定，路由嵌套效果前只读当前权威坐标，避免反复克隆整角色。
        RoleInfo currentTarget = roles.Peek(session);
        if (visited.Count > 0 && await RouteNestedCombatEffectAsync(source, skill, id, now, sourceHandle,
                new SkillTarget(EntityHandle(currentTarget), currentTarget.X,
                    currentTarget.Y, Session: session), visited, peers, depth, origin))
            return;
        if (visited.Count >= 32 || !visited.Add(id) || !IsSupportedEffect(id))
            return;
        JsonElement definition = config.Entry("EffectsConfig", id);
        RoleInfo target = roles.Peek(session);
        if (target.Hp <= 0 || IsEffectImmune(target.Combat, definition) ||
            StrongerCombatHelper.ResistsParalysis(target, definition) ||
            IsKnownPoisonEffect(id) && SkillHelper.AllSkillIds(target, config).Contains(107030000) ||
            !RollCritical(CombatEffectProbability(source, skill, id, definition, origin)))
            return;
        // 法则豁免只消费本次真正准备落地的负面，不在增益、原有免疫或概率失败时占用冷却。
        if (TryThanosDebuffImmunity(session, definition, now))
            return;
        int type = CombatEffectHelper.Number(definition, "type");
        int group = CombatEffectHelper.Number(definition, "group", id);
        long instantHp = 0;
        long instantMp = 0;
        bool stored = false;
        bool rejected = false;
        CombatEffectInfo? cleansing = null;
        List<CombatEffectInfo> removed = [];
        CombatEffectInfo next = CreateCombatEffect(source, skill, id, now, sourceHandle);
        // 仅自身主角色由装备发动的效果绑定穿戴来源，对外毒和召唤光环不会因目标卸装而误删。
        if (source.ActorId == target.ActorId && source.AccountId == target.AccountId &&
            (sourceHandle == 0 || sourceHandle == EntityHandle(source)))
            next.SourceEquipmentUid = EquipHelper.ExclusiveSkillSourceUid(source, config, skill);
        next.ParentGroup = parent;
        CelestialDharmakayaCombatHelper.BindSelfEffect(target, source, config, next);
        PrepareEffect(next, source, definition, target.Game.Attributes, target.Job);
        RoleInfo changed = roles.Update(session, candidate =>
        {
            candidate.Combat.InstanceId = candidate.InstanceId;
            candidate.Combat.MapId = candidate.MapId;
            if (type is 8 or 9)
            {
                removed.AddRange(DisperseCombatEffects(candidate.Combat, definition, source));
                if (id is 87110000 or 187110000 &&
                    SkillUiRuleHelper.CleansingDamageBonus(source, config, removed.Count) > 0)
                {
                    // 神话净化复用args.f指向的真实三秒增益；层数只取本次实际删除数量。
                    JsonElement bonus = config.Entry("EffectsConfig", 187111000);
                    cleansing = CreateCombatEffect(source, skill, 187111000, now, sourceHandle);
                    cleansing.Stacks = removed.Count;
                    if (!StoreCombatEffect(candidate.Combat, bonus, cleansing, out int oldBonus,
                            candidate.Game.Attributes, candidate.Job))
                        cleansing = null;
                    else if (oldBonus != 0)
                        removed.Add(new CombatEffectInfo { Id = oldBonus });
                }
            }
            else if (type == 17)
            {
                JsonElement args = definition.GetProperty("args");
                long delta = checked((long)(CombatEffectHelper.Value(args, "a", 1) *
                    CombatEffectHelper.Value(args, "c")));
                candidate.PublicAttackCooldownEnd = Math.Max(now,
                    checked(candidate.PublicAttackCooldownEnd + delta));
            }
            else if (type == 10)
            {
                // CD只修改本目标实例；不能在这里取得施法者账号门。
                JsonElement args = definition.GetProperty("args");
                int affected = CombatEffectHelper.Number(args, "i", skill);
                int key = affected / 1000;
                long current = candidate.SkillCooldownEnds.GetValueOrDefault(key);
                double amount = CombatEffectHelper.Value(args, "a", 1);
                candidate.SkillCooldownEnds[key] = amount <= 1
                    ? now : Math.Max(now, current - checked((long)amount));
            }
            else
            {
                if (CombatEffectHelper.Number(definition, "duration") > 0)
                {
                    stored = StoreCombatEffect(candidate.Combat, definition, next, out int oldId,
                        candidate.Game.Attributes, candidate.Job);
                    if (!stored)
                    {
                        // 拒绝登记也拒绝本次瞬时分量，不能保留旧强效果却额外执行新弱效果。
                        rejected = true;
                        return;
                    }
                    if (oldId != 0)
                        removed.Add(new CombatEffectInfo { Id = oldId });
                }
                // 无周期伤害与恢复只在施加时执行一次，不将duration=0做成永久Buff。
                if (type is 1 or 2 && (CombatEffectInterval(definition) <= 0 ||
                    CombatEffectHelper.Number(definition, "duration") == 0))
                {
                    JsonElement args = definition.GetProperty("args");
                    bool mana = CombatEffectHelper.Number(args, "b") is 1 or 3;
                    decimal amount = type == 1 ? next.Damage : next.Recovery;
                    if (mana)
                    {
                        long delta = (long)Math.Min(type == 1 ? candidate.Mp :
                            Math.Max(0, candidate.MpMax - candidate.Mp), amount);
                        instantMp = type == 1 ? -delta : delta;
                        candidate.Mp += instantMp;
                    }
                    else if (type == 2)
                    {
                        amount = CombatEffectHelper.RecoveryAmount(source, config, id,
                            candidate.Hp, candidate.HpMax, amount);
                        long delta = (long)Math.Min(type == 1 ? candidate.Hp :
                            Math.Max(0, candidate.HpMax - candidate.Hp), amount);
                        instantHp = type == 1 ? -delta : delta;
                        candidate.Hp += instantHp;
                    }
                }
                if (type is 29 or 30 or 33 && (CombatEffectInterval(definition) <= 0 ||
                    CombatEffectHelper.Number(definition, "duration") == 0))
                    ApplyCombatResourceEffect(candidate.Combat, definition, candidate.Game.Attributes, 1);
            }
            RoleAttrHelper.Recalculate(candidate, config);
        });
        // 联合子项属于本次效果树；根被拒绝后不能绕过根来源校验继续展开。
        if (rejected)
            return;
        if (!CombatEffectHelper.CanMove(changed, config) || changed.Hp <= 0)
            session.Movement = null;
        foreach (CombatEffectInfo old in removed)
            await BroadcastCombatAsync(changed, 2, 3, RemoveCombatEffect(EntityHandle(changed), old.Id));
        if (stored)
            await BroadcastCombatAsync(changed, 2, 2,
                AddCombatEffect(EntityHandle(changed), id, next.SourceHandle));
        if (cleansing is not null)
            await BroadcastCombatAsync(changed, 2, 2,
                AddCombatEffect(EntityHandle(changed), cleansing.Id, cleansing.SourceHandle));
        if (type == 1 && CombatEffectHelper.Number(definition.GetProperty("args"), "b") is not (1 or 3) &&
            (CombatEffectInterval(definition) <= 0 || CombatEffectHelper.Number(definition, "duration") == 0))
        {
            ClientSession owner = peers.FirstOrDefault(value => value.ActorId == source.ActorId) ?? session;
            await SettleCombatEffectDamageOwnedAsync(owner, source,
                new SkillTarget(EntityHandle(changed), changed.X, changed.Y, Session: session),
                next, next.Damage, peers, now, depth);
            changed = roles.Peek(session);
        }
        if (type == 10)
        {
            int affected = CombatEffectHelper.Number(definition.GetProperty("args"), "i", skill);
            long end = changed.SkillCooldownEnds.GetValueOrDefault(affected / 1000);
            await BroadcastCombatAsync(changed, 2, 57,
                EffectCooldownState(EntityHandle(changed), affected, (int)Math.Clamp(end - now, 0, int.MaxValue)));
        }
        if (instantHp != 0)
            await BroadcastCombatAsync(changed, 0, 32,
                BloodResult(EntityHandle(changed), next.SourceHandle, -instantHp, skill,
                    instantHp > 0 ? 131072 : 1, id));
        if (stored || removed.Count > 0 || instantHp != 0 || instantMp != 0 || type is 29 or 30 or 33)
        {
            await SendAsync(session, 0, 8, AttributeState(changed));
            await BroadcastCombatAsync(changed, 0, 24, EntityAttributeState(changed));
        }
        if (stored && next.ReplacementSkill > 0 || removed.Any(effect => effect.ReplacementSkill > 0 ||
            config.TryEntry("EffectsConfig", effect.Id, out JsonElement entry) &&
            CombatEffectHelper.Number(entry, "type") == 22))
            await SendBasicSkillsAsync(session, changed);
        foreach (int child in LinkedCombatEffects(definition))
            await AddRoleEffectTreeAsync(session, source, skill, child, now, visited,
                parent == 0 && stored ? group : parent, next.SourceHandle, peers, depth + 1, origin);
    }

    /// <summary>按怪物目标递归施加效果，伤害仍走现有死亡与奖励结算，不新增任务或全服扫描。</summary>
    /// <param name="source">施法快照。</param><param name="target">持场景门的目标。</param>
    /// <param name="skill">来源技能。</param><param name="id">效果号。</param><param name="now">单调毫秒。</param>
    /// <param name="visited">去重集合。</param><param name="parent">联合根组。</param>
    /// <param name="sourceHandle">实际施法实体句柄，零代表角色。</param>
    /// <param name="peers">已锁定的场景账号。</param><param name="depth">事件递归深度。</param>
    /// <param name="origin">原施法上下文，保留联合地物的目标格和来源语义。</param>
    /// <param name="probabilityConfirmed">当前根效果已由专有入口确定，子效果仍各自校验。</param>
    /// <returns>当前怪物效果处理及同步任务。</returns>
    private async Task AddMonsterEffectTreeAsync(RoleInfo source, MonsterInfo target, int skill, int id,
        long now, HashSet<int> visited, int parent, long sourceHandle, ClientSession[] peers, int depth,
        SkillContext? origin = null, bool probabilityConfirmed = false)
    {
        if (visited.Count > 0 && await RouteNestedCombatEffectAsync(source, skill, id, now, sourceHandle,
                new SkillTarget(target.Handle, target.Spawn.X, target.Spawn.Y, Monster: target),
                visited, peers, depth, origin))
            return;
        if (visited.Count >= 32 || !visited.Add(id) || !IsSupportedEffect(id) ||
            target.Hp <= 0 || target.Reserved)
            return;
        JsonElement definition = config.Entry("EffectsConfig", id);
        if (IsEffectImmune(target.Combat, definition) ||
            !probabilityConfirmed && !RollCritical(CombatEffectProbability(source, skill, id, definition, origin)))
            return;
        int type = CombatEffectHelper.Number(definition, "type");
        int group = CombatEffectHelper.Number(definition, "group", id);
        bool stored = false;
        if (type is 1 or 2 &&
            CombatEffectHelper.Number(definition.GetProperty("args"), "b") is 1 or 3)
            throw new GameplayException("此效果作用于魔法资源，当前怪物不具备该资源。");
        if (type is 8 or 9)
        {
            foreach (CombatEffectInfo old in DisperseCombatEffects(target.Combat, definition, source))
                await BroadcastCombatAsync(source, 2, 3, RemoveCombatEffect(target.Handle, old.Id));
        }
        else if (type != 10)
        {
            CombatEffectInfo effect = CreateCombatEffect(source, skill, id, now, sourceHandle);
            effect.ParentGroup = parent;
            PrepareEffect(effect, source, definition, MonsterEffectAttributes(target), source.Job);
            if (CombatEffectHelper.Number(definition, "duration") > 0 &&
                (stored = StoreCombatEffect(target.Combat, definition, effect, out int removed,
                    MonsterEffectAttributes(target), source.Job)))
            {
                if (removed != 0)
                    await BroadcastCombatAsync(source, 2, 3, RemoveCombatEffect(target.Handle, removed));
                await BroadcastCombatAsync(source, 2, 2,
                    AddCombatEffect(target.Handle, id, effect.SourceHandle));
            }
            // 同组效果未登记时，不执行其瞬时伤害、恢复、资源或联合子效果。
            if (CombatEffectHelper.Number(definition, "duration") > 0 && !stored)
                return;
            if (CombatEffectInterval(definition) <= 0 || CombatEffectHelper.Number(definition, "duration") == 0)
            {
                if (type == 1 && accounts.TryGetValue(source.AccountId, out ClientSession? owner) &&
                    owner.ActorId == source.ActorId && IsCombatOwner(owner))
                    await SettleCombatEffectDamageOwnedAsync(owner, source,
                        new SkillTarget(target.Handle, target.Spawn.X, target.Spawn.Y, Monster: target),
                        effect, effect.Damage, peers, now, depth);
                if (type == 2)
                {
                    decimal recovery = CombatEffectHelper.RecoveryAmount(source, config, id,
                        target.Hp, target.HpMax, effect.Recovery);
                    decimal restored = Math.Min(Math.Max(0, target.HpMax - target.Hp), recovery);
                    target.Hp += restored;
                    if (restored > 0)
                    {
                        await BroadcastCombatAsync(source, 0, 32,
                            BloodResult(target.Handle, effect.SourceHandle, -restored, skill, 131072, id));
                        await BroadcastCombatAsync(source, 0, 24, HealthResult(target.Handle, target.Hp));
                    }
                }
                if (type is 29 or 30 or 33)
                {
                    ApplyCombatResourceEffect(target.Combat, definition, MonsterEffectAttributes(target), 1);
                    await BroadcastCombatAsync(source, 0, 24, MonsterEffectResourceState(target));
                }
            }
        }
        target.HasCombatEffects = target.Combat.Effects.Count > 0;
        await RebuildMonsterCombatHealthAsync(target);
        foreach (int child in LinkedCombatEffects(definition))
            await AddMonsterEffectTreeAsync(source, target, skill, child, now, visited,
                parent == 0 && stored ? group : parent,
                sourceHandle, peers, depth + 1, origin);
    }

    /// <summary>联合效果遇到真实召唤、领域或地物时回到动作层，不把专属类型仅存成普通Buff。</summary>
    /// <param name="source">可信施法面板。</param><param name="skill">来源技能。</param>
    /// <param name="id">子效果号。</param><param name="now">当前单调毫秒。</param>
    /// <param name="sourceHandle">实际施法实体。</param><param name="target">同一真实目标。</param>
    /// <param name="visited">普通效果树已访问项。</param><param name="peers">已锁参与者。</param>
    /// <param name="depth">派生深度。</param>
    /// <param name="origin">原施法上下文；缺省时使用真实目标位置构造。</param>
    /// <returns>此项属于专属动作时为真。</returns>
    private async Task<bool> RouteNestedCombatEffectAsync(RoleInfo source, int skill, int id, long now,
        long sourceHandle, SkillTarget target, HashSet<int> visited, ClientSession[] peers, int depth,
        SkillContext? origin = null)
    {
        if (!config.TryEntry("EffectsConfig", id, out JsonElement definition) ||
            CombatEffectHelper.Number(definition, "type") is not (5 or 7 or 13 or 19))
            return false;
        if (visited.Count >= 32 || !visited.Add(id) || depth >= 8 ||
            !accounts.TryGetValue(source.AccountId, out ClientSession? owner) ||
            owner.ActorId != source.ActorId || !IsCombatOwner(owner))
            return true;
        SkillContext context = origin is SkillContext root
            ? root with { Source = source, SourceHandle = sourceHandle == 0
                ? EntityHandle(source) : sourceHandle, TargetHandle = target.Handle, Now = now }
            : MakeSkillContext(source, skill,
                sourceHandle == 0 ? EntityHandle(source) : sourceHandle, target.Handle, target.X, target.Y,
                now, target);
        await ApplySkillEffectAsync(owner, context, target, id, peers, depth);
        return true;
    }

    /// <summary>从固定模板与当前紫毒重建怪物生命上限；毒结束仅恢复上限，不补当前生命。</summary>
    /// <param name="monster">已持原场景门的怪物。</param><returns>上限变化同步完成的任务。</returns>
    private async Task RebuildMonsterCombatHealthAsync(MonsterInfo monster)
    {
        decimal baseline = MonsterHelper.MaximumHp(config, monster.Spawn.MonsterId);
        decimal maximum = Math.Max(1, baseline - decimal.Floor(baseline *
            CombatEffectHelper.PurplePoisonHealthReduction(monster.Combat)));
        if (monster.HpMax == maximum)
            return;
        monster.HpMax = maximum;
        monster.Hp = Math.Min(monster.Hp, maximum);
        using GameByteWriter writer = new();
        writer.Double(monster.Handle);
        writer.Short(2);
        writer.Int(2); writer.Double((double)maximum);
        writer.Int(0); writer.Double((double)monster.Hp);
        await BroadcastCombatAsync(monster.InstanceId, monster.SceneId, 0, 24, writer.ToArray(),
            ownerActorId: monster.SceneOwnerActorId);
    }

    /// <summary>按UserSkill.postUpdateCdByHandle写实体句柄、原技能号和剩余毫秒。</summary>
    /// <param name="handle">目标句柄。</param><param name="skill">完整技能号。</param>
    /// <param name="milliseconds">剩余毫秒，零表示就绪。</param><returns>S2/57正文。</returns>
    private static byte[] EffectCooldownState(long handle, int skill, int milliseconds)
    {
        using GameByteWriter writer = new();
        writer.Double(handle);
        writer.Int(skill);
        writer.Int(milliseconds);
        return writer.ToArray();
    }

    /// <summary>通过既有S0/24同步独立资源，不把资源值写成普通生命属性0。</summary>
    /// <param name="monster">当前怪物实例。</param><returns>真实属性数组正文。</returns>
    private static byte[] MonsterEffectResourceState(MonsterInfo monster)
    {
        using GameByteWriter writer = new();
        writer.Double(monster.Handle);
        writer.Short(checked((short)monster.Combat.Resources.Count));
        foreach ((int type, decimal value) in monster.Combat.Resources)
        {
            writer.Int(type);
            writer.Double((double)value);
        }
        return writer.ToArray();
    }
}
