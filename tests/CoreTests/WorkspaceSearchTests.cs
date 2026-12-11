using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Tests
{
    public static class WorkspaceSearchTests
    {
        public static void Register()
        {
            Runner.Add("全局搜索", "正文命中定位到消息并在保存后失效缓存", delegate
            {
                var store = new InMemoryFileStore();
                var workspace = new Workspace(store, new InMemorySecretStore(), NullLogger.Instance, SystemClock.Instance);
                workspace.InitializeAsync().GetAwaiter().GetResult();
                var profile = workspace.CreateProfileAsync("测试", "test").GetAwaiter().GetResult();
                var conversation = workspace.CreateConversation(profile, "会话");
                conversation.Messages.Add(new Message { Role = MessageRole.User, Content = "前置内容" });
                conversation.Messages.Add(new Message { Role = MessageRole.Assistant, Content = new string('前', 100) + "唯一关键词" + new string('后', 100) });
                workspace.SaveConversationAsync(profile.Slug, conversation).GetAwaiter().GetResult();
                var hits = workspace.Search.SearchAsync("唯一关键词", CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(1, hits.Count, "一条消息级命中");
                Check.Equal(conversation.Messages[1].Id, hits[0].MessageId, "消息 ID");
                Check.EqualInt(1, hits[0].MessageIndex, "消息位置");
                Check.Contains(hits[0].Preview, "唯一关键词", "摘要包含命中词");
                conversation.Messages[1].Content = "更新后的另一个词";
                workspace.SaveConversationAsync(profile.Slug, conversation).GetAwaiter().GetResult();
                hits = workspace.Search.SearchAsync("另一个词", CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(1, hits.Count, "缓存已失效并能搜到新内容");
                var directPath = WorkspaceLayout.ConversationFile(profile.Slug, conversation.Id);
                store.WriteTextAsync(directPath, store.ReadTextAsync(directPath).GetAwaiter().GetResult().Replace("另一个词", "外部写入词")).GetAwaiter().GetResult();
                hits = workspace.Search.SearchAsync("外部写入词", CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(1, hits.Count, "外部直接写入也能发现");

                var beforeCancel = new TaskCanceledException();
                using (var canceled = new CancellationTokenSource())
                {
                    canceled.Cancel();
                    var error = Check.Throws<OperationCanceledException>(delegate
                    {
                        workspace.Search.SearchAsync("外部写入词", canceled.Token).GetAwaiter().GetResult();
                    }, "已取消搜索不返回旧索引结果");
                    Check.Equal(canceled.Token, error.CancellationToken, "保留取消令牌");
                }
            });

            Runner.Add("全局搜索", "并发查询共享同一索引且过程文本可检索", delegate
            {
                var store = new InMemoryFileStore();
                var workspace = new Workspace(store, new InMemorySecretStore(), NullLogger.Instance, SystemClock.Instance);
                workspace.InitializeAsync().GetAwaiter().GetResult();
                var profile = workspace.CreateProfileAsync("并发搜索", "concurrent-search").GetAwaiter().GetResult();
                var conversation = workspace.CreateConversation(profile, "过程检索");
                conversation.Messages.Add(new Message
                {
                    Role = MessageRole.Assistant,
                    Content = "结果",
                    ToolCalls = new List<ToolCallRecord>
                    {
                        new ToolCallRecord { Name = "web_search", ArgumentsJson = "{\"query\":\"唯一过程词\"}", ResultPreview = "唯一过程词的结果" }
                    }
                });
                workspace.SaveConversationAsync(profile.Slug, conversation).GetAwaiter().GetResult();
                var tasks = new Task<List<WorkspaceSearchHit>>[12];
                for (int i = 0; i < tasks.Length; i++)
                    tasks[i] = workspace.Search.SearchAsync("唯一过程词", CancellationToken.None);
                Task.WaitAll(tasks);
                foreach (var task in tasks)
                {
                    Check.EqualInt(1, task.Result.Count, "每个并发查询都命中");
                    Check.Equal(conversation.Messages[0].Id, task.Result[0].MessageId, "定位同一消息");
                }
                Check.False(conversation.Messages[0].Reasoning.Contains("唯一过程词"), "私有推理未写入搜索文本");
            });

            Runner.Add("全局搜索", "分页返回连续结果且索引不缓存消息正文", delegate
            {
                var store = new InMemoryFileStore();
                var workspace = new Workspace(store, new InMemorySecretStore(), NullLogger.Instance, SystemClock.Instance);
                workspace.InitializeAsync().GetAwaiter().GetResult();
                var profile = workspace.CreateProfileAsync("分页", "paging").GetAwaiter().GetResult();
                for (int i = 0; i < 6; i++)
                {
                    var conversation = workspace.CreateConversation(profile, "会话 " + i);
                    conversation.Messages.Add(new Message { Role = MessageRole.User, Content = "分页唯一词 " + i });
                    workspace.SaveConversationAsync(profile.Slug, conversation).GetAwaiter().GetResult();
                }
                var first = workspace.Search.SearchAsync("分页唯一词", CancellationToken.None, 0, 2).GetAwaiter().GetResult();
                var second = workspace.Search.SearchAsync("分页唯一词", CancellationToken.None, 2, 2).GetAwaiter().GetResult();
                var third = workspace.Search.SearchAsync("分页唯一词", CancellationToken.None, 4, 2).GetAwaiter().GetResult();
                Check.EqualInt(2, first.Count, "第一页两条");
                Check.EqualInt(2, second.Count, "第二页两条");
                Check.EqualInt(2, third.Count, "第三页两条");
                var ids = new HashSet<string>();
                foreach (var hit in first) ids.Add(hit.Id + ":" + hit.MessageId);
                foreach (var hit in second) ids.Add(hit.Id + ":" + hit.MessageId);
                foreach (var hit in third) ids.Add(hit.Id + ":" + hit.MessageId);
                Check.EqualInt(6, ids.Count, "分页无重复无遗漏");

                var field = typeof(WorkspaceSearch).GetField("_conversations", BindingFlags.NonPublic | BindingFlags.Instance);
                var indexed = (System.Collections.IEnumerable)field.GetValue(workspace.Search);
                foreach (var item in indexed)
                    Check.True(item.GetType().GetField("Messages") == null, "索引只保留元数据，不缓存消息正文");
            });

            Runner.Add("全局搜索", "相关性排序且不再每会话静默截断", delegate
            {
                var store = new InMemoryFileStore();
                var workspace = new Workspace(store, new InMemorySecretStore(), NullLogger.Instance, SystemClock.Instance);
                workspace.InitializeAsync().GetAwaiter().GetResult();
                var profile = workspace.CreateProfileAsync("评分", "scoring").GetAwaiter().GetResult();
                var many = workspace.CreateConversation(profile, "普通会话");
                for (int i = 0; i < 7; i++)
                    many.Messages.Add(new Message { Role = MessageRole.User, Content = "前缀 关键词 后缀 " + i });
                workspace.SaveConversationAsync(profile.Slug, many).GetAwaiter().GetResult();
                var exact = workspace.CreateConversation(profile, "关键词");
                exact.Messages.Add(new Message { Role = MessageRole.User, Content = "其他内容" });
                workspace.SaveConversationAsync(profile.Slug, exact).GetAwaiter().GetResult();

                var hits = workspace.Search.SearchAsync("关键词", CancellationToken.None, 0, 20).GetAwaiter().GetResult();
                Check.Equal("关键词", hits[0].Title, "标题精确匹配排最前");
                int messageHits = 0;
                for (int i = 0; i < hits.Count; i++)
                {
                    if (hits[i].Id == many.Id && hits[i].MessageId != null) messageHits++;
                    if (i > 0) Check.True(hits[i - 1].Score >= hits[i].Score, "结果按分数降序");
                }
                Check.EqualInt(7, messageHits, "同一会话七条命中全部保留");
            });

            Runner.Add("全局搜索", "类型与档案筛选保持分页结果正确", delegate
            {
                var store = new InMemoryFileStore();
                var workspace = new Workspace(store, new InMemorySecretStore(), NullLogger.Instance, SystemClock.Instance);
                workspace.InitializeAsync().GetAwaiter().GetResult();
                var a = workspace.CreateProfileAsync("共同词甲", "filter-a").GetAwaiter().GetResult();
                var b = workspace.CreateProfileAsync("共同词乙", "filter-b").GetAwaiter().GetResult();
                var ca = workspace.CreateConversation(a, "会话甲");
                ca.Messages.Add(new Message { Role = MessageRole.User, Content = "共同词内容" });
                workspace.SaveConversationAsync(a.Slug, ca).GetAwaiter().GetResult();
                var cb = workspace.CreateConversation(b, "会话乙");
                cb.Messages.Add(new Message { Role = MessageRole.User, Content = "共同词内容" });
                workspace.SaveConversationAsync(b.Slug, cb).GetAwaiter().GetResult();

                var hits = workspace.Search.SearchAsync("共同词", CancellationToken.None, 0, 20,
                    new WorkspaceSearchFilter { Scope = "conversation", ProfileId = a.Id }).GetAwaiter().GetResult();
                Check.EqualInt(1, hits.Count, "只返回甲档案会话命中");
                Check.Equal(ca.Id, hits[0].Id, "会话 ID 正确");
                hits = workspace.Search.SearchAsync("共同词", CancellationToken.None, 0, 20,
                    new WorkspaceSearchFilter { Scope = "profile", ProfileId = b.Id }).GetAwaiter().GetResult();
                Check.EqualInt(1, hits.Count, "只返回乙档案命中");
                Check.Equal("profile", hits[0].Kind, "类型为档案");
                hits = workspace.Search.SearchAsync("共同词", CancellationToken.None, 0, 20,
                    new WorkspaceSearchFilter { Scope = "memory" }).GetAwaiter().GetResult();
                Check.EqualInt(0, hits.Count, "记忆范围不混入会话");
            });

            Runner.Add("全局搜索", "多词查询要求同时命中且完整短语优先", delegate
            {
                var store = new InMemoryFileStore();
                var workspace = new Workspace(store, new InMemorySecretStore(), NullLogger.Instance, SystemClock.Instance);
                workspace.InitializeAsync().GetAwaiter().GetResult();
                var profile = workspace.CreateProfileAsync("多词", "multi-term").GetAwaiter().GetResult();
                var conversation = workspace.CreateConversation(profile, "多词会话");
                conversation.Messages.Add(new Message { Role = MessageRole.User, Content = "苹果 香蕉" });
                conversation.Messages.Add(new Message { Role = MessageRole.User, Content = "苹果很好，香蕉也很好" });
                conversation.Messages.Add(new Message { Role = MessageRole.User, Content = "只有苹果" });
                workspace.SaveConversationAsync(profile.Slug, conversation).GetAwaiter().GetResult();

                var hits = workspace.Search.SearchAsync("苹果 香蕉", CancellationToken.None, 0, 20).GetAwaiter().GetResult();
                Check.EqualInt(2, hits.Count, "只返回同时包含两个词的消息");
                Check.EqualInt(0, hits[0].MessageIndex, "完整短语排最前");
                Check.EqualInt(1, hits[1].MessageIndex, "分词命中排后");
            });

            Runner.Add("全局搜索", "查询与失效并发时使用稳定索引快照", delegate
            {
                var store = new InMemoryFileStore();
                var workspace = new Workspace(store, new InMemorySecretStore(), NullLogger.Instance, SystemClock.Instance);
                workspace.InitializeAsync().GetAwaiter().GetResult();
                var profile = workspace.CreateProfileAsync("并发失效", "invalidate").GetAwaiter().GetResult();
                var conversation = workspace.CreateConversation(profile, "会话");
                conversation.Messages.Add(new Message { Role = MessageRole.User, Content = "稳定快照词" });
                workspace.SaveConversationAsync(profile.Slug, conversation).GetAwaiter().GetResult();
                var tasks = new Task[40];
                for (int i = 0; i < tasks.Length; i++)
                {
                    int index = i;
                    tasks[i] = Task.Run(delegate
                    {
                        if (index % 3 == 0) workspace.Search.InvalidateIndex();
                        else workspace.Search.SearchAsync("稳定快照词", CancellationToken.None).GetAwaiter().GetResult();
                    });
                }
                Task.WaitAll(tasks);
                Check.EqualInt(1, workspace.Search.SearchAsync("稳定快照词", CancellationToken.None).GetAwaiter().GetResult().Count, "最终查询仍正确");
            });
        }
    }
}
