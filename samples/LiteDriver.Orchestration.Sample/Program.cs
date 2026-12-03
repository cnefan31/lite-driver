using System.Text.Json;
using LiteDriver.Orchestration;
using LiteDriver.Orchestration.Server;
using LiteDriver.Protocol;

namespace LiteDriver.Orchestration.Sample;

/// <summary>
/// 编排服务样例宿主：注册若干协议种类，启动可视化编排页面。
/// 页面上的增删改保存后热应用，<b>本进程无需重启</b>。
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var port = 8099;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--port" && int.TryParse(args[i + 1], out var parsed))
            {
                port = parsed;
            }
        }

        var protocols = BuildProtocols();

        // 注册编解码器/变换器/处理器/出口，供编排页面上的对应节点选择。
        await using var engine = new OrchestrationEngine(
            protocols,
            codecs: BuildCodecs(),
            // 这三类组件带可执行委托，运行时会被真正调用：
            // 变换改写内容、处理器决定走哪个输出、出口把消息落地。
            transforms:
            [
                new ComponentRegistration(
                    "scale", "数值换算", "把文本里的数字乘以系数（参数列填倍数）",
                    Transform: static ctx =>
                    {
                        ctx.Text = NumberScale.Apply(ctx.Text, ctx.Parameter);
                        return ValueTask.CompletedTask;
                    }),
                new ComponentRegistration(
                    "upper", "转大写", "把文本整体转成大写",
                    Transform: static ctx =>
                    {
                        ctx.Text = ctx.Text.ToUpperInvariant();
                        return ValueTask.CompletedTask;
                    })
            ],
            handlers:
            [
                new ComponentRegistration(
                    "log", "记录并放行", "记一条日志后按成功输出",
                    Handler: static ctx =>
                    {
                        Console.WriteLine($"[handler] {ctx.ChannelId}/{ctx.NodeId}: {ctx.Text}");
                        return ValueTask.FromResult(FlowResult.Ok());
                    }),
                new ComponentRegistration(
                    "echo", "回显加前缀", "在内容前加 [echo] 后按成功输出",
                    Handler: static ctx =>
                        ValueTask.FromResult(FlowResult.Ok("[echo] " + ctx.Text))),
                new ComponentRegistration(
                    "reject", "标记失败", "演示失败分支：结论为失败，消息沿 fail 输出",
                    Handler: static ctx =>
                        ValueTask.FromResult(FlowResult.Fail("rejected: " + ctx.Text)))
            ],
            sinks:
            [
                new ComponentRegistration(
                    "queue", "内存队列", "把消息放进内存队列（进程内可见，样例不额外开查看端点）",
                    Sink: static ctx =>
                    {
                        MessageQueue.Enqueue(ctx.Text);
                        Console.WriteLine($"[sink:queue] {ctx.Text}");
                        return ValueTask.CompletedTask;
                    }),
                new ComponentRegistration(
                    "console", "控制台", "打印到标准输出",
                    Sink: static ctx =>
                    {
                        Console.WriteLine($"[sink] {ctx.Text}");
                        return ValueTask.CompletedTask;
                    })
            ]);

        await using var server = new OrchestrationServer(
            engine,
            new OrchestrationServerOptions
            {
                Host = "127.0.0.1",
                Port = port,
                Title = "LiteDriver 功能编排"
            });

        server.Start();

        Console.WriteLine($"编排控制台已启动： http://127.0.0.1:{server.Port}/");
        Console.WriteLine("在页面上拖拽组件、连线、保存并应用；后端无需重启。");
        Console.WriteLine("按 Ctrl+C 退出。");

        var stop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.TrySetResult(true);
        };

        // 初始化配置一律来自文件，不在代码里硬编码节点。
        // 默认读内置配置；--graph 可指向外部文件覆盖。两者走同一套加载与校验。
        var configFile = GetArg(args, "--graph") ?? DefaultConfigPath();
        if (!File.Exists(configFile))
        {
            Console.Error.WriteLine($"配置文件不存在：{configFile}");
            return 2;
        }

        OrchestrationDocument document;
        try
        {
            document = await OrchestrationDocument.LoadAsync(configFile).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            Console.Error.WriteLine($"配置文件解析失败：{ex.Message}");
            return 2;
        }

        if (document.Graph.Nodes.Count == 0)
        {
            Console.Error.WriteLine(
                $"配置文件 {configFile} 不含任何节点，拒绝启动；请检查是否为正确的编排配置。");
            return 2;
        }

        var applyReport = await engine.ImportDocumentAsync(document).ConfigureAwait(false);
        if (!applyReport.Ok)
        {
            Console.Error.WriteLine(
                $"应用初始配置失败：{string.Join("；", applyReport.Issues.Select(i => i.Message))}");
            return 2;
        }

        Console.WriteLine(
            $"已从 {configFile} 应用初始配置：{document.Graph.Nodes.Count} 节点，rev={applyReport.Revision}");

        await stop.Task.ConfigureAwait(false);
        await server.StopAsync().ConfigureAwait(false);
        Console.WriteLine("已停止。");
        return 0;
    }

    /// <summary>
    /// 内置默认配置：优先用源码目录中的 config/default.json（便于直接编辑），
    /// 发布后回落到程序输出目录下的 config/default.json。
    /// </summary>
    private static string DefaultConfigPath()
    {
        var relative = Path.Combine("config", "default.json");
        var source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../", relative));
        return File.Exists(source) ? source : Path.Combine(AppContext.BaseDirectory, relative);
    }

    private static string? GetArg(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == name)
            {
                return args[i + 1];
            }
        }

        return null;
    }

    /// <summary>注册给编排页面使用的编解码器。</summary>
    private static List<CodecRegistration> BuildCodecs() =>
    [
        new CodecRegistration(
            "text",
            "文本编解码",
            "长度前缀协议下取载荷按 UTF-8 转成文本消息",
            static ctx => new TextCodec(ctx))
    ];

    /// <summary>
    /// 注册给编排页面使用的协议种类。
    /// <para>
    /// 前三个直接复用库内置实现（<see cref="LengthPrefixKind"/>、
    /// <see cref="TerminatorKind"/>、<see cref="FixedLengthKind"/>），
    /// 它们的参数键与库中一致，前端配置会经 <c>KindSettings</c> 真正下发。
    /// 样例不再重复实现同一套协议——那只会让用户以为要抄这些代码。
    /// </para>
    /// <para>
    /// 只有「带握手与心跳的行协议」保留为本样例的自定义扩展示范，
    /// 因为库内置的 <see cref="TerminatorKind"/> 不包含会话初始化与心跳。
    /// </para>
    /// </summary>
    private static List<ProtocolRegistration> BuildProtocols() =>
    [
        new ProtocolRegistration(
            "length-prefix",
            "长度前缀",
            "帧 = N 字节长度前缀 + 载荷。前缀字节数、大小端、是否含头都可配。",
            [
                new ProtocolField(LengthPrefixKind.PrefixBytesKey, "前缀字节数", "2", "2", "只支持 1、2、4"),
                new ProtocolField(LengthPrefixKind.BigEndianKey, "大端", "true", "true", "true/false"),
                new ProtocolField(LengthPrefixKind.LengthIncludesHeaderKey, "前缀含自身", "false", "false", "true/false")
            ],
            static ctx => new LengthPrefixKind(ctx),
            LengthPrefixKind.ValidateSettings),

        new ProtocolRegistration(
            "line-terminator",
            "终止符",
            "帧 = 载荷 + 终止符。终止符用十六进制配置，可选择是否把终止符一并交付。",
            [
                new ProtocolField(TerminatorKind.TerminatorKey, "终止符", "0d0a", "0d0a", "十六进制，1..8 字节"),
                new ProtocolField(TerminatorKind.IncludeTerminatorKey, "交付含终止符", "false", "false", "true/false")
            ],
            static ctx => new TerminatorKind(ctx),
            TerminatorKind.ValidateSettings),

        new ProtocolRegistration(
            "line-handshake",
            "行协议（握手+心跳）",
            "帧 = 载荷 + \\n；客户端连上后发 HELLO 等 OK，并定时 PING/PONG。演示 ISessionInitializer 与 IHeartbeatPolicy 的接法。",
            [new ProtocolField("terminator", "终止符", "0a", "0a", "十六进制，默认 \\n")],
            static ctx => new LineKind(ctx),
            null),

        new ProtocolRegistration(
            "fixed-length",
            "固定长度",
            "每帧固定 N 字节，不足补空格。帧长度可配。",
            [new ProtocolField(FixedLengthKind.FrameLengthKey, "帧长度", "16", "16", "固定帧字节数")],
            static ctx => new FixedLengthKind(ctx),
            null),

        new ProtocolRegistration(
            "stx-etx",
            "起始/结束标记",
            "帧 = 起始标记 + 数据 + 结束标记。标记用十六进制配置，至少配一个。",
            [
                new ProtocolField("start", "起始标记", "02", "02", "十六进制，如 02；留空表示不限制起始"),
                new ProtocolField("end", "结束标记", "03", "03", "十六进制，如 03ff；留空表示不限制结束")
            ],
            static ctx => new DelimitedKind(ctx),
            DelimitedKind.ValidateSettings)
    ];
}

/// <summary>样例用的内存队列，供「出口」节点落地消息，便于验证链路真的跑到了终点。</summary>
/// <summary>把文本里的每个数字乘以系数，用于演示变换节点。</summary>
internal static class NumberScale
{
    /// <summary>返回替换后的文本；系数非法时原样返回。</summary>
    public static string Apply(string text, string factorText) =>
        double.TryParse(factorText, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var factor)
            ? System.Text.RegularExpressions.Regex.Replace(
                text,
                @"-?\d+(?:\.\d+)?",
                m => double.TryParse(m.Value, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var v)
                    ? (v * factor).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
                    : m.Value)
            : text;
}

/// <summary>样例用的内存队列，供「出口」节点落地消息，便于验证链路真的跑到了终点。</summary>
public static class MessageQueue
{
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> Items = new();

    /// <summary>放入一条消息。</summary>
    public static void Enqueue(string text)
    {
        Items.Enqueue(text);
        // 只保留最近若干条，避免长时间运行无限增长。
        while (Items.Count > 200 && Items.TryDequeue(out _))
        {
        }
    }

    /// <summary>取出当前全部消息（不清空）。</summary>
    public static string[] Snapshot() => [.. Items];

    /// <summary>清空。</summary>
    public static void Clear()
    {
        while (Items.TryDequeue(out _))
        {
        }
    }
}

/// <summary>行协议：\n 分隔，带握手与心跳。</summary>
public sealed class LineKind : IDeviceKind
{
    private readonly int _maxFrameSize;

    public LineKind(in ProtocolContext context) => _maxFrameSize = context.Limits.MaxFrameSize;

    public IProtocolStack CreateProtocol(in ProtocolContext context) =>
        new LineProtocol(_maxFrameSize, context.Direction);
}

/// <summary>行协议栈。</summary>
public sealed class LineProtocol : IProtocolStack
{
    private readonly TerminatorFrameEncoder _encoder = new("\n"u8);
    private readonly TerminatorFrameDecoder _decoder;
    private readonly LineHandshake? _handshake;

    public LineProtocol(int maxFrameSize, ConnectionDirection direction)
    {
        _decoder = new TerminatorFrameDecoder("\n"u8, includeTerminator: false, maxFrameSize);
        _handshake = direction == ConnectionDirection.Client ? new LineHandshake() : null;
    }

    public IFrameDecoder Decoder => _decoder;

    public IFrameEncoder Encoder => _encoder;

    public ISessionInitializer? Initializer => _handshake;

    public IHeartbeatPolicy? Heartbeat { get; } = new LineHeartbeat();

    public IResponsePolicy Response { get; } = new NextFrameResponsePolicy();
}

/// <summary>行协议握手。</summary>
public sealed class LineHandshake : ISessionInitializer
{
    public void WriteHandshake(System.Buffers.IBufferWriter<byte> writer)
    {
        "HELLO"u8.CopyTo(writer.GetSpan(5));
        writer.Advance(5);
    }

    public HandshakeVerdict Inspect(ReadOnlySpan<byte> frame) =>
        frame.SequenceEqual("OK"u8) ? HandshakeVerdict.Completed
        : frame.StartsWith("FAIL"u8) ? HandshakeVerdict.Rejected
        : HandshakeVerdict.Pending;

    public void OnHandshakeCompleted()
    {
    }
}

/// <summary>行协议心跳。</summary>
public sealed class LineHeartbeat : IHeartbeatPolicy
{
    public void WriteProbe(long sequence, System.Buffers.IBufferWriter<byte> writer)
    {
        "PING"u8.CopyTo(writer.GetSpan(4));
        writer.Advance(4);
    }

    public bool IsProbeResponse(ReadOnlySpan<byte> frame) => frame.SequenceEqual("PONG"u8);
}

/// <summary>示例编解码器：长度前缀帧的载荷按 UTF-8 解码，并支持从纯文本构造消息。</summary>
public sealed class TextCodec : IPayloadCodec, ITextPayloadCodec
{
    public TextCodec(PayloadCodecContext ctx) => _ = ctx;

    /// <inheritdoc />
    public string CodecId => "text";

    /// <inheritdoc />
    public PayloadMessage Decode(ReadOnlySpan<byte> frame)
    {
        // 长度前缀协议：前 2 字节是帧体长度。
        var payload = frame.Length > 2 ? frame[2..] : default;
        return PayloadMessage.From(new TextMessage(System.Text.Encoding.UTF8.GetString(payload)), "text");
    }

    /// <inheritdoc />
    public PayloadMessage FromText(string text) => PayloadMessage.From(new TextMessage(text), "text");

    /// <inheritdoc />
    public void Encode(PayloadMessage message, System.Buffers.IBufferWriter<byte> writer)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(message.As<TextMessage>().Text);
        bytes.CopyTo(writer.GetSpan(bytes.Length));
        writer.Advance(bytes.Length);
    }
}

/// <summary>示例业务消息。</summary>
/// <summary>
/// 样例业务消息。实现 <see cref="IFlowTextProvider"/>，
/// 编排链路才能读到真实文本（否则只能拿到默认 ToString）。
/// </summary>
public sealed record TextMessage(string Text) : IFlowTextProvider
{
    /// <inheritdoc />
    public string FlowText => Text;
}
