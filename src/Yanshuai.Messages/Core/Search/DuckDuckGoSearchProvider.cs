using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Yanshuai.Messages.Core
{
    public sealed class DuckDuckGoSearchProvider : SearchProviderBase
    {
        private readonly IHttpTransport _http;
        private static readonly Regex Link = new Regex(
            @"<a[^>]+class=""result__a""[^>]+href=""([^""]+)""[^>]*>(.*?)</a>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        private static readonly Regex Snippet = new Regex(
            @"class=""result__snippet""[^>]*>(.*?)</a>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

        public DuckDuckGoSearchProvider(IHttpTransport http) { _http = http; }
        public override string Name { get { return "duckduckgo"; } }

        public override async Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken ct)
        {
            var settings = request.Settings ?? new SearchSettings();
            string baseUrl = string.IsNullOrWhiteSpace(settings.GetBaseUrl(Name))
                ? "https://html.duckduckgo.com/html/"
                : settings.GetBaseUrl(Name).Trim();
            string separator = baseUrl.IndexOf('?') >= 0 ? "&" : "?";
            string url = baseUrl + separator + "q=" + Uri.EscapeDataString(request.Query ?? "");
            var response = await _http.SendAsync(MakeSpec(settings, url, HttpMethodKind.Get), ct).ConfigureAwait(false);
            ThrowForStatus(response, "DuckDuckGo");
            int max = Math.Max(1, request.MaxResults > 0 ? request.MaxResults : settings.MaxResults);
            var links = Link.Matches(response.Body ?? "");
            var snippets = Snippet.Matches(response.Body ?? "");
            var hits = new List<SearchResult>();
            for (int i = 0; i < links.Count && hits.Count < max; i++)
            {
                string href = WebText.DecodeEntities(links[i].Groups[1].Value);
                href = UnwrapRedirect(href);
                if (string.IsNullOrEmpty(href) || href.IndexOf("duckduckgo.com", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                hits.Add(new SearchResult
                {
                    Title = WebText.HtmlToText(links[i].Groups[2].Value),
                    Url = href,
                    Snippet = i < snippets.Count ? WebText.HtmlToText(snippets[i].Groups[1].Value) : ""
                });
            }
            return SearchResponse.Normalize(Name, hits, max);
        }

        private static string UnwrapRedirect(string href)
        {
            if (string.IsNullOrEmpty(href)) return href;
            int index = href.IndexOf("uddg=", StringComparison.Ordinal);
            if (index < 0) return href;
            string value = href.Substring(index + 5);
            int amp = value.IndexOf('&');
            if (amp >= 0) value = value.Substring(0, amp);
            try { return Uri.UnescapeDataString(value); }
            catch (Exception) { return href; }
        }
    }
}
