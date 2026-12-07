using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Yanshuai.Messages.Core
{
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
            if (!Supports(fileName))
                throw new InvalidOperationException("请选择支持 Python 3 的纯 Python wheel（*-py3-none-any.whl）。");
            if (bytes == null || bytes.Length > MaxWheelBytes)
                throw new InvalidDataException("wheel 大小无效。");
            var match = WheelName.Match(fileName);

            string name = match.Groups[1].Value.ToLowerInvariant();
            string root = Root + "/" + name;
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
                return name;
            }
            catch
            {
                if (!await _files.ExistsAsync(root + "/" + Ready).ConfigureAwait(false))
                    await DeleteFilesAsync(root).ConfigureAwait(false);
                throw;
            }
            finally { Gate.Release(); }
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

        private async Task DeleteFilesAsync(string root)
        {
            foreach (var path in await _files.ListFilesAsync(root, true).ConfigureAwait(false))
                await _files.DeleteAsync(path).ConfigureAwait(false);
        }
    }
}
