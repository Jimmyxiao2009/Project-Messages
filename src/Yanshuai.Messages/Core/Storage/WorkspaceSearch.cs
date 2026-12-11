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
        public int Score;
    }

    public sealed class WorkspaceSearchFilter
    {
        public string Scope { get; set; } = "";
        public string ProfileId { get; set; } = "";

        public bool Includes(string kind)
        {
            if (string.IsNullOrEmpty(Scope)) return true;
            if (Scope == "memory") return kind == "memory" || kind == "global-memory";
            return string.Equals(Scope, kind, StringComparison.OrdinalIgnoreCase);
        }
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
            string query, CancellationToken ct, int offset, int limit, WorkspaceSearchFilter filter = null)
        {
            filter = filter ?? new WorkspaceSearchFilter();
            var result = new List<WorkspaceSearchHit>();
            if (string.IsNullOrWhiteSpace(query)) return result;
            query = query.Trim();
            var terms = query.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (terms.Length == 0) return result;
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

            long requested = (long)offset + limit;
            if (requested > int.MaxValue) throw new ArgumentOutOfRangeException("offset", "分页范围过大。");
            var top = new BoundedHits((int)requested);

            foreach (var profile in _workspace.Profiles)
            {
                ct.ThrowIfCancellationRequested();
                if (!filter.Includes("profile")) continue;
                if (!string.IsNullOrEmpty(filter.ProfileId) && profile.Id != filter.ProfileId) continue;
                int score = MatchScore(profile.Name, query, 100, terms) + MatchScore(profile.Persona.Description, query, 20, terms);
                if (score > 0)
                {
                    top.Add(new WorkspaceSearchHit
                    {
                        Kind = "profile", ProfileId = profile.Id, Title = profile.Name,
                        Preview = TextUtil.Truncate(profile.Persona.Description, 120), Score = score
                    });
                }
            }

            foreach (var conversation in conversations)
            {
                ct.ThrowIfCancellationRequested();
                if (!filter.Includes("conversation")) continue;
                if (!string.IsNullOrEmpty(filter.ProfileId) && conversation.ProfileId != filter.ProfileId) continue;
                int titleScore = MatchScore(conversation.Title, query, 80, terms);
                if (titleScore > 0)
                {
                    top.Add(new WorkspaceSearchHit
                    {
                        Kind = "conversation", ProfileId = conversation.ProfileId, Id = conversation.Id,
                        Title = conversation.Title, Preview = conversation.Preview, Score = titleScore
                    });
                }

                // 一次只在内存里保留一份会话正文；所有命中进入有界 Top-K，不静默丢弃每会话后续结果。
                var full = await _workspace.LoadConversationAsync(conversation.ProfileSlug, conversation.Id).ConfigureAwait(false);
                if (full == null || full.Messages == null) continue;
                for (int i = 0; i < full.Messages.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var message = full.Messages[i];
                    string content = message.SearchText;
                    if (string.IsNullOrEmpty(content)) content = message.Content ?? "";
                    int at = FindFirstMatch(content, query, terms);
                    if (at < 0) continue;
                    int matchScore = MatchScore(content, query, 10, terms);
                    if (matchScore <= 0) continue;
                    int score = matchScore + (titleScore > 0 ? 15 : 0);
                    top.Add(new WorkspaceSearchHit
                    {
                        Kind = "conversation", ProfileId = conversation.ProfileId, Id = conversation.Id,
                        Title = conversation.Title + " · 第 " + (i + 1) + " 条消息",
                        Preview = Snippet(content, at, query.Length),
                        MessageId = message.Id, MessageIndex = i, Score = score
                    });
                }
            }

            foreach (var profile in _workspace.Profiles)
            {
                ct.ThrowIfCancellationRequested();
                if (!filter.Includes("memory")) continue;
                if (!string.IsNullOrEmpty(filter.ProfileId) && profile.Id != filter.ProfileId) continue;
                var memory = await JsonStore.TryReadAsync<MemoryFile>(_store,
                    WorkspaceLayout.MemoryFile(profile.Slug), _log).ConfigureAwait(false);
                if (memory != null)
                    foreach (var item in memory.Items)
                    {
                        ct.ThrowIfCancellationRequested();
                        int score = MatchScore(item.Text, query, 30, terms);
                        if (score > 0)
                        {
                            top.Add(new WorkspaceSearchHit
                            {
                                Kind = "memory", ProfileId = profile.Id, Id = item.Id,
                                Title = item.Text, Preview = MemoryCategories.Label(item.Category), Score = score
                            });
                        }
                    }
            }
            var global = await JsonStore.TryReadAsync<MemoryFile>(_store,
                WorkspaceLayout.SharedGlobalMemory, _log).ConfigureAwait(false);
            if (global != null && filter.Includes("global-memory") && string.IsNullOrEmpty(filter.ProfileId))
                foreach (var item in global.Items)
                {
                    ct.ThrowIfCancellationRequested();
                    int score = MatchScore(item.Text, query, 30, terms);
                    if (score > 0)
                    {
                        top.Add(new WorkspaceSearchHit
                        {
                            Kind = "global-memory", Id = item.Id, Title = item.Text, Preview = "全局记忆", Score = score
                        });
                    }
                }
            return top.GetRange(offset, limit);
        }

        private static int MatchScore(string text, string query, int baseScore, string[] terms)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            bool single = terms == null || terms.Length <= 1;
            int phraseAt = text.IndexOf(query, StringComparison.CurrentCultureIgnoreCase);
            if (single) return MatchScoreSingle(text, query, baseScore, phraseAt);
            if (phraseAt < 0)
            {
                foreach (var term in terms)
                    if (text.IndexOf(term, StringComparison.CurrentCultureIgnoreCase) < 0) return 0;
            }
            int score = baseScore;
            if (string.Equals(text.Trim(), query, StringComparison.CurrentCultureIgnoreCase)) score += 100;
            if (phraseAt >= 0)
            {
                score += 60;
                if (phraseAt == 0) score += 20;
            }
            else
            {
                foreach (var term in terms)
                    if (text.IndexOf(term, StringComparison.CurrentCultureIgnoreCase) == 0) score += 5;
            }
            int occurrences = phraseAt >= 0 ? CountOccurrences(text, query) : 1;
            if (phraseAt < 0)
                foreach (var term in terms) occurrences += Math.Max(0, CountOccurrences(text, term) - 1);
            return score + Math.Min(20, Math.Max(0, occurrences - 1) * 2);
        }

        private static int MatchScoreSingle(string text, string query, int baseScore, int first)
        {
            if (first < 0) return 0;
            int score = baseScore;
            if (string.Equals(text.Trim(), query, StringComparison.CurrentCultureIgnoreCase)) score += 100;
            else if (first == 0) score += 40;
            return score + Math.Min(20, (CountOccurrences(text, query) - 1) * 2);
        }

        private static int FindFirstMatch(string text, string query, string[] terms)
        {
            if (string.IsNullOrEmpty(text)) return -1;
            int first = text.IndexOf(query, StringComparison.CurrentCultureIgnoreCase);
            if (first >= 0 || terms == null) return first;
            foreach (var term in terms)
            {
                int at = text.IndexOf(term, StringComparison.CurrentCultureIgnoreCase);
                if (at >= 0 && (first < 0 || at < first)) first = at;
            }
            return first;
        }

        private static int CountOccurrences(string text, string query)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(query)) return 0;
            int count = 0;
            int from = 0;
            while (from < text.Length)
            {
                int next = text.IndexOf(query, from, StringComparison.CurrentCultureIgnoreCase);
                if (next < 0) break;
                count++;
                from = next + query.Length;
            }
            return count;
        }

        private sealed class BoundedHits
        {
            private readonly int _capacity;
            private readonly List<WorkspaceSearchHit> _items = new List<WorkspaceSearchHit>();

            public BoundedHits(int capacity)
            {
                _capacity = Math.Max(1, capacity);
            }

            public void Add(WorkspaceSearchHit hit)
            {
                if (hit == null) return;
                _items.Add(hit);
                if (_items.Count >= _capacity * 2) Trim();
            }

            public List<WorkspaceSearchHit> GetRange(int offset, int limit)
            {
                Trim();
                if (offset >= _items.Count) return new List<WorkspaceSearchHit>();
                int count = Math.Min(limit, _items.Count - offset);
                return _items.GetRange(offset, count);
            }

            private void Trim()
            {
                _items.Sort(Compare);
                if (_items.Count > _capacity) _items.RemoveRange(_capacity, _items.Count - _capacity);
            }

            private static int Compare(WorkspaceSearchHit a, WorkspaceSearchHit b)
            {
                int score = b.Score.CompareTo(a.Score);
                if (score != 0) return score;
                int title = string.Compare(a.Title ?? "", b.Title ?? "", StringComparison.OrdinalIgnoreCase);
                if (title != 0) return title;
                int kind = string.Compare(a.Kind ?? "", b.Kind ?? "", StringComparison.Ordinal);
                if (kind != 0) return kind;
                int id = string.Compare((a.Id ?? "") + ":" + (a.MessageId ?? ""), (b.Id ?? "") + ":" + (b.MessageId ?? ""), StringComparison.Ordinal);
                if (id != 0) return id;
                return a.MessageIndex.CompareTo(b.MessageIndex);
            }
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
