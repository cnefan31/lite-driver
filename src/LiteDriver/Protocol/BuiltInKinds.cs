using System.Text.Json;

namespace LiteDriver.Protocol;

/// <summary>
/// 开箱可用的「长度前缀」设备种类：帧前若干字节表示帧体长度。
/// <para>
/// 配置示例：
/// <code>
/// // 2 字节大端，前缀不计入自身长度
/// "kindSettings": { "prefixBytes": 2, "bigEndian": true, "lengthIncludesHeader": false }
///
/// // 4 字节小端、前缀含头，只写需要覆盖的键即可
/// "kindSettings": { "prefixBytes": 4, "bigEndian": false, "lengthIncludesHeader": true }
/// </code>
/// 全部键可选，缺省为最常见的「2 字节大端、前缀不含头」。
/// </para>
/// </summary>
public sealed class LengthPrefixKind : IDeviceKind
{
    /// <summary>配置键：前缀字节数，只支持 1、2、4。</summary>
    public const string PrefixBytesKey = "prefixBytes";

    /// <summary>配置键：是否大端。</summary>
    public const string BigEndianKey = "bigEndian";

    /// <summary>配置键：前缀是否包含自身长度。</summary>
    public const string LengthIncludesHeaderKey = "lengthIncludesHeader";

    private const int DefaultPrefixBytes = 2;
    private const bool DefaultBigEndian = true;
    private const bool DefaultLengthIncludesHeader = false;

    private readonly int _maxFrameSize;
    private readonly int _prefixBytes;
    private readonly bool _bigEndian;
    private readonly bool _lengthIncludesHeader;

    /// <summary>从配置读取参数。</summary>
    public LengthPrefixKind(in ProtocolContext context)
    {
        _maxFrameSize = context.Limits.MaxFrameSize;
        var settings = KindSettingsReader.Read(context.KindSettings);
        _prefixBytes = settings.GetInt(PrefixBytesKey, DefaultPrefixBytes);
        _bigEndian = settings.GetBool(BigEndianKey, DefaultBigEndian);
        _lengthIncludesHeader = settings.GetBool(LengthIncludesHeaderKey, DefaultLengthIncludesHeader);
        Validate(_prefixBytes, _maxFrameSize);
    }

    public IProtocolStack CreateProtocol(in ProtocolContext context) => new LengthPrefixProtocol(
        _prefixBytes, _bigEndian, _lengthIncludesHeader, _maxFrameSize);

    private static void Validate(int prefixBytes, int maxFrameSize)
    {
        if (prefixBytes is not (1 or 2 or 4))
        {
            throw new ArgumentException($"prefixBytes 只支持 1、2、4，实际 {prefixBytes}");
        }

        _ = maxFrameSize;
    }

    /// <summary>配置校验器：把参数错误提前到配置校验阶段。</summary>
    public static string? ValidateSettings(ReadOnlySpan<byte> settings) =>
        KindSettingsRules.Validate(settings, rules => rules
            .AllowInt(PrefixBytesKey, [1, 2, 4])
            .AllowBool(BigEndianKey)
            .AllowBool(LengthIncludesHeaderKey));
}

/// <summary>长度前缀协议栈。</summary>
public sealed class LengthPrefixProtocol : IProtocolStack
{
    public LengthPrefixProtocol(int prefixBytes, bool bigEndian, bool lengthIncludesHeader, int maxFrameSize)
    {
        Decoder = new LengthPrefixFrameDecoder(prefixBytes, bigEndian, lengthIncludesHeader, maxFrameSize);
        Encoder = new LengthPrefixFrameEncoder(prefixBytes, bigEndian, lengthIncludesHeader);
    }

    public IFrameDecoder Decoder { get; }

    public IFrameEncoder Encoder { get; }

    public ISessionInitializer? Initializer => null;

    public IHeartbeatPolicy? Heartbeat => null;

    public IResponsePolicy Response { get; } = new NextFrameResponsePolicy();
}

/// <summary>
/// 开箱可用的「终止符」设备种类：帧以固定字节序列结束（如 <c>\r\n</c>）。
/// <para>
/// 配置示例：
/// <code>
/// "kindSettings": { "terminator": "0d0a" }               // CRLF
/// "kindSettings": { "terminator": "0a", "includeTerminator": false }
/// </code>
/// <c>terminator</c> 用十六进制书写，长度 1..8 字节；缺省为 <c>0d0a</c>。
/// </para>
/// </summary>
public sealed class TerminatorKind : IDeviceKind
{
    /// <summary>配置键：终止符（十六进制）。</summary>
    public const string TerminatorKey = "terminator";

    /// <summary>配置键：交付的帧是否包含终止符本身。</summary>
    public const string IncludeTerminatorKey = "includeTerminator";

    private const string DefaultTerminatorHex = "0d0a";
    private const bool DefaultIncludeTerminator = false;

    private readonly int _maxFrameSize;
    private readonly byte[] _terminator;
    private readonly bool _includeTerminator;

    /// <summary>从配置读取参数。</summary>
    public TerminatorKind(in ProtocolContext context)
    {
        _maxFrameSize = context.Limits.MaxFrameSize;
        var settings = KindSettingsReader.Read(context.KindSettings);
        var hex = settings.GetString(TerminatorKey, DefaultTerminatorHex);

        if (!HexMarker.TryParse(hex, out var terminator, out var error))
        {
            throw new ArgumentException($"terminator 非法：{error}");
        }

        if (terminator.Length is < 1 or > 8)
        {
            throw new ArgumentException("terminator 长度必须在 1..8 字节");
        }

        _terminator = terminator;
        _includeTerminator = settings.GetBool(IncludeTerminatorKey, DefaultIncludeTerminator);
    }

    public IProtocolStack CreateProtocol(in ProtocolContext context) =>
        new TerminatorProtocol(_terminator, _includeTerminator, _maxFrameSize);

    /// <summary>配置校验器。</summary>
    public static string? ValidateSettings(ReadOnlySpan<byte> settings) =>
        KindSettingsRules.Validate(settings, rules => rules
            .AllowHex(TerminatorKey)
            .AllowBool(IncludeTerminatorKey));
}

/// <summary>终止符协议栈。</summary>
public sealed class TerminatorProtocol : IProtocolStack
{
    public TerminatorProtocol(ReadOnlySpan<byte> terminator, bool includeTerminator, int maxFrameSize)
    {
        Decoder = new TerminatorFrameDecoder(terminator, includeTerminator, maxFrameSize);
        Encoder = new TerminatorFrameEncoder(terminator);
    }

    public IFrameDecoder Decoder { get; }

    public IFrameEncoder Encoder { get; }

    public ISessionInitializer? Initializer => null;

    public IHeartbeatPolicy? Heartbeat => null;

    public IResponsePolicy Response { get; } = new NextFrameResponsePolicy();
}

/// <summary>
/// 开箱可用的「固定长度」设备种类：每帧恰好 <c>frameLength</c> 字节。
/// <para>
/// 配置示例：<c>"kindSettings": { "frameLength": 32 }</c>
/// </para>
/// </summary>
public sealed class FixedLengthKind : IDeviceKind
{
    /// <summary>配置键：帧长度。</summary>
    public const string FrameLengthKey = "frameLength";

    private const int DefaultFrameLength = 64;

    private readonly int _maxFrameSize;
    private readonly int _frameLength;

    /// <summary>从配置读取参数。</summary>
    public FixedLengthKind(in ProtocolContext context)
    {
        _maxFrameSize = context.Limits.MaxFrameSize;
        var settings = KindSettingsReader.Read(context.KindSettings);
        _frameLength = settings.GetInt(FrameLengthKey, DefaultFrameLength);
        if (_frameLength < 1)
        {
            throw new ArgumentException($"frameLength 必须为正，实际 {_frameLength}");
        }
    }

    public IProtocolStack CreateProtocol(in ProtocolContext context) =>
        new FixedLengthProtocol(_frameLength, _maxFrameSize);

    /// <summary>配置校验器。</summary>
    public static string? ValidateSettings(ReadOnlySpan<byte> settings) =>
        KindSettingsRules.Validate(settings, rules => rules.AllowPositiveInt(FrameLengthKey));
}

/// <summary>固定长度协议栈。</summary>
public sealed class FixedLengthProtocol : IProtocolStack
{
    public FixedLengthProtocol(int frameLength, int maxFrameSize)
    {
        Decoder = new FixedLengthFrameDecoder(frameLength, maxFrameSize);
        Encoder = new PassthroughFrameEncoder();
    }

    public IFrameDecoder Decoder { get; }

    public IFrameEncoder Encoder { get; }

    public ISessionInitializer? Initializer => null;

    public IHeartbeatPolicy? Heartbeat => null;

    public IResponsePolicy Response { get; } = new NextFrameResponsePolicy();
}

/// <summary>
/// 开箱可用的「透传」设备种类：每次读取到的字节即一帧，不做任何分界判断。
/// 仅适用于对端本身按消息分界的场景。
/// </summary>
public sealed class PassthroughKind : IDeviceKind
{
    private readonly int _maxFrameSize;

    /// <summary>无需任何配置。</summary>
    public PassthroughKind(in ProtocolContext context) => _maxFrameSize = context.Limits.MaxFrameSize;

    public IProtocolStack CreateProtocol(in ProtocolContext context) => new PassthroughProtocol(_maxFrameSize);
}

/// <summary>透传协议栈。</summary>
public sealed class PassthroughProtocol : IProtocolStack
{
    public PassthroughProtocol(int maxFrameSize) => Decoder = new PassthroughFrameDecoder(maxFrameSize);

    public IFrameDecoder Decoder { get; }

    public IFrameEncoder Encoder { get; } = new PassthroughFrameEncoder();

    public ISessionInitializer? Initializer => null;

    public IHeartbeatPolicy? Heartbeat => null;

    public IResponsePolicy Response { get; } = new NextFrameResponsePolicy();
}
