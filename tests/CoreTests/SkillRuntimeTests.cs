using System.Threading;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Tests
{
    public static class SkillRuntimeTests
    {
        public static void Register()
        {
            Runner.Add("Skills", "技能按需激活且不会把正文当作工具结果返回", delegate
            {
                var skill = new SkillDefinition { Id = "s1", Name = "写作", Content = "SECRET_SKILL_BODY", Mode = "prefix" };
                var context = new ToolContext { Skills = new System.Collections.Generic.List<SkillDefinition> { skill } };
                var tool = new SkillTool();
                var activated = tool.InvokeAsync("{\"name\":\"写作\"}", context, CancellationToken.None).GetAwaiter().GetResult();
                Check.True(activated.Ok, "激活成功");
                Check.NotContains(activated.Content, "SECRET_SKILL_BODY", "工具结果不直接塞正文");
                Check.EqualInt(1, context.ActiveSkills.Count, "运行态已激活");
                var stopped = tool.InvokeAsync("{\"name\":\"写作\",\"enabled\":false}", context, CancellationToken.None).GetAwaiter().GetResult();
                Check.True(stopped.Ok, "停用成功");
                Check.EqualInt(0, context.ActiveSkills.Count, "运行态已停用");
            });

            Runner.Add("Skills", "未激活技能只在目录中暴露名称和描述", delegate
            {
                var prompt = BuildPrompt("prefix", false);
                Check.Contains(prompt.SystemPrompt, "写作：写作规则", "目录包含描述");
                Check.NotContains(prompt.SystemPrompt, "SECRET_SKILL_BODY", "目录不包含正文");
            });

            Runner.Add("Skills", "prefix 与 system 模式注入完整技能内容", delegate
            {
                Check.Contains(BuildPrompt("prefix", true).SystemPrompt, "SECRET_SKILL_BODY", "prefix 注入");
                Check.Contains(BuildPrompt("system", true).SystemPrompt, "SECRET_SKILL_BODY", "system 注入");
            });

            Runner.Add("Skills", "replace 模式替换人设但保留工具与记忆块", delegate
            {
                string system = BuildPrompt("replace", true).SystemPrompt;
                Check.Contains(system, "SECRET_SKILL_BODY", "replace 内容");
                Check.NotContains(system, "原始人设", "原人设被替换");
                Check.Contains(system, "长期记忆", "记忆块保留");
            });
        }

        private static AssembledPrompt BuildPrompt(string mode, bool active)
        {
            var skill = new SkillDefinition { Id = "s1", Name = "写作", Description = "写作规则", Content = "SECRET_SKILL_BODY", Mode = mode };
            var profile = new Profile { Name = "测试" };
            profile.Persona.SystemPrompt = "原始人设";
            var context = new PromptContext
            {
                Profile = profile,
                Conversation = new Conversation(),
                AvailableSkills = new System.Collections.Generic.List<SkillDefinition> { skill },
                ActiveSkills = active ? new System.Collections.Generic.List<SkillDefinition> { skill } : new System.Collections.Generic.List<SkillDefinition>(),
                MemoryBlock = "【长期记忆】\n记忆内容"
            };
            return PromptAssembler.Build(context);
        }
    }
}
