using System;
using System.Threading.Tasks;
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
            Text("导入纯 Python wheel。依赖包也可以逐个导入，原生扩展需要适配当前 ARM32 Python 运行时。", true);
            var runtime = S.ScriptRuntime;
            var status = runtime.GetStatus();
            Text(runtime.Name + " · " + runtime.Version, true);
            Text(status.Initialized ? "运行时已初始化" : status.InitializationFailed ? "运行时初始化失败" : "运行时尚未初始化", true);
            if (!string.IsNullOrEmpty(runtime.LastError)) Text("最近错误：" + runtime.LastError, true);
            if (status.CompletedRuns > 0)
                Text("已完成 " + status.CompletedRuns + " 次 · 最近退出码 " + status.LastExitCode + " · " + status.LastDurationMs + " ms" + (status.LastTimedOut ? " · 超时" : ""), true);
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
            }, true);
            var store = new PythonWheelStore(S.Files);
            Command("导入 wheel", Symbol.Import, async delegate
            {
                RequireIdle();
                var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
                picker.FileTypeFilter.Add(".whl");
                var file = await picker.PickSingleFileAsync();
                if (file == null) return;
                var name = await store.InstallAsync(file.Name, await FilesPage.ReadBytes(file, 32 * 1024 * 1024), Lifetime.Token);
                await BuildAsync();
                Status.Text = "已安装 " + name;
            });

            var packages = await store.ListAsync();
            if (packages.Count == 0) Text("还没有安装模块。");
            foreach (var package in packages)
            {
                var name = package;
                Row(name, "已安装 · 点击可卸载", async delegate
                {
                    RequireIdle();
                    if (!await Confirm("卸载 " + name + "？", "卸载后，此模块将从 Python 的导入目录移除。", "卸载")) return;
                    await store.UninstallAsync(name, Lifetime.Token);
                    await BuildAsync();
                    Status.Text = "已卸载 " + name + "。已导入的模块会在重启应用后清除。";
                });
            }
        }
    }
}
