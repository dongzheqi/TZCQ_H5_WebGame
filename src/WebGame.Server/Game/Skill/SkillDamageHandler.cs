using System.Text.Json;

namespace WebGame.Server;

/// <summary>统一脚本直伤、群攻、附加效果与被动事件，保持伤害和事件各自只结算一次。</summary>
public sealed partial class NetworkEngine
{
    private const int FiveElementRotationCooldownKey = -69;
    private const string FiveElementRotationCooldownCounter = "five-elements:rotation:ready";

    /// <summary>解析一个原子技能，calc0/6只施效果，分段飘字不重复扣总伤害。</summary>
    /// <param name="owner">准确主人且账号门已持有。</param><param name="runtime">根实例。</param>
    /// <param name="context">施法快照。</param><param name="action">原子动作。</param>
    /// <param name="peers">已锁参与者。</param><param name="depth">事件深度。</param>
    /// <returns>逐目标真实结算完成的任务。</returns>
    private async Task ResolveAtomicSkillAsync(ClientSession owner, SkillCastRuntime runtime, SkillContext context,
        SkillAction action, ClientSession[] peers, int depth)
    {
        int id = action.SkillId == 0 ? context.SkillId : action.SkillId;
        if (await TryResolveAscensionRoadSkillAsync(owner, runtime, context, action, peers, depth))
            return;
        JsonElement entry = config.Entry("SkillsConfig", id);
        RoleInfo current = roles.Peek(owner);
        SkillTarget? primary = FindSkillTarget(current,
            action.TargetHandle == 0 ? context.TargetHandle : action.TargetHandle, peers);
        int cast = CombatEffectHelper.Number(entry, "castType", 2);
        bool aroundSelf = cast == 3 && CombatEffectHelper.Number(entry, "targetType", 2) == 2 &&
            entry.TryGetProperty("affectRange", out _);
        if (StrongerPkMechanicsHelper.TargetsSelf(entry, 0) && !aroundSelf)
            primary = FindSkillTarget(current, context.SourceHandle, peers);
        if (aroundSelf)
            primary = null;
        if (context.FixedAreaCenter && primary is not null &&
            !InsideSkillArea(context, entry, primary, context.TargetX, context.TargetY))
            primary = null;
        if (primary is null && cast != 6 && !aroundSelf && !context.FixedAreaCenter)
            return;
        // 后续段先复验原目标；离场或离开同步视野时不能只获得本段自身增益。
        if (primary is not null && (!IsLegalSkillTarget(context.Source, primary, entry, context.SourceHandle) ||
            !IsSkillStageInRange(context, entry, primary)))
            return;
        if (entry.TryGetProperty("selfEff", out JsonElement selfEffects))
        {
            SkillTarget? self = FindSkillTarget(current, context.SourceHandle, peers);
            if (self is not null)
                foreach (JsonElement effect in selfEffects.EnumerateArray())
                    await ApplySkillEffectAsync(owner, context with { SkillId = id }, self,
                        effect.GetInt32(), peers, depth);
        }
        SkillTarget[] targets = SelectSkillTargets(context, entry, primary, peers).ToArray();
        int x = context.FixedAreaCenter ? context.TargetX : primary?.X ?? context.TargetX;
        int y = context.FixedAreaCenter ? context.TargetY : primary?.Y ?? context.TargetY;
        if (targets.Length == 0 && !entry.TryGetProperty("selfEff", out _))
            return;
        await BroadcastCombatAsync(current, 2, 1, SkillResult(context.SourceHandle,
            primary?.Handle ?? 0, id, x, y, targets.Select(target => target.Handle).ToArray()));
        // 劫雷的真实攻击系数由61004效果结算，根技能缺args，不能额外补一段普通职业攻击。
        int calculation = StrongerPkMechanicsHelper.IsHeavenThunder(id)
            ? 0 : CombatEffectHelper.Number(entry, "calcType", 1);
        SkillRevHelper.TryEvaluate(entry, Random.Shared.Next(10000), out SkillRevResult rev);
        bool usedRev = false;
        bool repeatCritical = false;
        long comboTarget = 0;
        int spreadCount = 0;
        foreach (SkillTarget target in targets)
        {
            if (!IsLegalSkillTarget(context.Source, target, entry, context.SourceHandle))
                continue;
            if (target.Monster is MonsterInfo ascensionTarget &&
                AscensionRoadHelper.IsMap(config, ascensionTarget.InstanceId, ascensionTarget.SceneId) &&
                !IsAuthorizedAscensionRoadDamage(owner, id, context.SourceHandle))
            {
                // 只有主角色普通攻击保留飞升触发事件；普通技能、毒、分身与宝宝不借此伤害神命。
                if (context.SourceHandle == EntityHandle(current) && id is 10001 or 10002 or 10003 &&
                    roles.Peek(owner).Game.AscensionRoad.Challenge is { CandidateWave: 0 })
                    await TriggerSkillPassivesAsync(owner, runtime, context,
                        new SkillEvent(SkillEventKind.Hit, id, target.Handle)
                        {
                            TargetIsMonster = true, TargetIsBoss = IsBossMonster(ascensionTarget)
                        }, peers, depth + 1);
                continue;
            }
            bool killed = false;
            decimal actual = 0;
            bool critical = false;
            if (calculation is not (0 or 6 or 8))
            {
                bool roadDamage = target.Monster is MonsterInfo roadVictim &&
                    AscensionRoadHelper.IsMap(config, roadVictim.InstanceId, roadVictim.SceneId);
                // 没有充能的引爆段没有实际命中，不能借零普伤在统一入口追加真伤。
                if (calculation == 12 && SkillEffectGroupStacks(target, 84050000, context.Now) == 0)
                    continue;
                bool hiddenCritical = await ConsumeHiddenStrikeAsync(owner, context, entry);
                (decimal damage, decimal cut, bool isCritical) =
                    CalculateSkillHit(context, entry, target, action, runtime.Chain.RootSkillId, hiddenCritical);
                // 当前生命斩杀每个根技能每目标只消费一次，组合和连击共用该边界。
                decimal executionRate = roadDamage ? 0 :
                    SkillUiRuleHelper.CurrentHpExecutionRate(context.Source, config, runtime.Chain.RootSkillId);
                if (executionRate > 0 && runtime.ExecutionTargets.Add(target.Handle))
                {
                    decimal hp = target.Monster?.Hp ?? target.Summon?.Hp ??
                        (target.Session is ClientSession victim ? roles.Peek(victim).Hp : 0);
                    // 神光末阶只抵扣当前生命斩杀分量；独立机制不从主人事实赠予召唤物。
                    decimal execution = decimal.Floor(hp * executionRate);
                    if (target.Session is ClientSession guarded &&
                        LevelGrowthHelper.Level(roles.Peek(guarded), 159, 5) > 0)
                        execution = decimal.Floor(execution * .7m);
                    damage += execution;
                    // 斩杀效果真实发动后向目标广播73001，客户端据此显示hero_zhansha斩杀大字。
                    if (execution > 0)
                        await BroadcastCombatAsync(current, 2, 1,
                            SkillResult(context.SourceHandle, target.Handle, 73001, -1, -1));
                }
                if (cut > 0 && !runtime.CuttingTargets.Add(target.Handle))
                    cut = 0;
                if (cut > 0)
                    cut += decimal.Floor(cut * (decimal)rev.CuttingRate);
                critical = isCritical;
                if (!roadDamage)
                    (damage, critical) = await ApplyThanosDoubleCriticalAsync(owner, runtime,
                        context with { TargetHandle = target.Handle }, damage, critical, peers, depth);
                if (target.Monster is MonsterInfo monster)
                {
                    actual = await SettleMonsterDamageAsync(owner, context.Source, monster, damage,
                        cut, critical, id, context.Now, false, context.SourceHandle, peers, depth,
                        ascensionDamage: roadDamage,
                        officeEligible: IsStrengthActiveSkill(id) &&
                            IsStrengthActiveSkill(runtime.Chain.RootSkillId));
                    killed = monster.Hp <= 0;
                }
                else if (target.Session is ClientSession peer)
                {
                    (actual, killed) = await SettleRoleSkillDamageAsync(owner, peer, runtime, context,
                        id, damage, critical, peers, depth, false);
                }
                else if (target.Summon is SkillSummonInfo summon)
                {
                    decimal hp = summon.Hp;
                    await ApplySkillSummonDamageAsync(owner, context.Source, summon, id, damage,
                        critical, context.Now, context.SourceHandle, peers, depth + 1);
                    actual = Math.Max(0, hp - summon.Hp);
                    killed = hp > 0 && summon.Hp <= 0;
                }
                // 反伤可能在目标结算内击倒施法者；此后不能再给目标追加效果或推进群攻段。
                if (runtime.Stopped || roles.Peek(owner).Hp <= 0)
                    return;
            }
            int chargeBefore = SkillEffectGroupStacks(target, 84050000, context.Now);
            if (!killed && entry.TryGetProperty("tarEff", out JsonElement effects))
                foreach (JsonElement effect in effects.EnumerateArray())
                    await ApplySkillEffectAsync(owner, context with { SkillId = id }, target,
                        effect.GetInt32(), peers, depth);
            if (!killed && target.Handle != primary?.Handle &&
                PoisonSpreadApplied(target, id, context.Source, context.Now))
                spreadCount++;
            // 神龙爪仅对本段真实受伤且存活的目标追加准确的一秒眩晕效果。
            if (!killed && actual > 0 && id == 83110000 &&
                SkillUiRuleHelper.Has(context.Source, config, 13, 1, 1, true))
                await ApplySkillEffectAsync(owner, context with { SkillId = id }, target,
                    183110000, peers, depth);
            // 充能属于受击目标；免疫、概率失败或满层未增长不产生获得事件。
            if (!killed && SkillEffectGroupStacks(target, 84050000, context.Now) > chargeBefore)
                await DispatchSkillEventAsync(owner, runtime, context,
                    new SkillEvent(SkillEventKind.ChargeGained, id, target.Handle), peers, depth);
            if (!killed && CombatEffectHelper.Number(entry, "teleport") == 2)
                await RepelSkillTargetAsync(context, target, entry, peers);
            if (actual > 0)
            {
                // 根施法共享一次概率事实；毒、反伤和附属实体不经这个真实主动命中入口。
                if (target.Monster is MonsterInfo sweepCenter)
                    await TryTriggerSweepAsync(owner, runtime, context with { SkillId = id },
                        sweepCenter, peers, depth);
                // 九霄剑阵的真实子段可触发飞剑特效，其他主动技能不借用该资格。
                if (runtime.Chain.RootSkillId == 50055000 && target.Monster is MonsterInfo swordTarget &&
                    swordTarget.Hp > 0 && context.SourceHandle == EntityHandle(current))
                    await ApplyFlyingSwordAdventuresOwnedAsync(owner, swordTarget, peers, context.Now,
                        FlyingSwordCombatHelper.Damage(roles.Peek(owner)));
                if (runtime.Stopped || roles.Peek(owner).Hp <= 0)
                    return;
                killed = target.Monster?.Hp <= 0 || killed;
                usedRev = true;
                SkillEvent hit = new(killed ? SkillEventKind.Kill : SkillEventKind.Hit, id, target.Handle, killed)
                {
                    TargetIsMonster = target.Monster is not null,
                    TargetIsPlayer = target.Session is not null,
                    TargetIsBoss = target.Monster is not null && IsBossMonster(target.Monster)
                };
                await DispatchSkillEventAsync(owner, runtime, context, hit, peers, depth);
                if (killed)
                    await DispatchSkillEventAsync(owner, runtime, context,
                        hit with { Kind = SkillEventKind.Hit }, peers, depth);
                if (critical)
                {
                    // 神炽焰连击仅在火球本身实际暴击后施加灼烧，不能由其他技能借槽位触发。
                    int criticalEffect = SkillUiRuleHelper.CriticalTargetEffect(context.Source, config, id);
                    if (!killed && criticalEffect > 0)
                        await ApplySkillEffectAsync(owner, context with { SkillId = id }, target,
                            criticalEffect, peers, depth);
                    await DispatchSkillEventAsync(owner, runtime, context,
                        hit with { Kind = SkillEventKind.CriticalHit }, peers, depth);
                    if (!killed)
                        repeatCritical |= SkillUiRuleHelper.RepeatCriticalFire(context.Source, config,
                            runtime.Chain.RootSkillId);
                }
                if (!killed && comboTarget == 0)
                    comboTarget = target.Handle;
                if (context.IsRepeat)
                    await DispatchSkillEventAsync(owner, runtime, context,
                        hit with { Kind = SkillEventKind.ComboHit }, peers, depth);
                if (!killed)
                {
                    // 三毒叠层等状态被动随真实命中目标检查，不错误地只检查施法者自己的效果。
                    await DispatchSkillEventAsync(owner, runtime, context,
                        hit with { Kind = SkillEventKind.StateCheck }, peers, depth);
                    RoleCombatState? combat = target.Monster?.Combat;
                    if (combat is not null)
                        foreach (int effect in CombatEffectHelper.ConsumeHitEffectTriggers(combat, config))
                            await ApplySkillEffectAsync(owner, context, target, effect, peers, depth);
                    if (target.Session is ClientSession marked)
                    {
                        int[] triggered = [];
                        roles.Update(marked, candidate =>
                            triggered = CombatEffectHelper.ConsumeHitEffectTriggers(candidate.Combat, config));
                        foreach (int effect in triggered)
                            await ApplySkillEffectAsync(owner, context, target, effect, peers, depth);
                    }
                    if (target.Summon is SkillSummonInfo markedSummon)
                        foreach (int effect in CombatEffectHelper.ConsumeHitEffectTriggers(markedSummon.Combat, config))
                            await ApplySkillEffectAsync(owner, context, target, effect, peers, depth);
                }
            }
        }
        await ApplyPoisonSpreadMovementAsync(owner, context with { SkillId = id }, spreadCount);
        // 九霄的追加段在读取命中前层数后引爆全部充能，不能在计算前清空。
        if (calculation == 12)
            foreach (SkillTarget target in targets)
                await RemoveSkillEffectGroupAsync(context, target, 84050000);
        // 组合的实际子段同样能触发根技能连击；根实例仅授予一次，额外轮次不能递归自身。
        bool hasRoot = config.TryEntry("SkillsConfig", runtime.Chain.RootSkillId, out JsonElement rootEntry);
        bool activeRoot = hasRoot &&
            context.SourceHandle == EntityHandle(context.Source) &&
            !rootEntry.TryGetProperty("passive", out _);
        if (usedRev && comboTarget != 0 && activeRoot && !runtime.ComboStarted &&
            (repeatCritical || RollCritical(context.Source.Game.Attributes.GetValueOrDefault(154))))
        {
            runtime.ComboStarted = true;
            await RepeatSkillRootAsync(owner, runtime, context with { TargetHandle = comboTarget }, peers, depth + 1);
        }
        if (usedRev && rev.MpRecovery > 0)
        {
            if (TryGetSkillSummon(context.SourceHandle, out SkillSummonInfo? summon) && summon is not null)
            {
                summon.Snapshot.Mp = Math.Min(summon.Snapshot.MpMax,
                    (long)summon.Snapshot.Mp + rev.MpRecovery);
                await BroadcastCombatAsync(current, 0, 24, SkillSummonAttributeState(summon));
            }
            else
            {
                // 吸蓝只原地推进内存并即时下发属性，避免每次命中克隆整角色。
                RoleInfo restored = ApplyVitalMemoryProgress(owner, candidate =>
                {
                    candidate.Mp = Math.Min(candidate.MpMax, candidate.Mp + rev.MpRecovery);
                    candidate.Game.Attributes[1] = candidate.Mp;
                });
                await NotifyVitalAttributesAsync(owner, restored);
            }
        }
    }

    /// <summary>从当前锁定实体按主目标优先、距离和句柄选出配置要求的范围目标。</summary>
    /// <param name="context">当前施法上下文。</param><param name="entry">真实技能配置。</param>
    /// <param name="primary">主目标；地面技能可为空。</param><param name="peers">已锁角色。</param>
    /// <returns>稳定且不重复的合法目标。</returns>
    private IEnumerable<SkillTarget> SelectSkillTargets(SkillContext context, JsonElement entry,
        SkillTarget? primary, ClientSession[] peers)
    {
        int maximum = Math.Clamp(CombatEffectHelper.Number(entry, "affectCount", 1), 1, 128);
        if (primary is not null)
            yield return primary;
        if (maximum == 1 && primary is not null)
            yield break;
        List<SkillTarget> candidates = [];
        foreach (ClientSession peer in peers)
        {
            // 同场景参与者账号门已锁定，只读权威引用即可，不再逐个深拷贝。
            RoleInfo role = roles.Peek(peer);
            if (role.Hp > 0)
                candidates.Add(new(EntityHandle(role), role.X, role.Y, Session: peer));
        }
        if (monsters.TryGetValue((context.Source.InstanceId, context.Source.MapId, SceneOwnerActorId(context.Source)), out List<MonsterInfo>? list))
            candidates.AddRange(list.Where(value => value.Hp > 0 && !value.Reserved)
                .Select(value => new SkillTarget(value.Handle, value.Spawn.X, value.Spawn.Y, Monster: value)));
        candidates.AddRange(GetSkillSummons(context.Source).Where(value => value.Hp > 0 &&
                value.SceneOwnerActorId == SceneOwnerActorId(context.Source) &&
                peers.Any(peer => ReferenceEquals(peer, value.Owner) && IsCombatOwner(peer)))
            .Select(value => new SkillTarget(value.Handle, value.X, value.Y, Summon: value)));
        int centerX = context.FixedAreaCenter ? context.TargetX : primary?.X ?? context.TargetX;
        int centerY = context.FixedAreaCenter ? context.TargetY : primary?.Y ?? context.TargetY;
        int count = primary is null ? 0 : 1;
        foreach (SkillTarget candidate in candidates.Where(value => value.Handle != primary?.Handle)
                     .OrderBy(value => Distance(centerX, centerY, value.X, value.Y)).ThenBy(value => value.Handle))
        {
            if (count >= maximum)
                yield break;
            if (!IsLegalSkillTarget(context.Source, candidate, entry, context.SourceHandle) ||
                !InsideSkillArea(context, entry, candidate, centerX, centerY))
                continue;
            count++;
            yield return candidate;
        }
    }

    /// <summary>按配置圆形角度、线段宽度或数字半径验证范围，方向取真实主目标。</summary>
    /// <param name="context">来源和中心快照。</param><param name="entry">技能配置。</param>
    /// <param name="target">候选目标。</param><param name="x">目标中心横坐标。</param>
    /// <param name="y">目标中心纵坐标。</param><returns>目标位于作用范围时为真。</returns>
    private static bool InsideSkillArea(SkillContext context, JsonElement entry, SkillTarget target, int x, int y)
    {
        if (!entry.TryGetProperty("affectRange", out JsonElement area))
            return false;
        if (area.ValueKind == JsonValueKind.Number)
            return Distance(x, y, target.X, target.Y) <= area.GetInt32();
        if (area.ValueKind != JsonValueKind.Object || !area.TryGetProperty("param", out JsonElement param) ||
            param.ValueKind != JsonValueKind.Array || param.GetArrayLength() == 0)
            return false;
        if (!context.FixedAreaCenter && CombatEffectHelper.Number(area, "center") != 1)
            (x, y) = (context.Source.X, context.Source.Y);
        double dx = (long)target.X - x, dy = (long)target.Y - y;
        int radius = param[0].GetInt32();
        int type = CombatEffectHelper.Number(area, "type");
        if (type == 1)
        {
            if (dx * dx + dy * dy > (double)radius * radius)
                return false;
            int angle = param.GetArrayLength() > 1 ? param[1].GetInt32() : 360;
            if (angle >= 360 || dx == 0 && dy == 0)
                return true;
            double tx = context.TargetX - context.Source.X, ty = context.TargetY - context.Source.Y;
            double length = Math.Sqrt((tx * tx + ty * ty) * (dx * dx + dy * dy));
            return length > 0 && (dx * tx + dy * ty) / length >= Math.Cos(angle * Math.PI / 360);
        }
        if (type is 2 or 3)
        {
            double tx = context.TargetX - context.Source.X, ty = context.TargetY - context.Source.Y;
            double norm = Math.Sqrt(tx * tx + ty * ty);
            if (norm == 0) return false;
            double along = (dx * tx + dy * ty) / norm;
            double across = Math.Abs(dx * ty - dy * tx) / norm;
            double width = param.GetArrayLength() > 1 ? Math.Max(.5, param[1].GetDouble() / 2) : .5;
            return along >= 0 && along <= radius && across <= width;
        }
        return false;
    }

    /// <summary>按同一攻击、防御、暴击及附加参数结算总伤害，切割只用于主动打怪。</summary>
    /// <param name="context">固定数值快照。</param><param name="entry">真实技能参数。</param>
    /// <param name="target">权威目标。</param><param name="action">脚本附加倍率。</param>
    /// <param name="rootSkillId">本次原始技能编号，子段使用根技能的说明资格。</param>
    /// <param name="forceCritical">本次直接破隐攻击取得的必暴资格，不由旧效果快照延续。</param>
    /// <returns>总普伤、独立切割与暴击结果。</returns>
    private (decimal Damage, decimal Cut, bool Critical) CalculateSkillHit(SkillContext context,
        JsonElement entry, SkillTarget target, SkillAction action, int rootSkillId = 0, bool forceCritical = false)
    {
        JsonElement args = entry.TryGetProperty("args", out JsonElement value) ? value : default;
        RoleInfo source = context.Source;
        if (CombatEffectHelper.Number(entry, "calcType", 1) == 16)
        {
            // 专属倍率只作用于创灭攻防，不叠普通职业暴击、切割和常驻真伤。
            IReadOnlyDictionary<int, double> roadDefense = target.Monster is MonsterInfo roadMonster
                ? MonsterEffectAttributes(roadMonster) : new Dictionary<int, double>();
            var hit = AscensionRoadSkillHelper.Damage(source, config, roadDefense,
                CombatEffectHelper.Number(entry, "id", context.SkillId),
                target.Monster is MonsterInfo boss && IsBossMonster(boss),
                (decimal)CombatEffectHelper.Value(args, "a", 1) * (decimal)action.DamageRate *
                (decimal)CombatEffectHelper.Value(args, "damageRate", 10000) / 10000m);
            return (hit.Damage, 0, hit.Critical);
        }
        if (context.SourceHandle == EntityHandle(source) &&
            source.Combat.Effects.Values.Any(effect => effect.Id is 81101000 or 81102000 or 81103000) &&
            accounts.TryGetValue(source.AccountId, out ClientSession? hiddenOwner) &&
            hiddenOwner.ActorId == source.ActorId && IsCombatOwner(hiddenOwner) &&
            !CombatEffectHelper.IsHidden(roles.Peek(hiddenOwner).Combat))
        {
            // 后续段保留施法快照，仅剔除已经消费或到期的隐匿面板，不能继续获得旧的必暴加成。
            source = source.Clone();
            foreach (int group in source.Combat.Effects.Where(pair =>
                         pair.Value.Id is 81101000 or 81102000 or 81103000).Select(pair => pair.Key).ToArray())
                source.Combat.Effects.Remove(group);
            RoleAttrHelper.Recalculate(source, config);
        }
        int attackType = CombatEffectHelper.Number(args, "attr", source.Job switch { 1 => 4, 2 => 6, _ => 8 });
        if (attackType is 165 or 166)
            attackType = source.Job switch { 1 => 4, 2 => 6, _ => 8 };
        attackType = ResolveSkillSummonAttackType(context.SourceHandle, attackType);
        int defenseType = attackType is 4 or 5 ? 10 : 12;
        double minimum = source.Game.Attributes.GetValueOrDefault(attackType);
        double maximum = source.Game.Attributes.GetValueOrDefault(attackType + 1);
        int calc = CombatEffectHelper.Number(entry, "calcType", 1);
        if (calc == 11 && context.SourceHandle == EntityHandle(source) &&
            accounts.TryGetValue(source.AccountId, out ClientSession? cloneOwner) && IsCombatOwner(cloneOwner))
        {
            // 分身合击只汇总当前有效分身，不能把普通召唤或已过期实体加入总攻击。
            foreach (SkillSummonInfo clone in GetSkillSummons(source).Where(value =>
                         value.IsClone && ReferenceEquals(value.Owner, cloneOwner) && value.Hp > 0))
            {
                minimum += clone.Snapshot.Game.Attributes.GetValueOrDefault(attackType);
                maximum += clone.Snapshot.Game.Attributes.GetValueOrDefault(attackType + 1);
            }
        }
        double attack = RollRoleAttack(minimum, maximum);
        IReadOnlyDictionary<int, double> targetAttributes = target.Session is ClientSession session
            ? roles.Peek(session).Game.Attributes :
            target.Summon is SkillSummonInfo summoned ? summoned.Snapshot.Game.Attributes :
            target.Monster is MonsterInfo monster ? MonsterEffectAttributes(monster) : new Dictionary<int, double>();
        double defense = targetAttributes.GetValueOrDefault(defenseType) / 2 +
            targetAttributes.GetValueOrDefault(defenseType + 1) / 2;
        if (action.IgnoreDefense || TryGetSkillSummon(context.SourceHandle, out SkillSummonInfo? attacker) &&
            attacker is not null && attacker.IgnoreDefense)
            defense = 0;
        double enhancement = source.Game.Attributes.GetValueOrDefault(CombatEffectHelper.Number(args, "d", -1));
        double coefficient = SkillUiRuleHelper.AttackCoefficient(source, config,
            CombatEffectHelper.Number(entry, "id", context.SkillId), CombatEffectHelper.Value(args, "a", 1));
        double raw = attack * coefficient * (1 + enhancement / 10000) +
            CombatEffectHelper.Value(args, "b") - defense;
        if (calc == 12)
            raw = attack * CombatEffectHelper.Value(args, "a") *
                SkillEffectGroupStacks(target, CombatEffectHelper.Number(args, "b"), context.Now) - defense;
        if (calc == 12 && SkillEffectGroupStacks(target, CombatEffectHelper.Number(args, "b"), context.Now) == 0)
            return (0, 0, false);
        // 雷系额外分量取attr1/a1明确参数；不能仅按calcType放行却漏掉该分量。
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("attr1", out _))
            raw += CombatEffectHelper.Attribute(source.Game.Attributes,
                CombatEffectHelper.Number(args, "attr1"), source.Job) * CombatEffectHelper.Value(args, "a1");
        decimal damage = Math.Max(config.Combat.MinimumDamage, decimal.Floor((decimal)Math.Max(0, raw)));
        bool bound = HasSkillTargetStatus(target, 4);
        bool critical = forceCritical || RollCritical(source.Game.Attributes.GetValueOrDefault(79) -
            targetAttributes.GetValueOrDefault(80) +
            SkillUiRuleHelper.CriticalRateBonus(source, config, bound) +
            SkillUiRuleHelper.PhoenixCriticalRateBonus(source, config,
                HasSkillUiProtection(source, 85120000, context.Now)));
        if (critical)
        {
            Dictionary<int, double> inputs = new(source.Game.Attributes)
            {
                [82] = targetAttributes.GetValueOrDefault(82), [84] = targetAttributes.GetValueOrDefault(84)
            };
            int criticalBonus = SkillUiRuleHelper.CombustionCriticalDamageBonus(
                source, config, source.Combat.Effects.Values.Any(effect =>
                    effect.Id == 85100000 && effect.ExpiresAt > context.Now));
            // 暴伤公式最低倍率为1；UI新增暴伤在既有有效倍率之上追加，不能被最低值吞掉。
            if (criticalBonus > 0)
                inputs[83] = Math.Max(inputs.GetValueOrDefault(83),
                    10000 + inputs.GetValueOrDefault(84)) + criticalBonus;
            damage = CriticalDamage(damage, inputs, out _);
        }
        decimal bonus = SkillUiRuleHelper.OutgoingDamageBonus(source, config,
            rootSkillId == 0 ? context.SkillId : rootSkillId, HasSkillTargetStatus(target, 9), bound,
            SkillEffectGroupStacks(target, 185060000, context.Now) > 0, SkillPoisonStacks(target, context.Now));
        bonus += CombatEffectHelper.CleansingDamageBonus(source.Combat);
        if (TryGetSkillSummon(context.SourceHandle, out SkillSummonInfo? damagingSummon) &&
            damagingSummon is not null)
        {
            // 号令增伤只取当前三秒增益；常驻真伤统一留给实际扣血入口追加一次。
            bonus += SkillUiRuleHelper.SummonDamageBonus(roles.Peek(damagingSummon.Owner), config,
                damagingSummon.Combat.Effects.Values.Any(effect =>
                    effect.Id is 89130000 or 89130001 && effect.ExpiresAt > context.Now));
        }
        damage += decimal.Floor(damage * bonus);
        if (target.Session is not null || target.Summon is not null)
            damage = decimal.Floor(damage * Math.Max(0, 1 +
                (decimal)(source.Game.Attributes.GetValueOrDefault(93) -
                    targetAttributes.GetValueOrDefault(94)) / 10000m));
        if (target.Session is ClientSession poisonVictim)
            damage -= decimal.Floor(damage * Math.Clamp(SkillUiRuleHelper.IncomingPoisonReduction(
                roles.Peek(poisonVictim), config, SkillPoisonStacks(source.Combat, context.Now)), 0, 1));
        // damageRate是该段占整套技能的万分比，specialParam.section只拆飘字，不另扣生命。
        damage = Math.Max(0, decimal.Floor(damage * (decimal)action.DamageRate *
            (decimal)CombatEffectHelper.Value(args, "damageRate", 10000) / 10000m));
        bool passive = entry.TryGetProperty("passive", out JsonElement passiveEntry) &&
            passiveEntry.ValueKind == JsonValueKind.Object;
        // 法象刀刀切割与普通切割共用主动打怪限制，被动、PK和持续毒不借此追加。
        decimal cut = target.Monster is not null && !passive
            ? Math.Max(0, (decimal)source.Game.Attributes.GetValueOrDefault(68)) +
              Math.Max(0, (decimal)source.Game.Attributes.GetValueOrDefault(662)) : 0;
        return (damage, cut, critical);
    }

    /// <summary>施加真实目标效果；召唤类由附属实体入口创建而非只显示Buff。</summary>
    /// <param name="owner">已持主人门。</param><param name="context">来源快照。</param>
    /// <param name="target">权威目标。</param><param name="id">效果号。</param>
    /// <param name="peers">已锁参与者。</param><param name="depth">递归边界。</param>
    /// <returns>效果或附属实体完成的任务。</returns>
    private async Task ApplySkillEffectAsync(ClientSession owner, SkillContext context, SkillTarget target,
        int id, ClientSession[] peers, int depth)
    {
        if (depth >= 8)
            return;
        // type26只创建当前角色的形态根，不展开其unionBuff清理目录。
        if (await TryApplyCelestialFormAsync(owner, context, target, id))
            return;
        JsonElement definition = config.Entry("EffectsConfig", id);
        if (CombatEffectHelper.Number(definition, "type") is 7 or 13 or 19)
        {
            await ApplySkillFieldAsync(owner, context, target.Handle, target.X, target.Y, id, peers, depth);
            return;
        }
        if (CombatEffectHelper.Number(definition, "type") == 5)
        {
            if (context.SourceHandle != EntityHandle(context.Source))
                return;
            JsonElement args = definition.GetProperty("args");
            await CreateSkillSummonsAsync(owner, context.Source, new SkillAction
            {
                Kind = SkillActionKind.Summon, SkillId = context.SkillId,
                SummonTemplateId = CombatEffectHelper.Number(args, "b"),
                SummonSourceGroup = CombatEffectHelper.Number(definition, "group", id),
                Count = Math.Max(1, CombatEffectHelper.Number(args, "a", 1)),
                DurationMilliseconds = SkillUiRuleHelper.SummonDurationMilliseconds(context.Source, config, id,
                    CombatEffectHelper.Number(definition, "duration") > 0
                    ? CombatEffectHelper.Number(definition, "duration")
                    : checked(CombatEffectHelper.Number(args, "c") * 1000)),
                AttributeRate = CombatEffectHelper.Value(args, "d", 1),
                X = target.X, Y = target.Y
            }, peers);
            return;
        }
        if (target.Monster is MonsterInfo monster)
            await AddMonsterCombatEffectAsync(context.Source, monster, context.SkillId, id,
                context.Now, context.SourceHandle, peers, depth, context);
        else if (target.Session is ClientSession peer)
            await AddRoleCombatEffectAsync(peer, context.Source, context.SkillId, id,
                context.Now, context.SourceHandle, peers, depth, context);
        else if (target.Summon is not null)
            await ApplySkillSummonEffectAsync(owner, context, target, id, peers, depth);
    }

    /// <summary>预判普通生命和神命致死；提交在已准备候选重算防御并复用本击概率，反伤不再次反射。</summary>
    /// <param name="owner">来源主人。</param><param name="targetSession">目标账号门。</param>
    /// <param name="runtime">根实例。</param><param name="context">施法快照。</param>
    /// <param name="skill">实际伤害技能。</param><param name="damage">减防后普伤。</param>
    /// <param name="critical">是否暴击。</param><param name="peers">已锁会话。</param>
    /// <param name="depth">当前事件深度。</param><param name="reflected">本伤害是否已经是反伤。</param>
    /// <returns>实际生命损失及本次是否死亡。</returns>
    private async Task<(decimal Damage, bool Killed)> SettleRoleSkillDamageAsync(ClientSession owner,
        ClientSession targetSession, SkillCastRuntime runtime, SkillContext context, int skill,
        decimal damage, bool critical, ClientSession[] peers, int depth, bool reflected)
    {
        RoleInfo before = roles.Peek(targetSession);
        if (before.Hp <= 0)
            return (0, false);
        RoleInfo? actualSource = context.SourceHandle == EntityHandle(context.Source)
            ? roles.Find(context.Source.ActorId) : null;
        StrongerHit hit = new();
        // 只允许准确玩家实体发动成长特技，怪物反击的克隆快照和宝宝不借用主人养成。
        if (!reflected && actualSource is not null && actualSource.AccountId == owner.AccountId && depth < 8)
        {
            hit = await PrepareStrongerHitAsync(owner, before, context.Now);
            actualSource = roles.Peek(owner);
        }
        // 校对真实句柄后从角色缓存取衣柜；怪物和离线毒替代快照不可借用受害角色衣柜。
        var appearance = AppearanceCombatHelper.Multipliers(
            context.SourceHandle == EntityHandle(context.Source) ? roles.Find(context.Source.ActorId) : null,
            before, config);
        decimal heavenTrueDamage = actualSource is not null
            ? 1 + StrongerPkMechanicsHelper.HeavenTrueDamageBonus(actualSource, before) / 10000m : 1;
        // 四组星盘套装特技使用当前玩家状态，怪物和召唤来源不借用其主人套装。
        decimal astrolabeMultiplier = AstrolabeHelper.DamageMultiplier(actualSource, before, config,
            before.Hp, before.HpMax, !CombatEffectHelper.CanMove(before, config));
        // 真实命中即使普伤被减到零仍可带真伤；反伤值不再次进入常驻放大。
        damage = PermanentCombatHelper.Apply(damage, 0, context.Source.Game.Attributes,
            before.Game.Attributes, reflected, appearance.TrueDamage * heavenTrueDamage,
            appearance.Damage * astrolabeMultiplier *
                FlyingSwordCombatHelper.DamageMultiplier(actualSource, before, false)).Damage;
        (decimal Create, decimal Destroy) creation = (0, 0);
        if (!reflected && actualSource is not null)
        {
            damage = decimal.Floor(damage * DragonGrowthHelper.Suppression(actualSource, before, config));
            damage = StrongerCombatHelper.PlayerDamage(actualSource, before, config, damage);
            creation = CreationCombatHelper.Damage(actualSource, before.Game.Attributes);
            if (before.Combat.Stronger.Marks.GetValueOrDefault("brand:" + actualSource.ActorId) > context.Now || hit.Brand)
                damage = decimal.Floor(damage * 1.20m);
            if (before.Combat.Stronger.Marks.GetValueOrDefault("break:" + actualSource.ActorId) > context.Now || hit.BreakShield)
                creation.Destroy = decimal.Floor(creation.Destroy * 1.20m);
            if (StrongerCombatHelper.Active(actualSource, "destruction:power"))
                damage += decimal.Floor((decimal)before.Game.Attributes.GetValueOrDefault(2) * .002m);
        }
        if (damage + creation.Create + creation.Destroy <= 0)
            return (0, false);
        decimal reflection = reflected ? 0 : CombatEffectHelper.ReflectionRate(before.Combat);
        CreationCombatHelper.CreationDefenseRolls defenseRolls = CreationCombatHelper.RollDefense();

        /// <summary>完成缴械、护盾和创灭承伤；可能致死时克隆预判，确定非致死时原地修改权威角色。</summary>
        /// <param name="original">当前最新权威角色；调用方已持账号门及场景门。</param>
        /// <param name="clone">需要保留未修改基线时为真，否则直接原地修改。</param>
        /// <returns>已消费防御的候选、实际资源损失和本击护盾吸收量。</returns>
        (RoleInfo Role, CreationCombatHelper.CreationDamageResult Result, decimal Absorbed)
            PrepareDamage(RoleInfo original, bool clone = true)
        {
            // 预判可能被丢弃时必须隔离；确定非致死时直接修改权威缓存。
            RoleInfo candidate = clone ? original.Clone() : original;
            (decimal Create, decimal Destroy) currentCreation = creation;
            if (actualSource is not null && !reflected)
                ApplyStrongerHit(candidate, actualSource, hit, context.Now);
            PrepareStrongerDefense(candidate, context.Now);
            decimal shieldBefore = candidate.Combat.Effects.Values.Sum(value => value.Shield);
            int fiveElementSuitLevel = EquipSuitHelper.Level(candidate, config, 69, 5);
            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long rotationReadyAt = candidate.Game.Counters.GetValueOrDefault(
                FiveElementRotationCooldownCounter);
            bool rotationTriggered = !reflected && damage + creation.Create + creation.Destroy > 0 &&
                fiveElementSuitLevel > 0 && candidate.HpMax > 0 &&
                // UI仅写“受到攻击”，没有PVP限定；因此不以actualSource是否为玩家作为触发门槛。
                (decimal)candidate.Hp * 2 < candidate.HpMax && rotationReadyAt <= nowUnix;
            bool rotationProtectionActive =
                candidate.Combat.UiProtections.TryGetValue(FiveElementRotationCooldownKey,
                    out SkillUiProtectionState rotationProtection) &&
                rotationProtection.End > context.Now;
            decimal defended;
            if (rotationTriggered)
            {
                // 五行轮转直接恢复至半血并取消触发本次攻击；二阶的1秒无敌保护后续伤害。
                candidate.Hp = Math.Max(candidate.Hp, checked((long)decimal.Ceiling(candidate.HpMax / 2m)));
                candidate.Game.Counters[FiveElementRotationCooldownCounter] =
                    checked((int)(nowUnix + 130));
                if (fiveElementSuitLevel >= 2)
                    candidate.Combat.UiProtections[FiveElementRotationCooldownKey] =
                        new SkillUiProtectionState(checked(context.Now + 1_000), 1, false);
                defended = 0;
                currentCreation = (0, 0);
            }
            else if (rotationProtectionActive)
            {
                // 二阶无敌覆盖创灭附加伤害，不能只在普通生命减伤支路生效。
                defended = 0;
                currentCreation = (0, 0);
            }
            else
            {
                // 仅真实玩家间的阴阳印记压制普通伤害，按最终候选重新读取双方套装等级。
                decimal incoming = damage;
                if (!reflected && actualSource is not null)
                {
                    int sourceSuitLevel = EquipSuitHelper.Level(actualSource, config, 70, 2);
                    int targetSuitLevel = EquipSuitHelper.Level(candidate, config, 70, 2);
                    if (sourceSuitLevel > targetSuitLevel)
                        incoming = decimal.Floor(incoming * 1.15m);
                }
                defended = ApplyRoleCombatDefense(candidate, incoming);
            }
            CreationCombatHelper.CreationDamageResult result =
                CreationCombatHelper.Defend(candidate, defended, currentCreation.Create,
                    currentCreation.Destroy, defenseRolls);
            return (candidate, result, Math.Max(0,
                shieldBefore - candidate.Combat.Effects.Values.Sum(value => value.Shield)));
        }

        // 只有伤害总量低于当前生命且无回溯/护盾减速能力时才可直接原地结算，避免预判候选污染权威。
        bool inPlace = damage + creation.Create + creation.Destroy < before.Hp &&
            ThanosSkillHelper.Level(before, 6) <= 0 &&
            !SkillUiRuleHelper.Has(before, config, 10, 2, 3, true) &&
            !before.Combat.Effects.Values.Any(effect => effect.Shield > 0);
        // 原地路径记录旧效果编号和创灭形态，用于后续精确补发移除和状态同步。
        int[] oldEffectIds = inPlace ? before.Combat.Effects.Keys.ToArray() : [];
        var oldCreationForm = before.Combat.Stronger.CreationForm;
        var prepared = inPlace ? default : PrepareDamage(before);
        // 缴械可夹紧生命上限；融合神命未耗尽不算死亡，已融合或本击融合耗尽则同样尝试濒死。
        if (!inPlace && prepared.Result.HealthDamage >= prepared.Role.Hp &&
            !hit.BanAll && !StrongerCombatHelper.Active(prepared.Role, "revive:ban"))
        {
            if (await TryPreventSkillDeathAsync(targetSession, context.SourceHandle, skill, peers, depth + 1))
                return (0, false);
            // 濒死脚本失败后权威可能已更新，取最新只读引用作为后续差分基线。
            before = roles.Peek(targetSession);
            if (before.Hp <= 0)
                return (0, false);
        }
        long actual = 0;
        decimal soulDamage = 0;
        decimal absorbed = 0;
        bool rewound = false;
        bool autoRevived = false;
        // 伤害不足以击倒时只推进内存战斗状态；可能致死才需要完整提交处理死亡、回溯和复活。
        bool lethalForecast = inPlace ? false : prepared.Result.HealthDamage >= prepared.Role.Hp;
        void ApplyDamage(RoleInfo candidate, bool reusePrepared)
        {
            // 非致死路径的候选与预判来源一致，直接复用已准备的防御结果，避免重复克隆与重复全量重算。
            if (!reusePrepared)
                prepared = PrepareDamage(candidate, clone: false);
            // 预判候选为本次独立克隆，可直接移交字段，无需再复制三份容器。
            candidate.Game = prepared.Role.Game;
            candidate.Game.ExperienceGain = 0;
            candidate.Combat = prepared.Role.Combat;
            candidate.AttributeLayers = prepared.Role.AttributeLayers;
            candidate.HpMax = prepared.Role.HpMax;
            candidate.MpMax = prepared.Role.MpMax;
            candidate.Hp = prepared.Role.Hp;
            candidate.Mp = prepared.Role.Mp;
            actual = (long)Math.Min(candidate.Hp, prepared.Result.HealthDamage);
            soulDamage = prepared.Result.SoulDamage;
            absorbed = prepared.Absorbed;
            candidate.Hp -= actual;
            // 候选先回溯再判断死亡；保存失败时不发布任何回溯事件或冷却。
            if (!reflected && !MainlandTrialIsActive(targetSession))
                rewound = TryThanosRewind(targetSession, candidate, context.Now);
            if (candidate.Hp <= 0 && !MainlandTrialIsActive(targetSession))
                autoRevived = TryStrongerAutoRevive(candidate);
            if (candidate.Hp <= 0)
            {
                // 自动复活及回溯均失败后才登记一次真实死亡，旧单目标PK也复用此入口。
                GameplayEventHelper.OnEvent(candidate, config,
                    new GameplayEvent("role-death", 0, 1, candidate.MapId));
                candidate.Combat.Effects.Clear();
                candidate.Combat.UiProtections.Clear();
                candidate.Combat.ShieldSlows.Clear();
                // 禁全部复活在死亡窗口中仍有效；其他战斗状态随本次死亡结束。
                long reviveBan = candidate.Combat.Stronger.Ends.GetValueOrDefault("revive:ban");
                candidate.Combat.Stronger = new();
                if (reviveBan > context.Now) candidate.Combat.Stronger.Ends["revive:ban"] = reviveBan;
                candidate.Combat.Resources.Remove(866);
                RoleAttrHelper.Recalculate(candidate, config);
            }
            else if (autoRevived || rewound)
            {
                // 回溯或自动复活可能改动战斗状态来源，保守重建一次完整面板。
                RoleAttrHelper.Recalculate(candidate, config);
            }
            else
            {
                // 纯扣血不改变属性来源，只同步血蓝面板，避免每次受击全量重建属性。
                candidate.Game.Attributes[0] = candidate.Hp;
                candidate.Game.Attributes[1] = candidate.Mp;
            }
        }
        RoleInfo after;
        int[] removedEffects = [];
        if (inPlace)
        {
            // 非致死受击直接原地推进权威缓存，只递增版本并记录被移除效果。
            after = roles.MutateRuntime(targetSession, role =>
            {
                prepared = PrepareDamage(role, clone: false);
                lethalForecast = prepared.Result.HealthDamage >= prepared.Role.Hp;
                ApplyDamage(role, reusePrepared: true);
            });
            removedEffects = oldEffectIds.Where(id => !after.Combat.Effects.ContainsKey(id)).ToArray();
        }
        else if (lethalForecast)
        {
            // 致死需要完整差分基线，取当前只读引用再提交独立候选。
            before = roles.Peek(targetSession);
            after = await CommitGameplayAsync(targetSession,
                candidate => ApplyDamage(candidate, reusePrepared: false), notify: false);
        }
        else
        {
            // 非致死直接使用预判独立候选发布，避免再次克隆整份角色。
            ApplyDamage(prepared.Role, reusePrepared: true);
            after = PublishPreparedMemoryProgress(targetSession, prepared.Role);
        }
        // 只在角色候选保存成功且真实承伤后登记，盾的后续存活由原盾身份复验。
        decimal received = actual + soulDamage;
        if (!reflected && received + absorbed > 0)
            await RegisterMagicShieldSlowAsync(before,
                FindSkillTarget(before, context.SourceHandle, peers), peers, context.Now);
        await BroadcastCombatAsync(before, 0, 32, BloodResult(EntityHandle(before),
            context.SourceHandle, received, skill, critical ? 2 : 1));
        // 普通非致死受击只同步血蓝和移除效果，死亡/回溯/复活仍走完整差分。
        if (lethalForecast || rewound || autoRevived)
            await NotifyGameplayAsync(targetSession, before, after);
        else
            await NotifyCombatVitalAsync(targetSession, before, after, removedEffects);
        if (hit.Peace) await SendPkModeAsync(targetSession, after);
        if (oldCreationForm != after.Combat.Stronger.CreationForm)
            await SendStrongerCombatStateAsync(targetSession);
        if (autoRevived)
        {
            deadTimes.TryRemove(after.ActorId, out _);
            // 自动复活来源在同一候选内扣冷却；提交后才同步客户端倒计时。
            await SendReviveRingCooldownAsync(targetSession);
            // 复活后减伤只在真实复活提交成功后触发，不能在濒死预判阶段消费。
            await TriggerRoleRevivedPassivesAsync(targetSession, context.Now);
        }
        if (rewound)
            await CompleteThanosRewindAsync(targetSession, peers, context.Now, depth);
        if (!reflected && received + absorbed > 0 && after.Hp > 0)
            await TryTriggerDragonDharmicAsync(targetSession, runtime);
        if (after.Hp <= 0)
        {
            targetSession.Movement = null;
            targetSession.ContinuousMoveStartedAt = 0;
            targetSession.ContinuousMoveEndsAt = 0;
            deadTimes[after.ActorId] = context.Now;
            // 主人死亡停止施法，但道士仍存活的宝宝保留，等待主人复活后继续跟随。
            await StopRoleSkillExecutionsAsync(targetSession, sceneOwned: true, preserveFollowers: true);
            await SendAsync(targetSession, 1, 44, DeathWindow(context.Source.Name,
                StrongerCombatHelper.InPlaceRemaining(after, config)));
        }
        else if (!reflected && received > 0)
        {
            SkillContext victimContext = MakeSkillContext(after, skill, EntityHandle(after),
                context.SourceHandle, context.Source.X, context.Source.Y, context.Now,
                FindSkillTarget(after, context.SourceHandle, peers));
            SkillCastRuntime victimRuntime = new()
            { Context = victimContext, Chain = new SkillExecution(skill), RetainUntil = context.Now };
            await TriggerSkillPassivesAsync(targetSession, victimRuntime, victimContext,
                new SkillEvent(SkillEventKind.Damaged, skill, context.SourceHandle), peers, depth + 1);
            if (victimRuntime.Scripts.Any(value => !value.Script.IsFinished))
                targetSession.SkillExecutions.Add(victimRuntime);
        }
        if (reflection > 0 && received + absorbed > 0 && depth < 7)
        {
            decimal amount = decimal.Floor((received + absorbed) * reflection);
            SkillTarget? attacker = FindSkillTarget(before, context.SourceHandle, peers);
            if (attacker?.Session is ClientSession sourceSession)
            {
                SkillContext reverse = context with { Source = after, SourceHandle = EntityHandle(after) };
                await SettleRoleSkillDamageAsync(targetSession, sourceSession, runtime, reverse, skill,
                    amount, false, peers, depth + 1, true);
            }
            else if (attacker?.Summon is SkillSummonInfo summon)
                await ApplySkillSummonDamageAsync(targetSession, after, summon, skill, amount,
                    false, context.Now, EntityHandle(after), peers, depth + 1, reflected: true);
            else if (attacker?.Monster is MonsterInfo monster)
                await SettleMonsterDamageAsync(targetSession, after, monster, amount, 0,
                    false, skill, context.Now, false, EntityHandle(after), peers, depth + 1, true);
        }
        // 先完成目标死亡及反伤生命周期，再保存来源参与事实，避免后者失败遗留零血活实体。
        if (received > 0 && owner.ActorId != targetSession.ActorId &&
            CountryWarHelper.Cities(config, CountryWarHelper.Current(before, config).Story)
                .Contains(before.InstanceId))
            await RecordCountryWarPlayerDamageAsync(owner, before, after.Hp <= 0);
        return (received, before.Hp > 0 && after.Hp <= 0);
    }

    /// <summary>为已确认的国战敌对伤害记录当日资格，真实击杀另推进专属战令任务。</summary>
    /// <param name="owner">调用方已持账号门的真实来源主人，宝宝伤害同样归主人。</param>
    /// <param name="victim">受击前的准确敌对角色快照。</param><param name="killed">本次保存是否真实致死。</param>
    /// <returns>必要的参与及任务事实保存完成。</returns>
    private async Task RecordCountryWarPlayerDamageAsync(ClientSession owner, RoleInfo victim, bool killed)
    {
        RoleInfo source = roles.Peek(owner);
        CountryWarStateInfo left = CountryWarHelper.Current(source, config);
        CountryWarStateInfo right = CountryWarHelper.Current(victim, config);
        if (source.AccountId == victim.AccountId || source.InstanceId != victim.InstanceId ||
            source.MapId != victim.MapId || left.Season != right.Season || left.Story <= 0 ||
            left.Story != right.Story || left.Camp <= 0 || right.Camp <= 0 || left.Camp == right.Camp ||
            CountryWarHelper.Phase(source, config).Phase != 3 || !CountryWarHelper.CaptureTime(config))
            return;
        long dayStart = new DateTimeOffset(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).Date,
            TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
        if (!killed && left.Events.Any(value => value.Season == left.Season && value.At >= dayStart &&
                value.Kind is "participate" or "capture"))
            return;
        await CommitGameplayAsync(owner, candidate =>
        {
            CountryWarRecordParticipation(candidate);
            if (killed)
                GameplayEventHelper.OnEvent(candidate, config,
                    new GameplayEvent("country-war-player-kill", checked((int)victim.ActorId), 1, victim.MapId));
        });
    }

    /// <summary>致死扣血前尝试本角色明确的濒死被动，成功保存保命动作后才豁免本次伤害。</summary>
    /// <param name="victim">濒死准确会话。</param><param name="attacker">来源实体。</param>
    /// <param name="skill">致死技能。</param><param name="peers">已锁参与者。</param>
    /// <param name="depth">当前连锁深度。</param><returns>确实执行保命动作时为真。</returns>
    private async Task<bool> TryPreventSkillDeathAsync(ClientSession victim, long attacker, int skill,
        ClientSession[] peers, int depth)
    {
        RoleInfo role = roles.Peek(victim);
        SkillContext context = MakeSkillContext(role, skill, EntityHandle(role), attacker,
            role.X, role.Y, Environment.TickCount64, FindSkillTarget(role, attacker, peers)) with
        { OwnedSummonCount = CountOwnedSkillSummons(victim) };
        SkillCastRuntime runtime = new() { Context = context, Chain = new SkillExecution(skill) };
        await TriggerSkillPassivesAsync(victim, runtime, context,
            new SkillEvent(SkillEventKind.BeforeDeath, skill, attacker), peers, depth);
        if (runtime.Scripts.Any(value => !value.Script.IsFinished))
            victim.SkillExecutions.Add(runtime);
        return runtime.PreventedDeath;
    }

    /// <summary>在角色生命已保存为存活后触发复活类装备被动。</summary>
    /// <param name="session">已完成复活提交的角色会话。</param><param name="now">本次复活的单调毫秒。</param>
    /// <returns>被动效果执行和必要同步完成的任务。</returns>
    private async Task TriggerRoleRevivedPassivesAsync(ClientSession session, long now)
    {
        RoleInfo role = roles.Peek(session);
        if (role.Hp <= 0)
            return;
        ClientSession[] peers = [session];
        SkillContext context = MakeSkillContext(role, 0, EntityHandle(role), EntityHandle(role),
            role.X, role.Y, now, new SkillTarget(EntityHandle(role), role.X, role.Y, Session: session));
        SkillCastRuntime runtime = new() { Context = context, Chain = new SkillExecution(0) };
        await TriggerSkillPassivesAsync(session, runtime, context,
            new SkillEvent(SkillEventKind.Revived, 0, EntityHandle(role)), peers, 0);
    }

    /// <summary>把一次结算事件送给根脚本及已学被动，同根事件只处理一次。</summary>
    /// <param name="owner">来源准确会话。</param><param name="runtime">根实例。</param>
    /// <param name="context">数值快照。</param><param name="skillEvent">权威结算事件。</param>
    /// <param name="peers">已锁参与者。</param><param name="depth">连锁深度。</param>
    /// <returns>事件动作执行完成。</returns>
    private async Task DispatchSkillEventAsync(ClientSession owner, SkillCastRuntime runtime,
        SkillContext context, SkillEvent skillEvent, ClientSession[] peers, int depth)
    {
        // 反伤等递归结算可能先停止施法者；死亡后的迟到事件不能再消费被动冷却。
        if (depth >= 8 || runtime.Stopped || roles.Peek(owner).Hp <= 0 ||
            !runtime.Chain.TryAccept(skillEvent))
            return;
        if (skillEvent.Kind == SkillEventKind.Kill)
            await TryResetSkillUiKillCooldownsAsync(owner, context, skillEvent);
        if (skillEvent.Kind is SkillEventKind.Hit or SkillEventKind.Kill &&
            context.SourceHandle == EntityHandle(context.Source))
            await TryTriggerDragonDharmicAsync(owner, runtime);
        foreach ((ISkillScript script, SkillContext original) in runtime.Scripts.ToArray())
        {
            SkillContext current = RefreshSkillContext(original, roles.Peek(owner), peers, context.Now);
            await ExecuteSkillActionsAsync(owner, runtime, current, script.OnEvent(current, skillEvent), peers, depth + 1);
        }
        await TriggerAttachedSkillPassivesAsync(owner, runtime, context, skillEvent, peers, depth + 1);
        await TriggerSkillPassivesAsync(owner, runtime, context, skillEvent, peers, depth + 1);
    }

    /// <summary>定向附加被动同样消费真实事件条件、一次概率和自身冷却，不无条件执行子技能。</summary>
    /// <param name="owner">已持账号门的准确主人。</param><param name="runtime">本次根去重边界。</param>
    /// <param name="context">伤害来源快照。</param><param name="skillEvent">刚结算的目标事件。</param>
    /// <param name="peers">已锁场景参与者。</param><param name="depth">当前连锁深度。</param>
    /// <returns>满足条件的定向脚本动作完成的任务。</returns>
    private async Task TriggerAttachedSkillPassivesAsync(ClientSession owner, SkillCastRuntime runtime,
        SkillContext context, SkillEvent skillEvent, ClientSession[] peers, int depth)
    {
        if (depth >= 8 || !config.TryEntry("SkillsConfig", skillEvent.SkillId, out JsonElement entry) ||
            !entry.TryGetProperty("passsiveSkills", out JsonElement attached))
            return;
        SkillContext current = RefreshSkillContext(context with { TargetHandle = skillEvent.TargetHandle },
            roles.Peek(owner), peers, context.Now);
        foreach (JsonElement child in attached.EnumerateArray())
        {
            int id = child.GetInt32();
            if (AscensionRoadHelper.IsMap(config, current.Source.InstanceId, current.Source.MapId) &&
                !AscensionRoadHelper.SkillIds(roles.Peek(owner), config).Contains(id))
                continue;
            if (!PassiveSkillHelper.TryCandidate(current, id, skillEvent, out PassiveSkillTrigger? trigger) ||
                !CanExecuteSkillClosure(id, []) ||
                !runtime.Chain.TryAttemptPassive(current.SourceHandle, id) || !RollCritical(trigger!.Probability))
                continue;
            ISkillScript? script = SkillRegistry.Create(id, config);
            if (script is null)
                continue;
            JsonElement definition = config.Entry("SkillsConfig", id);
            long targetHandle = StrongerPkMechanicsHelper.TargetsSelf(definition, trigger.Condition)
                ? current.SourceHandle : trigger.TargetHandle;
            if (CombatEffectHelper.Number(definition, "castType", 2) == 4)
                targetHandle = SelectSkillFriendlyTarget(current.Source, definition, peers);
            if ((FindSkillTarget(current.Source, targetHandle, peers) is null &&
                skillEvent.Kind != SkillEventKind.Kill) || !runtime.Chain.TryEnter(id, depth))
                continue;
            // 附属实体拥有独立冷却；同一根再次命中不会重新消耗概率并执行同一脚本。
            long endsAt = checked(current.Now + trigger.CooldownMilliseconds);
            if (TryGetSkillSummon(current.SourceHandle, out SkillSummonInfo? summon) && summon is not null)
                summon.Combat.PassiveEnds[id] = endsAt;
            else
                roles.Update(owner, candidate => candidate.Combat.PassiveEnds[id] = endsAt);
            SkillContext passive = current with { SkillId = id, TargetHandle = targetHandle };
            runtime.Scripts.Add((script, passive));
            await ExecuteSkillActionsAsync(owner, runtime, passive, script.Start(passive), peers, depth);
        }
    }

    /// <summary>被动先做一次概率和冷却判定，再创建真实脚本，不重复触发自身额外攻击。</summary>
    /// <param name="owner">被动所属会话。</param><param name="runtime">根实例。</param>
    /// <param name="context">事件快照。</param><param name="skillEvent">实际事件。</param>
    /// <param name="peers">已锁参与者。</param><param name="depth">连锁深度。</param>
    /// <returns>被动动作完成。</returns>
    private async Task TriggerSkillPassivesAsync(ClientSession owner, SkillCastRuntime runtime,
        SkillContext context, SkillEvent skillEvent, ClientSession[] peers, int depth)
    {
        if (depth >= 8)
            return;
        if (context.SourceHandle != EntityHandle(context.Source))
        {
            await TriggerSummonSkillPassivesAsync(owner, runtime, context, skillEvent, peers, depth);
            return;
        }
        // 被动判定只读当前角色，循环内不再逐候选克隆整角色。
        RoleInfo passivesRole = roles.Peek(owner);
        SkillContext current = MakeSkillContext(passivesRole, context.SkillId, context.SourceHandle,
            skillEvent.TargetHandle, context.TargetX, context.TargetY, context.Now,
            FindSkillTarget(context.Source, skillEvent.TargetHandle, peers)) with
        { OwnedSummonCount = CountOwnedSkillSummons(owner) };
        if (AscensionRoadHelper.IsMap(config, current.Source.InstanceId, current.Source.MapId))
            current = current with
            {
                LearnedSkillIds = AscensionRoadHelper.SkillIds(passivesRole, config).ToHashSet()
            };
        foreach (PassiveSkillTrigger trigger in PassiveSkillHelper.Candidates(current, skillEvent))
        {
            // 横扫已经在主动命中钩子独立判定，不能在普通被动扫描中额外掷点。
            if (SweepSkillHelper.IsSkill(trigger.SkillId) || !CanExecuteSkillClosure(trigger.SkillId, []) ||
                passivesRole.Combat.PassiveEnds.GetValueOrDefault(trigger.SkillId) > context.Now ||
                !runtime.Chain.TryAttemptPassive(current.SourceHandle, trigger.SkillId) ||
                !RollCritical(trigger.Probability))
                continue;
            if (!runtime.Chain.TryEnter(trigger.SkillId, depth))
                continue;
            JsonElement entry = config.Entry("SkillsConfig", trigger.SkillId);
            int cast = CombatEffectHelper.Number(entry, "castType", 2);
            long targetHandle = StrongerPkMechanicsHelper.TargetsSelf(entry, trigger.Condition)
                ? current.SourceHandle : trigger.TargetHandle;
            if (cast == 4)
                targetHandle = SelectSkillFriendlyTarget(current.Source, entry, peers);
            SkillTarget? target = FindSkillTarget(current.Source, targetHandle, peers);
            if (target is null && skillEvent.Kind == SkillEventKind.Kill &&
                IsMonsterPassiveTrigger(trigger.SkillId))
            {
                // 目标已在死亡结算中移除时，为范围型八奇技选择仍存活的近邻怪物。
                target = FindPassiveMonsterTarget(current.Source, trigger.SkillId);
                targetHandle = target?.Handle ?? targetHandle;
            }
            if (target is null && (skillEvent.Kind is not SkillEventKind.Kill ||
                IsMonsterPassiveTrigger(trigger.SkillId)))
                continue;
            roles.Update(owner, candidate => candidate.Combat.PassiveEnds[trigger.SkillId] =
                checked(context.Now + trigger.CooldownMilliseconds));
            // 发布后刷新只读引用，下一次候选判定能看到刚写入的被动冷却。
            passivesRole = roles.Peek(owner);
            ISkillScript? script = SkillRegistry.Create(trigger.SkillId, config);
            if (script is null)
                continue;
            SkillContext passive = current with { SkillId = trigger.SkillId, TargetHandle = targetHandle };
            runtime.Scripts.Add((script, passive));
            await ExecuteSkillActionsAsync(owner, runtime, passive, script.Start(passive), peers, depth);
        }
    }

    /// <summary>判断需要在击杀后从近邻怪物重新选择主目标的八奇技被动。</summary>
    /// <param name="skill">待执行的被动技能编号。</param><returns>属于前四件怪物型八奇技时为真。</returns>
    private static bool IsMonsterPassiveTrigger(int skill) =>
        skill is 16910001 or 16920001 or 16930001 or 16940001;

    /// <summary>为已死亡主目标的范围型被动选取同场仍存活的怪物。</summary>
    /// <param name="source">当前攻击角色。</param><param name="skill">被动技能编号。</param>
    /// <returns>合法近邻目标；没有可用目标时为空。</returns>
    private SkillTarget? FindPassiveMonsterTarget(RoleInfo source, int skill)
    {
        if (!monsters.TryGetValue((source.InstanceId, source.MapId, SceneOwnerActorId(source)),
                out List<MonsterInfo>? list))
            return null;
        JsonElement entry = config.Entry("SkillsConfig", skill);
        int range = CombatEffectHelper.Number(SkillDescription(entry), "castRange", 5);
        MonsterInfo? target = list.Where(value => value.Hp > 0 && !value.Reserved &&
                Distance(source.X, source.Y, value.Spawn.X, value.Spawn.Y) <= range)
            .OrderBy(value => Distance(source.X, source.Y, value.Spawn.X, value.Spawn.Y))
            .ThenBy(value => value.Handle).FirstOrDefault();
        return target is null ? null :
            new SkillTarget(target.Handle, target.Spawn.X, target.Spawn.Y, Monster: target);
    }

    /// <summary>从明确BOSS配置标记识别击杀类别，缺少标记时不凭血量猜测。</summary>
    /// <param name="monster">真实怪物。</param><returns>配置显式为BOSS时为真。</returns>
    private bool IsBossMonster(MonsterInfo monster)
    {
        return IsBossMonster(monster.Spawn.MonsterId);
    }

    /// <summary>从怪物模板的明确类型标记识别BOSS，不按名称或血量推断。</summary>
    /// <param name="monsterId">真实怪物模板编号。</param>
    /// <returns>配置类型属于客户端BOSS分类时为真。</returns>
    private bool IsBossMonster(int monsterId)
    {
        JsonElement entry = config.Entry("MonstersConfig", monsterId);
        // 固定客户端怪物类型判断：Boss、统领、神兽、仙兽、精灵首领。
        return CombatEffectHelper.Number(entry, "type") is 1 or 10 or 16 or 22 or 24;
    }
}
