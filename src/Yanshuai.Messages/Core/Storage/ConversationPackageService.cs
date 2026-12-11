using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Yanshuai.Messages.Core
{
    public sealed class ConversationPackageManifest
    {
        public int Version { get; set; } = 1;
        public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
        public string ProfileName { get; set; } = "";
        public string ConversationId { get; set; } = "";
        public string Title { get; set; } = "";
        public bool ContainsSecrets { get; set; }
        public List<string> Entries { get; set; } = new List<string>();
    }

    public sealed class ConversationPackageExportResult
    {
        public bool Ok { get; set; }
        public string Error { get; set; } = "";
        public long ByteSize { get; set; }
        public int FileCount { get; set; }
        public int AttachmentCount { get; set; }
    }

    public sealed class ConversationPackageImportResult
    {
        public bool Ok { get; set; }
        public string Error { get; set; } = "";
        public Conversation Conversation { get; set; }
        public int AttachmentCount { get; set; }
    }

    /// <summary>可移植会话包：会话 JSON 与附件一起导出，并在导入时安全重映射路径。</summary>
    public sealed class ConversationPackageService
    {
        public const string ManifestEntry = "_conversation-package.json";
        public const string ConversationEntry = "conversation.json";
        public const long MaxEntryBytes = 256L * 1024 * 1024;
        public const long MaxTotalBytes = 2L * 1024 * 1024 * 1024;

        private readonly Workspace _workspace;
        private readonly IFileStore _store;
        private readonly ILogger _log;
        private readonly IClock _clock;

        public ConversationPackageService(Workspace workspace, IFileStore store, ILogger log, IClock clock)
        {
            _workspace = workspace;
            _store = store;
            _log = log ?? NullLogger.Instance;
            _clock = clock ?? SystemClock.Instance;
        }

        public async Task<ConversationPackageExportResult> ExportAsync(
            Stream destination, Profile profile, Conversation conversation, CancellationToken ct)
        {
            var result = new ConversationPackageExportResult();
            if (destination == null || profile == null || conversation == null)
            {
                result.Error = "没有可导出的会话。";
                return result;
            }
            try
            {
                var copy = JsonBridge.Clone(conversation);
                copy.ProfileId = profile.Id;
                var messages = new List<Message>(copy.Messages ?? new List<Message>());
                if (copy.Variants != null)
                    foreach (var variant in copy.Variants.Values)
                        if (variant != null) messages.AddRange(variant);

                string root = WorkspaceLayout.AttachmentsDir(profile.Slug);
                var attachments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var message in messages)
                {
                    if (message?.Attachments == null) continue;
                    foreach (var attachment in message.Attachments)
                    {
                        if (attachment == null || string.IsNullOrWhiteSpace(attachment.Path)) continue;
                        string source = NormalizeWorkspacePath(profile.Slug, root, attachment.Path);
                        string packagePath;
                        if (!attachments.TryGetValue(source, out packagePath))
                        {
                            if (!await _store.ExistsAsync(source).ConfigureAwait(false))
                                throw new FileNotFoundException("会话引用的附件不存在：" + WorkspaceLayout.FileName(source));
                            string relative = source.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)
                                ? source.Substring(root.Length + 1) : WorkspaceLayout.FileName(source);
                            packagePath = "attachments/" + relative;
                            attachments[source] = packagePath;
                        }
                        attachment.Path = packagePath;
                    }
                }

                var manifest = new ConversationPackageManifest
                {
                    CreatedAtUtc = _clock.UtcNow,
                    ProfileName = profile.Name,
                    ConversationId = copy.Id,
                    Title = copy.Title,
                    ContainsSecrets = false
                };
                using (var zip = new ZipArchive(destination, ZipArchiveMode.Create, true))
                {
                    var conversationBytes = Encoding.UTF8.GetBytes(JsonStore.Serialize(copy));
                    await WriteEntryAsync(zip, ConversationEntry, conversationBytes, ct).ConfigureAwait(false);
                    manifest.Entries.Add(ConversationEntry);
                    foreach (var pair in attachments)
                    {
                        long length = await _store.GetLengthAsync(pair.Key).ConfigureAwait(false);
                        if (length > MaxEntryBytes) throw new InvalidDataException("附件超过单文件上限：" + WorkspaceLayout.FileName(pair.Key));
                        var bytes = await _store.ReadBytesAsync(pair.Key).ConfigureAwait(false);
                        await WriteEntryAsync(zip, pair.Value, bytes, ct).ConfigureAwait(false);
                        manifest.Entries.Add(pair.Value);
                    }
                    var manifestBytes = Encoding.UTF8.GetBytes(JsonStore.Serialize(manifest));
                    await WriteEntryAsync(zip, ManifestEntry, manifestBytes, ct).ConfigureAwait(false);
                }
                result.Ok = true;
                result.ByteSize = destination.CanSeek ? destination.Length : 0;
                result.FileCount = manifest.Entries.Count;
                result.AttachmentCount = attachments.Count;
                return result;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                result.Error = "导出会话附件包失败：" + ex.Message;
                return result;
            }
        }

        public async Task<ConversationPackageImportResult> ImportAsync(
            Stream source, Profile profile, CancellationToken ct)
        {
            var result = new ConversationPackageImportResult();
            if (source == null || profile == null)
            {
                result.Error = "请选择目标档案和会话包。";
                return result;
            }
            string run = Guid.NewGuid().ToString("N");
            string stagingRoot = "_import/" + run;
            var staged = new List<string>();
            var written = new List<string>();
            bool conversationSaved = false;
            try
            {
                source.Position = 0;
                HashSet<string> entries;
                ConversationPackageManifest manifest;
                using (var zip = new ZipArchive(source, ZipArchiveMode.Read, true))
                {
                    entries = ReadEntries(zip);
                    var manifestEntry = zip.GetEntry(ManifestEntry);
                    using (var input = manifestEntry.Open())
                    using (var reader = new StreamReader(input, Encoding.UTF8))
                        manifest = JsonStore.TryDeserialize<ConversationPackageManifest>(reader.ReadToEnd(), null, "conversation-package");
                    if (manifest == null || manifest.Version != 1) throw new InvalidDataException("不支持或无效的会话包清单。");
                    if (!entries.Contains(ConversationEntry)) throw new InvalidDataException("会话包缺少 conversation.json。");
                }

                source.Position = 0;
                Conversation conversation;
                using (var zip = new ZipArchive(source, ZipArchiveMode.Read, true))
                {
                    using (var input = zip.GetEntry(ConversationEntry).Open())
                    using (var reader = new StreamReader(input, Encoding.UTF8))
                        conversation = JsonStore.TryDeserialize<Conversation>(reader.ReadToEnd(), null, "conversation");
                }
                if (conversation == null) throw new InvalidDataException("会话包中的会话数据无效。");
                if (conversation.Messages == null) conversation.Messages = new List<Message>();
                if (conversation.Variants == null) conversation.Variants = new Dictionary<string, List<Message>>();

                var messages = new List<Message>(conversation.Messages);
                foreach (var variant in conversation.Variants.Values)
                    if (variant != null) messages.AddRange(variant);
                var remap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var message in messages)
                {
                    if (message?.Attachments == null) continue;
                    foreach (var attachment in message.Attachments)
                    {
                        if (attachment == null || string.IsNullOrWhiteSpace(attachment.Path)) continue;
                        string packagePath = BackupService.NormalizeEntryName(attachment.Path);
                        if (packagePath == null || !packagePath.StartsWith("attachments/", StringComparison.OrdinalIgnoreCase)
                            || !entries.Contains(packagePath))
                            throw new InvalidDataException("会话包包含无效或缺失的附件引用。");
                        string target;
                        if (!remap.TryGetValue(packagePath, out target))
                        {
                            string relative = packagePath.Substring("attachments/".Length);
                            target = WorkspaceLayout.AttachmentsDir(profile.Slug) + "/import-" + run + "/" + relative;
                            remap[packagePath] = target;
                        }
                        attachment.Path = target;
                    }
                }

                source.Position = 0;
                using (var zip = new ZipArchive(source, ZipArchiveMode.Read, true))
                {
                    foreach (var pair in remap)
                    {
                        ct.ThrowIfCancellationRequested();
                        var entry = zip.GetEntry(pair.Key);
                        string stagedPath = stagingRoot + "/" + pair.Key;
                        using (var input = entry.Open())
                        {
                            var bytes = await ReadAllAsync(input, MaxEntryBytes).ConfigureAwait(false);
                            await AtomicFile.WriteBytesAsync(_store, stagedPath, bytes).ConfigureAwait(false);
                        }
                        staged.Add(stagedPath);
                    }
                }
                foreach (var pair in remap)
                {
                    ct.ThrowIfCancellationRequested();
                    var bytes = await _store.ReadBytesAsync(stagingRoot + "/" + pair.Key).ConfigureAwait(false);
                    await AtomicFile.WriteBytesAsync(_store, pair.Value, bytes).ConfigureAwait(false);
                    written.Add(pair.Value);
                }

                conversation.Id = Guid.NewGuid().ToString("N");
                conversation.ProfileId = profile.Id;
                conversation.CreatedAtUtc = _clock.UtcNow;
                conversation.UpdatedAtUtc = _clock.UtcNow;
                await _workspace.SaveConversationAsync(profile.Slug, conversation).ConfigureAwait(false);
                conversationSaved = true;
                await _workspace.UpdateConversationIndexAsync(profile.Slug, conversation).ConfigureAwait(false);
                result.Ok = true;
                result.Conversation = conversation;
                result.AttachmentCount = remap.Count;
                return result;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                foreach (var path in written)
                {
                    try { await _store.DeleteAsync(path).ConfigureAwait(false); }
                    catch (Exception cleanup) { _log.Log(LogLevel.Warning, "conversation-package", "清理导入附件失败：" + cleanup.GetType().Name); }
                }
                if (conversationSaved)
                {
                    try { await _store.DeleteAsync(WorkspaceLayout.ConversationFile(profile.Slug, result.Conversation.Id)).ConfigureAwait(false); }
                    catch (Exception) { }
                }
                result.Error = "导入会话附件包失败：" + ex.Message;
                return result;
            }
            finally
            {
                foreach (var path in staged)
                {
                    try { await _store.DeleteAsync(path).ConfigureAwait(false); }
                    catch (Exception) { }
                }
            }
        }

        private static HashSet<string> ReadEntries(ZipArchive zip)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (var entry in zip.Entries)
            {
                string name = BackupService.NormalizeEntryName(entry.FullName);
                if (name == null || name.StartsWith("_backups/", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("_restore/", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("_import/", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("会话包包含不允许的路径。");
                if (entry.Length > MaxEntryBytes) throw new InvalidDataException("会话包包含过大文件。");
                total += entry.Length;
                if (total > MaxTotalBytes) throw new InvalidDataException("会话包解压后体积过大。");
                if (!result.Contains(name)) result.Add(name);
            }
            if (!result.Contains(ManifestEntry)) throw new InvalidDataException("这不是言枢会话附件包。");
            return result;
        }

        private static string NormalizeWorkspacePath(string slug, string root, string path)
        {
            string normalized = (path ?? "").Replace('\\', '/');
            if (normalized.StartsWith(slug + "/", StringComparison.OrdinalIgnoreCase)) return normalized;
            if (normalized.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)) return normalized;
            if (normalized.StartsWith("files/", StringComparison.OrdinalIgnoreCase)) return slug + "/" + normalized;
            return root + "/" + WorkspaceLayout.FileName(normalized);
        }

        private static async Task WriteEntryAsync(ZipArchive zip, string name, byte[] bytes, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            using (var stream = entry.Open())
                await stream.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
        }

        private static async Task<byte[]> ReadAllAsync(Stream input, long max)
        {
            using (var memory = new MemoryStream())
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await input.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                {
                    if (memory.Length + read > max) throw new InvalidDataException("会话包中的文件超过大小上限。");
                    memory.Write(buffer, 0, read);
                }
                return memory.ToArray();
            }
        }
    }
}
