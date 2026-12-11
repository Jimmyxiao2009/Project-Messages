using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Yanshuai.Messages.Core
{
    public sealed class SearchResult
    {
        public string Title { get; set; } = "";
        public string Url { get; set; } = "";
        public string Snippet { get; set; } = "";
        public string RawContent { get; set; } = "";
        public string Provider { get; set; } = "";
        public double Score { get; set; }
    }

    public sealed class SearchResponse
    {
        public string Provider { get; set; } = "";
        public string Answer { get; set; } = "";
        public List<SearchResult> Results { get; set; } = new List<SearchResult>();
        public List<string> Images { get; set; } = new List<string>();
        public string RequestId { get; set; } = "";
        public DateTimeOffset StartedAtUtc { get; set; } = DateTimeOffset.UtcNow;
        public long DurationMs { get; set; }
        public int HttpRequests { get; set; }
        public string ErrorCode { get; set; } = "";

        public static SearchResponse Normalize(string provider, IEnumerable<SearchResult> results, int maxResults)
        {
            var response = new SearchResponse { Provider = provider ?? "" };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int limit = maxResults > 0 ? maxResults : 5;
            var ordered = new List<SearchResult>();
            foreach (var result in results ?? new List<SearchResult>())
            {
                if (result == null || string.IsNullOrWhiteSpace(result.Url)) continue;
                string url = result.Url.Trim();
                Uri uri;
                if (!Uri.TryCreate(url, UriKind.Absolute, out uri)
                    || (uri.Scheme != "https" && uri.Scheme != "http")) continue;
                string key = (uri.Scheme + "://" + uri.Authority + uri.AbsolutePath).TrimEnd('/');
                if (!seen.Add(key)) continue;
                result.Url = url;
                result.Provider = response.Provider;
                ordered.Add(result);
            }
            var sorted = ordered.Select((item, index) => new { Item = item, Index = index })
                .OrderByDescending(x => x.Item.Score).ThenBy(x => x.Index);
            foreach (var entry in sorted)
            {
                response.Results.Add(entry.Item);
                if (response.Results.Count >= limit) break;
            }
            return response;
        }
    }

    public sealed class SearchRequest
    {
        public string Query { get; set; } = "";
        public string Market { get; set; } = "zh-CN";
        public SearchSettings Settings { get; set; } = new SearchSettings();
        public int MaxResults { get; set; } = 5;
        public string RequestId { get; set; } = "";
    }

    public interface ISearchProvider
    {
        string Name { get; }
        Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken ct);
    }

    public sealed class SearchCallRecord
    {
        public SearchResponse Response { get; set; }
        public string ErrorCode { get; set; } = "";
        public string ErrorMessage { get; set; } = "";
        public int StatusCode { get; set; }
    }

    public sealed class SearchProviderException : Exception
    {
        public string Code { get; private set; }
        public int StatusCode { get; private set; }

        public SearchProviderException(string code, string message, int statusCode = 0)
            : base(message)
        {
            Code = code;
            StatusCode = statusCode;
        }
    }
}
