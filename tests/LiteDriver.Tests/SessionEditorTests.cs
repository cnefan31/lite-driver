using System.Text.Json;
using LiteDriver.Configuration;
using LiteDriver.Orchestration;
using LiteDriver.Orchestration.Editor;
using LiteDriver.Protocol;
using Xunit;

namespace LiteDriver.Tests;

/// <summary>
/// 新会话编排编辑器：一个进程管理多个 Session，每个 Session 多条通道；
/// 文档含画布与连线，可保存回加载的文件，也可导出纯部署配置。
/// </summary>
public sealed class SessionEditorTests
{
    private static string TempFile(string json)
    {
        var path = Path.Combine(Path.GetTempPath(), $"editor-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static SessionEditorServer NewServer(string? path = null, int port = 0) =>
        new(
            new SessionEditorOptions { Host = "127.0.0.1", Port = port, ConfigPath = path },
            [
                new ProtocolRegistration("length-prefix", "长度前缀", "可配",
                    [new ProtocolField("prefixBytes", "前缀字节数", "2", "2", "1/2/4")],
                    static ctx => new LengthPrefixKind(ctx), LengthPrefixKind.ValidateSettings)
            ],
            [new CodecRegistration("text", "文本", "文本", static ctx => new TextOnlyCodec(ctx))]);

    [Fact]
    public void Should_LoadMultipleSessionsWithMultipleChannels()
    {
        const string json = """
        {
          "formatVersion": 1,
          "name": "demo",
          "sessions": [
            { "sessionId": "dev-1", "kindId": "length-prefix", "codecId": "text", "channels": [
              { "channelId": "cmd", "direction": "Client", "endpoints": [ { "host": "127.0.0.1", "port": 502 } ] },
              { "channelId": "report", "direction": "Server", "host": "0.0.0.0", "port": 9001 } ] },
            { "sessionId": "dev-2", "kindId": "length-prefix", "channels": [
              { "channelId": "listen", "direction": "Server", "port": 9002 } ] }
          ],
          "canvas": { "cards": [], "links": [] }
        }
        """;

        var doc = EditorDocument.Parse(json);

        Assert.Equal(2, doc.Sessions.Length);
        Assert.Equal(2, doc.Sessions[0].Channels.Length);
        Assert.Contains(doc.Sessions[0].Channels, c => c.Direction == ChannelDirection.Client);
        Assert.Contains(doc.Sessions[0].Channels, c => c.Direction == ChannelDirection.Server);
        Assert.Equal("text", doc.Sessions[0].CodecId);
    }

    [Fact]
    public void Should_GenerateCardsForPlainSessionFileConfig()
    {
        // 兼容旧的纯配置文件：自动为每个 Session 生成一张卡片。
        const string json = """
        { "sessions": [
          { "sessionId": "a", "kindId": "length-prefix", "channels": [
            { "channelId": "c", "direction": "Client", "endpoints": [ { "host": "127.0.0.1", "port": 1 } ] } ] } ] }
        """;

        var doc = EditorDocument.Parse(json);

        Assert.Single(doc.Sessions);
        Assert.Single(doc.Canvas.Cards);
        Assert.Equal("session", doc.Canvas.Cards[0].CardType);
        Assert.Equal("a", doc.Canvas.Cards[0].Id);
    }

    [Fact]
    public void Should_KeepCanvasLinksAndAuxiliaryCards()
    {
        const string json = """
        {
          "sessions": [],
          "canvas": {
            "cards": [
              { "id": "t1", "cardType": "transformer", "label": "转大写", "x": 10, "y": 20,
                "settings": { "expression": "upper" } },
              { "id": "p1", "cardType": "placeholder", "label": "占位", "x": 30, "y": 40 }
            ],
            "links": [ { "id": "l1", "from": "t1", "fromPort": "out", "to": "p1", "toPort": "in" } ]
          }
        }
        """;

        var doc = EditorDocument.Parse(json);

        Assert.Equal(2, doc.Canvas.Cards.Count);
        Assert.Equal("upper", doc.Canvas.Cards[0].Settings["expression"]);
        Assert.Single(doc.Canvas.Links);
        Assert.Equal("t1", doc.Canvas.Links[0].From);
    }

    [Fact]
    public void Should_ExportDeployableConfigWithoutCanvas()
    {
        const string json = """
        {
          "sessions": [
            { "sessionId": "a", "kindId": "length-prefix", "channels": [
              { "channelId": "c", "direction": "Client", "endpoints": [ { "host": "127.0.0.1", "port": 1 } ] } ] }
          ],
          "canvas": { "cards": [ { "id": "a", "cardType": "session" } ], "links": [] }
        }
        """;

        var deploy = EditorDocument.Parse(json).ToDeployable();

        Assert.Single(deploy.Sessions);
        // 部署配置里不应出现画布信息。
        var text = deploy.ToJson();
        Assert.DoesNotContain("canvas", text);
        Assert.DoesNotContain("cardType", text);
    }

    [Fact]
    public void Should_RoundTripDocumentWithCamelCase()
    {
        const string json = """
        {
          "formatVersion": 1, "name": "round",
          "sessions": [ { "sessionId": "x", "kindId": "length-prefix",
            "kindSettings": { "prefixBytes": 4 }, "channels": [] } ],
          "canvas": { "cards": [ { "id": "x", "cardType": "session", "label": "X" } ], "links": [] }
        }
        """;

        var doc = EditorDocument.Parse(json);
        var back = EditorDocument.Parse(doc.ToJson());

        Assert.Equal("round", back.Name);
        Assert.Equal("x", back.Sessions[0].SessionId);
        Assert.NotNull(back.Sessions[0].KindSettings);
        Assert.Equal(4, back.Sessions[0].KindSettings!.Value.GetProperty("prefixBytes").GetInt32());
        Assert.Single(back.Canvas.Cards);
        // 自定义 Relaxed options 必须保留 camelCase，否则会退化成 PascalCase。
        Assert.Contains("\"sessionId\"", doc.ToJson());
    }

    [Fact]
    public async Task Should_LoadConfigPathAndExposeIt()
    {
        const string json = """{ "sessions": [ { "sessionId": "f", "kindId": "length-prefix", "channels": [] } ] }""";
        var path = TempFile(json);
        try
        {
            await using var server = NewServer(path);
            Assert.Equal(Path.GetFullPath(path), server.ConfigPath);
            Assert.Single(server.CurrentDocument.Sessions);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>极简文本 codec，仅供注册用。</summary>
    private sealed class TextOnlyCodec : IPayloadCodec, ITextPayloadCodec
    {
        public TextOnlyCodec(PayloadCodecContext ctx) => _ = ctx;

        public string CodecId => "text";

        public PayloadMessage Decode(ReadOnlySpan<byte> frame) =>
            PayloadMessage.From(System.Text.Encoding.UTF8.GetString(frame), "text");

        public void Encode(PayloadMessage message, System.Buffers.IBufferWriter<byte> writer)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(message.As<string>());
            bytes.CopyTo(writer.GetSpan(bytes.Length));
            writer.Advance(bytes.Length);
        }

        public PayloadMessage FromText(string text) => PayloadMessage.From(text, "text");
    }
}
