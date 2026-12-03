# LiteDriver.Orchestration

LiteDriver 的可视化**功能编排**库。用浏览器拖拽组件、连线、保存并应用，在线增删改客户端 / 服务端 / 协议节点，**后端无需重启**。

基于 [NanoServer](https://www.nuget.org/packages/NanoServer) 承载页面与 REST API，依赖 `LiteDriver` 与 `LiteDriver.Hosting`。

> **当前形态：多 Session 会话编排编辑器**（`LiteDriver.Orchestration.Editor`）。
> 画布上每个「设备 Session」卡片对应一个独立 Session，可放多个；双击卡片在弹窗里
> 编辑协议/帧解析器及参数、编解码器、多条通道（Client/Server 自由组合）、心跳与资源上限。
> 画布还可放 Transformer / Placeholder / Sink 等辅助卡片并用连线表达数据流向。
> 配置以 `EditorDocument` 保存到启动时加载的文件，支持导出整份编排或纯部署配置。
> 下文关于「图 / 节点编译」的章节描述的是旧编排引擎，仍保留在库中，样例已不再使用。

## 它解决什么

原先改一个端点或加一个监听，要改配置文件再重启进程。现在可以在页面上直接编排，点「保存并应用」即热生效——连接层的增删改由每个设备节点各自 `Session` 的启动校验保证，失败自动保留上一次成功的配置。

## 快速开始

```csharp
using LiteDriver.Orchestration;
using LiteDriver.Orchestration.Server;
using LiteDriver.Protocol;

// 1) 注册可用的协议种类（工厂必须静态可分析）
var protocols = new List<ProtocolRegistration>
{
    new("length-prefix", "长度前缀", "2 字节大端长度 + 载荷", [],
        static ctx => new MyLengthKind(ctx), null),

    new("stx-etx", "起始/结束标记", "02..03 定界", 
        [ new ProtocolField("start", "起始标记", "02", "02", "十六进制"),
          new ProtocolField("end", "结束标记", "03", "03", "十六进制") ],
        static ctx => new DelimitedKind(ctx),
        DelimitedKind.ValidateSettings),
};

// 2) 启动编排引擎与服务
await using var engine = new OrchestrationEngine(protocols);
await using var server = new OrchestrationServer(engine,
    new OrchestrationServerOptions { Host = "127.0.0.1", Port = 8099 });

server.Start();
Console.WriteLine($"打开 http://127.0.0.1:{server.Port}/");
```

## 页面上能做什么

| 操作 | 说明 |
| --- | --- |
| 拖入组件 | 从左侧拖入「协议 / 客户端 / 服务端」到画布 |
| 连线 | 从协议节点的右侧圆点拖到客户端/服务端节点，建立 `协议 → 实体` 绑定 |
| 编辑属性 | 选中节点后在右栏改端口、端点、重试退避、心跳、协议参数 |
| 校验 | 先校验再应用；失败项会在对应节点上标红 |
| 保存并应用 | 热应用，返回新增/更新/删除/未变 计数 |
| 导出配置 | 把当前编排结果存成 JSON 文件（图 + 运行配置） |
| 导入配置 | 选一个 JSON 文件，恢复画布并立即应用 |
| 删除节点 / 连线 | 选中后删除，再次应用即生效 |

## 节点与端口（连接约束）

**端口数据类型是强契约**：前一个节点的输出类型必须与后一个节点的输入类型一致，否则连线被拒。连线同时有**方向**（输出 → 输入，界面上带箭头）。

| 节点类型 | 输入 | 输出 |
| --- | --- | --- |
| 客户端 `client` | `tx` 发送帧（RawFrame） | `out` 原始帧（RawFrame） |
| 服务端 `server` | `tx` 发送帧（RawFrame） | `out` 原始帧（RawFrame） |
| 解码器 `decoder` | `in` 原始帧 | `out` 业务消息 |
| 编码器 `encoder` | `in` 业务消息 | `out` 原始帧 |
| 变换 `transform` | `in` 业务消息 | `out` 业务消息 |
| 处理器 `handler` | `in` 业务消息 | `ok` / `retry` / `fail` 业务消息 |
| 出口 `sink` | `in` 任意 | — |

### 类型约束拦住什么

设备产出 `RawFrame`，处理器只收 `IMessage`，因此：

```
客户端 [RawFrame] ──✗──► 处理器 [IMessage]      类型不匹配，被拒
客户端 [RawFrame] ──✓──► 解码器 ──✓──► 处理器
```

同理，处理结果是 `IMessage`，设备 `tx` 要 `RawFrame`，**必须经编解码器的编码方向**才能写回：

```
处理器 ok ──✗──► 客户端 tx
处理器 ok ──✓──► 编码器 ──✓──► 客户端 tx
```

### 解码器与编码器分开

编解码已拆成两个独立节点，**上下行各自独立配置、互不耦合**：

| 节点 | 方向 | 输入 → 输出 | 配置 |
| --- | --- | --- | --- |
| `decoder` 解码器 | 上行 | `RawFrame` → `IMessage` | 自己的 `codecId` |
| `encoder` 编码器 | 下行 | `IMessage` → `RawFrame` | 自己的 `codecId` |

好处：

- 上行换解析方式不影响下行序列化
- 两端可以使用不同编解码策略（如不同协议版本）
- 只做采集时不必接编码器，只做下发时不必接解码器

```
上行：设备 out ─RawFrame─► 解码器 ─IMessage─► 处理器
下行：处理器 ok ─IMessage─► 编码器 ─RawFrame─► 设备 tx
```

两条链路在图上完全分开，不共享节点。

### 端口标识与翻转

每个端口显示三样信息，便于识别：

| 元素 | 含义 |
| --- | --- |
| 圆点 | 连接手柄，可拖出/接入 |
| 方向符号 `▶` / `◀` | 数据流向 |
| 类型徽标 | `帧`（RawFrame）/ `消息`（IMessage）/ `任意`（Any） |

节点可**左右翻转**：选中后在属性面板点「左右翻转」，输入端口移到右侧、输出端口移到左侧。用于把链路画成从右向左，避免连线大跨度回折。

翻转只影响布局，不改变语义——箭头仍指向数据流向，端口类型约束照旧。

### 无限画布与视图

画布是无限大的虚拟平面，支持自由缩放与拖动：

| 操作 | 效果 |
| --- | --- |
| 滚轮 | 以光标为锚点缩放（25% ~ 250%） |
| 空白处拖动 | 平移画布 |
| 底部 `−` / `+` | 以画布中心缩放 |
| 底部「适应」 | 自动缩放并居中到全部节点 |
| 底部「100%」 | 重置视图 |

缩放只影响显示，节点坐标始终是 world 坐标，连线端点会随缩放正确跟随。

### 端口标识

每个端口都带明确的 `输入` / `输出` 徽标（蓝色 / 绿色），配合连接圆点与类型徽标，一眼可辨方向与数据类型。

### 占位节点（端口代理）

`placeholder` 是**端口代理**：绑定任意节点的任意输入/输出端口，在画布上作为该端口的一个可移动副本。

| 字段 | 说明 |
| --- | --- |
| `targetNode` | 要镜像哪个节点 |
| `targetPort` | 该节点上的哪个端口 |

行为：

- 绑定后自动暴露**一个镜像端口**，方向与数据类型都取自真实端口，
  因此可以像普通端口一样拖线、吸附、做类型校验
- 连线连到占位节点，**编译时解析为真实目标端口**
- 未绑定时显示「未绑定端口」，不会被误连
- 不生成设备/监听，只改变线路的接入位置

典型用法：把某个远处的输入端口"复制"到布局更顺手的位置，让走线整齐。

```
客户端 ──► 占位（绑定 解码器.in）     ← 画布上接在这里
                 ⇣ 编译时解析
           解码器.in                ← 实际连接到这里
```

### 节点配色

属性面板可为任意节点设置颜色（6 个预设 + 自定义取色器），仅用于视觉归类，不影响语义与校验。颜色随图保存。

### 连线样式

顶栏可切换四种走线风格，均为业界编辑器（React Flow）同款：

| 样式 | 形态 |
| --- | --- |
| 曲线 | 单段三次贝塞尔（默认） |
| 圆角折线 | 正交 + 圆角转角 |
| 直角折线 | 正交直角 |
| 直线 | 近乎直线 |

### 连线方向

- 只能从**输出端口**拖向**输入端口**
- 从输入端口起拖会明确提示「这是输入端口，不能从它起拖」
- 连线带箭头，标明数据流向
- 连线可点击或右键删除

## 扩展自己的节点类型

实现 `INodeType` 并注册即可，编译器与前端自动适配：

```csharp
public sealed class MyFilterType : INodeType
{
    public string TypeId => "filter";
    public string DisplayName => "过滤器";
    public string Description => "按条件丢弃消息";
    public bool IsSource => false;

    public IReadOnlyList<PortSpec> Ports { get; } =
    [
        new PortSpec("in", "消息", PortDirection.Input, PortTypes.Message, required: true),
        new PortSpec("out", "消息", PortDirection.Output, PortTypes.Message)
    ];

    public IReadOnlyList<NodeField> Fields { get; } =
    [
        new NodeField("expression", "条件", NodeFieldKind.Text, "", "丢弃表达式")
    ];

    public string? Validate(GraphNode node, INodeTypeCatalogView catalog) => null;
}

var nodeTypes = GraphCompiler.DefaultNodeTypes().Register(new MyFilterType());
var engine = new OrchestrationEngine(protocols, nodeTypes: nodeTypes);
```

## 校验规则

编译期一次性报出全部问题，每条都能定位到节点或连线：

| 代码 | 含义 |
| --- | --- |
| `edge_type_mismatch` | 端口类型不匹配（如把 IFrame 接到 IMessage） |
| `edge_port_missing` | 连线引用了不存在的端口 |
| `port_required_unconnected` | 必连输入端口没有连线 |
| `graph_cycle` | 链路存在环路 |
| `node_type_unknown` | 节点类型未注册 |
| `node_invalid` | 节点自身配置非法（设备缺协议、编解码器未选或未注册、端点格式错等） |
| `listener_port_conflict` | 两个监听节点抢占同一地址 |

## 旧图兼容

旧图（含 `kind` 或独立 protocol/codec 节点）读取时会自动迁移：

- `kind`（Protocol/Client/Server）→ `nodeType`
- 连线无端口 → 补默认端口
- **独立 protocol 节点的 `kindId` 并入下游设备节点，然后移除该节点**
- 独立 codec 节点同理并入下游设备

迁移后设备成为链路起点，协议与编解码器都在设备自身属性上。

## REST API

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/health` | 健康检查 |
| GET | `/api/protocols` | 可用协议与参数字段 |
| GET | `/api/nodetypes` | 节点类型、端口声明与字段（渲染左侧托盘与属性面板） |
| GET | `/api/registry` | 注册表候选（kinds/codecs/transforms/handlers/sinks） |
| POST | `/api/connectable` | 判断两个端口能否相连 |
| GET | `/api/graph` | 当前已保存的编排图 |
| GET | `/api/state` | 运行时状态：各节点状态、就绪数、会话数、事件流 |
| POST | `/api/validate` | 仅校验，不应用；返回可定位到节点的 `issues` |
| POST | `/api/apply` | 编译并热应用 |
| GET | `/api/export?name=` | 导出可保存文档（图 + 运行配置），带下载响应头 |
| POST | `/api/import` | 从文档导入并应用 |

## 编排结果可保存成配置文件

编排不只活在内存里：可以导出成 JSON 文件、纳入版本库、改完再导入。

```bash
# 导出（浏览器点「导出配置」同效）
curl -s 'http://127.0.0.1:8110/api/export?name=line-a' -o line-a.json

# 导入并应用
curl -s -X POST http://127.0.0.1:8110/api/import \
     -H 'Content-Type: application/json' --data-binary @line-a.json
```

文件结构区分**图**与**运行配置**两件事：

| 字段 | 内容 | 用途 |
| --- | --- | --- |
| `formatVersion` | 格式版本 | 加载时判断兼容性，过高直接拒绝 |
| `graph` | 节点、连线、坐标、颜色 | 完整还原画布，继续编辑 |
| `sessions` | 编译出的运行配置 | 跳过编译器直接启动 |

图尚未通过校验时 `sessions` 为 `null`——这种文档仍可保存（编辑到一半能落盘），
加载后需要重新编译才能启动。

> **部署范围限制**：`sessions` 只承载**连接层**——协议种类、编解码器参数与通道。
> 图里的 `decoder` / `encoder` / `transform` / `handler` / `sink` 节点属于编排引擎的
> 数据处理链路，需要编解码器实现、处理器与出口的运行时，这些只有编排引擎持有，
> **不会**被编译进会话。
>
> 因此直接部署导出的会话，连接会建立、编解码器会按配置工作，但**数据流路由不会生效**。
> 需要数据处理时，要么经编排引擎运行，要么在宿主里自行接线。示例宿主的
> `--config` 模式会在启动时把未随配置部署的节点类型打印出来，避免误判。

导出的文件可直接作为启动输入（`--graph` 同时接受文档与裸图，空图会被拒绝）：

```bash
# 先导出一份，再直接用它启动编排服务
curl -s 'http://127.0.0.1:8110/api/export?name=line-a' -o line-a.json
dotnet run --project samples/LiteDriver.Orchestration.Sample -- --graph line-a.json
```

导出的 `sessions` 是标准 `SessionDescriptor`，因此**可以脱离编排服务**直接跑。
示例宿主内置 `--config` 模式，同时认编排文档与纯会话文件：

```bash
dotnet run --project samples/LiteDriver.SampleHost -- --config line-a.json
```

也可在自己的程序里加载：

```csharp
var doc = await OrchestrationDocument.LoadAsync("line-a.json");
var catalog = new SessionCatalog().UseBuiltInKinds();
var (set, report) = await catalog.StartFromJsonAsync(
    JsonSerializer.Serialize(new SessionFileConfig { Sessions = doc.Sessions! },
        SessionJsonContext.Default.SessionFileConfig));
```

代码里也可以直接导出 / 导入：

```csharp
await engine.SaveDocumentAsync("line-a.json", "line-a");
await engine.ImportDocumentAsync("line-a.json");
```

## 数据流自动生效

图里画的链路在运行时**自动执行**，不需要手动触发：服务端通道收到帧后，引擎按图
从该节点出发逐跳前进（设备走 `out`、处理器走 `ok`、解码器/编码器/变换走 `out`），
走到下游设备节点就把帧写回它的发送通道，形成「收到 → 处理 → 回写」闭环。

```
服务端 ──out──► 解码器 ──out──► 处理器 ──ok──► 编码器 ──out──► 服务端.tx
```

因此搭一条 `server → decoder → handler → encoder → server.tx` 的图并应用后，
对端发一帧就会收到回写，无需调用 `/api/process`。

`/api/send` 与 `/api/process` 仍然保留，用于**主动**注入数据或单独演练处理器，
与自动流转互不冲突。

## 编排模型：图里的通道归属于 Session

编排图是唯一事实来源，但**图里的节点不是 Session**。Session 是运行时的设备实例，
由若干个通道节点归并而来：

- `客户端` 节点：一条 `Client` 方向的通道（主动拨号，带端点与退避参数）
- `服务端` 节点：一条 `Server` 方向的通道（监听接入，带地址、端口与连接上限）
- 解码器 / 编码器 / 变换 / 处理器 / 出口：Session 内部的数据流节点，不单独生成 Session
- 占位节点：端口代理，仅用于布局与端口转发

**归并规则**：在通道节点的属性面板填写 `所属设备 Session`（`sessionId`），
填了同一个 Id 的客户端与服务端节点会合并成**一个 `SessionDescriptor`**，
其 `Channels` 包含这几条通道，方向可 Client / Server 自由组合。
留空时该节点的 Id 就是 SessionId，行为与"一节点一 Session"一致。

```
客户端(sessionId=dev-1) ─┐
                        ├─► 一个 Session「dev-1」，内含两条通道
服务端(sessionId=dev-1) ─┘
```

这才是 Session 模型的本来形态：**一台设备一个 Session，客户端/服务端只是通道方向，
不是两类互斥资源**。同一台设备的所有通道必须声明同一个协议（协议是 Session 级属性），
不一致会被编译拒绝（`session_kind_conflict`）。

编译产物是 `SessionDescriptor[]`：一张图可含多台设备，每台设备一个 Session；
一个进程可管理多张图，Session 之间互不影响。应用时按描述签名比对，签名未变的保留，
变化的重建，因此热应用不必重启后端服务。

编译是纯函数，不碰网络，因此校验失败能一次性全部报出并定位到节点。

## 端口稳定性

`Port = 0` 时由系统分配端口。应用成功后库会把**实际端口回写进图**，否则每次应用都会被判为「端口变化」而重建监听，端口持续漂移。

注意：第一次应用（`0 → 实际端口`）必然计为一次「更新」，从第二次起才稳定为「未变」。

## 关于 AOT

本包只面向 `net10.0`（NanoServer 仅提供 net10.0 资产）。JSON 全部走源生成，`IsAotCompatible` 已开启，`tests/LiteDriver.Orchestration.AotSmoke` 在原生二进制里验证编译、往返与热应用。
