using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>准确职业技能说明补充的施法保护；持续时间为零表示没有本次保护。</summary>
/// <param name="DurationMilliseconds">保护持续毫秒。</param>
/// <param name="DamageReduction">独立减伤比例。</param>
/// <param name="DebuffImmune">期间是否免疫全部负面效果。</param>
internal readonly record struct SkillUiProtection(int DurationMilliseconds, decimal DamageReduction,
    bool DebuffImmune);

/// <summary>以固定客户端技能说明补充有明确数值的规则，不把预览槽位当成学习事实。</summary>
internal static class SkillUiRuleHelper
{
    /// <summary>核对真实学习事实与准确职业分支，通用配置回退不能激活职业规则。</summary>
    /// <param name="role">当前角色快照。</param><param name="config">固定客户端配置。</param>
    /// <param name="slot">SkillLevelConfig槽位。</param><param name="job">准确职业。</param>
    /// <param name="subJob">准确转职分支。</param><param name="god">是否必须已神话。</param>
    /// <returns>角色已学习准确分支且满足神话要求时为真。</returns>
    public static bool Has(RoleInfo role, GameConfig config, int slot, int job, int subJob,
        bool god = false)
    {
        // 转职后残存的学习记录以及配置展示槽均不能授予其他分支的能力。
        return role.Job == job && role.Game.SubJob == subJob &&
            role.Game.Skills.TryGetValue(slot, out RoleSkillInfo? learned) &&
            learned.Index == slot && learned.Level > 0 && (!god || learned.IsGod > 0) &&
            SkillHelper.TryLevelConfig(config, slot, learned.Level, job, subJob, out JsonElement entry) &&
            Number(entry, "id") == slot && Number(entry, "lv") == learned.Level &&
            Number(entry, "job") == job && Number(entry, "subJob") == subJob;
    }

    /// <summary>返回主伤害之外的说明增伤，各来源由宿主按相同基值独立追加。</summary>
    /// <param name="role">来源角色。</param><param name="config">固定配置。</param>
    /// <param name="rootSkillId">整次施法的根技能号，复合子弹仍传根技能。</param>
    /// <param name="frozen">目标当前是否冰冻。</param><param name="bound">目标是否禁锢，供调用方统一传入状态。</param>
    /// <param name="burning">目标当前是否灼烧。</param><param name="poisonStacks">目标三毒总层数。</param>
    /// <returns>应对主伤害基值追加的比例，不包含配置已有技能系数与切割。</returns>
    public static decimal OutgoingDamageBonus(RoleInfo role, GameConfig config, int rootSkillId,
        bool frozen, bool bound, bool burning, int poisonStacks)
    {
        decimal bonus = 0;
        if (rootSkillId == 88050000 && Has(role, config, 7, 3, 3, true))
            bonus += .2m;
        if (rootSkillId == 86010000 && frozen && Has(role, config, 8, 2, 3, true))
            bonus += .2m;
        if (rootSkillId == 88130000 && Has(role, config, 15, 3, 3, true))
            bonus += .2m;
        if (rootSkillId is 85140000 or 185140000 && burning && Has(role, config, 16, 2, 2, true))
            bonus += .5m;
        if (rootSkillId == 88010000 && Has(role, config, 13, 3, 3))
            bonus += Math.Clamp(poisonStacks, 0, 15) / 100m;
        return bonus;
    }

    /// <summary>读取禁锢目标的神话暴率增量，属性仍由宿主统一限制概率。</summary>
    /// <param name="role">攻击角色。</param><param name="config">固定配置。</param>
    /// <param name="bound">目标当前是否禁锢。</param><returns>额外万分比暴击率。</returns>
    public static int CriticalRateBonus(RoleInfo role, GameConfig config, bool bound) =>
        bound && Has(role, config, 13, 2, 2, true) ? 1000 : 0;

    /// <summary>以准确技能说明替换审判自身的攻击系数，不将额外伤害误乘火符总伤害。</summary>
    /// <param name="role">当前来源角色。</param><param name="config">固定技能配置。</param>
    /// <param name="skillId">本次实际结算的子技能号。</param><param name="configured">原攻击系数。</param>
    /// <returns>准确学习天尊审判时为百分之五十；其他技能沿原配置。</returns>
    public static double AttackCoefficient(RoleInfo role, GameConfig config, int skillId, double configured) =>
        skillId is 87060000 or 187060000 && Has(role, config, 8, 3, 2) ? .5 : configured;

    /// <summary>读取神话炽焰连击在火球真实暴击后施加的准确灼烧效果，不以状态类型猜测灼烧。</summary>
    /// <param name="role">真实暴击来源快照。</param><param name="config">固定技能配置。</param>
    /// <param name="skillId">实际造成暴击的技能号，子段不能冒充火球术。</param>
    /// <returns>已学准确神话且由火球触发时返回185060000，否则为零。</returns>
    public static int CriticalTargetEffect(RoleInfo role, GameConfig config, int skillId) =>
        skillId == 85010000 && Has(role, config, 8, 2, 2, true) ? 185060000 : 0;

    /// <summary>读取受到带毒攻击者攻击时的逐层减伤，不自行读取其他实例。</summary>
    /// <param name="role">受击角色。</param><param name="config">固定配置。</param>
    /// <param name="attackerPoisonStacks">攻击者身上有效三毒总层数。</param>
    /// <returns>说明给出的每层百分之一；宿主与其他减伤统一限幅。</returns>
    public static decimal IncomingPoisonReduction(RoleInfo role, GameConfig config,
        int attackerPoisonStacks) =>
        Has(role, config, 13, 3, 3, true) ? Math.Max(0, attackerPoisonStacks) / 100m : 0;

    /// <summary>读取灭世剑诀额外当前生命斩杀比例，只在实际命中一次时计算。</summary>
    /// <param name="role">攻击角色。</param><param name="config">固定配置。</param>
    /// <param name="rootSkillId">整次施法根技能。</param><returns>命中前当前生命的附加伤害比例。</returns>
    public static decimal CurrentHpExecutionRate(RoleInfo role, GameConfig config, int rootSkillId) =>
        rootSkillId == 81140000 && Has(role, config, 16, 1, 3, true) ? .05m : 0;

    /// <summary>在原配置冷却之上修正准确技能的明确说明值。</summary>
    /// <param name="role">施法角色。</param><param name="config">固定配置。</param>
    /// <param name="rootSkillId">根技能号。</param><param name="configured">原始冷却毫秒。</param>
    /// <returns>非负的实际冷却毫秒。</returns>
    public static int CooldownMilliseconds(RoleInfo role, GameConfig config, int rootSkillId, int configured)
    {
        if ((HasEquippedSkillResource(role, config, 273) &&
             IsLearnedSlotSkill(role, config, 5, rootSkillId)) ||
            (HasEquippedSkillResource(role, config, 274) &&
             IsLearnedSlotSkill(role, config, 6, rootSkillId)))
            return Math.Max(0, configured - 2000);
        if (rootSkillId == 88050000 && Has(role, config, 7, 3, 3, true))
            return Math.Max(0, configured - 2000);
        if (rootSkillId == 84110000 && Has(role, config, 13, 2, 1))
            return 18000;
        if (rootSkillId == 89140000 && Has(role, config, 16, 3, 1))
            return 30000;
        // 通用分身合击按0/0精确配置确认学习，不能要求角色本身属于通用职业。
        if (rootSkillId == 65003000 &&
            role.Game.Skills.TryGetValue(110, out RoleSkillInfo? learned) && learned.Index == 110 &&
            learned.Level > 0 && SkillHelper.TryLevelConfig(config, 110, learned.Level, 0, 0, out JsonElement entry) &&
            Number(entry, "id") == 110 && Number(entry, "lv") == learned.Level &&
            Number(entry, "job") == 0 && Number(entry, "subJob") == 0)
            return 60000;
        return Math.Max(0, configured);
    }

    /// <summary>判断穿戴中的装备是否包含客户端指定的技能资源效果。</summary>
    /// <param name="role">当前角色穿戴快照。</param><param name="config">固定装备配置。</param>
    /// <param name="resourceId">装备skillRes编号。</param><returns>有效穿戴装备含该资源时为真。</returns>
    private static bool HasEquippedSkillResource(RoleInfo role, GameConfig config, int resourceId)
    {
        foreach (ItemInfo item in role.Game.Items.Where(value => value.EquipSlot >= 0 &&
                     AstrolabeHelper.IsEffectiveEquipment(role, config, value)))
        {
            JsonElement equipment = config.Entry("EquipConfig", item.ItemId);
            if (equipment.TryGetProperty("skillRes", out JsonElement resources) &&
                ContainsSkillResource(resources, resourceId))
                return true;
        }
        return false;
    }

    /// <summary>递归检查装备skillRes数组，避免将其它资源编号误作技能或属性编号。</summary>
    /// <param name="value">skillRes配置节点。</param><param name="resourceId">目标资源编号。</param>
    /// <returns>节点中出现目标编号时为真。</returns>
    private static bool ContainsSkillResource(JsonElement value, int resourceId)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            if (value.GetArrayLength() > 0 && value[0].TryGetInt32(out int first) &&
                first == resourceId)
                return true;
            return value.EnumerateArray().Any(child => ContainsSkillResource(child, resourceId));
        }
        return value.ValueKind == JsonValueKind.Object &&
            value.EnumerateObject().Any(property => ContainsSkillResource(property.Value, resourceId));
    }

    /// <summary>按角色已学习技能槽确认目标根技能，预览或其它职业的技能配置不能缩短冷却。</summary>
    /// <param name="role">当前施法角色。</param><param name="config">固定技能配置。</param>
    /// <param name="slot">客户端职业技能槽。</param><param name="skillId">本次根技能编号。</param>
    /// <returns>该槽已学等级包含目标技能号时为真。</returns>
    private static bool IsLearnedSlotSkill(RoleInfo role, GameConfig config, int slot, int skillId)
    {
        if (!role.Game.Skills.TryGetValue(slot, out RoleSkillInfo? learned) ||
            learned.Index != slot || learned.Level <= 0 ||
            !SkillHelper.TryLevelConfig(config, slot, learned.Level, role.Job, role.Game.SubJob,
                out JsonElement level))
            return false;
        foreach (string field in new[] { "skill", "godskill" })
            if (level.TryGetProperty(field, out JsonElement skills) &&
                skills.ValueKind == JsonValueKind.Array &&
                skills.EnumerateArray().Any(value => value.TryGetInt32(out int id) && id == skillId))
                return true;
        return false;
    }

    /// <summary>仅在已学神话古龙且真实变身仍有效时翻倍属性，离开变身后恢复原属性。</summary>
    /// <param name="role">当前角色快照。</param><param name="config">固定技能配置。</param>
    /// <param name="transformed">权威变身效果是否仍有效。</param><returns>临时属性倍率。</returns>
    public static decimal DragonAttributeMultiplier(RoleInfo role, GameConfig config, bool transformed) =>
        transformed && Has(role, config, 16, 1, 1, true) ? 2m : 1m;

    /// <summary>判断成功施法后是否重置全部技能冷却，失败或吟唱中断不能调用。</summary>
    /// <param name="role">施法角色。</param><param name="config">固定配置。</param>
    /// <param name="rootSkillId">根技能号。</param><returns>应在本次冷却登记后统一刷新时为真。</returns>
    public static bool ResetsCooldowns(RoleInfo role, GameConfig config, int rootSkillId) =>
        rootSkillId == 86140000 && Has(role, config, 16, 2, 3, true);

    /// <summary>判断烈火暴击是否必定追加一次施放，宿主须限制一次原始施法只追加一次。</summary>
    /// <param name="role">施法角色。</param><param name="config">固定配置。</param>
    /// <param name="rootSkillId">原始根技能。</param><returns>已学神话炽热剑影且是烈火时为真。</returns>
    public static bool RepeatCriticalFire(RoleInfo role, GameConfig config, int rootSkillId) =>
        rootSkillId == 82040000 && Has(role, config, 10, 1, 2, true);

    /// <summary>读取准确三毒技能的层数上限，不扩大到其他职业或通用施毒。</summary>
    /// <param name="role">施毒角色。</param><param name="config">固定配置。</param>
    /// <returns>普通三层，已学习对应神话毒素精通时六层。</returns>
    public static int PoisonMaxStacks(RoleInfo role, GameConfig config) =>
        Has(role, config, 9, 3, 3, true) ? 6 : 3;

    /// <summary>按准确效果修正持续时间，不重复扩大其他职业的相同状态类型。</summary>
    /// <param name="role">效果来源角色。</param><param name="config">固定配置。</param>
    /// <param name="effectId">EffectsConfig真实编号。</param><param name="configured">原持续毫秒。</param>
    /// <returns>非负持续时间。</returns>
    public static int EffectDuration(RoleInfo role, GameConfig config, int effectId, int configured)
    {
        if (IsThreePoison(effectId) && Has(role, config, 9, 3, 3))
            return checked(configured + 3000);
        if (effectId == 87130000 && Has(role, config, 15, 3, 2, true))
            return checked(configured + configured / 2);
        return Math.Max(0, configured);
    }

    /// <summary>读取有明确必定触发说明的控制概率，其他效果保留配置概率。</summary>
    /// <param name="role">效果来源角色。</param><param name="config">固定配置。</param>
    /// <param name="effectId">真实效果号。</param><param name="configured">原万分比概率。</param>
    /// <returns>本次施加的万分比概率。</returns>
    public static int EffectProbability(RoleInfo role, GameConfig config, int effectId, int configured)
    {
        if (effectId == 86050000 && Has(role, config, 7, 2, 3, true) ||
            effectId == 87130000 && Has(role, config, 15, 3, 2, true) ||
            effectId == 88120000 && Has(role, config, 15, 3, 3, true))
            return 10000;
        return configured;
    }

    /// <summary>按准确技能与充能效果修正概率，不改变无关效果或已必定触发的充能。</summary>
    /// <param name="role">施法来源快照。</param><param name="config">固定技能配置。</param>
    /// <param name="skillId">实际施法技能。</param><param name="effectId">待施加效果。</param>
    /// <param name="configured">原万分比概率。</param><returns>替换后的万分比概率。</returns>
    public static int ChargeProbability(RoleInfo role, GameConfig config, int skillId, int effectId, int configured)
    {
        if (effectId is not (84050000 or 84060002 or 184050000))
            return configured;
        if (skillId == 84050000 && Has(role, config, 7, 2, 1, true))
            return 10000;
        // 固定配置只确认雷电术；说明中的魔爆术尚无真实编号，不将群体雷电术猜作魔爆术。
        if (skillId == 84010000 && Has(role, config, 14, 2, 1))
            return Math.Max(configured, 1000);
        return configured;
    }

    /// <summary>读取紫毒生命上限压制，明确封顶优先于毒层数上限。</summary>
    /// <param name="role">施毒者。</param><param name="config">固定配置。</param>
    /// <param name="purpleStacks">由同一施毒者形成的有效紫毒层数。</param>
    /// <returns>生命上限压低比例，最多百分之十。</returns>
    public static decimal PurplePoisonHealthReduction(RoleInfo role, GameConfig config, int purpleStacks) =>
        Has(role, config, 8, 3, 3, true) ? Math.Clamp(purpleStacks, 0, 5) * .02m : 0;

    /// <summary>读取红毒神话的逐层易伤，不能与紫毒生命压制混用。</summary>
    /// <param name="role">施毒者。</param><param name="config">固定配置。</param>
    /// <param name="redStacks">由同一施毒者形成的有效红毒层数。</param>
    /// <returns>受到伤害增量比例，最多百分之十。</returns>
    public static decimal RedPoisonDamageBonus(RoleInfo role, GameConfig config, int redStacks) =>
        Has(role, config, 12, 3, 3, true) ? Math.Clamp(redStacks, 0, 5) * .02m : 0;

    /// <summary>读取魔法盾仍有效时的双防增量，由宿主按未加成本次双防基值计算。</summary>
    /// <param name="role">持盾角色。</param><param name="config">固定配置。</param>
    /// <param name="hasMagicShield">当前是否存在有效魔法盾。</param><returns>双防额外比例。</returns>
    public static decimal ShieldDefenseBonus(RoleInfo role, GameConfig config, bool hasMagicShield) =>
        hasMagicShield && Has(role, config, 10, 2, 3) ? .1m : 0;

    /// <summary>读取成功施法后有明确持续时长的自身保护。</summary>
    /// <param name="role">施法角色。</param><param name="config">固定配置。</param>
    /// <param name="rootSkillId">已成功施放的根技能号。</param><returns>尚未应用的保护规则。</returns>
    public static SkillUiProtection AfterCastProtection(RoleInfo role, GameConfig config, int rootSkillId) =>
        rootSkillId == 87140000 && Has(role, config, 16, 3, 2, true)
            ? new(3000, .25m, true) : default;

    /// <summary>读取凤凰神话濒死保护，普通恢复和三秒暴率效果仍沿已有配置。</summary>
    /// <param name="role">刚触发濒死恢复的角色。</param><param name="config">固定配置。</param>
    /// <param name="skillId">实际触发的濒死技能。</param><returns>独立两秒保护，不能覆盖普通三秒效果。</returns>
    public static SkillUiProtection NearDeathProtection(RoleInfo role, GameConfig config, int skillId) =>
        skillId == 85120000 && Has(role, config, 14, 2, 2, true)
            ? new(2000, .2m, false) : default;

    /// <summary>读取凤凰神话保护期间额外暴率，叠加普通配置已有百分之五后达到百分之十。</summary>
    /// <param name="role">角色快照。</param><param name="config">固定配置。</param>
    /// <param name="phoenixProtectionActive">两秒神话保护是否仍有效。</param>
    /// <returns>应在已有普通五百点基础上追加的万分点。</returns>
    public static int PhoenixCriticalRateBonus(RoleInfo role, GameConfig config, bool phoenixProtectionActive) =>
        phoenixProtectionActive && Has(role, config, 14, 2, 2, true) ? 500 : 0;

    /// <summary>读取神话爆燃时的额外暴伤，普通爆燃五百点暴率由原效果提供。</summary>
    /// <param name="role">角色快照。</param><param name="config">固定配置。</param>
    /// <param name="combustionActive">85100000爆燃效果是否仍有效。</param><returns>额外万分点暴击伤害。</returns>
    public static int CombustionCriticalDamageBonus(RoleInfo role, GameConfig config, bool combustionActive) =>
        combustionActive && Has(role, config, 12, 2, 2, true) ? 1000 : 0;

    /// <summary>读取神话净化数量上限，驱散实际成功数量由宿主用于随后增伤计算。</summary>
    /// <param name="role">净化角色。</param><param name="config">固定配置。</param>
    /// <param name="effectId">准确净化效果。</param><param name="configured">配置数量。</param>
    /// <returns>负一表示不限制，普通沿用配置的一次。</returns>
    public static int DispelCount(RoleInfo role, GameConfig config, int effectId, int configured) =>
        effectId == 87110000 && Has(role, config, 13, 3, 2, true) ? -1 : configured;

    /// <summary>读取圣洁之光按实际净化数获得的增伤；生命周期由对应施法状态持有。</summary>
    /// <param name="role">净化角色。</param><param name="config">固定配置。</param>
    /// <param name="removedDebuffs">实际成功删除的负面效果数，不含待删或免疫效果。</param>
    /// <returns>本次获得的加算伤害比例；宿主沿187111000的真实持续时间登记增益。</returns>
    public static decimal CleansingDamageBonus(RoleInfo role, GameConfig config, int removedDebuffs) =>
        Has(role, config, 13, 3, 2, true) ? Math.Max(0, removedDebuffs) * .03m : 0;

    /// <summary>修正召唤增益已有数值，避免把配置中的继承和真伤重复追加。</summary>
    /// <param name="role">召唤主人。</param><param name="config">固定配置。</param>
    /// <param name="effectId">准确召唤增益号。</param><param name="attribute">目标属性号。</param>
    /// <param name="configuredValue">原始属性分量，比例系数或万分点须沿用原值单位。</param>
    /// <returns>替换后的同单位分量。</returns>
    public static double SummonAttributeValue(RoleInfo role, GameConfig config, int effectId,
        int attribute, double configuredValue)
    {
        if (effectId == 89110000 && attribute == 172 && Has(role, config, 13, 3, 1, true))
            return configuredValue * 2;
        if (effectId == 89130001 && attribute == 74 && Has(role, config, 15, 3, 1))
            return 1000;
        return configuredValue;
    }

    /// <summary>按已激活技能的UI修正召唤寿命，明确永久时才覆盖JSON的时长。</summary>
    /// <param name="role">召唤主人快照。</param><param name="config">固定技能配置。</param>
    /// <param name="effectId">实际创建召唤的效果编号。</param><param name="configured">JSON给出的持续毫秒。</param>
    /// <returns>召唤持续毫秒，零表示永久；跨图不重新计算此值。</returns>
    public static int SummonDurationMilliseconds(RoleInfo role, GameConfig config, int effectId, int configured)
    {
        // SkillLevelConfig 9/当前等级/3/1的神话说明明确五只骷髅永久，预览与普通军团不受益。
        if (effectId is >= 189070000 and <= 189070004 && Has(role, config, 9, 3, 1, god: true))
            return 0;
        return configured;
    }

    /// <summary>读取神话黄泉号令的召唤伤害增量，主人伤害不得应用此项。</summary>
    /// <param name="role">召唤主人。</param><param name="config">固定配置。</param>
    /// <param name="commandActive">召唤实例上的黄泉号令三秒增益当前是否有效。</param>
    /// <returns>召唤自身伤害基值的附加比例。</returns>
    public static decimal SummonDamageBonus(RoleInfo role, GameConfig config, bool commandActive) =>
        commandActive && Has(role, config, 15, 3, 1, true) ? .1m : 0;

    /// <summary>从已学一气化三清的准确通用配置读取额外分身数，调用方仍须禁止分身递归召唤。</summary>
    /// <param name="role">发起原始分身召唤的角色。</param><param name="config">固定技能配置。</param>
    /// <param name="configured">当前分身技能自身的基础数量。</param>
    /// <returns>基础数量与当前113技能通用属性279的额外数量之和，至少为一。</returns>
    public static int CloneCount(RoleInfo role, GameConfig config, int configured = 1)
    {
        int count = Math.Max(1, configured);
        // 只有准确学习事实可授予额外数量；不能从角色总面板或展示槽推断已学习。
        if (!role.Game.Skills.TryGetValue(113, out RoleSkillInfo? learned) || learned.Index != 113 ||
            learned.Level <= 0 ||
            !SkillHelper.TryLevelConfig(config, 113, learned.Level, 0, 0, out JsonElement entry) ||
            Number(entry, "id") != 113 || Number(entry, "lv") != learned.Level ||
            Number(entry, "job") != 0 || Number(entry, "subJob") != 0 ||
            !entry.TryGetProperty("attr", out JsonElement attributes) ||
            attributes.ValueKind != JsonValueKind.Object ||
            !attributes.TryGetProperty("0", out JsonElement common) || common.ValueKind != JsonValueKind.Array)
            return count;
        foreach (JsonElement attribute in common.EnumerateArray())
        {
            // 固定客户端279明确表示额外分身数，其他永久属性不影响召唤数量。
            int extra = Number(attribute, "value");
            if (Number(attribute, "type") == 279 && extra > 0)
                count = checked(count + extra);
        }
        return count;
    }

    /// <summary>只匹配毒修的绿、紫、红毒真实效果，其他施毒不使用本槽位规则。</summary>
    /// <param name="effectId">效果号。</param><returns>属于三毒时为真。</returns>
    private static bool IsThreePoison(int effectId) => effectId is 88050000 or 88060000 or 88100000;

    /// <summary>读取资格字段，结构缺项时按无效资格处理。</summary>
    /// <param name="entry">准确等级配置。</param><param name="name">整数字段。</param>
    /// <returns>有效整数，缺项或类型错误为负一。</returns>
    private static int Number(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int number) ? number : -1;
}
