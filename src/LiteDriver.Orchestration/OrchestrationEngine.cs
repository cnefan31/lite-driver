using System.Collections.Concurrent;
using global::LiteDriver.Configuration;
using global::LiteDriver.Observability;
using global::LiteDriver.Protocol;

namespace LiteDriver.Orchestration;

/// <summary>宿主注册的编解码器（供编排页面的 codec 节点选择）。</summary>
public sealed record CodecRegistration(
    string CodecId,
    string DisplayName,
    string Description,
    Func<PayloadCodecContext, IPayloadCodec> Factory,
    PayloadCodecSettingsValidator? Validator = null);

/// <summary>宿主注册的变换器 / 处理器 / 出口，仅用于编排页面选择与校验存在性。</summary>
public sealed record ComponentRegistration(string Id, string DisplayName, string Description);

/// <summary>宿主注册的协议种类。编排引擎据此构造会话并校验 kindSettings。</summary>
public sealed record ProtocolRegistration(
    string KindId,
    string DisplayName,
    string Description,
    IReadOnlyList<ProtocolField> Fields,
    Func<ProtocolContext, IDeviceKind> Factory,
    KindSettingsValidator? Validator);

/// <summary>
/// 编排引擎：为编排图里每个设备节点维护一个独立的 <see cref="Session"/>。
/// <para>
/// 应用时只重建配置发生变化的 Session，未变化的原样保留，因此后端服务无需重启。
/// Session 之间互相独立：一个设备掉线不影响其它设备。
/// </para>
/// </summary>
public sealed class OrchestrationEngine : IAsyncDisposable, INodeTypeCatalogView
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<ProtocolRegistration> _protocols;
    private readonly IReadOnlyDictionary<string, ProtocolRegistration> _protocolMap;

    /// <summary>各协议种类的参数键，供编译器提取 <c>KindSettings</c>。</summary>
    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _kindFields;
    private readonly ConcurrentQueue<EventEntry> _events = new();
    private readonly OrchestrationObserver _observer;
    private readonly NodeTypeCatalog _nodeTypes;
    private readonly List<CodecRegistration> _codecs;
    private readonly List<ComponentRegistration> _transforms;
    private readonly List<ComponentRegistration> _handlers;
    private readonly List<ComponentRegistration> _sinks;
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);

    /// <summary>每个 Session 已生效的描述签名；签名变化才重建，未变化则保留。</summary>
    private readonly Dictionary<string, string> _sessionSignatures = new(StringComparer.Ordinal);

    /// <summary>
    /// 当前生效的下游路由：源节点 → 它后面紧跟的节点序列。
    /// 入站帧按此自动向下流转，使图里画的链路在运行时真正生效。
    /// </summary>
    private volatile IReadOnlyDictionary<string, string[]> _downstream =
        new Dictionary<string, string[]>(StringComparer.Ordinal);
    private OrchestrationGraph _graph = new();
    private long _revision;
    private string? _lastError;
    private volatile bool _running;

    /// <summary>创建引擎。</summary>
    /// <param name="protocols">协议种类。</param>
    /// <param name="codecs">载荷编解码器（可选，供 codec 节点选择）。</param>
    /// <param name="transforms">变换器（可选，供 transform 节点选择）。</param>
    /// <param name="handlers">处理器（可选，供 handler 节点选择）。</param>
    /// <param name="sinks">出口（可选，供 sink 节点选择）。</param>
    /// <param name="nodeTypes">自定义节点类型目录；为 null 时使用八个内置类型。</param>
    public OrchestrationEngine(
        IEnumerable<ProtocolRegistration> protocols,
        IEnumerable<CodecRegistration>? codecs = null,
        IEnumerable<ComponentRegistration>? transforms = null,
        IEnumerable<ComponentRegistration>? handlers = null,
        IEnumerable<ComponentRegistration>? sinks = null,
        NodeTypeCatalog? nodeTypes = null)
    {
        ArgumentNullException.ThrowIfNull(protocols);
        _protocols = [.. protocols];
        _protocolMap = _protocols.ToDictionary(p => p.KindId, StringComparer.Ordinal);
        _kindFields = _protocols.ToDictionary(
            p => p.KindId,
            p => (IReadOnlyList<string>)[.. p.Fields.Select(f => f.Key)],
            StringComparer.Ordinal);
        _codecs = codecs is null ? [] : [.. codecs];
        _transforms = transforms is null ? [] : [.. transforms];
        _handlers = handlers is null ? [] : [.. handlers];
        _sinks = sinks is null ? [] : [.. sinks];
        _nodeTypes = nodeTypes ?? GraphCompiler.DefaultNodeTypes();
        _observer = new OrchestrationObserver(this);
    }

    /// <summary>节点类型目录（供前端渲染托盘）。</summary>
    public NodeTypeCatalog NodeTypes => _nodeTypes;

    /// <summary>已注册的编解码器。</summary>
    public IReadOnlyList<CodecRegistration> Codecs => _codecs;

    /// <summary>已注册的变换器。</summary>
    public IReadOnlyList<ComponentRegistration> Transforms => _transforms;

    /// <summary>已注册的处理器。</summary>
    public IReadOnlyList<ComponentRegistration> Handlers => _handlers;

    /// <summary>已注册的出口。</summary>
    public IReadOnlyList<ComponentRegistration> Sinks => _sinks;

    /// <summary>可用的协议种类。</summary>
    public IReadOnlyList<ProtocolRegistration> Protocols => _protocols;

    /// <summary>当前图（已保存的那一份）。</summary>
    public OrchestrationGraph CurrentGraph
    {
        get
        {
            lock (_events)
            {
                return _graph.Clone();
            }
        }
    }

    /// <summary>
    /// 应用编排图：编译 → 校验 → 热应用。成功后才更新已保存的图。
    /// 失败时会话保持上一次成功的配置继续服务。
    /// </summary>
    public async ValueTask<ApplyReport> ApplyAsync(OrchestrationGraph graph, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(graph);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var compiled = GraphCompiler.Compile(graph, [.. _protocolMap.Keys], kindFields: _kindFields);
            if (!compiled.Ok || compiled.Sessions is null)
            {
                _lastError = "编排图校验未通过";
                return new ApplyReport(false, _revision, _lastError, compiled.Issues, 0, 0, 0, 0);
            }

            var desired = compiled.Sessions!;
            var added = 0;
            var updated = 0;
            var removed = 0;
            var unchanged = 0;

            var desiredIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var descriptor in desired)
            {
                desiredIds.Add(descriptor.SessionId);
            }

            try
            {
                // 先停掉图里已不存在的 Session。
                foreach (var (id, session) in _sessions.ToArray())
                {
                    if (desiredIds.Contains(id))
                    {
                        continue;
                    }

                    await session.DisposeAsync().ConfigureAwait(false);
                    _sessions.Remove(id);
                    _sessionSignatures.Remove(id);
                    removed++;
                }

                foreach (var descriptor in desired)
                {
                    var signature = SignatureOf(descriptor);
                    var hadExisting = _sessions.ContainsKey(descriptor.SessionId);
                    if (_sessions.TryGetValue(descriptor.SessionId, out var existing))
                    {
                        if (_sessionSignatures.TryGetValue(descriptor.SessionId, out var applied) &&
                            string.Equals(applied, signature, StringComparison.Ordinal))
                        {
                            // 描述完全未变才保留原 Session，避免无谓断链。
                            unchanged++;
                            continue;
                        }

                        // 描述变了（例如端点端口被回写、协议或编解码器改动）：
                        // 必须按新描述重建，否则旧连接会一直指向旧端点，表现为"永远不就绪"。
                        await existing.DisposeAsync().ConfigureAwait(false);
                        _sessions.Remove(descriptor.SessionId);
                        _sessionSignatures.Remove(descriptor.SessionId);
                    }

                    var isNew = !hadExisting;
                    var session = BuildSession(descriptor);
                    var result = await session.StartAsync(descriptor, ct).ConfigureAwait(false);
                    if (!result.Succeeded)
                    {
                        await session.DisposeAsync().ConfigureAwait(false);
                        _lastError = "Session 拒绝了该配置";
                        var issues = result.Issues
                            .Select(i => new CompileIssue(i.Code, i.Message, i.Target))
                            .ToList();
                        return new ApplyReport(false, _revision, _lastError, issues, 0, 0, 0, 0);
                    }

                    _sessions[descriptor.SessionId] = session;
                    _sessionSignatures[descriptor.SessionId] = signature;

                    // 计数口径：新建还是按新描述重建。
                    if (isNew)
                    {
                        added++;
                    }
                    else
                    {
                        updated++;
                    }
                }
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                return new ApplyReport(
                    false, _revision, "应用失败：" + ex.Message,
                    [new CompileIssue("apply_failed", ex.Message, null)], 0, 0, 0, 0);
            }

            _running = true;
            _revision++;
            _lastError = null;
            graph.Revision = _revision;

            // 把系统分配的临时端口回写进图。否则 Port=0 的监听节点每次应用都会被判定为
            // 「端口变化」而重建，实际端口随之漂移。
            WriteBackBoundPorts(graph);

            // 端口回写会改变图，但签名此前是按「回写前的描述」记的（port=0）。
            // 若不同步刷新，用户再点一次「保存并应用」就会因 port 从 0 变成实际端口
            // 而被判成 updated，白白重建连接。这里按回写后的描述重算签名。
            RefreshSignatures(graph, desired);

            var snapshot = graph.Clone();

            lock (_events)
            {
                _graph = snapshot;
            }

            return new ApplyReport(
                true, _revision, "已应用", [], added, updated, removed, unchanged);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>把监听节点的实际端口回写进图，稳定 Port=0 场景下的端口。</summary>
    private void WriteBackBoundPorts(OrchestrationGraph graph)
    {
        foreach (var node in graph.Nodes)
        {
            if (node.NodeType != "server")
            {
                continue;
            }

            var sessionId = string.IsNullOrWhiteSpace(node.Get("listenerId")) ? node.Id : node.Get("listenerId");
            if (!_sessions.TryGetValue(sessionId, out var session))
            {
                continue;
            }

            var actual = session.GetBoundPort(sessionId);
            if (actual > 0)
            {
                node.Settings["port"] = actual.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }
    }

    /// <summary>
    /// 导出当前编排结果为可保存文档：含图（布局）与编译出的运行配置。
    /// 图未通过校验时 <see cref="OrchestrationDocument.Sessions"/> 为 <c>null</c>，
    /// 文档仍可保存用于继续编辑。
    /// </summary>
    public OrchestrationDocument ExportDocument(string? name = null) =>
        OrchestrationDocument.FromGraph(CurrentGraph, name, Validate);

    /// <summary>把当前编排结果写入文件。</summary>
    public async ValueTask SaveDocumentAsync(
        string path,
        string? name = null,
        CancellationToken ct = default) =>
        await ExportDocument(name).SaveAsync(path, ct).ConfigureAwait(false);

    /// <summary>
    /// 从文档导入并立即应用。文档未含运行配置（保存时未通过校验）时先就地编译，
    /// 编译失败则不应用、原样返回问题清单。
    /// </summary>
    public async ValueTask<ApplyReport> ImportDocumentAsync(
        OrchestrationDocument document,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (!document.IsRunnable)
        {
            var compiled = Validate(document.Graph);
            if (!compiled.Ok)
            {
                return new ApplyReport(
                    false, _revision, "文档未含运行配置且当前图编译失败", compiled.Issues, 0, 0, 0, 0);
            }
        }

        return await ApplyAsync(document.Graph, ct).ConfigureAwait(false);
    }

    /// <summary>从文件导入并应用。</summary>
    public async ValueTask<ApplyReport> ImportDocumentAsync(
        string path,
        CancellationToken ct = default)
    {
        var document = await OrchestrationDocument.LoadAsync(path, ct).ConfigureAwait(false);
        return await ImportDocumentAsync(document, ct).ConfigureAwait(false);
    }

    /// <summary>读取编译预览：不应用，只返回编译问题，供前端「校验」按钮使用。</summary>
    public CompileResult Validate(OrchestrationGraph graph) =>
        GraphCompiler.Compile(graph, [.. _protocolMap.Keys], _nodeTypes, this, _kindFields);

    /// <summary>
    /// 把当前生效配置的签名按「已回写端口」重算一遍。
    /// 只更新签名，不触碰连接——目的是让下一次应用的比对基准与图保持一致。
    /// </summary>
    private void RefreshSignatures(OrchestrationGraph graph, IReadOnlyList<SessionDescriptor> applied)
    {
        foreach (var descriptor in applied)
        {
            // 用图中回写后的端口覆盖描述里的临时端口。
            var node = graph.Nodes.FirstOrDefault(n =>
                string.Equals(n.Id, descriptor.SessionId, StringComparison.Ordinal));
            // 端口回写只发生在图上；这里把「图里的实际端口」作为签名覆盖传入，
            // 不去修改描述对象——配置类型保持不可变，公共 API 不因引擎内部需要而放宽。
            int? boundPort = null;
            if (node is not null && node.NodeType == "server" &&
                int.TryParse(node.Get("port"), out var parsedPort) && parsedPort > 0)
            {
                boundPort = parsedPort;
            }

            _sessionSignatures[descriptor.SessionId] = SignatureOf(descriptor, boundPort);
        }
    }

    /// <summary>
    /// 算出一个 Session 描述的稳定签名：协议、编解码器与全部通道参数都参与，
    /// 任一变化即视为需要重建。
    /// </summary>
    /// <param name="d">会话描述。</param>
    /// <param name="boundPort">
    /// 服务端通道的实际绑定端口。端口回写后用它重算签名，避免改写描述对象。
    /// </param>
    private static string SignatureOf(SessionDescriptor d, int? boundPort = null)
    {
        var sb = new System.Text.StringBuilder(128);
        sb.Append(d.SessionId).Append('|').Append(d.KindId).Append('|').Append(d.CodecId ?? "");
        sb.Append('|').Append(d.DefaultWriteChannelId ?? "");
        sb.Append('|').Append(d.Heartbeat.Enabled).Append(',').Append(d.Heartbeat.IntervalMs)
          .Append(',').Append(d.Heartbeat.Misses).Append(',').Append(d.Heartbeat.SilentMs)
          .Append(',').Append(d.Heartbeat.ResponseTimeoutMs);
        sb.Append('|').Append(d.Handshake.TimeoutMs);

        foreach (var c in d.Channels)
        {
            sb.Append(';').Append(c.ChannelId).Append(':').Append(c.Direction);
            if (c.Direction == ChannelDirection.Client)
            {
                foreach (var e in c.Endpoints)
                {
                    sb.Append('@').Append(e.Host).Append(':').Append(e.Port).Append(':').Append(e.SettleMs);
                }

                sb.Append('!').Append(c.Retry.InitialMs).Append(',').Append(c.Retry.MaxMs)
                  .Append(',').Append(c.Retry.Jitter).Append(',').Append(c.Retry.ConnectTimeoutMs);
            }
            else
            {
                var port = boundPort ?? c.Port;
                sb.Append('@').Append(c.Host).Append(':').Append(port)
                  .Append(':').Append(c.Backlog).Append(':').Append(c.AcceptMode)
                  .Append(':').Append(c.MaxConnections);
            }
        }

        return sb.ToString();
    }

    /// <summary>为一个设备节点构建独立 Session。注册表在 Build 时冻结。</summary>
    private Session BuildSession(SessionDescriptor descriptor)
    {
        // 注册表在 Build 时冻结；所有协议必须在编译期静态可达。
        var builder = new SessionCatalog()
            // 入站帧交给引擎自动向下游流转：图里画的链路因此真正生效，
            // 而不是只有手动 /api/process 才走数据流。
            .OnMessage(HandleInboundAsync);
        foreach (var protocol in _protocols)
        {
            var factory = protocol.Factory;
            if (protocol.Validator is null)
            {
                builder.RegisterKind(protocol.KindId, ctx => factory(ctx));
            }
            else
            {
                builder.RegisterKind(protocol.KindId, ctx => factory(ctx), protocol.Validator);
            }
        }

        foreach (var codec in _codecs)
        {
            var factory = codec.Factory;
            if (codec.Validator is null)
            {
                builder.RegisterCodec(codec.CodecId, ctx => factory(ctx));
            }
            else
            {
                builder.RegisterCodec(codec.CodecId, ctx => factory(ctx), codec.Validator);
            }
        }

        return builder.UseObserver(_observer).Build();
    }

    /// <summary>
    /// 入站帧的自动流转：按图找到这条连接的源节点，沿链路走到下游设备节点的
    /// <c>tx</c>，把原始帧写回去。这样图里画的链路在运行时真正生效，
    /// 而不是只有手动调 /api/process 才走数据流。
    /// <para>
    /// 逐跳推进规则：设备节点从 <c>out</c> 出发；处理器节点走 <c>ok</c> 输出；
    /// 解码器/编码器/变换节点都从 <c>out</c> 继续。遇到设备节点即写回并结束。
    /// </para>
    /// </summary>
    private async ValueTask HandleInboundAsync(SessionMessage message, CancellationToken ct)
    {
        var graph = CurrentGraph;
        var current = graph.Nodes.FirstOrDefault(n =>
            string.Equals(n.Id, message.ChannelId, StringComparison.Ordinal));
        if (current is null)
        {
            return;
        }

        var guard = 0;
        while (guard++ < 64)
        {
            // 处理器按成功口走，其余节点按 out 走。
            var fromPort = current.NodeType == "handler" ? "ok" : "out";

            var edge = graph.Edges.FirstOrDefault(e =>
                string.Equals(e.From, current.Id, StringComparison.Ordinal) &&
                string.Equals(e.FromPort, fromPort, StringComparison.Ordinal));
            if (edge is null)
            {
                return;
            }

            var next = graph.Nodes.FirstOrDefault(n => string.Equals(n.Id, edge.To, StringComparison.Ordinal));
            if (next is null)
            {
                return;
            }

            // 走到设备节点：把原始帧写进它的发送通道，闭环结束。
            if (next.NodeType is "client" or "server")
            {
                await ForwardToDeviceAsync(next, message, ct).ConfigureAwait(false);
                return;
            }

            current = next;
        }
    }

    /// <summary>把入站帧原样写回某个设备节点的发送通道。</summary>
    private async ValueTask ForwardToDeviceAsync(
        GraphNode deviceNode,
        SessionMessage message,
        CancellationToken ct)
    {
        var sessionId = string.IsNullOrWhiteSpace(deviceNode.Get("deviceId"))
            ? deviceNode.Get("listenerId")
            : deviceNode.Get("deviceId");
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            sessionId = deviceNode.Id;
        }

        if (!_sessions.TryGetValue(sessionId, out var target))
        {
            return;
        }

        try
        {
            var r = await target.SendFrameAsync(sessionId, message.Payload, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 单个下游写失败不影响其它链路。
        }
    }

    /// <summary>
    /// 从某个处理器节点的指定输出广播一条消息给下游。
    /// <para>
    /// 沿该输出端口的所有连线，把消息写进下游设备节点的发送通道（<c>tx</c>），
    /// 或继续传给下游处理器。这就是「处理结果回写设备」的闭环入口。
    /// </para>
    /// </summary>
    /// <param name="handlerNodeId">处理器节点 id。</param>
    /// <param name="outputPort">输出端口：ok / retry / fail。</param>
    /// <param name="message">处理结果消息。</param>
    /// <param name="ct">取消令牌。</param>
    public async ValueTask<IReadOnlyList<NodeSendResult>> EmitFromHandlerAsync(
        string handlerNodeId,
        string outputPort,
        PayloadMessage message,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handlerNodeId);

        var graph = CurrentGraph;
        var handler = graph.Nodes.FirstOrDefault(n => n.Id == handlerNodeId);
        if (handler is null || handler.NodeType != "handler")
        {
            return [NodeSendResult.Fail(SendStatus.InvalidNode, handlerNodeId, "不是处理器节点")];
        }

        var results = new List<NodeSendResult>();

        // 沿该输出端口的所有连线逐个下游派发；codec/transform 属于链路中间节点，需继续转发。
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<(string NodeId, string FromPort)>();

        foreach (var edge in graph.Edges.Where(e =>
                     e.From == handlerNodeId &&
                     string.Equals(e.FromPort, outputPort, StringComparison.Ordinal)))
        {
            pending.Enqueue((edge.To, edge.FromPort));
        }

        while (pending.Count > 0)
        {
            var (currentId, _) = pending.Dequeue();
            if (!visited.Add(currentId))
            {
                continue;
            }

            var target = graph.Nodes.FirstOrDefault(n => n.Id == currentId);
            if (target is null)
            {
                continue;
            }

            if (target.NodeType is "client" or "server")
            {
                results.Add(await SendAsync(target.Id, message, ct).ConfigureAwait(false));
                continue;
            }

            if (target.NodeType == "sink")
            {
                RecordEvent(new SessionEvent
                {
                    Kind = SessionEventKind.ConnectionClosed,
                    Direction = ConnectionDirection.Server,
                    SessionId = target.Get("sinkId"),
                    Detail = $"sink:{outputPort}",
                    TimestampTicks = DateTime.UtcNow.Ticks
                });
                results.Add(NodeSendResult.Sent(target.Id, 0, 0));
                continue;
            }

            if (target.NodeType == "transform")
            {
                // 变换节点：把消息继续沿其 out 传递
                foreach (var next in graph.Edges.Where(e => e.From == target.Id &&
                                                            string.Equals(e.FromPort, "out", StringComparison.Ordinal)))
                {
                    pending.Enqueue((next.To, "out"));
                }

                continue;
            }

            if (target.NodeType == "encoder")
            {
                // 编码器：把消息序列化成原始帧，继续传给下游设备
                foreach (var next in graph.Edges.Where(e => e.From == target.Id &&
                                                            string.Equals(e.FromPort, "out", StringComparison.Ordinal)))
                {
                    pending.Enqueue((next.To, "out"));
                }

                results.Add(NodeSendResult.Sent(target.Id, 0, 0));
                continue;
            }
        }

        if (results.Count == 0)
        {
            results.Add(NodeSendResult.Fail(
                SendStatus.NotReady, handlerNodeId, $"输出 '{outputPort}' 未连接任何下游"));
        }

        return results;
    }

    /// <summary>
    /// 模拟一次处理并路由：给处理器喂一条消息，按 <c>mode</c> 产生结果并沿对应输出下发。
    /// 用于页面调试与验证「设备上报 → 处理 → 结果回写」闭环。
    /// </summary>
    public async ValueTask<IReadOnlyList<NodeSendResult>> ProcessAndRouteAsync(
        string handlerNodeId,
        PayloadMessage input,
        CancellationToken ct = default)
    {
        var graph = CurrentGraph;
        var handler = graph.Nodes.FirstOrDefault(n => n.Id == handlerNodeId);
        if (handler is null || handler.NodeType != "handler")
        {
            return [NodeSendResult.Fail(SendStatus.InvalidNode, handlerNodeId, "不是处理器节点")];
        }

        var mode = handler.Get("mode");
        var port = mode switch
        {
            "fail" => "fail",
            _ => "ok"
        };

        // echo 模式把输入原样回传；其余模式产生一条结果消息
        var output = input.HasValue && mode == "echo"
            ? input
            : PayloadMessage.From(new HandlerResult(handlerNodeId, mode, port, mode), "handler-result");

        return await EmitFromHandlerAsync(handlerNodeId, port, output, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 给处理器喂一段文本，按 <c>mode</c> 产生结果并沿对应输出路由。
    /// 文本需能被该处理器下游设备的 codec 理解（echo 模式直接回传文本）。
    /// </summary>
    public async ValueTask<IReadOnlyList<NodeSendResult>> ProcessTextAsync(
        string handlerNodeId,
        string text,
        CancellationToken ct = default)
    {
        var graph = CurrentGraph;
        var handler = graph.Nodes.FirstOrDefault(n => n.Id == handlerNodeId);
        if (handler is null || handler.NodeType != "handler")
        {
            return [NodeSendResult.Fail(SendStatus.InvalidNode, handlerNodeId, "不是处理器节点")];
        }

        var mode = handler.Get("mode");
        var port = mode == "fail" ? "fail" : "ok";

        // 处理结果用下游设备的文本 codec 构造，确保能被编码后写回 socket。
        // 若 mode=echo，把输入文本原样回传；否则回传「处理后的文本」。
        var outputText = mode == "echo" ? text : $"[{port}] {text}";
        var message = BuildOutboundMessage(graph, handlerNodeId, port, outputText);
        return await EmitFromHandlerAsync(handlerNodeId, port, message, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 找到连到某个设备节点 tx 的上游<b>编码器</b>节点的 codecId。
    /// 编码器与解码器已拆分，设备的发送编码只取决于下行链路。
    /// </summary>
    private string? FindCodecForDevice(OrchestrationGraph graph, GraphNode device)
    {
        // 设备 tx ← 某节点 out：该节点应是 codec（RawFrame 输出）
        var edge = graph.Edges.FirstOrDefault(e =>
            string.Equals(e.To, device.Id, StringComparison.Ordinal) &&
            string.Equals(e.ToPort, "tx", StringComparison.Ordinal));
        if (edge is null)
        {
            return null;
        }

        var upstream = graph.Nodes.FirstOrDefault(n => n.Id == edge.From);
        if (upstream is null)
        {
            return null;
        }

        if (upstream.NodeType != "encoder")
        {
            return null;
        }

        var codecId = upstream.Get("codecId").Trim();
        return codecId.Length == 0 ? null : codecId;
    }

    /// <summary>
    /// 为指定输出端口的下游设备构造一条可编码的文本消息。
    /// 处理器自身不绑定 codec，实际编码由下游设备的 codec 完成。
    /// </summary>
    private PayloadMessage BuildOutboundMessage(
        OrchestrationGraph graph,
        string handlerNodeId,
        string outputPort,
        string text)
    {
        var edge = graph.Edges.FirstOrDefault(e =>
            e.From == handlerNodeId && string.Equals(e.FromPort, outputPort, StringComparison.Ordinal));
        var downstream = edge is null ? null : graph.Nodes.FirstOrDefault(n => n.Id == edge.To);

        if (downstream is not null && downstream.NodeType is "client" or "server")
        {
            var codecId = FindCodecForDevice(graph, downstream) ?? "";
            var reg = _codecs.FirstOrDefault(c => string.Equals(c.CodecId, codecId, StringComparison.Ordinal));
            if (reg is not null)
            {
                try
                {
                    var codec = reg.Factory(PayloadCodecContext.CreateForStandalone(
                        codecId, downstream.Id, ConnectionDirection.Client));
                    if (codec is ITextPayloadCodec textCodec)
                    {
                        return textCodec.FromText(text);
                    }
                }
                catch (Exception)
                {
                    // 回落到通用结果消息，由下游编解码失败时如实报错。
                }
            }
        }

        return PayloadMessage.From(new HandlerResult(handlerNodeId, "text", outputPort, text), "handler-result");
    }

    /// <summary>
    /// 向某个设备节点（client / server）发送一条业务消息。
    /// <para>
    /// 流程：查节点 → 用节点自身 codec 把消息编码成帧载荷 → 写入 socket。
    /// client 写入当前连接；server 广播给该监听端点的全部入站会话。
    /// </para>
    /// <para>
    /// 返回 <see cref="SendStatus.Sent"/> 仅表示字节已交给内核，不代表设备已执行。
    /// </para>
    /// </summary>
    /// <param name="nodeId">目标设备节点 id。</param>
    /// <param name="message">业务消息；类型须与该节点 codec 约定一致。</param>
    /// <param name="ct">取消令牌。</param>
    public async ValueTask<NodeSendResult> SendAsync(
        string nodeId,
        PayloadMessage message,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);

        var graph = CurrentGraph;
        var node = graph.Nodes.FirstOrDefault(n => n.Id == nodeId);
        if (node is null || node.NodeType is not ("client" or "server"))
        {
            return NodeSendResult.Fail(
                SendStatus.InvalidNode, nodeId, $"节点 '{nodeId}' 不存在或不是设备节点");
        }

        if (!_running)
        {
            return NodeSendResult.Fail(SendStatus.NotReady, nodeId, "编排引擎尚未运行");
        }

        // 编解码器是独立节点：从设备 tx 的上游 codec 节点解析其 codecId
        var codecId = FindCodecForDevice(graph, node);
        if (codecId is null)
        {
            return NodeSendResult.Fail(
                SendStatus.NoCodec, nodeId, "该设备的发送通道未连接编码器节点（tx 的上游缺少 encoder）");
        }

        var registration = _codecs.FirstOrDefault(
            c => string.Equals(c.CodecId, codecId, StringComparison.Ordinal));
        if (registration is null)
        {
            return NodeSendResult.Fail(
                SendStatus.NoCodec, nodeId, $"编解码器 '{codecId}' 未注册");
        }

        byte[] payload;
        try
        {
            var codec = registration.Factory(PayloadCodecContext.CreateForStandalone(
                codecId,
                nodeId,
                node.NodeType == "client" ? ConnectionDirection.Client : ConnectionDirection.Server));

            // 处理结果消息（HandlerResult）携带文本；若 codec 只认自己的消息类型，
            // 用 ITextPayloadCodec 把文本包装成该 codec 期望的类型再编码。
            var toEncode = message;
            if (message.HasValue && message.As<object>() is HandlerResult hr && codec is ITextPayloadCodec tc)
            {
                toEncode = tc.FromText(hr.Text);
            }

            var buffer = new System.Buffers.ArrayBufferWriter<byte>(256);
            codec.Encode(toEncode, buffer);
            payload = buffer.WrittenSpan.ToArray();
        }
        catch (Exception ex)
        {
            return NodeSendResult.Fail(
                SendStatus.EncodeFailed, nodeId, ex.GetType().Name + ": " + ex.Message);
        }

        try
        {
            var sessionId = node.NodeType == "client"
                ? (string.IsNullOrWhiteSpace(node.Get("deviceId")) ? node.Id : node.Get("deviceId"))
                : (string.IsNullOrWhiteSpace(node.Get("listenerId")) ? node.Id : node.Get("listenerId"));

            if (!_sessions.TryGetValue(sessionId, out var target))
            {
                return NodeSendResult.Fail(SendStatus.NotReady, nodeId, $"会话 '{sessionId}' 尚未启动");
            }

            if (node.NodeType == "client")
            {
                if (target.GetChannelState(sessionId) != LinkState.Ready)
                {
                    return NodeSendResult.Fail(SendStatus.NotReady, nodeId, "客户端链路未就绪");
                }

                var sentResult = await target.SendFrameAsync(sessionId, payload, ct).ConfigureAwait(false);
                return sentResult.Written
                    ? NodeSendResult.Sent(nodeId, payload.Length, 1)
                    : NodeSendResult.Fail(SendStatus.WriteFailed, nodeId, sentResult.ErrorCode ?? "write-failed");
            }

            // server：广播给该 Session 该通道的全部活动连接
            var count = target.GetConnectionCount(sessionId);
            if (count == 0)
            {
                return NodeSendResult.Fail(SendStatus.NotReady, nodeId, "该通道当前没有活动连接");
            }

            var written = await target.SendFrameAsync(sessionId, payload, ct).ConfigureAwait(false);
            return written.Written
                ? NodeSendResult.Sent(nodeId, payload.Length, 1)
                : NodeSendResult.Fail(SendStatus.WriteFailed, nodeId, written.ErrorCode ?? "write-failed");
        }
        catch (Exception ex)
        {
            return NodeSendResult.Fail(SendStatus.WriteFailed, nodeId, ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>
    /// 向设备节点发送一段文本。仅当该节点的 codec 实现 <see cref="ITextPayloadCodec"/> 时可用；
    /// 否则返回 <see cref="SendStatus.EncodeFailed"/> 并说明原因。
    /// </summary>
    public async ValueTask<NodeSendResult> SendTextAsync(string nodeId, string text, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);

        var graph = CurrentGraph;
        var node = graph.Nodes.FirstOrDefault(n => n.Id == nodeId);
        if (node is null || node.NodeType is not ("client" or "server"))
        {
            return NodeSendResult.Fail(SendStatus.InvalidNode, nodeId, $"节点 '{nodeId}' 不存在或不是设备节点");
        }

        // 编解码器是独立节点：从设备 tx 的上游 codec 节点解析
        var codecId = FindCodecForDevice(graph, node);
        if (codecId is null)
        {
            return NodeSendResult.Fail(
                SendStatus.NoCodec, nodeId, "该设备的发送通道未连接编码器节点");
        }

        var registration = _codecs.FirstOrDefault(
            c => string.Equals(c.CodecId, codecId, StringComparison.Ordinal));
        if (registration is null)
        {
            return NodeSendResult.Fail(SendStatus.NoCodec, nodeId, $"编解码器 '{codecId}' 未注册");
        }

        IPayloadCodec codec;
        try
        {
            codec = registration.Factory(PayloadCodecContext.CreateForStandalone(
                codecId,
                nodeId,
                node.NodeType == "client" ? ConnectionDirection.Client : ConnectionDirection.Server));
        }
        catch (Exception ex)
        {
            return NodeSendResult.Fail(SendStatus.EncodeFailed, nodeId, ex.GetType().Name + ": " + ex.Message);
        }

        if (codec is not ITextPayloadCodec textCodec)
        {
            return NodeSendResult.Fail(
                SendStatus.EncodeFailed,
                nodeId,
                $"编解码器 '{codecId}' 未实现 ITextPayloadCodec，无法从纯文本构造消息");
        }

        return await SendAsync(nodeId, textCodec.FromText(text), ct).ConfigureAwait(false);
    }

    /// <summary>当前运行时状态快照。</summary>
    public OrchestrationStatus Status()
    {
        var graph = CurrentGraph;

        if (!_running || _sessions.Count == 0)
        {
            return new OrchestrationStatus(
                false, _revision,
                graph.Nodes.Count(n => n.NodeType == "client"),
                graph.Nodes.Count(n => n.NodeType == "server"),
                0, 0, [], [.. _events], _lastError);
        }

        var nodes = new List<NodeStatus>(graph.Nodes.Count);
        var ready = 0;
        var sessionCount = 0;

        foreach (var node in graph.Nodes)
        {
            if (node.NodeType is not ("client" or "server"))
            {
                // 协议/编解码器/变换/处理器/出口：静态节点，只回显类型与标识。
                nodes.Add(new NodeStatus(node.Id, node.NodeType, "Static", 0, 0, 0, node.Label));
                continue;
            }

            if (node.NodeType == "client")
            {
                var sessionId = string.IsNullOrWhiteSpace(node.Get("deviceId")) ? node.Id : node.Get("deviceId");
                if (_sessions.TryGetValue(sessionId, out var client))
                {
                    var state = client.GetChannelState(sessionId);
                    if (state == LinkState.Ready)
                    {
                        ready++;
                    }

                    nodes.Add(new NodeStatus(
                        node.Id, "client", state.ToString(), client.GetChannelEpoch(sessionId), 0, 0, sessionId));
                }
                else
                {
                    nodes.Add(new NodeStatus(node.Id, "client", "Absent", 0, 0, 0, sessionId));
                }

                continue;
            }

            var serverSessionId = string.IsNullOrWhiteSpace(node.Get("listenerId")) ? node.Id : node.Get("listenerId");
            var count = 0;
            var port = 0;
            if (_sessions.TryGetValue(serverSessionId, out var server))
            {
                count = server.GetConnectionCount(serverSessionId);
                port = server.GetBoundPort(serverSessionId);
            }

            sessionCount += count;
            nodes.Add(new NodeStatus(
                node.Id, "server", port > 0 ? "Listening" : "Absent", 0, count, port, serverSessionId));
        }

        return new OrchestrationStatus(
            true, _revision,
            graph.Nodes.Count(n => n.NodeType == "client"),
            graph.Nodes.Count(n => n.NodeType == "server"),
            ready, sessionCount, nodes, [.. _events], _lastError);
    }

    internal void RecordEvent(in SessionEvent e)
    {
        var target = e.SessionId ?? e.ChannelId;
        _events.Enqueue(new EventEntry(
            e.Kind.ToString(),
            e.Direction.ToString(),
            target,
            e.Epoch,
            e.Detail));

        while (_events.Count > 200 && _events.TryDequeue(out _))
        {
        }
    }

    // ---- INodeTypeCatalogView：供节点类型校验「某项是否已注册」 ----

    /// <inheritdoc />
    public bool HasKind(string kindId) => _protocolMap.ContainsKey(kindId);

    /// <inheritdoc />
    public bool HasCodec(string codecId) => _codecs.Any(c => string.Equals(c.CodecId, codecId, StringComparison.Ordinal));

    /// <inheritdoc />
    public bool HasTransform(string transformId) =>
        _transforms.Any(t => string.Equals(t.Id, transformId, StringComparison.Ordinal));

    /// <inheritdoc />
    public bool HasHandler(string handlerId) =>
        _handlers.Any(h => string.Equals(h.Id, handlerId, StringComparison.Ordinal));

    /// <inheritdoc />
    public bool HasSink(string sinkId) =>
        _sinks.Any(s => string.Equals(s.Id, sinkId, StringComparison.Ordinal));

    public async ValueTask DisposeAsync()
    {
        foreach (var session in _sessions.Values.ToArray())
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }

        _sessions.Clear();
        _running = false;
        _gate.Dispose();
    }
}

/// <summary>圆环缓冲部分：让引擎同时充当节点类型校验所需的注册表视图。</summary>
internal sealed class OrchestrationObserver : ISessionObserver
{
    private readonly OrchestrationEngine _engine;

    public OrchestrationObserver(OrchestrationEngine engine) => _engine = engine;

    public void OnEvent(in SessionEvent e) => _engine.RecordEvent(e);
}
