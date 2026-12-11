using System;
using System.Threading;
using System.Threading.Tasks;

namespace Yanshuai.Messages.Core
{
    public sealed class SearchTrackingTransport : IHttpTransport
    {
        private readonly IHttpTransport _inner;
        public int Requests { get; private set; }
        public SearchTrackingTransport(IHttpTransport inner)
        {
            _inner = inner;
        }

        public Task<HttpResponseSpec> SendAsync(HttpRequestSpec request, CancellationToken ct)
        {
            Requests++;
            return _inner.SendAsync(request, ct);
        }

        public Task StreamLinesAsync(HttpRequestSpec request, Func<string, bool> onLine, CancellationToken ct)
        {
            Requests++;
            return _inner.StreamLinesAsync(request, onLine, ct);
        }
    }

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

        public static async Task<SearchResponse> SearchAsync(SearchSettings settings, IHttpTransport http,
            string query, string market, int maxResults, System.Threading.CancellationToken ct)
        {
            var response = await SearchTrackedAsync(settings, http, query, market, maxResults, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(response.ErrorCode))
                throw new SearchProviderException(response.ErrorCode, response.ErrorMessage, response.StatusCode);
            return response.Response;
        }

        public static async Task<SearchCallRecord> SearchTrackedAsync(SearchSettings settings, IHttpTransport http,
            string query, string market, int maxResults, System.Threading.CancellationToken ct)
        {
            var started = System.DateTimeOffset.UtcNow;
            var requestId = "search-" + Guid.NewGuid().ToString("N");
            var transport = new SearchTrackingTransport(http);
            try
            {
                var provider = Create(settings, transport);
                var response = await provider.SearchAsync(new SearchRequest
                {
                    Query = query,
                    Market = market,
                    MaxResults = maxResults,
                    Settings = settings ?? new SearchSettings(),
                    RequestId = requestId
                }, ct).ConfigureAwait(false);
                response.RequestId = requestId;
                response.StartedAtUtc = started;
                response.DurationMs = (long)Math.Max(0, (System.DateTimeOffset.UtcNow - started).TotalMilliseconds);
                response.HttpRequests = transport.Requests;
                return new SearchCallRecord { Response = response, ErrorCode = "" };
            }
            catch (OperationCanceledException) { throw; }
            catch (SearchProviderException ex)
            {
                return new SearchCallRecord
                {
                    Response = new SearchResponse
                    {
                        Provider = settings != null ? settings.Provider : "",
                        RequestId = requestId,
                        StartedAtUtc = started,
                        DurationMs = (long)Math.Max(0, (System.DateTimeOffset.UtcNow - started).TotalMilliseconds),
                        HttpRequests = transport.Requests,
                        ErrorCode = ex.Code
                    },
                    ErrorCode = ex.Code,
                    ErrorMessage = ex.Message,
                    StatusCode = ex.StatusCode
                };
            }
            catch (Exception ex)
            {
                return new SearchCallRecord
                {
                    Response = new SearchResponse
                    {
                        Provider = settings != null ? settings.Provider : "",
                        RequestId = requestId,
                        StartedAtUtc = started,
                        DurationMs = (long)Math.Max(0, (System.DateTimeOffset.UtcNow - started).TotalMilliseconds),
                        HttpRequests = transport.Requests,
                        ErrorCode = "search"
                    },
                    ErrorCode = "search",
                    ErrorMessage = "搜索失败（" + ex.GetType().Name + "）。"
                };
            }
        }
    }
}
