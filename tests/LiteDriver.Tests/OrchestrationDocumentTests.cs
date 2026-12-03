using LiteDriver.Protocol;
using System.Text.Json;
using LiteDriver.Configuration;
using LiteDriver.Orchestration;
using Xunit;

namespace LiteDriver.Tests;

/// <summary>
/// 编排结果的可保存性：导出成配置文件后能读回、能重新应用，
/// 也能脱离编排服务直接用里面的运行配置启动会话。
/// </summary>
public sealed class OrchestrationDocumentTests
{
    /// <summary>
    /// 一张能通过编译的最小图：服务端节点自带 codecId（Session 内置编解码器），
    /// out 输出 IMessage 直连 sink.in。
    /// </summary>
    private static OrchestrationGraph ValidGraph() => new()
    {
        Nodes =
        [
            new GraphNode
            {
                Id = "srv", NodeType = "server", Label = "服务端", X = 40, Y = 60,
                Settings = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["kindId"] = "length-prefix",
                    ["codecId"] = "text",
                    ["host"] = "127.0.0.1",
                    ["port"] = "0",
                    ["maxSessions"] = "4"
                }
            },
            new GraphNode
            {
                Id = "snk", NodeType = "sink", Label = "出口", X = 760, Y = 60,
                Settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["sinkId"] = "queue" }
            }
        ],
        Edges =
        [
            new GraphEdge { Id = "e1", From = "srv", FromPort = "out", To = "snk", ToPort = "in" }
        ]
    };

    /// <summary>与样例一致的编译入口：只认识 length-prefix 协议与 text 编解码器。</summary>
    private static CompileResult Compile(OrchestrationGraph graph) =>
        GraphCompiler.Compile(
            graph,
            ["length-prefix"],
            GraphCompiler.DefaultNodeTypes(),
            new StubCatalogView());

    private sealed class StubCatalogView : INodeTypeCatalogView
    {
        public bool HasKind(string kindId) => kindId == "length-prefix";

        public bool HasCodec(string codecId) => codecId == "text";

        public bool HasTransform(string transformId) => true;

        public bool HasHandler(string handlerId) => true;

        public bool HasSink(string sinkId) => sinkId == "queue";
    }

    private sealed class TextCodec : IPayloadCodec
    {
        public string CodecId => "text";

        public PayloadMessage Decode(ReadOnlySpan<byte> payload) =>
            PayloadMessage.From(System.Text.Encoding.UTF8.GetString(payload), CodecId);

        public void Encode(PayloadMessage message, System.Buffers.IBufferWriter<byte> writer)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(message.As<string>());
            bytes.CopyTo(writer.GetSpan(bytes.Length));
            writer.Advance(bytes.Length);
        }
    }

    [Fact]
    public void Should_CaptureGraphAndSessionsWhenCompiles()
    {
        var document = OrchestrationDocument.FromGraph(ValidGraph(), "demo", Compile);

        Assert.Equal(OrchestrationDocument.CurrentFormatVersion, document.FormatVersion);
        Assert.Equal("demo", document.Name);
        Assert.Equal(2, document.Graph.Nodes.Count);
        Assert.Single(document.Graph.Edges);

        // 图与运行配置都要在：前者用于继续编辑，后者用于直接启动。
        Assert.True(document.IsRunnable);
        Assert.NotNull(document.Sessions);
        Assert.Single(document.Sessions!);
        Assert.Equal("srv", document.Sessions![0].SessionId);

        // 新模型：一个 Session 只有一个 codec，来自设备节点自身的 codecId，
        // 同时负责上行解码与下行编码，不再需要独立的解码器/编码器节点。
        Assert.Equal("text", document.Sessions![0].CodecId);
        Assert.Equal(ChannelDirection.Server, document.Sessions[0].Channels[0].Direction);
    }

    [Fact]
    public void Should_CaptureDeviceCodecIdInCompiledSession()
    {
        // 旧模型用「编解码器节点必连」保证链路有 codec；新模型 codec 属于 Session，
        // 来源是设备节点自身 codecId，图里没有独立 codec 节点也必须落到编译产物。
        var graph = ValidGraph();
        var result = Compile(graph);

        Assert.True(result.Ok, string.Join("; ", result.Issues.Select(i => i.Message)));
        Assert.Single(result.Sessions!);
        Assert.Equal("text", result.Sessions![0].CodecId);
        Assert.DoesNotContain(graph.Nodes, n => n.NodeType is "decoder" or "encoder");
    }

    [Fact]
    public void Should_ReadSessionCodecIdFromDeviceNode()
    {
        // 旧模型用「编解码器节点必连」保证链路有 codec；新模型 codec 属于 Session，
        // 来源是设备节点自身 codecId。缺字段时编译产物里也没有 codec，
        // 这正是「codec 归属设备节点」的可观测语义。
        var graph = ValidGraph();
        graph.Nodes.Single(n => n.Id == "srv").Settings.Remove("codecId");

        var result = Compile(graph);

        Assert.True(result.Ok, string.Join("; ", result.Issues.Select(i => i.Message)));
        Assert.Single(result.Sessions!);
        Assert.Null(result.Sessions![0].CodecId);
        Assert.DoesNotContain(graph.Nodes, n => n.NodeType is "decoder" or "encoder");
    }

    [Fact]
    public void Should_StillSaveLayoutWhenGraphDoesNotCompile()
    {
        // 图没配完也应能保存，否则编辑到一半无法落盘。
        var broken = new OrchestrationGraph
        {
            Nodes = [new GraphNode { Id = "c", NodeType = "client", Label = "客户端" }]
        };

        var document = OrchestrationDocument.FromGraph(broken, "draft", Compile);

        Assert.False(document.IsRunnable);
        Assert.Null(document.Sessions);
        Assert.Single(document.Graph.Nodes);
    }

    [Fact]
    public void Should_RoundTripThroughJson()
    {
        var original = OrchestrationDocument.FromGraph(ValidGraph(), "往返", Compile);
        var json = original.ToJson();

        // 中文不应被转义，配置文件要能人工阅读与 diff。
        Assert.Contains("服务端", json);

        var parsed = OrchestrationDocument.Parse(json);

        Assert.Equal(original.FormatVersion, parsed.FormatVersion);
        Assert.Equal(original.Name, parsed.Name);
        Assert.Equal(original.Graph.Nodes.Count, parsed.Graph.Nodes.Count);
        Assert.Equal(original.Graph.Edges.Count, parsed.Graph.Edges.Count);
        Assert.True(parsed.IsRunnable);

        // 布局必须完整保留，否则重新打开画布会错位。
        var srv = parsed.Graph.Nodes.Single(n => n.Id == "srv");
        Assert.Equal(40, srv.X);
        Assert.Equal(60, srv.Y);
        Assert.Equal("服务端", srv.Label);
        // codecId 随图往返，而不是随一个独立节点往返。
        Assert.Equal("text", srv.Get("codecId"));
        Assert.DoesNotContain(parsed.Graph.Nodes, n => n.NodeType is "decoder" or "encoder");
    }

    [Fact]
    public async Task Should_SaveAndReloadFromFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"orch-{Guid.NewGuid():N}", "nested", "doc.json");

        try
        {
            var document = OrchestrationDocument.FromGraph(ValidGraph(), "落盘", Compile);
            await document.SaveAsync(path);

            Assert.True(File.Exists(path), "目录不存在时应自动创建");
            Assert.False(string.IsNullOrEmpty(document.SavedAt), "保存后应记录时间");

            var reloaded = await OrchestrationDocument.LoadAsync(path);
            Assert.Equal("落盘", reloaded.Name);
            Assert.True(reloaded.IsRunnable);
            Assert.Equal(2, reloaded.Graph.Nodes.Count);
            Assert.Single(reloaded.Graph.Edges);
            Assert.Single(reloaded.Sessions!);
            Assert.Equal("text", reloaded.Sessions![0].CodecId);
        }
        finally
        {
            var directory = Path.GetDirectoryName(path);
            if (directory is not null && Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void Should_RejectNewerFormatVersion()
    {
        // 旧程序不该静默误解新格式。
        var json = """{ "formatVersion": 999, "graph": { "nodes": [], "edges": [] } }""";

        var ex = Assert.Throws<JsonException>(() => OrchestrationDocument.Parse(json));
        Assert.Contains("999", ex.Message);
    }

    [Fact]
    public void Should_TreatMissingGraphAsEmpty()
    {
        // 最小文档也要能解析，避免缺字段直接崩。
        var document = OrchestrationDocument.Parse("""{ "formatVersion": 1 }""");

        Assert.Empty(document.Graph.Nodes);
        Assert.Empty(document.Graph.Edges);
        Assert.False(document.IsRunnable);
    }

    [Fact]
    public async Task Should_StartSessionsDirectlyFromExportedConfig()
    {
        // 关键能力：编排导出的运行配置可以脱离编排服务，直接用 SessionSet 启动。
        var document = OrchestrationDocument.FromGraph(ValidGraph(), "离线", Compile);
        Assert.True(document.IsRunnable);
        Assert.Equal("text", document.Sessions![0].CodecId);

        var fileConfig = new SessionFileConfig { Sessions = document.Sessions! };
        var json = JsonSerializer.Serialize(fileConfig, SessionJsonContext.Default.SessionFileConfig);

        var catalog = new SessionCatalog().UseBuiltInKinds();
        catalog.RegisterCodec("text", static _ => new TextCodec());
        var (set, report) = await catalog.StartFromJsonAsync(json);

        await using (set)
        {
            Assert.True(report.AllSucceeded, report.Describe());
            Assert.Single(report.Started);

            var session = set["srv"];
            Assert.Equal(RunState.Running, session.State);
            Assert.True(session.GetBoundPort("srv") > 0);
        }
    }

    [Fact]
    public void Should_AcceptBareGraphWhenParsedLeniently()
    {
        // 「导出配置」的产物必须能直接当启动输入，不必手工裁成裸图。
        var bare = """
        {
          "nodes": [ { "id": "s", "nodeType": "server", "label": "s",
                         "settings": { "kindId": "length-prefix", "codecId": "text", "host": "127.0.0.1", "port": "0" } } ],
          "edges": []
        }
        """;

        var document = OrchestrationDocument.ParseLenient(bare);

        Assert.Single(document.Graph.Nodes);
        Assert.Equal("s", document.Graph.Nodes[0].Id);
        // 裸图不含运行配置，导入时才编译。
        Assert.False(document.IsRunnable);
    }

    [Fact]
    public void Should_AcceptDocumentWhenParsedLeniently()
    {
        var original = OrchestrationDocument.FromGraph(ValidGraph(), "doc", Compile);
        var parsed = OrchestrationDocument.ParseLenient(original.ToJson());

        Assert.Equal(2, parsed.Graph.Nodes.Count);
        Assert.Single(parsed.Graph.Edges);
        Assert.True(parsed.IsRunnable);
        Assert.Equal("doc", parsed.Name);
        Assert.Equal("text", parsed.Sessions![0].CodecId);
    }

    [Fact]
    public void Should_RejectNonObjectWhenParsedLeniently()
    {
        Assert.Throws<System.Text.Json.JsonException>(
            () => OrchestrationDocument.ParseLenient("[1,2,3]"));
        Assert.Throws<System.Text.Json.JsonException>(
            () => OrchestrationDocument.ParseLenient("not json"));
    }
}
