using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Yanshuai.Messages.Core
{
    public sealed class WorkspaceSearchHit
    {
        public string Kind;
        public string ProfileId;
        public string Id;
        public string Title;
        public string Preview;
        public string MessageId;
        public int MessageIndex = -1;
    }

    /// <summary>工作区搜索。会话正文按工作区版本缓存，命中定位到具体消息而不是整份会话。</summary>
    public sealed class WorkspaceSearch
    {
        private sealed class IndexedConversation
        {
            public string ProfileId;
            public string ProfileSlug;
            public string Id;
            public string Title;
            public string Preview;
        }

        private readonly Workspace _workspace;
        private readonly IFileStore _store;
        private readonly ILogger _log;
        private readonly SemaphoreSlim _indexGate = new SemaphoreSlim(1, 1);
        private List<IndexedConversation> _conversations;
        private long _cacheRevision = -1;
        private readonly Dictionary<string, DateTimeOffset> _messageMtimes = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);

        public WorkspaceSearch(Workspace workspace, IFileStore store, ILogger log)
        {
            _workspace = workspace; _store = store; _log = log;
        }

        private static bool Contains(string text, string query)
        {
            return (text ?? "").IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0;
        }

        public Task<List<WorkspaceSearchHit>> SearchAsync(string query, CancellationToken ct)
        {
            return SearchAsync(query, ct, 0, 100);
        }

        public async Task<List<WorkspaceSearchHit>> SearchAsync(
            string query, CancellationToken ct, int offset, int limit)
        {
            var result = new List<WorkspaceSearchHit>();
            if (string.IsNullOrWhiteSpace(query)) return result;
            query = query.Trim();
            if (offset < 0) offset = 0;
            if (limit <= 0) limit = 100;

            List<IndexedConversation> conversations;
            await _indexGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_conversations == null || _cacheRevision != _workspace.DataRevision)
                    await RebuildConversationIndexAsync(ct).ConfigureAwait(false);
                else
                {
                    // DataRevision 未变时仍核对文件时间，避免外部写入/恢复后继续命中旧正文。
                    bool changed = false;
                    foreach (var conversation in _conversations)
                    {
                        ct.ThrowIfCancellationRequested();
                        var path = WorkspaceLayout.ConversationFile(conversation.ProfileSlug, conversation.Id);
                        if (!await _store.ExistsAsync(path).ConfigureAwait(false)) { changed = true; break; }
                        var mtime = await _store.GetLastModifiedAsync(path).ConfigureAwait(false);
                        DateTimeOffset old;
                        if (!_messageMtimes.TryGetValue(path, out old) || old != mtime) { changed = true; break; }
                    }
                    if (changed) await RebuildConversationIndexAsync(ct).ConfigureAwait(false);
                }
                conversations = _conversations;
            }
            finally { _indexGate.Release(); }

            int matched = 0;
            Func<WorkspaceSearchHit, bool> add = delegate (WorkspaceSearchHit hit)
            {
                matched++;
                if (matched <= offset) return true;
                if (result.Count < limit) result.Add(hit);
                return result.Count < limit;
            };

            foreach (var profile in _workspace.Profiles)
            {
                ct.ThrowIfCancellationRequested();
                if (Contains(profile.Name + " " + profile.Persona.Description, query))
                {
                    if (!add(new WorkspaceSearchHit
                    {
                        Kind = "profile", ProfileId = profile.Id, Title = profile.Name,
                        Preview = TextUtil.Truncate(profile.Persona.Description, 120)
                    })) return result;
                }
            }

            foreach (var conversation in conversations)
            {
                ct.ThrowIfCancellationRequested();
                if (Contains(conversation.Title, query))
                {
                    if (!add(new WorkspaceSearchHit
                    {
                        Kind = "conversation", ProfileId = conversation.ProfileId, Id = conversation.Id,
                        Title = conversation.Title, Preview = conversation.Preview
                    })) return result;
                }

                // 一次只在内存里保留一份会话正文，避免把整个工作区的消息缓存进 ARM 堆。
                var full = await _workspace.LoadConversationAsync(conversation.ProfileSlug, conversation.Id).ConfigureAwait(false);
                if (full == null || full.Messages == null) continue;
                int perConversation = 0;
                for (int i = 0; i < full.Messages.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var message = full.Messages[i];
                    string content = message.SearchText;
                    if (string.IsNullOrEmpty(content)) content = message.Content ?? "";
                    int at = content.IndexOf(query, StringComparison.CurrentCultureIgnoreCase);
                    if (at < 0) continue;
                    if (!add(new WorkspaceSearchHit
                    {
                        Kind = "conversation", ProfileId = conversation.ProfileId, Id = conversation.Id,
                        Title = conversation.Title + " · 第 " + (i + 1) + " 条消息",
                        Preview = Snippet(content, at, query.Length),
                        MessageId = message.Id, MessageIndex = i
                    })) return result;
                    if (++perConversation >= 5) break;
                }
            }

            foreach (var profile in _workspace.Profiles)
            {
                ct.ThrowIfCancellationRequested();
                var memory = await JsonStore.TryReadAsync<MemoryFile>(_store,
                    WorkspaceLayout.MemoryFile(profile.Slug), _log).ConfigureAwait(false);
                if (memory != null)
                    foreach (var item in memory.Items)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (Contains(item.Text, query))
                        {
                            if (!add(new WorkspaceSearchHit
                            {
                                Kind = "memory", ProfileId = profile.Id, Id = item.Id,
                                Title = item.Text, Preview = MemoryCategories.Label(item.Category)
                            })) return result;
                        }
                    }
            }
            var global = await JsonStore.TryReadAsync<MemoryFile>(_store,
                WorkspaceLayout.SharedGlobalMemory, _log).ConfigureAwait(false);
            if (global != null)
                foreach (var item in global.Items)
                {
                    ct.ThrowIfCancellationRequested();
                    if (Contains(item.Text, query))
                    {
                        if (!add(new WorkspaceSearchHit
                        {
                            Kind = "global-memory", Id = item.Id, Title = item.Text, Preview = "全局记忆"
                        })) return result;
                    }
                }
            return result;
        }

        private async Task RebuildConversationIndexAsync(CancellationToken ct)
        {
            var rebuilt = new List<IndexedConversation>();
            var mtimes = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            foreach (var profile in _workspace.Profiles)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var entry in await _workspace.ListConversationsAsync(profile.Slug, true).ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested();
                    var path = WorkspaceLayout.ConversationFile(profile.Slug, entry.Id);
                    var mtime = await _store.GetLastModifiedAsync(path).ConfigureAwait(false);
                    mtimes[path] = mtime;
                    if (_conversations != null && _cacheRevision == _workspace.DataRevision && _messageMtimes.TryGetValue(path, out var oldMtime) && oldMtime == mtime)
                    {
                        var cached = _conversations.FirstOrDefault(x => x.ProfileId == profile.Id && x.Id == entry.Id);
                        if (cached != null) rebuilt.Add(cached);
                        continue;
                    }
                    rebuilt.Add(new IndexedConversation
                    {
                        ProfileId = profile.Id, ProfileSlug = profile.Slug, Id = entry.Id,
                        Title = entry.Title, Preview = entry.Preview
                    });
                }
            }
            _conversations = rebuilt;
            _cacheRevision = _workspace.DataRevision;
            _messageMtimes.Clear();
            foreach (var pair in mtimes) _messageMtimes[pair.Key] = pair.Value;
        }

        private static string Snippet(string text, int at, int queryLength)
        {
            text = text ?? "";
            int start = Math.Max(0, at - 45);
            int length = Math.Min(text.Length - start, Math.Max(160, queryLength + 100));
            string snippet = text.Substring(start, length).Replace("\r", " ").Replace("\n", " ");
            return (start > 0 ? "…" : "") + snippet + (start + length < text.Length ? "…" : "");
        }

        public void InvalidateIndex()
        {
            _indexGate.Wait();
            try
            {
                _conversations = null;
                _cacheRevision = -1;
                _messageMtimes.Clear();
            }
            finally { _indexGate.Release(); }
        }
    }
}
