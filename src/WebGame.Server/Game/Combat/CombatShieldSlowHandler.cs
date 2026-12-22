namespace WebGame.Server;

/// <summary>神寒冰屏障反制绑定真实盾实例；只读取调用方已锁定的场景账号，不另取锁。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>生命或护盾实际承受攻击后登记攻速反制，调用方须已成功提交受害角色候选。</summary>
    /// <param name="defenderBefore">承伤前的持盾角色快照。</param>
    /// <param name="attacker">已持所属门的真实攻击实体；为空时不生成反制。</param>
    /// <param name="peers">已经按账号升序锁定的同场景准确会话。</param>
    /// <param name="now">本次攻击的单调毫秒。</param>
    /// <returns>反制状态登记结束的已完成任务；不执行网络或持久化操作。</returns>
    private Task RegisterMagicShieldSlowAsync(RoleInfo defenderBefore, SkillTarget? attacker,
        ClientSession[] peers, long now)
    {
        if (attacker is null || attacker.Handle == EntityHandle(defenderBefore) ||
            !SkillUiRuleHelper.Has(defenderBefore, config, 10, 2, 3, true) ||
            !defenderBefore.Combat.Effects.TryGetValue(86030000, out CombatEffectInfo? shield) ||
            shield.Shield <= 0 || shield.ExpiresAt <= now ||
            !CombatEffectHelper.HasParent(defenderBefore.Combat, shield))
            return Task.CompletedTask;
        MagicShieldSlowState source = new(defenderBefore.AccountId, defenderBefore.ActorId,
            shield.InstanceToken, defenderBefore.InstanceId, defenderBefore.MapId,
            SceneOwnerActorId(defenderBefore));
        // 该次攻击如果打破了盾，提交后的真实盾已无效，不留下多余的一轮减速。
        if (!IsMagicShieldSlowActive(source, defenderBefore, peers, now))
            return Task.CompletedTask;
        if (attacker.Session is ClientSession session)
        {
            // 跨角色盾有效性查询只读当前角色，校验后再原地更新减速来源。
            RoleInfo current = roles.Peek(session);
            RemoveInvalidMagicShieldSlows(current.Combat, current, peers, now);
            roles.MutateRuntime(session, candidate =>
            {
                candidate.Combat.ShieldSlows = new(current.Combat.ShieldSlows);
                candidate.Combat.ShieldSlows[source.ActorId] = source;
            });
        }
        else if (attacker.Monster is MonsterInfo monster)
        {
            RemoveInvalidMagicShieldSlows(monster.Combat, defenderBefore, peers, now);
            monster.Combat.ShieldSlows[source.ActorId] = source;
        }
        else if (attacker.Summon is SkillSummonInfo summon)
        {
            RemoveInvalidMagicShieldSlows(summon.Combat, defenderBefore, peers, now);
            summon.Combat.ShieldSlows[source.ActorId] = source;
        }
        return Task.CompletedTask;
    }

    /// <summary>计算当前实体的神盾攻速倍率；多次攻击同一技能来源不叠成多份减速。</summary>
    /// <param name="state">真实攻击实体的战斗状态，可为角色快照、持门怪物或召唤。</param>
    /// <param name="sceneRole">当前攻击实体所属场景的角色快照。</param>
    /// <param name="peers">调用方已经持账号门的同场景准确会话。</param>
    /// <param name="now">计算时的单调毫秒。</param>
    /// <returns>原面盾仍有效时为0.9，否则为1；攻击间隔须除以该倍率。</returns>
    private double MagicShieldAttackSpeedMultiplier(RoleCombatState state, RoleInfo sceneRole,
        ClientSession[] peers, long now)
    {
        // 仅遍历本实体已经记录的反制来源，失效条目不要求全服清理或跨账号补锁。
        RemoveInvalidMagicShieldSlows(state, sceneRole, peers, now);
        return state.ShieldSlows.Count > 0 ? .9 : 1;
    }

    /// <summary>清除本实体已经失效的盾引用，调用方仅可传独立角色快照或持场景门实体。</summary>
    /// <param name="state">待清理的独立战斗状态。</param><param name="sceneRole">当前场景归属快照。</param>
    /// <param name="peers">已锁定的场景会话。</param><param name="now">当前单调毫秒。</param>
    private void RemoveInvalidMagicShieldSlows(RoleCombatState state, RoleInfo sceneRole,
        ClientSession[] peers, long now)
    {
        foreach ((long actorId, MagicShieldSlowState source) in state.ShieldSlows.ToArray())
            if (!IsMagicShieldSlowActive(source, sceneRole, peers, now))
                state.ShieldSlows.Remove(actorId);
    }

    /// <summary>复验同一持盾会话、原场景及原盾身份，候选深复制不会改变盾的身份。</summary>
    /// <param name="source">施加反制时保存的不可变来源。</param>
    /// <param name="sceneRole">当前实体所在的真实场景。</param><param name="peers">已锁定的账号会话。</param>
    /// <param name="now">当前单调毫秒。</param><returns>准确盾仍有效且存在吸收额度时为真。</returns>
    private bool IsMagicShieldSlowActive(MagicShieldSlowState source, RoleInfo sceneRole,
        ClientSession[] peers, long now)
    {
        if (sceneRole.InstanceId != source.InstanceId || sceneRole.MapId != source.MapId ||
            SceneOwnerActorId(sceneRole) != source.SceneOwnerActorId)
            return false;
        ClientSession? owner = peers.FirstOrDefault(peer => peer.AccountId == source.AccountId &&
            peer.ActorId == source.ActorId && IsCombatOwner(peer));
        if (owner is null)
            return false;
        // 参与者账号门已锁定，只读权威盾状态，不再为减速校验克隆整角色。
        RoleInfo defender = roles.Peek(owner);
        return defender.Hp > 0 && defender.InstanceId == source.InstanceId &&
            defender.MapId == source.MapId &&
            SceneOwnerActorId(defender) == source.SceneOwnerActorId &&
            SkillUiRuleHelper.Has(defender, config, 10, 2, 3, true) &&
            defender.Combat.Effects.TryGetValue(86030000, out CombatEffectInfo? shield) &&
            shield.InstanceToken == source.ShieldToken && shield.Shield > 0 &&
            shield.ExpiresAt > now && CombatEffectHelper.HasParent(defender.Combat, shield);
    }
}
