# API 说明

按使用顺序组织。所有类型在 `LiteDriver` 命名空间，配置类型在 `LiteDriver.Configuration`，协议接口在 `LiteDriver.Protocol`，观测在 `LiteDriver.Observability`。

核心对象只有一个：**`Session`**。它对应一台设备，内部持有协议能力与若干通道，
自己维护全部 TCP 连接。外部只通过 Session 收发消息与管理生命周期。

---

## 一、构建：SessionCatalog

`SessionCatalog` 收集协议种类、编解码器、消息处理器与可选注入，`Build()` 时冻结并产出一个 `Session`。

| 方法 | 说明 |
| --- | --- |
| `RegisterKind(string kindId, Func<ProtocolContext, IDeviceKind> factory)` | 注册协议种类。`kindId` 是配置键，不是 CLR 类型名；工厂须静态可分析 |
| `RegisterKind(..., KindSettingsValidator validator)` | 同上，附带该种类私有参数的校验器，把错误提前到配置校验阶段 |
| `RegisterCodec(string codecId, Func<PayloadCodecContext, IPayloadCodec> factory, ...)` | 注册载荷编解码器 |
| `OnMessage(SessionMessageHandler handler)` | **设置消息处理器**：所有通道收到的消息都投递给它 |
| `UseObserver(ISessionObserver)` | 设置观测者，接收结构化事件 |
| `UseTransportFactory(ITransportFactory)` | 替换拨号实现（测试注入用） |
| `UseEndpointResolver(IEndpointResolver)` | 替换 DNS 解析 |
| `UseChaosPolicy(IChaosPolicy)` | 注入故障，用于测试重连与超时路径 |
| `UseTimeProvider(TimeProvider)` | 注入时间源，配合 `FakeTimeProvider` 做确定性测试 |
| `Build()` | 冻结注册表并产出 `Session` |

```csharp
var catalog = new SessionCatalog()
    .RegisterKind("my-protocol", static ctx => new MyKind(ctx))
    .RegisterCodec("my-codec", static ctx => new MyCodec(ctx))
    .OnMessage(HandleAsync);

await using var session = catalog.Build();
```

> **AOT 前提**：`kindId` / `codecId` 都是启动期注册表的键，**不是 CLR 类型名**。
> NativeAOT 禁止按名字加载类型，所以「配置驱动」只能表现为「配置填键 + 静态工厂」。

---

## 二、生命周期：Session

| 成员 | 说明 |
| --- | --- |
| `StartAsync(SessionDescriptor, ct)` | 校验配置 → 绑定端口 → 启动全部通道 → 启动消息泵。返回 `ApplyResult` |
| `StopAsync(ct)` | 幂等停机；关闭全部通道并等待消息泵退出 |
| `State` | `Created` / `Starting` / `Running` / `Stopping` / `Stopped` / `Disposed` |
| `SessionId` | 会话标识 |
| `ChannelIds` | 本会话全部通道标识（配置书写顺序） |
| `Limits` | 本会话自己的资源上限 |

`StartAsync` **不等待设备连上**：设备未上电时也及时返回，由通道按退避继续重连。
需要等链路可用时用 `WaitUntilReadyAsync`。

`ApplyResult`：

| 成员 | 说明 |
| --- | --- |
| `Succeeded` | `Issues` 为空即为成功 |
| `Issues` | `ApplyIssue(Code, Message, Target)` 列表，所有失败在占用资源前暴露 |
| `Describe()` | 把所有问题拼成一行，便于日志与断言 |

启动失败时 Session 回到 `Created`，不留下半启动资源。

### 内置协议种类（完全可配置）

`UseBuiltInKinds()` 一次性注册全部内置种类，**常见帧格式不用写任何代码**，只靠 `kindSettings` 配置：

```csharp
var catalog = new SessionCatalog().UseBuiltInKinds();
```

| kindId | kindSettings 键 | 缺省 | 说明 |
| --- | --- | --- | --- |
| `length-prefix` | `prefixBytes` / `bigEndian` / `lengthIncludesHeader` | `2` / `true` / `false` | 前缀字节数只支持 1、2、4 |
| `terminator` | `terminator` / `includeTerminator` | `"0d0a"` / `false` | 终止符十六进制，1..8 字节 |
| `fixed-length` | `frameLength` | `64` | 每帧固定字节数 |
| `passthrough` | 无 | — | 每次读取即一帧 |
| `delimited` | `start` / `end` | — | 起止标记，至少配一个 |

```json
{
  "sessionId": "plc-1",
  "kindId": "length-prefix",
  "kindSettings": { "prefixBytes": 2, "bigEndian": true },
  "channels": [
    { "channelId": "dial", "direction": "Client",
      "endpoints": [ { "host": "10.0.0.5", "port": 502 } ] }
  ]
}
```

> **未写出的字段保持默认值**。配置类型实现了 `IJsonOnDeserialized`，反序列化后把
> JSON 未出现的属性补回类内默认值；子对象整体省略时也会补上默认实例。
> 因此「只写想改的字段」是安全的，不会被清零。
>
> `kindSettings` 的键是**白名单**：未知键、类型不符、取值越界都在配置校验阶段被拒
> （`kind_settings_invalid`），不会运行到一半才暴露。

### 多 Session 配置文件

一份配置描述多台设备，每个 Session 相互独立：

```json
{
  "sessions": [
    { "sessionId": "plc-1", "kindId": "length-prefix",
      "kindSettings": { "prefixBytes": 2 },
      "channels": [ { "channelId": "dial", "direction": "Client",
                      "endpoints": [ { "host": "10.0.0.5", "port": 502 } ] } ] },
    { "sessionId": "plc-2", "kindId": "terminator",
      "kindSettings": { "terminator": "0a" },
      "channels": [ { "channelId": "listen", "direction": "Server", "port": 0 } ] }
  ]
}
```

```csharp
var catalog = new SessionCatalog().UseBuiltInKinds();

// 方式一：解析成对象，逐个手工启动
var file = await SessionFileConfig.LoadAsync("sessions.json");
foreach (var descriptor in file.Sessions)
{
    var session = catalog.Build();
    await session.StartAsync(descriptor);
}

// 方式二：一步启动整批，拿到集合与逐项报告
var (set, report) = await catalog.StartFromJsonAsync(json);
await using (set)
{
    if (!report.AllSucceeded) Console.WriteLine(report.Describe());
    var plc1 = set["plc-1"];
}
```

`SessionSet` 只做「一起启动、一起释放」，**不做**任何跨 Session 协调：
单个 Session 配置非法或端口被占，只记录进 `report.Failed`，其余照常启动。

### 模型契约

| 契约 | 说明 |
| --- | --- |
| 方向自由组合 | 通道可以是任意条、任意方向：全 Client、全 Server、混合皆可 |
| 完全独立 | Session 之间无共享状态、无全局注册表、无进程级共享上限 |
| 无全局仲裁 | 两个 Session 抢同一端口由 OS `bind` 直接报错，本库不预先登记 |
| 失败隔离 | 一个 Session 启动失败或停止，不影响其它 Session |
| 连接自维护 | 建连、重连、监听、接受、拆链全在 Session 内部完成 |

---

## 三、发送与接收

### 发消息

| 方法 | 说明 |
| --- | --- |
| `SendMessageAsync(PayloadMessage, ct)` | 沿**默认写通道**发业务消息（先 codec 编码，再分帧） |
| `SendMessageAsync(string channelId, PayloadMessage, ct)` | 指定通道 |
| `SendFrameAsync(ReadOnlyMemory<byte>, ct)` | 沿默认写通道发原始载荷（不经 codec） |
| `SendFrameAsync(string channelId, ReadOnlyMemory<byte>, ct)` | 指定通道 |
| `ExchangeAsync(..., TimeSpan? timeout, ct)` | 单在途请求-响应（原始载荷） |
| `ExchangeMessageAsync(PayloadMessage, ..., ct)` | 单在途请求-响应（业务消息，收发均过 codec） |

发送类返回 `SendResult(Written, BytesWritten, ErrorCode)`，**用返回值表达失败而不抛异常**，
便于批量下发时逐条判定。未配置 codec 时 `SendMessageAsync` 返回 `ErrorCode = "no-codec"`。

> **服务端通道同样可写**：`SendFrameAsync(channelId, ...)` 在服务端通道上会广播给该通道
> 当前全部活动连接，用于「收到上报后回写」的闭环；没有活动连接时返回
> `ErrorCode = "no-active-connection"`。

### 收消息：回调

业务在 `OnMessage` 注册的委托接收所有入站消息：

```csharp
private static async ValueTask HandleAsync(SessionMessage message, CancellationToken ct)
{
    // 消息来自哪个通道
    Console.WriteLine($"{message.ChannelId} → {message.Message.As<MyMessage>()}");

    // 在收到本条消息的那条连接上回写，无需自己找连接
    await message.Reply.SendMessageAsync(PayloadMessage.From(new MyAck()), ct);
}
```

| `SessionMessage` 成员 | 说明 |
| --- | --- |
| `ChannelId` | 消息来源通道，多通道时用于区分 |
| `ConnectionId` / `Epoch` | 收到此消息的物理连接标识与其代 |
| `Payload` | 帧载荷（含协议头），仅在回调期间有效 |
| `Message` | 经 codec 解码后的业务消息 |
| `Reply` | `SessionReply`：在该连接上回写 |

`SessionReply`：

| 方法 | 说明 |
| --- | --- |
| `IsValid` | 连接是否仍然有效 |
| `SendFrameAsync(ReadOnlyMemory<byte>, ct)` | 回写原始载荷，返回 `bool` |
| `SendMessageAsync(PayloadMessage, ct)` | 回写业务消息（经 codec 编码），返回 `bool` |

> **并发语义**：处理器**允许并发**——库不串行化投递，多条连接或同一连接连续收包时
> 处理器可能被并发调用。处理共享状态时请自行同步。回调抛出的异常被记为
> `ObserverFault`，不拆链、不影响后续消息。

### 收消息：拉取

> **回调与拉取互斥**：入站帧只有一条消费链路。配置了 `OnMessage` 之后，
> `ReceiveAsync` 与 `GetInboundSessions` 会抛 `InvalidOperationException`——
> 两者并存会争抢同一个队列，导致消息随机落到其中一方而另一方永远收不到。
> 这种静默丢消息比直接报错更难排查，故显式拒绝。

不使用回调时也可以自己控制读取节奏：

| 方法 | 说明 |
| --- | --- |
| `ReceiveAsync(string channelId, TimeSpan? timeout, ct)` | 取下一帧；`timeout` 用于等待首个连接出现，超时返回 `null` |
| `GetInboundSessions(string channelId)` | 取该服务端通道的活动连接句柄 |

```csharp
using var frame = await session.ReceiveAsync("report", TimeSpan.FromSeconds(10));
if (frame?.Message.HasValue == true)
{
    var msg = frame.Message.As<MyMessage>();
}
```

`PushFrame`：`Payload`（原始载荷）、`Message`（解码后消息）、`Session`（所属连接句柄）。

---

## 四、通道状态查询

| 方法 | 说明 |
| --- | --- |
| `GetChannelState(string channelId)` | 客户端通道返回链路状态；服务端通道返回 `Ready` 表示正在监听 |
| `GetChannelEpoch(string channelId)` | 客户端通道当前连接代，每次物理建连递增 |
| `GetConnectionCount(string channelId)` | 服务端为活动连接数，客户端为 0 或 1 |
| `GetBoundPort(string channelId)` | 服务端通道实际绑定端口；客户端返回 0 |
| `WaitUntilReadyAsync(string channelId, TimeSpan, ct)` | 等待客户端通道进入 `Ready`，超时抛 `TimeoutException` |

---

## 五、配置类型

| 类型 | 关键字段 |
| --- | --- |
| `SessionDescriptor` | `SessionId`、`KindId`、`CodecId`、`KindSettings`、`CodecSettings`、`Channels[]`、`DefaultWriteChannelId`、`Limits`、`Handshake`、`Heartbeat` |
| `ChannelDescriptor` | `ChannelId`、`Direction`、`Endpoints[]`、`Retry`（Client）；`Host`、`Port`、`Backlog`、`AcceptMode`、`MaxConnections`（Server） |
| `EndpointDescriptor` | `Host`、`Port`、`EndpointId`、`SettleMs` |
| `RetryOptions` | `InitialMs`、`MaxMs`、`Jitter`、`ConnectTimeoutMs`、`EndpointCooldownMs` |
| `HeartbeatOptions` | `Enabled`、`IntervalMs`、`Misses`、`SilentMs`、`ResponseTimeoutMs` |
| `HandshakeOptions` | `TimeoutMs` |
| `SessionLimits` | `MaxFrameSize`、`ReadBufferSize`、`MaxWriteQueue`、`MaxConnectionsPerChannel`、`StopTimeout`、`FrameCacheTimeout`、`MaxMessageQueue` |

`ChannelDirection`：

| 值 | 语义 |
| --- | --- |
| `Client` | 本端主动拨号到对端；可写、可做请求响应交换 |
| `Server` | 本端监听并接受对端连入；用于接收上报并回写 |

`ListenerSessionMode`（仅 Server 通道的 `AcceptMode`）：

| 值 | 语义 |
| --- | --- |
| `Replace`（默认） | 该通道同时只保留一条连接，新连接进来即替换旧的 |
| `Multi` | 允许最多 `MaxConnections` 条连接并发 |

`JsonElement` 类型的 `KindSettings` / `CodecSettings` 由该 kind 或 codec 按固定键校验，
不是任意对象图，也不是运行时类型发现入口。

### JSON 读取

```csharp
var descriptor = JsonSerializer.Deserialize(json, SessionJsonContext.Default.SessionDescriptor);
```

核心只提供源码生成上下文。反射式重载在 AOT 下不可用，库不提供。枚举在 JSON 里写字符串
（`"Client"` / `"Server"`）。

---

## 六、协议扩展

### IDeviceKind

```csharp
public interface IDeviceKind
{
    IProtocolStack CreateProtocol(in ProtocolContext context);
}
```

`CreateProtocol` 在**每次物理连接**时被调用，必须返回全新实例。`ProtocolContext` 提供
`TargetId`（ChannelId）、`Direction`、`Limits` 与该种类的 `KindSettings`。

### IProtocolStack

一条物理连接的完整协议栈：

| 成员 | 说明 |
| --- | --- |
| `Decoder` | 分包器，必须每条连接新建 |
| `Encoder` | 组帧器 |
| `Initializer` | 应用层握手；`null` 表示无需握手 |
| `Heartbeat` | 应用层心跳；`null` 表示不做应用层探活 |
| `Response` | 响应判定策略 |

### ISessionInitializer / IHeartbeatPolicy / IResponsePolicy

| 接口 | 关键方法 |
| --- | --- |
| `ISessionInitializer` | `WriteHandshake`、`Inspect`、`OnHandshakeCompleted` |
| `IHeartbeatPolicy` | `WriteProbe`、`IsProbeResponse` |
| `IResponsePolicy` | `IsResponse`、`Classify` |

握手与心跳**不经 codec**，按原始帧判定——它们在协议语义上早于业务载荷。

---

## 七、内置分包器

| 类型 | 用途 |
| --- | --- |
| `FixedLengthFrameDecoder` | 固定长度分包 |
| `LengthPrefixFrameDecoder` | 长度前缀分包，支持 1/2/4 字节、大小端、前缀是否含头 |
| `TerminatorFrameDecoder` | 终止符分包（如 `\r\n`） |
| `PassthroughFrameDecoder` | 每次读取即一帧，仅用于对端本就分界的场景 |
| `DelimitedFrameDecoder` | 起始/结束标记分帧，两者独立可配且至少配一个 |

对应编码器：`LengthPrefixFrameEncoder`、`TerminatorFrameEncoder`、`PassthroughFrameEncoder`、`DelimitedFrameEncoder`。

### 起始/结束标记分帧

```csharp
// start=0x02, end=0x03
catalog.RegisterKind("stx-etx", DelimitedKind.CreateFactory("02", "03"), DelimitedKind.ValidateSettings);

// 或由配置提供 kindSettings = { "start": "02", "end": "03" }
catalog.RegisterKind("stx-etx", ctx => new DelimitedKind(ctx), DelimitedKind.ValidateSettings);
```

| start | end | 切帧规则 |
| --- | --- | --- |
| `02` | `03` | 起始到结束 |
| `02` | 空 | 本起始到下一起始之前 |
| 空 | `ffffffff` | 缓冲区开头到结束标记 |

交付的帧包含标记本身；起始标记之前的垃圾字节被静默丢弃并重新同步。

---

## 八、载荷编解码器

```csharp
public interface IPayloadCodec
{
    string CodecId { get; }
    PayloadMessage Decode(ReadOnlySpan<byte> frame);
    void Encode(PayloadMessage message, IBufferWriter<byte> writer);
}
```

| 要点 | 说明 |
| --- | --- |
| 分帧 vs 编解码 | 分帧器只切完整帧；codec 负责帧头剥离与语义解析 |
| 顺序 | 分帧 → **codec 解码** → 握手/心跳/响应/消息分发 |
| 解码失败 | 抛 `PayloadDecodeException`，记 `ProtocolFault` 并拆链，不吞掉 |
| 未配 codec | 业务层直接拿裸 `ReadOnlyMemory<byte>` |

`PayloadMessage` 刻意不做成泛型：`IPayloadCodec<T>` 会在 AOT 下引入泛型实例化问题。
需要强类型的实现在自己的 codec 内部完成。

`ITextPayloadCodec` 是可选扩展：把消息表示为纯文本，供调试直发与日志回显使用。

---

## 九、观测

### ISessionObserver

```csharp
public interface ISessionObserver
{
    void OnEvent(in SessionEvent e);
}
```

`SessionEvent` 字段：`Kind`、`Direction`、`SessionId`、`ChannelId`、`ConnectionId`、`Generation`、
`Epoch`、`Endpoint`、`Detail`、`Value`、`TimestampTicks`。

内置实现：`NullSessionObserver`（零开销）、`DelegateSessionObserver`（接 `Action`）、
`SessionMetrics`（计数与快照）。

关键事件：`SessionStarted`、`SessionStopped`、`StateChanged`、`Ready`、`HandshakeFailed`、
`HeartbeatTimeout`、`ProtocolFault`、`FrameDropped`、`ConnectionAccepted`、`ConnectionRejected`、
`ConnectionClosed`、`ConnectionReplaced`、`RetryScheduled`、`Faulted`、`CleanupTimeout`、`ObserverFault`。

观察者抛出的异常不影响运行，但会被记为 `ObserverFault`。

---

## 十、命令结果语义

| `CommandDisposition` | 含义 | 可否自动重试 |
| --- | --- | --- |
| `NotSent` | 确认整帧未写出（未 Ready、队列满、入队前取消） | 可以 |
| `SentOutcomeUnknown` | 已交给内核但无响应，或超时/断链/部分写出 | **不可以** |
| `Rejected` | 收到匹配的应用层否定应答 | 不可以 |
| `Executed` | 收到匹配的应用层接受应答 | 按业务需要读回确认 |
| `Canceled` | 调用方取消且确认未写出 | 可以 |
| `BackpressureRejected` | 写队列或在途表已满 | 可以（退避后） |

`CommandResult` 持有从内存池租用的响应缓冲，需 `Dispose` 归还。

---

## 十一、通用主机集成

```csharp
builder.Services.AddSession(
    catalog => catalog.RegisterKind("my-protocol", static ctx => new MyKind(ctx)),
    host => host.InitialSession = descriptor);

builder.Services.AddSessionObserver<MyObserver>();
```

`SessionHostOptions`：`InitialSession`、`StartupTimeout`、`ShutdownTimeout`。

`SessionHostedService` 只转发启动与停止，不复制状态机、不扫描程序集。
启动期配置非法会让主机启动失败，而不是带病运行。
