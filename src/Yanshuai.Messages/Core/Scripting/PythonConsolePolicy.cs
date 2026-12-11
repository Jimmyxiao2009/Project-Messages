using System;
using System.Collections.Generic;

namespace Yanshuai.Messages.Core
{
    public enum PythonConsoleAccess
    {
        Denied = 0,
        ApprovalRequired = 1,
        Allowed = 2
    }

    /// <summary>控制台与 run_python 使用同一组脚本开关和权限档位，不绕过只读限制。</summary>
    public static class PythonConsolePolicy
    {
        public static PythonConsoleAccess Evaluate(Profile profile, Conversation conversation, ToolPermissionLevel currentPermission)
        {
            if (profile == null || !ToolRegistry.ResolveToolsEnabled(profile, conversation)) return PythonConsoleAccess.Denied;
            var permission = conversation != null && conversation.PermissionOverride.HasValue
                ? conversation.PermissionOverride.Value
                : currentPermission;
            if (permission == ToolPermissionLevel.ViewOnly) return PythonConsoleAccess.Denied;
            if (conversation != null && conversation.DisabledTools != null && conversation.DisabledTools.Contains("run_python")) return PythonConsoleAccess.Denied;
            if (profile.Tools.Enabled != null && profile.Tools.Enabled.Count > 0 && !profile.Tools.Enabled.Contains("run_python")) return PythonConsoleAccess.Denied;
            bool enabled = conversation != null && conversation.ScriptEnabledOverride.HasValue
                ? conversation.ScriptEnabledOverride.Value
                : profile.Tools.ScriptEnabled;
            if (!enabled) return PythonConsoleAccess.Denied;
            return permission == ToolPermissionLevel.FullAccess
                ? PythonConsoleAccess.Allowed
                : PythonConsoleAccess.ApprovalRequired;
        }
    }
}
