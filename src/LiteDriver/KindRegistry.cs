using System.Text.Json;
using LiteDriver.Configuration;
using LiteDriver.Protocol;

namespace LiteDriver;

/// <summary>
/// 设备种类私有参数校验委托。返回 <c>null</c> 表示通过，否则返回给用户看的错误说明。
/// 用自定义委托而不是 <c>Func&lt;ReadOnlySpan&lt;byte&gt;, string?&gt;</c>，因为 span 不能作泛型实参。
/// </summary>
public delegate string? KindSettingsValidator(ReadOnlySpan<byte> settings);

/// <summary>设备种类注册表。键是稳定字符串，<b>不是 CLR 类型名</b>；启动后冻结，不可再注册。</summary>
internal sealed class KindRegistry
{
    private readonly Dictionary<string, Registration> _map = new(StringComparer.Ordinal);
    private bool _frozen;

    internal sealed record Registration(
        Func<ProtocolContext, IDeviceKind> Factory,
        KindSettingsValidator? SettingsValidator);

    internal void Register(
        string kindId,
        Func<ProtocolContext, IDeviceKind> factory,
        KindSettingsValidator? settingsValidator)
    {
        if (_frozen)
        {
            throw new InvalidOperationException("注册表已冻结：Builder.Build() 之后不允许再注册设备种类。");
        }

        if (string.IsNullOrWhiteSpace(kindId))
        {
            throw new ArgumentException("kindId 不能为空", nameof(kindId));
        }

        ArgumentNullException.ThrowIfNull(factory);
        if (!_map.TryAdd(kindId, new Registration(factory, settingsValidator)))
        {
            throw new ArgumentException($"kindId '{kindId}' 已注册", nameof(kindId));
        }
    }

    internal void Freeze() => _frozen = true;

    internal bool Contains(string kindId) => _map.ContainsKey(kindId);

    internal IReadOnlyCollection<string> Keys => _map.Keys;

    /// <summary>
    /// 为一条新物理连接创建协议栈。每次调用都走工厂委托，返回全新实例；
    /// 绝不缓存 kind 实例或跨连接复用有状态对象。
    /// </summary>
    internal IProtocolStack CreateProtocol(string kindId, in ProtocolContext context)
    {
        if (!_map.TryGetValue(kindId, out var registration))
        {
            throw new InvalidOperationException($"kindId '{kindId}' 未注册");
        }

        var kind = registration.Factory(context);
        return kind.CreateProtocol(context);
    }

    /// <summary>让种类实现校验自己的固定扩展键。返回 <c>null</c> 表示通过。</summary>
    internal string? ValidateSettings(string kindId, ReadOnlyMemory<byte> settings)
    {
        if (!_map.TryGetValue(kindId, out var registration) || registration.SettingsValidator is null)
        {
            return null;
        }

        return registration.SettingsValidator(settings.Span);
    }
}

/// <summary>读取 <c>kindSettings</c> 固定键的小工具，供种类实现校验与解析参数。</summary>
public static class KindSettingsReader
{
    /// <summary>从 <c>kindSettings</c> 中读取一个必填的正整数。</summary>
    public static string? RequirePositiveInt(ReadOnlySpan<byte> settings, string property, out int value)
    {
        value = 0;
        if (settings.IsEmpty)
        {
            return $"缺少 kindSettings.{property}";
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(settings.ToArray());
        }
        catch (JsonException ex)
        {
            return "kindSettings 不是合法 JSON：" + ex.Message;
        }

        using (document)
        {
            if (!document.RootElement.TryGetProperty(property, out var element))
            {
                return $"缺少 kindSettings.{property}";
            }

            if (!element.TryGetInt32(out value) || value <= 0)
            {
                return $"kindSettings.{property} 必须是正整数";
            }

            return null;
        }
    }

    /// <summary>把 <c>kindSettings</c> 包成只读取值器，便于种类实现按固定键读参数。</summary>
    public static KindSettingsValues Read(JsonElement? settings) => new(settings);

    /// <summary>从 <c>kindSettings</c> 中读取一个可选整数。</summary>
    public static int OptionalInt(ReadOnlySpan<byte> settings, string property, int fallback)
    {
        if (settings.IsEmpty)
        {
            return fallback;
        }

        try
        {
            using var document = JsonDocument.Parse(settings.ToArray());
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty(property, out var element) &&
                element.TryGetInt32(out var value))
            {
                return value;
            }
        }
        catch (JsonException)
        {
            return fallback;
        }

        return fallback;
    }
}

/// <summary>
/// <c>kindSettings</c> 的只读取值器。所有取值方法在键缺失或类型不符时返回调用方给的缺省值，
/// 严格校验由 <see cref="KindSettingsRules"/> 在配置阶段完成。
/// </summary>
public readonly struct KindSettingsValues
{
    private readonly JsonElement? _settings;

    internal KindSettingsValues(JsonElement? settings) => _settings = settings;

    private bool TryGet(string property, out JsonElement element)
    {
        element = default;
        return _settings is { ValueKind: JsonValueKind.Object } root &&
               root.TryGetProperty(property, out element);
    }

    /// <summary>读取整数，缺失或类型不符时返回 <paramref name="fallback"/>。</summary>
    public int GetInt(string property, int fallback) =>
        TryGet(property, out var e) && e.TryGetInt32(out var v) ? v : fallback;

    /// <summary>读取布尔，缺失或类型不符时返回 <paramref name="fallback"/>。</summary>
    public bool GetBool(string property, bool fallback) =>
        TryGet(property, out var e) && e.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? e.GetBoolean()
            : fallback;

    /// <summary>读取字符串，缺失或类型不符时返回 <paramref name="fallback"/>。</summary>
    public string GetString(string property, string fallback) =>
        TryGet(property, out var e) && e.ValueKind == JsonValueKind.String
            ? e.GetString() ?? fallback
            : fallback;
}

/// <summary>
/// 内置种类共用的 <c>kindSettings</c> 校验规则：只允许声明的键，类型与取值范围按声明检查，
/// 未知键一律拒绝，避免配置写错却静默生效。
/// </summary>
public static class KindSettingsRules
{
    /// <summary>一次校验可声明的键集合。</summary>
    public sealed class Builder
    {
        private readonly Dictionary<string, Func<JsonElement, string?>> _rules = new(StringComparer.Ordinal);

        /// <summary>允许一个整数键，并限定取值集合。</summary>
        public Builder AllowInt(string property, IReadOnlyCollection<int> allowed)
        {
            _rules[property] = e =>
                e.ValueKind != JsonValueKind.Number || !e.TryGetInt32(out var v)
                    ? $"{property} 必须是整数"
                    : allowed.Contains(v) ? null : $"{property} 只支持 {string.Join("、", allowed)}";
            return this;
        }

        /// <summary>允许一个正整数键。</summary>
        public Builder AllowPositiveInt(string property)
        {
            _rules[property] = e =>
                e.ValueKind != JsonValueKind.Number || !e.TryGetInt32(out var v)
                    ? $"{property} 必须是整数"
                    : v > 0 ? null : $"{property} 必须为正";
            return this;
        }

        /// <summary>允许一个布尔键。</summary>
        public Builder AllowBool(string property)
        {
            _rules[property] = e =>
                e.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? null
                    : $"{property} 必须是 true 或 false";
            return this;
        }

        /// <summary>允许一个十六进制字符串键（用于标记与终止符）。</summary>
        public Builder AllowHex(string property)
        {
            _rules[property] = e =>
            {
                if (e.ValueKind != JsonValueKind.String)
                {
                    return $"{property} 必须是十六进制字符串";
                }

                return HexMarker.TryParse(e.GetString(), out var bytes, out var error)
                    ? bytes.Length is >= 1 and <= 8 ? null : $"{property} 长度必须在 1..8 字节"
                    : $"{property} 非法：{error}";
            };
            return this;
        }

        internal Dictionary<string, Func<JsonElement, string?>> Rules => _rules;
    }

    /// <summary>
    /// 按声明的规则校验 <c>kindSettings</c>。<paramref name="configure"/> 里声明允许的键；
    /// 空 settings 视为全部使用缺省值，合法。
    /// </summary>
    public static string? Validate(ReadOnlySpan<byte> settings, Func<Builder, Builder> configure)
    {
        var rules = configure(new Builder()).Rules;

        if (settings.IsEmpty)
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(settings.ToArray());
        }
        catch (JsonException ex)
        {
            return "kindSettings 不是合法 JSON：" + ex.Message;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return "kindSettings 必须是 JSON 对象";
            }

            foreach (var property in root.EnumerateObject())
            {
                if (!rules.TryGetValue(property.Name, out var rule))
                {
                    return $"未知配置键 '{property.Name}'；只允许 {string.Join("、", rules.Keys)}";
                }

                if (rule(property.Value) is { } error)
                {
                    return error;
                }
            }

            return null;
        }
    }
}
