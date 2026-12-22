using System.Collections.Concurrent;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>国战召唤令的候选扣物、场景容量预留及真实独立召唤实体。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>尚未发布的实体占用场景名额；不明保存保留至账号确认或离线清理。</summary>
    private readonly ConcurrentDictionary<long, SkillSummonInfo> countryWarSummonReservations = [];

    /// <summary>按固定C143/32创建真实帮手；扣物前预留容量和落点，保存后才发布实体。</summary>
    /// <param name="session">持账号门的准确角色会话。</param>
    /// <param name="request">固定剧本召唤项目序号。</param>
    /// <returns>扣物保存、实体和物品通知完成的任务。</returns>
    private async Task SummonCountryWarAsync(ClientSession session, Protocol.c2sCountryWarSummon request)
    {
        RoleInfo before = roles.Get(session);
        CountryWarStateInfo state = CountryWarHelper.RequireCapture(before.Clone(), config);
        if (!IsCombatOwner(session) || before.Hp <= 0 ||
            !CountryWarHelper.Cities(config, state.Story).Contains(before.InstanceId))
            throw new GameplayException("只能在国战场景中召唤帮手。");
        JsonElement definition = CountryWarHelper.Prop(
            CountryWarHelper.Row(config, "NationalWarSummonConfig", state.Story), request.Id.ToString());
        int templateId = CountryWarHelper.Int(definition, "monId");
        if (request.Id is < 1 or > 4 || templateId <= 0 ||
            !config.TryEntry("MonstersConfig", templateId, out JsonElement template))
            throw new GameplayException("国战召唤项目不存在。");
        JsonElement ai = config.Table("AiCfgClient").GetProperty(CountryWarHelper.Int(template, "ai").ToString());
        int[] skills = ai.GetProperty("skills").EnumerateArray().Select(value => value.GetInt32()).ToArray();
        if (skills.Length != 2 || skills.Any(skill =>
                !config.TryEntry("SkillsConfig", skill, out JsonElement row) ||
                CountryWarHelper.Int(row, "isCountryWar") != 1 ||
                row.TryGetProperty("tarEff", out JsonElement effects) &&
                effects.EnumerateArray().Any(effect => !CanExecuteSkillEffect(effect.GetInt32(), []))))
            throw new GameplayException("国战帮手技能配置不完整。");
        RewardInfo[] costs = RewardHelper.Read(CountryWarHelper.Prop(definition, "cost"));
        if (costs.Length == 0) throw new GameplayException("国战召唤消耗配置缺失。");

        SkillSummonInfo summon;
        SemaphoreSlim scene = CombatGate(before.InstanceId, before.MapId, SceneOwnerActorId(before));
        await scene.WaitAsync(session.InputStop.Token);
        try
        {
            // 账号门串行主人操作，场景门同时保护所有阵营名额；不按模板替换既有帮手。
            int limit = CountryWarHelper.Int(config.Table("NationalWarBaseConfig"), "fbSummonLimit");
            int used = GetSkillSummons(before).Count(value => value.CountryWarSeason > 0) +
                countryWarSummonReservations.Values.Count(value => value.InstanceId == before.InstanceId &&
                    value.SceneId == before.MapId && value.SceneOwnerActorId == SceneOwnerActorId(before));
            if (limit <= 0 || used >= limit) throw new GameplayException("当前场景国战帮手数量已满。");
            ClientSession[] peers = SceneGroup(before.InstanceId, before.MapId, SceneOwnerActorId(before)).Members.Values.ToArray();
            (int X, int Y)? position = FindSkillSummonPosition(before, before.X, before.Y, peers);
            if (position is null)
                throw new GameplayException("附近没有可用的召唤位置。");
            RoleInfo snapshot = SummonSnapshot(before, new SkillAction { SummonTemplateId = templateId }, template);
            // 国战模板给出了真实生命上限，攻击继承主人常驻三攻；不把模板生命替换成主人生命。
            double health = template.GetProperty("attrs").EnumerateArray()
                .Where(value => CountryWarHelper.Int(value, "type") == 2)
                .Select(value => value.GetProperty("value").GetDouble()).Single();
            snapshot.Game.Attributes[2] = health;
            NormalizeSkillSummonAttributes(snapshot.Game.Attributes);
            snapshot.AttributeLayers.WithoutBuff = new(snapshot.Game.Attributes);
            snapshot.Hp = snapshot.HpMax = (long)snapshot.Game.Attributes[2];
            long handle = Interlocked.Increment(ref nextSkillSummonHandle);
            summon = new SkillSummonInfo
            {
                Handle = handle, Owner = session, Snapshot = snapshot, OwnerActorId = before.ActorId,
                AccountId = before.AccountId, InstanceId = before.InstanceId, SceneId = before.MapId,
                SceneOwnerActorId = SceneOwnerActorId(before), TemplateId = templateId,
                SourceGroup = templateId, FollowsOwner = false, RootSkillId = skills[0], IsClone = false,
                Skills = skills, BaseSkills = skills, LearnedSkills = skills.ToHashSet(),
                BaseAttributes = new(snapshot.Game.Attributes), CuttingRate = 0, DamageRate = 1,
                IgnoreDefense = false, X = position.Value.X, Y = position.Value.Y,
                HpMax = snapshot.HpMax, Hp = snapshot.HpMax,
                CountryWarSeason = state.Season, CountryWarStory = state.Story, CountryWarCamp = state.Camp
            };
            countryWarSummonReservations[handle] = summon;
        }
        finally { scene.Release(); }

        RoleInfo after;
        try
        {
            // 场景门外保存候选，普通失败撤销预留；结果不明沿统一冻结，禁止再次消费或发布。
            after = await CommitGameplayAsync(session, role =>
            {
                CountryWarStateInfo current = CountryWarHelper.RequireCapture(role, config);
                if (current.Season != summon.CountryWarSeason || current.Story != summon.CountryWarStory ||
                    current.Camp != summon.CountryWarCamp || role.InstanceId != summon.InstanceId || role.MapId != summon.SceneId)
                    throw new GameplayException("国战场景或赛期已经变化。");
                RewardHelper.Consume(role, config, costs);
            }, notify: false);
        }
        catch (SaveUncertainException)
        {
            // 不明提交的预留不变成可攻击实体，也不能以普通失败退款造成双发。
            throw;
        }
        catch
        {
            countryWarSummonReservations.TryRemove(summon.Handle, out _);
            throw;
        }
        await scene.WaitAsync();
        try
        {
            // 发布与停服任务登记共用既有准入锁，所有实体继续由原召唤生命周期清理。
            lock (admission)
            {
                countryWarSummonReservations.TryRemove(summon.Handle, out _);
                skillSummons[summon.Handle] = summon;
                ownerSkillSummons.GetOrAdd(session.Id, _ => new())[summon.Handle] = summon;
                sceneSkillSummons.GetOrAdd((summon.InstanceId, summon.SceneId, summon.SceneOwnerActorId),
                    _ => new())[summon.Handle] = summon;
                StartSkillSummonTimerOwned(session);
            }
            await BroadcastCombatAsync(after, 0, 4, SkillSummonState(summon));
            await BroadcastCombatAsync(after, 2, 20, SkillSummonSkills(summon));
        }
        finally { scene.Release(); }
        await NotifyGameplayAsync(session, before, after);
    }

    /// <summary>由帮手自身时钟推进国战敌友AI，五秒特效采用固定技能及效果定义。</summary>
    /// <param name="summon">已经登记的真实国战实体。</param>
    /// <param name="owner">当前已锁主人。</param><param name="peers">已按账号升序锁定的同场景会话。</param>
    /// <param name="now">单调毫秒。</param><returns>本次国战动作及通知任务。</returns>
    private async Task AdvanceCountryWarSummonOwnedAsync(SkillSummonInfo summon, RoleInfo owner,
        ClientSession[] peers, long now)
    {
        CountryWarStateInfo state = CountryWarHelper.Current(owner, config);
        if (CountryWarHelper.Phase(owner, config).Phase != 3 || state.Season != summon.CountryWarSeason ||
            state.Story != summon.CountryWarStory || state.Camp != summon.CountryWarCamp)
        {
            await RemoveSkillSummonOwnedAsync(summon, true);
            return;
        }
        await AdvanceSummonSkillFearOwnedAsync(summon, peers, now);
        if (!CombatEffectHelper.CanCast(summon.Snapshot, config)) return;
        RoleInfo source = CurrentSummonSnapshot(summon);
        SkillTarget? enemy = peers.Select(peer => (Peer: peer, Role: roles.Get(peer)))
            .Where(value => CanAttackPlayer(source, value.Role) &&
                Distance(summon.X, summon.Y, value.Role.X, value.Role.Y) <= 16)
            .OrderBy(value => Distance(summon.X, summon.Y, value.Role.X, value.Role.Y))
            .ThenBy(value => value.Role.ActorId)
            .Select(value => new SkillTarget(EntityHandle(value.Role), value.Role.X, value.Role.Y, Session: value.Peer))
            .FirstOrDefault();
        // 附属实体沿其真实主人判断阵营，不能把己方宠物当作敌人。
        enemy ??= GetSkillSummons(source).Where(value => value.Handle != summon.Handle &&
                peers.Any(peer => ReferenceEquals(peer, value.Owner) && IsCombatOwner(peer)) &&
                CanAttackPlayer(source, roles.Get(value.Owner)) &&
                Distance(summon.X, summon.Y, value.X, value.Y) <= 16)
            .OrderBy(value => Distance(summon.X, summon.Y, value.X, value.Y)).ThenBy(value => value.Handle)
            .Select(value => new SkillTarget(value.Handle, value.X, value.Y, Summon: value)).FirstOrDefault();
        // 图腾在选中和伤害结算两处复验归属，己方图腾不会吃到眩晕或生命百分比效果。
        if (enemy is null && monsters.TryGetValue((summon.InstanceId, summon.SceneId, summon.SceneOwnerActorId),
                out List<MonsterInfo>? list))
            foreach (MonsterInfo monster in list.Where(value => value.Hp > 0 && !value.Reserved &&
                         Distance(summon.X, summon.Y, value.Spawn.X, value.Spawn.Y) <= 16)
                         .OrderBy(value => Distance(summon.X, summon.Y, value.Spawn.X, value.Spawn.Y))
                         .ThenBy(value => value.Handle))
                if (await CanDamageCountryWarMonsterAsync(source, monster))
                {
                    enemy = new SkillTarget(monster.Handle, monster.Spawn.X, monster.Spawn.Y, Monster: monster);
                    break;
                }
        int specialSkill = summon.BaseSkills[1];
        JsonElement special = config.Entry("SkillsConfig", specialSkill);
        if (summon.TimerTicks % 50 == 0)
        {
            SkillTarget? target = enemy;
            if (specialSkill is 91000 or 93000)
            {
                SkillTarget[] friends = peers.Select(peer => (Peer: peer, Role: roles.Get(peer)))
                    .Where(value => value.Role.Hp > 0 && IsCombatOwner(value.Peer) &&
                        Distance(summon.X, summon.Y, value.Role.X, value.Role.Y) <= 5 &&
                        CountryWarHelper.Current(value.Role, config) is var ally &&
                        ally.Season == state.Season && ally.Story == state.Story && ally.Camp == state.Camp)
                    .Select(value => new SkillTarget(EntityHandle(value.Role), value.Role.X, value.Role.Y, Session: value.Peer)).ToArray();
                target = friends.Length == 0 ? null : friends[Random.Shared.Next(friends.Length)];
            }
            if (target is not null && Distance(summon.X, summon.Y, target.X, target.Y) <= 5 &&
                CombatEffectHelper.CanCastSkill(summon.Snapshot, config, specialSkill))
            {
                SkillContext context = new(config, source, specialSkill, summon.Handle, target.Handle,
                    target.X, target.Y, now, summon.LearnedSkills);
                await BroadcastCombatAsync(source, 2, 1, SkillResult(summon.Handle, target.Handle,
                    specialSkill, target.X, target.Y, [target.Handle]));
                foreach (JsonElement effect in special.GetProperty("tarEff").EnumerateArray())
                {
                    int effectId = effect.GetInt32();
                    if (effectId == 27003)
                    {
                        // 恢复生命使用统一候选保存，不能仅更新缓存后先给客户端显示已回血。
                        JsonElement args = config.Table("EffectsConfig").GetProperty("27003").GetProperty("args");
                        SkillCastRuntime runtime = new() { Context = context, Chain = new SkillExecution(specialSkill) };
                        await ResolveSkillActionAsync(summon.Owner, runtime, context, new SkillAction
                        { Kind = SkillActionKind.Heal, RecoveryRate = args.GetProperty("a").GetDouble() }, peers, 0);
                    }
                    else await ApplySkillEffectAsync(summon.Owner, context, target, effectId, peers, 0);
                }
            }
        }
        if (summon.Removed || summon.Hp <= 0 || enemy is null) return;
        if (Distance(summon.X, summon.Y, enemy.X, enemy.Y) > 5)
        {
            await MoveSkillSummonOwnedAsync(summon, enemy.X, enemy.Y, peers);
            return;
        }
        if (now < summon.NextAttackAt) return;
        int skill = summon.BaseSkills[0];
        if (!CombatEffectHelper.CanCastSkill(summon.Snapshot, config, skill)) return;
        SkillContext attack = new(config, CurrentSummonSnapshot(summon), skill, summon.Handle,
            enemy.Handle, enemy.X, enemy.Y, now, summon.LearnedSkills);
        SkillCastRuntime cast = new() { Context = attack, Chain = new SkillExecution(skill) };
        // 模板10ms不是公共出手周期；与客户端公布73使用同一有效攻速，缺值仍为每秒一次。
        summon.NextAttackAt = checked(now + Math.Max(1,
            (long)Math.Ceiling(1_000_000 / SkillSummonSpeeds(summon).AttackSpeed)));
        await ResolveAtomicSkillAsync(summon.Owner, cast, attack, new SkillAction
        { Kind = SkillActionKind.ResolveSkill, SkillId = skill, TargetHandle = enemy.Handle }, peers, 0);
    }

    /// <summary>不明保存完成账号确认后释放未发布的临时名额；确认会断开原连接，不重建其场景实体。</summary>
    /// <param name="accountId">已持账号门并完成存档确认的账号。</param>
    /// <param name="ownerId">普通连接清理限定准确会话；存档确认省略以清理该账号被冻结的预留。</param>
    private void ReleaseCountryWarSummonReservations(int accountId, Guid? ownerId = null)
    {
        foreach (SkillSummonInfo summon in countryWarSummonReservations.Values.Where(value =>
                     value.AccountId == accountId && (ownerId is null || value.Owner.Id == ownerId)).ToArray())
            countryWarSummonReservations.TryRemove(summon.Handle, out _);
    }
}
