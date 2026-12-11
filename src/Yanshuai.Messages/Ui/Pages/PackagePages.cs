using System;
using System.Threading.Tasks;
using System.Linq;
using Windows.Storage.Pickers;
using Windows.UI.Xaml.Controls;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Ui.Pages
{
    public sealed class PackagesPage : DetailPage
    {
        protected override async Task BuildAsync()
        {
            Title("Python 模块", "工具与扩展");
            Link<PythonConsolePage>("Python 控制台", "运行脚本、查看输出与停止");
            Text("导入纯 Python wheel。依赖包也可以逐个导入，原生扩展需要适配当前 ARM32 Python 运行时。", true);
            var runtime = S.ScriptRuntime;
            var status = runtime.GetStatus();
            Text(runtime.Name + " · " + runtime.Version, true);
            Text(status.Initialized ? "运行时已初始化" : status.InitializationFailed ? "运行时初始化失败" : "运行时尚未初始化", true);
            if (!string.IsNullOrEmpty(runtime.LastError)) Text("最近错误：" + runtime.LastError, true);
            if (status.CompletedRuns > 0)
                Text("已完成 " + status.CompletedRuns + " 次 · 最近退出码 " + status.LastExitCode + " · " + status.LastDurationMs + " ms" + (status.LastTimedOut ? " · 超时" : ""), true);
            Section("执行历史");
            var historyPanel = new StackPanel();
            Body.Children.Add(historyPanel);
            Func<Task> refreshHistory = async delegate
            {
                historyPanel.Children.Clear();
                var records = await runtime.ReadHistoryAsync(20, Lifetime.Token);
                if (records.Count == 0)
                {
                    historyPanel.Children.Add(new TextBlock { Text = "还没有脚本执行记录。", TextWrapping = Windows.UI.Xaml.TextWrapping.Wrap });
                    return;
                }
                for (int i = records.Count - 1; i >= 0; i--)
                {
                    var record = records[i];
                    historyPanel.Children.Add(new TextBlock
                    {
                        Text = record.At.ToLocalTime().ToString("MM-dd HH:mm:ss") + " · " + (record.Ok ? "成功" : "失败")
                            + " · " + record.DurationMs + " ms · exit " + record.ExitCode + (record.TimedOut ? " · 超时" : "")
                            + " · 源码 " + record.SourceLength + " 字符",
                        TextWrapping = Windows.UI.Xaml.TextWrapping.Wrap,
                        FontSize = 13
                    });
                    if (!string.IsNullOrEmpty(record.ErrorCode))
                        historyPanel.Children.Add(new TextBlock { Text = "错误码：" + record.ErrorCode, TextWrapping = Windows.UI.Xaml.TextWrapping.Wrap, FontSize = 12 });
                    if (!string.IsNullOrEmpty(record.StdOutPreview))
                        historyPanel.Children.Add(new TextBlock { Text = "stdout：" + record.StdOutPreview, TextWrapping = Windows.UI.Xaml.TextWrapping.Wrap, FontSize = 12 });
                    if (!string.IsNullOrEmpty(record.StdErrPreview))
                        historyPanel.Children.Add(new TextBlock { Text = "stderr：" + record.StdErrPreview, TextWrapping = Windows.UI.Xaml.TextWrapping.Wrap, FontSize = 12 });
                }
            };
            await refreshHistory();
            Command("刷新历史", Symbol.Refresh, async delegate { await refreshHistory(); }, true);
            Command("清除历史", Symbol.Delete, async delegate
            {
                RequireIdle();
                if (!await Confirm("清除脚本执行历史？", "只清除诊断记录，不卸载已安装模块。", "清除")) return;
                await runtime.ClearHistoryAsync(Lifetime.Token);
                await refreshHistory();
                Status.Text = "脚本执行历史已清除。";
            }, true);
            Command("运行自检", Symbol.Refresh, async delegate {
                RequireIdle();
                var result = await runtime.RunAsync(new ScriptRequest
                {
                    Source = "import sys\nprint(sys.version)\nprint('python-ok')",
                    TimeoutSeconds = 10,
                    MaxOutputChars = 4000
                }, Lifetime.Token);
                Section("自检输出");
                Text(result.Ok ? result.StdOut : result.StdErr, true);
                Text("退出码 " + result.ExitCode + " · " + result.DurationMs + " ms" + (result.TimedOut ? " · 超时" : ""), true);
                await refreshHistory();
            }, true);
            var store = new PythonWheelStore(S.Files);
            Command("导入 wheel", Symbol.Import, async delegate
            {
                RequireIdle();
                var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
                picker.FileTypeFilter.Add(".whl");
                var file = await picker.PickSingleFileAsync();
                if (file == null) return;
                var result = await store.InstallWithResultAsync(file.Name, await FilesPage.ReadBytes(file, 32 * 1024 * 1024), Lifetime.Token);
                await BuildAsync();
                Status.Text = "已安装 " + result.Package.Name + " " + result.Package.Version;
                if (result.Warnings.Count > 0) Status.Text += "\n" + string.Join("\n", result.Warnings.ToArray());
            });

            var packages = await store.ListDetailedAsync();
            if (packages.Count == 0) Text("还没有安装模块。");
            foreach (var package in packages)
            {
                var dependencies = package.Dependencies.Count == 0
                    ? "无声明依赖"
                    : "依赖：" + string.Join("、", package.Dependencies.Select(d => d.Name + (string.IsNullOrEmpty(d.Specifier) ? "" : " " + d.Specifier)).ToArray());
                Row(package.Name + (string.IsNullOrEmpty(package.Version) ? "" : " " + package.Version),
                    package.Source + " · " + dependencies + " · 点击可卸载", async delegate
                {
                    RequireIdle();
                    if (!await Confirm("卸载 " + package.Name + "？", "卸载后，此模块将从 Python 的导入目录移除。", "卸载")) return;
                    await store.UninstallAsync(package.Name, Lifetime.Token);
                    await BuildAsync();
                    Status.Text = "已卸载 " + package.Name + "。已导入的模块会在重启应用后清除。";
                });
            }
        }
    }
}
