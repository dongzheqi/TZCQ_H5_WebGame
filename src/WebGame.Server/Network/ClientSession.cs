using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading.Channels;

namespace WebGame.Server;

/// <summary>保存真人连接或离线机器人的准确身份及顺序执行状态。</summary>
internal sealed class ClientSession
{
    public Guid Id { get; } = Guid.NewGuid();
    public WebSocket? Socket { get; }
    /// <summary>无WebSocket的离线机器人；仅跳过个人发包，仍参与正常场景广播。</summary>
    public bool IsOfflineRobot { get; }
    /// <summary>离线池会话代数，与准确会话引用共同隔离迟到的旧机器人。</summary>
    public long Generation { get; set; }
    /// <summary>保证网络退出、机器人终止及真人接管只执行一次清理。</summary>
    public SemaphoreSlim EndGate { get; } = new(1, 1);
    public CancellationTokenSource InputStop { get; } = new();
    /// <summary>战斗与业务响应按入队顺序写入WebSocket，避免调用方持玩法锁等待慢接收端。</summary>
    public Channel<byte[]> OutboundPackets { get; } = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(512)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    /// <summary>单独消费出站队列的网络发送任务。</summary>
    public Task OutboundTask { get; set; } = Task.CompletedTask;
    /// <summary>按序缓冲已校验业务请求；满载时收包端背压，不静默丢弃技能或战斗请求。</summary>
    public Channel<GamePacket> InboundPackets { get; } = Channel.CreateBounded<GamePacket>(
        new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true
        });
    /// <summary>单消费者按客户端序号顺序处理认证与业务包。</summary>
    public Task InboundTask { get; set; } = Task.CompletedTask;
    public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public HashSet<int> UnknownMessages { get; } = [];
    public int AccountId { get; set; }
    public string Account { get; set; } = "";
    public long ActorId { get; set; }
    public uint Key { get; set; }
    public uint? LastSequence { get; set; }
    public bool Ready { get; set; }
    public bool Superseded { get; set; }
    /// <summary>已入图的副本、地图和个人归属组合，离场使用原归属撤销成员；公开地图归属为零。</summary>
    public (int InstanceId, int MapId, long OwnerActorId) SceneKey { get; set; }
    public long LastMoveAt { get; set; }
    public long LoginAt { get; set; }
    public string? PendingTicket { get; set; }
    public MovementState? Movement { get; set; }
    /// <summary>连续合法移动的起始毫秒；短段衔接允许一个实例时钟的网络间隔。</summary>
    public long ContinuousMoveStartedAt { get; set; }
    /// <summary>最近一段合法移动的预计终止毫秒，不以在线时长替代连续移动。</summary>
    public long ContinuousMoveEndsAt { get; set; }
    public PeriodicTimer? RoleTimer { get; set; }
    public Task RoleTimerTask { get; set; } = Task.CompletedTask;
    public long RoleTimerTicks { get; set; }
    /// <summary>本次准确连接创建的技能执行实例，由账号门保护；不随角色快照共享或写入JSON。</summary>
    public List<SkillCastRuntime> SkillExecutions { get; } = [];
    /// <summary>最近向本连接同步使用次数的UTC+8业务日，仅用于跨日刷新客户端缓存。</summary>
    public int ItemUseCountDaySent { get; set; }
    /// <summary>本连接最近同步的上海个人开服日，跨日由自身玩家时钟刷新客户端日历与活动列表。</summary>
    public int ServerOpenDaySent { get; set; } = -1;
    /// <summary>本连接最近收到的有效自动回收模式，特权到期时由角色自身秒事件关闭。</summary>
    public int AutoRecycleSent { get; set; } = -1;
    /// <summary>本连接最近收到的有效自动熔炼模式，不额外创建业务计时器。</summary>
    public int AutoSmeltSent { get; set; } = -1;
    private readonly object notificationSync = new();
    private Task notificationTail = Task.CompletedTask;

    /// <summary>绑定已由 HTTP 升级得到的 WebSocket。</summary>
    /// <param name="socket">当前连接专用的 WebSocket。</param>
    public ClientSession(WebSocket socket) => Socket = socket;

    /// <summary>创建不接收网络输入的离线机器人；账号与代数由池准入在账号门内绑定。</summary>
    public ClientSession() => IsOfflineRobot = true;

    /// <summary>按会话顺序排队玩法差分通知，让击杀/拾取通知不占用账号门且不与其他差分乱序。</summary>
    /// <param name="job">需要顺序执行的通知任务。</param>
    /// <returns>当前排队任务完成信号。</returns>
    public Task EnqueueNotification(Func<Task> job)
    {
        lock (notificationSync)
        {
            Task previous = notificationTail;
            notificationTail = RunQueuedNotificationAsync(previous, job);
            return notificationTail;
        }
    }

    /// <summary>串行等待前一个通知后让出账号门线程再执行当前差分。</summary>
    /// <param name="previous">前一个排队任务。</param>
    /// <param name="job">当前通知任务。</param>
    /// <returns>当前通知完成信号。</returns>
    private static async Task RunQueuedNotificationAsync(Task previous, Func<Task> job)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch
        {
            // 前一个通知失败不能阻断后续差分，错误由发起方记录。
        }
        // 先让出当前线程，保证业务处理器可以释放账号门并回复战斗请求。
        await Task.Yield();
        await job().ConfigureAwait(false);
    }

    /// <summary>统一撤销当前实例准入并取消后续输入及决策，真人连接同时中断网络等待。</summary>
    public void Cancel()
    {
        // 已读取但尚未取得账号门的请求也必须失效，不能只取消下一次Socket接收。
        Superseded = true;
        InputStop.Cancel();
        try { Socket?.Abort(); }
        catch (ObjectDisposedException) { }
    }
}

/// <summary>记录一段已校验移动的起点、终点和服务端单调时间。</summary>
internal sealed record MovementState(int FromX, int FromY, int ToX, int ToY, int Type,
    long StartedAt, int Duration);
