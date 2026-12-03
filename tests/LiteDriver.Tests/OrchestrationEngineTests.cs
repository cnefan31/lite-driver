using System.Net;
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
    private sealed class PassThroughTextCodec : IPayloadCodec
    {
        public PassThroughTextCodec(PayloadCodecContext ctx) => _ = ctx;

        public string CodecId => "text";

        public PayloadMessage Decode(ReadOnlySpan<byte> frame) =>
            PayloadMessage.From(new TextPayload(System.Text.Encoding.UTF8.GetString(frame)), "text");

        public void Encode(PayloadMessage message, System.Buffers.IBufferWriter<byte> writer)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(message.As<TextPayload>().Text);
            bytes.CopyTo(writer.GetSpan(bytes.Length));
            writer.Advance(bytes.Length);
        }
    }

    /// <summary>测试用文本载荷。</summary>
    public sealed record TextPayload(string Text);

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
}
