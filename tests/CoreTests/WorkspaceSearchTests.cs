using System;
using System.Collections.Generic;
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
        }
    }
}
