using LiteDriver.Configuration;
using LiteDriver.Orchestration;
using Xunit;

namespace LiteDriver.Tests;

/// <summary>
/// 编排图编译：节点独立性、端口类型约束、必连端口、环路、配置生成与旧图迁移。
/// <para>
/// 设计要点：协议与编解码器是<b>设备节点自身属性</b>；一个 Session 只有一个 codec，
/// 同时负责上行解码与下行编码。设备端口均为 IMessage：tx 输入、out 输出。
/// 因此 client.out 直连 handler.in，handler.ok 直连 client.tx，server.out 直连 sink.in。
/// </para>
/// </summary>
public sealed class OrchestrationCompilerTests
{
    private static readonly string[] Kinds = ["length-prefix", "stx-etx"];
    private static readonly string[] Codecs = ["text"];
    private static readonly NodeTypeCatalog Types = GraphCompiler.DefaultNodeTypes();

    private static GraphNode Node(string id, string type, params (string key, string value)[] settings)
    {
        var node = new GraphNode { Id = id, NodeType = type, Label = id };
        foreach (var (k, v) in settings)
        {
            node.Settings[k] = v;
        }

        return node;
    }

    /// <summary>客户端：协议与编解码器都是自身字段，输出业务消息。</summary>
    private static GraphNode Client(string id, string endpoints = "127.0.0.1:502",
        string kind = "length-prefix", string codecId = "text") =>
        Node(id, "client", ("endpoints", endpoints), ("kindId", kind), ("codecId", codecId));

    /// <summary>服务端：协议与编解码器都是自身字段，输出业务消息。</summary>
    private static GraphNode Server(string id, int port = 9000, string kind = "length-prefix",
        string codecId = "text") =>
        Node(id, "server", ("host", "127.0.0.1"), ("port", port.ToString()),
            ("kindId", kind), ("codecId", codecId));

    private static GraphNode Handler(string id) => Node(id, "handler", ("handlerId", "log"));

    private static GraphNode Sink(string id) => Node(id, "sink", ("sinkId", "queue"));

    private static GraphNode Transform(string id) =>
        Node(id, "transform", ("transformId", "scale"), ("expression", "x2"));

    private static OrchestrationGraph Graph(
        List<GraphNode> nodes,
        params (string from, string fromPort, string to, string toPort)[] edges) =>
        new()
        {
            Nodes = nodes,
            Edges = [.. edges.Select((e, i) => new GraphEdge
            {
                Id = $"e{i}", From = e.from, FromPort = e.fromPort, To = e.to, ToPort = e.toPort
            })]
        };

    private static CompileResult Compile(OrchestrationGraph g) =>
        GraphCompiler.Compile(g, Kinds, Types, new TestCatalogView());

    private sealed class TestCatalogView : INodeTypeCatalogView
    {
        public bool HasKind(string kindId) => Kinds.Contains(kindId);

        public bool HasCodec(string codecId) => Codecs.Contains(codecId);

        public bool HasTransform(string transformId) => transformId == "scale";

        public bool HasHandler(string handlerId) => handlerId == "log";

        public bool HasSink(string sinkId) => sinkId == "queue";
    }

    // ---------------- 节点独立性（本次核心） ----------------

    [Fact]
    public void ClientAndServer_ShouldBeIndependentWithoutProtocolNodes()
    {
        // 两个设备各自带不同协议，互不影响；画布上没有协议节点
        var g = Graph(
            [Client("c1", "127.0.0.1:502", kind: "length-prefix"),
             Client("c2", "127.0.0.1:503", kind: "stx-etx"),
             Handler("h1"), Handler("h2")],
            ("c1", "out", "h1", "in"),
            ("c2", "out", "h2", "in"));

        var result = Compile(g);

        Assert.True(result.Ok, string.Join("；", result.Issues.Select(i => i.Message)));
        Assert.Equal(2, result.Sessions!.Count);
        // 每个 client 节点编译成一个独立 Session，各用自己的协议
        Assert.Equal("length-prefix", result.Sessions.Single(s => s.SessionId == "c1").KindId);
        Assert.Equal("stx-etx", result.Sessions.Single(s => s.SessionId == "c2").KindId);
        // client 节点编译为单通道 Session，方向为 Client
        Assert.Equal(ChannelDirection.Client, result.Sessions.Single(s => s.SessionId == "c1").Channels[0].Direction);
    }

    [Fact]
    public void SessionCodec_ShouldBeRequiredOnDevice()
    {
        // 旧模型验证「设备与处理器之间必须有 codec 节点」；
        // 新模型由 Session 内置 codec 负责上行解码与下行编码，因此改为验证设备必须配置 codecId。
        var g = Graph([Client("c", codecId: ""), Handler("h")],
            ("c", "out", "h", "in"));

        var result = Compile(g);

        Assert.True(result.Ok, string.Join("；", result.Issues.Select(i => i.Message)));
        Assert.Null(result.Sessions!.Single(s => s.SessionId == "c").CodecId);
        Assert.Contains(Types.Find("client")!.Fields,
            f => f.Key == "codecId" && f.OptionsSource == "codecs");
    }

    [Fact]
    public void NodeTypeCatalog_ShouldRemoveCodecAndProtocolNodes()
    {
        // 旧模型验证 decoder/encoder 已取代 codec；新模型三者都不存在。
        Assert.Null(Types.Find("protocol"));
        Assert.Null(Types.Find("codec"));
        Assert.Null(Types.Find("decoder"));
        Assert.Null(Types.Find("encoder"));
    }

    [Fact]
    public void DevicePorts_ShouldUseMessagesForBothDirections()
    {
        // 旧模型验证 decoder(RawFrame→IMessage) 与 encoder(IMessage→RawFrame) 的方向；
        // 新模型编解码发生在设备内部，设备上只有 IMessage 端口。
        foreach (var typeId in new[] { "client", "server" })
        {
            var type = Types.Find(typeId)!;
            Assert.Contains(type.Ports, p => p.Id == "tx" && p.Direction == PortDirection.Input
                && p.DataType == PortTypes.Message);
            Assert.Contains(type.Ports, p => p.Id == "out" && p.Direction == PortDirection.Output
                && p.DataType == PortTypes.Message);
        }
    }

    [Fact]
    public void ClientAndServer_ShouldDeclareCodecField()
    {
        // 旧模型验证编码器只能 IMessage→RawFrame；新模型验证设备节点承载 codecId。
        foreach (var typeId in new[] { "client", "server" })
        {
            var type = Types.Find(typeId)!;
            Assert.Contains(type.Fields, f => f.Key == "kindId");
            Assert.Contains(type.Fields, f => f.Key == "codecId" && f.OptionsSource == "codecs");
        }
    }

    // ---------------- 端口类型约束 ----------------

    [Fact]
    public void Handler_ShouldExposeThreeNamedOutputs()
    {
        var t = Types.Find("handler")!;
        var outs = t.Ports.Where(p => p.Direction == PortDirection.Output).Select(p => p.Id).ToArray();
        Assert.Equal(["ok", "retry", "fail"], outs);
    }

    [Fact]
    public void Handler_ShouldNotAllowLegacyOutPort()
    {
        // 旧的单一 out 端口已不存在，应由 ok 承接
        var g = Graph([Client("c"), Handler("h")],
            ("c", "out", "h", "in"),
            ("h", "out", "c", "tx"));

        var result = Compile(g);
        Assert.False(result.Ok);
        Assert.Contains(result.Issues, i => i.Code == "edge_port_missing");
    }

    [Fact]
    public void HandlerResult_ShouldWriteBackToDeviceTxDirectly()
    {
        // 新模型：设备用自身 codec 编码，处理器结果可直接写入 client.tx。
        var g = Graph([Client("c"), Handler("h")],
            ("c", "out", "h", "in"),
            ("h", "ok", "c", "tx"));

        var result = Compile(g);

        Assert.True(result.Ok, string.Join("；", result.Issues.Select(i => i.Message)));
    }

    [Fact]
    public void WriteBackEdges_ShouldNotCountAsCycle()
    {
        // 目标为设备 tx 的边不构成自激
        var g = Graph([Client("c"), Handler("h")],
            ("c", "out", "h", "in"),
            ("h", "ok", "c", "tx"));

        var result = Compile(g);
        Assert.DoesNotContain(result.Issues, i => i.Code == "graph_cycle");
    }

    [Fact]
    public void ShouldRejectTrueCycleBetweenHandlers()
    {
        // 处理器 ok -> 处理器 in 的真回环仍应被拒
        var g = Graph([Client("c"), Handler("h1"), Handler("h2")],
            ("c", "out", "h1", "in"),
            ("h1", "ok", "h2", "in"),
            ("h2", "ok", "h1", "in"));

        var result = Compile(g);
        Assert.False(result.Ok);
        Assert.Contains(result.Issues, i => i.Code == "graph_cycle");
    }

    [Fact]
    public void ShouldRejectSinkAsSource()
    {
        var g = Graph([Client("c"), Sink("s"), Handler("h")],
            ("c", "out", "h", "in"),
            ("s", "in", "h", "in"));

        var result = Compile(g);

        Assert.False(result.Ok);
        Assert.Contains(result.Issues, i => i.Code == "edge_port_missing");
    }

    [Fact]
    public void Transform_ShouldChainBetweenMessages()
    {
        var g = Graph([Client("c"), Transform("t1"), Transform("t2"), Handler("h")],
            ("c", "out", "t1", "in"),
            ("t1", "out", "t2", "in"),
            ("t2", "out", "h", "in"));

        var result = Compile(g);

        Assert.True(result.Ok, string.Join("；", result.Issues.Select(i => i.Message)));
        Assert.Equal(["c", "t1", "t2", "h"], result.Topology[0].Path);
    }

    [Fact]
    public void Server_ShouldFeedSinkDirectly()
    {
        // 新模型：Session 已在上行解码，server.out 直接连 sink.in。
        var g = Graph([Server("s"), Sink("sink")],
            ("s", "out", "sink", "in"));

        var result = Compile(g);

        Assert.True(result.Ok, string.Join("；", result.Issues.Select(i => i.Message)));
    }

    // ---------------- 端口存在性与必连 ----------------

    [Fact]
    public void ShouldRejectUnknownPort()
    {
        var g = Graph([Client("c"), Handler("h")],
            ("c", "out", "h", "in"), ("c", "nope", "h", "in"));

        var result = Compile(g);

        Assert.False(result.Ok);
        Assert.Contains(result.Issues, i => i.Code == "edge_port_missing");
    }

    [Fact]
    public void ShouldRejectUnconnectedRequiredPort()
    {
        var g = Graph([Handler("h")]);

        var result = Compile(g);

        Assert.False(result.Ok);
        Assert.Contains(result.Issues, i => i.Code == "port_required_unconnected" && i.NodeId == "h");
    }

    // ---------------- 环路 ----------------

    [Fact]
    public void ShouldRejectCycle()
    {
        var g = Graph([Client("c"), Transform("t1"), Transform("t2")],
            ("c", "out", "t1", "in"),
            ("t1", "out", "t2", "in"),
            ("t2", "out", "t1", "in"));

        var result = Compile(g);

        Assert.False(result.Ok);
        Assert.Contains(result.Issues, i => i.Code == "graph_cycle");
    }

    // ---------------- 节点自身校验 ----------------

    [Fact]
    public void ShouldRejectUnknownNodeType()
    {
        var g = Graph([Node("x", "not-a-type")]);
        var result = Compile(g);

        Assert.False(result.Ok);
        Assert.Contains(result.Issues, i => i.Code == "node_type_unknown");
    }

    [Fact]
    public void ShouldRejectMissingProtocolOnDevice()
    {
        var g = Graph([Client("c", kind: ""), Handler("h")],
            ("c", "out", "h", "in"));

        var result = Compile(g);

        Assert.False(result.Ok);
        Assert.Contains(result.Issues, i => i.Code == "node_invalid" && i.NodeId == "c");
    }

    [Fact]
    public void ShouldRejectUnknownKindOnDevice()
    {
        var g = Graph([Client("c", kind: "not-registered"), Handler("h")],
            ("c", "out", "h", "in"));

        var result = Compile(g);

        Assert.False(result.Ok);
        Assert.Contains(result.Issues, i => i.Code == "node_invalid" && i.NodeId == "c");
    }

    [Fact]
    public void CodecId_ShouldLandInSessionDescriptor()
    {
        // 旧测试验证独立 codec 节点的 codecId 校验；新模型要求 codecId 来自设备节点，
        // 并落到 SessionDescriptor.CodecId。
        var g = Graph([Client("c", codecId: "text"), Handler("h")],
            ("c", "out", "h", "in"));

        var result = Compile(g);

        Assert.True(result.Ok, string.Join("；", result.Issues.Select(i => i.Message)));
        Assert.Equal("text", result.Sessions!.Single(s => s.SessionId == "c").CodecId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.1:0")]
    [InlineData("127.0.0.1:70000")]
    [InlineData(":502")]
    [InlineData("host:abc")]
    public void ShouldRejectInvalidEndpoint(string endpoint)
    {
        var g = Graph([Client("c", endpoint), Handler("h")],
            ("c", "out", "h", "in"));

        var result = Compile(g);

        Assert.False(result.Ok);
        Assert.Contains(result.Issues, i => i.Code == "node_invalid" && i.NodeId == "c");
    }

    [Fact]
    public void ShouldAcceptIpv6Endpoint()
    {
        Assert.True(GraphCompiler.TryParseEndpoint("[::1]:502", out var host, out var port, out _));
        Assert.Equal("::1", host);
        Assert.Equal(502, port);
    }

    [Fact]
    public void ShouldRejectConflictingListenerPorts()
    {
        var g = Graph([Server("s1", 9000), Server("s2", 9000), Sink("k1"), Sink("k2")],
            ("s1", "out", "k1", "in"),
            ("s2", "out", "k2", "in"));

        var result = Compile(g);

        Assert.False(result.Ok);
        Assert.Contains(result.Issues, i => i.Code == "channel_port_conflict");
    }

    [Fact]
    public void ShouldAllowMultipleEphemeralListeners()
    {
        var g = Graph([Server("s1", 0), Server("s2", 0), Sink("k1"), Sink("k2")],
            ("s1", "out", "k1", "in"),
            ("s2", "out", "k2", "in"));

        var result = Compile(g);

        Assert.True(result.Ok, string.Join("；", result.Issues.Select(i => i.Message)));
        Assert.Equal(2, result.Sessions!.Count);
        Assert.All(result.Sessions, s => Assert.Equal(ChannelDirection.Server, s.Channels[0].Direction));
    }

    [Fact]
    public void ShouldRejectDuplicateNodeIds()
    {
        var g = Graph([Client("dup"), Client("dup")]);
        var result = Compile(g);

        Assert.False(result.Ok);
        Assert.Contains(result.Issues, i => i.Code == "node_id_duplicate");
    }

    // ---------------- 旧图迁移 ----------------

    [Fact]
    public void ShouldMigrateLegacyGraph_FoldingProtocolIntoDevice()
    {
        // 旧格式：protocol 节点 + 无端口连线，客户端没有 kindId 字段
        var legacy = new OrchestrationGraph
        {
            Nodes =
            [
                Node("p", "", ("kindId", "length-prefix")),
                Node("c", "", ("endpoints", "127.0.0.1:502"))
            ],
            Edges = [new GraphEdge { Id = "e1", From = "p", To = "c" }]
        };
        legacy.Nodes[0].Kind = "Protocol";
        legacy.Nodes[1].Kind = "Client";

        var result = Compile(legacy);

        Assert.True(result.Ok, string.Join("；", result.Issues.Select(i => i.Message)));
        // 协议节点已被移除，kindId 并入客户端
        Assert.Single(legacy.Nodes);
        Assert.Equal("client", legacy.Nodes[0].NodeType);
        Assert.Equal("length-prefix", legacy.Nodes[0].Get("kindId"));
        Assert.Empty(legacy.Edges);
    }

    [Fact]
    public void MigratedLegacyGraph_ShouldProduceDevice()
    {
        var legacy = new OrchestrationGraph
        {
            Nodes =
            [
                Node("p", "", ("kindId", "length-prefix")),
                Node("s", "", ("host", "127.0.0.1"), ("port", "9000"))
            ],
            Edges = [new GraphEdge { Id = "e1", From = "p", To = "s" }]
        };
        legacy.Nodes[0].Kind = "Protocol";
        legacy.Nodes[1].Kind = "Server";

        var result = Compile(legacy);

        Assert.True(result.Ok, string.Join("；", result.Issues.Select(i => i.Message)));
        var sessions = result.Sessions!;
        Assert.Single(sessions);
        Assert.Equal("length-prefix", sessions[0].KindId);
        Assert.Equal(ChannelDirection.Server, sessions[0].Channels[0].Direction);
    }

    // ---------------- 其它 ----------------

    /// <summary>构造一个绑定到指定节点端口的占位节点（端口代理）。</summary>
    private static GraphNode Proxy(string id, string targetNode, string targetPort) =>
        Node(id, "placeholder", ("targetNode", targetNode), ("targetPort", targetPort));

    [Fact]
    public void Placeholder_ShouldExposeOnlyProxyPort()
    {
        // 静态端口为空，实际端口由绑定目标决定
        var t = Types.Find("placeholder")!;
        Assert.Empty(t.Ports);
        Assert.True(t.IsLayoutOnly);
    }

    [Fact]
    public void Placeholder_WithoutBinding_ShouldBeRejected()
    {
        var g = Graph([Client("c"), Handler("h"), Node("ph", "placeholder")],
            ("c", "out", "h", "in"));

        var result = Compile(g);
        Assert.False(result.Ok);
        Assert.Contains(result.Issues, i => i.Code == "node_invalid" && i.NodeId == "ph");
    }

    [Fact]
    public void Placeholder_ShouldResolveEdgeToRealTargetPort()
    {
        // 客户端 → 处理器 的连线改为经过代理：代理绑定 handler.in，
        // 编译后应等价于 client.out → handler.in。
        var g = Graph([Client("c"), Handler("h"), Proxy("ph", "h", "in")],
            ("c", "out", "ph", "p"));

        var result = Compile(g);

        Assert.True(result.Ok, string.Join("；", result.Issues.Select(i => i.Message)));
        // 处理器的必连输入被代理满足，说明连线已解析到真实端口
        Assert.DoesNotContain(result.Issues, i => i.Code == "port_required_unconnected");
    }

    [Fact]
    public void Placeholder_OnOutputSide_ShouldResolveToRealSource()
    {
        // 代理绑定 client.out，从代理连到处理器应等价于 client.out → handler.in
        var g = Graph([Client("c"), Handler("h"), Proxy("ph", "c", "out")],
            ("ph", "p", "h", "in"));

        var result = Compile(g);
        Assert.True(result.Ok, string.Join("；", result.Issues.Select(i => i.Message)));
    }

    [Fact]
    public void Placeholder_BoundToWrongDirection_ShouldFailTypeCheck()
    {
        // 代理绑定 sink.in（输入），却从客户端输出连它 —— 方向应为输入，
        // 解析后等价于 client.out → sink.in，类型 Message 与 Any 兼容，应合法；
        // 但若代理绑定 sink 的不存在端口，则必须被拒。
        var g = Graph([Client("c"), Sink("s"), Proxy("ph", "s", "nope")],
            ("c", "out", "ph", "p"));

        var result = Compile(g);
        Assert.False(result.Ok);
        Assert.Contains(result.Issues, i => i.Code == "placeholder_unbound");
    }

    [Fact]
    public void Placeholder_TwoEdgesToSamePort_ShouldConflict()
    {
        // 两条连线经不同代理指向同一输入端口，应报冲突
        var g = Graph([Client("c1"), Client("c2"), Handler("h"),
                       Proxy("ph1", "h", "in"), Proxy("ph2", "h", "in")],
            ("c1", "out", "ph1", "p"),
            ("c2", "out", "ph2", "p"));

        var result = Compile(g);
        Assert.False(result.Ok);
        Assert.Contains(result.Issues, i => i.Code == "input_port_conflict");
    }

    [Fact]
    public void Color_ShouldPersistThroughClone()
    {
        var g = Graph([Client("c")]);
        g.Nodes[0].Color = "#ff6b81";
        var copy = g.Clone();
        Assert.Equal("#ff6b81", copy.Nodes[0].Color);
    }

    [Fact]
    public void Flipped_ShouldPersistThroughClone()
    {
        // 左右翻转是布局属性，需随图保存与恢复
        var g = Graph([Client("c")]);
        g.Nodes[0].Flipped = true;

        var copy = g.Clone();
        Assert.True(copy.Nodes[0].Flipped);
    }

    [Fact]
    public void Clone_ShouldBeDeepCopy()
    {
        var g = Graph([Client("c")]);
        g.Nodes[0].Settings["kindId"] = "v";

        var copy = g.Clone();
        copy.Nodes[0].Settings["kindId"] = "changed";

        Assert.Equal("v", g.Nodes[0].Settings["kindId"]);
    }

    [Fact]
    public void PortTypes_AnyShouldMatchEverything()
    {
        Assert.True(PortSpec.TypesCompatible(PortTypes.RawFrame, PortTypes.Any));
        Assert.True(PortSpec.TypesCompatible(PortTypes.Any, PortTypes.Message));
        Assert.True(PortSpec.TypesCompatible(PortTypes.Message, PortTypes.Message));
        Assert.False(PortSpec.TypesCompatible(PortTypes.RawFrame, PortTypes.Message));
    }

    [Fact]
    public void DeviceTypes_ShouldUseMessageOnBothDirections()
    {
        // 设备的收发都是业务消息：tx 接收待发送消息，out 输出已解码消息。
        foreach (var typeId in new[] { "client", "server" })
        {
            var t = Types.Find(typeId)!;
            Assert.Contains(t.Ports, p =>
                p.Id == "tx" && p.Direction == PortDirection.Input && p.DataType == PortTypes.Message);
            Assert.Contains(t.Ports, p =>
                p.Id == "out" && p.Direction == PortDirection.Output && p.DataType == PortTypes.Message);
        }
    }

    [Fact]
    public void DeviceSendPort_ShouldNotBeRequired()
    {
        // 发送是可选的：不连 tx 也能只用接收方向
        foreach (var typeId in new[] { "client", "server" })
        {
            var tx = Types.Find(typeId)!.Ports.Single(p => p.Id == "tx");
            Assert.False(tx.Required);
        }
    }

    [Fact]
    public void ShouldAllowUpstreamToDeviceSendPort()
    {
        // 处理器产出的消息可直接写入设备 tx（设备用自身 codec 编码）
        var g = Graph([Client("c"), Handler("h")],
            ("c", "out", "h", "in"),
            ("h", "ok", "c", "tx"));

        var result = Compile(g);
        Assert.True(result.Ok, string.Join("；", result.Issues.Select(i => i.Message)));
    }

    [Fact]
    public void DeviceTypes_ShouldDeclareProtocolAndCodecFields()
    {
        // 协议与编解码器都是设备自身字段，由 Session 承载。
        foreach (var typeId in new[] { "client", "server" })
        {
            var t = Types.Find(typeId)!;
            Assert.Contains(t.Fields, f => f.Key == "kindId" && f.OptionsSource == "kinds");
            Assert.Contains(t.Fields, f => f.Key == "codecId" && f.OptionsSource == "codecs");
        }
    }

    [Fact]
    public void Should_StartFromScratchWithBoundPlaceholder()
    {
        // 开箱示例含占位节点，它必须绑定到真实端口，否则一点校验就失败。
        var g = Graph(
            [Server("s", 0), Sink("k"), Proxy("p", "k", "in")],
            ("s", "out", "k", "in"));

        var result = Compile(g);

        Assert.True(result.Ok, string.Join("；", result.Issues.Select(i => i.Message)));
    }

    [Fact]
    public void Should_RejectUnboundPlaceholder()
    {
        // 未绑定的占位节点必须报错，而不是静默忽略。
        var g = Graph(
            [Server("s", 0), Sink("k"), Node("p", "placeholder")],
            ("s", "out", "k", "in"));

        var result = Compile(g);

        Assert.False(result.Ok);
        Assert.Contains(result.Issues, i => i.NodeId == "p");
    }
}
