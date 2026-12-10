using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Yanshuai.Messages.Core
{
    public sealed class BingSearchProvider : SearchProviderBase
    {
        private readonly IHttpTransport _http;
        public BingSearchProvider(IHttpTransport http) { _http = http; }
        public override string Name { get { return "bing"; } }

        public override async Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken ct)
        {
            var settings = request.Settings ?? new SearchSettings();
            string baseUrl = string.IsNullOrWhiteSpace(settings.GetBaseUrl(Name))
                ? "https://www.bing.com/search"
                : settings.GetBaseUrl(Name).Trim().TrimEnd('/');
            string market = NormalizeMarket(request.Market);
            int max = Math.Max(1, request.MaxResults > 0 ? request.MaxResults : settings.MaxResults);
            var trace = new StringBuilder();

            try
            {
                string htmlUrl = baseUrl + "?q=" + Uri.EscapeDataString(request.Query ?? "")
                    + "&setlang=" + market + "&mkt=" + market
                    + "&count=" + (max * 2).ToString(CultureInfo.InvariantCulture);
                var html = await _http.SendAsync(MakeSpec(settings, htmlUrl, HttpMethodKind.Get), ct).ConfigureAwait(false);
                if (!html.IsSuccess) trace.Append("html:HTTP").Append(html.StatusCode.ToString(CultureInfo.InvariantCulture));
                else
                {
                    var hits = ParseHtml(html.Body, max);
                    if (hits.Count > 0) return SearchResponse.Normalize(Name, hits, max);
                    trace.Append("html:0条/len=").Append((html.Body ?? "").Length);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { trace.Append("html:").Append(ex.GetType().Name); }

            try
            {
                string rssUrl = baseUrl + "?q=" + Uri.EscapeDataString(request.Query ?? "")
                    + "&format=rss&count=" + (max * 2).ToString(CultureInfo.InvariantCulture)
                    + "&mkt=" + market + "&setlang=" + market;
                var rss = await _http.SendAsync(MakeSpec(settings, rssUrl, HttpMethodKind.Get), ct).ConfigureAwait(false);
                if (!rss.IsSuccess) trace.Append(" rss:HTTP").Append(rss.StatusCode.ToString(CultureInfo.InvariantCulture));
                else
                {
                    var hits = ParseRss(rss.Body, max);
                    if (hits.Count > 0) return SearchResponse.Normalize(Name, hits, max);
                    trace.Append(" rss:0条/len=").Append((rss.Body ?? "").Length);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { trace.Append(" rss:").Append(ex.GetType().Name); }

            throw new SearchProviderException("search", "Bing 未返回可解析结果（" + trace.ToString().Trim() + "）。");
        }

        private static string NormalizeMarket(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "zh-CN";
            var match = Regex.Match(raw.Trim(), "^([A-Za-z]{2})[-_]([A-Za-z]{2})$");
            return match.Success ? match.Groups[1].Value.ToLowerInvariant() + "-" + match.Groups[2].Value.ToUpperInvariant() : "zh-CN";
        }

        private static List<SearchResult> ParseRss(string xml, int max)
        {
            var hits = new List<SearchResult>();
            if (string.IsNullOrEmpty(xml)) return hits;
            try
            {
                var document = XDocument.Parse(xml);
                foreach (var item in document.Descendants().Where(e => e.Name.LocalName == "item"))
                {
                    if (hits.Count >= max) break;
                    string title = "", link = "", description = "";
                    foreach (var element in item.Elements())
                    {
                        var name = element.Name.LocalName;
                        if (name == "title") title = element.Value;
                        else if (name == "link") link = element.Value;
                        else if (name == "description") description = element.Value;
                    }
                    if (string.IsNullOrWhiteSpace(link)) continue;
                    hits.Add(new SearchResult
                    {
                        Title = WebText.DecodeEntities(title).Trim(),
                        Url = link.Trim(),
                        Snippet = WebText.HtmlToText(WebText.DecodeEntities(description))
                    });
                }
            }
            catch (Exception) { }
            return hits;
        }

        private static List<SearchResult> ParseHtml(string html, int max)
        {
            var hits = new List<SearchResult>();
            if (string.IsNullOrEmpty(html)) return hits;
            foreach (Match block in Regex.Matches(html, "<li[^>]*class=\"[^\"]*b_algo[^\"]*\"[^>]*>(.*?)</li>",
                RegexOptions.Singleline | RegexOptions.IgnoreCase))
            {
                if (hits.Count >= max) break;
                string inner = block.Groups[1].Value;
                var link = Regex.Match(inner, "<h2[^>]*>\\s*<a[^>]*href=\"([^\"]+)\"[^>]*>(.*?)</a>",
                    RegexOptions.Singleline | RegexOptions.IgnoreCase);
                if (!link.Success) continue;
                string url = WebText.DecodeEntities(link.Groups[1].Value).Trim();
                if (url.Length == 0 || url.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)) continue;
                string title = WebText.DecodeEntities(Regex.Replace(link.Groups[2].Value, "<[^>]+>", "")).Trim();
                string snippet = "";
                var snip = Regex.Match(inner, "<p[^>]*>(.*?)</p>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                if (snip.Success) snippet = WebText.DecodeEntities(Regex.Replace(snip.Groups[1].Value, "<[^>]+>", "")).Trim();
                hits.Add(new SearchResult { Title = title, Url = url, Snippet = snippet });
            }
            return hits;
        }
    }
}
