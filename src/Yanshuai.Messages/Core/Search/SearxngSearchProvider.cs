using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Yanshuai.Messages.Core
{
    public sealed class SearxngSearchProvider : SearchProviderBase
    {
        private readonly IHttpTransport _http;
        public SearxngSearchProvider(IHttpTransport http) { _http = http; }
        public override string Name { get { return "searxng"; } }

        public override async Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken ct)
        {
            var settings = request.Settings ?? new SearchSettings();
            string apiKey = settings.GetApiKey(Name);
            string baseUrl = settings.GetBaseUrl(Name);
            if (string.IsNullOrWhiteSpace(baseUrl))
                throw new SearchProviderException("config", "SearXNG 需要服务地址。请在「我的 → 联网搜索」填写。");
            string url = baseUrl.TrimEnd('/') + "/search?q=" + Uri.EscapeDataString(request.Query ?? "") + "&format=json";
            var spec = MakeSpec(settings, url, HttpMethodKind.Get);
            if (!string.IsNullOrWhiteSpace(apiKey)) spec.AddHeader("Authorization", "Bearer " + apiKey.Trim());
            var response = await _http.SendAsync(spec, ct).ConfigureAwait(false);
            ThrowForStatus(response, "SearXNG");
            var root = ParseObject(response.Body, "SearXNG");
            int max = Math.Max(1, request.MaxResults > 0 ? request.MaxResults : settings.MaxResults);
            var hits = new List<SearchResult>();
            var array = root["results"] as JArray;
            if (array != null)
            {
                foreach (var item in array)
                {
                    if (item == null) continue;
                    hits.Add(new SearchResult
                    {
                        Title = (string)item["title"] ?? "",
                        Url = (string)item["url"] ?? "",
                        Snippet = (string)item["content"] ?? "",
                        Score = ReadScore(item["score"])
                    });
                    if (hits.Count >= max) break;
                }
            }
            return SearchResponse.Normalize(Name, hits, max);
        }

        private static double ReadScore(JToken token)
        {
            double value;
            return token != null && double.TryParse(token.ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out value) ? value : 0;
        }
    }
}
