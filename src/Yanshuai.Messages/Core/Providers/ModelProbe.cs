using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Yanshuai.Messages.Core
{
    public sealed class ModelProbeResult
    {
        public bool Ok { get; set; }
        public string Message { get; set; } = "";
        public string ErrorCode { get; set; } = "";
        public string RequestId { get; set; } = "";
        public int InputTokens { get; set; }
        public int OutputTokens { get; set; }
        public bool Estimated { get; set; }
        public string Model { get; set; } = "";
        public string Provider { get; set; } = "";
        public string Host { get; set; } = "";
        public long DurationMs { get; set; }
        public long FirstTokenMs { get; set; }
        public int HttpRequests { get; set; }
    }

    /// <summary>用户主动触发的低成本模型能力探测，不默认批量执行。</summary>
    public static class ModelProbe
    {
        public static async Task<ModelProbeResult> StructuredOutputAsync(
            IHttpTransport http, ApiProfile api, string apiKey, string model, ILogger log, CancellationToken ct)
        {
            var result = new ModelProbeResult
            {
                RequestId = "probe-" + Guid.NewGuid().ToString("N")
            };
            if (http == null || api == null)
            {
                result.Ok = false;
                result.ErrorCode = "config";
                result.Message = "缺少 Provider 配置。";
                return result;
            }
            var probeApi = api.Clone();
            if (!string.IsNullOrWhiteSpace(model)) probeApi.Model = model;
            result.Model = probeApi.Model;
            result.Provider = probeApi.Provider;
            Uri host;
            if (Uri.TryCreate(probeApi.EffectiveUrl, UriKind.Absolute, out host)) result.Host = host.Host;

            try
            {
                var provider = ProviderFactory.Create(probeApi, http, log);
                var request = ModelSelection.CreateRequest(probeApi, apiKey ?? "",
                    "Return JSON matching the requested schema. Set ok to true.");
                request.MaxTokens = 64;
                request.Stream = false;
                request.RequestId = result.RequestId;
                request.ResponseSchemaJson = StructuredOutput.ProbeSchemaJson;
                var response = await provider.CompleteAsync(request, ct).ConfigureAwait(false);
                result.DurationMs = response.DurationMs;
                result.FirstTokenMs = response.FirstTokenMs;
                result.HttpRequests = response.HttpRequests;
                result.InputTokens = response.Usage != null ? response.Usage.InputTokens : 0;
                result.OutputTokens = response.Usage != null ? response.Usage.OutputTokens : 0;
                result.Estimated = response.Usage != null && response.Usage.Estimated;
                if (!response.Ok)
                {
                    result.Ok = false;
                    result.ErrorCode = string.IsNullOrEmpty(response.ErrorCode) ? "probe_failed" : response.ErrorCode;
                    result.Message = string.IsNullOrEmpty(response.ErrorMessage) ? "结构化输出探测失败。" : response.ErrorMessage;
                    return result;
                }

                string json = response.Content;
                if (response.ToolCalls != null)
                    foreach (var call in response.ToolCalls)
                        if (call != null && call.Name == StructuredOutput.ToolName)
                        {
                            json = call.ArgumentsJson;
                            break;
                        }
                bool valid = false;
                try
                {
                    var parsed = JObject.Parse(json ?? "");
                    valid = (bool?)parsed["ok"] == true;
                }
                catch (Exception) { valid = false; }
                result.Ok = valid;
                result.ErrorCode = valid ? "" : "invalid_structured_output";
                result.Message = valid
                    ? "结构化输出探测成功，模型返回了符合 Schema 的 JSON。"
                    : "模型有响应，但未返回符合 Schema 的 JSON。";
                return result;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                result.Ok = false;
                result.ErrorCode = "probe_exception";
                result.Message = "结构化输出探测失败：" + ex.GetType().Name;
                if (log != null) log.Log(LogLevel.Warning, "model-probe", "structured output probe failed: " + ex.GetType().Name);
                return result;
            }
        }
    }
}
