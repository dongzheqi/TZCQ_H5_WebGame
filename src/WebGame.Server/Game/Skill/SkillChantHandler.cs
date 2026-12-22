namespace WebGame.Server;

/// <summary>以角色现有100ms时钟驱动吟唱，固定客户端S2/31状态为开始1、停止2、完成3。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>广播准确吟唱状态，不增加未确认的时长字段。</summary>
    /// <param name="context">本次施法快照与真实目标。</param><param name="state">客户端已确认状态。</param>
    /// <returns>场景内吟唱状态同步完成的任务。</returns>
    private Task SendSkillChantStateAsync(SkillContext context, int state)
    {
        using GameByteWriter writer = new();
        writer.Int(context.SkillId); writer.Int(state);
        writer.Double(context.SourceHandle); writer.Double(context.TargetHandle);
        return BroadcastCombatAsync(context.Source, 2, 31, writer.ToArray());
    }

    /// <summary>合法移动取消尚未出手的吟唱，停止可重复调用，保留已经消费的有效冷却。</summary>
    /// <param name="session">已持账号门的准确连接。</param>
    /// <returns>停止状态及真实冷却补发完成的任务。</returns>
    private async Task CancelSkillChantsAsync(ClientSession session)
    {
        foreach (SkillCastRuntime runtime in session.SkillExecutions
                     .Where(value => value.ChantEndsAt > 0 && !value.Stopped).ToArray())
        {
            await CancelSkillChantOwnedAsync(session, runtime);
            session.SkillExecutions.Remove(runtime);
        }
    }

    /// <summary>统一停止吟唱并补回真实冷却，避免客户端stop分支自行清空显示导致可用性不一致。</summary>
    /// <param name="session">持账号门的施法者。</param><param name="runtime">本次尚未出手的实例。</param>
    /// <returns>停止及冷却通知完成的任务。</returns>
    private async Task CancelSkillChantOwnedAsync(ClientSession session, SkillCastRuntime runtime)
    {
        long now = Environment.TickCount64;
        await SendSkillChantStateAsync(runtime.Context, 2);
        StopSkillRuntime(runtime, now);
        runtime.ChantEndsAt = 0;
        using GameByteWriter writer = new();
        writer.Double(runtime.Context.SourceHandle); writer.Int(runtime.Context.SkillId);
        // 吟唱结束路径已持账号门，只读权威冷却，不再克隆整角色。
        writer.Int((int)Math.Clamp(roles.Peek(session).SkillCooldownEnds
            .GetValueOrDefault(runtime.Context.SkillId / 1000) - now, 0, int.MaxValue));
        await BroadcastCombatAsync(runtime.Context.Source, 2, 57, writer.ToArray());
    }

    /// <summary>吟唱期间持续复验禁控、位置和目标，到期只开始一次，不在同次回调推进组合的第二段。</summary>
    /// <param name="session">已持全部账号门及战斗门的施法者。</param>
    /// <param name="runtime">准确吟唱实例。</param><param name="role">本次权威角色。</param>
    /// <param name="peers">已锁场景成员。</param><param name="now">当前单调毫秒。</param>
    /// <returns>取消或首段动作完成的任务。</returns>
    private async Task AdvanceSkillChantOwnedAsync(ClientSession session, SkillCastRuntime runtime,
        RoleInfo role, ClientSession[] peers, long now)
    {
        var entry = config.Entry("SkillsConfig", runtime.Context.SkillId);
        SkillTarget? target = FindSkillTarget(role, runtime.Context.TargetHandle, peers);
        int cast = CombatEffectHelper.Number(entry, "castType", 2);
        bool ground = cast == 6 || cast == 3 && CombatEffectHelper.Number(entry, "targetType", 2) == 2;
        if (!CanRoleUseSkill(role, entry) || session.Movement is not null ||
            runtime.ChantPosition != (role.X, role.Y) ||
            !ground && (target is null || !IsLegalSkillTarget(role, target, entry)) ||
            Distance(role.X, role.Y, target?.X ?? runtime.Context.TargetX,
                target?.Y ?? runtime.Context.TargetY) >
            CombatEffectHelper.Number(SkillDescription(entry), "castRange", 1))
        {
            await CancelSkillChantOwnedAsync(session, runtime);
            session.SkillExecutions.Remove(runtime);
            return;
        }
        if (now < runtime.ChantEndsAt)
            return;
        runtime.ChantEndsAt = 0;
        await SendSkillChantStateAsync(runtime.Context, 3);
        await CompleteSkillCastUiAsync(session, runtime.Context with { Now = now });
        foreach ((ISkillScript script, SkillContext original) in runtime.Scripts.ToArray())
        {
            SkillContext current = RefreshSkillContext(original, role, peers, now);
            await StartOriginalSkillScriptAsync(session, runtime, current, script, peers);
        }
    }
}
