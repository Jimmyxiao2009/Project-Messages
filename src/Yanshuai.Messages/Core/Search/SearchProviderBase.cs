using System;
using System.Globalization;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Yanshuai.Messages.Core
{
    public abstract class SearchProviderBase : ISearchProvider
    {
        public abstract string Name { get; }
        public abstract Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken ct);

        protected static HttpRequestSpec MakeSpec(SearchSettings settings, string url, HttpMethodKind method)
        {
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)
                || (uri.Scheme != "https" && uri.Scheme != "http")
                || !string.IsNullOrEmpty(uri.UserInfo))
                throw new SearchProviderException("config", "搜索服务地址无效。");
            var spec = new HttpRequestSpec
            {
                Method = method,
                Url = url,
                TimeoutSeconds = settings != null && settings.TimeoutSeconds > 0 ? settings.TimeoutSeconds : 30,
                MaxResponseBytes = 4 * 1024 * 1024
            };
            string userAgent = settings != null ? settings.UserAgent : "";
            spec.AddHeader("User-Agent", string.IsNullOrWhiteSpace(userAgent)
                ? "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36"
                : userAgent);
            spec.AddHeader("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
            return spec;
        }

        protected static JObject ParseObject(string body, string provider)
        {
            if (string.IsNullOrWhiteSpace(body))
                throw new SearchProviderException("parse", provider + " 返回了空响应。");
            try { return JObject.Parse(body); }
            catch (Exception)
            {
                throw new SearchProviderException("parse", provider + " 返回的响应不是有效 JSON。");
            }
        }

        protected static void ThrowForStatus(HttpResponseSpec response, string provider)
        {
            if (response.IsSuccess) return;
            string detail = ReadError(response.Body);
            string message;
            switch (response.StatusCode)
            {
                case 401:
                case 403:
                    message = provider + " 拒绝了请求，请检查服务密钥与权限";
                    break;
                case 429:
                    message = provider + " 触发限流，请稍后重试";
                    break;
                default:
                    message = provider + " 请求失败（HTTP " + response.StatusCode.ToString(CultureInfo.InvariantCulture) + "）";
                    break;
            }
            throw new SearchProviderException("http_" + response.StatusCode.ToString(CultureInfo.InvariantCulture),
                message + (string.IsNullOrEmpty(detail) ? "。" : "：" + detail), response.StatusCode);
        }

        private static string ReadError(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return "";
            try
            {
                var root = JObject.Parse(body);
                var error = root["error"] ?? root["message"] ?? root["detail"];
                if (error == null) return "";
                string text = error["message"] != null ? error["message"].ToString() : error.ToString();
                return TextUtil.Truncate(TextUtil.Normalize(text), 240);
            }
            catch (Exception) { return ""; }
        }

        protected static string[] SplitList(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return new string[0];
            var items = value.Split(new[] { ',', '，', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var result = new System.Collections.Generic.List<string>();
            foreach (var item in items)
            {
                var clean = item.Trim();
                if (clean.Length > 0) result.Add(clean);
            }
            return result.ToArray();
        }
    }
}
