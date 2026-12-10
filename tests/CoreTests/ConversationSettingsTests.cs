using System.Collections.Generic;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Tests
{
    public static class ConversationSettingsTests
    {
        public static void Register()
        {
            Runner.Add("会话设置", "MCP 与 Skills 会话覆盖可空且空列表表示禁用", delegate
            {
                var workspace = new Workspace(new InMemoryFileStore(), new InMemorySecretStore(), NullLogger.Instance, SystemClock.Instance);
                workspace.McpServers.Add(new McpServerConfig { Id = "s1", Name = "Server", Enabled = true });
                workspace.Skills.Add(new SkillDefinition { Id = "sk1", Name = "Skill", Enabled = true });
                var profile = new Profile();
                profile.Tools.McpServers = new List<string> { "s1" };
                profile.Tools.Skills = new List<string> { "sk1" };
                var conversation = new Conversation();
                Check.EqualInt(1, workspace.ResolveMcp(profile, conversation).Count, "null 跟随档案");
                Check.EqualInt(1, workspace.ResolveSkills(profile, conversation).Count, "null 跟随档案");
                conversation.McpServerIds = new List<string>();
                conversation.SkillIds = new List<string>();
                Check.EqualInt(0, workspace.ResolveMcp(profile, conversation).Count, "空列表禁用 MCP");
                Check.EqualInt(0, workspace.ResolveSkills(profile, conversation).Count, "空列表禁用 Skills");
            });

            Runner.Add("会话设置", "脚本覆盖与禁用工具参与真实 Registry 过滤", delegate
            {
                var profile = new Profile();
                profile.Repair();
                profile.Tools.ToolsEnabled = true;
                profile.Tools.ScriptEnabled = true;
                profile.Tools.Enabled = new List<string> { "run_python", "get_time" };
                var conversation = new Conversation { ScriptEnabledOverride = false };
                conversation.Repair();
                conversation.DisabledTools.Add("get_time");
                var tools = ToolRegistry.CreateDefault().Resolve(profile, conversation);
                Check.EqualInt(0, tools.Count, "脚本关闭且 get_time 被禁用");
            });

            Runner.Add("会话设置", "新增会话字段旧 JSON 往返不丢", delegate
            {
                var conversation = new Conversation
                {
                    ReasoningOverride = "high",
                    PermissionOverride = ToolPermissionLevel.ViewOnly,
                    ScriptEnabledOverride = false,
                    DisabledTools = new List<string> { "get_time" },
                    McpServerIds = new List<string> { "s1" },
                    SkillIds = new List<string> { "sk1" }
                };
                string json = JsonStore.Serialize(conversation);
                var copy = JsonBridge.Deserialize<Conversation>(json);
                Check.Equal("high", copy.ReasoningOverride, "Effort");
                Check.Equal(ToolPermissionLevel.ViewOnly, copy.PermissionOverride.Value, "权限");
                Check.Equal(false, copy.ScriptEnabledOverride.Value, "脚本");
                Check.EqualInt(1, copy.DisabledTools.Count, "工具");
                Check.EqualInt(1, copy.McpServerIds.Count, "MCP");
                Check.EqualInt(1, copy.SkillIds.Count, "Skills");
            });
        }
    }
}
