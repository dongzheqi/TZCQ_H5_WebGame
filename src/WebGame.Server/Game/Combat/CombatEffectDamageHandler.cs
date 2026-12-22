namespace WebGame.Server;

/// <summary>将普通效果伤害接入主动伤害使用的防御、保命、反伤与真实命中事件。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>构造已施加效果的数值快照，不能把来源当前攻击覆盖到持续效果。</summary>
    /// <param name="effect">包含施法面板的效果。</param><param name="fallback">当前来源或目标快照。</param>
    /// <returns>具有原始归属与面板的独立角色快照。</returns>
    private static RoleInfo CombatEffectSource(CombatEffectInfo effect, RoleInfo fallback)
    {
        // 只复制外壳、战斗状态和玩法状态外壳，再替换为效果施加时的面板，避免每跳深拷贝整角色。
        RoleInfo source = fallback.ShallowClone();
        source.Combat = fallback.Combat.Clone();
        source.Game = fallback.Game.ShallowClone();
        source.ActorId = effect.SourceActorId;
        source.AccountId = effect.SourceAccountId;
        source.Job = effect.SourceJob;
        source.Game.Attributes = new(effect.SourceAttributes);
        return source;
    }

    /// <summary>在调用方已持全部参与账号门和场景门时结算效果生命伤害，不在此方法取锁。</summary>
    /// <param name="owner">来源准确会话；离线来源可由受害会话承载目标结算。</param>
    /// <param name="source">施法面板快照。</param><param name="target">权威存活目标。</param>
    /// <param name="effect">真实效果和来源句柄。</param><param name="damage">不含切割、暴击的总伤害。</param>
    /// <param name="peers">调用方已锁定的参与者。</param><param name="now">当前单调毫秒。</param>
    /// <param name="depth">效果事件递归深度。</param>
    /// <param name="hitCount">本次补算的周期数；每个周期分别结算真伤、绝防和护盾次数。</param>
    /// <returns>伤害、保命、反伤与实际命中事件处理完成的任务。</returns>
    private async Task SettleCombatEffectDamageOwnedAsync(ClientSession owner, RoleInfo source,
        SkillTarget target, CombatEffectInfo effect, decimal damage, ClientSession[] peers, long now, int depth,
        long hitCount = 1)
    {
        if (damage <= 0 || depth >= 8 || hitCount <= 0)
            return;
        if (hitCount > 1)
        {
            // 合并毒跳不能把十次真伤、绝防或次数盾压成一次，死亡后不再推进剩余命中。
            decimal perHit = damage / hitCount;
            for (long index = 0; index < hitCount; index++)
            {
                bool alive = target.Monster is MonsterInfo monsterTarget ? monsterTarget.Hp > 0 && !monsterTarget.Reserved :
                    target.Summon is SkillSummonInfo summonTarget ? summonTarget.Hp > 0 && !summonTarget.Removed :
                    target.Session is ClientSession roleTarget && roles.Peek(roleTarget).Hp > 0;
                if (!alive)
                    break;
                await SettleCombatEffectDamageOwnedAsync(owner, source, target, effect, perHit, peers, now, depth);
            }
            return;
        }
        SkillContext context = MakeSkillContext(source, effect.Skill, effect.SourceHandle, target.Handle,
            target.X, target.Y, now, target);
        SkillCastRuntime runtime = new()
        { Context = context, Chain = new SkillExecution(effect.Skill), RetainUntil = now };
        decimal actual = 0;
        bool killed = false;
        if (target.Session is ClientSession victim)
            (actual, killed) = await SettleRoleSkillDamageAsync(owner, victim, runtime, context,
                effect.Skill, damage, false, peers, depth, false);
        else if (target.Monster is MonsterInfo monster)
        {
            actual = await SettleMonsterDamageAsync(owner, source, monster, damage, 0, false,
                effect.Skill, now, false, effect.SourceHandle, peers, depth,
                exactPeriodic: effect.Id == SweepSkillHelper.PoisonEffect,
                flyingSwordDamage: FlyingSwordCombatHelper.IsEffect(effect.Id));
            killed = monster.Hp <= 0;
        }
        else if (target.Summon is SkillSummonInfo summon)
        {
            decimal before = summon.Hp;
            await ApplySkillSummonDamageAsync(owner, source, summon, effect.Skill, damage, false,
                now, effect.SourceHandle, peers, depth, effectId: effect.Id);
            actual = Math.Max(0, before - summon.Hp);
            killed = before > 0 && summon.Hp <= 0;
        }
        // 横扫毒只结算自身快照伤害及死亡事实，不消费攻击被动或再触发一轮横扫。
        if (effect.Id == SweepSkillHelper.PoisonEffect)
            return;
        // 奇遇和幻化的派生伤害不再次发动命中被动，防止持续灼烧递归产生飞剑特效。
        if (FlyingSwordCombatHelper.IsEffect(effect.Id))
            return;
        // 离线施法者的毒仍能伤及目标，但不借受害会话触发另一角色的攻击被动。
        if (actual > 0 && owner.ActorId == effect.SourceActorId && IsCombatOwner(owner))
        {
            SkillEvent hit = new(killed ? SkillEventKind.Kill : SkillEventKind.Hit,
                effect.Skill, target.Handle, killed)
            {
                TargetIsMonster = target.Monster is not null,
                TargetIsPlayer = target.Session is not null,
                TargetIsBoss = target.Monster is not null && IsBossMonster(target.Monster)
            };
            await DispatchSkillEventAsync(owner, runtime, context, hit, peers, depth + 1);
            if (killed)
                await DispatchSkillEventAsync(owner, runtime, context,
                    hit with { Kind = SkillEventKind.Hit }, peers, depth + 1);
            if (runtime.Scripts.Any(value => !value.Script.IsFinished))
                owner.SkillExecutions.Add(runtime);
        }
    }

    /// <summary>旧效果入口只使用调用方已锁定的来源和目标，不能临时扩大到未锁玩家。</summary>
    /// <param name="source">可信来源快照。</param><param name="target">角色目标，可为空。</param>
    /// <returns>已知准确会话去重集合。</returns>
    private ClientSession[] CombatEffectParticipants(RoleInfo source, ClientSession? target = null)
    {
        List<ClientSession> peers = [];
        if (accounts.TryGetValue(source.AccountId, out ClientSession? owner) &&
            owner.ActorId == source.ActorId && IsCombatOwner(owner))
            peers.Add(owner);
        if (target is not null && peers.All(value => value.Id != target.Id))
            peers.Add(target);
        return peers.ToArray();
    }
}
