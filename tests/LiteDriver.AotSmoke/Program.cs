using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LiteDriver.Configuration;
using LiteDriver.Observability;
using LiteDriver.Protocol;

namespace LiteDriver.AotSmoke;

/// <summary>
/// NativeAOT smoke test：在裁剪后的原生二进制里跑真实 TCP 增改删、交换、失败路径与 JSON 源生成，
/// 逐项断言并打印结果。任一项失败即以非零码退出。
/// </summary>
public static class Program
{
    private static int _failures;

    public static async Task<int> Main()
    {
        Console.WriteLine("== LiteDriver NativeAOT smoke ==");
        Console.WriteLine($"IsDynamicCodeSupported = {System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported}");

        await CheckJsonSourceGenerationAsync();
        await CheckLoopbackAsync();
        await CheckServerChannelAsync();
        await CheckPortConflictAsync();
        await CheckNotReadyCommandAsync();
        await CheckPayloadCodecAsync();
        await CheckChannelPairAsync();

        Console.WriteLine(_failures == 0 ? "ALL CHECKS PASSED" : $"{_failures} CHECK(S) FAILED");
        return _failures == 0 ? 0 : 1;
    }

    /// <summary>源生成 JSON 必须可解析；反射式重载应当被禁用。</summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Trimming", "IL2026", Justification = "负例断言：必须故意调用反射重载才能验证其被禁用。")]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Aot", "IL3050", Justification = "负例断言：必须故意调用反射重载才能验证其被禁用。")]
    private static Task CheckJsonSourceGenerationAsync()
    {
        const string json = """
        {
          "sessionId": "d",
          "kindId": "smoke",
          "channels": [
            { "channelId": "c", "direction": "Client",
              "endpoints": [ { "host": "127.0.0.1", "port": 502 } ] }
          ]
        }
        """;

        var descriptor = System.Text.Json.JsonSerializer.Deserialize(json, SessionJsonContext.Default.SessionDescriptor);
        Expect(descriptor is not null && descriptor.SessionId == "d" && descriptor.Channels.Length == 1,
            "源生成 JSON 反序列化会话配置");
        Expect(descriptor?.Channels[0].Direction == ChannelDirection.Client, "通道方向按枚举解析");

        // 反射式序列化在关闭反射默认值后应失败——这是刻意的负例断言。
        // 此处必须调用反射重载才能验证它确实被禁用，故局部抑制裁剪/AOT 告警。
        var reflectionBlocked = false;
        try
        {
#pragma warning disable IL2026, IL3050 // 负例：故意调用反射重载
            _ = System.Text.Json.JsonSerializer.Serialize(new { a = 1 });
#pragma warning restore IL2026, IL3050
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            reflectionBlocked = true;
        }

        Expect(reflectionBlocked, "反射式 JSON 已被禁用");
        return Task.CompletedTask;
    }

    /// <summary>真实 socket：Session 的客户端通道建连、交换，停止后不再重连。</summary>
    private static async Task CheckLoopbackAsync()
    {
        await using var fake = new SmokeDevice();
        fake.Start();

        await using var session = NewSession();
        var start = await session.StartAsync(new SessionDescriptor
        {
            SessionId = "smoke",
            KindId = "smoke",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "conn",
                    Direction = ChannelDirection.Client,
                    Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = fake.Port }],
                    Retry = new RetryOptions { InitialMs = 50, MaxMs = 500, Jitter = 0 }
                }
            ]
        });

        Expect(start.Succeeded, "启动并应用会话配置");

        await session.WaitUntilReadyAsync("conn", TimeSpan.FromSeconds(10));
        Expect(session.GetChannelState("conn") == LinkState.Ready, "通道进入 Ready");

        using var result = await session.ExchangeAsync("PING"u8.ToArray(), TimeSpan.FromSeconds(5));
        Expect(result.Disposition == CommandDisposition.Executed, "交换返回 Executed");
        Expect(result.Response.Length > 2 && Encoding.ASCII.GetString(result.Response.Span[2..]) == "PONG",
            "响应载荷为 PONG");

        var connectionsBefore = fake.TotalConnections;
        await session.StopAsync();
        Expect(session.State == RunState.Stopped, "停止后状态为 Stopped");

        await Task.Delay(500);
        Expect(fake.TotalConnections == connectionsBefore, "停止后不再重连");
    }

    /// <summary>服务端通道：绑定真实端口、可连接，停止后端口关闭。</summary>
    private static async Task CheckServerChannelAsync()
    {
        var session = NewSession();
        var start = await session.StartAsync(new SessionDescriptor
        {
            SessionId = "gw",
            KindId = "smoke",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "listen",
                    Direction = ChannelDirection.Server,
                    Host = "127.0.0.1",
                    Port = 0,
                    MaxConnections = 4
                }
            ]
        });

        Expect(start.Succeeded, "服务端通道启动成功");

        var port = session.GetBoundPort("listen");
        Expect(port > 0, "系统分配真实端口");
        Expect(await CanConnectAsync(port), "启动后端口可连接");

        await session.DisposeAsync();
        Expect(!await CanConnectAsync(port), "停止后端口不可连接");
    }

    /// <summary>端口被占用时启动失败，且不留下半启动资源。</summary>
    private static async Task CheckPortConflictAsync()
    {
        await using var fake = new SmokeDevice();
        fake.Start();

        await using var session = NewSession();
        var result = await session.StartAsync(new SessionDescriptor
        {
            SessionId = "busy",
            KindId = "smoke",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "listen",
                    Direction = ChannelDirection.Server,
                    Host = "127.0.0.1",
                    Port = fake.Port
                }
            ]
        });

        Expect(!result.Succeeded, "占用端口时启动失败");
        Expect(result.Issues.Any(i => i.Code == "channel_bind_failed"), "失败原因为 channel_bind_failed");
        Expect(session.State == RunState.Created, "失败后回到 Created");
    }

    /// <summary>未 Ready 时命令返回 NotSent，绝不伪装成功。</summary>
    private static async Task CheckNotReadyCommandAsync()
    {
        await using var session = NewSession();
        var deadPort = GetFreePort();

        await session.StartAsync(new SessionDescriptor
        {
            SessionId = "down",
            KindId = "smoke",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "conn",
                    Direction = ChannelDirection.Client,
                    Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = deadPort }],
                    Retry = new RetryOptions { InitialMs = 100, MaxMs = 200, Jitter = 0 }
                }
            ]
        });

        using var result = await session.ExchangeAsync("PING"u8.ToArray());
        Expect(result.Disposition == CommandDisposition.NotSent, "未 Ready 时命令为 NotSent");
        Expect(result.ErrorCode == "not-ready", "错误码为 not-ready");
    }

    private static Session NewSession() =>
        new SessionCatalog()
            .RegisterKind("smoke", static ctx => new SmokeKind(ctx))
            .UseObserver(NullSessionObserver.Instance)
            .Build();

    private static async Task<bool> CanConnectAsync(int port)
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(TimeSpan.FromSeconds(2));
            return true;
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException)
        {
            return false;
        }
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>
    /// 载荷编解码器在 AOT 下最关键的一项：配置里只写 codecId 字符串，
    /// 由启动期静态注册的工厂解析。这条路径若依赖反射或动态类型加载，AOT 下必失败。
    /// </summary>
    private static async Task CheckPayloadCodecAsync()
    {
        await using var fake = new SmokeDevice();
        fake.Start();

        await using var session = new SessionCatalog()
            .RegisterKind("smoke", static ctx => new SmokeKind(ctx))
            // 静态工厂：codecId → 已编译类型，AOT 可静态分析
            .RegisterCodec("upper", static ctx => new UpperCodec(ctx))
            .Build();

        var start = await session.StartAsync(new SessionDescriptor
        {
            SessionId = "codec-dev",
            KindId = "smoke",
            // 仅给字符串键，不涉及类型名
            CodecId = "upper",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "conn",
                    Direction = ChannelDirection.Client,
                    Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = fake.Port }],
                    Retry = new RetryOptions { InitialMs = 50, MaxMs = 500, Jitter = 0, ConnectTimeoutMs = 2000 }
                }
            ]
        });

        Expect(start.Succeeded, "配置 codecId 后启动成功");

        await session.WaitUntilReadyAsync("conn", TimeSpan.FromSeconds(10));
        using var result = await session.ExchangeAsync("PING"u8.ToArray(), TimeSpan.FromSeconds(5));

        Expect(result.Disposition == CommandDisposition.Executed, "带 codec 的交换返回 Executed");
        Expect(result.Message.HasValue, "响应被 codec 解码成业务消息");
        Expect(result.Message.As<UpperMessage>().Text == "PONG", "解码结果符合 codec 约定");

        // 未注册的 codecId 必须在配置校验阶段被拒，而不是运行时静默降级
        var badSession = new SessionCatalog()
            .RegisterKind("smoke", static ctx => new SmokeKind(ctx))
            .Build();
        var bad = await badSession.StartAsync(new SessionDescriptor
        {
            SessionId = "codec-dev",
            KindId = "smoke",
            CodecId = "not-registered",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "conn",
                    Direction = ChannelDirection.Client,
                    Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = fake.Port }]
                }
            ]
        });
        Expect(!bad.Succeeded && bad.Issues.Any(i => i.Code == "codec_unknown"),
            "未注册的 codecId 在配置校验阶段被拒");
        await badSession.DisposeAsync();
    }

    /// <summary>
    /// 双通道：一个 ChannelId 同时展开出拨号侧与监听侧，发送走 codec 编码、
    /// 接收走 codec 解码。这条路径在 AOT 下必须可用——它同时验证了
    /// 「配置驱动 + 静态工厂 codec」在两个方向上都被保留。
    /// </summary>
    private static async Task CheckChannelPairAsync()
    {
        await using var fake = new SmokeDevice();
        fake.Start();

        await using var session = new SessionCatalog()
            .RegisterKind("smoke", static ctx => new SmokeKind(ctx))
            .RegisterCodec("upper", static ctx => new UpperCodec(ctx))
            .UseObserver(NullSessionObserver.Instance)
            .Build();

        var start = await session.StartAsync(new SessionDescriptor
        {
            SessionId = "pair",
            KindId = "smoke",
            CodecId = "upper",
            DefaultWriteChannelId = "send",
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "send",
                    Direction = ChannelDirection.Client,
                    Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = fake.Port }],
                    Retry = new RetryOptions { InitialMs = 50, MaxMs = 500, Jitter = 0, ConnectTimeoutMs = 2000 }
                },
                new ChannelDescriptor
                {
                    ChannelId = "recv",
                    Direction = ChannelDirection.Server,
                    Host = "127.0.0.1",
                    Port = 0
                }
            ]
        });

        Expect(start.Succeeded, "单 Session 双通道配置启动成功");
        Expect(session.ChannelIds.Count == 2, "Session 内部持有两条通道");

        await session.WaitUntilReadyAsync("send", TimeSpan.FromSeconds(10));
        Expect(session.GetChannelState("send") == LinkState.Ready, "发送通道进入 Ready");

        using var result = await session.ExchangeMessageAsync(
            PayloadMessage.From(new UpperMessage("ping")), TimeSpan.FromSeconds(5));
        Expect(result.Disposition == CommandDisposition.Executed, "会话上的消息交换返回 Executed");
        Expect(result.Message.HasValue && result.Message.As<UpperMessage>().Text == "PONG",
            "交换的响应经 codec 解码");

        Expect(session.GetBoundPort("recv") > 0, "接收通道绑定真实端口");
    }

    private static void Expect(bool condition, string what)
    {
        if (condition)
        {
            Console.WriteLine($"  PASS  {what}");
            return;
        }

        _failures++;
        Console.WriteLine($"  FAIL  {what}");
    }
}

/// <summary>smoke 用设备种类：2 字节大端长度前缀，PING→PONG。</summary>
internal sealed class SmokeKind : IDeviceKind
{
    private readonly int _maxFrameSize;

    public SmokeKind(in ProtocolContext context) => _maxFrameSize = context.Limits.MaxFrameSize;

    public IProtocolStack CreateProtocol(in ProtocolContext context) => new SmokeProtocol(_maxFrameSize);
}

internal sealed class SmokeProtocol : IProtocolStack
{
    private readonly LengthPrefixFrameEncoder _encoder = new(2, bigEndian: true, lengthIncludesHeader: false);

    public SmokeProtocol(int maxFrameSize) =>
        Decoder = new LengthPrefixFrameDecoder(2, bigEndian: true, lengthIncludesHeader: false, maxFrameSize);

    public IFrameDecoder Decoder { get; }

    public IFrameEncoder Encoder => _encoder;

    public ISessionInitializer? Initializer => null;

    public IHeartbeatPolicy? Heartbeat => null;

    public IResponsePolicy Response { get; } = new NextFrameResponsePolicy();
}

/// <summary>smoke 用模拟设备。</summary>
internal sealed class SmokeDevice : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private int _connections;

    public SmokeDevice() => _listener = new TcpListener(IPAddress.Loopback, 0);

    public int Port { get; private set; }

    /// <summary>累计接受过的连接数，用于断言"停止后不再重连"。</summary>
    public int TotalConnections => Volatile.Read(ref _connections);

    public void Start()
    {
        _listener.Start(8);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                // Linux 上 listener.Stop() 会让挂起的 Accept 抛 SocketException(Invalid argument)，
                // 必须一并吞掉，否则后台任务异常会中止整个进程。
                return;
            }

            Interlocked.Increment(ref _connections);
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            var header = new byte[2];
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    if (!await ReadExactAsync(stream, header))
                    {
                        return;
                    }

                    var length = (header[0] << 8) | header[1];
                    var payload = new byte[length];
                    if (!await ReadExactAsync(stream, payload))
                    {
                        return;
                    }

                    var reply = Encoding.ASCII.GetBytes("PONG");
                    var frame = new byte[2 + reply.Length];
                    frame[0] = (byte)(reply.Length >> 8);
                    frame[1] = (byte)reply.Length;
                    reply.CopyTo(frame, 2);
                    await stream.WriteAsync(frame);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                // 客户端断开。
            }
        }
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read));
            if (n == 0)
            {
                return false;
            }

            read += n;
        }

        return true;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        if (_loop is not null)
        {
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // 停止超时。
            }
        }

        _cts.Dispose();
    }
}

/// <summary>smoke 用编解码器：把字节按 UTF-8 转成 <see cref="UpperMessage"/>。</summary>
internal sealed class UpperCodec : IPayloadCodec
{
    public UpperCodec(PayloadCodecContext ctx) => _ = ctx;

    public string CodecId => "upper";

    public PayloadMessage Decode(ReadOnlySpan<byte> frame)
    {
        // 帧含 2 字节长度前缀，业务载荷从第 3 字节开始。
        var payload = frame.Length > 2 ? frame[2..] : default;
        return PayloadMessage.From(new UpperMessage(Encoding.ASCII.GetString(payload)));
    }

    public void Encode(PayloadMessage message, System.Buffers.IBufferWriter<byte> writer)
    {
        var bytes = Encoding.ASCII.GetBytes(message.As<UpperMessage>().Text);
        bytes.CopyTo(writer.GetSpan(bytes.Length));
        writer.Advance(bytes.Length);
    }
}

/// <summary>smoke 业务消息。</summary>
internal sealed record UpperMessage(string Text);
