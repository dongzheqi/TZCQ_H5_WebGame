namespace WebGame.Server;

/// <summary>把有明确职业说明的毒素和寒冰屏障数值作用到真实面板，不猜测其他属性枚举。</summary>
internal static partial class CombatEffectHelper
{
    /// <summary>核对隐匿的真实三秒效果；下一击消费与怪物脱仇恨由伤害入口处理。</summary>
    /// <param name="state">角色的独立战斗状态。</param><returns>隐匿仍有效时为真。</returns>
    public static bool IsHidden(RoleCombatState state) =>
        state.Effects.Values.Any(effect => effect.Id == 81101000 &&
            effect.ExpiresAt > Environment.TickCount64 && HasParent(state, effect));

    /// <summary>修正青木术的明确已损生命恢复，不改变其他恢复效果的配置公式。</summary>
    /// <param name="source">施法者资格快照。</param><param name="config">固定客户端配置。</param>
    /// <param name="id">真实恢复效果号。</param><param name="hp">目标当前生命。</param>
    /// <param name="maximum">目标生命上限。</param><param name="configured">原公式恢复量。</param>
    /// <returns>向下取整的本次非负恢复量。</returns>
    public static decimal RecoveryAmount(RoleInfo source, GameConfig config, int id,
        decimal hp, decimal maximum, decimal configured) =>
        id == 87090000 && SkillUiRuleHelper.Has(source, config, 11, 3, 2)
            ? decimal.Floor(Math.Max(0, maximum - hp) * .1m) : configured;

    /// <summary>读取圣洁之光本次净化形成的真实三秒增伤，死亡、切图或效果到期后自动归零。</summary>
    /// <param name="state">施法来源的独立战斗快照。</param>
    /// <returns>每个实际净化条目百分之三的加算增伤比例。</returns>
    public static decimal CleansingDamageBonus(RoleCombatState state) =>
        state.Effects.Values.Where(effect => effect.Id == 187111000 &&
                effect.ExpiresAt > Environment.TickCount64 && HasParent(state, effect))
            .Sum(effect => Math.Max(0, effect.Stacks) * .03m);

    /// <summary>读取准确三毒的有效层数，结束或已失去根效果的条目不参与数值。</summary>
    /// <param name="state">当前实体状态。</param><param name="id">三毒效果号。</param>
    /// <returns>有效层数，没有效果时为零。</returns>
    public static int PoisonStacks(RoleCombatState state, int id) =>
        state.Effects.Values.Where(effect => effect.Id == id &&
            effect.ExpiresAt > Environment.TickCount64 && HasParent(state, effect))
            .Sum(effect => effect.Stacks);

    /// <summary>读取有效神话紫毒的生命压制，每个来源资格在施加时固定，单个效果最多百分之十。</summary>
    /// <param name="state">目标状态。</param><returns>零至一的生命上限压制。</returns>
    public static decimal PurplePoisonHealthReduction(RoleCombatState state) =>
        Math.Clamp(state.Effects.Values.Where(effect => effect.Id == 88060000 &&
                effect.ExpiresAt > Environment.TickCount64 && HasParent(state, effect))
            .Sum(effect => Math.Min(.1m, effect.Stacks * effect.PurpleHealthReductionPerStack)), 0, 1);

    /// <summary>读取有效神话红毒易伤，每条效果最多百分之十，不读取施毒者当前可变对象。</summary>
    /// <param name="state">目标状态。</param><returns>有效易伤比例。</returns>
    public static decimal RedPoisonVulnerability(RoleCombatState state) =>
        state.Effects.Values.Where(effect => effect.Id == 88100000 &&
                effect.ExpiresAt > Environment.TickCount64 && HasParent(state, effect))
            .Sum(effect => Math.Min(.1m, effect.Stacks * effect.RedDamageBonusPerStack));

    /// <summary>将三毒与剑修说明的三攻、双防和生命上限增量按同一无临时效果基数计算。</summary>
    /// <param name="state">目标战斗状态。</param><param name="type">真实面板属性。</param>
    /// <param name="baseline">此属性不含临时效果的基值。</param>
    /// <returns>应独立追加的整数增量。</returns>
    public static double UiAttributeDelta(RoleCombatState state, int type, double baseline)
    {
        double rate = type switch
        {
            >= 4 and <= 9 => -.05 * PoisonStacks(state, 88100000),
            >= 10 and <= 13 => -.05 * PoisonStacks(state, 88060000),
            2 => -(double)PurplePoisonHealthReduction(state),
            _ => 0
        };
        // 同组效果只存在一个有效实例；免疫、期限和驱散沿用原负面效果生命周期。
        if (type is >= 4 and <= 9 && state.Effects.Values.Any(effect => effect.Id == 53090002 &&
                effect.ExpiresAt > Environment.TickCount64 && HasParent(state, effect)))
            rate -= .3;
        return Math.Truncate(baseline * rate);
    }

    /// <summary>统一重建毒素压制及寒冰屏障双防，临时盾失效后重算即恢复原来源。</summary>
    /// <param name="role">目标独立角色。</param><param name="config">固定配置。</param>
    /// <param name="baseline">本次临时效果之前的属性。</param><param name="attributes">本次最终属性累计器。</param>
    private static void ApplyUiAttributes(RoleInfo role, GameConfig config,
        IReadOnlyDictionary<int, double> baseline, Dictionary<int, double> attributes)
    {
        foreach (int type in new[] { 2, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13 })
            attributes[type] = attributes.GetValueOrDefault(type) +
                UiAttributeDelta(role.Combat, type, baseline.GetValueOrDefault(type));
        // 寒冰分支魔法盾真实效果属于86030000组，不能把其他职业的任何盾误认成魔法盾。
        bool shield = role.Combat.Effects.Values.Any(effect => effect.ExpiresAt > Environment.TickCount64 &&
            effect.Shield > 0 && config.TryEntry("EffectsConfig", effect.Id, out var entry) &&
            Number(entry, "group", effect.Id) == 86030000);
        decimal defense = SkillUiRuleHelper.ShieldDefenseBonus(role, config, shield);
        foreach (int type in new[] { 10, 11, 12, 13 })
            attributes[type] = attributes.GetValueOrDefault(type) +
                Math.Truncate(baseline.GetValueOrDefault(type) * (double)defense);
        bool transformed = role.Combat.Effects.Values.Any(effect => effect.Id == 83130003 &&
            effect.ExpiresAt > Environment.TickCount64 && HasParent(role.Combat, effect));
        decimal dragon = SkillUiRuleHelper.DragonAttributeMultiplier(role, config, transformed);
        // 神魔龙只追加本次无临时效果基值，不能把盾、毒或前一条临时增益再次翻倍。
        if (dragon > 1)
            foreach ((int type, double value) in baseline.Where(pair => pair.Key >= 2))
                attributes[type] = attributes.GetValueOrDefault(type) +
                    Math.Truncate(value * (double)(dragon - 1));
    }
}
