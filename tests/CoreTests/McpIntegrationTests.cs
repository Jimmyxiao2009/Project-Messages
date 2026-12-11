using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Tests
{
    public static class McpIntegrationTests
    {
        public static void Register()
        {
            Runner.Add("MCP 集成", "发现的工具可包装成结构化 Tool 并真实调用", delegate
            {
                var transport = new AdapterTransport();
                var server = new McpServerConfig
                {
                    Id = "srv", Name = "Server", Url = "https://example.test/mcp",
                    Tools = new List<string> { "echo" },
                    ToolDescriptions = new Dictionary<string, string> { ["echo"] = "Echo text" },
                    ToolSchemas = new Dictionary<string, string>
                    {
                        ["echo"] = "{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\",\"description\":\"Text\"}},\"required\":[\"text\"]}"
                    }
                };
                var client = new McpClient(transport, server);
                var adapter = new McpToolAdapter(server, "echo", "Echo text", server.ToolSchemas["echo"]);
                Check.Equal("text", adapter.Schema().Parameters[0].Name, "动态参数名");
                Check.True(adapter.Schema().Parameters[0].Required, "required 保留");
                Check.True(adapter.IsSensitive, "MCP工具默认敏感");
                var context = new ToolContext();
                context.McpClients[server.Id] = client;
                var result = adapter.InvokeAsync("{\"text\":\"hello\"}", context, CancellationToken.None).GetAwaiter().GetResult();
                Check.True(result.Ok, "调用成功");
                Check.Contains(result.Content, "hello", "服务端结果返回");
                Check.EqualInt(3, transport.Requests.Count, "initialize + initialized + tools/call");
                Check.Equal("echo", (string)JObject.Parse(transport.Requests[2].Body)["params"]["name"], "调用真实工具名");
                Check.Equal(JTokenType.Null, JObject.Parse(transport.Requests[1].Body)["id"].Type, "initialized 是通知而非请求");
                Check.True(transport.Requests[2].Headers.ContainsKey("Mcp-Session-Id"), "复用会话");
            });

            Runner.Add("MCP 集成", "复杂 JSON Schema 原样进入四种 Provider 工具定义", delegate
            {
                var schema = "{\"type\":\"object\",\"properties\":{\"filter\":{\"oneOf\":[{\"type\":\"string\"},{\"type\":\"object\",\"properties\":{\"id\":{\"type\":\"integer\"}},\"required\":[\"id\"]}]},\"tags\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}},\"required\":[\"filter\"],\"additionalProperties\":false}";
                var tool = new ToolSchema { Name = "complex", Description = "complex", ParametersSchemaJson = schema };
                var openai = OpenAiChatProvider.BuildParametersSchema(tool);
                Check.Equal(schema, openai.ToString(Newtonsoft.Json.Formatting.None), "OpenAI 保留组合 schema");
                var request = new ChatRequest { Api = new ApiProfile { Model = "m" } };
                request.Tools.Add(tool);
                var anthropic = AnthropicChatProvider.BuildRequest(request, false);
                Check.Contains(anthropic.Body, "oneOf", "Anthropic 保留组合 schema");
                var gemini = GeminiChatProvider.BuildRequest(request, false);
                Check.Contains(gemini.Body, "oneOf", "Gemini 保留组合 schema");
                var responses = OpenAiResponsesProvider.BuildRequest(request, false);
                Check.Contains(responses.Body, "oneOf", "Responses 保留组合 schema");
            });

            Runner.Add("MCP 集成", "会话失效后重新 Initialize 并重试一次", delegate
            {
                var transport = new AdapterTransport();
                var server = new McpServerConfig { Id = "srv", Name = "Server", Url = "https://example.test/mcp" };
                var client = new McpClient(transport, server);
                client.ListToolsAsync(CancellationToken.None).GetAwaiter().GetResult();
                transport.ExpireNextCall = true;
                var result = client.CallAsync("echo", "{\"text\":\"retry\"}", CancellationToken.None).GetAwaiter().GetResult();
                Check.True(result.Ok, "重试成功");
                int initializes = 0;
                foreach (var request in transport.Requests)
                    if ((string)JObject.Parse(request.Body)["method"] == "initialize") initializes++;
                Check.EqualInt(2, initializes, "重新初始化一次");
            });

            Runner.Add("MCP 集成", "并发调用与会话失效重试不会交叉响应", delegate
            {
                var transport = new AdapterTransport();
                var server = new McpServerConfig { Id = "srv", Name = "Server", Url = "https://example.test/mcp" };
                var client = new McpClient(transport, server);
                client.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
                transport.BeforeCall = delegate (int index)
                {
                    System.Threading.Thread.Sleep(index == 1 ? 30 : 1);
                    if (index == 1) transport.ExpireNextCall = true;
                };
                var first = client.CallAsync("echo", "{\"text\":\"first\"}", CancellationToken.None);
                var second = client.CallAsync("echo", "{\"text\":\"second\"}", CancellationToken.None);
                Task.WaitAll(first, second);
                Check.True(first.Result.Ok && second.Result.Ok, "两次调用都成功");
                Check.Contains(first.Result.Content, "first", "首次响应未串线");
                Check.Contains(second.Result.Content, "second", "第二次响应未串线");
            });

            Runner.Add("MCP 集成", "重复列出工具不会重复 Initialize", delegate
            {
                var transport = new AdapterTransport();
                var client = new McpClient(transport, new McpServerConfig { Url = "https://example.test/mcp" });
                client.ListToolsAsync(CancellationToken.None).GetAwaiter().GetResult();
                client.ListToolsAsync(CancellationToken.None).GetAwaiter().GetResult();
                int initializes = 0;
                foreach (var request in transport.Requests)
                    if ((string)JObject.Parse(request.Body)["method"] == "initialize") initializes++;
                Check.EqualInt(1, initializes, "只初始化一次");
            });
        }

        private sealed class AdapterTransport : IHttpTransport
        {
            public readonly List<HttpRequestSpec> Requests = new List<HttpRequestSpec>();
            public bool ExpireNextCall;
            public Action<int> BeforeCall;
            private int _calls;
            public Task<HttpResponseSpec> SendAsync(HttpRequestSpec request, CancellationToken ct)
            {
                Requests.Add(request);
                var body = JObject.Parse(request.Body);
                string method = (string)body["method"];
                if (method == "tools/call")
                {
                    int call = Interlocked.Increment(ref _calls);
                    if (BeforeCall != null) BeforeCall(call);
                }
                if (method == "tools/call" && ExpireNextCall)
                {
                    ExpireNextCall = false;
                    return Task.FromResult(new HttpResponseSpec { StatusCode = 404, Body = "gone" });
                }
                var response = new HttpResponseSpec { StatusCode = 200, ContentType = "application/json" };
                JObject result;
                if (method == "initialize")
                {
                    result = new JObject { ["protocolVersion"] = "2025-06-18" };
                    response.Headers["Mcp-Session-Id"] = "session";
                }
                else if (method == "notifications/initialized")
                {
                    response.StatusCode = 202;
                    response.Body = "";
                    return Task.FromResult(response);
                }
                else if (method == "tools/list")
                {
                    result = new JObject { ["tools"] = new JArray(new JObject { ["name"] = "echo" }) };
                }
                else
                {
                    string text = (string)body["params"]["arguments"]["text"];
                    result = new JObject
                    {
                        ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = text }),
                        ["isError"] = false
                    };
                }
                response.Body = new JObject { ["jsonrpc"] = "2.0", ["id"] = body["id"], ["result"] = result }.ToString();
                return Task.FromResult(response);
            }
            public Task StreamLinesAsync(HttpRequestSpec request, Func<string, bool> onLine, CancellationToken ct)
            {
                throw new NotSupportedException();
            }
        }
    }
}
