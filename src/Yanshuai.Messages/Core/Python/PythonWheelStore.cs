using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Yanshuai.Messages.Core
{
    public sealed class PythonPackageDependency
    {
        public string Name { get; set; } = "";
        public string Specifier { get; set; } = "";
        public string Raw { get; set; } = "";
        public bool Conditional { get; set; }
    }

    public sealed class InstalledPythonPackage
    {
        public string Name { get; set; } = "";
        public string Version { get; set; } = "";
        public string Source { get; set; } = "本地 wheel 导入";
        public List<PythonPackageDependency> Dependencies { get; set; } = new List<PythonPackageDependency>();
    }

    public sealed class PythonPackageInstallResult
    {
        public InstalledPythonPackage Package { get; set; }
        public List<string> Warnings { get; set; } = new List<string>();
    }

    public sealed class PythonWheelStore
    {
        public const string Root = "_packages/python";
        private const string Ready = ".installed";
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);
        private readonly IFileStore _files;

        public PythonWheelStore(IFileStore files) { _files = files; }

        public async Task<List<string>> ListAsync()
        {
            var names = new List<string>();
            foreach (var directory in await _files.ListDirectoriesAsync(Root).ConfigureAwait(false))
                if (await _files.ExistsAsync(directory + "/" + Ready).ConfigureAwait(false))
                    names.Add(WorkspaceLayout.FileName(directory));
            return names;
        }

        private static readonly Regex WheelName = new Regex(
            @"^([A-Za-z0-9_]+)-([A-Za-z0-9_.!+]+)(?:-[0-9][A-Za-z0-9_]*)?-(py[23](?:\.py[23])*)-none-any\.whl$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public const int MaxWheelBytes = 32 * 1024 * 1024;

        public static bool Supports(string fileName)
        {
            var match = WheelName.Match(fileName ?? "");
            return match.Success && match.Groups[3].Value.Split('.').Contains("py3", StringComparer.OrdinalIgnoreCase);
        }

        public async Task<string> InstallAsync(string fileName, byte[] bytes, CancellationToken ct)
        {
            var result = await InstallWithResultAsync(fileName, bytes, ct).ConfigureAwait(false);
            return result.Package.Name;
        }

        public async Task<PythonPackageInstallResult> InstallWithResultAsync(string fileName, byte[] bytes, CancellationToken ct)
        {
            if (!Supports(fileName))
                throw new InvalidOperationException("请选择支持 Python 3 的纯 Python wheel（*-py3-none-any.whl）。");
            if (bytes == null || bytes.Length > MaxWheelBytes)
                throw new InvalidDataException("wheel 大小无效。");
            var match = WheelName.Match(fileName);

            string name = match.Groups[1].Value.ToLowerInvariant();
            string root = Root + "/" + name;
            var warnings = new List<string>();
            await Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (await _files.ExistsAsync(root + "/" + Ready).ConfigureAwait(false))
                    throw new InvalidOperationException("此包已安装。请先卸载旧版本。");
                await DeleteFilesAsync(root).ConfigureAwait(false);
                using (var zip = new ZipArchive(new MemoryStream(bytes, false), ZipArchiveMode.Read))
                {
                    var wheel = zip.Entries.SingleOrDefault(entry =>
                        entry.FullName.EndsWith(".dist-info/WHEEL", StringComparison.Ordinal));
                    if (wheel == null || wheel.Length > 65536)
                        throw new InvalidDataException("缺少有效的 WHEEL 元数据。");
                    using (var reader = new StreamReader(wheel.Open()))
                    {
                        var metadata = (await reader.ReadToEndAsync().ConfigureAwait(false)).Split('\n').Select(line => line.Trim()).ToList();
                        if (metadata.Any(line => string.Equals(line, "Root-Is-Purelib: false", StringComparison.OrdinalIgnoreCase)) ||
                            !metadata.Any(line => line.StartsWith("Tag: ", StringComparison.OrdinalIgnoreCase)
                                && Supports("package-1-" + line.Substring(5) + ".whl")))
                            throw new InvalidDataException("此 wheel 包含原生扩展。");
                    }

                    var candidate = ReadWheelPackage(zip, name, match.Groups[2].Value);
                    var installed = await ListDetailedAsync().ConfigureAwait(false);
                    var errors = new List<string>();
                    CheckDependencies(candidate, installed, warnings, errors);
                    if (errors.Count > 0)
                        throw new InvalidOperationException("依赖冲突：" + string.Join("；", errors.ToArray()));

                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    long total = 0;
                    foreach (var entry in zip.Entries)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (entry.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                        string path = entry.FullName;
                        int slash = path.IndexOf('/');
                        if (slash > 0 && path.Substring(0, slash).EndsWith(".data", StringComparison.OrdinalIgnoreCase))
                        {
                            string data = path.Substring(slash + 1);
                            if (!data.StartsWith("purelib/", StringComparison.Ordinal)) continue;
                            path = data.Substring("purelib/".Length);
                        }
                        WorkspaceOperations.ValidatePath(path);
                        string extension = WorkspaceLayout.Extension(path);
                        if (path.Equals(Ready, StringComparison.OrdinalIgnoreCase) || path.Any(char.IsControl)
                            || extension == ".pyd" || extension == ".dll" || extension == ".so" || extension == ".pth"
                            || !seen.Add(path))
                            throw new InvalidDataException("wheel 含不支持或重复的条目。");
                        total += entry.Length;
                        if (entry.Length > 16 * 1024 * 1024 || total > 64 * 1024 * 1024 || seen.Count > 4096)
                            throw new InvalidDataException("wheel 解压后过大。");
                        using (var input = entry.Open())
                        using (var output = new MemoryStream((int)entry.Length))
                        {
                            await input.CopyToAsync(output, 81920, ct).ConfigureAwait(false);
                            await _files.WriteBytesAsync(root + "/" + path, output.ToArray()).ConfigureAwait(false);
                        }
                    }
                    await AtomicFile.WriteAsync(_files, root + "/" + Ready, match.Groups[2].Value).ConfigureAwait(false);
                }
                return new PythonPackageInstallResult
                {
                    Package = await ReadPackageAsync(root).ConfigureAwait(false),
                    Warnings = warnings
                };
            }
            catch
            {
                if (!await _files.ExistsAsync(root + "/" + Ready).ConfigureAwait(false))
                    await DeleteFilesAsync(root).ConfigureAwait(false);
                throw;
            }
            finally { Gate.Release(); }
        }

        public async Task<List<InstalledPythonPackage>> ListDetailedAsync()
        {
            var packages = new List<InstalledPythonPackage>();
            foreach (var directory in await _files.ListDirectoriesAsync(Root).ConfigureAwait(false))
                if (await _files.ExistsAsync(directory + "/" + Ready).ConfigureAwait(false))
                    packages.Add(await ReadPackageAsync(directory).ConfigureAwait(false));
            return packages;
        }

        private async Task<InstalledPythonPackage> ReadPackageAsync(string root)
        {
            var package = new InstalledPythonPackage { Name = WorkspaceLayout.FileName(root) };
            string marker = root + "/" + Ready;
            if (await _files.ExistsAsync(marker).ConfigureAwait(false))
                package.Version = (await _files.ReadTextAsync(marker).ConfigureAwait(false)).Trim();
            foreach (var path in await _files.ListFilesAsync(root, true).ConfigureAwait(false))
            {
                if (!path.EndsWith(".dist-info/METADATA", StringComparison.OrdinalIgnoreCase)) continue;
                var metadata = await _files.ReadTextAsync(path).ConfigureAwait(false);
                ApplyMetadata(package, metadata);
                break;
            }
            return package;
        }

        private static InstalledPythonPackage ReadWheelPackage(ZipArchive zip, string fallbackName, string fallbackVersion)
        {
            var package = new InstalledPythonPackage { Name = fallbackName, Version = fallbackVersion };
            var entry = zip.Entries.SingleOrDefault(item => item.FullName.EndsWith(".dist-info/METADATA", StringComparison.OrdinalIgnoreCase));
            if (entry == null || entry.Length > 1024 * 1024) return package;
            using (var reader = new StreamReader(entry.Open()))
                ApplyMetadata(package, reader.ReadToEnd());
            return package;
        }

        private static void ApplyMetadata(InstalledPythonPackage package, string metadata)
        {
            foreach (var rawLine in (metadata ?? "").Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("Name:", StringComparison.OrdinalIgnoreCase))
                    package.Name = NormalizeName(line.Substring(5).Trim());
                else if (line.StartsWith("Version:", StringComparison.OrdinalIgnoreCase))
                    package.Version = line.Substring(8).Trim();
                else if (line.StartsWith("Requires-Dist:", StringComparison.OrdinalIgnoreCase))
                    package.Dependencies.Add(ParseDependency(line.Substring(14).Trim()));
            }
        }

        private static PythonPackageDependency ParseDependency(string raw)
        {
            var match = Regex.Match(raw, @"^([A-Za-z0-9_.-]+)(?:\[[^\]]*\])?\s*(.*)$");
            if (!match.Success) return new PythonPackageDependency { Raw = raw };
            string specifier = match.Groups[2].Value.Trim();
            int marker = specifier.IndexOf(';');
            bool conditional = marker >= 0;
            if (conditional) specifier = specifier.Substring(0, marker).Trim();
            return new PythonPackageDependency
            {
                Name = NormalizeName(match.Groups[1].Value),
                Specifier = specifier,
                Raw = raw,
                Conditional = conditional
            };
        }

        private static string NormalizeName(string name)
        {
            return Regex.Replace(name ?? "", "[-.]+", "_").ToLowerInvariant();
        }

        public async Task UninstallAsync(string name, CancellationToken ct)
        {
            if (!Regex.IsMatch(name ?? "", @"^[a-z0-9_]+$"))
                throw new ArgumentException("包名无效。");
            await Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                string root = Root + "/" + name;
                if (await _files.ExistsAsync(root + "/" + Ready).ConfigureAwait(false))
                    await _files.DeleteAsync(root + "/" + Ready).ConfigureAwait(false);
                await DeleteFilesAsync(root).ConfigureAwait(false);
            }
            finally { Gate.Release(); }
        }

        private static void CheckDependencies(InstalledPythonPackage candidate, List<InstalledPythonPackage> installed,
            List<string> warnings, List<string> errors)
        {
            var byName = new Dictionary<string, InstalledPythonPackage>(StringComparer.OrdinalIgnoreCase);
            foreach (var package in installed) byName[package.Name] = package;
            foreach (var dependency in candidate.Dependencies)
            {
                if (string.IsNullOrEmpty(dependency.Name)) continue;
                if (dependency.Conditional)
                {
                    warnings.Add("条件依赖需在运行时确认：" + dependency.Raw);
                    continue;
                }
                if (dependency.Specifier.StartsWith("@", StringComparison.Ordinal))
                {
                    warnings.Add("直接 URL 依赖未自动解析：" + dependency.Raw);
                    continue;
                }
                InstalledPythonPackage current;
                if (!byName.TryGetValue(dependency.Name, out current))
                {
                    warnings.Add("缺少依赖 " + dependency.Name + (string.IsNullOrEmpty(dependency.Specifier) ? "" : " " + dependency.Specifier));
                    continue;
                }
                bool unknown;
                if (!TryVersionSatisfies(current.Version, dependency.Specifier, out unknown))
                    errors.Add(dependency.Name + " " + current.Version + " 不满足 " + dependency.Specifier);
                else if (unknown)
                    warnings.Add("无法自动校验依赖约束：" + dependency.Name + " " + dependency.Specifier);
            }
        }

        private static bool TryVersionSatisfies(string version, string specifier, out bool unknown)
        {
            unknown = false;
            if (string.IsNullOrWhiteSpace(specifier)) return true;
            foreach (var part in specifier.Split(','))
            {
                var match = Regex.Match(part.Trim(), @"^(>=|<=|==|!=|>|<|~=)\s*([A-Za-z0-9_.!+-]+)$");
                if (!match.Success) { unknown = true; continue; }
                string op = match.Groups[1].Value;
                string expected = match.Groups[2].Value;
                int compare = CompareVersions(version, expected);
                bool ok;
                if (op == "~=")
                {
                    var upper = CompatibleUpperBound(expected);
                    ok = compare >= 0 && (upper == null || CompareVersions(version, upper) < 0);
                }
                else if (expected.EndsWith(".*", StringComparison.Ordinal) && op == "==")
                    ok = (version ?? "").StartsWith(expected.Substring(0, expected.Length - 1), StringComparison.OrdinalIgnoreCase);
                else
                {
                    switch (op)
                    {
                        case ">=": ok = compare >= 0; break;
                        case "<=": ok = compare <= 0; break;
                        case ">": ok = compare > 0; break;
                        case "<": ok = compare < 0; break;
                        case "!=": ok = compare != 0; break;
                        default: ok = compare == 0; break;
                    }
                }
                if (!ok) return false;
            }
            return true;
        }

        private static string CompatibleUpperBound(string version)
        {
            var parts = (version ?? "").Split('.');
            if (parts.Length < 2) return null;
            int value;
            if (!int.TryParse(parts[parts.Length - 2], NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return null;
            parts[parts.Length - 2] = (value + 1).ToString(CultureInfo.InvariantCulture);
            for (int i = parts.Length - 1; i > parts.Length - 2; i--) parts[i] = "0";
            return string.Join(".", parts);
        }

        private static int CompareVersions(string left, string right)
        {
            var a = Regex.Matches(left ?? "", @"\d+|[A-Za-z]+").Cast<Match>().Select(m => m.Value).ToArray();
            var b = Regex.Matches(right ?? "", @"\d+|[A-Za-z]+").Cast<Match>().Select(m => m.Value).ToArray();
            int count = Math.Max(a.Length, b.Length);
            for (int i = 0; i < count; i++)
            {
                if (i >= a.Length) return -1;
                if (i >= b.Length) return 1;
                int x, y;
                bool xn = int.TryParse(a[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out x);
                bool yn = int.TryParse(b[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out y);
                if (xn && yn) { if (x != y) return x < y ? -1 : 1; }
                else
                {
                    int text = string.CompareOrdinal(a[i].ToLowerInvariant(), b[i].ToLowerInvariant());
                    if (text != 0) return text < 0 ? -1 : 1;
                }
            }
            return 0;
        }

        private async Task DeleteFilesAsync(string root)
        {
            foreach (var path in await _files.ListFilesAsync(root, true).ConfigureAwait(false))
                await _files.DeleteAsync(path).ConfigureAwait(false);
        }
    }
}
