using System.Text.Json;

namespace WebGame.Server;

/// <summary>处理已学主动技能、普通怪物结算和限定全体/和平模式的玩家PK。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>在账号门外区分主角色和自有宝宝，再按账号编号升序、场景门顺序结算攻击。</summary>
    /// <param name="session">当前准确攻击会话。</param><param name="request">真实c2sUseSkill请求。</param>
    /// <returns>目标验证、血量结算及同图通知完成的任务。</returns>
    private async Task AttackCombatAsync(ClientSession session, Protocol.c2sUseSkill request)
    {
        if (!request.HasHandle || !request.HasTarHand || !request.HasId ||
            !request.HasCurX || !request.HasCurY || !request.HasCenterX || !request.HasCenterY)
            throw new InvalidDataException("攻击请求缺少必要字段。");
        if (!IsCombatOwner(session))
            return;
        // 只读请求身份，使用权威引用避免每个攻击包复制整份角色。
        RoleInfo initial = roles.Peek(session);
        if (!double.IsFinite(request.TarHand) || request.TarHand != Math.Truncate(request.TarHand) ||
            request.TarHand < 0 || request.TarHand > 9_007_199_254_740_991d)
            throw new InvalidDataException("技能目标句柄无效。");
        if (request.Handle != EntityHandle(initial))
        {
            await AttackClientSkillSummonAsync(session, request);
            return;
        }
        // 群攻、子技能与后续段共用同一执行层，不能在旧单目标路径中额外扣血。
        await StartSkillExecutionAsync(session, request.Id, (long)request.TarHand,
            request.CurX, request.CurY, request.CenterX, request.CenterY);
    }

    /// <summary>仅从当前副本场景实体中解析角色目标句柄，不跨场景扫描角色缓存。</summary>
    /// <param name="handle">客户端目标句柄。</param><param name="instance">副本号。</param>
    /// <param name="map">地图号。</param><returns>匹配主角色快照，不存在时为空。</returns>
    private RoleInfo? FindSceneRole(double handle, int instance, int map)
    {
        if (!double.IsFinite(handle) || handle < 1 || handle > long.MaxValue ||
            handle != Math.Truncate(handle))
            return null;
        long actorId = ((long)handle - 1) / 2;
        RoleInfo? target = roles.Find(actorId);
        return target is not null && EntityHandle(target) == (long)handle &&
            target.InstanceId == instance && target.MapId == map ? target : null;
    }

    /// <summary>按单场景门验证配置主动技能、冷却和范围，使用固定防御与暴击规则结算怪物。</summary>
    /// <param name="session">已持攻击者账号门。</param><param name="role">攻击者快照。</param>
    /// <param name="skill">客户端技能号。</param><param name="target">目标实体句柄。</param>
    /// <param name="centerX">客户端中心格。</param><param name="centerY">客户端中心格。</param>
    /// <returns>怪物伤害、掉落及飘字同步完成。</returns>
    private async Task AttackMonsterOwnedAsync(ClientSession session, RoleInfo role, int skill,
        double target, int centerX, int centerY)
    {
        JsonElement templateSkill = GetExecutableSkill(role, skill);
        if (IsExecutableSelfEffectSkill(templateSkill))
            throw new GameplayException("自身效果技能必须选择当前角色。");
        if (IsExecutableTargetEffectSkill(templateSkill) &&
            CombatEffectHelper.Number(templateSkill, "castType") == 1)
            throw new GameplayException("友方效果技能不能指定敌方怪物。");
        JsonElement description = SkillDescription(templateSkill);
        int range = CombatEffectHelper.Number(description, "castRange", 1);
        long now = Environment.TickCount64;
        SemaphoreSlim scene = CombatGate(role.InstanceId, role.MapId, SceneOwnerActorId(role));
        await scene.WaitAsync();
        try
        {
            if (!IsCombatOwner(session))
                return;
            EnsureMonsters(role.InstanceId, role.MapId, SceneOwnerActorId(role));
            MonsterInfo? monster = monsters[(role.InstanceId, role.MapId, SceneOwnerActorId(role))]
                .FirstOrDefault(value => value.Handle == target);
            if (monster is null || monster.Hp <= 0 || monster.Reserved)
                return;
            bool defaultCenter = centerX == -1 && centerY == -1;
            if (Distance(role.X, role.Y, monster.Spawn.X, monster.Spawn.Y) > range ||
                !defaultCenter && Distance(centerX, centerY, monster.Spawn.X, monster.Spawn.Y) > 1)
                throw new GameplayException("目标不在技能攻击范围内。");
            if (!TryUseCombatCooldown(session, role, templateSkill, description, skill, now))
                return;
            // 攻击打断移动前先结算已广播路径，避免服务端停在段中间后被下一次移动校正拉回。
            CompleteMovement(session);
            // 攻击上下文直接引用权威缓存，后续脚本读取实时角色数据，不再复制整角色。
            role = roles.Peek(session);
            if (IsExecutableTargetEffectSkill(templateSkill))
            {
                // 纯施毒同样是主动敌对行为；无需等到首次毒跳才让怪物取得反击目标。
                monster.TargetActorId = role.ActorId;
                monster.TargetAccountId = role.AccountId;
                monster.TargetEntityHandle = EntityHandle(role);
                WakeMonsterAoiForAttack(monster, role, now);
                await BroadcastCombatAsync(role, 2, 1, SkillResult(EntityHandle(role), monster.Handle,
                    skill, monster.Spawn.X, monster.Spawn.Y));
                await ApplyDirectMonsterEffectsAsync(role, monster, skill, now);
                return;
            }
            List<(MonsterInfo Target, decimal Damage, bool Critical, decimal Cut, int Skill)> hits = [];
            foreach (MonsterInfo victim in MonsterSkillTargets(role, monster, templateSkill))
                hits.AddRange(CalculateMonsterHits(role, victim, templateSkill, skill));
            if (hits.Count == 0)
                return;
            // 原生结果包支持命中句柄数组；一次施法只播放一次，逐目标仅结算飘字和状态。
            await BroadcastCombatAsync(role, 2, 1, SkillResult(EntityHandle(role), monster.Handle,
                skill, monster.Spawn.X, monster.Spawn.Y,
                hits.Select(hit => hit.Target.Handle).Distinct().ToArray()));
            SkillCastRuntime passiveRuntime = new()
            {
                Context = MakeSkillContext(role, skill, EntityHandle(role), monster.Handle,
                    monster.Spawn.X, monster.Spawn.Y, now, new SkillTarget(monster.Handle,
                        monster.Spawn.X, monster.Spawn.Y, Monster: monster)),
                Chain = new SkillExecution(skill)
            };
            foreach ((MonsterInfo hit, decimal damage, bool critical, decimal cut, int hitSkill) in hits)
            {
                decimal actual = await SettleMonsterDamageAsync(session, role, hit, damage, cut,
                    critical, hitSkill, now, true);
                if (actual <= 0)
                    continue;
                // 命中事件上下文同样使用权威引用，由事件派发时浅克隆最新状态。
                RoleInfo current = roles.Peek(session);
                SkillTarget? skillTarget = hit.Hp > 0
                    ? new SkillTarget(hit.Handle, hit.Spawn.X, hit.Spawn.Y, Monster: hit) : null;
                SkillContext eventContext = MakeSkillContext(current, hitSkill, EntityHandle(current),
                    hit.Handle, hit.Spawn.X, hit.Spawn.Y, now, skillTarget);
                SkillEvent hitEvent = new(hit.Hp <= 0 ? SkillEventKind.Kill : SkillEventKind.Hit,
                    hitSkill, hit.Handle, hit.Hp <= 0)
                {
                    TargetIsMonster = true,
                    TargetIsBoss = IsBossMonster(hit)
                };
                await DispatchSkillEventAsync(session, passiveRuntime, eventContext, hitEvent,
                    [session], 0);
                if (hitEvent.Kind == SkillEventKind.Kill)
                    await DispatchSkillEventAsync(session, passiveRuntime, eventContext,
                        hitEvent with { Kind = SkillEventKind.Hit }, [session], 0);
            }
        }
        finally
        {
            scene.Release();
            await FlushSwordWallEventsAsync();
        }
    }

    /// <summary>统一主动、被动与持续伤害的怪物死亡领取键、生命扣减和独立飘字。</summary>
    /// <param name="session">来源准确会话且已持账号门。</param><param name="source">来源角色快照。</param>
    /// <param name="target">已持场景门的怪物。</param><param name="damage">普通或被动伤害分量。</param>
    /// <param name="cut">仅主动攻击允许的切割分量。</param><param name="critical">是否暴击。</param>
    /// <param name="skill">技能号。</param><param name="now">单调毫秒。</param>
    /// <param name="active">主动命中才允许触发附属被动。</param>
    /// <param name="sourceHandle">召唤或分身的实际来源句柄，零使用主角色。</param>
    /// <param name="peers">已按账号升序锁定的参与者；旧入口不扩大账号锁集合。</param>
    /// <param name="depth">当前效果与事件连锁深度。</param>
    /// <param name="reflected">是否为反射伤害；反射伤害不再反射。</param>
    /// <param name="ascensionDamage">仅已按创灭攻防计算的飞升伤害为真，普通持续效果不能自行获得资格。</param>
    /// <param name="officeEligible">脚本入口已确认属于真实主动根技能及主动子段，才允许官职斩杀。</param>
    /// <param name="exactPeriodic">独立横扫毒仅结算施放快照，不追加真伤、切割、反伤和常驻增伤。</param>
    /// <param name="flyingSwordDamage">飞剑专有分量不追加普通面板172和280真伤。</param>
    /// <param name="flyingSwordInstantKill">已经校验飞剑秒杀目标和概率，仍受无敌及地图保护。</param>
    /// <returns>本次实际生命扣减；致命命中先同步战斗反馈，随后发布角色成长差分。</returns>
    private async Task<decimal> SettleMonsterDamageAsync(ClientSession session, RoleInfo source,
        MonsterInfo target, decimal damage, decimal cut, bool critical, int skill, long now, bool active,
        long sourceHandle = 0, ClientSession[]? peers = null, int depth = 0, bool reflected = false,
        bool ascensionDamage = false, bool officeEligible = false, bool exactPeriodic = false,
        bool flyingSwordDamage = false, bool flyingSwordInstantKill = false)
    {
        if (target.Removed || target.Hp <= 0 || target.Reserved)
            return 0;
        if (!await CanDamageCountryWarMonsterAsync(source, target))
            return 0;
        // 个人副本截止在唯一扣血入口裁决，避免死亡回调拒绝已经扣血的致命命中。
        if (DragonDungeonHelper.IsPrivateMap(target.InstanceId, target.SceneId) &&
            !DragonDungeonHelper.CanDamage(roles.Peek(session), target.InstanceId, target.SceneId,
                target.SceneOwnerActorId,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
            return 0;
        bool countryWarTotem = CountryWarIsTotem(target.InstanceId, target.Spawn.MonsterId);
        bool ascension = AscensionRoadHelper.IsMap(config, target.InstanceId, target.SceneId);
        if (ascension)
        {
            // 只读取飞升挑战状态，不复制整份角色。
            RoleInfo owner = roles.Peek(session);
            AscensionRoadChallengeState? challenge = owner.Game.AscensionRoad.Challenge;
            // 飞升神命只接受本次挑战授予的创灭技能，真伤、切割、旧毒与反伤都不能绕过。
            if (!ascensionDamage || reflected || challenge is null || challenge.CandidateWave != 0 ||
                target.SceneOwnerActorId != owner.ActorId || owner.InstanceId != target.InstanceId ||
                owner.MapId != target.SceneId ||
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= challenge.DeadlineUnixMilliseconds ||
                !IsAuthorizedAscensionRoadDamage(session, skill, sourceHandle))
                return 0;
            cut = 0;
        }
        // 衣柜取真实来源当前事实，离线毒的替代快照或宝宝快照不能借用受害者/主人衣柜。
        var appearance = AppearanceCombatHelper.Multipliers(
            sourceHandle == 0 || sourceHandle == EntityHandle(source) ? roles.Find(source.ActorId) : null,
            null, config, targetIsMonster: true);
        // 每个实际命中只在扣血入口应用一次常驻公式，切割与普伤共用绝防及最终乘区。
        Dictionary<int, double> targetAttributes = MonsterDamageAttributes(target);
        // 星盘技能按命中前真实血量与控制状态计算，不能用持续目标Buff模拟。
        decimal astrolabeMultiplier = AstrolabeHelper.DamageMultiplier(
            sourceHandle == 0 || sourceHandle == EntityHandle(source) ? roles.Find(source.ActorId) : null,
            null, config, target.Hp, target.HpMax,
            CombatEffectHelper.HasStatus(target.Combat, config, 1, 4, 9, 39, 52, 53, 63, 69));
        if (exactPeriodic)
            cut = 0;
        if (!ascension && !exactPeriodic)
        {
            IReadOnlyDictionary<int, double> attackAttributes = source.Game.Attributes;
            if (flyingSwordDamage)
            {
                // 飞剑自身290已经在基础伤害中计算，不能再加入职业普攻真伤。
                Dictionary<int, double> flyingAttributes = new(source.Game.Attributes);
                flyingAttributes.Remove(172);
                flyingAttributes.Remove(280);
                attackAttributes = flyingAttributes;
            }
            decimal adventureMultiplier = FlyingSwordCombatHelper.DamageMultiplier(
                sourceHandle == 0 || sourceHandle == EntityHandle(source) ? roles.Find(source.ActorId) : null,
                null, true);
            (damage, cut) = PermanentCombatHelper.Apply(damage, cut, attackAttributes,
                targetAttributes, reflected, appearance.TrueDamage,
                appearance.Damage * astrolabeMultiplier * adventureMultiplier);
        }
        // 封神之力仅作用于配置明确的神界怪物，不能放大普通地图或反射伤害。
        if (!ascension && !exactPeriodic && !reflected && IsSacredMonster(target))
        {
            decimal multiplier = MainlandSupportHelper.GodPowerDamageMultiplier(
                source.Game.Attributes, targetAttributes, config);
            damage = decimal.Floor(damage * multiplier);
        }
        // 487仅对满血目标追加15%生命；Boss名单未提供，type==1为明确记录的本地近似。
        RoleInfo? actualPlayer = sourceHandle == 0 || sourceHandle == EntityHandle(source)
            ? roles.Find(source.ActorId) : null;
        if (!ascension && !exactPeriodic && active && !reflected && target.HpMax > 0 && target.Hp >= target.HpMax &&
            actualPlayer is not null && actualPlayer.AccountId == source.AccountId &&
            config.TryEntry("MonstersConfig", target.Spawn.MonsterId, out JsonElement monsterConfig) &&
            CombatEffectHelper.Number(monsterConfig, "type") == 1 &&
            DressHelper.IsActive(actualPlayer, 487))
            damage += decimal.Floor(target.HpMax * .15m);
        // 防御只消费当前实体持有的护盾；切割与普伤合并吸收后再拆成两类真实飘字。
        decimal reflection = reflected || exactPeriodic ? 0 : CombatEffectHelper.ReflectionRate(target.Combat);
        // 神火只放大对应城市图腾本次实际受击，普通怪物与其他地图不受影响。
        int warMultiplier = exactPeriodic ? 1 :
            CountryWarStatueDamageMultiplier(source, target.InstanceId, target.Spawn.MonsterId);
        damage *= warMultiplier;
        cut *= warMultiplier;
        decimal shieldBefore = target.Combat.Effects.Values.Sum(value => value.Shield);
        decimal incoming = Math.Max(0, damage) + Math.Max(0, cut);
        decimal defended = ApplyMonsterCombatDefense(target, incoming);
        // 秒杀只在真实伤害许可与有效防御之后执行，无敌和完全吸收仍优先。
        bool swordExecute = flyingSwordInstantKill && !ascension && !countryWarTotem &&
            incoming > 0 && defended > 0 && !IsMonsterInvincible(target);
        if (swordExecute)
        {
            damage = Math.Max(damage, target.Hp);
            defended = Math.Max(defended, target.Hp);
        }
        // 官职斩杀只由真实角色的主动技能触发，已生效的无敌与特殊副本伤害规则仍优先。
        bool officeAttack = !ascension && !countryWarTotem && !exactPeriodic && !reflected &&
            (active || officeEligible) && (sourceHandle == 0 || sourceHandle == EntityHandle(source));
        bool officeExecute = officeAttack && incoming > 0 && defended > 0 &&
            actualPlayer is not null && actualPlayer.AccountId == source.AccountId &&
            OfficeHelper.TryExecute(actualPlayer, config, StrengthMonsterType(target), target.Hp, target.HpMax);
        if (officeExecute)
        {
            defended = Math.Max(defended, target.Hp);
            // 官职斩杀效果真实发动后广播73001，客户端据此显示hero_zhansha斩杀大字。
            await BroadcastCombatAsync(source, 2, 1,
                SkillResult(EntityHandle(source), target.Handle, 73001, -1, -1));
        }
        decimal absorbed = Math.Max(0, shieldBefore - target.Combat.Effects.Values.Sum(value => value.Shield));
        decimal normal = Math.Min(target.Hp, Math.Min(Math.Max(0, damage), defended));
        decimal cutting = Math.Min(target.Hp - normal, Math.Max(0, defended - normal));
        if (normal + cutting <= 0)
        {
            await ReflectMonsterSkillDamageAsync(session, source, target, sourceHandle, skill,
                decimal.Floor(absorbed * reflection), now, peers, depth);
            return 0;
        }
        bool lethal = normal + cutting >= target.Hp;
        decimal hpBeforeHit = target.Hp;
        int doomExperience = 0;
        RoleInfo? beforeKill = null;
        RoleInfo? afterKill = null;
        if (lethal)
        {
            int[] goddessDrops = YaochiFairylandHelper.GoddessDropGroup(config,
                target.InstanceId, target.SceneId, target.Spawn.MonsterId);
            if (goddessDrops.Length != 0)
            {
                // 持场景门预留唯一落点；等待保存确认期间仍占格，其他死亡不能挤占必掉项。
                HashSet<(int X, int Y)> occupied = SceneOccupiedCells(target.InstanceId, target.SceneId,
                    target.SceneOwnerActorId);
                (int X, int Y)[] locations = EnumerateDropPositions(config.GetMap(target.InstanceId, target.SceneId),
                        target.Spawn.X, target.Spawn.Y).Where(point => !occupied.Contains(point)).Take(1).ToArray();
                if (locations.Length == 0)
                    throw new GameplayException("地图掉落空间已满，请先拾取地面物品。");
                GroundItemInfo reserved = new()
                {
                    Uid = checked((int)Interlocked.Increment(ref nextGroundId)),
                    InstanceId = target.InstanceId, SceneId = target.SceneId,
                    SceneOwnerActorId = target.SceneOwnerActorId, ActorId = source.ActorId,
                    X = locations[0].X, Y = locations[0].Y,
                    Reserved = true, Published = false
                };
                if (!TryAddGroundItem(reserved))
                    throw new InvalidOperationException("瑶池神女预留地物编号重复。");
                target.SettlementGoddessGround = reserved;
            }
            target.Reserved = true;
            target.SettlementPreviousHp = hpBeforeHit;
            target.Hp = 0;
            target.SettlementOfficeDropRounds = 0;
            target.SettlementFlyingSwordDoubleDrop = false;
            target.SettlementFlyingSwordInstantKill = swordExecute;
            target.SettlementActorId = source.ActorId;
            target.SettlementClaim = $"death:{combatRunId}:{target.Handle}:{target.Generation}";
            // 击杀进度统一在角色候选上推进；主角、飞剑、宝宝和附属实体共用同一入口。
            Action<RoleInfo> applyKillProgress = candidate =>
            {
                if (goddessDrops.Length != 0)
                {
                    // 本地规则：完整两阶候选等概率且只抽一次，与同一死亡事实一并进入候选。
                    // 同模板只保留最近一代；预留中的怪物不能再死亡，因此不会覆盖待确认结果。
                    candidate.Game.YaochiGoddessDrops[target.Spawn.MonsterId] = new()
                    {
                        Claim = target.SettlementClaim,
                        ItemId = goddessDrops[FastRandom.GetRandomInt(0, goddessDrops.Length - 1)]
                    };
                }
                // 图腾归属必须与真实击杀同次保存，不能由客户端任务消息直接夺城。
                if (countryWarTotem)
                    ApplyCountryWarStatueHit(candidate, target);
                // 按死亡目标的真实副本类型登记一次击杀，额外掉落不重复推进悬赏。
                GameplayEventHelper.OnEvent(candidate, config,
                    new GameplayEvent("monster-kill", target.Spawn.MonsterId, 1, target.SceneId,
                        config.GetMap(target.InstanceId, target.SceneId).InstanceType));
                if (swordExecute)
                {
                    // 秒杀任务与398双爆事实只由该角色候选推进，结果不明时不重新抽奖励。
                    GameplayEventHelper.OnEvent(candidate, config,
                        new GameplayEvent("flying-sword-instant-kill", target.Spawn.MonsterId, 1,
                            target.SceneId, config.GetMap(target.InstanceId, target.SceneId).InstanceType));
                    target.SettlementFlyingSwordDoubleDrop =
                        FlyingSwordCombatHelper.HasPrivilege(candidate, 398);
                }
                // 吞噬按击杀者所属角色推进，主角、飞剑、宝宝和附属实体共用此入口。
                doomExperience = MainlandSupportHelper.OnDoomMonsterKilled(candidate, config, target.SceneId);
                // 副本进度进入角色候选；普通死亡不靠永久领取键去重，场景实体的预留保证只结算一次。
                ApplyDragonDungeonMonsterKill(candidate, target);
                ApplyAscensionRoadMonsterKill(candidate, target);
                ApplyStrongerWorldMonsterKill(candidate, target);
                // 图腾归属与真实击杀同次保存，不能由客户端任务消息直接夺城。
                CountryWarOnMonsterKilled(candidate, target.InstanceId, target.Spawn.MonsterId);
                // 个人禁地按实际击杀提交次数，入场与失败退出不提前消耗。
                StrongerTreasureMapHelper.ApplyKill(candidate, target.InstanceId,
                    target.SceneId, target.SceneOwnerActorId);
                // 名刀收益与官职再爆判定归入本次击杀推进，机器人沿同一真实击杀入口。
                if (!countryWarTotem && candidate.ActorId == source.ActorId &&
                    IsStrengthRewardMonster(target))
                {
                    BladeHelper.ApplyKill(candidate, config, session.IsOfflineRobot);
                    target.SettlementOfficeDropRounds =
                        DropRuleHelper.Roll(OfficeHelper.AdditionalDropChance(
                            candidate, config, StrengthMonsterType(target))) ? 1 : 0;
                }
            };
            try
            {
                long lethalVisualSource = sourceHandle == 0 ? EntityHandle(source) : sourceHandle;
                // 预留成功后先确认客户端命中和目标离场，不让落库等待继续触发同一目标的自动攻击。
                if (normal > 0)
                {
                    await BroadcastCombatAsync(source, 0, 32,
                        BloodResult(target.Handle, lethalVisualSource, normal, skill,
                            flyingSwordDamage ? 8 : critical ? 2 : 1));
                }
                if (cutting > 0)
                {
                    await BroadcastCombatAsync(source, 0, 32,
                        BloodResult(target.Handle, lethalVisualSource, cutting, skill, 2048));
                }
                await BroadcastCombatAsync(source, 0, 24, HealthResult(target.Handle, 0));
                if (swordExecute)
                {
                    // 飞剑秒杀确认后补一条16号血字；伤害必须非零，否则客户端getConfigType会直接丢弃，客户端按Together分支只显示秒杀词条不显示数字。
                    await BroadcastCombatAsync(source, 0, 32,
                        BloodResult(target.Handle, lethalVisualSource, normal, 282000, 16));
                    // 81/6保留为飞剑系统通知，不参与血字飘字渲染。
                    await BroadcastCombatAsync(source, 81, 6, PacketHelper.Write(output =>
                    {
                        output.WriteTag(1, Google.Protobuf.WireFormat.WireType.Fixed64);
                        output.WriteDouble(target.Handle);
                    }));
                }
                using (GameByteWriter removed = new())
                {
                    removed.Double(target.Handle);
                    await BroadcastCombatAsync(source, 0, 10, removed.ToArray());
                }
                if (countryWarTotem)
                {
                    // 图腾归属是跨玩家事实，必须同步保存后再确认击杀。
                    beforeKill = roles.Peek(session);
                    afterKill = await CommitGameplayAsync(session, applyKillProgress,
                        target.SettlementClaim, notify: false);
                }
                else
                {
                    // 普通击杀只推进内存候选，由周期存档批量落库，不再阻塞派发线程。
                    (beforeKill, afterKill) = await ApplyMemoryProgressAsync(session, applyKillProgress);
                }
            }
            catch (SaveUncertainException) { throw; }
            catch
            {
                ReleaseGoddessGround(target);
                target.Hp = hpBeforeHit;
                target.Reserved = false;
                target.SettlementPreviousHp = 0;
                target.SettlementOfficeDropRounds = 0;
                target.SettlementFlyingSwordDoubleDrop = false;
                target.SettlementFlyingSwordInstantKill = false;
                // 明确失败时恢复场景权威状态，客户端已收到的移除由0/4完整状态撤销。
                await BroadcastCombatAsync(source, 0, 4, MonsterState(target));
                throw;
            }
            target.Reserved = false;
            target.SettlementPreviousHp = 0;
        }
        else if (countryWarTotem)
        {
            // 非致命攻击也属于真实参与和图腾任务，必须保存后才确认这一击。
            await CommitGameplayAsync(session, candidate => ApplyCountryWarStatueHit(candidate, target));
        }
        target.Hp = lethal ? 0 : target.Hp - normal - cutting;
        RefreshMonsterThreat(target, source, sourceHandle, now);
        List<GroundItemInfo> drops = [];
        if (target.Hp <= 0)
        {
            target.RespawnAt = RespawnTime(target, now);
            target.TargetActorId = 0;
            target.TargetAccountId = 0;
            target.TargetEntityHandle = 0;
            ResetMonsterAoi(target);
            target.Combat.Effects.Clear();
            target.Combat.ShieldSlows.Clear();
            target.HasCombatEffects = false;
            // 掉落读取已发布的击杀候选，不再复制整份角色。
            drops = CreateDrops(target, roles.Peek(session));
        }
        else if (active)
        {
            await ApplyAttackPassivesAsync(session, source, target, now);
            await ApplyDirectMonsterEffectsAsync(source, target, skill, now);
        }
        long visualSource = sourceHandle == 0 ? EntityHandle(source) : sourceHandle;
        if (!lethal && normal > 0)
        {
            // 飞剑命中沿用原生8号“feijian”血字样式，普通命中仍按普通/暴击区分。
            await BroadcastCombatAsync(source, 0, 32,
                BloodResult(target.Handle, visualSource, normal, skill,
                    flyingSwordDamage ? 8 : critical ? 2 : 1));
        }
        if (!lethal && cutting > 0)
        {
            await BroadcastCombatAsync(source, 0, 32,
                BloodResult(target.Handle, visualSource, cutting, skill, 2048));
        }
        if (!lethal)
            await BroadcastCombatAsync(source, 0, 24, HealthResult(target.Handle, target.Hp));
        // 击杀事实已经提交；先让本次伤害到达客户端，角色差分排入后台通知队列避免阻塞账号门。
        if (beforeKill is not null && afterKill is not null)
            EnqueueCommittedGameplayNotification(session, beforeKill, afterKill);
        foreach (GroundItemInfo[] batch in drops.Chunk(128))
            await BroadcastCombatAsync(source, 1, 72, DropState(batch));
        if (target.Hp <= 0)
        {
            if (!lethal)
            {
                using GameByteWriter removed = new();
                removed.Double(target.Handle);
                await BroadcastCombatAsync(source, 0, 10, removed.ToArray());
            }
            if (doomExperience > 0)
                await SendDoomMonsterDropAsync(session, roles.Peek(session), doomExperience,
                    target.Spawn.X, target.Spawn.Y);
            if (countryWarTotem)
                await ReviveCountryWarTotemAsync(target);
            await PublishBossSceneStateAsync(target);
        }
        await ReflectMonsterSkillDamageAsync(session, source, target, sourceHandle, skill,
            decimal.Floor((normal + cutting + absorbed) * reflection), now, peers, depth);
        return normal + cutting;
    }

    /// <summary>只接受配置中存在且没有被动声明的主动伤害段，持续效果必须显式保持不具备斩杀资格。</summary>
    /// <param name="skill">本次原子技能或根技能编号。</param>
    /// <returns>可作为主动命中来源时为真。</returns>
    private bool IsStrengthActiveSkill(int skill) =>
        config.TryEntry("SkillsConfig", skill, out JsonElement entry) &&
        !entry.TryGetProperty("passive", out _) && !SweepSkillHelper.IsSkill(skill);

    /// <summary>从固定怪物模板取得真实分类，不从名称、血量或刷新来源猜测精英及至尊身份。</summary>
    /// <param name="monster">本次实际受击或死亡实体。</param><returns>客户端怪物类型。</returns>
    private int StrengthMonsterType(MonsterInfo monster) =>
        CombatEffectHelper.Number(config.Entry("MonstersConfig", monster.Spawn.MonsterId), "type");

    /// <summary>普通敌怪及专属副本敌怪沿同一收益入口，排除图腾、守卫、召唤与战场设施。</summary>
    /// <param name="monster">本次已经通过伤害许可的真实死亡实例。</param>
    /// <returns>属于可获得名刀杀怪收益的敌怪时为真。</returns>
    private bool IsStrengthRewardMonster(MonsterInfo monster) =>
        !CountryWarIsTotem(monster.InstanceId, monster.Spawn.MonsterId) &&
        StrengthMonsterType(monster) is 0 or 1 or 10 or 11 or 16 or 21 or 22 or 24 or 25;

    /// <summary>沿已学来源解析真实SkillsConfig，不依据技能编号范围开放战斗效果。</summary>
    /// <param name="role">攻击角色。</param><param name="skill">请求技能号。</param>
    /// <returns>已学且具备本地实现的主动技能配置。</returns>
    private JsonElement GetExecutableSkill(RoleInfo role, int skill)
    {
        if (!SkillHelper.SkillIds(role, config).Contains(skill))
            throw new GameplayException("技能尚未学习或其战斗机制尚未接通。");
        if (!config.TryEntry("SkillsConfig", skill, out JsonElement entry) ||
            !IsExecutableCombatSkill(entry))
            throw new GameplayException("该技能包含尚未接通的持续效果或特殊实体机制。");
        return entry;
    }

    /// <summary>为服务端攻击和客户端可施放列表共用同一能力判定，不凭技能编号维护另一套白名单。</summary>
    /// <param name="entry">SkillsConfig真实技能项。</param>
    /// <returns>伤害、效果与目标选择均已接通时为真。</returns>
    private bool IsExecutableCombatSkill(JsonElement entry) =>
        entry.ValueKind == JsonValueKind.Object &&
        CanExecuteSkillClosure(CombatEffectHelper.Number(entry, "id"), new HashSet<int>());

    /// <summary>识别配置明确指定友方或敌方目标、且所有持续效果都已支持的技能。</summary>
    /// <param name="entry">真实SkillsConfig技能项。</param>
    /// <returns>calcType为零且目标效果完整可执行时为真。</returns>
    private bool IsExecutableTargetEffectSkill(JsonElement entry)
    {
        if (CombatEffectHelper.Number(entry, "calcType", -1) != 0 ||
            CombatEffectHelper.Number(entry, "castType", -1) is not (1 or 2) ||
            CombatEffectHelper.Number(entry, "affectCount", 1) != 1 ||
            entry.TryGetProperty("selfEff", out _) ||
            !HasFreeCombatSkillCost(entry) ||
            !entry.TryGetProperty("tarEff", out JsonElement effects) ||
            effects.ValueKind != JsonValueKind.Array || effects.GetArrayLength() == 0)
            return false;
        int castType = CombatEffectHelper.Number(entry, "castType");
        return effects.EnumerateArray().All(effect =>
            IsSupportedEffect(effect.GetInt32()) &&
            CombatEffectHelper.Number(config.Entry("EffectsConfig", effect.GetInt32()), "isBuff", -1) == (castType == 1 ? 1 : 0));
    }

    /// <summary>仅开放使用明确自身施法类型且所有效果均可结算的配置技能。</summary>
    /// <param name="entry">SkillsConfig技能项。</param>
    /// <returns>为已支持自身效果技能时为真。</returns>
    private bool IsExecutableSelfEffectSkill(JsonElement entry)
    {
        if (CombatEffectHelper.Number(entry, "calcType", -1) != 0 ||
            CombatEffectHelper.Number(entry, "castType", -1) != 3 ||
            CombatEffectHelper.Number(entry, "affectCount", 1) != 1 ||
            !HasFreeCombatSkillCost(entry) ||
            entry.TryGetProperty("tarEff", out _) ||
            !entry.TryGetProperty("selfEff", out JsonElement effects) ||
            effects.ValueKind != JsonValueKind.Array || effects.GetArrayLength() == 0)
            return false;
        return effects.EnumerateArray().All(effect => IsSupportedEffect(effect.GetInt32()));
    }

    /// <summary>本轮新效果入口只接通免费施法，不忽略配置中的魔法或道具消耗。</summary>
    /// <param name="entry">技能原始配置。</param>
    /// <returns>未配置施法成本或明确成本为零时为真。</returns>
    private static bool HasFreeCombatSkillCost(JsonElement entry) =>
        !entry.TryGetProperty("castCost", out JsonElement cost) ||
        cost.ValueKind == JsonValueKind.Object &&
        cost.TryGetProperty("value", out JsonElement value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int amount) && amount == 0;

    /// <summary>按自身目标技能配置消费冷却并施加已确认Buff，不把自施法误作PK。</summary>
    /// <param name="session">持有自身账号门及当前场景门的会话。</param>
    /// <param name="role">当前角色快照。</param><param name="skill">请求技能号。</param>
    /// <returns>冷却、效果与面板同步完成的任务。</returns>
    private async Task CastSelfCombatSkillOwnedAsync(ClientSession session, RoleInfo role, int skill)
    {
        JsonElement entry = GetExecutableSkill(role, skill);
        if (!IsExecutableSelfEffectSkill(entry) ||
            CombatEffectHelper.Number(entry, "castType", -1) != 3)
            throw new GameplayException("该技能不是已支持的自身效果技能。");
        JsonElement description = SkillDescription(entry);
        long now = Environment.TickCount64;
        if (!TryUseCombatCooldown(session, role, entry, description, skill, now))
            return;
        // 自身技能打断移动时同样先结算已广播路径，保证广播和结算使用同一权威坐标。
        CompleteMovement(session);
        // 自施法已持账号门，广播和效果来源直接读取权威角色，避免克隆整角色。
        role = roles.Peek(session);
        await BroadcastCombatAsync(role, 2, 1,
            SkillResult(EntityHandle(role), EntityHandle(role), skill, role.X, role.Y));
        if (!entry.TryGetProperty("selfEff", out JsonElement effects))
            return;
        foreach (JsonElement effect in effects.EnumerateArray())
            await AddRoleCombatEffectAsync(session, role, skill, effect.GetInt32(), now);
    }

    /// <summary>按配置目标阵营和范围施加治疗或伤害效果，不将友方技能误判为PK。</summary>
    /// <param name="sourceSession">持攻击者账号门的来源会话。</param>
    /// <param name="targetSession">持目标账号门的准确会话。</param><param name="source">来源角色。</param>
    /// <param name="target">目标角色。</param><param name="skill">技能编号。</param>
    /// <param name="centerX">请求中心X。</param><param name="centerY">请求中心Y。</param>
    /// <returns>技能广播、效果应用与属性同步完成。</returns>
    private async Task CastRoleTargetSkillOwnedAsync(ClientSession sourceSession, ClientSession targetSession,
        RoleInfo source, RoleInfo target, int skill, int centerX, int centerY)
    {
        JsonElement entry = GetExecutableSkill(source, skill);
        if (IsExecutableSelfEffectSkill(entry))
        {
            if (source.ActorId != target.ActorId)
                throw new GameplayException("自身效果技能不能指定其他角色。");
            await CastSelfCombatSkillOwnedAsync(sourceSession, source, skill);
            return;
        }
        if (!IsExecutableTargetEffectSkill(entry))
            throw new GameplayException("该技能不是已支持的角色目标效果技能。");
        int castType = CombatEffectHelper.Number(entry, "castType");
        // 原生Friend选择器仅遍历同一master的角色；当前只有主角色，不推断玩家间友军关系。
        if (castType == 1 ? source.ActorId != target.ActorId ||
            source.InstanceId != target.InstanceId ||
            source.MapId != target.MapId || target.Hp <= 0 ||
            SceneOwnerActorId(source) != SceneOwnerActorId(target)
            : !CanAttackPlayer(source, target))
            throw new GameplayException("技能目标不符合客户端配置的友敌关系或PK规则。");
        JsonElement description = SkillDescription(entry);
        if (Distance(source.X, source.Y, target.X, target.Y) >
                CombatEffectHelper.Number(description, "castRange", 1) ||
            centerX != -1 && centerY != -1 && Distance(centerX, centerY, target.X, target.Y) > 1)
            throw new GameplayException("角色目标不在技能施法范围内。");
        long now = Environment.TickCount64;
        if (!TryUseCombatCooldown(sourceSession, source, entry, description, skill, now))
            return;
        sourceSession.Movement = null;
        await BroadcastCombatAsync(source, 2, 1,
            SkillResult(EntityHandle(source), EntityHandle(target), skill, centerX, centerY));
        if (entry.TryGetProperty("tarEff", out JsonElement effects))
            foreach (JsonElement effect in effects.EnumerateArray())
                await AddRoleCombatEffectAsync(targetSession, source, skill, effect.GetInt32(), now);
    }

    /// <summary>列举本角色已学且服务端能够执行的主动技能，供本地启动适配选择真实技能。</summary>
    /// <param name="role">当前角色快照。</param>
    /// <returns>通过同一后端能力判定的已学技能编号。</returns>
    private int[] ExecutableCombatSkillIds(RoleInfo role) =>
        SkillHelper.SkillIds(role, config).Where(id =>
            config.TryEntry("SkillsConfig", id, out JsonElement entry) &&
            IsExecutableCombatSkill(entry)).ToArray();

    /// <summary>读取技能说明项，冷却与距离只取真实desc配置。</summary>
    /// <param name="skill">技能配置。</param><returns>真实技能说明项。</returns>
    private JsonElement SkillDescription(JsonElement skill)
    {
        int desc = CombatEffectHelper.Number(skill, "desc");
        if (!config.TryEntry("SkillsDescConfig", desc, out JsonElement value))
            throw new GameplayException("技能冷却和施法距离缺少说明配置。");
        return value;
    }

    /// <summary>先校验全局与技能独立冷却，技能类别和毫秒数均取客户端真实说明。</summary>
    /// <param name="session">准确会话。</param><param name="role">当前角色。</param>
    /// <param name="skillConfig">技能配置。</param><param name="description">说明配置。</param>
    /// <param name="skill">真实技能号。</param><param name="now">单调毫秒。</param>
    /// <param name="peers">已锁定的同场景会话；缺省时不计算神盾反制。</param>
    /// <returns>冷却成功消费时为真。</returns>
    private bool TryUseCombatCooldown(ClientSession session, RoleInfo role, JsonElement skillConfig,
        JsonElement description, int skill, long now, ClientSession[]? peers = null)
    {
        double reduction = Math.Clamp(role.Game.Attributes.GetValueOrDefault(162) +
            role.Game.Attributes.GetValueOrDefault(225), 0, 10000);
        long skillCooldown = checked((long)Math.Ceiling(
            SkillUiRuleHelper.CooldownMilliseconds(role, config, skill,
                CombatEffectHelper.Number(description, "cd")) * (1 - reduction / 10000)));
        double shieldSlow = peers is null ? 1 :
            MagicShieldAttackSpeedMultiplier(role.Combat, role, peers, now);
        // 客户端普攻实际间隔约170ms（含攻速与本地动画缩放），公共冷却只保留攻速理论间隔的35%，给客户端留足余量。
        double publicCooldown = Math.Max(1,
            (1_000_000 / Math.Max(1, role.Game.Attributes.GetValueOrDefault(73)) * 0.35) /
            shieldSlow);
        bool ignoresPublic = CombatEffectHelper.Number(skillConfig, "noPublicCD") == 1;
        bool accepted = roles.TryUseSkill(session, skill / 1000, now, skillCooldown,
            checked((long)Math.Ceiling(publicCooldown)), ignoresPublic);
        return accepted;
    }

    /// <summary>按配置技能主属性、减防、暴击与本地切割规则生成单目标伤害分量。</summary>
    /// <param name="role">攻击角色。</param><param name="monster">目标怪物。</param>
    /// <param name="skill">真实技能配置。</param><param name="skillId">技能编号。</param>
    /// <returns>普伤/暴击伤害与仅主动攻击附带的切割分量。</returns>
    private List<(MonsterInfo Target, decimal Damage, bool Critical, decimal Cut, int Skill)>
        CalculateMonsterHits(RoleInfo role, MonsterInfo monster, JsonElement skill, int skillId)
    {
        JsonElement args = skill.GetProperty("args");
        int attackType = CombatEffectHelper.Number(args, "attr", role.Job switch
        {
            1 => 4, 2 => 6, _ => 8
        });
        int defenseType = attackType is 4 or 5 ? 10 : 12;
        double attack = RollRoleAttack(role.Game.Attributes.GetValueOrDefault(attackType),
            role.Game.Attributes.GetValueOrDefault(attackType + 1));
        double coefficient = CombatEffectHelper.Value(args, "a", 1);
        int enhancementType = CombatEffectHelper.Number(args, "d", -1);
        double enhancement = role.Game.Attributes.GetValueOrDefault(enhancementType);
        double defense = Average(CurrentMonsterAttribute(monster, defenseType),
            CurrentMonsterAttribute(monster, defenseType + 1));
        double raw = attack * coefficient * (1 + enhancement / 10000d) - defense;
        decimal damage = Math.Max(config.Combat.MinimumDamage,
            decimal.Floor((decimal)Math.Max(0, raw)));
        bool critical = RollCritical(role.Game.Attributes.GetValueOrDefault(79));
        if (critical)
        {
            Dictionary<int, double> inputs = new(role.Game.Attributes) { [82] = 0, [84] = 0 };
            damage = CriticalDamage(damage, inputs, out _);
        }
        // 抵扣绝防和处理最终乘区之前不能按剩余生命裁剪，最终扣血入口统一处理无敌与生命上限。
        // 法象662是独立的刀刀切割，仅在此主动打怪入口追加，不写入常驻68。
        decimal cut = Math.Max(0, (decimal)role.Game.Attributes.GetValueOrDefault(68)) +
            Math.Max(0, (decimal)role.Game.Attributes.GetValueOrDefault(662));
        return [(monster, damage, critical, cut, skillId)];
    }

    /// <summary>按指定暴击率执行均匀独立判定。</summary>
    /// <param name="chance">暴击率万分比。</param><returns>本次触发暴击时为真。</returns>
    private static bool RollCritical(double chance) =>
        Random.Shared.Next(10000) < (int)Math.Clamp(Math.Truncate(chance), 0, 10000);

    /// <summary>执行本地固定暴伤及倍率规则：暴击基础翻倍后加固定暴伤，再乘至少1的倍率。</summary>
    /// <param name="damage">减防后的非负伤害。</param><param name="attributes">重算属性。</param>
    /// <param name="bonus">固定暴伤与暴伤加成差值。</param><returns>暴击最终伤害。</returns>
    private static decimal CriticalDamage(decimal damage, Dictionary<int, double> attributes, out decimal bonus)
    {
        decimal fixedBonus = Math.Max(0, (decimal)attributes.GetValueOrDefault(81) -
            (decimal)attributes.GetValueOrDefault(82));
        decimal multiplier = Math.Max(1, (decimal)(attributes.GetValueOrDefault(83) -
            attributes.GetValueOrDefault(84)) / 10000m);
        bonus = fixedBonus;
        return decimal.Floor((damage * 2 + fixedBonus) * multiplier);
    }

    /// <summary>按服务器时间计算场景安全区及对方PK抗性后结算角色受击。</summary>
    /// <param name="sourceSession">持攻击者账号门的准确连接。</param><param name="targetSession">持受击者账号门。</param>
    /// <param name="source">攻击快照。</param><param name="target">受击快照。</param>
    /// <param name="skill">客户端技能编号。</param><param name="centerX">施法中心X。</param>
    /// <param name="centerY">施法中心Y。</param>
    /// <returns>双方存档及战斗同步完成的任务。</returns>
    private async Task AttackPlayerOwnedAsync(ClientSession sourceSession, ClientSession targetSession,
        RoleInfo source, RoleInfo target, int skill, int centerX, int centerY)
    {
        JsonElement skillConfig = GetExecutableSkill(source, skill);
        if (IsExecutableTargetEffectSkill(skillConfig))
        {
            await CastRoleTargetSkillOwnedAsync(sourceSession, targetSession, source, target,
                skill, centerX, centerY);
            return;
        }
        if (IsExecutableSelfEffectSkill(skillConfig))
            throw new GameplayException("自身效果技能必须选择当前角色。");
        JsonElement description = SkillDescription(skillConfig);
        if (source.Hp <= 0 || !CombatEffectHelper.CanCast(source, config) ||
            CombatEffectHelper.HasStatus(target, config, 0, 60))
            return;
        if (Distance(source.X, source.Y, target.X, target.Y) >
                CombatEffectHelper.Number(description, "castRange", 1) ||
            centerX != -1 && centerY != -1 && Distance(centerX, centerY, target.X, target.Y) > 1)
            throw new GameplayException("玩家目标不在技能攻击范围内。");
        long now = Environment.TickCount64;
        if (!TryUseCombatCooldown(sourceSession, source, skillConfig, description, skill, now))
            return;
        JsonElement args = skillConfig.GetProperty("args");
        int attackType = CombatEffectHelper.Number(args, "attr", source.Job switch
        {
            1 => 4, 2 => 6, _ => 8
        });
        int defenseType = attackType is 4 or 5 ? 10 : 12;
        double attack = RollRoleAttack(source.Game.Attributes.GetValueOrDefault(attackType),
            source.Game.Attributes.GetValueOrDefault(attackType + 1));
        double coefficient = CombatEffectHelper.Value(args, "a", 1);
        int enhancementType = CombatEffectHelper.Number(args, "d", -1);
        double raw = attack * coefficient *
            (1 + source.Game.Attributes.GetValueOrDefault(enhancementType) / 10000d) -
            Average(target.Game.Attributes.GetValueOrDefault(defenseType),
                target.Game.Attributes.GetValueOrDefault(defenseType + 1));
        // 普伤保留decimal到承伤入口，避免超过21亿的攻击被旧PK分支提前截断。
        decimal normal = Math.Max(config.Combat.MinimumDamage, decimal.Floor((decimal)Math.Max(0, raw)));
        bool critical = RollCritical(Math.Clamp(source.Game.Attributes.GetValueOrDefault(79) -
            target.Game.Attributes.GetValueOrDefault(80), 0, 10000));
        Dictionary<int, double> criticalInputs = new(source.Game.Attributes)
        {
            [82] = target.Game.Attributes.GetValueOrDefault(82),
            [84] = target.Game.Attributes.GetValueOrDefault(84)
        };
        decimal result = critical ? CriticalDamage(normal, criticalInputs, out _) : normal;
        // PK增减伤为用户批准的本地万分比规则；在技能减防及暴击之后应用。
        result = decimal.Floor(result * Math.Max(0, 1 +
            (decimal)(source.Game.Attributes.GetValueOrDefault(93) -
                target.Game.Attributes.GetValueOrDefault(94)) / 10000m));
        sourceSession.Movement = null;
        targetSession.Movement = null;
        ClientSession[] peers = CombatEffectParticipants(source, targetSession);
        SkillContext context = MakeSkillContext(source, skill, EntityHandle(source), EntityHandle(target),
            target.X, target.Y, now, FindSkillTarget(source, EntityHandle(target), peers));
        SkillCastRuntime runtime = new() { Context = context, Chain = new SkillExecution(skill) };
        // 旧单目标入口也进入唯一扣血结算，避免绕过护盾、创灭和复活来源。
        await SettleRoleSkillDamageAsync(sourceSession, targetSession, runtime, context, skill,
            result, critical, peers, 0, false);
        // 目标账号门已锁定，广播只读最新引用，不再为取句柄克隆整角色。
        RoleInfo updatedTarget = roles.Peek(targetSession);
        await BroadcastCombatAsync(source, 2, 1,
            SkillResult(EntityHandle(source), EntityHandle(updatedTarget), skill, centerX, centerY));
        if (updatedTarget.Hp > 0)
        {
            if (SkillHelper.AllSkillIds(source, config).Contains(107020000))
                foreach (int effect in new[] { 107021000, 107022000, 107023000 })
                    await AddRoleCombatEffectAsync(targetSession, source, 107020000, effect, now);
            if (skillConfig.TryGetProperty("tarEff", out JsonElement effects))
                foreach (JsonElement effect in effects.EnumerateArray())
                    await AddRoleCombatEffectAsync(targetSession, source, skill, effect.GetInt32(), now);
        }
    }

    /// <summary>补齐怪物伤害公式的属性，即使模板缺省也允许自身效果提供真伤或最终增减伤。</summary>
    /// <param name="monster">持场景门的真实怪物。</param>
    /// <returns>含模板面板及四项公共伤害属性的独立快照。</returns>
    private Dictionary<int, double> MonsterDamageAttributes(MonsterInfo monster)
    {
        Dictionary<int, double> result = MonsterEffectAttributes(monster);
        // 模板没有该属性不等于当前效果没有贡献，不能只枚举模板键后遗漏临时伤害能力。
        foreach (int type in new[] { 85, 86, 172, 173, 187, 188, 215, 216, 280, 281, 293, 294, 798, 838, 839 })
            result[type] = CurrentMonsterAttribute(monster, type);
        return result;
    }

    /// <summary>只认SacredCondConfig真实神界场景及其怪物目录，不按地图名称推断封神之力资格。</summary>
    /// <param name="monster">持场景门的本次受击怪物。</param>
    /// <returns>属于26401至26405神界场景的配置怪物时为真。</returns>
    private bool IsSacredMonster(MonsterInfo monster)
    {
        if (monster.InstanceId is < 26401 or > 26405)
            return false;
        foreach (JsonProperty entry in config.Table("SacredCondConfig").EnumerateObject())
        {
            JsonElement row = entry.Value;
            if (CombatEffectHelper.Number(row, "fbId") != monster.InstanceId ||
                !row.TryGetProperty("monsterData", out JsonElement data))
                continue;
            return data.EnumerateArray().Any(value =>
                CombatEffectHelper.Number(value, "monsterId") == monster.Spawn.MonsterId);
        }
        return false;
    }

    /// <summary>取怪物模板属性并叠加有效同属性效果，毒减防到期后自然恢复模板值。</summary>
    /// <param name="monster">目标实例。</param><param name="type">真实属性号。</param>
    /// <returns>不能为负的当前属性。</returns>
    private double CurrentMonsterAttribute(MonsterInfo monster, int type)
    {
        double baseline = MonsterAttribute(config.Entry("MonstersConfig", monster.Spawn.MonsterId), type);
        double result = baseline;
        // 模板属性映射按编号缓存，复制一份供效果增量计算，避免每次重建分组。
        Dictionary<int, double> inputs = new(config.MonsterBaseAttributes(monster.Spawn.MonsterId));
        long now = Environment.TickCount64;
        foreach (CombatEffectInfo effect in monster.Combat.Effects.Values)
        {
            if (effect.ExpiresAt <= now)
                continue;
            JsonElement definition = config.Entry("EffectsConfig", effect.Id);
            int effectType = CombatEffectHelper.Number(definition, "type");
            if (effectType is not (3 or 21 or 23 or 25 or 28 or 32))
                continue;
            JsonElement args = definition.GetProperty("args");
            int output = effectType is 23 or 25 ? CombatEffectHelper.Number(args, "f") :
                effectType == 32 ? CombatEffectHelper.Number(args, "b") :
                CombatEffectHelper.Number(args, "d", CombatEffectHelper.Number(args, "b"));
            // 剑修53090002按当前UI由下面的三攻增量处理，不再消费旧74攻速字段。
            if (output != type || effect.Id == 53090002)
                continue;
            result += CombatEffectHelper.AttributeDelta(effect, definition, inputs, 1, config);
        }
        result += CombatEffectHelper.UiAttributeDelta(monster.Combat, type, baseline);
        result += CelestialDharmakayaCombatHelper.DualDefenseDelta(monster.Combat, config, type, baseline, now);
        return Math.Max(0, result);
    }

    /// <summary>读取怪物临时状态中的无敌标记，持续毒和直接伤害均调用同一判断。</summary>
    /// <param name="monster">目标实例。</param><returns>存在有效无敌或无伤状态时为真。</returns>
    private bool IsMonsterInvincible(MonsterInfo monster) => HasMonsterCombatStatus(monster, 0, 60);

    /// <summary>从当前怪物效果查询有效控制状态，攻击与无敌共用同一配置解释。</summary>
    /// <param name="monster">目标怪物实例。</param><param name="statuses">要检查的真实状态号。</param>
    /// <returns>存在未到期状态时为真。</returns>
    private bool HasMonsterCombatStatus(MonsterInfo monster, params int[] statuses) =>
        monster.Combat.Effects.Values.Any(effect => effect.ExpiresAt > Environment.TickCount64 &&
            config.TryEntry("EffectsConfig", effect.Id, out JsonElement definition) &&
            CombatEffectHelper.Number(definition, "type") == 4 &&
            definition.TryGetProperty("args", out JsonElement args) &&
            statuses.Contains(CombatEffectHelper.Number(args, "i", -1)));

    /// <summary>按配置的目标数与圆形/直线范围选怪；未确认的数字范围仅允许主目标。</summary>
    /// <param name="source">攻击者。</param><param name="primary">已验证主目标。</param>
    /// <param name="skill">技能配置。</param><returns>稳定主目标优先的本场景存活目标。</returns>
    private IEnumerable<MonsterInfo> MonsterSkillTargets(RoleInfo source, MonsterInfo primary, JsonElement skill)
    {
        yield return primary;
        int maximum = Math.Clamp(CombatEffectHelper.Number(skill, "affectCount", 1), 1, 128);
        if (maximum == 1 || !skill.TryGetProperty("affectRange", out JsonElement area) ||
            area.ValueKind != JsonValueKind.Object || !area.TryGetProperty("param", out JsonElement parameters) ||
            parameters.GetArrayLength() == 0)
            yield break;
        int type = CombatEffectHelper.Number(area, "type");
        int radius = parameters[0].GetInt32();
        int centerX = CombatEffectHelper.Number(area, "center") == 1 ? primary.Spawn.X : source.X;
        int centerY = CombatEffectHelper.Number(area, "center") == 1 ? primary.Spawn.Y : source.Y;
        int count = 1;
        foreach (MonsterInfo candidate in monsters[(source.InstanceId, source.MapId, SceneOwnerActorId(source))]
                     .Where(value => !ReferenceEquals(value, primary) && value.Hp > 0 && !value.Reserved)
                     .OrderBy(value => Distance(value.Spawn.X, value.Spawn.Y, centerX, centerY))
                     .ThenBy(value => value.Handle))
        {
            if (count >= maximum)
                yield break;
            long dx = candidate.Spawn.X - centerX, dy = candidate.Spawn.Y - centerY;
            bool inside = type == 1 && dx * dx + dy * dy <= (long)radius * radius;
            if (type == 3)
            {
                // type3 param[长度,0]为朝向主目标的单格射线，按格向量验证前方而不穿越后方。
                int directionX = Math.Sign(primary.Spawn.X - source.X);
                int directionY = Math.Sign(primary.Spawn.Y - source.Y);
                long along = dx * directionX + dy * directionY;
                inside = along > 0 && Distance(centerX, centerY, candidate.Spawn.X, candidate.Spawn.Y) <= radius &&
                    Math.Abs(dx * directionY - dy * directionX) == 0;
            }
            if (!inside)
                continue;
            count++;
            yield return candidate;
        }
    }
}
