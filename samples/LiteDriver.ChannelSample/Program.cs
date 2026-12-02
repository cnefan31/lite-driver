using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LiteDriver.Configuration;
using LiteDriver.Protocol;

namespace LiteDriver.ChannelSample;

/// <summary>
/// 双通道示例：一台"设备"用两条 TCP 连接，一条接收命令、一条上报数据。
/// <para>
/// 本示例用一个进程内的模拟设备扮演现场设备：它既监听命令端口（供驱动拨号），
/// 又主动连入驱动的上报端口（供驱动监听）。驱动侧只写一份
/// <see cref="ChannelDescriptor"/>，收发都通过同一个 <see cref="ChannelHandle"/>。
/// </para>
/// </summary>
public static class Program
{
    private static int _failures;

    public static async Task<int> Main()
    {
        Console.WriteLine("== LiteDriver 双通道示例 ==");

        await using var device = new DualLinkDevice();
        device.Start();
        Console.WriteLine($"模拟设备命令端口 = {device.CommandPort}");

        await using var driver = new LiteDriverBuilder()
            .RegisterKind("line-lp", static ctx => new LineKind(ctx))
            .RegisterCodec("text", static ctx => new TextCodec(ctx))
            .Build();

        // ---- 一份配置描述收发两条链路 ----
        var start = await driver.StartAsync(new DriverConfig
        {
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "plc-1",
                    KindId = "line-lp",
                    CodecId = "text",
                    Sender = new ChannelSenderOptions
                    {
                        Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = device.CommandPort }],
                        Retry = new RetryOptions { InitialMs = 200, MaxMs = 2000, Jitter = 0 },
                        Heartbeat = new HeartbeatOptions { Enabled = false }
                    },
                    Receiver = new ChannelReceiverOptions { Host = "127.0.0.1", Port = 0 }
                }
            ]
        });

        Check(start.Succeeded, "双通道配置应用成功：" + Describe(start.Issues));

        var channel = driver.GetChannel("plc-1");
        Check(channel.HasSender && channel.HasReceiver, "通道同时具备发送侧与接收侧");

        await channel.WaitUntilSenderReadyAsync(TimeSpan.FromSeconds(10));
        Check(channel.SenderState == LinkState.Ready, "发送侧进入 Ready");
        Console.WriteLine($"接收侧监听端口 = {channel.ReceiverPort}");

        // ---- 发送侧：命令下发 ----
        var sent = await channel.SendMessageAsync(PayloadMessage.From(new TextMessage("setpoint=42")));
        Check(sent.Written, "发送侧下发命令：" + (sent.ErrorCode ?? "ok"));

        // ---- 接收侧：设备主动上报 ----
        // 上报任务内部会在写完之后等同一条会话上的应答，因此不能先 await 它，
        // 否则「等应答」与「发应答」互相等待，双方都卡住。
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var reportTask = device.ReportAsync(channel.ReceiverPort, "temp=88.5", cts.Token);

        using (var frame = await channel.ReceiveAsync(TimeSpan.FromSeconds(10), cts.Token))
        {
            Check(frame is not null, "接收侧收到上报帧");
            Check(frame?.Message.HasValue == true, "上报帧经 codec 解码为业务消息");
            Check(frame?.Message.As<TextMessage>().Text == "temp=88.5", "上报内容符合预期");
        }

        // ---- 同一通道上回写应答（必须在 await reportTask 之前） ----
        var replied = await channel.ReplyMessageAsync(PayloadMessage.From(new TextMessage("ack")), cts.Token);
        Check(replied == 1, $"经通道向上报会话回写应答（{replied} 个会话）");

        await reportTask;

        Check(device.ReceivedCommands == 1, "设备侧收到 1 条命令");

        // ---- 热更新配置后句柄依然有效 ----
        var applied = await driver.ApplyAsync(new DriverConfig
        {
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "plc-1",
                    KindId = "line-lp",
                    CodecId = "text",
                    Sender = new ChannelSenderOptions
                    {
                        Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = device.CommandPort }],
                        Retry = new RetryOptions { InitialMs = 200, MaxMs = 2000, Jitter = 0 },
                        Heartbeat = new HeartbeatOptions { Enabled = false }
                    },
                    Receiver = new ChannelReceiverOptions { Host = "127.0.0.1", Port = 0 }
                }
            ]
        });
        Check(applied.Succeeded, "热更新配置成功");
        Check(driver.GetChannel("plc-1").IsValid, "热更新后旧句柄仍然有效");

        await driver.StopAsync();
        Check(driver.State == RunState.Stopped, "驱动已停机");

        Console.WriteLine(_failures == 0 ? "ALL CHECKS PASSED" : $"{_failures} CHECK(S) FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(bool condition, string what)
    {
        if (condition)
        {
            Console.WriteLine($"  PASS  {what}");
            return;
        }

        _failures++;
        Console.WriteLine($"  FAIL  {what}");
    }

    private static string Describe(IReadOnlyList<ApplyIssue> issues) =>
        issues.Count == 0 ? "" : string.Join("；", issues.Select(i => i.Code + ": " + i.Message));
}

/// <summary>UTF-8 文本业务消息。</summary>
public sealed record TextMessage(string Text);

/// <summary>把帧载荷按 UTF-8 解码成 <see cref="TextMessage"/>，供双通道收发共用。</summary>
public sealed class TextCodec : IPayloadCodec
{
    public TextCodec(PayloadCodecContext ctx) => _ = ctx;

    public string CodecId => "text";

    /// <summary>帧含 2 字节长度前缀，业务载荷从第 3 字节开始。</summary>
    public PayloadMessage Decode(ReadOnlySpan<byte> frame) =>
        PayloadMessage.From(new TextMessage(Encoding.UTF8.GetString(frame.Length > 2 ? frame[2..] : default)));

    public void Encode(PayloadMessage message, IBufferWriter<byte> writer)
    {
        var bytes = Encoding.UTF8.GetBytes(message.As<TextMessage>().Text);
        bytes.CopyTo(writer.GetSpan(bytes.Length));
        writer.Advance(bytes.Length);
    }
}

/// <summary>2 字节大端长度前缀帧，无握手与心跳，保持示例聚焦在通道组合上。</summary>
public sealed class LineKind : IDeviceKind
{
    private readonly int _maxFrameSize;

    public LineKind(in ProtocolContext context) => _maxFrameSize = context.Limits.MaxFrameSize;

    public ISessionProtocol CreateProtocol(in ProtocolContext context) => new LineProtocol(_maxFrameSize);
}

/// <summary>一条连接的协议栈：按连接新建。</summary>
public sealed class LineProtocol : ISessionProtocol
{
    private readonly LengthPrefixFrameEncoder _encoder = new(2, bigEndian: true, lengthIncludesHeader: false);

    public LineProtocol(int maxFrameSize) =>
        Decoder = new LengthPrefixFrameDecoder(2, bigEndian: true, lengthIncludesHeader: false, maxFrameSize);

    public IFrameDecoder Decoder { get; }

    public IFrameEncoder Encoder => _encoder;

    public ISessionInitializer? Initializer => null;

    public IHeartbeatPolicy? Heartbeat => null;

    public IResponsePolicy Response { get; } = new NextFrameResponsePolicy();
}

/// <summary>
/// 模拟现场设备：两条连接、两种角色。
/// 命令端口上它作为服务端被动接收；上报端口上它作为客户端主动连入。
/// </summary>
public sealed class DualLinkDevice : IAsyncDisposable
{
    private readonly TcpListener _commandListener;
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptLoop;
    private TcpClient? _reportClient;
    private int _commands;

    public DualLinkDevice() => _commandListener = new TcpListener(IPAddress.Loopback, 0);

    public int CommandPort { get; private set; }

    public int ReceivedCommands => Volatile.Read(ref _commands);

    public void Start()
    {
        _commandListener.Start(8);
        CommandPort = ((IPEndPoint)_commandListener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptCommandsAsync);
    }

    private async Task AcceptCommandsAsync()
    {
        try
        {
            using var client = await _commandListener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            client.NoDelay = true;
            var stream = client.GetStream();
            var header = new byte[2];
            while (!_cts.IsCancellationRequested)
            {
                if (!await ReadExactAsync(stream, header).ConfigureAwait(false))
                {
                    return;
                }

                var length = (header[0] << 8) | header[1];
                var payload = new byte[length];
                if (!await ReadExactAsync(stream, payload).ConfigureAwait(false))
                {
                    return;
                }

                Interlocked.Increment(ref _commands);
                Console.WriteLine($"  [设备] 收到命令：{Encoding.UTF8.GetString(payload)}");
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException
            or SocketException or IOException)
        {
            // 停机路径。
        }
    }

    /// <summary>作为客户端连入驱动的上报端口并发送一条上报。</summary>
    public async Task ReportAsync(int listenPort, string content, CancellationToken ct)
    {
        _reportClient = new TcpClient();
        await _reportClient.ConnectAsync(IPAddress.Loopback, listenPort, ct).ConfigureAwait(false);
        _reportClient.NoDelay = true;
        var stream = _reportClient.GetStream();

        var payload = Encoding.UTF8.GetBytes(content);
        var frame = new byte[2 + payload.Length];
        frame[0] = (byte)(payload.Length >> 8);
        frame[1] = (byte)payload.Length;
        payload.CopyTo(frame, 2);

        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
        Console.WriteLine($"  [设备] 已上报：{content}");

        // 等驱动回写 ack。
        var header = new byte[2];
        if (await ReadExactAsync(stream, header).ConfigureAwait(false))
        {
            var length = (header[0] << 8) | header[1];
            var reply = new byte[length];
            if (await ReadExactAsync(stream, reply).ConfigureAwait(false))
            {
                Console.WriteLine($"  [设备] 收到应答：{Encoding.UTF8.GetString(reply)}");
            }
        }
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read)).ConfigureAwait(false);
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
        _commandListener.Stop();
        _reportClient?.Dispose();
        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or AggregateException)
            {
                // 停止超时属预期。
            }
        }

        _cts.Dispose();
    }
}
