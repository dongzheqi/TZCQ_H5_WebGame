using Google.Protobuf;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>飞剑命中只提供来源、许可及专有效果；死亡、掉落和任务共用原结算链。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>显式绑定真实C2/101，并由场景执行器取得统一账号锁序。</summary>
    private void RegisterFlyingSwordCombatHandlers() =>
        RegisterProtobuf(2, 101, Protocol.c2sHiddenEquipAttack.Parser, AttackFlyingSwordAsync,
            ownsAccountLocks: true);

    /// <summary>验证客户端飞剑编号和精确怪物句柄，不接受跨场景目标或非整数句柄。</summary>
    /// <param name="session">准确来源会话。</param><param name="request">真实飞剑请求。</param>
    /// <returns>持场景门的命中结算任务。</returns>
    private Task AttackFlyingSwordAsync(ClientSession session, Protocol.c2sHiddenEquipAttack request)
    {
        if (!request.HasHandle || !request.HasHwId || !double.IsFinite(request.Handle) ||
            request.Handle < 1 || request.Handle > BagHelper.MaximumExactInteger ||
            request.Handle != Math.Truncate(request.Handle) || request.HwId is < 1 or > 5)
            throw new InvalidDataException("飞剑目标或剑位无效。");
        return WithSkillSceneAsync(session, async (role, peers) =>
        {
            SkillTarget? target = FindSkillTarget(role, (long)request.Handle, peers);
            if (target?.Monster is MonsterInfo monster)
                await AttackFlyingSwordOwnedAsync(session, role, monster, request.HwId, peers,
                    Environment.TickCount64);
        });
    }

    /// <summary>机器人沿已有角色时钟选择真实目标，真人与机器人共用每柄剑的冷却。</summary>
    /// <param name="session">已经持账号门和场景门的会话。</param><param name="peers">已锁参与者。</param>
    /// <param name="now">单调毫秒。</param><returns>本轮已激活飞剑攻击任务。</returns>
    private async Task AdvanceFlyingSwordsOwnedAsync(ClientSession session, ClientSession[] peers, long now)
    {
        if (!session.IsOfflineRobot)
            return;
        // 飞剑索敌只读权威引用，避免每柄剑每个时钟都复制整份角色。
        RoleInfo role = roles.Peek(session);
        if (!monsters.TryGetValue((role.InstanceId, role.MapId, SceneOwnerActorId(role)), out var list))
            return;
        foreach (int sword in Enumerable.Range(1, 5))
        {
            // 每次命中会更新剑位冷却，重新读取保证同一轮五柄剑看到最新状态。
            role = roles.Peek(session);
            MonsterInfo? target = list.Where(monster => IsLegalFlyingSwordTarget(role, monster))
                .OrderBy(monster => Distance(role.X, role.Y, monster.Spawn.X, monster.Spawn.Y)).FirstOrDefault();
            if (target is null) break;
            await AttackFlyingSwordOwnedAsync(session, role, target, sword, peers, now);
        }
    }

    /// <summary>核对飞剑地图、怪物标记、私有归属与客户端矩形索敌范围。</summary>
    /// <param name="role">当前角色事实。</param><param name="monster">场景真实实体。</param>
    /// <returns>属于有效敌怪且在允许范围内时为真。</returns>
    private bool IsLegalFlyingSwordTarget(RoleInfo role, MonsterInfo monster) =>
        role.Hp > 0 && role.PersonalOpenDay >= 1 && !monster.Removed && !monster.Reserved && monster.Hp > 0 &&
        role.InstanceId == monster.InstanceId && role.MapId == monster.SceneId &&
        SceneOwnerActorId(role) == monster.SceneOwnerActorId &&
        Math.Abs((long)role.X - monster.Spawn.X) <= 12 && Math.Abs((long)role.Y - monster.Spawn.Y) <= 8 &&
        IsStrengthRewardMonster(monster) &&
        CombatEffectHelper.Number(config.GetMap(role.InstanceId, role.MapId).InstanceDefinition, "hiddenWeapon") == 1 &&
        CombatEffectHelper.Number(config.Entry("MonstersConfig", monster.Spawn.MonsterId), "hiddenWeapon") == 1;

    /// <summary>秒杀特权只扩展大陆和明确BOSS类型，不绕过地图、场景归属与目标保护。</summary>
    /// <param name="role">当前角色。</param><param name="monster">已通过普通飞剑资格的目标。</param>
    /// <returns>允许参加秒杀判定时为真。</returns>
    private bool CanFlyingSwordInstantKill(RoleInfo role, MonsterInfo monster)
    {
        int land = FlyingSwordHelper.MapMainland(config, monster.SceneId);
        if (!FlyingSwordCombatHelper.HasPrivilege(role, 396) &&
            (land <= 0 || land > FlyingSwordCombatHelper.InstantKillMainland(role)))
            return false;
        int type = StrengthMonsterType(monster);
        // 火龙目录140101等同为mtLead=10；只允许说明中的统领/火龙和mtEidolon=24至尊。
        if (type is 10 or 24)
            return FlyingSwordCombatHelper.HasPrivilege(role, 397);
        return type is 0 or 11 or 21;
    }

    /// <summary>消费每剑运行时频率，剑荡随机与截止先保存，再沿唯一死亡入口结算。</summary>
    /// <param name="session">持所有参与者账号门的来源会话。</param><param name="role">来源快照。</param>
    /// <param name="target">已持场景门的真实怪物。</param><param name="sword">208剑位一至五。</param>
    /// <param name="peers">已锁参与者。</param><param name="now">单调毫秒。</param>
    /// <returns>实际命中、奇遇和原生提示完成的任务。</returns>
    private async Task AttackFlyingSwordOwnedAsync(ClientSession session, RoleInfo role, MonsterInfo target,
        int sword, ClientSession[] peers, long now)
    {
        if (!role.Game.FlyingSword.Unlocked || !IsLegalFlyingSwordTarget(role, target) ||
            LevelGrowthHelper.Level(role, 208, sword) <= 0 ||
            role.Combat.FlyingSwordEnds.GetValueOrDefault(sword) > now)
            return;
        int interval = FlyingSwordAdventureHelper.Rules.GetProperty("swordAttackIntervalMs").GetInt32();
        // 剑位冷却只是可覆盖的运行时字段，原地更新避免两次深拷贝。
        role = roles.MutateRuntime(session, candidate => candidate.Combat.FlyingSwordEnds[sword] = checked(now + interval));
        long unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool dance = role.Game.FlyingSword.SwordDanceEndAt > unix;
        // 剑荡冷却缺省60秒，配置缺失或非法时仍按默认冷却执行。
        int cooldownSeconds = FlyingSwordAdventureHelper.Rules.TryGetProperty("swordDanceCooldownSeconds",
            out JsonElement cooldownRule) && cooldownRule.TryGetInt32(out int configuredCooldown) &&
            configuredCooldown > 0 ? configuredCooldown : 60;
        bool cooldownReady = role.Game.FlyingSword.SwordDanceCooldownEndAt <= unix;
        if (!dance && cooldownReady && FlyingSwordCombatHelper.HasPrivilege(role, 399) &&
            Random.Shared.Next(100) < FlyingSwordAdventureHelper.Rules.GetProperty("swordDanceRate").GetInt32())
        {
            // 剑舞截止与冷却截止只改内存并立即差分，随周期存档写回，避免高频落库。
            (RoleInfo Before, RoleInfo After) applied = await ApplyMemoryProgressAsync(session, candidate =>
            {
                candidate.Game.FlyingSword.SwordDanceEndAt = checked(unix + 8);
                candidate.Game.FlyingSword.SwordDanceCooldownEndAt = checked(unix + cooldownSeconds);
            });
            role = applied.After;
            await NotifyCommittedGameplayAsync(session, applied.Before, applied.After);
            dance = true;
            // 81/8已由差分统一下发，这里不再重复发送。
        }
        int rate = FlyingSwordAdventureHelper.Rules.GetProperty("baseInstantKillRate").GetInt32() +
            (FlyingSwordAdventureHelper.Has(role, 33) ? 5 : 0);
        bool instant = CanFlyingSwordInstantKill(role, target) && (dance || Random.Shared.Next(100) < rate);
        decimal damage = FlyingSwordCombatHelper.Damage(role);
        if (instant) damage = Math.Max(damage, target.Hp);
        // 每柄剑的每次命中都广播原生282000技能结果，客户端按tarEff在目标身上播放飞剑攻击特效；致死命中需在移除实体前送达。
        await BroadcastCombatAsync(role, 2, 1, SkillResult(EntityHandle(role), target.Handle, 282000, -1, -1,
            [target.Handle]));
        // 秒杀飘字由死亡确认后的0/32（flags=16）下发，81/6只作飞剑系统通知；不能再发73001，否则客户端按KillBoss类型显示“斩杀”飘字。
        decimal actual = await SettleMonsterDamageAsync(session, role, target, damage, 0, false,
            0, now, false, peers: peers, flyingSwordDamage: true, flyingSwordInstantKill: instant);
        if (actual > 0 && target.Hp > 0 && roles.Peek(session).Hp > 0)
        {
            await ApplyFlyingSwordAdventuresOwnedAsync(session, target, peers, now, damage);
            await TriggerFlyingSwordSkillsOwnedAsync(session, target, peers, now);
        }
    }

    /// <summary>飞剑真实命中沿已学神技脚本触发前两本被动，不借此触发普通职业的所有命中被动。</summary>
    /// <param name="session">持账号门来源。</param><param name="target">仍存活的真实怪物。</param>
    /// <param name="peers">已锁场景参与者。</param><param name="now">单调毫秒。</param>
    /// <returns>准确神技脚本开始及加入原时钟完成的任务。</returns>
    private async Task TriggerFlyingSwordSkillsOwnedAsync(ClientSession session, MonsterInfo target,
        ClientSession[] peers, long now)
    {
        foreach (int id in new[] { 50053000, 50054000 })
        {
            // 被动触发只读权威引用，不复制整份角色。
            RoleInfo role = roles.Peek(session);
            if (target.Hp <= 0 || target.Reserved || role.Hp <= 0) return;
            SkillContext context = MakeSkillContext(role, id, EntityHandle(role), target.Handle,
                target.Spawn.X, target.Spawn.Y, now,
                new SkillTarget(target.Handle, target.Spawn.X, target.Spawn.Y, Monster: target));
            SkillEvent hit = new(SkillEventKind.Hit, 0, target.Handle)
                { TargetIsMonster = true, TargetIsBoss = IsBossMonster(target) };
            if (!context.LearnedSkillIds.Contains(id) ||
                !PassiveSkillHelper.TryCandidate(context, id, hit, out PassiveSkillTrigger? trigger) ||
                !CanExecuteSkillClosure(id, []) || !RollCritical(trigger!.Probability)) continue;
            ISkillScript? script = SkillRegistry.Create(id, config);
            if (script is null) continue;
            // 被动冷却只是可覆盖的运行时字段，原地更新避免两次深拷贝。
            roles.MutateRuntime(session, candidate => candidate.Combat.PassiveEnds[id] =
                checked(now + trigger.CooldownMilliseconds));
            SkillCastRuntime runtime = new()
                { Context = context, Chain = new SkillExecution(id), RetainUntil = now + trigger.CooldownMilliseconds };
            runtime.Chain.TryEnter(id, 0);
            runtime.Scripts.Add((script, context));
            session.SkillExecutions.Add(runtime);
            await ExecuteSkillActionsAsync(session, runtime, context, script.Start(context), peers, 0);
        }
    }

    /// <summary>普通飞剑和九霄剑阵共用的奇遇命中钩子，不由普通被动cond37/39反复触发。</summary>
    /// <param name="session">准确来源会话。</param><param name="target">本次仍存活的怪物。</param>
    /// <param name="peers">已锁参与者。</param><param name="now">单调毫秒。</param>
    /// <param name="originalDamage">本次基础飞剑伤害，双击只复用一次。</param>
    /// <returns>配置特效、幻化和经济候选完成的任务。</returns>
    private async Task ApplyFlyingSwordAdventuresOwnedAsync(ClientSession session, MonsterInfo target,
        ClientSession[] peers, long now, decimal originalDamage)
    {
        // 飞剑命中路径已持来源账号门，直接读取权威角色，不再每次奇遇判定克隆整角色。
        RoleInfo role = roles.Peek(session);
        HashSet<int> visited = [];
        foreach ((int adventure, int effect) in new[] { (7, 273000), (8, 274000), (9, 275000), (10, 276000), (46, 277000) })
            if (FlyingSwordAdventureHelper.Has(role, adventure))
                await ApplyFlyingSwordAdventureEffectOwnedAsync(session, target, peers, now,
                    originalDamage, effect, visited);
        role = roles.Peek(session);
        if (target.Hp <= 0 || target.Reserved || role.Hp <= 0) return;
        if (FlyingSwordCombatHelper.IsMidday(role) && IsBossMonster(target) &&
            role.Combat.FlyingSwordEnds.GetValueOrDefault(430000) <= now &&
            Random.Shared.Next(100) < FlyingSwordAdventureHelper.Rules.GetProperty("unknownEffectRate").GetInt32())
        {
            role = roles.MutateRuntime(session, candidate => candidate.Combat.FlyingSwordEnds[430000] = now + 10000);
            decimal amount = decimal.Floor(target.HpMax *
                FlyingSwordAdventureHelper.Rules.GetProperty("middayCutHpPercent").GetInt32() / 100m);
            await SettleMonsterDamageAsync(session, role, target, amount, 0, false, 0, now, false,
                peers: peers, flyingSwordDamage: true);
        }
        // 激活效果全部叠加；穿戴26位只决定外观。未知地图不能借最高大陆事实放行。
        int land = FlyingSwordHelper.MapMainland(config, target.SceneId);
        if (land is < 1 or >= 10) return;
        foreach (int adventure in Enumerable.Range(70, 6))
        {
            role = roles.Peek(session);
            int effect = 281000 + (adventure - 70) * 1000;
            if (target.Hp <= 0 || target.Reserved || role.Hp <= 0) break;
            if (!FlyingSwordAdventureHelper.Has(role, adventure) ||
                role.Combat.FlyingSwordEnds.GetValueOrDefault(effect) > now) continue;
            role = roles.MutateRuntime(session, candidate => candidate.Combat.FlyingSwordEnds[effect] = now + 1000);
            if (adventure == 74)
            {
                // 财神配置含扣生命占位，不能照搬为秒杀；本地经济奖励与随机事实同候选提交。
                await CommitGameplayAsync(session, candidate =>
                {
                    int[] weights = FlyingSwordAdventureHelper.Rules.GetProperty("wealthWeights")
                        .EnumerateArray().Select(value => value.GetInt32()).ToArray();
                    int draw = Random.Shared.Next(weights.Sum()), index = 0;
                    while (index < weights.Length - 1 && draw >= weights[index])
                        draw -= weights[index++];
                    JsonElement amounts = FlyingSwordAdventureHelper.Rules.GetProperty("wealthAmounts");
                    RewardHelper.Apply(candidate, config, [new RewardInfo(0, 3, amounts[index].GetInt32())]);
                }, $"fly-wealth:{combatRunId}:{target.Handle}:{target.Generation}:{now}");
            }
            else
                await AddMonsterCombatEffectAsync(role, target, effect, effect, now, peers: peers,
                    probabilityConfirmed: true);
        }
    }

    /// <summary>一次命中内按真实效果概率与冷却处理联动；访问集合阻止暴戮和双击互相递归。</summary>
    /// <param name="session">来源会话。</param><param name="target">真实怪物。</param>
    /// <param name="peers">已锁参与者。</param><param name="now">单调毫秒。</param>
    /// <param name="damage">原飞剑基础分量。</param><param name="effect">273000至277000。</param>
    /// <param name="visited">本次命中已消费效果。</param><param name="guaranteed">明确联动保证成功。</param>
    /// <param name="echo">是否允许一次周围目标回响。</param>
    /// <returns>当前特效和有限联动完成的任务。</returns>
    private async Task ApplyFlyingSwordAdventureEffectOwnedAsync(ClientSession session, MonsterInfo target,
        ClientSession[] peers, long now, decimal damage, int effect, HashSet<int> visited,
        bool guaranteed = false, bool echo = true)
    {
        RoleInfo role = roles.Peek(session);
        if (target.Hp <= 0 || target.Reserved || role.Hp <= 0 || visited.Contains(effect) ||
            !guaranteed && role.Combat.FlyingSwordEnds.GetValueOrDefault(effect) > now) return;
        JsonElement definition = config.Entry("EffectsConfig", effect);
        JsonElement skill = config.Entry("SkillsConfig", effect);
        int rate = CombatEffectHelper.Number(definition, "probabilityBuff",
            CombatEffectHelper.Number(skill.GetProperty("passive"), "rate", 10000));
        if (FlyingSwordAdventureHelper.Has(role, 34)) rate += 1000;
        if (effect == 274000 && FlyingSwordAdventureHelper.Has(role, 47) &&
            target.Combat.Effects.Values.Any(active => active.Id == 273000 && active.ExpiresAt > now))
            rate += FlyingSwordAdventureHelper.Rules.GetProperty("extraSoulRate").GetInt32() * 100;
        if (!guaranteed && Random.Shared.Next(10000) >= Math.Clamp(rate, 0, 10000)) return;
        // 只记录真正触发的效果，前面的随机未中不能阻止本击稍后的明确保证联动。
        visited.Add(effect);
        int desc = CombatEffectHelper.Number(skill, "desc", effect);
        int cooldown = CombatEffectHelper.Number(config.Entry("SkillsDescConfig", desc), "cd");
        role = roles.MutateRuntime(session, candidate => candidate.Combat.FlyingSwordEnds[effect] = now + cooldown);
        if (effect == 276000)
        {
            // 双击只增加本次飞剑的一段；不给角色施加会污染其他技能的全局840双击Buff。
            await SettleMonsterDamageAsync(session, role, target, damage, 0, false, effect, now, false,
                peers: peers, flyingSwordDamage: true);
            if (FlyingSwordAdventureHelper.Has(role, 50))
                await ApplyFlyingSwordAdventureEffectOwnedAsync(session, target, peers, now, damage,
                    275000, visited, true, false);
        }
        else
        {
            await AddMonsterCombatEffectAsync(role, target, effect, effect, now, peers: peers,
                probabilityConfirmed: true);
            if (effect == 274000 && FlyingSwordAdventureHelper.Has(role, 48))
                await ApplyFlyingSwordAdventureEffectOwnedAsync(session, target, peers, now, damage,
                    273000, visited, true, false);
            if (effect == 275000 && FlyingSwordAdventureHelper.Has(role, 49))
                await ApplyFlyingSwordAdventureEffectOwnedAsync(session, target, peers, now, damage,
                    276000, visited, true, false);
        }
        if (echo && FlyingSwordAdventureHelper.Has(role, 35) &&
            Random.Shared.Next(100) < FlyingSwordAdventureHelper.Rules.GetProperty("unknownEffectRate").GetInt32() &&
            monsters.TryGetValue((role.InstanceId, role.MapId, SceneOwnerActorId(role)), out var monstersInScene))
        {
            MonsterInfo? other = monstersInScene.FirstOrDefault(monster => monster != target &&
                IsLegalFlyingSwordTarget(role, monster) &&
                Distance(target.Spawn.X, target.Spawn.Y, monster.Spawn.X, monster.Spawn.Y) <= 3);
            if (other is not null)
                await ApplyFlyingSwordAdventureEffectOwnedAsync(session, other, peers, now, damage,
                    effect, [], true, false);
        }
    }
}
