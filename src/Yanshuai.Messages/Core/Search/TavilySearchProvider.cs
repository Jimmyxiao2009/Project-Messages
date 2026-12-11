using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Yanshuai.Messages.Core
{
    public sealed class TavilySearchProvider : SearchProviderBase
    {
        private readonly IHttpTransport _http;
        public TavilySearchProvider(IHttpTransport http) { _http = http; }
        public override string Name { get { return "tavily"; } }

        public override async Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken ct)
        {
            var settings = request.Settings ?? new SearchSettings();
            string apiKey = settings.GetApiKey(Name);
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new SearchProviderException("auth", "Tavily 需要 API Key。请在「我的 → 联网搜索」填写。");
            string url = string.IsNullOrWhiteSpace(settings.GetBaseUrl(Name))
                ? "https://api.tavily.com/search"
                : settings.GetBaseUrl(Name);
            int max = Math.Max(1, Math.Min(20, request.MaxResults > 0 ? request.MaxResults : settings.MaxResults));
            var body = new JObject
            {
                ["query"] = request.Query ?? "",
                ["max_results"] = max,
                ["search_depth"] = string.Equals(settings.TavilyDepth, "advanced", StringComparison.OrdinalIgnoreCase) ? "advanced" : "basic",
                ["include_answer"] = settings.IncludeAnswer,
                ["include_images"] = settings.IncludeImages,
                ["include_raw_content"] = settings.IncludeRawContent
            };
            string topic = (settings.Topic ?? "general").Trim().ToLowerInvariant();
            if (topic == "news" || topic == "finance") body["topic"] = topic;
            string timeRange = (settings.TimeRange ?? "").Trim().ToLowerInvariant();
            if (timeRange == "day" || timeRange == "week" || timeRange == "month" || timeRange == "year")
                body["time_range"] = timeRange;
            var include = SplitList(settings.IncludeDomains);
            var exclude = SplitList(settings.ExcludeDomains);
            if (include.Length > 0) body["include_domains"] = new JArray(include);
            if (exclude.Length > 0) body["exclude_domains"] = new JArray(exclude);

            var spec = MakeSpec(settings, url, HttpMethodKind.Post);
            spec.Body = body.ToString(Formatting.None);
            spec.AddHeader("Authorization", "Bearer " + apiKey.Trim());
            spec.AddHeader("Content-Type", "application/json");
            var response = await _http.SendAsync(spec, ct).ConfigureAwait(false);
            ThrowForStatus(response, "Tavily");
            var root = ParseObject(response.Body, "Tavily");
            var results = new List<SearchResult>();
            var array = root["results"] as JArray;
            if (array != null)
            {
                foreach (var item in array)
                {
                    if (item == null) continue;
                    results.Add(new SearchResult
                    {
                        Title = (string)item["title"] ?? "",
                        Url = (string)item["url"] ?? "",
                        Snippet = (string)item["content"] ?? "",
                        RawContent = (string)item["raw_content"] ?? "",
                        Score = ReadScore(item["score"])
                    });
                }
            }
            var normalized = SearchResponse.Normalize(Name, results, max);
            normalized.Answer = (string)root["answer"] ?? "";
            var images = new List<string>();
            var imageArray = root["images"] as JArray;
            if (imageArray != null)
            {
                foreach (var image in imageArray)
                {
                    string value = image.Type == JTokenType.String ? image.ToString() : (string)image?["url"];
                    if (!string.IsNullOrWhiteSpace(value)) images.Add(value);
                }
            }
            normalized.Images = images;
            return normalized;
        }

        private static double ReadScore(JToken token)
        {
            double value;
            return token != null && double.TryParse(token.ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out value) ? value : 0;
        }

    }
}
