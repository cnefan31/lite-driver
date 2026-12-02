using LiteDriver.Observability;
using LiteDriver.Protocol;
using LiteDriver.Transport;

namespace LiteDriver;

/// <summary>
/// 协议与编解码器注册表：把配置里的字符串键映射到启动期静态注册的工厂委托。
/// <para>
/// <b>AOT 前提</b>：NativeAOT 禁止按类型名动态加载程序集或反射创建类型，
/// 所以「配置驱动」只能表现为「配置里填注册表键」，实现必须在启动期静态注册。
/// </para>
/// <para>
/// 注册表本身只在构建阶段存在，建好 <see cref="Session"/> 后即冻结。
/// 它不持有任何连接状态，也不是全局单例——每个 Session 一份，互不影响。
/// </para>
/// </summary>
public sealed class SessionCatalog
{
    private readonly KindRegistry _kinds = new();
    private readonly PayloadCodecRegistry _codecs = new();
    private ITransportFactory _transport = SocketTransportFactory.Instance;
    private IEndpointResolver _resolver = SystemEndpointResolver.Instance;
    private IChaosPolicy _chaos = NullChaosPolicy.Instance;
    private TimeProvider _time = TimeProvider.System;
    private ISessionObserver _observer = NullSessionObserver.Instance;
    private SessionMessageHandler? _handler;

    internal KindRegistry Kinds => _kinds;

    internal PayloadCodecRegistry Codecs => _codecs;

    /// <summary>已注册的协议种类键。</summary>
    public IReadOnlyCollection<string> KindKeys => _kinds.Keys;

    /// <summary>已注册的编解码器键。</summary>
    public IReadOnlyCollection<string> CodecKeys => _codecs.Keys;

    /// <summary>
    /// 注册协议种类。<paramref name="kindId"/> 是配置里的稳定字符串键，
    /// <b>不是 CLR 类型名</b>；工厂必须静态可分析（推荐 <c>static ctx =&gt; new XxxKind(ctx)</c>）。
    /// </summary>
    public SessionCatalog RegisterKind(string kindId, Func<ProtocolContext, IDeviceKind> factory) =>
        RegisterKind(kindId, factory, null);

    /// <summary>注册协议种类，并附带其私有参数校验器。</summary>
    public SessionCatalog RegisterKind(
        string kindId,
        Func<ProtocolContext, IDeviceKind> factory,
        KindSettingsValidator? settingsValidator)
    {
        _kinds.Register(kindId, factory, settingsValidator);
        return this;
    }

    /// <summary>
    /// 一次性注册全部内置协议种类，让常见帧格式**完全靠配置**使用，无需写代码。
    /// <para>
    /// 注册的键：<c>length-prefix</c>、<c>terminator</c>、<c>fixed-length</c>、
    /// <c>passthrough</c>、<c>delimited</c>。各自的 <c>kindSettings</c> 键见
    /// <see cref="Protocol.LengthPrefixKind"/> 等类型。
    /// </para>
    /// </summary>
    public SessionCatalog UseBuiltInKinds()
    {
        RegisterKind("length-prefix", static ctx => new LengthPrefixKind(ctx), LengthPrefixKind.ValidateSettings);
        RegisterKind("terminator", static ctx => new TerminatorKind(ctx), TerminatorKind.ValidateSettings);
        RegisterKind("fixed-length", static ctx => new FixedLengthKind(ctx), FixedLengthKind.ValidateSettings);
        RegisterKind("passthrough", static ctx => new PassthroughKind(ctx));
        RegisterKind("delimited", static ctx => new DelimitedKind(ctx), DelimitedKind.ValidateSettings);
        return this;
    }

    /// <summary>
    /// 注册载荷编解码器。<paramref name="codecId"/> 是配置里的稳定键，不是 CLR 类型名。
    /// </summary>
    public SessionCatalog RegisterCodec(
        string codecId,
        Func<PayloadCodecContext, IPayloadCodec> factory,
        PayloadCodecSettingsValidator? settingsValidator = null)
    {
        _codecs.Register(codecId, factory, settingsValidator);
        return this;
    }

    /// <summary>
    /// 设置本会话唯一的消息处理委托。所有通道收到的消息都投递给它，
    /// 可用 <see cref="SessionMessage.ChannelId"/> 区分来源。
    /// </summary>
    public SessionCatalog OnMessage(SessionMessageHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _handler = handler;
        return this;
    }

    /// <summary>设置观测者，接收本会话的结构化事件。</summary>
    public SessionCatalog UseObserver(ISessionObserver observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        _observer = observer;
        return this;
    }

    /// <summary>替换拨号实现，便于测试注入故障。</summary>
    public SessionCatalog UseTransportFactory(ITransportFactory transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
        return this;
    }

    /// <summary>替换端点解析实现，便于测试注入 DNS 行为。</summary>
    public SessionCatalog UseEndpointResolver(IEndpointResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        _resolver = resolver;
        return this;
    }

    /// <summary>注入故障策略，用于测试重连与超时路径。</summary>
    public SessionCatalog UseChaosPolicy(IChaosPolicy chaos)
    {
        ArgumentNullException.ThrowIfNull(chaos);
        _chaos = chaos;
        return this;
    }

    /// <summary>注入时间提供器，便于用 <c>FakeTimeProvider</c> 做确定性测试。</summary>
    public SessionCatalog UseTimeProvider(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
        return this;
    }

    /// <summary>
    /// 一次构建多个 Session 的集合。用法与单个 Session 相同，
    /// 只是这批 Session 共享同一份协议与编解码器注册结果。
    /// <para>
    /// 返回的 <see cref="Configuration.SessionSet"/> 不做任何跨 Session 协调：
    /// 只负责「一起启动、一起释放」，单个失败不影响其余。
    /// </para>
    /// </summary>
    public Configuration.SessionSet BuildSet()
    {
        // 先冻结一次，确保 Set 内所有 Session 共用同一份不可变注册表。
        _kinds.Freeze();
        _codecs.Freeze();
        return new Configuration.SessionSet { BuildSession = BuildWithFrozenRegistry };
    }

    /// <summary>
    /// 直接从配置启动一组 Session：解析 JSON → 逐个校验并启动 → 返回集合。
    /// 单个 Session 失败不影响其余，失败项在报告的 <c>Failed</c> 里。
    /// </summary>
    public async ValueTask<(Configuration.SessionSet Set, Configuration.SessionSetStartReport Report)> StartFromJsonAsync(
        string json,
        CancellationToken cancellationToken = default)
    {
        var file = Configuration.SessionFileConfig.Parse(json);
        var set = BuildSet();
        var report = await set.StartAllAsync(file.Sessions, cancellationToken).ConfigureAwait(false);
        return (set, report);
    }

    /// <summary>
    /// 构建一个 Session 并冻结注册表。每个 Session 独立一份注册结果，
    /// 构建后再注册会抛异常——保证 NativeAOT 下全部实现编译期可达。
    /// </summary>
    public Session Build()
    {
        _kinds.Freeze();
        _codecs.Freeze();
        return BuildWithFrozenRegistry();
    }

    /// <summary>注册表已冻结的前提下直接造 Session。</summary>
    private Session BuildWithFrozenRegistry() =>
        new(this, _time, _transport, _resolver, _chaos, _observer, _handler);

    internal string? ValidateKindSettings(string kindId, ReadOnlyMemory<byte> settings) =>
        _kinds.ValidateSettings(kindId, settings);

    internal string? ValidateCodecSettings(string codecId, ReadOnlyMemory<byte> settings) =>
        _codecs.ValidateSettings(codecId, settings);
}
