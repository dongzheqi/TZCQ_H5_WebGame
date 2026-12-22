using System.Runtime.CompilerServices;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>六颗原石的独立权威动作；复用已持有的账号门、场景门、伤害与通知入口。</summary>
public sealed partial class NetworkEngine
{
    private readonly ConditionalWeakTable<ClientSession, ThanosSessionState> thanosSessions = new();
    private readonly ConditionalWeakTable<SkillCastRuntime, ThanosRootState> thanosRoots = new();

    /// <summary>记录准确在线会话五秒生命历史；不跨重复登录继承，不创建Timer。</summary>
    private sealed class ThanosSessionState
    {
        internal readonly Queue<(long At, long Hp)> History = new();
        internal long LastSample;
    }

    /// <summary>根施法内的力量与心灵尝试只消费一次，群攻和连击不能递归重抽。</summary>
    private sealed class ThanosRootState
    {
        internal bool PowerAttempted;
        internal bool PowerTriggered;
        internal bool MindConsumed;
        internal bool MindMissed;
    }

    /// <summary>由角色原100ms时钟持账号门采样；死亡清空历史，切图保留同一会话历史。</summary>
    /// <param name="session">准确在线会话。</param><param name="role">当前权威角色。</param>
    /// <param name="now">单调毫秒。</param>
    private void SampleThanosHealth(ClientSession session, RoleInfo role, long now)
    {
        ThanosSessionState state = thanosSessions.GetValue(session, static _ => new());
        if (role.Hp <= 0 || ThanosSkillHelper.Level(role, 6) <= 0)
        {
            state.History.Clear();
            state.LastSample = 0;
            return;
        }
        if (now - state.LastSample < 100)
            return;
        state.LastSample = now;
        state.History.Enqueue((now, role.Hp));
        // 保留五秒边界之前的最后一个样本，延迟回调也可找到真实边界值。
        while (state.History.Count > 1 && state.History.ElementAt(1).At <= now - 5000)
            state.History.Dequeue();
    }

    /// <summary>生命扣减后的死亡确认前执行回溯；无足五秒历史不伪造登录前满血。</summary>
    /// <param name="session">准确受击会话。</param><param name="candidate">尚未发布的受击候选。</param>
    /// <param name="now">单调毫秒。</param>
    /// <returns>实际回溯成功时为真，调用方据此阻止死亡并在候选发布后分发事件。</returns>
    private bool TryThanosRewind(ClientSession session, RoleInfo candidate, long now)
    {
        if (ThanosSkillHelper.Level(candidate, 6) <= 0 || candidate.HpMax <= 0 ||
            candidate.Combat.PassiveEnds.GetValueOrDefault(-230) > now)
            return false;
        double threshold = candidate.Game.Attributes.GetValueOrDefault(230);
        if (threshold <= 0 || (decimal)candidate.Hp * 10000 >= (decimal)candidate.HpMax * (decimal)threshold)
            return false;
        ThanosSessionState state = thanosSessions.GetValue(session, static _ => new());
        if (state.History.Count == 0 || state.History.Peek().At > now - 5000)
            return false;
        long hp = Math.Min(candidate.HpMax, state.History.Peek().Hp);
        if (hp <= candidate.Hp)
            return false;
        candidate.Hp = hp;
        candidate.Combat.PassiveEnds[-230] = checked(now +
            Math.Max(0L, (long)candidate.Game.Attributes.GetValueOrDefault(231)));
        return true;
    }

    /// <summary>回溯候选发布后分发真实cond46事件，不能在普通状态锁中等待脚本。</summary>
    /// <param name="session">准确受击者。</param><param name="peers">已锁场景参与者。</param>
    /// <param name="now">单调毫秒。</param><param name="depth">连锁深度。</param>
    /// <returns>高阶减伤及生命同步完成。</returns>
    private async Task CompleteThanosRewindAsync(ClientSession session, ClientSession[] peers, long now, int depth)
    {
        // 被动触发上下文直接引用权威缓存，避免触发回溯时深拷贝整角色。
        RoleInfo role = roles.Peek(session);
        SkillContext context = MakeSkillContext(role, 0, EntityHandle(role), EntityHandle(role),
            role.X, role.Y, now, FindSkillTarget(role, EntityHandle(role), peers));
        SkillCastRuntime runtime = new() { Context = context, Chain = new SkillExecution(0) };
        await TriggerSkillPassivesAsync(session, runtime, context,
            new SkillEvent(SkillEventKind.TimeRewind, 0, EntityHandle(role)), peers, depth + 1);
        RoleInfo current = roles.Peek(session);
        await SendAsync(session, 0, 8, AttributeState(current));
        await BroadcastCombatAsync(current, 0, 24, EntityAttributeState(current));
    }

    /// <summary>一级现实原石直接阻挡一次负面状态；高阶改由cond1免控脚本替换，不叠用旧一级属性。</summary>
    /// <param name="session">持账号门的目标。</param><param name="incoming">配置明确负面效果。</param>
    /// <param name="now">单调毫秒。</param><returns>本次负面被免疫时为真。</returns>
    private bool TryThanosDebuffImmunity(ClientSession session, JsonElement incoming, long now)
    {
        RoleInfo role = roles.Peek(session);
        if (CombatEffectHelper.Number(incoming, "isBuff", -1) != 0 ||
            role.Combat.PassiveEnds.GetValueOrDefault(-226) > now ||
            !RollCritical(role.Game.Attributes.GetValueOrDefault(226)))
            return false;
        // 被动冷却只是可覆盖的运行时字段，原地更新避免两次深拷贝。
        roles.MutateRuntime(session, candidate => candidate.Combat.PassiveEnds[-226] = checked(now +
            Math.Max(0L, (long)candidate.Game.Attributes.GetValueOrDefault(227))));
        return true;
    }

    /// <summary>原始角色攻击概率触发双倍暴击及cond44；同根只尝试一次，分身不借主人来源。</summary>
    /// <param name="owner">准确施法者。</param><param name="runtime">根施法。</param>
    /// <param name="context">施法快照。</param><param name="damage">已完成普通暴击的伤害。</param>
    /// <param name="critical">当前是否普通暴击。</param><param name="peers">已锁参与者。</param>
    /// <param name="depth">连锁深度。</param>
    /// <returns>增加双倍暴击后的本击伤害及暴击标记。</returns>
    private async Task<(decimal Damage, bool Critical)> ApplyThanosDoubleCriticalAsync(ClientSession owner,
        SkillCastRuntime runtime, SkillContext context, decimal damage, bool critical,
        ClientSession[] peers, int depth)
    {
        ThanosRootState state = thanosRoots.GetValue(runtime, static _ => new());
        if (context.SourceHandle != EntityHandle(context.Source) || damage <= 0)
            return (damage, critical);
        RoleInfo role = roles.Peek(owner);
        if (!state.PowerAttempted)
        {
            state.PowerAttempted = true;
            state.PowerTriggered = role.Combat.PassiveEnds.GetValueOrDefault(-228) <= context.Now &&
                RollCritical(role.Game.Attributes.GetValueOrDefault(228));
            if (state.PowerTriggered)
            {
                roles.Update(owner, candidate => candidate.Combat.PassiveEnds[-228] = checked(context.Now +
                    Math.Max(0L, (long)candidate.Game.Attributes.GetValueOrDefault(229))));
                // 群攻只产生一次成功事实和增伤Buff；本根各目标共享同一次双倍暴击。
                await TriggerSkillPassivesAsync(owner, runtime, context,
                    new SkillEvent(SkillEventKind.DoubleCritical, context.SkillId, context.TargetHandle),
                    peers, depth + 1);
            }
        }
        if (!state.PowerTriggered)
            return (damage, critical);
        if (!critical)
        {
            SkillTarget? target = FindSkillTarget(role, context.TargetHandle, peers);
            IReadOnlyDictionary<int, double> defense = target?.Session is ClientSession victim
                ? roles.Get(victim).Game.Attributes : target?.Summon is SkillSummonInfo summon
                    ? summon.Snapshot.Game.Attributes : target?.Monster is MonsterInfo monster
                        ? MonsterEffectAttributes(monster) : new Dictionary<int, double>();
            Dictionary<int, double> inputs = new(role.Game.Attributes)
            {
                [82] = defense.GetValueOrDefault(82), [84] = defense.GetValueOrDefault(84)
            };
            damage = CriticalDamage(damage, inputs, out _);
        }
        damage *= 2;
        return (damage, true);
    }

    /// <summary>按心灵UI消耗下一次实际技能尝试；群攻所有目标共享本根结果，未命中同样消费一次。</summary>
    /// <param name="owner">准确角色主人。</param><param name="runtime">根施法及结果边界。</param>
    /// <param name="context">施法来源。</param><param name="peers">已持场景锁参与者。</param>
    /// <returns>本次技能应按降低后的命中率落空时为真。</returns>
    private async Task<bool> ConsumeThanosMindHitAsync(ClientSession owner, SkillCastRuntime runtime,
        SkillContext context, ClientSession[] peers)
    {
        ThanosRootState root = thanosRoots.GetValue(runtime, static _ => new());
        if (root.MindConsumed)
            return root.MindMissed;
        root.MindConsumed = true;
        SkillTarget? source = FindSkillTarget(roles.Get(owner), context.SourceHandle, peers);
        RoleCombatState? combat = source is null ? null : SkillTargetCombatState(source);
        CombatEffectInfo? active = combat?.Effects.Values.Where(effect => effect.RemainingHits > 0 &&
                effect.ExpiresAt > context.Now && ThanosSkillHelper.MindHits(effect.Skill) > 0)
            .OrderByDescending(effect => effect.StartedAt).FirstOrDefault();
        if (active is null || source is null)
            return false;
        JsonElement definition = config.Entry("EffectsConfig", active.Id);
        double loss = -CombatEffectHelper.Value(definition.GetProperty("args"), "c");
        root.MindMissed = RollCritical(loss);
        if (source.Session is ClientSession roleOwner)
        {
            roles.Update(roleOwner, candidate =>
            {
                CombatEffectInfo? effect = candidate.Combat.Effects.Values
                    .FirstOrDefault(value => value.InstanceToken == active.InstanceToken);
                if (effect is not null)
                    effect.RemainingHits--;
            });
        }
        else
            active.RemainingHits--;
        if ((source.Session is ClientSession current
                ? roles.Get(current).Combat.Effects.Values.FirstOrDefault(value =>
                    value.InstanceToken == active.InstanceToken)?.RemainingHits : active.RemainingHits) == 0)
            await RemoveSkillEffectGroupAsync(context, source,
                CombatEffectHelper.Number(definition, "group", active.Id));
        return root.MindMissed;
    }

    /// <summary>空间黑洞在本场景配置范围内选怪并拉到可通行格；无落点则跳过该怪。</summary>
    /// <param name="owner">准确施法者。</param><param name="context">黑洞中心快照。</param>
    /// <param name="peers">已锁场景成员。</param><returns>怪物位移和原生同步完成。</returns>
    private async Task AttractThanosMonstersAsync(ClientSession owner, SkillContext context, ClientSession[] peers)
    {
        RoleInfo role = roles.Get(owner);
        if (IsCombatSafe(role))
            return;
        if (!monsters.TryGetValue((role.InstanceId, role.MapId, SceneOwnerActorId(role)), out var list))
            return;
        JsonElement entry = config.Entry("SkillsConfig", context.SkillId);
        int radius = entry.GetProperty("affectRange").GetProperty("param")[0].GetInt32();
        MonsterInfo[] targets = list.Where(monster => !monster.Removed && !monster.Reserved && monster.Hp > 0 &&
                Distance(role.X, role.Y, monster.Spawn.X, monster.Spawn.Y) <= radius)
            .OrderBy(monster => Distance(role.X, role.Y, monster.Spawn.X, monster.Spawn.Y))
            .ThenBy(monster => monster.Handle).Take(CombatEffectHelper.Number(entry, "affectCount", 30)).ToArray();
        await BroadcastCombatAsync(role, 2, 1, SkillResult(context.SourceHandle, context.TargetHandle,
            context.SkillId, role.X, role.Y, targets.Select(monster => monster.Handle).ToArray()));
        foreach (MonsterInfo monster in targets)
        {
            RoleInfo position = role.Clone();
            position.X = monster.Spawn.X;
            position.Y = monster.Spawn.Y;
            if (IsCombatSafe(position))
                continue;
            var target = new SkillTarget(monster.Handle, monster.Spawn.X, monster.Spawn.Y, Monster: monster);
            try
            {
                await PullSkillTargetAsync(owner, context, target, peers);
            }
            catch (GameplayException)
            {
                // 本怪无合法落点不使此前成功位移回滚，也不让后面的合法怪物漏处理。
            }
        }
    }

    /// <summary>锁链每跳重读目标当前生命，实际伤害归主人，恢复不超过本跳实际生命损失。</summary>
    /// <param name="owner">准确来源。</param><param name="context">原始施法快照。</param>
    /// <param name="action">准确汲取比例与目标。</param><param name="peers">已锁参与者。</param>
    /// <param name="depth">连锁深度。</param><returns>生命、死亡奖励及恢复同步完成。</returns>
    private async Task DrainThanosSoulAsync(ClientSession owner, SkillContext context, SkillAction action,
        ClientSession[] peers, int depth)
    {
        RoleInfo sourceRole = roles.Get(owner);
        SkillTarget? target = FindSkillTarget(sourceRole, action.TargetHandle, peers);
        JsonElement entry = config.Entry("SkillsConfig", context.SkillId);
        if (target is null || !IsLegalSkillTarget(context.Source, target, entry, context.SourceHandle))
            return;
        // 持续汲取逐跳复验当前坐标；怪物分支的敌友校验本身不会拦安全格。
        RoleInfo targetPosition = sourceRole.Clone();
        targetPosition.X = target.X;
        targetPosition.Y = target.Y;
        if (IsCombatSafe(sourceRole) || IsCombatSafe(targetPosition))
            return;
        decimal hp = target.Monster?.Hp ?? target.Summon?.Hp ??
            (target.Session is ClientSession victim ? roles.Get(victim).Hp : 0);
        decimal amount = decimal.Floor(hp * (decimal)action.RecoveryRate);
        if (amount <= 0)
            return;
        CombatEffectInfo effect = CreateCombatEffect(context.Source, context.SkillId, action.EffectId,
            context.Now, context.SourceHandle);
        await SettleCombatEffectDamageOwnedAsync(owner, context.Source, target, effect, amount,
            peers, context.Now, depth + 1);
        decimal remaining = target.Monster?.Hp ?? target.Summon?.Hp ??
            (target.Session is ClientSession peer ? roles.Get(peer).Hp : 0);
        long healed = 0;
        bool blocked = MainlandTrialIsActive(owner);
        RoleInfo after = roles.Update(owner, candidate =>
        {
            if (candidate.Hp <= 0 || blocked)
                return;
            healed = (long)Math.Min(Math.Max(0, candidate.HpMax - candidate.Hp), Math.Max(0, hp - remaining));
            candidate.Hp += healed;
        });
        if (healed <= 0)
            return;
        await BroadcastCombatAsync(after, 0, 32, BloodResult(EntityHandle(after),
            context.SourceHandle, -healed, context.SkillId, 131072, action.EffectId));
        await SendAsync(owner, 0, 8, AttributeState(after));
        await BroadcastCombatAsync(after, 0, 24, EntityAttributeState(after));
    }
}
