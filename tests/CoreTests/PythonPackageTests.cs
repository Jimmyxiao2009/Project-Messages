using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Tests
{
    public static class PythonPackageTests
    {
        public static void Register()
        {
            Runner.Add("Python 包", "纯 Python wheel 可安装、列出并卸载", delegate
            {
                var store = new InMemoryFileStore();
                var packages = new PythonWheelStore(store);
                var wheel = BuildWheel("demo_pkg", "1.2.3", "demo_pkg/__init__.py", "VALUE = 42\n");

                var installed = packages.InstallAsync("demo_pkg-1.2.3-py3-none-any.whl", wheel, CancellationToken.None).GetAwaiter().GetResult();
                Check.Equal("demo_pkg", installed, "安装返回规范化包名");
                Check.Equal("VALUE = 42\n", store.Peek(PythonWheelStore.Root + "/demo_pkg/demo_pkg/__init__.py"), "模块文件落盘");
                Check.True(store.ExistsAsync(PythonWheelStore.Root + "/demo_pkg/.installed").GetAwaiter().GetResult(), "安装标记存在");
                Check.EqualInt(1, packages.ListAsync().GetAwaiter().GetResult().Count, "列出已安装模块");

                packages.UninstallAsync("demo_pkg", CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(0, packages.ListAsync().GetAwaiter().GetResult().Count, "卸载后不再列出");
                Check.False(store.ExistsAsync(PythonWheelStore.Root + "/demo_pkg/.installed").GetAwaiter().GetResult(), "安装标记被删除");
            });

            Runner.Add("Python 包", "拒绝原生 wheel 与路径穿越条目", delegate
            {
                var store = new InMemoryFileStore();
                var packages = new PythonWheelStore(store);
                var native = BuildWheel("native_pkg", "1.0.0", "native_pkg/_native.pyd", "native");
                Check.Throws<InvalidDataException>(delegate
                {
                    packages.InstallAsync("native_pkg-1.0.0-py3-none-any.whl", native, CancellationToken.None).GetAwaiter().GetResult();
                }, "原生扩展被拒绝");

                var traversal = BuildWheel("bad_pkg", "1.0.0", "../escape.py", "escape");
                Check.Throws<ArgumentException>(delegate
                {
                    packages.InstallAsync("bad_pkg-1.0.0-py3-none-any.whl", traversal, CancellationToken.None).GetAwaiter().GetResult();
                }, "路径穿越被拒绝");
            });

            Runner.Add("Python 包", "包名与版本写入安装标记", delegate
            {
                var store = new InMemoryFileStore();
                var packages = new PythonWheelStore(store);
                var wheel = BuildWheel("marked_pkg", "2.0.0", "marked_pkg/__init__.py", "");
                packages.InstallAsync("marked_pkg-2.0.0-py3-none-any.whl", wheel, CancellationToken.None).GetAwaiter().GetResult();
                Check.Equal("2.0.0", store.Peek(PythonWheelStore.Root + "/marked_pkg/.installed"), "安装标记记录版本");
            });
        }

        private static byte[] BuildWheel(string packageName, string version, string entryPath, string content)
        {
            using (var output = new MemoryStream())
            {
                using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
                {
                    var metadata = "Wheel-Version: 1.0\nRoot-Is-Purelib: true\nTag: py3-none-any\n";
                    WriteEntry(zip, packageName + "-" + version + ".dist-info/WHEEL", metadata);
                    WriteEntry(zip, entryPath, content);
                }
                return output.ToArray();
            }
        }

        private static void WriteEntry(ZipArchive zip, string path, string content)
        {
            var entry = zip.CreateEntry(path);
            using (var stream = entry.Open())
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(content);
            }
        }
    }
}
