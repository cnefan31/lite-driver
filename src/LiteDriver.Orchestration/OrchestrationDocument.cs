using System.Text.Json;
using LiteDriver.Configuration;

namespace LiteDriver.Orchestration;

/// <summary>
/// 编排结果的可保存文档：把一张编排图连同它的运行配置一起落盘，
/// 之后可直接读回来重新应用，无需重新拖拽。
/// <para>
/// 刻意区分两件事：
/// </para>
/// <list type="bullet">
///   <item><b>图（Graph）</b>：节点、连线、坐标、颜色——人编辑的产物，含布局信息。</item>
///   <item><b>会话（Sessions）</b>：编译出的运行配置——机器消费的产物，无布局信息。</item>
/// </list>
/// <para>
/// 两者一起保存，既能完整还原画布继续编辑，也能跳过编译器直接启动会话。
/// <see cref="FormatVersion"/> 用于未来格式演进时做兼容判断。
/// </para>
/// </summary>
public sealed class OrchestrationDocument
{
    /// <summary>当前格式版本。改动字段语义时递增。</summary>
    public const int CurrentFormatVersion = 1;

    /// <summary>格式版本，用于加载时判断兼容性。</summary>
    public int FormatVersion { get; set; } = CurrentFormatVersion;

    /// <summary>文档名，仅用于人阅读与区分多份配置。</summary>
    public string Name { get; set; } = "";

    /// <summary>最近一次成功保存的时间（UTC ISO 8601）。</summary>
    public string? SavedAt { get; set; }

    /// <summary>编排图：节点、连线与布局。</summary>
    public OrchestrationGraph Graph { get; set; } = new();

    /// <summary>
    /// 编译出的会话配置。为 <c>null</c> 表示保存时图尚未通过校验——
    /// 这种文档只能用于继续编辑，加载后必须重新编译才能启动。
    /// <para>
    /// <b>重要限制</b>：会话只承载<b>连接层</b>（协议、编解码器参数、通道）。
    /// 图中的 decoder / encoder / transform / handler / sink 节点属于编排引擎的
    /// 数据处理链路，<b>不会</b>被编译进会话——它们需要编解码器实现、处理器与出口的
    /// 运行时，只有编排引擎持有这些。因此直接部署导出的会话，收到数据后无人处理；
    /// 需要数据处理时，要么经编排引擎运行，要么在宿主里自行接线。
    /// </para>
    /// </summary>
    public SessionDescriptor[]? Sessions { get; set; }

    /// <summary>
    /// 属于数据处理链路、不会被编译进 <see cref="Sessions"/> 的节点类型。
    /// 集中在此一处，避免调用方各自硬编码同一份清单。
    /// </summary>
    public static IReadOnlyList<string> DataFlowNodeTypes { get; } =
        ["decoder", "encoder", "transform", "handler", "sink"];

    /// <summary>
    /// 图里存在、但不会随配置部署的数据处理节点类型，便于调用方提示用户。
    /// 说明「部署后只建连接、不做数据处理」这一限制不是静默的。
    /// </summary>
    public IReadOnlyList<string> UncompiledDataFlowNodeTypes =>
        Graph.Nodes
            .Select(n => n.NodeType)
            .Where(t => DataFlowNodeTypes.Contains(t, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>是否可直接启动（保存时编译通过，含运行配置）。</summary>
    public bool IsRunnable => Sessions is { Length: > 0 };

    /// <summary>序列化为可读 JSON（中文不转义），便于纳入版本库人工 diff。</summary>
    public string ToJson() => JsonSerializer.Serialize(this, OrchestrationJsonContext.Relaxed.OrchestrationDocument);

    /// <summary>从 JSON 解析。格式版本过新时拒绝，避免旧程序误解新字段。</summary>
    /// <exception cref="JsonException">JSON 非法或格式版本不受支持。</exception>
    public static OrchestrationDocument Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        var document = JsonSerializer.Deserialize(json, OrchestrationJsonContext.Relaxed.OrchestrationDocument)
            ?? throw new JsonException("文档为空或不是合法 JSON 对象");

        if (document.FormatVersion > CurrentFormatVersion)
        {
            throw new JsonException(
                $"文档格式版本 {document.FormatVersion} 高于本程序支持的 {CurrentFormatVersion}，请升级后再用");
        }

        document.Graph ??= new OrchestrationGraph();
        document.Graph.Nodes ??= [];
        document.Graph.Edges ??= [];
        return document;
    }

    /// <summary>
    /// 宽松解析：既接受本文档格式（含 <c>graph</c>），也接受裸 <see cref="OrchestrationGraph"/>。
    /// <para>
    /// 这样「导出配置」的产物可以直接作为启动输入，不必先手工裁成裸图——
    /// 两种格式混用是实际使用中最容易踩的坑。
    /// </para>
    /// </summary>
    /// <exception cref="JsonException">两种格式都不匹配。</exception>
    public static OrchestrationDocument ParseLenient(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        JsonDocument probe;
        try
        {
            probe = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new JsonException("不是合法 JSON：" + ex.Message, ex);
        }

        using (probe)
        {
            if (probe.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("顶层必须是 JSON 对象");
            }

            // 有 graph 字段 → 本文档格式；否则按裸图处理。
            if (probe.RootElement.TryGetProperty("graph", out _) ||
                probe.RootElement.TryGetProperty("Graph", out _))
            {
                return Parse(json);
            }

            var graph = JsonSerializer.Deserialize(json, OrchestrationJsonContext.Relaxed.OrchestrationGraph)
                ?? throw new JsonException("裸图解析失败");

            return new OrchestrationDocument { Graph = graph };
        }
    }

    /// <summary>从文件读取（宽松版，兼容裸图）。</summary>
    public static async ValueTask<OrchestrationDocument> LoadAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        return ParseLenient(json);
    }

    /// <summary>写入文件。目录不存在时自动创建。</summary>
    public async ValueTask SaveAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        SavedAt = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        await File.WriteAllTextAsync(path, ToJson(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 由引擎当前状态生成文档。<paramref name="compile"/> 用于顺带写入运行配置；
    /// 编译失败时 <see cref="Sessions"/> 为 <c>null</c>，文档仍可用于继续编辑。
    /// </summary>
    public static OrchestrationDocument FromGraph(
        OrchestrationGraph graph,
        string? name = null,
        Func<OrchestrationGraph, CompileResult>? compile = null)
    {
        ArgumentNullException.ThrowIfNull(graph);

        var document = new OrchestrationDocument
        {
            Name = name ?? "",
            Graph = graph.Clone()
        };

        if (compile is not null)
        {
            var result = compile(graph);
            document.Sessions = result.Ok ? result.Sessions?.ToArray() : null;
        }

        return document;
    }
}
