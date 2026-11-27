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
