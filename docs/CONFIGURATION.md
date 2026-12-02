# 配置参数与调优

所有默认值来自源码，逐项标注边界与实测影响。默认值未做真实设备压测，属于保守起点，现场需按设备特性校准。

---

## 一、SessionLimits

每个 Session 独立持有一份，Session 之间不共享、也没有进程级总上限。

| 参数 | 默认 | 边界 | 影响 |
| --- | --- | --- | --- |
| `MaxFrameSize` | 1 MiB | ≥ 64 | 单帧上限。超出即关闭当前连接。协议帧远小于此值时调小可降低单连接内存占用 |
| `ReadBufferSize` | 8 KiB | ≥ 512 | 单次 socket 读取的池化缓冲大小。高频小帧可调小，大帧可调大以减少系统调用 |
| `MaxWriteQueue` | 128 | ≥ 1 | 单连接待发队列深度。超出返回 `BackpressureRejected`。队列越深，断链时被判 `Unknown` 的命令越多 |
| `MaxConnectionsPerChannel` | 64 | ≥ 1 | 本会话单个 Server 通道的并发连接上限，是 `ChannelDescriptor.MaxConnections` 的上界 |
| `StopTimeout` | 10 s | > 0 | 优雅停机最长等待，超时强制中断并记 `CleanupTimeout` |
| `FrameCacheTimeout` | 1 s | > 0 | 半帧缓存保持上限 |
| `MaxMessageQueue` | 256 | ≥ 1 | 每连接消息队列容量，满时丢弃最旧并记 `FrameDropped` |

`SessionLimits` 在启动校验时检查，非法即报 `limits_invalid`，不带病运行。

---

## 二、RetryOptions

| 参数 | 默认 | 边界 | 说明 |
| --- | --- | --- | --- |
| `InitialMs` | 500 | 1..600000 | 首次退避 |
| `MaxMs` | 30000 | 1..3600000，且 ≥ InitialMs | 退避上限 |
| `Jitter` | 0.2 | 0..1 | 抖动比例。多设备同时断线时应保留，避免同步重连风暴 |
| `ConnectTimeoutMs` | 3000 | 100..600000 | 单次拨号超时 |
| `EndpointCooldownMs` | 0 | 0..3600000 | 端点失败后的冷却时长 |

退避策略为指数增长：`min(Initial * 2^attempt, Max)`，再乘抖动因子。

**调优要点**：

- 设备重启通常需要数十秒，`MaxMs` 过小会造成无意义的重连轰炸，建议 ≥ 10 s
- 多设备场景下 `Jitter` 不要设为 0
- `ConnectTimeoutMs` 应小于业务的故障发现容忍时间

---

## 三、HeartbeatOptions

| 参数 | 默认 | 边界 | 说明 |
| --- | --- | --- | --- |
| `Enabled` | false | | 是否启用应用层心跳 |
| `IntervalMs` | 5000 | 100..3600000 | 探测间隔 |
| `Misses` | 3 | 1..100 | 连续未回应次数上限 |
| `SilentMs` | 20000 | 0..86400000，0 表示不限制 | 入站与探测均无数据的最长静默 |
| `ResponseTimeoutMs` | 2000 | 50..600000 | 单次探测等回应超时，同时作为 `ExchangeAsync` 的默认超时 |

判死时间约为 `IntervalMs × Misses`。它必须：

- **小于**业务可接受的故障发现时间
- **小于**内核 keepalive 判死时间，否则内核先断，应用层心跳失去意义

**重要**：`Enabled = true` 但设备种类未提供 `IHeartbeatPolicy` 时，库发 `ProtocolFault: heartbeat-unsupported-by-kind` 事件，不会静默假装心跳在工作。TCP keepalive 只能证明对端内核可能还活着，不能证明 PLC 应用仍正常。

---

## 四、HandshakeOptions

| 参数 | 默认 | 边界 | 说明 |
| --- | --- | --- | --- |
| `TimeoutMs` | 3000 | 50..600000 | 握手整体超时。超时后拆链并按瞬时错误重试 |

握手失败分两类：

- **超时**：`HandshakeTimeout`，按瞬时错误重试
- **明确拒绝**（认证失败、协议版本不符、设备身份不匹配）：`HandshakeRejected`，不进入无限紧循环

`Ready` 状态必须晚于 TCP 建连、应用握手、身份确认。仅 TCP 建连成功不代表设备可用。

---

## 四·五、起始/结束标记协议（kindId = 自定义）

用 `DelimitedKind` 实现「固定字节开始 / 固定字节结束」的帧，标记通过十六进制配置。两种配置方式二选一。

### 方式一：注册时固定（不依赖配置文件）

```csharp
builder.RegisterKind(
    "stx-etx",
    DelimitedKind.CreateFactory(startHex: "02", endHex: "03"),
    DelimitedKind.ValidateSettings);
```

### 方式二：由配置文件提供

```csharp
builder.RegisterKind("delimited", ctx => new DelimitedKind(ctx), DelimitedKind.ValidateSettings);
```

配置文件里写 `kindSettings`：

```json
{
  "devices": [
    {
      "deviceId": "meter-01",
      "kindId": "delimited",
      "endpoints": [{ "host": "192.168.1.20", "port": 4001 }],
      "kindSettings": { "start": "02", "end": "03" }
    }
  ]
}
```

| kindSettings 键 | 说明 |
| --- | --- |
| `start` | 起始标记，十六进制字符串；可省略 |
| `end` | 结束标记，十六进制字符串；可省略 |

**两者至少要有一个非空**，否则配置校验阶段即报错（`kind_settings_invalid`），不会拖到首次收包才失败。

支持的十六进制写法：`"02"`、`"03ff"`、`"0x02"`、`"0x02,0x03"`、`"FF FF FF FF"`。标记上限 16 字节。

### 三种配置的切帧语义

| start | end | 切帧规则 | 适用场景 |
| --- | --- | --- | --- |
| `02` | `03` | 起始到结束 | 最常见的 STX/ETX 协议 |
| `02` | 空 | 本起始到下一起始之前 | 定长或自身可定界的帧 |
| 空 | `ffffffff` | 缓冲区开头到结束标记 | 尾部有固定终止符的协议 |

> 仅配结束标记时，结束标记之前的全部字节都算一帧内容，断线后残留的半截数据会并入下一帧。这是缺少起始标记的固有约束，不是缺陷。

## 五、EndpointDescriptor（Client 通道）

| 参数 | 默认 | 边界 | 说明 |
| --- | --- | --- | --- |
| `Host` | 必填 | 非空 | 主机名或 IP。每次重连重新解析 DNS |
| `Port` | 必填 | 1..65535 | 对端端口 |
| `EndpointId` | 自动 | 同一通道内唯一 | 仅用于日志与冷却区分 |
| `SettleMs` | 0 | 0..60000 | 连接成功后的额外静默，用于限制连接速率敏感的设备 |

多端点按轮转选择，配合 `EndpointCooldownMs` 实现容灾切换。

---

## 六、ChannelDescriptor

一个通道就是一条 TCP 连接，方向由 `Direction` 决定。两种方向使用的字段不同。

### Client 方向

| 参数 | 默认 | 边界 | 说明 |
| --- | --- | --- | --- |
| `ChannelId` | 必填 | 会话内唯一 | 通道标识 |
| `Endpoints` | 必填 | 至少一个 | 按顺序尝试的拨号端点 |
| `Retry` | 见 RetryOptions | — | 重连退避参数 |

### Server 方向

| 参数 | 默认 | 边界 | 说明 |
| --- | --- | --- | --- |
| `ChannelId` | 必填 | 会话内唯一 | 通道标识 |
| `Host` | `0.0.0.0` | 非空 | `0.0.0.0` 监听全部网卡，测试建议 `127.0.0.1` |
| `Port` | 必填 | 0..65535，0 表示系统分配 | 实际端口用 `GetBoundPort(channelId)` 读取 |
| `Backlog` | 32 | 1..4096 | listen backlog |
| `AcceptMode` | `Replace` | `Replace` / `Multi` | `Replace`：同时只保留一条连接，新连接立刻顶掉旧的；`Multi`：允许多连接并发 |
| `MaxConnections` | 64 | 1..MaxConnectionsPerChannel | 仅在 `Multi` 模式下生效；`Replace` 下恒为 1 |

> **不做跨会话端口仲裁**：两个 Session 想监听同一 `Host:Port` 时，由操作系统 `bind` 直接报错，
> Session 启动失败并回到 `Created`。这是「Session 相互独立」的直接结果。
> 编排层会在编译期额外做一次静态端口冲突检查，让用户在图里就发现问题。

---

## 六·五、SessionDescriptor

一个 Session 对应一台设备，聚合协议能力与全部通道。

| 参数 | 默认 | 说明 |
| --- | --- | --- |
| `SessionId` | 必填 | 会话标识，仅用于日志与诊断，不参与任何全局注册 |
| `KindId` | 必填 | 协议种类键，决定帧解析器与组帧器 |
| `CodecId` | `null` | 载荷编解码器键；`null` 表示不做语义转换 |
| `KindSettings` / `CodecSettings` | `null` | 各自的私有参数，由实现按固定键校验 |
| `Channels` | 必填 | 至少一条通道，方向自由组合 |
| `DefaultWriteChannelId` | 首条 Client 通道 | 默认写通道；显式指定时必须是 Client 通道 |
| `Limits` | 见 SessionLimits | 本会话自有资源上限 |
| `Handshake` / `Heartbeat` | 见对应章节 | 应用于本会话全部通道 |

常用校验码：`session_id_empty`、`kind_unknown`、`codec_unknown`、`channels_empty`、
`channel_duplicate`、`endpoints_empty`、`channel_port_range`、
`default_write_channel_missing`、`default_write_channel_not_writable`。

### 多通道示例：一条下发、一条上报

```csharp
new SessionDescriptor
{
    SessionId = "plc-1",
    KindId = "modbus-like",
    CodecId = "text",
    DefaultWriteChannelId = "cmd",
    Channels =
    [
        new ChannelDescriptor                       // 本端拨号：下发命令
        {
            ChannelId = "cmd",
            Direction = ChannelDirection.Client,
            Endpoints = [new EndpointDescriptor { Host = "192.168.1.10", Port = 502 }],
            Retry = new RetryOptions { InitialMs = 500, MaxMs = 30_000, Jitter = 0.2 }
        },
        new ChannelDescriptor                       // 本端监听：接收上报
        {
            ChannelId = "report",
            Direction = ChannelDirection.Server,
            Host = "0.0.0.0",
            Port = 0,
            AcceptMode = ListenerSessionMode.Replace
        }
    ]
}
```

两条连接都由这个 Session 自己维护，业务只管 `SendMessageAsync` 与 `OnMessage` 回调。

---

## 七、三档典型配置

### 开发调试

```csharp
new ChannelDescriptor
{
    Direction = ChannelDirection.Client,
    Retry = new RetryOptions { InitialMs = 200, MaxMs = 2000, Jitter = 0.2 },
    // Heartbeat 与 Handshake 属于 SessionDescriptor 级别
}
```

### 生产车间（多数 PLC）

```csharp
new ChannelDescriptor
{
    Direction = ChannelDirection.Client,
    Retry = new RetryOptions { InitialMs = 1000, MaxMs = 30000, Jitter = 0.3, ConnectTimeoutMs = 3000 }
}
```

### 弱网 / 无线网关

```csharp
new ChannelDescriptor
{
    Direction = ChannelDirection.Client,
    Retry = new RetryOptions { InitialMs = 2000, MaxMs = 60000, Jitter = 0.4, ConnectTimeoutMs = 8000 }
}
```

配合 `SessionLimits.MaxWriteQueue` 调小（如 16），缩短断链时可判 `Unknown` 的命令窗口。

心跳与握手参数放在 `SessionDescriptor` 上（对本会话全部通道生效）：

```csharp
new SessionDescriptor
{
    Heartbeat = new HeartbeatOptions
    {
        Enabled = true,
        IntervalMs = 5000,
        Misses = 3,              // 15 s 判死
        SilentMs = 20000,
        ResponseTimeoutMs = 2000
    },
    Handshake = new HandshakeOptions { TimeoutMs = 5000 }
}
```

---

## 八、生命周期与变更语义

Session 没有全局配置事务：**一个 Session 只负责它自己**。

### 启动

`StartAsync` 单写者串行执行：

1. **Validate**：SessionId 非空、kind/codec 已注册、通道标识唯一、Client 通道有端点、
   Server 通道端口与 backlog 合法、默认写通道存在且可写、私有参数通过各自校验器
2. **Freeze**：克隆集合与 `JsonElement`，生成不可变快照
3. **Bind**：为 Server 通道预绑定端口；任一失败即释放本轮新建资源，返回 `channel_bind_failed`
4. **Start**：启动全部通道与消息泵，状态转 `Running`

任一步失败，Session 回到 `Created`，不留下半启动资源。

### 变更

改动配置就是**停掉旧 Session 再启动一个新的**，或直接用新描述新建一个 Session。
没有全局 Revision、没有跨会话回滚——这是「Session 相互独立」的直接结果。

编排层在此之上自行实现按描述签名比对：签名未变的 Session 原样保留，
变化的按新描述重建，因此热应用不必重启后端服务。

### 连接级别的更新判定

Client 通道的端点数与地址不变时，退避与心跳等参数变化不会重建 socket；
端点或种类变化则由新的 Session 描述承载，旧连接拆除、新连接建立（break-before-make）。

---

## 九、可观测指标建议

用 `SessionMetrics.Snapshot()` 或自定义 `ISessionObserver` 采集：

| 指标 | 异常信号 |
| --- | --- |
| `RetryScheduled` 频率 | 持续高频说明设备或网络长期不稳 |
| `HeartbeatTimeout` | 应用层已判死，但可能 TCP 仍连着 |
| `PendingAbandoned` | 断链打断了在途命令，业务需对账 |
| `SendBackpressure` | 写队列不足或下游消费过慢 |
| `StaleEpochDropped` | 正常现象；持续为 0 反而要怀疑隔离逻辑 |
| `FrameLimitExceeded` | 协议参数与设备实际不符 |
| `ConfigRolledBack` | 配置来源有错，需检查推送方 |
| `CleanupTimeout` | 停机时有任务未按时退出，需排查泄漏 |
