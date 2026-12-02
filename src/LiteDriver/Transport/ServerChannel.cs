using System.Net;
using System.Net.Sockets;
using LiteDriver.Configuration;
using LiteDriver.Observability;
using LiteDriver.Protocol;
using LiteDriver.Sessions;

namespace LiteDriver.Transport;

/// <summary>
/// 入站监督器：绑定端口、接受连接、为每个 accepted socket 建立独立 SessionContext。
/// 监听失败让配置事务失败；accept 瞬时异常按退避重启并继续监听。
/// </summary>
internal sealed class ServerChannel : IAsyncDisposable
{
    private static readonly TimeSpan AcceptRetryDelay = TimeSpan.FromMilliseconds(200);

    private readonly FrozenSession _session;
    private readonly FrozenChannel _channel;
    private readonly KindRegistry _kinds;
    private readonly Protocol.PayloadCodecRegistry _codecs;
    private readonly SessionLimits _limits;
    private readonly IChaosPolicy _chaos;
    private readonly TimeProvider _time;
    private readonly Action<SessionEvent> _emit;
    private readonly CancellationTokenSource _lifetime;
    private readonly List<ChannelConnection> _sessions = [];
    private readonly object _sessionLock = new();
    private Socket? _listener;
    private Task? _acceptLoop;
    private long _generation;
    private long _connectionCounter;
    private long _epoch;
    private volatile bool _stopping;
    private int _activeSessions;

    internal ServerChannel(
        FrozenSession session,
        FrozenChannel channel,
        long generation,
        KindRegistry kinds,
        Protocol.PayloadCodecRegistry codecs,
        SessionLimits limits,
        IChaosPolicy chaos,
        TimeProvider time,
        Action<SessionEvent> emit,
        CancellationToken lifetime)
    {
        _session = session;
        _channel = channel;
        _generation = generation;
        _kinds = kinds;
        _codecs = codecs;
        _limits = limits;
        _chaos = chaos;
        _time = time;
        _emit = emit;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    }

    public string ChannelId => _channel.ChannelId;

    public long Generation => Interlocked.Read(ref _generation);

    public int ActiveSessions => Volatile.Read(ref _activeSessions);

    /// <summary>本地实际监听的端口（配置为 0 时由系统分配）。</summary>
    public int BoundPort { get; private set; }

    internal void UpdateGeneration(long generation) => Interlocked.Exchange(ref _generation, generation);

    /// <summary>绑定端口。失败抛出，由配置事务转为 Stage 失败并回滚。</summary>
    public void Bind()
    {
        var address = IPAddress.TryParse(_channel.Host, out var parsed)
            ? parsed
            : _channel.Host == "localhost" ? IPAddress.Loopback : IPAddress.Any;

        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Bind(new IPEndPoint(address, _channel.Port));
            socket.Listen(_channel.Backlog);
            BoundPort = ((IPEndPoint)socket.LocalEndPoint!).Port;
            _listener = socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public void Start()
    {
        if (_listener is null)
        {
            throw new InvalidOperationException($"监听端点 '{_channel.ChannelId}' 尚未 Bind");
        }

        _acceptLoop = Task.Run(AcceptLoopAsync);
        _emit(new SessionEvent
        {
            Kind = SessionEventKind.StateChanged,
            Direction = ConnectionDirection.Server,
            SessionId = _session.SessionId,
            ChannelId = _channel.ChannelId,
            Generation = Generation,
            Detail = "listening",
            Value = BoundPort,
            TimestampTicks = _time.GetUtcNow().UtcTicks
        });
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stopping && !_lifetime.IsCancellationRequested)
        {
            Socket accepted;
            try
            {
                accepted = await _listener!.AcceptAsync(_lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                // accept 瞬时异常（例如 fd 短暂耗尽）不应终止监听循环。
                _emit(new SessionEvent
                {
                    Kind = SessionEventKind.ProtocolFault,
                    Direction = ConnectionDirection.Server,
                    SessionId = _session.SessionId,
            ChannelId = _channel.ChannelId,
                    Detail = "accept:" + ex.SocketErrorCode,
                    TimestampTicks = _time.GetUtcNow().UtcTicks
                });

                try
                {
                    await Task.Delay(AcceptRetryDelay, _time, _lifetime.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            _ = Task.Run(() => HandleAcceptedAsync(accepted));
        }
    }

    /// <summary>当前模式下允许的并发会话上限。</summary>
    private int EffectiveMaxSessions =>
        _channel.AcceptMode == ListenerSessionMode.Replace ? 1 : _channel.MaxConnections;

    /// <summary>
    /// 单活动连接模式下的替换：把现有会话全部请求停止，并等待其让位。
    /// 等待有上限，避免旧会话卡死时新连接一直被拒。
    /// </summary>
    private async Task ReplaceExistingSessionsAsync()
    {
        ChannelConnection[] existing;
        lock (_sessionLock)
        {
            if (_sessions.Count == 0)
            {
                return;
            }

            existing = [.. _sessions];
        }

        foreach (var runner in existing)
        {
            runner.RequestStop(ChannelEndReason.Replaced);
            _emit(new SessionEvent
            {
                Kind = SessionEventKind.ConnectionReplaced,
                Direction = ConnectionDirection.Server,
                SessionId = _session.SessionId,
            ChannelId = _channel.ChannelId,
                Detail = "replaced-by-new-connection",
                TimestampTicks = _time.GetUtcNow().UtcTicks
            });
        }

        // 最多等 ReplaceWaitTimeout 让旧会话退出；超时后不再阻塞新连接，
        // 旧会话仍会继续完成自身拆除，只是不再阻止新连接被接受。
        var deadline = _time.GetUtcNow().AddMilliseconds(ReplaceWaitTimeoutMs);
        while (_time.GetUtcNow() < deadline)
        {
            lock (_sessionLock)
            {
                if (_sessions.Count == 0)
                {
                    return;
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(ReplacePollMs), _time, _lifetime.Token).ConfigureAwait(false);
        }
    }

    private const int ReplaceWaitTimeoutMs = 2000;
    private const int ReplacePollMs = 5;

    private async Task HandleAcceptedAsync(Socket accepted)
    {
        // 单活动连接模式：新连接到来即替换旧连接。
        // 必须在计数与会话入表之前完成替换，保证任一时刻最多只有一个活动会话。
        if (_channel.AcceptMode == ListenerSessionMode.Replace)
        {
            await ReplaceExistingSessionsAsync().ConfigureAwait(false);
        }

        var sessions = Interlocked.Increment(ref _activeSessions);
        // Replace 模式下并发数恒为 1，不会触发上限；Multi 模式按配置拒绝
        if (sessions > EffectiveMaxSessions)
        {
            Interlocked.Decrement(ref _activeSessions);
            RejectSession(accepted, "max-sessions");
            return;
        }

        if (_chaos.ShouldDropAfterAccept(_channel.ChannelId))
        {
            Interlocked.Decrement(ref _activeSessions);
            RejectSession(accepted, "chaos-accept-drop");
            return;
        }

        accepted.NoDelay = true;
        var epoch = Interlocked.Increment(ref _epoch);
        var connectionId = new ConnectionId(Interlocked.Increment(ref _connectionCounter));

        IProtocolStack protocol;
        try
        {
            var context = new ProtocolContext(_channel.ChannelId, ConnectionDirection.Server, _limits, _session.KindSettings);
            protocol = _kinds.CreateProtocol(_session.KindId, context);
        }
        catch (Exception ex)
        {
            Interlocked.Decrement(ref _activeSessions);
            RejectSession(accepted, "kind-factory:" + ex.GetType().Name);
            return;
        }

        Protocol.IPayloadCodec? codec = null;
        if (!string.IsNullOrEmpty(_session.CodecId))
        {
            var codecContext = new Protocol.PayloadCodecContext(
                _session.CodecId!,
                _channel.ChannelId,
                ConnectionDirection.Server,
                _limits,
                _session.CodecSettings);
            codec = _codecs.Create(_session.CodecId!, codecContext);
        }

        // 用命名实参：sessionId 与 channelId 同为 string?，位置写反不会报错。
        var ctx = new ConnectionContext(
            id: connectionId,
            epoch: epoch,
            socket: accepted,
            protocol: protocol,
            limits: _limits,
            time: _time,
            sessionId: _session.SessionId,
            channelId: _channel.ChannelId,
            direction: ConnectionDirection.Server,
            kindId: _session.KindId,
            codec: codec);

        var runner = new ChannelConnection(
            ctx,
            _emit,
            new FrozenHandshakeView(true, _session.Handshake.Timeout),
            new FrozenHeartbeatView(
                _session.Heartbeat.Enabled,
                _session.Heartbeat.Interval,
                _session.Heartbeat.Misses,
                _session.Heartbeat.Silent,
                _session.Heartbeat.ResponseTimeout),
            _lifetime.Token);

        lock (_sessionLock)
        {
            _sessions.Add(runner);
        }

        _emit(new SessionEvent
        {
            Kind = SessionEventKind.ConnectionAccepted,
            Direction = ConnectionDirection.Server,
            SessionId = _session.SessionId,
            ChannelId = _channel.ChannelId,
            ConnectionId = connectionId,
            Epoch = epoch,
            Generation = Generation,
            TimestampTicks = _time.GetUtcNow().UtcTicks
        });

        try
        {
            await runner.StartAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _emit(new SessionEvent
            {
                Kind = SessionEventKind.ProtocolFault,
                Direction = ConnectionDirection.Server,
                SessionId = _session.SessionId,
            ChannelId = _channel.ChannelId,
                ConnectionId = connectionId,
                Epoch = epoch,
                Detail = "session:" + ex.GetType().Name,
                TimestampTicks = _time.GetUtcNow().UtcTicks
            });
        }
        finally
        {
            runner.RequestStop(ChannelEndReason.ListenerStopped);
            runner.DrainPending("session-ended");
            ctx.CloseSocket();
            runner.ReleaseResources();
            lock (_sessionLock)
            {
                _sessions.Remove(runner);
            }

            Interlocked.Decrement(ref _activeSessions);
            _emit(new SessionEvent
            {
                Kind = SessionEventKind.ConnectionClosed,
                Direction = ConnectionDirection.Server,
                SessionId = _session.SessionId,
            ChannelId = _channel.ChannelId,
                ConnectionId = connectionId,
                Epoch = epoch,
                TimestampTicks = _time.GetUtcNow().UtcTicks
            });
        }
    }

    private void RejectSession(Socket socket, string reason)
    {
        _emit(new SessionEvent
        {
            Kind = SessionEventKind.ConnectionRejected,
            Direction = ConnectionDirection.Server,
            SessionId = _session.SessionId,
            ChannelId = _channel.ChannelId,
            Detail = reason,
            TimestampTicks = _time.GetUtcNow().UtcTicks
        });

        try
        {
            socket.Dispose();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
        {
            // 预期路径。
        }
    }

    /// <summary>取当前所有入站会话句柄，供应用读取设备上报。</summary>
    public InboundSessionHandle[] SnapshotHandles()
    {
        ChannelConnection[] runners;
        lock (_sessionLock)
        {
            runners = [.. _sessions];
        }

        var handles = new InboundSessionHandle[runners.Length];
        for (var i = 0; i < runners.Length; i++)
        {
            handles[i] = new InboundSessionHandle(runners[i]);
        }

        return handles;
    }

    /// <summary>取当前所有入站会话的快照，供测试与诊断读取。</summary>
    public ChannelConnection[] SnapshotSessions()
    {
        lock (_sessionLock)
        {
            return [.. _sessions];
        }
    }

    public async ValueTask StopAsync()
    {
        _stopping = true;
        try
        {
            _lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已释放。
        }

        try
        {
            _listener?.Dispose();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
        {
            // 预期路径。
        }

        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.WaitAsync(_limits.StopTimeout).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or AggregateException)
            {
                _emit(new SessionEvent
                {
                    Kind = SessionEventKind.CleanupTimeout,
                    Direction = ConnectionDirection.Server,
                    SessionId = _session.SessionId,
            ChannelId = _channel.ChannelId,
                    Detail = "accept-loop",
                    TimestampTicks = _time.GetUtcNow().UtcTicks
                });
            }
        }

        ChannelConnection[] pending;
        lock (_sessionLock)
        {
            pending = [.. _sessions];
        }

        foreach (var session in pending)
        {
            session.RequestStop(ChannelEndReason.ListenerStopped);
            session.Context.CloseSocket();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _lifetime.Dispose();
    }
}
