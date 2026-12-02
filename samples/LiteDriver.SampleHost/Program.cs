using System.Text;
using LiteDriver.Configuration;
using LiteDriver.Hosting;
using LiteDriver.Observability;
using LiteDriver.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LiteDriver.SampleHost;

/// <summary>
/// 通用主机示例：用 <see cref="Host.CreateApplicationBuilder"/> 承载一个 <see cref="Session"/>，
/// 演示注册协议种类与编解码器、启动会话、单在途交换、断链自动重连与优雅停机。
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // 传了 --config 就走「配置文件驱动」模式，否则跑内置演示。
        var configPath = GetArg(args, "--config");
        if (configPath is not null)
        {
            return await RunFromConfigAsync(args, configPath).ConfigureAwait(false);
        }

        var builder = Host.CreateApplicationBuilder(args);

        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.TimestampFormat = "HH:mm:ss.fff ";
        });
        builder.Logging.SetMinimumLevel(LogLevel.Information);

        // 一个本地模拟设备，供会话的客户端通道拨号。
        await using var fake = new FakeDeviceServer();
        fake.Start();

        // ---- 通用主机集成：注册协议种类 + 初始会话配置 ----
        builder.Services.AddSession(
            catalog =>
            {
                // 静态工厂委托：NativeAOT 下全部分支在编译期可达。
                catalog.RegisterKind(
                    "line-lp",
                    static ctx => new LineDeviceKind(ctx),
                    LineKindSettings.Validate);
                catalog.RegisterKind("line-hb", static ctx => new LineHeartbeatKind(ctx));
            },
            host =>
            {
                host.InitialSession = new SessionDescriptor
                {
                    SessionId = "press-01",
                    KindId = "line-lp",
                    Channels =
                    [
                        new ChannelDescriptor
                        {
                            ChannelId = "cmd",
                            Direction = ChannelDirection.Client,
                            Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = fake.Port }],
                            Retry = new RetryOptions { InitialMs = 200, MaxMs = 2000 }
                        }
                    ]
                };
            });

        builder.Services.AddSessionObserver<LoggingObserver>();

        using var host = builder.Build();

        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("SampleHost");
        var session = host.Services.GetRequiredService<Session>();

        logger.LogInformation("模拟设备已启动，端口 {Port}", fake.Port);

        await host.StartAsync();

        // ---- 等链路就绪并做一次单在途交换 ----
        try
        {
            await session.WaitUntilReadyAsync("cmd", TimeSpan.FromSeconds(10));
            using var result = await session.ExchangeAsync("PING"u8.ToArray(), TimeSpan.FromSeconds(5));

            // 本例的帧含 2 字节长度前缀，打印时跳过前缀只显示载荷。
            var payload = result.Response.Length > 2 ? result.Response[2..] : default;
            var text = result.Disposition == CommandDisposition.Executed
                ? Encoding.ASCII.GetString(payload.Span)
                : "(无响应载荷)";
            logger.LogInformation(
                "交换结果 {Disposition} 载荷='{Text}' conn={Conn} epoch={Epoch}",
                result.Disposition, text, result.ConnectionId, result.Epoch);
        }
        catch (TimeoutException ex)
        {
            logger.LogWarning("等待链路就绪超时：{Message}", ex.Message);
        }

        // ---- 演示对端断链后的自动重连 ----
        logger.LogInformation("触发一次设备侧断链，观察自动重连…");
        var beforeConn = fake.TotalConnections;
        try
        {
            await session.SendFrameAsync("cmd", "#drop"u8.ToArray(), CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            // 对端可能已在此之前断开，忽略。
        }

        var reconnected = false;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (fake.TotalConnections > beforeConn && session.GetChannelState("cmd") == LinkState.Ready)
            {
                reconnected = true;
                break;
            }

            await Task.Delay(200);
        }

        logger.LogInformation(
            "重连{Result}：连接次数 {Count}，当前状态 {State}",
            reconnected ? "成功" : "未在预期时间内完成", fake.TotalConnections, session.GetChannelState("cmd"));

        logger.LogInformation("开始停机…");
        await host.StopAsync();
        logger.LogInformation("已停机，模拟设备累计命令 {Count} 条", fake.TotalCommands);
        return 0;
    }

    /// <summary>
    /// 用一份保存好的配置文件启动。支持两种输入：纯 <see cref="SessionFileConfig"/>，
    /// 或编排导出的文档（取其 sessions）。这样从编排页面导出的文件可以直接上线。
    /// 配置非法或一个会话都起不来时返回非零码，不带病运行。
    /// </summary>
    private static async Task<int> RunFromConfigAsync(string[] args, string path)
    {
        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"配置文件不存在：{path}");
            return 2;
        }

        List<SessionDescriptor> descriptors;
        IReadOnlyList<string> dataFlowNodeTypes;
        try
        {
            (descriptors, dataFlowNodeTypes) = await LoadDescriptorsAsync(path).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException)
        {
            Console.Error.WriteLine($"配置文件读取失败：{ex.Message}");
            return 2;
        }

        if (descriptors.Count == 0)
        {
            Console.Error.WriteLine($"配置文件 {path} 不含任何会话，拒绝启动。");
            return 2;
        }

        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.TimestampFormat = "HH:mm:ss.fff ";
        });
        builder.Logging.SetMinimumLevel(LogLevel.Information);

        // 配置里引用的每个 kindId 都必须在启动期注册，否则该会话会以 kind_unknown 被拒。
        builder.Services.AddSession(
            catalog => catalog
                .RegisterKind("line-lp", static ctx => new LineDeviceKind(ctx), LineKindSettings.Validate)
                .RegisterKind("line-hb", static ctx => new LineHeartbeatKind(ctx))
                .RegisterKind("length-prefix", static ctx => new LengthPrefixKind(ctx), LengthPrefixKind.ValidateSettings)
                .RegisterKind("terminator", static ctx => new TerminatorKind(ctx), TerminatorKind.ValidateSettings)
                .RegisterKind("fixed-length", static ctx => new FixedLengthKind(ctx), FixedLengthKind.ValidateSettings)
                .RegisterKind("passthrough", static ctx => new PassthroughKind(ctx)),
            host => { });
        builder.Services.AddSessionObserver<LoggingObserver>();

        using var host = builder.Build();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("SampleHost.Config");
        var session = host.Services.GetRequiredService<Session>();

        await host.StartAsync();

        foreach (var descriptor in descriptors)
        {
            var result = await session.StartAsync(descriptor).ConfigureAwait(false);
            if (result.Succeeded)
            {
                // 服务端通道必须报出实际端口，否则用户不知道服务在哪监听。
                var channels = string.Join("，", descriptor.Channels.Select(c =>
                {
                    if (c.Direction != ChannelDirection.Server)
                    {
                        return c.ChannelId + "(客户端)";
                    }

                    var port = session.GetBoundPort(c.ChannelId);
                    return $"{c.ChannelId}(监听 {c.Host}:{port})";
                }));

                logger.LogInformation("会话 {Id} 已启动：{Channels}", descriptor.SessionId, channels);
            }
            else
            {
                logger.LogError("会话 {Id} 启动失败：{Issues}", descriptor.SessionId, result.Describe());
            }
        }

        if (session.State != RunState.Running)
        {
            Console.Error.WriteLine("没有任何会话启动成功，退出。");
            await host.StopAsync().ConfigureAwait(false);
            return 2;
        }

        var listening = descriptors
            .SelectMany(d => d.Channels
                .Where(c => c.Direction == ChannelDirection.Server)
                .Select(c => $"{d.SessionId}/{c.ChannelId} -> {c.Host}:{session.GetBoundPort(c.ChannelId)}"))
            .ToList();

        Console.WriteLine(listening.Count > 0
            ? "配置已加载，正在监听：" + string.Join("；", listening)
            : "配置已加载（无服务端通道，仅出站）。");

        // 会话只承载连接层；图里的数据处理节点不会被编译进来，必须明确告知，
        // 否则用户会以为部署后数据已经被处理。
        if (dataFlowNodeTypes.Count > 0)
        {
            Console.WriteLine(
                $"注意：图中的 {string.Join("、", dataFlowNodeTypes)} 节点不会随配置部署——"
                + "本宿主只建立连接、编解码器按配置工作，但数据流路由需经由编排引擎或自行接线。");
        }

        Console.WriteLine("按 Ctrl+C 退出。");
        var stop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.TrySetResult(true);
        };
        await stop.Task.ConfigureAwait(false);

        await host.StopAsync().ConfigureAwait(false);
        Console.WriteLine("已停止。");
        return 0;
    }

    /// <summary>
    /// 读取配置文件：顶层有 graph/sessions 视为编排文档（只取 sessions），
    /// 否则按纯会话文件解析。同时返回图里未被编译进会话的数据处理节点类型，
    /// 供调用方提示用户「部署后只有连接、没有数据流」。
    /// </summary>
    internal static async ValueTask<(List<SessionDescriptor> Descriptors, IReadOnlyList<string> DataFlowNodeTypes)>
        LoadDescriptorsAsync(string path)
    {
        var json = await File.ReadAllTextAsync(path).ConfigureAwait(false);

        using var probe = System.Text.Json.JsonDocument.Parse(json);
        var root = probe.RootElement;

        if (root.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            var isDocument = root.TryGetProperty("graph", out _) || root.TryGetProperty("Graph", out _) ||
                             root.TryGetProperty("sessions", out _) || root.TryGetProperty("Sessions", out _);
            if (isDocument)
            {
                // 用文档类型统一收集，避免与 OrchestrationDocument 各写一份清单。
                var dataFlow = new List<string>();
                if ((root.TryGetProperty("graph", out var g) || root.TryGetProperty("Graph", out g)) &&
                    g.ValueKind == System.Text.Json.JsonValueKind.Object &&
                    (g.TryGetProperty("nodes", out var nodes) || g.TryGetProperty("Nodes", out nodes)) &&
                    nodes.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var node in nodes.EnumerateArray())
                    {
                        if ((node.TryGetProperty("nodeType", out var nt) || node.TryGetProperty("NodeType", out nt)) &&
                            nt.ValueKind == System.Text.Json.JsonValueKind.String)
                        {
                            var type = nt.GetString();
                            if (type is not null &&
                                LiteDriver.Orchestration.OrchestrationDocument.DataFlowNodeTypes.Contains(type) &&
                                !dataFlow.Contains(type))
                            {
                                dataFlow.Add(type);
                            }
                        }
                    }
                }

                // 没有 sessions 说明保存时图未编译通过，无法直接启动。
                if ((root.TryGetProperty("sessions", out var se) || root.TryGetProperty("Sessions", out se)) &&
                    se.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    var parsed = System.Text.Json.JsonSerializer.Deserialize(
                        se.GetRawText(), SessionJsonContext.Default.SessionDescriptorArray);
                    return (parsed is null ? [] : [.. parsed], dataFlow);
                }

                return ([], dataFlow);
            }
        }

        var file = System.Text.Json.JsonSerializer.Deserialize(json, SessionJsonContext.Default.SessionFileConfig);
        return (file is null ? [] : [.. file.Sessions], []);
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

}

/// <summary>把会话事件桥接到 <see cref="ILogger"/>，演示观测接入方式。</summary>
public sealed class LoggingObserver : ISessionObserver
{
    private readonly ILogger<LoggingObserver> _logger;

    public LoggingObserver(ILogger<LoggingObserver> logger) => _logger = logger;

    public void OnEvent(in SessionEvent e)
    {
        // 只记录有价值的状态迁移，避免高频事件刷屏。
        var level = e.Kind switch
        {
            SessionEventKind.Ready => LogLevel.Information,
            SessionEventKind.Faulted or SessionEventKind.HandshakeFailed or SessionEventKind.HeartbeatTimeout => LogLevel.Warning,
            SessionEventKind.SessionStarted or SessionEventKind.SessionStopped => LogLevel.Information,
            SessionEventKind.StateChanged => LogLevel.Debug,
            _ => LogLevel.Trace
        };

        _logger.Log(level, "[{Kind}] {Session}/{Channel} conn={Conn} epoch={Epoch} {Detail}",
            e.Kind, e.SessionId ?? "-", e.ChannelId ?? "-", e.ConnectionId, e.Epoch, e.Detail);
    }
}
