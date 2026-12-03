using System.Text.Json;
using System.Text.Json.Serialization;
using LiteDriver.Configuration;

namespace LiteDriver.Orchestration.Editor;

/// <summary>
/// 会话配置编辑器的源生成 JSON 契约。
/// <para>
/// 编辑器直接以 <see cref="SessionFileConfig"/> 为唯一配置结构：
/// Session 是顶层实体，通道是它的子项。不使用反射，AOT 可用。
/// </para>
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(SessionFileConfig))]
[JsonSerializable(typeof(EditorDocument))]
[JsonSerializable(typeof(EditorCanvas))]
[JsonSerializable(typeof(EditorCard))]
[JsonSerializable(typeof(EditorCard[]))]
[JsonSerializable(typeof(EditorLink))]
[JsonSerializable(typeof(EditorLink[]))]
[JsonSerializable(typeof(List<EditorCard>))]
[JsonSerializable(typeof(List<EditorLink>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(SessionDescriptor))]
[JsonSerializable(typeof(SessionDescriptor[]))]
[JsonSerializable(typeof(ChannelDescriptor))]
[JsonSerializable(typeof(ChannelDescriptor[]))]
[JsonSerializable(typeof(EndpointDescriptor))]
[JsonSerializable(typeof(RetryOptions))]
[JsonSerializable(typeof(HeartbeatOptions))]
[JsonSerializable(typeof(HandshakeOptions))]
[JsonSerializable(typeof(SessionLimits))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(EditorEnvelope))]
[JsonSerializable(typeof(ProtocolChoice))]
[JsonSerializable(typeof(ProtocolChoice[]))]
[JsonSerializable(typeof(CodecChoice))]
[JsonSerializable(typeof(CodecChoice[]))]
[JsonSerializable(typeof(SaveResult))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
public partial class EditorJsonContext : JsonSerializerContext
{
    /// <summary>中文不转义为 \uXXXX，便于页面显示与人工编辑配置文件。</summary>
    public static EditorJsonContext Relaxed { get; } = new(new JsonSerializerOptions
    {
        // 必须显式保留 camelCase：自定义 options 会覆盖源生成特性上的命名策略。
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    });
}

/// <summary>编辑器所有 API 的统一响应信封。</summary>
public sealed class EditorEnvelope
{
    /// <summary>是否成功。</summary>
    public bool Ok { get; set; }

    /// <summary>失败原因。</summary>
    public string? Error { get; set; }

    /// <summary>成功时的编辑器文档（含画布）。</summary>
    public EditorDocument? Document { get; set; }

    /// <summary>可用协议种类。</summary>
    public ProtocolChoice[]? Protocols { get; set; }

    /// <summary>可用编解码器。</summary>
    public CodecChoice[]? Codecs { get; set; }

    /// <summary>保存结果。</summary>
    public SaveResult? Save { get; set; }

    /// <summary>当前加载的配置文件路径。</summary>
    public string? FilePath { get; set; }

    /// <summary>构造成功信封。</summary>
    public static EditorEnvelope Success(EditorDocument document, string? filePath = null) =>
        new() { Ok = true, Document = document, FilePath = filePath };

    /// <summary>构造失败信封。</summary>
    public static EditorEnvelope Failure(string error) => new() { Ok = false, Error = error };
}

/// <summary>协议种类候选项（帧解析器 + 参数声明）。</summary>
public sealed record ProtocolChoice(
    string KindId,
    string DisplayName,
    string Description,
    LiteDriver.Orchestration.ProtocolField[] Fields);

/// <summary>编解码器候选项。</summary>
public sealed record CodecChoice(string CodecId, string DisplayName, string Description);

/// <summary>保存结果。</summary>
public sealed record SaveResult(string Path, string Message);
