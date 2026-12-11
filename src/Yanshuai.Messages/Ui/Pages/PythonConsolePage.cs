using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Ui.Pages
{
    public sealed class PythonConsolePage : DetailPage
    {
        private CancellationTokenSource _run;

        protected override Task BuildAsync()
        {
            Title("Python 控制台", "工具与扩展");
            var profile = Context.Profile;
            var access = PythonConsolePolicy.Evaluate(profile, Context.Conversation, W.Permissions.Level);
            if (access == PythonConsoleAccess.Denied)
            {
                Text(profile == null ? "请先打开一个档案。" : "当前档案未启用脚本，或权限为只读。请先在档案设置中启用脚本并调整权限。", true);
                return Task.CompletedTask;
            }
            var runtime = S.ScriptRuntime;
            Text(runtime.Name + " · " + runtime.Version + (runtime.IsReal ? " · 真实运行时" : " · 开发桩"), true);
            Text(access == PythonConsoleAccess.Allowed
                ? "完全访问：运行前不再弹审批。"
                : "工作区修改：每次运行前需要确认。控制台不授予脚本任何宿主能力。", true);
            if (!runtime.IsAvailable) Text("当前设备没有可用的脚本运行时。", true);

            var code = new TextBox
            {
                Header = "Python 源码",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 220,
                FontFamily = new Windows.UI.Xaml.Media.FontFamily("Consolas"),
                Text = "import sys\nprint(sys.version)\nprint('python-ok')"
            };
            ScrollViewer.SetVerticalScrollBarVisibility(code, ScrollBarVisibility.Auto);
            Body.Children.Add(code);
            var timeout = Field("超时秒数（1–120）", "30");
            var output = new TextBox
            {
                Header = "stdout / stderr",
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 260,
                FontFamily = new Windows.UI.Xaml.Media.FontFamily("Consolas")
            };
            ScrollViewer.SetVerticalScrollBarVisibility(output, ScrollBarVisibility.Auto);
            Body.Children.Add(output);

            Command("运行", Symbol.Play, async delegate
            {
                RequireIdle();
                if (_run != null) throw new InvalidOperationException("已有脚本正在运行。");
                if (string.IsNullOrWhiteSpace(code.Text)) throw new ArgumentException("请输入 Python 源码。");
                int seconds;
                if (!int.TryParse(timeout.Text, out seconds) || seconds < 1 || seconds > 120) throw new ArgumentException("超时必须是 1–120 秒。");
                if (!runtime.IsAvailable) throw new InvalidOperationException("当前设备没有可用的脚本运行时。");
                if (access == PythonConsoleAccess.ApprovalRequired && !await Confirm("运行 Python 脚本？", "脚本可能在档案文件目录中读写文件或产生其他副作用。", "运行")) return;
                await S.Files.EnsureDirectoryAsync(WorkspaceLayout.FilesDir(profile.Slug));
                output.Text = "";
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Token))
                {
                    _run = cts;
                    cts.CancelAfter(TimeSpan.FromSeconds(seconds + 5));
                    try
                    {
                        var result = await runtime.RunAsync(new ScriptRequest
                        {
                            Source = code.Text,
                            WorkingDirectory = WorkspaceLayout.FilesDir(profile.Slug),
                            TimeoutSeconds = seconds,
                            MaxOutputChars = 20000,
                            AllowedHostCalls = new List<string>()
                        }, cts.Token);
                        output.Text = result == null ? "运行时没有返回结果。" : result.FormatForModel();
                        Status.Text = result != null && result.Ok ? "脚本执行完成。" : "脚本执行失败，请查看输出。";
                    }
                    catch (OperationCanceledException)
                    {
                        if (Lifetime.Token.IsCancellationRequested) throw;
                        output.Text = "执行已停止或超时。";
                        Status.Text = "脚本已停止。";
                    }
                    finally { _run = null; }
                }
            });
            Command("停止", Symbol.Stop, delegate
            {
                if (_run != null) _run.Cancel();
                Status.Text = "已请求停止脚本。";
                return Task.CompletedTask;
            });
            Command("清空输出", Symbol.Delete, delegate { output.Text = ""; return Task.CompletedTask; });
            return Task.CompletedTask;
        }
    }
}
