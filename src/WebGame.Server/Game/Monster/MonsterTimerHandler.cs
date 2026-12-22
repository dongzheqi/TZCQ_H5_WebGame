using Google.Protobuf;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>由场景共享100ms时钟推进视野内及返程怪物，无人且返程完成后释放任务。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>休眠、九宫格游走、近距追踪和脱离返程四个运行阶段。</summary>
    private enum MonsterAoiMode
    {
        Dormant,
        Wandering,
        Chasing,
        Returning
    }

    private readonly CancellationTokenSource monsterTimersStop = new();
    // 按场景登记共享任务，场景销毁与停服都能等待唯一推进者退出。
    private readonly System.Collections.Concurrent.ConcurrentDictionary<
        (int InstanceId, int SceneId, long OwnerActorId), Task> monsterTimerTasks = new();

    /// <summary>取得当前副本场景独立的战斗门；不同地图不共享数据库及广播等待。</summary>
    /// <param name="instanceId">运行副本标识。</param><param name="sceneId">场景标识。</param>
    /// <param name="ownerActorId">个人场景归属，公共地图为零。</param>
    /// <returns>该组合稳定的异步串行门。</returns>
    private SemaphoreSlim CombatGate(int instanceId, int sceneId, long ownerActorId = 0) =>
        combatGates.GetOrAdd((instanceId, sceneId, ownerActorId), _ => new SemaphoreSlim(1, 1));

    /// <summary>确保怪物所属场景只有一个共享时钟，并初始化新怪的攻击截止时间。</summary>
    /// <param name="monster">刚创建或已登记的怪物实例。</param>
    private void StartMonsterTimer(MonsterInfo monster)
    {
        long now = Environment.TickCount64;
        if (monster.AttackIntervalMilliseconds <= 0)
        {
            monster.AttackIntervalMilliseconds = Math.Max(1, config.Combat.MonsterAttackIntervalMs);
            monster.NextAttackAt = now + monster.AttackIntervalMilliseconds;
        }
        StartMonsterTimer(monster.InstanceId, monster.SceneId, monster.SceneOwnerActorId);
    }

    /// <summary>启动指定场景唯一的100ms共享时钟；无人场景退出后可由下次入场重建。</summary>
    /// <param name="instanceId">副本标识。</param><param name="sceneId">场景标识。</param>
    /// <param name="ownerActorId">个人场景归属；公共场景为零。</param>
    private void StartMonsterTimer(int instanceId, int sceneId, long ownerActorId)
    {
        (int InstanceId, int SceneId, long OwnerActorId) key = (instanceId, sceneId, ownerActorId);
        if (!monsters.TryGetValue(key, out List<MonsterInfo>? list) || list.Count == 0)
            return;
        SceneState group = SceneGroup(instanceId, sceneId, ownerActorId);
        lock (admission)
        {
            if (stopping || monsterTimersStop.IsCancellationRequested)
                return;
            if (!group.MonsterTimerTask.IsCompleted)
                return;
            long generation = checked(++group.MonsterTimerGeneration);
            Task task = RunSceneMonsterTimerAsync(key, group, generation);
            group.MonsterTimerTask = task;
            monsterTimerTasks[key] = task;
            _ = task.ContinueWith(completed =>
            {
                lock (admission)
                {
                    if (monsterTimerTasks.TryGetValue(key, out Task? current) && ReferenceEquals(current, completed))
                        monsterTimerTasks.TryRemove(key, out _);
                }
            },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>取消所有实例时钟，并在不持账号门或场景门的情况下等待在途回调。</summary>
    /// <returns>所有已登记怪物任务及其时钟释放完成的任务。</returns>
    private async Task StopMonsterTimersAsync()
    {
        monsterTimersStop.Cancel();
        await Task.WhenAll(monsterTimerTasks.Values.ToArray());
    }

    /// <summary>串行推进视野内和返程中的怪物，异常个体退避且不影响同图其他实体。</summary>
    /// <param name="key">副本、场景及个人归属三元组。</param>
    /// <param name="group">稳定的场景成员及调度状态。</param>
    /// <param name="generation">本次任务代次，防旧任务清理新入场时钟。</param>
    /// <returns>停服取消，或场景无人且全部怪物返程休眠后完成的任务。</returns>
    private async Task RunSceneMonsterTimerAsync(
        (int InstanceId, int SceneId, long OwnerActorId) key, SceneState group, long generation)
    {
        long sceneTicks = 4;
        while (true)
        {
            using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(100));
            try
            {
                while (await timer.WaitForNextTickAsync(monsterTimersStop.Token))
                {
                    if (stopping || monsterTimersStop.IsCancellationRequested)
                        return;
                    lock (admission)
                    {
                        if (group.MonsterTimerGeneration != generation)
                            return;
                    }

                    MonsterInfo[] sceneMonsters;
                    sceneTicks = sceneTicks == long.MaxValue ? 1 : sceneTicks + 1;
                    bool refreshAoi = sceneTicks % 5 == 0;
                    SemaphoreSlim scene = CombatGate(key.InstanceId, key.SceneId, key.OwnerActorId);
                    await scene.WaitAsync(monsterTimersStop.Token);
                    try
                    {
                        if (refreshAoi)
                        {
                            MonsterInfo[] allMonsters = monsters.TryGetValue(key, out List<MonsterInfo>? list)
                                ? list.ToArray() : [];
                            ClientSession[] peers = group.Members.Values
                                .Where(value => value.Ready && !value.Superseded).ToArray();
                            RoleInfo[] players = peers.Select(peer => roles.Find(peer.ActorId)).OfType<RoleInfo>()
                                .Where(role => role.InstanceId == key.InstanceId && role.MapId == key.SceneId &&
                                    SceneOwnerActorId(role) == key.OwnerActorId && role.Hp > 0 &&
                                    accounts.TryGetValue(role.AccountId, out ClientSession? owner) &&
                                    owner.ActorId == role.ActorId && IsCombatOwner(owner) &&
                                    !CombatEffectHelper.IsHidden(role.Combat)).ToArray();
                            group.ActiveMonsters.Clear();
                            foreach (MonsterInfo monster in allMonsters)
                            {
                                if (monster.Removed)
                                {
                                    monster.AoiActive = false;
                                    continue;
                                }
                                RefreshMonsterAoiOwned(monster, players, Environment.TickCount64);
                                if (monster.AoiActive)
                                    group.ActiveMonsters.Add(monster);
                            }
                        }
                        sceneMonsters = group.ActiveMonsters.ToArray();
                        foreach (MonsterInfo monster in sceneMonsters)
                            monster.TimerTicks = monster.TimerTicks == long.MaxValue ? 1 : monster.TimerTicks + 1;
                    }
                    finally { scene.Release(); }
                    bool noMembers;
                    lock (admission)
                    {
                        if (group.MonsterTimerGeneration != generation)
                            return;
                        noMembers = group.Members.IsEmpty;
                    }
                    if (noMembers)
                    {
                        await scene.WaitAsync(monsterTimersStop.Token);
                        try
                        {
                            // 最后一名玩家离开也不能截断返程；待下一次视野刷新确认所有活怪已经归位。
                            noMembers = refreshAoi && group.Members.IsEmpty &&
                                !group.ActiveMonsters.Any(monster => monster.AoiActive && !monster.Removed);
                        }
                        finally { scene.Release(); }
                        lock (admission)
                        {
                            if (group.MonsterTimerGeneration != generation)
                                return;
                            if (noMembers && group.Members.IsEmpty)
                            {
                                // 在 admission 内发布空闲状态，重入可以安全创建新代次。
                                group.MonsterTimerTask = Task.CompletedTask;
                                return;
                            }
                        }
                    }

                    long startedAt = Environment.TickCount64;
                    foreach (MonsterInfo monster in sceneMonsters)
                    {
                        if (!monster.AoiActive || monster.Removed)
                            continue;
                        if (monster.RetryTicks > 0)
                        {
                            monster.RetryTicks--;
                            continue;
                        }
                        try
                        {
                            await AdvanceMonsterTimerAsync(monster);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException ||
                            !monsterTimersStop.IsCancellationRequested)
                        {
                            // 待确认结算及死亡状态留在原实例；只退避本怪，不拖停整张地图。
                            monster.RetryTicks = 50;
                            UIMessage.SendLogger($"怪物 {monster.Handle} 时钟暂缓：{ex.GetType().Name}，{ex.Message}");
                        }
                    }
                    if (Environment.TickCount64 - startedAt >= 100)
                    {
                        // 长回调只丢弃一个场景tick，禁止补跑积压攻击或移动。
                        await timer.WaitForNextTickAsync(monsterTimersStop.Token);
                    }
                }
            }
            catch (OperationCanceledException) when (monsterTimersStop.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException) when (stopping)
            {
                return;
            }
            catch (Exception ex)
            {
                // 调度器故障时保留整场实体及结算状态，延后重建唯一场景时钟。
                UIMessage.SendLogger($"场景怪物时钟重建 {key.InstanceId}/{key.SceneId}：{ex.GetType().Name}。");
                sceneTicks = 4;
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), monsterTimersStop.Token); }
            catch (OperationCanceledException) when (monsterTimersStop.IsCancellationRequested) { return; }
        }
    }

    /// <summary>刷新单怪的视野状态；战斗仇恨不参与唤醒和追踪目标选择。</summary>
    /// <param name="monster">只在所属场景门内访问的怪物。</param>
    /// <param name="players">同副本场景内有效、可见的存活玩家快照。</param>
    /// <param name="now">单调毫秒时钟。</param>
    private static void RefreshMonsterAoiOwned(MonsterInfo monster, RoleInfo[] players, long now)
    {
        RoleInfo[] visible = players.Where(role => MonsterWithinView(monster.Spawn.X, monster.Spawn.Y,
            role.X, role.Y, 15, 10)).ToArray();
        RoleInfo? target = players.Where(role => MonsterWithinView(monster.Spawn.X, monster.Spawn.Y,
                role.X, role.Y, 12, 8))
            .OrderBy(role => Distance(monster.Spawn.X, monster.Spawn.Y, role.X, role.Y))
            .ThenBy(role => role.ActorId).FirstOrDefault();

        if (monster.Hp <= 0)
        {
            // 墓碑只参与视野内的复生及地物维护，不继承死亡前的追踪中心和目标。
            monster.AoiActive = visible.Length > 0;
            monster.AoiMode = MonsterAoiMode.Dormant;
            monster.AoiTargetActorId = 0;
            monster.AoiTargetAccountId = 0;
            if (visible.Length > 0)
                monster.AoiMaintenancePending = true;
            return;
        }

        if (!monster.AoiActive)
        {
            if (visible.Length == 0)
                return;
            // 每次从休眠唤醒只捕获一次中心，后续追踪和返程都沿用它。
            monster.AoiActive = true;
            monster.AoiHomeX = monster.Spawn.X;
            monster.AoiHomeY = monster.Spawn.Y;
            monster.AoiMode = MonsterAoiMode.Wandering;
            monster.AoiMaintenancePending = true;
            monster.NextMoveAt = checked(now + 1000);
        }

        switch (monster.AoiMode)
        {
            case MonsterAoiMode.Dormant:
                monster.AoiActive = false;
                if (visible.Length > 0)
                {
                    monster.AoiActive = true;
                    monster.AoiHomeX = monster.Spawn.X;
                    monster.AoiHomeY = monster.Spawn.Y;
                    monster.AoiMode = MonsterAoiMode.Wandering;
                    monster.AoiMaintenancePending = true;
                    monster.NextMoveAt = checked(now + 1000);
                    if (target is not null)
                        SetMonsterAoiTarget(monster, target, MonsterAoiMode.Chasing, now);
                }
                break;
            case MonsterAoiMode.Wandering:
                if (target is not null)
                    SetMonsterAoiTarget(monster, target, MonsterAoiMode.Chasing, now);
                else if (visible.Length == 0)
                    monster.AoiMode = MonsterAoiMode.Returning;
                break;
            case MonsterAoiMode.Chasing:
                RoleInfo? current = players.FirstOrDefault(role => role.ActorId == monster.AoiTargetActorId &&
                    role.AccountId == monster.AoiTargetAccountId && MonsterWithinView(
                        monster.Spawn.X, monster.Spawn.Y, role.X, role.Y, 15, 10));
                if (current is null)
                {
                    if (target is not null)
                        SetMonsterAoiTarget(monster, target, MonsterAoiMode.Chasing, now);
                    else if (visible.Length == 0)
                    {
                        monster.AoiTargetActorId = 0;
                        monster.AoiTargetAccountId = 0;
                        monster.AoiMode = MonsterAoiMode.Returning;
                    }
                    else
                    {
                        monster.AoiTargetActorId = 0;
                        monster.AoiTargetAccountId = 0;
                        monster.AoiMode = MonsterAoiMode.Wandering;
                    }
                }
                break;
            case MonsterAoiMode.Returning:
                if (target is not null)
                    SetMonsterAoiTarget(monster, target, MonsterAoiMode.Chasing, now);
                else if (monster.Spawn.X == monster.AoiHomeX && monster.Spawn.Y == monster.AoiHomeY)
                {
                    if (visible.Length > 0)
                    {
                        monster.AoiMode = MonsterAoiMode.Wandering;
                        monster.NextMoveAt = checked(now + 1000);
                    }
                    else
                    {
                        monster.AoiActive = false;
                        monster.AoiMode = MonsterAoiMode.Dormant;
                        monster.AoiMaintenancePending = true;
                    }
                }
                break;
            default:
                monster.AoiActive = false;
                monster.AoiMode = MonsterAoiMode.Dormant;
                break;
        }
    }

    /// <summary>设置视野追踪目标并启动新的半秒移动节拍。</summary>
    /// <param name="monster">场景门内的怪物。</param><param name="target">符合追踪距离的存活玩家。</param>
    /// <param name="mode">目标对应的视野移动状态。</param><param name="now">单调毫秒时钟。</param>
    private static void SetMonsterAoiTarget(MonsterInfo monster, RoleInfo target, MonsterAoiMode mode, long now)
    {
        if (monster.AoiTargetActorId != target.ActorId || monster.AoiTargetAccountId != target.AccountId ||
            monster.AoiMode != mode)
            monster.NextMoveAt = checked(now + 1000);
        monster.AoiTargetActorId = target.ActorId;
        monster.AoiTargetAccountId = target.AccountId;
        monster.AoiMode = mode;
    }

    /// <summary>按横纵轴独立范围判断玩家与怪物是否处于指定矩形距离内。</summary>
    /// <param name="x">怪物横坐标。</param><param name="y">怪物纵坐标。</param>
    /// <param name="targetX">玩家横坐标。</param><param name="targetY">玩家纵坐标。</param>
    /// <param name="rangeX">横向包含边界的格数。</param><param name="rangeY">纵向包含边界的格数。</param>
    /// <returns>两轴距离均在各自范围内时为真。</returns>
    private static bool MonsterWithinView(int x, int y, int targetX, int targetY, int rangeX, int rangeY) =>
        Math.Abs((long)x - targetX) <= rangeX && Math.Abs((long)y - targetY) <= rangeY;

    /// <summary>结束当前世代的视野移动，死亡及复生从下一次可见时重新建立中心。</summary>
    /// <param name="monster">仅在其所属战斗场景门内修改的怪物。</param>
    private static void ResetMonsterAoi(MonsterInfo monster)
    {
        monster.AoiActive = false;
        monster.AoiMode = MonsterAoiMode.Dormant;
        monster.AoiTargetActorId = 0;
        monster.AoiTargetAccountId = 0;
        monster.AoiMaintenancePending = true;
    }

    /// <summary>在本怪场景门内按计数与效果筛选到期事件；取得目标后按账号门再场景门的顺序验证。</summary>
    /// <param name="monster">只推进此实例及其掉落的怪物。</param>
    /// <returns>本实例当前到期回调完成的任务；等待可被停服取消，同实例不并发积压回调。</returns>
    private async Task AdvanceMonsterTimerAsync(MonsterInfo monster)
    {
        // 持续效果归本怪实例推进；内部先释放场景门再按来源账号门、场景门顺序结算。
        await AdvanceMonsterCombatEffectsAsync(monster);
        bool maintenanceDue = monster.AoiMaintenancePending || monster.TimerTicks % 10 == 0;
        // 效果字典只在场景门内读取；此处仅按本怪计数筛选控制事件。
        bool fearDue = monster.TimerTicks % 5 == 0;
        SemaphoreSlim scene = CombatGate(monster.InstanceId, monster.SceneId, monster.SceneOwnerActorId);
        // 同图时钟相位可能接近；到期实例依次等待，不能让抢锁失败者每轮都失去事件。
        await scene.WaitAsync(monsterTimersStop.Token);
        int accountId = 0;
        long actorId = 0;
        byte[]? movementState = null;
        try
        {
            if (stopping || monster.Removed)
                return;
            // 神盾引用可能被伤害结算更新，必须取得本怪场景门后读取；无事件立即释放。
            long now = Environment.TickCount64;
            bool attackDue = now >= monster.NextAttackAt || monster.Combat.ShieldSlows.Count > 0;
            bool movementDue = monster.AoiActive && monster.AoiMode != MonsterAoiMode.Dormant &&
                now >= monster.NextMoveAt;
            if (!maintenanceDue && !attackDue && !fearDue && !movementDue)
                return;
            if (maintenanceDue)
            {
                await MaintainMonsterAsync(monster, now);
                monster.AoiMaintenancePending = false;
            }
            if (fearDue)
                await AdvanceMonsterSkillFearOwnedAsync(monster, now);
            if (attackDue && !monster.Reserved && monster.Hp > 0)
                RefreshMonsterThreat(monster, null, 0, now);
            if (movementDue && !CanAdvanceSkillFear(monster.Combat, Environment.TickCount64) &&
                !monster.Reserved && monster.Hp > 0)
                movementState = AdvanceMonsterAoiMovementOwned(monster, Environment.TickCount64);
            if (attackDue && !monster.Reserved && monster.Hp > 0 &&
                monster.TargetAccountId > 0 && monster.TargetActorId > 0)
            {
                RoleInfo? targetRole = roles.Find(monster.TargetActorId);
                int targetX = targetRole?.X ?? int.MinValue;
                int targetY = targetRole?.Y ?? int.MinValue;
                if (targetRole is not null && monster.TargetEntityHandle != EntityHandle(targetRole) &&
                    TryGetSkillSummon(monster.TargetEntityHandle, out SkillSummonInfo? summon) && summon is not null)
                {
                    targetX = summon.X;
                    targetY = summon.Y;
                }
                // 远处目标只推进移动截止，不为每次怪物攻击周期取得玩家账号门。
                if (targetRole is not null && Distance(monster.Spawn.X, monster.Spawn.Y, targetX, targetY) <= 1)
                {
                    accountId = monster.TargetAccountId;
                    actorId = monster.TargetActorId;
                }
            }
            // 无目标时也推进单次探测周期，保持空场时钟开销有界。
            if (attackDue && accountId == 0)
                monster.NextAttackAt = Environment.TickCount64 + monster.AttackIntervalMilliseconds;
        }
        finally
        {
            scene.Release();
            await FlushSwordWallEventsAsync();
        }
        if (movementState is not null)
            await BroadcastCombatAsync(monster.InstanceId, monster.SceneId, 0, 11,
                movementState, ownerActorId: monster.SceneOwnerActorId);
        if (accountId == 0 || !accounts.TryGetValue(accountId, out ClientSession? session) ||
            session.ActorId != actorId)
            return;
        // 反击可触发受击群攻、保命和反伤，因此先释放场景门，再统一锁定场景账号快照。
        await WithSkillSceneAsync(session, async (role, peers) =>
        {
            // 锁序交接期间可能新增嘲讽或隐匿；按本怪当前效果重新验证准确目标。
            RefreshMonsterThreat(monster, null, 0, Environment.TickCount64);
            if (stopping || monster.Removed || monster.Reserved || monster.Hp <= 0 ||
                monster.TargetActorId != role.ActorId || monster.TargetAccountId != role.AccountId ||
                role.Hp <= 0 || role.InstanceId != monster.InstanceId || role.MapId != monster.SceneId ||
                SceneOwnerActorId(role) != monster.SceneOwnerActorId)
                return;
            long now = Environment.TickCount64;
            double speed = MagicShieldAttackSpeedMultiplier(monster.Combat, role, peers, now);
            double interval = Math.Max(1, config.Combat.MonsterAttackIntervalMs / speed);
            // 速度变化调整当前周期，保留截止值的小数余量，长期平均间隔不累计向上取整误差。
            monster.NextAttackAt += interval - monster.AttackIntervalMilliseconds;
            monster.AttackIntervalMilliseconds = interval;
            if (now < monster.NextAttackAt)
                return;
            // 本轮到期不论目标是否仍在近战范围，都只结算一次，不因失距而连续补击。
            monster.NextAttackAt += interval;
            if (monster.NextAttackAt <= now)
                monster.NextAttackAt = now + interval;
            long handle = monster.TargetEntityHandle == 0 ? EntityHandle(role) : monster.TargetEntityHandle;
            SkillTarget? target = FindSkillTarget(role, handle, peers);
            if (target is null || target.Monster is not null ||
                Distance(target.X, target.Y, monster.Spawn.X, monster.Spawn.Y) > 1)
                return;
            await CounterattackAsync(monster, session, role, target, peers, now);
        });
    }

    /// <summary>按游走、追踪或返程状态每1000毫秒移动一格，并始终遵守地图与占格规则。</summary>
    /// <param name="monster">当前持有场景门的活怪。</param><param name="now">单调毫秒时钟。</param>
    /// <returns>坐标更新后待广播的0/11实体移动正文；未移动时为空。</returns>
    private byte[]? AdvanceMonsterAoiMovementOwned(MonsterInfo monster, long now)
    {
        if (now < monster.NextMoveAt)
            return null;
        if (HasMonsterCombatStatus(monster, 1, 4, 9, 39, 52, 53, 69))
        {
            monster.NextMoveAt = checked(now + 1000);
            return null;
        }
        SceneInfo map = config.GetMap(monster.InstanceId, monster.SceneId);
        SceneState group = SceneGroup(monster.InstanceId, monster.SceneId, monster.SceneOwnerActorId);
        RoleInfo[] occupiedRoles = group.Members.Values
            .Where(peer => peer.Ready && !peer.Superseded)
            .Select(peer => roles.Find(peer.ActorId)).OfType<RoleInfo>()
            .Where(role => role.Hp > 0).ToArray();
        List<MonsterInfo> sceneMonsters = monsters.TryGetValue(
            (monster.InstanceId, monster.SceneId, monster.SceneOwnerActorId), out List<MonsterInfo>? list)
            ? list : [];
        SkillSummonInfo[] summons = occupiedRoles.SelectMany(GetSkillSummons)
            .DistinctBy(value => value.Handle).ToArray();
        int oldX = monster.Spawn.X, oldY = monster.Spawn.Y;
        // 每次寻路共用一个占格快照，怪物不会踩进玩家、其他怪或召唤物的位置。
        HashSet<(int X, int Y)> occupied = occupiedRoles.Where(role => role.Hp > 0)
            .Select(role => (role.X, role.Y)).ToHashSet();
        occupied.UnionWith(sceneMonsters.Where(other => other.Handle != monster.Handle && other.Hp > 0 &&
                !other.Reserved && !other.Removed)
            .Select(other => (other.Spawn.X, other.Spawn.Y)));
        // 其他活跃怪物的唤醒原点保留为返程落点，避免互相占住对方的固定归位格。
        occupied.UnionWith(sceneMonsters.Where(other => other.Handle != monster.Handle && other.AoiActive &&
                !other.Removed)
            .Select(other => (other.AoiHomeX, other.AoiHomeY)));
        occupied.UnionWith(summons.Select(other => (other.X, other.Y)));
        monster.NextMoveAt = checked(now + 1000);
        (int X, int Y)? next;
        switch (monster.AoiMode)
        {
            case MonsterAoiMode.Wandering:
                next = Math.Abs(oldX - monster.AoiHomeX) > 1 || Math.Abs(oldY - monster.AoiHomeY) > 1
                    ? FindMonsterPathStep(map, oldX, oldY, monster.AoiHomeX, monster.AoiHomeY, 1, occupied)
                    : FindMonsterWanderStep(map, oldX, oldY, monster.AoiHomeX, monster.AoiHomeY, occupied);
                break;
            case MonsterAoiMode.Chasing:
                if (!accounts.TryGetValue(monster.AoiTargetAccountId, out ClientSession? owner) ||
                    owner.ActorId != monster.AoiTargetActorId || !IsCombatOwner(owner))
                {
                    monster.AoiMode = MonsterAoiMode.Returning;
                    monster.AoiTargetActorId = 0;
                    monster.AoiTargetAccountId = 0;
                    return null;
                }
                RoleInfo? target = roles.Find(monster.AoiTargetActorId);
                if (target is null || target.Hp <= 0 || target.InstanceId != monster.InstanceId ||
                    target.MapId != monster.SceneId || SceneOwnerActorId(target) != monster.SceneOwnerActorId ||
                    CombatEffectHelper.IsHidden(target.Combat) ||
                    !MonsterWithinView(oldX, oldY, target.X, target.Y, 15, 10))
                {
                    monster.AoiMode = MonsterAoiMode.Returning;
                    monster.AoiTargetActorId = 0;
                    monster.AoiTargetAccountId = 0;
                    return null;
                }
                next = FindMonsterPathStep(map, oldX, oldY, target.X, target.Y, 1, occupied);
                break;
            case MonsterAoiMode.Returning:
                if (oldX == monster.AoiHomeX && oldY == monster.AoiHomeY)
                {
                    monster.AoiActive = false;
                    monster.AoiMode = MonsterAoiMode.Dormant;
                    monster.AoiMaintenancePending = true;
                    return null;
                }
                next = FindMonsterPathStep(map, oldX, oldY,
                    monster.AoiHomeX, monster.AoiHomeY, 0, occupied);
                break;
            default:
                monster.AoiActive = false;
                monster.AoiMode = MonsterAoiMode.Dormant;
                return null;
        }
        if (next is null)
            return null;

        monster.Spawn = monster.Spawn with { X = next.Value.X, Y = next.Value.Y };
        return MonsterMoveState(monster.Handle, oldX, oldY, next.Value.X, next.Value.Y);
    }

    /// <summary>从怪物初次唤醒坐标周围的合法八邻格中随机选择一步，不越出3×3区域。</summary>
    /// <param name="map">怪物所属地图。</param><param name="x">当前横坐标。</param>
    /// <param name="y">当前纵坐标。</param><param name="homeX">本次唤醒中心横坐标。</param>
    /// <param name="homeY">本次唤醒中心纵坐标。</param>
    /// <param name="occupied">不可进入的实体坐标。</param>
    /// <returns>合法随机相邻格；无可用格时为空。</returns>
    private static (int X, int Y)? FindMonsterWanderStep(SceneInfo map, int x, int y,
        int homeX, int homeY, HashSet<(int X, int Y)> occupied)
    {
        List<(int X, int Y)> choices = [];
        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dy = -1; dy <= 1; dy++)
            {
                if (dx == 0 && dy == 0)
                    continue;
                int nextX = x + dx, nextY = y + dy;
                if (Math.Abs(nextX - homeX) > 1 || Math.Abs(nextY - homeY) > 1 ||
                    occupied.Contains((nextX, nextY)) || !map.IsWalkable(nextX, nextY) ||
                    !MapHelper.CanMove(map, x, y, nextX, nextY))
                    continue;
                choices.Add((nextX, nextY));
            }
        }
        return choices.Count == 0 ? null : choices[Random.Shared.Next(choices.Count)];
    }

    /// <summary>在起点与目标间的有限网格内八方向寻路，返回到达目标范围的第一步。</summary>
    /// <param name="map">怪物所属地图。</param><param name="startX">当前横坐标。</param>
    /// <param name="startY">当前纵坐标。</param><param name="targetX">目标横坐标。</param>
    /// <param name="targetY">目标纵坐标。</param>
    /// <param name="goalDistance">到达目标允许的最大切比雪夫距离；追踪为一，返程为零。</param>
    /// <param name="occupied">不可进入的实体坐标。</param>
    /// <returns>最短可行路径的第一格；无路径或已经达到目标范围时为空。</returns>
    private static (int X, int Y)? FindMonsterPathStep(SceneInfo map, int startX, int startY,
        int targetX, int targetY, int goalDistance, HashSet<(int X, int Y)> occupied)
    {
        (int X, int Y) start = (startX, startY);
        if (Distance(startX, startY, targetX, targetY) <= goalDistance)
            return null;
        int left = Math.Max(0, Math.Min(startX, targetX) - 10);
        int right = Math.Min(map.Columns - 1, Math.Max(startX, targetX) + 10);
        int top = Math.Max(0, Math.Min(startY, targetY) - 10);
        int bottom = Math.Min(map.Rows - 1, Math.Max(startY, targetY) + 10);
        Queue<(int X, int Y)> pending = new();
        Dictionary<(int X, int Y), (int X, int Y)> previous = [];
        pending.Enqueue(start);
        previous[start] = start;
        (int X, int Y)? goal = null;
        while (pending.TryDequeue(out (int X, int Y) current))
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dy = -1; dy <= 1; dy++)
                {
                    if (dx == 0 && dy == 0)
                        continue;
                    (int X, int Y) next = (current.X + dx, current.Y + dy);
                    if (next.X < left || next.X > right || next.Y < top || next.Y > bottom ||
                        previous.ContainsKey(next) || occupied.Contains(next) || !map.IsWalkable(next.X, next.Y) ||
                        !MapHelper.CanMove(map, current.X, current.Y, next.X, next.Y))
                        continue;
                    previous[next] = current;
                    if (Distance(next.X, next.Y, targetX, targetY) <= goalDistance)
                    {
                        goal = next;
                        break;
                    }
                    pending.Enqueue(next);
                }
                if (goal is not null)
                    break;
            }
            if (goal is not null)
                break;
        }
        if (goal is null)
            return null;
        (int X, int Y) step = goal.Value;
        // 只返回起点后的第一格，保证寻路、追踪和返程每次都只走一个相邻格。
        while (previous[step] != start)
            step = previous[step];
        return step;
    }

    /// <summary>编码怪物一格常规移动，沿用场景实体0/11位置与类型布局。</summary>
    /// <param name="handle">怪物实体句柄。</param><param name="currentX">移动前横坐标。</param>
    /// <param name="currentY">移动前纵坐标。</param><param name="targetX">目标横坐标。</param>
    /// <param name="targetY">目标纵坐标。</param><returns>客户端实体移动协议正文。</returns>
    private static byte[] MonsterMoveState(long handle, int currentX, int currentY, int targetX, int targetY) =>
        PacketHelper.Write(output =>
        {
            PacketHelper.Double(output, 1, handle);
            PacketHelper.Nested(output, 2, PacketHelper.Position(targetX, targetY));
            PacketHelper.Int(output, 3, 1);
            PacketHelper.Nested(output, 4, PacketHelper.Position(currentX, currentY));
        });

    /// <summary>在目标账号门及本怪场景门内完成单怪反击，沿用已确认的伤害、死亡和通知格式。</summary>
    /// <param name="monster">当前存活且可攻击的怪物。</param><param name="session">准确目标会话。</param>
    /// <param name="role">目标归属角色快照。</param><param name="target">真实角色或召唤目标。</param>
    /// <param name="peers">按账号升序锁定的场景参与者。</param><param name="now">单调毫秒时间。</param>
    /// <returns>反击事务及必要通知完成的任务。</returns>
    private async Task CounterattackAsync(MonsterInfo monster, ClientSession session, RoleInfo role,
        SkillTarget target, ClientSession[] peers, long now)
    {
        // 实例控制状态同时约束服务端反击，客户端定身和恐惧动画不能代替此校验。
        if (HasMonsterCombatStatus(monster, 1, 9, 19, 39, 53, 58, 62, 63, 69))
            return;
        // 到期由本怪时钟统一判断，此处只做控制、距离后的实际攻击结算。
        JsonElement template = config.Entry("MonstersConfig", monster.Spawn.MonsterId);
        double attack = RollRoleAttack(CurrentMonsterAttribute(monster, 4), CurrentMonsterAttribute(monster, 5));
        RoleInfo victim = target.Summon?.Snapshot ?? role;
        double defense = Average(victim.Game.Attributes.GetValueOrDefault(10),
            victim.Game.Attributes.GetValueOrDefault(11));
        decimal damage = Math.Max(config.Combat.MinimumDamage,
            decimal.Floor((decimal)Math.Max(0, attack - defense)));
        RoleInfo source = role.Clone();
        source.X = monster.Spawn.X;
        source.Y = monster.Spawn.Y;
        source.Name = template.TryGetProperty("name", out JsonElement configuredName) &&
            configuredName.ValueKind == JsonValueKind.String ? configuredName.GetString()! : "";
        source.Game.Attributes = MonsterDamageAttributes(monster);
        source.Combat = monster.Combat.Clone();
        SkillContext context = MakeSkillContext(source, 50000, monster.Handle, target.Handle,
            target.X, target.Y, now, target);
        SkillCastRuntime runtime = new() { Context = context, Chain = new SkillExecution(50000) };
        await BroadcastCombatAsync(role, 2, 1,
            SkillResult(monster.Handle, target.Handle, 50000, target.X, target.Y));
        if (target.Summon is SkillSummonInfo summon)
            await ApplySkillSummonDamageAsync(session, source, summon, 50000, damage, false,
                now, monster.Handle, peers, 0);
        else
            await SettleRoleSkillDamageAsync(session, session, runtime, context, 50000,
                damage, false, peers, 0, false);
        if (target.Summon is SkillSummonInfo damagedSummon ? damagedSummon.Hp <= 0 : roles.Get(session).Hp <= 0)
        {
            monster.TargetActorId = 0;
            monster.TargetAccountId = 0;
            monster.TargetEntityHandle = 0;
        }
    }

    /// <summary>持所属场景门确认本怪死亡、处理复生及本怪地物，不取得账号门或扫描其他怪物。</summary>
    /// <param name="monster">本次维护的唯一怪物实例。</param><param name="now">单调毫秒时间。</param>
    /// <param name="excluded">正在接收完整入场快照的会话，不重复发送增量。</param>
    /// <returns>本实例状态维护和通知完成的任务。</returns>
    private async Task MaintainMonsterAsync(MonsterInfo monster, long now, ClientSession? excluded = null)
    {
        // 召唤事务独立确认，不能由原死亡预留分支再次执行掉落或自然复生。
        bool swordPending = await MaintainSwordWallResurrectionAsync(monster, excluded);
        if (!swordPending)
            await RefreshCountryWarMonsterAsync(monster, excluded);
        if (!swordPending && monster.Reserved)
        {
            RoleInfo? owner = ConfirmedSettlementRole(monster.SettlementActorId);
            if (owner is not null)
            {
                monster.Reserved = false;
                if (owner.Game.Claims.Contains(monster.SettlementClaim))
                {
                    // 只对已确认死亡补结算一次；清除预留后同一实例不会重复生成掉落。
                    monster.Hp = 0;
                    monster.SettlementPreviousHp = 0;
                    monster.Combat.Effects.Clear();
                    monster.Combat.ShieldSlows.Clear();
                    monster.HasCombatEffects = false;
                    monster.TargetActorId = 0;
                    monster.TargetAccountId = 0;
                    monster.TargetEntityHandle = 0;
                    ResetMonsterAoi(monster);
                    monster.RespawnAt = RespawnTime(monster, now);
                    // CreateDrops清除结算标记，先保留已确认死亡的飞剑表现事实。
                    bool flyingSwordInstantKill = monster.SettlementFlyingSwordInstantKill;
                    List<GroundItemInfo> drops = CreateDrops(monster, owner);
                    await BroadcastCombatAsync(monster.InstanceId, monster.SceneId, 0, 24,
                        HealthResult(monster.Handle, 0), excluded, monster.SceneOwnerActorId);
                    if (flyingSwordInstantKill)
                    {
                        await BroadcastCombatAsync(monster.InstanceId, monster.SceneId, 81, 6,
                            new Protocol.s2cHiddenWeaponInstantKill { Handle = monster.Handle }.ToByteArray(),
                            excluded, monster.SceneOwnerActorId);
                    }
                    foreach (GroundItemInfo[] batch in drops.Chunk(128))
                        await BroadcastCombatAsync(monster.InstanceId, monster.SceneId, 1, 72, DropState(batch), excluded, monster.SceneOwnerActorId);
                    using GameByteWriter removed = new();
                    removed.Double(monster.Handle);
                    await BroadcastCombatAsync(monster.InstanceId, monster.SceneId, 0, 10, removed.ToArray(), excluded, monster.SceneOwnerActorId);
                    await ReviveCountryWarTotemAsync(monster, excluded);
                    await PublishBossSceneStateAsync(monster, excluded);
                }
                else
                {
                    // 权威角色确认死亡未提交，撤销预留并恢复命中前血量，客户端重新显示怪物。
                    ReleaseGoddessGround(monster);
                    monster.Hp = monster.SettlementPreviousHp > 0
                        ? monster.SettlementPreviousHp : monster.HpMax;
                    monster.SettlementPreviousHp = 0;
                    monster.SettlementOfficeDropRounds = 0;
                    monster.SettlementFlyingSwordDoubleDrop = false;
                    monster.SettlementFlyingSwordInstantKill = false;
                    await BroadcastCombatAsync(monster.InstanceId, monster.SceneId, 0, 4,
                        MonsterState(monster), excluded, monster.SceneOwnerActorId);
                }
            }
        }
        // 零周期保持一次性死亡；复生与入场维护共用此处，不因玩家数量加快。
        if (!swordPending && !monster.Reserved && monster.Hp <= 0 &&
            monster.RespawnAt != 0 && monster.RespawnAt <= now)
        {
            monster.Generation = checked(monster.Generation + 1);
            monster.Combat.Effects.Clear();
            monster.Combat.ShieldSlows.Clear();
            monster.HasCombatEffects = false;
            monster.Spawn = monster.HomeSpawn;
            // 复生按原模板重建上限，上一生命的紫毒临时压制不能遗留到新实例代次。
            monster.HpMax = MonsterHelper.MaximumHp(config, monster.Spawn.MonsterId);
            monster.Hp = monster.HpMax;
            monster.RespawnAt = 0;
            monster.TargetActorId = 0;
            monster.TargetAccountId = 0;
            monster.TargetEntityHandle = 0;
            ResetMonsterAoi(monster);
            await BroadcastCombatAsync(monster.InstanceId, monster.SceneId, 0, 4, MonsterState(monster), excluded, monster.SceneOwnerActorId);
            await PublishBossSceneStateAsync(monster, excluded, revived: true);
        }
        List<int> removedDrops = [];
        foreach (GroundItemInfo item in monster.Drops.ToArray())
        {
            if (!groundItems.TryGetValue(item.Uid, out GroundItemInfo? indexed) || !ReferenceEquals(indexed, item))
            {
                monster.Drops.Remove(item);
                continue;
            }
            bool remove = false;
            if (item.SettlementInFlight)
                continue;
            if (item.Reserved)
            {
                RoleInfo? owner = ConfirmedSettlementRole(item.SettlementActorId);
                if (owner is null)
                    continue;
                item.Reserved = false;
                remove = owner.Game.Claims.Contains(item.SettlementClaim);
            }
            if (remove || item.ExpireAt <= now)
            {
                RemoveGroundItem(item.Uid);
                monster.Drops.Remove(item);
                removedDrops.Add(item.Uid);
            }
        }
        // 地物由生成它的怪物维护，批量编码仍遵守原业务包大小边界。
        foreach (int[] batch in removedDrops.Chunk(256))
            await BroadcastCombatAsync(monster.InstanceId, monster.SceneId, 1, 73, RemoveDrops(batch), excluded, monster.SceneOwnerActorId);
    }
}
