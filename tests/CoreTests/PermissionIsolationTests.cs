using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Tests
{
    public static class PermissionIsolationTests
    {
        public static void Register()
        {
            Runner.Add("权限隔离", "只读档位不能被历史授权绕过", delegate
            {
                var service = new PermissionService(new InMemoryFileStore(), NullLogger.Instance);
                service.LoadAsync().GetAwaiter().GetResult();
                service.GrantAsync("write_file:a.md", "profile:conversation-a").GetAwaiter().GetResult();
                var denial = service.CheckAsync("write_file", "write_file:a.md",
                    new ToolPermissionRequest(), null, CancellationToken.None,
                    ToolPermissionLevel.ViewOnly, "profile:conversation-a").GetAwaiter().GetResult();
                Check.True(denial != null, "只读必须拒绝");
                Check.Contains(denial, "仅可查看", "说明当前档位");
            });

            Runner.Add("权限隔离", "持久授权不会跨会话扩散", delegate
            {
                var service = new PermissionService(new InMemoryFileStore(), NullLogger.Instance);
                service.LoadAsync().GetAwaiter().GetResult();
                service.GrantAsync("read_image:a.png", "profile:conversation-a").GetAwaiter().GetResult();
                var ui = new ChoiceInteraction();
                string denial = service.CheckAsync("read_image", "read_image:a.png",
                    new ToolPermissionRequest(), ui, CancellationToken.None,
                    ToolPermissionLevel.WorkspaceWrite, "profile:conversation-b").GetAwaiter().GetResult();
                Check.True(denial == null, "另一会话自行批准后放行");
                Check.EqualInt(1, ui.Calls, "另一会话必须重新审批");
            });

            Runner.Add("权限隔离", "仅本次授权不会写入持久记录", delegate
            {
                var service = new PermissionService(new InMemoryFileStore(), NullLogger.Instance);
                service.LoadAsync().GetAwaiter().GetResult();
                var ui = new ChoiceInteraction();
                var request = new ToolPermissionRequest();
                string first = service.CheckAsync("run_python", "run_python", request, ui, CancellationToken.None,
                    ToolPermissionLevel.WorkspaceWrite, "profile:conversation-a").GetAwaiter().GetResult();
                string second = service.CheckAsync("run_python", "run_python", request, ui, CancellationToken.None,
                    ToolPermissionLevel.WorkspaceWrite, "profile:conversation-a").GetAwaiter().GetResult();
                Check.True(first == null && second == null, "两次都经本次审批执行");
                Check.EqualInt(2, ui.Calls, "仅本次不应记住");
                Check.EqualInt(0, service.Granted.Count, "没有持久授权");
            });

            Runner.Add("权限隔离", "MCP 动态工具默认按敏感操作审批", delegate
            {
                Check.True(SensitiveTools.IsSensitive("mcp__srv__write"), "MCP工具应敏感");
                Check.True(SensitiveTools.IsSensitive("mcp_call"), "旧 MCP 入口也必须敏感");
            });

            Runner.Add("权限隔离", "MCP 旧入口权限键使用稳定服务器 ID、工具名与参数哈希", delegate
            {
                var context = new ToolContext();
                context.McpServers.Add(new McpServerConfig { Id = "srv-1", Name = "显示名" });
                string a = PermissionService.BuildKey("mcp_call", "{\"server\":\"显示名\",\"tool\":\"echo\",\"arguments\":\"{\\\"text\\\":\\\"a\\\"}\"}", context);
                string renamed = PermissionService.BuildKey("mcp_call", "{\"server\":\"显示名\",\"tool\":\"echo\",\"arguments\":\"{\\\"text\\\":\\\"a\\\"}\"}", context);
                string otherArgs = PermissionService.BuildKey("mcp_call", "{\"server\":\"显示名\",\"tool\":\"echo\",\"arguments\":\"{\\\"text\\\":\\\"b\\\"}\"}", context);
                Check.Equal(a, renamed, "同一服务器与参数键稳定");
                Check.True(a != otherArgs, "参数变化必须重新审批");
                Check.Contains(a, "srv-1", "使用服务器稳定 ID");
                var request = PermissionService.BuildRequest("mcp_call", a, "{\"server\":\"显示名\",\"tool\":\"echo\",\"arguments\":\"{}\"}");
                Check.Equal("允许调用 MCP 工具", request.Title, "审批标题明确");
                Check.EqualInt(3, request.Fields.Count, "显示服务器、工具与参数");
            });

            Runner.Add("权限隔离", "MCP 旧入口只读拒绝且工作区档位逐次审批", delegate
            {
                var service = new PermissionService(new InMemoryFileStore(), NullLogger.Instance);
                service.LoadAsync().GetAwaiter().GetResult();
                var context = new ToolContext();
                context.McpServers.Add(new McpServerConfig { Id = "srv-1", Name = "Server" });
                const string args = "{\"server\":\"Server\",\"tool\":\"echo\",\"arguments\":\"{}\"}";
                string key = PermissionService.BuildKey("mcp_call", args, context);
                service.GrantAsync(key, "profile:conversation-a").GetAwaiter().GetResult();
                var denial = service.CheckAsync("mcp_call", key, new ToolPermissionRequest(), null, CancellationToken.None,
                    ToolPermissionLevel.ViewOnly, "profile:conversation-a").GetAwaiter().GetResult();
                Check.True(denial != null, "历史授权不能绕过只读");
                var ui = new ChoiceInteraction();
                string allowed = service.CheckAsync("mcp_call", key, new ToolPermissionRequest(), ui, CancellationToken.None,
                    ToolPermissionLevel.WorkspaceWrite, "profile:conversation-a").GetAwaiter().GetResult();
                Check.True(allowed == null && ui.Calls == 0, "已授权会话直接放行");
                string other = service.CheckAsync("mcp_call", key, new ToolPermissionRequest(), ui, CancellationToken.None,
                    ToolPermissionLevel.WorkspaceWrite, "profile:conversation-b").GetAwaiter().GetResult();
                Check.True(other == null && ui.Calls == 1, "另一会话重新审批");
            });

            Runner.Add("权限隔离", "会话权限覆盖不写回档案默认", delegate
            {
                var store = new InMemoryFileStore();
                var workspace = new Workspace(store, new InMemorySecretStore(), NullLogger.Instance, SystemClock.Instance);
                workspace.InitializeAsync().GetAwaiter().GetResult();
                var profile = workspace.CreateProfileAsync("测试", "perm").GetAwaiter().GetResult();
                var chat = new ChatService(workspace, store, NullLogger.Instance, SystemClock.Instance,
                    new FakeHttpTransport(), null, null, null, ToolRegistry.CreateDefault());
                chat.OpenProfileAsync(profile).GetAwaiter().GetResult();
                var conversation = chat.StartConversationAsync("权限测试", false).GetAwaiter().GetResult();
                chat.PermissionLevel = ToolPermissionLevel.ViewOnly;
                Check.Equal(ToolPermissionLevel.ViewOnly, conversation.PermissionOverride.Value, "覆盖写会话");
                Check.Equal(ToolPermissionLevel.WorkspaceWrite, workspace.Permissions.Level, "档案默认不被改写");
            });
        }

        private sealed class ChoiceInteraction : IUserInteraction, IPermissionChoiceInteraction
        {
            public int Calls;
            public Task<bool> ConfirmPermissionAsync(ToolPermissionRequest request, CancellationToken ct)
            {
                return Task.FromResult(true);
            }
            public Task<PermissionChoice> ConfirmPermissionChoiceAsync(ToolPermissionRequest request, CancellationToken ct)
            {
                Calls++;
                return Task.FromResult(PermissionChoice.Once());
            }
            public Task<IReadOnlyList<AskAnswer>> AskAsync(IReadOnlyList<AskQuestion> questions, CancellationToken ct)
            {
                return Task.FromResult<IReadOnlyList<AskAnswer>>(new List<AskAnswer>());
            }
        }
    }
}
