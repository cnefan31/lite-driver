using System.Globalization;
using System.Text.Json;
using global::LiteDriver.Configuration;

namespace LiteDriver.Orchestration;

/// <summary>
/// 把编排图编译成一组 <see cref="SessionDescriptor"/> 与链路拓扑。
/// <para>
/// 编译是纯函数、不碰网络，因此能在应用前一次性报出全部问题并定位到节点/连线。
/// 连接合法性完全由<b>端口类型</b>决定，不在编译器里硬编码节点种类判断。
/// </para>
/// </summary>
public static class GraphCompiler
{
    /// <summary>编译编排图。</summary>
    /// <param name="graph">要编译的编排图。</param>
    /// <param name="knownKinds">宿主已注册的协议种类 id 集合。</param>
    /// <param name="nodeTypes">节点类型目录，缺省用内置八种。</param>
    /// <param name="catalogView">供节点自定义校验使用的目录视图。</param>
    /// <param name="kindFields">
    /// 各协议种类的参数键（来自注册时的 <c>ProtocolField</c> 声明）。
    /// 编译时据此把节点上对应的设置项提取成 <c>KindSettings</c>，
    /// 否则前端配了参数也传不到 Session——声明与实现就脱节了。
    /// </param>
    /// <returns>编译结果：是否通过、会话描述、问题列表与拓扑。</returns>
    public static CompileResult Compile(
        OrchestrationGraph graph,
        IReadOnlyCollection<string> knownKinds,
        NodeTypeCatalog? nodeTypes = null,
        INodeTypeCatalogView? catalogView = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? kindFields = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(knownKinds);

        // 先迁移旧图，使后续逻辑只需处理新格式。
        GraphMigration.Migrate(graph);

        var types = nodeTypes ?? DefaultNodeTypes();

        var issues = new List<CompileIssue>();
        var nodeMap = new Dictionary<string, GraphNode>(StringComparer.Ordinal);

        // ---- 1) 节点标识与类型 ----
        foreach (var node in graph.Nodes)
        {
            if (string.IsNullOrWhiteSpace(node.Id))
            {
                issues.Add(new CompileIssue("node_id_empty", "存在缺少 Id 的节点", null));
                continue;
            }

            if (!nodeMap.TryAdd(node.Id, node))
            {
                issues.Add(new CompileIssue("node_id_duplicate", $"节点 Id '{node.Id}' 重复", node.Id));
            }
        }

        if (issues.Count > 0)
        {
            return new CompileResult(false, null, issues, [], []);
        }

        // nodeMap 就绪后再构造视图，使其能回答「某节点有哪些端口」，
        // 供占位节点这类端口代理解析其绑定目标。
        var view = catalogView ?? new KindOnlyView(knownKinds, types, nodeMap);

        foreach (var node in graph.Nodes)
        {
            if (string.IsNullOrWhiteSpace(node.NodeType))
            {
                issues.Add(new CompileIssue("node_type_empty", $"节点 '{node.Label}' 缺少类型", node.Id));
                continue;
            }

            var type = types.Find(node.NodeType);
            if (type is null)
            {
                issues.Add(new CompileIssue(
                    "node_type_unknown", $"节点 '{node.Label}' 的类型 '{node.NodeType}' 未注册", node.Id));
                continue;
            }

            // 端口代理（占位）不生成设备，但仍需校验其绑定是否有效
            var error = type.Validate(node, view);
            if (error is not null)
            {
                issues.Add(new CompileIssue("node_invalid", $"节点 '{node.Label}'：{error}", node.Id));
                continue;
            }

            // 端口代理还需校验绑定目标是否真实存在
            if (type.IsLayoutOnly &&
                !TryResolveProxy(node, types, nodeMap, view, out var tn, out var tp))
            {
                issues.Add(new CompileIssue(
                    "node_invalid",
                    $"节点 '{node.Label}'：绑定的端口 '{node.Get(BuiltInNodeTypes.PlaceholderType.TargetNodeKey)}.{node.Get(BuiltInNodeTypes.PlaceholderType.TargetPortKey)}' 不存在",
                    node.Id));
            }
        }

        // ---- 2) 连线：先把经过「端口代理」（占位节点）的端点解析成真实端口 ----
        var effectiveEdges = new List<GraphEdge>(graph.Edges.Count);
        foreach (var edge in graph.Edges)
        {
            var fromId = edge.From;
            var fromPort = edge.FromPort;
            var toId = edge.To;
            var toPort = edge.ToPort;
            var ok = true;

            if (nodeMap.TryGetValue(edge.From, out var fromNode) &&
                types.Find(fromNode.NodeType) is { } ft && ft.IsLayoutOnly)
            {
                if (!TryResolveProxy(fromNode, types, nodeMap, view, out var tNode, out var tPort))
                {
                    issues.Add(new CompileIssue(
                        "placeholder_unbound",
                        $"占位节点 '{fromNode.Label}' 未绑定有效的输出端口", fromNode.Id));
                    ok = false;
                }
                else
                {
                    fromId = tNode;
                    fromPort = tPort;
                }
            }

            if (ok && nodeMap.TryGetValue(edge.To, out var toNode) &&
                types.Find(toNode.NodeType) is { } tt && tt.IsLayoutOnly)
            {
                if (!TryResolveProxy(toNode, types, nodeMap, view, out var pNode, out var pPort))
                {
                    issues.Add(new CompileIssue(
                        "placeholder_unbound",
                        $"占位节点 '{toNode.Label}' 未绑定有效的输入端口", toNode.Id));
                    ok = false;
                }
                else
                {
                    toId = pNode;
                    toPort = pPort;
                }
            }

            if (!ok)
            {
                continue;
            }

            effectiveEdges.Add(new GraphEdge
            {
                Id = edge.Id,
                From = fromId,
                FromPort = fromPort,
                To = toId,
                ToPort = toPort
            });
        }

        // 同一输入端口只能接一条线；经代理解析后可能出现重复，需显式报出
        var inputOwners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in effectiveEdges)
        {
            var key = e.To + "\u0000" + e.ToPort;
            if (inputOwners.ContainsKey(key))
            {
                issues.Add(new CompileIssue(
                    "input_port_conflict",
                    $"输入端口 '{e.To}.{e.ToPort}' 已有一条连线，同一输入端口只能接一条",
                    e.To));
            }
            else
            {
                inputOwners[key] = e.Id;
            }
        }

        foreach (var edge in effectiveEdges)
        {
            if (!nodeMap.TryGetValue(edge.From, out var from))
            {
                issues.Add(new CompileIssue("edge_from_missing", $"连线起点 '{edge.From}' 不存在", edge.From));
                continue;
            }

            if (!nodeMap.TryGetValue(edge.To, out var to))
            {
                issues.Add(new CompileIssue("edge_to_missing", $"连线终点 '{edge.To}' 不存在", edge.To));
                continue;
            }

            var fromType = types.Find(from.NodeType);
            var toType = types.Find(to.NodeType);
            if (fromType is null || toType is null)
            {
                continue;
            }

            var outPort = fromType.Ports.FirstOrDefault(
                p => p.Direction == PortDirection.Output &&
                     string.Equals(p.Id, edge.FromPort, StringComparison.Ordinal));
            var inPort = toType.Ports.FirstOrDefault(
                p => p.Direction == PortDirection.Input &&
                     string.Equals(p.Id, edge.ToPort, StringComparison.Ordinal));

            if (outPort is null)
            {
                // 方向错误最常见：把连线接反了。给出可操作的提示。
                var reversed = fromType.Ports.Any(
                    p => p.Direction == PortDirection.Input && p.Id == edge.FromPort);
                issues.Add(new CompileIssue(
                    "edge_port_missing",
                    reversed
                        ? $"连线方向错误：'{from.Label}.{edge.FromPort}' 是输入端口，连线必须从输出端口出发"
                        : $"节点 '{from.Label}' 没有输出端口 '{edge.FromPort}'（连线起点必须是输出端口）",
                    from.Id));
                continue;
            }

            if (inPort is null)
            {
                var reversed = toType.Ports.Any(
                    p => p.Direction == PortDirection.Output && p.Id == edge.ToPort);
                issues.Add(new CompileIssue(
                    "edge_port_missing",
                    reversed
                        ? $"连线方向错误：'{to.Label}.{edge.ToPort}' 是输出端口，连线必须指向输入端口"
                        : $"节点 '{to.Label}' 没有输入端口 '{edge.ToPort}'（连线终点必须是输入端口）",
                    to.Id));
                continue;
            }

            if (!PortSpec.TypesCompatible(outPort.DataType, inPort.DataType))
            {
                issues.Add(new CompileIssue(
                    "edge_type_mismatch",
                    $"类型不匹配：'{from.Label}.{outPort.Id}' 输出 {outPort.DataType}，" +
                    $"而 '{to.Label}.{inPort.Id}' 要求 {inPort.DataType}；中间需要一个转换节点（如解码器/编码器）",
                    to.Id));
            }
        }

        // ---- 3) 必连端口 + 链路完整性 ----
        CheckRequiredPorts(graph, types, effectiveEdges, issues);
        CheckNoCycles(graph, nodeMap, effectiveEdges, issues);

        if (issues.Count > 0)
        {
            return new CompileResult(false, null, issues, [], []);
        }

        // ---- 4) 生成 Session 描述与拓扑 ----
        return BuildConfig(graph, types, knownKinds, effectiveEdges, issues, kindFields);
    }

    /// <summary>默认节点类型目录（八个内置类型，其中 placeholder 仅作布局代理）。</summary>
    public static NodeTypeCatalog DefaultNodeTypes() => new NodeTypeCatalog()
        .Register(new BuiltInNodeTypes.ClientType())
        .Register(new BuiltInNodeTypes.DecoderType())
        .Register(new BuiltInNodeTypes.EncoderType())
        .Register(new BuiltInNodeTypes.ServerType())
        .Register(new BuiltInNodeTypes.TransformType())
        .Register(new BuiltInNodeTypes.HandlerType())
        .Register(new BuiltInNodeTypes.SinkType())
        .Register(new BuiltInNodeTypes.PlaceholderType());

    /// <summary>
    /// 按协议种类的参数声明，从节点设置里提取该种类的私有参数。
    /// <para>
    /// 返回 <c>null</c> 表示该种类没有声明参数，或节点一个都没填——此时不下发
    /// <c>KindSettings</c>，由种类自身用默认值。
    /// </para>
    /// 只提取声明过的键，避免把 <c>kindId</c>、<c>endpoints</c> 这类通用设置误当成协议参数。
    /// </summary>
    private static JsonElement? ExtractKindSettings(
        GraphNode node,
        string kindId,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? kindFields)
    {
        if (kindFields is null || !kindFields.TryGetValue(kindId, out var keys) || keys.Count == 0)
        {
            return null;
        }

        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            var any = false;
            foreach (var key in keys)
            {
                if (!node.Settings.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                // 统一按「数字能解析就写数字、true/false 写布尔、其余写字符串」下发给种类，
                // 这样 KindSettingsReader 的 GetInt/GetBool 都能直接读到。
                if (int.TryParse(value, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var asInt))
                {
                    writer.WriteNumber(key, asInt);
                }
                else if (bool.TryParse(value, out var asBool))
                {
                    writer.WriteBoolean(key, asBool);
                }
                else
                {
                    writer.WriteString(key, value);
                }

                any = true;
            }

            writer.WriteEndObject();
            if (!any)
            {
                return null;
            }
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    /// <summary>检查每条链路的必连端口是否都有连线。</summary>
    private static void CheckRequiredPorts(
        OrchestrationGraph graph,
        NodeTypeCatalog types,
        IReadOnlyList<GraphEdge> edges,
        List<CompileIssue> issues)
    {
        foreach (var node in graph.Nodes)
        {
            var type = types.Find(node.NodeType);
            if (type is null)
            {
                continue;
            }

            foreach (var port in type.Ports)
            {
                if (!port.Required || port.Direction != PortDirection.Input)
                {
                    continue;
                }

                // 用解析后的边判断：占位节点代理的连线也算作该端口已连接
                var connected = edges.Any(e =>
                    string.Equals(e.To, node.Id, StringComparison.Ordinal) &&
                    string.Equals(e.ToPort, port.Id, StringComparison.Ordinal));

                if (!connected)
                {
                    issues.Add(new CompileIssue(
                        "port_required_unconnected",
                        $"{type.DisplayName} '{node.Label}' 的必连输入 '{port.Label}' 未连接",
                        node.Id));
                }
            }
        }
    }

    /// <summary>检查环路：链路必须是有向无环图，否则运行时转发会自激。</summary>
    private static void CheckNoCycles(
        OrchestrationGraph graph,
        IReadOnlyDictionary<string, GraphNode> nodeMap,
        IReadOnlyList<GraphEdge> edges,
        List<CompileIssue> issues)
    {
        var adjacency = graph.Nodes.ToDictionary(
            n => n.Id,
            _ => new List<string>(),
            StringComparer.Ordinal);

        foreach (var e in edges)
        {
            // 回写边不算「数据回流」：设备把处理结果写回 socket 是正当闭环。
            // · 目标端口是设备 tx —— 设备写入通道，与 out 上报是两条独立单向通道
            // · 目标是编码器 —— 下行链路入口，与解码器所在的上行链路互不相干
            // 这些边都不构成运行时自激，应从环路判定中排除。
            var toNode = graph.Nodes.FirstOrDefault(n => n.Id == e.To);
            if (string.Equals(e.ToPort, "tx", StringComparison.Ordinal) ||
                (toNode is not null && toNode.NodeType == "encoder"))
            {
                continue;
            }

            if (adjacency.TryGetValue(e.From, out var list))
            {
                list.Add(e.To);
            }
        }

        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var done = new HashSet<string>(StringComparer.Ordinal);

        foreach (var id in adjacency.Keys)
        {
            if (HasCycle(id, adjacency, visiting, done, out var culprit))
            {
                var label = nodeMap.TryGetValue(culprit, out var n) ? n.Label : culprit;
                issues.Add(new CompileIssue("graph_cycle", $"链路存在环路，经过节点 '{label}'", culprit));
                return;
            }
        }
    }

    private static bool HasCycle(
        string id,
        Dictionary<string, List<string>> adjacency,
        HashSet<string> visiting,
        HashSet<string> done,
        out string culprit)
    {
        culprit = id;
        if (done.Contains(id))
        {
            return false;
        }

        if (!visiting.Add(id))
        {
            return true;
        }

        foreach (var next in adjacency[id])
        {
            if (HasCycle(next, adjacency, visiting, done, out culprit))
            {
                return true;
            }
        }

        visiting.Remove(id);
        done.Add(id);
        return false;
    }

    private static CompileResult BuildConfig(
        OrchestrationGraph graph,
        NodeTypeCatalog types,
        IReadOnlyCollection<string> knownKinds,
        IReadOnlyList<GraphEdge> edges,
        List<CompileIssue> issues,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? kindFields)
    {
        // 每个 client / server 节点编译成一个独立的 Session（对应一台设备）。
        // 编排层不再产出「设备数组 + 监听数组」，因为 Session 自己持有它的通道。
        var sessions = new List<SessionDescriptor>();
        var topology = new List<FlowLink>();
        var usedSessionIds = new HashSet<string>(StringComparer.Ordinal);

        // 编解码器/处理器/变换/出口节点在链路上传递，仅用于生成拓扑描述。
        foreach (var node in graph.Nodes)
        {
            switch (node.NodeType)
            {
                case "client":
                {
                    // 协议与编解码器是节点自身属性
                    var kindId = node.Get("kindId").Trim();
                    if (kindId.Length == 0 || !knownKinds.Contains(kindId))
                    {
                        break; // 已在节点校验中报告
                    }

                    var codecId = node.Get("codecId").Trim();

                    var sessionId = string.IsNullOrWhiteSpace(node.Get("deviceId"))
                        ? node.Id
                        : node.Get("deviceId").Trim();
                    if (!usedSessionIds.Add(sessionId))
                    {
                        issues.Add(new CompileIssue("session_id_duplicate", $"会话标识 '{sessionId}' 重复", node.Id));
                        break;
                    }

                    var endpoints = new List<EndpointDescriptor>();
                    var eps = node.GetLines("endpoints");
                    for (var i = 0; i < eps.Length; i++)
                    {
                        if (!TryParseEndpoint(eps[i], out var host, out var port, out _))
                        {
                            continue;
                        }

                        endpoints.Add(new EndpointDescriptor { Host = host, Port = port, EndpointId = $"ep{i}" });
                    }

                    // 客户端节点 = 单通道 Session，通道方向为 Client。
                    sessions.Add(new SessionDescriptor
                    {
                        SessionId = sessionId,
                        KindId = kindId,
                        CodecId = codecId.Length == 0 ? null : codecId,
                        // 协议私有参数必须真正下发，否则前端配了也不生效。
                        KindSettings = ExtractKindSettings(node, kindId, kindFields),
                        Heartbeat = new HeartbeatOptions
                        {
                            Enabled = node.GetBool("heartbeatEnabled"),
                            IntervalMs = Math.Clamp(node.GetInt("heartbeatIntervalMs", 5_000), 1, 3_600_000),
                            Misses = Math.Clamp(node.GetInt("heartbeatMisses", 3), 1, 100),
                            SilentMs = Math.Clamp(node.GetInt("heartbeatSilentMs", 20_000), 0, 3_600_000),
                            ResponseTimeoutMs = Math.Clamp(
                                node.GetInt("heartbeatResponseTimeoutMs", 2_000), 1, 600_000)
                        },
                        Channels =
                        [
                            new ChannelDescriptor
                            {
                                ChannelId = sessionId,
                                Direction = ChannelDirection.Client,
                                Endpoints = [.. endpoints],
                                Retry = new RetryOptions
                                {
                                    InitialMs = Math.Clamp(node.GetInt("retryInitialMs", 500), 1, 600_000),
                                    MaxMs = Math.Clamp(node.GetInt("retryMaxMs", 30_000), 1, 3_600_000),
                                    ConnectTimeoutMs = Math.Clamp(node.GetInt("connectTimeoutMs", 3_000), 100, 600_000),
                                    Jitter = 0.2
                                }
                            }
                        ]
                    });
                    break;
                }

                case "server":
                {
                    var kindId = node.Get("kindId").Trim();
                    if (kindId.Length == 0 || !knownKinds.Contains(kindId))
                    {
                        break;
                    }

                    var codecId = node.Get("codecId").Trim();

                    var sessionId = string.IsNullOrWhiteSpace(node.Get("listenerId"))
                        ? node.Id
                        : node.Get("listenerId").Trim();
                    if (!usedSessionIds.Add(sessionId))
                    {
                        issues.Add(new CompileIssue("session_id_duplicate", $"会话标识 '{sessionId}' 重复", node.Id));
                        break;
                    }

                    var host = node.Get("host").Trim();

                    // 服务端节点 = 单通道 Session，通道方向为 Server。
                    sessions.Add(new SessionDescriptor
                    {
                        SessionId = sessionId,
                        KindId = kindId,
                        CodecId = codecId.Length == 0 ? null : codecId,
                        // 协议私有参数必须真正下发，否则前端配了也不生效。
                        KindSettings = ExtractKindSettings(node, kindId, kindFields),
                        Heartbeat = new HeartbeatOptions
                        {
                            Enabled = node.GetBool("heartbeatEnabled"),
                            IntervalMs = Math.Clamp(node.GetInt("heartbeatIntervalMs", 5_000), 1, 3_600_000),
                            Misses = Math.Clamp(node.GetInt("heartbeatMisses", 3), 1, 100),
                            SilentMs = Math.Clamp(node.GetInt("heartbeatSilentMs", 20_000), 0, 3_600_000),
                            ResponseTimeoutMs = Math.Clamp(
                                node.GetInt("heartbeatResponseTimeoutMs", 2_000), 1, 600_000)
                        },
                        Channels =
                        [
                            new ChannelDescriptor
                            {
                                ChannelId = sessionId,
                                Direction = ChannelDirection.Server,
                                Host = host.Length == 0 ? "0.0.0.0" : host,
                                Port = Math.Clamp(node.GetInt("port", 0), 0, 65535),
                                AcceptMode = string.Equals(node.Get("sessionMode"), "multi", StringComparison.Ordinal)
                                    ? ListenerSessionMode.Multi
                                    : ListenerSessionMode.Replace,
                                MaxConnections = Math.Clamp(node.GetInt("maxSessions", 64), 1, 1024)
                            }
                        ]
                    });
                    break;
                }
            }
        }

        // 端口冲突（非 0 端口）：编排层仍做这一项静态检查，让用户在图里就发现问题，
        // 而不是等到运行时 bind 失败。Session 本身不做跨会话仲裁。
        var ports = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var session in sessions)
        {
            foreach (var channel in session.Channels)
            {
                if (channel.Direction != ChannelDirection.Server || channel.Port == 0)
                {
                    continue;
                }

                var key = channel.Host + ":" + channel.Port.ToString(CultureInfo.InvariantCulture);
                if (ports.TryGetValue(key, out var owner))
                {
                    issues.Add(new CompileIssue(
                        "channel_port_conflict", $"监听地址 {key} 与 '{owner}' 冲突", session.SessionId));
                }
                else
                {
                    ports[key] = session.SessionId;
                }
            }
        }

        // 链路拓扑：从每个客户端/服务端出发，沿连线走一遍，记录节点序列。
        foreach (var node in graph.Nodes)
        {
            if (node.NodeType is not ("client" or "server"))
            {
                continue;
            }

            var outPort = "out";
            var path = new List<string> { node.Id };
            var current = node.Id;
            var guard = 0;

            while (guard++ < 64)
            {
                var edge = edges.FirstOrDefault(e =>
                    string.Equals(e.From, current, StringComparison.Ordinal) &&
                    (current != node.Id || string.Equals(e.FromPort, outPort, StringComparison.Ordinal)));

                if (edge is null)
                {
                    break;
                }

                var nextNode = graph.Nodes.FirstOrDefault(n => n.Id == edge.To);
                if (nextNode is null)
                {
                    break;
                }

                path.Add(nextNode.Id);
                current = nextNode.Id;

                if (nextNode.NodeType is "handler" or "sink")
                {
                    break;
                }
            }

            topology.Add(new FlowLink(node.Id, [.. path]));
        }

        if (issues.Count > 0)
        {
            return new CompileResult(false, null, issues, [], []);
        }

        return new CompileResult(true, [.. sessions], issues, topology, graph.Edges.Select(e => e.Id).ToArray());
    }

    /// <summary>解析 <c>host:port</c>，支持 <c>[::1]:502</c>。</summary>
    public static bool TryParseEndpoint(string? text, out string host, out int port, out string? error)
    {
        host = "";
        port = 0;
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "端点为空";
            return false;
        }

        var value = text.Trim();
        string hostPart;
        string portPart;

        if (value.StartsWith('['))
        {
            var close = value.IndexOf(']');
            if (close < 0)
            {
                error = "IPv6 地址缺少 ']'";
                return false;
            }

            hostPart = value[1..close];
            var rest = value[(close + 1)..];
            if (!rest.StartsWith(':'))
            {
                error = "缺少端口（应形如 [::1]:502）";
                return false;
            }

            portPart = rest[1..];
        }
        else
        {
            var index = value.LastIndexOf(':');
            if (index <= 0 || index == value.Length - 1)
            {
                error = "应形如 host:port";
                return false;
            }

            hostPart = value[..index];
            portPart = value[(index + 1)..];
        }

        if (hostPart.Length == 0)
        {
            error = "主机为空";
            return false;
        }

        if (!int.TryParse(portPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            error = $"端口 '{portPart}' 不是数字";
            return false;
        }

        if (parsed is < 1 or > 65535)
        {
            error = $"端口 {parsed} 越界（1..65535）";
            return false;
        }

        host = hostPart;
        port = parsed;
        return true;
    }

    /// <summary>
    /// 解析「端口代理」（占位节点）绑定的真实节点与端口。
    /// 返回 <c>false</c> 表示未绑定或绑定目标不存在。
    /// </summary>
    private static bool TryResolveProxy(
        GraphNode proxy,
        NodeTypeCatalog types,
        IReadOnlyDictionary<string, GraphNode> nodeMap,
        INodeTypeCatalogView view,
        out string targetNodeId,
        out string targetPortId)
    {
        targetNodeId = "";
        targetPortId = "";
        var nid = proxy.Get(BuiltInNodeTypes.PlaceholderType.TargetNodeKey).Trim();
        var pid = proxy.Get(BuiltInNodeTypes.PlaceholderType.TargetPortKey).Trim();
        if (nid.Length == 0 || pid.Length == 0)
        {
            return false;
        }

        if (!nodeMap.TryGetValue(nid, out var target))
        {
            return false;
        }

        var targetType = types.Find(target.NodeType);
        if (targetType is null)
        {
            return false;
        }

        if (!targetType.PortsOf(target, view).Any(p => string.Equals(p.Id, pid, StringComparison.Ordinal)))
        {
            return false;
        }

        targetNodeId = nid;
        targetPortId = pid;
        return true;
    }

    /// <summary>编译器内部使用的目录视图：注册表 + 图上节点，可回答端口查询。</summary>
    private sealed class KindOnlyView : INodeTypeCatalogView
    {
        private readonly IReadOnlyCollection<string> _kinds;
        private readonly NodeTypeCatalog? _types;
        private readonly IReadOnlyDictionary<string, GraphNode>? _nodes;

        public KindOnlyView(
            IReadOnlyCollection<string> kinds,
            NodeTypeCatalog? types = null,
            IReadOnlyDictionary<string, GraphNode>? nodes = null)
        {
            _kinds = kinds;
            _types = types;
            _nodes = nodes;
        }

        /// <summary>解析某节点实例的端口，供占位节点镜像其绑定目标。</summary>
        public IReadOnlyList<PortSpec>? PortsOf(string nodeId)
        {
            if(_nodes is null || _types is null) return null;
            if(!_nodes.TryGetValue(nodeId, out var node)) return null;
            var t = _types.Find(node.NodeType);
            return t?.PortsOf(node, this);
        }

        public bool HasKind(string kindId) => _kinds.Contains(kindId);

        public bool HasCodec(string codecId) => true;

        public bool HasTransform(string transformId) => true;

        public bool HasHandler(string handlerId) => true;

        public bool HasSink(string sinkId) => true;
    }
}

/// <summary>一条从链路端点出发的消息流路径（节点 id 序列），供诊断与前端展示。</summary>
public sealed record FlowLink(string SourceNodeId, IReadOnlyList<string> Path);
