# LiteDriver

面向工业 SOCKET 设备的轻量 TCP 连接管理库。核心零 NuGet 依赖，支持 .NET 通用主机与 NativeAOT。

[![NuGet](https://img.shields.io/nuget/v/LiteDriver.svg)](https://www.nuget.org/packages/LiteDriver)
[![License](https://img.shields.io/badge/license-MIT-blue.svg)](./LICENSE)

## 它解决什么问题

工业现场的 TCP 长连接，难点通常不是「怎样 `ConnectAsync`」，而是这些：

| 现场问题 | 本库的处理 |
| --- | --- |
| 设备断电、拔网线、进程僵死，`Socket.Connected` 仍为 true | 不用 `Connected` 判活；`Ready` 必须晚于 TCP 建连、应用握手、身份确认 |
| 断线后旧回调、旧半包、旧响应串进新连接 | 四层标识 `Generation / Epoch / ConnectionId / RequestId` 逐层隔离 |
| 设备重启后同一请求收到上一次的响应 | 每个物理连接独立 decoder、缓冲区与在途表，跨 epoch 一律丢弃 |
| 写命令超时后不知道设备到底执行了没 | 只返回 `SentOutcomeUnknown`，**绝不自动重放** |
| 设备帧没有 requestId | 强制单在途串行，不做不可靠的并发关联 |
| 一台设备开两条连接分别收发时，代码到处判断谁是谁 | 一个 `Session` 封装一台设备的全部连接，业务只对它收发 |
| 某台设备出问题牵连其它设备 | Session 之间无共享状态、无全局仲裁，互不影响 |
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

刻意不引用 `Microsoft.Extensions.Options`：本包不使用 `IOptions`，选项以 `SessionHostOptions` POCO 显式传递。

## 最小示例

```csharp
using LiteDriver;
using LiteDriver.Configuration;
using LiteDriver.Protocol;

// 1) 注册协议种类与编解码器（静态工厂：AOT 下全部实现编译期可达）
var catalog = new SessionCatalog()
    .RegisterKind("my-protocol", static ctx => new MyProtocolKind(ctx))
    .RegisterCodec("my-codec", static ctx => new MyCodec(ctx))
    // 2) 收到的消息交给这个委托
    .OnMessage(async (message, ct) =>
    {
        var msg = message.Message.As<MyMessage>();
        await message.Reply.SendMessageAsync(PayloadMessage.From(new MyAck(msg.Id)), ct);
    });

// 3) 一个 Session 对应一台设备
await using var session = catalog.Build();

await session.StartAsync(new SessionDescriptor
{
    SessionId = "device-01",
    KindId = "my-protocol",
    CodecId = "my-codec",
    Channels =
    [
        // 下发通道：本端主动拨号
        new ChannelDescriptor
        {
            ChannelId = "cmd",
            Direction = ChannelDirection.Client,
            Endpoints = [new EndpointDescriptor { Host = "10.0.0.5", Port = 502 }]
        },
        // 上报通道：本端监听，由设备连入
        new ChannelDescriptor
        {
            ChannelId = "report",
            Direction = ChannelDirection.Server,
            Port = 0
        }
    ],
    DefaultWriteChannelId = "cmd"
});

// 4) 发送：默认走 cmd 通道
await session.SendMessageAsync(PayloadMessage.From(new MyCommand(42)));

// 5) 交换：严格单在途，断链只返回 SentOutcomeUnknown，绝不自动重放
using var result = await session.ExchangeAsync(payload, TimeSpan.FromSeconds(5));
```

## 通用主机集成

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddSession(
    catalog => catalog.RegisterKind("my-protocol", static ctx => new MyProtocolKind(ctx)),
    host => host.InitialSession = MySessionConfig.Load());

using var host = builder.Build();
await host.RunAsync();
```

`SessionHostedService` 只转发启动与停止，不复制状态机、不扫描程序集。启动期配置非法会让主机启动失败，而不是带病运行。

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
var catalog = new SessionCatalog()
    .RegisterKind("my-protocol", static ctx => new MyKind(ctx))
    .RegisterCodec("my-codec", static ctx => new MyCodec(ctx));

await using var session = catalog.Build();

// 2) 配置里只写键名
// { "sessionId": "d1", "kindId": "my-protocol", "codecId": "my-codec", "channels": [...] }

// 3) 取强类型消息
using var result = await session.ExchangeAsync(payload, timeout);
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
catalog.RegisterKind("stx-etx", DelimitedKind.CreateFactory("02", "03"), DelimitedKind.ValidateSettings);

// 或交给配置文件：kindSettings = { "start": "02", "end": "03" }
catalog.RegisterKind("stx-etx", ctx => new DelimitedKind(ctx), DelimitedKind.ValidateSettings);
```

起始与结束标记**至少配一个**，都支持多字节（如 `"03ff"`）与 `"0x02,0x03"` 这类写法：

| start | end | 切帧规则 |
| --- | --- | --- |
| `02` | `03` | 起始到结束 |
| `02` | 空 | 本起始到下一起始之前 |
| 空 | `ffffffff` | 缓冲区开头到结束标记 |

交付的帧**包含标记本身**；起始标记之前的垃圾字节会被静默丢弃并重新同步。

## 多通道：一个 Session 内的多条连接

现场常见拓扑是设备开两条连接：一条只收命令、一条只上报。在 Session 模型里这不是特殊形态，
只是 `Channels` 数组里有两条方向不同的通道——**连接始终封装在 Session 内部**：

```csharp
await session.StartAsync(new SessionDescriptor
{
    SessionId = "plc-1",
    KindId = "modbus-like",
    CodecId = "text",
    Channels =
    [
        new ChannelDescriptor                      // 主动拨号：下发
        {
            ChannelId = "cmd",
            Direction = ChannelDirection.Client,
            Endpoints = [new EndpointDescriptor { Host = "192.168.1.10", Port = 502 }]
        },
        new ChannelDescriptor                      // 监听接入：上报
        {
            ChannelId = "report",
            Direction = ChannelDirection.Server,
            Port = 0
        }
    ],
    DefaultWriteChannelId = "cmd"
});

// 发送走默认写通道，不必每次指定
await session.SendMessageAsync(PayloadMessage.From(new TextMessage("setpoint=42")));

// 收到的上报由 OnMessage 回调送达（ChannelId 区分来源）。
// 注意：配置了 OnMessage 后不能再调 ReceiveAsync / GetInboundSessions——
// 两者争抢同一队列会静默丢消息，库会直接抛异常。

// 收到的上报由 OnMessage 回调送达，可用 ChannelId 区分来源
// await session.SendMessageAsync("report", msg, ct) 可显式指定通道
```

| 要点 | 说明 |
| --- | --- |
| 通道数 | 任意条；单条、双条、多条都可，方向自由组合 |
| 方向 | `Client` 本端拨号（可写、可交换）；`Server` 本端监听（收上报、可回写） |
| 默认写通道 | `DefaultWriteChannelId` 指定；留空自动取第一条 `Client` 通道 |
| 协议归属 | 帧解析器与编解码器属于 Session，全部通道共用 |
| 连接维护 | 建连、重连、监听、接受、拆链全部由 Session 自己做 |
| 独立性 | 无全局表、无跨会话端口仲裁；端口冲突由 OS bind 直接报错 |

细节见 [docs/API.md](./docs/API.md)。

## 常见帧格式零代码可用

五种常见分帧方式已内置，注册一次即可**完全靠配置**使用，不必写协议类：

```csharp
var catalog = new SessionCatalog().UseBuiltInKinds();
```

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

| kindId | 用途 | 主要配置键 |
| --- | --- | --- |
| `length-prefix` | 长度前缀 | `prefixBytes`、`bigEndian`、`lengthIncludesHeader` |
| `terminator` | 终止符（如 CRLF） | `terminator`、`includeTerminator` |
| `fixed-length` | 固定长度 | `frameLength` |
| `passthrough` | 原样透传 | 无 |
| `delimited` | 起止标记 | `start`、`end` |

未写出的字段取默认值（反序列化后自动回填），`kindSettings` 的键是白名单，
写错在配置校验阶段就被拒。自定义帧格式仍可实现 `IDeviceKind` 注册。

一份文件可描述多台设备，每个 Session 独立：

```csharp
var (set, report) = await catalog.StartFromJsonAsync(json);
```

```json
{
  "sessions": [
    { "sessionId": "plc-1", "kindId": "length-prefix",
      "channels": [ { "channelId": "dial", "direction": "Client",
                      "endpoints": [ { "host": "10.0.0.5", "port": 502 } ] } ] },
    { "sessionId": "plc-2", "kindId": "terminator",
      "channels": [ { "channelId": "listen", "direction": "Server", "port": 0 } ] }
  ]
}
```

某个 Session 配错或端口被占，只记录进报告，其余照常启动。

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
- 写队列、在途表、读缓冲、帧长、连接数全部有上限，逐 Session 独立
- 主动 Stop 产生的关闭不触发重连
- Session 之间无共享状态，一个设备出错不影响其它设备

## 文档

- [架构设计与审阅稿](./docs/lite-driver-architecture-review.html)（单文件 HTML，断网可开）
- [API 说明](./docs/API.md)
- [配置参数与调优](./docs/CONFIGURATION.md)
- [发布流程](./docs/PUBLISHING.md)

## 示例

- [samples/LiteDriver.ChannelSample](./samples/LiteDriver.ChannelSample) —— **多通道示例**：一个 `Session` 内两条连接，一条下发命令、一条上报数据，收发都走这个 Session
- [samples/LiteDriver.SampleHost](./samples/LiteDriver.SampleHost) —— 通用主机 + 本地模拟设备，演示建连、交换、断链重连、配置部署与优雅停机
- [samples/LiteDriver.TestBench](./samples/LiteDriver.TestBench) —— **可视化测试台**：同屏运行客户端会话与服务端会话，两者互连做连通测试，可切换协议快速验证自定义帧格式
- [samples/LiteDriver.Orchestration.Sample](./samples/LiteDriver.Orchestration.Sample) —— **功能编排**宿主样例：拖拽编排客户端/服务端/协议并热应用

### 可视化功能编排

独立库 `LiteDriver.Orchestration`（基于 [NanoServer](https://www.nuget.org/packages/NanoServer)），依赖 `LiteDriver` 与 `LiteDriver.Hosting`：

```bash
dotnet run --project samples/LiteDriver.Orchestration.Sample -- --port 8099
# 打开 http://127.0.0.1:8099/
```

在页面上拖拽「协议 / 客户端 / 服务端」节点、连线、改参数，点「保存并应用」即热生效，**后端无需重启**。

**编排结果可保存成配置文件**：点「导出配置」得到 JSON（含画布与运行配置），
可纳入版本库；「导入配置」选文件即恢复画布并应用。

编排图遵守 Session 模型：客户端/服务端节点只是**通道方向**，填写同一个
`所属设备 Session` 后会合并成一个含多通道的 Session（一台设备一个 Session）。
一张图可含多台设备，一个进程可管理多张图。

导出的文件可直接拿去部署——示例宿主内置 `--config`：

```bash
dotnet run --project samples/LiteDriver.SampleHost -- --config line-a.json
```

它同时认编排文档与纯会话文件，配置为空或非法时以非零码退出，不会带病启动。

注意部署范围：导出的 `sessions` 只含**连接层**（协议、编解码器参数、通道）。
图中的解码器/编码器/变换/处理器/出口属于编排引擎的数据处理链路，不会随配置部署——
连接与编解码按配置工作，但数据流路由需经编排引擎或自行接线。`--config` 启动时会
把未部署的节点类型打印出来。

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

页面同时配置一个**客户端会话**（主动拨号）与一个**服务端会话**（监听接入），点一次按钮就能：

- 验证出站与入站两种模式是否都工作
- 逐项查看 5 条连通断言（含"裸 socket 直连服务端"这种绕开客户端会话的独立验证）
- 切换内置协议或新增自己的协议，立即复验帧格式

内置四种协议：长度前缀、终止符（含握手与心跳）、固定长度、Modbus 风格（带事务 ID）。新增自定义协议只需在 `Protocols/ProtocolCatalog.cs` 加一项，前端下拉自动出现。

## 目标与非目标

**做**：TCP 明文长连接管理、断线重连、运行时增改删、可插拔帧编解码、显式命令结果、通用主机集成、NativeAOT。

**不做**：具体 PLC 协议（Modbus/S7/MC/FINS/SECS）、TLS/串口/UDP/WebSocket/RPC、运行时装插件、磁盘持久化命令队列、自动重放写命令。

## 许可

MIT
