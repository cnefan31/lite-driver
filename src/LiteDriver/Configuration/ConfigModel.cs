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
public sealed class SessionDescriptor
{
    /// <summary>会话标识，用于日志与诊断，不参与任何全局注册。</summary>
    public string SessionId { get; init; } = "";

    /// <summary>
    /// 协议种类键：决定帧解析器与组帧器。必须已在
    /// <see cref="SessionCatalog.RegisterKind"/> 注册。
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
    public ChannelDescriptor[] Channels { get; init; } = [];

    /// <summary>
    /// 默认写通道。为空时自动取第一个客户端通道；只有一个可写通道时无需关心。
    /// </summary>
    public string? DefaultWriteChannelId { get; init; }

    /// <summary>本会话自己的资源上限。Session 之间不共享任何上限。</summary>
    public SessionLimits Limits { get; init; } = new();

    /// <summary>应用层握手参数。</summary>
    public HandshakeOptions Handshake { get; init; } = new();

    /// <summary>应用层心跳参数。协议无心跳实现时应保持关闭。</summary>
    public HeartbeatOptions Heartbeat { get; init; } = new();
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
public sealed class ChannelDescriptor
{
    /// <summary>通道标识，在所属 Session 内唯一。</summary>
    public string ChannelId { get; init; } = "";

    /// <summary>通道方向。</summary>
    public ChannelDirection Direction { get; init; } = ChannelDirection.Client;

    // ---- Client 方向 ----

    /// <summary>按顺序尝试的端点列表（仅 Client 方向）。</summary>
    public EndpointDescriptor[] Endpoints { get; init; } = [];

    /// <summary>重连退避参数（仅 Client 方向）。</summary>
    public RetryOptions Retry { get; init; } = new();

    // ---- Server 方向 ----

    /// <summary>监听地址（仅 Server 方向）。</summary>
    public string Host { get; init; } = "0.0.0.0";

    /// <summary>监听端口（仅 Server 方向）；0 表示由系统分配。</summary>
    public int Port { get; init; }

    /// <summary>listen backlog（仅 Server 方向）。</summary>
    public int Backlog { get; init; } = 32;

    /// <summary>
    /// 连接接入模式（仅 Server 方向）。默认 <see cref="ListenerSessionMode.Replace"/>：
    /// 该通道同时只保留一条连接，新连接进来即替换旧的。
    /// </summary>
    public ListenerSessionMode AcceptMode { get; init; } = ListenerSessionMode.Replace;

    /// <summary>允许多连接时的上限（仅 <see cref="ListenerSessionMode.Multi"/>）。</summary>
    public int MaxConnections { get; init; } = 64;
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

/// <summary>重连退避参数。</summary>
public sealed class RetryOptions
{
    /// <summary>首次退避时长。</summary>
    public int InitialMs { get; init; } = 500;

    /// <summary>退避上限。</summary>
    public int MaxMs { get; init; } = 30_000;

    /// <summary>抖动比例，0 到 1。</summary>
    public double Jitter { get; init; } = 0.2;

    /// <summary>单次拨号超时。</summary>
    public int ConnectTimeoutMs { get; init; } = 3_000;

    /// <summary>单端点失败后的冷却时长，冷却期内优先使用其他端点。</summary>
    public int EndpointCooldownMs { get; init; }
}

/// <summary>应用层心跳参数。协议无心跳时应当关闭。</summary>
public sealed class HeartbeatOptions
{
    public bool Enabled { get; init; }

    /// <summary>探测间隔。</summary>
    public int IntervalMs { get; init; } = 5_000;

    /// <summary>连续多少次未回应判定链路失效。</summary>
    public int Misses { get; init; } = 3;

    /// <summary>整体静默上限（入站与探测帧均无）；0 表示不限制。</summary>
    public int SilentMs { get; init; } = 20_000;

    /// <summary>单次探测等待回应的超时。</summary>
    public int ResponseTimeoutMs { get; init; } = 2_000;
}

/// <summary>应用握手参数。</summary>
public sealed class HandshakeOptions
{
    /// <summary>握手整体超时。</summary>
    public int TimeoutMs { get; init; } = 3_000;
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
