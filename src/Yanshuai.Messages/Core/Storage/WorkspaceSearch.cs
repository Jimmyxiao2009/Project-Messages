using System;
using System.Collections.Generic;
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
        private sealed class IndexedMessage
        {
            public string Id;
            public int Index;
            public string Content;
        }

        private sealed class IndexedConversation
        {
            public string ProfileId;
            public string ProfileSlug;
            public string Id;
            public string Title;
            public string Preview;
            public List<IndexedMessage> Messages = new List<IndexedMessage>();
        }

        private readonly Workspace _workspace;
        private readonly IFileStore _store;
        private readonly ILogger _log;
        private List<IndexedConversation> _conversations;
        private long _cacheRevision = -1;

        public WorkspaceSearch(Workspace workspace, IFileStore store, ILogger log)
        {
            _workspace = workspace; _store = store; _log = log;
        }

        private static bool Contains(string text, string query)
        {
            return (text ?? "").IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0;
        }

        public async Task<List<WorkspaceSearchHit>> SearchAsync(string query, CancellationToken ct)
        {
            var result = new List<WorkspaceSearchHit>();
            if (string.IsNullOrWhiteSpace(query)) return result;
            query = query.Trim();
            if (_conversations == null || _cacheRevision != _workspace.DataRevision)
                await RebuildConversationIndexAsync(ct).ConfigureAwait(false);

            foreach (var profile in _workspace.Profiles)
            {
                ct.ThrowIfCancellationRequested();
                if (Contains(profile.Name + " " + profile.Persona.Description, query))
                    result.Add(new WorkspaceSearchHit
                    {
                        Kind = "profile", ProfileId = profile.Id, Title = profile.Name,
                        Preview = TextUtil.Truncate(profile.Persona.Description, 120)
                    });
            }

            foreach (var conversation in _conversations)
            {
                ct.ThrowIfCancellationRequested();
                if (Contains(conversation.Title, query))
                    result.Add(new WorkspaceSearchHit
                    {
                        Kind = "conversation", ProfileId = conversation.ProfileId, Id = conversation.Id,
                        Title = conversation.Title, Preview = conversation.Preview
                    });
                int perConversation = 0;
                foreach (var message in conversation.Messages)
                {
                    int at = (message.Content ?? "").IndexOf(query, StringComparison.CurrentCultureIgnoreCase);
                    if (at < 0) continue;
                    result.Add(new WorkspaceSearchHit
                    {
                        Kind = "conversation", ProfileId = conversation.ProfileId, Id = conversation.Id,
                        Title = conversation.Title + " · 第 " + (message.Index + 1) + " 条消息",
                        Preview = Snippet(message.Content, at, query.Length),
                        MessageId = message.Id, MessageIndex = message.Index
                    });
                    if (++perConversation >= 5) break;
                    if (result.Count >= 100) return result;
                }
                if (result.Count >= 100) return result;
            }

            foreach (var profile in _workspace.Profiles)
            {
                var memory = await JsonStore.TryReadAsync<MemoryFile>(_store,
                    WorkspaceLayout.MemoryFile(profile.Slug), _log).ConfigureAwait(false);
                if (memory != null)
                    foreach (var item in memory.Items)
                        if (Contains(item.Text, query))
                        {
                            result.Add(new WorkspaceSearchHit
                            {
                                Kind = "memory", ProfileId = profile.Id, Id = item.Id,
                                Title = item.Text, Preview = MemoryCategories.Label(item.Category)
                            });
                            if (result.Count >= 100) return result;
                        }
            }
            var global = await JsonStore.TryReadAsync<MemoryFile>(_store,
                WorkspaceLayout.SharedGlobalMemory, _log).ConfigureAwait(false);
            if (global != null)
                foreach (var item in global.Items)
                    if (Contains(item.Text, query))
                    {
                        result.Add(new WorkspaceSearchHit
                        {
                            Kind = "global-memory", Id = item.Id, Title = item.Text, Preview = "全局记忆"
                        });
                        if (result.Count >= 100) break;
                    }
            return result;
        }

        private async Task RebuildConversationIndexAsync(CancellationToken ct)
        {
            var rebuilt = new List<IndexedConversation>();
            foreach (var profile in _workspace.Profiles)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var entry in await _workspace.ListConversationsAsync(profile.Slug, true).ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested();
                    var conversation = await _workspace.LoadConversationAsync(profile.Slug, entry.Id).ConfigureAwait(false);
                    if (conversation == null) continue;
                    var indexed = new IndexedConversation
                    {
                        ProfileId = profile.Id, ProfileSlug = profile.Slug, Id = entry.Id,
                        Title = entry.Title, Preview = entry.Preview
                    };
                    for (int i = 0; i < conversation.Messages.Count; i++)
                    {
                        var message = conversation.Messages[i];
                        if (message == null || string.IsNullOrEmpty(message.Content)) continue;
                        indexed.Messages.Add(new IndexedMessage { Id = message.Id, Index = i, Content = message.Content });
                    }
                    rebuilt.Add(indexed);
                }
            }
            _conversations = rebuilt;
            _cacheRevision = _workspace.DataRevision;
        }

        private static string Snippet(string text, int at, int queryLength)
        {
            text = text ?? "";
            int start = Math.Max(0, at - 45);
            int length = Math.Min(text.Length - start, Math.Max(160, queryLength + 100));
            string snippet = text.Substring(start, length).Replace("\r", " ").Replace("\n", " ");
            return (start > 0 ? "…" : "") + snippet + (start + length < text.Length ? "…" : "");
        }
    }
}
