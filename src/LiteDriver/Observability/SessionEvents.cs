namespace LiteDriver.Observability;

/// <summary>Session 事件类别。</summary>
public enum SessionEventKind
{
    /// <summary>Session 已启动，全部通道开始工作。</summary>
    SessionStarted,

    /// <summary>Session 已停止。</summary>
    SessionStopped,

    /// <summary>启动失败（例如端口被占用）。</summary>
    SessionStopFailed,

    /// <summary>通道状态变化。</summary>
    StateChanged,
    Resolving,
    Connecting,
    Connected,
    HandshakeFailed,
    Ready,
    Degraded,
    HeartbeatTimeout,
    FrameLimitExceeded,
    FrameCacheTimeout,
    ProtocolFault,
    FrameDropped,
    StaleEpochDropped,
    UnknownFrame,
    PendingAbandoned,
    SendBackpressure,
    /// <summary>服务端通道接受了一条对端连接。</summary>
    ConnectionAccepted,

    /// <summary>服务端通道拒绝了一条对端连接。</summary>
    ConnectionRejected,

    /// <summary>一条连接已关闭。</summary>
    ConnectionClosed,

    /// <summary>单连接模式下，旧连接被新连接替换。</summary>
    ConnectionReplaced,
    RetryScheduled,
    Faulted,
    CleanupTimeout,
    ObserverFault
}

/// <summary>
/// 一条结构化事件。字段固定、无装箱、无反射，便于 NativeAOT 与高频路径。
/// </summary>
public readonly struct SessionEvent
{
    public SessionEventKind Kind { get; init; }

    public ConnectionDirection Direction { get; init; }

    /// <summary>所属 Session 标识。</summary>
    public string? SessionId { get; init; }

    /// <summary>所属通道标识。</summary>
    public string? ChannelId { get; init; }

    public ConnectionId ConnectionId { get; init; }

    public long Generation { get; init; }

    public long Epoch { get; init; }

    public string? Endpoint { get; init; }

    /// <summary>错误码或补充说明；正常事件为 <c>null</c>。</summary>
    public string? Detail { get; init; }

    /// <summary>相关字节数、次数等数值，语义随 <see cref="Kind"/> 而定。</summary>
    public long Value { get; init; }

    public long TimestampTicks { get; init; }

    public override string ToString()
    {
        var target = ChannelId is null ? SessionId ?? "-" : SessionId + "/" + ChannelId;
        return Detail is null
            ? $"{Kind} {Direction} {target} conn={ConnectionId} gen={Generation} epoch={Epoch} endpoint={Endpoint} v={Value}"
            : $"{Kind} {Direction} {target} conn={ConnectionId} gen={Generation} epoch={Epoch} endpoint={Endpoint} v={Value} detail={Detail}";
    }
}

/// <summary>
/// Session 的唯一观测出口。实现方抛出异常不会影响运行，但会被记录为 <see cref="SessionEventKind.ObserverFault"/>。
/// </summary>
public interface ISessionObserver
{
    void OnEvent(in SessionEvent e);
}

/// <summary>默认观察者：什么也不做，零分配。</summary>
public sealed class NullSessionObserver : ISessionObserver
{
    public static NullSessionObserver Instance { get; } = new();

    public void OnEvent(in SessionEvent e)
    {
    }
}

/// <summary>把事件写入 <see cref="Action{T}"/> 的观察者，便于示例与测试。</summary>
public sealed class DelegateSessionObserver : ISessionObserver
{
    private readonly Action<SessionEvent> _sink;

    public DelegateSessionObserver(Action<SessionEvent> sink) => _sink = sink ?? throw new ArgumentNullException(nameof(sink));

    public void OnEvent(in SessionEvent e) => _sink(e);
}

/// <summary>事件计数器与最近事件快照，供示例与诊断端点读取。</summary>
public sealed class SessionMetrics : ISessionObserver
{
    private readonly long[] _counters = new long[(int)SessionEventKind.ObserverFault + 1];
    private long _totalEvents;
    private long _lastTimestamp;

    public void OnEvent(in SessionEvent e)
    {
        var index = (int)e.Kind;
        if ((uint)index < (uint)_counters.Length)
        {
            Interlocked.Increment(ref _counters[index]);
        }

        Interlocked.Increment(ref _totalEvents);
        Interlocked.Exchange(ref _lastTimestamp, e.TimestampTicks);
    }

    public long TotalEvents => Interlocked.Read(ref _totalEvents);

    public long LastTimestampTicks => Interlocked.Read(ref _lastTimestamp);

    public long CountOf(SessionEventKind kind)
    {
        var index = (int)kind;
        return (uint)index < (uint)_counters.Length ? Interlocked.Read(ref _counters[index]) : 0;
    }

    public Dictionary<string, long> Snapshot()
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        for (var i = 0; i < _counters.Length; i++)
        {
            var value = Interlocked.Read(ref _counters[i]);
            if (value != 0)
            {
                result[((SessionEventKind)i).ToString()] = value;
            }
        }

        result["Total"] = TotalEvents;
        return result;
    }
}
