using System.Net;
using System.Text;
using System.Text.Json;
using LiteDriver.Configuration;
using LiteDriver.Protocol;
using NanoServer;
using NanoServer.Http;

namespace LiteDriver.Orchestration.Editor;

/// <summary>会话编辑器服务选项。</summary>
public sealed class SessionEditorOptions
{
    /// <summary>监听地址。</summary>
    public string Host { get; set; } = "127.0.0.1";

    /// <summary>监听端口，0 表示由系统分配。</summary>
    public int Port { get; set; } = 8099;

    /// <summary>页面标题。</summary>
    public string Title { get; set; } = "LiteDriver 会话编排";

    /// <summary>
    /// 启动时加载的配置文件路径。<b>保存时写回这个路径</b>。
    /// 为空表示未关联文件，只能导出。
    /// </summary>
    public string? ConfigPath { get; set; }
}

/// <summary>
/// 多 Session 编排编辑器：画布上可放多个 Session 卡片与 transformer/placeholder
/// 等辅助卡片，并用连线表达数据流向。
/// <para>
/// 唯一事实来源是 <see cref="EditorDocument"/>：Sessions 为部署配置，
/// Canvas 为编排元信息。保存时整份写回启动时加载的文件。
/// </para>
/// </summary>
public sealed class SessionEditorServer : IAsyncDisposable
{
    private readonly SessionEditorOptions _options;
    private readonly IReadOnlyList<ProtocolRegistration> _protocols;
    private readonly IReadOnlyList<CodecRegistration> _codecs;
    private readonly object _gate = new();
    private NanoWebServer? _server;
    private string _pageHtml = "";
    private EditorDocument _document = new();
    private readonly string? _configPath;

    /// <summary>实际监听端口。</summary>
    public int Port { get; private set; }

    /// <summary>当前关联的配置文件路径。</summary>
    public string? ConfigPath => _configPath;

    /// <summary>创建编辑器服务。</summary>
    public SessionEditorServer(
        SessionEditorOptions options,
        IEnumerable<ProtocolRegistration> protocols,
        IEnumerable<CodecRegistration> codecs)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(protocols);

        _options = options;
        _protocols = [.. protocols];
        _codecs = [.. codecs];
        _configPath = string.IsNullOrWhiteSpace(options.ConfigPath)
            ? null
            : Path.GetFullPath(options.ConfigPath);

        if (_configPath is not null && File.Exists(_configPath))
        {
            _document = EditorDocument.Parse(File.ReadAllText(_configPath));
        }
    }

    /// <summary>当前文档快照。</summary>
    public EditorDocument CurrentDocument
    {
        get
        {
            lock (_gate)
            {
                return Clone(_document);
            }
        }
    }

    /// <summary>启动服务。</summary>
    public void Start()
    {
        var server = new NanoWebServer();
        foreach (var path in new[]
                 {
                     "/", "/index.html", "/api/health", "/api/document", "/api/save",
                     "/api/protocols", "/api/codecs", "/api/export", "/api/import", "/api/state"
                 })
        {
            server.AllowAnonymous(path);
        }

        server.Map("/", (req, res) => WritePageAsync(res));
        server.Map("/index.html", (req, res) => WritePageAsync(res));

        server.Map("/api/health", (req, res) => JsonAsync(res, new EditorEnvelope
        {
            Ok = true, FilePath = _configPath
        }));

        // 读取整份文档 + 可用协议/编解码器。
        server.Map("/api/document", (req, res) => JsonAsync(res, CurrentEnvelope()));
        server.Map("/api/protocols", (req, res) => JsonAsync(res, new EditorEnvelope
        {
            Ok = true,
            Protocols = [.. _protocols.Select(p => new ProtocolChoice(
                p.KindId, p.DisplayName, p.Description, [.. p.Fields]))]
        }));
        server.Map("/api/codecs", (req, res) => JsonAsync(res, new EditorEnvelope
        {
            Ok = true,
            Codecs = [.. _codecs.Select(c => new CodecChoice(c.CodecId, c.DisplayName, c.Description))]
        }));

        // 更新内存中的整份文档（页面编辑后点「应用」）。
        server.Map("/api/state", async (req, res) =>
        {
            try
            {
                var doc = await ReadDocumentAsync(req).ConfigureAwait(false);
                if (doc is null)
                {
                    await JsonAsync(res, CurrentEnvelope()).ConfigureAwait(false);
                    return;
                }

                lock (_gate)
                {
                    _document = doc;
                }

                await JsonAsync(res, CurrentEnvelope()).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await FailAsync(res, ex.Message).ConfigureAwait(false);
            }
        });

        // 原地保存：写回启动时加载的那个文件。
        server.Map("/api/save", async (req, res) =>
        {
            try
            {
                var doc = await ReadDocumentAsync(req).ConfigureAwait(false);
                var path = _configPath;
                if (path is null)
                {
                    await FailAsync(res, "启动时未指定配置文件，无法原地保存；请使用导出").ConfigureAwait(false);
                    return;
                }

                var toSave = doc ?? CurrentDocument;
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                await File.WriteAllTextAsync(path, toSave.ToJson() + Environment.NewLine).ConfigureAwait(false);
                lock (_gate)
                {
                    _document = toSave;
                }

                await JsonAsync(res, new EditorEnvelope
                {
                    Ok = true,
                    Document = toSave,
                    FilePath = path,
                    Save = new SaveResult(path, "已保存到 " + path)
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await FailAsync(res, ex.Message).ConfigureAwait(false);
            }
        });

        // 导出整份编排文档（含画布与连线），浏览器下载成文件。
        server.Map("/api/export", async (req, res) =>
        {
            var snapshot = CurrentDocument;
            // ?deploy=1 时导出纯部署配置（只有 sessions），方便直接上线。
            var deploy = string.Equals(req.QueryString["deploy"], "1", StringComparison.Ordinal);
            var json = deploy
                ? JsonSerializer.Serialize(snapshot.ToDeployable(), EditorJsonContext.Relaxed.SessionFileConfig)
                : snapshot.ToJson();
            var name = req.QueryString["name"];
            var fileName = string.IsNullOrWhiteSpace(name)
                ? (deploy ? "sessions.json" : "orchestration.json")
                : name + ".json";
            res.StatusCode = 200;
            res.ContentType = "application/json; charset=utf-8";
            res.AddHeader("Content-Disposition", "attachment; filename=\"" + fileName + "\"");
            var bytes = Encoding.UTF8.GetBytes(json);
            res.ContentLength64 = bytes.Length;
            await res.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            res.Close();
        });

        // 导入：整份文档或纯 sessions 配置都接受。
        server.Map("/api/import", async (req, res) =>
        {
            try
            {
                var body = await req.ReadBodyAsStringAsync(CancellationToken.None).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(body))
                {
                    await FailAsync(res, "请求体为空").ConfigureAwait(false);
                    return;
                }

                var doc = EditorDocument.Parse(body);
                lock (_gate)
                {
                    _document = doc;
                }

                await JsonAsync(res, CurrentEnvelope()).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await FailAsync(res, ex.Message).ConfigureAwait(false);
            }
        });

        _server = server;
        server.Start(_options.Host, _options.Port == 0 ? 0 : _options.Port);
        Port = _options.Port;
    }

    /// <summary>停止服务。</summary>
    public async Task StopAsync()
    {
        if (_server is not null)
        {
            await _server.StopAsync().ConfigureAwait(false);
            _server = null;
        }
    }

    private EditorEnvelope CurrentEnvelope()
    {
        var snapshot = CurrentDocument;
        return new EditorEnvelope
        {
            Ok = true,
            Document = snapshot,
            FilePath = _configPath,
            Protocols = [.. _protocols.Select(p => new ProtocolChoice(
                p.KindId, p.DisplayName, p.Description, [.. p.Fields]))],
            Codecs = [.. _codecs.Select(c => new CodecChoice(c.CodecId, c.DisplayName, c.Description))]
        };
    }

    private static EditorDocument Clone(EditorDocument doc) =>
        EditorDocument.Parse(doc.ToJson());

    private static async ValueTask<EditorDocument?> ReadDocumentAsync(HttpListenerRequest req)
    {
        var body = await req.ReadBodyAsStringAsync(CancellationToken.None).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(body) ? null : EditorDocument.Parse(body);
    }

    private async Task WritePageAsync(HttpListenerResponse res)
    {
        if (_pageHtml.Length == 0)
        {
            _pageHtml = LoadPage(_options.Title);
        }

        var bytes = Encoding.UTF8.GetBytes(_pageHtml);
        res.ContentType = "text/html; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        res.Close();
    }

    private static string LoadPage(string title)
    {
        var asm = typeof(SessionEditorServer).Assembly;
        var name = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("editor.html", StringComparison.OrdinalIgnoreCase));
        if (name is null)
        {
            return "<html><body>editor.html 未嵌入</body></html>";
        }

        using var stream = asm.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd()
            .Replace("__TITLE__", WebUtility.HtmlEncode(title), StringComparison.Ordinal);
    }

    private static async Task JsonAsync(HttpListenerResponse res, EditorEnvelope payload)
    {
        var json = JsonSerializer.Serialize(payload, EditorJsonContext.Relaxed.EditorEnvelope);
        await res.WriteJsonAsync(json).ConfigureAwait(false);
    }

    private static Task FailAsync(HttpListenerResponse res, string error) =>
        JsonAsync(res, EditorEnvelope.Failure(error));

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
