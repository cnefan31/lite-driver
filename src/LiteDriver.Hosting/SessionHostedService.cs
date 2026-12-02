using LiteDriver.Configuration;
using LiteDriver.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace LiteDriver.Hosting;

/// <summary>通用主机选项。</summary>
public sealed class SessionHostOptions
{
    /// <summary>启动时使用的会话配置。为 <c>null</c> 时主机不启动任何会话。</summary>
    public SessionDescriptor? InitialSession { get; set; }

    /// <summary>启动时等待会话就绪的最长时间。</summary>
    public TimeSpan StartupTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>停机时等待在途任务退出的最长时间。</summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// 把一个 <see cref="Session"/> 作为 <see cref="IHostedService"/> 托管。
/// 只转发启动与停止，不重复实现会话状态机，也不扫描程序集或反射创建类型。
/// </summary>
public sealed class SessionHostedService : IHostedService
{
    private readonly Session _session;
    private readonly SessionHostOptions _options;

    public SessionHostedService(Session session, SessionHostOptions options)
    {
        _session = session;
        _options = options;
    }

    public Session Session => _session;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_options.InitialSession is null)
        {
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_options.StartupTimeout);

        var result = await _session.StartAsync(_options.InitialSession, cts.Token).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            // 启动期配置非法属致命错误：让主机启动失败，而不是带病运行。
            throw new InvalidOperationException("Session 启动失败：" + result.Describe());
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_options.ShutdownTimeout);
        await _session.StopAsync(cts.Token).ConfigureAwait(false);
    }
}

/// <summary>DI 注册扩展。</summary>
public static class SessionServiceCollectionExtensions
{
    /// <summary>
    /// 注册 <see cref="Session"/> 与其 <see cref="SessionHostedService"/>。
    /// 协议种类与编解码器在 <paramref name="configure"/> 里用显式工厂注册，不做程序集扫描。
    /// </summary>
    public static IServiceCollection AddSession(
        this IServiceCollection services,
        Action<SessionCatalog> configure,
        Action<SessionHostOptions>? configureHost = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var catalog = new SessionCatalog();
        configure(catalog);

        // 用 TryAdd 语义：重复调用不会注册多个实例或重复启动。
        services.TryAddSingleton(catalog);
        services.TryAddSingleton(sp =>
        {
            // 观察者是可选依赖：容器内有就用，否则零开销 Null 实现。
            var observer = sp.GetService<ISessionObserver>();
            var configured = sp.GetRequiredService<SessionCatalog>();
            return observer is null ? configured.Build() : configured.UseObserver(observer).Build();
        });

        services.TryAddSingleton(sp =>
        {
            var options = new SessionHostOptions();
            configureHost?.Invoke(options);
            return options;
        });

        // 必须用实现类型登记：TryAddEnumerable 靠 ServiceType+ImplementationType 去重。
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, SessionHostedService>());

        return services;
    }

    /// <summary>注册一个自定义观察者，供 <c>AddSession</c> 自动取用。</summary>
    public static IServiceCollection AddSessionObserver<
        [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(
            System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)] TObserver>(
        this IServiceCollection services)
        where TObserver : class, ISessionObserver
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<ISessionObserver, TObserver>();
        return services;
    }
}
