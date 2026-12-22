using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;

namespace WebGame.Server;

/// <summary>管理页游WebSocket、账号归属、场景与玩法推进及可确认的角色保存。</summary>
public sealed partial class NetworkEngine
{
    private readonly ServerSettings settings;
    private readonly GameRepository repository;
    private readonly GameConfig config;
    private readonly ItemUseHelper itemUses;
    private readonly LoginTicketHelper tickets;
    private readonly RoleCache roles = new();
    private readonly ConcurrentDictionary<Guid, ClientSession> connections = new();
    private readonly ConcurrentDictionary<int, ClientSession> accounts = new();
    private readonly ConcurrentDictionary<int, WeakReference<SemaphoreSlim>> accountGates = new();
    private int accountGateSweeps;
    private const int MaximumConnections = 512;
    private const int MaximumHandshakeWindows = 2048;
    private const long HandshakeWindowMilliseconds = 10_000;
    private const int HandshakeLimitPerWindow = 20;
    private readonly object handshakeRateLock = new();
    private readonly Dictionary<string, HandshakeWindow> handshakeWindows = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim saveGate = new(1, 1);
    private readonly SemaphoreSlim stopGate = new(1, 1);
    private readonly object admission = new();
    private volatile bool stopping;

    /// <summary>按来源IP统计短窗口内的握手次数，避免连接洪水耗尽会话资源。</summary>
    private sealed class HandshakeWindow
    {
        public long StartedAt;
        public int Count;
    }
    public bool ShowRecv { get; set; }
    public bool ShowSend { get; set; }
    public int OnlineCount => accounts.Values.Count(session =>
        session.Ready && !session.Superseded && !session.IsOfflineRobot);
    public event Action<int>? OnlineCountChanged;

    /// <summary>绑定已初始化的存储和配置；玩家入场和怪物实例化时各自创建时钟，不启动全服推进循环。</summary>
    /// <param name="settings">有效区服配置。</param><param name="repository">已初始化数据库。</param>
    /// <param name="config">已加载地图目录和刷新配置。</param><param name="tickets">HTTP 登录共用票据服务。</param>
    public NetworkEngine(ServerSettings settings, GameRepository repository, GameConfig config, LoginTicketHelper tickets)
    {
        this.settings = settings;
        this.repository = repository;
        this.config = config;
        this.tickets = tickets;
        // 在接入任何玩家前恢复公共预留；只用数据库权威角色判断扣材是否已经提交。
        MainlandHelper.Initialize(config, settings.ServerId);
        MainlandPublicState mainland = MainlandHelper.PublicState(config);
        mainland.Gate.Wait();
        try
        {
            foreach (long actorId in mainland.PendingActors())
                mainland.Resolve(repository.GetRoleForRecovery(actorId, settings.ServerId));
        }
        finally { mainland.Gate.Release(); }
        itemUses = new ItemUseHelper(config);
        RegisterHandlers();
        UIMessage.SendUIMsg($"道具使用已登记 {itemUses.TypeCount} 种配置类型；专属玩法保留明确分支。");
    }

    /// <summary>升级一个连接，完成真实盐值握手，并按 WebSocket 消息边界接收业务包。</summary>
    /// <param name="context">游戏连接的 HTTP 上下文。</param>
    /// <returns>连接关闭、角色清理和存档尝试全部完成的任务。</returns>
    public async Task HandleConnectionAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest || stopping)
        {
            context.Response.StatusCode = stopping ? 503 : 400;
            return;
        }
        // 握手按来源IP限速并限制总连接数，避免半开连接耗尽会话资源。
        if (!TryBeginHandshake(context, out int retryAfter))
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers["Retry-After"] = retryAfter.ToString(CultureInfo.InvariantCulture);
            return;
        }
        if (connections.Count >= MaximumConnections)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
        ClientSession session = new(socket);
        // 登记和停止快照共用短锁，避免升级完成的连接逃过关服等待。
        lock (admission)
        {
            // 锁内复核上限，避免并发握手同时通过门外的数量检查。
            if (stopping || connections.Count >= MaximumConnections)
            {
                socket.Abort();
                socket.Dispose();
                return;
            }
            connections[session.Id] = session;
        }
        try
        {
            byte[]? salt = await ReceiveAsync(session, 4, TimeSpan.FromSeconds(15));
            if (salt is null)
                return;
            if (salt.Length != 4)
                throw new InvalidDataException("客户端盐值长度无效。");
            byte[] serverSalt = RandomNumberGenerator.GetBytes(4);
            session.Key = GamePacketCodec.MakeKey(BinaryPrimitives.ReadUInt32LittleEndian(salt),
                BinaryPrimitives.ReadUInt32LittleEndian(serverSalt));
            using (CancellationTokenSource handshakeTimeout = new(TimeSpan.FromSeconds(5)))
                await SendRawAsync(session, serverSalt, handshakeTimeout.Token);
            byte[]? check = await ReceiveAsync(session, 2, TimeSpan.FromSeconds(15));
            if (check is null || check.Length != 2 ||
                BinaryPrimitives.ReadUInt16LittleEndian(check) != GamePacketCodec.CheckKey(session.Key))
                throw new InvalidDataException("连接握手校验失败。");

            session.OutboundTask = ConsumeOutboundAsync(session);
            session.InboundTask = ConsumeInboundAsync(session);
            // 认证前限制空闲等待；入游后允许两个心跳周期以上的网络波动。
            while (!stopping && !session.Superseded)
            {
                byte[]? bytes = await ReceiveAsync(session, GamePacketCodec.MaximumPacketLength,
                    TimeSpan.FromSeconds(session.AccountId == 0 ? 30 : 100));
                if (bytes is null)
                    break;
                GamePacket packet = GamePacketCodec.Decode(bytes, session.Key, out uint sequence);
                if (session.LastSequence is uint previous && unchecked((int)(sequence - previous)) <= 0)
                    throw new InvalidDataException("客户端消息序号没有递增。");
                session.LastSequence = sequence;
                // 收包完成校验后再记录正文，窗口和文件共用同一脱敏入口。
                if (ShowRecv)
                    LogPacket("接收", packet.SystemId, packet.MessageId, packet.Body);
                // 心跳与只读查询在收包线程直接处理，不进入业务 FIFO 和账号门。
                if (TryGetBypassHandler(packet, out PacketHandler? bypass) &&
                    await TryDispatchBypassAsync(session, packet, bypass!))
                    continue;
                await session.InboundPackets.Writer.WriteAsync(packet, session.InputStop.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or
            InvalidDataException or Google.Protobuf.InvalidProtocolBufferException or ArgumentException or InvalidOperationException)
        {
            // 只记录诊断摘要，认证包和票据正文不进入日志。
            if (!stopping && !session.Superseded)
                UIMessage.SendLogger($"游戏连接结束：{ex.GetType().Name}，{ex.Message}");
        }
        finally
        {
            // 先撤销连接准入，再等待当前正在执行的唯一分发；队列中尚未开始的旧请求不会在断线后落地。
            session.Cancel();
            session.InboundPackets.Writer.TryComplete();
            try { await session.InboundTask; }
            catch (Exception ex)
            {
                if (!stopping && !session.Superseded)
                    UIMessage.SendLogger($"游戏请求队列结束：{ex.GetType().Name}，{ex.Message}");
            }
            try
            {
                // 必须在账号门外等待玩家回调结束，随后才能离场并释放连接。
                await EndSessionAsync(session, registerOffline: !stopping);
            }
            catch (Exception ex)
            {
                // 断线清理失败保留缓存与离线资格，周期保存会继续写回待保存状态。
                UIMessage.SendUIMsg($"断线清理失败，已保留待保存状态：{ex.GetType().Name}");
            }
            finally
            {
                session.InputStop.Cancel();
                session.OutboundPackets.Writer.TryComplete();
                socket.Abort();
                try { await session.OutboundTask; }
                catch (Exception)
                {
                    // 连接退出时丢弃尚未发出的纯网络通知，不影响已确认的角色状态。
                }
                socket.Dispose();
                connections.TryRemove(session.Id, out _);
                session.Completed.TrySetResult();
            }
        }
    }

    /// <summary>组装一条完整二进制 WebSocket 消息，并限制长度和接收时间。</summary>
    /// <param name="session">连接会话。</param><param name="maximum">允许的消息长度。</param>
    /// <param name="timeout">整条消息接收期限。</param><returns>消息正文；对方关闭时返回空引用。</returns>
    private static async Task<byte[]?> ReceiveAsync(ClientSession session, int maximum, TimeSpan timeout)
    {
        WebSocket socket = session.Socket ??
            throw new InvalidOperationException("离线机器人不能接收WebSocket输入。");
        // 复用会话级取消源：InputStop 同时承载连接关闭与本次接收超时，避免每包创建新定时器。
        session.InputStop.CancelAfter(timeout);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Min(8192, maximum + 1));
        byte[]? accumulated = null;
        int length = 0;
        try
        {
            while (true)
            {
                WebSocketReceiveResult received = await socket.ReceiveAsync(
                    new ArraySegment<byte>(buffer), session.InputStop.Token);
                if (received.MessageType == WebSocketMessageType.Close)
                    return null;
                // 只接受二进制消息且累计长度不能超过协议上限。
                if (received.MessageType != WebSocketMessageType.Binary || length + received.Count > maximum)
                    throw new InvalidDataException("WebSocket 消息类型或长度无效。");
                if (received.Count > 0)
                {
                    // 首片按需租用累计缓冲，后续分片超出容量时扩容并归还旧缓冲。
                    if (accumulated is null)
                        accumulated = ArrayPool<byte>.Shared.Rent(Math.Min(maximum, Math.Max(received.Count, 1024)));
                    else if (length + received.Count > accumulated.Length)
                    {
                        byte[] bigger = ArrayPool<byte>.Shared.Rent(
                            Math.Min(maximum, Math.Max(accumulated.Length * 2, length + received.Count)));
                        accumulated.AsSpan(0, length).CopyTo(bigger);
                        ArrayPool<byte>.Shared.Return(accumulated);
                        accumulated = bigger;
                    }
                    buffer.AsSpan(0, received.Count).CopyTo(accumulated.AsSpan(length));
                    length += received.Count;
                }
                if (received.EndOfMessage)
                    return length == 0 ? Array.Empty<byte>() : accumulated.AsSpan(0, length).ToArray();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (accumulated is not null)
                ArrayPool<byte>.Shared.Return(accumulated);
            // 正常完成后清除本次超时计时；已取消的会话不再重置。
            if (!session.InputStop.IsCancellationRequested)
                session.InputStop.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>串行发送一个 WebSocket 消息，超时关闭连接，禁止无限等待发送缓冲区。</summary>
    /// <param name="session">接收方会话。</param><param name="bytes">完整消息。</param>
    /// <param name="token">本次发送的超时或关闭取消令牌。</param>
    /// <returns>发送完成的任务，发送超时或连接关闭会抛出。</returns>
    private static async Task SendRawAsync(ClientSession session, byte[] bytes, CancellationToken token)
    {
        // 机器人个人消息不占网络发送门，同场真人仍由原场景广播收到实体变化。
        if (session.IsOfflineRobot)
            return;
        WebSocket socket = session.Socket ??
            throw new InvalidOperationException("真人会话缺少WebSocket。");
        // 出站队列只有单一消费者，握手发送也在消费者启动前完成，因此不需要额外发送互斥锁。
        if (socket.State != WebSocketState.Open)
            throw new WebSocketException("连接已关闭。");
        await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Binary, true, token);
    }

    /// <summary>按接收顺序消费已校验输入，保持同连接协议状态机严格串行。</summary>
    /// <param name="session">当前准确连接。</param>
    /// <returns>输入队列完成或业务分发失败后结束。</returns>
    private async Task ConsumeInboundAsync(ClientSession session)
    {
        try
        {
            await foreach (GamePacket packet in session.InboundPackets.Reader.ReadAllAsync())
            {
                // 已生效的重复宝宝停止不进入账号门或角色深复制；序号与正文已在收包端校验。
                if (packet.SystemId == 0 && packet.MessageId == 11 &&
                    TryIgnoreDuplicateSkillSummonStop(session, packet.Body))
                    continue;
                await DispatchAsync(session, packet);
            }
        }
        catch
        {
            // 分发失败时必须让收包端退出，不能让满队列连接悬挂并阻塞关服。
            session.Cancel();
            throw;
        }
    }

    /// <summary>单消费者串行写出业务消息；超时或发送失败只终止该连接的发送循环。</summary>
    /// <param name="session">接收方会话。</param>
    /// <returns>队列完成并尽力发送已入队消息后结束。</returns>
    private static async Task ConsumeOutboundAsync(ClientSession session)
    {
        // 单连接发送超时令牌在循环内复用，避免每个出站包分配独立定时器。
        using CancellationTokenSource sendTimeout = new();
        try
        {
            await foreach (byte[] bytes in session.OutboundPackets.Reader.ReadAllAsync())
            {
                sendTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                try { await SendRawAsync(session, bytes, sendTimeout.Token); }
                finally
                {
                    // 已超时取消的令牌不再重置；正常发送后关闭本次计时。
                    if (!sendTimeout.IsCancellationRequested)
                        sendTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
                }
            }
        }
        catch
        {
            session.OutboundPackets.Writer.TryComplete();
            session.Cancel();
        }
    }

    /// <summary>发送一个业务包；启用诊断时向窗口和文件输出正文，认证相关消息除外。</summary>
    /// <param name="session">接收方。</param><param name="system">系统号。</param>
    /// <param name="message">消息号。</param><param name="body">已编码正文。</param>
    /// <returns>包进入有界发送队列后的已完成任务。</returns>
    private Task SendAsync(ClientSession session, byte system, byte message, byte[] body)
    {
        if (session.IsOfflineRobot)
            return Task.CompletedTask;
        byte[] encoded;
        try { encoded = GamePacketCodec.Encode(system, message, body); }
        catch (InvalidDataException ex)
        {
            // 编码失败不能同步抛给业务调用方，记录后终止连接避免只发送半套状态。
            UIMessage.SendLogger($"发送包编码失败 {system}/{message}，正文 {body.Length} 字节：{ex.Message}");
            session.Cancel();
            return Task.CompletedTask;
        }
        if (ShowSend)
            LogPacket("发送", system, message, body);
        // 战斗广播不等待套内网络发送；单会话队列满时断开慢连接以界定内存和锁占用。
        if (session.OutboundPackets.Writer.TryWrite(encoded))
            return Task.CompletedTask;
        UIMessage.SendLogger($"发送队列已满，断开慢连接 {session.AccountId}/{session.ActorId}：{system}/{message}。");
        session.OutboundPackets.Writer.TryComplete();
        session.Cancel();
        return Task.CompletedTask;
    }

    /// <summary>输出完整十六进制业务正文，认证和聊天安全校验消息仅输出隐藏标记。</summary>
    /// <param name="direction">收发方向。</param><param name="system">系统号。</param>
    /// <param name="message">消息号。</param><param name="body">解码后或编码前的完整业务正文，不含包头。</param>
    private static void LogPacket(string direction, byte system, byte message, byte[] body)
    {
        // 认证请求可能携带票据或平台登录参数，两个方向统一隐藏，防止凭据落盘。
        string content = system == 255 && (message is 1 or 5) ||
            direction == "接收" && system == 30 && message == 1
            ? "[含认证或安全校验字段，正文已隐藏]"
            : body.Length == 0 ? "[空]" : BitConverter.ToString(body).Replace('-', ' ');
        UIMessage.SendUIMsg($"{direction} {system}/{message}，正文 {body.Length} 字节，HEX：{content}");
    }

    /// <summary>获取账号业务与存档共用的异步门，不在普通状态锁内等待。</summary>
    /// <param name="accountId">账号主键。</param><returns>该账号稳定的串行门。</returns>
    private SemaphoreSlim AccountGate(int accountId)
    {
        while (true)
        {
            if (accountGates.TryGetValue(accountId, out WeakReference<SemaphoreSlim>? weak))
            {
                // 仍有调用方持有门引用时复用同一信号量；已被回收的弱引用可以安全替换。
                if (weak.TryGetTarget(out SemaphoreSlim? existing))
                    return existing;
                accountGates.TryRemove(new KeyValuePair<int, WeakReference<SemaphoreSlim>>(accountId, weak));
            }
            SemaphoreSlim created = new(1, 1);
            if (accountGates.TryAdd(accountId, new WeakReference<SemaphoreSlim>(created)))
            {
                // 每64次新建机会清理一次已回收条目，避免弱引用字典长期只增不减。
                if ((Interlocked.Increment(ref accountGateSweeps) & 63) == 0)
                    SweepDeadAccountGates();
                return created;
            }
        }
    }

    /// <summary>清理已被回收的账号门弱引用条目，不影响仍在使用的信号量。</summary>
    private void SweepDeadAccountGates()
    {
        foreach (KeyValuePair<int, WeakReference<SemaphoreSlim>> pair in accountGates)
        {
            if (!pair.Value.TryGetTarget(out _))
                accountGates.TryRemove(pair);
        }
    }

    /// <summary>按来源IP登记一次握手；窗口内超限或登记表已满时拒绝。</summary>
    /// <param name="context">当前游戏连接上下文。</param>
    /// <param name="retryAfter">拒绝时建议等待的秒数。</param>
    /// <returns>允许继续升级并握手时为真。</returns>
    private bool TryBeginHandshake(HttpContext context, out int retryAfter)
    {
        string key = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        lock (handshakeRateLock)
        {
            long now = Environment.TickCount64;
            foreach (string expired in handshakeWindows.Where(pair =>
                now - pair.Value.StartedAt >= HandshakeWindowMilliseconds).Select(pair => pair.Key).ToArray())
                handshakeWindows.Remove(expired);
            retryAfter = 10;
            if (!handshakeWindows.TryGetValue(key, out HandshakeWindow? window))
            {
                // 登记表达到上限时拒绝新键，保留已有来源的限速窗口。
                if (handshakeWindows.Count >= MaximumHandshakeWindows)
                    return false;
                window = new HandshakeWindow { StartedAt = now };
                handshakeWindows.Add(key, window);
            }
            if (window.Count >= HandshakeLimitPerWindow)
            {
                long blockedUntil = window.StartedAt + HandshakeWindowMilliseconds;
                retryAfter = Math.Max(1, checked((int)((blockedUntil - now + 999) / 1000)));
                return false;
            }
            window.Count++;
            retryAfter = 0;
            return true;
        }
    }

    /// <summary>判断路由是否允许绕过业务 FIFO 与账号门。</summary>
    /// <param name="packet">已解码请求。</param><param name="handler">命中的已登记处理器。</param>
    /// <returns>处理器登记为旁路时为真。</returns>
    private bool TryGetBypassHandler(GamePacket packet, out PacketHandler? handler)
    {
        packetHandlers.TryGetValue((packet.SystemId << 8) | packet.MessageId, out handler);
        return handler?.BypassSerial == true;
    }

    /// <summary>在收包线程直接处理心跳与只读查询，避免等待账号门和业务队列。</summary>
    /// <param name="session">当前连接。</param><param name="packet">已解码请求。</param><param name="handler">旁路处理器。</param>
    /// <returns>已处理时为真；需要交回普通分发路径时为假。</returns>
    private async Task<bool> TryDispatchBypassAsync(ClientSession session, GamePacket packet, PacketHandler handler)
    {
        // 心跳无需账号归属，未认证连接也能正常保活。
        if (packet.SystemId == 0 && packet.MessageId == 255)
        {
            // 非空心跳交回原严格校验路径拒绝，不在这里放宽正文约束。
            if (packet.Body.Length != 0)
                return false;
            try { await handler.Handle(session, packet.Body); }
            catch (Exception ex) when (ex is not (OperationCanceledException or WebSocketException or IOException))
            {
                // 心跳失败只影响本次回包，由发送队列和连接退出流程统一处理。
            }
            return true;
        }
        // 只读查询仍要求已认证、已入游且为当前账号所有者；冻结状态交回普通路径给出明确提示。
        if (stopping || session.Superseded || !session.Ready || session.AccountId == 0 ||
            !accounts.TryGetValue(session.AccountId, out ClientSession? owner) || !ReferenceEquals(owner, session) ||
            roles.IsFrozen(session))
            return false;
        try { await handler.Handle(session, packet.Body); }
        catch (GameplayException ex) { await SendNoticeAsync(session, ex.Message); }
        catch (SaveUncertainException)
        {
            await SendNoticeAsync(session, "数据库提交结果待确认，角色写入已暂停。");
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or WebSocketException or
            IOException or Google.Protobuf.InvalidProtocolBufferException))
        {
            // 只读查询异常保持与普通分发一致，不向客户端伪装成网络错误。
        }
        return true;
    }

    /// <summary>只接受当前账号所有者的已认证业务，并保持同账号执行顺序。</summary>
    /// <param name="session">请求会话。</param><param name="packet">已校验应用包。</param>
    /// <returns>业务处理完成的任务。</returns>
    private async Task DispatchAsync(ClientSession session, GamePacket packet)
    {
        packetHandlers.TryGetValue((packet.SystemId << 8) | packet.MessageId, out PacketHandler? handler);
        // 认证自行获取目标账号门；这里不能先锁住尚未确定归属的账号。
        if (handler?.Stage == PacketStage.Authentication)
        {
            await handler.Handle(session, packet.Body);
            return;
        }
        if (session.AccountId == 0)
            throw new InvalidDataException("连接尚未完成账号认证。");
        // 计算该请求所需的最低连接阶段；未登记的协议按系统号推断，登录系统算已认证，其余视为游戏内。
        PacketStage stage = handler?.Stage ??
            (packet.SystemId == 255 ? PacketStage.Authenticated : PacketStage.InGame);
        if (handler?.OwnsAccountLocks == true && stage == PacketStage.InGame)
        {
            // 双向PK不能各持攻击者账号门再等待对方；战斗入口按账号编号统一取门并复验。
            try
            {
                // 准入条件与普通游戏内路径保持一致：当前所有者、已入游、未冻结。
                if (stopping || session.Superseded || !session.Ready ||
                    !accounts.TryGetValue(session.AccountId, out ClientSession? current) ||
                    !ReferenceEquals(current, session))
                    return;
                if (roles.IsFrozen(session))
                {
                    await SendNoticeAsync(session, "数据库提交结果尚未确认，请等待存档确认后重登。");
                    return;
                }
                // 移动结算由处理器在取得参与账号门后统一执行，这里不能无门修改角色坐标。
                await handler.Handle(session, packet.Body);
            }
            catch (GameplayException ex) { await SendNoticeAsync(session, ex.Message); }
            catch (SaveUncertainException)
            {
                await SendNoticeAsync(session, "数据库提交结果待确认，角色写入已暂停。");
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or WebSocketException or
                IOException or Google.Protobuf.InvalidProtocolBufferException))
            {
                // 业务异常保持原静默策略，不伪装成网络错误断开连接。
            }
            return;
        }
        // 等待账号门打开。
        SemaphoreSlim gate = AccountGate(session.AccountId);
        await gate.WaitAsync();
        try
        {
            // 检查账号是否已被其他会话占用。
            if (stopping || session.Superseded ||
                !accounts.TryGetValue(session.AccountId, out ClientSession? owner) || !ReferenceEquals(owner, session))
                return;
            // 游戏内请求统一准入：先要求已入游，再排除存档未确认的冻结，最后结算移动。
            if (stage == PacketStage.InGame)
            {
                // 尚未完成入游，静默丢弃这条游戏内请求。
                if (!session.Ready)
                    return;
                // 存档提交结果未知时冻结玩法，不推进移动也不处理本请求。
                if (roles.IsFrozen(session))
                {
                    await SendNoticeAsync(session, "数据库提交结果尚未确认，请等待存档确认后重登。");
                    return;
                }
                // 处理前先把已开始的移动按已过时间结算到当前格，保证后续读到最新坐标。
                AdvanceMovement(session);
            }
            if (handler is null)
                LogUnsupported(session, packet);
            else
            {
                // 处理业务请求。
                await handler.Handle(session, packet.Body);
            }
        }
        catch (GameplayException ex)
        {
            await SendNoticeAsync(session, ex.Message);
        }
        catch (SaveUncertainException)
        {
            await SendNoticeAsync(session, "数据库提交结果待确认，角色写入已暂停。");
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or WebSocketException or
            IOException or Google.Protobuf.InvalidProtocolBufferException))
        {
            // 协议解码在分发前完成；业务意外不应伪装成网络错误并整条断开。
            //UIMessage.SendLogger($"游戏请求 {packet.SystemId}/{packet.MessageId} 失败：{ex.GetType().Name}，{ex.Message}");
            //await SendNoticeAsync(session, "请求处理失败，请稍后重试。");
        }
        finally
        {
            // 释放账号门，允许其他会话获取。
            gate.Release();
        }
    }

    /// <summary>合并100毫秒内已生效的宝宝原地停止回报，保留首次停止及全部真实移动。</summary>
    /// <param name="session">收到请求的连接；句柄归属必须与该连接对象完全一致。</param>
    /// <param name="body">真实C0/11正文；保留生成类型和完整字段校验。</param>
    /// <returns>准确归属、当前坐标相同、无在途移动且刚收到合法驱动的重复停止时为真。</returns>
    private bool TryIgnoreDuplicateSkillSummonStop(ClientSession session, byte[] body)
    {
        if (stopping || session.Superseded || !session.Ready ||
            !accounts.TryGetValue(session.AccountId, out ClientSession? owner) ||
            !ReferenceEquals(owner, session) ||
            !ownerSkillSummons.TryGetValue(session.Id, out var owned) || owned.IsEmpty)
            return false;
        Protocol.c2sEntityMove request = Protocol.c2sEntityMove.Parser.ParseFrom(body);
        if (request.SrcPos is null || request.TarPos is null ||
            request.SrcPos.X != request.TarPos.X || request.SrcPos.Y != request.TarPos.Y ||
            request.HasType && request.Type != 1)
            return false;
        double handle = request.Handle;
        if (!double.IsFinite(handle) || handle <= 0 || handle > 9_007_199_254_740_991d ||
            handle != Math.Truncate(handle) ||
            !skillSummons.TryGetValue((long)handle, out SkillSummonInfo? summon) ||
            !ReferenceEquals(summon.Owner, session) || summon.Removed || summon.SceneDetached ||
            summon.CountryWarSeason > 0 || summon.ClientMovement is not null ||
            request.SceneId != summon.SceneId ||
            request.SrcPos.X != summon.X || request.SrcPos.Y != summon.Y ||
            Volatile.Read(ref summon.LastClientStopAt) == 0 ||
            Environment.TickCount64 - Volatile.Read(ref summon.LastClientStopAt) is < 0 or >= 100)
            return false;
        // 只为确认归属的宝宝做快速校验；非法正文仍交回原处理器，绝不按句柄区间猜测归属。
        try { ValidateProtobufRequest(body, Protocol.c2sEntityMove.Descriptor, rejectUnknownFields: false); }
        catch (InvalidDataException) { return false; }
        return true;
    }

    /// <summary>停止接入并取消玩家及怪物时钟，等待在途处理与连接清理，再统一最终保存。</summary>
    /// <returns>停止及最终保存完成的任务，保存失败保持缓存并抛出。</returns>
    public async Task StopAsync()
    {
        await stopGate.WaitAsync();
        try
        {
            ClientSession[] active;
            lock (admission)
            {
                stopping = true;
                active = connections.Values.ToArray();
            }
            List<Exception> failures = [];
            // 停止标记先拒绝准入，再取消全部实例；某个模块故障不能留下仍推进的玩家。
            foreach (ClientSession session in active)
                session.Cancel();
            await CompleteShutdownStepAsync(StopMarkSixAsync, failures);
            await CompleteShutdownStepAsync(StopCountryWarAsync, failures);
            await CompleteShutdownStepAsync(StopOfflineHangupAsync, failures);
            await CompleteShutdownStepAsync(StopMonsterTimersAsync, failures);
            await CompleteShutdownStepAsync(StopSummonTimersAsync, failures);
            // 主动调用统一退出；不依赖网络接收循环恰好已经进入finally。
            await CompleteShutdownStepAsync(() => Task.WhenAll(active.Select(session =>
                EndSessionAsync(session, registerOffline: false))), failures);
            await CompleteShutdownStepAsync(() => Task.WhenAll(active.Select(session => session.Completed.Task)), failures);
            await CompleteShutdownStepAsync(StopPlayerDropTasksAsync, failures);
            await CompleteShutdownStepAsync(() => SaveAllAsync(), failures);
            if (failures.Count > 0)
                throw new AggregateException("停止过程存在故障，其余释放和最终保存均已尝试。", failures);
        }
        finally
        {
            stopGate.Release();
        }
    }

    /// <summary>由准确所有者清理场景和账号，不让旧连接影响已经接管的新连接。</summary>
    /// <param name="session">已经结束接收的会话。</param>
    /// <param name="registerOffline">真人正常离线时登记等待；停服和旧会话不重新登记。</param>
    /// <returns>清理及保存尝试完成的任务。</returns>
    private async Task CleanupAsync(ClientSession session, bool registerOffline)
    {
        if (session.AccountId == 0)
            return;
        SemaphoreSlim gate = AccountGate(session.AccountId);
        await gate.WaitAsync();
        try
        {
            if (!accounts.TryGetValue(session.AccountId, out ClientSession? owner) || !ReferenceEquals(owner, session))
                return;
            List<Exception> failures = [];
            try
            {
                await CompleteShutdownStepAsync(async () =>
                {
                    // 先保留正常断线准入意图；确认冻结提交失败也由统一存档继续联合登记。
                    if (session.ActorId != 0 && !session.IsOfflineRobot && registerOffline && !stopping)
                        pendingOfflineRegistrations.TryAdd(session.AccountId,
                            RecordOfflineHangup(roles.Get(session)));
                    if (session.ActorId == 0 || roles.IsFrozen(session))
                        return;
                    AdvanceMovement(session);
                    // 临时战斗效果只属于本次在线实例，离场时不恢复旧毒和控制。
                    await ClearRoleCombatEffectsAsync(session, notify: false);
                    roles.Update(session, role =>
                    {
                        if (!session.IsOfflineRobot)
                            role.LastLogoutAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        BuffHelper.RemoveOnLogout(role);
                        RoleAttrHelper.Recalculate(role, config);
                    });
                }, failures);
                await CompleteShutdownStepAsync(() => CleanupDragonDungeonAsync(session, force: true), failures);
                await CompleteShutdownStepAsync(() => CleanupStrongerTreasureAsync(session, force: true), failures);
                await CompleteShutdownStepAsync(() => CleanupAscensionRoadAsync(session, force: true), failures);
                await CompleteShutdownStepAsync(() =>
                {
                    CleanupStrongerWelfare(session);
                    CleanupTaoistDemon(session);
                    CleanupMainlandTrial(session, force: true);
                    return Task.CompletedTask;
                }, failures);
                await CompleteShutdownStepAsync(() => LeaveSceneAsync(session), failures);
                await CompleteShutdownStepAsync(() =>
                {
                    // 断线只更新内存离线池，角色与池记录由周期存档统一写回数据库。
                    if (session.ActorId != 0 && !roles.IsFrozen(session))
                    {
                        if (!session.IsOfflineRobot && registerOffline && !stopping)
                        {
                            if (pendingOfflineRegistrations.TryGetValue(session.AccountId, out OfflineHangupInfo? info))
                                PublishOfflineHangup(info);
                        }
                        else if (session.IsOfflineRobot)
                        {
                            OfflineHangupInfo? info = RecordOfflineRobotStopped(session, roles.Get(session));
                            if (info is not null)
                            {
                                pendingOfflineRegistrations[session.AccountId] = info;
                                PublishOfflineHangup(info);
                            }
                        }
                    }
                    return Task.CompletedTask;
                }, failures);
            }
            finally
            {
                // 保存故障也释放已取消的会话，dirty或冻结快照继续由统一存档重试。
                roles.Detach(session);
                accounts.TryRemove(new KeyValuePair<int, ClientSession>(session.AccountId, session));
            }
            if (failures.Count > 0)
                throw new AggregateException("会话退出存在故障，归属已释放并保留待保存状态。", failures);
        }
        finally
        {
            gate.Release();
            NotifyOnline();
        }
    }

    /// <summary>统一终止真人或机器人，先在账号门外等待在途动作，再串行离场保存。</summary>
    /// <param name="session">需要终止的准确会话。</param>
    /// <param name="registerOffline">允许真人正常断线建立新一轮离线等待。</param>
    /// <returns>所有实例任务、离场和保存尝试完成后结束。</returns>
    private async Task EndSessionAsync(ClientSession session, bool registerOffline)
    {
        await session.EndGate.WaitAsync();
        try
        {
            if (session.Completed.Task.IsCompleted)
                return;
            session.Cancel();
            List<Exception> failures = [];
            // 子任务故障不能跳过离场与归属释放，Completed只在所有阶段都已尝试后发布。
            await CompleteShutdownStepAsync(() => session.RoleTimerTask, failures);
            await CompleteShutdownStepAsync(() => CancelAndWaitSessionSummonTimersAsync(session), failures);
            await CompleteShutdownStepAsync(() => CleanupAsync(session, registerOffline), failures);
            if (failures.Count > 0)
                throw new AggregateException("会话终止存在故障，全部退出阶段均已尝试。", failures);
        }
        finally
        {
            connections.TryRemove(session.Id, out _);
            session.Completed.TrySetResult();
            session.EndGate.Release();
        }
    }

    /// <summary>观察一个关闭阶段的故障并继续后续释放，最后由调用方统一报告。</summary>
    /// <param name="action">应当完成或尝试的异步关闭阶段。</param>
    /// <param name="failures">接收已观察异常的当前关闭错误集合。</param>
    /// <returns>当前阶段结束；业务故障收集后不阻断后续阶段。</returns>
    private static async Task CompleteShutdownStepAsync(Func<Task> action, List<Exception> failures)
    {
        try { await action(); }
        catch (Exception ex) { failures.Add(ex); }
    }

    /// <summary>在宿主监听前恢复公共玩法预留、离线准入与国战边界；任一失败由宿主完整回收。</summary>
    /// <returns>持久池及共享结算状态恢复完成的任务。</returns>
    public async Task StartBackgroundAsync()
    {
        await StartFirstAchievementsAsync();
        await StartFlippingFunAsync();
        await StartMarkSixAsync();
        await StartCountryWarAsync();
        await StartOfflineHangupAsync();
    }

    /// <summary>将在线数量事件限制为诊断输出，避免订阅者故障破坏角色生命周期。</summary>
    private void NotifyOnline()
    {
        try { OnlineCountChanged?.Invoke(OnlineCount); }
        catch (Exception ex) { UIMessage.SendLogger($"在线数量通知失败：{ex.GetType().Name}"); }
    }

}
