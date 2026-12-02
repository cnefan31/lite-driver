# API 说明

按使用顺序组织。所有类型在 `LiteDriver` 命名空间，配置类型在 `LiteDriver.Configuration`，协议接口在 `LiteDriver.Protocol`，观测在 `LiteDriver.Observability`。

---

## 一、构建

### LiteDriverBuilder

| 方法 | 说明 |
| --- | --- |
| `RegisterKind(string kindId, Func<ProtocolContext, IDeviceKind> factory)` | 注册设备种类。`kindId` 是配置键，不是 CLR 类型名。工厂须静态可分析 |
| `RegisterKind(..., KindSettingsValidator validator)` | 同上，附带该种类私有参数的校验器，把错误提前到配置校验阶段 |
| `UseLimits(DriverLimits)` | 设置资源上限 |
| `UseTransportFactory(ITransportFactory)` | 替换拨号实现（测试注入用） |
| `UseEndpointResolver(IEndpointResolver)` | 替换 DNS 解析 |
| `UseChaosPolicy(IChaosPolicy)` | **仅测试**：注入连接失败、accept 即断等故障 |
| `UseTimeProvider(TimeProvider)` | 注入时间源，测试可用 `FakeTimeProvider` 快进 |
| `UseObserver(IDriverObserver)` | 注入观测者 |
| `Build()` | 冻结注册表并返回驱动。之后不可再注册 |

注册表冻结是 AOT 的前提：所有 kind 实现必须在编译产物中静态可达，`Build()` 之后不再接受新键。

---

## 二、生命周期

### LiteDriver

> 命名空间 `LiteDriver` 与类 `LiteDriver` 同名。顶层语句直接写 `GetRequiredService<LiteDriver>()` 会报 `CS0118`，请用 `using Driver = LiteDriver.LiteDriver;` 别名或 `global::LiteDriver.LiteDriver` 限定。

| 成员 | 说明 |
| --- | --- |
| `State` | `Created / Starting / Running / Stopping / Stopped / Disposed` |
| `Revision` | 已提交配置版本号，从 0 起递增 |
| `StartAsync(DriverConfig, ct)` | 启动并应用初始配置。**不等待设备连上**，设备未上电也及时返回 |
| `ApplyAsync(DriverConfig, ct)` | 以事务方式替换完整配置 |
| `StopAsync(ct)` | 幂等停机，等待子任务退出 |
| `DisposeAsync()` | 停机并释放 |

`StartAsync` 与 `ApplyAsync` 返回 `ApplyResult`：

```csharp
public sealed record ApplyResult(
    long Revision, int Added, int Updated, int Removed, int Unchanged,
    IReadOnlyList<ApplyIssue> Issues);
```

`Issues` 为空即成功。失败时配置保持上一次成功的快照。

**为什么 `StartAsync` 不等待连接**：工业设备常常在系统启动时还没上电。若让启动阻塞到连上，整个宿主会被一个离线设备拖死。需要等链路时显式调用 `WaitUntilReadyAsync`。

---

## 三、设备操作

| 成员 | 说明 |
| --- | --- |
| `AddDeviceAsync(DeviceDescriptor, ct)` | 新增设备，已存在返回 `AlreadyExists` |
| `UpdateDeviceAsync(string, DeviceDescriptor, ct)` | 更新设备，不存在返回 `NotFound` |
| `RemoveDeviceAsync(string, ct)` | 删除设备，返回前完成取消、关闭与资源释放 |
| `AddListenerAsync(ListenerDescriptor, ct)` | 新增监听端点 |
| `RemoveListenerAsync(string, ct)` | 删除监听端点，返回前已停止接受新连接 |
| `GetDevice(string)` | 取设备句柄，不存在抛 `KeyNotFoundException` |
| `TryGetDevice(string, out DeviceHandle)` | 试取设备句柄 |
| `WaitUntilReadyAsync(string, TimeSpan, ct)` | 等待设备进入 `Ready`，超时抛 `TimeoutException` |
| `GetListenerPorts()` | 各监听端点实际绑定端口（`Port = 0` 时由系统分配） |
| `GetInboundSessions(string)` | 取某监听端点的入站会话句柄 |
| `GetListenerSessionCount(string)` | 当前入站会话数 |

所有增删改都是 `ApplyAsync` 的便捷包装，走同一套校验与事务。

---

## 四、DeviceHandle

| 成员 | 说明 |
| --- | --- |
| `IsValid` | 句柄是否仍指向存活设备 |
| `DeviceId` / `State` / `Generation` | 标识与状态 |
| `CurrentConnection` / `Epoch` | 当前物理连接标识；每次重连变化 |
| `ExchangeAsync(ReadOnlyMemory<byte>, TimeSpan?, ct)` | 发送请求并等待响应，**严格单在途** |
| `SendFrameAsync(ReadOnlyMemory<byte>, ct)` | 单向发送，等待写入 socket 完成 |

`ExchangeAsync` 返回 `CommandResult`，**必须 `using`**，响应缓冲从内存池租用：

```csharp
using var result = await handle.ExchangeAsync(payload, TimeSpan.FromSeconds(5));
if (result.Disposition == CommandDisposition.Executed)
{
    var bytes = result.Response;   // 仅在 using 作用域内有效
}
```

---

## 五、协议扩展

### IDeviceKind

```csharp
public interface IDeviceKind
{
    ISessionProtocol CreateProtocol(in ProtocolContext context);
}
```

`ProtocolContext` 提供 `TargetId`、`Direction`、`Limits`、`KindSettings`。**每次物理连接调用一次，必须返回全新实例。**

### ISessionProtocol

| 成员 | 说明 |
| --- | --- |
| `Decoder` | 分包器，必须每连接新建 |
| `Encoder` | 组帧器 |
| `Initializer` | 应用握手，`null` 表示无握手 |
| `Heartbeat` | 应用心跳，`null` 表示不做应用层探活 |
| `Response` | 响应判定策略 |

### ISessionInitializer

| 成员 | 说明 |
| --- | --- |
| `WriteHandshake(IBufferWriter<byte>)` | 写握手帧；零字节表示无需发送 |
| `Inspect(ReadOnlySpan<byte>)` | 返回 `Pending / Completed / Rejected` |
| `OnHandshakeCompleted()` | 握手成功后调用一次，可记录设备身份 |

### IHeartbeatPolicy

| 成员 | 说明 |
| --- | --- |
| `WriteProbe(long sequence, IBufferWriter<byte>)` | 构造探活帧 |
| `IsProbeResponse(ReadOnlySpan<byte>)` | 判定是否应答 |

### IResponsePolicy

| 成员 | 说明 |
| --- | --- |
| `IsResponse(ReadOnlySpan<byte>)` | 当前帧是否为在途请求的响应 |
| `Classify(ReadOnlySpan<byte>)` | 分类为 `Accepted` 或 `Rejected` |

默认实现 `NextFrameResponsePolicy`：有在途请求时把下一帧视为响应。**设备会主动推送时必须覆写 `IsResponse`。**

---

## 六、内置分包器

| 类型 | 说明 |
| --- | --- |
| `FixedLengthFrameDecoder` | 固定长度分包 |
| `LengthPrefixFrameDecoder` | 长度前缀分包，支持 1/2/4 字节、大小端、前缀是否含头 |
| `TerminatorFrameDecoder` | 终止符分包（如 `\r\n`） |
| `PassthroughFrameDecoder` | 每次读取即一帧，仅用于设备侧本就分界的场景 |
| `DelimitedFrameDecoder` | **起始/结束标记分帧**，两者独立可配且至少配一个，支持多字节标记 |

对应编码器：`LengthPrefixFrameEncoder`、`TerminatorFrameEncoder`、`PassthroughFrameEncoder`、`DelimitedFrameEncoder`。

### 载荷编解码器（IPayloadCodec）

分帧只管切出完整帧。**帧内载荷如何翻译成业务消息**由 `IPayloadCodec` 负责。

```csharp
public interface IPayloadCodec
{
    string CodecId { get; }
    PayloadMessage Decode(ReadOnlySpan<byte> frame);
    void Encode(PayloadMessage message, IBufferWriter<byte> writer);
}
```

**注册**（启动期，工厂须静态可分析）：

```csharp
var driver = new LiteDriverBuilder()
    .RegisterKind("my-protocol", static ctx => new MyKind(ctx))
    .RegisterCodec("my-codec", static ctx => new MyCodec(ctx))
    .Build();
```

**配置**（只写键名，不写类型名）：

```json
{
  "deviceId": "press-01",
  "kindId": "my-protocol",
  "codecId": "my-codec",
  "codecSettings": { "stripPrefix": 2 }
}
```

**取消息**：

```csharp
using var result = await handle.ExchangeAsync(payload, timeout);
if (result.Message.HasValue)
{
    var msg = result.Message.As<MyMessage>();   // 类型不符抛 InvalidCastException
}

// 入站
using var frame = await session.ReceiveAsync(ct);
if (frame.Message.HasValue)
{
    var msg = frame.Message.As<MyMessage>();
}
```

### PayloadMessage

刻意**不是泛型**。`IPayloadCodec<TMessage>` 会在 AOT 下引入泛型实例化与虚分发问题，而配置驱动本身是运行期按字符串键选择。需要强类型的实现在自己的 codec 内部完成。

| 成员 | 说明 |
| --- | --- |
| `MessageType` | 业务消息类型名，仅用于观测与路由判断 |
| `HasValue` | 是否有实际消息对象 |
| `As<T>()` | 取强类型消息，类型不符抛异常，不静默兜底 |
| `PayloadMessage.From<T>(value)` | 构造消息（供 codec 使用） |
| `PayloadMessage.Empty(type)` | 空消息：该帧不进业务层，但仍算解码成功 |

### 解码失败的处理

`Decode` 抛 `PayloadDecodeException` 或任意异常 → 记 `ProtocolFault` 事件 → **拆除当前链路**，不吞掉。

握手帧与心跳帧**不经 codec**：它们在协议语义上早于业务载荷，让 codec 理解握手帧会把协议耦合进业务层。

### AOT 前提

「配置动态加载编解码器」在 NativeAOT 下的唯一可行形态是**配置里填注册表键**：

| 允许 | 禁止 |
| --- | --- |
| `codecId` 字符串 → 启动期注册的工厂委托 | `Type.GetType("MyCodec")` |
| 工厂 `static ctx => new MyCodec(ctx)` | `Activator.CreateInstance(Type)` |
| | `Assembly.LoadFile` / `Reflection.Emit` |

`codecId` 未注册会在**配置校验阶段**被拒（`codec_unknown`），不会拖到首次收包才失败。

### 起始/结束标记分帧（DelimitedFrameDecoder）

适用于「每帧以固定字节开始、以固定字节结束」的协议，标记用十六进制配置。

```csharp
// 直接构造：起始 0x02，结束 0x03
var decoder = new DelimitedFrameDecoder([0x02], [0x03], maxFrameSize);

// 多字节标记：结束为 0x03 0xFF
var decoder2 = new DelimitedFrameDecoder([0x02], [0x03, 0xFF], maxFrameSize);

// 只有结束标记（例如以 FF FF FF FF 结尾）
var decoder3 = new DelimitedFrameDecoder([], [0xFF, 0xFF, 0xFF, 0xFF], maxFrameSize);
```

三种形态的行为：

| 配置 | 切帧规则 |
| --- | --- |
| 起始 + 结束 | 从起始标记到最近的结束标记 |
| 仅起始标记 | 本起始标记到**下一个**起始标记之前 |
| 仅结束标记 | 缓冲区开头到最近结束标记（之前全部算一帧） |

**交付的帧包含起始与结束标记本身**。起始标记之前的无关字节会被静默丢弃并重新同步。

> **仅配结束标记的固有约束**：没有起始标记就无法判断帧从哪里开始，因此上一个结束标记之后到本结束标记之前的全部字节都会被当作一帧内容。断线重连后残留的半截数据会并入下一帧。若协议无法保证这一点，请同时配置起始标记。

#### 十六进制工具

`HexMarker.TryParse` 支持 `"02"`、`"03ff"`、`"0x02,0x03"`、`"FF FF"` 等写法；空字符串表示未配置。标记上限 16 字节。

解码器返回 `FrameDecodeResult`：`NeedMore` / `Frame` / `Fatal`。`Fatal` 表示字节流已不可信，库会关闭当前连接，不尝试继续猜边界。

**载荷视窗语义**：`Decode` 返回的 `frame` 是输入缓冲的一段视窗，仅在本次调用期间有效。需要跨调用保存时必须复制。

---

## 七、观测

### IDriverObserver

```csharp
void OnEvent(in DriverEvent e);
```

`DriverEvent` 字段：`Kind`、`Direction`、`DeviceId`、`ListenerId`、`ConnectionId`、`Generation`、`Epoch`、`Endpoint`、`Detail`、`Value`、`TimestampTicks`。

观察者抛异常不影响驱动运行。

现成实现：`NullDriverObserver`（零开销）、`DelegateDriverObserver`、`DriverMetrics`（计数器 + `Snapshot()`）。

### 关键事件

| Kind | 何时 |
| --- | --- |
| `Ready` | 握手完成、链路可用 |
| `StateChanged` | 链路状态迁移 |
| `RetryScheduled` | 安排一次重连退避 |
| `HeartbeatTimeout` | 应用心跳判死 |
| `PendingAbandoned` | 在途请求因拆链被放弃（返回 `SentOutcomeUnknown`） |
| `StaleEpochDropped` | 旧 epoch 的帧被丢弃 |
| `SendBackpressure` | 写队列满 |
| `ConfigApplied` / `ConfigRolledBack` | 配置事务结果 |
| `CleanupTimeout` | 停机等待子任务超时 |

---

## 八、配置类型

| 类型 | 关键字段 |
| --- | --- |
| `DriverConfig` | `Devices[]`、`Listeners[]`、`Channels[]` |
| `DeviceDescriptor` | `DeviceId`、`KindId`、`Endpoints[]`、`Retry`、`Heartbeat`、`Handshake`、`KindSettings` |
| `EndpointDescriptor` | `Host`、`Port`、`EndpointId`、`SettleMs` |
| `ListenerDescriptor` | `ListenerId`、`KindId`、`Host`、`Port`、`Backlog`、`SessionMode`、`MaxSessions`、`Handshake`、`Heartbeat`、`KindSettings` |
| `ChannelDescriptor` | `ChannelId`、`KindId`、`CodecId`、`KindSettings`、`CodecSettings`、`Sender`、`Receiver` |
| `ChannelSenderOptions` | `Endpoints[]`、`Retry`、`Heartbeat`、`Handshake`，可选覆盖 `KindId`/`CodecId`/`KindSettings`/`CodecSettings` |
| `ChannelReceiverOptions` | `Host`、`Port`、`Backlog`、`SessionMode`、`MaxSessions`、`Heartbeat`、`Handshake`，可选覆盖同上 |

> `SessionMode` 默认 `Replace`：同一监听端点只保留一个活动连接，新连接进来会立刻替换旧连接（旧会话以 `SessionEndReason.Replaced` 结束，并发出 `SessionReplaced` 事件）。需要多设备并存时显式设为 `Multi`。
| `RetryOptions` | `InitialMs`、`MaxMs`、`Jitter`、`ConnectTimeoutMs`、`EndpointCooldownMs` |
| `HeartbeatOptions` | `Enabled`、`IntervalMs`、`Misses`、`SilentMs`、`ResponseTimeoutMs` |
| `HandshakeOptions` | `TimeoutMs` |
| `DriverLimits` | `MaxFrameSize`、`ReadBufferSize`、`MaxWriteQueue`、`MaxSessionsPerListener`、`MaxTotalSessions`、`StopTimeout`、`FrameCacheTimeout`、`MaxPushQueue` |

`KindSettings` 是 `JsonElement`，由该 kind 按固定键校验，不是任意对象图，也不是运行时类型发现入口。

### JSON 读取

```csharp
var config = JsonSerializer.Deserialize(json, LiteDriverJsonContext.Default.DriverConfig);
```

核心只提供源码生成上下文。反射式重载在 AOT 下不可用，库不提供。

---

## 九、入站会话

设备主动连入时，应用通过句柄读取上报帧：

```csharp
foreach (var session in driver.GetInboundSessions("gateway-01"))
{
    using var frame = await session.ReceiveAsync(ct);
    if (frame is null) break;              // 会话结束
    await session.SendFrameAsync(reply, ct);
}
```

入站会话只投递帧，不自动应答——如何回应由业务决定。

---

## 十、双通道（Channels）

现场常见拓扑：一台设备开两条连接，一条只收命令、一条只上报数据。用 `Channels` 描述这种配对，
比手工写一个 `DeviceDescriptor` 加一个 `ListenerDescriptor` 更直接。

```csharp
await driver.StartAsync(new DriverConfig
{
    Channels =
    [
        new ChannelDescriptor
        {
            ChannelId = "plc-1",      // 展开后同时是 DeviceId 与 ListenerId
            KindId = "modbus-like",   // 两侧共用协议
            CodecId = "text",         // 两侧共用编解码器
            Sender = new ChannelSenderOptions
            {
                Endpoints = [new EndpointDescriptor { Host = "192.168.1.10", Port = 502 }]
            },
            Receiver = new ChannelReceiverOptions { Host = "0.0.0.0", Port = 0 }
        }
    ]
});

var ch = driver.GetChannel("plc-1");

// 发送侧：编码 + 分帧 + 写出
await ch.SendMessageAsync(PayloadMessage.From(new TextMessage("setpoint=42")));

// 接收侧：分帧 + 解码
using var frame = await ch.ReceiveAsync(TimeSpan.FromSeconds(10));
if (frame?.Message.HasValue == true)
{
    var msg = frame.Message.As<TextMessage>();
}
```

### 展开规则

`Channels` 是**书写层的便捷写法**，不是新的运行模型：应用配置时每项展开成一条
`DeviceDescriptor`（`DeviceId = ChannelId`）与一条 `ListenerDescriptor`（`ListenerId = ChannelId`），
随后走与显式配置**完全相同**的校验、冻结、事务与资源管理路径。

| 规则 | 说明 |
| --- | --- |
| 共存 | `Devices` / `Listeners` / `Channels` 三者可同时使用，展开结果合并后统一校验 |
| 单侧 | `Sender` 或 `Receiver` 为 `null` 表示该侧不存在；两者都空则报 `channel_no_side` |
| 覆盖 | 侧级 `KindId`/`CodecId`/`KindSettings`/`CodecSettings` 非 `null` 即覆盖通道级值 |
| 禁用 codec | 侧级 `CodecId = ""`（空字符串）表示该侧**显式不用** codec；`null` 表示继承通道级 |
| 唯一性 | `ChannelId` 与显式 `DeviceId` 或 `ListenerId` 冲突时报 `device_duplicate` / `listener_duplicate` |
| 校验不绕过 | 展开后的 kind/codec/settings 仍走原有校验，未知键照旧拒绝 |

### ChannelHandle

句柄本身**不持有资源、不做缓存**：每次调用都按 `ChannelId` 查当前代的链路，
因此配置热更新、断线重连、入站会话替换后句柄自动指向新链路，不需要重新获取。

| 成员 | 语义 |
| --- | --- |
| `IsValid` | 驱动是否仍持有该通道的任一侧 |
| `HasSender` / `HasReceiver` | 该侧是否存在 |
| `SenderState` / `SenderEpoch` | 发送侧链路状态与连接代 |
| `ReceiverPort` / `ReceiverSessionCount` | 接收侧实际端口与当前会话数 |
| `IsReady` | 有发送侧时需 `Ready`；有接收侧时需至少一个会话 |
| `SendFrameAsync` | 发送侧写一帧原始载荷（不经 codec） |
| `SendMessageAsync` | 发送侧写一条业务消息（先 codec 编码）；返回 `SendResult`，不抛异常 |
| `ExchangeAsync` | 发送侧单在途请求-响应（原始载荷） |
| `ExchangeMessageAsync` | 发送侧单在途请求-响应（业务消息，收发均过 codec） |
| `ReceiveAsync` | 接收侧取下一帧；`timeout` 用于等待首个会话出现，超时返回 `null` |
| `ReplyFrameAsync` / `ReplyMessageAsync` | 向接收侧**所有**活动会话回写，返回成功写出的会话数 |
| `WaitUntilSenderReadyAsync` | 等待发送侧进入 `Ready` |

- 只配置接收侧时调用 `SendFrameAsync` 等发送 API 抛 `InvalidOperationException`（缺发送侧是编程错误，不静默失败）
- `SendMessageAsync` / `ReplyMessageAsync` 用返回值表达失败，因为批量下发需要逐条判定
- 未配置 codec 时 `SendMessageAsync` 返回 `ErrorCode = "no-codec"`，`ExchangeMessageAsync` 返回 `Disposition = NotSent`
- `PushFrame.Session` 给出该帧所属会话，便于在同一会话上回写

### 与编解码器、分帧器的关系

双通道**不改变**协议层语义：分帧器、`IDeviceKind`、`IPayloadCodec` 全部沿用单通道的注册与配置方式。
两侧可以共用同一份 `KindId`/`CodecId`（推荐），也可以各自覆盖 —— 例如下发用二进制 codec、
上报用文本 codec，只需在 `Sender` / `Receiver` 上分别指定。

### 获取通道标识

```csharp
IReadOnlyList<string> ids = driver.GetChannelIds();   // 仅 Channels 声明的条目
```

只返回用 `Channels` 声明的条目。手工让一个设备与一个监听共用同一 id 不会算作通道，
因为它没有「同属一台设备的两条链路」这层语义，`GetChannelIds` 不会把它列出来。
