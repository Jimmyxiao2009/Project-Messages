using System;
using System.IO;
using System.Threading;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Tests
{
    public static class PythonRuntimeProtocolTests
    {
        public static void Register()
        {
            Runner.Add("Python 运行时", "包装脚本包含超时与协作式取消", delegate
            {
                string payload = PyUwpProtocol.BuildPayload("while True: pass", "/work", 3, "/stop", "/pkgs", 1000);
                Check.Contains(payload, "_deadline = time.monotonic() + 3", "超时deadline");
                Check.Contains(payload, "raise SystemExit(124)", "超时退出码");
                Check.Contains(payload, "os.path.exists(_cancel)", "取消标记");
                Check.Contains(payload, "sys.settrace(_watch)", "纯Python循环可被trace打断");
            });

            Runner.Add("Python 运行时", "包目录与输出上限进入包装脚本", delegate
            {
                string payload = PyUwpProtocol.BuildPayload("print('x')", "", 1, "", "/pkgs", 77);
                Check.Contains(payload, "_limit = 77", "输出上限");
                Check.Contains(payload, "_packages and os.path.isdir(_packages)", "包目录门控");
                Check.Contains(payload, "'.installed'", "只加载完整安装的包");
            });

            Runner.Add("Python 运行时", "脚本异常被捕获并写 stderr 而不是逃逸", delegate
            {
                string payload = PyUwpProtocol.BuildPayload("raise RuntimeError('boom')", "", 1);
                Check.Contains(payload, "except BaseException:", "捕获所有Python异常");
                Check.Contains(payload, "traceback.print_exc(file=_err)", "保留traceback");
                Check.Contains(payload, "_code = 1", "非零退出码");
            });

            Runner.Add("Python 运行时", "取消与超时使用不同退出语义", delegate
            {
                string payload = PyUwpProtocol.BuildPayload("pass", "", 1, "/stop");
                Check.Contains(payload, "raise SystemExit(130)", "取消退出码");
                Check.Contains(payload, "raise SystemExit(124)", "超时退出码");
            });

            Runner.Add("Python 运行时", "PE 架构预检按宿主与目标 ABI 精确判定", delegate
            {
                string path = Path.Combine(Path.GetTempPath(), "pyuwp-pe-" + Guid.NewGuid().ToString("N") + ".dll");
                try
                {
                    WritePe(path, 0x8664);
                    Check.True(NativeLibraryInspector.HasCompatibleMachine(path, NativeHostArchitecture.X64), "x64 宿主接受 x64");
                    Check.Equal(NativeLibraryStatus.Incompatible,
                        NativeLibraryInspector.Inspect(path, NativeHostArchitecture.Arm32).Status, "ARM32 宿主拒绝 x64");

                    WritePe(path, 0x014C);
                    Check.True(NativeLibraryInspector.HasCompatibleMachine(path, NativeHostArchitecture.X86), "x86 宿主接受 x86");
                    Check.Equal(NativeLibraryStatus.Incompatible,
                        NativeLibraryInspector.Inspect(path, NativeHostArchitecture.X64).Status, "x64 宿主拒绝 x86");

                    WritePe(path, 0x01C0);
                    Check.True(NativeLibraryInspector.HasCompatibleMachine(path, NativeHostArchitecture.Arm32), "ARM32 宿主接受普通 ARM32");
                    Check.Equal(NativeLibraryStatus.Incompatible,
                        NativeLibraryInspector.Inspect(path, NativeHostArchitecture.Arm32, NativeLibraryInspector.MachineArmNt).Status,
                        "PyUwp 目标 ABI 拒绝普通 ARM32");

                    WritePe(path, 0x01C4);
                    Check.True(NativeLibraryInspector.HasCompatibleMachine(path, NativeHostArchitecture.Arm32), "ARM32 宿主接受 ARMNT");
                    Check.True(NativeLibraryInspector.HasCompatibleMachine(path, NativeHostArchitecture.Arm32,
                        NativeLibraryInspector.MachineArmNt), "PyUwp 接受 ARMNT");
                    Check.Equal(NativeLibraryStatus.Incompatible,
                        NativeLibraryInspector.Inspect(path, NativeHostArchitecture.X64, NativeLibraryInspector.MachineArmNt).Status,
                        "ARMNT 不能绕过宿主架构检查");

                    WritePe(path, 0xAA64);
                    Check.True(NativeLibraryInspector.HasCompatibleMachine(path, NativeHostArchitecture.Arm64), "ARM64 宿主接受 ARM64");
                    Check.Equal(NativeLibraryStatus.Incompatible,
                        NativeLibraryInspector.Inspect(path, NativeHostArchitecture.Arm32).Status, "ARM32 宿主拒绝 ARM64");

                    File.WriteAllText(path, "not a pe");
                    Check.Equal(NativeLibraryStatus.Invalid,
                        NativeLibraryInspector.Inspect(path, NativeHostArchitecture.Arm32).Status, "坏文件单独分类");
                    File.Delete(path);
                    Check.Equal(NativeLibraryStatus.Missing,
                        NativeLibraryInspector.Inspect(path, NativeHostArchitecture.Arm32).Status, "缺文件单独分类");
                }
                finally { if (File.Exists(path)) File.Delete(path); }
            });

            Runner.Add("Python 运行时", "运行时状态快照记录成功失败与耗时且不含源码", delegate
            {
                var runtime = new StubScriptRuntime();
                var initial = runtime.GetStatus();
                Check.False(initial.CompletedRuns > 0, "初始无运行记录");
                var ok = runtime.RunAsync(new ScriptRequest { Source = "#stub:echo=hello", TimeoutSeconds = 1 }, CancellationToken.None).GetAwaiter().GetResult();
                Check.True(ok.Ok, "桩运行成功");
                var status = runtime.GetStatus();
                Check.True(status.Initialized, "已初始化");
                Check.EqualInt(1, status.CompletedRuns, "完成次数");
                Check.Equal("0", status.LastExitCode, "退出码");
                Check.Equal("", status.LastError, "成功无错误");
                runtime.RunAsync(new ScriptRequest { Source = "#stub:error", TimeoutSeconds = 1 }, CancellationToken.None).GetAwaiter().GetResult();
                status = runtime.GetStatus();
                Check.EqualInt(2, status.CompletedRuns, "失败也计数");
                Check.Contains(status.LastError, "ZeroDivisionError", "保留错误摘要");
            });

            Runner.Add("Python 运行时", "控制台遵守脚本开关与权限档位", delegate
            {
                var profile = new Profile { Tools = new ToolOptions { ScriptEnabled = true } };
                Check.Equal(PythonConsoleAccess.Denied, PythonConsolePolicy.Evaluate(profile, null, ToolPermissionLevel.ViewOnly), "只读拒绝执行");
                Check.Equal(PythonConsoleAccess.ApprovalRequired, PythonConsolePolicy.Evaluate(profile, null, ToolPermissionLevel.WorkspaceWrite), "工作区修改逐次确认");
                Check.Equal(PythonConsoleAccess.Allowed, PythonConsolePolicy.Evaluate(profile, null, ToolPermissionLevel.FullAccess), "完全访问放行");
                profile.Tools.ScriptEnabled = false;
                Check.Equal(PythonConsoleAccess.Denied, PythonConsolePolicy.Evaluate(profile, null, ToolPermissionLevel.FullAccess), "档案关闭脚本拒绝");
                profile.Tools.ScriptEnabled = true;
                var conversation = new Conversation { ScriptEnabledOverride = false };
                Check.Equal(PythonConsoleAccess.Denied, PythonConsolePolicy.Evaluate(profile, conversation, ToolPermissionLevel.FullAccess), "会话关闭脚本覆盖档案");
                conversation = new Conversation { PermissionOverride = ToolPermissionLevel.ViewOnly };
                Check.Equal(PythonConsoleAccess.Denied, PythonConsolePolicy.Evaluate(profile, conversation, ToolPermissionLevel.FullAccess), "会话只读覆盖全局权限");
                conversation = new Conversation { PermissionOverride = ToolPermissionLevel.FullAccess };
                Check.Equal(PythonConsoleAccess.Allowed, PythonConsolePolicy.Evaluate(profile, conversation, ToolPermissionLevel.WorkspaceWrite), "会话完全访问覆盖全局权限");
                conversation = new Conversation { DisabledTools = new System.Collections.Generic.List<string> { "run_python" } };
                Check.Equal(PythonConsoleAccess.Denied, PythonConsolePolicy.Evaluate(profile, conversation, ToolPermissionLevel.FullAccess), "会话禁用 run_python");
                profile.Tools.Enabled = new System.Collections.Generic.List<string> { "web_search" };
                Check.Equal(PythonConsoleAccess.Denied, PythonConsolePolicy.Evaluate(profile, null, ToolPermissionLevel.FullAccess), "档案未启用 run_python");
                profile.Tools.Enabled = null;
                profile.Tools.ToolsEnabled = false;
                Check.Equal(PythonConsoleAccess.Denied, PythonConsolePolicy.Evaluate(profile, null, ToolPermissionLevel.FullAccess), "档案关闭工具总开关");
            });

            Runner.Add("Python 运行时", "共享载荷校验拒绝缺失目录与错误 ABI", delegate
            {
                string root = Path.Combine(Path.GetTempPath(), "pyuwp-root-" + Guid.NewGuid().ToString("N"));
                try
                {
                    var missing = PythonRuntimePayload.VerifyRoot(root, false);
                    Check.True(!missing.Ok, "缺失目录不可用");
                    Directory.CreateDirectory(root);
                    WritePe(Path.Combine(root, "python-uwp.dll"), 0x01C4);
                    WritePe(Path.Combine(root, "z.dll"), 0x8664);
                    var mismatch = PythonRuntimePayload.VerifyRoot(root, false);
                    Check.True(!mismatch.Ok, "错误依赖 ABI 不可用");
                    Check.EqualInt(1, mismatch.Missing.Count, "只报告不兼容的 z.dll");
                    WritePe(Path.Combine(root, "z.dll"), 0x01C4);
                    Check.True(PythonRuntimePayload.VerifyRoot(root, false).Ok, "ARMNT 载荷可通过共享规则");
                }
                finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
            });
        }

        private static void WritePe(string path, int machine)
        {
            var bytes = new byte[128];
            bytes[0] = (byte)'M'; bytes[1] = (byte)'Z';
            bytes[0x3C] = 0x40;
            bytes[0x40] = (byte)'P'; bytes[0x41] = (byte)'E'; bytes[0x42] = 0; bytes[0x43] = 0;
            bytes[0x44] = (byte)(machine & 0xFF); bytes[0x45] = (byte)(machine >> 8);
            File.WriteAllBytes(path, bytes);
        }
    }
}
