using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LiteDriver.Configuration;
using LiteDriver.Observability;
using LiteDriver.Protocol;
using Xunit;

namespace LiteDriver.Tests;

/// <summary>
/// 完全可配置化：常见帧格式只靠 <c>kindSettings</c> 就能用起来，不写任何协议实现类。
/// <para>
/// 这些测试刻意不引用任何自定义 <c>IDeviceKind</c>，验证
/// <c>UseBuiltInKinds()</c> + JSON 配置确实覆盖了内置分帧器。
/// </para>
/// </summary>
public sealed class ConfigurableKindTests
{
    /// <summary>
    /// 让对端在回包后保持连接，直到测试结束再关闭。
    /// <para>
    /// 若对端回完就断开，库会读到响应与 FIN 竞争：拆链路径按设计把结果判成
    /// <c>SentOutcomeUnknown</c>，测试便偶发失败。真实设备不会一问一答后立刻挂断。
    /// </para>
    /// </summary>
    private static async Task HoldUntilCancelledAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException)
        {
            // 正常收尾。
        }
    }

    /// <summary>纯配置构建：只用内置种类，从 JSON 读整份会话描述。</summary>
    private static Session NewConfigurableSession(ISessionObserver? observer = null, SessionMessageHandler? handler = null)
    {
        var catalog = new SessionCatalog()
            .UseBuiltInKinds()
            .UseObserver(observer ?? NullSessionObserver.Instance);

        if (handler is not null)
        {
            catalog.OnMessage(handler);
        }

        return catalog.Build();
    }

    private static SessionDescriptor Parse(string json) =>
        JsonSerializer.Deserialize(json, SessionJsonContext.Default.SessionDescriptor)
        ?? throw new InvalidOperationException("配置解析失败");

    /// <summary>取一个空闲端口，供"对端监听、本端拨号"的服务端使用。</summary>
    private static TcpListener StartPeer(out int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(8);
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return listener;
    }

    [Fact]
    public async Task Should_UseLengthPrefixKindPurelyFromJson()
    {
        var listener = StartPeer(out var port);
        var accepted = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var hold = new CancellationTokenSource();
        var peerTask = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                var header = new byte[2];
                await stream.ReadExactlyAsync(header);
                var length = (header[0] << 8) | header[1];
                var body = new byte[length];
                await stream.ReadExactlyAsync(body);
                accepted.TrySetResult(body);

                // 回一帧（2 字节长度前缀 + PONG）
                var reply = Encoding.ASCII.GetBytes("PONG");
                var frame = new byte[2 + reply.Length];
                frame[0] = (byte)(reply.Length >> 8);
                frame[1] = (byte)reply.Length;
                reply.CopyTo(frame, 2);
                await stream.WriteAsync(frame);
                await stream.FlushAsync();

                // 回包后保持连接，避免响应与 FIN 竞争。
                await HoldUntilCancelledAsync(hold.Token);
            }
            catch (Exception ex)
            {
                accepted.TrySetException(ex);
            }
        });

        try
        {
            // 整份配置来自 JSON：没有任何 C# 协议类。
            var descriptor = Parse($$"""
            {
              "sessionId": "cfg-length-prefix",
              "kindId": "length-prefix",
              "kindSettings": { "prefixBytes": 2, "bigEndian": true, "lengthIncludesHeader": false },
              "channels": [
                {
                  "channelId": "dial",
                  "direction": "Client",
                  "endpoints": [ { "host": "127.0.0.1", "port": {{port}} } ],
                  "retry": { "initialMs": 100, "maxMs": 500, "jitter": 0 }
                }
              ]
            }
            """);

            await using var session = NewConfigurableSession();
            var start = await session.StartAsync(descriptor);
            Assert.True(start.Succeeded, start.Describe());

            await session.WaitUntilReadyAsync("dial", TimeSpan.FromSeconds(10));

            using var result = await session.ExchangeAsync("PING"u8.ToArray(), TimeSpan.FromSeconds(5));
            Assert.Equal(CommandDisposition.Executed, result.Disposition);
            Assert.Equal("PONG", Encoding.ASCII.GetString(result.Response.Span[2..]));

            var received = await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("PING", Encoding.ASCII.GetString(received));
        }
        finally
        {
            hold.Cancel();
            listener.Stop();
            await peerTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Should_UseTerminatorKindPurelyFromJson()
    {
        var listener = StartPeer(out var port);
        var accepted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var hold = new CancellationTokenSource();
        var peerTask = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();

                // 端点帧以 0x0a 结尾，必须读到终止符再判帧，单次 Read 可能只拿到半帧。
                var collected = new List<byte>(64);
                var one = new byte[1];
                while (true)
                {
                    var n = await stream.ReadAsync(one);
                    if (n == 0)
                    {
                        break;
                    }

                    collected.Add(one[0]);
                    if (one[0] == 0x0a)
                    {
                        break;
                    }
                }

                accepted.TrySetResult(Encoding.ASCII.GetString(collected.ToArray()));

                await stream.WriteAsync("OK\n"u8.ToArray());
                await stream.FlushAsync();
                await HoldUntilCancelledAsync(hold.Token);
            }
            catch (Exception ex)
            {
                accepted.TrySetException(ex);
            }
        });

        try
        {
            var descriptor = Parse($$"""
            {
              "sessionId": "cfg-terminator",
              "kindId": "terminator",
              "kindSettings": { "terminator": "0a", "includeTerminator": false },
              "channels": [
                {
                  "channelId": "dial",
                  "direction": "Client",
                  "endpoints": [ { "host": "127.0.0.1", "port": {{port}} } ],
                  "retry": { "initialMs": 100, "maxMs": 500, "jitter": 0 }
                }
              ]
            }
            """);

            await using var session = NewConfigurableSession();
            var start = await session.StartAsync(descriptor);
            Assert.True(start.Succeeded, start.Describe());

            await session.WaitUntilReadyAsync("dial", TimeSpan.FromSeconds(10));

            using var result = await session.ExchangeAsync("HELLO"u8.ToArray(), TimeSpan.FromSeconds(5));
            Assert.Equal(CommandDisposition.Executed, result.Disposition);

            // includeTerminator=false：交付给业务的响应帧不含终止符。
            Assert.Equal("OK", Encoding.ASCII.GetString(result.Response.Span));

            // 线上字节始终带终止符：includeTerminator 只影响交付的帧是否含它。
            Assert.Equal("HELLO\n", await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            hold.Cancel();
            listener.Stop();
            await peerTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Should_UseDelimitedKindPurelyFromJson()
    {
        var listener = StartPeer(out var port);
        var accepted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var hold = new CancellationTokenSource();
        var peerTask = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();

                // 起始/结束标记帧：读到 ETX 才算完整，单次 Read 可能只有半帧。
                var collected = new List<byte>(64);
                var one = new byte[1];
                while (true)
                {
                    var n = await stream.ReadAsync(one);
                    if (n == 0)
                    {
                        break;
                    }

                    collected.Add(one[0]);
                    if (one[0] == 0x03)
                    {
                        break;
                    }
                }

                accepted.TrySetResult(Encoding.ASCII.GetString(collected.ToArray()));

                // 回一帧：STX + OK + ETX
                await stream.WriteAsync(new byte[] { 0x02, (byte)'O', (byte)'K', 0x03 });
                await stream.FlushAsync();
                await HoldUntilCancelledAsync(hold.Token);
            }
            catch (Exception ex)
            {
                accepted.TrySetException(ex);
            }
        });

        try
        {
            var descriptor = Parse($$"""
            {
              "sessionId": "cfg-delimited",
              "kindId": "delimited",
              "kindSettings": { "start": "02", "end": "03" },
              "channels": [
                {
                  "channelId": "dial",
                  "direction": "Client",
                  "endpoints": [ { "host": "127.0.0.1", "port": {{port}} } ],
                  "retry": { "initialMs": 100, "maxMs": 500, "jitter": 0 }
                }
              ]
            }
            """);

            await using var session = NewConfigurableSession();
            var start = await session.StartAsync(descriptor);
            Assert.True(start.Succeeded, start.Describe());

            await session.WaitUntilReadyAsync("dial", TimeSpan.FromSeconds(10));

            using var result = await session.ExchangeAsync("PING"u8.ToArray(), TimeSpan.FromSeconds(5));
            Assert.Equal(CommandDisposition.Executed, result.Disposition);

            // 交付的帧包含标记本身：STX + PING + ETX
            var received = await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(new byte[] { 0x02, (byte)'P', (byte)'I', (byte)'N', (byte)'G', 0x03 },
                Encoding.ASCII.GetBytes(received));

            // 交付的响应帧同样包含标记本身。
            Assert.Equal(new byte[] { 0x02, (byte)'O', (byte)'K', 0x03 }, result.Response.ToArray());
        }
        finally
        {
            hold.Cancel();
            listener.Stop();
            await peerTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Should_AcceptServerChannelConfiguredByJsonOnly()
    {
        // 服务端通道也纯配置：JSON 里给 Port=0，运行时取系统分配端口。
        var descriptor = Parse("""
        {
          "sessionId": "cfg-server",
          "kindId": "passthrough",
          "channels": [
            { "channelId": "listen", "direction": "Server", "host": "127.0.0.1", "port": 0 }
          ]
        }
        """);

        await using var session = NewConfigurableSession();
        var start = await session.StartAsync(descriptor);
        Assert.True(start.Succeeded, start.Describe());

        var port = session.GetBoundPort("listen");
        Assert.True(port > 0);

        using var probe = new TcpClient();
        await probe.ConnectAsync(IPAddress.Loopback, port).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(probe.Connected);
    }

    [Theory]
    [InlineData("""{ "prefixBytes": 3 }""", "length-prefix", "prefixBytes")]
    [InlineData("""{ "prefixBytes": 2, "unknownKey": 1 }""", "length-prefix", "未知配置键")]
    [InlineData("""{ "terminator": "zz" }""", "terminator", "terminator")]
    [InlineData("""{ "frameLength": 0 }""", "fixed-length", "frameLength")]
    [InlineData("""{ }""", "delimited", "至少")]
    public void Should_RejectInvalidKindSettingsAtValidation(string settingsJson, string kindId, string expectedFragment)
    {
        // 配置错误必须在配置校验阶段被拒，而不是运行时才炸。
        var descriptor = new SessionDescriptor
        {
            SessionId = "bad",
            KindId = kindId,
            KindSettings = JsonSerializer.Deserialize(settingsJson, SessionJsonContext.Default.JsonElement),
            Channels =
            [
                new ChannelDescriptor
                {
                    ChannelId = "listen", Direction = ChannelDirection.Server, Host = "127.0.0.1", Port = 0
                }
            ]
        };

        var result = FrozenSession.Create(
            descriptor,
            ["length-prefix", "terminator", "fixed-length", "passthrough", "delimited"],
            ValidateKind,
            null,
            null);

        Assert.False(result.IsValid);
        Assert.Contains(
            result.Issues,
            i => i.Code == "kind_settings_invalid" && i.Message.Contains(expectedFragment, StringComparison.Ordinal));
    }

    /// <summary>复用内置种类的校验器，模拟 <c>UseBuiltInKinds()</c> 的注册效果。</summary>
    private static string? ValidateKind(string kindId, ReadOnlyMemory<byte> settings) => kindId switch
    {
        "length-prefix" => LengthPrefixKind.ValidateSettings(settings.Span),
        "terminator" => TerminatorKind.ValidateSettings(settings.Span),
        "fixed-length" => FixedLengthKind.ValidateSettings(settings.Span),
        "delimited" => DelimitedKind.ValidateSettings(settings.Span),
        _ => null
    };

    [Fact]
    public void Should_AcceptEmptySettingsForKindsWithDefaults()
    {
        // 这些种类全部键都可选，空配置应使用缺省值并通过校验。
        Assert.Null(LengthPrefixKind.ValidateSettings(ReadOnlySpan<byte>.Empty));
        Assert.Null(TerminatorKind.ValidateSettings(ReadOnlySpan<byte>.Empty));
        Assert.Null(FixedLengthKind.ValidateSettings(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void Should_ExposeAllBuiltInKindKeys()
    {
        var catalog = new SessionCatalog().UseBuiltInKinds();

        var expected = new[] { "delimited", "fixed-length", "length-prefix", "passthrough", "terminator" };
        Assert.Equal(expected, catalog.KindKeys.OrderBy(k => k, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task Should_StartMultipleSessionsFromOneJsonFile()
    {
        // 一份配置描述多台设备：两个独立 Session，各自一个服务端通道。
        const string json = """
        {
          "sessions": [
            { "sessionId": "dev-a", "kindId": "passthrough",
              "channels": [ { "channelId": "listen", "direction": "Server", "host": "127.0.0.1", "port": 0 } ] },
            { "sessionId": "dev-b", "kindId": "passthrough",
              "channels": [ { "channelId": "listen", "direction": "Server", "host": "127.0.0.1", "port": 0 } ] }
          ]
        }
        """;

        var catalog = new SessionCatalog().UseBuiltInKinds();
        var (set, report) = await catalog.StartFromJsonAsync(json);

        await using (set)
        {
            Assert.True(report.AllSucceeded, report.Describe());
            Assert.Equal(["dev-a", "dev-b"], set.SessionIds);

            // 两个 Session 各自绑到不同端口，互不影响。
            var portA = set["dev-a"].GetBoundPort("listen");
            var portB = set["dev-b"].GetBoundPort("listen");
            Assert.True(portA > 0 && portB > 0);
            Assert.NotEqual(portA, portB);
        }
    }

    [Fact]
    public async Task Should_KeepOtherSessionsRunningWhenOneFailsToStart()
    {
        // 单个 Session 配置非法不影响其它：这是「无全局仲裁」的部署形态验证。
        const string json = """
        {
          "sessions": [
            { "sessionId": "good", "kindId": "passthrough",
              "channels": [ { "channelId": "listen", "direction": "Server", "host": "127.0.0.1", "port": 0 } ] },
            { "sessionId": "bad", "kindId": "not-registered",
              "channels": [ { "channelId": "listen", "direction": "Server", "host": "127.0.0.1", "port": 0 } ] }
          ]
        }
        """;

        var catalog = new SessionCatalog().UseBuiltInKinds();
        var (set, report) = await catalog.StartFromJsonAsync(json);

        await using (set)
        {
            Assert.False(report.AllSucceeded);
            Assert.Equal(["good"], report.Started.ToArray());
            Assert.Single(report.Failed);
            Assert.Equal("bad", report.Failed[0].SessionId);
            Assert.Contains(report.Failed[0].Issues, i => i.Code == "kind_unknown");

            // 健康的那个仍在运行。
            Assert.Equal(RunState.Running, set["good"].State);
            Assert.True(set["good"].GetBoundPort("listen") > 0);
            Assert.False(set.TryGet("bad", out _));
        }
    }

    [Fact]
    public async Task Should_ReadWholeConfigFromFile()
    {
        // 从真实文件加载，验证文件路径这条链路。
        const string json = """
        {
          "sessions": [
            { "sessionId": "from-file", "kindId": "terminator",
              "kindSettings": { "terminator": "0a" },
              "channels": [ { "channelId": "listen", "direction": "Server", "host": "127.0.0.1", "port": 0 } ] }
          ]
        }
        """;

        var path = Path.Combine(Path.GetTempPath(), $"litedriver-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, json);

        try
        {
            var file = await SessionFileConfig.LoadAsync(path);
            Assert.Single(file.Sessions);
            Assert.Equal("from-file", file.Sessions[0].SessionId);
            Assert.Equal("terminator", file.Sessions[0].KindId);

            var catalog = new SessionCatalog().UseBuiltInKinds();
            await using var session = catalog.Build();
            var result = await session.StartAsync(file.Sessions[0]);
            Assert.True(result.Succeeded, result.Describe());
            Assert.True(session.GetBoundPort("listen") > 0);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
