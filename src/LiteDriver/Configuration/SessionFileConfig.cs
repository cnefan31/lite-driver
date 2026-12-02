using System.Text.Json;
using System.Text.Json.Serialization;

namespace LiteDriver.Configuration;

/// <summary>
/// 一份配置文件：描述**多个**相互独立的 Session，每个 Session 对应一台设备。
/// <para>
/// 这是实际部署的形态——一个进程管一车间设备。每个 Session 之间没有任何关联，
/// 加载时逐个校验、逐个启动，互不影响：某个 Session 配置非法或端口被占，
/// 不影响其它 Session 正常起来。
/// </para>
/// </summary>
public sealed class SessionFileConfig
{
    /// <summary>全部会话。顺序即启动顺序。</summary>
    public SessionDescriptor[] Sessions { get; init; } = [];

    /// <summary>
    /// 从 JSON 文本解析。使用源生成上下文，不依赖反射，AOT 下可用。
    /// </summary>
    /// <exception cref="JsonException">JSON 结构非法。</exception>
    public static SessionFileConfig Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize(json, SessionJsonContext.Default.SessionFileConfig)
            ?? throw new JsonException("配置为空或不是合法 JSON 对象");
    }

    /// <summary>从文件读取并解析。相对路径按当前工作目录解析。</summary>
    public static async ValueTask<SessionFileConfig> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        return Parse(json);
    }

    /// <summary>序列化回 JSON，便于生成配置模板。</summary>
    public string ToJson() =>
        JsonSerializer.Serialize(this, SessionJsonContext.Default.SessionFileConfig);
}

/// <summary>
/// 一组已启动的 Session 的容器。它**不做**任何跨 Session 的协调：
/// 没有全局端口登记，没有共享上限，没有统一状态机。
/// 它只负责「一起启动」与「一起释放」这一件事。
/// <para>
/// 单个 Session 失败不影响其它：<see cref="StartAllAsync"/> 会继续尝试其余的，
/// 并把失败项通过 <see cref="SessionSetStartReport"/> 报告出来。
/// </para>
/// </summary>
public sealed class SessionSet : IAsyncDisposable, IDisposable
{
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];
    private bool _disposed;

    internal SessionSet()
    {
    }

    /// <summary>已成功启动的 Session 标识，保持配置顺序。</summary>
    public IReadOnlyList<string> SessionIds => _order;

    /// <summary>按标识取 Session。不存在时返回 <c>false</c>。</summary>
    public bool TryGet(string sessionId, out Session session) => _sessions.TryGetValue(sessionId, out session!);

    /// <summary>按标识取 Session，不存在时抛异常。</summary>
    public Session this[string sessionId] =>
        _sessions.TryGetValue(sessionId, out var session)
            ? session
            : throw new KeyNotFoundException($"Session '{sessionId}' 不存在");

    /// <summary>
    /// 逐个校验并启动配置里的全部 Session。
    /// 某个失败只记录进报告，不影响其它 Session 启动。
    /// </summary>
    public async ValueTask<SessionSetStartReport> StartAllAsync(
        IEnumerable<SessionDescriptor> descriptors,
        CancellationToken cancellationToken = default)
    {
        var started = new List<string>();
        var failures = new List<SessionStartFailure>();

        foreach (var descriptor in descriptors)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var id = (descriptor.SessionId ?? "").Trim();
            if (id.Length == 0)
            {
                failures.Add(new SessionStartFailure("", [new ApplyIssue("session_id_empty", "Session 缺少 SessionId")]));
                continue;
            }

            if (_sessions.ContainsKey(id))
            {
                failures.Add(new SessionStartFailure(
                    id, [new ApplyIssue("session_duplicate", $"Session '{id}' 重复定义", id)]));
                continue;
            }

            var session = BuildSession();
            var result = await session.StartAsync(descriptor, cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                failures.Add(new SessionStartFailure(id, [.. result.Issues]));
                continue;
            }

            _sessions[id] = session;
            _order.Add(id);
            started.Add(id);
        }

        return new SessionSetStartReport([.. started], [.. failures]);
    }

    /// <summary>由外层提供工厂，避免 SessionSet 反向依赖 catalog。</summary>
    internal Func<Session> BuildSession { get; set; } = static () => throw new InvalidOperationException("未配置 Session 工厂");

    /// <summary>停止并释放全部 Session。单个失败不影响其余。</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var id in _order.ToArray())
        {
            if (_sessions.TryGetValue(id, out var session))
            {
                try
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 单个 Session 释放失败不应阻断其余释放。
                }
            }
        }

        _sessions.Clear();
        _order.Clear();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}

/// <summary>一组 Session 的启动结果。</summary>
public sealed record SessionSetStartReport(
    IReadOnlyList<string> Started,
    IReadOnlyList<SessionStartFailure> Failed)
{
    /// <summary>是否全部启动成功。</summary>
    public bool AllSucceeded => Failed.Count == 0;

    /// <summary>失败的 Session 数与问题明细，便于一次性报告。</summary>
    public string Describe() => Failed.Count == 0
        ? $"已启动 {Started.Count} 个 Session"
        : $"已启动 {Started.Count} 个，失败 {Failed.Count} 个："
          + string.Join("；", Failed.Select(f => $"{f.SessionId}[{string.Join(",", f.Issues.Select(i => i.Code))}]"));
}

/// <summary>单个 Session 启动失败的原因。</summary>
public sealed record SessionStartFailure(string SessionId, IReadOnlyList<ApplyIssue> Issues);
