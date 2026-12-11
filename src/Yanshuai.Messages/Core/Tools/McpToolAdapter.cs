using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Yanshuai.Messages.Core
{
    /// <summary>把 MCP 服务端发现的一个工具包装成模型可直接调用的结构化 Tool。</summary>
    public sealed class McpToolAdapter : ToolBase
    {
        private readonly McpServerConfig _server;
        private readonly string _toolName;
        private readonly string _name;
        private readonly string _description;
        private readonly string _schemaJson;
        public override string Name { get { return _name; } }
        public override string Description { get { return _description; } }
        public override ToolGroup Group { get { return ToolGroup.Agent; } }
        public override bool IsSensitive { get { return true; } }

        public McpToolAdapter(McpServerConfig server, string toolName, string description, string schemaJson)
        {
            _server = server;
            _toolName = toolName;
            _name = BuildName(server, toolName);
            _schemaJson = schemaJson;
            _description = "MCP[" + (server != null ? server.Name : "") + "/" + toolName + "] "
                + (string.IsNullOrWhiteSpace(description) ? "调用服务端工具。" : description);
        }

        public static string BuildName(McpServerConfig server, string toolName)
        {
            string identity = (server != null ? server.Id : "") + "|" + toolName;
            string suffix = TextUtil.Sha256Hex(identity).Substring(0, 16);
            string clean = Sanitize(toolName);
            if (clean.Length > 36) clean = clean.Substring(0, 36);
            return "mcp__" + suffix + "__" + clean;
        }

        private static string Sanitize(string value)
        {
            var sb = new StringBuilder();
            foreach (var ch in value ?? "")
            {
                if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '-') sb.Append(ch);
                else sb.Append('_');
            }
            return sb.ToString().Trim('_');
        }

        protected override void DescribeParams(ToolSchema schema)
        {
            string raw = _schemaJson;
            if (_server != null && _server.ToolSchemas != null) _server.ToolSchemas.TryGetValue(_toolName, out raw);
            if (string.IsNullOrWhiteSpace(raw)) return;
            try
            {
                var root = JObject.Parse(raw);
                if (root["type"] != null && (string)root["type"] != "object") return;
                schema.ParametersSchemaJson = raw;
                var properties = root["properties"] as JObject;
                if (properties == null) return;
                var required = new HashSet<string>(StringComparer.Ordinal);
                var requiredArray = root["required"] as JArray;
                if (requiredArray != null)
                    foreach (var item in requiredArray) required.Add((string)item);
                foreach (var property in properties.Properties())
                {
                    var definition = property.Value as JObject;
                    string type = (string)definition?["type"] ?? "string";
                    if (type != "string" && type != "integer" && type != "number" && type != "boolean" && type != "array" && type != "object")
                        type = "string";
                    schema.Param(property.Name, type, (string)definition?["description"] ?? "", required.Contains(property.Name));
                    var parameter = schema.Parameters[schema.Parameters.Count - 1];
                    var enumArray = definition?["enum"] as JArray;
                    if (enumArray != null)
                        foreach (var item in enumArray) parameter.Enum.Add(item.ToString());
                }
            }
            catch (Exception)
            {
                // Schema 元数据损坏不应阻止服务端工具被列出；调用时仍由服务端校验。
            }
        }

        public override async Task<ToolResult> InvokeAsync(string argumentsJson, ToolContext context, CancellationToken ct)
        {
            if (context == null || context.McpClients == null) return ToolResult.Failure("MCP 客户端不可用。");
            if (_server.DisabledTools != null && _server.DisabledTools.Contains(_toolName))
                return ToolResult.Failure("此 MCP 工具已被禁用。");
            McpClient client;
            if (!context.McpClients.TryGetValue(_server.Id, out client) || client == null)
                return ToolResult.Failure("MCP 服务器未连接：" + _server.Name);
            try
            {
                return await client.CallAsync(_toolName, argumentsJson, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return ToolResult.Failure("MCP 调用失败：" + ex.Message);
            }
        }
    }
}
