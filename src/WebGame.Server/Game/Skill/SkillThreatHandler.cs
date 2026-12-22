using System.Text.Json;

namespace WebGame.Server;

/// <summary>处理真实隐匿与嘲讽的实例仇恨，不遍历全服角色或怪物。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>优先采用本怪有效嘲讽来源，否则登记本次攻击者并排除隐匿主角色。</summary>
    /// <param name="monster">已持场景门的唯一怪物实例。</param>
    /// <param name="attacker">本次伤害来源；时钟复验时为空。</param>
    /// <param name="sourceHandle">真实来源句柄；零代表来源主角色。</param>
    /// <param name="now">当前单调毫秒。</param>
    private void RefreshMonsterThreat(MonsterInfo monster, RoleInfo? attacker, long sourceHandle, long now)
    {
        bool attackAccepted = false;
        // 嘲讽只从本怪效果取得准确来源；召唤消失、主人换图或旧连接退出后不能继续强制仇恨。
        foreach (CombatEffectInfo effect in monster.Combat.Effects.Values
                     .Where(value => value.Id == 89970000 && value.ExpiresAt > now &&
                         CombatEffectHelper.HasParent(monster.Combat, value))
                     .OrderByDescending(value => value.StartedAt))
        {
            if (!accounts.TryGetValue(effect.SourceAccountId, out ClientSession? owner) ||
                owner.ActorId != effect.SourceActorId || !IsCombatOwner(owner))
                continue;
            RoleInfo role = roles.Get(owner);
            if (role.Hp <= 0 || role.InstanceId != monster.InstanceId || role.MapId != monster.SceneId ||
                SceneOwnerActorId(role) != monster.SceneOwnerActorId)
                continue;
            long handle = effect.SourceHandle == 0 ? EntityHandle(role) : effect.SourceHandle;
            if (handle == EntityHandle(role))
            {
                if (CombatEffectHelper.IsHidden(role.Combat))
                    continue;
            }
            else if (!TryGetSkillSummon(handle, out SkillSummonInfo? summon) || summon is null ||
                !ReferenceEquals(summon.Owner, owner) || summon.InstanceId != monster.InstanceId ||
                summon.SceneId != monster.SceneId || summon.SceneOwnerActorId != monster.SceneOwnerActorId)
                continue;
            monster.TargetActorId = role.ActorId;
            monster.TargetAccountId = role.AccountId;
            monster.TargetEntityHandle = handle;
            return;
        }
        if (attacker is not null)
        {
            long handle = sourceHandle == 0 ? EntityHandle(attacker) : sourceHandle;
            // 持续伤害沿旧来源快照到达，必须读当前主角色隐匿，不能用旧快照重新拉怪。
            bool hidden = handle == EntityHandle(attacker) &&
                accounts.TryGetValue(attacker.AccountId, out ClientSession? owner) &&
                owner.ActorId == attacker.ActorId && IsCombatOwner(owner) &&
                CombatEffectHelper.IsHidden(roles.Get(owner).Combat);
            if (!hidden)
            {
                monster.TargetActorId = attacker.ActorId;
                monster.TargetAccountId = attacker.AccountId;
                monster.TargetEntityHandle = handle;
                attackAccepted = true;
            }
        }
        if (monster.TargetAccountId <= 0)
            return;
        if (!accounts.TryGetValue(monster.TargetAccountId, out ClientSession? targetOwner) ||
            targetOwner.ActorId != monster.TargetActorId || !IsCombatOwner(targetOwner))
        {
            ClearMonsterThreat(monster);
            return;
        }
        RoleInfo target = roles.Get(targetOwner);
        long targetHandle = monster.TargetEntityHandle == 0 ? EntityHandle(target) : monster.TargetEntityHandle;
        if (target.Hp <= 0 || target.InstanceId != monster.InstanceId || target.MapId != monster.SceneId ||
            SceneOwnerActorId(target) != monster.SceneOwnerActorId ||
            targetHandle == EntityHandle(target) && CombatEffectHelper.IsHidden(target.Combat) ||
            targetHandle != EntityHandle(target) && (!TryGetSkillSummon(targetHandle, out SkillSummonInfo? existing) ||
                existing is null || !ReferenceEquals(existing.Owner, targetOwner) ||
                existing.InstanceId != monster.InstanceId || existing.SceneId != monster.SceneId ||
                existing.SceneOwnerActorId != monster.SceneOwnerActorId))
        {
            ClearMonsterThreat(monster);
            return;
        }

        // 真实攻击命中即可越过±6格追踪门槛；仅时钟复验仇恨不重新唤醒怪物。
        if (attackAccepted)
            WakeMonsterAoiForAttack(monster, target, now);
    }

    /// <summary>由真实攻击直接唤醒怪物并锁定攻击者，允许超出普通视野追踪距离后开始追踪。</summary>
    /// <param name="monster">当前场景门内的存活怪物。</param>
    /// <param name="target">已经通过场景、账号和隐身校验的攻击者角色。</param>
    /// <param name="now">当前单调毫秒时间。</param>
    private static void WakeMonsterAoiForAttack(MonsterInfo monster, RoleInfo target, long now)
    {
        if (monster.Removed || monster.Reserved || monster.Hp <= 0 || target.Hp <= 0 ||
            target.InstanceId != monster.InstanceId || target.MapId != monster.SceneId ||
            CombatEffectHelper.IsHidden(target.Combat))
            return;
        if (!monster.AoiActive)
        {
            // 超距攻击首次唤醒时，以怪物当前坐标固定本轮返程中心。
            monster.AoiActive = true;
            monster.AoiHomeX = monster.Spawn.X;
            monster.AoiHomeY = monster.Spawn.Y;
            monster.AoiMode = MonsterAoiMode.Wandering;
            monster.AoiMaintenancePending = true;
        }
        SetMonsterAoiTarget(monster, target, MonsterAoiMode.Chasing, now);
    }

    /// <summary>统一清除本怪的角色归属与实体句柄，避免只清一项留下旧目标。</summary>
    /// <param name="monster">已持场景门的当前怪物。</param>
    private static void ClearMonsterThreat(MonsterInfo monster)
    {
        monster.TargetActorId = 0;
        monster.TargetAccountId = 0;
        monster.TargetEntityHandle = 0;
    }

    /// <summary>在首个直接攻击结算前消费真实隐匿，清理附属效果并只授予本击必暴。</summary>
    /// <param name="owner">准确施法会话，账号门和场景门均已持有。</param>
    /// <param name="context">来源实体与技能快照。</param>
    /// <param name="entry">本段技能定义；被动不能消费主动破隐机会。</param>
    /// <returns>本击是否取得准确隐匿必暴资格。</returns>
    private async Task<bool> ConsumeHiddenStrikeAsync(ClientSession owner, SkillContext context, JsonElement entry)
    {
        if (context.SourceHandle != EntityHandle(context.Source) || entry.TryGetProperty("passive", out _))
            return false;
        // 施法者账号门已持有，只读权威隐匿状态，避免每次直接攻击克隆整角色。
        RoleInfo before = roles.Peek(owner);
        if (!CombatEffectHelper.IsHidden(before.Combat) || !SkillUiRuleHelper.Has(before, config, 12, 1, 3))
            return false;
        int[] removed = [];
        RoleInfo after = roles.Update(owner, candidate =>
        {
            // 隐匿与同批附属面板效果一起移除；旧施法快照不再决定后续段的必暴。
            removed = candidate.Combat.Effects.Values.Where(effect =>
                effect.Id is 81101000 or 81102000 or 81103000).Select(effect => effect.Id).ToArray();
            foreach (int group in candidate.Combat.Effects.Where(pair =>
                         pair.Value.Id is 81101000 or 81102000 or 81103000).Select(pair => pair.Key).ToArray())
                candidate.Combat.Effects.Remove(group);
            RoleAttrHelper.Recalculate(candidate, config);
        });
        foreach (int id in removed)
            await BroadcastCombatAsync(after, 2, 3, RemoveCombatEffect(EntityHandle(after), id));
        await BroadcastCombatAsync(after, 0, 24, EntityAttributeState(after));
        return true;
    }
}
