using System.Text.Json;

namespace WebGame.Server;

/// <summary>把技能UI规则需要的目标状态和额外施放接入统一战斗入口，不增加独立计时器。</summary>
public sealed partial class NetworkEngine
{
    private const int SkillViewHorizontal = 15;
    private const int SkillViewVertical = 10;

    /// <summary>读取目标当前有效的指定效果组层数，失去根依赖的子效果不计入。</summary>
    /// <param name="target">已持场景门的目标。</param><param name="group">真实效果组。</param>
    /// <param name="now">当前单调毫秒。</param><returns>有效层数合计。</returns>
    private int SkillEffectGroupStacks(SkillTarget target, int group, long now)
    {
        RoleCombatState? state = SkillTargetCombatState(target);
        return state is null ? 0 : state.Effects.Values.Where(effect =>
            effect.ExpiresAt > now && CombatEffectHelper.HasParent(state, effect) &&
            config.TryEntry("EffectsConfig", effect.Id, out JsonElement entry) &&
            CombatEffectHelper.Number(entry, "group", effect.Id) == group).Sum(effect => effect.Stacks);
    }

    /// <summary>读取锁内目标的战斗状态；角色缓存只用于读取，修改必须通过角色候选发布。</summary>
    /// <param name="target">本回调的权威目标。</param><returns>实体状态，无实体时为空。</returns>
    private RoleCombatState? SkillTargetCombatState(SkillTarget target) =>
        target.Monster?.Combat ?? target.Summon?.Combat ??
        (target.Session is ClientSession peer ? roles.Peek(peer).Combat : null);

    /// <summary>核对目标真实状态配置，不把任意伤害效果误当成冰冻或禁锢。</summary>
    /// <param name="target">权威目标。</param><param name="status">客户端StatusType编号。</param>
    /// <returns>指定状态当前有效时为真。</returns>
    private bool HasSkillTargetStatus(SkillTarget target, int status)
    {
        RoleCombatState? state = SkillTargetCombatState(target);
        long now = Environment.TickCount64;
        return state is not null && state.Effects.Values.Any(effect => effect.ExpiresAt > now &&
            CombatEffectHelper.HasParent(state, effect) &&
            config.TryEntry("EffectsConfig", effect.Id, out JsonElement entry) &&
            CombatEffectHelper.Number(entry, "type") == 4 &&
            entry.TryGetProperty("args", out JsonElement args) &&
            CombatEffectHelper.Number(args, "i", -1) == status);
    }

    /// <summary>取得目标三毒总层数，不将旧版施毒或其他职业的毒重复计数。</summary>
    /// <param name="target">权威目标。</param><param name="now">当前单调毫秒。</param>
    /// <returns>绿、紫、红三毒的有效总层数。</returns>
    private int SkillPoisonStacks(SkillTarget target, long now) =>
        SkillTargetCombatState(target) is RoleCombatState state ? SkillPoisonStacks(state, now) : 0;

    /// <summary>从独立效果快照计算三毒层数，供攻击者或受击者资格分别消费。</summary>
    /// <param name="state">对应实体的状态。</param><param name="now">当前单调毫秒。</param>
    /// <returns>有效三毒总层数。</returns>
    private static int SkillPoisonStacks(RoleCombatState state, long now) =>
        state.Effects.Values.Where(effect => effect.Id is 88050000 or 88060000 or 88100000 &&
            effect.ExpiresAt > now && CombatEffectHelper.HasParent(state, effect)).Sum(effect => effect.Stacks);

    /// <summary>后续段复验合法目标和同步视野，固定领域只检查既定区域，不追随目标移动。</summary>
    /// <param name="context">本段来源和区域快照。</param>
    /// <param name="entry">当前子技能配置。</param>
    /// <param name="target">当前目标。</param><returns>当前段仍可影响目标时为真。</returns>
    private bool IsSkillStageInRange(SkillContext context, JsonElement entry, SkillTarget target) =>
        context.FixedAreaCenter
            ? InsideSkillArea(context, entry, target, context.TargetX, context.TargetY)
            : IsInsideSkillView(context.Source.X, context.Source.Y, target.X, target.Y);

    /// <summary>校验移动中的目标仍在客户端同步视野内，不把后续段当成新的远程施法。</summary>
    /// <param name="sourceX">权威来源横坐标。</param><param name="sourceY">权威来源纵坐标。</param>
    /// <param name="targetX">权威目标横坐标。</param><param name="targetY">权威目标纵坐标。</param>
    /// <returns>目标仍在横向15格、纵向10格视野内时为真。</returns>
    private static bool IsInsideSkillView(int sourceX, int sourceY, int targetX, int targetY) =>
        Math.Abs((long)sourceX - targetX) <= SkillViewHorizontal &&
        Math.Abs((long)sourceY - targetY) <= SkillViewVertical;

    /// <summary>引爆后删除指定组及其附属效果，角色经候选重算发布，怪物与召唤沿各自实例重建。</summary>
    /// <param name="context">原施法快照。</param><param name="target">已锁定目标。</param>
    /// <param name="group">实际消费的效果组。</param><returns>移除和面板同步完成的任务。</returns>
    private async Task RemoveSkillEffectGroupAsync(SkillContext context, SkillTarget target, int group)
    {
        RoleCombatState? state = SkillTargetCombatState(target);
        if (state is null || !state.Effects.ContainsKey(group))
            return;
        int[] removed = state.Effects.Where(pair => pair.Key == group || pair.Value.ParentGroup == group)
            .Select(pair => pair.Value.Id).Distinct().ToArray();
        void Remove(RoleCombatState candidate)
        {
            // 以组和根依赖删除，不能误删同角色的其他充能或增益。
            foreach (int key in candidate.Effects.Where(pair =>
                         pair.Key == group || pair.Value.ParentGroup == group).Select(pair => pair.Key).ToArray())
                candidate.Effects.Remove(key);
        }
        if (target.Session is ClientSession peer)
        {
            // 更新前只读旧权威引用作为差分基线，发布新候选后旧对象保持未修改。
            RoleInfo before = roles.Peek(peer);
            RoleInfo after = roles.Update(peer, candidate =>
            {
                Remove(candidate.Combat);
                RoleAttrHelper.Recalculate(candidate, config);
            });
            await NotifyGameplayAsync(peer, before, after);
        }
        else
        {
            Remove(state);
            if (target.Monster is MonsterInfo monster)
            {
                monster.HasCombatEffects = state.Effects.Count > 0;
                await RebuildMonsterCombatHealthAsync(monster);
            }
            else if (target.Summon is SkillSummonInfo summon)
            {
                RebuildSkillSummonAttributes(summon);
                await RefreshSkillSummonSkillsAsync(summon);
                await BroadcastCombatAsync(context.Source, 0, 24, SkillSummonAttributeState(summon));
            }
        }
        foreach (int id in removed)
            await BroadcastCombatAsync(context.Source, 2, 3, RemoveCombatEffect(target.Handle, id));
    }

    /// <summary>额外施放创建独立脚本轮次，共享根事件和切割去重，不再次消费资源或技能冷却。</summary>
    /// <param name="owner">已经持账号门的原施法者。</param><param name="parent">原始施法实例。</param>
    /// <param name="context">真实命中目标和原始面板。</param><param name="peers">已锁场景成员。</param>
    /// <param name="depth">当前连锁深度。</param><returns>额外首段执行完成的任务。</returns>
    private async Task RepeatSkillRootAsync(ClientSession owner, SkillCastRuntime parent,
        SkillContext context, ClientSession[] peers, int depth)
    {
        int id = parent.Chain.RootSkillId;
        if (depth >= 8 || parent.Stopped || !CanExecuteSkillClosure(id, []))
            return;
        ISkillScript? script = SkillRegistry.Create(id, config);
        if (script is null)
            return;
        SkillContext repeat = RefreshSkillContext(parent.Context with
        {
            SkillId = id, TargetHandle = context.TargetHandle, IsRepeat = true
        }, roles.Peek(owner), peers, context.Now);
        SkillCastRuntime runtime = new()
        {
            Context = repeat, Chain = parent.Chain.CreateRepeat(), ComboStarted = true,
            CuttingTargets = parent.CuttingTargets, ExecutionTargets = parent.ExecutionTargets,
            RetainUntil = parent.RetainUntil
        };
        runtime.Chain.TryEnter(id, 0);
        runtime.Scripts.Add((script, repeat));
        owner.SkillExecutions.Add(runtime);
        await ExecuteSkillActionsAsync(owner, runtime, repeat, script.Start(repeat), peers, depth);
    }

    /// <summary>按客户端cast4策略选择本角色及所属召唤中绝对生命最低的合法友方。</summary>
    /// <param name="role">当前施法角色。</param><param name="entry">准确技能配置。</param>
    /// <param name="peers">已锁成员。</param><returns>合法友方句柄，均不存在时为零。</returns>
    private long SelectSkillFriendlyTarget(RoleInfo role, JsonElement entry, ClientSession[] peers)
    {
        List<SkillTarget> targets = [];
        SkillTarget? self = FindSkillTarget(role, EntityHandle(role), peers);
        if (self is not null)
            targets.Add(self);
        targets.AddRange(GetSkillSummons(role).Where(summon => summon.OwnerActorId == role.ActorId &&
                peers.Any(peer => ReferenceEquals(peer, summon.Owner) && IsCombatOwner(peer)))
            .Select(summon => new SkillTarget(summon.Handle, summon.X, summon.Y, Summon: summon)));
        int range = CombatEffectHelper.Number(SkillDescription(entry), "castRange", 1);
        return targets.Where(target => IsLegalSkillTarget(role, target, entry) &&
                Distance(role.X, role.Y, target.X, target.Y) <= range)
            .OrderBy(target => target.Summon?.Hp ??
                (target.Session is ClientSession peer ? roles.Peek(peer).Hp : decimal.MaxValue))
            .ThenBy(target => target.Handle).Select(target => target.Handle).FirstOrDefault();
    }

    /// <summary>原始主动成功出手后登记准确神话保护与全冷却刷新，吟唱中断不调用。</summary>
    /// <param name="owner">准确施法者。</param><param name="context">已成功开始的根上下文。</param>
    /// <returns>冷却同步完成的任务。</returns>
    private async Task CompleteSkillCastUiAsync(ClientSession owner, SkillContext context)
    {
        RoleInfo role = roles.Peek(owner);
        ApplySkillUiProtection(owner, context.SkillId,
            SkillUiRuleHelper.AfterCastProtection(role, config, context.SkillId), context.Now);
        if (SkillUiRuleHelper.ResetsCooldowns(role, config, context.SkillId))
            await ResetSkillUiCooldownsAsync(owner, context.Now);
    }
}
