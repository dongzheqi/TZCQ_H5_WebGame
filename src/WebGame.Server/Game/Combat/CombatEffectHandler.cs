using System.Text.Json;

namespace WebGame.Server;

/// <summary>维护真实S2/2与S2/3效果消息，并由角色和怪物实例各自推进持续效果。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>仅标识已有配置证据的毒伤与毒减防，不扩大到所有负面效果。</summary>
    /// <param name="id">EffectsConfig真实效果号。</param><returns>为已知毒素组时为真。</returns>
    private static bool IsKnownPoisonEffect(int id) =>
        id is 107021000 or 107022000 or 107023000 or 1994000 or 89040000 or 87040000 or 88040000 or
            88050000 or 88060000 or 88100000 or SweepSkillHelper.PoisonEffect;

    /// <summary>按明确的本地效果执行规则开放能力，特殊实体由通用动作层单独执行。</summary>
    /// <param name="id">EffectsConfig编号。</param><returns>本地可执行时为真。</returns>
    private bool IsSupportedEffect(int id) => CombatEffectUnsupportedReason(id, []).Length == 0;

    /// <summary>追踪效果依赖并返回准确缺口，不能根效果成功而静默丢掉联合子效果。</summary>
    /// <param name="id">效果号。</param><param name="visited">已访问的依赖编号。</param>
    /// <returns>空字符串表示此效果树均支持，否则返回首项缺口。</returns>
    private string CombatEffectUnsupportedReason(int id, HashSet<int> visited)
    {
        if (!visited.Add(id))
            return "";
        if (visited.Count > 32)
            return "联合效果超过本地32项限制。";
        if (!config.TryEntry("EffectsConfig", id, out JsonElement effect) ||
            !effect.TryGetProperty("args", out JsonElement args) ||
            CombatEffectHelper.Number(effect, "duration") < 0 ||
            CombatEffectHelper.Number(effect, "interval") < 0)
            return $"效果{id}缺少配置或存在负的持续时间。";
        int type = CombatEffectHelper.Number(effect, "type");
        if (type is 5 or 7 or 13 or 19)
        {
            // 联合子项也验证专属执行器，不能只因根Buff可登记而漏掉召唤或领域。
            bool supported = type == 5
                ? CanCreateSkillSummonTemplate(CombatEffectHelper.Number(args, "b"))
                : CanExecuteSkillField(id);
            if (!supported)
                return $"效果{id}的召唤、领域或地物依赖尚未完整。";
        }
        if (args.ValueKind != JsonValueKind.Object &&
            !(type is 0 or 14 && args.ValueKind == JsonValueKind.Array))
            return $"效果{id}参数格式不符。";
        if (type is not (0 or 1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 13 or 14 or 15 or 16 or 17 or 19 or
            21 or 22 or 23 or 24 or 25 or 26 or 27 or 28 or 29 or 30 or 31 or 32 or 33))
            return $"效果{id}的类型{type}须由专属动作脚本执行。";
        if (type == 22 && !config.TryEntry("SkillsConfig", CombatEffectHelper.Number(args, "a"), out _))
            return $"效果{id}的替换技能不存在。";
        IEnumerable<int> dependencies = LinkedCombatEffects(effect);
        // 命中标记的后续效果延迟执行，但能力检查仍须先保证其配置可用。
        if (type == 24 && CombatEffectHelper.Number(args, "a") > 0)
            dependencies = dependencies.Append(CombatEffectHelper.Number(args, "a"));
        foreach (int child in dependencies)
        {
            string reason = CombatEffectUnsupportedReason(child, visited);
            if (reason.Length > 0)
                return reason;
        }
        return "";
    }

    /// <summary>构建已知效果的施加快照，来源面板在施法时固定，毒不重复附加切割或暴击。</summary>
    /// <param name="source">施法角色。</param><param name="skill">来源技能号。</param>
    /// <param name="id">真实效果号。</param><param name="now">单调毫秒。</param>
    /// <param name="sourceHandle">召唤等实际来源句柄；零时使用角色句柄。</param>
    /// <returns>可在目标实例独立推进的效果。</returns>
    private CombatEffectInfo CreateCombatEffect(RoleInfo source, int skill, int id, long now, long sourceHandle = 0)
    {
        JsonElement effect = config.Entry("EffectsConfig", id);
        JsonElement args = effect.GetProperty("args");
        int interval = CombatEffectInterval(effect);
        return new CombatEffectInfo
        {
            Id = id, Skill = skill, SourceHandle = sourceHandle == 0 ? EntityHandle(source) : sourceHandle,
            SourceActorId = source.ActorId,
            SourceAccountId = source.AccountId, SourceJob = source.Job, StartedAt = now,
            ExpiresAt = checked(now + SkillUiRuleHelper.EffectDuration(source, config, id,
                CombatEffectHelper.Number(effect, "duration"))),
            NextTickAt = interval > 0 ? checked(now + interval) : long.MaxValue,
            SourceAttributes = new(source.Game.Attributes),
            ReplacementSkill = CombatEffectHelper.Number(effect, "type") == 22
                ? CombatEffectHelper.Number(args, "a") : 0,
            PoisonMaximumStacks = id is 88050000 or 88060000 or 88100000
                ? SkillUiRuleHelper.PoisonMaxStacks(source, config) : 0,
            PurpleHealthReductionPerStack = id == 88060000
                ? SkillUiRuleHelper.PurplePoisonHealthReduction(source, config, 1) : 0,
            RedDamageBonusPerStack = id == 88100000
                ? SkillUiRuleHelper.RedPoisonDamageBonus(source, config, 1) : 0,
            RemainingHits = ThanosSkillHelper.MindHits(skill)
        };
    }

    /// <summary>施加一项已确认的怪物效果，同组覆盖并发送原生客户端状态。</summary>
    /// <param name="source">施法者。</param><param name="target">已持场景门的目标怪物。</param>
    /// <param name="skill">来源技能。</param><param name="id">效果编号。</param><param name="now">单调毫秒。</param>
    /// <param name="sourceHandle">实际施法实体，零代表角色。</param>
    /// <param name="peers">已锁定场景参与者；旧入口只使用已知来源和目标。</param>
    /// <param name="depth">效果事件深度。</param>
    /// <param name="origin">原施法上下文，供联合效果沿用目标格。</param>
    /// <param name="probabilityConfirmed">专用飞剑入口已经抽定概率，避免第二次掷点。</param>
    /// <returns>效果广播完成。</returns>
    private async Task AddMonsterCombatEffectAsync(RoleInfo source, MonsterInfo target, int skill, int id, long now,
        long sourceHandle = 0, ClientSession[]? peers = null, int depth = 0, SkillContext? origin = null,
        bool probabilityConfirmed = false)
    {
        await AddMonsterEffectTreeAsync(source, target, skill, id, now, [], 0, sourceHandle,
            peers ?? CombatEffectParticipants(source), depth, origin, probabilityConfirmed);
    }

    /// <summary>施加一项已知玩家效果；毒免疫仅阻挡毒组，不扩大成全负面免疫。</summary>
    /// <param name="session">目标账号门的准确会话。</param><param name="source">效果来源。</param>
    /// <param name="skill">技能编号。</param><param name="id">效果编号。</param>
    /// <param name="now">单调毫秒。</param><param name="sourceHandle">实际施法实体，零代表角色。</param>
    /// <param name="peers">已锁定场景参与者。</param><param name="depth">效果事件深度。</param>
    /// <param name="origin">原施法上下文，供联合效果沿用目标格。</param>
    /// <returns>状态重算和原生Buff通知完成。</returns>
    private async Task AddRoleCombatEffectAsync(ClientSession session, RoleInfo source, int skill, int id, long now,
        long sourceHandle = 0, ClientSession[]? peers = null, int depth = 0, SkillContext? origin = null)
    {
        // 诛仙伤害与标记继续结算，压制效果只对威望更低的玩家生效。
        if (id is >= 62001001 and <= 62001007 &&
            !StrongerPkMechanicsHelper.CanZhuxianSuppress(source, roles.Peek(session), config))
            return;
        await AddRoleEffectTreeAsync(session, source, skill, id, now, [], 0, sourceHandle,
            peers ?? CombatEffectParticipants(source, session), depth, origin);
    }

    /// <summary>编码UserSkill.postDoBuff的固定布局，value保留真实整数占位零。</summary>
    /// <param name="target">目标实体。</param><param name="id">效果号。</param>
    /// <param name="source">来源实体。</param><returns>S2/2正文。</returns>
    private static byte[] AddCombatEffect(long target, int id, long source)
    {
        using GameByteWriter writer = new();
        writer.Double(target); writer.Int(id); writer.Int(0); writer.Double(source);
        return writer.ToArray();
    }

    /// <summary>由玩家自己的100ms时钟在账号门外调用，方法自行按账号门、场景门复验。</summary>
    /// <param name="session">当前玩家实例的会话。</param>
    /// <returns>仅本玩家临时效果到期、持续伤害和学习免疫恢复完成。</returns>
    private Task AdvanceRoleCombatEffectsAsync(ClientSession session) =>
        WithSkillSceneAsync(session, async (role, peers) =>
        {
            // 先用只读引用判断是否存在临时效果和免疫技能，绝大多数回调不复制整份角色。
            RoleInfo snapshot = roles.Peek(session);
            bool hasEffects = snapshot.Combat.Effects.Count > 0;
            bool immune = SkillHelper.AllSkillIds(snapshot, config).Contains(107030000);
            if (!hasEffects && !immune)
                return;
                long now = Environment.TickCount64;
                if (immune && snapshot.Hp > 0 && !snapshot.Combat.Effects.Values
                        .Any(effect => effect.Id == 107031000 && effect.ExpiresAt > now + 1000))
                    // 已持账号门，免疫恢复来源只读权威面板，效果自身复制来源属性快照。
                    await AddRoleCombatEffectAsync(session, roles.Peek(session), 107030000, 107031000, now,
                        peers: peers);
                // 免疫恢复可能已发布新效果，这里重新取独立基线供后续差分使用。
                // 只读检查当前权威效果，后续原地推进不再复制整角色。
                RoleInfo before = roles.Peek(session);
                if (!before.Combat.Effects.Values.Any(effect => effect.ExpiresAt <= now ||
                    effect.NextTickAt <= now || before.Hp <= 0 ||
                    !CombatEffectHelper.HasEquipmentSource(before, effect) ||
                    !CombatEffectHelper.HasParent(before.Combat, effect) ||
                    immune && IsKnownPoisonEffect(effect.Id) ||
                    before.Combat.MapId != before.MapId || before.Combat.InstanceId != before.InstanceId))
                    return;
                List<CombatEffectInfo> removed = [];
                List<(CombatEffectInfo Effect, decimal Damage, decimal Recovery, long Hits)> changes = [];
                // 效果推进直接原地修改权威缓存，由周期存档统一写回，不再每100ms克隆整角色。
                RoleInfo after = roles.MutateRuntime(session, candidate =>
                {
                    candidate.Combat.Ticks++;
                    // 记录本轮是否需要全量重算属性，纯周期伤害/恢复不再每100ms重建整个面板。
                    bool controllerChanged = false;
                    bool resourceChanged = false;
                    foreach ((int group, CombatEffectInfo effect) in candidate.Combat.Effects.ToArray())
                    {
                        // 学得毒免疫后先清除既有毒，不能再结算同一回调内到期的毒伤。
                        if (immune && IsKnownPoisonEffect(effect.Id))
                        {
                            // 效果移除后不再被修改，直接保存对象避免额外克隆。
                            removed.Add(effect);
                            candidate.Combat.Effects.Remove(group);
                            continue;
                        }
                        if (candidate.Hp <= 0 ||
                            !CombatEffectHelper.HasEquipmentSource(candidate, effect) ||
                            !CombatEffectHelper.HasParent(candidate.Combat, effect) ||
                            candidate.Combat.MapId != candidate.MapId ||
                            candidate.Combat.InstanceId != candidate.InstanceId)
                        {
                            // 效果移除后不再被修改，直接保存对象避免额外克隆。
                            removed.Add(effect);
                            candidate.Combat.Effects.Remove(group);
                            continue;
                        }
                        JsonElement definition = config.Entry("EffectsConfig", effect.Id);
                        int interval = CombatEffectInterval(definition);
                        int type = CombatEffectHelper.Number(definition, "type");
                        // 到期边界仍结算计划在有效期内的最后一次tick，不把十秒毒缩成九次。
                        long dueTicks = interval > 0 && effect.NextTickAt <= Math.Min(now, effect.ExpiresAt)
                            ? (Math.Min(now, effect.ExpiresAt) - effect.NextTickAt) / interval + 1 : 0;
                        // 短暂时钟退避最多补两跳，其余跳过并重置相位，避免一次回调爆发多段伤害。
                        long ticks = Math.Min(dueTicks, 2);
                        if (ticks > 0)
                            effect.NextTickAt = dueTicks > ticks
                                ? checked(now + interval)
                                : checked(effect.NextTickAt + ticks * interval);
                        if (ticks > 0)
                            controllerChanged |= AdvanceEffectController(candidate.Combat, definition, effect, ticks);
                        JsonElement tickArguments = definition.GetProperty("args");
                        bool manaDamage = CombatEffectHelper.Number(tickArguments, "b") is 1 or 3;
                        decimal damage = ticks > 0 && type == 1 && !manaDamage
                            ? effect.Damage * ticks * effect.Stacks : 0;
                        if (ticks > 0 && type == 1 && manaDamage)
                        {
                            candidate.Mp -= (long)Math.Min(candidate.Mp, effect.Damage * ticks * effect.Stacks);
                            candidate.Game.Attributes[1] = candidate.Mp;
                        }
                        decimal heal = 0;
                        if (ticks > 0 && type == 2)
                        {
                            JsonElement arguments = definition.GetProperty("args");
                            bool mana = CombatEffectHelper.Number(arguments, "b") is 1 or 3;
                            int basis = CombatEffectHelper.Number(arguments, "b");
                            // 比例恢复先把资源转decimal，避免高血蓝经double乘法丢失个位整数。
                            decimal recovery = (basis is 2 or 3
                                ? Math.Max(0, decimal.Floor((decimal)(basis == 2 ? candidate.HpMax : candidate.MpMax) *
                                    (decimal)CombatEffectHelper.Value(arguments, "a") +
                                    (decimal)CombatEffectHelper.Value(arguments, "c")))
                                : effect.Recovery) * ticks * effect.Stacks;
                            if (mana)
                            {
                                candidate.Mp += (long)Math.Min(Math.Max(0, candidate.MpMax - candidate.Mp), recovery);
                                candidate.Game.Attributes[1] = candidate.Mp;
                            }
                            else
                                heal = recovery;
                        }
                        if (ticks > 0 && type is 29 or 33)
                        {
                            ApplyCombatResourceEffect(candidate.Combat, definition, candidate.Game.Attributes,
                                ticks * effect.Stacks);
                            resourceChanged = true;
                        }
                        // 这里只推进时钟和资源；生命变化按效果原顺序逐项结算，避免先治疗抵消致死毒伤。
                        if (ticks > 0)
                            changes.Add((effect.Clone(), damage, heal, ticks));
                        if (effect.ExpiresAt <= now)
                        {
                            // 效果已移除且不再被引用，直接保存对象避免额外克隆。
                            removed.Add(effect);
                            candidate.Combat.Effects.Remove(group);
                        }
                    }
                    // 仅效果增删、属性型控制器变化或创灭资源变化才重建面板；纯周期伤害和恢复只同步血蓝字段。
                    if (removed.Count > 0 || controllerChanged || resourceChanged)
                        RoleAttrHelper.Recalculate(candidate, config);
                    else
                    {
                        candidate.Game.Attributes[0] = candidate.Hp;
                        candidate.Game.Attributes[1] = candidate.Mp;
                    }
                });
                foreach (CombatEffectInfo effect in removed)
                    await BroadcastCombatAsync(after, 2, 3, RemoveCombatEffect(EntityHandle(after), effect.Id));
                if (removed.Any(effect => CelestialDharmakayaCombatHelper.IsSkill(config, effect.Skill) &&
                    CombatEffectHelper.Number(config.Entry("EffectsConfig", effect.Id), "type") == 26))
                    await SendCelestialFormStateAsync(session);
                // 每项伤害和治疗保持效果顺序；已经死亡的目标不能被普通周期恢复重新拉起。
                foreach ((CombatEffectInfo effect, decimal damage, decimal recovery, long hits) in changes)
                {
                    if (damage > 0 && roles.Peek(session).Hp > 0)
                    {
                        ClientSession sourceOwner = peers.FirstOrDefault(value =>
                            value.ActorId == effect.SourceActorId &&
                            value.AccountId == effect.SourceAccountId) ?? session;
                        // 参与者账号门已锁定，来源只读权威引用后构造轻量面板快照。
                        RoleInfo source = CombatEffectSource(effect, roles.Peek(sourceOwner));
                        await SettleCombatEffectDamageOwnedAsync(sourceOwner, source,
                            new SkillTarget(EntityHandle(after), after.X, after.Y, Session: session),
                            effect, damage, peers, now, 0, hits);
                    }
                    if (recovery > 0 && roles.Peek(session).Hp > 0)
                    {
                        long healed = 0;
                        // 周期恢复只改生命字段，原地推进即可。
                        RoleInfo recovered = roles.MutateRuntime(session, candidate =>
                        {
                            healed = (long)Math.Min(Math.Max(0, candidate.HpMax - candidate.Hp), recovery);
                            candidate.Hp += healed;
                            // 周期恢复不再触发全量重算，直接同步生命面板。
                            candidate.Game.Attributes[0] = candidate.Hp;
                        });
                        // 先发恢复浮字，再由本轮末尾同步最终生命值。
                        if (healed > 0)
                            await BroadcastCombatAsync(recovered, 0, 32, BloodResult(
                                EntityHandle(recovered), effect.SourceHandle, -healed, effect.Skill, 131072, effect.Id));
                    }
                }
                // 后续只读广播使用当前权威引用，不再为末尾同步克隆整角色。
                after = roles.Peek(session);
                if (changes.Count != 0 || removed.Count != 0)
                {
                    await SendAsync(session, 0, 8, AttributeState(after));
                    await BroadcastCombatAsync(after, 0, 24, EntityAttributeState(after));
                }
                if (removed.Any(effect => effect.ReplacementSkill > 0))
                    await SendBasicSkillsAsync(session, after);
        });

    /// <summary>在主动命中后应用刀刀带毒和已确认的直接目标效果；被动伤害不再触发本方法。</summary>
    /// <param name="session">施法者账号门。</param><param name="source">施法者。</param>
    /// <param name="target">存活怪物。</param><param name="now">单调毫秒。</param>
    /// <returns>效果同步完成。</returns>
    private async Task ApplyAttackPassivesAsync(ClientSession session, RoleInfo source, MonsterInfo target, long now)
    {
        if (SkillHelper.AllSkillIds(source, config).Contains(107020000))
            foreach (int effect in new[] { 107021000, 107022000, 107023000 })
                await AddMonsterCombatEffectAsync(source, target, 107020000, effect, now);
    }

    /// <summary>把主动技能的已支持目标效果施到真实命中怪物，效果配置保留自身概率与时长。</summary>
    /// <param name="source">施法角色。</param><param name="target">仍存活怪物。</param>
    /// <param name="skill">已验证技能。</param><param name="now">单调毫秒。</param>
    /// <returns>本技能目标效果广播任务。</returns>
    private async Task ApplyDirectMonsterEffectsAsync(RoleInfo source, MonsterInfo target, int skill, long now)
    {
        JsonElement entry = config.Entry("SkillsConfig", skill);
        if (!entry.TryGetProperty("tarEff", out JsonElement effects))
            return;
        foreach (JsonElement effect in effects.EnumerateArray())
            await AddMonsterCombatEffectAsync(source, target, skill, effect.GetInt32(), now);
    }

    /// <summary>由场景共享100ms时钟调用，仅在此怪有到期效果时获取来源账号门后再取场景门。</summary>
    /// <param name="monster">拥有持续效果的怪物实例。</param>
    /// <returns>本怪物到期效果及持续伤害处理完成。</returns>
    private async Task AdvanceMonsterCombatEffectsAsync(MonsterInfo monster)
    {
        if (!monster.HasCombatEffects)
            return;
        SemaphoreSlim scene = CombatGate(monster.InstanceId, monster.SceneId, monster.SceneOwnerActorId);
        await scene.WaitAsync(monsterTimersStop.Token);
        CombatEffectInfo[] pending;
        try
        {
            long now = Environment.TickCount64;
            pending = monster.Combat.Effects.Values.Where(effect =>
                effect.ExpiresAt <= now || effect.NextTickAt <= now ||
                !CombatEffectHelper.HasParent(monster.Combat, effect))
                .Select(effect => effect.Clone()).ToArray();
        }
        finally { scene.Release(); }
        foreach (CombatEffectInfo effect in pending)
        {
            if (!accounts.TryGetValue(effect.SourceAccountId, out ClientSession? owner) ||
                owner.ActorId != effect.SourceActorId || !IsCombatOwner(owner) ||
                roles.Get(owner) is RoleInfo currentSource &&
                (currentSource.InstanceId != monster.InstanceId || currentSource.MapId != monster.SceneId ||
                    SceneOwnerActorId(currentSource) != monster.SceneOwnerActorId))
            {
                await scene.WaitAsync(monsterTimersStop.Token);
                try
                {
                    JsonElement stale = config.Entry("EffectsConfig", effect.Id);
                    int staleGroup = CombatEffectHelper.Number(stale, "group", effect.Id);
                    if (monster.Combat.Effects.TryGetValue(staleGroup, out CombatEffectInfo? current) &&
                        current.StartedAt == effect.StartedAt && current.SourceHandle == effect.SourceHandle)
                    {
                        monster.Combat.Effects.Remove(staleGroup);
                        monster.HasCombatEffects = monster.Combat.Effects.Count != 0;
                        await RebuildMonsterCombatHealthAsync(monster);
                        await BroadcastCombatAsync(monster.InstanceId, monster.SceneId, 2, 3,
                            RemoveCombatEffect(monster.Handle, effect.Id), ownerActorId: monster.SceneOwnerActorId);
                    }
                }
                finally { scene.Release(); }
                continue;
            }
            // 周期命中可以触发亡者复苏等技能；释放怪物门后先取得全场景账号升序门。
            await WithSkillSceneAsync(owner, async (liveSource, peers) =>
            {
                    if (monster.Removed || liveSource.InstanceId != monster.InstanceId || liveSource.MapId != monster.SceneId ||
                        SceneOwnerActorId(liveSource) != monster.SceneOwnerActorId)
                        return;
                    JsonElement definition = config.Entry("EffectsConfig", effect.Id);
                    int group = CombatEffectHelper.Number(definition, "group", effect.Id);
                    if (!monster.Combat.Effects.TryGetValue(group, out CombatEffectInfo? current) ||
                        current.StartedAt != effect.StartedAt || current.SourceHandle != effect.SourceHandle)
                        return;
                    long now = Environment.TickCount64;
                    if (monster.Hp <= 0 ||
                        !CombatEffectHelper.HasParent(monster.Combat, current))
                    {
                        monster.Combat.Effects.Remove(group);
                        monster.HasCombatEffects = monster.Combat.Effects.Count != 0;
                        await RebuildMonsterCombatHealthAsync(monster);
                        await BroadcastCombatAsync(monster.InstanceId, monster.SceneId, 2, 3,
                            RemoveCombatEffect(monster.Handle, effect.Id), ownerActorId: monster.SceneOwnerActorId);
                        return;
                    }
                    RoleInfo source = CombatEffectSource(current, liveSource);
                    if (source.InstanceId != monster.InstanceId || source.MapId != monster.SceneId)
                    {
                        monster.Combat.Effects.Remove(group);
                        monster.HasCombatEffects = monster.Combat.Effects.Count != 0;
                        await RebuildMonsterCombatHealthAsync(monster);
                        await BroadcastCombatAsync(monster.InstanceId, monster.SceneId, 2, 3,
                            RemoveCombatEffect(monster.Handle, effect.Id), ownerActorId: monster.SceneOwnerActorId);
                        return;
                    }
                    int interval = CombatEffectInterval(definition);
                    long dueTicks = interval > 0 && current.NextTickAt <= Math.Min(now, current.ExpiresAt)
                        ? (Math.Min(now, current.ExpiresAt) - current.NextTickAt) / interval + 1 : 0;
                    // 怪物时钟退避只做有限追赶，跳过陈旧tick，避免一帧连扣多次击杀。
                    long ticks = Math.Min(dueTicks, 2);
                    if (ticks > 0)
                    {
                        current.NextTickAt = dueTicks > ticks
                            ? checked(now + interval)
                            : checked(current.NextTickAt + ticks * interval);
                        AdvanceEffectController(monster.Combat, definition, current, ticks);
                        if (current.Damage > 0 && !IsMonsterInvincible(monster))
                            await SettleCombatEffectDamageOwnedAsync(owner, source,
                                new SkillTarget(monster.Handle, monster.Spawn.X, monster.Spawn.Y, Monster: monster),
                                current, current.Damage * ticks * current.Stacks, peers, now, 0, ticks);
                        if (current.Recovery > 0 && monster.Hp > 0)
                        {
                            JsonElement args = definition.GetProperty("args");
                            decimal recovery = CombatEffectHelper.Number(args, "b") == 2
                                ? Math.Max(0, decimal.Floor(monster.HpMax * (decimal)CombatEffectHelper.Value(args, "a") +
                                    (decimal)CombatEffectHelper.Value(args, "c")))
                                : current.Recovery;
                            decimal healed = Math.Min(Math.Max(0, monster.HpMax - monster.Hp),
                                recovery * ticks * current.Stacks);
                            monster.Hp += healed;
                            if (healed > 0)
                            {
                                await BroadcastCombatAsync(source, 0, 32,
                                    BloodResult(monster.Handle, current.SourceHandle, -healed,
                                        current.Skill, 131072, current.Id));
                                await BroadcastCombatAsync(source, 0, 24, HealthResult(monster.Handle, monster.Hp));
                            }
                        }
                        if (CombatEffectHelper.Number(definition, "type") is 29 or 33)
                        {
                            ApplyCombatResourceEffect(monster.Combat, definition, MonsterEffectAttributes(monster),
                                ticks * current.Stacks);
                            await BroadcastCombatAsync(source, 0, 24,
                                MonsterEffectResourceState(monster));
                        }
                    }
                    if (current.ExpiresAt <= now)
                    {
                        monster.Combat.Effects.Remove(group);
                        monster.HasCombatEffects = monster.Combat.Effects.Count != 0;
                        await RebuildMonsterCombatHealthAsync(monster);
                        await BroadcastCombatAsync(monster.InstanceId, monster.SceneId, 2, 3,
                            RemoveCombatEffect(monster.Handle, effect.Id), ownerActorId: monster.SceneOwnerActorId);
                    }
            });
        }
    }
}
