using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Tests
{
    public static class SearchProviderTests
    {
        public static void Register()
        {
            Runner.Add("搜索 Provider", "每个搜索源密钥独立保存且旧密钥仅作迁移回退", delegate
            {
                var store = new InMemoryFileStore();
                var secrets = new InMemorySecretStore();
                var workspace = new Workspace(store, secrets, NullLogger.Instance, SystemClock.Instance);
                workspace.InitializeAsync().GetAwaiter().GetResult();
                workspace.Settings.Search.Provider = "tavily";
                workspace.Settings.Search.ApiKey = "legacy";
                workspace.Settings.Search.SetApiKey("tavily", "tavily-key");
                workspace.Settings.Search.SetApiKey("searxng", "searx-key");
                workspace.SaveSettingsAsync().GetAwaiter().GetResult();
                var raw = store.Peek(Workspace.SharedSettingsPath);
                Check.False(raw.Contains("tavily-key") && raw.Contains("searx-key"), "设置文件不含密钥");
                var reloaded = new Workspace(store, secrets, NullLogger.Instance, SystemClock.Instance);
                reloaded.InitializeAsync().GetAwaiter().GetResult();
                Check.Equal("tavily-key", reloaded.Settings.Search.GetApiKey("tavily"), "Tavily 独立密钥");
                Check.Equal("searx-key", reloaded.Settings.Search.GetApiKey("searxng"), "SearXNG 独立密钥");
                Check.Equal("legacy", reloaded.Settings.Search.GetApiKey("bing"), "旧密钥兼容回退");
            });

            Runner.Add("搜索 Provider", "Tavily 使用 Bearer 认证并发送全部请求选项", delegate
            {
                var http = new FakeHttpTransport
                {
                    NextBody = "{\"results\":[{\"title\":\"T\",\"url\":\"https://example.com/a\",\"content\":\"C\"}],\"answer\":\"A\",\"images\":[\"https://example.com/i.png\"]}"
                };
                var settings = new SearchSettings
                {
                    Provider = "tavily",
                    ApiKey = "test-key",
                    MaxResults = 7,
                    TavilyDepth = "advanced",
                    Topic = "news",
                    TimeRange = "week",
                    IncludeDomains = "example.com, foo.com",
                    ExcludeDomains = "bar.com",
                    IncludeAnswer = true,
                    IncludeImages = true,
                    IncludeRawContent = true
                };
                var response = SearchProviderFactory.SearchAsync(settings, http, "query", "en-US", 7, CancellationToken.None).Result;
                Check.Equal("tavily", response.Provider, "实际提供方");
                Check.Equal("A", response.Answer, "摘要");
                Check.EqualInt(1, response.Results.Count, "结果数");
                Check.EqualInt(1, response.Images.Count, "图片数");
                Check.EqualInt(1, http.Requests.Count, "只请求一次");
                var request = http.Requests[0];
                Check.Equal(HttpMethodKind.Post, request.Method, "POST");
                Check.Equal("https://api.tavily.com/search", request.Url, "Tavily 端点");
                Check.Equal("Bearer test-key", request.Headers["Authorization"], "Bearer 认证");
                Check.NotContains(request.Body, "api_key", "密钥不进请求体");
                var body = JObject.Parse(request.Body);
                Check.Equal("advanced", body["search_depth"].ToString(), "搜索深度");
                Check.Equal("news", body["topic"].ToString(), "主题");
                Check.Equal("week", body["time_range"].ToString(), "时间范围");
                Check.EqualInt(2, ((JArray)body["include_domains"]).Count, "包含域名");
                Check.EqualInt(1, ((JArray)body["exclude_domains"]).Count, "排除域名");
                Check.True(body["include_raw_content"].Value<bool>(), "原文选项");
            });

            Runner.Add("搜索 Provider", "Tavily 429 返回可读错误且不会静默回退 Bing", delegate
            {
                var http = new FakeHttpTransport { NextStatus = 429, NextBody = "{\"error\":{\"message\":\"rate limited\"}}" };
                var settings = new SearchSettings { Provider = "tavily", ApiKey = "test-key" };
                var tool = new WebSearchTool();
                var result = tool.InvokeAsync("{\"query\":\"q\"}", new ToolContext { Http = http, Search = settings }, CancellationToken.None).Result;
                Check.False(result.Ok, "应失败");
                Check.Equal("http_429", result.ErrorCode, "429 错误码");
                Check.Contains(result.Content, "Tavily", "指明实际提供方");
                Check.Contains(result.Content, "限流", "可理解提示");
                Check.EqualInt(1, http.Requests.Count, "没有回退请求");
                Check.Contains(http.Requests[0].Url, "api.tavily.com", "请求确实发往 Tavily");
            });

            Runner.Add("搜索 Provider", "DuckDuckGo 选择后不会走 Bing", delegate
            {
                var http = new FakeHttpTransport
                {
                    NextBody = "<a class=\"result__a\" href=\"//duckduckgo.com/l/?uddg=https%3A%2F%2Fexample.com%2Fa\">Title</a><a class=\"result__snippet\">Snippet</a>"
                };
                var settings = new SearchSettings { Provider = "duckduckgo" };
                var response = SearchProviderFactory.SearchAsync(settings, http, "q", "zh-CN", 5, CancellationToken.None).Result;
                Check.EqualInt(1, response.Results.Count, "解析一条结果");
                Check.Contains(http.Requests[0].Url, "duckduckgo.com", "使用 DDG 端点");
                Check.False(http.Requests[0].Url.Contains("bing.com"), "不是 Bing");
            });

            Runner.Add("搜索 Provider", "Bing HTML 结果保留 URL 标题摘要", delegate
            {
                var http = new FakeHttpTransport
                {
                    NextBody = "<li class=\"b_algo\"><h2><a href=\"https://example.com/a\">Title</a></h2><p>Snippet</p></li>"
                };
                var settings = new SearchSettings { Provider = "bing" };
                var response = SearchProviderFactory.SearchAsync(settings, http, "q", "en-US", 5, CancellationToken.None).Result;
                Check.EqualInt(1, response.Results.Count, "一条结果");
                Check.Equal("https://example.com/a", response.Results[0].Url, "URL");
                Check.Equal("Title", response.Results[0].Title, "标题");
                Check.Equal("Snippet", response.Results[0].Snippet, "摘要");
                Check.Contains(http.Requests[0].Url, "mkt=en-US", "市场参数");
            });

            Runner.Add("搜索 Provider", "SearXNG 缺少地址时明确报错且不发请求", delegate
            {
                var http = new FakeHttpTransport();
                var settings = new SearchSettings { Provider = "searxng" };
                var error = Check.Throws<SearchProviderException>(delegate
                {
                    SearchProviderFactory.SearchAsync(settings, http, "q", "zh-CN", 5, CancellationToken.None).GetAwaiter().GetResult();
                }, "应报配置错误");
                Check.Equal("config", error.Code, "配置错误码");
                Check.EqualInt(0, http.Requests.Count, "没有网络请求");
            });

            Runner.Add("搜索 Provider", "结果按分数排序并按规范化 URL 去重", delegate
            {
                var response = SearchResponse.Normalize("tavily", new[]
                {
                    new SearchResult { Url = "https://a.test/path?x=1", Score = 0.1 },
                    new SearchResult { Url = "https://b.test/path", Score = 0.9 },
                    new SearchResult { Url = "https://a.test/path?x=2", Score = 0.8 }
                }, 5);
                Check.EqualInt(2, response.Results.Count, "去重后两条");
                Check.Equal("https://b.test/path", response.Results[0].Url, "高分优先");
            });

            Runner.Add("搜索 Provider", "旧地址迁移后不会串到其他搜索源", delegate
            {
                var settings = new GlobalSettings();
                settings.Search.Provider = "bing";
                settings.Search.BaseUrl = "https://bing.example.test/search";
                settings.Repair();
                settings.Search.Provider = "tavily";
                Check.Equal("", settings.Search.GetBaseUrl("tavily"), "Tavily 不继承 Bing 地址");
                Check.Equal("https://bing.example.test/search", settings.Search.GetBaseUrl("bing"), "Bing 保留旧地址");
            });

            Runner.Add("搜索 Provider", "调用记录包含用途耗时 HTTP 次数且不保存查询正文", delegate
            {
                var http = new FakeHttpTransport { NextBody = "{\"results\":[{\"title\":\"T\",\"url\":\"https://example.com/a\",\"content\":\"C\"}]}" };
                var settings = new SearchSettings { Provider = "tavily", ApiKey = "secret" };
                var record = SearchProviderFactory.SearchTrackedAsync(settings, http, "private query", "zh-CN", 3, CancellationToken.None).GetAwaiter().GetResult();
                Check.Equal("", record.ErrorCode, "成功");
                Check.Contains(record.Response.RequestId, "search-", "稳定请求 ID");
                Check.EqualInt(1, record.Response.HttpRequests, "HTTP 次数");
                Check.EqualInt(1, record.Response.Results.Count, "结果数");
                var json = JObject.FromObject(record.Response);
                Check.False(json.ToString().Contains("private query"), "记录不含查询正文");
                Check.False(json.ToString().Contains("secret"), "记录不含密钥");
            });

            Runner.Add("搜索 Provider", "搜索失败记录错误码且仍不回退其他源", delegate
            {
                var http = new FakeHttpTransport { NextStatus = 429, NextBody = "{\"error\":{\"message\":\"limited\"}}" };
                var settings = new SearchSettings { Provider = "tavily", ApiKey = "secret" };
                var record = SearchProviderFactory.SearchTrackedAsync(settings, http, "q", "zh-CN", 3, CancellationToken.None).GetAwaiter().GetResult();
                Check.Equal("http_429", record.ErrorCode, "错误码");
                Check.Contains(record.ErrorMessage, "Tavily", "指明实际源");
                Check.EqualInt(1, http.Requests.Count, "没有回退");
                Check.EqualInt(1, record.Response.HttpRequests, "失败请求也计数");
            });

            Runner.Add("搜索 Provider", "未知搜索源不会默认回退 Bing", delegate
            {
                var http = new FakeHttpTransport();
                var settings = new SearchSettings { Provider = "unknown" };
                var error = Check.Throws<SearchProviderException>(delegate
                {
                    SearchProviderFactory.SearchAsync(settings, http, "q", "zh-CN", 5, CancellationToken.None).GetAwaiter().GetResult();
                }, "应报未知源");
                Check.Contains(error.Message, "未知搜索源", "明确指出问题");
                Check.EqualInt(0, http.Requests.Count, "没有静默回退");
            });
        }
    }
}
