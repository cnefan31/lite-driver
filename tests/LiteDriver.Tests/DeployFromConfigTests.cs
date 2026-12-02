using System.Text.Json;
using LiteDriver.Configuration;
using LiteDriver.Protocol;
using LiteDriver.SampleHost;
using Xunit;

namespace LiteDriver.Tests;

/// <summary>
/// 从编排页面导出的配置能直接拿去部署：加载器要同时认编排文档与纯会话文件。
/// 这是「保存成配置文件」闭环的最后一环，缺了它导出就只是留档、不能上线。
/// </summary>
public sealed class DeployFromConfigTests
{
    private static string WriteTemp(string json)
    {
        var path = Path.Combine(Path.GetTempPath(), $"deploy-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public async Task Should_LoadSessionsFromOrchestrationDocument()
    {
        // 编排导出文档：顶层有 graph 与 sessions。
        const string json = """
        {
          "formatVersion": 1,
          "name": "deploy",
          "graph": { "nodes": [], "edges": [] },
          "sessions": [
            {
              "sessionId": "listen",
              "kindId": "length-prefix",
              "channels": [
                { "channelId": "listen", "direction": "Server", "host": "127.0.0.1", "port": 0 }
              ]
            }
          ]
        }
        """;

        var path = WriteTemp(json);
        try
        {
            var (descriptors, _) = await LiteDriver.SampleHost.Program.LoadDescriptorsAsync(path);

            Assert.Single(descriptors);
            Assert.Equal("listen", descriptors[0].SessionId);
            Assert.Equal(ChannelDirection.Server, descriptors[0].Channels[0].Direction);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Should_LoadSessionsFromPlainSessionFile()
    {
        // 纯会话文件：顶层只有 sessions，没有 graph。
        const string json = """
        {
          "sessions": [
            {
              "sessionId": "dev-a",
              "kindId": "passthrough",
              "channels": [
                { "channelId": "listen", "direction": "Server", "port": 0 }
              ]
            }
          ]
        }
        """;

        var path = WriteTemp(json);
        try
        {
            var (descriptors, _) = await LiteDriver.SampleHost.Program.LoadDescriptorsAsync(path);

            Assert.Single(descriptors);
            Assert.Equal("dev-a", descriptors[0].SessionId);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Should_ReturnEmptyWhenDocumentHasNoSessions()
    {
        // 保存时图未通过校验：没有 sessions，不能部署，调用方据此拒绝启动。
        const string json = """
        {
          "formatVersion": 1,
          "name": "draft",
          "graph": { "nodes": [], "edges": [] },
          "sessions": null
        }
        """;

        var path = WriteTemp(json);
        try
        {
            var (descriptors, _) = await LiteDriver.SampleHost.Program.LoadDescriptorsAsync(path);
            Assert.Empty(descriptors);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Should_ThrowOnMalformedJson()
    {
        var path = WriteTemp("this is not json");
        try
        {
            // JsonReaderException 继承自 JsonException，用 ThrowsAny 才不限定精确类型。
            await Assert.ThrowsAnyAsync<JsonException>(async () =>
                await LiteDriver.SampleHost.Program.LoadDescriptorsAsync(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Should_StartLoadedSessionAndBindPort()
    {
        // 端到端：加载导出的配置 → 用内置种类启动 → 端口真实绑定。
        const string json = """
        {
          "sessions": [
            {
              "sessionId": "live",
              "kindId": "length-prefix",
              "channels": [
                { "channelId": "listen", "direction": "Server", "host": "127.0.0.1", "port": 0 }
              ]
            }
          ]
        }
        """;

        var path = WriteTemp(json);
        try
        {
            var (descriptors, _) = await LiteDriver.SampleHost.Program.LoadDescriptorsAsync(path);
            Assert.Single(descriptors);

            await using var session = new SessionCatalog()
                .RegisterKind("length-prefix", static ctx => new LengthPrefixKind(ctx), LengthPrefixKind.ValidateSettings)
                .Build();

            var result = await session.StartAsync(descriptors[0]);
            Assert.True(result.Succeeded, result.Describe());
            Assert.True(session.GetBoundPort("listen") > 0);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Should_ReportDataFlowNodesNotCompiledIntoSession()
    {
        // 会话只承载连接层。图里的 decoder/encoder/handler/sink 不会随配置部署，
        // 必须能被调用方发现，否则用户会误以为部署后数据已被处理。
        const string json = """
        {
          "formatVersion": 1,
          "graph": {
            "nodes": [
              { "id": "srv", "nodeType": "server", "settings": { "kindId": "length-prefix", "port": "0" } },
              { "id": "dec", "nodeType": "decoder", "settings": { "codecId": "text" } },
              { "id": "enc", "nodeType": "encoder", "settings": { "codecId": "text" } },
              { "id": "h", "nodeType": "handler", "settings": { "handlerId": "log" } },
              { "id": "k", "nodeType": "sink", "settings": { "sinkId": "queue" } }
            ],
            "edges": []
          },
          "sessions": [
            {
              "sessionId": "srv",
              "kindId": "length-prefix",
              "channels": [ { "channelId": "srv", "direction": "Server", "port": 0 } ]
            }
          ]
        }
        """;

        var path = WriteTemp(json);
        try
        {
            var (descriptors, dataFlow) = await LiteDriver.SampleHost.Program.LoadDescriptorsAsync(path);

            Assert.Single(descriptors);
            // 四种数据处理节点都应被识别出来。
            Assert.Contains("decoder", dataFlow);
            Assert.Contains("encoder", dataFlow);
            Assert.Contains("handler", dataFlow);
            Assert.Contains("sink", dataFlow);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Should_ReportNoDataFlowForPlainSessionFile()
    {
        const string json = """
        {
          "sessions": [
            { "sessionId": "x", "kindId": "passthrough",
              "channels": [ { "channelId": "l", "direction": "Server", "port": 0 } ] }
          ]
        }
        """;

        var path = WriteTemp(json);
        try
        {
            var (descriptors, dataFlow) = await LiteDriver.SampleHost.Program.LoadDescriptorsAsync(path);

            Assert.Single(descriptors);
            Assert.Empty(dataFlow);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
