using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Yanshuai.Messages.Core
{
    public sealed class PythonPackageInstallTool : ToolBase
    {
        public override string Name { get { return "package_install"; } }
        public override string Description
        {
            get { return "为 run_python 安装纯 Python wheel。可按包名和版本从 PyPI 获取，或指定档案里已有的 wheel。依赖包须单独安装。"; }
        }
        public override ToolGroup Group { get { return ToolGroup.Agent; } }

        protected override void DescribeParams(ToolSchema schema)
        {
            schema.Param("name", "string", "PyPI 包名，和 path 二选一", false);
            schema.Param("version", "string", "PyPI 版本，省略时使用最新版本", false);
            schema.Param("path", "string", "当前档案内的 wheel 路径，和 name 二选一", false);
        }

        public override async Task<ToolResult> InvokeAsync(string argumentsJson, ToolContext context, CancellationToken ct)
        {
            if (context == null) return ToolResult.Failure("内部错误：缺少执行上下文。");
            if (!context.ScriptEnabled)
                return ToolResult.Failure("脚本执行尚未开启。请先在档案设置中启用脚本执行。", "script_disabled");

            var name = ToolArguments.GetString(argumentsJson, "name", "").Trim();
            var version = ToolArguments.GetString(argumentsJson, "version", "").Trim();
            var path = ToolArguments.GetString(argumentsJson, "path", "").Trim();
            if ((name.Length == 0) == (path.Length == 0) || (path.Length > 0 && version.Length > 0))
                return ToolResult.Failure("请指定 PyPI 包名或本地 wheel 路径，版本只用于 PyPI。");
            if (context.PythonPackages == null)
                return ToolResult.Failure("这个工作区没有可用的 Python 包管理器。");

            try
            {
                string fileName;
                byte[] bytes;
                if (path.Length > 0)
                {
                    string resolved = PathSandbox.ResolveInFiles(context, path);
                    if (resolved == null) return ToolResult.Failure(PathSandbox.RejectReason(path));
                    fileName = WorkspaceLayout.FileName(resolved);
                    if (!PythonWheelStore.Supports(fileName)) return ToolResult.Failure("需要纯 Python wheel。");
                    bytes = await context.Store.ReadBytesAsync(resolved).ConfigureAwait(false);
                }
                else
                {
                    if (!Regex.IsMatch(name, @"^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$")
                        || !Regex.IsMatch(version, @"^[A-Za-z0-9.!+_-]{0,80}$"))
                        return ToolResult.Failure("包名或版本格式无效。");
                    string url = "https://pypi.org/pypi/" + Uri.EscapeDataString(name);
                    if (version.Length > 0) url += "/" + Uri.EscapeDataString(version);
                    var metadata = await context.Http.SendAsync(new HttpRequestSpec
                    {
                        Url = url + "/json", Method = HttpMethodKind.Get, TimeoutSeconds = 30, MaxResponseBytes = 4 * 1024 * 1024
                    }, ct).ConfigureAwait(false);
                    if (!metadata.IsSuccess) return ToolResult.Failure("PyPI 查询失败（HTTP " + metadata.StatusCode + "）。");
                    var release = JObject.Parse(metadata.Body);
                    var files = release["urls"] as JArray;
                    var wheel = files?.FirstOrDefault(item => (bool?)item["yanked"] != true &&
                        (long?)item["size"] > 0 && (long?)item["size"] <= PythonWheelStore.MaxWheelBytes &&
                        PythonWheelStore.Supports((string)item["filename"]));
                    if (wheel == null) return ToolResult.Failure("这个版本没有可安装的纯 Python wheel。");
                    fileName = (string)wheel["filename"];
                    string checksum = (string)wheel["digests"]?["sha256"];
                    Uri downloadUri;
                    if (!Uri.TryCreate((string)wheel["url"], UriKind.Absolute, out downloadUri)
                        || downloadUri.Scheme != "https" || downloadUri.Host != "files.pythonhosted.org"
                        || !Regex.IsMatch(checksum ?? "", @"^[a-fA-F0-9]{64}$"))
                        return ToolResult.Failure("PyPI wheel 的下载地址或校验值无效。");
                    var download = await context.Http.SendAsync(new HttpRequestSpec
                    {
                        Url = downloadUri.AbsoluteUri, Method = HttpMethodKind.Get, ExpectBinary = true,
                        TimeoutSeconds = 60, MaxResponseBytes = PythonWheelStore.MaxWheelBytes
                    }, ct).ConfigureAwait(false);
                    bytes = download.BodyBytes;
                    if (!download.IsSuccess || bytes == null || (long)bytes.Length != (long)wheel["size"])
                        return ToolResult.Failure("wheel 下载失败或大小不匹配。");
                    using (var sha = SHA256.Create())
                    {
                        string actual = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
                        if (!string.Equals(actual, checksum, StringComparison.OrdinalIgnoreCase))
                            return ToolResult.Failure("wheel 文件校验失败。");
                    }
                }

                string installed = await context.PythonPackages.InstallAsync(fileName, bytes, ct).ConfigureAwait(false);
                return ToolResult.Success("已安装 " + installed + "。下一次 run_python 可按该包的模块名导入，依赖需单独安装。");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { return ToolResult.Failure("安装失败：" + ex.Message); }
        }
    }

    public sealed class PythonPackageListTool : ToolBase
    {
        public override string Name { get { return "package_list"; } }
        public override string Description { get { return "列出言枢已安装的纯 Python 包。"; } }
        public override ToolGroup Group { get { return ToolGroup.Agent; } }
        protected override void DescribeParams(ToolSchema schema) { }

        public override async Task<ToolResult> InvokeAsync(string argumentsJson, ToolContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (context == null) return ToolResult.Failure("内部错误：缺少执行上下文。");
            if (!context.ScriptEnabled)
                return ToolResult.Failure("脚本执行尚未开启。请先在档案设置中启用脚本执行。", "script_disabled");
            if (context.PythonPackages == null) return ToolResult.Failure("这个工作区没有可用的 Python 包管理器。");
            var packages = await context.PythonPackages.ListAsync().ConfigureAwait(false);
            return ToolResult.Success(packages.Count == 0 ? "没有安装模块。" : string.Join("\n", packages));
        }
    }
}
