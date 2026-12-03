using System.Text.Json;
using System.Text.Json.Serialization;
using LiteDriver.Configuration;

namespace LiteDriver.Orchestration.Editor;

/// <summary>
/// 编辑器文档：一份文件既包含可部署的 Session 配置，也包含画布编排信息。
/// <para>
/// <see cref="Sessions"/> 是唯一会真正启动的部分，结构就是
/// <see cref="SessionDescriptor"/>——一个进程可有多个 Session，
/// 每个 Session 可有多条通道。
/// <see cref="Canvas"/> 只保存卡片位置、辅助节点与连线，用于表达数据流向，
/// 不参与部署（辅助节点由运行时按连线解释）。
/// </para>
/// </summary>
public sealed class EditorDocument
{
    /// <summary>格式版本。</summary>
    public int FormatVersion { get; set; } = 1;

    /// <summary>编排名称。</summary>
    public string? Name { get; set; }

    /// <summary>全部 Session（部署配置）。</summary>
    public SessionDescriptor[] Sessions { get; set; } = [];

    /// <summary>画布：卡片、辅助节点、连线。</summary>
    public EditorCanvas Canvas { get; set; } = new();

    /// <summary>序列化。</summary>
    public string ToJson() => JsonSerializer.Serialize(this, EditorJsonContext.Relaxed.EditorDocument);

    /// <summary>解析；兼容旧版纯 <c>SessionFileConfig</c>（只有 sessions）。</summary>
    public static EditorDocument Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        using var probe = JsonDocument.Parse(json);
        var root = probe.RootElement;
        if (root.ValueKind == JsonValueKind.Object &&
            (root.TryGetProperty("sessions", out _) || root.TryGetProperty("Sessions", out _)) &&
            !root.TryGetProperty("canvas", out _) && !root.TryGetProperty("Canvas", out _))
        {
            // 纯配置文件：包装成编辑器文档，画布自动生成 Session 卡片。
            var file = JsonSerializer.Deserialize(json, EditorJsonContext.Relaxed.SessionFileConfig)
                ?? new SessionFileConfig();
            return FromSessions(file.Sessions);
        }

        return JsonSerializer.Deserialize(json, EditorJsonContext.Relaxed.EditorDocument)
            ?? throw new JsonException("不是合法的编辑器文档");
    }

    /// <summary>从一组 Session 构造文档，为它们生成默认排布的 Session 卡片。</summary>
    public static EditorDocument FromSessions(IEnumerable<SessionDescriptor> sessions)
    {
        var doc = new EditorDocument { Sessions = [.. sessions] };
        var y = 60.0;
        foreach (var s in doc.Sessions)
        {
            doc.Canvas.Cards.Add(new EditorCard
            {
                Id = s.SessionId,
                CardType = "session",
                Label = s.SessionId,
                X = 80,
                Y = y
            });
            y += 260;
        }

        return doc;
    }

    /// <summary>取出可部署的纯配置（导出/部署用）。</summary>
    public SessionFileConfig ToDeployable() => new() { Sessions = Sessions };
}

/// <summary>画布信息。</summary>
public sealed class EditorCanvas
{
    /// <summary>画布上的卡片（Session 卡片 + 辅助卡片）。</summary>
    public List<EditorCard> Cards { get; set; } = [];

    /// <summary>卡片之间的连线。</summary>
    public List<EditorLink> Links { get; set; } = [];
}

/// <summary>一张画布卡片。</summary>
public sealed class EditorCard
{
    /// <summary>卡片 Id。Session 卡片时等于 SessionId。</summary>
    public string Id { get; set; } = "";

    /// <summary>卡片类型：session / transformer / placeholder / sink。</summary>
    public string CardType { get; set; } = "session";

    /// <summary>显示名。</summary>
    public string Label { get; set; } = "";

    /// <summary>画布 X。</summary>
    public double X { get; set; }

    /// <summary>画布 Y。</summary>
    public double Y { get; set; }

    /// <summary>强调色。</summary>
    public string? Color { get; set; }

    /// <summary>辅助节点的配置（transformer 的名称/参数等）。</summary>
    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>一条连线：从某卡片的输出到另一卡片的输入。</summary>
public sealed record EditorLink(
    string Id,
    string From,
    string FromPort,
    string To,
    string ToPort);
