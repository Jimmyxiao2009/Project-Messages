// Platform/CloudEmbedder.cs —— 云端嵌入（RAG 的 P1 路径）
//
// 说明设计取舍：本地嵌入（bge.embmodel + OnEmbedder）在旧仓库里其实没接通 ——
// 模型文件不在仓库、Encode() 从未被调用。这里先用云端 /embeddings：
// 把对话端点的 /chat/completions 换成 /embeddings 即可，不需要额外配置。
//
// 失败处理：连不上或这个模型不支持 embeddings 时，把实例标记为不可用，
// 之后一律走 BM25 关键词检索 —— 不让 RAG 的失败拖慢每次对话。

using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Platform
{
    public sealed class CloudEmbedder : IMeasuredEmbedder
    {
        private readonly IHttpTransport _http;
        private readonly ILogger _log;
        private readonly Func<ApiProfile> _apiResolver;
        private readonly Func<ApiProfile, string> _keyResolver;

        private bool _disabled;
        private int _dimensions;
        private int _failures;

        public CloudEmbedder(
            IHttpTransport http, ILogger log,
            Func<ApiProfile> apiResolver, Func<ApiProfile, string> keyResolver)
        {
            _http = http;
            _log = log;
            _apiResolver = apiResolver;
            _keyResolver = keyResolver;
        }

        public bool IsAvailable
        {
            get
            {
                if (_disabled || _http == null || _apiResolver == null) return false;
                var api = _apiResolver();
                return api != null && !api.IsAnthropic;
            }
        }

        public int Dimensions { get { return _dimensions; } }

        public string Id
        {
            get
            {
                var api = _apiResolver != null ? _apiResolver() : null;
                if (api == null) return "";
                return api.Id + ":" + SelectEmbeddingModel(api);
            }
        }

        /// <summary>手动关掉（设置里"不用向量检索"时）。</summary>
        public bool Disabled
        {
            get { return _disabled; }
            set { _disabled = value; }
        }

        public async Task<float[]> EmbedAsync(string text, CancellationToken ct)
        {
            var result = await EmbedWithMetricsAsync(text, ct).ConfigureAwait(false);
            return result != null ? result.Vector : null;
        }

        public async Task<EmbeddingCallResult> EmbedWithMetricsAsync(string text, CancellationToken ct)
        {
            var started = DateTimeOffset.UtcNow;
            var watch = Stopwatch.StartNew();
            var result = new EmbeddingCallResult
            {
                RequestId = "embedding-" + Guid.NewGuid().ToString("N"),
                StartedAtUtc = started
            };
            if (!IsAvailable || string.IsNullOrWhiteSpace(text))
            {
                result.ErrorCode = "unavailable";
                return FinishEmbedding(result, watch);
            }
            var api = _apiResolver();
            result.Model = SelectEmbeddingModel(api);
            result.Provider = api.Provider;
            Uri host;
            if (Uri.TryCreate(api.EffectiveUrl, UriKind.Absolute, out host)) result.Host = host.Host;
            var key = _keyResolver != null ? _keyResolver(api) : "";
            if (string.IsNullOrEmpty(key))
            {
                result.ErrorCode = "missing_key";
                return FinishEmbedding(result, watch);
            }

            var url = api.IsGemini
                ? DeriveGeminiEmbeddingUrl(api.EffectiveUrl, result.Model)
                : DeriveEmbeddingsUrl(api.EffectiveUrl);
            if (string.IsNullOrEmpty(url))
            {
                result.ErrorCode = "invalid_endpoint";
                return FinishEmbedding(result, watch);
            }

            var model = result.Model;
            if (api.IsGemini)
            {
                if (model.IndexOf("embed", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    result.ErrorCode = "unsupported_model";
                    return FinishEmbedding(result, watch);
                }
            }
            else if (!(string.Equals(model, "text-embedding-3-small", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(model, "text-embedding-3-large", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(model, "text-embedding-ada-002", StringComparison.OrdinalIgnoreCase) ||
                model.IndexOf("embedding", StringComparison.OrdinalIgnoreCase) >= 0 ||
                model.IndexOf("embed-", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                result.ErrorCode = "unsupported_model";
                return FinishEmbedding(result, watch);
            }

            var body = api.IsGemini
                ? new JObject
                {
                    ["model"] = model.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? model : "models/" + model,
                    ["content"] = new JObject
                    {
                        ["parts"] = new JArray(new JObject { ["text"] = TextUtil.Truncate(text, 4000) })
                    }
                }
                : new JObject
                {
                    ["model"] = model,
                    ["input"] = TextUtil.Truncate(text, 4000)
                };

            var spec = new HttpRequestSpec
            {
                Method = HttpMethodKind.Post,
                Url = url,
                Body = body.ToString(),
                TimeoutSeconds = 30
            };
            if (api.IsGemini) spec.AddHeader("x-goog-api-key", key);
            else spec.AddHeader("Authorization", "Bearer " + key);
            spec.AddHeader("Content-Type", "application/json");
            if (api.CustomHeaders != null)
                foreach (var header in api.CustomHeaders) spec.AddHeader(header.Key, header.Value);
            if (api.CustomBody != null)
            {
                var extra = JObject.FromObject(api.CustomBody);
                foreach (var property in extra.Properties())
                {
                    if (string.Equals(property.Name, "model", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(property.Name, api.IsGemini ? "content" : "input", StringComparison.OrdinalIgnoreCase)) continue;
                    body[property.Name] = property.Value.DeepClone();
                }
                spec.Body = body.ToString();
            }

            try
            {
                result.HttpRequests = 1;
                var response = await _http.SendAsync(spec, ct).ConfigureAwait(false);
                result.DurationMs = response.DurationMs;
                if (!response.IsSuccess)
                {
                    result.ErrorCode = "http_" + response.StatusCode.ToString(CultureInfo.InvariantCulture);
                    RegisterFailure("HTTP " + response.StatusCode.ToString(CultureInfo.InvariantCulture));
                    return FinishEmbedding(result, watch);
                }

                var vector = ParseEmbedding(response.Body);
                if (vector == null || vector.Length == 0)
                {
                    result.ErrorCode = "invalid_response";
                    RegisterFailure("空向量");
                    return FinishEmbedding(result, watch);
                }

                result.Vector = vector;
                result.InputTokens = ParseInputTokens(response.Body);
                _dimensions = vector.Length;
                _failures = 0;
                return FinishEmbedding(result, watch);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                result.ErrorCode = "network_error";
                RegisterFailure("网络错误");
                return FinishEmbedding(result, watch);
            }
        }

        public static string SelectEmbeddingModel(ApiProfile api)
        {
            if (!string.IsNullOrWhiteSpace(api.EmbeddingModel)) return api.EmbeddingModel.Trim();
            if (api.IsGemini) return "text-embedding-004";
            return string.IsNullOrEmpty(api.SubModel) ? api.Model : api.SubModel;
        }

        private static EmbeddingCallResult FinishEmbedding(EmbeddingCallResult result, Stopwatch watch)
        {
            watch.Stop();
            if (result.DurationMs <= 0) result.DurationMs = watch.ElapsedMilliseconds;
            return result;
        }

        private static int ParseInputTokens(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return 0;
            try
            {
                var root = JObject.Parse(body);
                var usage = root["usage"];
                if (usage != null)
                {
                    int value;
                    if (int.TryParse((string)usage["prompt_tokens"], NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return value;
                    if (int.TryParse((string)usage["promptTokens"], NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return value;
                    if (int.TryParse((string)usage["total_tokens"], NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return value;
                    if (int.TryParse((string)usage["totalTokens"], NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return value;
                }
                int metadataValue;
                var metadata = root["usageMetadata"];
                if (int.TryParse((string)metadata?["promptTokenCount"], NumberStyles.Integer, CultureInfo.InvariantCulture, out metadataValue)) return metadataValue;
                if (int.TryParse((string)metadata?["totalTokenCount"], NumberStyles.Integer, CultureInfo.InvariantCulture, out metadataValue)) return metadataValue;
            }
            catch (Exception) { }
            return 0;
        }

        private void RegisterFailure(string reason)
        {
            _failures++;
            if (_log != null) _log.Log(LogLevel.Warning, "embed", "嵌入失败(" + reason + ") 第 " + _failures + " 次");

            // 连续失败就彻底关掉，避免每次对话都白等一次超时
            if (_failures >= 2)
            {
                _disabled = true;
                if (_log != null) _log.Log(LogLevel.Info, "embed", "已停用向量检索，改用关键词检索");
            }
        }

        public static string DeriveGeminiEmbeddingUrl(string configuredUrl, string model)
        {
            var url = string.IsNullOrWhiteSpace(configuredUrl) ? GeminiChatProvider.DefaultBase : configuredUrl.Trim();
            url = url.TrimEnd('/');
            var safeModel = string.IsNullOrWhiteSpace(model) ? "text-embedding-004" : model.Trim();
            if (safeModel.StartsWith("models/", StringComparison.OrdinalIgnoreCase)) safeModel = safeModel.Substring(7);
            if (url.IndexOf("{model}", StringComparison.OrdinalIgnoreCase) >= 0)
                return ReplaceIgnoreCase(url, "{model}", safeModel) + ":embedContent";
            foreach (var suffix in new[] { ":streamGenerateContent", ":generateContent", ":embedContent" })
                if (url.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) { url = url.Substring(0, url.Length - suffix.Length); break; }
            int modelsIndex = url.IndexOf("/models/", StringComparison.OrdinalIgnoreCase);
            if (modelsIndex >= 0) url = url.Substring(0, modelsIndex + "/models".Length);
            else if (!url.EndsWith("/models", StringComparison.OrdinalIgnoreCase)) url += "/models";
            return url + "/" + safeModel + ":embedContent";
        }

        private static string ReplaceIgnoreCase(string text, string oldValue, string newValue)
        {
            int index = text.IndexOf(oldValue, StringComparison.OrdinalIgnoreCase);
            return index < 0 ? text : text.Substring(0, index) + newValue + text.Substring(index + oldValue.Length);
        }

        /// <summary>/v1/chat/completions → /v1/embeddings</summary>
        public static string DeriveEmbeddingsUrl(string chatUrl)
        {
            if (string.IsNullOrEmpty(chatUrl)) return "";

            var url = chatUrl.Trim();
            var suffixes = new string[] { "/chat/completions", "/completions", "/responses" };

            foreach (var suffix in suffixes)
            {
                if (url.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    url = url.Substring(0, url.Length - suffix.Length);
                    break;
                }
            }

            url = url.TrimEnd('/');
            return url + "/embeddings";
        }

        /// <summary>兼容两种响应形态：{"data":[{"embedding":[...]}]} 与 {"embedding":[...]}。</summary>
        public static float[] ParseEmbedding(string body)
        {
            if (string.IsNullOrEmpty(body)) return null;

            try
            {
                var root = JObject.Parse(body);

                JArray array = null;
                var data = root["data"] as JArray;
                if (data != null && data.Count > 0)
                {
                    array = data[0]["embedding"] as JArray;
                }
                if (array == null)
                {
                    array = root["embedding"] as JArray;
                }
                if (array == null && root["embedding"] is JObject)
                {
                    array = ((JObject)root["embedding"])["values"] as JArray;
                }
                if (array == null) return null;

                var result = new float[array.Count];
                for (int i = 0; i < array.Count; i++)
                {
                    double value;
                    if (double.TryParse(array[i].ToString(), NumberStyles.Float,
                            CultureInfo.InvariantCulture, out value))
                    {
                        if (double.IsNaN(value) || double.IsInfinity(value)) return null;
                        result[i] = (float)value;
                        if (float.IsInfinity(result[i])) return null;
                    }
                    else return null;
                }
                return result;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
