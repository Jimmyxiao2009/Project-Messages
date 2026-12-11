using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Yanshuai.Messages.Core
{
    // Streamable HTTP MCP client: one initialization/session per server and tool registry scope.
    public sealed class McpSessionExpiredException : Exception
    {
        public McpSessionExpiredException() : base("MCP 会话已失效。") { }
    }

    public sealed class McpClient
    {
        private readonly IHttpTransport _http;
        private readonly McpServerConfig _server;
        private readonly SemaphoreSlim _initLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _requestLock = new SemaphoreSlim(1, 1);
        private string _session = "";
        private string _version = "2025-06-18";
        private int _id;
        private bool _initialized;

        public Dictionary<string, string> ToolDescriptions { get; private set; } = new Dictionary<string, string>();
        public Dictionary<string, string> ToolSchemas { get; private set; } = new Dictionary<string, string>();
        public McpClient(IHttpTransport http, McpServerConfig server) { _http = http; _server = server; }

        public async Task InitializeAsync(CancellationToken ct, bool force = false)
        {
            if (_initialized) return;
            await _requestLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_initialized && !force) return;
                await InitializeCoreAsync(ct, force).ConfigureAwait(false);
            }
            finally { _requestLock.Release(); }
        }

        private async Task InitializeCoreAsync(CancellationToken ct, bool force)
        {
            if (force)
            {
                _session = "";
                _initialized = false;
            }
            if (_initialized) return;
            await _initLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_initialized) return;
                Uri endpoint;
                if (_server == null || !string.Equals(_server.Transport, "http", StringComparison.OrdinalIgnoreCase)
                    || !Uri.TryCreate(_server.Url, UriKind.Absolute, out endpoint)
                    || (endpoint.Scheme != "http" && endpoint.Scheme != "https"))
                    throw new InvalidOperationException("请配置有效的 MCP HTTP 地址。");
                var result = await RequestAsync("initialize", new JObject
                {
                    ["protocolVersion"] = _version,
                    ["capabilities"] = new JObject(),
                    ["clientInfo"] = new JObject { ["name"] = "Yanshuai.Messages", ["version"] = "1.0" }
                }, ct, true).ConfigureAwait(false);
                var negotiated = (string)result["protocolVersion"];
                if (!string.IsNullOrEmpty(negotiated)) _version = negotiated;
                await RequestAsync("notifications/initialized", new JObject(), ct, false).ConfigureAwait(false);
                _initialized = true;
            }
            finally { _initLock.Release(); }
        }

        public async Task<List<string>> ListToolsAsync(CancellationToken ct)
        {
            await InitializeAsync(ct).ConfigureAwait(false);
            await _requestLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                try { return await ListToolsOnceCoreAsync(ct).ConfigureAwait(false); }
                catch (McpSessionExpiredException)
                {
                    await InitializeCoreAsync(ct, true).ConfigureAwait(false);
                    return await ListToolsOnceCoreAsync(ct).ConfigureAwait(false);
                }
            }
            finally { _requestLock.Release(); }
        }

        private async Task<List<string>> ListToolsOnceCoreAsync(CancellationToken ct)
        {
            var tools = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var seenCursors = new HashSet<string>(StringComparer.Ordinal);
            string cursor = null;
            for (int page = 0; page < 100; page++)
            {
                var parameters = new JObject();
                if (!string.IsNullOrEmpty(cursor)) parameters["cursor"] = cursor;
                var result = await RequestAsync("tools/list", parameters, ct).ConfigureAwait(false);
                var array = result["tools"] as JArray;
                if (array != null)
                {
                    foreach (var tool in array)
                    {
                        var name = (string)tool?["name"];
                        if (string.IsNullOrEmpty(name) || !seen.Add(name)) continue;
                        tools.Add(name);
                        ToolDescriptions[name] = (string)tool?["description"] ?? "";
                        ToolSchemas[name] = tool?["inputSchema"] != null ? tool["inputSchema"].ToString() : "{}";
                    }
                }
                cursor = (string)result["nextCursor"];
                if (string.IsNullOrEmpty(cursor)) return tools;
                if (!seenCursors.Add(cursor)) throw new InvalidOperationException("MCP 返回重复分页游标。");
            }
            throw new InvalidOperationException("MCP 工具列表超过分页上限。");
        }

        public async Task<ToolResult> CallAsync(string name, string arguments, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(name)) return ToolResult.Failure("MCP 工具名为空。");
            JObject args;
            try
            {
                args = JObject.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
            }
            catch (Exception)
            {
                return ToolResult.Failure("MCP 工具参数必须是有效的 JSON 对象。");
            }
            await InitializeAsync(ct).ConfigureAwait(false);
            await _requestLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                JObject result;
                try
                {
                    result = await RequestAsync("tools/call", new JObject
                    {
                        ["name"] = name,
                        ["arguments"] = args
                    }, ct).ConfigureAwait(false);
                }
                catch (McpSessionExpiredException)
                {
                    await InitializeCoreAsync(ct, true).ConfigureAwait(false);
                    result = await RequestAsync("tools/call", new JObject
                    {
                        ["name"] = name,
                        ["arguments"] = args
                    }, ct).ConfigureAwait(false);
                }
                return FormatToolResult(result);
            }
            finally { _requestLock.Release(); }
        }

        private static ToolResult FormatToolResult(JObject result)
        {
            var text = new StringBuilder();
            var parts = result["content"] as JArray;
            if (parts != null)
            {
                foreach (var part in parts)
                {
                    if ((string)part?["type"] == "text") text.AppendLine((string)part?["text"]);
                    else if (part != null) text.AppendLine(part.ToString());
                }
            }
            var output = text.Length > 0 ? text.ToString() : result.ToString();
            if ((bool?)result["isError"] == true)
                return ToolResult.Failure(TextUtil.Truncate(output, Limits.ToolOutputChars));
            return ToolResult.Success(TextUtil.Truncate(output, Limits.ToolOutputChars), "MCP 返回");
        }

        private async Task<JObject> RequestAsync(string method, JObject parameters, CancellationToken ct, bool initializing = false)
        {
            int id = Interlocked.Increment(ref _id);
            bool notification = string.Equals(method, "notifications/initialized", StringComparison.Ordinal);
            var response = await SendAsync(new JObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = method,
                ["params"] = parameters,
                ["id"] = notification ? (JToken)JValue.CreateNull() : (JToken)id
            }, ct, initializing).ConfigureAwait(false);
            if (notification) return new JObject();
            JObject message = null;
            if ((response.ContentType ?? "").IndexOf("event-stream", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var parser = new SseParser(false);
                foreach (var line in (response.Body ?? "").Replace("\r", "").Split('\n'))
                {
                    var evt = parser.Feed(line);
                    if (evt == null || evt.IsDone || string.IsNullOrEmpty(evt.Data)) continue;
                    JObject candidate;
                    try { candidate = JObject.Parse(evt.Data); }
                    catch (Exception) { continue; }
                    if ((int?)candidate["id"] == id) { message = candidate; break; }
                }
            }
            else
            {
                message = ParseMessage(response.Body);
            }
            if (message == null || (int?)message["id"] != id)
                throw new InvalidOperationException("MCP 响应缺少对应的请求 id。");
            if (message["error"] != null)
                throw new InvalidOperationException("MCP 请求失败：" + (string)message["error"]?["message"]);
            var result = message["result"] as JObject;
            if (result == null) throw new InvalidOperationException("MCP 返回无效结果。");
            return result;
        }

        private static JObject ParseMessage(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return null;
            try { return JObject.Parse(body); }
            catch (Exception) { throw new InvalidOperationException("MCP 返回了无效 JSON。"); }
        }

        private async Task<HttpResponseSpec> SendAsync(JObject payload, CancellationToken ct, bool initializing)
        {
            var spec = new HttpRequestSpec
            {
                Method = HttpMethodKind.Post,
                Url = _server.Url,
                Body = payload.ToString(),
                TimeoutSeconds = 60,
                MaxResponseBytes = 4 * 1024 * 1024
            };
            if (_server.Headers != null)
                foreach (var header in _server.Headers) spec.AddHeader(header.Key, header.Value);
            spec.AddHeader("Content-Type", "application/json");
            spec.AddHeader("Accept", "application/json, text/event-stream");
            if (!initializing && _session.Length > 0) spec.AddHeader("Mcp-Session-Id", _session);
            if (!initializing && _version.Length > 0) spec.AddHeader("MCP-Protocol-Version", _version);
            var response = await _http.SendAsync(spec, ct).ConfigureAwait(false);
            if (!response.IsSuccess)
            {
                if (response.StatusCode == 404 && !initializing && _session.Length > 0)
                    throw new McpSessionExpiredException();
                string detail = TextUtil.Truncate(TextUtil.Normalize(response.Body ?? ""), 240);
                throw new InvalidOperationException("MCP 连接失败（HTTP " + response.StatusCode
                    + (string.IsNullOrEmpty(detail) ? "）。" : "）：" + detail));
            }
            string session;
            if (response.Headers != null && response.Headers.TryGetValue("Mcp-Session-Id", out session)
                && !string.IsNullOrEmpty(session)) _session = session;
            return response;
        }
    }
}
