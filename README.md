# LiteDriver

面向工业 SOCKET 设备的轻量 TCP 连接管理库。核心零 NuGet 依赖，支持 .NET 通用主机与 NativeAOT。

[![NuGet](https://img.shields.io/nuget/v/LiteDriver.svg)](https://www.nuget.org/packages/LiteDriver)
[![License](https://img.shields.io/badge/license-MIT-blue.svg)](./LICENSE)

## 它解决什么问题

工业现场的 TCP 长连接，难点通常不是「怎样 `ConnectAsync`」，而是这些：

| 现场问题 | LiteDriver 的处理 |
| --- | --- |
| 设备断电、拔网线、进程僵死，`Socket.Connected` 仍为 true | 不用 `Connected` 判活；`Ready` 必须晚于 TCP 建连、应用握手、身份确认 |
| 断线后旧回调、旧半包、旧响应串进新连接 | 四层标识 `Generation / Epoch / ConnectionId / RequestId` 逐层隔离 |
| 设备重启后同一请求收到上一次的响应 | 每个物理连接独立 decoder、缓冲区与在途表，跨 epoch 一律丢弃 |
| 写命令超时后不知道设备到底执行了没 | 只返回 `SentOutcomeUnknown`，**绝不自动重放** |
| 设备帧没有 requestId | 强制单在途串行，不做不可靠的并发关联 |
| 配置热更新改错一个字段导致整片设备掉线 | 单写者事务：校验 → 冻结 → 预绑定 → 原子提交 → 停旧代，失败保持旧快照 |
| 裁剪后 AOT 发布成功但运行时缺类型 | 启动期冻结的显式工厂注册表，禁止反射与运行时代码生成 |

## 安装

```bash
dotnet add package LiteDriver
dotnet add package LiteDriver.Hosting   # 需要通用主机集成时
```

目标框架为 `net10.0`（单目标，不提供 `net8.0` 资产）。

### 依赖声明

| 包 | 依赖 |
| --- | --- |
| `LiteDriver` | **无**（零 NuGet 依赖，仅 BCL） |
| `LiteDriver.Hosting` | `Microsoft.Extensions.Hosting.Abstractions`、`Microsoft.Extensions.DependencyInjection.Abstractions` |

Hosting 包**只引用抽象包**，不引入任何运行时实现（不含 `Microsoft.Extensions.Hosting` 本体、不含 DI 容器实现、不含日志实现）。宿主自己决定用哪套实现。

刻意不引用 `Microsoft.Extensions.Options`：本包不使用 `IOptions`，选项以 `LiteDriverHostOptions` POCO 显式传递。

## 最小示例

```csharp
using LiteDriver;
using LiteDriver.Configuration;
using LiteDriver.Protocol;

// 1. 注册设备种类：kindId 是配置里的稳定字符串键，不是 CLR 类型名
var driver = new LiteDriverBuilder()
    .RegisterKind("my-protocol", static ctx => new MyDeviceKind(ctx))
    .Build();

// 2. 启动并应用初始配置（不等待设备连上）
await driver.StartAsync(new DriverConfig
{
    Devices =
    [
        new DeviceDescriptor
        {
            DeviceId = "press-01",
            KindId = "my-protocol",
            Endpoints = [ new EndpointDescriptor { Host = "192.168.1.10", Port = 502 } ]
        }
    ]
});

// 3. 等链路可用后发一条命令
await driver.WaitUntilReadyAsync("press-01", TimeSpan.FromSeconds(10));
using var result = await driver.GetDevice("press-01")
    .ExchangeAsync(requestBytes, TimeSpan.FromSeconds(5));

switch (result.Disposition)
{
    case CommandDisposition.Executed:
        // 设备已接受
        break;
    case CommandDisposition.SentOutcomeUnknown:
        // 发出去了但结果未知：不要自动重放，先读回状态对账
        break;
}
```

## 通用主机集成

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddLiteDriver(
    kinds => kinds.RegisterKind("my-protocol", static ctx => new MyDeviceKind(ctx)),
    host  => host.InitialConfig = MyConfig.Load());

using var host = builder.Build();
await host.RunAsync();
```

`LiteDriverHostedService` 只转发启动与停止，不复制状态机、不扫描程序集。启动期配置非法会让主机启动失败，而不是带病运行。

> **注意命名歧义**：命名空间 `LiteDriver` 与类 `LiteDriver` 同名。在**顶层语句**里写 `GetRequiredService<LiteDriver>()` 会被解析成命名空间并报 `CS0118`。
> 两种规避写法（任选其一）：
>
> ```csharp
> // 1) 类型别名，最简洁
> using Driver = LiteDriver.LiteDriver;
> var driver = host.Services.GetRequiredService<Driver>();
>
> // 2) 全局限定符
> var driver = host.Services.GetRequiredService<global::LiteDriver.LiteDriver>();
> ```
>
> 若把代码写在 `namespace LiteDriver.SampleHost { ... }` 这类块内，则不受影响。

## 实现一个设备种类

只需实现两个接口。`CreateProtocol` 在**每次物理连接**时被调用，必须返回全新实例。

```csharp
public sealed class MyDeviceKind : IDeviceKind
{
    private readonly int _maxFrameSize;
    public MyDeviceKind(in ProtocolContext ctx) => _maxFrameSize = ctx.Limits.MaxFrameSize;

    public ISessionProtocol CreateProtocol(in ProtocolContext ctx) => new MyProtocol(_maxFrameSize);
}

public sealed class MyProtocol : ISessionProtocol
{
    public MyProtocol(int maxFrameSize) =>
        Decoder = new LengthPrefixFrameDecoder(2, bigEndian: true, lengthIncludesHeader: false, maxFrameSize);

    public IFrameDecoder Decoder { get; }                                   // 每条连接新建
    public IFrameEncoder Encoder { get; } = new LengthPrefixFrameEncoder(2, true, false);
    public ISessionInitializer? Initializer => null;                        // 需要握手时提供
    public IHeartbeatPolicy? Heartbeat => null;                             // 需要应用心跳时提供
    public IResponsePolicy Response { get; } = new NextFrameResponsePolicy();
}
```

内置四种分包器：`FixedLengthFrameDecoder`、`LengthPrefixFrameDecoder`、`TerminatorFrameDecoder`、`DelimitedFrameDecoder`，另有 `PassthroughFrameDecoder`。

### 分帧之后：载荷编解码器

分帧负责切出完整帧；**帧内载荷 → 业务消息**由 `IPayloadCodec` 负责，可插拔且在 AOT 下不打折。

```csharp
// 1) 启动期注册（工厂静态可分析）
var driver = new LiteDriverBuilder()
    .RegisterKind("my-protocol", static ctx => new MyKind(ctx))
    .RegisterCodec("my-codec", static ctx => new MyCodec(ctx))
    .Build();

// 2) 配置里只写键名
// { "deviceId": "d1", "kindId": "my-protocol", "codecId": "my-codec" }

// 3) 取强类型消息
using var result = await handle.ExchangeAsync(payload, timeout);
if (result.Message.HasValue)
{
    var msg = result.Message.As<MyMessage>();
}
```

| 要点 | 说明 |
| --- | --- |
| 分帧 vs 编解码 | 分帧器只切完整帧；codec 负责帧头剥离与语义解析 |
| 顺序 | 分帧 → **codec 解码** → 握手/心跳/响应/推送分流 |
| 握手与心跳 | 不经 codec，按原始帧判定，避免协议耦合进业务层 |
| 解码失败 | 记 `ProtocolFault` 并拆链，不吞掉 |
| 未配 codec | 行为不变，业务层直接拿裸 `ReadOnlyMemory<byte>` |

> **AOT 前提**：`codecId` 是启动期注册表的键，**不是 CLR 类型名**。NativeAOT 禁止按名字加载类型，所以「配置驱动」只能表现为「配置填键 + 静态工厂」。未注册的 `codecId` 在配置校验阶段即被拒（`codec_unknown`）。

### 起始/结束标记协议

若设备帧「以固定字节开始、以固定字节结束」，直接用 `DelimitedKind`，标记用十六进制配置，两种方式任选：

```csharp
// 注册时固定：start=0x02, end=0x03
builder.RegisterKind("stx-etx", DelimitedKind.CreateFactory("02", "03"), DelimitedKind.ValidateSettings);

// 或交给配置文件：kindSettings = { "start": "02", "end": "03" }
builder.RegisterKind("stx-etx", ctx => new DelimitedKind(ctx), DelimitedKind.ValidateSettings);
```

起始与结束标记**至少配一个**，都支持多字节（如 `"03ff"`）与 `"0x02,0x03"` 这类写法：

| start | end | 切帧规则 |
| --- | --- | --- |
| `02` | `03` | 起始到结束 |
| `02` | 空 | 本起始到下一起始之前 |
| 空 | `ffffffff` | 缓冲区开头到结束标记 |

交付的帧**包含标记本身**；起始标记之前的垃圾字节会被静默丢弃并重新同步。

## 双通道：一台设备收发各一条连接

现场常见拓扑是设备开两条连接：一条只收命令、一条只上报。用 `Channels` 声明这种配对，
比手工写一个设备加一个监听更直接：

```csharp
await driver.StartAsync(new DriverConfig
{
    Channels =
    [
        new ChannelDescriptor
        {
            ChannelId = "plc-1",        // 展开后同时是 DeviceId 与 ListenerId
            KindId = "modbus-like",     // 两侧共用协议
            CodecId = "text",           // 两侧共用编解码器
            Sender = new ChannelSenderOptions            // 主动拨号：下发
            {
                Endpoints = [new EndpointDescriptor { Host = "192.168.1.10", Port = 502 }]
            },
            Receiver = new ChannelReceiverOptions { Port = 0 }   // 监听接入：上报
        }
    ]
});

var ch = driver.GetChannel("plc-1");

await ch.SendMessageAsync(PayloadMessage.From(new TextMessage("setpoint=42")));

using var frame = await ch.ReceiveAsync(TimeSpan.FromSeconds(10));
if (frame?.Message.HasValue == true)
{
    var reading = frame.Message.As<TextMessage>();
}
```

`Channels` 是书写层的便捷写法，不引入新的运行模型：每项展开成一条 `DeviceDescriptor` 与一条
`ListenerDescriptor`（id 都等于 `ChannelId`），随后走与显式配置完全相同的校验、冻结与事务路径。

| 要点 | 说明 |
| --- | --- |
| 共存 | `Devices` / `Listeners` / `Channels` 可混用；展开结果合并后统一校验 |
| 单侧 | `Sender` 或 `Receiver` 留 `null` 即该侧不存在 |
| 覆盖 | 侧级 `KindId`/`CodecId`/`KindSettings`/`CodecSettings` 非 `null` 即覆盖通道级 |
| 禁用 codec | 侧级 `CodecId = ""` 表示该侧显式不用 codec；`null` 表示继承 |
| 句柄 | `ChannelHandle` 不缓存资源，热更新与会话替换后自动指向新链路 |
| 协议不变 | 分帧器、`IDeviceKind`、`IPayloadCodec` 沿用单通道的全部注册与配置方式 |

细节见 [docs/API.md 第十节](./docs/API.md#十双通道channels)。

## 命令结果语义

| Disposition | 含义 | 可否自动重试 |
| --- | --- | --- |
| `NotSent` | 确认整帧未写出（未 Ready、队列满、入队前取消） | 可以 |
| `SentOutcomeUnknown` | 已交给内核但无响应，或超时/断链/部分写出 | **不可以** |
| `Rejected` | 收到匹配的应用层否定应答 | 不可以 |
| `Executed` | 收到匹配的应用层接受应答 | 按业务需要读回确认 |
| `Canceled` | 调用方取消且确认未写出 | 可以 |
| `BackpressureRejected` | 写队列或在途表已满 | 可以（退避后） |

## 关键不变量

- 一个 socket 任意时刻只有一个写循环，完整帧写完才释放写锁
- 一个 socket 任意时刻只有一个读泵，decoder 不跨连接复用
- 所有回调携带 epoch，旧 epoch 一律丢弃
- 写队列、在途表、读缓冲、帧长、会话数全部有上限
- 主动 Stop 产生的关闭不触发重连
- 心跳开启但协议未提供心跳实现时，显式报 `heartbeat-unsupported-by-kind`，不静默当作已启用

## 文档

- [架构设计与审阅稿](./docs/lite-driver-architecture-review.html)（单文件 HTML，断网可开）
- [API 说明](./docs/API.md)
- [配置参数与调优](./docs/CONFIGURATION.md)
- [发布流程](./docs/PUBLISHING.md)

## 示例

- [samples/LiteDriver.ChannelSample](./samples/LiteDriver.ChannelSample) —— **双通道示例**：一台设备两条连接，一条下发命令、一条上报数据，收发走同一个 `ChannelHandle`
- [samples/LiteDriver.SampleHost](./samples/LiteDriver.SampleHost) —— 通用主机 + 本地模拟设备，演示建连、交换、断链重连、运行期增删改与优雅停机
- [samples/LiteDriver.TestBench](./samples/LiteDriver.TestBench) —— **可视化测试台**：同屏运行客户端驱动与服务端驱动，两者互连做连通测试，可切换协议快速验证自定义帧格式
- [samples/LiteDriver.Orchestration.Sample](./samples/LiteDriver.Orchestration.Sample) —— **功能编排**宿主样例：拖拽编排客户端/服务端/协议并热应用

### 可视化功能编排

独立库 `LiteDriver.Orchestration`（基于 [NanoServer](https://www.nuget.org/packages/NanoServer)），依赖 `LiteDriver` 与 `LiteDriver.Hosting`：

```bash
dotnet run --project samples/LiteDriver.Orchestration.Sample -- --port 8099
# 打开 http://127.0.0.1:8099/
```

在页面上拖拽「协议 / 客户端 / 服务端」节点、连线、改参数，点「保存并应用」即热生效，**后端无需重启**。

- **每个节点独立**：各自带输入/输出，承接上游、向下游输出；连线只表达数据流，不表达绑定
- **设备双向**：`out` 输出设备上报，`tx` 接收上游消息并写入 socket；页面支持「调试直发」
- **协议与编解码器是设备节点自身属性**：每个客户端/服务端独立维护自己的协议，互不影响
- 端口由**类型契约**约束：`IMessage` 不能接只收 `IFrame` 的端口
- 校验失败会定位到具体节点并标红；非法连线在拖拽时就被拒绝
- 应用返回新增/更新/删除/未变 计数；失败保留上一次成功的配置
- `Port=0` 时自动把系统分配的实际端口回写进图，避免端口漂移

七种功能节点：客户端、服务端、解码器、编码器、变换、处理器、出口；另有 `placeholder` 占位代理节点，只作布局与端口转发，不参与运行。扩展只需实现 `INodeType` 并注册。

### 可视化测试台

```bash
dotnet run --project samples/LiteDriver.TestBench -- --port 8099
# 打开 http://127.0.0.1:8099/
```

页面同时配置一个**客户端驱动**（主动拨号）与一个**服务端驱动**（监听接入），点一次按钮就能：

- 验证出站与入站两种模式是否都工作
- 逐项查看 5 条连通断言（含"裸 socket 直连服务端"这种绕开客户端驱动的独立验证）
- 切换内置协议或新增自己的协议，立即复验帧格式

内置四种协议：长度前缀、终止符（含握手与心跳）、固定长度、Modbus 风格（带事务 ID）。新增自定义协议只需在 `Protocols/ProtocolCatalog.cs` 加一项，前端下拉自动出现。

## 目标与非目标

**做**：TCP 明文长连接管理、断线重连、运行时增改删、可插拔帧编解码、显式命令结果、通用主机集成、NativeAOT。

**不做**：具体 PLC 协议（Modbus/S7/MC/FINS/SECS）、TLS/串口/UDP/WebSocket/RPC、运行时装插件、磁盘持久化命令队列、自动重放写命令。

## 许可

MIT
