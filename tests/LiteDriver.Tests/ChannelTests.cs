using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LiteDriver.Configuration;
using LiteDriver.Protocol;
using Xunit;

namespace LiteDriver.Tests;

/// <summary>
/// 双通道（一个逻辑设备的发送侧 + 接收侧）的配置展开、句柄语义与真实 socket 端到端验证。
/// <para>
/// 场景来自现场需求：一台设备用一条连接下发命令、另一条连接上报数据，
/// 协议、分帧器与编解码器与单通道完全一致。
/// </para>
/// </summary>
public sealed class ChannelTests
{
    /// <summary>UTF-8 文本 codec，供双通道收发业务消息。</summary>
    private sealed class TextCodec : IPayloadCodec
    {
        public TextCodec(PayloadCodecContext ctx) => _ = ctx;

        public string CodecId => "text";

        public PayloadMessage Decode(ReadOnlySpan<byte> frame) =>
            PayloadMessage.From(new TextMessage(Encoding.UTF8.GetString(frame)), "text");

        public void Encode(PayloadMessage message, IBufferWriter<byte> writer)
        {
            var bytes = Encoding.UTF8.GetBytes(message.As<TextMessage>().Text);
            bytes.CopyTo(writer.GetSpan(bytes.Length));
            writer.Advance(bytes.Length);
        }
    }

    /// <summary>业务消息。</summary>
    public sealed record TextMessage(string Text);

    /// <summary>透传协议：一读即一帧，聚焦通道组合行为而非分帧细节。</summary>
    private sealed class RawKind : IDeviceKind
    {
        public RawKind(in ProtocolContext ctx) => _ = ctx;

        public ISessionProtocol CreateProtocol(in ProtocolContext ctx) => new RawProtocol(ctx.Limits.MaxFrameSize);
    }

    private sealed class RawProtocol : ISessionProtocol
    {
        public RawProtocol(int max) => Decoder = new PassthroughFrameDecoder(max);

        public IFrameDecoder Decoder { get; }

        public IFrameEncoder Encoder { get; } = PassthroughFrameEncoder.Instance;

        public ISessionInitializer? Initializer => null;

        public IHeartbeatPolicy? Heartbeat => null;

        public IResponsePolicy Response { get; } = new NextFrameResponsePolicy();
    }

    private static LiteDriverBuilder NewBuilder() =>
        new LiteDriverBuilder()
            .RegisterKind("raw", static ctx => new RawKind(ctx))
            .RegisterCodec("text", static ctx => new TextCodec(ctx));

    // ------------------------------------------------------------------
    // 配置展开与校验
    // ------------------------------------------------------------------

    [Fact]
    public void ShouldExpandChannelIntoDeviceAndListener()
    {
        var result = FrozenConfig.Create(
            new DriverConfig
            {
                Channels =
                [
                    new ChannelDescriptor
                    {
                        ChannelId = "plc-1",
                        KindId = "raw",
                        CodecId = "text",
                        Sender = new ChannelSenderOptions
                        {
                            Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = 502 }]
                        },
                        Receiver = new ChannelReceiverOptions { Host = "127.0.0.1", Port = 0 }
                    }
                ]
            },
            1,
            ["raw"],
            new DriverLimits(),
            static (_, _) => null,
            ["text"]);

        Assert.True(result.IsValid, string.Join("；", result.Issues.Select(i => i.Message)));
        Assert.Single(result.Devices);
        Assert.Single(result.Listeners);
        Assert.Equal("plc-1", result.Devices[0].DeviceId);
        Assert.Equal("plc-1", result.Listeners[0].ListenerId);
        Assert.Equal("raw", result.Devices[0].KindId);
        Assert.Equal("raw", result.Listeners[0].KindId);
        Assert.Equal("text", result.Devices[0].CodecId);
        Assert.Equal("text", result.Listeners[0].CodecId);
    }

    [Fact]
    public void ShouldLetSideOverrideChannelLevelKindAndCodec()
    {
        var result = FrozenConfig.Create(
            new DriverConfig
            {
                Channels =
                [
                    new ChannelDescriptor
                    {
                        ChannelId = "plc-2",
                        KindId = "raw",
                        CodecId = "text",
                        Sender = new ChannelSenderOptions
                        {
                            KindId = "raw-alt",
                            CodecId = "",
                            Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = 502 }]
                        },
                        Receiver = new ChannelReceiverOptions { Host = "127.0.0.1", Port = 0 }
                    }
                ]
            },
            1,
            ["raw", "raw-alt"],
            new DriverLimits(),
            static (_, _) => null,
            ["text"]);

        Assert.True(result.IsValid, string.Join("；", result.Issues.Select(i => i.Message)));
        Assert.Equal("raw-alt", result.Devices[0].KindId);
        // 空字符串表示该侧显式不使用 codec，而接收侧仍继承通道级 text。
        Assert.Null(result.Devices[0].CodecId);
        Assert.Equal("text", result.Listeners[0].CodecId);
    }

    [Fact]
    public void ShouldRejectChannelWithoutAnySide()
    {
        var result = FrozenConfig.Create(
            new DriverConfig { Channels = [new ChannelDescriptor { ChannelId = "empty", KindId = "raw" }] },
            1,
            ["raw"],
            new DriverLimits(),
            static (_, _) => null);

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "channel_no_side");
    }

    [Fact]
    public void ShouldRejectDuplicateChannelId()
    {
        var result = FrozenConfig.Create(
            new DriverConfig
            {
                Channels =
                [
                    new ChannelDescriptor
                    {
                        ChannelId = "dup", KindId = "raw",
                        Receiver = new ChannelReceiverOptions { Host = "127.0.0.1", Port = 0 }
                    },
                    new ChannelDescriptor
                    {
                        ChannelId = "dup", KindId = "raw",
                        Receiver = new ChannelReceiverOptions { Host = "127.0.0.1", Port = 0 }
                    }
                ]
            },
            1,
            ["raw"],
            new DriverLimits(),
            static (_, _) => null);

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "channel_duplicate");
    }

    [Fact]
    public void ShouldRejectUnknownKindInsideChannel()
    {
        var result = FrozenConfig.Create(
            new DriverConfig
            {
                Channels =
                [
                    new ChannelDescriptor
                    {
                        ChannelId = "bad", KindId = "not-registered",
                        Receiver = new ChannelReceiverOptions { Host = "127.0.0.1", Port = 0 }
                    }
                ]
            },
            1,
            ["raw"],
            new DriverLimits(),
            static (_, _) => null);

        Assert.False(result.IsValid);
        // 展开后仍走原有 kind 校验，不会因走通道路径而绕过。
        Assert.Contains(result.Issues, i => i.Code == "kind_unknown");
    }

    [Fact]
    public void ShouldAllowChannelsAlongsideExplicitDevicesAndListeners()
    {
        var result = FrozenConfig.Create(
            new DriverConfig
            {
                Devices =
                [
                    new DeviceDescriptor
                    {
                        DeviceId = "explicit-dev",
                        KindId = "raw",
                        Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = 502 }]
                    }
                ],
                Listeners =
                [
                    new ListenerDescriptor { ListenerId = "explicit-lsn", KindId = "raw", Host = "127.0.0.1", Port = 0 }
                ],
                Channels =
                [
                    new ChannelDescriptor
                    {
                        ChannelId = "chan",
                        KindId = "raw",
                        Sender = new ChannelSenderOptions
                        {
                            Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = 503 }]
                        },
                        Receiver = new ChannelReceiverOptions { Host = "127.0.0.1", Port = 0 }
                    }
                ]
            },
            1,
            ["raw"],
            new DriverLimits(),
            static (_, _) => null);

        Assert.True(result.IsValid, string.Join("；", result.Issues.Select(i => i.Message)));
        Assert.Equal(2, result.Devices.Length);
        Assert.Equal(2, result.Listeners.Length);
    }

    [Fact]
    public void ShouldRejectChannelIdCollidingWithExplicitDeviceId()
    {
        var result = FrozenConfig.Create(
            new DriverConfig
            {
                Devices =
                [
                    new DeviceDescriptor
                    {
                        DeviceId = "same-id",
                        KindId = "raw",
                        Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = 502 }]
                    }
                ],
                Channels =
                [
                    new ChannelDescriptor
                    {
                        ChannelId = "same-id",
                        KindId = "raw",
                        Sender = new ChannelSenderOptions
                        {
                            Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = 503 }]
                        }
                    }
                ]
            },
            1,
            ["raw"],
            new DriverLimits(),
            static (_, _) => null);

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "device_duplicate");
    }

    // ------------------------------------------------------------------
    // 端到端：双通道真实 socket
    // ------------------------------------------------------------------

    /// <summary>
    /// 一台"设备"两个连接：它作为 TCP 服务端接受本端的发送侧拨号，
    /// 同时主动连入本端的接收侧监听端口，模拟现场「下发一条、上报一条」。
    /// </summary>
    private sealed class DualLinkDevice : IAsyncDisposable
    {
        private readonly TcpListener _server;
        private readonly CancellationTokenSource _cts = new();
        private Task? _accept;
        private TcpClient? _reportClient;
        private int _received;

        public DualLinkDevice() => _server = new TcpListener(IPAddress.Loopback, 0);

        public int CommandPort { get; private set; }

        /// <summary>发送侧累计收到的命令数。</summary>
        public int Received => Volatile.Read(ref _received);

        public void Start()
        {
            _server.Start(8);
            CommandPort = ((IPEndPoint)_server.LocalEndpoint).Port;
            _accept = Task.Run(AcceptAsync);
        }

        private async Task AcceptAsync()
        {
            try
            {
                using var client = await _server.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                var stream = client.GetStream();
                var buffer = new byte[1024];
                while (!_cts.IsCancellationRequested)
                {
                    var n = await stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                    if (n == 0)
                    {
                        return;
                    }

                    Interlocked.Increment(ref _received);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
            {
                // 停止路径。
            }
        }

        /// <summary>让设备作为客户端连入本端接收侧，并周期性上报。</summary>
        public async Task ReportAsync(int listenPort, string payload, CancellationToken ct)
        {
            _reportClient = new TcpClient();
            await _reportClient.ConnectAsync(IPAddress.Loopback, listenPort, ct).ConfigureAwait(false);
            var stream = _reportClient.GetStream();
            var bytes = Encoding.UTF8.GetBytes(payload);
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _server.Stop();
            _reportClient?.Dispose();
            if (_accept is not null)
            {
                try
                {
                    await _accept.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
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
    public async Task Channel_ShouldSendOnSenderAndReceiveOnReceiver()
    {
        await using var device = new DualLinkDevice();
        device.Start();

        await using var driver = NewBuilder().Build();

        var start = await driver.StartAsync(new DriverConfig
        {
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "plc",
                    KindId = "raw",
                    CodecId = "text",
                    Sender = new ChannelSenderOptions
                    {
                        Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = device.CommandPort }],
                        Retry = new RetryOptions { InitialMs = 100, MaxMs = 500, Jitter = 0, ConnectTimeoutMs = 2000 }
                    },
                    Receiver = new ChannelReceiverOptions { Host = "127.0.0.1", Port = 0 }
                }
            ]
        });

        Assert.True(start.Succeeded, string.Join("；", start.Issues.Select(i => i.Message)));

        var channel = driver.GetChannel("plc");
        Assert.True(channel.IsValid);
        Assert.True(channel.HasSender);
        Assert.True(channel.HasReceiver);

        await channel.WaitUntilSenderReadyAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(LinkState.Ready, channel.SenderState);

        // 发送侧：业务消息经 codec 编码后写出。
        var sent = await channel.SendMessageAsync(PayloadMessage.From(new TextMessage("setpoint=42")));
        Assert.True(sent.Written, sent.ErrorCode);

        // 设备侧应收到这条命令。
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && device.Received == 0)
        {
            await Task.Delay(20);
        }

        Assert.Equal(1, device.Received);

        // 接收侧：设备主动连入并上报，驱动按 codec 解码。
        var port = channel.ReceiverPort;
        Assert.NotEqual(0, port);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var reportTask = device.ReportAsync(port, "temp=88.5", cts.Token);

        using var frame = await channel.ReceiveAsync(TimeSpan.FromSeconds(15), cts.Token);
        await reportTask;

        Assert.NotNull(frame);
        Assert.True(frame!.Message.HasValue, "接收侧应带 codec 解码后的消息");
        Assert.Equal("temp=88.5", frame.Message.As<TextMessage>().Text);
    }

    [Fact]
    public async Task Channel_ShouldReplyOnReceivingSession()
    {
        await using var driver = NewBuilder().Build();

        await driver.StartAsync(new DriverConfig
        {
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "uplink",
                    KindId = "raw",
                    CodecId = "text",
                    Receiver = new ChannelReceiverOptions { Host = "127.0.0.1", Port = 0 }
                }
            ]
        });

        var channel = driver.GetChannel("uplink");
        Assert.True(channel.HasReceiver);
        Assert.False(channel.HasSender, "只配置接收侧时不应有发送侧");

        var port = channel.ReceiverPort;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);

        // 等会话注册后再写，避免慢速机器上数据早于会话上下文到达。
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && channel.ReceiverSessionCount == 0)
        {
            await Task.Delay(20);
        }

        Assert.Equal(1, channel.ReceiverSessionCount);

        var stream = client.GetStream();
        await stream.WriteAsync("bootstrap"u8.ToArray());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var frame = await channel.ReceiveAsync(TimeSpan.FromSeconds(15), cts.Token);
        Assert.NotNull(frame);

        // 经通道回写业务消息，应命中同一会话。
        var written = await channel.ReplyMessageAsync(PayloadMessage.From(new TextMessage("ack")), cts.Token);
        Assert.Equal(1, written);

        var buffer = new byte[8];
        var read = await stream.ReadAsync(buffer, cts.Token);
        Assert.Equal("ack", Encoding.UTF8.GetString(buffer, 0, read));
    }

    [Fact]
    public async Task Channel_ShouldExposeCodecMessageOnExchange()
    {
        await using var driver = NewBuilder().Build();

        await driver.StartAsync(new DriverConfig
        {
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "loop",
                    KindId = "raw",
                    CodecId = "text",
                    Sender = new ChannelSenderOptions
                    {
                        Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = 9 }],
                        Retry = new RetryOptions { InitialMs = 100, MaxMs = 500, Jitter = 0, ConnectTimeoutMs = 2000 }
                    },
                    Receiver = new ChannelReceiverOptions { Host = "127.0.0.1", Port = 0 }
                }
            ]
        });

        // 发送侧尚未 Ready 时，业务消息交换必须给出明确的 NotSent，且不撒谎成 Unknown。
        var channel = driver.GetChannel("loop");
        using var result = await channel.ExchangeMessageAsync(
            PayloadMessage.From(new TextMessage("ping")),
            TimeSpan.FromSeconds(1));

        Assert.Equal(CommandDisposition.NotSent, result.Disposition);
        Assert.Equal("not-ready", result.ErrorCode);
    }

    [Fact]
    public async Task Channel_ShouldReportNotValidAfterRemoval()
    {
        await using var driver = NewBuilder().Build();

        await driver.StartAsync(new DriverConfig
        {
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "gone",
                    KindId = "raw",
                    Receiver = new ChannelReceiverOptions { Host = "127.0.0.1", Port = 0 }
                }
            ]
        });

        Assert.True(driver.GetChannel("gone").IsValid);
        Assert.Contains("gone", driver.GetChannelIds());

        // 通道展开后监听以 ChannelId 作为 ListenerId，删除即走既有 RemoveListenerAsync。
        var removed = await driver.RemoveListenerAsync("gone");
        Assert.Equal(MutationStatus.Applied, removed.Status);

        var channel = driver.GetChannel("gone");
        Assert.False(channel.IsValid);
        Assert.False(channel.HasReceiver);
        Assert.Null(await channel.ReceiveAsync(TimeSpan.FromMilliseconds(200)));
    }

    [Fact]
    public async Task Channel_ShouldThrowWhenSenderMissing()
    {
        await using var driver = NewBuilder().Build();

        var channel = driver.GetChannel("receive-only");
        Assert.False(channel.HasSender);

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await channel.SendFrameAsync("x"u8.ToArray()));
    }
}
