using System;
using System.Threading.Tasks;

namespace Yanshuai.Messages.Core
{
    public static class SearchProviderFactory
    {
        public static ISearchProvider Create(SearchSettings settings, IHttpTransport http)
        {
            if (http == null) throw new ArgumentNullException("http");
            string provider = (settings != null ? settings.Provider : "bing") ?? "bing";
            switch (provider.Trim().ToLowerInvariant())
            {
                case "tavily": return new TavilySearchProvider(http);
                case "searxng": return new SearxngSearchProvider(http);
                case "duckduckgo": return new DuckDuckGoSearchProvider(http);
                case "bing": return new BingSearchProvider(http);
                default:
                    throw new SearchProviderException("config", "未知搜索源：" + provider + "。请重新选择搜索源。");
            }
        }

        public static Task<SearchResponse> SearchAsync(SearchSettings settings, IHttpTransport http,
            string query, string market, int maxResults, System.Threading.CancellationToken ct)
        {
            var provider = Create(settings, http);
            return provider.SearchAsync(new SearchRequest
            {
                Query = query,
                Market = market,
                MaxResults = maxResults,
                Settings = settings ?? new SearchSettings()
            }, ct);
        }
    }
}
