namespace WebGame.Server;

/// <summary>消费技能说明中有明确时长的保护和全技能冷却刷新，不将运行时事实写入角色存档。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>在已持账号门时登记一个技能自己的保护，同源刷新不延长其他来源。</summary>
    /// <param name="owner">准确当前角色连接。</param><param name="skillId">已经成功触发的真实来源技能。</param>
    /// <param name="protection">准确学习资格已经核实的保护参数。</param><param name="now">当前单调毫秒。</param>
    /// <returns>登记后的角色运行时快照；没有保护时返回原快照。</returns>
    private RoleInfo ApplySkillUiProtection(ClientSession owner, int skillId,
        SkillUiProtection protection, long now)
    {
        if (!IsCombatOwner(owner) || skillId <= 0 || protection.DurationMilliseconds <= 0)
            return roles.Get(owner);
        return roles.Update(owner, candidate =>
        {
            // 只移除已经到期的项目，各来源的时长、免疫和减伤保持独立。
            foreach (int expired in candidate.Combat.UiProtections
                         .Where(pair => pair.Value.End <= now).Select(pair => pair.Key).ToArray())
                candidate.Combat.UiProtections.Remove(expired);
            candidate.Combat.InstanceId = candidate.InstanceId;
            candidate.Combat.MapId = candidate.MapId;
            candidate.Combat.UiProtections[skillId] = new(
                checked(now + protection.DurationMilliseconds), Math.Clamp(protection.DamageReduction, 0, 1),
                protection.DebuffImmune);
        });
    }

    /// <summary>查询准确技能自己的保护是否有效，凤凰暴率只查询85120000而不能借其他保护延长。</summary>
    /// <param name="role">已经锁定的角色或独立快照。</param><param name="skillId">真实保护来源技能。</param>
    /// <param name="now">当前单调毫秒。</param><returns>本技能保护仍有效时为真。</returns>
    private static bool HasSkillUiProtection(RoleInfo role, int skillId, long now) =>
        role.Combat.UiProtections.TryGetValue(skillId, out SkillUiProtectionState protection) &&
        protection.End > now;

    /// <summary>清除角色主动技能及公共冷却并逐项同步，保留被动触发自身的独立限频。</summary>
    /// <param name="owner">已持账号及场景门的准确连接。</param><param name="now">当前单调毫秒。</param>
    /// <returns>所有已有冷却的已学技能完成零冷却通知的任务。</returns>
    private async Task ResetSkillUiCooldownsAsync(ClientSession owner, long now)
    {
        if (!IsCombatOwner(owner))
            return;
        // 已持账号及场景门，只读当前权威冷却，不再为刷新通知克隆整角色。
        RoleInfo before = roles.Peek(owner);
        int[] skills = SkillHelper.AllSkillIds(before, config)
            .Where(skill => before.SkillCooldownEnds.ContainsKey(skill / 1000)).Distinct().Order().ToArray();
        RoleInfo changed = roles.Update(owner, candidate =>
        {
            // 全技能刷新不触碰PassiveEnds，神话击杀刷新自己的60秒限频必须保留。
            candidate.SkillCooldownEnds.Clear();
            candidate.PublicAttackCooldownEnd = now;
        });
        foreach (int skill in skills)
            await BroadcastCombatAsync(changed, 2, 57,
                EffectCooldownState(EntityHandle(changed), skill, 0));
    }

    /// <summary>按神话剔骨刺UI消费真实主角击杀：重置全部主动冷却，两次成功触发至少间隔60秒。</summary>
    /// <param name="owner">已持账号及场景门的准确连接。</param>
    /// <param name="context">已经权威结算的来源上下文。</param><param name="skillEvent">真实击杀事件。</param>
    /// <returns>本次确实消费击杀刷新时为真；非主角来源或限频中不刷新。</returns>
    private async Task<bool> TryResetSkillUiKillCooldownsAsync(ClientSession owner, SkillContext context,
        SkillEvent skillEvent)
    {
        if (!IsCombatOwner(owner) || skillEvent.Kind != SkillEventKind.Kill && !skillEvent.Killed)
            return false;
        RoleInfo role = roles.Peek(owner);
        long now = Environment.TickCount64;
        if (context.SourceHandle != EntityHandle(role) || role.Hp <= 0 ||
            !SkillUiRuleHelper.Has(role, config, 14, 1, 3, true) ||
            role.Combat.PassiveEnds.GetValueOrDefault(181120000) > now)
            return false;
        // 先占用独立被动限频，后续同步失败也不能在同一次击杀链中再次刷新。
        roles.Update(owner, candidate => candidate.Combat.PassiveEnds[181120000] = checked(now + 60000));
        await ResetSkillUiCooldownsAsync(owner, now);
        return true;
    }
}
