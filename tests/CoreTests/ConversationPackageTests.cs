using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Tests
{
    public static class ConversationPackageTests
    {
        public static void Register()
        {
            Runner.Add("会话附件包", "导出导入保留正文分支与附件字节", delegate
            {
                var store = new InMemoryFileStore();
                var workspace = new Workspace(store, new InMemorySecretStore(), NullLogger.Instance, SystemClock.Instance);
                workspace.InitializeAsync().GetAwaiter().GetResult();
                var profile = workspace.CreateProfileAsync("包测试", "package").GetAwaiter().GetResult();
                var conversation = workspace.CreateConversation(profile, "可移植会话");
                var first = WorkspaceLayout.AttachmentsDir(profile.Slug) + "/first.bin";
                var second = WorkspaceLayout.AttachmentsDir(profile.Slug) + "/second.bin";
                store.WriteBytesAsync(first, new byte[] { 1, 2, 3 }).GetAwaiter().GetResult();
                store.WriteBytesAsync(second, new byte[] { 9, 8 }).GetAwaiter().GetResult();
                conversation.Messages.Add(new Message
                {
                    Role = MessageRole.User,
                    Content = "正文",
                    Attachments = new List<Attachment> { new Attachment { Kind = "image", Path = first } }
                });
                conversation.Variants["node"] = new List<Message>
                {
                    new Message { Role = MessageRole.Assistant, Content = "分支", Attachments = new List<Attachment> { new Attachment { Kind = "file", Path = second } } }
                };
                workspace.SaveConversationAsync(profile.Slug, conversation).GetAwaiter().GetResult();
                var service = new ConversationPackageService(workspace, store, NullLogger.Instance, SystemClock.Instance);
                var buffer = new MemoryStream();
                var exported = service.ExportAsync(buffer, profile, conversation, CancellationToken.None).GetAwaiter().GetResult();
                Check.True(exported.Ok, "导出成功");
                Check.EqualInt(2, exported.AttachmentCount, "两个附件");

                workspace.DeleteConversationAsync(profile.Slug, conversation.Id).GetAwaiter().GetResult();
                store.DeleteAsync(first).GetAwaiter().GetResult();
                store.DeleteAsync(second).GetAwaiter().GetResult();
                buffer.Position = 0;
                var imported = service.ImportAsync(buffer, profile, CancellationToken.None).GetAwaiter().GetResult();
                Check.True(imported.Ok, imported.Error);
                Check.True(imported.Conversation.Id != conversation.Id, "导入创建新会话");
                Check.Equal("正文", imported.Conversation.Messages[0].Content, "正文保留");
                var firstPath = imported.Conversation.Messages[0].Attachments[0].Path;
                var secondPath = imported.Conversation.Variants["node"][0].Attachments[0].Path;
                Check.True(store.ExistsAsync(firstPath).GetAwaiter().GetResult(), "主消息附件落盘");
                Check.True(store.ExistsAsync(secondPath).GetAwaiter().GetResult(), "分支附件落盘");
                var firstBytes = store.ReadBytesAsync(firstPath).GetAwaiter().GetResult();
                var secondBytes = store.ReadBytesAsync(secondPath).GetAwaiter().GetResult();
                Check.EqualInt(3, firstBytes.Length, "第一附件长度");
                Check.Equal((byte)3, firstBytes[2], "第一附件字节");
                Check.EqualInt(2, secondBytes.Length, "第二附件长度");
                Check.Equal((byte)8, secondBytes[1], "第二附件字节");
            });

            Runner.Add("会话附件包", "缺失附件导致导出失败而不是静默缺项", delegate
            {
                var store = new InMemoryFileStore();
                var workspace = new Workspace(store, new InMemorySecretStore(), NullLogger.Instance, SystemClock.Instance);
                workspace.InitializeAsync().GetAwaiter().GetResult();
                var profile = workspace.CreateProfileAsync("缺附件", "missing").GetAwaiter().GetResult();
                var conversation = workspace.CreateConversation(profile, "缺附件");
                conversation.Messages.Add(new Message
                {
                    Role = MessageRole.User,
                    Content = "hi",
                    Attachments = new List<Attachment> { new Attachment { Path = WorkspaceLayout.AttachmentsDir(profile.Slug) + "/missing.bin" } }
                });
                var service = new ConversationPackageService(workspace, store, NullLogger.Instance, SystemClock.Instance);
                var result = service.ExportAsync(new MemoryStream(), profile, conversation, CancellationToken.None).GetAwaiter().GetResult();
                Check.False(result.Ok, "导出失败");
                Check.Contains(result.Error, "missing.bin", "指出缺失附件");
            });

            Runner.Add("会话附件包", "路径穿越附件引用被拒绝且不落盘", delegate
            {
                var store = new InMemoryFileStore();
                var workspace = new Workspace(store, new InMemorySecretStore(), NullLogger.Instance, SystemClock.Instance);
                workspace.InitializeAsync().GetAwaiter().GetResult();
                var profile = workspace.CreateProfileAsync("安全", "safe").GetAwaiter().GetResult();
                var conversation = new Conversation();
                conversation.Messages.Add(new Message
                {
                    Role = MessageRole.User,
                    Content = "bad",
                    Attachments = new List<Attachment> { new Attachment { Path = "attachments/../../evil.bin" } }
                });
                var buffer = new MemoryStream();
                using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
                {
                    using (var writer = new StreamWriter(zip.CreateEntry(ConversationPackageService.ManifestEntry).Open()))
                        writer.Write("{\"Version\":1,\"Entries\":[]}");
                    using (var writer = new StreamWriter(zip.CreateEntry(ConversationPackageService.ConversationEntry).Open()))
                        writer.Write(JsonStore.Serialize(conversation));
                    zip.CreateEntry("attachments/evil.bin");
                }
                buffer.Position = 0;
                var service = new ConversationPackageService(workspace, store, NullLogger.Instance, SystemClock.Instance);
                var result = service.ImportAsync(buffer, profile, CancellationToken.None).GetAwaiter().GetResult();
                Check.False(result.Ok, "拒绝导入");
                Check.Contains(result.Error, "附件", "错误可读");
                int escaped = 0;
                foreach (var file in store.ListFilesAsync("", true).GetAwaiter().GetResult())
                    if (file.IndexOf("evil.bin", StringComparison.OrdinalIgnoreCase) >= 0) escaped++;
                Check.EqualInt(0, escaped, "不写入越界文件");
            });
        }
    }
}
