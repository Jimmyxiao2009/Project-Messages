using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Tests
{
    public static class ResponsesProviderTests
    {
        public static void Register()
        {
            Runner.Add("Responses", "工厂按端点选择 Responses 协议", delegate
            {
                var api = new ApiProfile { Url = "https://example.test/v1/responses", Model = "gpt-4.1" };
                Check.True(ProviderFactory.Create(api, new FakeHttpTransport(), NullLogger.Instance) is OpenAiResponsesProvider, "选择 Responses provider");
            });

            Runner.Add("Responses", "工具续轮保留 call_id 与 reasoning item", delegate
            {
                var assistant = ChatTurn.Assistant("calling");
                assistant.ToolCalls.Add(new ToolCallRequest { Id = "call_1", Name = "echo", ArgumentsJson = "{\"text\":\"x\"}" });
                var request = new ChatRequest
                {
                    Api = new ApiProfile { Url = "https://example.test/v1/responses", Model = "gpt-4.1" },
                    ApiKey = "secret",
                    ReasoningEffort = "high",
                    Turns = new System.Collections.Generic.List<ChatTurn>
                    {
                        ChatTurn.System("sys"),
                        ChatTurn.User("hello"),
                        assistant,
                        ChatTurn.ToolResult("call_1", "echo", "done")
                    }
                };
                request.Turns[2].ReasoningState = "[{\"type\":\"reasoning\",\"id\":\"rs_1\",\"summary\":[]}]";
                var body = OpenAiResponsesProvider.BuildBody(request, false);
                Check.Equal("high", (string)body["reasoning"]["effort"], "reasoning effort");
                var input = (JArray)body["input"];
                bool hasReasoning = false, hasCall = false, hasOutput = false;
                foreach (var item in input)
                {
                    if ((string)item["type"] == "reasoning") hasReasoning = true;
                    if ((string)item["type"] == "function_call" && (string)item["call_id"] == "call_1") hasCall = true;
                    if ((string)item["type"] == "function_call_output" && (string)item["call_id"] == "call_1") hasOutput = true;
                }
                Check.True(hasReasoning && hasCall && hasOutput, "续轮结构完整");
            });

            Runner.Add("Responses", "响应解析文本推理工具与用量", delegate
            {
                string json = "{\"output\":[{\"type\":\"reasoning\",\"summary\":[{\"text\":\"think\"}]},"
                    + "{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"answer\"}]},"
                    + "{\"type\":\"function_call\",\"call_id\":\"c1\",\"name\":\"echo\",\"arguments\":\"{}\"}],"
                    + "\"usage\":{\"input_tokens\":10,\"output_tokens\":5,\"input_tokens_details\":{\"cached_tokens\":2}}}";
                var result = OpenAiResponsesProvider.ParseResponse(json);
                Check.True(result.Ok, "解析成功");
                Check.Equal("answer", result.Content, "正文");
                Check.Equal("think", result.Reasoning, "推理");
                Check.Equal("echo", result.ToolCalls[0].Name, "工具");
                Check.Equal("c1", result.ToolCalls[0].Id, "call id");
                Check.EqualInt(10, result.Usage.InputTokens, "输入用量");
                Check.EqualInt(2, result.Usage.CachedTokens, "缓存用量");
            });

            Runner.Add("Responses", "流式增量与完成帧都能正确收尾", delegate
            {
                var transport = new FakeHttpTransport();
                transport.NextStreamLines.Add("data: {\"type\":\"response.output_text.delta\",\"delta\":\"hel\"}");
                transport.NextStreamLines.Add("");
                transport.NextStreamLines.Add("data: {\"type\":\"response.output_text.delta\",\"delta\":\"lo\"}");
                transport.NextStreamLines.Add("");
                transport.NextStreamLines.Add("data: {\"type\":\"response.completed\",\"response\":{\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"hello\"}]}]}}");
                transport.NextStreamLines.Add("");
                var deltas = new System.Text.StringBuilder();
                var api = new ApiProfile { Url = "https://example.test/v1/responses", Model = "gpt-4.1" };
                var result = new OpenAiResponsesProvider(transport, NullLogger.Instance).StreamAsync(
                    new ChatRequest { Api = api, ApiKey = "k", Turns = new System.Collections.Generic.List<ChatTurn> { ChatTurn.User("hi") } },
                    chunk => { if (chunk.ContentDelta != null) deltas.Append(chunk.ContentDelta); }, CancellationToken.None).GetAwaiter().GetResult();
                Check.True(result.Ok, "流成功");
                Check.Equal("hello", result.Content, "完成帧正文");
                Check.Equal("hello", deltas.ToString(), "增量正文");
            });

            Runner.Add("Responses", "真实 HTTP Mock 走 Responses 请求并带自定义头", delegate
            {
                var transport = new FakeHttpTransport
                {
                    NextBody = "{\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"ok\"}]}]}"
                };
                var api = new ApiProfile { Url = "https://example.test/v1/responses", Model = "gpt-4.1" };
                api.CustomHeaders["X-Test"] = "yes";
                var result = ProviderFactory.Create(api, transport, NullLogger.Instance)
                    .CompleteAsync(new ChatRequest { Api = api, ApiKey = "k", Turns = new System.Collections.Generic.List<ChatTurn> { ChatTurn.User("hi") } }, CancellationToken.None)
                    .GetAwaiter().GetResult();
                Check.True(result.Ok, "请求成功");
                Check.Equal("yes", transport.Requests[0].Headers["X-Test"], "自定义头");
                Check.Contains(transport.Requests[0].Body, "\"input\"", "Responses 请求体");
            });
        }
    }
}
