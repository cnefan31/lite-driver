using System.Text;
using LiteDriver.Configuration;
using LiteDriver.Hosting;
using LiteDriver.Observability;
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
