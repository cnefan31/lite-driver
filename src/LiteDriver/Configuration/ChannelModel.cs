using System.Text.Json;

namespace LiteDriver.Configuration;

/// <summary>
/// 双通道描述：一个逻辑设备同时使用「主动拨号侧」与「监听接入侧」两条物理链路。
/// <para>
/// 典型场景是现场设备「一条连接专用于下发命令、另一条连接上报数据」。
/// 两侧共用同一份 <see cref="KindId"/> / <see cref="CodecId"/> 与私有参数，
/// 需要区分时可在 <see cref="Sender"/> / <see cref="Receiver"/> 上单独覆盖。
/// </para>
/// <para>
/// 本类型只是配置书写上的便捷写法：应用配置时会被展开成一条
/// <see cref="DeviceDescriptor"/> 与一条 <see cref="ListenerDescriptor"/>，
/// 两者 <c>ChannelId</c> 相同即视为同一通道的收发两端。
/// </para>
/// </summary>
public sealed class ChannelDescriptor
{
    /// <summary>通道标识。展开后同时作为 DeviceId 与 ListenerId，故在驱动内唯一。</summary>
    public string ChannelId { get; init; } = "";

    /// <summary>两侧共用的设备种类键；任一侧可用自己的 <c>KindId</c> 覆盖。</summary>
    public string KindId { get; init; } = "";

    /// <summary>两侧共用的载荷编解码器键（可选）。</summary>
    public string? CodecId { get; init; }

    /// <summary>两侧共用的种类私有参数。</summary>
    public JsonElement? KindSettings { get; init; }

    /// <summary>两侧共用的编解码器私有参数。</summary>
    public JsonElement? CodecSettings { get; init; }

    /// <summary>发送侧（本端主动拨号）。为 <c>null</c> 表示该通道只接收。</summary>
    public ChannelSenderOptions? Sender { get; init; }

    /// <summary>接收侧（本端监听接入）。为 <c>null</c> 表示该通道只发送。</summary>
    public ChannelReceiverOptions? Receiver { get; init; }
}

/// <summary>双通道的发送侧参数，语义与 <see cref="DeviceDescriptor"/> 相同。</summary>
public sealed class ChannelSenderOptions
{
    /// <summary>按顺序尝试的端点列表。</summary>
    public EndpointDescriptor[] Endpoints { get; init; } = [];

    public RetryOptions Retry { get; init; } = new();

    public HeartbeatOptions Heartbeat { get; init; } = new();

    public HandshakeOptions Handshake { get; init; } = new();

    /// <summary>覆盖通道级 <see cref="ChannelDescriptor.KindId"/>。</summary>
    public string? KindId { get; init; }

    /// <summary>覆盖通道级 <see cref="ChannelDescriptor.CodecId"/>；置空字符串表示该侧不使用 codec。</summary>
    public string? CodecId { get; init; }

    /// <summary>覆盖通道级 <see cref="ChannelDescriptor.KindSettings"/>。</summary>
    public JsonElement? KindSettings { get; init; }

    /// <summary>覆盖通道级 <see cref="ChannelDescriptor.CodecSettings"/>。</summary>
    public JsonElement? CodecSettings { get; init; }
}

/// <summary>双通道的接收侧参数，语义与 <see cref="ListenerDescriptor"/> 相同。</summary>
public sealed class ChannelReceiverOptions
{
    public string Host { get; init; } = "0.0.0.0";

    /// <summary>监听端口；0 表示由系统分配，实际端口可用 <c>LiteDriver.GetListenerPorts()</c> 读取。</summary>
    public int Port { get; init; }

    public int Backlog { get; init; } = 32;

    /// <summary>接收侧默认 <see cref="ListenerSessionMode.Replace"/>：一台设备一条上报连接。</summary>
    public ListenerSessionMode SessionMode { get; init; } = ListenerSessionMode.Replace;

    public int MaxSessions { get; init; } = 64;

    public HeartbeatOptions Heartbeat { get; init; } = new();

    public HandshakeOptions Handshake { get; init; } = new();

    /// <summary>覆盖通道级 <see cref="ChannelDescriptor.KindId"/>。</summary>
    public string? KindId { get; init; }

    /// <summary>覆盖通道级 <see cref="ChannelDescriptor.CodecId"/>；置空字符串表示该侧不使用 codec。</summary>
    public string? CodecId { get; init; }

    /// <summary>覆盖通道级 <see cref="ChannelDescriptor.KindSettings"/>。</summary>
    public JsonElement? KindSettings { get; init; }

    /// <summary>覆盖通道级 <see cref="ChannelDescriptor.CodecSettings"/>。</summary>
    public JsonElement? CodecSettings { get; init; }
}
