using System.Text.Json;

namespace LiteDriver.Configuration;

/// <summary>
/// 把 <see cref="ChannelDescriptor"/> 展开成 <see cref="DeviceDescriptor"/> 与
/// <see cref="ListenerDescriptor"/>，交给与显式配置完全相同的校验与冻结流程。
/// <para>
/// 展开是纯函数：只读输入、不做 I/O、不创建资源，因此可以在每次
/// <c>ApplyAsync</c> 的校验阶段重复执行。
/// </para>
/// </summary>
internal static class ChannelExpander
{
    /// <summary>
    /// 展开双通道配置。<paramref name="issues"/> 用于收集通道级错误；
    /// 展开出的设备与监听仍会走各自原有校验，不会绕过 kind / codec 检查。
    /// </summary>
    internal static ExpandedChannels Expand(DriverConfig source, List<ApplyIssue> issues)
    {
        if (source.Channels is null || source.Channels.Length == 0)
        {
            return ExpandedChannels.Empty;
        }

        var devices = new List<DeviceDescriptor>(source.Channels.Length);
        var listeners = new List<ListenerDescriptor>(source.Channels.Length);
        var channelIds = new List<string>(source.Channels.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < source.Channels.Length; i++)
        {
            var channel = source.Channels[i];
            if (channel is null)
            {
                issues.Add(new ApplyIssue("channel_null", $"第 {i + 1} 个通道为 null"));
                continue;
            }

            var id = (channel.ChannelId ?? "").Trim();
            if (id.Length == 0)
            {
                issues.Add(new ApplyIssue("channel_id_empty", "通道缺少 ChannelId"));
                continue;
            }

            if (!seen.Add(id))
            {
                issues.Add(new ApplyIssue("channel_duplicate", $"通道 '{id}' 重复定义", id));
                continue;
            }

            if (channel.Sender is null && channel.Receiver is null)
            {
                issues.Add(new ApplyIssue(
                    "channel_no_side",
                    $"通道 '{id}' 既没有 Sender 也没有 Receiver；单侧链路请直接使用 Devices 或 Listeners",
                    id));
                continue;
            }

            var baseKind = (channel.KindId ?? "").Trim();
            if (baseKind.Length == 0 && string.IsNullOrWhiteSpace(channel.Sender?.KindId) &&
                string.IsNullOrWhiteSpace(channel.Receiver?.KindId))
            {
                issues.Add(new ApplyIssue("kind_id_empty", $"通道 '{id}' 缺少 KindId", id));
                continue;
            }

            channelIds.Add(id);

            if (channel.Sender is { } sender)
            {
                devices.Add(new DeviceDescriptor
                {
                    DeviceId = id,
                    KindId = ResolveKind(sender.KindId, baseKind),
                    Endpoints = sender.Endpoints ?? [],
                    Retry = sender.Retry ?? new RetryOptions(),
                    Heartbeat = sender.Heartbeat ?? new HeartbeatOptions(),
                    Handshake = sender.Handshake ?? new HandshakeOptions(),
                    KindSettings = sender.KindSettings ?? channel.KindSettings,
                    CodecId = ResolveCodec(sender.CodecId, channel.CodecId),
                    CodecSettings = sender.CodecSettings ?? channel.CodecSettings
                });
            }

            if (channel.Receiver is { } receiver)
            {
                listeners.Add(new ListenerDescriptor
                {
                    ListenerId = id,
                    KindId = ResolveKind(receiver.KindId, baseKind),
                    Host = string.IsNullOrWhiteSpace(receiver.Host) ? "0.0.0.0" : receiver.Host,
                    Port = receiver.Port,
                    Backlog = receiver.Backlog,
                    SessionMode = receiver.SessionMode,
                    MaxSessions = receiver.MaxSessions,
                    Heartbeat = receiver.Heartbeat ?? new HeartbeatOptions(),
                    Handshake = receiver.Handshake ?? new HandshakeOptions(),
                    KindSettings = receiver.KindSettings ?? channel.KindSettings,
                    CodecId = ResolveCodec(receiver.CodecId, channel.CodecId),
                    CodecSettings = receiver.CodecSettings ?? channel.CodecSettings
                });
            }
        }

        return new ExpandedChannels([.. devices], [.. listeners], [.. channelIds]);
    }

    /// <summary>侧级 KindId 非空即覆盖通道级值，否则继承通道级。</summary>
    private static string ResolveKind(string? sideKind, string channelKind) =>
        string.IsNullOrWhiteSpace(sideKind) ? channelKind : sideKind.Trim();

    /// <summary>
    /// 侧级 CodecId 为 <c>null</c> 表示继承通道级；为空字符串表示该侧显式不使用编解码器。
    /// </summary>
    private static string? ResolveCodec(string? sideCodec, string? channelCodec)
    {
        if (sideCodec is null)
        {
            var inherited = (channelCodec ?? "").Trim();
            return inherited.Length == 0 ? null : inherited;
        }

        var trimmed = sideCodec.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}

/// <summary>通道展开结果：展开出的设备、监听，以及实际生效的通道标识集合。</summary>
internal readonly record struct ExpandedChannels(
    DeviceDescriptor[] Devices,
    ListenerDescriptor[] Listeners,
    string[] ChannelIds)
{
    internal static ExpandedChannels Empty { get; } = new([], [], []);

    internal bool IsEmpty => Devices.Length == 0 && Listeners.Length == 0 && ChannelIds.Length == 0;
}
