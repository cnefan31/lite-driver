using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LiteDriver.Configuration;
using LiteDriver.Protocol;

namespace LiteDriver.ChannelSample;

/// <summary>
/// 双通道示例：一台"设备"用两条 TCP 连接，一条接收命令、一条上报数据。
/// <para>
/// 示例侧只创建一个 <see cref="Session"/>：它内部持有帧解析器、编解码器与两条通道，
/// 业务只通过这个 Session 收发消息。两条连接都由 Session 自己维护。
/// </para>
/// </summary>
public static class Program
{
    private static int _failures;

    public static async Task<int> Main()
    {
        Console.WriteLine("== LiteDriver Session 双通道示例 ==");

        await using var device = new DualLinkDevice();
        device.Start();
        Console.WriteLine($"模拟设备命令端口 = {device.CommandPort}");

        // ---- 一个 Session，内部两条通道 ----
        var catalog = new SessionCatalog()
            .RegisterKind("line-lp", static ctx => new LineKind(ctx))
            .RegisterCodec("text", static ctx => new TextCodec(ctx))
            .OnMessage(OnMessageAsync);

        await using var session = catalog.Build();

        var start = await session.StartAsync(new SessionDescriptor
        {
            SessionId = "plc-1",
            KindId = "line-lp",
            CodecId = "text",
            Channels =
            [
                // 下发通道：本端主动拨号
                new ChannelDescriptor
                {
                    ChannelId = "cmd",
                    Direction = ChannelDirection.Client,
                    Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = device.CommandPort }],
                    Retry = new RetryOptions { InitialMs = 200, MaxMs = 2000, Jitter = 0 }
                },

                // 上报通道：本端监听，由设备连入
                new ChannelDescriptor
                {
                    ChannelId = "report",
                    Direction = ChannelDirection.Server,
                    Host = "127.0.0.1",
                    Port = 0
                }
            ],
            // 发送默认走 cmd 通道，不需要每次指定
            DefaultWriteChannelId = "cmd"
        });

        Check(start.Succeeded, "Session 启动成功：" + start.Describe());

        await session.WaitUntilReadyAsync("cmd", TimeSpan.FromSeconds(10));
        Check(session.GetChannelState("cmd") == LinkState.Ready, "下发通道进入 Ready");

        var reportPort = session.GetBoundPort("report");
        Check(reportPort > 0, $"上报通道绑定真实端口 {reportPort}");

        // ---- 发送：走默认写通道 ----
        var sent = await session.SendMessageAsync(PayloadMessage.From(new TextMessage("setpoint=42")));
        Check(sent.Written, "通过 Session 下发命令：" + (sent.ErrorCode ?? "ok"));

        // 写队列返回"已写出"不等于对端已处理完，必须等对端确认收到。
        var commandDeadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < commandDeadline && device.ReceivedCommands == 0)
        {
            await Task.Delay(20);
        }

        Check(device.ReceivedCommands == 1, "设备侧收到 1 条命令");

        // ---- 接收：设备主动上报，由 Session 回调推给业务 ----
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var reportTask = device.ReportAsync(reportPort, "temp=88.5", cts.Token);

        var received = await WaitForReportAsync(TimeSpan.FromSeconds(10));
        Check(received is not null, "业务回调收到上报消息");
        Check(received?.ChannelId == "report", "消息标明来源通道为 report");
        Check(received?.Text == "temp=88.5", "上报内容经 codec 解码正确");

        await reportTask;

        // 回调里已经回过 ack，这里只确认设备侧收到。
        Check(device.ReceivedReply == "ack", $"设备侧收到应答：{device.ReceivedReply}");

        await session.StopAsync();
        Check(session.State == RunState.Stopped, "Session 已停止");

        Console.WriteLine(_failures == 0 ? "ALL CHECKS PASSED" : $"{_failures} CHECK(S) FAILED");
        return _failures == 0 ? 0 : 1;
    }

    /// <summary>业务侧的消息处理器：Session 收到任何通道的消息都会调到这里。</summary>
    private static async ValueTask OnMessageAsync(SessionMessage message, CancellationToken ct)
    {
        var text = message.Message.As<TextMessage>().Text;
        Console.WriteLine($"  [业务] 收到来自 {message.ChannelId} 的消息：{text}");

        // 收到上报后回一条 ack；回写走「收到消息的那条连接」，无需自己找连接。
        await message.Reply.SendMessageAsync(PayloadMessage.From(new TextMessage("ack")), ct);
        _reportArrived.TrySetResult((message.ChannelId, text));
    }

    private static readonly TaskCompletionSource<(string ChannelId, string Text)> _reportArrived =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<(string ChannelId, string Text)?> WaitForReportAsync(TimeSpan timeout)
    {
        try
        {
            return await _reportArrived.Task.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            return null;
        }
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
}

/// <summary>UTF-8 文本业务消息。</summary>
public sealed record TextMessage(string Text);

/// <summary>把帧载荷按 UTF-8 解码成 <see cref="TextMessage"/>。</summary>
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

/// <summary>2 字节大端长度前缀帧，无握手与心跳，保持示例聚焦在 Session 组合上。</summary>
public sealed class LineKind : IDeviceKind
{
    private readonly int _maxFrameSize;

    public LineKind(in ProtocolContext context) => _maxFrameSize = context.Limits.MaxFrameSize;

    public IProtocolStack CreateProtocol(in ProtocolContext context) => new LineProtocol(_maxFrameSize);
}

/// <summary>一条连接的协议栈：按连接新建。</summary>
public sealed class LineProtocol : IProtocolStack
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
    private string? _reply;

    public DualLinkDevice() => _commandListener = new TcpListener(IPAddress.Loopback, 0);

    public int CommandPort { get; private set; }

    public int ReceivedCommands => Volatile.Read(ref _commands);

    public string? ReceivedReply => _reply;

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

    /// <summary>作为客户端连入 Session 的上报通道并发送一条上报，然后等待应答。</summary>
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

        var header = new byte[2];
        if (await ReadExactAsync(stream, header).ConfigureAwait(false))
        {
            var length = (header[0] << 8) | header[1];
            var reply = new byte[length];
            if (await ReadExactAsync(stream, reply).ConfigureAwait(false))
            {
                _reply = Encoding.UTF8.GetString(reply);
                Console.WriteLine($"  [设备] 收到应答：{_reply}");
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
