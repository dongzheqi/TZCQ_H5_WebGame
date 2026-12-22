using System.Text.Json;

namespace WebGame.Server;

/// <summary>将技能脚本动作接入统一账号锁序、权威目标和现有保存结算。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>当前场景锁内的实体引用，仅在本次回调内有效。</summary>
    /// <param name="Handle">真实句柄。</param><param name="X">当前横坐标。</param>
    /// <param name="Y">当前纵坐标。</param><param name="Session">角色准确会话。</param>
    /// <param name="Monster">普通怪物引用。</param><param name="Summon">附属实体引用。</param>
    private sealed record SkillTarget(long Handle, int X, int Y, ClientSession? Session = null,
        MonsterInfo? Monster = null, SkillSummonInfo? Summon = null);

    /// <summary>先锁定场景参与账号快照，再进入战斗门；回调不得增加账号锁。</summary>
    /// <param name="session">准确施法者。</param><param name="action">已持全部参与账号门及场景门的操作。</param>
    /// <returns>操作与反向释放完成的任务。</returns>
    private async Task WithSkillSceneAsync(ClientSession session, Func<RoleInfo, ClientSession[], Task> action)
    {
        if (!IsCombatOwner(session))
            return;
        // 场景归属只读，不复制整份角色。
        RoleInfo before = roles.Peek(session);
        long ownerId = SceneOwnerActorId(before);
        // 只锁定当前仍有效且同场景的参与者，减少无关或已冻结会话的账号门占用；施法者本身始终参与加锁。
        ClientSession[] participants = SceneGroup(before.InstanceId, before.MapId, ownerId).Members.Values
            .Append(session)
            .Where(value => ReferenceEquals(value, session) ||
                IsCombatOwner(value) && value.SceneKey == session.SceneKey)
            .DistinctBy(value => value.AccountId).OrderBy(value => value.AccountId).ToArray();
        List<SemaphoreSlim> held = [];
        try
        {
            // 统一升序也适用于群攻和召唤；入场后新增成员留到下次回调，不临时扩大锁集合。
            foreach (ClientSession participant in participants)
            {
                SemaphoreSlim gate = AccountGate(participant.AccountId);
                await gate.WaitAsync(session.InputStop.Token);
                held.Add(gate);
            }
            if (!IsCombatOwner(session))
                return;
            // 仅对比场景归属，不复制整份角色。
            RoleInfo role = roles.Peek(session);
            if (role.InstanceId != before.InstanceId || role.MapId != before.MapId ||
                SceneOwnerActorId(role) != ownerId)
                return;
            SemaphoreSlim scene = CombatGate(role.InstanceId, role.MapId, SceneOwnerActorId(role));
            await scene.WaitAsync(session.InputStop.Token);
            try
            {
                if (!IsCombatOwner(session))
                    return;
                ClientSession[] valid = participants.Where(value => IsCombatOwner(value) &&
                    value.SceneKey == session.SceneKey).ToArray();
                foreach (ClientSession participant in valid)
                    AdvanceMovement(participant);
                // 回调内统一只读权威引用，修改必须走发布或原地推进接口，避免每次锁场景都深拷贝角色。
                role = roles.Peek(session);
                EnsureMonsters(role.InstanceId, role.MapId, ownerId);
                await action(role, valid);
            }
            finally { scene.Release(); }
        }
        finally
        {
            for (int index = held.Count - 1; index >= 0; index--)
                held[index].Release();
            // 场景及账号门均已释放，再发送已确认的长城实体与复生提醒快照。
            await FlushSwordWallEventsAsync();
        }
    }

    /// <summary>验证真实技能及所有附加机制，未实现的依赖不能因主伤害可执行就放行。</summary>
    /// <param name="id">准确技能编号。</param><param name="path">当前递归路径。</param>
    /// <returns>整棵执行依赖均支持时为真。</returns>
    private bool CanExecuteSkillClosure(int id, HashSet<int> path)
    {
        // 星盘能力完整实现于统一伤害公式，不能再验证并执行原JSON的镜像目标Buff。
        if (AstrolabeHelper.IsCombatSkill(id))
            return config.TryEntry("SkillsConfig", id, out _);
        // 横扫只注册能力；自身的范围、命石与伤害统一由专属命中钩子执行。
        if (SweepSkillHelper.IsSkill(id))
            return SweepSkillHelper.ValidateSkill(config, id);
        // 原石的UI规则由专用执行器消费，不能按陈旧通用效果模板误拒绝或空放。
        if (ThanosSkillHelper.IsSkill(id))
            return ThanosSkillHelper.ValidateSkillClosure(config, id);
        if (CelestialDharmakayaCombatHelper.IsSkill(config, id))
            return CelestialDharmakayaCombatHelper.ValidateSkillClosure(config, id);
        if (AscensionRoadSkillHelper.IsSpecialSkill(config, id))
            return AscensionRoadSkillHelper.ValidateSkillClosure(config, id);
        if (path.Count >= 8 || !path.Add(id) || !SkillRegistry.CanCreate(id, config) ||
            !config.TryEntry("SkillsConfig", id, out JsonElement entry))
            return false;
        if (!HasSupportedSkillCost(entry))
            return false;
        if (!SkillRevHelper.IsSupported(entry))
            return false;
        foreach (string name in new[] { "selfEff", "tarEff", "otarEff" })
        {
            if (!entry.TryGetProperty(name, out JsonElement effects))
                continue;
            if (effects.ValueKind != JsonValueKind.Array ||
                effects.EnumerateArray().Any(effect => !CanExecuteSkillEffect(effect.GetInt32(), [])))
                return false;
        }
        foreach (string field in new[] { "otherSkills", "passsiveSkills" })
            if (entry.TryGetProperty(field, out JsonElement children))
                foreach (JsonElement child in children.EnumerateArray())
                    if (!CanExecuteSkillClosure(child.GetInt32(), new(path)))
                        return false;
        return true;
    }

    /// <summary>把产生真实附属实体的效果与普通Buff能力统一纳入预检。</summary>
    /// <param name="id">准确效果号。</param><param name="path">联合效果递归路径。</param>
    /// <returns>具有实际执行器时为真。</returns>
    private bool CanExecuteSkillEffect(int id, HashSet<int> path)
    {
        if (path.Count >= 8 || !path.Add(id) ||
            !config.TryEntry("EffectsConfig", id, out JsonElement effect))
            return false;
        int type = CombatEffectHelper.Number(effect, "type");
        if (type is 7 or 13 or 19)
            return CanExecuteSkillField(id);
        if (type == 5)
        {
            JsonElement args = effect.GetProperty("args");
            return CanCreateSkillSummonTemplate(CombatEffectHelper.Number(args, "b"));
        }
        return IsSupportedEffect(id);
    }

    /// <summary>识别客户端明确声明的生命、魔法绝对值与比例消耗。</summary>
    /// <param name="entry">SkillsConfig项。</param><returns>可完整扣除时为真。</returns>
    private static bool HasSupportedSkillCost(JsonElement entry) =>
        !entry.TryGetProperty("castCost", out JsonElement cost) ||
        cost.ValueKind == JsonValueKind.Object && CombatEffectHelper.Value(cost, "value") >= 0 &&
        (CombatEffectHelper.Value(cost, "value") == 0 ||
            CombatEffectHelper.Number(cost, "type") is >= 1 and <= 4);

    /// <summary>在目标和落点验证后，保存施法消耗并创建独立脚本实例。</summary>
    /// <param name="session">当前准确会话。</param><param name="skill">已学习主动技能。</param>
    /// <param name="targetHandle">请求目标。</param><param name="sourceX">请求出手横坐标。</param>
    /// <param name="sourceY">请求出手纵坐标。</param><param name="x">请求目标或中心横坐标。</param>
    /// <param name="y">请求中心纵坐标。</param><returns>本次初始动作执行完成的任务。</returns>
    private async Task StartSkillExecutionAsync(ClientSession session, int skill, long targetHandle,
        int sourceX, int sourceY, int x, int y)
    {
        await WithSkillSceneAsync(session, async (role, peers) =>
        {
                JsonElement entry = GetExecutableSkill(role, skill);
                // 天劫禁移动同样覆盖冲锋、瞬移和击退入口，必须在消费资源和冷却前拒绝。
                if (MainlandTrialIsActive(session) && CombatEffectHelper.Number(entry, "teleport") != 0)
                    throw new GameplayException("渡劫期间不能使用位移技能。");
                if (session.SkillExecutions.Any(value => value.ChantEndsAt > 0 && !value.Stopped))
                    throw new GameplayException("吟唱期间不能施放其他技能。");
                if (!CanRoleUseSkill(role, entry))
                    throw new GameplayException("角色当前不能使用该技能。");
                // 道士宝宝仍存活时忽略重复召唤，避免客户端300ms自动重放顶替宝宝并打断移动。
                if (role.Job == 3 && HasLiveFollowingSkillSummon(session, skill))
                    return;
                int castType = CombatEffectHelper.Number(entry, "castType", 2);
                bool aroundSelf = castType == 3 && CombatEffectHelper.Number(entry, "targetType", 2) == 2;
                if (castType is 3 or 9)
                    targetHandle = EntityHandle(role);
                if (castType == 4)
                    targetHandle = SelectSkillFriendlyTarget(role, entry, peers);
                SkillTarget? target = FindSkillTarget(role, targetHandle, peers);
                if (aroundSelf)
                {
                    target = null;
                    (x, y) = (role.X, role.Y);
                }
                if (target is null && castType != 6 && !aroundSelf)
                {
                    if (monsters.TryGetValue((role.InstanceId, role.MapId, SceneOwnerActorId(role)),
                            out List<MonsterInfo>? sceneMonsters))
                    {
                        MonsterInfo? unavailable = sceneMonsters.FirstOrDefault(value => value.Handle == targetHandle);
                        if (unavailable is not null)
                        {
                            if (unavailable.Reserved || unavailable.Hp <= 0)
                            {
                                // 目标已进入死亡结算时及时回收客户端残留目标，避免自动连发继续堆积。
                                using GameByteWriter removed = new();
                                removed.Double(targetHandle);
                                await SendAsync(session, 0, 10, removed.ToArray());
                            }
                        }
                    }
                    return;
                }
                if (target is not null && !IsLegalSkillTarget(role, target, entry))
                    throw new GameplayException("目标不符合技能阵营、安全区或实体规则。");
                // 优先用当前权威位置判定；只有目标已移动出施法距离时才用请求坐标恢复原始合法命中。
                int castRange = CombatEffectHelper.Number(SkillDescription(entry), "castRange", 1);
                if (target is not null)
                {
                    // 目标必须仍处于本场景视野；移动或排队期间的小幅位移不构成闪避。
                    if (!IsInsideSkillView(role.X, role.Y, target.X, target.Y))
                        return;
                    bool targetInRange = Distance(role.X, role.Y, target.X, target.Y) <= castRange;
                    bool requestProvesInRange = config.IsWalkable(role.InstanceId, role.MapId, sourceX, sourceY) &&
                        IsInsideSkillView(role.X, role.Y, sourceX, sourceY) &&
                        config.IsWalkable(role.InstanceId, role.MapId, x, y) &&
                        Distance(sourceX, sourceY, x, y) <= castRange;
                    if (!targetInRange && !requestProvesInRange)
                        return;
                    (x, y) = (target.X, target.Y);
                }
                else if (!aroundSelf && (!config.IsWalkable(role.InstanceId, role.MapId, sourceX, sourceY) ||
                    !IsInsideSkillView(role.X, role.Y, sourceX, sourceY) ||
                    !config.IsWalkable(role.InstanceId, role.MapId, x, y) ||
                    Distance(sourceX, sourceY, x, y) > castRange))
                    return;
                // 位移落点必须先验证；无落点时不消耗冷却或资源。
                int teleport = CombatEffectHelper.Number(entry, "teleport");
                if (teleport is 4 or 9)
                {
                    if (skill == 83110000 && SkillUiRuleHelper.Has(role, config, 13, 1, 1))
                        FindSkillPullPosition(role, target!, peers);
                    else
                    {
                        (int landingX, int landingY) = FindSkillTeleportPosition(role, x, y, peers);
                        if (teleport == 4 && !MapHelper.CanMove(config.GetMap(role.InstanceId, role.MapId),
                                role.X, role.Y, landingX, landingY))
                            throw new GameplayException("突进路径受到阻挡。");
                    }
                }
                if (teleport is 6 or 7 && !IsEmptySkillPosition(role, EntityHandle(role), x, y, peers))
                    throw new GameplayException("技能位移落点不可通行或已被占用。");
                if (teleport == 6 && !MapHelper.CanMove(config.GetMap(role.InstanceId, role.MapId),
                        role.X, role.Y, x, y))
                    throw new GameplayException("冲锋路径受到阻挡。");
                long now = Environment.TickCount64;
                if (!CanConsumeSkillCooldown(role, entry, skill, now))
                    return;
                role = await ConsumeSkillCostAsync(session, role, entry);
                if (!TryUseCombatCooldown(session, role, entry, SkillDescription(entry), skill, now, peers))
                    return;
                // 施法打断移动前先结算已广播路径，保证权威坐标与客户端继续走完的落点一致。
                CompleteMovement(session);
                // 施法上下文直接引用权威缓存，技能脚本读取实时角色数据，不再复制整角色。
                role = roles.Peek(session);
                SkillContext context = MakeSkillContext(role, skill, EntityHandle(role), targetHandle, x, y, now, target);
                ISkillScript script = SkillRegistry.Create(skill, config)!;
                SkillCastRuntime runtime = new()
                {
                    Context = context, Chain = new SkillExecution(skill),
                    RetainUntil = Math.Max(now + 100, roles.Peek(session).SkillCooldownEnds.GetValueOrDefault(skill / 1000))
                };
                runtime.Chain.TryEnter(skill, 0);
                runtime.Scripts.Add((script, context));
                session.SkillExecutions.Add(runtime);
                int chant = CombatEffectHelper.Number(SkillDescription(entry), "chantTime");
                if (chant > 0)
                {
                    // 吟唱动作留给角色实例时钟，到期前不能造成伤害或施加效果。
                    runtime.ChantEndsAt = checked(now + chant);
                    runtime.ChantPosition = (role.X, role.Y);
                    runtime.RetainUntil = Math.Max(runtime.RetainUntil, runtime.ChantEndsAt + 100);
                    await SendSkillChantStateAsync(context, 1);
                }
                else
                {
                    await CompleteSkillCastUiAsync(session, context);
                    await StartOriginalSkillScriptAsync(session, runtime, context, script, peers);
                }
            });
    }

    /// <summary>原始出手消费心灵剩余次数；落空也保留已经支付的成本与冷却，不执行任何技能动作。</summary>
    /// <param name="owner">持账号门及场景门的来源。</param><param name="runtime">本次根施法。</param>
    /// <param name="context">吟唱完成后的施法快照。</param><param name="script">尚未开始的根脚本。</param>
    /// <param name="peers">已锁定参与者。</param><returns>落空表现或根脚本动作完成。</returns>
    private async Task StartOriginalSkillScriptAsync(ClientSession owner, SkillCastRuntime runtime,
        SkillContext context, ISkillScript script, ClientSession[] peers)
    {
        JsonElement entry = config.Entry("SkillsConfig", context.SkillId);
        int cast = CombatEffectHelper.Number(entry, "castType", 2);
        bool hostile = cast is 2 or 6 or 8 ||
            cast == 3 && CombatEffectHelper.Number(entry, "targetType", 2) == 2;
        if (hostile && await ConsumeThanosMindHitAsync(owner, runtime, context, peers))
        {
            await BroadcastCombatAsync(context.Source, 2, 1, SkillResult(context.SourceHandle,
                context.TargetHandle, context.SkillId, context.TargetX, context.TargetY, []));
            StopSkillRuntime(runtime, context.Now);
            return;
        }
        await ExecuteSkillActionsAsync(owner, runtime, context, script.Start(context), peers, 0);
    }

    /// <summary>创建脚本只读上下文；调用方必须传入独立施法快照，避免每次施法重复克隆整份角色。</summary>
    /// <param name="source">调用方已克隆的施法快照。</param><param name="skill">技能号。</param>
    /// <param name="sourceHandle">来源实体。</param><param name="targetHandle">目标实体。</param>
    /// <param name="x">目标横坐标。</param><param name="y">目标纵坐标。</param>
    /// <param name="now">当前毫秒。</param><param name="target">本次目标。</param>
    /// <param name="learnedSkillIds">已计算的技能池；为空时从快照计算。</param>
    /// <returns>独立上下文。</returns>
    private SkillContext MakeSkillContext(RoleInfo source, int skill, long sourceHandle, long targetHandle,
        int x, int y, long now, SkillTarget? target, IReadOnlySet<int>? learnedSkillIds = null) =>
        new(config, source, skill, sourceHandle, targetHandle, x, y, now,
            learnedSkillIds ?? SkillHelper.AllSkillIdSet(source, config))
    {
        TargetEffects = SnapshotSkillTargetEffects(target, now),
        FlyingSwordCount = FlyingSwordHelper.SwordCount(source),
        OwnedSummonCount = accounts.TryGetValue(source.AccountId, out ClientSession? owner)
            ? CountOwnedSkillSummons(owner) : 0,
        MovementMilliseconds = accounts.TryGetValue(source.AccountId, out ClientSession? moving) &&
            moving.ContinuousMoveStartedAt > 0 && now <= moving.ContinuousMoveEndsAt + 100
                ? (int)Math.Min(int.MaxValue, Math.Max(0,
                    Math.Min(now, moving.ContinuousMoveEndsAt) - moving.ContinuousMoveStartedAt)) : 0
    };

    /// <summary>读取当前目标自己的效果集合，返回空集合代表无有效实体。</summary>
    /// <param name="target">锁内目标引用。</param><returns>本次回调内使用的效果。</returns>
    private IEnumerable<CombatEffectInfo> TargetSkillEffects(SkillTarget? target) =>
        target?.Monster is MonsterInfo monster ? monster.Combat.Effects.Values :
        target?.Session is ClientSession peer ? roles.Peek(peer).Combat.Effects.Values :
        target?.Summon is SkillSummonInfo summon ? summon.Combat.Effects.Values : [];

    /// <summary>同时保留效果编号与配置组别，神话替换效果仍满足读取原组的子技能条件。</summary>
    /// <param name="target">本次锁内目标。</param><param name="now">当前截止时间。</param>
    /// <returns>编号和组别映射到最大有效层数，别名不重复累计。</returns>
    private IReadOnlyDictionary<int, int> SnapshotSkillTargetEffects(SkillTarget? target, long now)
    {
        Dictionary<int, int> result = [];
        foreach (CombatEffectInfo effect in TargetSkillEffects(target).Where(value => value.ExpiresAt > now))
        {
            result[effect.Id] = Math.Max(result.GetValueOrDefault(effect.Id), effect.Stacks);
            if (config.TryEntry("EffectsConfig", effect.Id, out JsonElement entry))
            {
                int group = CombatEffectHelper.Number(entry, "group", effect.Id);
                result[group] = Math.Max(result.GetValueOrDefault(group), effect.Stacks);
            }
        }
        return result;
    }

    /// <summary>按准确场景和已锁定参与者解析实体，不跨图寻找客户端伪造句柄。</summary>
    /// <param name="source">确定场景归属。</param><param name="handle">目标句柄。</param>
    /// <param name="peers">本次已锁定的准确会话。</param><returns>存活实体或空。</returns>
    private SkillTarget? FindSkillTarget(RoleInfo source, long handle, ClientSession[] peers)
    {
        foreach (ClientSession peer in peers)
        {
            // 参与者账号门已锁定，只读权威引用即可解析目标，不再逐个深拷贝。
            RoleInfo role = roles.Peek(peer);
            if (EntityHandle(role) == handle && role.Hp > 0 && role.InstanceId == source.InstanceId &&
                role.MapId == source.MapId &&
                SceneOwnerActorId(role) == SceneOwnerActorId(source))
                return new(handle, role.X, role.Y, Session: peer);
        }
        if (monsters.TryGetValue((source.InstanceId, source.MapId, SceneOwnerActorId(source)), out List<MonsterInfo>? list))
        {
            MonsterInfo? monster = list.FirstOrDefault(value => value.Handle == handle &&
                value.Hp > 0 && !value.Reserved);
            if (monster is not null)
                return new(handle, monster.Spawn.X, monster.Spawn.Y, Monster: monster);
        }
        if (TryGetSkillSummon(handle, out SkillSummonInfo? summon) && summon is not null &&
            summon.Hp > 0 && summon.InstanceId == source.InstanceId && summon.SceneId == source.MapId &&
            summon.SceneOwnerActorId == SceneOwnerActorId(source) &&
            peers.Any(peer => ReferenceEquals(peer, summon.Owner) && IsCombatOwner(peer) &&
                peer.ActorId == summon.OwnerActorId))
            return new(handle, summon.X, summon.Y, Summon: summon);
        return null;
    }

    /// <summary>统一校验敌友、安全区和配置目标分类。</summary>
    /// <param name="source">施法者。</param><param name="target">锁内真实目标。</param>
    /// <param name="entry">准确技能配置。</param><returns>可以影响此目标时为真。</returns>
    private bool IsLegalSkillTarget(RoleInfo source, SkillTarget target, JsonElement entry, long sourceHandle = 0)
    {
        bool owned = target.Session?.ActorId == source.ActorId || target.Summon?.OwnerActorId == source.ActorId;
        int cast = CombatEffectHelper.Number(entry, "castType", 2);
        // 向自身周围施放的敌对范围技能，cast3只决定中心，targetType仍决定敌友。
        int type = CombatEffectHelper.Number(entry, "targetType", 2);
        bool friend = cast is 1 or 4 or 5 or 7 or 9 || cast == 3 && type is 1 or 13 or 15 or 20;
        if (StrongerPkMechanicsHelper.IsHeavenThunder(CombatEffectHelper.Number(entry, "id")))
            friend = false;
        if (friend != owned)
            return false;
        if (cast == 3 && friend && target.Handle != (sourceHandle == 0 ? EntityHandle(source) : sourceHandle) ||
            cast == 7 && target.Summon is null || cast == 8 && (owned || target.Summon is null))
            return false;
        if (type == 21 && target.Session is null || type == 22 && target.Monster is null ||
            type == 11 && target.Summon is null || type == 10 && target.Summon is not null ||
            type is 8 or 18 && (!owned || target.Summon is null))
            return false;
        if (!friend && target.Session is ClientSession peer)
            return CanAttackPlayer(source, roles.Peek(peer));
        if (!friend && target.Summon is SkillSummonInfo summon)
        {
            RoleInfo? owner = roles.Find(summon.OwnerActorId);
            return owner is not null && CanAttackPlayer(source, owner);
        }
        return true;
    }

    /// <summary>公共禁控和技能沉默豁免的统一入口。</summary>
    /// <param name="role">当前角色。</param><param name="entry">技能配置。</param>
    /// <returns>角色存活且未受到本技能不可豁免控制时为真。</returns>
    private bool CanRoleUseSkill(RoleInfo role, JsonElement entry) =>
        role.Hp > 0 && CombatEffectHelper.CanCastSkill(role, config, CombatEffectHelper.Number(entry, "id")) &&
        CelestialDharmakayaCombatHelper.CanCast(role, config,
            CombatEffectHelper.Number(entry, "id"), Environment.TickCount64) &&
        (CombatEffectHelper.Number(entry, "ignoreSilent") == 1 ||
            !CombatEffectHelper.HasStatus(role, config, 19));

    /// <summary>纯验证冷却，资源提交失败时不能提前写入截止时间。</summary>
    /// <param name="role">当前快照。</param><param name="entry">技能配置。</param>
    /// <param name="skill">准确编号。</param><param name="now">单调毫秒。</param>
    /// <returns>两种冷却均允许施法时为真。</returns>
    private static bool CanConsumeSkillCooldown(RoleInfo role, JsonElement entry, int skill, long now) =>
        role.SkillCooldownEnds.GetValueOrDefault(skill / 1000) <= now &&
        (CombatEffectHelper.Number(entry, "noPublicCD") == 1 || role.PublicAttackCooldownEnd <= now);

    /// <summary>在同一角色候选保存生命和魔法消耗；比例单位使用明确登记的本地万分比规则。</summary>
    /// <param name="session">持账号门的准确来源。</param><param name="role">当前角色。</param>
    /// <param name="entry">技能配置。</param><returns>成本提交后的快照；免费技能不触发存档。</returns>
    private async Task<RoleInfo> ConsumeSkillCostAsync(ClientSession session, RoleInfo role, JsonElement entry)
    {
        if (!entry.TryGetProperty("castCost", out JsonElement cost))
            return role;
        double value = CombatEffectHelper.Value(cost, "value");
        if (value == 0)
            return role;
        int type = CombatEffectHelper.Number(cost, "type");
        // 百分比成本保留decimal到资源充足校验之后，避免高血蓝强转int溢出或过早裁剪。
        decimal amount = decimal.Ceiling(type switch
        {
            1 or 3 => (decimal)value,
            2 => role.HpMax * (decimal)value / 10000m,
            4 => role.MpMax * (decimal)value / 10000m,
            _ => throw new GameplayException("技能消耗所依赖的资源系统尚未接通。")
        });
        if (type is 1 or 2 ? role.Hp <= amount : role.Mp < amount)
            throw new GameplayException("生命或魔法不足，无法使用技能。");
        // 技能消耗只在内存扣减并立即下发属性差分，由周期存档统一写回。
        RoleInfo before = roles.Peek(session);
        RoleInfo after = ApplyVitalMemoryProgress(session, candidate =>
        {
            // 生命消耗同步属性镜像，客户端才能收到0/8与0/24。
            if (type is 1 or 2)
            {
                candidate.Hp -= (long)amount;
                candidate.Game.Attributes[0] = candidate.Hp;
            }
            else
            {
                candidate.Mp -= (long)amount;
                candidate.Game.Attributes[1] = candidate.Mp;
            }
        });
        await NotifyCombatVitalAsync(session, before, after);
        return after;
    }

    /// <summary>由玩家自己的100ms时钟推进本会话脚本，每个脚本每次回调至多执行一段。</summary>
    /// <param name="session">准确在线会话。</param><returns>到期脚本和被动状态检查完成的任务。</returns>
    private Task AdvanceSkillExecutionsAsync(ClientSession session)
    {
        // 没有在途脚本且未受恐惧控制时直接完成，避免每100ms空取整个场景的全部账号门。
        if (session.SkillExecutions.Count == 0 &&
            roles.Read(session.ActorId, role => CanAdvanceSkillFear(role.Combat, Environment.TickCount64)) != true)
            return Task.CompletedTask;
        return AdvanceSkillExecutionsOwnedAsync(session);
    }

    /// <summary>在统一账号门与场景门内推进本会话脚本，每个脚本每次回调至多执行一段。</summary>
    /// <param name="session">准确在线会话。</param><returns>到期脚本和被动状态检查完成的任务。</returns>
    private Task AdvanceSkillExecutionsOwnedAsync(ClientSession session) => WithSkillSceneAsync(session, async (role, peers) =>
    {
        long now = Environment.TickCount64;
        // 恐惧由玩家自己的回调推进，先发布真实位置再刷新本轮脚本上下文。
        // 恐惧结算后只读权威引用，脚本循环不再复制整份角色。
        await AdvanceRoleSkillFearOwnedAsync(session, role, peers, now);
        role = roles.Peek(session);
        foreach (SkillCastRuntime runtime in session.SkillExecutions.ToArray())
        {
            if (role.Hp <= 0 || runtime.Context.Source.MapId != role.MapId ||
                runtime.Context.Source.InstanceId != role.InstanceId || runtime.Stopped)
            {
                if (runtime.ChantEndsAt > 0)
                    await SendSkillChantStateAsync(runtime.Context, 2);
                StopSkillRuntime(runtime, now);
                session.SkillExecutions.Remove(runtime);
                continue;
            }
            if (runtime.ChantEndsAt > 0)
            {
                await AdvanceSkillChantOwnedAsync(session, runtime, role, peers, now);
                continue;
            }
            foreach ((ISkillScript script, SkillContext original) in runtime.Scripts.ToArray())
            {
                if (script.IsFinished)
                    continue;
                SkillContext current = RefreshSkillContext(original, role, peers, now);
                await ExecuteSkillActionsAsync(session, runtime, current, script.Tick(current), peers, 0);
            }
            if (now >= runtime.RetainUntil && runtime.Scripts.All(value => value.Script.IsFinished))
            {
                StopSkillRuntime(runtime, now);
                session.SkillExecutions.Remove(runtime);
            }
        }
        // 字段推进可能发布新角色，判定存活使用最新权威引用。
        if (roles.Peek(session).Hp <= 0)
            return;
        await AdvanceRoleSkillFieldsOwnedAsync(session, roles.Peek(session), peers, now);
        await AdvanceAscensionRoadSkillsOwnedAsync(session, roles.Peek(session), peers, now);
        await AdvanceFlyingSwordsOwnedAsync(session, peers, now);
        // 被动检查上下文直接读取当前权威角色，避免每次100ms时钟深拷贝整角色。
        RoleInfo latest = roles.Peek(session);
        SkillContext state = MakeSkillContext(latest, 10001, EntityHandle(latest),
            EntityHandle(latest), latest.X, latest.Y, now, FindSkillTarget(latest, EntityHandle(latest), peers));
        SkillCastRuntime passive = new() { Context = state, Chain = new SkillExecution(0), RetainUntil = now };
        await TriggerSkillPassivesAsync(session, passive, state,
            new SkillEvent(SkillEventKind.StateCheck, 0, EntityHandle(latest)), peers, 0);
        if (passive.Scripts.Any(value => !value.Script.IsFinished))
            session.SkillExecutions.Add(passive);
    });

    /// <summary>刷新技能上下文：角色来源读取实时权威缓存，召唤和地物来源保留独立视图。</summary>
    /// <param name="original">原施法上下文。</param><param name="role">当前角色。</param>
    /// <param name="peers">已锁参与者。</param><param name="now">本次毫秒。</param>
    /// <returns>来源与目标均为当前值的上下文。</returns>
    private SkillContext RefreshSkillContext(SkillContext original, RoleInfo role, ClientSession[] peers, long now)
    {
        RoleInfo snapshot;
        if (TryGetSkillSummon(original.SourceHandle, out SkillSummonInfo? summon) && summon is not null)
        {
            snapshot = original.Source.ShallowClone();
            snapshot.X = summon.X;
            snapshot.Y = summon.Y;
            snapshot.Hp = (long)Math.Min(BagHelper.MaximumExactInteger, summon.Hp);
            snapshot.Combat = summon.Combat.Clone();
        }
        else if (TryGetSkillFieldSource(original.SourceHandle, out RoleInfo? fieldSource) && fieldSource is not null)
        {
            snapshot = original.Source.ShallowClone();
            snapshot.X = fieldSource.X;
            snapshot.Y = fieldSource.Y;
        }
        else if (original.SourceHandle == EntityHandle(role))
        {
            // 角色来源直接浅克隆最新权威对象，读写实时缓存，不再复制整角色。
            snapshot = role.ShallowClone();
            snapshot.Combat = role.Combat.Clone();
        }
        else
        {
            snapshot = original.Source.ShallowClone();
            snapshot.X = role.X;
            snapshot.Y = role.Y;
            snapshot.Hp = role.Hp;
            snapshot.Combat = role.Combat.Clone();
        }
        SkillTarget? target = FindSkillTarget(role, original.TargetHandle, peers);
        // 技能池复用权威对象缓存，避免为每个动作快照重复计算全部来源。
        IReadOnlySet<int> learned = summon is not null ? summon.LearnedSkills :
            SkillHelper.AllSkillIdSet(role, config);
        return MakeSkillContext(snapshot, original.SkillId, original.SourceHandle, original.TargetHandle,
            target?.X ?? original.TargetX, target?.Y ?? original.TargetY, now, target, learned) with
        {
            OwnedSummonCount = summon is not null ? 0 : CountOwnedSkillSummons(accounts[role.AccountId]),
            FixedAreaCenter = original.FixedAreaCenter,
            IsRepeat = original.IsRepeat,
            TargetX = original.FixedAreaCenter ? original.TargetX : target?.X ?? original.TargetX,
            TargetY = original.FixedAreaCenter ? original.TargetY : target?.Y ?? original.TargetY
        };
    }

    /// <summary>顺序执行脚本产出的动作，递归链不创建额外计时器。</summary>
    /// <param name="owner">施法准确会话。</param><param name="runtime">本次根实例。</param>
    /// <param name="context">当前动作上下文。</param><param name="actions">有序动作。</param>
    /// <param name="peers">已锁场景参与者。</param><param name="depth">连锁深度。</param>
    /// <returns>本批动作执行完成的任务。</returns>
    private async Task ExecuteSkillActionsAsync(ClientSession owner, SkillCastRuntime runtime, SkillContext context,
        IReadOnlyList<SkillAction> actions, ClientSession[] peers, int depth)
    {
        if (runtime.Stopped || depth >= 8)
            return;
        foreach (SkillAction action in actions)
        {
            // 每个动作前只检查存活和当前事实，使用只读引用避免每个动作复制整份角色。
            if (runtime.Stopped || roles.Peek(owner).Hp <= 0)
                break;
            context = RefreshSkillContext(context, roles.Peek(owner), peers, Environment.TickCount64);
            await ResolveSkillActionAsync(owner, runtime, context, action, peers, depth);
        }
    }

    /// <summary>将一个脚本动作映射为真实位移、效果、实体或统一伤害结算。</summary>
    /// <param name="owner">已持账号门的主人会话。</param><param name="runtime">根施法实例。</param>
    /// <param name="context">当前来源快照。</param><param name="action">待执行动作。</param>
    /// <param name="peers">全部已锁参与者。</param><param name="depth">连锁深度。</param>
    /// <returns>权威状态变更和通知完成的任务。</returns>
    private async Task ResolveSkillActionAsync(ClientSession owner, SkillCastRuntime runtime, SkillContext context,
        SkillAction action, ClientSession[] peers, int depth)
    {
        if (depth >= 8 || runtime.Stopped)
            return;
        long targetHandle = action.TargetHandle == 0 ? context.TargetHandle : action.TargetHandle;
        SkillTarget? target = FindSkillTarget(context.Source, targetHandle, peers);
        switch (action.Kind)
        {
            case SkillActionKind.CastSkill:
                await StartChildSkillAsync(owner, runtime, context with
                { TargetX = action.X, TargetY = action.Y }, action.SkillId, targetHandle, peers, depth + 1);
                break;
            case SkillActionKind.ResetCooldown:
                if (TryGetSkillSummon(context.SourceHandle, out SkillSummonInfo? castingSummon) &&
                    castingSummon is not null)
                    castingSummon.Cooldowns.Remove(action.SkillId / 1000);
                else
                    roles.Update(owner, candidate => candidate.SkillCooldownEnds.Remove(action.SkillId / 1000));
                using (GameByteWriter writer = new())
                {
                    writer.Double(context.SourceHandle); writer.Int(action.SkillId); writer.Int(0);
                    await BroadcastCombatAsync(context.Source, 2, 57, writer.ToArray());
                }
                break;
            case SkillActionKind.Teleport:
                await ApplySkillTeleportAsync(owner, context, action, target, peers);
                break;
            case SkillActionKind.Summon:
                // 附属实体不得沿主人技能池递归创建更多召唤。
                if (context.SourceHandle == EntityHandle(context.Source))
                    await CreateSkillSummonsAsync(owner, context.Source,
                        action with { SkillId = context.SkillId }, peers);
                break;
            case SkillActionKind.ApplyEffect:
                if (target is not null)
                    await ApplySkillEffectAsync(owner, context, target, action.EffectId, peers, depth);
                break;
            case SkillActionKind.ResolveSkill:
                await ResolveAtomicSkillAsync(owner, runtime, context, action, peers, depth);
                break;
            case SkillActionKind.AttractMonsters:
                await AttractThanosMonstersAsync(owner, context, peers);
                break;
            case SkillActionKind.SoulDrain:
                await DrainThanosSoulAsync(owner, context, action, peers, depth);
                break;
            case SkillActionKind.SacrificeSummon:
                // 献祭只读取主人当前召唤集合，不修改角色快照。
                if (!await SacrificeSkillSummonAsync(owner, roles.Peek(owner)))
                    StopSkillRuntime(runtime, context.Now);
                break;
            case SkillActionKind.Heal:
                if (target?.Summon is SkillSummonInfo healedSummon)
                {
                    decimal beforeHp = healedSummon.Hp;
                    decimal recovery = Math.Max(action.RecoveryMinimum,
                        decimal.Floor(healedSummon.HpMax * (decimal)action.RecoveryRate) + action.RecoveryAmount);
                    healedSummon.Hp = Math.Min(healedSummon.HpMax, beforeHp + recovery);
                    healedSummon.Snapshot.Hp = (long)Math.Min(BagHelper.MaximumExactInteger, healedSummon.Hp);
                    runtime.PreventedDeath |= action.RecoveryMinimum > 0 && healedSummon.Hp > 0;
                    await BroadcastCombatAsync(context.Source, 0, 32, BloodResult(target.Handle,
                        context.SourceHandle, beforeHp - healedSummon.Hp, context.SkillId, 131072));
                    await BroadcastCombatAsync(context.Source, 0, 24, SkillSummonAttributeState(healedSummon));
                }
                else if (target?.Session is ClientSession healed)
                {
                    if (MainlandTrialIsActive(healed))
                        break;
                    RoleInfo before = roles.Peek(healed);
                    long beforeHp = before.Hp;
                    long amount = (long)Math.Min(BagHelper.MaximumExactInteger, Math.Max(action.RecoveryMinimum,
                        decimal.Floor((decimal)before.HpMax * (decimal)action.RecoveryRate) + action.RecoveryAmount));
                    // 普通治疗只改生命，原地推进并下发轻量属性包，避免整角色克隆和全模块差分。
                    if (action.RecoveryMinimum <= 0)
                    {
                        RoleInfo healedAfter = roles.MutateRuntime(healed, candidate =>
                        {
                            candidate.Game.ExperienceGain = 0;
                            candidate.Hp = Math.Min(candidate.HpMax, candidate.Hp + amount);
                            candidate.Game.Attributes[0] = candidate.Hp;
                        });
                        await BroadcastCombatAsync(healedAfter, 0, 32, BloodResult(target.Handle,
                            context.SourceHandle, beforeHp - healedAfter.Hp, context.SkillId, 131072));
                        await NotifyVitalAttributesAsync(healed, healedAfter);
                        break;
                    }
                    // 带濒死保护的治疗仍使用独立候选，随后登记保护并完整同步。
                    (RoleInfo Before, RoleInfo After) applied = await ApplyMemoryProgressAsync(healed, candidate =>
                    {
                        candidate.Hp = Math.Min(candidate.HpMax, candidate.Hp + amount);
                        candidate.Game.Attributes[0] = candidate.Hp;
                    });
                    RoleInfo after = applied.After;
                    runtime.PreventedDeath = true;
                    if (after.Hp > 0)
                        after = ApplySkillUiProtection(healed, context.SkillId,
                            SkillUiRuleHelper.NearDeathProtection(after, config, context.SkillId), context.Now);
                    await BroadcastCombatAsync(applied.Before, 0, 32, BloodResult(target.Handle,
                        context.SourceHandle, applied.Before.Hp - after.Hp, context.SkillId, 131072));
                    await NotifyGameplayAsync(healed, applied.Before, after);
                }
                break;
        }
    }

    /// <summary>创建真实子技能脚本，共享根去重但保留各自生命周期与施法快照。</summary>
    /// <param name="owner">来源准确会话。</param><param name="runtime">根实例。</param>
    /// <param name="parent">父上下文。</param><param name="id">子技能编号。</param>
    /// <param name="target">目标句柄。</param><param name="peers">已锁参与者。</param>
    /// <param name="depth">当前连锁深度。</param><returns>子技能初始动作完成。</returns>
    private async Task StartChildSkillAsync(ClientSession owner, SkillCastRuntime runtime, SkillContext parent,
        int id, long target, ClientSession[] peers, int depth)
    {
        if (!runtime.Chain.TryEnter(id, depth) || !CanExecuteSkillClosure(id, []))
            return;
        ISkillScript? script = SkillRegistry.Create(id, config);
        if (script is null)
            return;
        JsonElement entry = config.Entry("SkillsConfig", id);
        if (CombatEffectHelper.Number(entry, "castType", 2) is 3 or 9 &&
            CombatEffectHelper.Number(entry, "targetType", 2) is 1 or 13 or 15)
            target = parent.SourceHandle;
        SkillContext child = parent with { SkillId = id, TargetHandle = target, Now = Environment.TickCount64 };
        child = RefreshSkillContext(child, roles.Peek(owner), peers, child.Now);
        runtime.Scripts.Add((script, child));
        await ExecuteSkillActionsAsync(owner, runtime, child, script.Start(child), peers, depth);
    }

    /// <summary>选择目标近邻合法空格，按到来源距离及横纵坐标固定排序。</summary>
    /// <param name="source">当前施法者。</param><param name="x">目标横坐标。</param>
    /// <param name="y">目标纵坐标。</param><param name="peers">已锁角色。</param>
    /// <returns>合法落点；无空格时拒绝本次施法。</returns>
    private (int X, int Y) FindSkillTeleportPosition(RoleInfo source, int x, int y, ClientSession[] peers)
    {
        HashSet<(int, int)> occupied = peers.Select(peer => roles.Peek(peer))
            .Where(role => role.ActorId != source.ActorId && role.Hp > 0)
            .Select(role => (role.X, role.Y)).ToHashSet();
        if (monsters.TryGetValue((source.InstanceId, source.MapId, SceneOwnerActorId(source)), out List<MonsterInfo>? list))
            occupied.UnionWith(list.Where(monster => monster.Hp > 0)
                .Select(monster => (monster.Spawn.X, monster.Spawn.Y)));
        occupied.UnionWith(GetSkillSummons(source).Where(value => value.Hp > 0)
            .Select(value => (value.X, value.Y)));
        List<(int X, int Y)> choices = [];
        for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
                if ((dx != 0 || dy != 0) && !occupied.Contains((x + dx, y + dy)) &&
                    config.IsWalkable(source.InstanceId, source.MapId, x + dx, y + dy))
                    choices.Add((x + dx, y + dy));
        if (choices.Count == 0)
            throw new GameplayException("目标周围没有合法技能落点。");
        return choices.OrderBy(value => Distance(source.X, source.Y, value.X, value.Y))
            .ThenBy(value => value.X).ThenBy(value => value.Y).First();
    }

    /// <summary>重复停止只调用脚本一次，保留角色上的有效冷却。</summary>
    /// <param name="runtime">本次准确执行实例。</param><param name="now">清理毫秒。</param>
    private static void StopSkillRuntime(SkillCastRuntime runtime, long now)
    {
        if (runtime.Stopped)
            return;
        runtime.Stopped = true;
        foreach ((ISkillScript script, SkillContext context) in runtime.Scripts)
            script.Stop(context with { Now = now });
        runtime.Scripts.Clear();
    }

    /// <summary>准确角色离场或死亡时停止本会话全部执行与召唤，不删除有效技能冷却。</summary>
    /// <param name="session">由调用方持账号门的准确连接。</param>
    /// <param name="sceneOwned">调用方是否已经持有当前战斗门，避免清理重入。</param>
    /// <param name="preserveFollowers">换图或主人死亡时保留道士宝宝；断线及交接必须清理。</param>
    /// <returns>附属实体撤销完成的任务；不等待仍需本账号门的实体时钟。</returns>
    private async Task StopRoleSkillExecutionsAsync(ClientSession session, bool sceneOwned = false,
        bool preserveFollowers = false)
    {
        foreach (SkillCastRuntime runtime in session.SkillExecutions.ToArray())
        {
            if (runtime.ChantEndsAt > 0)
                await SendSkillChantStateAsync(runtime.Context, 2);
            StopSkillRuntime(runtime, Environment.TickCount64);
        }
        session.SkillExecutions.Clear();
        await StopRoleSkillFieldsOwnedAsync(session, sceneOwned: sceneOwned);
        await StopSkillSummonsAsync(session, sceneOwned: sceneOwned, preserveFollowers: preserveFollowers);
    }
}
