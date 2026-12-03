using LiteDriver.Configuration;
using LiteDriver.Observability;
using LiteDriver.Protocol;
using LiteDriver.Sessions;
using LiteDriver.Transport;

namespace LiteDriver;

/// <summary>
/// 一个 Session：对应<b>一台设备</b>，是外部唯一需要管理的对象。
/// <para>
/// 它内部持有协议能力（帧解析器、组帧器、编解码器）与一个或多个通道，
/// 每个通道是一条 TCP 连接，方向可以是客户端（本端拨号）或服务端（本端监听），
/// 可自由组合。连接的新建、重连、接受与拆除全部由 Session 自己完成。
/// </para>
/// <para>
/// Session 之间<b>完全独立</b>：没有全局注册表，没有跨会话端口仲裁，
/// 没有进程级共享上限。两个 Session 想监听同一端口，由操作系统的 bind 直接报错。
/// </para>
/// <para>
/// 业务只做三件事：给它一个 <see cref="SessionMessageHandler"/> 处理收到的消息、
/// 通过它发消息、启动与停止它。
/// </para>
/// </summary>
public sealed class Session : IAsyncDisposable, IDisposable
{
    private readonly SessionCatalog _catalog;
    private readonly TimeProvider _time;
    private readonly ISessionObserver _observer;
    private readonly SessionMessageHandler? _handler;
    private CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    /// <summary>
    /// 分发泵的唤醒信号：服务端通道接受新连接时释放一次，
    /// 使泵无需定时轮询即可立刻接管新连接。
    /// </summary>
    private readonly SemaphoreSlim _connectionSignal = new(0, int.MaxValue);
    private readonly Dictionary<string, ClientChannel> _clients = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ServerChannel> _servers = new(StringComparer.Ordinal);
    private readonly List<string> _channelOrder = [];
    private FrozenSession _config = null!;
    private RunState _state = RunState.Created;
    private bool _disposed;
    private Task? _dispatchLoop;
    private string? _defaultWriteChannelId;

    internal Session(
        SessionCatalog catalog,
        TimeProvider time,
        ITransportFactory transport,
        IEndpointResolver resolver,
        IChaosPolicy chaos,
        ISessionObserver observer,
        SessionMessageHandler? handler)
    {
        _catalog = catalog;
        _time = time;
        Transport = transport;
        Resolver = resolver;
        Chaos = chaos;
        _observer = observer;
        _handler = handler;
    }

    /// <summary>本会话的标识。</summary>
    public string SessionId => _config?.SessionId ?? "";

    /// <summary>当前生命周期状态。</summary>
    public RunState State => _state;

    /// <summary>本会话的资源上限（与其它 Session 完全无关）。</summary>
    public SessionLimits Limits => _config?.Limits ?? new SessionLimits();

    /// <summary>本会话实际生效的默认写通道标识。</summary>
    public string? DefaultWriteChannelId => _defaultWriteChannelId;

    internal ITransportFactory Transport { get; }

    internal IEndpointResolver Resolver { get; }

    internal IChaosPolicy Chaos { get; }

    internal ISessionObserver Observer => _observer;

    internal TimeProvider Time => _time;

    /// <summary>本会话全部通道标识，保持配置书写顺序。</summary>
    public IReadOnlyList<string> ChannelIds => _channelOrder;

    /// <summary>
    /// 校验配置并启动本会话的所有通道。失败返回问题清单且不留下任何半启动资源。
    /// <para>
    /// 校验项包括：协议键与编解码器键已注册、通道标识唯一、客户端通道有端点、
    /// 服务端通道端口合法、默认写通道存在且可写。
    /// </para>
    /// </summary>
    public async ValueTask<ApplyResult> StartAsync(SessionDescriptor descriptor, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(descriptor);

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state is RunState.Running or RunState.Starting)
            {
                return new ApplyResult([new ApplyIssue("already_running", "Session 已在运行")]);
            }

            // 每次启动都用新的生命期令牌：上次 Stop 已把旧令牌取消，
            // 复用会让新通道一创建即被取消，表现为「启动成功但永远 Stopped」。
            if (_lifetime.IsCancellationRequested)
            {
                _lifetime.Dispose();
                _lifetime = new CancellationTokenSource();
            }

            var frozen = FrozenSession.Create(
                descriptor,
                _catalog.KindKeys,
                _catalog.ValidateKindSettings,
                _catalog.CodecKeys,
                _catalog.ValidateCodecSettings);

            if (!frozen.IsValid)
            {
                return new ApplyResult(frozen.Issues);
            }

            _state = RunState.Starting;
            Emit(SessionEventKind.SessionStarted, "start");

            var stagedClients = new List<ClientChannel>();
            var stagedServers = new List<ServerChannel>();
            try
            {
                foreach (var channel in frozen.Channels)
                {
                    if (channel.IsClient)
                    {
                        stagedClients.Add(new ClientChannel(
                            frozen, channel, 1, _catalog.Kinds, _catalog.Codecs, frozen.Limits,
                            Transport, Resolver, Chaos, _time, EmitEvent, _lifetime.Token));
                    }
                    else
                    {
                        var server = new ServerChannel(
                            frozen, channel, 1, _catalog.Kinds, _catalog.Codecs, frozen.Limits,
                            Chaos, _time, EmitEvent, _lifetime.Token);

                        // 端口占用必须在此暴露，而不是等到第一次收包。
                        server.Bind();
                        stagedServers.Add(server);
                    }
                }
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException or ArgumentException)
            {
                // 两条通道都要释放：客户端通道此时已创建但尚未登记进 _clients，
                // 只释放服务端会把它漏掉，留下无人引用的后台任务与 socket。
                foreach (var staged in stagedServers)
                {
                    await staged.DisposeAsync().ConfigureAwait(false);
                }

                foreach (var staged in stagedClients)
                {
                    await staged.DisposeAsync().ConfigureAwait(false);
                }

                _state = RunState.Created;
                Emit(SessionEventKind.SessionStopFailed, "bind-failed:" + ex.GetType().Name);
                return new ApplyResult([new ApplyIssue("channel_bind_failed", ex.Message)]);
            }

            _config = frozen;
            _defaultWriteChannelId = frozen.DefaultWriteChannelId;

            foreach (var channel in frozen.Channels)
            {
                _channelOrder.Add(channel.ChannelId);
            }

            foreach (var client in stagedClients)
            {
                _clients[client.ChannelId] = client;
            }

            foreach (var server in stagedServers)
            {
                _servers[server.ChannelId] = server;
            }

            // 先起监听/拨号，再起消息泵，避免首批数据无处可去。
            foreach (var server in stagedServers)
            {
                server.Start();
            }

            foreach (var client in stagedClients)
            {
                client.Start();
            }

            if (_handler is not null)
            {
                _dispatchLoop = Task.Run(DispatchLoopAsync);
            }

            _state = RunState.Running;
            return new ApplyResult([]);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// 定位可写通道。<paramref name="error"/> 为 <c>null</c> 表示成功；
    /// 否则给出区分「不存在」与「存在但只读」的错误码。
    /// </summary>
    private ClientChannel? ResolveWritable(string channelId, out string? error)
    {
        if (_clients.TryGetValue(channelId, out var client))
        {
            error = null;
            return client;
        }

        error = _servers.ContainsKey(channelId) ? "channel-not-writable" : "channel-not-found";
        return null;
    }

    /// <summary>
    /// 沿默认写通道发一条业务消息：先用本会话的 codec 编码，再分帧写出。
    /// 多通道时可用 <see cref="SendMessageAsync(string, PayloadMessage, CancellationToken)"/> 指定通道。
    /// </summary>
    public ValueTask<SendResult> SendMessageAsync(
        PayloadMessage message,
        CancellationToken cancellationToken = default)
    {
        var channelId = _defaultWriteChannelId;
        if (string.IsNullOrEmpty(channelId))
        {
            return ValueTask.FromResult(SendResult.Fail("no-writable-channel"));
        }

        return SendMessageAsync(channelId, message, cancellationToken);
    }

    /// <summary>沿指定通道发一条业务消息。</summary>
    public ValueTask<SendResult> SendMessageAsync(
        string channelId,
        PayloadMessage message,
        CancellationToken cancellationToken = default)
    {
        var client = ResolveWritable(channelId, out var error);
        return client is null
            ? ValueTask.FromResult(SendResult.Fail(error!))
            : client.SendMessageAsync(message, cancellationToken);
    }

    /// <summary>沿默认写通道发一帧原始载荷（不经 codec）。</summary>
    public ValueTask<SendResult> SendFrameAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        var channelId = _defaultWriteChannelId;
        if (string.IsNullOrEmpty(channelId))
        {
            return ValueTask.FromResult(SendResult.Fail("no-writable-channel"));
        }

        return SendFrameAsync(channelId, payload, cancellationToken);
    }

    /// <summary>
    /// 沿指定通道发一段<b>纯载荷</b>：由该通道的协议分帧器加头后写出。
    /// <para>
    /// 与 <c>SendFrameAsync(channelId, payload)</c> 的区别：后者要求调用方给的就是完整帧，
    /// 原样写出；本方法把数据当作载荷，缺的协议头由分帧器补。
    /// 编排链路在 encoder 节点产出纯载荷后用它回写，避免双重加头。
    /// </para>
    /// </summary>
    public async ValueTask<SendResult> SendPayloadAsync(
        string channelId,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        if (_servers.TryGetValue(channelId, out var server))
        {
            var handles = server.SnapshotHandles();
            if (handles.Length == 0)
            {
                return SendResult.Fail("no-active-connection");
            }

            var written = 0;
            foreach (var handle in handles)
            {
                if (await handle.TrySendPayloadAsync(payload, cancellationToken).ConfigureAwait(false))
                {
                    written++;
                }
            }

            return written > 0 ? SendResult.Ok(payload.Length) : SendResult.Fail("write-failed");
        }

        var client = ResolveWritable(channelId, out var error);
        if (client is null)
        {
            return SendResult.Fail(error!);
        }

        try
        {
            await client.SendPayloadAsync(payload, cancellationToken).ConfigureAwait(false);
            return SendResult.Ok(payload.Length);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            return SendResult.Fail(ex.Message);
        }
    }

    /// <summary>
    /// 沿指定通道发一帧原始载荷。
    /// <para>
    /// 服务端通道同样可写：写入会广播给该通道当前的全部活动连接，
    /// 用于「收到上报后回写」的闭环场景。没有活动连接时返回
    /// <c>ErrorCode = "no-active-connection"</c>。
    /// </para>
    /// </summary>
    public async ValueTask<SendResult> SendFrameAsync(
        string channelId,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        // 服务端通道：广播给当前全部活动连接。
        if (_servers.TryGetValue(channelId, out var server))
        {
            var handles = server.SnapshotHandles();
            if (handles.Length == 0)
            {
                return SendResult.Fail("no-active-connection");
            }

            var written = 0;
            foreach (var handle in handles)
            {
                if (await handle.TrySendFrameAsync(payload, cancellationToken).ConfigureAwait(false))
                {
                    written++;
                }
            }

            return written > 0
                ? SendResult.Ok(payload.Length)
                : SendResult.Fail("write-failed");
        }

        var client = ResolveWritable(channelId, out var error);
        if (client is null)
        {
            return SendResult.Fail(error!);
        }

        try
        {
            await client.SendAsync(payload, cancellationToken).ConfigureAwait(false);
            return SendResult.Ok(payload.Length);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or OperationCanceledException)
        {
            return SendResult.Fail(ex.GetType().Name);
        }
    }

    /// <summary>
    /// 在默认写通道上做一次请求-响应交换。严格单在途，且绝不自动重放：
    /// 断链或超时只返回 <see cref="CommandDisposition.SentOutcomeUnknown"/>。
    /// </summary>
    public ValueTask<CommandResult> ExchangeAsync(
        ReadOnlyMemory<byte> request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var channelId = _defaultWriteChannelId;
        if (string.IsNullOrEmpty(channelId))
        {
            return ValueTask.FromResult(
                CommandResult.None(CommandDisposition.NotSent, "no-writable-channel", default, 0));
        }

        return ExchangeAsync(channelId, request, timeout, cancellationToken);
    }

    /// <summary>在指定通道上做一次请求-响应交换。</summary>
    public ValueTask<CommandResult> ExchangeAsync(
        string channelId,
        ReadOnlyMemory<byte> request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var client = ResolveWritable(channelId, out var error);
        return client is null
            ? ValueTask.FromResult(CommandResult.None(CommandDisposition.NotSent, error, default, 0))
            : client.ExchangeAsync(request, timeout, cancellationToken);
    }

    /// <summary>
    /// 在默认写通道上交换一条业务消息：请求经 codec 编码，响应经 codec 解码后放进结果。
    /// </summary>
    public ValueTask<CommandResult> ExchangeMessageAsync(
        PayloadMessage message,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var channelId = _defaultWriteChannelId;
        if (string.IsNullOrEmpty(channelId))
        {
            return ValueTask.FromResult(
                CommandResult.None(CommandDisposition.NotSent, "no-writable-channel", default, 0));
        }

        return ExchangeMessageAsync(channelId, message, timeout, cancellationToken);
    }

    /// <summary>在指定通道上交换一条业务消息。</summary>
    public ValueTask<CommandResult> ExchangeMessageAsync(
        string channelId,
        PayloadMessage message,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var client = ResolveWritable(channelId, out var error);
        return client is null
            ? ValueTask.FromResult(CommandResult.None(CommandDisposition.NotSent, error, default, 0))
            : client.ExchangeMessageAsync(message, timeout, cancellationToken);
    }

    /// <summary>
    /// 取某通道下一帧入站数据（拉取式读取）。用于不使用回调、自己控制读取节奏的场景。
    /// 只有服务端通道可读：客户端通道的入站帧是命令响应，由交换逻辑消费。
    /// </summary>
    public async ValueTask<PushFrame?> ReceiveAsync(
        string channelId,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfCallbackConfigured("ReceiveAsync");

        if (!_servers.TryGetValue(channelId, out var server))
        {
            return null;
        }

        var wait = timeout ?? TimeSpan.FromSeconds(5);
        var deadline = _time.GetUtcNow() + wait;
        while (true)
        {
            var handles = server.SnapshotHandles();
            if (handles.Length > 0)
            {
                return await handles[^1].ReceiveAsync(cancellationToken).ConfigureAwait(false);
            }

            if (_time.GetUtcNow() >= deadline)
            {
                return null;
            }

            try
            {
                // 有界等待：间隔放宽到 50ms 以减少空转，deadline 仍保证及时返回。
                await Task.Delay(TimeSpan.FromMilliseconds(50), _time, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// 取某服务端通道当前的活动连接句柄，用于不走回调、自己驱动读取节奏的场景。
    /// 客户端通道返回空数组。
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// 已通过 <c>OnMessage</c> 配置了回调——两种消费方式会争抢同一队列。
    /// </exception>
    public IReadOnlyList<InboundSessionHandle> GetInboundSessions(string channelId)
    {
        ThrowIfCallbackConfigured("GetInboundSessions");
        return _servers.TryGetValue(channelId, out var server) ? server.SnapshotHandles() : [];
    }

    /// <summary>
    /// 入站帧只有一条消费链路：要么由 <c>OnMessage</c> 回调统一投递，要么由业务主动拉取。
    /// 两者并存会争抢同一个队列，导致消息随机落到其中一方而另一方永远收不到——
    /// 这种静默丢消息比直接报错更难排查，故显式拒绝。
    /// </summary>
    private void ThrowIfCallbackConfigured(string operation)
    {
        if (_handler is not null)
        {
            throw new InvalidOperationException(
                $"已配置 OnMessage 回调，不能再使用 {operation} 拉取入站帧；" +
                "回调与拉取会争抢同一队列。请二选一。");
        }
    }

    /// <summary>某通道当前的连接数（服务端通道为活动连接数，客户端通道为 0 或 1）。</summary>
    public int GetConnectionCount(string channelId)
    {
        if (_servers.TryGetValue(channelId, out var server))
        {
            return server.ActiveSessions;
        }

        if (_clients.TryGetValue(channelId, out var client))
        {
            return client.State == LinkState.Ready ? 1 : 0;
        }

        return 0;
    }

    /// <summary>服务端通道实际绑定的端口；客户端通道返回 0。</summary>
    public int GetBoundPort(string channelId) =>
        _servers.TryGetValue(channelId, out var server) ? server.BoundPort : 0;

    /// <summary>客户端通道的链路状态；服务端通道返回 <see cref="LinkState.Ready"/> 表示正在监听。</summary>
    public LinkState GetChannelState(string channelId)
    {
        if (_clients.TryGetValue(channelId, out var client))
        {
            return client.State;
        }

        return _servers.ContainsKey(channelId) ? LinkState.Ready : LinkState.Stopped;
    }

    /// <summary>客户端通道当前连接代；每次物理连接递增，重连后必然变化。</summary>
    public long GetChannelEpoch(string channelId) =>
        _clients.TryGetValue(channelId, out var client) ? client.Epoch : 0;

    /// <summary>等待某客户端通道进入 <see cref="LinkState.Ready"/>。</summary>
    public async ValueTask WaitUntilReadyAsync(string channelId, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!_clients.TryGetValue(channelId, out var client))
        {
            throw new ArgumentException($"通道 '{channelId}' 不是客户端通道或不存在", nameof(channelId));
        }

        var deadline = _time.GetUtcNow() + timeout;
        while (_time.GetUtcNow() < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (client.State == LinkState.Ready)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), _time, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException($"通道 '{channelId}' 在 {timeout} 内未进入 Ready（当前 {client.State}）");
    }

    /// <summary>停止本会话的全部通道。幂等。</summary>
    public async ValueTask StopAsync(CancellationToken cancellationToken = default)
    {
        if (_state is RunState.Stopping or RunState.Stopped or RunState.Disposed)
        {
            return;
        }

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _state = RunState.Stopping;

            try
            {
                _lifetime.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 已释放。
            }

            foreach (var server in _servers.Values.ToArray())
            {
                await server.DisposeAsync().ConfigureAwait(false);
            }

            foreach (var client in _clients.Values.ToArray())
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }

            _servers.Clear();
            _clients.Clear();
            _channelOrder.Clear();

            if (_dispatchLoop is not null)
            {
                try
                {
                    await _dispatchLoop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or AggregateException)
                {
                    Emit(SessionEventKind.CleanupTimeout, "dispatch-loop");
                }

                _dispatchLoop = null;
            }

            _state = RunState.Stopped;
            Emit(SessionEventKind.SessionStopped, "stop");
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// 消息泵：把所有服务端通道收到的帧搬运到业务回调。
    /// 每条连接一个读取循环，回调允许并发，慢处理器不阻塞其它连接。
    /// </summary>
    private async Task DispatchLoopAsync()
    {
        var tracked = new Dictionary<ChannelConnection, Task>();

        while (!_lifetime.IsCancellationRequested)
        {
            // 服务端通道：可能同时有多条连接。
            foreach (var server in _servers.Values)
            {
                foreach (var connection in server.SnapshotSessions())
                {
                    if (tracked.ContainsKey(connection))
                    {
                        continue;
                    }

                    tracked[connection] = Task.Run(() => PumpConnectionAsync(connection));
                }
            }

            // 客户端通道：对端主动推来的帧同样要投递给业务（不是所有协议都是纯问答）。
            foreach (var client in _clients.Values)
            {
                var connection = client.Current;
                if (connection is null || tracked.ContainsKey(connection))
                {
                    continue;
                }

                tracked[connection] = Task.Run(() => PumpConnectionAsync(connection));
            }

            // 清理已结束连接的读取任务。
            if (tracked.Count > 0)
            {
                foreach (var (connection, task) in tracked.ToArray())
                {
                    if (!task.IsCompleted)
                    {
                        continue;
                    }

                    tracked.Remove(connection);
                }
            }

            // 无新连接时阻塞等待信号，不做定时轮询：
            // 空闲会话不该每 20ms 醒一次。
            try
            {
                await _connectionSignal.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        // 停机时等待在途消息处理完，避免回调被半途丢弃。
        if (tracked.Count > 0)
        {
            try
            {
                await Task.WhenAll(tracked.Values).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or AggregateException)
            {
                // 超时不再等待；连接侧已拆链。
            }
        }
    }

    private async Task PumpConnectionAsync(ChannelConnection connection)
    {
        var reader = connection.PushReader;
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                var frame = await reader.ReadAsync(_lifetime.Token).ConfigureAwait(false);
                try
                {
                    if (_handler is not null)
                    {
                        var message = new SessionMessage(
                            connection.Context.ChannelId ?? "",
                            connection.Context.ConnectionId,
                            connection.Context.Epoch,
                            frame.Memory,
                            frame.Message,
                            new SessionReply(connection));

                        await _handler(message, _lifetime.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
                {
                    // 会话停机，退出读泵。
                    throw;
                }
                catch (Exception ex)
                {
                    // 业务回调抛出的异常不得终止本条连接的读泵：
                    // 否则该连接后续收到的帧会全部丢失，与文档承诺相悖。
                    Emit(SessionEventKind.ObserverFault, "handler:" + ex.GetType().Name);
                }
                finally
                {
                    frame.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is System.Threading.Channels.ChannelClosedException
            or OperationCanceledException or ObjectDisposedException)
        {
            // 连接结束或会话停机，属正常路径。
        }
        catch (Exception ex)
        {
            // 业务回调抛出的异常不得影响其它连接。
            Emit(SessionEventKind.ObserverFault, "handler:" + ex.GetType().Name);
        }
        finally
        {
            // 主动唤醒一次，让分发泵回收本连接已完成的读任务。
            try
            {
                _connectionSignal.Release();
            }
            catch (SemaphoreFullException)
            {
                // 计数已满，泵迟早会走到回收逻辑。
            }
        }
    }

    private void EmitEvent(SessionEvent e)
    {
        // 连接建立或结束都唤醒分发泵：建立时接管新连接，结束时回收已完成的读任务。
        // 客户端通道建连发出的是 Ready（不是 ConnectionAccepted），必须一并覆盖，
        // 否则客户端方向上对端主动推来的帧永远没有泵去消费。
        if (e.Kind is SessionEventKind.ConnectionAccepted
            or SessionEventKind.ConnectionClosed
            or SessionEventKind.Ready)
        {
            try
            {
                _connectionSignal.Release();
            }
            catch (SemaphoreFullException)
            {
                // 计数已满，泵迟早会处理到这条连接。
            }
        }

        try
        {
            _observer.OnEvent(e);
        }
        catch
        {
            // 观察者异常不得影响运行。
        }
    }

    private void Emit(SessionEventKind kind, string? detail)
    {
        EmitEvent(new SessionEvent
        {
            Kind = kind,
            SessionId = _config?.SessionId,
            Detail = detail,
            TimestampTicks = _time.GetUtcNow().UtcTicks
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        _disposed = true;
        _state = RunState.Disposed;
        _lifecycleGate.Dispose();
        _lifetime.Dispose();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
