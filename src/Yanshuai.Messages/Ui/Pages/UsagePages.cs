using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage.Pickers;
using Windows.UI.Xaml.Controls;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Ui.Pages
{
    public sealed class GlobalUsagePage : DetailPage
    {
        private GlobalUsageReport _report;

        protected override Task BuildAsync()
        {
            Title("用量中心", "我的");
            Text("跨档案、会话和用途汇总技术日志。只读取元数据，不包含提示词、响应正文或密钥。", true);
            var range = Choice("时间范围", new[] { "今天", "最近 7 天", "最近 30 天", "全部" }, "最近 7 天");
            var profileNames = new List<string> { "全部档案" };
            var profileSlugs = new List<string> { "" };
            foreach (var p in W.Profiles)
            {
                profileNames.Add(p.Name);
                profileSlugs.Add(p.Slug);
            }
            var profile = Choice("档案", profileNames.ToArray(), "全部档案");
            var model = Field("模型（留空全部）", "");
            var provider = Field("Provider（留空全部）", "");
            var purpose = Field("用途（留空全部）", "");
            purpose.PlaceholderText = "chat / assistant / translation / search / embedding / tts";
            var results = new StackPanel();
            Body.Children.Add(results);

            Func<Task> refresh = async delegate
            {
                RequireIdle();
                var now = DateTimeOffset.Now;
                DateTimeOffset? from = null;
                if (range.SelectedIndex == 0) from = new DateTimeOffset(now.Date, now.Offset);
                else if (range.SelectedIndex == 1) from = now.AddDays(-7);
                else if (range.SelectedIndex == 2) from = now.AddDays(-30);
                int profileIndex = Math.Max(0, profile.SelectedIndex);
                _report = await S.GlobalUsage.QueryAsync(new GlobalUsageFilter
                {
                    FromUtc = from,
                    Model = model.Text.Trim(),
                    Provider = provider.Text.Trim(),
                    Purpose = purpose.Text.Trim(),
                    ProfileSlug = profileIndex >= 0 && profileIndex < profileSlugs.Count ? profileSlugs[profileIndex] : "",
                    MaxRecords = 5000
                }, Lifetime.Token);
                results.Children.Clear();
                var summary = Field("汇总", GlobalUsageLog.Format(_report), true);
                summary.IsReadOnly = true;
                results.Children.Add(summary);
                var budget = await S.Budget.EvaluateAsync(W.Settings.UsageBudget, 0, Lifetime.Token);
                Text(UsageBudgetService.Format(budget), true);
                if (_report.Records.Count > 0)
                {
                    Section("最近请求明细");
                    foreach (var record in _report.Records.Take(100))
                    {
                        var e = record.Entry;
                        Text(e.At.ToLocalTime().ToString("MM-dd HH:mm:ss") + " · " + record.ProfileSlug + "/" + record.ConversationId
                            + " · " + e.Purpose + " · " + e.Model + " · " + e.InputTokens + "/" + e.OutputTokens
                            + (e.Estimated ? " · 估算" : "") + (string.IsNullOrEmpty(e.Error) ? "" : " · " + e.Error), true);
                    }
                    if (_report.Records.Count > 100) Text("仅展示最近 100 条，导出包含全部已加载明细。", true);
                }
            };

            Command("查询", Symbol.Find, refresh);
            Command("导出 CSV", Symbol.Save, async delegate
            {
                RequireIdle();
                if (_report == null) throw new InvalidOperationException("请先查询用量。");
                await ExportAsync("用量-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv", GlobalUsageLog.ToCsv(_report), ".csv");
            });
            Command("导出 JSON", Symbol.Save, async delegate
            {
                RequireIdle();
                if (_report == null) throw new InvalidOperationException("请先查询用量。");
                await ExportAsync("用量-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json", JsonStore.Serialize(_report), ".json");
            });
            return Task.CompletedTask;
        }

        private async Task ExportAsync(string name, string content, string extension)
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = name
            };
            picker.FileTypeChoices.Add("言枢用量", new[] { extension });
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;
            await Windows.Storage.FileIO.WriteTextAsync(file, content);
            Status.Text = "已保存 " + file.Name;
        }
    }
}
