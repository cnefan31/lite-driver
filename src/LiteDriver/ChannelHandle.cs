using LiteDriver.Configuration;
using LiteDriver.Protocol;

namespace LiteDriver;

/// <summary>
/// 双通道句柄：一个逻辑设备的「发送侧」与「接收侧」两条物理链路的统一门面。
/// <para>
/// 设计意图是让「一台设备用一条连接下发、另一条连接上报」这种现场常见拓扑
/// 只表现为一个对象，而不需要应用自己维护两个 <see cref="LiteDriver"/> 实例
/// 或自己记住哪个 id 是设备、哪个是监听。
/// </para>
/// <para>
/// 句柄本身不持有资源、不做缓存：每次调用都按 <see cref="ChannelId"/>
/// 向驱动查询当前代的链路，因此配置热更新、断线重连、会话替换后句柄自动指向新链路。
/// 通道被删除后句柄失效。
/// </para>
/// <para>
/// 协议、分帧器与编解码器的语义与单通道完全一致：它们仍然来自
/// <c>KindId</c> / <c>CodecId</c> 注册表，本类型只是收发两条链路的组合门面。
/// </para>
/// </summary>
public readonly struct ChannelHandle
{
    private readonly LiteDriver? _driver;
    private readonly string _channelId;

    internal ChannelHandle(LiteDriver driver, string channelId)
    {
        _driver = driver;
        _channelId = channelId;
    }

    /// <summary>通道标识；展开后同时是 DeviceId 与 ListenerId。</summary>
    public string ChannelId => _channelId ?? "";

    /// <summary>驱动是否仍然持有该通道的任一侧。</summary>
    public bool IsValid => _driver is not null && _driver.HasChannelSide(_channelId);

    /// <summary>发送侧（主动拨号）是否存在。</summary>
    public bool HasSender => _driver is not null && _driver.HasChannelSender(_channelId);

    /// <summary>接收侧（监听接入）是否存在。</summary>
    public bool HasReceiver => _driver is not null && _driver.HasChannelReceiver(_channelId);

    /// <summary>发送侧链路状态；无发送侧时为 <see cref="LinkState.Stopped"/>。</summary>
    public LinkState SenderState => HasSender && _driver!.TryGetDevice(_channelId, out var h)
        ? h.State
        : LinkState.Stopped;

    /// <summary>发送侧当前连接代（每次物理连接递增）。</summary>
    public long SenderEpoch => HasSender && _driver!.TryGetDevice(_channelId, out var h) ? h.Epoch : 0;

    /// <summary>接收侧实际绑定的端口；配置为 0 时为系统分配值。</summary>
    public int ReceiverPort =>
        HasReceiver && _driver!.GetListenerPorts().TryGetValue(_channelId, out var port) ? port : 0;

    /// <summary>接收侧当前入站会话数。</summary>
    public int ReceiverSessionCount =>
        HasReceiver ? _driver!.GetListenerSessionCount(_channelId) : 0;

    /// <summary>
    /// 两侧是否都可收发：有发送侧时要求其 <see cref="LinkState.Ready"/>；
    /// 有接收侧时要求至少一个入站会话。只配置了一侧时只检查那一侧。
    /// </summary>
    public bool IsReady =>
        (!HasSender || SenderState == LinkState.Ready) &&
        (!HasReceiver || ReceiverSessionCount > 0);

    /// <summary>
    /// 沿发送侧发一帧原始载荷（不经编制解码器，直接交给分帧器组帧）。
    /// 无发送侧时抛 <see cref="InvalidOperationException"/>。
    /// </summary>
    public ValueTask SendFrameAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        EnsureSender();
        return _driver!.GetDevice(_channelId).SendFrameAsync(payload, cancellationToken);
    }

    /// <summary>
    /// 沿发送侧发一条业务消息：先用该通道配置的 <c>codecId</c> 编码，再分帧写出。
    /// <para>
    /// 返回 <see cref="SendResult"/> 而不是抛异常，便于业务在批量下发时逐条判定；
    /// 未配置 codec 时返回 <c>ErrorCode = "no-codec"</c>，此时应改用
    /// <see cref="SendFrameAsync"/> 或 <see cref="ExchangeMessageAsync"/>。
    /// </para>
    /// </summary>
    public async ValueTask<SendResult> SendMessageAsync(
        PayloadMessage message,
        CancellationToken cancellationToken = default)
    {
        EnsureSender();
        return await _driver!.SendChannelMessageAsync(_channelId, message, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 沿发送侧做一次请求-响应交换（原始载荷）。严格单在途，结果语义见
    /// <see cref="CommandDisposition"/>：未发出、结果未知、被拒、已执行四态严格区分。
    /// </summary>
    public ValueTask<CommandResult> ExchangeAsync(
        ReadOnlyMemory<byte> request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        EnsureSender();
        return _driver!.GetDevice(_channelId).ExchangeAsync(request, timeout, cancellationToken);
    }

    /// <summary>
    /// 沿发送侧做一次请求-响应交换（业务消息）：先用该通道配置的 codec 编码再发出，
    /// 返回的 <see cref="CommandResult"/> 已带解码后的响应消息。
    /// 未配置 codec 时返回 <c>NotSent</c> 且错误码 <c>no-codec</c>。
    /// </summary>
    public ValueTask<CommandResult> ExchangeMessageAsync(
        PayloadMessage message,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        EnsureSender();
        return _driver!.GetDevice(_channelId).ExchangeMessageAsync(message, timeout, cancellationToken);
    }

    /// <summary>
    /// 从接收侧取下一帧上报数据。<paramref name="timeout"/> 用于等待第一个会话出现，
    /// 超时或通道关闭返回 <c>null</c>。返回的 <see cref="PushFrame"/> 需 <c>Dispose</c> 归还缓冲。
    /// </summary>
    public ValueTask<PushFrame?> ReceiveAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (!HasReceiver)
        {
            return ValueTask.FromResult<PushFrame?>(null);
        }

        return _driver!.ReceiveChannelFrameAsync(_channelId, timeout, cancellationToken);
    }

    /// <summary>
    /// 向接收侧所有活动会话回写一帧原始载荷。
    /// 返回成功写出的会话数；无会话时为 0（不抛异常，便于上报循环里静默跳过）。
    /// </summary>
    public async ValueTask<int> ReplyFrameAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        if (!HasReceiver)
        {
            return 0;
        }

        var sessions = _driver!.GetInboundSessions(_channelId);
        var written = 0;
        foreach (var session in sessions)
        {
            try
            {
                await session.SendFrameAsync(payload, cancellationToken).ConfigureAwait(false);
                written++;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // 会话在遍历期间结束属正常路径，跳过即可。
            }
        }

        return written;
    }

    /// <summary>
    /// 向接收侧所有活动会话回写一条业务消息（经该通道配置的 codecId 编码）。
    /// 返回成功写出的会话数。
    /// </summary>
    public async ValueTask<int> ReplyMessageAsync(
        PayloadMessage message,
        CancellationToken cancellationToken = default)
    {
        if (!HasReceiver)
        {
            return 0;
        }

        var sessions = _driver!.GetInboundSessions(_channelId);
        var written = 0;
        foreach (var session in sessions)
        {
            if (await session.TrySendMessageAsync(message, cancellationToken).ConfigureAwait(false))
            {
                written++;
            }
        }

        return written;
    }

    /// <summary>等待发送侧进入 <see cref="LinkState.Ready"/>。</summary>
    public ValueTask WaitUntilSenderReadyAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        EnsureSender();
        return _driver!.WaitUntilReadyAsync(_channelId, timeout, cancellationToken);
    }

    private void EnsureSender()
    {
        if (_driver is null)
        {
            throw new InvalidOperationException("通道句柄已失效");
        }

        if (!HasSender)
        {
            throw new InvalidOperationException($"通道 '{_channelId}' 没有发送侧（Sender）");
        }
    }

    public override string ToString() =>
        $"{_channelId} sender={(HasSender ? SenderState.ToString() : "-")} " +
        $"receiver={(HasReceiver ? $"{ReceiverSessionCount} 会话 @{ReceiverPort}" : "-")}";
}
