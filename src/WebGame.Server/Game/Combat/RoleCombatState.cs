using System.Text.Json;

namespace WebGame.Server;

/// <summary>角色实例拥有的临时战斗状态；不写入玩法JSON，重登不伪造离线战斗。</summary>
public sealed class RoleCombatState
{
    /// <summary>按EffectsConfig.group索引的有效效果，重复施放替换同组而不累加来源。</summary>
    public Dictionary<int, CombatEffectInfo> Effects = [];
    /// <summary>按真实被动技能编号保存的单调毫秒冷却。</summary>
    public Dictionary<int, long> PassiveEnds = [];
    /// <summary>各柄飞剑及奇遇效果的单调毫秒冷却，切换客户端不能绕过同会话频率。</summary>
    public Dictionary<int, long> FlyingSwordEnds = [];
    /// <summary>当前效果所属运行场景，切图后删除旧场景的临时效果。</summary>
    public int InstanceId;
    /// <summary>当前效果所属地图，防止旧地图的持续伤害跨图结算。</summary>
    public int MapId;
    /// <summary>按实例计数的一百毫秒回调次数。</summary>
    public long Ticks;
    /// <summary>创灭等独立资源的当前值，键为当前资源属性号；不与普通生命混用。</summary>
    public Dictionary<int, decimal> Resources = [];
    /// <summary>按真实来源技能保存的独立保护；每项单独到期，不伪造客户端效果编号。</summary>
    public Dictionary<int, SkillUiProtectionState> UiProtections = [];
    /// <summary>按持盾角色记录神寒冰屏障反制，只跟随被攻击时的同一面盾。</summary>
    public Dictionary<long, MagicShieldSlowState> ShieldSlows = [];
    /// <summary>成长、套装及创灭自有临时状态，与技能效果分开保存。</summary>
    public StrongerCombatState Stronger = new();

    /// <summary>深复制效果及冷却，角色快照不会共享可变集合。</summary>
    /// <returns>独立运行时战斗状态。</returns>
    public RoleCombatState Clone() => new()
    {
        Effects = Effects.ToDictionary(pair => pair.Key, pair => pair.Value.Clone()),
        PassiveEnds = new(PassiveEnds), FlyingSwordEnds = new(FlyingSwordEnds), Resources = new(Resources),
        InstanceId = InstanceId, MapId = MapId, Ticks = Ticks,
        UiProtections = new(UiProtections), ShieldSlows = new(ShieldSlows), Stronger = Stronger.Clone()
    };
}

/// <summary>一项由准确技能说明授予的运行时保护；值类型使深快照不共享可变保护对象。</summary>
/// <param name="End">单调毫秒截止时间。</param><param name="Reduction">独立伤害减免比例。</param>
/// <param name="DebuffImmune">本项有效期间是否免疫负面效果。</param>
public readonly record struct SkillUiProtectionState(long End, decimal Reduction, bool DebuffImmune);

/// <summary>神寒冰屏障反制的不可变来源，失盾、换盾、死亡或离开原场景立即失效。</summary>
/// <param name="AccountId">持盾账号。</param><param name="ActorId">持盾角色。</param>
/// <param name="ShieldToken">被攻击时准确盾实例的标识。</param>
/// <param name="InstanceId">反制产生的副本。</param><param name="MapId">反制产生的场景。</param>
/// <param name="SceneOwnerActorId">独立场景归属，公共场景为零。</param>
public readonly record struct MagicShieldSlowState(int AccountId, long ActorId, Guid ShieldToken,
    int InstanceId, int MapId, long SceneOwnerActorId);

/// <summary>一个已验证配置、已确定来源的临时战斗效果。</summary>
public sealed class CombatEffectInfo
{
    /// <summary>本次效果登记的准确身份；深复制保留，重施创建新值供跨实体生命周期验证。</summary>
    public Guid InstanceToken = Guid.NewGuid();
    /// <summary>EffectsConfig真实配置号。</summary>
    public int Id;
    /// <summary>施法技能编号，持续伤害不得误走主动攻击的切割分支。</summary>
    public int Skill;
    /// <summary>来源实体句柄。</summary>
    public long SourceHandle;
    /// <summary>来源角色编号，怪物来源为零。</summary>
    public long SourceActorId;
    /// <summary>来源账号，用于按账号门到场景门顺序结算持续伤害。</summary>
    public int SourceAccountId;
    /// <summary>来源职业，综合攻击属性按施法者职业而非受击者职业展开。</summary>
    public int SourceJob;
    /// <summary>自身装备独占技能产生的效果所依赖的准确装备UID；零表示不依赖穿戴。</summary>
    public long SourceEquipmentUid;
    /// <summary>效果开始时的单调毫秒。</summary>
    public long StartedAt;
    /// <summary>效果到期时的单调毫秒。</summary>
    public long ExpiresAt;
    /// <summary>原生法身表现使用的Unix毫秒截止时间，运行时单调时钟不可直接发给客户端。</summary>
    public long ClientDeadlineUnixMilliseconds;
    /// <summary>下一次周期事件的单调毫秒。</summary>
    public long NextTickAt;
    /// <summary>施加时固定的持续伤害输入，避免在怪物门内再查询施法者可变状态。</summary>
    public decimal Damage;
    /// <summary>施加时按来源攻击属性固定的每次恢复量，最大生命恢复仍按目标当前上限计算。</summary>
    public decimal Recovery;
    /// <summary>效果重复叠加次数，本地限制一百层避免无界增长。</summary>
    public int Stacks = 1;
    /// <summary>施法时来源属性快照，跨属性公式不得读取另一账号的可变对象。</summary>
    public Dictionary<int, double> SourceAttributes = [];
    /// <summary>本地护盾剩余吸收额度；消耗后由所属实例回调移除。</summary>
    public decimal Shield;
    /// <summary>护盾对每次伤害的吸收比例，范围零到一。</summary>
    public decimal ShieldRatio;
    /// <summary>护体类盾剩余承受次数，零表示不采用次数限制。</summary>
    public int ShieldHits;
    /// <summary>有限命中次数类技能效果的剩余次数；零表示不启用次数限制。</summary>
    public int RemainingHits;
    /// <summary>与吸收额度独立的伤害减免比例，范围零到一。</summary>
    public decimal Reduction;
    /// <summary>盾存在时按本次实际生命伤害计算的反射比例；战斗入口负责原子结算来源。</summary>
    public decimal Reflection;
    /// <summary>ChangeSkill效果暂时提供的技能编号，零表示没有替换。</summary>
    public int ReplacementSkill;
    /// <summary>联合效果的根效果组；根效果结束时清理同一来源的附属效果。</summary>
    public int ParentGroup;
    /// <summary>命中标记或周期控制器累计次数，只属于当前效果实例。</summary>
    public int Counter;
    /// <summary>本次来源资格确认的三毒上限，零表示使用普通配置叠加。</summary>
    public int PoisonMaximumStacks;
    /// <summary>本次来源已学神话紫毒提供的每层生命上限压制比例。</summary>
    public decimal PurpleHealthReductionPerStack;
    /// <summary>本次来源已学神话红毒提供的每层易伤比例。</summary>
    public decimal RedDamageBonusPerStack;

    /// <summary>复制单个效果和来源属性，候选伤害不能提前消费缓存护盾。</summary>
    /// <returns>独立效果对象。</returns>
    public CombatEffectInfo Clone()
    {
        CombatEffectInfo copy = (CombatEffectInfo)MemberwiseClone();
        copy.SourceAttributes = new(SourceAttributes);
        return copy;
    }
}

/// <summary>从真实效果配置消费已接通的属性和状态，不把客户端视觉状态当成永久属性。</summary>
internal static partial class CombatEffectHelper
{
    /// <summary>检查自身装备效果的来源是否仍穿戴；外施毒及其他来源不由目标装备决定。</summary>
    /// <param name="role">拥有本效果的实体。</param><param name="effect">已绑定来源的效果。</param>
    /// <returns>不依赖装备或准确来源实例仍穿戴时为真。</returns>
    public static bool HasEquipmentSource(RoleInfo role, CombatEffectInfo effect) =>
        effect.SourceEquipmentUid == 0 || role.Game.Items.Any(item =>
            item.Uid == effect.SourceEquipmentUid && item.EquipSlot >= 0 && item.Count == 1);

    /// <summary>验证附属效果仍属于同一施法实体，避免其他来源接管同组根效果。</summary>
    /// <param name="state">当前实体效果表。</param><param name="effect">待检查的效果。</param>
    /// <returns>没有根依赖或同来源根仍登记时为真。</returns>
    public static bool HasParent(RoleCombatState state, CombatEffectInfo effect) =>
        effect.ParentGroup == 0 ||
        state.Effects.TryGetValue(effect.ParentGroup, out CombatEffectInfo? parent) &&
        parent.SourceHandle == effect.SourceHandle && parent.SourceActorId == effect.SourceActorId;

    /// <summary>将属性效果叠到重建面板，跨属性读来源快照或目标基数，不逐效果连乘。</summary>
    /// <param name="role">拥有临时效果的角色。</param><param name="config">固定配置。</param>
    /// <param name="attributes">固定及永久百分比已经完成的面板。</param>
    public static void ApplyAttributes(RoleInfo role, GameConfig config, Dictionary<int, double> attributes)
    {
        Dictionary<int, double> original = new(attributes);
        foreach (CombatEffectInfo effect in role.Combat.Effects.Values)
        {
            if (effect.ExpiresAt <= Environment.TickCount64 || !HasEquipmentSource(role, effect) ||
                !config.TryEntry("EffectsConfig", effect.Id, out JsonElement entry) ||
                Number(entry, "type") is not (3 or 7 or 21 or 23 or 25 or 28 or 32) ||
                !entry.TryGetProperty("args", out JsonElement args))
                continue;
            int input = Number(args, "b");
            int output = Number(args, "d", input);
            if (Number(entry, "type") is 21 or 32)
                output = input;
            if (Number(entry, "type") is 23 or 25)
                output = Number(args, "f", input);
            if (output < 2)
                continue;
            // 国战烛龙的181为三攻百分比，必须展开至真实攻击，不能只增加一个未参与伤害的展示属性。
            if (effect.Id == 27002 && input == 181 && output == 181)
            {
                double rate = Value(args, "c") / 10000d;
                for (int attack = 4; attack <= 9; attack++)
                    attributes[attack] = attributes.GetValueOrDefault(attack) +
                        Math.Truncate(original.GetValueOrDefault(attack) * rate);
                continue;
            }
            // 剑修当前UI为降低三攻30%；旧表74实际是攻速，不能继续产生错误减速。
            if (effect.Id == 53090002)
                continue;
            attributes[output] = attributes.GetValueOrDefault(output) +
                AttributeDelta(effect, entry, original, role.Job, config);
        }
        // 法身双防百分比作用于真实防御，同一无Buff基数分别计算，召唤也复用此入口。
        for (int type = 10; type <= 13; type++)
            attributes[type] = attributes.GetValueOrDefault(type) +
                CelestialDharmakayaCombatHelper.DualDefenseDelta(role.Combat, config, type,
                    original.GetValueOrDefault(type), Environment.TickCount64);
        // 职业说明来源复用本次无临时增益基值，不从已经放大的面板重复乘算。
        ApplyUiAttributes(role, config, original, attributes);
        // 独立资源只覆盖当前值，不改变其上限或普通角色生命。
        foreach ((int type, decimal value) in role.Combat.Resources)
            attributes[type] = (double)value;
    }

    /// <summary>计算一条临时属性增量，玩家和怪物共用，不把前一条效果结果作为后一条基数。</summary>
    /// <param name="effect">效果快照。</param><param name="definition">真实定义。</param>
    /// <param name="target">目标无临时效果的基础面板。</param><param name="job">目标职业。</param>
    /// <param name="config">可用时按当前UI修正明确的原石来源。</param>
    /// <returns>按叠层累计的整数增量。</returns>
    public static double AttributeDelta(CombatEffectInfo effect, JsonElement definition,
        IReadOnlyDictionary<int, double> target, int job, GameConfig? config = null)
    {
        JsonElement args = definition.GetProperty("args");
        bool source = Number(args, "i", 1) == 0;
        IReadOnlyDictionary<int, double> baseline = source ? effect.SourceAttributes : target;
        double delta = Number(definition, "type") == 32
            ? Math.Clamp(Value(args, "c"), -Math.Abs(Value(args, "d")), Math.Abs(Value(args, "d")))
            : Value(args, "c") + (Number(definition, "type") == 3 ? Value(args, "g") : 0) +
                Attribute(baseline, Number(args, "b"), source ? effect.SourceJob : job) *
                (Value(args, "a") + (Number(definition, "type") == 3 ? Value(args, "f") : 0));
        delta = Math.Truncate(delta) * effect.Stacks;
        return config is null ? delta : CelestialDharmakayaCombatHelper.AttributeDelta(config, effect,
            definition, ThanosSkillHelper.AttributeDelta(config, effect, delta));
    }

    /// <summary>读取普通与综合攻击属性，属性165/166按来源职业展开。</summary>
    /// <param name="attributes">独立面板。</param><param name="type">原属性号。</param>
    /// <param name="job">职业1..3。</param><returns>有限属性值。</returns>
    public static double Attribute(IReadOnlyDictionary<int, double> attributes, int type, int job)
    {
        if (type is 165 or 166)
            type = (job switch { 1 => 4, 2 => 6, _ => 8 }) + (type == 166 ? 1 : 0);
        return attributes.TryGetValue(type, out double value) ? value : 0;
    }

    /// <summary>按生效顺序结算减伤和吸收盾；只修改调用方持有的独立候选或怪物实例。</summary>
    /// <param name="state">目标临时状态。</param><param name="config">固定效果配置。</param>
    /// <param name="damage">非负伤害。</param><returns>减免和盾吸收后的伤害。</returns>
    public static decimal Defend(RoleCombatState state, GameConfig config, decimal damage)
    {
        damage = Math.Max(0, damage);
        // 红毒神话易伤先作用于本次入伤，再由各项独立防御与护盾承受。
        damage += decimal.Floor(damage * RedPoisonVulnerability(state));
        long now = Environment.TickCount64;
        decimal protection = state.UiProtections.Values.Where(value => value.End > now)
            .Sum(value => value.Reduction);
        damage -= decimal.Floor(damage * Math.Clamp(protection, 0, 1));
        // 无敌先统一判定，不能先消费较早施加的盾后才发现伤害应被完全阻止。
        if (state.Effects.Values.Any(effect => effect.ExpiresAt > now &&
            config.TryEntry("EffectsConfig", effect.Id, out JsonElement entry) &&
            Number(entry, "type") == 4 && entry.TryGetProperty("args", out JsonElement args) &&
            Number(args, "i", -1) is 0 or 60))
            return 0;
        foreach (CombatEffectInfo effect in state.Effects.Values.OrderBy(value => value.StartedAt))
        {
            if (effect.ExpiresAt <= now)
                continue;
            damage = decimal.Floor(damage * (1 - Math.Clamp(effect.Reduction, 0, 1)));
            if (effect.Shield <= 0 || effect.ShieldRatio <= 0)
                continue;
            decimal absorbed = Math.Min(effect.Shield, decimal.Floor(damage * effect.ShieldRatio));
            damage -= absorbed;
            effect.Shield -= absorbed;
            if (absorbed > 0 && effect.ShieldHits > 0 && --effect.ShieldHits == 0)
                effect.ExpiresAt = now;
            // 保留条目到自身回调，统一发送移除包而不在纯公式中进行网络操作。
            if (effect.Shield <= 0)
                effect.ExpiresAt = now;
        }
        return damage;
    }

    /// <summary>汇总仍有效护盾的反射比例，反伤事件不再次触发反伤。</summary>
    /// <param name="state">受击者状态。</param><param name="damage">实际生命损失。</param>
    /// <returns>向下取整的反伤额度。</returns>
    public static decimal ReflectedDamage(RoleCombatState state, decimal damage) =>
        decimal.Floor(Math.Max(0, damage) * ReflectionRate(state));

    /// <summary>在扣盾前捕获反射比例，最后一击打碎盾仍按本击开始时的比例处理。</summary>
    /// <param name="state">防御前目标状态。</param><returns>范围零到一的反射比例。</returns>
    public static decimal ReflectionRate(RoleCombatState state) =>
        Math.Clamp(state.Effects.Values
            .Where(effect => effect.ExpiresAt > Environment.TickCount64)
            .Sum(effect => effect.Reflection), 0, 1);

    /// <summary>校验全局控制与指定技能槽限制；限制效果不会误封其他职业槽。</summary>
    /// <param name="role">施法角色。</param><param name="config">固定配置。</param>
    /// <param name="skill">完整技能号。</param><returns>当前技能允许施放时为真。</returns>
    public static bool CanCastSkill(RoleInfo role, GameConfig config, int skill)
    {
        if (StrongerCombatHelper.Active(role, "control"))
            return false;
        bool ignoreSilent = config.TryEntry("SkillsConfig", skill, out JsonElement skillEntry) &&
            Number(skillEntry, "ignoreSilent") == 1;
        if (HasStatus(role, config, 1, 9, 39, 53, 58, 62, 63, 69) ||
            !ignoreSilent && HasStatus(role, config, 19))
            return false;
        foreach (CombatEffectInfo effect in role.Combat.Effects.Values)
        {
            if (effect.ExpiresAt <= Environment.TickCount64)
                continue;
            JsonElement definition = config.Entry("EffectsConfig", effect.Id);
            JsonElement args = definition.GetProperty("args");
            int type = Number(definition, "type");
            int limited = Number(args, "b", Number(args, "d"));
            if (type == 4 && Number(args, "i", -1) == 21 && limited > 0 &&
                (limited == skill || limited == skill / 1000))
                return false;
            if (type != 31)
                continue;
            int slot = Number(args, "i");
            if (!role.Game.Skills.TryGetValue(slot, out RoleSkillInfo? learned) || learned.Level <= 0 ||
                !SkillHelper.TryLevelConfig(config, slot, learned.Level, role.Job, role.Game.SubJob,
                    out JsonElement level))
                continue;
            foreach (string field in new[] { "skill", "godskill" })
                if (level.TryGetProperty(field, out JsonElement skills) && skills.ValueKind == JsonValueKind.Array &&
                    skills.EnumerateArray().Any(value => value.GetInt32() / 1000 == skill / 1000))
                    return false;
        }
        return true;
    }

    /// <summary>累计真实命中次数并取出达到阈值的标记后续效果；每个标记最多触发一次。</summary>
    /// <param name="state">实际被命中的目标状态。</param><param name="config">固定配置。</param>
    /// <returns>须由持锁执行层施加到同一目标的效果号。</returns>
    public static int[] ConsumeHitEffectTriggers(RoleCombatState state, GameConfig config)
    {
        List<int> effects = [];
        foreach (CombatEffectInfo active in state.Effects.Values)
        {
            if (active.ExpiresAt <= Environment.TickCount64)
                continue;
            JsonElement definition = config.Entry("EffectsConfig", active.Id);
            if (Number(definition, "type") != 24)
                continue;
            JsonElement args = definition.GetProperty("args");
            active.Counter++;
            if (active.Counter < Math.Max(1, Number(args, "c", 1)))
                continue;
            int next = Number(args, "a");
            if (next > 0)
                effects.Add(next);
            active.ExpiresAt = Environment.TickCount64;
        }
        return effects.ToArray();
    }

    /// <summary>检查真实状态号是否仍在有效期内。</summary>
    /// <param name="role">角色快照。</param><param name="config">效果配置。</param>
    /// <param name="states">允许检查的一组StatusType编号。</param>
    /// <returns>任何一项命中时为真。</returns>
    public static bool HasStatus(RoleInfo role, GameConfig config, params int[] states) =>
        HasStatus(role.Combat, config, states);

    /// <summary>检查怪物、宝宝或玩家当前效果中的真实状态，不借用所属玩家效果。</summary>
    /// <param name="state">实际受检实体的运行时效果。</param><param name="config">固定效果配置。</param>
    /// <param name="states">待检查的状态编号。</param><returns>任一有效状态匹配时为真。</returns>
    public static bool HasStatus(RoleCombatState state, GameConfig config, params int[] states) =>
        state.Effects.Values.Any(effect => effect.ExpiresAt > Environment.TickCount64 &&
            config.TryEntry("EffectsConfig", effect.Id, out JsonElement entry) &&
            Number(entry, "type") == 4 && entry.TryGetProperty("args", out JsonElement args) &&
            states.Contains(Number(args, "i")));

    /// <summary>依据客户端禁止移动状态限制服务端移动，无法移动时不推进先前路径。</summary>
    /// <param name="role">当前角色。</param><param name="config">固定效果配置。</param>
    /// <returns>没有定身、失控或恐惧时为真。</returns>
    public static bool CanMove(RoleInfo role, GameConfig config) =>
        !StrongerCombatHelper.Active(role, "control") && !HasStatus(role, config, 1, 4, 9, 39, 52, 53, 63, 69);

    /// <summary>检查晕眩、冰冻、沉默、恐惧和明确禁技能状态。</summary>
    /// <param name="role">当前角色。</param><param name="config">固定效果配置。</param>
    /// <returns>可以主动施法时为真。</returns>
    public static bool CanCast(RoleInfo role, GameConfig config) =>
        !StrongerCombatHelper.Active(role, "control") && !HasStatus(role, config, 1, 9, 19, 39, 53, 58, 62, 63, 69);

    /// <summary>读取可选整数配置，不把缺少的状态号误认为无敌零。</summary>
    /// <param name="entry">配置节点。</param><param name="name">字段名。</param>
    /// <param name="fallback">字段缺失时的值。</param><returns>真实值或缺省值。</returns>
    public static int Number(JsonElement entry, string name, int fallback = 0) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(name, out JsonElement value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int number) ? number : fallback;

    /// <summary>读取可选有限小数配置。</summary>
    /// <param name="entry">配置节点。</param><param name="name">字段名。</param>
    /// <param name="fallback">缺省数值。</param><returns>有限值；非法数值明确拒绝。</returns>
    public static double Value(JsonElement entry, string name, double fallback = 0)
    {
        if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty(name, out JsonElement value))
            return fallback;
        double result = value.GetDouble();
        return double.IsFinite(result) ? result : throw new InvalidDataException("战斗配置包含非有限数值。");
    }
}
