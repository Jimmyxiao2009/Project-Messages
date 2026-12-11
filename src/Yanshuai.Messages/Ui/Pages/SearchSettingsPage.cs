using System;
using System.Threading.Tasks;
using Windows.UI.Xaml.Controls;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Ui.Pages
{
    public sealed class SearchSettingsPage : DetailPage
    {
        protected override Task BuildAsync()
        {
            Title("联网搜索", "模型与能力");
            var source = W.Settings.Search;
            var provider = Choice("搜索源", new[] { "duckduckgo", "bing", "tavily", "searxng" }, source.Provider);
            var url = Field("服务地址（可选）", source.GetBaseUrl(source.Provider));
            var key = Secret("服务密钥（可选）", source.GetApiKey(source.Provider));
            provider.SelectionChanged += delegate
            {
                var selected = provider.SelectedItem as string;
                if (!string.IsNullOrEmpty(selected))
                {
                    url.Header = selected + " 服务地址（可选）";
                    url.Text = source.GetBaseUrl(selected);
                    key.Password = source.GetApiKey(selected);
                }
            };
            var count = Field("最多结果条数", source.MaxResults.ToString());
            var depth = Field("每条结果最多字数（0 不限）", source.Depth.ToString());
            var timeout = Field("请求超时秒数", source.TimeoutSeconds.ToString());
            var fetch = Toggle("允许抓取网页", source.AllowFetchPage);

            Section("Tavily 请求选项");
            var tavilyDepth = Choice("搜索深度", new[] { "basic", "advanced" }, source.TavilyDepth);
            var topic = Choice("主题", new[] { "general", "news", "finance" }, source.Topic);
            var timeRange = Choice("时间范围", new[] { "", "day", "week", "month", "year" }, source.TimeRange);
            var include = Field("包含域名（逗号分隔）", source.IncludeDomains);
            var exclude = Field("排除域名（逗号分隔）", source.ExcludeDomains);
            var answer = Toggle("返回 AI 摘要", source.IncludeAnswer);
            var images = Toggle("返回图片", source.IncludeImages);
            var raw = Toggle("返回网页原文", source.IncludeRawContent);

            Save(async delegate
            {
                RequireIdle();
                var draft = JsonBridge.Clone(source);
                draft.Provider = (string)provider.SelectedItem;
                draft.SetBaseUrl(draft.Provider, url.Text.Trim());
                draft.ApiKey = key.Password;
                draft.SetApiKey(draft.Provider, key.Password);
                draft.MaxResults = Int(count, 1, 50);
                draft.Depth = Int(depth, 0, 1000000);
                draft.TimeoutSeconds = Int(timeout, 1, 120);
                draft.AllowFetchPage = fetch.IsOn;
                draft.TavilyDepth = (string)tavilyDepth.SelectedItem;
                draft.Topic = (string)topic.SelectedItem;
                draft.TimeRange = (string)timeRange.SelectedItem;
                draft.IncludeDomains = include.Text.Trim();
                draft.ExcludeDomains = exclude.Text.Trim();
                draft.IncludeAnswer = answer.IsOn;
                draft.IncludeImages = images.IsOn;
                draft.IncludeRawContent = raw.IsOn;
                W.Settings.Search = draft;
                await W.SaveSettingsAsync();
            });
            Command("测试当前搜索源", Symbol.Refresh, async delegate {
                RequireIdle();
                var draft = JsonBridge.Clone(source);
                draft.Provider = (string)provider.SelectedItem;
                draft.SetBaseUrl(draft.Provider, url.Text.Trim());
                draft.ApiKey = key.Password;
                draft.SetApiKey(draft.Provider, key.Password);
                draft.MaxResults = Int(count, 1, 50);
                draft.Depth = Int(depth, 0, 1000000);
                draft.TimeoutSeconds = Int(timeout, 1, 120);
                draft.AllowFetchPage = fetch.IsOn;
                draft.TavilyDepth = (string)tavilyDepth.SelectedItem;
                draft.Topic = (string)topic.SelectedItem;
                draft.TimeRange = (string)timeRange.SelectedItem;
                draft.IncludeDomains = include.Text.Trim();
                draft.ExcludeDomains = exclude.Text.Trim();
                draft.IncludeAnswer = answer.IsOn;
                draft.IncludeImages = images.IsOn;
                draft.IncludeRawContent = raw.IsOn;
                var record = await SearchProviderFactory.SearchTrackedAsync(draft, S.Http, "测试", "zh-CN", 3, Lifetime.Token);
                if (!string.IsNullOrEmpty(record.ErrorCode)) throw new InvalidOperationException(record.ErrorMessage);
                Section("实测结果");
                Text(record.Response.Provider + " · " + record.Response.Results.Count + " 条 · " + record.Response.HttpRequests + " 次 HTTP · " + record.Response.DurationMs + " ms", true);
                foreach (var hit in record.Response.Results) Text(hit.Title + "\n" + hit.Url, true);
                if (!string.IsNullOrWhiteSpace(record.Response.Answer)) Text("摘要：" + record.Response.Answer, true);
            }, true);
            return Task.CompletedTask;
        }
    }
}
