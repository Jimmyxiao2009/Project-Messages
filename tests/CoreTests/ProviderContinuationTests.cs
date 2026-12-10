using System.Collections.Generic;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Tests
{
    public static class ProviderContinuationTests
    {
        public static void Register()
        {
            Runner.Add("Provider 续轮", "Anthropic 工具续轮保留 thinking 签名", delegate
            {
                var assistant = ChatTurn.Assistant("调用");
                assistant.Reasoning = "思考";
                assistant.ReasoningSignature = "sig-anthropic";
                assistant.ToolCalls.Add(new ToolCallRequest { Id = "toolu_1", Name = "echo", ArgumentsJson = "{}" });
                var request = new ChatRequest
                {
                    Api = new ApiProfile { Provider = "anthropic" },
                    Turns = new List<ChatTurn> { assistant, ChatTurn.ToolResult("toolu_1", "echo", "ok") }
                };
                var messages = AnthropicChatProvider.BuildMessages(request);
                string assistantBody = messages[0].ToString();
                Check.Contains(assistantBody, "thinking", "thinking 块");
                Check.Contains(assistantBody, "sig-anthropic", "签名回传");
                Check.Contains(messages[1].ToString(), "tool_result", "工具结果相邻");
            });

            Runner.Add("Provider 续轮", "Anthropic 响应解析 thinking 签名", delegate
            {
                var result = AnthropicChatProvider.ParseResponse("{\"content\":[{\"type\":\"thinking\",\"thinking\":\"t\",\"signature\":\"s\"},{\"type\":\"text\",\"text\":\"a\"}]}");
                Check.Equal("s", result.ReasoningSignature, "签名入库");
            });

            Runner.Add("Provider 续轮", "Gemini 工具续轮保留 thoughtSignature", delegate
            {
                var assistant = ChatTurn.Assistant("");
                assistant.ToolCalls.Add(new ToolCallRequest
                {
                    Id = "call_1", Name = "echo", ArgumentsJson = "{}", ThoughtSignature = "sig-gemini"
                });
                var request = new ChatRequest
                {
                    Api = new ApiProfile { Provider = "gemini" },
                    Turns = new List<ChatTurn> { assistant, ChatTurn.ToolResult("call_1", "echo", "ok") }
                };
                string body = GeminiChatProvider.BuildContents(request).ToString();
                Check.Contains(body, "thoughtSignature", "签名字段");
                Check.Contains(body, "sig-gemini", "签名值");
            });

            Runner.Add("Provider 续轮", "Gemini 响应解析 thoughtSignature", delegate
            {
                var result = GeminiChatProvider.ParseResponse("{\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"functionCall\":{\"name\":\"echo\",\"args\":{}},\"thoughtSignature\":\"s\"}]}}]}");
                Check.Equal("s", result.ToolCalls[0].ThoughtSignature, "签名进入调用记录");
            });
        }
    }
}
