using System;
using System.Threading;
using System.Threading.Tasks;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Tests
{
    public static class MemoryExtractionIsolationTests
    {
        public static void Register()
        {
            Runner.Add("记忆隔离", "后台抽取期间切换档案只写回原档案", delegate
            {
                var env = new ExtractionEnv();
                var chat = env.Chat;
                var conversation = env.Conversation;
                chat.SendAsync("你好", null, null, CancellationToken.None).GetAwaiter().GetResult();
                Check.True(env.Http.ExtractionStarted.Task.Wait(5000), "后台抽取已发起");

                var other = env.Workspace.CreateProfileAsync("另一个档案", "other").GetAwaiter().GetResult();
                chat.OpenProfileAsync(other).GetAwaiter().GetResult();
                chat.StartConversationAsync("其他会话", false).GetAwaiter().GetResult();
                env.Http.Release.TrySetResult(true);
                Check.True(chat.PendingMemoryExtraction.Wait(5000), "后台抽取完成");

                Check.EqualInt(1, LoadMemory(env.Store, env.Profile.Slug).ProfileCount, "原档案收到记忆");
                Check.EqualInt(0, LoadMemory(env.Store, other.Slug).ProfileCount, "当前档案不能串写");
                Check.Equal(MemoryCategory.Fact, LoadMemory(env.Store, env.Profile.Slug).ProfileItems[0].Category, "内容来自原会话");
            });

            Runner.Add("记忆隔离", "后台抽取期间删除会话不留下孤儿记忆", delegate
            {
                var env = new ExtractionEnv();
                env.Chat.SendAsync("你好", null, null, CancellationToken.None).GetAwaiter().GetResult();
                Check.True(env.Http.ExtractionStarted.Task.Wait(5000), "后台抽取已发起");
                env.Workspace.DeleteConversationAsync(env.Profile.Slug, env.Conversation.Id).GetAwaiter().GetResult();
                env.Http.Release.TrySetResult(true);
                Check.True(env.Chat.PendingMemoryExtraction.Wait(5000), "后台抽取完成");
                Check.EqualInt(0, LoadMemory(env.Store, env.Profile.Slug).ProfileCount, "删除会话后不写记忆");
            });

            Runner.Add("记忆隔离", "后台抽取期间移动会话不写回旧档案", delegate
            {
                var env = new ExtractionEnv();
                var target = env.Workspace.CreateProfileAsync("目标档案", "target").GetAwaiter().GetResult();
                env.Chat.SendAsync("你好", null, null, CancellationToken.None).GetAwaiter().GetResult();
                Check.True(env.Http.ExtractionStarted.Task.Wait(5000), "后台抽取已发起");
                var operations = new WorkspaceOperations(env.Workspace, env.Store, NullLogger.Instance, SystemClock.Instance);
                operations.MoveConversationAsync(env.Profile, target, env.Conversation).GetAwaiter().GetResult();
                env.Http.Release.TrySetResult(true);
                Check.True(env.Chat.PendingMemoryExtraction.Wait(5000), "后台抽取完成");
                Check.EqualInt(0, LoadMemory(env.Store, env.Profile.Slug).ProfileCount, "旧档案不写");
                Check.EqualInt(0, LoadMemory(env.Store, target.Slug).ProfileCount, "新档案也不偷偷补写");
            });

            Runner.Add("记忆隔离", "后台抽取期间记忆策略变化则放弃本次写入", delegate
            {
                var env = new ExtractionEnv();
                env.Chat.SendAsync("你好", null, null, CancellationToken.None).GetAwaiter().GetResult();
                Check.True(env.Http.ExtractionStarted.Task.Wait(5000), "后台抽取已发起");
                env.Profile.Memory.Enabled = false;
                env.Workspace.SaveProfileAsync(env.Profile).GetAwaiter().GetResult();
                env.Http.Release.TrySetResult(true);
                Check.True(env.Chat.PendingMemoryExtraction.Wait(5000), "后台抽取完成");
                Check.EqualInt(0, LoadMemory(env.Store, env.Profile.Slug).ProfileCount, "策略变化后不写");
            });

            Runner.Add("记忆隔离", "两个记忆实例并发保存不会互相覆盖", delegate
            {
                var store = new InMemoryFileStore();
                var first = new MemoryService(store, NullLogger.Instance, SystemClock.Instance, null);
                var second = new MemoryService(store, NullLogger.Instance, SystemClock.Instance, null);
                first.Configure(new MemoryOptions { RagEnabled = false }, false);
                second.Configure(new MemoryOptions { RagEnabled = false }, false);
                first.LoadAsync("p").GetAwaiter().GetResult();
                second.LoadAsync("p").GetAwaiter().GetResult();
                first.Add("first fact", MemoryCategory.Fact, 0.7, "", MemoryScope.Profile);
                second.Add("second fact", MemoryCategory.Fact, 0.7, "", MemoryScope.Profile);
                Task.WhenAll(first.SaveAsync(), second.SaveAsync()).GetAwaiter().GetResult();
                Check.EqualInt(2, LoadMemory(store, "p").ProfileCount, "两份新增合并保留");
            });

            Runner.Add("记忆隔离", "并发检索的访问计数不会丢失", delegate
            {
                var memory = new MemoryService(new InMemoryFileStore(), NullLogger.Instance, SystemClock.Instance, null);
                memory.Configure(new MemoryOptions { RagEnabled = false }, false);
                memory.LoadAsync("p").GetAwaiter().GetResult();
                var item = memory.Add("concurrent access fact", MemoryCategory.Fact, .7, "", MemoryScope.Profile);
                var tasks = new Task[20];
                for (int i = 0; i < tasks.Length; i++)
                    tasks[i] = memory.SearchAsync("concurrent", 5, false, CancellationToken.None);
                Task.WhenAll(tasks).GetAwaiter().GetResult();
                Check.EqualInt(20, item.AccessCount, "20 次检索均计数");
            });

            Runner.Add("记忆隔离", "并发添加相同记忆按归一化文本去重", delegate
            {
                var store = new InMemoryFileStore();
                var first = new MemoryService(store, NullLogger.Instance, SystemClock.Instance, null);
                var second = new MemoryService(store, NullLogger.Instance, SystemClock.Instance, null);
                first.Configure(new MemoryOptions { RagEnabled = false }, false);
                second.Configure(new MemoryOptions { RagEnabled = false }, false);
                first.LoadAsync("p").GetAwaiter().GetResult();
                second.LoadAsync("p").GetAwaiter().GetResult();
                first.Add("same fact", MemoryCategory.Fact, 0.7, "", MemoryScope.Profile);
                second.Add("same  fact", MemoryCategory.Fact, 0.8, "", MemoryScope.Profile);
                Task.WhenAll(first.SaveAsync(), second.SaveAsync()).GetAwaiter().GetResult();
                var memory = LoadMemory(store, "p");
                Check.EqualInt(1, memory.ProfileCount, "相同文本只保留一条");
                Check.True(memory.ProfileItems[0].Importance >= 0.8, "保留较高重要性");
            });

            Runner.Add("记忆隔离", "单实例并发添加更新删除保持列表与索引一致", delegate
            {
                var memory = new MemoryService(new InMemoryFileStore(), NullLogger.Instance, SystemClock.Instance, null);
                memory.Configure(new MemoryOptions { RagEnabled = false, MaxMemories = 200 }, false);
                memory.LoadAsync("p").GetAwaiter().GetResult();
                var tasks = new Task[40];
                for (int i = 0; i < tasks.Length; i++)
                {
                    int index = i;
                    tasks[i] = Task.Run(delegate
                    {
                        var item = memory.Add("parallel memory " + index, MemoryCategory.Fact, .7, "", MemoryScope.Profile);
                        memory.Update(item.Id, MemoryScope.Profile, "updated memory " + index, MemoryCategory.Fact, .8);
                        if (index % 2 == 0) memory.Remove(item.Id, MemoryScope.Profile);
                        memory.SearchAsync("updated", 5, false, CancellationToken.None).GetAwaiter().GetResult();
                    });
                }
                Task.WaitAll(tasks);
                Check.EqualInt(20, memory.ProfileCount, "删除与新增均保留");
                int stale = 0;
                foreach (var item in memory.ProfileItems)
                    if (item.Text.StartsWith("parallel", StringComparison.Ordinal)) stale++;
                Check.EqualInt(0, stale, "更新后的文本可见");
            });
        }

        private static MemoryService LoadMemory(InMemoryFileStore store, string slug)
        {
            var memory = new MemoryService(store, NullLogger.Instance, SystemClock.Instance, null);
            memory.Configure(new MemoryOptions { RagEnabled = false }, false);
            memory.LoadAsync(slug).GetAwaiter().GetResult();
            return memory;
        }

        private sealed class ExtractionEnv
        {
            public readonly InMemoryFileStore Store = new InMemoryFileStore();
            public readonly GatedHttp Http = new GatedHttp();
            public readonly Workspace Workspace;
            public readonly Profile Profile;
            public readonly Conversation Conversation;
            public readonly ChatService Chat;

            public ExtractionEnv()
            {
                Workspace = new Workspace(Store, new InMemorySecretStore(), NullLogger.Instance, SystemClock.Instance);
                Workspace.InitializeAsync().GetAwaiter().GetResult();
                var api = new ApiProfile
                {
                    Id = "api",
                    Name = "Test",
                    Url = "https://example.test/v1/chat/completions",
                    Model = "test-model",
                    RequiresApiKey = false
                };
                Workspace.ApiProfiles.Items.Add(api);
                Workspace.ApiProfiles.DefaultId = api.Id;
                Profile = Workspace.CreateProfileAsync("测试档案", "test").GetAwaiter().GetResult();
                Profile.Tools.ToolsEnabled = false;
                Profile.Generation.StreamOutput = false;
                Profile.Memory.Enabled = true;
                Profile.Memory.UseGlobal = false;
                Profile.Memory.AutoSummarize = false;
                Profile.Memory.MinMessagesForSummary = 1;
                Workspace.SaveProfileAsync(Profile).GetAwaiter().GetResult();
                Chat = new ChatService(Workspace, Store, NullLogger.Instance, SystemClock.Instance,
                    Http, null, null, DenyAllInteraction.Instance, ToolRegistry.CreateDefault());
                Chat.OpenProfileAsync(Profile).GetAwaiter().GetResult();
                Conversation = Chat.StartConversationAsync("记忆测试", true).GetAwaiter().GetResult();
            }
        }

        private sealed class GatedHttp : IHttpTransport
        {
            public readonly TaskCompletionSource<bool> ExtractionStarted =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly TaskCompletionSource<bool> Release =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _requests;

            public async Task<HttpResponseSpec> SendAsync(HttpRequestSpec request, CancellationToken ct)
            {
                if (Interlocked.Increment(ref _requests) == 1) return Completion("你好");
                ExtractionStarted.TrySetResult(true);
                await Release.Task.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return Completion("fact|用户喜欢深蓝色");
            }

            public Task StreamLinesAsync(HttpRequestSpec request, Func<string, bool> onLine, CancellationToken ct)
            {
                throw new NotSupportedException();
            }

            private static HttpResponseSpec Completion(string content)
            {
                return new HttpResponseSpec
                {
                    StatusCode = 200,
                    ContentType = "application/json",
                    Body = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"" + content + "\"},\"finish_reason\":\"stop\"}]}"
                };
            }
        }
    }
}
