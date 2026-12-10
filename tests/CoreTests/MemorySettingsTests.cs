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
