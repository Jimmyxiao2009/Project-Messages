using System;
using System.Threading.Tasks;
using Windows.UI.Xaml.Controls;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Ui.Pages
{
    public sealed class KnowledgePage : DetailPage
    {
        protected override async Task BuildAsync()
        {
            var profile = Context.Profile;
            if (profile == null) throw new InvalidOperationException("请先选择档案。");
            Title("知识库", profile.Name);
            Text("自动注入 files 根目录下的文本文件，不递归；支持 md/txt/json/cs/py/js/ts/html/csv/yaml/yml/xml。每文件最多 1000 字符，总计最多 3000 字符。", true);
            var panel = new StackPanel();
            Body.Children.Add(panel);
            Func<Task> refresh = async delegate
            {
                panel.Children.Clear();
                var files = await new KnowledgeService(S.Files, S.Log).ListAsync(profile.Slug, Lifetime.Token);
                if (files.Count == 0)
                {
                    panel.Children.Add(new TextBlock { Text = "还没有可注入的知识库文件。", TextWrapping = Windows.UI.Xaml.TextWrapping.Wrap });
                    return;
                }
                foreach (var file in files)
                {
                    var row = new Button
                    {
                        Content = file.Name + "\n" + StorageStats.FormatBytes(file.SizeBytes) + " · 修改于 "
                            + (file.ModifiedAtUtc == default(DateTimeOffset) ? "未知" : file.ModifiedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm")),
                        HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = Windows.UI.Xaml.HorizontalAlignment.Stretch,
                        MinHeight = 52
                    };
                    row.Click += delegate { Go<FilePreviewPage>(null, file.Path); };
                    panel.Children.Add(row);
                }
            };
            await refresh();
            Command("刷新", Symbol.Refresh, refresh);
        }
    }
}
