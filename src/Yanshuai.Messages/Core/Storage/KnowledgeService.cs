using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Yanshuai.Messages.Core
{
    /// <summary>档案 files 根目录下的可注入文本文件；与提示词装配共用同一套扩展名与字符预算。</summary>
    public sealed class KnowledgeService
    {
        private static readonly string[] AllowedExtensions = new[]
        {
            ".md", ".txt", ".json", ".cs", ".py", ".js", ".ts", ".html", ".csv", ".yaml", ".yml", ".xml"
        };

        private readonly IFileStore _store;
        private readonly ILogger _log;

        public KnowledgeService(IFileStore store, ILogger log)
        {
            _store = store;
            _log = log ?? NullLogger.Instance;
        }

        public async Task<List<KnowledgeFile>> ListAsync(string profileSlug, CancellationToken ct)
        {
            var result = new List<KnowledgeFile>();
            if (_store == null || string.IsNullOrEmpty(profileSlug)) return result;
            IReadOnlyList<string> files;
            try { files = await _store.ListFilesAsync(WorkspaceLayout.FilesDir(profileSlug), false).ConfigureAwait(false); }
            catch (Exception ex)
            {
                _log.Log(LogLevel.Warning, "knowledge", "枚举失败：" + ex.GetType().Name);
                return result;
            }
            foreach (var path in files)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsAllowed(path)) continue;
                try
                {
                    result.Add(new KnowledgeFile
                    {
                        Name = WorkspaceLayout.FileName(path),
                        Path = path,
                        SizeBytes = await _store.GetLengthAsync(path).ConfigureAwait(false),
                        ModifiedAtUtc = await _store.GetLastModifiedAsync(path).ConfigureAwait(false)
                    });
                }
                catch (Exception ex)
                {
                    _log.Log(LogLevel.Warning, "knowledge", "读取文件属性失败：" + ex.GetType().Name);
                }
            }
            result.Sort(delegate (KnowledgeFile a, KnowledgeFile b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
            return result;
        }

        public async Task<List<KnowledgeText>> LoadAsync(string profileSlug, CancellationToken ct)
        {
            var result = new List<KnowledgeText>();
            if (_store == null || string.IsNullOrEmpty(profileSlug)) return result;
            IReadOnlyList<string> files;
            try { files = await _store.ListFilesAsync(WorkspaceLayout.FilesDir(profileSlug), false).ConfigureAwait(false); }
            catch (Exception ex)
            {
                _log.Log(LogLevel.Warning, "knowledge", "枚举失败：" + ex.GetType().Name);
                return result;
            }
            int used = 0;
            foreach (var path in files)
            {
                ct.ThrowIfCancellationRequested();
                if (used >= PromptAssembler.KnowledgeTotalChars) break;
                if (!IsAllowed(path)) continue;
                try
                {
                    string body;
                    using (var stream = await _store.OpenReadAsync(path).ConfigureAwait(false))
                    using (var reader = new StreamReader(stream, Encoding.UTF8, true, 4096))
                    {
                        int budget = Math.Min(PromptAssembler.KnowledgePerFileChars, PromptAssembler.KnowledgeTotalChars - used);
                        var buffer = new char[budget];
                        int read = await reader.ReadAsync(buffer, 0, budget).ConfigureAwait(false);
                        body = new string(buffer, 0, read);
                    }
                    if (string.IsNullOrEmpty(body)) continue;
                    result.Add(new KnowledgeText { Name = WorkspaceLayout.FileName(path), Content = body });
                    used += body.Length;
                }
                catch (Exception ex)
                {
                    _log.Log(LogLevel.Warning, "knowledge", "读取失败：" + ex.GetType().Name);
                }
            }
            return result;
        }

        private static bool IsAllowed(string path)
        {
            var extension = WorkspaceLayout.Extension(path);
            foreach (var candidate in AllowedExtensions)
                if (string.Equals(extension, candidate, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }
}
