using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LiteDriver.Configuration;
using LiteDriver.Observability;
using LiteDriver.Protocol;
using LiteDriver.SampleHost;
using Xunit;

namespace LiteDriver.Tests;

/// <summary>
/// 环回集成测试：真实 socket、真实线程、真实重连。覆盖最关键的稳健性不变量。
/// <para>
/// 以一个 <see cref="Session"/> 为被测单位：它内部持有协议栈与通道，
/// 自己维护 TCP 连接，Session 之间互不影响。
/// </para>
/// </summary>
public sealed class LoopbackIntegrationTests
{
    private const string ConnChannel = "conn";
    private const string ListenChannel = "listen";

    private static Session NewSession(ISessionObserver? observer = null) =>
        new SessionCatalog()
            // 必须使用真实 context：帧长上限来自 SessionLimits，传 default 会让解码器拒绝一切帧。
            .RegisterKind("line-lp", static ctx => new LineDeviceKind(ctx))
            .RegisterKind("line-hb", static ctx => new LineHeartbeatKind(ctx))
            // 只有心跳、无握手的种类，用于单独验证心跳判死路径。
            .RegisterKind("probe-only", static _ => new ProbeOnlyKind())
            .UseObserver(observer ?? NullSessionObserver.Instance)
            .Build();

    /// <summary>单客户端通道的会话描述。</summary>
    private static SessionDescriptor SessionFor(int port, bool heartbeat = false) => new()
    {
        SessionId = "dev",
        KindId = "line-lp",
        Heartbeat = new HeartbeatOptions { Enabled = heartbeat, IntervalMs = 200, Misses = 3, SilentMs = 2000 },
        Channels =
        [
            new ChannelDescriptor
            {
                ChannelId = ConnChannel,
                Direction = ChannelDirection.Client,
                Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = port }],
                Retry = new RetryOptions { InitialMs = 100, MaxMs = 1000, Jitter = 0, ConnectTimeoutMs = 2000 }
            }
        ]
    };

    /// <summary>单服务端通道的会话描述。</summary>
    private static SessionDescriptor ListenerFor(
        int port = 0,
        ListenerSessionMode mode = ListenerSessionMode.Replace,
        int maxConnections = 64,
        string kindId = "line-lp") => new()
        {
            SessionId = "gw",
            KindId = kindId,
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = ListenChannel,
                    Direction = ChannelDirection.Server,
                    Host = "127.0.0.1",
                    Port = port,
                    AcceptMode = mode,
                    MaxConnections = maxConnections
                }
            ]
        };

    [Fact]
    public async Task Should_ConnectExchangeAndReportExecuted()
    {
        await using var fake = new FakeDeviceServer();
        fake.Start();
        await using var session = NewSession();

        var start = await session.StartAsync(SessionFor(fake.Port));

        Assert.True(start.Succeeded, start.Describe());
        await session.WaitUntilReadyAsync(ConnChannel, TimeSpan.FromSeconds(10));

        using var result = await session.ExchangeAsync("PING"u8.ToArray(), TimeSpan.FromSeconds(5));

        Assert.Equal(CommandDisposition.Executed, result.Disposition);
        // 帧含 2 字节长度前缀，载荷从第 3 字节起。
        Assert.Equal("PONG", Encoding.ASCII.GetString(result.Response.Span[2..]));
        Assert.True(result.Epoch > 0);
    }

    [Fact]
    public async Task Should_ReconnectAfterRemoteDropAndUseNewEpoch()
    {
        await using var fake = new FakeDeviceServer();
        fake.Start();
        await using var session = NewSession();

        await session.StartAsync(SessionFor(fake.Port));
        await session.WaitUntilReadyAsync(ConnChannel, TimeSpan.FromSeconds(10));

        var firstEpoch = session.GetChannelEpoch(ConnChannel);
        var beforeConnections = fake.TotalConnections;

        // 让对端主动断开。
        await session.SendFrameAsync(ConnChannel, "#drop"u8.ToArray());

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (session.GetChannelState(ConnChannel) == LinkState.Ready && fake.TotalConnections > beforeConnections)
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.Equal(LinkState.Ready, session.GetChannelState(ConnChannel));
        Assert.True(fake.TotalConnections > beforeConnections, "应建立新连接");
        var epoch = session.GetChannelEpoch(ConnChannel);
        Assert.True(epoch > firstEpoch, $"新 epoch 应增大，实际 {epoch} vs {firstEpoch}");

        // 新连接上仍能正常交换。
        using var result = await session.ExchangeAsync("PING"u8.ToArray(), TimeSpan.FromSeconds(5));
        Assert.Equal(CommandDisposition.Executed, result.Disposition);
    }

    [Fact]
    public async Task Should_ReportNotSentWhenDeviceNeverComesUp()
    {
        // 取一个几乎不可能有服务在听的端口。
        var deadPort = GetFreePort();
        await using var session = NewSession();

        var start = await session.StartAsync(SessionFor(deadPort));

        // 关键不变量：启动不被无限重连阻塞，及时返回成功（配置合法）但通道未就绪。
        Assert.True(start.Succeeded, start.Describe());
        Assert.NotEqual(LinkState.Ready, session.GetChannelState(ConnChannel));

        using var result = await session.ExchangeAsync("PING"u8.ToArray());
        Assert.Equal(CommandDisposition.NotSent, result.Disposition);
        Assert.Equal("not-ready", result.ErrorCode);
    }

    [Fact]
    public async Task Should_NotAutoReplayWriteWhenLinkDropsMidExchange()
    {
        await using var fake = new FakeDeviceServer();
        fake.Start();
        await using var session = NewSession();

        await session.StartAsync(SessionFor(fake.Port));
        await session.WaitUntilReadyAsync(ConnChannel, TimeSpan.FromSeconds(10));

        var commandsBefore = fake.TotalCommands;

        // #drop 会让对端直接关闭连接且不回包，交换必然拿不到响应。
        using var result = await session.ExchangeAsync("#drop"u8.ToArray(), TimeSpan.FromSeconds(3));

        Assert.Equal(CommandDisposition.SentOutcomeUnknown, result.Disposition);

        // 等待重连完成，确认库没有自动重发那条写命令。
        await session.WaitUntilReadyAsync(ConnChannel, TimeSpan.FromSeconds(15));
        await Task.Delay(500);

        // 对端只收到过 #drop 这一条：重连后没有把它再发一遍。
        Assert.Equal(commandsBefore + 1, fake.TotalCommands);
    }

    [Fact]
    public async Task Start_ShouldFailWithoutResidueWhenServerPortIsBusy()
    {
        await using var fake = new FakeDeviceServer();
        fake.Start();
        await using var session = NewSession();

        // 用 fake 已占用的端口做监听，必然绑定失败。
        var start = await session.StartAsync(new SessionDescriptor
        {
            SessionId = "mixed",
            KindId = "line-lp",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = ConnChannel,
                    Direction = ChannelDirection.Client,
                    Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = fake.Port }]
                },
                new ChannelDescriptor
                {
                    ChannelId = ListenChannel,
                    Direction = ChannelDirection.Server,
                    Host = "127.0.0.1",
                    Port = fake.Port
                }
            ]
        });

        Assert.False(start.Succeeded);
        Assert.Contains(start.Issues, i => i.Code == "channel_bind_failed");
        // 失败后回到 Created，不留下半可用状态。
        Assert.Equal(RunState.Created, session.State);
    }

    [Fact]
    public async Task Start_ShouldRejectInvalidConfigAndStayCreated()
    {
        await using var session = NewSession();

        var bad = await session.StartAsync(new SessionDescriptor
        {
            SessionId = "dev",
            KindId = "unknown-kind",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = ConnChannel,
                    Direction = ChannelDirection.Client,
                    Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = 502 }]
                }
            ]
        });

        Assert.False(bad.Succeeded);
        Assert.Contains(bad.Issues, i => i.Code == "kind_unknown");
        Assert.Equal(RunState.Created, session.State);
        Assert.Empty(session.ChannelIds);
    }

    [Fact]
    public async Task Reapply_ShouldRebuildAndKeepServingAfterRestart()
    {
        await using var fake = new FakeDeviceServer();
        fake.Start();
        await using var session = NewSession();

        await session.StartAsync(SessionFor(fake.Port));
        await session.WaitUntilReadyAsync(ConnChannel, TimeSpan.FromSeconds(10));

        // 停掉再起一次，验证同一 Session 可复用且链路重新就绪。
        await session.StopAsync();
        Assert.Equal(RunState.Stopped, session.State);

        var again = await session.StartAsync(SessionFor(fake.Port));
        Assert.True(again.Succeeded, again.Describe());
        await session.WaitUntilReadyAsync(ConnChannel, TimeSpan.FromSeconds(10));

        using var result = await session.ExchangeAsync("PING"u8.ToArray(), TimeSpan.FromSeconds(5));
        Assert.Equal(CommandDisposition.Executed, result.Disposition);
    }

    [Fact]
    public async Task Listener_DefaultReplaceMode_NewConnectionReplacesOld()
    {
        await using var session = NewSession();

        // 默认 AcceptMode = Replace：不设 MaxConnections 也应只保留一条连接。
        await session.StartAsync(ListenerFor());

        var port = session.GetBoundPort(ListenChannel);
        Assert.True(port > 0);

        using var first = new TcpClient();
        await first.ConnectAsync(IPAddress.Loopback, port);
        var firstId = await WaitFirstSessionAsync(session, ListenChannel);

        using var second = new TcpClient();
        await second.ConnectAsync(IPAddress.Loopback, port);

        // 新连接应当把旧连接顶掉：连接数恒为 1，且换成新的 ConnectionId。
        var deadline = DateTime.UtcNow.AddSeconds(10);
        ConnectionId replacedId = default;
        while (DateTime.UtcNow < deadline)
        {
            var sessions = session.GetInboundSessions(ListenChannel);
            if (sessions.Count == 1 && sessions[0].ConnectionId != firstId)
            {
                replacedId = sessions[0].ConnectionId;
                break;
            }

            await Task.Delay(50);
        }

        Assert.NotEqual(default, replacedId);
        Assert.Single(session.GetInboundSessions(ListenChannel));

        // 旧连接应被服务端关闭：对端读到 EOF。
        var stream = first.GetStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buffer = new byte[16];
        var read = await stream.ReadAsync(buffer, cts.Token);
        Assert.Equal(0, read);
    }

    [Fact]
    public async Task Listener_MultiMode_ShouldKeepConnectionsConcurrently()
    {
        await using var session = NewSession();

        await session.StartAsync(ListenerFor(mode: ListenerSessionMode.Multi, maxConnections: 4));

        var port = session.GetBoundPort(ListenChannel);
        Assert.True(port > 0);

        using var a = new TcpClient();
        await a.ConnectAsync(IPAddress.Loopback, port);
        await WaitSessionCountAsync(session, ListenChannel, 1);

        using var b = new TcpClient();
        await b.ConnectAsync(IPAddress.Loopback, port);

        await WaitSessionCountAsync(session, ListenChannel, 2);
        Assert.Equal(2, session.GetInboundSessions(ListenChannel).Count);
    }

    private static async Task<ConnectionId> WaitFirstSessionAsync(Session session, string channelId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var sessions = session.GetInboundSessions(channelId);
            if (sessions.Count > 0)
            {
                return sessions[0].ConnectionId;
            }

            await Task.Delay(50);
        }

        return default;
    }

    private static async Task WaitSessionCountAsync(Session session, string channelId, int expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (session.GetInboundSessions(channelId).Count >= expected)
            {
                return;
            }

            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task ServerChannel_ShouldAcceptConnectionAndDeliverFrames()
    {
        await using var session = NewSession();

        await session.StartAsync(ListenerFor(maxConnections: 4));

        var port = session.GetBoundPort(ListenChannel);
        Assert.True(port > 0, "系统应分配一个真实端口");

        // 对端连入并发送一帧。
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 0, 4, (byte)'P', (byte)'I', (byte)'N', (byte)'G' });
        await stream.FlushAsync();

        // 应用侧应能通过句柄拿到这一帧（入站会话只投递，不自动应答）。
        var handle = await WaitFirstSessionHandleAsync(session, ListenChannel);
        Assert.True(handle.IsValid, "应出现一个入站连接");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var frame = await handle.ReceiveAsync(cts.Token);
        Assert.NotNull(frame);
        // 载荷含 2 字节长度前缀，正文为 PING。
        Assert.Equal("PING", Encoding.ASCII.GetString(frame!.Payload.Span[2..]));

        // 应用可以回写，对端应收到。
        await handle.SendFrameAsync("PONG"u8.ToArray(), cts.Token);

        var header = new byte[2];
        await stream.ReadExactlyAsync(header, cts.Token);
        var length = BinaryPrimitives.ReadUInt16BigEndian(header);
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cts.Token);
        Assert.Equal("PONG", Encoding.ASCII.GetString(payload));
    }

    private static async Task<InboundSessionHandle> WaitFirstSessionHandleAsync(Session session, string channelId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var sessions = session.GetInboundSessions(channelId);
            if (sessions.Count > 0)
            {
                return sessions[0];
            }

            await Task.Delay(50);
        }

        return default;
    }

    [Fact]
    public async Task Stop_ShouldCloseServerPort()
    {
        var session = NewSession();

        await session.StartAsync(ListenerFor());
        var port = session.GetBoundPort(ListenChannel);
        Assert.True(port > 0);

        await session.StopAsync();

        // 端口应不可再连接。
        var refused = false;
        try
        {
            using var probe = new TcpClient();
            await probe.ConnectAsync(IPAddress.Loopback, port).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException)
        {
            refused = true;
        }

        Assert.True(refused, "停止会话后端口应不可连接");
        await session.DisposeAsync();
    }

    [Fact]
    public async Task Stop_ShouldBeIdempotentAndLeaveNoReconnect()
    {
        await using var fake = new FakeDeviceServer();
        fake.Start();
        var session = NewSession();

        await session.StartAsync(SessionFor(fake.Port));
        await session.WaitUntilReadyAsync(ConnChannel, TimeSpan.FromSeconds(10));

        await session.StopAsync();
        var connectionsAfterStop = fake.TotalConnections;

        // 再停一次不应抛异常。
        await session.StopAsync();
        await Task.Delay(700);

        Assert.Equal(RunState.Stopped, session.State);
        Assert.Equal(connectionsAfterStop, fake.TotalConnections);
        await session.DisposeAsync();
    }

    [Fact]
    public async Task Heartbeat_ShouldDetectSilentPeer()
    {
        // 一个只接受连接、永不回包的"死设备"。
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepted = new List<TcpClient>();

        var acceptLoop = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync();
                    lock (accepted)
                    {
                        accepted.Add(client);
                    }
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // 停止路径。
            }
        });

        try
        {
            await using var session = NewSession();

            // 必须用 probe-only：它是唯一真正实现 IHeartbeatPolicy 的种类。
            // 用无心跳实现的种类会让心跳静默不生效，测不出判死路径。
            await session.StartAsync(new SessionDescriptor
            {
                SessionId = "silent",
                KindId = "probe-only",
                Heartbeat = new HeartbeatOptions
                {
                    Enabled = true,
                    IntervalMs = 200,
                    Misses = 4,
                    SilentMs = 0,
                    ResponseTimeoutMs = 200
                },
                Channels =
                [
                    new ChannelDescriptor
                    {
                        ChannelId = ConnChannel,
                        Direction = ChannelDirection.Client,
                        Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = port }],
                        Retry = new RetryOptions { InitialMs = 100, MaxMs = 500, Jitter = 0 }
                    }
                ]
            });

            await session.WaitUntilReadyAsync(ConnChannel, TimeSpan.FromSeconds(10));

            // 心跳连续未回应后应被判死并进入重连，不再是 Ready。
            var sawNonReady = false;
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                var state = session.GetChannelState(ConnChannel);
                if (state is LinkState.Retrying or LinkState.Connecting or LinkState.Handshaking
                    or LinkState.Resolving)
                {
                    sawNonReady = true;
                    break;
                }

                await Task.Delay(100);
            }

            Assert.True(sawNonReady, "心跳超时应导致链路离开 Ready 并重连");

            int connectionCount;
            lock (accepted)
            {
                connectionCount = accepted.Count;
            }

            Assert.True(connectionCount >= 1, "至少应建立过一次连接");
        }
        finally
        {
            listener.Stop();
            await acceptLoop.WaitAsync(TimeSpan.FromSeconds(2));
            lock (accepted)
            {
                foreach (var client in accepted)
                {
                    client.Dispose();
                }
            }
        }
    }

    [Fact]
    public async Task ServerChannel_ShouldDeliverFramesEvenWhenResponsePolicyAlwaysSaysYes()
    {
        await using var session = NewSession();

        await session.StartAsync(ListenerFor());

        var port = session.GetBoundPort(ListenChannel);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);

        var handle = await WaitFirstSessionHandleAsync(session, ListenChannel);
        Assert.True(handle.IsValid);

        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 0, 4, (byte)'P', (byte)'I', (byte)'N', (byte)'G' });
        await stream.FlushAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var frame = await handle.ReceiveAsync(cts.Token);

        // 服务端通道没有"我们发出的请求"，一切帧都应作为上报交付给业务，
        // 不能被响应策略吞掉。
        Assert.NotNull(frame);
        Assert.Equal("PING", Encoding.ASCII.GetString(frame!.Payload.Span[2..]));
    }

    [Fact]
    public async Task ServerChannel_ShouldNotEmitUnknownFrameForDeliveredFrames()
    {
        var metrics = new SessionMetrics();
        await using var session = NewSession(metrics);

        await session.StartAsync(ListenerFor());

        var port = session.GetBoundPort(ListenChannel);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);

        var handle = await WaitFirstSessionHandleAsync(session, ListenChannel);
        Assert.True(handle.IsValid);

        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 0, 4, (byte)'P', (byte)'I', (byte)'N', (byte)'G' });
        await stream.FlushAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var frame = await handle.ReceiveAsync(cts.Token);
        Assert.NotNull(frame);

        // 服务端方向的帧不应被误判为"无在途请求的响应"，否则会污染告警指标。
        Assert.Equal(0, metrics.CountOf(SessionEventKind.UnknownFrame));
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

/// <summary>只有心跳、无握手的种类：用于单独验证心跳判死路径。</summary>
internal sealed class ProbeOnlyKind : IDeviceKind
{
    public ProbeOnlyKind()
    {
    }

    public IProtocolStack CreateProtocol(in ProtocolContext context) => new ProbeOnlyProtocol(context.Limits.MaxFrameSize);
}

/// <summary>只发心跳探针、无握手无响应的协议栈。</summary>
internal sealed class ProbeOnlyProtocol : IProtocolStack
{
    private readonly int _maxFrameSize;

    public ProbeOnlyProtocol(int maxFrameSize) => _maxFrameSize = maxFrameSize;

    public IFrameDecoder Decoder => new PassthroughFrameDecoder(_maxFrameSize);

    public IFrameEncoder Encoder => PassthroughFrameEncoder.Instance;

    public ISessionInitializer? Initializer => null;

    public IHeartbeatPolicy? Heartbeat { get; } = new NeverAnsweredHeartbeat();

    public IResponsePolicy Response { get; } = new NextFrameResponsePolicy();
}

/// <summary>发 PING 探针、永不应答的心跳策略。</summary>
internal sealed class NeverAnsweredHeartbeat : IHeartbeatPolicy
{
    public void WriteProbe(long sequence, System.Buffers.IBufferWriter<byte> writer)
    {
        "PING"u8.CopyTo(writer.GetSpan(4));
        writer.Advance(4);
    }

    // 对端永不回包，所以没有任何帧会被判定为探活应答。
    public bool IsProbeResponse(ReadOnlySpan<byte> frame) => false;
}
