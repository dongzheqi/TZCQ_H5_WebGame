using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>按场景刷新配置推进普通怪物、独立掉落判定和事务拾取。</summary>
public sealed partial class NetworkEngine
{
    private readonly ConcurrentDictionary<(int InstanceId, int SceneId, long OwnerActorId), SemaphoreSlim> combatGates = [];
    // 公共地图归属为零，个人挑战按角色隔离，怪物、召唤和掉落共用同一归属。
    private readonly ConcurrentDictionary<(int InstanceId, int SceneId, long OwnerActorId), List<MonsterInfo>> monsters = [];
    private readonly ConcurrentDictionary<int, GroundItemInfo> groundItems = [];
    // 场景地物索引与全服索引同步维护，击杀落点规划只需扫描本场景。
    private readonly ConcurrentDictionary<(int InstanceId, int SceneId, long Owner),
        ConcurrentDictionary<int, GroundItemInfo>> sceneGroundItems = new();
    private readonly ConcurrentDictionary<(int InstanceId, int MapId, long OwnerActorId), ConcurrentDictionary<int, GroundItemInfo>> playerDrops = [];
    private readonly CancellationTokenSource playerDropStop = new();
    private readonly ConcurrentDictionary<int, Task> playerDropExpiryTasks = [];
    private readonly ConcurrentDictionary<long, long> deadTimes = [];
    private readonly ConcurrentDictionary<string, byte> dropWarnings = [];
    private readonly string combatRunId = Guid.NewGuid().ToString("N");
    private long nextMonsterHandle = 1_000_000_000_000;
    private long nextGroundId;

    /// <summary>单进程场景怪物，死亡保留当前坐标，复生回到刷新原点并使用新一代结算号。</summary>
    private sealed class MonsterInfo
    {
        public required long Handle;
        public required int SceneId;
        public required int InstanceId;
        /// <summary>个人挑战归属角色，公共地图为零。</summary>
        public long SceneOwnerActorId;
        public required MonsterSpawn Spawn;
        /// <summary>固定刷新原点；实例击退仅替换Spawn位置副本，复生恢复此原点。</summary>
        public required MonsterSpawn HomeSpawn;
        /// <summary>按场景刷新配置展开顺序分配的一基索引，供客户端合并墓碑状态。</summary>
        public int StableIndex;
        public required decimal HpMax;
        public decimal Hp;
        /// <summary>致命结算预留前的血量，用于明确回滚或提交结果不明后的权威恢复。</summary>
        public decimal SettlementPreviousHp;
        public int Generation;
        /// <summary>国战图腾当前生命所属赛期，其他怪物保持零。</summary>
        public int CountryWarSeason;
        public long RespawnAt;
        public long TargetActorId;
        public int TargetAccountId;
        /// <summary>实际仇恨实体；召唤物与主人共用奖励账号但分别承受反击。</summary>
        public long TargetEntityHandle;
        public bool Reserved;
        public long SettlementActorId;
        public string SettlementClaim = "";
        /// <summary>瑶池死亡提交前预留的唯一落点，未确认前不可见、不可拾取且不启动到期计时。</summary>
        public GroundItemInfo? SettlementGoddessGround;
        /// <summary>本次死亡已抽定的官职再爆轮次；结果不明时随死亡预留保留，不重新掷点。</summary>
        public int SettlementOfficeDropRounds;
        /// <summary>本次已提交飞剑秒杀是否获得398必双爆；不明死亡恢复沿用，不能重新判断。</summary>
        public bool SettlementFlyingSwordDoubleDrop;
        /// <summary>已预留死亡是否由飞剑秒杀造成，恢复时补发同一81/6提示。</summary>
        public bool SettlementFlyingSwordInstantKill;
        /// <summary>是否正在执行视野移动或可见状态维护；返程归位后暂停高频推进。</summary>
        public bool AoiActive;
        /// <summary>本次唤醒时的游走中心及返程目标。</summary>
        public int AoiHomeX;
        /// <summary>本次唤醒时的中心纵坐标。</summary>
        public int AoiHomeY;
        /// <summary>与战斗仇恨分离的近距离追踪角色。</summary>
        public long AoiTargetActorId;
        /// <summary>视野追踪角色当前账号编号。</summary>
        public int AoiTargetAccountId;
        /// <summary>当前视野移动阶段。</summary>
        public MonsterAoiMode AoiMode;
        /// <summary>进入视野后必须补做一次死亡、复生及地物期限维护。</summary>
        public bool AoiMaintenancePending;
        /// <summary>怪物游走、追踪或返程的下一次单调毫秒移动时刻。</summary>
        public long NextMoveAt;
        /// <summary>实例异常后的短暂退避回调数，避免单体故障拖慢整场。</summary>
        public int RetryTicks;
        public long TimerTicks;
        /// <summary>反击的单调毫秒截止值，保留小数相位以免100ms取整持续放大间隔。</summary>
        public double NextAttackAt;
        /// <summary>生成上次截止值时使用的攻击间隔，便于神盾倍率变更时调整当前周期。</summary>
        public double AttackIntervalMilliseconds;
        /// <summary>私有挑战关闭后让本实例时钟退出，不影响其他场景。</summary>
        public volatile bool Removed;
        public readonly RoleCombatState Combat = new();
        public volatile bool HasCombatEffects;
        public readonly List<GroundItemInfo> Drops = [];
    }

    /// <summary>地面编号与背包 UID 分离；结果不明时保留预留状态防二次领取。</summary>
    private sealed class GroundItemInfo
    {
        public int Uid;
        public int SceneId;
        public int InstanceId;
        /// <summary>与生成本物品的怪物一致的个人场景归属。</summary>
        public long SceneOwnerActorId;
        public int ItemId;
        /// <summary>玩家丢地保留整堆实例状态；怪物模板掉落保持null。</summary>
        public ItemInfo? Payload;
        /// <summary>尚未确认扣物的玩家地物不可同步或拾取；怪物地物默认已发布。</summary>
        public volatile bool Published = true;
        public int X;
        public int Y;
        public long ActorId;
        public long ProtectUntil;
        public long ExpireAt;
        public volatile bool Reserved;
        public long SettlementActorId;
        public string SettlementClaim = "";
        /// <summary>拾取事务正在执行时，到期任务不得把旧快照解释为回滚。</summary>
        public volatile bool SettlementInFlight;
    }

    /// <summary>绑定真实技能Protobuf及拾取、免费回城的自定义二进制入口。</summary>
    private void RegisterCombatHandlers()
    {
        RegisterProtobuf(2, 1, Protocol.c2sUseSkill.Parser, AttackCombatAsync, ownsAccountLocks: true);
        RegisterBinary(1, 65, PickGroundItemsAsync);
        RegisterBinary(1, 69, ReviveInTownAsync);
    }

    /// <summary>接受固定客户端回城0及肉身原地1分支，消耗与生命恢复同候选保存。</summary>
    /// <param name="session">持账号门的准确会话。</param><param name="body">单个int复活方式。</param>
    /// <returns>复活及场景同步完成的任务；存活角色不重复执行。</returns>
    private async Task ReviveInTownAsync(ClientSession session, byte[] body)
    {
        if (body.Length != 4)
            throw new InvalidDataException("复活请求长度无效。");
        int method = BinaryPrimitives.ReadInt32LittleEndian(body);
        if (method is not (0 or 1))
            throw new GameplayException("该复活方式不属于当前地图的可用分支。");
        // 复活入口已持账号门，只读当前权威状态，不再复制整角色。
        RoleInfo role = roles.Peek(session);
        if (role.Hp > 0)
            return;
        if (await TryReviveStrongerTreasureAsync(session, method))
        {
            await TriggerRoleRevivedPassivesAsync(session, Environment.TickCount64);
            return;
        }
        if (method == 1)
        {
            if (StrongerCombatHelper.Active(role, "revive:ban"))
                throw new GameplayException("当前状态禁止原地复活。");
            await CommitGameplayAsync(session, candidate =>
            {
                if (candidate.Hp > 0) return;
                if (StrongerCombatHelper.InPlaceRemaining(candidate, config) <= 0)
                    throw new GameplayException("今日原地复活次数已用完。");
                string day = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMdd",
                    System.Globalization.CultureInfo.InvariantCulture);
                string key = "stronger:revive:" + day;
                candidate.Game.Counters[key] = checked(candidate.Game.Counters.GetValueOrDefault(key) + 1);
                candidate.Hp = Math.Max(1, (long)candidate.Game.Attributes.GetValueOrDefault(2));
                candidate.Mp = Math.Max(0, (long)candidate.Game.Attributes.GetValueOrDefault(3));
            });
            deadTimes.TryRemove(role.ActorId, out _);
            await TriggerRoleRevivedPassivesAsync(session, Environment.TickCount64);
            return;
        }
        if (deadTimes.TryGetValue(role.ActorId, out long time) &&
            Environment.TickCount64 - time < config.Combat.ReviveWaitSeconds * 1000L)
            throw new GameplayException("请等待复活倒计时结束。");
        await TransferSceneAsync(session, config.GetMap(50003, 7003), true);
        deadTimes.TryRemove(role.ActorId, out _);
        await TriggerRoleRevivedPassivesAsync(session, Environment.TickCount64);
    }

    /// <summary>同一异步门内验证及预留整批地物，入包和领取键使用同一角色事务。</summary>
    /// <param name="session">持账号门的拾取者。</param><param name="body">short 数量和 int 地面编号列表。</param>
    /// <returns>入包提交及地物删除通知完成的任务。</returns>
    private async Task PickGroundItemsAsync(ClientSession session, byte[] body)
    {
        if (body.Length < 2)
            throw new InvalidDataException("拾取请求不完整。");
        int count = BinaryPrimitives.ReadInt16LittleEndian(body);
        if (count is < 1 or > 50 || body.Length != 2 + count * 4)
            throw new InvalidDataException("拾取数量或长度无效。");
        int[] requested = new int[count];
        for (int index = 0; index < count; index++)
            requested[index] = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(2 + index * 4));
        if (requested.Distinct().Count() != count)
            throw new InvalidDataException("拾取请求含重复地面编号。");
        // 拾取高频路径直接读取权威引用判断距离和场景，提交后旧引用保持原基线。
        RoleInfo before = roles.Peek(session);
        if (before.Hp <= 0)
            throw new GameplayException("角色死亡后不能拾取。");
        int automaticRange = AutomaticPickRange(before);
        SemaphoreSlim combatGate = CombatGate(before.InstanceId, before.MapId, SceneOwnerActorId(before));
        List<GroundItemInfo> available = [];
        await combatGate.WaitAsync();
        try
        {
            long now = Environment.TickCount64;
            foreach (int uid in requested)
            {
                if (!groundItems.TryGetValue(uid, out GroundItemInfo? item) || item.Reserved || !item.Published)
                    continue;
                if (item.SceneId != before.MapId || item.InstanceId != before.InstanceId ||
                    item.SceneOwnerActorId != SceneOwnerActorId(before) || item.ExpireAt <= now)
                    continue;
                long dx = Math.Abs((long)before.X - item.X), dy = Math.Abs((long)before.Y - item.Y);
                bool manual = Math.Max(dx, dy) <= config.Combat.PickDistance;
                // DropCC菱形搜索的中心各轴抖动±1；远距自动拾取仅限有资格角色的本人地物。
                bool automatic = automaticRange >= 0 && item.ActorId == before.ActorId &&
                    Math.Max(0, dx - 1) + Math.Max(0, dy - 1) <= automaticRange;
                if (!manual && !automatic)
                    continue;
                if (item.ActorId != before.ActorId && item.ProtectUntil > now)
                    continue;
                available.Add(item);
            }
            if (available.Count == 0)
                return;
            foreach (GroundItemInfo item in available)
            {
                item.Reserved = true;
                item.SettlementActorId = before.ActorId;
                item.SettlementClaim = $"pickup:{combatRunId}:{item.Uid}";
                item.SettlementInFlight = true;
            }
        }
        finally { combatGate.Release(); }
        // 预留已在场景门内完成，内存推进与客户端同步期间不持有场景门。
        // 只复制拾取会改动的模块作为差分基线和失败回滚依据，避免克隆整份角色。
        RoleInfo baseline = PickupBaseline(roles.Peek(session));
        RoleInfo after;
        try
        {
            try
            {
                // 拾取直接原地修改权威缓存，周期存档负责写回；异常时按局部基线恢复。
                after = roles.MutateRuntime(session, candidate =>
                {
                    candidate.Game.ExperienceGain = 0;
                    foreach (GroundItemInfo item in available)
                    {
                        if (!candidate.Game.Claims.Add(item.SettlementClaim))
                            continue;
                        // 实例类奖励按堆栈并入背包，避免逐个实例拆成多条普通物品。
                        if (item.Payload is ItemInfo payload)
                        {
                            // 离线挂机使用独立容量，不与在线背包混用。
                            if (session.IsOfflineRobot)
                                OfflineHangupHelper.AddInstance(candidate, config, payload);
                            else
                                BagHelper.AddInstance(candidate, config, payload);
                        }
                        else
                        {
                            // 怪物掉落沿用模板奖励；玩家丢地则由payload保留完整堆栈状态。
                            if (session.IsOfflineRobot)
                                OfflineHangupHelper.ApplyRewards(candidate, config, [new RewardInfo(1, item.ItemId, 1)]);
                            else
                                RewardHelper.Apply(candidate, config, [new RewardInfo(1, item.ItemId, 1)]);
                            // 首获仅登记实际成功拾取的怪物产物，玩家丢地和普通发奖不能冒充掉落。
                            GameplayEventHelper.OnEvent(candidate, config,
                                new GameplayEvent("monster-loot", item.ItemId, 1, item.SceneId));
                        }
                    }
                    // 红包自动开启与飞剑自动领取是特权行为，拾取路径也必须即时结算。
                    RedPacketHelper.ProcessAutoOpen(candidate, config);
                    FlyingSwordHelper.ProcessPending(candidate, config);
                    // 拾取奖励可能跨级；升级时原地刷新系统和面板。
                    if ((long)candidate.Level + candidate.Game.ExtraLevel > (long)baseline.Level + baseline.Game.ExtraLevel)
                    {
                        GameplayEventHelper.Refresh(candidate, config);
                        RoleAttrHelper.Recalculate(candidate, config);
                        candidate.Hp = candidate.HpMax;
                        candidate.Mp = candidate.MpMax;
                        candidate.Game.Attributes[0] = candidate.Hp;
                        candidate.Game.Attributes[1] = candidate.Mp;
                    }
                    // 天劫期间禁止任何回血，升级回满也不能绕过试炼规则。
                    if (MainlandTrialIsActive(session) && candidate.Hp > baseline.Hp)
                    {
                        candidate.Hp = Math.Min(baseline.Hp, candidate.HpMax);
                        candidate.Game.Attributes[0] = candidate.Hp;
                    }
                });
            }
            catch (SaveUncertainException)
            {
                // 保持预留直到保存确认；不能把未知提交当作回滚后重新开放拾取。
                throw;
            }
            catch
            {
                // 原地推进失败时从局部基线恢复角色，避免背包/首获等半改状态留在权威缓存。
                roles.MutateRuntime(session, role => RestorePickupBaseline(role, baseline));
                await combatGate.WaitAsync();
                try
                {
                    foreach (GroundItemInfo item in available)
                        item.Reserved = false;
                }
                finally { combatGate.Release(); }
                throw;
            }
            // 拾取差分排入后台通知队列，先释放账号门让后续攻击及时回包。
            EnqueueCommittedGameplayNotification(session, baseline, after);
            // 首获公共预留涉及全局门和公共账本，命中时转后台执行，不阻塞拾取与后续攻击。
            if (NeedsFirstAchievementReservation(baseline, after))
                EnqueuePickupFirstAchievements(session, baseline, after);
            await combatGate.WaitAsync();
            try
            {
                foreach (GroundItemInfo item in available)
                {
                    RemoveGroundItem(item.Uid);
                    if (playerDrops.TryGetValue((item.InstanceId, item.SceneId, item.SceneOwnerActorId), out var drops))
                        drops.TryRemove(item.Uid, out _);
                }
            }
            finally { combatGate.Release(); }
            await BroadcastCombatAsync(before, 1, 73, RemoveDrops(available.Select(item => item.Uid)));
        }
        finally
        {
            foreach (GroundItemInfo item in available)
                item.SettlementInFlight = false;
        }
    }

    /// <summary>复制拾取可能改动的模块作为差分基线与失败回滚依据，避免克隆整份角色。</summary>
    /// <param name="role">拾取前权威角色。</param>
    /// <returns>可变模块独立、其余模块共享只读引用的局部快照。</returns>
    private static RoleInfo PickupBaseline(RoleInfo role)
    {
        // 外壳与战斗/属性层复制，未涉及模块共享引用让后台差分自动跳过。
        RoleInfo baseline = role.ShallowClone();
        baseline.Combat = role.Combat.Clone();
        baseline.AttributeLayers = role.AttributeLayers.Clone();
        baseline.SkillCooldownEnds = new(role.SkillCooldownEnds);
        RoleGameState game = role.Game.ShallowClone();
        // 拾取奖励、事件与自动领取可能改动的集合全部独立复制。
        game.Items = role.Game.Items.Select(item => item.Clone()).ToList();
        game.Currencies = role.Game.Currencies.Select(currency => currency.Clone()).ToList();
        game.Tasks = role.Game.Tasks.ToDictionary(pair => pair.Key, pair => pair.Value.Clone());
        game.Claims = [.. role.Game.Claims];
        game.OpenSystems = [.. role.Game.OpenSystems];
        game.Counters = new(role.Game.Counters);
        game.Attributes = new(role.Game.Attributes);
        game.Activities = role.Game.Activities.Clone();
        game.RedPackets = role.Game.RedPackets.Clone();
        game.RedPacketActivities = role.Game.RedPacketActivities.Clone();
        game.FlyingSword = role.Game.FlyingSword.Clone();
        game.FirstAchievements = role.Game.FirstAchievements.Clone();
        game.Dress = role.Game.Dress.Clone();
        game.Titles = role.Game.Titles.Clone();
        game.Collection = role.Game.Collection.Clone();
        game.OfflineHangup = role.Game.OfflineHangup.Clone();
        game.AscensionRoad = role.Game.AscensionRoad.Clone();
        game.CountryWarPass = role.Game.CountryWarPass.Clone();
        baseline.Game = game;
        return baseline;
    }

    /// <summary>原地推进失败时从局部基线恢复角色，避免半改状态污染权威缓存。</summary>
    /// <param name="role">需要恢复的权威角色。</param>
    /// <param name="baseline">拾取前局部快照。</param>
    private static void RestorePickupBaseline(RoleInfo role, RoleInfo baseline)
    {
        // 只恢复拾取会修改的字段和模块，未复制模块未被改动。
        role.Game = baseline.Game;
        role.Combat = baseline.Combat;
        role.AttributeLayers = baseline.AttributeLayers;
        role.SkillCooldownEnds = baseline.SkillCooldownEnds;
        role.Hp = baseline.Hp;
        role.HpMax = baseline.HpMax;
        role.Mp = baseline.Mp;
        role.MpMax = baseline.MpMax;
        role.Level = baseline.Level;
        role.Exp = baseline.Exp;
        role.PublicAttackCooldownEnd = baseline.PublicAttackCooldownEnd;
    }

    /// <summary>依据当前副本和有效拾取特权恢复客户端自动拾取范围，禁止地图仍保留手动近距拾取。</summary>
    /// <param name="role">持账号门的可信角色快照。</param>
    /// <returns>允许的菱形搜索半径；未开放自动拾取时为负一。</returns>
    private int AutomaticPickRange(RoleInfo role)
    {
        JsonElement instance = config.GetMap(role.InstanceId, role.MapId).InstanceDefinition;
        int mode = instance.TryGetProperty("dropAutoGet", out JsonElement value) ? value.GetInt32() : 0;
        Dictionary<int, int> special = PrivilegeHelper.SpecialAttributes(role, config);
        // 模块780156：AutoPick=1、CanNotAutoPick=2；额外范围来自特殊属性2。
        bool fullScreen = BuffHelper.HasFullScreenPickup(role);
        if (mode == 2 || mode != 1 && special.GetValueOrDefault(5) < 1 && !fullScreen)
            return -1;
        if (fullScreen)
            return int.MaxValue;
        int range = config.Table("MiscConfig").GetProperty("pickRange").GetInt32();
        return checked(range + Math.Max(0, special.GetValueOrDefault(2)));
    }

    /// <summary>全屏Buff按所属角色秒事件收集本场景本人地物，再复用真实拾取校验与同次保存。</summary>
    /// <param name="session">已持账号门的准确连接。</param>
    /// <returns>至多五十件地物的拾取完成任务；背包不足留待下一次有效回调。</returns>
    private async Task PickFullScreenBuffDropsAsync(ClientSession session)
    {
        // 全屏拾取资格只读权威引用，不复制整份角色。
        RoleInfo role = roles.Peek(session);
        if (role.Hp <= 0 || !BuffHelper.HasFullScreenPickup(role) || AutomaticPickRange(role) < 0)
            return;
        int[] requested;
        SemaphoreSlim scene = CombatGate(role.InstanceId, role.MapId, SceneOwnerActorId(role));
        await scene.WaitAsync();
        try
        {
            // 只遍历当前场景怪物持有的掉落，不在角色回调扫描全服地物。
            long now = Environment.TickCount64;
            int[] monsterDrops = monsters.TryGetValue((role.InstanceId, role.MapId, SceneOwnerActorId(role)), out List<MonsterInfo>? list)
                ? list.SelectMany(monster => monster.Drops)
                    .Where(item => !item.Reserved && item.ActorId == role.ActorId && item.ExpireAt > now &&
                        groundItems.ContainsKey(item.Uid))
                    .OrderBy(item => item.Uid).Take(50).Select(item => item.Uid).ToArray() : [];
            int remaining = Math.Max(0, 50 - monsterDrops.Length);
            int[] ownPlayerDrops = playerDrops.TryGetValue((role.InstanceId, role.MapId, SceneOwnerActorId(role)),
                out var playerScene)
                ? playerScene.Values.Where(item => !item.Reserved && item.ActorId == role.ActorId &&
                    item.ExpireAt > now && groundItems.ContainsKey(item.Uid)).OrderBy(item => item.Uid)
                    .Take(remaining).Select(item => item.Uid).ToArray() : [];
            requested = monsterDrops.Concat(ownPlayerDrops).ToArray();
        }
        finally { scene.Release(); }
        if (requested.Length == 0)
            return;
        byte[] body = new byte[2 + requested.Length * 4];
        BinaryPrimitives.WriteInt16LittleEndian(body, (short)requested.Length);
        for (int index = 0; index < requested.Length; index++)
            BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(2 + index * 4), requested[index]);
        try { await PickGroundItemsAsync(session, body); }
        catch (GameplayException)
        {
            // 背包不足等预期业务拒绝不打断移动、恢复和Buff到期回调，物品仍留在场景。
        }
    }

    /// <summary>根据刷新点自身周期生成复生时刻，零周期保留一次性死亡状态。</summary>
    /// <param name="monster">已完成死亡结算的怪物。</param><param name="now">单调毫秒时钟。</param>
    /// <returns>复生毫秒时刻；不复生返回零。</returns>
    private static long RespawnTime(MonsterInfo monster, long now) =>
        monster.Spawn.RespawnSeconds == 0 ? 0 : checked(now + monster.Spawn.RespawnSeconds * 1000L);

    /// <summary>只在角色待确认状态已经解除时返回权威缓存，防止把旧快照误判为回滚。</summary>
    /// <param name="actorId">结算发起角色。</param><returns>已经确认的状态，尚未确认时为空。</returns>
    private RoleInfo? ConfirmedSettlementRole(long actorId)
    {
        RoleInfo? identity = roles.Find(actorId);
        if (identity is null || roles.Uncertain(identity.AccountId).Any(value => value.ActorId == actorId))
            return null;
        // 确认标志之后再重取状态，不能用确认前取得的旧快照判定领取键不存在。
        RoleInfo? role = roles.Find(actorId);
        if (roles.Uncertain(identity.AccountId).Any(value => value.ActorId == actorId))
            return null;
        return role;
    }

    /// <summary>入场后补发当前归属场景实体；个人副本只同步自身召唤与领域。</summary>
    /// <param name="session">已完成玩家实体互见的会话。</param><param name="role">入场快照。</param>
    /// <returns>怪物、地物及技能实体同步完成的任务。</returns>
    private async Task SendCombatSceneAsync(ClientSession session, RoleInfo role)
    {
        long sceneOwner = SceneOwnerActorId(role);
        SemaphoreSlim combatGate = CombatGate(role.InstanceId, role.MapId, SceneOwnerActorId(role));
        await combatGate.WaitAsync();
        try
        {
            // 个人转职秘境没有公共怪物刷新依据，不能借同编号共享集合补发。
            if (sceneOwner == 0 || DragonDungeonHelper.IsPrivateMap(role.InstanceId) ||
                StrongerTreasureMapHelper.IsPrivateMap(role.InstanceId, role.MapId))
            {
                EnsureMonsters(role.InstanceId, role.MapId, sceneOwner);
                // 场景任务在最后一名玩家离开时退出；重入时即使怪物已存在也要重新唤醒。
                StartMonsterTimer(role.InstanceId, role.MapId, sceneOwner);
                // 入场者仅接收下面的完整快照，已有在线者仍接收本轮结算和复生增量。
                foreach (MonsterInfo monster in monsters[(role.InstanceId, role.MapId, SceneOwnerActorId(role))])
                    await MaintainMonsterAsync(monster, Environment.TickCount64, session);
                // 待确认死亡仍展示提交前的存活状态；若最终回滚，新入场者也不会缺失该实体。
                foreach (MonsterInfo monster in monsters[(role.InstanceId, role.MapId, SceneOwnerActorId(role))].Where(value => value.Hp > 0))
                {
                    await SendAsync(session, 0, 4, MonsterState(monster));
                    // 后进入场景的客户端同样恢复真实染色；效果到期仍由怪物时钟统一广播移除。
                    long snapshotAt = Environment.TickCount64;
                    foreach (CombatEffectInfo effect in monster.Combat.Effects.Values
                                 .Where(value => value.ExpiresAt > snapshotAt))
                        await SendAsync(session, 2, 2,
                            AddCombatEffect(monster.Handle, effect.Id, effect.SourceHandle));
                }
                // S1/93需要包含死亡项，入场者才能恢复原坐标墓碑，而不是只看到当前存活实体。
                MonsterInfo[] sceneMonsters = monsters[(role.InstanceId, role.MapId, sceneOwner)].ToArray();
                byte[] bossStates = SwordWallHelper.IsMap(role.InstanceId, role.MapId)
                    ? SwordWallBossPacket(role.InstanceId, role.MapId, sceneMonsters
                        .Where(monster => !monster.Removed && monster.HomeSpawn.MonsterId ==
                            SwordWallHelper.BossId(config, role.InstanceId, role.MapId))
                        .Select(SwordWallBossRow).ToArray())
                    : SceneBossStatePacket(role.InstanceId, role.MapId, sceneMonsters);
                // 官方入场顺序为实体快照后紧接S1/93；火龙地图不能等待通用通知队列，否则小地图初始化时没有BOSS目录。
                await SendAsync(session, 1, 93, bossStates);
                GroundItemInfo[] monsterDrops = monsters[(role.InstanceId, role.MapId, sceneOwner)]
                    .SelectMany(monster => monster.Drops).Where(item => item.ExpireAt > Environment.TickCount64 &&
                        groundItems.ContainsKey(item.Uid)).ToArray();
                foreach (GroundItemInfo[] batch in monsterDrops.Chunk(128))
                    await SendAsync(session, 1, 72, DropState(batch));
            }
            // 玩家地物按场景索引取快照；无怪物或个人场景也必须能显示丢弃物。
            GroundItemInfo[] playerSceneDrops = playerDrops.TryGetValue(
                (role.InstanceId, role.MapId, sceneOwner), out var playerScene)
                ? playerScene.Values.Where(item => item.Published && !item.Reserved &&
                    item.ExpireAt > Environment.TickCount64).ToArray()
                : [];
            foreach (GroundItemInfo[] batch in playerSceneDrops.Chunk(128))
                await SendAsync(session, 1, 72, DropState(batch));
            await SendSkillSummonsAsync(session, role);
            await SendSkillFieldsAsync(session, role);
            // 既有实体快照发送后恢复本人的随行宝宝，广播同时覆盖入场者与原场景成员。
            await AttachFollowingSkillSummonsOwnedAsync(session, role);
        }
        finally
        {
            combatGate.Release();
            await FlushSwordWallEventsAsync();
        }
    }

    /// <summary>授予普攻及持久化已学的新手职业技能，避免客户端自动选择高级技能。</summary>
    /// <param name="session">主角色会话。</param><param name="role">角色快照。</param>
    /// <returns>技能列表同步任务。</returns>
    private Task SendBasicSkillsAsync(ClientSession session, RoleInfo role)
        => SendAsync(session, 2, 20, CombatSkills(role));

    /// <summary>构造与原初始化位置兼容的主角色真实战斗技能列表。</summary>
    /// <param name="role">当前主角色。</param><returns>S2/20 正文。</returns>
    private byte[] CombatSkills(RoleInfo role)
    {
        using GameByteWriter writer = new();
        writer.Double(EntityHandle(role));
        int[] skills = ExecutableCombatSkillIds(role);
        writer.Int(skills.Length);
        foreach (int skill in skills)
            writer.Int(skill);
        return writer.ToArray();
    }

    /// <summary>首次访问副本场景组合时按明确刷新点和数量建立独立实体，生命保留模板精度。</summary>
    /// <param name="instanceId">当前角色所在副本。</param>
    /// <param name="sceneId">该副本关联的场景。</param>
    /// <param name="ownerActorId">个人场景归属；公共场景为零。</param>
    private void EnsureMonsters(int instanceId, int sceneId, long ownerActorId = 0)
    {
        (int InstanceId, int SceneId, long OwnerActorId) key = (instanceId, sceneId, ownerActorId);
        if (monsters.ContainsKey(key))
            return;
        SceneInfo map = config.GetMap(instanceId, sceneId);
        List<MonsterInfo> list = [];
        IReadOnlyList<MonsterSpawn> spawns = MonsterSpawns(instanceId, sceneId, ownerActorId, map);
        int stableIndex = 0;
        long attackNow = Environment.TickCount64;
        double attackInterval = Math.Max(1, config.Combat.MonsterAttackIntervalMs);
        foreach (MonsterSpawn spawn in spawns)
        {
            decimal hp = MonsterHelper.MaximumHp(config, spawn.MonsterId);
            for (int index = 0; index < spawn.Count; index++)
            {
                // 同点多个实体也使用独立稳定句柄和索引，死亡代次与墓碑不互相覆盖。
                list.Add(new MonsterInfo
                {
                    Handle = Interlocked.Increment(ref nextMonsterHandle), SceneId = sceneId, InstanceId = map.InstanceId,
                    Spawn = spawn, HomeSpawn = spawn, StableIndex = checked(++stableIndex),
                    HpMax = hp, Hp = hp, SceneOwnerActorId = ownerActorId,
                    AttackIntervalMilliseconds = attackInterval, NextAttackAt = attackNow + attackInterval
                });
            }
        }
        if (!monsters.TryAdd(key, list))
            throw new InvalidOperationException("怪物场景重复创建。");
        // 每个副本场景只在首次激活提示一次，避免把缺少刷怪依据误认成模块未运行。
        if (list.Count == 0)
        {
            //UIMessage.SendUIMsg($"怪物场景 {instanceId}/{sceneId} 无可运行刷新依据，详见 Data/monster-coverage-report.json。");
        }
    }

    /// <summary>统一解析运行和查询使用的场景刷新序列，保证稳定索引口径一致。</summary>
    /// <param name="instanceId">副本编号。</param><param name="sceneId">场景编号。</param>
    /// <param name="ownerActorId">个人场景归属；公共场景为零。</param><param name="map">已解析地图。</param>
    /// <returns>按实体创建顺序排列的刷新点。</returns>
    private IReadOnlyList<MonsterSpawn> MonsterSpawns(int instanceId, int sceneId, long ownerActorId, SceneInfo map) =>
        ownerActorId == 0 && MonsterWarrantHelper.IsMap(config, map)
            ? MonsterWarrantHelper.Spawns(config, map)
            : ownerActorId == 0 && CountryWarHelper.Cities(config, 1).Contains(instanceId)
            ? CountryWarSpawns(map)
            : StrongerTreasureMapHelper.IsRecommendedFairylandMap(config, instanceId, sceneId) ||
            StrongerWorldMapHelper.IsMap(instanceId, sceneId) ||
            StrongerWorldMapHelper.IsJourney(instanceId, sceneId)
            ? StrongerTreasureMapHelper.Spawns(config, instanceId, sceneId, ownerActorId,
                ownerActorId == 0 ? null : roles.Find(ownerActorId))
            : DragonDungeonHelper.IsMap(instanceId, sceneId)
            ? DragonDungeonHelper.Spawns(config, instanceId, sceneId, ownerActorId,
                ownerActorId == 0 ? null : roles.Find(ownerActorId))
            : ownerActorId == 0 ? map.Spawns : [];

    /// <summary>按固定S1/93布局编码全场景存活与死亡BOSS墓碑状态。</summary>
    /// <param name="instanceId">副本编号。</param><param name="sceneId">场景编号。</param>
    /// <param name="sceneMonsters">所属场景门内取得的实体快照。</param><returns>可直接发送的协议正文。</returns>
    private byte[] SceneBossStatePacket(int instanceId, int sceneId, IEnumerable<MonsterInfo> sceneMonsters)
    {
        MonsterInfo[] bosses = sceneMonsters.Where(monster =>
                !monster.Removed && IsBossMonster(monster))
            .OrderBy(monster => monster.StableIndex).ToArray();
        bool fireLand = IsFireDragonLandMap(instanceId, sceneId);
        return SwordWallBossPacket(instanceId, sceneId, bosses
            .Select((monster, index) => SceneMonsterStateRow(monster, fireLand ? index + 1 : null))
            .ToArray());
    }

    /// <summary>把刷新实例编码为稳定索引的墓碑行，死亡保留实际坐标，复生恢复刷新点。</summary>
    /// <param name="monster">场景门内的怪物实例。</param><returns>S1/93单项状态。</returns>
    /// <param name="stateIndex">可选的协议稳定索引；为空时沿用实体创建索引。</param>
    private static (int Id, int X, int Y, int Blood, double Revive, int Index) SceneMonsterStateRow(
        MonsterInfo monster, int? stateIndex = null) =>
        (monster.Spawn.MonsterId, monster.Spawn.X, monster.Spawn.Y,
            monster.Hp > 0 && monster.HpMax > 0
                ? Math.Clamp((int)decimal.Ceiling(monster.Hp * 100 / monster.HpMax), 1, 100) : 0,
            monster.Hp <= 0 && monster.RespawnAt > Environment.TickCount64
                ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d +
                    (monster.RespawnAt - Environment.TickCount64) / 1000d : 0,
            DragonDungeonHelper.IsMap(monster.InstanceId, monster.SceneId)
                ? DragonSpawnIndex(monster.HomeSpawn.Key) : stateIndex ?? monster.StableIndex);

    /// <summary>识别共用 map10104 的火龙圣地场景，供首领状态使用紧凑索引。</summary>
    /// <param name="instanceId">副本编号。</param><param name="sceneId">场景编号。</param>
    /// <returns>属于火龙圣地 1 至 36 层时为真。</returns>
    private static bool IsFireDragonLandMap(int instanceId, int sceneId) =>
        instanceId == sceneId && instanceId is >= 402001 and <= 402036;

    /// <summary>把地物写入全服与场景两个索引，供拾取和落点检测共用同一事实。</summary>
    /// <param name="item">已发布的地物。</param>
    /// <returns>唯一编号首次加入时为真。</returns>
    private bool TryAddGroundItem(GroundItemInfo item)
    {
        // 全服索引是唯一事实来源，重复编号不重复登记。
        if (!groundItems.TryAdd(item.Uid, item))
            return false;
        ConcurrentDictionary<int, GroundItemInfo> scene =
            sceneGroundItems.GetOrAdd((item.InstanceId, item.SceneId, item.SceneOwnerActorId),
                _ => new ConcurrentDictionary<int, GroundItemInfo>());
        // 场景索引与全服索引保持同一对象引用。
        scene[item.Uid] = item;
        return true;
    }

    /// <summary>按唯一编号移除地物，并同步场景索引。</summary>
    /// <param name="uid">地物唯一编号。</param>
    /// <returns>确实移除时为真。</returns>
    private bool RemoveGroundItem(int uid)
    {
        if (!groundItems.TryRemove(uid, out GroundItemInfo? item))
            return false;
        // 只有场景索引存在时才需要反向清理，避免为已清空的场景分配字典。
        if (sceneGroundItems.TryGetValue((item.InstanceId, item.SceneId, item.SceneOwnerActorId),
                out ConcurrentDictionary<int, GroundItemInfo>? scene))
            scene.TryRemove(uid, out _);
        return true;
    }

    /// <summary>获取本场景已占用的落点集合，掉落规划不再扫描全服地物。</summary>
    /// <param name="instanceId">副本编号。</param><param name="sceneId">场景编号。</param>
    /// <param name="owner">场景归属角色。</param>
    /// <returns>当前场景所有地物占用的格子。</returns>
    private HashSet<(int X, int Y)> SceneOccupiedCells(int instanceId, int sceneId, long owner)
    {
        // 场景没有地物时直接返回空集合，不需要构建字典。
        if (!sceneGroundItems.TryGetValue((instanceId, sceneId, owner),
                out ConcurrentDictionary<int, GroundItemInfo>? scene))
            return [];
        return scene.Values.Select(value => (value.X, value.Y)).ToHashSet();
    }

    /// <summary>结算普通掉落与独立的瑶池单件必掉神女；双爆不复制神女。</summary>
    /// <param name="monster">刚确认死亡的怪物。</param><param name="owner">当前结算角色。</param>
    /// <param name="flyingSwordInstantKill">调用方已经确认具有398特权的飞剑秒杀。</param>
    /// <returns>已加入本场景运行状态的地物；全图无空位时记录缺口并停止生成剩余地物。</returns>
    private List<GroundItemInfo> CreateDrops(MonsterInfo monster, RoleInfo owner,
        bool flyingSwordInstantKill = false)
    {
        // 火龙挑战在击杀事务中按明确奖励表结算，预览候选不能再作为普通地物全送一次。
        if (DragonDungeonHelper.IsMap(monster.InstanceId, monster.SceneId) ||
            AscensionRoadHelper.IsMap(config, monster.InstanceId, monster.SceneId) ||
            monster.HomeSpawn.SourceKind == "country-war-config")
            return [];
        List<(int Item, int Count)> candidates = [];
        JsonElement template = config.Entry("MonstersConfig", monster.Spawn.MonsterId);
        if (template.TryGetProperty("award", out JsonElement awards) && awards.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement reward in awards.EnumerateArray())
            {
                // 嵌套候选、职业限制和必爆标记等语义未恢复时停用，不能在已提交死亡后抛错或猜概率。
                if (reward.ValueKind != JsonValueKind.Object ||
                    reward.EnumerateObject().Any(property => property.Name is not ("type" or "id" or "count")) ||
                    !reward.TryGetProperty("type", out JsonElement type) || type.ValueKind != JsonValueKind.Number ||
                    !type.TryGetInt32(out int rewardType) ||
                    rewardType != 1 ||
                    !reward.TryGetProperty("id", out JsonElement id) || id.ValueKind != JsonValueKind.Number ||
                    !id.TryGetInt32(out int itemId) ||
                    !reward.TryGetProperty("count", out JsonElement count) || count.ValueKind != JsonValueKind.Number ||
                    !count.TryGetInt32(out int amount))
                {
                    WarnDrop($"怪物 {monster.Spawn.MonsterId} 存在未确认语义的地面奖励候选，已停用该候选。");
                    continue;
                }
                candidates.Add((itemId, amount));
            }
        }
        // 额外掉落已在配置首次访问时按怪物编号索引，这里不再遍历整张附加表。
        foreach ((int item, int count) in config.ExtraDropsFor(monster.Spawn.MonsterId))
            candidates.Add((item, count));
        int[] goddessGroup = YaochiFairylandHelper.GoddessDropGroup(config,
            monster.InstanceId, monster.SceneId, monster.Spawn.MonsterId);
        int goddessItem = 0;
        if (goddessGroup.Length != 0)
        {
            // 直接读取已确认角色行中的随机结果，保存结果不明恢复也不会重新掷点。
            if (!owner.Game.YaochiGoddessDrops.TryGetValue(monster.Spawn.MonsterId,
                    out YaochiGoddessDropInfo? fact) || fact.Claim != monster.SettlementClaim ||
                !goddessGroup.Contains(fact.ItemId))
                throw new InvalidDataException("已确认的瑶池死亡缺少有效神女掉落结果。");
            goddessItem = fact.ItemId;
            // 神女离开普通概率池和所有追加轮次，水域宝石等其他奖励仍沿原规则处理。
            candidates.RemoveAll(candidate => YaochiFairylandHelper.GoddessPosition(config, candidate.Item) != 0);
        }
        List<GroundItemInfo> results = [];
        long now = Environment.TickCount64;
        if (goddessItem != 0)
        {
            GroundItemInfo reserved = monster.SettlementGoddessGround ??
                throw new InvalidDataException("瑶池神女死亡缺少已预留的落点。");
            // 预留跨越提交结果不明的等待期；确认后才启动保护与到期时钟并发布实物。
            reserved.ItemId = goddessItem;
            reserved.ProtectUntil = now + config.Combat.DropProtectionSeconds * 1000L;
            reserved.ExpireAt = now + config.Combat.DropLifetimeSeconds * 1000L;
            reserved.Reserved = false;
            reserved.Published = true;
            monster.Drops.Add(reserved);
            results.Add(reserved);
            monster.SettlementGoddessGround = null;
        }
        SceneInfo map = config.GetMap(monster.InstanceId, monster.SceneId);
        // 调用方持战斗门；包含待确认及尚未清理的地物，直到实际移除前均占用原格。
        HashSet<(int X, int Y)> occupied = SceneOccupiedCells(monster.InstanceId, monster.SceneId,
            monster.SceneOwnerActorId);
        using IEnumerator<(int X, int Y)> positions = EnumerateDropPositions(map, monster.Spawn.X, monster.Spawn.Y)
            .Where(position => !occupied.Contains(position)).GetEnumerator();
        // 地图级双爆同时读取动态实体目录，保证运行时组装的BOSS也能开放全图双爆。
        IEnumerable<int> sceneMonsterIds = monsters.TryGetValue(
            (monster.InstanceId, monster.SceneId, monster.SceneOwnerActorId),
            out List<MonsterInfo>? sceneMonsters)
            ? sceneMonsters.Select(value => value.Spawn.MonsterId)
            : [];
        bool doubleAllowed = DropRuleHelper.IsDoubleDropAllowed(config, monster.Spawn.MonsterId,
            monster.InstanceId, monster.SceneId, monster.SceneOwnerActorId, monster.Spawn, sceneMonsterIds);
        int repeatChance = Math.Clamp(AppearanceCombatHelper.AdditionalDropChance(owner, config, IsBossMonster(monster)) +
            FlyingSwordCombatHelper.DoubleDropChance(owner), 0, 10000);
        int rounds = doubleAllowed && (flyingSwordInstantKill || monster.SettlementFlyingSwordDoubleDrop ||
            DropRuleHelper.Roll(repeatChance)) ? 2 : 1;
        int chanceMultiplier = FlyingSwordCombatHelper.DropMultiplier(owner, IsBossMonster(monster));
        monster.SettlementFlyingSwordDoubleDrop = false;
        monster.SettlementFlyingSwordInstantKill = false;
        // 官职额外轮次也必须受同一双爆范围约束，避免特殊副本被属性侧门绕过。
        if (doubleAllowed)
            rounds = Math.Min(2, rounds + Math.Clamp(monster.SettlementOfficeDropRounds, 0, 1));
        monster.SettlementOfficeDropRounds = 0;
        List<DropRuleHelper.DropCandidate> selectedDrops = [];
        // 神女已使用提交前预留点只落一件；普通奖励仍独立执行一至两轮。
        for (int round = 0; round < rounds; round++)
            selectedDrops.AddRange(RollDropRound(candidates, owner, chanceMultiplier));
        foreach (DropRuleHelper.DropCandidate candidate in selectedDrops)
        {
            // sceneDropProto没有数量字段，每件独立落地；全部轮次共用枚举器，避免重叠落点。
            for (int index = 0; index < candidate.Count; index++)
            {
                if (!positions.MoveNext())
                {
                    // 全图已满时保留已生成结果，不能重叠或丢到墙里，也不重开下一轮。
                    WarnDrop($"地图 {monster.InstanceId}/{monster.SceneId} 无可用掉落空格，本次剩余掉落未生成。");
                    return results;
                }
                (int x, int y) = positions.Current;
                GroundItemInfo drop = new()
                {
                    Uid = checked((int)Interlocked.Increment(ref nextGroundId)),
                    SceneId = monster.SceneId, InstanceId = monster.InstanceId,
                    SceneOwnerActorId = monster.SceneOwnerActorId,
                    ItemId = candidate.ItemId, X = x, Y = y, ActorId = owner.ActorId,
                    ProtectUntil = now + config.Combat.DropProtectionSeconds * 1000L,
                    ExpireAt = now + config.Combat.DropLifetimeSeconds * 1000L
                };
                if (!TryAddGroundItem(drop))
                    throw new InvalidOperationException("地面物品编号重复。");
                monster.Drops.Add(drop);
                results.Add(drop);
            }
        }
        return results;
    }

    /// <summary>仅在死亡明确未提交时释放瑶池占位，不影响已发布地物。</summary>
    /// <param name="monster">持所属场景门的死亡预留实例。</param>
    private void ReleaseGoddessGround(MonsterInfo monster)
    {
        if (monster.SettlementGoddessGround is not GroundItemInfo reserved) return;
        RemoveGroundItem(reserved.Uid);
        monster.SettlementGoddessGround = null;
    }

    /// <summary>按候选族重新抽取一轮掉落；普通资源逐项判定，装备族一轮最多一件。</summary>
    /// <param name="candidates">怪物真实奖励候选。</param><param name="owner">奖励归属角色。</param>
    /// <param name="chanceMultiplier">昼夜奇遇对当前候选爆率的一次倍率。</param>
    /// <returns>本轮已命中的候选。</returns>
    private List<DropRuleHelper.DropCandidate> RollDropRound(
        IReadOnlyList<(int Item, int Count)> candidates, RoleInfo owner, int chanceMultiplier = 1)
    {
        Dictionary<string, List<DropRuleHelper.DropCandidate>> equipmentGroups = [];
        List<DropRuleHelper.DropCandidate> result = [];
        foreach ((int itemId, int count) in candidates)
        {
            if (count is < 1 or > 1000 ||
                !config.TryEntry("ItemConfig", itemId, out JsonElement item))
            {
                WarnDrop($"掉落 {itemId} 停用：数量或物品配置无效。");
                continue;
            }
            (string family, bool isEquipment) = DropRuleHelper.Classify(config, item, itemId);
            RewardInfo reward = new(1, itemId, count);
            double chance = Math.Clamp(DropRuleHelper.Chance(config, owner, reward, family, item) *
                chanceMultiplier, 0, 10000);
            DropRuleHelper.DropCandidate candidate = new(itemId, count, family, chance);
            if (!isEquipment)
            {
                if (DropRuleHelper.Roll(chance))
                    result.Add(candidate);
                continue;
            }
            if (!equipmentGroups.TryGetValue(family, out List<DropRuleHelper.DropCandidate>? group))
                equipmentGroups[family] = group = [];
            group.Add(candidate);
        }
        foreach (List<DropRuleHelper.DropCandidate> group in equipmentGroups.Values)
        {
            // 族门槛只掷一次，命中后按具体候选的有效概率加权选取一个部位。
            double familyChance = group.Max(value => value.ChanceBps);
            if (DropRuleHelper.Roll(familyChance) &&
                DropRuleHelper.ChooseWeighted(group) is DropRuleHelper.DropCandidate selected)
                result.Add(selected);
        }
        return result;
    }

    /// <summary>从死亡中心格向外枚举方形网格环，每个地图坐标至多返回一次。</summary>
    /// <param name="map">已加载边界及阻挡的当前地图。</param>
    /// <param name="centerX">怪物死亡横坐标。</param><param name="centerY">怪物死亡纵坐标。</param>
    /// <returns>中心、第一圈八格、第二圈十六格依次向外的可通行坐标，遇边界或阻挡跳过。</returns>
    private static IEnumerable<(int X, int Y)> EnumerateDropPositions(SceneInfo map, int centerX, int centerY)
    {
        if (map.IsWalkable(centerX, centerY))
            yield return (centerX, centerY);
        int maximumRadius = Math.Max(Math.Max(centerX, map.Columns - 1 - centerX),
            Math.Max(centerY, map.Rows - 1 - centerY));
        for (int radius = 1; radius <= maximumRadius; radius++)
        {
            int left = centerX - radius, right = centerX + radius;
            int top = centerY - radius, bottom = centerY + radius;
            // 上下边包含四角；左右边排除四角，避免同一批掉落重复使用一个格。
            for (int x = left; x <= right; x++)
            {
                if (map.IsWalkable(x, top)) yield return (x, top);
                if (map.IsWalkable(x, bottom)) yield return (x, bottom);
            }
            for (int y = top + 1; y < bottom; y++)
            {
                if (map.IsWalkable(left, y)) yield return (left, y);
                if (map.IsWalkable(right, y)) yield return (right, y);
            }
        }
    }

    /// <summary>对缺失掉落输入只记录一次诊断，避免每次击杀刷屏。</summary>
    /// <param name="message">缺口原因。</param>
    private void WarnDrop(string message)
    {
        if (dropWarnings.TryAdd(message, 0))
            UIMessage.SendUIMsg(message);
    }

    /// <summary>本地普通攻防公式，结果限制在当前生命内。</summary>
    /// <param name="attack">已应用普攻系数的攻击。</param><param name="defense">平均物防。</param>
    /// <param name="hp">目标当前生命。</param><returns>至少本地最小值且不超过生命的伤害。</returns>
    private int Damage(double attack, double defense, int hp)
    {
        double value = Math.Floor(attack - defense * config.Combat.DefenseFactor);
        if (!double.IsFinite(value))
            throw new InvalidDataException("战斗属性不是有限数值。");
        return (int)Math.Min(hp, Math.Max(config.Combat.MinimumDamage, value));
    }

    /// <summary>以随机攻击扣除配置防御，按十进制定点结算，避免大血量目标浮点吞伤。</summary>
    /// <param name="attack">面板随机值应用技能系数及对应万分比增伤后的有限攻击。</param>
    /// <param name="defense">对应配置防御上下限的均值；未配置时为零。</param>
    /// <param name="hp">目标可信的十进制当前生命。</param>
    /// <returns>不超过当前生命的十进制伤害；无效或超范围攻防明确拒绝。</returns>
    private decimal MonsterDamage(double attack, double defense, decimal hp)
    {
        if (!double.IsFinite(attack) || !double.IsFinite(defense))
            throw new InvalidDataException("战斗属性不是有限数值。");
        try
        {
            // 玩家攻击怪物直接扣配置防御，不再套用旧的半额防御系数。
            decimal value = decimal.Floor(checked((decimal)attack - (decimal)defense));
            return Math.Min(hp, Math.Max(config.Combat.MinimumDamage, value));
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException("战斗属性超过可结算数值范围。", ex);
        }
    }

    /// <summary>取得模板中显式给出的属性；未给出的防御按零处理。</summary>
    /// <param name="template">怪物模板。</param><param name="type">属性号。</param><returns>配置属性合计。</returns>
    private static double MonsterAttribute(JsonElement template, int type) =>
        template.GetProperty("attrs").EnumerateArray()
            .Where(value => value.GetProperty("type").GetInt32() == type)
            .Sum(value => value.GetProperty("value").GetDouble());

    /// <summary>在角色面板的两个整数端点内等概率抽取攻击值，包含最低和最高值。</summary>
    /// <param name="minimum">RoleAttrHelper重算后的攻击下限。</param>
    /// <param name="maximum">RoleAttrHelper重算后的攻击上限。</param>
    /// <returns>本次命中的整数攻击；端点相同返回固定值，倒置端点按大小排序。</returns>
    /// <exception cref="InvalidDataException">面板端点超出角色合法属性范围或不是整数。</exception>
    private static double RollRoleAttack(double minimum, double maximum)
    {
        if (!double.IsFinite(minimum) || !double.IsFinite(maximum) ||
            minimum < 0 || maximum < 0 ||
            minimum > BagHelper.MaximumExactInteger || maximum > BagHelper.MaximumExactInteger ||
            minimum != Math.Truncate(minimum) || maximum != Math.Truncate(maximum))
            throw new InvalidDataException("角色攻击上下限不是合法整数属性。");
        long lower = (long)Math.Min(minimum, maximum), upper = (long)Math.Max(minimum, maximum);
        // double精确整数上限小于long上限，右端点加一仍安全且保留最大攻击被抽中的机会。
        return Random.Shared.NextInt64(lower, upper + 1);
    }

    /// <summary>计算两个基础属性端点的均值。</summary>
    /// <param name="minimum">下限。</param><param name="maximum">上限。</param><returns>稳定平均值。</returns>
    private static double Average(double minimum, double maximum) => minimum / 2 + maximum / 2;

    /// <summary>按整数格切比雪夫距离验证近战与拾取。</summary>
    /// <param name="x">起点横坐标。</param><param name="y">起点纵坐标。</param>
    /// <param name="targetX">目标横坐标。</param><param name="targetY">目标纵坐标。</param>
    /// <returns>最大轴距离。</returns>
    private static long Distance(int x, int y, int targetX, int targetY) =>
        Math.Max(Math.Abs((long)x - targetX), Math.Abs((long)y - targetY));

    /// <summary>向给定快照所在场景广播，包括发起角色；不取得其他账号门。</summary>
    /// <param name="source">决定场景的快照。</param><param name="system">系统号。</param>
    /// <param name="message">消息号。</param><param name="body">已编码正文。</param>
    /// <returns>全部通知尝试完成的任务。</returns>
    private Task BroadcastCombatAsync(RoleInfo source, byte system, byte message, byte[] body) =>
        BroadcastCombatAsync(source.InstanceId, source.MapId, system, message, body,
            ownerActorId: SceneOwnerActorId(source));

    /// <summary>按明确副本和场景向在线成员并行广播，结算发起者离图后也不会通知到错误场景。</summary>
    /// <param name="instanceId">接收者所在副本。</param><param name="sceneId">接收者所在场景。</param>
    /// <param name="system">系统号。</param><param name="message">消息号。</param><param name="body">已编码正文。</param>
    /// <param name="excluded">以完整快照同步的入场会话；为空时不排除会话。</param>
    /// <param name="ownerActorId">个人场景归属；公共场景为零。</param>
    /// <returns>全部通知尝试完成的任务。</returns>
    private async Task BroadcastCombatAsync(int instanceId, int sceneId, byte system, byte message, byte[] body,
        ClientSession? excluded = null, long ownerActorId = 0)
    {
        // 直接使用场景成员快照，不再逐次扫描全服在线账号并按角色过滤。
        ClientSession[] peers = SceneGroup(instanceId, sceneId, ownerActorId).Members.Values
            .Where(value => value.Ready && !value.Superseded && !ReferenceEquals(value, excluded))
            .ToArray();
        // 接收方之间互不依赖，并行发送缩短战斗门的占用时间。
        await Task.WhenAll(peers.Select(peer => NotifyCombatPeerAsync(peer, system, message, body)));
    }

    /// <summary>向单个战斗接收方通知；发送故障只结束该连接，不中断同图其他玩家。</summary>
    /// <param name="peer">接收方。</param><param name="system">系统号。</param>
    /// <param name="message">消息号。</param><param name="body">已编码正文。</param>
    /// <returns>该接收方通知完成的任务。</returns>
    private async Task NotifyCombatPeerAsync(ClientSession peer, byte system, byte message, byte[] body)
    {
        try { await SendPeerAsync(peer, system, message, body); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // 经济结果已经提交；通知故障只结束接收方，不中断剩余场景结算。
            UIMessage.SendLogger($"战斗通知失败：{ex.GetType().Name}。");
            peer.Cancel();
        }
    }

    /// <summary>按 entityProto 编码真实怪物模板与当前生命。</summary>
    /// <param name="monster">场景怪物。</param><returns>S0/4 正文。</returns>
    private static byte[] MonsterState(MonsterInfo monster) => PacketHelper.Write(output =>
        PacketHelper.Nested(output, 1, PacketHelper.Write(entity =>
        {
            PacketHelper.Int(entity, 1, 3);
            PacketHelper.Double(entity, 2, monster.Handle);
            PacketHelper.Double(entity, 3, monster.Spawn.MonsterId);
            PacketHelper.Double(entity, 4, 0);
            PacketHelper.Int(entity, 5, monster.Spawn.X);
            PacketHelper.Int(entity, 6, monster.Spawn.Y);
            foreach ((int type, double value) in new (int, double)[]
                { (0, (double)monster.Hp), (1, 0), (2, (double)monster.HpMax), (3, 0), (73, 1500), (75, 1000) })
                PacketHelper.Nested(entity, 8, Attribute(type, value));
            PacketHelper.Int(entity, 10, 0);
            PacketHelper.Text(entity, 11, "");
            PacketHelper.Text(entity, 12, "");
        })));

    /// <summary>按技能消费函数顺序写施法者、技能、目标、中心和群攻列表。</summary>
    /// <param name="source">施法句柄。</param><param name="target">目标句柄。</param>
    /// <param name="skill">技能号。</param><param name="x">中心横坐标。</param><param name="y">中心纵坐标。</param>
    /// <param name="affected">群攻实际命中实体，缺省保留原单体布局。</param>
    /// <returns>S2/1 自定义正文。</returns>
    private static byte[] SkillResult(long source, long target, int skill, int x, int y,
        IReadOnlyList<long>? affected = null)
    {
        using GameByteWriter writer = new();
        writer.Double(source); writer.Int(skill); writer.Double(target);
        writer.Int(x); writer.Int(y); writer.Short(checked((short)(affected?.Count ?? 0)));
        if (affected is not null)
            foreach (long handle in affected) writer.Double(handle);
        return writer.ToArray();
    }

    /// <summary>血字第一句柄是受击者，伤害以负值写入，客户端取负后显示。</summary>
    /// <param name="target">受击句柄。</param><param name="source">攻击句柄。</param>
    /// <param name="damage">正伤害，恢复时为负数。</param><param name="skill">技能号。</param>
    /// <param name="flags">客户端原生血字标记。</param><param name="effect">来源效果号，直接伤害为零。</param>
    /// <returns>S0/32 正文。</returns>
    private static byte[] BloodResult(long target, long source, decimal damage, int skill, int flags = 1,
        int effect = 0)
    {
        using GameByteWriter writer = new();
        writer.Double(target); writer.Double(source); writer.Double(-(double)damage);
        writer.Int(flags); writer.Short(0); writer.Int(effect); writer.Int(skill); writer.Int(1);
        return writer.ToArray();
    }

    /// <summary>编码实体单项当前生命更新。</summary>
    /// <param name="handle">实体句柄。</param><param name="hp">可信当前生命。</param><returns>S0/24 正文。</returns>
    private static byte[] HealthResult(long handle, decimal hp)
    {
        using GameByteWriter writer = new();
        writer.Double(handle); writer.Short(1); writer.Int(0); writer.Double((double)hp);
        return writer.ToArray();
    }

    /// <summary>按默认副本分支打开死亡窗口，末int为肉身每日剩余原地复活次数。</summary>
    /// <param name="killerName">真实来源名称。</param><param name="reviveCount">可用原地次数。</param>
    /// <returns>S1/44 自定义正文。</returns>
    private static byte[] DeathWindow(string killerName, int reviveCount = 0)
    {
        using GameByteWriter writer = new();
        // doFuBenRelive 的首int和double在已接通的type 0/20默认窗口中不被使用，明确填零。
        writer.Int(0); writer.Double(0); writer.String(killerName); writer.Int(Math.Max(0, reviveCount));
        return writer.ToArray();
    }

    /// <summary>按 sceneDropProto 写地物及相对保护、消失时间。</summary>
    /// <param name="drops">需要同步的地物。</param><returns>S1/72 PB 正文。</returns>
    private static byte[] DropState(IEnumerable<GroundItemInfo> drops) => PacketHelper.Write(output =>
    {
        long now = Environment.TickCount64;
        foreach (GroundItemInfo item in drops)
            PacketHelper.Nested(output, 1, PacketHelper.Write(drop =>
            {
                PacketHelper.Int(drop, 1, item.Uid); PacketHelper.Int(drop, 2, item.ItemId);
                PacketHelper.Int(drop, 3, item.X); PacketHelper.Int(drop, 4, item.Y);
                PacketHelper.Int(drop, 5, (int)Math.Max(0, (item.ExpireAt - now + 999) / 1000));
                PacketHelper.Int(drop, 6, (int)Math.Max(0, (item.ProtectUntil - now + 999) / 1000));
                PacketHelper.Double(drop, 7, item.ActorId);
                PacketHelper.Double(drop, 8, 0);
                PacketHelper.Int(drop, 9, 0);
                PacketHelper.Int(drop, 11, 0);
            }));
    });

    /// <summary>按客户端删除格式写数量和独立地面编号。</summary>
    /// <param name="uids">需要删除的地面编号。</param><returns>S1/73 正文。</returns>
    private static byte[] RemoveDrops(IEnumerable<int> uids)
    {
        int[] array = uids.ToArray();
        using GameByteWriter writer = new();
        writer.Int(array.Length);
        foreach (int uid in array)
            writer.Int(uid);
        return writer.ToArray();
    }
}
