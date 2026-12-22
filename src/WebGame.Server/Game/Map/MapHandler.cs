using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>按副本场景组合管理实体进出、按时间移动和同图玩家同步。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>按副本、地图和个人归属分组；公开地图归属为零，个人秘境不共享成员。</summary>
    private readonly ConcurrentDictionary<(int InstanceId, int MapId, long OwnerActorId), SceneState> sceneGroups = [];

    /// <summary>取得场景分组；分组按地图固定复用，玩家全部离开也不重建门。</summary>
    /// <param name="instanceId">副本号。</param><param name="mapId">场景号。</param>
    /// <param name="ownerActorId">个人秘境的角色标识，公开地图为零；由服务端角色事实决定。</param>
    /// <returns>该场景稳定的异步门与成员集合。</returns>
    private SceneState SceneGroup(int instanceId, int mapId, long ownerActorId = 0) =>
        sceneGroups.GetOrAdd((instanceId, mapId, ownerActorId), _ => new SceneState());

    /// <summary>保存同一场景的异步门与在线成员；成员变更在门内完成，战斗广播并发读取快照。</summary>
    private sealed class SceneState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public ConcurrentDictionary<Guid, ClientSession> Members { get; } = new();
        /// <summary>该场景共享怪物时钟的当前任务，场景无人时退出。</summary>
        public Task MonsterTimerTask { get; set; } = Task.CompletedTask;
        /// <summary>阻止已退出的旧场景任务清理重入后新建的任务。</summary>
        public long MonsterTimerGeneration { get; set; }
        /// <summary>最近一次视野刷新选中的活跃怪物；仅在对应CombatGate内读写。</summary>
        public HashSet<MonsterInfo> ActiveMonsters { get; } = [];
    }

    /// <summary>绑定真实移动Protobuf与固定40字节切图请求，各自使用独立处理入口。</summary>
    private void RegisterMapHandlers()
    {
        RegisterProtobuf(0, 11, Protocol.c2sEntityMove.Parser, MoveAsync);
        RegisterBinary(1, 68, EnterMapAsync);
    }

    /// <summary>按国战配置落点转移，并把冷却等事实与位置同次保存。</summary>
    /// <param name="session">准确角色会话。</param><param name="instanceId">目标副本。</param>
    /// <param name="x">目标横坐标。</param><param name="y">目标纵坐标。</param>
    /// <param name="change">同步提交的附属事实。</param><returns>完整切图任务。</returns>
    private async Task TransferCountryWarSceneAsync(ClientSession session, int instanceId, int x, int y,
        Action<RoleInfo>? change = null)
    {
        RoleInfo before = roles.Get(session);
        if (before.Hp <= 0)
            throw new GameplayException("角色死亡后不能使用国战传送。");
        if (!CountryWarHelper.Cities(config, CountryWarHelper.Current(before, config).Story).Contains(instanceId))
            throw new GameplayException("目标不是当前剧本的国战地图。");
        JsonElement instance = config.Entry("InstanceConfig", instanceId);
        SceneInfo target = config.GetMap(instanceId, instance.GetProperty("scenes")[0].GetInt32());
        ValidateCountryWarEntry(before, target);
        if (!target.IsWalkable(x, y))
            throw new GameplayException("国战目标坐标不可通行。");
        await TransferSceneAsync(session, target, false, (x, y), change);
    }

    /// <summary>在所属场景门内完成实体互见，保证入场与离场消息不会交错产生幽灵玩家。</summary>
    /// <param name="session">持有账号门的入场会话。</param><param name="role">可信角色快照。</param>
    /// <returns>自身入场及其他玩家互见完成的任务。</returns>
    private async Task EnterSceneAsync(ClientSession session, RoleInfo role)
    {
        SceneInfo map = config.GetMap(role.InstanceId, role.MapId);
        long ownerActorId = SceneOwnerActorId(role);
        SceneState group = SceneGroup(role.InstanceId, role.MapId, ownerActorId);
        await group.Gate.WaitAsync();
        try
        {
            // 先发送自身地图和实体；失败时尚未登记，清理流程不需要补偿其他玩家。
            await SendAsync(session, 0, 3, PacketHelper.Write(output =>
            {
                PacketHelper.Int(output, 1, role.InstanceId);
                PacketHelper.Int(output, 2, role.MapId);
                PacketHelper.Nested(output, 3, PacketHelper.Position(role.X, role.Y));
                PacketHelper.Int(output, 4, map.InstanceType);
            }));
            // 飞剑等按平台类型初始化的模块依赖0/99：客户端只有收到该消息才置hiddenIsInit，随后实体表现属性183-187才会创建头顶飞剑与攻击飞剑实体。
            // 置于0/4之前，保证首次登录时先完成初始化，实体表现属性到达即可立即创建飞剑。
            await SendAsync(session, 0, 99, Integers(0));
            await SendAsync(session, 0, 4, EntityState(role));
            // 入图后同步已到访大陆列表：客户端据此识别“大陆首次进入”，避免每次入图都改走大陆引导NPC。
            await SendAsync(session, 58, 12, VisitedLandState(role));
            // 之后任一发送失败都必须通过离场清理已通知的玩家，避免半入场留下幽灵实体。
            // 记住实际入场的归属，后续角色位置变更不能让离场清理落到新场景。
            session.SceneKey = (role.InstanceId, role.MapId, ownerActorId);
            session.Ready = true;
            group.Members[session.Id] = session;
            // 只在场景门内读取成员快照，离场流程会按同一把门移除后再广播。
            List<(ClientSession Peer, RoleInfo Role)> others = [];
            foreach (ClientSession other in group.Members.Values)
            {
                // 跳过自身以及未就绪、已被接管的连接。
                if (other == session || !other.Ready || other.Superseded)
                    continue;
                RoleInfo? otherRole = roles.Find(other.ActorId);
                // 角色快照缺失说明对方正在离场，跳过其互见消息。
                if (otherRole is not null)
                    others.Add((other, otherRole));
            }
            foreach ((ClientSession other, RoleInfo otherRole) in others)
            {
                await SendAsync(session, 0, 4, EntityState(otherRole));
                // 已有角色可能正在移动，新进入者还需得到剩余目的地。
                if (other.Movement is MovementState movement)
                    await SendAsync(session, 0, 11,
                        MoveState(otherRole, otherRole.X, otherRole.Y, movement.ToX, movement.ToY, movement.Type));
            }
            // 其他玩家只需收到一次新实体，并行发送可缩短场景门持有时间。
            byte[] state = EntityState(role);
            await Task.WhenAll(others.Select(item => SendPeerAsync(item.Peer, 0, 4, state)));
        }
        finally { group.Gate.Release(); }
        // 场景门与战斗门不嵌套，避免新入场和死亡结算互相等待。
        await SendCombatSceneAsync(session, role);
        await RecordMainlandEntranceAsync(session, role);
    }

    /// <summary>独立尝试附属实体清理及成员撤销，再通知其余同图连接；清理故障汇总后抛出。</summary>
    /// <param name="session">离场会话。</param>
    /// <param name="preserveFollowers">主动换图保留道士宝宝；断线和重复登录沿默认清理。</param>
    /// <returns>离场广播完成的任务。</returns>
    private async Task LeaveSceneAsync(ClientSession session, bool preserveFollowers = false)
    {
        List<Exception> failures = [];
        // 离场先撤销本次连接的脚本及附属实体；此处尚未持成员门，避免与战斗广播锁序交叉。
        if (session.ActorId != 0)
        {
            await CompleteShutdownStepAsync(
                () => StopRoleSkillExecutionsAsync(session, preserveFollowers: preserveFollowers), failures);
            if (preserveFollowers)
                await CompleteShutdownStepAsync(() => DetachFollowingSkillSummonsAsync(session), failures);
        }
        // 脚本清理失败也必须撤销成员，不能在解除角色归属后留下无法清理的幽灵实体。
        await CompleteShutdownStepAsync(async () =>
        {
            (int InstanceId, int MapId, long OwnerActorId) scene = session.SceneKey;
            SceneState group = SceneGroup(scene.InstanceId, scene.MapId, scene.OwnerActorId);
            await group.Gate.WaitAsync();
            try
            {
                // 未完成互见的会话没有对外实体，不需要广播离场。
                if (!session.Ready)
                    return;
                session.Ready = false;
                session.Movement = null;
                session.ContinuousMoveStartedAt = 0;
                session.ContinuousMoveEndsAt = 0;
                group.Members.TryRemove(session.Id, out _);
                RoleInfo? role = roles.Find(session.ActorId);
                // 角色已从缓存移除时只需撤销成员登记，不再广播离场实体。
                if (role is null)
                    return;
                using GameByteWriter writer = new();
                writer.Double(EntityHandle(role));
                byte[] body = writer.ToArray();
                await Task.WhenAll(group.Members.Values
                    .Where(item => item.Ready && !item.Superseded)
                    .Select(peer => SendPeerAsync(peer, 0, 10, body)));
            }
            finally { group.Gate.Release(); }
        }, failures);
        if (failures.Count > 0)
            throw new AggregateException("离场清理存在故障，成员撤销已独立尝试。", failures);
    }

    /// <summary>校验当前角色或自有宝宝与地图，再接受客户端下一段路径。</summary>
    /// <param name="session">拥有主角色及宝宝的准确会话。</param>
    /// <param name="request">已解码并检查必填坐标的移动请求；宝宝使用独立速度与路径。</param>
    /// <returns>移动批准或位置校正完成的任务，不使用宝宝来源坐标更新主角色。</returns>
    private async Task MoveAsync(ClientSession session, Protocol.c2sEntityMove request)
    {
        if (MainlandTrialIsActive(session))
            throw new GameplayException("渡劫期间不能移动。");
        // 原协议声明坐标对象为optional，但已接通移动路径要求两者同时提供。
        if (request.SrcPos is null || request.TarPos is null)
            throw new InvalidDataException("移动请求缺少来源或目标坐标。");
        // 移动校验只读权威引用，不再为每个移动请求复制整份角色。
        RoleInfo role = roles.Peek(session);
        double handle = request.Handle;
        if (!double.IsFinite(handle) || handle <= 0 || handle > BagHelper.MaximumExactInteger ||
            handle != Math.Truncate(handle))
            throw new InvalidDataException("移动实体句柄无效。");
        int sourceX = request.SrcPos.X, sourceY = request.SrcPos.Y;
        int x = request.TarPos.X, y = request.TarPos.Y;
        int type = request.HasType ? request.Type : 1, scene = request.SceneId;
        // 客户端可能使用场景句柄或主控句柄，场景可能上报地图号或实例号；只接受本角色的两种身份。
        bool ownHandle = handle == EntityHandle(role) || handle == MasterHandle(role);
        bool ownScene = scene == role.MapId || scene == role.InstanceId;
        // 宝宝沿原生C0/11驱动，独立校验并按时间推进，不能借用主角色移动状态。
        bool ownSummon = skillSummons.TryGetValue((long)handle, out SkillSummonInfo? summon) &&
            ReferenceEquals(summon!.Owner, session);
        if (ownSummon)
        {
            await MoveClientSkillSummonOwnedAsync(session, role, summon!, request);
            return;
        }
        if (!ownHandle || !ownScene || type is < 1 or > 2)
            throw new InvalidDataException(
                $"移动角色、地图或类型无效。(handle={handle}, scene={scene}, type={type})");
        if (role.Hp <= 0)
            throw new GameplayException("角色死亡后不能移动。");
        if (!CombatEffectHelper.CanMove(role, config))
            throw new GameplayException("角色正处于无法移动的状态。");
        // 上一段已批准但尚未按时间结算时，以该段目的地为参照；客户端提前衔接下一段不能被误判为超距。
        MovementState? pending = session.Movement;
        (int X, int Y) reference = pending is null ? (role.X, role.Y) : (pending.ToX, pending.ToY);
        if (!config.IsWalkable(role.InstanceId, role.MapId, sourceX, sourceY) ||
            !config.IsWalkable(role.InstanceId, role.MapId, x, y) ||
            Math.Abs((long)sourceX - reference.X) > 1 || Math.Abs((long)sourceY - reference.Y) > 1 ||
            Math.Max(Math.Abs((long)x - reference.X), Math.Abs((long)y - reference.Y)) > 2 ||
            !MapHelper.CanMove(config.GetMap(role.InstanceId, role.MapId), reference.X, reference.Y, x, y))
        {
            await CorrectPositionAsync(session, role);
            return;
        }
        // srcPos 只用于核对，永远不能用客户端来源坐标推进服务端存档。
        if (x == role.X && y == role.Y)
        {
            session.Movement = null;
            session.ContinuousMoveStartedAt = 0;
            session.ContinuousMoveEndsAt = 0;
            await BroadcastSceneAsync(session, 0, 12, StopState(role));
            return;
        }
        long now = Environment.TickCount64;
        MovementState? current = pending;
        if (current is not null && current.ToX == x && current.ToY == y)
            return;
        // 新方向从已走到的整数格出发，反复提交目标也不会提前获得位移。
        int distance = Math.Max(Math.Abs(x - role.X), Math.Abs(y - role.Y));
        int duration = distance * (type == 2 ? 150 : 300);
        // 两格移动请求可连续衔接；超过一个100ms回调的停顿重新计时。
        if (session.ContinuousMoveStartedAt == 0 || now > session.ContinuousMoveEndsAt + 100)
            session.ContinuousMoveStartedAt = now;
        session.ContinuousMoveEndsAt = now + duration;
        session.Movement = new MovementState(role.X, role.Y, x, y, type, now, duration);
        await CancelSkillChantsAsync(session);
        int direction = (int)Math.Round((Math.Atan2(y - role.Y, x - role.X) * 180 / Math.PI + 90 + 360) / 45) % 8;
        // 仅方向变化，原地更新权威角色，避免移动请求每次两次深拷贝。
        role = roles.MutateRuntime(session, item => item.Direction = direction);
        // 衔接段广播取上一段已批准的目的地作为 curPos，避免其他玩家被拉回服务端尚未结算的旧格。
        await BroadcastSceneAsync(session, 0, 11, MoveState(role, reference.X, reference.Y, x, y, type));
    }

    /// <summary>按经过时间提交已完成网格；远端目标尚未走到前不写入角色坐标。</summary>
    /// <param name="session">调用方持有其账号门的角色会话。</param>
    private void AdvanceMovement(ClientSession session)
    {
        if (session.Movement is not MovementState movement || session.ActorId == 0)
            return;
        // 定身检查只读权威引用，不复制整份角色。
        RoleInfo current = roles.Peek(session);
        if (MainlandTrialIsActive(session) || !CombatEffectHelper.CanMove(current, config))
        {
            // 定身或冰封立即撤销尚未完成的路径，不将客户端旧目的地推进到存档。
            session.Movement = null;
            session.ContinuousMoveStartedAt = 0;
            session.ContinuousMoveEndsAt = 0;
            return;
        }
        long elapsed = Math.Max(0, Environment.TickCount64 - movement.StartedAt);
        double progress = Math.Min(1, (double)elapsed / movement.Duration);
        int distance = Math.Max(Math.Abs(movement.ToX - movement.FromX), Math.Abs(movement.ToY - movement.FromY));
        int completed = Math.Min(distance, (int)Math.Floor(progress * distance));
        // 使用完成格数而不是四舍五入，停止和保存不会提前取得下一个格子的位移。
        int x = movement.FromX + (int)Math.Round((double)(movement.ToX - movement.FromX) * completed / distance);
        int y = movement.FromY + (int)Math.Round((double)(movement.ToY - movement.FromY) * completed / distance);
        RoleInfo role = roles.Peek(session);
        if (role.X != x || role.Y != y)
            roles.MutateRuntime(session, item => { item.X = x; item.Y = y; });
        if (progress >= 1)
            session.Movement = null;
    }

    /// <summary>战斗或施法打断移动时，把已批准的目的地结算为权威坐标，再清空本地路径状态。</summary>
    /// <param name="session">持有账号门的准确会话。</param>
    private void CompleteMovement(ClientSession session)
    {
        // 本段路径已经广播给客户端，客户端会走完；服务端不能停在段中间，否则下一次移动会被距离校验拒绝并触发0/12回退。
        if (session.Movement is MovementState movement)
            roles.MutateRuntime(session, role => { role.X = movement.ToX; role.Y = movement.ToY; });
        session.Movement = null;
        session.ContinuousMoveStartedAt = 0;
        session.ContinuousMoveEndsAt = 0;
    }

    /// <summary>拒绝非法路径时停止本地移动并广播可信坐标。</summary>
    /// <param name="session">发出非法路径的会话。</param><param name="role">当前可信快照。</param>
    /// <returns>校正与同图广播完成的任务。</returns>
    private async Task CorrectPositionAsync(ClientSession session, RoleInfo role)
    {
        session.Movement = null;
        session.ContinuousMoveStartedAt = 0;
        session.ContinuousMoveEndsAt = 0;
        await SendAsync(session, 0, 12, StopState(role));
        await BroadcastSceneAsync(session, 0, 12, StopState(role));
    }

    /// <summary>生成含当前坐标的移动消息，客户端处理函数会直接读取 curPos。</summary>
    /// <param name="role">移动角色快照。</param><param name="currentX">接收方当前应处的横坐标。</param>
    /// <param name="currentY">接收方当前应处的纵坐标。</param><param name="x">目标横坐标。</param>
    /// <param name="y">目标纵坐标。</param><param name="type">走路一或跑步二。</param>
    /// <returns>明确含当前和目标坐标的正文。</returns>
    private static byte[] MoveState(RoleInfo role, int currentX, int currentY, int x, int y, int type) =>
        PacketHelper.Write(output =>
    {
        PacketHelper.Double(output, 1, EntityHandle(role));
        PacketHelper.Nested(output, 2, PacketHelper.Position(x, y));
        PacketHelper.Int(output, 3, type);
        PacketHelper.Nested(output, 4, PacketHelper.Position(currentX, currentY));
    });

    /// <summary>生成停止移动的可信坐标校正消息。</summary>
    /// <param name="role">可信角色位置。</param><returns>停止移动正文。</returns>
    private static byte[] StopState(RoleInfo role) => PacketHelper.Write(output =>
    {
        PacketHelper.Double(output, 1, EntityHandle(role));
        PacketHelper.Nested(output, 2, PacketHelper.Position(role.X, role.Y));
    });

    /// <summary>在所属场景门内并行广播，排除发起者并跳过已离场连接。</summary>
    /// <param name="sender">发起方。</param><param name="system">系统号。</param>
    /// <param name="message">消息号。</param><param name="body">已编码正文。</param>
    /// <returns>全部接收方发送尝试完成的任务。</returns>
    private async Task BroadcastSceneAsync(ClientSession sender, byte system, byte message, byte[] body)
    {
        // 广播分组只需要场景三要素，锁内投影避免每个移动包复制整份角色。
        var key = roles.Read(sender.ActorId,
            role => (role.InstanceId, role.MapId, SceneOwnerActorId(role)));
        // 角色已从缓存移除时没有可信场景，放弃本次广播。
        if (key is not (int instanceId, int mapId, long owner))
            return;
        SceneState group = SceneGroup(instanceId, mapId, owner);
        // 场景门只锁当前场景，不同地图互不排队，入场、离场与移动广播仍按整体顺序完成。
        await group.Gate.WaitAsync();
        try
        {
            await Task.WhenAll(group.Members.Values
                .Where(item => item != sender && item.Ready && !item.Superseded)
                .Select(peer => SendPeerAsync(peer, system, message, body)));
        }
        finally { group.Gate.Release(); }
    }

    /// <summary>单个接收方断线只结束该连接，不中断其他玩家的入场与广播。</summary>
    /// <param name="peer">接收方。</param><param name="system">系统号。</param>
    /// <param name="message">消息号。</param><param name="body">已编码正文。</param>
    /// <returns>该接收方发送或关闭完成的任务。</returns>
    private async Task SendPeerAsync(ClientSession peer, byte system, byte message, byte[] body)
    {
        try { await SendAsync(peer, system, message, body); }
        catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or OperationCanceledException)
        {
            peer.Cancel();
        }
    }

    /// <summary>处理真实 1/68 切图格式，仅开放配置中的副本场景组合。</summary>
    /// <param name="session">持账号门的当前会话。</param><param name="bytes">固定格式的切图正文。</param>
    /// <returns>场景校验及切图完成的任务。</returns>
    private async Task EnterMapAsync(ClientSession session, byte[] bytes)
    {
        if (bytes.Length != 40)
            throw new InvalidDataException("切图请求必须为 40 字节。");
        ReadOnlyMemory<byte> body = bytes;
        int instance = BinaryPrimitives.ReadInt32LittleEndian(body.Span);
        int scene = BinaryPrimitives.ReadInt32LittleEndian(body.Span[4..]);
        int npc = BinaryPrimitives.ReadInt32LittleEndian(body.Span[8..]);
        int condition = BinaryPrimitives.ReadInt32LittleEndian(body.Span[12..]);
        // 额外参数承载特殊玩法归属；普通入口不赋予未知分支传送权限。
        if (bytes.AsSpan(16).IndexOfAnyExcept((byte)0) >= 0 &&
            !ValidateStrongerTreasureEntryArguments(instance, scene, bytes))
            throw new GameplayException("该传送分支尚未开放。");
        RoleInfo before = roles.Get(session);
        if (before.Hp <= 0)
            throw new GameplayException("角色死亡后请使用免费回城。");
        if (!config.IsOpenMap(instance, scene))
            throw new GameplayException("该地图尚未开放。");
        SceneInfo target = config.GetMap(instance, scene);
        // 飞升只允许146挑战入口创建路线事实，普通传送不能越过私有归属和候选选择。
        if (AscensionRoadHelper.IsMap(config, instance, scene))
            throw new GameplayException("请通过飞升之路挑战入口进入。");
        if (MainlandTrialIsActive(session))
            throw new GameplayException("渡劫期间不能传送。");
        // 原生首次入场同样走1/68，但资格、时限与跨层必须由专属入口复验。
        if (await TryEnterStrongerTreasureMapAsync(session, target, condition))
            return;
        if (await TryEnterMainlandTrialAsync(session, target, condition))
            return;
        if (await TryEnterDragonDungeonMapAsync(session, target, condition))
            return;
        if (await TryEnterSwordWallMapAsync(session, target, condition))
            return;
        if (!ValidateCountryWarEntry(before, target))
            MapEntryHelper.ValidateEntry(config, before, target, condition);
        if (npc != 0)
        {
            // AiMgr.jumpToNpc 先传到 NPC 所在主城，再行走；这里只核对原始区域记录。
            if (!target.Area.GetProperty("npc").EnumerateArray()
                    .Any(value => value.GetProperty("npcId").GetInt32() == npc))
                throw new GameplayException("目标场景没有该 NPC。");
        }
        if (before.MapId == scene && before.InstanceId == instance)
        {
            // 同图任务寻路：官方对带NPC的1/68回0/13把角色落到NPC的movePos，客户端据此继续寻路。
            if (npc != 0 && TryNpcMovePosition(config, npc, out int npcX, out int npcY) &&
                target.IsWalkable(npcX, npcY))
            {
                // 停止旧的移动目的地，避免0/13后又被旧路径拉走。
                session.Movement = null;
                RoleInfo moved = roles.Update(session, candidate =>
                {
                    candidate.X = npcX; candidate.Y = npcY; candidate.Direction = 0;
                });
                await BroadcastCombatAsync(moved, 0, 13,
                    ForcedSkillPosition(EntityHandle(moved), 0, npcX, npcY));
            }
            return;
        }
        (int X, int Y)? landing = MonsterWarrantHelper.IsMap(config, target)
            ? MonsterWarrantHelper.EntryPosition(target) : null;
        // 任务引导带NPC入图时直接落到NPC的movePos，避免落点偏远后客户端停在原地。
        if (npc != 0 && TryNpcMovePosition(config, npc, out int entryX, out int entryY) &&
            target.IsWalkable(entryX, entryY))
            landing = (entryX, entryY);
        await TransferSceneAsync(session, target, false, landing);
    }

    /// <summary>读取任务目标NPC的寻路落点，兼容movePos的嵌套与扁平两种配置写法。</summary>
    /// <param name="config">已加载的只读配置。</param>
    /// <param name="npc">目标NPC编号。</param>
    /// <param name="x">落点横坐标。</param>
    /// <param name="y">落点纵坐标。</param>
    /// <returns>配置含有效整数坐标时为真。</returns>
    private static bool TryNpcMovePosition(GameConfig config, int npc, out int x, out int y)
    {
        x = 0;
        y = 0;
        if (!config.TryEntry("NpcBaseConfig", npc, out JsonElement definition) ||
            !definition.TryGetProperty("movePos", out JsonElement positions) ||
            positions.ValueKind != JsonValueKind.Array || positions.GetArrayLength() == 0)
            return false;
        // 单点movePos存在[[x,y]]与[x,y]两种写法，统一取坐标对。
        JsonElement position = positions[0].ValueKind == JsonValueKind.Array ? positions[0] : positions;
        if (position.ValueKind != JsonValueKind.Array || position.GetArrayLength() < 2 ||
            !position[0].TryGetInt32(out x) || !position[1].TryGetInt32(out y))
            return false;
        return true;
    }

    /// <summary>编码角色已到访的大陆副本列表，客户端据此判断大陆首次进入引导。</summary>
    /// <param name="role">可信角色快照，读取mainland:entered标记。</param>
    /// <returns>数量加各大陆fbId的小端正文。</returns>
    private byte[] VisitedLandState(RoleInfo role)
    {
        List<int> lands = [];
        foreach (JsonProperty property in config.Table("WorldMapConfig").EnumerateObject())
        {
            if (!property.Value.TryGetProperty("fbId", out JsonElement fbId) ||
                !fbId.TryGetInt32(out int id) || id <= 0 || lands.Contains(id))
                continue;
            // 当前所在大陆必然已到访；登录时先下发，客户端才不会重进游戏又走大陆引导NPC。
            if (id == role.InstanceId ||
                int.TryParse(property.Name, out int land) && land is >= 1 and <= 18 &&
                role.Game.Counters.GetValueOrDefault($"mainland:entered:{land}") > 0)
                lands.Add(id);
        }
        // 官方按最近到访优先下发；客户端只做包含判断，这里按大陆序号倒序近似。
        lands.Sort((left, right) => right.CompareTo(left));
        return Integers([lands.Count, .. lands]);
    }

    /// <summary>按目标入口原子提交位置及旧效果清理；使用实录落点，失败恢复原场景及效果。</summary>
    /// <param name="session">准确所有者，调用方持账号门。</param><param name="target">已开放地图。</param>
    /// <param name="revive">仅已验证免费回城死亡流程可恢复生命。</param>
    /// <param name="requestedPosition">专属入口已验证的配置落点；空值沿普通地图入口。</param>
    /// <param name="change">与位置同次保存的专属事实，失败时仍恢复旧场景。</param>
    /// <returns>事务及完整入图完成的任务。</returns>
    /// <exception cref="InvalidDataException">目标入口坐标不在可通行网格。</exception>
    private async Task TransferSceneAsync(ClientSession session, SceneInfo target, bool revive,
        (int X, int Y)? requestedPosition = null, Action<RoleInfo>? change = null)
    {
        if (MainlandTrialIsActive(session))
            throw new GameplayException("渡劫期间不能传送或复活。");
        (int x, int y) = requestedPosition ??
            (target.HasDefaultBorn ? (target.BornX, target.BornY) :
                MonsterWarrantHelper.IsMap(config, target) ? MonsterWarrantHelper.EntryPosition(target) :
                    // 无born0的普通地图使用中心连通区随机落点，不能落到未初始化的-1坐标。
                    MapEntryHelper.RandomEntry(target));
        // 主会话7917行S0/3：尸王殿400001/400001落点为(91,61)，对应born1。
        if (target.InstanceId == 400001 && target.SceneId == 400001)
            (x, y) = (91, 61);
        // 同会话25555行S0/3：火龙洞400003/400003落点为(110,33)，对应born4。
        // born0(367,317)远离已采集怪物快照；入口依实录选择，不移动或复制怪物点。
        else if (target.InstanceId == 400003 && target.SceneId == 400003)
            (x, y) = (110, 33);
        // 官方实录赤月峡谷400004/400004落点为(141,31)，位于刷怪区内；born0(82,97)在刷怪区外。
        else if (target.InstanceId == 400004 && target.SceneId == 400004)
            (x, y) = (141, 31);
        // 官方实录风暴海峡400007/400007落点为(61,78)，位于刷怪区(41..86,53..99)内；born0(192,218)在区外。
        else if (target.InstanceId == 400007 && target.SceneId == 400007)
            (x, y) = (61, 78);
        if (!target.IsWalkable(x, y))
            throw new InvalidDataException($"地图 {target.InstanceId}/{target.SceneId} 入口 {x},{y} 不可通行。");
        RoleInfo before = roles.Get(session);
        await LeaveSceneAsync(session, preserveFollowers: true);
        RoleInfo after;
        try
        {
            after = await CommitGameplayAsync(session, candidate =>
            {
                candidate.MapId = target.SceneId; candidate.InstanceId = target.InstanceId;
                candidate.X = x; candidate.Y = y; candidate.Direction = 0;
                change?.Invoke(candidate);
                MainlandHelper.OnMapEntered(candidate, config);
                // 切图策略与位置同次提交，失败仍保留旧图Buff，不能利用失败请求免费驱散。
                BuffHelper.RemoveOnMapChange(candidate);
                // 仅在候选内清旧场景效果，保存失败不能免费清毒；保留技能和被动冷却。
                candidate.Combat.Effects.Clear();
                candidate.Combat.UiProtections.Clear();
                candidate.Combat.ShieldSlows.Clear();
                candidate.Combat.Stronger = new();
                candidate.Combat.Resources[866] = 0;
                candidate.Combat.InstanceId = 0;
                candidate.Combat.MapId = 0;
                RoleAttrHelper.Recalculate(candidate, config);
                if (revive)
                {
                    // 免费复活按移除旧场景效果后的最终上限恢复血蓝。
                    candidate.Hp = candidate.HpMax;
                    candidate.Mp = candidate.MpMax;
                }
            });
        }
        catch (SaveUncertainException)
        {
            // 存档归属未确认时不重新实例化旧角色，等待主控冻结与重载流程。
            throw;
        }
        catch
        {
            await EnterSceneAsync(session, before);
            throw;
        }
        await CleanupDragonDungeonAsync(session);
        await CleanupStrongerTreasureAsync(session);
        await CleanupAscensionRoadAsync(session);
        CleanupMainlandTrial(session);
        after = roles.Get(session);
        await EnterSceneAsync(session, after);
        await SendPkModeAsync(session, after);
        await SendBasicSkillsAsync(session, after);
        // 到访大陆可完成主线并开放系统；补齐Ready=false期间未发送的保存差异。
        await NotifyGameplayAsync(session, before, roles.Get(session));
    }
}
