using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Yanshuai.Messages.Core
{
    /// <summary>OpenAI Responses API。与 Chat Completions 共用模型档案，但协议独立。</summary>
    public sealed class OpenAiResponsesProvider : IChatProvider
    {
        private readonly IHttpTransport _http;
        private readonly ILogger _log;
        public OpenAiResponsesProvider(IHttpTransport http, ILogger log) { _http = http; _log = log; }

        public async Task<ChatResult> CompleteAsync(ChatRequest request, CancellationToken ct)
        {
            if (_http == null || request.Api == null) return ChatResult.Fail("build", "请求配置不完整。");
            HttpRequestSpec spec;
            try { spec = BuildRequest(request, false); }
            catch (Exception) { return ChatResult.Fail("build", "请求构造失败：自定义字段不是合法 JSON。"); }
            try
            {
                var response = await ProviderHttp.SendWithRetryAsync(_http, spec, _log, ct).ConfigureAwait(false);
                if (!response.IsSuccess)
                {
                    var failure = ProviderErrors.FromStatus(response.StatusCode, response.Body);
                    failure.DurationMs = response.DurationMs;
                    failure.FirstTokenMs = response.DurationMs;
                    failure.HttpRequests = response.HttpRequests;
                    return failure;
                }
                var parsed = ParseResponse(response.Body);
                parsed.DurationMs = response.DurationMs;
                parsed.FirstTokenMs = response.DurationMs;
                parsed.HttpRequests = response.HttpRequests;
                return parsed;
            }
            catch (OperationCanceledException) { throw; }
            catch (ProviderNetworkException ex) { return ChatResult.Fail("network", "网络请求失败（" + ex.Reason + "）。"); }
        }

        public async Task<ChatResult> StreamAsync(ChatRequest request, Action<StreamChunk> onChunk, CancellationToken ct)
        {
            if (_http == null || request.Api == null) return ChatResult.Fail("build", "请求配置不完整。");
            HttpRequestSpec spec;
            try { spec = BuildRequest(request, true); }
            catch (Exception) { return ChatResult.Fail("build", "请求构造失败：自定义字段不是合法 JSON。"); }
            var parser = new SseParser(false);
            var acc = new StreamAccumulator();
            var calls = new Dictionary<string, ToolBuffer>(StringComparer.Ordinal);
            JObject completed = null;
            bool aborted = false;
            bool firstToken = true;
            long firstTokenMs = 0;
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await _http.StreamLinesAsync(spec, delegate (string line)
                {
                    var evt = parser.Feed(line);
                    if (evt == null) return true;
                    if (evt.IsDone) return false;
                    if (string.IsNullOrEmpty(evt.Data)) return true;
                    JObject payload;
                    try { payload = JObject.Parse(evt.Data); }
                    catch (Exception) { return true; }
                    if (payload["error"] != null && payload["error"].Type != JTokenType.Null)
                    {
                        aborted = true;
                        return false;
                    }
                    string type = (string)payload["type"] ?? "";
                    if (type == "response.output_text.delta")
                    {
                        string delta = (string)payload["delta"] ?? "";
                        if (delta.Length > 0 && firstToken) { firstToken = false; firstTokenMs = stopwatch.ElapsedMilliseconds; }
                        acc.AppendContent(delta);
                        if (delta.Length > 0) onChunk?.Invoke(new StreamChunk { ContentDelta = delta });
                    }
                    else if (type == "response.reasoning_summary_text.delta" || type == "response.reasoning_text.delta")
                    {
                        string delta = (string)payload["delta"] ?? "";
                        if (delta.Length > 0 && firstToken) { firstToken = false; firstTokenMs = stopwatch.ElapsedMilliseconds; }
                        acc.AppendReasoning(delta);
                        if (delta.Length > 0) onChunk?.Invoke(new StreamChunk { ReasoningDelta = delta });
                    }
                    else if (type == "response.output_item.added")
                    {
                        var item = payload["item"] as JObject;
                        if (item != null && (string)item["type"] == "function_call")
                        {
                            string key = (string)payload["output_index"] ?? (string)item["id"] ?? "0";
                            calls[key] = new ToolBuffer
                            {
                                Id = (string)item["id"] ?? "",
                                CallId = (string)item["call_id"] ?? (string)item["id"] ?? "",
                                Name = (string)item["name"] ?? ""
                            };
                        }
                    }
                    else if (type == "response.function_call_arguments.delta")
                    {
                        string key = (string)payload["output_index"] ?? (string)payload["item_id"] ?? "0";
                        ToolBuffer buffer;
                        if (!calls.TryGetValue(key, out buffer))
                        {
                            buffer = new ToolBuffer { Id = (string)payload["item_id"] ?? "", CallId = (string)payload["item_id"] ?? "" };
                            calls[key] = buffer;
                        }
                        buffer.Arguments.Append((string)payload["delta"] ?? "");
                    }
                    else if (type == "response.completed")
                    {
                        completed = payload["response"] as JObject;
                        if (completed != null && completed["usage"] != null)
                        {
                            var usage = new UsageInfo
                            {
                                InputTokens = ReadInt(completed["usage"]["input_tokens"]),
                                OutputTokens = ReadInt(completed["usage"]["output_tokens"]),
                                CachedTokens = ReadInt(completed["usage"]["input_tokens_details"]?["cached_tokens"])
                            };
                            onChunk?.Invoke(new StreamChunk { Usage = usage });
                        }
                        return false;
                    }
                    else if (type == "response.failed" || type == "response.incomplete")
                    {
                        aborted = true;
                        return false;
                    }
                    return true;
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (ProviderStreamException ex) { return ProviderErrors.FromStatus(ex.StatusCode, ex.BodyPreview); }
            catch (ProviderNetworkException ex) { return ChatResult.Fail("network", "网络请求失败（" + ex.Reason + "）。"); }
            if (aborted) return ChatResult.Fail("stream_error", "Responses 流提前结束或服务端返回错误。");
            if (completed != null)
            {
                var parsed = ParseResponseJson(completed);
                parsed.DurationMs = stopwatch.ElapsedMilliseconds;
                parsed.FirstTokenMs = firstTokenMs;
                parsed.HttpRequests = 1;
                if (!parsed.Ok && parsed.ErrorCode == "empty" && (!string.IsNullOrEmpty(acc.Content) || !string.IsNullOrEmpty(acc.Reasoning)))
                {
                    parsed.Ok = true;
                    parsed.Content = acc.Content;
                    parsed.Reasoning = acc.Reasoning;
                    parsed.ErrorCode = "";
                    parsed.ErrorMessage = "";
                }
                return parsed;
            }
            var result = new ChatResult { Ok = true, Content = acc.Content, Reasoning = acc.Reasoning,
                DurationMs = stopwatch.ElapsedMilliseconds, FirstTokenMs = firstTokenMs, HttpRequests = 1 };
            foreach (var buffer in calls.Values)
                result.ToolCalls.Add(new ToolCallRequest
                {
                    Id = buffer.Id, Name = buffer.Name,
                    ArgumentsJson = buffer.Arguments.Length == 0 ? "{}" : ToolArguments.RepairTruncated(buffer.Arguments.ToString())
                });
            if (string.IsNullOrEmpty(result.Content) && result.ToolCalls.Count == 0)
            {
                result.Ok = false;
                result.ErrorCode = "empty";
                result.ErrorMessage = "服务端返回了空内容。";
            }
            return result;
        }

        public static HttpRequestSpec BuildRequest(ChatRequest request, bool stream)
        {
            var spec = new HttpRequestSpec
            {
                Method = HttpMethodKind.Post,
                Url = request.Api.EffectiveUrl,
                Body = BuildBody(request, stream).ToString(Formatting.None),
                TimeoutSeconds = stream ? 300 : 180,
                MaxResponseBytes = 8 * 1024 * 1024
            };
            if (!string.IsNullOrEmpty(request.ApiKey)) spec.AddHeader("Authorization", "Bearer " + request.ApiKey);
            spec.AddHeader("Content-Type", "application/json");
            if (stream) spec.AddHeader("Accept", "text/event-stream");
            if (request.Api.CustomHeaders != null)
                foreach (var header in request.Api.CustomHeaders) spec.AddHeader(header.Key, header.Value);
            return spec;
        }

        public static JObject BuildBody(ChatRequest request, bool stream)
        {
            var api = request.Api;
            var body = new JObject
            {
                ["model"] = string.IsNullOrEmpty(api.Model) ? "gpt-4.1-mini" : api.Model,
                ["input"] = BuildInput(request),
                ["store"] = false
            };
            if (stream) body["stream"] = true;
            int maxTokens = request.MaxTokens.HasValue && request.MaxTokens.Value > 0
                ? request.MaxTokens.Value : Math.Min(4096, Math.Max(1, (api.MaxContextTokens > 0 ? api.MaxContextTokens : 32768) - 4096));
            body["max_output_tokens"] = Math.Max(1, maxTokens);
            if (request.Temperature.HasValue) body["temperature"] = request.Temperature.Value;
            if (request.TopP.HasValue) body["top_p"] = request.TopP.Value;
            if (!string.IsNullOrEmpty(request.ReasoningEffort) && !string.Equals(request.ReasoningEffort, "off", StringComparison.OrdinalIgnoreCase))
                body["reasoning"] = new JObject { ["effort"] = request.ReasoningEffort };
            if (request.Tools != null && request.Tools.Count > 0)
            {
                var tools = new JArray();
                foreach (var tool in request.Tools)
                {
                    tools.Add(new JObject
                    {
                        ["type"] = "function",
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = OpenAiChatProvider.BuildParametersSchema(tool)
                    });
                }
                body["tools"] = tools;
            }
            MergeExtra(body, api.CustomBody);
            MergeExtra(body, request.ExtraBody);
            if (!string.IsNullOrEmpty(request.ResponseSchemaJson))
            {
                body["text"] = new JObject
                {
                    ["format"] = new JObject
                    {
                        ["type"] = "json_schema",
                        ["name"] = StructuredOutput.ToolName,
                        ["strict"] = true,
                        ["schema"] = StructuredOutput.ParseSchema(request.ResponseSchemaJson)
                    }
                };
            }
            return body;
        }

        public static JArray BuildInput(ChatRequest request)
        {
            var input = new JArray();
            foreach (var turn in request.Turns)
            {
                if (string.Equals(turn.Role, "system", StringComparison.Ordinal))
                {
                    input.Add(new JObject { ["role"] = "system", ["content"] = turn.Content ?? "" });
                    continue;
                }
                if (string.Equals(turn.Role, "tool", StringComparison.Ordinal))
                {
                    input.Add(new JObject
                    {
                        ["type"] = "function_call_output",
                        ["call_id"] = turn.ToolCallId ?? "",
                        ["output"] = turn.Content ?? ""
                    });
                    continue;
                }
                if (string.Equals(turn.Role, "assistant", StringComparison.Ordinal))
                {
                    if (!string.IsNullOrEmpty(turn.ReasoningState)) AddReasoningState(input, turn.ReasoningState);
                    if (turn.ToolCalls != null)
                    {
                        foreach (var call in turn.ToolCalls)
                        {
                            input.Add(new JObject
                            {
                                ["type"] = "function_call",
                                ["call_id"] = call.Id ?? "",
                                ["name"] = call.Name ?? "",
                                ["arguments"] = string.IsNullOrEmpty(call.ArgumentsJson) ? "{}" : call.ArgumentsJson
                            });
                        }
                    }
                    if (!string.IsNullOrEmpty(turn.Content))
                        input.Add(new JObject { ["role"] = "assistant", ["content"] = turn.Content });
                    continue;
                }
                var user = new JObject { ["role"] = "user" };
                var content = new JArray();
                if (!string.IsNullOrEmpty(turn.Content))
                    content.Add(new JObject { ["type"] = "input_text", ["text"] = turn.Content });
                if (request.VisionEnabled && turn.Images != null)
                {
                    foreach (var image in turn.Images)
                    {
                        content.Add(new JObject
                        {
                            ["type"] = "input_image",
                            ["image_url"] = "data:" + (image.MimeType ?? "image/png") + ";base64," + (image.Base64 ?? "")
                        });
                    }
                }
                user["content"] = content.Count > 0 ? content : new JArray(new JObject { ["type"] = "input_text", ["text"] = "" });
                input.Add(user);
            }
            return input;
        }

        private static void AddReasoningState(JArray input, string state)
        {
            try
            {
                var token = JToken.Parse(state);
                var array = token as JArray;
                if (array != null) { foreach (var item in array) input.Add(item); return; }
                if (token is JObject) input.Add(token);
            }
            catch (Exception) { }
        }

        private static void MergeExtra(JObject body, IDictionary<string, object> extra)
        {
            if (extra == null) return;
            foreach (var item in extra)
            {
                if (string.IsNullOrEmpty(item.Key)) continue;
                body[item.Key] = item.Value == null ? JValue.CreateNull() : JToken.FromObject(item.Value);
            }
        }

        public static ChatResult ParseResponse(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return ChatResult.Fail("empty", "服务端返回了空响应。");
            try { return ParseResponseJson(JObject.Parse(body)); }
            catch (Exception) { return ChatResult.Fail("parse", "无法解析 Responses 响应。"); }
        }

        private static ChatResult ParseResponseJson(JObject root)
        {
            if (root == null) return ChatResult.Fail("parse", "Responses 响应为空。");
            if (root["error"] != null && root["error"].Type != JTokenType.Null)
                return ChatResult.Fail("api_error", "服务端报错：" + TextUtil.Truncate(TextUtil.Normalize((string)root["error"]?["message"] ?? root["error"].ToString()), 200));
            var result = new ChatResult { Ok = true };
            var text = new StringBuilder();
            var reasoning = new StringBuilder();
            var states = new JArray();
            var output = root["output"] as JArray;
            if (output != null)
            {
                foreach (var item in output)
                {
                    string type = (string)item?["type"] ?? "";
                    if (type == "reasoning")
                    {
                        states.Add(item);
                        var summary = item?["summary"] as JArray;
                        if (summary != null)
                            foreach (var part in summary)
                                if (part?["text"] != null) reasoning.Append((string)part["text"]);
                    }
                    else if (type == "message")
                    {
                        var content = item?["content"] as JArray;
                        if (content != null)
                            foreach (var part in content)
                                if ((string)part?["type"] == "output_text" && part?["text"] != null) text.Append((string)part["text"]);
                    }
                    else if (type == "function_call")
                    {
                        result.ToolCalls.Add(new ToolCallRequest
                        {
                            Id = (string)item?["call_id"] ?? (string)item?["id"] ?? "",
                            Name = (string)item?["name"] ?? "",
                            ArgumentsJson = (string)item?["arguments"] ?? "{}"
                        });
                    }
                }
            }
            if (text.Length == 0 && root["output_text"] != null) text.Append((string)root["output_text"]);
            result.Content = text.ToString();
            result.Reasoning = reasoning.ToString();
            result.ReasoningState = states.Count > 0 ? states.ToString(Formatting.None) : "";
            var usage = root["usage"];
            if (usage != null)
            {
                result.Usage.InputTokens = ReadInt(usage["input_tokens"]);
                result.Usage.OutputTokens = ReadInt(usage["output_tokens"]);
                result.Usage.CachedTokens = ReadInt(usage["input_tokens_details"]?["cached_tokens"]);
            }
            if (string.IsNullOrEmpty(result.Content) && result.ToolCalls.Count == 0)
                return ChatResult.Fail("empty", "Responses 返回了空内容。");
            return result;
        }

        private static int ReadInt(JToken token)
        {
            int value;
            return int.TryParse(token != null ? token.ToString() : "", NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : 0;
        }

        private sealed class ToolBuffer
        {
            public string Id = "";
            public string CallId = "";
            public string Name = "";
            public StringBuilder Arguments = new StringBuilder();
        }
    }
}
