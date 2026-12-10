using System;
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
                var workspace = new Workspace(new InMemoryFileStore(), new InMemorySecretStore(), NullLogger.Instance, SystemClock.Instance);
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
            });
        }
    }
}
