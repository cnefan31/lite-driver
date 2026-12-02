using LiteDriver.Protocol;
using LiteDriver.Sessions;

namespace LiteDriver;

/// <summary>
/// 交给业务处理的一条入站消息。它由某个通道收到、经该 Session 配置的编解码器解码。
/// <para>
/// 只在回调执行期间有效：需要保留请复制 <see cref="Payload"/> 或自行提取 <see cref="Message"/> 的值。
/// </para>
/// </summary>
public readonly struct SessionMessage
{
    internal SessionMessage(
        string channelId,
        ConnectionId connectionId,
        long epoch,
        ReadOnlyMemory<byte> payload,
        PayloadMessage message,
        SessionReply reply)
    {
        ChannelId = channelId;
        ConnectionId = connectionId;
        Epoch = epoch;
        Payload = payload;
        Message = message;
        Reply = reply;
    }

    /// <summary>消息来自哪个通道。多通道时用于区分上报来源。</summary>
    public string ChannelId { get; }

    /// <summary>该通道上收到此消息的物理连接标识。</summary>
    public ConnectionId ConnectionId { get; }

    /// <summary>该连接的代；每次物理连接递增。</summary>
    public long Epoch { get; }

    /// <summary>帧载荷（含该协议的帧头，由协议栈定义）。</summary>
    public ReadOnlyMemory<byte> Payload { get; }

    /// <summary>
    /// 经配置的 <c>codecId</c> 解码后的业务消息。
    /// 未配置编解码器时为默认值（<see cref="PayloadMessage.HasValue"/> 为 false）。
    /// </summary>
    public PayloadMessage Message { get; }

    /// <summary>在收到本消息的那条连接上回写，无需业务自己找连接。</summary>
    public SessionReply Reply { get; }
}

/// <summary>
/// 回写句柄：把应答发回「收到本条消息的那条连接」。
/// 回调之外调用仍然有效，但会因连接已更换而失败，返回 <c>false</c>。
/// </summary>
public readonly struct SessionReply
{
    private readonly ChannelConnection? _connection;

    internal SessionReply(ChannelConnection connection) => _connection = connection;

    public bool IsValid => _connection is not null;

    /// <summary>回写一帧原始载荷。返回 <c>false</c> 表示写队列已满或连接已关闭。</summary>
    public ValueTask<bool> SendFrameAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        if (_connection is null)
        {
            return ValueTask.FromResult(false);
        }

        if (!_connection.TryEnqueue(payload.Span, out var sent))
        {
            return ValueTask.FromResult(false);
        }

        return AwaitSentAsync(sent, cancellationToken);
    }

    /// <summary>
    /// 回写一条业务消息：先用该 Session 的 codec 编码，再分帧写出。
    /// 返回 <c>false</c> 表示未配置 codec、编码失败、写队列已满或连接已关闭。
    /// </summary>
    public ValueTask<bool> SendMessageAsync(PayloadMessage message, CancellationToken cancellationToken = default)
    {
        if (_connection is null)
        {
            return ValueTask.FromResult(false);
        }

        if (!_connection.TryEnqueueMessage(message, out var sent, out _))
        {
            return ValueTask.FromResult(false);
        }

        return AwaitSentAsync(sent, cancellationToken);
    }

    private static async ValueTask<bool> AwaitSentAsync(
        TaskCompletionSource<bool>? sent,
        CancellationToken cancellationToken)
    {
        if (sent is null)
        {
            return true;
        }

        try
        {
            return await sent.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            return false;
        }
    }
}

/// <summary>
/// 业务处理入站消息的委托。签名刻意异步，允许业务在回调里直接 <c>await</c> 回写。
/// <para>
/// 并发语义：<b>允许并发</b>——库不串行化投递，多条连接或同一连接连续收包时，
/// 处理器可能被并发调用；处理共享状态时业务需自行同步。这样吞吐不被单个慢处理器拖住。
/// </para>
/// <para>
/// 回调抛出的异常会被记录为 <see cref="Observability.SessionEventKind.ObserverFault"/>，
/// 不拆链、不影响后续消息。
/// </para>
/// </summary>
public delegate ValueTask SessionMessageHandler(SessionMessage message, CancellationToken cancellationToken);
