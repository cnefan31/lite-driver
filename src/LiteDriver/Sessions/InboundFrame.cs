using System.Threading.Channels;
using LiteDriver.Protocol;
using LiteDriver.Sessions;

namespace LiteDriver;

/// <summary>从入站会话收到的一帧。缓冲区从内存池租用，<see cref="Dispose"/> 后归还。</summary>
public sealed class PushFrame : IDisposable
{
    private readonly InboundFrame _inner;

    internal PushFrame(InboundFrame inner, InboundSessionHandle session)
    {
        _inner = inner;
        Session = session;
    }

    /// <summary>帧载荷（含该协议的帧头，由协议栈定义）。</summary>
    public ReadOnlyMemory<byte> Payload => _inner.Memory;

    /// <summary>
    /// 经配置的 <c>codecId</c> 解码后的业务消息。
    /// 未配置编解码器时为默认值（<see cref="PayloadMessage.HasValue"/> 为 false），
    /// 此时业务层应改用 <see cref="Payload"/> 自行解析。
    /// </summary>
    public PayloadMessage Message => _inner.Message;

    /// <summary>该帧所属的入站会话；便于在同一会话上回写应答。</summary>
    public InboundSessionHandle Session { get; }

    public void Dispose() => _inner.Dispose();
}

/// <summary>
/// 一个入站会话（设备主动连入本端）。用于读取设备上报的帧，并向该会话回写。
/// 会话结束后句柄失效。
/// </summary>
public readonly struct InboundSessionHandle
{
    private readonly ChannelConnection? _runner;

    internal InboundSessionHandle(ChannelConnection runner) => _runner = runner;

    public bool IsValid => _runner is not null;

    public ConnectionId ConnectionId => _runner?.Context.ConnectionId ?? default;

    public long Epoch => _runner?.Context.Epoch ?? 0;

    public string? ChannelId => _runner?.Context.ChannelId;

    /// <summary>读取下一帧上报数据；会话结束时返回 <c>null</c>。</summary>
    public async ValueTask<PushFrame?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        if (_runner is null)
        {
            return null;
        }

        try
        {
            var frame = await _runner.PushReader.ReadAsync(cancellationToken).ConfigureAwait(false);
            return new PushFrame(frame, this);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>向该入站会话写一帧。</summary>
    public ValueTask SendFrameAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        if (_runner is null)
        {
            throw new InvalidOperationException("入站会话句柄已失效");
        }

        if (!_runner.TryEnqueue(payload.Span, out var sent))
        {
            throw new InvalidOperationException("入站会话写队列已满或已关闭");
        }

        return sent is null
            ? ValueTask.CompletedTask
            : new ValueTask(sent.Task.WaitAsync(cancellationToken));
    }

    /// <summary>
    /// 向该入站会话写一段<b>纯载荷</b>：由会话自己的分帧器加协议头后写出。
    /// <para>
    /// 与 <see cref="TrySendFrameAsync"/> 的分工：那个方法把调用方给的数据当作
    /// 完整帧直接写出；本方法把它当作载荷，缺的头由分帧器补——用于编排链路
    /// 已经产出纯载荷的场景，避免双重加头。
    /// </para>
    /// </summary>
    public async ValueTask<bool> TrySendPayloadAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        if (_runner is null)
        {
            return false;
        }

        if (!_runner.TryEnqueue(payload.Span, out var sent))
        {
            return false;
        }

        if (sent is null)
        {
            return true;
        }

        try
        {
            await sent.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// 向该入站会话写一帧原始载荷；失败返回 <c>false</c> 而不抛异常。
    /// 供「广播回写」这类需要逐连接容错的场景使用。
    /// </summary>
    public async ValueTask<bool> TrySendFrameAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        if (_runner is null)
        {
            return false;
        }

        if (!_runner.TryEnqueue(payload.Span, out var sent))
        {
            return false;
        }

        if (sent is not null)
        {
            try
            {
                await sent.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 向该入站会话写一条业务消息：先按该会话配置的 <c>codecId</c> 编码，再分帧写出。
    /// 返回 <c>false</c> 表示未配置 codec、编码失败或写队列已满；不抛异常，便于批量回写。
    /// </summary>
    public async ValueTask<bool> TrySendMessageAsync(
        PayloadMessage message,
        CancellationToken cancellationToken = default)
    {
        if (_runner is null)
        {
            return false;
        }

        if (!_runner.TryEnqueueMessage(message, out var sent, out _))
        {
            return false;
        }

        if (sent is not null)
        {
            try
            {
                await sent.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                return false;
            }
        }

        return true;
    }

    public override string ToString() => $"inbound {ChannelId} conn={ConnectionId} epoch={Epoch}";
}
