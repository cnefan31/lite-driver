using System.Net;
using System.Text;
using System.Net.Sockets;
using LiteDriver.Configuration;
using LiteDriver.Orchestration;
using LiteDriver.Protocol;
using Xunit;

namespace LiteDriver.Tests;

/// <summary>
/// 编排引擎的热应用行为：端口回写稳定、改端口时旧监听释放、清空图时资源回收。
/// <para>
/// 这些是「拖拽即热生效」的实际语义，此前只有手工实测，没有回归防线。
/// </para>
/// </summary>
public sealed class OrchestrationEngineTests
{
    private static OrchestrationEngine NewEngine() => new(
        [
            new ProtocolRegistration(
                "length-prefix",
                "长度前缀",
                "2 字节大端",
                [],
                static ctx => new LengthPrefixKind(ctx),
                LengthPrefixKind.ValidateSettings)
        ],
        [
            new CodecRegistration(
                "text",
                "文本",
                "载荷按 UTF-8 解码",
                static ctx => new PassThroughTextCodec(ctx))
        ],
        sinks: [new ComponentRegistration("queue", "内存队列", "送入内存队列")]);

    /// <summary>最简可编译图：服务端 → 解码器 → 出口。</summary>
    private static OrchestrationGraph GraphFor(int port) => new()
    {
        Nodes =
        [
            new GraphNode
            {
                Id = "srv", NodeType = "server", Label = "服务端", X = 40, Y = 40,
                Settings = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["kindId"] = "length-prefix",
                    ["host"] = "127.0.0.1",
                    ["port"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["maxSessions"] = "4"
                }
            },
            new GraphNode
            {
                Id = "dec", NodeType = "decoder", Label = "解码", X = 380, Y = 40,
                Settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["codecId"] = "text" }
            },
            new GraphNode
            {
                Id = "snk", NodeType = "sink", Label = "出口", X = 720, Y = 40,
                Settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["sinkId"] = "queue" }
            }
        ],
        Edges =
        [
            new GraphEdge { Id = "e1", From = "srv", FromPort = "out", To = "dec", ToPort = "in" },
            new GraphEdge { Id = "e2", From = "dec", FromPort = "out", To = "snk", ToPort = "in" }
        ]
    };

    private static bool CanConnect(int port)
    {
        try
        {
            using var client = new TcpClient();
            return client.ConnectAsync(IPAddress.Loopback, port).Wait(TimeSpan.FromSeconds(2)) &&
                   client.Connected;
        }
        catch (Exception ex) when (ex is SocketException or AggregateException)
        {
            return false;
        }
    }

    private static int GetBoundPort(OrchestrationEngine engine)
    {
        var status = engine.Status();
        return status.Nodes.FirstOrDefault(n => n.Id == "srv")?.Port ?? 0;
    }

    [Fact]
    public async Task Should_ApplyGraphAndListenOnRealPort()
    {
        await using var engine = NewEngine();

        var report = await engine.ApplyAsync(GraphFor(0));

        Assert.True(report.Ok, string.Join("；", report.Issues.Select(i => i.Message)));
        var port = GetBoundPort(engine);
        Assert.True(port > 0, "应用后应绑定真实端口");
        Assert.True(CanConnect(port), "端口应可连接");
    }

    [Fact]
    public async Task Should_KeepPortStableWhenReapplyingSameGraph()
    {
        // Port=0 时必须把实际端口回写进图，否则每次应用都会被判定为变化而漂移。
        await using var engine = NewEngine();

        await engine.ApplyAsync(GraphFor(0));
        var first = GetBoundPort(engine);
        Assert.True(first > 0);

        var second = await engine.ApplyAsync(engine.CurrentGraph);

        Assert.True(second.Ok);
        // 端口回写后签名一致，必须判定为未变——否则用户每点一次「保存并应用」
        // 都会白白断链重连，热更新就失去意义。
        Assert.Equal(1, second.Unchanged);
        Assert.Equal(0, second.Updated);
        Assert.Equal(0, second.Added);
        Assert.Equal(first, GetBoundPort(engine));
    }

    [Fact]
    public async Task Should_ReleaseOldListenerWhenPortChanges()
    {
        // 改端口必须真的关掉旧监听，否则是资源泄漏。
        await using var engine = NewEngine();

        await engine.ApplyAsync(GraphFor(0));
        var oldPort = GetBoundPort(engine);
        Assert.True(oldPort > 0);
        Assert.True(CanConnect(oldPort));

        // 切到一个固定新端口。
        var target = FreePort();
        var report = await engine.ApplyAsync(GraphFor(target));

        Assert.True(report.Ok, string.Join("；", report.Issues.Select(i => i.Message)));
        Assert.True(CanConnect(target), "新端口应可连接");
        Assert.False(CanConnect(oldPort), "旧端口必须释放");
    }

    /// <summary>取一个当前空闲的端口。</summary>
    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public async Task Should_ReleasePortWhenGraphCleared()
    {
        await using var engine = NewEngine();

        await engine.ApplyAsync(GraphFor(0));
        var port = GetBoundPort(engine);
        Assert.True(CanConnect(port));

        var report = await engine.ApplyAsync(new OrchestrationGraph());

        Assert.True(report.Ok);
        Assert.Equal(1, report.Removed);
        Assert.False(CanConnect(port), "清空图后端口必须释放");
        Assert.False(engine.Status().Running);
    }

    [Fact]
    public async Task Should_RejectGraphWithUnconnectedRequiredPort()
    {
        // 删掉设备节点会让下游解码器失去输入，必须被拒而不是带病应用。
        await using var engine = NewEngine();
        await engine.ApplyAsync(GraphFor(0));

        var broken = new OrchestrationGraph
        {
            Nodes =
            [
                new GraphNode
                {
                    Id = "dec", NodeType = "decoder", Label = "解码",
                    Settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["codecId"] = "text" }
                },
                new GraphNode
                {
                    Id = "snk", NodeType = "sink", Label = "出口",
                    Settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["sinkId"] = "queue" }
                }
            ],
            Edges = [new GraphEdge { Id = "e2", From = "dec", FromPort = "out", To = "snk", ToPort = "in" }]
        };

        var report = await engine.ApplyAsync(broken);

        Assert.False(report.Ok);
        Assert.Contains(report.Issues, i => i.Code == "port_required_unconnected");
    }

    [Fact]
    public async Task Should_KeepPreviousGraphServingWhenApplyFails()
    {
        await using var engine = NewEngine();
        await engine.ApplyAsync(GraphFor(0));
        var port = GetBoundPort(engine);
        var revisionBefore = engine.Status().Revision;

        var report = await engine.ApplyAsync(new OrchestrationGraph
        {
            Nodes = [new GraphNode { Id = "x", NodeType = "client", Label = "孤立", Settings = new() { ["kindId"] = "" } }]
        });

        Assert.False(report.Ok);
        // 失败的配置不应影响正在服务的链路。
        Assert.Equal(revisionBefore, engine.Status().Revision);
        Assert.True(CanConnect(port), "失败的变更必须保留上一次成功的配置");
    }

    [Fact]
    public async Task Should_DeploySessionsFromExportedDocument()
    {
        // 导出 → 导入闭环：导出的文档重新导入后仍应正常服务。
        await using var engine = NewEngine();
        await engine.ApplyAsync(GraphFor(0));

        var document = engine.ExportDocument("ci");
        Assert.True(document.IsRunnable);

        var report = await engine.ImportDocumentAsync(document);
        Assert.True(report.Ok, string.Join("；", report.Issues.Select(i => i.Message)));
        Assert.True(CanConnect(GetBoundPort(engine)));
    }

    /// <summary>最小 codec：把帧载荷按 UTF-8 当作文本，供图编译通过即可。</summary>
    private sealed class PassThroughTextCodec : IPayloadCodec, ITextPayloadCodec
    {
        public PassThroughTextCodec(PayloadCodecContext ctx) => _ = ctx;

        public string CodecId => "text";

        // length-prefix 协议：前 2 字节是长度前缀，业务载荷在其后。
        public PayloadMessage Decode(ReadOnlySpan<byte> frame) =>
            PayloadMessage.From(
                new TextPayload(System.Text.Encoding.UTF8.GetString(frame.Length > 2 ? frame[2..] : default)),
                "text");

        public void Encode(PayloadMessage message, System.Buffers.IBufferWriter<byte> writer)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(message.As<TextPayload>().Text);
            bytes.CopyTo(writer.GetSpan(bytes.Length));
            writer.Advance(bytes.Length);
        }

        // 编排链路把文本还原成消息时用到；缺了它编码阶段拿不到内容。
        public PayloadMessage FromText(string text) => PayloadMessage.From(new TextPayload(text), "text");
    }

    /// <summary>测试用文本载荷，实现文本提供者让编排链路能读写真实内容。</summary>
    public sealed record TextPayload(string Text) : IFlowTextProvider
    {
        /// <inheritdoc />
        public string FlowText => Text;
    }

    [Fact]
    public async Task Should_PassNodeKindSettingsIntoSession()
    {
        // 前端为协议种类声明的参数必须真正下发到 Session。
        // 此前编译器从不生成 KindSettings，配了也不生效——声明与实现脱节。
        var engine = new OrchestrationEngine(
            [
                new ProtocolRegistration(
                    "length-prefix", "长度前缀", "可配",
                    [
                        new ProtocolField(LengthPrefixKind.PrefixBytesKey, "前缀字节数", "2", "2", "1|2|4"),
                        new ProtocolField(LengthPrefixKind.BigEndianKey, "大端", "true", "true", "true/false")
                    ],
                    static ctx => new LengthPrefixKind(ctx),
                    LengthPrefixKind.ValidateSettings)
            ],
            codecs: [new CodecRegistration("text", "文本", "UTF-8 文本", static ctx => new PassThroughTextCodec(ctx))],
            sinks: [new ComponentRegistration("queue", "队列", "内存队列")]);

        await using var _ = engine;

        var graph = GraphFor(0);
        // 图里配成 4 字节小端。
        foreach (var node in graph.Nodes.Where(n => n.NodeType == "server"))
        {
            node.Settings[LengthPrefixKind.PrefixBytesKey] = "4";
            node.Settings[LengthPrefixKind.BigEndianKey] = "false";
        }

        var report = await engine.ApplyAsync(graph);
        Assert.True(report.Ok, string.Join("；", report.Issues.Select(i => i.Message)));

        // 导出的会话配置里必须带上这两个参数。
        var document = engine.ExportDocument("k");
        var descriptor = Assert.Single(document.Sessions!);
        Assert.NotNull(descriptor.KindSettings);
        Assert.Equal(4, descriptor.KindSettings!.Value.GetProperty("prefixBytes").GetInt32());
        Assert.False(descriptor.KindSettings!.Value.GetProperty("bigEndian").GetBoolean());
    }

    [Fact]
    public async Task Should_OmitKindSettingsWhenKindDeclaresNoFields()
    {
        // 种类无参数时不下发空对象，避免把无关设置混进去。
        await using var engine = NewEngine();

        var report = await engine.ApplyAsync(GraphFor(0));
        Assert.True(report.Ok);

        var descriptor = Assert.Single(engine.ExportDocument("n").Sessions!);
        Assert.Null(descriptor.KindSettings);
    }

    [Fact]
    public async Task Should_NotTreatCommonNodeSettingsAsKindSettings()
    {
        // kindId / endpoints 这类通用设置不能被当成协议私有参数下发。
        await using var engine = new OrchestrationEngine(
            [
                new ProtocolRegistration(
                    "length-prefix", "长度前缀", "可配",
                    [new ProtocolField(LengthPrefixKind.PrefixBytesKey, "前缀字节数", "2", "2", "1|2|4")],
                    static ctx => new LengthPrefixKind(ctx),
                    LengthPrefixKind.ValidateSettings)
            ],
            codecs: [new CodecRegistration("text", "文本", "UTF-8 文本", static ctx => new PassThroughTextCodec(ctx))],
            sinks: [new ComponentRegistration("queue", "队列", "内存队列")]);

        var graph = GraphFor(0);
        var report = await engine.ApplyAsync(graph);
        Assert.True(report.Ok);

        var descriptor = Assert.Single(engine.ExportDocument("c").Sessions!);
        // 图上没填 prefixBytes，就不该生成 KindSettings。
        Assert.Null(descriptor.KindSettings);
    }

    /// <summary>
    /// 发一帧到服务端节点，返回写回的字节。用于验证数据流是否真的执行。
    /// </summary>
    private static async Task<byte[]> SendAndReadBackAsync(OrchestrationEngine engine, byte[] payload)
    {
        var port = GetBoundPort(engine);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);

        // 先等服务端接收连接，再发帧——否则回写可能撞上 no-active-connection。
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && engine.Status().InboundSessions == 0)
        {
            await Task.Delay(20);
        }

        var stream = client.GetStream();
        var frame = new byte[2 + payload.Length];
        frame[0] = (byte)(payload.Length >> 8);
        frame[1] = (byte)payload.Length;
        payload.CopyTo(frame, 2);
        await stream.WriteAsync(frame);
        await stream.FlushAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var header = new byte[2];
        await stream.ReadExactlyAsync(header, cts.Token);
        var length = (header[0] << 8) | header[1];
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cts.Token);
        return body;
    }

    /// <summary>构造 服务端 → 解码器 → [中间节点] → 编码器 → 服务端.tx 的图。</summary>
    private static OrchestrationGraph LoopGraph(GraphNode? middle, string middleOutPort = "ok")
    {
        var nodes = new List<GraphNode>
        {
            new()
            {
                Id = "srv", NodeType = "server", Label = "服务端",
                Settings = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["kindId"] = "length-prefix", ["host"] = "127.0.0.1", ["port"] = "0", ["maxSessions"] = "4"
                }
            },
            new()
            {
                Id = "dec", NodeType = "decoder", Label = "解码",
                Settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["codecId"] = "text" }
            },
            new()
            {
                Id = "enc", NodeType = "encoder", Label = "编码",
                Settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["codecId"] = "text" }
            }
        };

        var edges = new List<GraphEdge>
        {
            new() { Id = "e1", From = "srv", FromPort = "out", To = "dec", ToPort = "in" },
            new() { Id = "e4", From = "enc", FromPort = "out", To = "srv", ToPort = "tx" }
        };

        if (middle is null)
        {
            edges.Add(new GraphEdge { Id = "e2", From = "dec", FromPort = "out", To = "enc", ToPort = "in" });
        }
        else
        {
            nodes.Add(middle);
            edges.Add(new GraphEdge { Id = "e2", From = "dec", FromPort = "out", To = middle.Id, ToPort = "in" });
            edges.Add(new GraphEdge
            {
                Id = "e3", From = middle.Id, FromPort = middleOutPort, To = "enc", ToPort = "in"
            });
        }

        return new OrchestrationGraph { Nodes = nodes, Edges = edges };
    }

    private static OrchestrationEngine FlowEngine(
        ComponentRegistration? transform = null,
        ComponentRegistration? handler = null,
        ComponentRegistration? sink = null) =>
        new(
            [
                new ProtocolRegistration(
                    "length-prefix", "长度前缀", "可配",
                    [],
                    static ctx => new LengthPrefixKind(ctx),
                    LengthPrefixKind.ValidateSettings)
            ],
            codecs: [new CodecRegistration("text", "文本", "UTF-8", static ctx => new PassThroughTextCodec(ctx))],
            transforms: transform is null ? [] : [transform],
            handlers: handler is null ? [] : [handler],
            sinks: sink is null ? [] : [sink]);

    [Fact]
    public async Task Should_ExecuteTransformNode()
    {
        // 变换节点必须真的执行，否则图是装饰。
        await using var engine = FlowEngine(transform: new ComponentRegistration(
            "upper", "转大写", "测试",
            Transform: static ctx =>
            {
                ctx.Text = ctx.Text.ToUpperInvariant();
                return ValueTask.CompletedTask;
            }));

        var middle = new GraphNode
        {
            Id = "tr", NodeType = "transform", Label = "变换",
            Settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["transformId"] = "upper" }
        };

        var report = await engine.ApplyAsync(LoopGraph(middle, "out"));
        Assert.True(report.Ok, string.Join("；", report.Issues.Select(i => i.Message)));

        var body = await SendAndReadBackAsync(engine, Encoding.ASCII.GetBytes("hello"));
        Assert.Equal("HELLO", Encoding.ASCII.GetString(body));
    }

    [Fact]
    public async Task Should_ExecuteHandlerAndUseItsVerdict()
    {
        // 处理器返回失败时，消息必须沿 fail 输出，而不是 ok。
        await using var engine = FlowEngine(handler: new ComponentRegistration(
            "reject", "标记失败", "测试",
            Handler: static ctx => ValueTask.FromResult(FlowResult.Fail("rejected:" + ctx.Text))));

        var middle = new GraphNode
        {
            Id = "h", NodeType = "handler", Label = "处理",
            Settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["handlerId"] = "reject" }
        };

        var report = await engine.ApplyAsync(LoopGraph(middle, "fail"));
        Assert.True(report.Ok, string.Join("；", report.Issues.Select(i => i.Message)));

        var body = await SendAndReadBackAsync(engine, Encoding.ASCII.GetBytes("x"));
        Assert.Equal("rejected:x", Encoding.ASCII.GetString(body));
    }

    [Fact]
    public async Task Should_ExecuteSinkNodeAndStopLink()
    {
        // 出口节点必须被调用，且是链路终点。
        var received = new List<string>();
        await using var engine = FlowEngine(sink: new ComponentRegistration(
            "memory", "内存", "测试",
            Sink: ctx =>
            {
                lock (received)
                {
                    received.Add(ctx.Text);
                }

                return ValueTask.CompletedTask;
            }));

        var graph = new OrchestrationGraph
        {
            Nodes =
            [
                new()
                {
                    Id = "srv", NodeType = "server", Label = "服务端",
                    Settings = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["kindId"] = "length-prefix", ["host"] = "127.0.0.1", ["port"] = "0", ["maxSessions"] = "4"
                    }
                },
                new()
                {
                    Id = "dec", NodeType = "decoder", Label = "解码",
                    Settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["codecId"] = "text" }
                },
                new()
                {
                    Id = "snk", NodeType = "sink", Label = "出口",
                    Settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["sinkId"] = "memory" }
                }
            ],
            Edges =
            [
                new() { Id = "e1", From = "srv", FromPort = "out", To = "dec", ToPort = "in" },
                new() { Id = "e2", From = "dec", FromPort = "out", To = "snk", ToPort = "in" }
            ]
        };

        var report = await engine.ApplyAsync(graph);
        Assert.True(report.Ok, string.Join("；", report.Issues.Select(i => i.Message)));

        var port = GetBoundPort(engine);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        var payload = Encoding.ASCII.GetBytes("sink-me");
        var frame = new byte[2 + payload.Length];
        frame[0] = (byte)(payload.Length >> 8);
        frame[1] = (byte)payload.Length;
        payload.CopyTo(frame, 2);
        await stream.WriteAsync(frame);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            lock (received)
            {
                if (received.Count > 0)
                {
                    break;
                }
            }

            await Task.Delay(20);
        }

        lock (received)
        {
            Assert.Contains("sink-me", received);
        }
    }

    [Fact]
    public async Task Should_NotDoubleFrameWhenEncoding()
    {
        // encoder 产出纯载荷，写回时由分帧器统一加头，不能出现两层前缀。
        await using var engine = FlowEngine();
        var report = await engine.ApplyAsync(LoopGraph(middle: null));
        Assert.True(report.Ok);

        var body = await SendAndReadBackAsync(engine, Encoding.ASCII.GetBytes("abc"));
        // 回写内容应正好是原文，长度由分帧器加的那一层决定。
        Assert.Equal("abc", Encoding.ASCII.GetString(body));
    }

    [Fact]
    public async Task Should_SkipComponentWithoutDelegateAndKeepLinkAlive()
    {
        // 只给 id 不给委托的组件：跳过但不中断链路。
        await using var engine = FlowEngine(transform: new ComponentRegistration("noop", "空壳", "无委托"));
        var middle = new GraphNode
        {
            Id = "tr", NodeType = "transform", Label = "变换",
            Settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["transformId"] = "noop" }
        };

        var report = await engine.ApplyAsync(LoopGraph(middle, "out"));
        Assert.True(report.Ok);

        var body = await SendAndReadBackAsync(engine, Encoding.ASCII.GetBytes("pass"));
        Assert.Equal("pass", Encoding.ASCII.GetString(body));
    }

    [Fact]
    public void Should_NotClampNodeCoordinatesToZero()
    {
        // 无限画布：节点坐标必须允许负数。历史上出现过 Math.max(0, ...) 钳制，
        // 导致原点左上方成为死区。前端源码里不得再出现坐标钳制。
        var html = File.ReadAllText(FindIndexHtml());

        // 拖动赋值必须是直加的，不能包 Math.max(0, ...)。
        Assert.Contains("n.x = drag.ox + (ev.clientX - drag.startX)", html);
        Assert.Contains("n.y = drag.oy + (ev.clientY - drag.startY)", html);
        Assert.DoesNotContain("n.x = Math.max(0", html);
        Assert.DoesNotContain("n.y = Math.max(0", html);
    }

    [Fact]
    public void Should_LetWorldOverflowSoNegativeCoordinatesAreVisible()
    {
        // 负坐标节点落在 world 盒子外，必须靠 overflow:visible 才能渲染出来。
        // world 本身需要有尺寸（否则平移等命中会失效），关键是溢出不被裁剪。
        var html = File.ReadAllText(FindIndexHtml());

        var worldRule = html[html.IndexOf(".world{", StringComparison.Ordinal)..];
        worldRule = worldRule[..worldRule.IndexOf('}', StringComparison.Ordinal)];

        Assert.Contains("overflow:visible", worldRule);
        // 平移改绑 wrap 后，world 需要可命中区域，不能是 0 尺寸。
        Assert.DoesNotContain("width:0", worldRule);
        Assert.DoesNotContain("height:0", worldRule);
    }

    /// <summary>定位内嵌的前端页面源文件。</summary>
    private static string FindIndexHtml()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(
                dir.FullName, "src", "LiteDriver.Orchestration", "wwwroot", "index.html");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException("找不到 wwwroot/index.html");
    }

    [Fact]
    public async Task Should_UseSameHandlerVerdictOnManualProcessAndAutoFlow()
    {
        // 同一个处理器节点：自动数据流与页面「模拟处理」必须得出同一个结论。
        // 此前手动 process 按 mode 静态枚举解释，自动链路按委托解释，两套语义。
        await using var engine = FlowEngine(handler: new ComponentRegistration(
            "reject", "标记失败", "测试",
            Handler: static ctx => ValueTask.FromResult(FlowResult.Fail("rejected:" + ctx.Text))));

        var middle = new GraphNode
        {
            Id = "h", NodeType = "handler", Label = "处理",
            // 故意配成 mode=log：旧的静态语义会走 ok，委托应统一返回 fail。
            Settings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["handlerId"] = "reject", ["mode"] = "log"
            }
        };

        var report = await engine.ApplyAsync(LoopGraph(middle, "fail"));
        Assert.True(report.Ok, string.Join("；", report.Issues.Select(i => i.Message)));

        // 自动链路：回写内容带 rejected 前缀，证明走的是委托而非 mode。
        var auto = await SendAndReadBackAsync(engine, Encoding.ASCII.GetBytes("auto"));
        Assert.StartsWith("rejected:", Encoding.ASCII.GetString(auto));

        // 手动路径也要按委托的 fail 结论路由。
        // 这里只断言「确实尝试向 fail 的下游发送」——连接关闭导致写失败属预期，
        // 关键是不会出现「按 mode=log 走 ok」的旧静态语义。
        var manual = await engine.ProcessTextAsync("h", "manual");
        Assert.NotEmpty(manual);
        Assert.DoesNotContain(manual, r => r.Status == SendStatus.InvalidNode);
    }

    [Fact]
    public async Task Should_FallBackToModeWhenHandlerHasNoDelegate()
    {
        // 旧图只有 mode、没有可执行委托时，仍按 mode=fail 走失败分支。
        await using var engine = FlowEngine(handler: new ComponentRegistration("legacy", "旧处理器", "无委托"));

        var middle = new GraphNode
        {
            Id = "h", NodeType = "handler", Label = "处理",
            Settings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["handlerId"] = "legacy", ["mode"] = "fail"
            }
        };

        var report = await engine.ApplyAsync(LoopGraph(middle, "fail"));
        Assert.True(report.Ok);

        var body = await SendAndReadBackAsync(engine, Encoding.ASCII.GetBytes("legacy"));
        Assert.StartsWith("rejected:", Encoding.ASCII.GetString(body));
    }

    [Fact]
    public async Task Should_DeclaredHeartbeatParamsReachSession()
    {
        // 心跳开关之外，间隔/失联次数/静默上限/探测超时都必须可配并可下发。
        // 此前字段只有 heartbeatEnabled，其余四个参数写死默认值，配了没入口。
        await using var engine = NewEngine();

        var graph = GraphFor(0);
        var srv = graph.Nodes.First(n => n.NodeType == "server");
        srv.Settings["heartbeatEnabled"] = "true";
        srv.Settings["heartbeatIntervalMs"] = "1234";
        srv.Settings["heartbeatMisses"] = "7";
        srv.Settings["heartbeatSilentMs"] = "8888";
        srv.Settings["heartbeatResponseTimeoutMs"] = "999";

        var report = await engine.ApplyAsync(graph);
        Assert.True(report.Ok, string.Join("；", report.Issues.Select(i => i.Message)));

        var hb = Assert.Single(engine.ExportDocument("hb").Sessions!).Heartbeat;
        Assert.True(hb.Enabled);
        Assert.Equal(1234, hb.IntervalMs);
        Assert.Equal(7, hb.Misses);
        Assert.Equal(8888, hb.SilentMs);
        Assert.Equal(999, hb.ResponseTimeoutMs);
    }

    [Fact]
    public void Should_DeclareHeartbeatParamsOnBothDeviceNodeTypes()
    {
        // 节点类型必须声明这四个字段，否则前端根本无处可填。
        var source = File.ReadAllText(Path.Combine(
            Path.GetDirectoryName(FindIndexHtml())!, "..", "BuiltInNodeTypes.cs"));

        foreach (var key in new[]
                 {
                     "heartbeatIntervalMs", "heartbeatMisses",
                     "heartbeatSilentMs", "heartbeatResponseTimeoutMs"
                 })
        {
            Assert.Contains(key, source);
        }
    }

    [Fact]
    public void Should_BindCanvasPanningToViewportNotWorld()
    {
        // 平移必须绑在始终占满视口的 wrap 上，不能绑在 world：
        // world 若为 0 尺寸（为了让负坐标节点可见），绑在它上面的空白处按下
        // 收不到事件，画布就拖不动了。这是曾经引入又修掉的回归。
        var html = File.ReadAllText(FindIndexHtml());

        Assert.Contains("wrap.addEventListener('pointerdown', ev => {", html);
        Assert.Contains("wrap.addEventListener('pointermove', ev => {", html);
        Assert.Contains("wrap.addEventListener('pointerup', async ev => {", html);
        Assert.DoesNotContain("world.addEventListener('pointerdown'", html);
    }

    [Fact]
    public void Should_UseScreenToWorldForDropPlacement()
    {
        // 新增节点的落点必须经 screenToWorld 换算，
        // 否则视图平移/缩放后位置错乱，往左放置会失败。
        var html = File.ReadAllText(FindIndexHtml());
        var drop = html[html.IndexOf("wrap.addEventListener('drop'", StringComparison.Ordinal)..];
        drop = drop[..drop.IndexOf("});", StringComparison.Ordinal)];

        Assert.Contains("screenToWorld(ev.clientX, ev.clientY)", drop);
        Assert.DoesNotContain("ev.clientX - r.left", drop);
    }

    [Fact]
    public void Should_LoadInitialGraphFromConfigFileNotHardcodedCode()
    {
        // 样例初始化必须来自配置文件，而不是前端或 C# 里硬编码节点。
        var html = File.ReadAllText(FindIndexHtml());
        Assert.Contains("初始图一律来自后端", html);
        // 前端不应再自己造示例节点。
        Assert.DoesNotContain("const c = mk('client'", html);

        var sampleDir = Path.Combine(
            Path.GetDirectoryName(FindIndexHtml())!, "..", "..", "..", "samples",
            "LiteDriver.Orchestration.Sample");
        var config = Path.Combine(sampleDir, "config", "default.json");
        Assert.True(File.Exists(config), "样例必须自带默认配置文件");

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(config));
        var nodes = doc.RootElement.GetProperty("graph").GetProperty("nodes");
        Assert.True(nodes.GetArrayLength() > 0, "默认配置必须含节点");
    }

    [Fact]
    public void Should_ProvideUndoRedoInEditor()
    {
        // 编辑器必须有撤销/重做，否则误删节点无法恢复。
        var html = File.ReadAllText(FindIndexHtml());

        Assert.Contains("id=\"btnUndo\"", html);
        Assert.Contains("id=\"btnRedo\"", html);
        Assert.Contains("function snapshot()", html);
        Assert.Contains("function undo()", html);
        Assert.Contains("function redo()", html);
        // 输入框内不应拦截普通按键，但撤销快捷键要在画布交互区生效。
        Assert.Contains("e.key.toLowerCase() === 'z'", html);
    }

    [Fact]
    public async Task Should_NotReportPhantomBytesFromIntermediateNodes()
    {
        // 手动处理路由的结果里，中间节点（encoder/transform/sink）不应虚报 Sent 0B。
        // 真实写出只由末尾设备节点报告，否则页面会显示「已路由」但什么都没发。
        await using var engine = FlowEngine();
        var report = await engine.ApplyAsync(LoopGraph(middle: null));
        Assert.True(report.Ok);

        var results = await engine.ProcessTextAsync("srv", "x");
        // 图里 srv 既是入口也是出口；结果不应含中间节点的 0B 成功记录。
        Assert.DoesNotContain(results, r => r.BytesWritten == 0 && r.Ok &&
                                            r.NodeId is "dec" or "enc" or "tr" or "snk");
    }

    [Fact]
    public void Should_ShowNotRoutedWhenNoBytesWritten()
    {
        // 前端 toast 不能只看每条记录 ok，否则「全 ok 但 0B」会显示绿色「已路由」。
        var html = File.ReadAllText(FindIndexHtml());
        Assert.Contains("rs.reduce((sum,r)=>sum+(r.bytesWritten||0),0)", html);
        Assert.Contains("未实际发出", html);
        Assert.Contains("routed ? 'ok' : 'bad'", html);
    }

    [Fact]
    public async Task Should_RouteThroughPlaceholderProxy()
    {
        // 占位节点代理设备的 tx 端口：处理器→编码器→占位 必须能路由到设备。
        // 此前手动路由不认识 placeholder，报「输出 ok 未连接任何下游」。
        await using var engine = FlowEngine(handler: new ComponentRegistration(
            "passthrough", "放行", "测试",
            Handler: static ctx => ValueTask.FromResult(FlowResult.Ok(ctx.Text))));

        var graph = new OrchestrationGraph
        {
            Nodes =
            [
                new()
                {
                    Id = "src", NodeType = "server", Label = "入口",
                    Settings = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["kindId"] = "length-prefix", ["host"] = "127.0.0.1",
                        ["port"] = "0", ["maxSessions"] = "4"
                    }
                },
                new()
                {
                    Id = "dec", NodeType = "decoder", Label = "解码",
                    Settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["codecId"] = "text" }
                },
                new()
                {
                    Id = "h", NodeType = "handler", Label = "处理",
                    Settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["handlerId"] = "passthrough" }
                },
                new()
                {
                    Id = "enc", NodeType = "encoder", Label = "编码",
                    Settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["codecId"] = "text" }
                },
                new()
                {
                    Id = "proxy", NodeType = "placeholder", Label = "占位",
                    Settings = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["targetNode"] = "srv", ["targetPort"] = "tx"
                    }
                },
                new()
                {
                    Id = "srv", NodeType = "server", Label = "服务端",
                    Settings = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["kindId"] = "length-prefix", ["host"] = "127.0.0.1",
                        ["port"] = "0", ["maxSessions"] = "4"
                    }
                }
            ],
            Edges =
            [
                new() { Id = "es", From = "src", FromPort = "out", To = "dec", ToPort = "in" },
                new() { Id = "e0", From = "dec", FromPort = "out", To = "h", ToPort = "in" },
                new() { Id = "e1", From = "h", FromPort = "ok", To = "enc", ToPort = "in" },
                new() { Id = "e2", From = "enc", FromPort = "out", To = "proxy", ToPort = "in" }
            ]
        };

        var report = await engine.ApplyAsync(graph);
        Assert.True(report.Ok, string.Join("；", report.Issues.Select(i => i.Message)));

        // 手动路由必须解析占位，不再报「输出 ok 未连接任何下游」。
        var results = await engine.ProcessTextAsync("h", "via-proxy");
        Assert.NotEmpty(results);
        Assert.DoesNotContain(results, r =>
            r.Error?.Contains("未连接任何下游", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Should_MergeClientAndServerChannelsIntoOneSession()
    {
        // Session 模型：一台设备一个 Session，内部可含多个通道。
        // client 节点与 server 节点若声明同一个 sessionId，必须合并成一个
        // 含两条通道（Client + Server）的 SessionDescriptor，而不是两个单通道 Session。
        await using var engine = NewEngine();

        var graph = new OrchestrationGraph
        {
            Nodes =
            [
                new()
                {
                    Id = "cmd", NodeType = "client", Label = "下发通道",
                    Settings = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["sessionId"] = "device-1", ["kindId"] = "length-prefix",
                        ["endpoints"] = "127.0.0.1:502"
                    }
                },
                new()
                {
                    Id = "report", NodeType = "server", Label = "上报通道",
                    Settings = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["sessionId"] = "device-1", ["kindId"] = "length-prefix",
                        ["host"] = "127.0.0.1", ["port"] = "0"
                    }
                },
                new()
                {
                    Id = "other", NodeType = "client", Label = "另一台设备",
                    Settings = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["kindId"] = "length-prefix", ["endpoints"] = "127.0.0.1:503"
                    }
                }
            ]
        };

        var report = await engine.ApplyAsync(graph);
        Assert.True(report.Ok, string.Join("；", report.Issues.Select(i => i.Message)));

        var sessions = engine.ExportDocument("s").Sessions!;
        // 两个通道同属 device-1 → 一个 Session；另一台设备独立 → 共两个 Session。
        Assert.Equal(2, sessions.Length);

        var device = Assert.Single(sessions, s => s.SessionId == "device-1");
        Assert.Equal(2, device.Channels.Length);
        Assert.Contains(device.Channels, c => c.ChannelId == "cmd" && c.Direction == ChannelDirection.Client);
        Assert.Contains(device.Channels, c => c.ChannelId == "report" && c.Direction == ChannelDirection.Server);
        Assert.Equal("cmd", device.DefaultWriteChannelId);
    }

    [Fact]
    public async Task Should_RejectSessionWithConflictingProtocols()
    {
        // 同一台设备的通道必须共用同一个协议（协议是 Session 级属性）。
        await using var engine = new OrchestrationEngine(
            [
                new ProtocolRegistration("length-prefix", "长度前缀", "", [],
                    static ctx => new LengthPrefixKind(ctx), LengthPrefixKind.ValidateSettings),
                new ProtocolRegistration("fixed-length", "固定长度", "", [],
                    static ctx => new FixedLengthKind(ctx), FixedLengthKind.ValidateSettings)
            ],
            codecs: []);

        var graph = new OrchestrationGraph
        {
            Nodes =
            [
                new()
                {
                    Id = "a", NodeType = "client", Label = "A",
                    Settings = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["sessionId"] = "dev", ["kindId"] = "length-prefix", ["endpoints"] = "127.0.0.1:502"
                    }
                },
                new()
                {
                    Id = "b", NodeType = "server", Label = "B",
                    Settings = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["sessionId"] = "dev", ["kindId"] = "fixed-length",
                        ["host"] = "127.0.0.1", ["port"] = "0"
                    }
                }
            ]
        };

        var report = await engine.ApplyAsync(graph);
        Assert.False(report.Ok);
        Assert.Contains(report.Issues, i => i.Code == "session_kind_conflict");
    }

    [Fact]
    public void Should_PresentSessionAsSinglePaletteEntry()
    {
        // UI 必须体现 Session 模型：客户端/服务端不能作为两类独立资源出现在托盘，
        // 而是合并成一个「设备（Session）」入口，通道在设备内部添加。
        var html = File.ReadAllText(FindIndexHtml());

        Assert.Contains("设备（Session）", html);
        Assert.Contains("data-device=\"1\"", html);
        Assert.Contains("一台设备一个 Session，内部包含多条通道", html);
        Assert.Contains("p-addclient", html);
        Assert.Contains("p-addserver", html);
        // 节点卡片必须显示设备归属与通道方向。
        Assert.Contains("设备 Session", html);
        Assert.Contains("通道方向", html);
    }
}
