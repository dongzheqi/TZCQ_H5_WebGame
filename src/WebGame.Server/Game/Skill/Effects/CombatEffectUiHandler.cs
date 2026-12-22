using System.Text.Json;

namespace WebGame.Server;

/// <summary>补足有准确职业说明与配置参数的效果规则，沿用既有账号门和场景门。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>合并准确充能、冰脉和蔓延概率；免疫仍由调用方独立验证。</summary>
    /// <param name="source">来源资格快照。</param><param name="skill">实际施加技能。</param>
    /// <param name="id">真实效果号。</param><param name="definition">效果配置。</param>
    /// <param name="origin">原施法上下文。</param><returns>本次施加的万分比概率。</returns>
    private int CombatEffectProbability(RoleInfo source, int skill, int id,
        JsonElement definition, SkillContext? origin)
    {
        // 蔓延描述明确感染五层，不能再次按直接施毒的十分之一概率筛掉目标。
        if (skill is 88080000 or 88081000 or 88082000 &&
            id == (skill == 88080000 ? 88050000 : skill == 88081000 ? 88060000 : 88100000))
            return 10000;
        int root = origin?.SkillId ?? skill;
        if (root == 86050000 && id == 86050000 &&
            SkillUiRuleHelper.Has(source, config, 7, 2, 3, true))
            return 10000;
        return SkillUiRuleHelper.ChargeProbability(source, config, root, id,
            SkillUiRuleHelper.EffectProbability(source, config, id,
                CombatEffectHelper.Number(definition, "probabilityBuff", 10000)));
    }

    /// <summary>判断本轮蔓延是否真正感染目标，免疫或未施加的目标不计移动增益。</summary>
    /// <param name="target">当前持锁的权威目标。</param><param name="skill">蔓延技能。</param>
    /// <param name="source">真实来源角色。</param><param name="now">本次施法单调毫秒。</param>
    /// <returns>本轮同来源对应毒色已感染五层时为真。</returns>
    private bool PoisonSpreadApplied(SkillTarget target, int skill, RoleInfo source, long now)
    {
        int group = skill switch
        { 88080000 => 88050000, 88081000 => 88060000, 88082000 => 88100000, _ => 0 };
        RoleCombatState? state = SkillTargetCombatState(target);
        return group != 0 && state is not null &&
            state.Effects.TryGetValue(group, out CombatEffectInfo? effect) &&
            effect.Skill == skill && effect.SourceActorId == source.ActorId &&
            effect.SourceAccountId == source.AccountId && effect.StartedAt == now &&
            effect.ExpiresAt > now && effect.Stacks >= 5 &&
            CombatEffectHelper.HasParent(state, effect);
    }

    /// <summary>按本次实际蔓延数量登记神话移速，重施替换层数与截止值而不叠加历史目标。</summary>
    /// <param name="owner">已持账号门的准确施法会话。</param>
    /// <param name="context">本次真实蔓延上下文。</param><param name="infectedCount">本轮成功感染的周围目标数。</param>
    /// <returns>重算自身面板并发送原生效果和属性同步的任务。</returns>
    private async Task ApplyPoisonSpreadMovementAsync(ClientSession owner, SkillContext context,
        int infectedCount)
    {
        if (context.SkillId is not (88080000 or 88081000 or 88082000) || infectedCount <= 0 ||
            context.SourceHandle != EntityHandle(context.Source) ||
            !SkillUiRuleHelper.Has(context.Source, config, 10, 3, 3, true))
            return;
        const int id = 188083000;
        JsonElement definition = config.Entry("EffectsConfig", id);
        CombatEffectInfo effect = CreateCombatEffect(context.Source, context.SkillId, id, context.Now,
            context.SourceHandle);
        effect.Stacks = Math.Clamp(infectedCount, 1, 5);
        int removed = 0;
        bool stored = false;
        RoleInfo changed = roles.Update(owner, candidate =>
        {
            // 五秒与每目标五百点移速均取真实效果188083000；不生成自造客户端编号。
            candidate.Combat.InstanceId = candidate.InstanceId;
            candidate.Combat.MapId = candidate.MapId;
            stored = StoreCombatEffect(candidate.Combat, definition, effect, out removed,
                candidate.Game.Attributes, candidate.Job);
            if (stored)
                RoleAttrHelper.Recalculate(candidate, config);
        });
        // 未进入权威效果集合的增益不发送添加包或属性变更。
        if (!stored)
            return;
        if (removed != 0)
            await BroadcastCombatAsync(changed, 2, 3, RemoveCombatEffect(EntityHandle(changed), removed));
        await BroadcastCombatAsync(changed, 2, 2,
            AddCombatEffect(EntityHandle(changed), id, context.SourceHandle));
        await SendAsync(owner, 0, 8, AttributeState(changed));
        await BroadcastCombatAsync(changed, 0, 24, EntityAttributeState(changed));
    }
}
