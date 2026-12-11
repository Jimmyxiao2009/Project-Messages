using System;
using System.Threading;
using System.Threading.Tasks;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Tests
{
    public static class MemorySettingsTests
    {
        public static void Register()
        {
            Runner.Add("记忆设置", "全局记忆总开关真实生效", delegate
            {
                var memory = NewMemory();
                memory.Add("global fact", MemoryCategory.Fact, 0.8, "", MemoryScope.Global);
                var hits = memory.SearchAsync("global", 5, true, CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(0, hits.Count, "总开关关闭时不检索全局池");
            });

            Runner.Add("记忆设置", "Top K 与最小相关度参与检索", delegate
            {
                var memory = NewMemory();
                memory.Add("alpha beta", MemoryCategory.Fact, 0.7, "", MemoryScope.Profile);
                memory.Add("alpha gamma", MemoryCategory.Fact, 0.7, "", MemoryScope.Profile);
                var options = new MemoryOptions { RagTopK = 1, RagMinScore = 0.3, RagEnabled = false };
                memory.Configure(options, false);
                var hits = memory.SearchAsync("alpha", 5, false, CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(1, hits.Count, "Top K 限制为 1");
                options.RagMinScore = 1.1;
                hits = memory.SearchAsync("alpha", 5, false, CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(0, hits.Count, "低于最小相关度的结果被过滤");
            });

            Runner.Add("记忆设置", "关闭向量检索不会调用 Embedder", delegate
            {
                var embedder = new CountingEmbedder();
                var memory = new MemoryService(new InMemoryFileStore(), NullLogger.Instance, SystemClock.Instance, embedder);
                memory.Configure(new MemoryOptions { RagEnabled = false }, false);
                memory.LoadAsync("p").GetAwaiter().GetResult();
                memory.Add("alpha", MemoryCategory.Fact, 0.7, "", MemoryScope.Profile);
                memory.SearchAsync("alpha", 5, false, CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(0, embedder.Calls, "RAG 关闭时零嵌入请求");
            });

            Runner.Add("记忆设置", "记忆数量上限会实际裁剪", delegate
            {
                var memory = NewMemory();
                memory.Configure(new MemoryOptions { MaxMemories = 2 }, false);
                memory.Add("one", MemoryCategory.Fact, 0.9, "", MemoryScope.Profile);
                memory.Add("two", MemoryCategory.Fact, 0.8, "", MemoryScope.Profile);
                memory.Add("three", MemoryCategory.Fact, 0.7, "", MemoryScope.Profile);
                Check.EqualInt(2, memory.ProfileCount, "超过上限后保留两条");
            });

            Runner.Add("记忆设置", "全局记忆可独立整理且不碰档案池", delegate
            {
                var memory = NewMemory();
                memory.Configure(new MemoryOptions { UseGlobal = true, MaxMemories = 100 }, true);
                memory.Add("global one", MemoryCategory.Fact, 0.9, "", MemoryScope.Global);
                memory.Add("global two", MemoryCategory.Fact, 0.2, "", MemoryScope.Global);
                memory.Add("global three", MemoryCategory.Fact, 0.1, "", MemoryScope.Global);
                var plan = memory.PlanPrune(2, MemoryScope.Global);
                Check.True(plan.ToRemove.Count > 0, "全局池生成计划");
                memory.ApplyPrune(plan, MemoryScope.Global);
                Check.EqualInt(0, memory.ProfileCount, "档案池不受影响");
                Check.True(memory.GlobalCount <= 2, "全局池按上限整理");
                var cleanup = memory.CleanupStale(1, MemoryScope.Global);
                Check.True(cleanup >= 0, "全局清理可执行");
            });

            Runner.Add("记忆设置", "全局向量空间不匹配时清除向量但保留文本", delegate
            {
                var store = new InMemoryFileStore();
                var item = new MemoryItem { Id = "m1", Text = "global fact", Scope = MemoryScope.Global };
                var file = new MemoryFile
                {
                    Items = new System.Collections.Generic.List<MemoryItem> { item },
                    EmbedderId = "old|dims:3",
                    Dimensions = 3
                };
                file.Vectors[item.Id] = new float[] { 1, 2, 3 };
                AtomicFile.WriteAsync(store, WorkspaceLayout.SharedGlobalMemory, JsonStore.Serialize(file)).GetAwaiter().GetResult();

                var memory = new MemoryService(store, NullLogger.Instance, SystemClock.Instance, new CountingEmbedder());
                memory.Configure(new MemoryOptions { RagEnabled = true }, true);
                memory.LoadGlobalAsync(true).GetAwaiter().GetResult();
                Check.EqualInt(1, memory.GlobalCount, "文本保留");
                memory.SaveGlobalAsync().GetAwaiter().GetResult();
                var saved = JsonBridge.Deserialize<MemoryFile>(store.Peek(WorkspaceLayout.SharedGlobalMemory));
                Check.EqualInt(0, saved.Vectors.Count, "错误维度向量被清除");
                Check.EqualInt(1, saved.Items.Count, "清除向量不删记忆");
            });
        }

        private static MemoryService NewMemory()
        {
            var memory = new MemoryService(new InMemoryFileStore(), NullLogger.Instance, SystemClock.Instance, null);
            memory.Configure(new MemoryOptions { RagEnabled = false }, false);
            memory.LoadAsync("p").GetAwaiter().GetResult();
            return memory;
        }

        private sealed class CountingEmbedder : IEmbedder
        {
            public int Calls;
            public bool IsAvailable { get { return true; } }
            public int Dimensions { get { return 2; } }
            public string Id { get { return "test"; } }
            public Task<float[]> EmbedAsync(string text, CancellationToken ct)
            {
                Calls++;
                return Task.FromResult(new float[] { 1, 0 });
            }
        }
    }
}
