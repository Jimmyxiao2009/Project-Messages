using System;
using System.Collections.Generic;
using System.IO;

namespace Yanshuai.Messages.Core
{
    public sealed class PythonRuntimePayloadInspection
    {
        public bool Ok { get; set; }
        public string Message { get; set; } = "";
        public int LibFiles { get; set; }
        public long LibBytes { get; set; }
        public List<string> Missing { get; private set; } = new List<string>();
        public List<string> Mismatched { get; private set; } = new List<string>();
    }

    /// <summary>PyUwp 载荷的共享校验规则：运行时预检与 CI/APPX 静态检查都调用这里。</summary>
    public static class PythonRuntimePayload
    {
        public const string PythonDll = "python-uwp.dll";
        public const string ZDll = "z.dll";

        public static NativeLibraryInspection InspectRuntimeDll(string path, NativeHostArchitecture host)
        {
            // AlterGate v0.1.0.1 的 ARM32 载荷使用 Windows 10 Mobile ARMNT ABI。
            return NativeLibraryInspector.Inspect(path, host, NativeLibraryInspector.MachineArmNt);
        }

        public static PythonRuntimePayloadInspection VerifyRoot(string root, bool requireLib)
        {
            var result = new PythonRuntimePayloadInspection();
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                result.Message = "Python 运行时目录不存在。";
                return result;
            }

            foreach (var name in new[] { PythonDll, ZDll })
            {
                var path = Path.Combine(root, name);
                var inspection = InspectRuntimeDll(path, NativeHostArchitecture.Arm32);
                if (!inspection.IsCompatible)
                {
                    result.Missing.Add(name + ": " + inspection.Message);
                }
            }

            if (requireLib)
            {
                var lib = Path.Combine(root, "Lib");
                if (!Directory.Exists(lib))
                {
                    result.Missing.Add("Lib");
                }
                else
                {
                    foreach (var probe in new[] { "os.py", Path.Combine("encodings", "__init__.py"), Path.Combine("importlib", "__init__.py") })
                    {
                        if (!File.Exists(Path.Combine(lib, probe))) result.Missing.Add("Lib/" + probe);
                    }
                    foreach (var file in Directory.EnumerateFiles(lib, "*", SearchOption.AllDirectories))
                    {
                        result.LibFiles++;
                        result.LibBytes += new FileInfo(file).Length;
                    }
                    if (result.LibFiles < 1000) result.Missing.Add("Lib file count < 1000");
                }
            }

            result.Ok = result.Missing.Count == 0;
            result.Message = result.Ok
                ? string.Format("PyUwp 载荷有效：ARMNT DLL 2 个，Lib {0} 个文件。", result.LibFiles)
                : "PyUwp 载荷无效：" + string.Join("; ", result.Missing.ToArray());
            return result;
        }
    }
}
