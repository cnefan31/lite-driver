using System.Text.Json;
using System.Text.Json.Serialization;

namespace LiteDriver.Configuration;

/// <summary>
/// 一个 Session 的配置：对应<b>一台设备</b>。
/// <para>
/// Session 是唯一的外部管理面。它内部持有协议能力（帧解析器、组帧器、编解码器）
/// 与一个或多个通道，每个通道是一条 TCP 连接，方向可自由组合。
/// Session 自己维护这些连接，Session 之间互不影响。
/// </para>
/// </summary>
public sealed class SessionDescriptor : IJsonOnDeserialized
{
    /// <summary>会话标识，用于日志与诊断，不参与任何全局注册。</summary>
    public string SessionId { get; init; } = "";

    /// <summary>
    /// 协议种类键：决定帧解析器与组帧器。必须在启动期用
    /// <c>SessionCatalog.RegisterKind</c> 注册。
    /// </summary>
    public string KindId { get; init; } = "";

    /// <summary>
    /// 载荷编解码器键（可选）。为空表示帧载荷直接交给业务，不做语义转换。
    /// </summary>
    public string? CodecId { get; init; }

    /// <summary>协议种类私有参数，由该种类按固定键校验，不是任意对象图。</summary>
    public JsonElement? KindSettings { get; init; }

    /// <summary>编解码器私有参数，由该 codec 按固定键校验。</summary>
    public JsonElement? CodecSettings { get; init; }

    /// <summary>
    /// 通道列表。每个通道是一条 TCP 连接，方向由
    /// <see cref="ChannelDescriptor.Direction"/> 决定，可自由组合：
    /// 全客户端、全服务端、客户端发送加服务端接收，都只是配置差异。
    /// </summary>
    public ChannelDescriptor[] Channels { get; set; } = [];

    /// <summary>
    /// 默认写通道。为空时自动取第一个客户端通道；只有一个可写通道时无需关心。
    /// </summary>
    public string? DefaultWriteChannelId { get; set; }

    /// <summary>应用层握手参数。</summary>
    public HandshakeOptions Handshake { get; set; } = new();

    /// <summary>应用层心跳参数。协议无心跳实现时应保持关闭。</summary>
    public HeartbeatOptions Heartbeat { get; set; } = new();

    /// <summary>本会话资源上限。</summary>
    /// <remarks>JSON 中省略时保持类内初始值，避免上限被清零后全部校验失败。</remarks>
    public SessionLimits Limits { get; set; } = new();

    void IJsonOnDeserialized.OnDeserialized()
    {
        // 子对象在 JSON 中整体缺失时会是 null，补回默认实例。
        Channels ??= [];
        Handshake ??= new HandshakeOptions();
        Heartbeat ??= new HeartbeatOptions();
        Limits ??= new SessionLimits();
    }
}

/// <summary>
/// 通道方向。JSON 里写字符串（<c>"Client"</c> / <c>"Server"</c>），
/// 由源生成上下文的 <c>UseStringEnumConverter</c> 处理，不依赖反射。
/// </summary>
public enum ChannelDirection
{
    /// <summary>本端主动拨号到对端：连接由本端发起，可写、可做请求响应交换。</summary>
    Client,

    /// <summary>本端监听并接受对端连入：连接由对端发起，用于接收上报并回写。</summary>
    Server
}

/// <summary>
/// 一个通道：一条 TCP 连接，属于某个 Session。
/// <para>
/// 没有全局监听表，也没有跨会话端口仲裁：同一端口被两个 Session 占用时
/// 由操作系统 bind 直接报错，本库不预先登记。
/// </para>
/// </summary>
public sealed class ChannelDescriptor : IJsonOnDeserialized
{
    /// <summary>通道标识，在所属 Session 内唯一。</summary>
    public string ChannelId { get; init; } = "";

    /// <summary>通道方向。</summary>
    public ChannelDirection Direction { get; init; } = ChannelDirection.Client;

    // ---- Client 方向 ----

    /// <summary>按顺序尝试的端点列表（仅 Client 方向）。</summary>
    public EndpointDescriptor[] Endpoints { get; set; } = [];

    /// <summary>重连退避参数（仅 Client 方向）。</summary>
    public RetryOptions Retry { get; set; } = new();

    // ---- Server 方向 ----

    /// <summary>监听地址（仅 Server 方向）。</summary>
    public string Host { get; init; } = "0.0.0.0";

    /// <summary>监听端口（仅 Server 方向）；0 表示由系统分配。</summary>
    public int Port { get; init; }

    /// <summary>listen backlog（仅 Server 方向）。</summary>
    public int Backlog { get; set; } = 32;

    /// <summary>
    /// 连接接入模式（仅 Server 方向）。默认 <see cref="ListenerSessionMode.Replace"/>：
    /// 该通道同时只保留一条连接，新连接进来即替换旧的。
    /// </summary>
    public ListenerSessionMode AcceptMode { get; init; } = ListenerSessionMode.Replace;

    /// <summary>允许多连接时的上限（仅 <see cref="ListenerSessionMode.Multi"/>）。</summary>
    public int MaxConnections { get; set; } = 64;

    /// <summary>
    /// 把回归成 <c>default</c> 的缺省值补回来。
    /// <see cref="RetryOptions"/> 等子对象若在 JSON 中整体缺失会是 <c>null</c>，也在此补上。
    /// </summary>
    void IJsonOnDeserialized.OnDeserialized()
    {
        if (Backlog == 0)
        {
            Backlog = 32;
        }

        if (MaxConnections == 0)
        {
            MaxConnections = 64;
        }

        // 子对象在 JSON 中整体缺失时会是 null，补回默认实例。
        Endpoints ??= [];
        Retry ??= new RetryOptions();
    }
}

/// <summary>拨号端点。</summary>
public sealed class EndpointDescriptor
{
    public string Host { get; init; } = "";

    public int Port { get; init; }

    /// <summary>端点标识，仅用于日志与冷却区分；为空时由序号生成。</summary>
    public string? EndpointId { get; init; }

    /// <summary>连接成功后需要的额外静默时间（部分设备限制连接速率）。</summary>
    public int SettleMs { get; init; }
}

/// <summary>
/// 重连退避参数。
/// <para>
/// 所有属性都带类内初始值，但 System.Text.Json 用参数化构造器反序列化时，
/// JSON 里没出现的属性会取 <c>default</c> 而不是类内初始值。因此实现
/// <see cref="IJsonOnDeserialized"/> 在反序列化后把缺失项补回默认值——
/// 否则"只写想改的字段"这种最自然的配置写法会静默把其余项清零。
/// </para>
/// </summary>
public sealed class RetryOptions : IJsonOnDeserialized
{
    /// <summary>首次退避时长。</summary>
    public int InitialMs { get; set; } = 500;

    /// <summary>退避上限。</summary>
    public int MaxMs { get; set; } = 30_000;

    /// <summary>抖动比例，0 到 1。</summary>
    public double Jitter { get; set; } = 0.2;

    /// <summary>单次拨号超时。</summary>
    public int ConnectTimeoutMs { get; set; } = 3_000;

    /// <summary>单端点失败后的冷却时长，冷却期内优先使用其他端点。</summary>
    public int EndpointCooldownMs { get; set; }

    void IJsonOnDeserialized.OnDeserialized()
    {
        // 用 default 判定「JSON 里没写」，再回填类内初始值。
        if (InitialMs == 0)
        {
            InitialMs = 500;
        }

        if (MaxMs == 0)
        {
            MaxMs = 30_000;
        }

        if (Jitter == 0)
        {
            Jitter = 0.2;
        }

        if (ConnectTimeoutMs == 0)
        {
            ConnectTimeoutMs = 3_000;
        }
    }
}

/// <summary>应用层心跳参数。协议无心跳时应当关闭。</summary>
public sealed class HeartbeatOptions : IJsonOnDeserialized
{
    public bool Enabled { get; set; }

    /// <summary>探测间隔。</summary>
    public int IntervalMs { get; set; } = 5_000;

    /// <summary>连续多少次未回应判定链路失效。</summary>
    public int Misses { get; set; } = 3;

    /// <summary>整体静默上限（入站与探测帧均无）；0 表示不限制。</summary>
    public int SilentMs { get; set; } = 20_000;

    /// <summary>单次探测等待回应的超时。</summary>
    public int ResponseTimeoutMs { get; set; } = 2_000;

    void IJsonOnDeserialized.OnDeserialized()
    {
        if (IntervalMs == 0)
        {
            IntervalMs = 5_000;
        }

        if (Misses == 0)
        {
            Misses = 3;
        }

        // SilentMs = 0 本身是合法的「不限制」，但 JSON 里完全没写时也该是默认值。
        // 用 0 无法区分「显式写 0」与「没写」，故非对象场景由外层补默认。
        if (ResponseTimeoutMs == 0)
        {
            ResponseTimeoutMs = 2_000;
        }
    }
}

/// <summary>应用握手参数。</summary>
public sealed class HandshakeOptions : IJsonOnDeserialized
{
    /// <summary>握手整体超时。</summary>
    public int TimeoutMs { get; set; } = 3_000;

    void IJsonOnDeserialized.OnDeserialized()
    {
        if (TimeoutMs == 0)
        {
            TimeoutMs = 3_000;
        }
    }
}

/// <summary>Server 通道的连接接入模式。</summary>
public enum ListenerSessionMode
{
    /// <summary>同时只保留一条连接；新连接到来即替换旧连接。</summary>
    Replace,

    /// <summary>允许最多 <see cref="ChannelDescriptor.MaxConnections"/> 条连接并发。</summary>
    Multi
}

/// <summary>源码生成上下文：核心唯一允许的 JSON 入口。反射式重载在 AOT 下被禁用。</summary>
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(SessionFileConfig))]
[JsonSerializable(typeof(SessionDescriptor))]
[JsonSerializable(typeof(ChannelDescriptor))]
[JsonSerializable(typeof(EndpointDescriptor))]
[JsonSerializable(typeof(RetryOptions))]
[JsonSerializable(typeof(HeartbeatOptions))]
[JsonSerializable(typeof(HandshakeOptions))]
[JsonSerializable(typeof(SessionLimits))]
[JsonSerializable(typeof(JsonElement))]
public partial class SessionJsonContext : JsonSerializerContext
{
}
