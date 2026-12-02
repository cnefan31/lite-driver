using LiteDriver.Configuration;
using Xunit;

namespace LiteDriver.Tests;

/// <summary>配置校验必须在占用端口或拨号之前完成。</summary>
public sealed class ConfigValidationTests
{
    private static readonly string[] KnownKinds = ["line-lp"];

    private static FrozenSession Validate(SessionDescriptor descriptor) =>
        FrozenSession.Create(descriptor, KnownKinds, static (_, _) => null);

    /// <summary>构造一个最小合法会话：单客户端通道。</summary>
    private static SessionDescriptor Session(
        string id = "s1",
        string kindId = "line-lp",
        ChannelDescriptor[]? channels = null,
        RetryOptions? retry = null,
        HeartbeatOptions? heartbeat = null,
        SessionLimits? limits = null,
        string? defaultWrite = null,
        string? codecId = null) => new()
        {
            SessionId = id,
            KindId = kindId,
            CodecId = codecId,
            DefaultWriteChannelId = defaultWrite,
            Limits = limits ?? new SessionLimits(),
            Heartbeat = heartbeat ?? new HeartbeatOptions(),
            Channels = channels ??
            [
                new ChannelDescriptor
                {
                    ChannelId = "c1",
                    Direction = ChannelDirection.Client,
                    Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = 502 }],
                    Retry = retry ?? new RetryOptions()
                }
            ]
        };

    [Fact]
    public void Should_RejectUnknownKind()
    {
        var result = Validate(Session(kindId: "not-registered"));

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "kind_unknown");
    }

    [Fact]
    public void Should_RejectEmptySessionId()
    {
        var result = Validate(Session(id: ""));

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "session_id_empty");
    }

    [Fact]
    public void Should_RejectSessionWithoutChannels()
    {
        var result = Validate(Session(channels: []));

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "channels_empty");
    }

    [Fact]
    public void Should_RejectDuplicateChannelId()
    {
        var result = Validate(Session(channels:
        [
            new ChannelDescriptor
            {
                ChannelId = "dup", Direction = ChannelDirection.Client,
                Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = 502 }]
            },
            new ChannelDescriptor
            {
                ChannelId = "dup", Direction = ChannelDirection.Server,
                Host = "127.0.0.1", Port = 0
            }
        ]));

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "channel_duplicate");
    }

    [Fact]
    public void Should_RejectEmptyEndpoints()
    {
        var result = Validate(Session(channels:
        [
            new ChannelDescriptor { ChannelId = "c1", Direction = ChannelDirection.Client }
        ]));

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "endpoints_empty");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(70000)]
    [InlineData(-1)]
    public void Should_RejectOutOfRangeEndpointPort(int port)
    {
        var result = Validate(Session(channels:
        [
            new ChannelDescriptor
            {
                ChannelId = "c1", Direction = ChannelDirection.Client,
                Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = port }]
            }
        ]));

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "endpoint_port_range");
    }

    [Fact]
    public void Should_RejectOutOfRangeServerPort()
    {
        var result = Validate(Session(channels:
        [
            new ChannelDescriptor
            {
                ChannelId = "c1", Direction = ChannelDirection.Server,
                Host = "127.0.0.1", Port = 70000
            }
        ]));

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "channel_port_range");
    }

    [Fact]
    public void Should_AllowEphemeralServerPortsToCoexist()
    {
        // 同一会话内两条 Server 通道都用 0 端口是合法的：由系统分别分配。
        var result = Validate(Session(channels:
        [
            new ChannelDescriptor
            {
                ChannelId = "l1", Direction = ChannelDirection.Server, Host = "127.0.0.1", Port = 0
            },
            new ChannelDescriptor
            {
                ChannelId = "l2", Direction = ChannelDirection.Server, Host = "127.0.0.1", Port = 0
            }
        ]));

        Assert.True(result.IsValid, result.Issues.Count == 0 ? "" : result.Issues[0].Message);
    }

    [Fact]
    public void Should_RejectInvalidRetryAndHeartbeatRanges()
    {
        var result = Validate(Session(
            retry: new RetryOptions { InitialMs = 0, Jitter = 5 },
            heartbeat: new HeartbeatOptions { IntervalMs = 10, Misses = 0 }));

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "retry_initial_range");
        Assert.Contains(result.Issues, i => i.Code == "retry_jitter_range");
        Assert.Contains(result.Issues, i => i.Code == "heartbeat_interval_range");
        Assert.Contains(result.Issues, i => i.Code == "heartbeat_misses_range");
    }

    [Fact]
    public void Should_RejectMaxConnectionsAboveLimit()
    {
        var limits = new SessionLimits { MaxConnectionsPerChannel = 4 };
        var result = Validate(Session(limits: limits, channels:
        [
            new ChannelDescriptor
            {
                ChannelId = "l1", Direction = ChannelDirection.Server,
                Host = "127.0.0.1", Port = 0, MaxConnections = 16
            }
        ]));

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "channel_max_connections_range");
    }

    [Fact]
    public void Should_PropagateKindSettingsValidatorError()
    {
        var result = FrozenSession.Create(
            Session(),
            KnownKinds,
            static (_, _) => "bad settings");

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "kind_settings_invalid");
    }

    [Fact]
    public void Should_RejectUnknownCodec()
    {
        var result = FrozenSession.Create(
            Session(codecId: "nope"),
            KnownKinds,
            static (_, _) => null,
            knownCodecs: ["text"]);

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "codec_unknown");
    }

    [Fact]
    public void Limits_ShouldRejectInvalidValues()
    {
        var limits = new SessionLimits { MaxFrameSize = 8 };
        Assert.Throws<ArgumentException>(() => limits.ValidateAndFreeze());
    }

    [Fact]
    public void Should_DefaultWriteChannelToFirstClientChannel()
    {
        var result = Validate(Session(channels:
        [
            new ChannelDescriptor
            {
                ChannelId = "listen", Direction = ChannelDirection.Server, Host = "127.0.0.1", Port = 0
            },
            new ChannelDescriptor
            {
                ChannelId = "dial", Direction = ChannelDirection.Client,
                Endpoints = [new EndpointDescriptor { Host = "127.0.0.1", Port = 502 }]
            }
        ]));

        Assert.True(result.IsValid);
        // 默认写通道自动取第一个客户端通道，跳过服务端通道。
        Assert.Equal("dial", result.DefaultWriteChannelId);
    }

    [Fact]
    public void Should_RejectDefaultWriteChannelThatIsServer()
    {
        var result = Validate(Session(defaultWrite: "listen", channels:
        [
            new ChannelDescriptor
            {
                ChannelId = "listen", Direction = ChannelDirection.Server, Host = "127.0.0.1", Port = 0
            }
        ]));

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "default_write_channel_not_writable");
    }

    [Fact]
    public void Should_RejectMissingDefaultWriteChannel()
    {
        var result = Validate(Session(defaultWrite: "nope"));

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "default_write_channel_missing");
    }

    [Fact]
    public void JsonContext_ShouldRoundTripSessionWithoutReflection()
    {
        const string json = """
        {
          "sessionId": "press-01",
          "kindId": "line-lp",
          "codecId": "text",
          "defaultWriteChannelId": "cmd",
          "channels": [
            {
              "channelId": "cmd",
              "direction": "Client",
              "endpoints": [{ "host": "127.0.0.1", "port": 502 }],
              "retry": { "initialMs": 300, "maxMs": 5000, "jitter": 0.1 }
            },
            {
              "channelId": "report",
              "direction": "Server",
              "host": "127.0.0.1",
              "port": 0
            }
          ]
        }
        """;

        var descriptor = System.Text.Json.JsonSerializer.Deserialize(json, SessionJsonContext.Default.SessionDescriptor);

        Assert.NotNull(descriptor);
        Assert.Equal("press-01", descriptor!.SessionId);
        Assert.Equal("text", descriptor.CodecId);
        Assert.Equal(2, descriptor.Channels.Length);
        Assert.Equal(ChannelDirection.Client, descriptor.Channels[0].Direction);
        Assert.Equal(300, descriptor.Channels[0].Retry.InitialMs);
        Assert.Equal(ChannelDirection.Server, descriptor.Channels[1].Direction);
    }
}
