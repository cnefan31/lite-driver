using System.Net;
using System.Net.Sockets;
using System.Text;
using LiteDriver.Configuration;
using LiteDriver.Observability;
using LiteDriver.SampleHost;
using Xunit;

namespace LiteDriver.Tests;

/// <summary>
/// Session 模型的契约测试：通道方向自由组合、Session 之间完全独立、
/// 无全局端口仲裁、回调投递语义。
/// <para>
/// 这些是模型本身的承诺，与具体协议无关，故与 <see cref="LoopbackIntegrationTests"/>
/// 里的稳健性不变量分开。
/// </para>
/// </summary>
public sealed class SessionModelTests
{
    private static Session NewSession(ISessionObserver? observer = null, SessionMessageHandler? handler = null)
    {
        var catalog = new SessionCatalog()
            .RegisterKind("line-lp", static ctx => new LineDeviceKind(ctx))
            .UseObserver(observer ?? NullSessionObserver.Instance);

        if (handler is not null)
        {
            catalog.OnMessage(handler);
        }

        return catalog.Build();
    }

    /// <summary>一个只统计连接数的对端，用于验证客户端通道真的连上了。</summary>
    private sealed class CountingPeer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private Task? _loop;
        private int _connections;

        public CountingPeer() => _listener = new TcpListener(IPAddress.Loopback, 0);

        public int Port { get; private set; }

        public int Connections => Volatile.Read(ref _connections);

        public void Start()
        {
            _listener.Start(8);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptAsync);
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref _connections);
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            try
                            {
                                await Task.Delay(Timeout.Infinite, _cts.Token).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
                            {
                                // 停止路径。
                            }
                        }
                    });
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                // 停止路径。
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            if (_loop is not null)
            {
                try
                {
                    await _loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or AggregateException)
                {
                    // 停止超时属预期。
                }
            }

            _cts.Dispose();
        }
    }

    [Fact]
    public async Task Should_SupportClientOnlySession()
    {
        await using var peer = new CountingPeer();
        peer.Start();

        await using var session = NewSession();
        var start = await session.StartAsync(new SessionDescriptor
        {
            SessionId = "c-only",
            KindId = "line-lp",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "dial",
                    Direction = ChannelDirection.Client,
                    Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = peer.Port }],
                    Retry = new RetryOptions { InitialMs = 100, MaxMs = 500, Jitter = 0 }
                }
            ]
        });

        Assert.True(start.Succeeded, start.Describe());
        await session.WaitUntilReadyAsync("dial", TimeSpan.FromSeconds(10));

        Assert.Single(session.ChannelIds);
        Assert.Equal(LinkState.Ready, session.GetChannelState("dial"));
        Assert.Equal(1, peer.Connections);
        // 客户端通道不监听，没有绑定端口。
        Assert.Equal(0, session.GetBoundPort("dial"));
    }

    [Fact]
    public async Task Should_SupportServerOnlySession()
    {
        await using var session = NewSession();
        var start = await session.StartAsync(new SessionDescriptor
        {
            SessionId = "s-only",
            KindId = "line-lp",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "listen",
                    Direction = ChannelDirection.Server,
                    Host = "127.0.0.1",
                    Port = 0
                }
            ]
        });

        Assert.True(start.Succeeded, start.Describe());
        Assert.True(session.GetBoundPort("listen") > 0);
        Assert.Equal(0, session.GetConnectionCount("listen"));
    }

    [Fact]
    public async Task Should_SupportTwoClientChannelsInOneSession()
    {
        // 方向自由组合：同一 Session 内两条客户端通道，各自连不同对端。
        await using var peerA = new CountingPeer();
        peerA.Start();
        await using var peerB = new CountingPeer();
        peerB.Start();

        await using var session = NewSession();
        var start = await session.StartAsync(new SessionDescriptor
        {
            SessionId = "dual-client",
            KindId = "line-lp",
            DefaultWriteChannelId = "a",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "a",
                    Direction = ChannelDirection.Client,
                    Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = peerA.Port }],
                    Retry = new RetryOptions { InitialMs = 100, MaxMs = 500, Jitter = 0 }
                },
                new ChannelDescriptor
                {
                    ChannelId = "b",
                    Direction = ChannelDirection.Client,
                    Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = peerB.Port }],
                    Retry = new RetryOptions { InitialMs = 100, MaxMs = 500, Jitter = 0 }
                }
            ]
        });

        Assert.True(start.Succeeded, start.Describe());
        await session.WaitUntilReadyAsync("a", TimeSpan.FromSeconds(10));
        await session.WaitUntilReadyAsync("b", TimeSpan.FromSeconds(10));

        Assert.Equal(2, session.ChannelIds.Count);
        Assert.Equal("a", session.DefaultWriteChannelId);
        Assert.Equal(1, peerA.Connections);
        Assert.Equal(1, peerB.Connections);
    }

    [Fact]
    public async Task Should_SupportTwoServerChannelsInOneSession()
    {
        // 同一 Session 内两条服务端通道，各绑一个系统分配端口。
        await using var session = NewSession();
        var start = await session.StartAsync(new SessionDescriptor
        {
            SessionId = "dual-server",
            KindId = "line-lp",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "p1", Direction = ChannelDirection.Server, Host = "127.0.0.1", Port = 0
                },
                new ChannelDescriptor
                {
                    ChannelId = "p2", Direction = ChannelDirection.Server, Host = "127.0.0.1", Port = 0
                }
            ]
        });

        Assert.True(start.Succeeded, start.Describe());
        var port1 = session.GetBoundPort("p1");
        var port2 = session.GetBoundPort("p2");
        Assert.True(port1 > 0 && port2 > 0);
        Assert.NotEqual(port1, port2);
    }

    [Fact]
    public async Task Should_KeepSessionsIndependentWhenOneFails()
    {
        // 无全局仲裁的直接证据：一个 Session 绑定端口失败，不影响另一个正常服务。
        await using var occupied = new CountingPeer();
        occupied.Start();

        await using var healthy = NewSession();
        var healthyStart = await healthy.StartAsync(new SessionDescriptor
        {
            SessionId = "healthy",
            KindId = "line-lp",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "listen", Direction = ChannelDirection.Server, Host = "127.0.0.1", Port = 0
                }
            ]
        });
        Assert.True(healthyStart.Succeeded, healthyStart.Describe());
        var healthyPort = healthy.GetBoundPort("listen");
        Assert.True(healthyPort > 0);

        await using var broken = NewSession();
        var brokenStart = await broken.StartAsync(new SessionDescriptor
        {
            SessionId = "broken",
            KindId = "line-lp",
            Channels =
            [
                // 抢已被占用的端口，必然失败。
                new ChannelDescriptor
                {
                    ChannelId = "listen", Direction = ChannelDirection.Server,
                    Host = "127.0.0.1", Port = occupied.Port
                }
            ]
        });

        Assert.False(brokenStart.Succeeded);
        Assert.Contains(brokenStart.Issues, i => i.Code == "channel_bind_failed");
        Assert.Equal(RunState.Created, broken.State);

        // 失败的 Session 没有牵连健康的那个：端口仍可连、状态仍 Running。
        Assert.Equal(RunState.Running, healthy.State);
        using var probe = new TcpClient();
        await probe.ConnectAsync(IPAddress.Loopback, healthyPort).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(probe.Connected);
    }

    [Fact]
    public async Task Should_NotShareLimitsBetweenSessions()
    {
        // 每个 Session 自带一份上限：一个 Session 的帧长上限不影响另一个。
        await using var small = NewSession();
        var smallStart = await small.StartAsync(new SessionDescriptor
        {
            SessionId = "small",
            KindId = "line-lp",
            Limits = new SessionLimits { MaxFrameSize = 1024 },
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "listen", Direction = ChannelDirection.Server, Host = "127.0.0.1", Port = 0
                }
            ]
        });

        await using var large = NewSession();
        var largeStart = await large.StartAsync(new SessionDescriptor
        {
            SessionId = "large",
            KindId = "line-lp",
            Limits = new SessionLimits { MaxFrameSize = 1024 * 1024 },
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "listen", Direction = ChannelDirection.Server, Host = "127.0.0.1", Port = 0
                }
            ]
        });

        Assert.True(smallStart.Succeeded, smallStart.Describe());
        Assert.True(largeStart.Succeeded, largeStart.Describe());
        Assert.Equal(1024, small.Limits.MaxFrameSize);
        Assert.Equal(1024 * 1024, large.Limits.MaxFrameSize);
    }

    [Fact]
    public async Task Should_DeliverInboundMessagesToHandlerWithChannelId()
    {
        // 回调模型：消息推给业务，并标明来源通道。
        var received = new TaskCompletionSource<(string ChannelId, string Text)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        await using var session = NewSession(handler: (message, ct) =>
        {
            received.TrySetResult((message.ChannelId, Encoding.ASCII.GetString(message.Payload.Span[2..])));
            return ValueTask.CompletedTask;
        });

        await session.StartAsync(new SessionDescriptor
        {
            SessionId = "cb",
            KindId = "line-lp",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "report", Direction = ChannelDirection.Server, Host = "127.0.0.1", Port = 0
                }
            ]
        });

        var port = session.GetBoundPort("report");
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);

        // 等连接登记后再写，避免数据早于会话上下文到达。
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && session.GetConnectionCount("report") == 0)
        {
            await Task.Delay(20);
        }

        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 0, 4, (byte)'P', (byte)'I', (byte)'N', (byte)'G' });
        await stream.FlushAsync();

        var result = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("report", result.ChannelId);
        Assert.Equal("PING", result.Text);
    }

    [Fact]
    public async Task Should_ReplyOnTheConnectionThatDeliveredTheMessage()
    {
        // SessionReply 必须回写到「收到消息的那条连接」，业务不必自己找连接。
        await using var session = NewSession(handler: async (message, ct) =>
            await message.Reply.SendFrameAsync("PONG"u8.ToArray(), ct));

        await session.StartAsync(new SessionDescriptor
        {
            SessionId = "reply",
            KindId = "line-lp",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "report", Direction = ChannelDirection.Server, Host = "127.0.0.1", Port = 0
                }
            ]
        });

        var port = session.GetBoundPort("report");
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && session.GetConnectionCount("report") == 0)
        {
            await Task.Delay(20);
        }

        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 0, 4, (byte)'P', (byte)'I', (byte)'N', (byte)'G' });
        await stream.FlushAsync();

        // 对端应收到服务端回写的 PONG。
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var header = new byte[2];
        await stream.ReadExactlyAsync(header, cts.Token);
        var length = (header[0] << 8) | header[1];
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cts.Token);
        Assert.Equal("PONG", Encoding.ASCII.GetString(payload));
    }

    [Fact]
    public async Task Should_KeepOneSessionHealthyWhenAnotherStops()
    {
        await using var peerA = new CountingPeer();
        peerA.Start();
        await using var peerB = new CountingPeer();
        peerB.Start();

        var sessionA = NewSession();
        var sessionB = NewSession();

        await sessionA.StartAsync(new SessionDescriptor
        {
            SessionId = "a",
            KindId = "line-lp",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "dial", Direction = ChannelDirection.Client,
                    Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = peerA.Port }],
                    Retry = new RetryOptions { InitialMs = 100, MaxMs = 500, Jitter = 0 }
                }
            ]
        });
        await sessionB.StartAsync(new SessionDescriptor
        {
            SessionId = "b",
            KindId = "line-lp",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "dial", Direction = ChannelDirection.Client,
                    Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = peerB.Port }],
                    Retry = new RetryOptions { InitialMs = 100, MaxMs = 500, Jitter = 0 }
                }
            ]
        });

        await sessionA.WaitUntilReadyAsync("dial", TimeSpan.FromSeconds(10));
        await sessionB.WaitUntilReadyAsync("dial", TimeSpan.FromSeconds(10));

        // 停掉 A，B 必须完全不受影响。
        await sessionA.DisposeAsync();
        await Task.Delay(300);

        Assert.Equal(RunState.Running, sessionB.State);
        Assert.Equal(LinkState.Ready, sessionB.GetChannelState("dial"));
        Assert.Equal(1, peerB.Connections);

        await sessionB.DisposeAsync();
    }

    [Fact]
    public async Task Should_ReleaseClientChannelsWhenServerBindFails()
    {
        // 绑定失败时两条通道都要释放。客户端通道此时已创建（持有 CancellationTokenSource）
        // 但尚未 Start()，漏掉不会立刻表现为连接泄漏，却会留下未释放的 CTS；
        // 本用例锁定「失败后不残留任何已登记通道、也不继续拨号」这一可观察行为。
        await using var occupied = new CountingPeer();
        occupied.Start();
        await using var peer = new CountingPeer();
        peer.Start();

        await using var session = NewSession();
        var start = await session.StartAsync(new SessionDescriptor
        {
            SessionId = "mixed-fail",
            KindId = "line-lp",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "dial",
                    Direction = ChannelDirection.Client,
                    Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = peer.Port }],
                    Retry = new RetryOptions { InitialMs = 100, MaxMs = 500, Jitter = 0 }
                },
                new ChannelDescriptor
                {
                    ChannelId = "listen",
                    Direction = ChannelDirection.Server,
                    Host = "127.0.0.1",
                    Port = occupied.Port
                }
            ]
        });

        Assert.False(start.Succeeded);
        Assert.Contains(start.Issues, i => i.Code == "channel_bind_failed");
        Assert.Equal(RunState.Created, session.State);

        // 客户端通道不应残留：既没登记，也不该继续拨号。
        Assert.Empty(session.ChannelIds);
        Assert.Equal(LinkState.Stopped, session.GetChannelState("dial"));

        var dialCount = peer.Connections;
        await Task.Delay(600);
        Assert.Equal(dialCount, peer.Connections);
    }

    [Fact]
    public async Task Should_KeepDeliveringAfterHandlerThrows()
    {
        // 文档承诺：回调抛异常记为 ObserverFault，不拆链、不影响后续消息。
        // 若实现让异常冒到读泵外，该连接后续帧会全部丢失。
        var delivered = new List<string>();
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var metrics = new SessionMetrics();

        var catalog = new SessionCatalog()
            .RegisterKind("line-lp", static ctx => new LineDeviceKind(ctx))
            .UseObserver(metrics)
            .OnMessage((message, ct) =>
            {
                var text = Encoding.ASCII.GetString(message.Payload.Span[2..]);

                lock (delivered)
                {
                    delivered.Add(text);
                    if (delivered.Count >= 2)
                    {
                        both.TrySetResult();
                    }
                }

                // 第一条就抛异常，第二条仍必须被投递。
                if (text == "FIRST")
                {
                    throw new InvalidOperationException("handler boom");
                }

                return ValueTask.CompletedTask;
            });

        await using var session = catalog.Build();
        await session.StartAsync(new SessionDescriptor
        {
            SessionId = "handler-throw",
            KindId = "line-lp",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "report", Direction = ChannelDirection.Server, Host = "127.0.0.1", Port = 0
                }
            ]
        });

        var port = session.GetBoundPort("report");
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && session.GetConnectionCount("report") == 0)
        {
            await Task.Delay(20);
        }

        var stream = client.GetStream();
        var first = new byte[] { 0, 5, (byte)'F', (byte)'I', (byte)'R', (byte)'S', (byte)'T' };
        var second = new byte[] { 0, 6, (byte)'S', (byte)'E', (byte)'C', (byte)'O', (byte)'N', (byte)'D' };
        await stream.WriteAsync(first);
        await stream.FlushAsync();

        // 两条帧之间留出间隔：若实现让回调异常终止读泵，
        // 第二条就不会被投递，本用例才能真实暴露该缺陷。
        await Task.Delay(150);
        await stream.WriteAsync(second);
        await stream.FlushAsync();

        // 第二条必须送达：不能因为第一条抛异常就丢掉整条连接的读泵。
        await both.Task.WaitAsync(TimeSpan.FromSeconds(10));

        lock (delivered)
        {
            Assert.Equal(["FIRST", "SECOND"], delivered.ToArray());
        }

        // 异常应被记为 ObserverFault，而不是静默吞掉。
        Assert.True(metrics.CountOf(SessionEventKind.ObserverFault) >= 1, "回调异常应记 ObserverFault");
    }

    [Fact]
    public async Task Should_RejectPullApisWhenCallbackConfigured()
    {
        // 回调与拉取争抢同一队列会导致静默丢消息，必须显式拒绝而不是让业务踩坑。
        await using var session = NewSession(handler: static (_, _) => ValueTask.CompletedTask);

        await session.StartAsync(new SessionDescriptor
        {
            SessionId = "mix",
            KindId = "line-lp",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "report", Direction = ChannelDirection.Server, Host = "127.0.0.1", Port = 0
                }
            ]
        });

        var pull = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await session.ReceiveAsync("report", TimeSpan.FromMilliseconds(50)));
        Assert.Contains("OnMessage", pull.Message);

        var handles = Assert.Throws<InvalidOperationException>(
            () => session.GetInboundSessions("report"));
        Assert.Contains("OnMessage", handles.Message);
    }

    [Fact]
    public async Task Should_AllowPullApisWithoutCallback()
    {
        // 未配置回调时，拉取路径必须正常工作。
        await using var session = NewSession();

        await session.StartAsync(new SessionDescriptor
        {
            SessionId = "pull",
            KindId = "line-lp",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "report", Direction = ChannelDirection.Server, Host = "127.0.0.1", Port = 0
                }
            ]
        });

        var port = session.GetBoundPort("report");
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && session.GetConnectionCount("report") == 0)
        {
            await Task.Delay(20);
        }

        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 0, 4, (byte)'P', (byte)'I', (byte)'N', (byte)'G' });
        await stream.FlushAsync();

        using var frame = await session.ReceiveAsync("report", TimeSpan.FromSeconds(10));
        Assert.NotNull(frame);
        Assert.Equal("PING", Encoding.ASCII.GetString(frame!.Payload.Span[2..]));
        Assert.Single(session.GetInboundSessions("report"));
    }

    [Fact]
    public async Task Should_BroadcastToActiveConnectionsOnServerChannel()
    {
        // 服务端通道也要可写：收到上报后回写是同一条连接的常见需求。
        await using var session = NewSession();

        await session.StartAsync(new SessionDescriptor
        {
            SessionId = "srv-write",
            KindId = "line-lp",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "report", Direction = ChannelDirection.Server, Host = "127.0.0.1", Port = 0
                }
            ]
        });

        var port = session.GetBoundPort("report");
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && session.GetConnectionCount("report") == 0)
        {
            await Task.Delay(20);
        }

        // 服务端通道写入应广播到活动连接。
        var sent = await session.SendFrameAsync("report", "PONG"u8.ToArray());
        Assert.True(sent.Written, sent.ErrorCode);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stream = client.GetStream();
        var header = new byte[2];
        await stream.ReadExactlyAsync(header, cts.Token);
        var length = (header[0] << 8) | header[1];
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cts.Token);
        Assert.Equal("PONG", Encoding.ASCII.GetString(payload));
    }

    [Fact]
    public async Task Should_ReportNoActiveConnectionWhenServerChannelIdle()
    {
        // 没有活动连接时应给出明确错误码，而不是静默成功或抛异常。
        await using var session = NewSession();

        await session.StartAsync(new SessionDescriptor
        {
            SessionId = "srv-idle",
            KindId = "line-lp",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "report", Direction = ChannelDirection.Server, Host = "127.0.0.1", Port = 0
                }
            ]
        });

        var sent = await session.SendFrameAsync("report", "X"u8.ToArray());
        Assert.False(sent.Written);
        Assert.Equal("no-active-connection", sent.ErrorCode);
    }

    [Fact]
    public async Task Should_DeliverClientChannelFramesToHandler()
    {
        // 客户端通道也会收到对端主动推送的帧（不是所有协议都是纯问答），
        // 这类帧必须同样投递给回调，并带上正确的来源通道标识。
        var received = new TaskCompletionSource<(string ChannelId, string Text)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        // 假设备：接受连接后主动发一帧。
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(4);
        var peerPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            await Task.Delay(600);   // 等客户端进入 Ready
            var payload = Encoding.ASCII.GetBytes("PUSH");
            var frame = new byte[2 + payload.Length];
            frame[0] = (byte)(payload.Length >> 8);
            frame[1] = (byte)payload.Length;
            payload.CopyTo(frame, 2);
            await stream.WriteAsync(frame);
            await stream.FlushAsync();
            await Task.Delay(2500);
        });

        try
        {
            await using var session = NewSession(handler: (message, ct) =>
            {
                received.TrySetResult((message.ChannelId, Encoding.ASCII.GetString(message.Payload.Span[2..])));
                return ValueTask.CompletedTask;
            });

            await session.StartAsync(new SessionDescriptor
            {
                SessionId = "cli",
                KindId = "line-lp",
                Channels =
                [
                    new ChannelDescriptor
                    {
                        ChannelId = "dial",
                        Direction = ChannelDirection.Client,
                        Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = peerPort }],
                        Retry = new RetryOptions { InitialMs = 100, MaxMs = 500, Jitter = 0 }
                    }
                ]
            });

            await session.WaitUntilReadyAsync("dial", TimeSpan.FromSeconds(10));

            var result = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("PUSH", result.Text);
            // 关键：客户端连接也必须带上通道标识，否则按通道回写会失败。
            Assert.Equal("dial", result.ChannelId);
        }
        finally
        {
            listener.Stop();
            await peer.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Should_WriteBackOnClientChannelFromHandler()
    {
        // 闭环：客户端通道收到帧后，用同一 ChannelId 回写必须成功。
        var peerGot = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(4);
        var peerPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            await Task.Delay(600);
            var payload = Encoding.ASCII.GetBytes("PING");
            var frame = new byte[2 + payload.Length];
            frame[0] = (byte)(payload.Length >> 8);
            frame[1] = (byte)payload.Length;
            payload.CopyTo(frame, 2);
            await stream.WriteAsync(frame);
            await stream.FlushAsync();

            // 读回写
            var header = new byte[2];
            await stream.ReadExactlyAsync(header);
            var length = (header[0] << 8) | header[1];
            var body = new byte[length];
            await stream.ReadExactlyAsync(body);
            peerGot.TrySetResult(Encoding.ASCII.GetString(body));
        });

        Session? holder = null;
        try
        {
            await using var session = NewSession(handler: async (message, ct) =>
            {
                var target = holder;
                if (target is not null)
                {
                    await target.SendFrameAsync(message.ChannelId, message.Payload, ct);
                }
            });
            holder = session;

            await session.StartAsync(new SessionDescriptor
            {
                SessionId = "cli",
                KindId = "line-lp",
                Channels =
                [
                    new ChannelDescriptor
                    {
                        ChannelId = "dial",
                        Direction = ChannelDirection.Client,
                        Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = peerPort }],
                        Retry = new RetryOptions { InitialMs = 100, MaxMs = 500, Jitter = 0 }
                    }
                ]
            });

            await session.WaitUntilReadyAsync("dial", TimeSpan.FromSeconds(10));

            // 回写的是原始载荷，经 line-lp 组帧后对端读到「2 字节长度前缀 + PING」。
            var wire = await peerGot.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.EndsWith("PING", wire);
        }
        finally
        {
            listener.Stop();
            await peer.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Should_CarrySessionIdOnServerChannelEvents()
    {
        // 服务端通道的事件与连接上下文都要带 SessionId，
        // 否则观测侧无法区分「哪个会话的哪个通道」。
        var seen = new List<SessionEvent>();
        var observer = new DelegateSessionObserver(e => { lock (seen) { seen.Add(e); } });

        var catalog = new SessionCatalog()
            .RegisterKind("line-lp", static ctx => new LineDeviceKind(ctx))
            .UseObserver(observer);

        await using var session = catalog.Build();
        await session.StartAsync(new SessionDescriptor
        {
            SessionId = "sess-srv",
            KindId = "line-lp",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "listen", Direction = ChannelDirection.Server, Host = "127.0.0.1", Port = 0
                }
            ]
        });

        var port = session.GetBoundPort("listen");
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && session.GetConnectionCount("listen") == 0)
        {
            await Task.Delay(20);
        }

        lock (seen)
        {
            var accepted = seen.FirstOrDefault(e => e.Kind == SessionEventKind.ConnectionAccepted);
            Assert.Equal("sess-srv", accepted.SessionId);
            Assert.Equal("listen", accepted.ChannelId);
        }
    }

    [Fact]
    public async Task Should_StartAllAndIsolateBindingFailure()
    {
        // SessionSet 的语义：每个描述一个独立 Session，
        // 一个绑定失败不影响其余，报告要如实区分成功与失败。
        var occupied = new CountingPeer();
        occupied.Start();

        var catalog = new SessionCatalog()
            .RegisterKind("line-lp", static ctx => new LineDeviceKind(ctx))
            .UseObserver(NullSessionObserver.Instance);

        await using var set = catalog.BuildSet();
        var report = await set.StartAllAsync(
        [
            new SessionDescriptor
            {
                SessionId = "good", KindId = "line-lp",
                Channels =
                [
                    new ChannelDescriptor
                    {
                        ChannelId = "listen", Direction = ChannelDirection.Server,
                        Host = "127.0.0.1", Port = 0
                    }
                ]
            },
            new SessionDescriptor
            {
                SessionId = "bad", KindId = "line-lp",
                Channels =
                [
                    new ChannelDescriptor
                    {
                        ChannelId = "listen", Direction = ChannelDirection.Server,
                        Host = "127.0.0.1", Port = occupied.Port
                    }
                ]
            }
        ]);

        Assert.False(report.AllSucceeded);
        Assert.Equal(["good"], report.Started.ToArray());
        Assert.Single(report.Failed);
        Assert.Equal("bad", report.Failed[0].SessionId);
        Assert.Contains(report.Failed[0].Issues, i => i.Code == "channel_bind_failed");

        // 健康的那个照常在监听，且端口真实可用。
        Assert.True(set.TryGet("good", out var good));
        var port = good.GetBoundPort("listen");
        Assert.True(port > 0);

        using var probe = new TcpClient();
        await probe.ConnectAsync(IPAddress.Loopback, port).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(probe.Connected);

        // 失败的那个不应残留在集合里。
        Assert.False(set.TryGet("bad", out _));
    }

    [Fact]
    public async Task Should_KeepDeliveringClientFramesAfterReconnect()
    {
        // 客户端通道断线重连后，分发泵必须跟到「新连接」上继续投递；
        // 否则重连一次就静默失去入站能力。
        var deliveries = new List<string>();
        var second = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(8);
        var peerPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        var peer = Task.Run(async () =>
        {
            // 第一次连接：立刻断开，逼客户端重连。
            using (var first = await listener.AcceptTcpClientAsync())
            {
            }

            // 第二次连接：正常推一帧。
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            await Task.Delay(500);
            var payload = Encoding.ASCII.GetBytes("AFTER");
            var frame = new byte[2 + payload.Length];
            frame[0] = (byte)(payload.Length >> 8);
            frame[1] = (byte)payload.Length;
            payload.CopyTo(frame, 2);
            await stream.WriteAsync(frame);
            await stream.FlushAsync();
            await Task.Delay(1500);
        });

        try
        {
            await using var session = NewSession(handler: (message, ct) =>
            {
                var text = Encoding.ASCII.GetString(message.Payload.Span[2..]);
                lock (deliveries)
                {
                    deliveries.Add(text);
                }

                if (text == "AFTER")
                {
                    second.TrySetResult(true);
                }

                return ValueTask.CompletedTask;
            });

            await session.StartAsync(new SessionDescriptor
            {
                SessionId = "cli",
                KindId = "line-lp",
                Channels =
                [
                    new ChannelDescriptor
                    {
                        ChannelId = "dial",
                        Direction = ChannelDirection.Client,
                        Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = peerPort }],
                        Retry = new RetryOptions { InitialMs = 100, MaxMs = 300, Jitter = 0 }
                    }
                ]
            });

            await session.WaitUntilReadyAsync("dial", TimeSpan.FromSeconds(15));

            // 重连后收到的帧必须仍然投递。
            await second.Task.WaitAsync(TimeSpan.FromSeconds(15));
            lock (deliveries)
            {
                Assert.Contains("AFTER", deliveries);
            }
        }
        finally
        {
            listener.Stop();
            await peer.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
