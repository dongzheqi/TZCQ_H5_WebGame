using System.Text.Json;

namespace WebGame.Server;

/// <summary>继承被动只消费召唤自身的学习快照、效果与冷却，不改变主人的被动状态。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>处理本召唤的真实命中、受击、击杀、濒死及自身时钟状态事件。</summary>
    /// <param name="owner">当前准确主人；调用方已持相关账号和战斗场景门。</param>
    /// <param name="runtime">根施法的递归与事件去重边界。</param><param name="context">来源实体快照。</param>
    /// <param name="skillEvent">已结算事件。</param><param name="peers">已持账号门的场景参与者。</param>
    /// <param name="depth">被动派生深度。</param><returns>被动脚本初始动作执行完成的任务。</returns>
    private async Task TriggerSummonSkillPassivesAsync(ClientSession owner, SkillCastRuntime runtime,
        SkillContext context, SkillEvent skillEvent, ClientSession[] peers, int depth)
    {
        if (depth >= 8 || !TryGetSkillSummon(context.SourceHandle, out SkillSummonInfo? summon) ||
            summon is null || !ReferenceEquals(summon.Owner, owner) || !IsCombatOwner(owner))
            return;
        long now = Environment.TickCount64;
        SkillTarget? eventTarget = FindSkillTarget(summon.Snapshot, skillEvent.TargetHandle, peers);
        SkillContext current = context with
        {
            Source = CurrentSummonSnapshot(summon), LearnedSkillIds = summon.LearnedSkills,
            TargetHandle = skillEvent.TargetHandle, TargetX = eventTarget?.X ?? context.TargetX,
            TargetY = eventTarget?.Y ?? context.TargetY, Now = now,
            OwnedSummonCount = 0, MovementMilliseconds = 0, FlyingSwordCount = 0,
            TargetEffects = SnapshotSkillTargetEffects(eventTarget, now)
        };
        foreach (PassiveSkillTrigger trigger in PassiveSkillHelper.Candidates(current, skillEvent))
        {
            // 89120000要求至少一个自有召唤；附属实体上下文计数为零，因此不会递归献祭。
            if (SkillContainsSummon(trigger.SkillId, [], 0) ||
                !CanExecuteSkillClosure(trigger.SkillId, []) ||
                summon.Combat.PassiveEnds.GetValueOrDefault(trigger.SkillId) > current.Now ||
                !runtime.Chain.TryAttemptPassive(current.SourceHandle, trigger.SkillId) ||
                !RollCritical(trigger.Probability))
                continue;
            JsonElement entry = config.Entry("SkillsConfig", trigger.SkillId);
            long targetHandle = CombatEffectHelper.Number(entry, "castType", 2) is 3 or 4 or 9
                ? summon.Handle : trigger.TargetHandle;
            SkillTarget? target = FindSkillTarget(summon.Snapshot, targetHandle, peers);
            if ((target is null && skillEvent.Kind != SkillEventKind.Kill) ||
                !runtime.Chain.TryEnter(trigger.SkillId, depth))
                continue;
            ISkillScript? script = SkillRegistry.Create(trigger.SkillId, config);
            if (script is null)
                continue;
            // 概率只掷一次；成功触发后冷却归本实例，被动不再次扣根技能成本。
            summon.Combat.PassiveEnds[trigger.SkillId] = checked(current.Now + trigger.CooldownMilliseconds);
            SkillContext passive = current with { SkillId = trigger.SkillId, TargetHandle = targetHandle };
            runtime.Scripts.Add((script, passive));
            await ExecuteSkillActionsAsync(owner, runtime, passive, script.Start(passive), peers, depth);
            if (summon.Removed || summon.Hp <= 0)
                return;
        }
    }
}
