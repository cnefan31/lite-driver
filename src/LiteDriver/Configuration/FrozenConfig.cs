using System.Text.Json;

namespace LiteDriver.Configuration;

/// <summary>按 kindId 校验该种类的私有参数。返回 <c>null</c> 表示通过。</summary>
internal delegate string? KindValidator(string kindId, ReadOnlyMemory<byte> settings);

/// <summary>按 codecId 校验编解码器的私有参数。返回 <c>null</c> 表示通过。</summary>
internal delegate string? CodecValidator(string codecId, ReadOnlyMemory<byte> settings);

/// <summary>冻结后的通道配置。所有集合只读，进入运行期后不再变化。</summary>
internal sealed record FrozenChannel(
    string ChannelId,
    ChannelDirection Direction,
    FrozenEndpoint[] Endpoints,
    FrozenRetry Retry,
    string Host,
    int Port,
    int Backlog,
    ListenerSessionMode AcceptMode,
    int MaxConnections)
{
    public bool IsClient => Direction == ChannelDirection.Client;

    /// <summary>Client 方向的传输等价键：端点与序号。用于判断能否复用已有连接。</summary>
    public string EndpointKey { get; } = string.Join(
        "\u0001",
        Array.ConvertAll(Endpoints, static e => e.Host + ":" + e.Port + ":" + e.Settle.TotalMilliseconds));
}

internal sealed record FrozenEndpoint(string EndpointId, string Host, int Port, TimeSpan Settle);

internal sealed record FrozenRetry(TimeSpan Initial, TimeSpan Max, double Jitter, TimeSpan ConnectTimeout, TimeSpan EndpointCooldown)
{
    public TimeSpan Backoff(int attempt)
    {
        var exponent = Math.Min(attempt, 24);
        var baseMs = Initial.TotalMilliseconds * Math.Pow(2, exponent);
        var capped = Math.Min(baseMs, Max.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(capped);
    }
}

internal sealed record FrozenHeartbeat(bool Enabled, TimeSpan Interval, int Misses, TimeSpan Silent, TimeSpan ResponseTimeout);

internal sealed record FrozenHandshake(TimeSpan Timeout);

/// <summary>
/// 一个 Session 的冻结快照：协议键、私有参数、通道列表与自有上限。
/// Session 之间互不共享，也没有任何全局表。
/// </summary>
internal sealed class FrozenSession
{
    private FrozenSession(
        string sessionId,
        string kindId,
        string? codecId,
        JsonElement? kindSettings,
        JsonElement? codecSettings,
        FrozenChannel[] channels,
        string? defaultWriteChannelId,
        SessionLimits limits,
        FrozenHandshake handshake,
        FrozenHeartbeat heartbeat,
        IReadOnlyList<ApplyIssue> issues)
    {
        SessionId = sessionId;
        KindId = kindId;
        CodecId = codecId;
        KindSettings = kindSettings;
        CodecSettings = codecSettings;
        Channels = channels;
        DefaultWriteChannelId = defaultWriteChannelId;
        Limits = limits;
        Handshake = handshake;
        Heartbeat = heartbeat;
        Issues = issues;
    }

    public string SessionId { get; }

    public string KindId { get; }

    public string? CodecId { get; }

    public JsonElement? KindSettings { get; }

    public JsonElement? CodecSettings { get; }

    public FrozenChannel[] Channels { get; }

    /// <summary>默认写通道。已在校验阶段解析为真实存在的 Client 通道标识。</summary>
    public string? DefaultWriteChannelId { get; }

    public SessionLimits Limits { get; }

    public FrozenHandshake Handshake { get; }

    public FrozenHeartbeat Heartbeat { get; }

    public IReadOnlyList<ApplyIssue> Issues { get; }

    public bool IsValid => Issues.Count == 0;

    /// <summary>
    /// 校验并冻结一个 Session。所有失败都在占用端口、建立连接之前暴露。
    /// <paramref name="knownKinds"/> 为启动期冻结的注册表；未知 kindId 一律拒绝。
    /// </summary>
    public static FrozenSession Create(
        SessionDescriptor source,
        IReadOnlyCollection<string> knownKinds,
        KindValidator kindValidator,
        IReadOnlyCollection<string>? knownCodecs = null,
        CodecValidator? codecValidator = null)
    {
        ArgumentNullException.ThrowIfNull(source);

        var issues = new List<ApplyIssue>();
        var id = (source.SessionId ?? "").Trim();
        if (id.Length == 0)
        {
            issues.Add(new ApplyIssue("session_id_empty", "Session 缺少 SessionId"));
        }

        var kind = (source.KindId ?? "").Trim();
        if (kind.Length == 0)
        {
            issues.Add(new ApplyIssue("kind_id_empty", $"Session '{id}' 缺少 KindId", id));
        }
        else if (!knownKinds.Contains(kind))
        {
            issues.Add(new ApplyIssue("kind_unknown", $"Session '{id}' 的 KindId '{kind}' 未注册", id));
        }

        // 载荷编解码器（可选）：键必须已注册，参数交给 codec 自己校验。
        var codec = (source.CodecId ?? "").Trim();
        if (codec.Length > 0)
        {
            if (knownCodecs is null || !knownCodecs.Contains(codec))
            {
                issues.Add(new ApplyIssue("codec_unknown", $"Session '{id}' 的 CodecId '{codec}' 未注册", id));
            }
            else if (codecValidator?.Invoke(codec, SerializeElement(source.CodecSettings)) is { } codecError)
            {
                issues.Add(new ApplyIssue("codec_settings_invalid", $"Session '{id}' 的 CodecSettings 非法：{codecError}", id));
            }
        }

        if (kind.Length > 0 && knownKinds.Contains(kind) &&
            kindValidator(kind, SerializeElement(source.KindSettings)) is { } kindError)
        {
            issues.Add(new ApplyIssue("kind_settings_invalid", $"Session '{id}' 的 KindSettings 非法：{kindError}", id));
        }

        var limits = FreezeLimits(source.Limits, id, issues);
        var handshake = FreezeHandshake(source.Handshake, id, issues, out var hsOk);
        var heartbeat = FreezeHeartbeat(source.Heartbeat, id, issues, out var hbOk);

        // ---- 通道：至少一个，标识唯一，方向各自的必填项齐全 ----
        var channels = new List<FrozenChannel>();
        var channelIds = new HashSet<string>(StringComparer.Ordinal);
        var raw = source.Channels ?? [];

        if (raw.Length == 0)
        {
            issues.Add(new ApplyIssue("channels_empty", $"Session '{id}' 没有通道；一个 Session 至少要有一条连接", id));
        }

        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c is null)
            {
                issues.Add(new ApplyIssue("channel_null", $"Session '{id}' 第 {i + 1} 个通道为 null", id));
                continue;
            }

            var channelId = (c.ChannelId ?? "").Trim();
            if (channelId.Length == 0)
            {
                issues.Add(new ApplyIssue("channel_id_empty", $"Session '{id}' 第 {i + 1} 个通道缺少 ChannelId", id));
                continue;
            }

            if (!channelIds.Add(channelId))
            {
                issues.Add(new ApplyIssue("channel_duplicate", $"Session '{id}' 的通道 '{channelId}' 重复定义", id));
                continue;
            }

            if (c.Direction == ChannelDirection.Client)
            {
                var endpoints = FreezeEndpoints(c.Endpoints, id, channelId, issues, out var epOk);
                var retry = FreezeRetry(c.Retry, id + "/" + channelId, issues, out var retryOk);
                if (!epOk || !retryOk)
                {
                    continue;
                }

                channels.Add(new FrozenChannel(
                    channelId, ChannelDirection.Client, endpoints, retry,
                    string.Empty, 0, 0, ListenerSessionMode.Replace, 0));
            }
            else
            {
                var host = (c.Host ?? "").Trim();
                if (host.Length == 0)
                {
                    issues.Add(new ApplyIssue("channel_host_empty", $"会话 '{id}' 通道 '{channelId}' 缺少监听地址", id));
                    continue;
                }

                // 0 表示由系统分配端口，便于测试与容器环境。
                if (c.Port is < 0 or > 65535)
                {
                    issues.Add(new ApplyIssue("channel_port_range", $"会话 '{id}' 通道 '{channelId}' 端口 {c.Port} 越界", id));
                    continue;
                }

                if (c.Backlog is < 1 or > 4096)
                {
                    issues.Add(new ApplyIssue("channel_backlog_range", $"会话 '{id}' 通道 '{channelId}' Backlog 越界", id));
                    continue;
                }

                if (c.MaxConnections is < 1 || c.MaxConnections > limits.MaxConnectionsPerChannel)
                {
                    issues.Add(new ApplyIssue(
                        "channel_max_connections_range",
                        $"会话 '{id}' 通道 '{channelId}' MaxConnections 必须在 1..{limits.MaxConnectionsPerChannel}", id));
                    continue;
                }

                channels.Add(new FrozenChannel(
                    channelId, ChannelDirection.Server, [], new FrozenRetry(
                        TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(30_000), 0,
                        TimeSpan.FromMilliseconds(3_000), TimeSpan.Zero),
                    host, c.Port, c.Backlog, c.AcceptMode, c.MaxConnections));
            }
        }

        if (hsOk is false || hbOk is false || !limits.IsValid)
        {
            return Build(issues);
        }

        // ---- 默认写通道：显式值必须存在且是 Client 通道；缺省取第一个 Client 通道 ----
        var defaultWrite = (source.DefaultWriteChannelId ?? "").Trim();
        string? resolvedDefault = null;
        if (defaultWrite.Length > 0)
        {
            var target = channels.FirstOrDefault(ch => string.Equals(ch.ChannelId, defaultWrite, StringComparison.Ordinal));
            if (target is null)
            {
                issues.Add(new ApplyIssue(
                    "default_write_channel_missing",
                    $"会话 '{id}' 的 DefaultWriteChannelId '{defaultWrite}' 不存在", id));
            }
            else if (!target.IsClient)
            {
                issues.Add(new ApplyIssue(
                    "default_write_channel_not_writable",
                    $"会话 '{id}' 的 DefaultWriteChannelId '{defaultWrite}' 是服务端通道，不能作为写通道", id));
            }
            else
            {
                resolvedDefault = target.ChannelId;
            }
        }
        else
        {
            resolvedDefault = channels.FirstOrDefault(ch => ch.IsClient)?.ChannelId;
        }

        return new FrozenSession(
            id, kind, codec.Length == 0 ? null : codec,
            CloneElement(source.KindSettings), CloneElement(source.CodecSettings),
            [.. channels], resolvedDefault, limits, handshake, heartbeat, issues);

        FrozenSession Build(List<ApplyIssue> collected) => new(
            id, kind, codec.Length == 0 ? null : codec,
            CloneElement(source.KindSettings), CloneElement(source.CodecSettings),
            [.. channels], null, limits, handshake, heartbeat, collected);
    }

    private static FrozenEndpoint[] FreezeEndpoints(
        EndpointDescriptor[]? source,
        string sessionId,
        string channelId,
        List<ApplyIssue> issues,
        out bool ok)
    {
        ok = true;
        if (source is null || source.Length == 0)
        {
            issues.Add(new ApplyIssue(
                "endpoints_empty", $"会话 '{sessionId}' 的客户端通道 '{channelId}' 没有端点", sessionId));
            ok = false;
            return [];
        }

        var result = new List<FrozenEndpoint>(source.Length);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < source.Length; i++)
        {
            var e = source[i];
            var host = (e.Host ?? "").Trim();
            if (host.Length == 0)
            {
                issues.Add(new ApplyIssue(
                    "endpoint_host_empty", $"会话 '{sessionId}' 通道 '{channelId}' 第 {i + 1} 个端点缺少 Host", sessionId));
                ok = false;
                continue;
            }

            if (e.Port is < 1 or > 65535)
            {
                issues.Add(new ApplyIssue(
                    "endpoint_port_range", $"会话 '{sessionId}' 通道 '{channelId}' 端点 '{host}' 端口 {e.Port} 越界", sessionId));
                ok = false;
                continue;
            }

            if (e.SettleMs is < 0 or > 60_000)
            {
                issues.Add(new ApplyIssue(
                    "endpoint_settle_range", $"会话 '{sessionId}' 通道 '{channelId}' 端点 '{host}' SettleMs 越界", sessionId));
                ok = false;
                continue;
            }

            var endpointId = string.IsNullOrWhiteSpace(e.EndpointId) ? $"ep{i}" : e.EndpointId!.Trim();
            if (!ids.Add(endpointId))
            {
                issues.Add(new ApplyIssue(
                    "endpoint_id_duplicate", $"会话 '{sessionId}' 通道 '{channelId}' 端点标识 '{endpointId}' 重复", sessionId));
                ok = false;
                continue;
            }

            result.Add(new FrozenEndpoint(endpointId, host, e.Port, TimeSpan.FromMilliseconds(e.SettleMs)));
        }

        return [.. result];
    }

    private static SessionLimits FreezeLimits(SessionLimits? source, string sessionId, List<ApplyIssue> issues)
    {
        source ??= new SessionLimits();
        try
        {
            return source.ValidateAndFreeze();
        }
        catch (ArgumentException ex)
        {
            issues.Add(new ApplyIssue("limits_invalid", $"会话 '{sessionId}' 的资源上限非法：{ex.Message}", sessionId));
            return source;
        }
    }

    private static FrozenRetry FreezeRetry(RetryOptions? o, string target, List<ApplyIssue> issues, out bool ok)
    {
        o ??= new RetryOptions();
        ok = true;
        if (o.InitialMs is < 1 or > 600_000)
        {
            issues.Add(new ApplyIssue("retry_initial_range", $"'{target}' Retry.InitialMs 越界", target));
            ok = false;
        }

        if (o.MaxMs is < 1 or > 3_600_000 || o.MaxMs < o.InitialMs)
        {
            issues.Add(new ApplyIssue("retry_max_range", $"'{target}' Retry.MaxMs 越界或小于 InitialMs", target));
            ok = false;
        }

        if (double.IsNaN(o.Jitter) || o.Jitter is < 0 or > 1)
        {
            issues.Add(new ApplyIssue("retry_jitter_range", $"'{target}' Retry.Jitter 必须在 0..1", target));
            ok = false;
        }

        if (o.ConnectTimeoutMs is < 100 or > 600_000)
        {
            issues.Add(new ApplyIssue("retry_connect_timeout_range", $"'{target}' Retry.ConnectTimeoutMs 越界", target));
            ok = false;
        }

        if (o.EndpointCooldownMs is < 0 or > 3_600_000)
        {
            issues.Add(new ApplyIssue("retry_cooldown_range", $"'{target}' Retry.EndpointCooldownMs 越界", target));
            ok = false;
        }

        return new FrozenRetry(
            TimeSpan.FromMilliseconds(o.InitialMs),
            TimeSpan.FromMilliseconds(o.MaxMs),
            o.Jitter,
            TimeSpan.FromMilliseconds(o.ConnectTimeoutMs),
            TimeSpan.FromMilliseconds(o.EndpointCooldownMs));
    }

    private static FrozenHeartbeat FreezeHeartbeat(HeartbeatOptions? o, string target, List<ApplyIssue> issues, out bool ok)
    {
        o ??= new HeartbeatOptions();
        ok = true;
        if (o.IntervalMs is < 100 or > 3_600_000)
        {
            issues.Add(new ApplyIssue("heartbeat_interval_range", $"'{target}' Heartbeat.IntervalMs 越界", target));
            ok = false;
        }

        if (o.Misses is < 1 or > 100)
        {
            issues.Add(new ApplyIssue("heartbeat_misses_range", $"'{target}' Heartbeat.Misses 必须在 1..100", target));
            ok = false;
        }

        if (o.SilentMs is < 0 or > 86_400_000)
        {
            issues.Add(new ApplyIssue("heartbeat_silent_range", $"'{target}' Heartbeat.SilentMs 越界", target));
            ok = false;
        }

        if (o.ResponseTimeoutMs is < 50 or > 600_000)
        {
            issues.Add(new ApplyIssue("heartbeat_response_timeout_range", $"'{target}' Heartbeat.ResponseTimeoutMs 越界", target));
            ok = false;
        }

        return new FrozenHeartbeat(
            o.Enabled,
            TimeSpan.FromMilliseconds(o.IntervalMs),
            o.Misses,
            TimeSpan.FromMilliseconds(o.SilentMs),
            TimeSpan.FromMilliseconds(o.ResponseTimeoutMs));
    }

    private static FrozenHandshake FreezeHandshake(HandshakeOptions? o, string target, List<ApplyIssue> issues, out bool ok)
    {
        o ??= new HandshakeOptions();
        ok = true;
        if (o.TimeoutMs is < 50 or > 600_000)
        {
            issues.Add(new ApplyIssue("handshake_timeout_range", $"'{target}' Handshake.TimeoutMs 越界", target));
            ok = false;
        }

        return new FrozenHandshake(TimeSpan.FromMilliseconds(o.TimeoutMs));
    }

    /// <summary>把可空 JsonElement 序列化为字节，供校验器使用。</summary>
    private static ReadOnlyMemory<byte> SerializeElement(JsonElement? element) =>
        element is { } e && e.ValueKind != JsonValueKind.Undefined
            ? JsonSerializer.SerializeToUtf8Bytes(e, SessionJsonContext.Default.JsonElement)
            : ReadOnlyMemory<byte>.Empty;

    /// <summary>克隆 JsonElement，避免调用方持有原文档后修改或释放。</summary>
    private static JsonElement? CloneElement(JsonElement? source)
    {
        if (source is not { } element || element.ValueKind == JsonValueKind.Undefined)
        {
            return null;
        }

        return element.Clone();
    }
}
