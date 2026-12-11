// Core/ChatService.cs —— UI 的编排入口
//
// UI 只调这里。它负责把"发一条消息"变成完整流程：
//   落用户消息 → 压缩上下文（如需）→ 组提示词（人设/世界书/知识库/记忆）
//   → 跑 Agent → 落盘会话 → 更新索引 → 触发记忆抽取
//
// 这样一来 UI 不需要知道 provider、工具、记忆、压缩的存在 —— 旧项目最痛的
// 就是这些全糊在 MainPage 的 20 个分部文件里，改任何一处都要动 UI。

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Yanshuai.Messages.Core
{
    public sealed class FollowUpResult
    {
        public string ConversationId { get; set; } = "";
        /// <summary>新的 AI 标题；没改时为 null。</summary>
        public string Title { get; set; }
        public List<string> Suggestions { get; set; } = new List<string>();
    }

    public sealed class ChatService
    {
        private readonly Workspace _workspace;
        private readonly IFileStore _store;
        private readonly ILogger _log;
        private readonly IClock _clock;
        private readonly IHttpTransport _http;
        private readonly IDeviceBridge _device;
        private readonly IEmbedder _embedder;
        private readonly IUserInteraction _interaction;
        private readonly AgentRunner _runner;
        private readonly SemaphoreSlim _memoryExtractionGate = new SemaphoreSlim(1, 1);
        private readonly object _usageGate = new object();
        private readonly List<UsageInfo> _backgroundUsage = new List<UsageInfo>();
        private bool _backgroundUsageRecorded;
        private int _memoryUsageContextVersion;

        public ChatService(
            Workspace workspace,
            IFileStore store,
            ILogger log,
            IClock clock,
            IHttpTransport http,
            IDeviceBridge device,
            IEmbedder embedder,
            IUserInteraction interaction,
            ToolRegistry registry)
        {
            _workspace = workspace;
            _store = store;
            _log = log;
            _clock = clock ?? SystemClock.Instance;
            _http = http;
            _device = device;
            _embedder = embedder;
            _interaction = interaction ?? DenyAllInteraction.Instance;
            _runner = new AgentRunner(log);
            Registry = registry ?? ToolRegistry.CreateDefault();
            Compressor = new ContextCompressor(log);
        }

        public ToolRegistry Registry { get; private set; }
        public Func<Profile, IFileStore> ToolStoreFactory { get; set; }
        public ContextCompressor Compressor { get; private set; }

        public Profile Profile { get; private set; }
        public Conversation Conversation { get; private set; }
        public ApiProfile Api { get; private set; }
        public MemoryService Memory { get; private set; }
        public RunState State { get; private set; }
        public bool IsDraft { get; private set; }
        private string _openedProfileId = "";
        private string _openedConversationId = "";

        public string ProfileSlug { get { return Profile != null ? Profile.Slug : ""; } }

        /// <summary>脚本运行时（桌面注入桩，真机注入 PyUwp）。为空则 run_python 不可用。</summary>
        public IScriptRuntime ScriptRuntime { get; set; }

        /// <summary>脚本可调用的宿主能力。切换档案时由组合根替换。</summary>
        public IScriptHostBridge ScriptHost { get; set; }

        /// <summary>
        /// 当前会话权限档位。会话覆盖持久化在 Conversation；档案默认只影响未覆盖的会话。
        /// </summary>
        public ToolPermissionLevel PermissionLevel
        {
            get
            {
                if (Conversation != null && Conversation.PermissionOverride.HasValue) return Conversation.PermissionOverride.Value;
                return _workspace.Permissions != null ? _workspace.Permissions.Level : ToolPermissionLevel.WorkspaceWrite;
            }
            set
            {
                if (Conversation != null)
                {
                    Conversation.PermissionOverride = value;
                    return;
                }
                if (_workspace.Permissions != null) _workspace.Permissions.Level = value;
            }
        }

        public string PermissionScope
        {
            get { return (Profile != null ? Profile.Id : "") + ":" + (Conversation != null ? Conversation.Id : ""); }
        }

        /// <summary>按档案默认值复位权限档位。进入档案/会话时调用。</summary>
        private void ResetPermissionLevel()
        {
            if (_workspace.Permissions == null) return;
            _workspace.Permissions.Level = (Profile != null && Profile.Tools != null && Profile.Tools.FullTrust)
                ? ToolPermissionLevel.FullAccess
                : ToolPermissionLevel.WorkspaceWrite;
        }

        /// <summary>会话级用量日志。为空则不记录。</summary>
        public TokenTechLog TechLog { get; set; }
        public UsageBudgetService UsageBudget { get; set; }

        private Task _memoryExtractionTask = Task.CompletedTask;
        /// <summary>最近一次后台记忆抽取任务，供诊断与测试等待；UI 不需要阻塞它。</summary>
        public Task PendingMemoryExtraction { get { return _memoryExtractionTask; } }

        /// <summary>当前会话已进行的用户轮次，供用量日志编号。</summary>
        public int TurnCounter { get; private set; }

        /// <summary>会话是否处于"用户需要处理"的状态（列表上用）。</summary>
        public bool NeedsAttention { get; set; }

        private bool _interrupted;
        public bool IsRunning
        {
            get
            {
                return State == RunState.Thinking || State == RunState.ToolRunning
                    || State == RunState.WaitingApproval || State == RunState.Stopping;
            }
        }

        /// <summary>应用挂起时调用：保留中断状态，但不自动重发请求。</summary>
        public void RequestInterrupt()
        {
            if (!IsRunning) return;
            _interrupted = true;
            NeedsAttention = true;
            State = RunState.Stopping;
        }

        // ═════════════════════════════════════════════════════════════════
        // 打开档案与会话
        // ═════════════════════════════════════════════════════════════════
        public async Task<bool> OpenProfileAsync(Profile profile)
        {
            if (profile == null) return false;
            profile.Repair();

            bool profileChanged = !string.Equals(_openedProfileId, profile.Id, StringComparison.Ordinal);
            Profile = profile;
            _openedProfileId = profile.Id;
            Api = _workspace.ApiProfiles.Resolve(profile.Api.ProfileId);

            if (Memory != null) Memory.UsageReporter = null;
            _memoryUsageContextVersion++;
            Memory = new MemoryService(_store, _log, _clock, _embedder);
            bool useGlobal = _workspace.Settings.GlobalMemoryEnabled && profile.Memory.UseGlobal;
            Memory.Configure(profile.Memory, useGlobal);
            await Memory.LoadAsync(profile.Slug).ConfigureAwait(false);
            if (useGlobal) await Memory.LoadGlobalAsync(true).ConfigureAwait(false);

            if (profileChanged) ResetPermissionLevel();
            State = RunState.Idle;
            return true;
        }

        public async Task<bool> OpenConversationAsync(Conversation conversation)
        {
            if (conversation == null || Profile == null) return false;
            conversation.Repair();
            IsDraft = !await _store.ExistsAsync(WorkspaceLayout.ConversationFile(Profile.Slug, conversation.Id)).ConfigureAwait(false);
            bool conversationChanged = !string.Equals(_openedConversationId, conversation.Id, StringComparison.Ordinal);
            Conversation = conversation;
            _openedConversationId = conversation.Id;
            if (conversationChanged)
            {
                ResetPermissionLevel();
                _memoryUsageContextVersion++;
            }
            State = RunState.Idle;
            var usageSlug = Profile.Slug;
            var usageConversationId = conversation.Id;
            var usageVersion = _memoryUsageContextVersion;
            if (Memory != null)
                Memory.UsageReporter = record => RecordEmbedding(usageSlug, usageConversationId, usageVersion, record);

            // 轮次编号接上历史：日志里的 turn 要和用户看到的"第几轮"对得上，
            // 从 0 重新数会让一个开了很久的会话每轮都显示 #1。
            // 用已有的用户消息条数当起点，比把计数器持久化简单也不容易失真。
            int userTurns = 0;
            foreach (var message in conversation.Messages)
            {
                if (message.Role == MessageRole.User) userTurns++;
            }
            TurnCounter = userTurns;

            await Task.CompletedTask.ConfigureAwait(false);
            return true;
        }

        /// <summary>新建会话。首句（人设里的 firstMessage）作为第一条助手消息落进去。</summary>
        public async Task<Conversation> StartConversationAsync(string title, bool persist = true)
        {
            if (Profile == null) return null;

            var conversation = _workspace.CreateConversation(Profile, title);

            var firstMessage = Profile.Persona != null ? Profile.Persona.FirstMessage : null;
            if (!string.IsNullOrWhiteSpace(firstMessage))
            {
                conversation.Messages.Add(new Message
                {
                    Role = MessageRole.Assistant,
                    Content = firstMessage.Trim(),
                    IsFinal = true
                });
            }

            Conversation = conversation;
            _openedConversationId = conversation.Id;
            ResetPermissionLevel();
            _memoryUsageContextVersion++;
            TurnCounter = 0;
            var usageSlug = Profile.Slug;
            var usageConversationId = conversation.Id;
            var usageVersion = _memoryUsageContextVersion;
            if (Memory != null)
                Memory.UsageReporter = record => RecordEmbedding(usageSlug, usageConversationId, usageVersion, record);
            IsDraft = !persist;
            if (persist) await _workspace.SaveConversationAsync(Profile.Slug, conversation).ConfigureAwait(false);
            return conversation;
        }

        // ═════════════════════════════════════════════════════════════════
        // 发送
        // ═════════════════════════════════════════════════════════════════

        /// <summary>
        /// 发一条消息并跑完整轮。attachments 里的图片会按需读成 base64 交给视觉模型。
        /// </summary>
        public async Task<AgentRunResult> SendAsync(
            string text,
            IList<Attachment> attachments,
            AgentObserver observer,
            CancellationToken ct)
        {
            var result = new AgentRunResult();

            if (Profile == null) return FailLocal(result, "还没有选择档案。");
            if (Conversation == null) return FailLocal(result, "还没有打开会话。");

            // 用量日志的计时起点放在所有前置校验之后：
            // 校验失败的轮次不该被算进"这一轮花了多久"
            var startedAt = _clock.UtcNow;
            var compressed = false;
            var savedTokens = 0;

            var effectiveApi = ModelSelection.Resolve(_workspace.ApiProfiles, Profile, Conversation);
            if (effectiveApi == null) return FailLocal(result, "选中的 Provider 不存在。请重新选择 Provider 与模型。");
            Api = _workspace.ApiProfiles.Find(effectiveApi.Id);
            var apiKey = _workspace.GetApiKey(Api);
            if (Api.RequiresApiKey && string.IsNullOrEmpty(apiKey)) return FailLocal(result, "这个 Provider 还没有填密钥。");
            if (string.IsNullOrWhiteSpace(effectiveApi.Model)) return FailLocal(result, "请先获取模型列表并选择一个模型。");
            if (UsageBudget != null && _workspace.Settings.UsageBudget != null && _workspace.Settings.UsageBudget.Enabled)
            {
                int outputReserve = effectiveApi.MaxOutputTokens > 0 ? effectiveApi.MaxOutputTokens
                    : effectiveApi.ResolveMetadata(effectiveApi.Model).MaxOutputTokens;
                if (outputReserve <= 0) outputReserve = 1024;
                outputReserve = Math.Min(8192, Math.Max(256, outputReserve));
                long estimatedNext = EstimateContextTokens() + TokenEstimator.Estimate(text ?? "") + outputReserve;
                var budget = await UsageBudget.EvaluateAsync(_workspace.Settings.UsageBudget, estimatedNext, ct).ConfigureAwait(false);
                if (budget.BlockWhenExceeded && (budget.IsExceeded || budget.WouldExceed))
                {
                    var failure = FailLocal(result, budget.Message);
                    failure.ErrorCode = "budget_exceeded";
                    return failure;
                }
                if (budget.IsWarning) observer?.Notice?.Invoke(budget.Message);
            }
            _interrupted = false;
            NeedsAttention = false;
            if (attachments != null && effectiveApi.ResolveMetadata(effectiveApi.Model).Vision == false)
                foreach (var attachment in attachments) if (attachment.IsImage) return FailLocal(result, "当前模型不支持图片，请切换到支持图片的模型。");

            // 1) 文本附件的内容拼进用户消息（图片走视觉通道，见 LoadImageAttachmentsAsync）
            var body = new StringBuilder(text ?? string.Empty);
            if (attachments != null)
            {
                foreach (var attachment in attachments)
                {
                    if (!string.Equals(attachment.Kind, "text", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrEmpty(attachment.Path)) continue;

                    try
                    {
                        var content = await _store.ReadTextAsync(attachment.Path).ConfigureAwait(false);
                        if (string.IsNullOrEmpty(content)) continue;

                        body.Append("\n\n【附件：").Append(attachment.Name).Append("】\n");
                        body.Append(TextUtil.Truncate(content, Limits.ReadFileChars));
                    }
                    catch (Exception)
                    {
                        // 附件读不出来就跳过，不打断这一轮
                    }
                }
            }

            // 2) 落用户消息
            var userMessage = new Message
            {
                Role = MessageRole.User,
                Content = body.ToString(),
                Attachments = new List<Attachment>()
            };
            if (attachments != null)
            {
                foreach (var attachment in attachments) userMessage.Attachments.Add(attachment);
            }
            Conversation.Messages.Add(userMessage);
            try
            {
                await _workspace.SaveConversationAsync(Profile.Slug, Conversation, false).ConfigureAwait(false);
            }
            catch
            {
                Conversation.Messages.Remove(userMessage);
                throw;
            }
            IsDraft = false;
            TurnCounter++;
            observer?.MessageAppended?.Invoke(userMessage);

            if (IsUntitled(Conversation.Title))
            {
                Conversation.Title = SuggestTitle(text);
                Conversation.TitleSource = "auto";
            }
            await _workspace.UpdateConversationIndexAsync(Profile.Slug, Conversation).ConfigureAwait(false);
            // 旧建议对应的是上一条回复，发出新消息后就作废
            Conversation.Suggestions = new List<string>();
            Conversation.SuggestionsFor = "";

            // 2) 图片按需装载（不落盘 base64）
            await LoadImageAttachmentsAsync(userMessage, ct).ConfigureAwait(false);

            // 3) 压缩上下文（如果要）
            var systemPromptPreview = BuildSystemPromptPreview();
            int contextLimit = ModelContextLimits.GetEffectiveLimit(effectiveApi.Model, effectiveApi.MaxContextTokens);
            if (Profile.Memory.AutoSummarize &&
                ContextCompressor.ShouldCompact(Conversation,
                    systemPromptPreview,
                    contextLimit))
            {
                observer?.StateChanged?.Invoke(RunState.Thinking, "正在压缩上下文");
                var compact = await CompactAsync(ct).ConfigureAwait(false);
                if (compact.Compacted)
                {
                    compressed = true;
                    savedTokens = Math.Max(0, compact.TokensBefore - compact.TokensAfter);
                    observer?.Notice?.Invoke("已把早前对话压缩成摘要（" + compact.CompressedCount.ToString(CultureInfo.InvariantCulture) + " 条）。");
                }
            }

            // 4) 组上下文（传这一轮的请求副本，别传存储档案 —— 见方法上的说明）
            var promptContext = await BuildPromptContextAsync(userMessage, ct, effectiveApi).ConfigureAwait(false);
            var groupDecision = GroupChat.IsGroup(Conversation)
                ? GroupChat.DecideSpeakers(Conversation, text, CountCompletedAssistantTurns())
                : null;

            var toolContext = BuildToolContext(promptContext, 0);
            toolContext.ReportSearch = RecordSearch;
            promptContext.ActiveSkills = toolContext.ActiveSkills;
            List<ITool> tools;
            var scopedRegistry = BuildScopedRegistry(Conversation, toolContext, out tools);
            foreach (var tool in tools)
                if (!promptContext.ToolNames.Contains(tool.Name)) promptContext.ToolNames.Add(tool.Name);

            var request = new AgentRunRequest
            {
                Profile = Profile,
                Api = effectiveApi,
                ApiKey = apiKey,
                Conversation = Conversation,
                PromptContext = promptContext,
                Tools = toolContext,
                Registry = scopedRegistry,
                AvailableTools = tools,
                Permissions = _workspace.Permissions,
                PermissionLevel = PermissionLevel,
                PermissionScope = PermissionScope,
                Interaction = _interaction,
                Provider = ProviderFactory.Create(effectiveApi, _http, _log),
                Observer = observer,
                SubagentDepth = 0,
                UserInput = text,
                UsageReporter = RecordUsage
            };

            State = RunState.Thinking;
            await _workspace.MarkConversationStateAsync(Profile.Slug, Conversation.Id, NeedsAttention, true, false).ConfigureAwait(false);
            result = await _runner.RunAsync(request, ct).ConfigureAwait(false);
            State = result.Outcome == AgentOutcome.Cancelled || result.Outcome == AgentOutcome.LimitReached ? RunState.Stopped
                  : result.Outcome == AgentOutcome.Failed ? RunState.Failed
                  : RunState.Done;
            _backgroundUsageRecorded = false;
            lock (_usageGate) _backgroundUsage.Clear();

            // 5) 落盘
            // 服务端没报用量时（流式响应很常见）用本地估算兜底，
            // 否则列表上的 token 统计在主路径上永远是 0。
            if (result.Usage.Total == 0 && result.FinalMessage != null && result.TokenEstimate == null)
            {
                EstimateUsage(result);
            }
            foreach (var usage in result.UsageRecords)
            {
                if (usage.Estimated || usage.Total <= 0) continue;
                result.Usage.InputTokens += usage.InputTokens;
                result.Usage.OutputTokens += usage.OutputTokens;
                result.Usage.CachedTokens += usage.CachedTokens;
            }
            var mainUsage = new UsageInfo();
            foreach (var usage in result.UsageRecords)
            {
                if (usage == null || usage.Purpose != "chat") continue;
                mainUsage.InputTokens += usage.InputTokens;
                mainUsage.OutputTokens += usage.OutputTokens;
                mainUsage.CachedTokens += usage.CachedTokens;
                mainUsage.Estimated = mainUsage.Estimated || usage.Estimated;
            }
            result.Usage = mainUsage;
            if (result.TokenEstimate != null && result.TokenEstimate.Estimated)
            {
                result.Usage = result.TokenEstimate.Clone();
                result.UsageRecords.Add(result.TokenEstimate.Clone());
                foreach (var usage in result.UsageRecords)
                {
                    if (usage == null || usage.Purpose != "chat" || usage.Estimated || usage.Total <= 0) continue;
                    result.Usage.InputTokens += usage.InputTokens;
                    result.Usage.OutputTokens += usage.OutputTokens;
                    result.Usage.CachedTokens += usage.CachedTokens;
                }
            }

            Conversation.TotalInputTokens += result.Usage.InputTokens;
            Conversation.TotalOutputTokens += result.Usage.OutputTokens;
            Conversation.LastUsage = result.Usage;
            ApplyGroupSender(result, groupDecision);

            await _workspace.SaveConversationAsync(Profile.Slug, Conversation).ConfigureAwait(false);
            await _workspace.MarkConversationStateAsync(Profile.Slug, Conversation.Id, NeedsAttention, false,
                result.Outcome == AgentOutcome.Failed, _interrupted).ConfigureAwait(false);

            // 5.5) 用量日志。写失败不能影响对话本身，所以 TokenTechLog 内部自己吞异常。
            await RecordTechLogAsync(result, startedAt, effectiveApi, compressed, savedTokens, CancellationToken.None).ConfigureAwait(false);
            if (TechLog != null && result.UsageRecords != null)
            {
                foreach (var usage in result.UsageRecords)
                {
                    if (usage.Purpose != "subagent" || usage.Total <= 0) continue;
                    await TechLog.AppendAsync(ProfileSlug, Conversation.Id, new TechLogEntry
                    {
                        At = startedAt,
                        Turn = TurnCounter,
                        Model = usage.Model,
                        Provider = usage.Provider,
                        Host = usage.Host,
                        InputTokens = usage.InputTokens,
                        OutputTokens = usage.OutputTokens,
                        CachedTokens = usage.CachedTokens,
                        Estimated = usage.Estimated,
                        DurationMs = usage.DurationMs,
                        FirstTokenMs = usage.FirstTokenMs,
                        HttpRequests = usage.HttpRequests,
                        ModelCalls = 1,
                        RequestId = usage.RequestId,
                        Purpose = usage.Purpose,
                        Error = usage.ErrorCode
                    }, CancellationToken.None).ConfigureAwait(false);
                }
            }

            // 6) 记忆抽取（按轮数节流）。先冻结档案、会话、模型与输入快照，
            // 后台请求返回时即使已经切换档案也不会写到当前页面。
            var memorySnapshot = CaptureMemoryExtractionSnapshot();
            if (result.Outcome == AgentOutcome.Completed && memorySnapshot != null && ShouldExtractMemory(memorySnapshot))
                _memoryExtractionTask = ObserveMemoryExtractionAsync(memorySnapshot);

            return result;
        }

        private static AgentRunResult FailLocal(AgentRunResult result, string message)
        {
            result.Outcome = AgentOutcome.Failed;
            result.ErrorCode = "local";
            result.ErrorMessage = message;
            return result;
        }

        /// <summary>
        /// 记一条会话用量。只记元数据，不记提示词正文与密钥 ——
        /// 这份文件是要能直接导出给用户看的。
        /// </summary>
        private async Task RecordTechLogAsync(
            AgentRunResult result,
            DateTimeOffset startedAt,
            ApiProfile api,
            bool compressed,
            int savedTokens,
            CancellationToken ct)
        {
            if (TechLog == null || Conversation == null || Profile == null) return;

            var entry = new TechLogEntry
            {
                At = startedAt,
                Turn = TurnCounter,
                Model = api != null ? api.Model : "",
                Provider = api != null ? api.Provider : "",
                Host = HostOf(api),
                InputTokens = result.Usage != null ? result.Usage.InputTokens : 0,
                OutputTokens = result.Usage != null ? result.Usage.OutputTokens : 0,
                CachedTokens = result.Usage != null ? result.Usage.CachedTokens : 0,
                Estimated = result.Usage != null && result.Usage.Estimated,
                DurationMs = (long)Math.Max(0, (_clock.UtcNow - startedAt).TotalMilliseconds),
                ModelCalls = result.Turns,
                ToolCalls = result.ToolCalls,
                RequestId = "",
                Purpose = "chat",
                Compressed = compressed,
                SavedTokens = savedTokens,
                Error = result.Outcome == AgentOutcome.Failed ? result.ErrorCode : "",
                FirstTokenMs = result.UsageRecords != null ? FirstTokenOf(result.UsageRecords) : 0,
                HttpRequests = result.UsageRecords != null ? HttpRequestsOf(result.UsageRecords) : 0,
                // 有工具时走的是非流式路径（需要完整 tool_calls），没有才流式
                Stream = result.ToolCalls == 0
            };

            try
            {
                await TechLog.AppendAsync(Profile.Slug, Conversation.Id, entry, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Log(LogLevel.Warning, "techlog", "记录用量失败：" + ex.GetType().Name);
            }
        }

        private static long FirstTokenOf(List<UsageInfo> records)
        {
            long total = 0;
            if (records == null) return total;
            foreach (var record in records)
                if (record != null && record.Purpose == "chat" && record.FirstTokenMs > 0) total += record.FirstTokenMs;
            return total;
        }

        private static int HttpRequestsOf(List<UsageInfo> records)
        {
            int total = 0;
            if (records == null) return total;
            foreach (var record in records)
                if (record != null && record.Purpose == "chat") total += record.HttpRequests;
            return total;
        }

        /// <summary>
        /// 只取主机名。完整 URL 可能带 query 里的临时 token，
        /// 而这份日志是要能导出给用户、甚至贴到公开 issue 里的。
        /// </summary>
        private static string HostOf(ApiProfile api)
        {
            if (api == null || string.IsNullOrEmpty(api.Url)) return "";

            try
            {
                var uri = new Uri(api.Url);
                return uri.Host;
            }
            catch (Exception)
            {
                return "";
            }
        }

        /// <summary>
        /// 本地估算用量。刻意偏保守（宁可略高估），并且只覆盖最近的对话窗口，
        /// 因为再早的内容本来就会被压缩掉。估算结果会带 Estimated 标记。
        /// </summary>
        private void EstimateUsage(AgentRunResult result)
        {
            int input = TokenEstimator.Estimate(BuildSystemPromptPreview()) + TokenEstimator.Estimate(Conversation.Summary);

            var messages = Conversation.Messages;
            int start = Math.Max(0, messages.Count - 20);
            for (int i = start; i < messages.Count; i++)
            {
                var message = messages[i];
                if (message == result.FinalMessage) continue;      // 输出的部分单独算
                input += TokenEstimator.EstimateMessage(message.Content, message.Reasoning);
            }

            var final = result.FinalMessage;
            int output = TokenEstimator.EstimateMessage(final.Content, final.Reasoning);

            result.Usage.InputTokens = input;
            result.Usage.OutputTokens = output;
            result.Usage.Estimated = true;
            result.Usage.RequestId = "estimate-" + Guid.NewGuid().ToString("N");
            result.Usage.Purpose = "chat";
            result.TokenEstimate = result.Usage.Clone();

            if (_log != null)
            {
                _log.Log(LogLevel.Info, "usage", "服务端未报用量，已本地估算");
            }
        }

        private static bool IsUntitled(string title)
        {
            return string.IsNullOrWhiteSpace(title) || title == "新对话";
        }

        /// <summary>用第一句用户消息当标题。够用，且不需要额外请求。</summary>
        public static string SuggestTitle(string text)
        {
            var flat = WebText.OneLine(text ?? "", 30);
            if (string.IsNullOrEmpty(flat)) return "新对话";
            return flat;
        }

        // ═════════════════════════════════════════════════════════════════
        // 上下文组装
        // ═════════════════════════════════════════════════════════════════

        public async Task<AssembledPrompt> PreviewPromptAsync(Profile profile, Conversation conversation, CancellationToken ct)
        {
            var preview = new ChatService(_workspace, _store, _log, _clock, _http, _device, _embedder, _interaction, Registry);
            await preview.OpenProfileAsync(profile).ConfigureAwait(false);
            await preview.OpenConversationAsync(conversation ?? _workspace.CreateConversation(profile, "预览")).ConfigureAwait(false);
            // 用会话实际会用的那个请求副本，预览才和真正发出去的一致
            var resolvedApi = ModelSelection.Resolve(_workspace.ApiProfiles, profile, preview.Conversation);
            var context = await preview.BuildPromptContextAsync(null, ct, resolvedApi).ConfigureAwait(false);
            var toolContext = preview.BuildToolContext(context, 0);
            context.ActiveSkills = toolContext.ActiveSkills;
            List<ITool> tools;
            preview.BuildScopedRegistry(preview.Conversation, toolContext, out tools);
            foreach (var tool in tools)
                if (!context.ToolNames.Contains(tool.Name)) context.ToolNames.Add(tool.Name);
            return PromptAssembler.Build(context);
        }

        private int CountCompletedAssistantTurns()
        {
            int count = 0;
            for (int i = 0; i < Conversation.Messages.Count; i++)
                if (Conversation.Messages[i].Role == MessageRole.Assistant && Conversation.Messages[i].IsFinal) count++;
            return count;
        }

        private void ApplyGroupSender(AgentRunResult result, SpeakerDecision decision)
        {
            if (!GroupChat.IsGroup(Conversation) || result == null) return;
            var message = result.FinalMessage;
            if (message == null)
            {
                for (int i = Conversation.Messages.Count - 1; i >= 0; i--)
                {
                    if (Conversation.Messages[i].Role == MessageRole.Assistant && Conversation.Messages[i].IsFinal)
                    {
                        message = Conversation.Messages[i];
                        break;
                    }
                }
            }
            if (message == null) return;
            GroupMember sender = decision != null && decision.Speakers.Count == 1 ? decision.Speakers[0] : null;
            string content = message.Content ?? "";
            var parsed = GroupChat.ParseSpeakerPrefix(Conversation, content);
            if (sender == null && parsed.Member != null)
            {
                sender = parsed.Member;
                content = parsed.Content;
            }
            else if (sender != null && parsed.Member != null && parsed.Member.ProfileId == sender.ProfileId)
            {
                content = parsed.Content;
            }
            if (sender == null) return;
            message.SenderName = GroupChat.SpeakerName(sender, delegate (string id) { return _workspace.FindProfile(id); });
            message.SenderProfileId = sender.ProfileId;
            message.Content = content;
            message.RefreshSearchText();
        }

        private string BuildGroupBlock(string userInput)
        {
            if (!GroupChat.IsGroup(Conversation)) return "";
            var decision = GroupChat.DecideSpeakers(Conversation, userInput, CountCompletedAssistantTurns());
            return GroupChat.BuildGroupPersonaBlock(Conversation,
                delegate (string profileId) { return _workspace.FindProfile(profileId); }, decision.Speakers);
        }

        /// <summary>
        /// 组上下文。resolvedApi 是"这一轮真正要发出去的请求副本"
        /// （ModelSelection.Resolve 的结果：会话级模型覆盖 + 元数据都已套上）。
        /// 必须传它，不能退回 Api —— Api 是存储里的原始 Provider 档案，
        /// 模型名可能不是会话正在用的那个，视觉能力也可能是旧的。
        /// 传错过一次，症状是模型级判定的"支持图片"到不了装配层，图片被静默丢掉。
        /// </summary>
        private async Task<PromptContext> BuildPromptContextAsync(Message userMessage, CancellationToken ct, ApiProfile resolvedApi = null)
        {
            var context = new PromptContext
            {
                Profile = Profile,
                Api = resolvedApi ?? Api,
                Conversation = Conversation,
                Library = _workspace.Library,
                User = _workspace.ResolveUserPersona(Profile),
                ToolsEnabled = ToolRegistry.ResolveToolsEnabled(Profile, Conversation),
                AvailableSkills = _workspace.ResolveSkills(Profile, Conversation),
                GroupBlock = BuildGroupBlock(userMessage != null ? userMessage.Content : ""),
                RegexRules = _workspace.Settings.RegexRules,
                NowLocal = _clock.UtcNow.ToLocalTime(),
                TimeZone = TimeZoneInfo.Local.DisplayName,
                DeviceInfo = _device != null ? _device.DeviceFamily : "",
                Locale = "zh-CN"
            };

            foreach (var tool in Registry.Resolve(Profile, Conversation)) context.ToolNames.Add(tool.Name);

            // 知识库：档案 files 根目录下的文本文件（不递归，跳过二进制与特殊文件）
            context.Knowledge = await LoadKnowledgeAsync(ct).ConfigureAwait(false);

            // 记忆块
            if (Profile.Memory.Enabled && Memory != null)
            {
                var input = userMessage != null ? userMessage.Content : "";
                bool useGlobal = _workspace.Settings.GlobalMemoryEnabled && Profile.Memory.UseGlobal;
                Memory.Configure(Profile.Memory, useGlobal);
                context.MemoryBlock = await Memory
                    .BuildContextBlockAsync(input, Profile.Memory.RagTopK, useGlobal, ct)
                    .ConfigureAwait(false);
                if (Profile.Memory.RecentChatsReference)
                    context.RecentChatsBlock = await BuildRecentChatsBlockAsync(ct).ConfigureAwait(false);
            }

            return context;
        }

        private async Task<string> BuildRecentChatsBlockAsync(CancellationToken ct)
        {
            if (Conversation == null) return "";
            var entries = await _workspace.ListConversationsAsync(ProfileSlug, false).ConfigureAwait(false);
            var sb = new StringBuilder();
            int used = 0;
            foreach (var entry in entries)
            {
                if (entry.Id == Conversation.Id) continue;
                var recent = await _workspace.LoadConversationAsync(ProfileSlug, entry.Id).ConfigureAwait(false);
                if (recent == null) continue;
                string text = !string.IsNullOrWhiteSpace(recent.Summary) ? recent.Summary : LatestAssistantText(recent);
                if (string.IsNullOrWhiteSpace(text)) continue;
                sb.Append("【").Append(entry.Title).Append("】\n")
                    .Append(TextUtil.Truncate(WebText.OneLine(text, 320), 320)).Append('\n');
                if (++used >= 3) break;
            }
            return sb.Length == 0 ? "" : "【近期会话引用】\n" + sb.ToString().Trim();
        }

        private static string LatestAssistantText(Conversation conversation)
        {
            for (int i = conversation.Messages.Count - 1; i >= 0; i--)
            {
                var message = conversation.Messages[i];
                if (message.Role == MessageRole.Assistant && !string.IsNullOrWhiteSpace(message.Content)) return message.Content;
            }
            return "";
        }

        private async Task<List<KnowledgeText>> LoadKnowledgeAsync(CancellationToken ct)
        {
            var result = new List<KnowledgeText>();
            if (string.IsNullOrEmpty(ProfileSlug)) return result;

            IReadOnlyList<string> files;
            try
            {
                files = await _store.ListFilesAsync(WorkspaceLayout.FilesDir(ProfileSlug), false).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return result;
            }

            int used = 0;
            var allowed = new string[] { ".md", ".txt", ".json", ".cs", ".py", ".js", ".ts", ".html", ".csv", ".yaml", ".yml", ".xml" };

            foreach (var file in files)
            {
                if (used >= PromptAssembler.KnowledgeTotalChars) break;
                ct.ThrowIfCancellationRequested();

                var extension = WorkspaceLayout.Extension(file);
                bool ok = false;
                foreach (var candidate in allowed)
                {
                    if (string.Equals(extension, candidate, StringComparison.OrdinalIgnoreCase)) { ok = true; break; }
                }
                if (!ok) continue;

                try
                {
                    var text = await _store.ReadTextAsync(file).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(text)) continue;

                    var body = TextUtil.Truncate(text, PromptAssembler.KnowledgePerFileChars);
                    result.Add(new KnowledgeText { Name = WorkspaceLayout.FileName(file), Content = body });
                    used += body.Length;
                }
                catch (Exception) { }
            }

            return result;
        }

        private ToolContext BuildToolContext(PromptContext promptContext, int depth)
        {
            var context = new ToolContext
            {
                Profile = Profile,
                Api = promptContext != null ? promptContext.Api ?? Api : Api,
                ProfileSlug = ProfileSlug,
                Store = ToolStoreFactory != null ? ToolStoreFactory(Profile) : _store,
                Http = _http,
                Log = _log,
                Clock = _clock,
                Device = _device,
                Embedder = _embedder,
                Search = _workspace.Settings.Search,
                Memory = Memory,
                McpServers = _workspace.ResolveMcp(Profile, Conversation),
                Skills = _workspace.ResolveSkills(Profile, Conversation),

                // 脚本执行：运行时与宿主桥由组合根注入，开关跟着档案走。
                // 工具层还要再查一次 ScriptEnabled —— 两道门都过才真的执行，
                // 因为 Resolve() 只影响工具清单，改档案后清单可能还没刷新。
                ScriptRuntime = ScriptRuntime,
                PythonPackages = new PythonWheelStore(_store),
                ScriptHost = ScriptHost ?? NoScriptHostBridge.Instance,
                Interaction = _interaction,
                ScriptEnabled = Conversation != null && Conversation.ScriptEnabledOverride.HasValue
                    ? Conversation.ScriptEnabledOverride.Value : Profile != null && Profile.Tools.ScriptEnabled
            };

            if (context.McpServers != null)
            {
                foreach (var server in context.McpServers)
                {
                    if (server.Enabled && !context.McpClients.ContainsKey(server.Id))
                        context.McpClients[server.Id] = new McpClient(_http, server);
                }
            }

            var currentContext = context;
            context.RunSubagentAsync = delegate (string task, CancellationToken subCt)
            {
                return RunSubagentAsync(task, depth + 1, promptContext, currentContext, subCt);
            };

            return context;
        }

        private ToolRegistry BuildScopedRegistry(Conversation conversation, ToolContext toolContext, out List<ITool> tools)
        {
            var scoped = Registry.CreateScope();
            tools = Registry.Resolve(Profile, conversation);
            if (Profile == null || !ToolRegistry.ResolveToolsEnabled(Profile, conversation) || toolContext.McpServers == null) return scoped;
            foreach (var server in toolContext.McpServers)
            {
                if (!server.Enabled || server.Tools == null) continue;
                foreach (var toolName in server.Tools)
                {
                    if (string.IsNullOrWhiteSpace(toolName)) continue;
                    if (server.DisabledTools != null && server.DisabledTools.Contains(toolName)) continue;
                    string description;
                    if (server.ToolDescriptions == null || !server.ToolDescriptions.TryGetValue(toolName, out description)) description = "";
                    string schema;
                    if (server.ToolSchemas == null || !server.ToolSchemas.TryGetValue(toolName, out schema)) schema = "{}";
                    var adapter = new McpToolAdapter(server, toolName, description, schema);
                    scoped.Register(adapter);
                    tools.Add(adapter);
                }
            }
            return scoped;
        }

        /// <summary>
        /// 子代理：独立的一条会话，独立的系统提示词，工具集去掉 spawn_subagent 防止无限递归。
        /// </summary>
        private async Task<string> RunSubagentAsync(
            string task, int depth, PromptContext parent, ToolContext parentTools, CancellationToken ct)
        {
            if (depth > Limits.MaxSubagentDepth)
            {
                return "已经到子代理的最大嵌套深度（" + Limits.MaxSubagentDepth.ToString(CultureInfo.InvariantCulture) + "），不能再派了。";
            }

            var childProfile = Profile;
            var api = parent != null ? parent.Api ?? Api : Api;
            if (api == null) return "没有可用的模型。";
            var apiKey = _workspace.GetApiKey(api);
            if (string.IsNullOrEmpty(apiKey)) return "没有可用的密钥。";

            var childConversation = new Conversation { ProfileId = Profile.Id, Title = "子代理" };
            childConversation.Messages.Add(new Message { Role = MessageRole.User, Content = task });

            var childContext = new PromptContext
            {
                Profile = childProfile,
                Api = api,
                Conversation = childConversation,
                Library = _workspace.Library,
                User = parent != null ? parent.User : null,
                ToolsEnabled = ToolRegistry.ResolveToolsEnabled(Profile, Conversation),
                AvailableSkills = _workspace.ResolveSkills(Profile, Conversation),
                GroupBlock = "",
                RegexRules = _workspace.Settings.RegexRules,
                NowLocal = _clock.UtcNow.ToLocalTime(),
                DeviceInfo = parent != null ? parent.DeviceInfo : "",
                Locale = "zh-CN"
            };

            var childToolContext = BuildToolContext(childContext, depth);
            childContext.ActiveSkills = childToolContext.ActiveSkills;
            List<ITool> childTools;
            var childRegistry = BuildScopedRegistry(Conversation, childToolContext, out childTools);
            childTools.RemoveAll(tool => tool.Name == "spawn_subagent");
            childContext.ToolNames.Clear();
            foreach (var tool in childTools) childContext.ToolNames.Add(tool.Name);

            // 子代理保留摘要与最近一小段真实对话，避免只给结论而丢失必要上下文。
            var parentContext = new StringBuilder();
            if (parent != null && parent.Conversation != null)
            {
                if (!string.IsNullOrEmpty(parent.Conversation.Summary))
                    parentContext.Append("【父对话摘要】\n").AppendLine(TextUtil.Truncate(parent.Conversation.Summary, 1200));
                var recent = parent.Conversation.Messages;
                int start = Math.Max(0, recent.Count - 8);
                for (int i = start; i < recent.Count; i++)
                {
                    var message = recent[i];
                    if (message == null || string.IsNullOrWhiteSpace(message.Content) || message.Role == MessageRole.System) continue;
                    parentContext.Append(message.IsUser ? "用户：" : "助手：")
                        .AppendLine(TextUtil.Truncate(message.Content, 500));
                }
            }
            if (parentContext.Length > 0)
                childContext.RecentChatsBlock = "【父对话最近上下文】\n" + TextUtil.Truncate(parentContext.ToString(), 3000);

            var request = new AgentRunRequest
            {
                Profile = childProfile,
                Api = api,
                ApiKey = apiKey,
                Conversation = childConversation,
                PromptContext = childContext,
                Tools = childToolContext,
                Registry = childRegistry,
                AvailableTools = childTools,
                Permissions = _workspace.Permissions,
                PermissionLevel = PermissionLevel,
                PermissionScope = PermissionScope,
                Interaction = _interaction,
                Provider = ProviderFactory.Create(api, _http, _log),
                Observer = null,
                SubagentDepth = depth,
                UserInput = task
            };

            var result = await _runner.RunAsync(request, ct).ConfigureAwait(false);
            if (parentTools != null && result.Usage != null && result.Usage.Total > 0)
                parentTools.ReportSubagentUsage?.Invoke(result.Usage);
            if (parentTools != null && result.UsageRecords != null)
                foreach (var usage in result.UsageRecords)
                    parentTools.ReportUsageRecord?.Invoke(usage);
            if (parentTools != null && result.SearchRecords != null)
                foreach (var record in result.SearchRecords)
                    parentTools.ReportSearch?.Invoke(record);
            if (result.FinalMessage != null && !string.IsNullOrEmpty(result.FinalMessage.Content))
            {
                return result.FinalMessage.Content;
            }
            return string.IsNullOrEmpty(result.ErrorMessage) ? "子代理没有产出结论。" : result.ErrorMessage;
        }

        public int EstimateContextTokens()
        {
            if (Conversation == null || Profile == null) return 0;
            return ContextCompressor.EstimateConversationTokens(Conversation, BuildSystemPromptPreview(),
                Math.Max(0, Conversation.SummarizedUpTo + 1));
        }

        public int GetContextLimit()
        {
            var api = ModelSelection.Resolve(_workspace.ApiProfiles, Profile, Conversation);
            if (api == null) return ModelContextLimits.DefaultLimit;
            return ModelContextLimits.GetEffectiveLimit(api.Model, api.MaxContextTokens);
        }

        private string BuildSystemPromptPreview()
        {
            // 只为了估 token，用最省的方式拼一个近似值
            var builder = new StringBuilder();
            if (Profile.Persona != null)
            {
                builder.Append(Profile.Persona.SystemPrompt);
                builder.Append(Profile.Persona.Description);
                builder.Append(Profile.Persona.Personality);
            }

            return builder.ToString();
        }

        // ═════════════════════════════════════════════════════════════════
        // 压缩与记忆抽取
        // ═════════════════════════════════════════════════════════════════

        public async Task<CompactResult> PreviewCompactAsync(Profile profile, Conversation conversation, CancellationToken ct)
        {
            if (profile == null || conversation == null) return new CompactResult { Reason = "没有会话" };
            var preview = new ChatService(_workspace, _store, _log, _clock, _http, _device, _embedder, _interaction, Registry);
            await preview.OpenProfileAsync(profile).ConfigureAwait(false);
            var copy = JsonBridge.Clone(conversation);
            await preview.OpenConversationAsync(copy).ConfigureAwait(false);
            var effectiveApi = ModelSelection.Resolve(_workspace.ApiProfiles, profile, copy);
            if (effectiveApi == null) return new CompactResult { Reason = "没有配置模型" };
            return await preview.Compressor.CompactAsync(copy, preview.BuildSystemPromptPreview(),
                ModelContextLimits.GetEffectiveLimit(effectiveApi.Model, effectiveApi.MaxContextTokens),
                delegate (string prompt, CancellationToken token) { return preview.CompleteTextAsync(prompt, token); }, ct).ConfigureAwait(false);
        }

        public async Task<CompactResult> CompactAsync(CancellationToken ct)
        {
            if (Conversation == null || Api == null)
            {
                return new CompactResult { Reason = "没有会话或模型" };
            }

            var effectiveApi = ModelSelection.Resolve(_workspace.ApiProfiles, Profile, Conversation);
            if (effectiveApi == null) return new CompactResult { Reason = "选中的 Provider 不存在" };
            var limit = ModelContextLimits.GetEffectiveLimit(effectiveApi.Model, effectiveApi.MaxContextTokens);

            Func<string, CancellationToken, Task<string>> summarizer = delegate (string prompt, CancellationToken innerCt)
            {
                return CompleteTextAsync(prompt, innerCt);
            };

            var result = await Compressor
                .CompactAsync(Conversation, BuildSystemPromptPreview(), limit, summarizer, ct)
                .ConfigureAwait(false);

            if (result.Compacted)
            {
                await _workspace.SaveConversationAsync(ProfileSlug, Conversation).ConfigureAwait(false);
            }
            await FlushBackgroundUsageAsync(CancellationToken.None).ConfigureAwait(false);
            return result;
        }

        // ═════════════════════════════════════════════════════════════════
        // 副手模型：起标题、翻译、回复建议、压缩、记忆整理
        // ═════════════════════════════════════════════════════════════════

        private void RecordSearch(SearchCallRecord record)
        {
            if (record == null || record.Response == null || TechLog == null) return;
            var response = record.Response;
            TechLog.AppendAsync(ProfileSlug, Conversation.Id, new TechLogEntry
            {
                At = response.StartedAtUtc,
                Turn = TurnCounter,
                Model = "",
                Provider = response.Provider,
                InputTokens = 0,
                OutputTokens = 0,
                DurationMs = response.DurationMs,
                ModelCalls = 0,
                ToolCalls = 0,
                RequestId = response.RequestId,
                Purpose = "search",
                Error = record.ErrorCode ?? response.ErrorCode,
                SearchQueries = 1,
                SearchHttpRequests = response.HttpRequests,
                SearchResults = response.Results != null ? response.Results.Count : 0
            }, CancellationToken.None).GetAwaiter().GetResult();
        }

        private void RecordEmbedding(string slug, string conversationId, int contextVersion, EmbeddingCallResult result)
        {
            if (result == null || TechLog == null || contextVersion != _memoryUsageContextVersion) return;
            TechLog.AppendAsync(slug, conversationId, new TechLogEntry
            {
                At = result.StartedAtUtc,
                Turn = TurnCounter,
                Model = result.Model,
                Provider = result.Provider,
                Host = result.Host,
                InputTokens = 0,
                OutputTokens = 0,
                DurationMs = result.DurationMs,
                HttpRequests = result.HttpRequests,
                RequestId = result.RequestId,
                Purpose = "embedding",
                Error = result.ErrorCode ?? "",
                EmbeddingCalls = 1,
                EmbeddingTokens = result.InputTokens
            }, CancellationToken.None).GetAwaiter().GetResult();
        }

        private void RecordUsage(UsageInfo usage)
        {
            if (usage == null || usage.Total <= 0 || TechLog == null) return;
            lock (_usageGate)
            {
                if (_backgroundUsageRecorded) return;
                _backgroundUsage.Add(usage.Clone());
            }
        }

        private async Task FlushBackgroundUsageAsync(CancellationToken ct)
        {
            List<UsageInfo> pending;
            lock (_usageGate)
            {
                if (_backgroundUsageRecorded) return;
                pending = new List<UsageInfo>(_backgroundUsage);
                _backgroundUsage.Clear();
                _backgroundUsageRecorded = true;
            }
            var slug = ProfileSlug;
            var conversationId = Conversation != null ? Conversation.Id : "";
            foreach (var usage in pending)
            {
                if (TechLog == null) continue;
                await TechLog.AppendAsync(slug, conversationId, new TechLogEntry
                {
                    At = _clock.UtcNow,
                    Model = usage.Model,
                    Provider = usage.Provider,
                    Host = usage.Host,
                    InputTokens = usage.InputTokens,
                    OutputTokens = usage.OutputTokens,
                    CachedTokens = usage.CachedTokens,
                    Estimated = usage.Estimated,
                    DurationMs = usage.DurationMs,
                    FirstTokenMs = usage.FirstTokenMs,
                    HttpRequests = usage.HttpRequests,
                    ModelCalls = 1,
                    RequestId = usage.RequestId,
                    Purpose = usage.Purpose
                }, ct).ConfigureAwait(false);
            }
        }

        /// <summary>当前会话该用的副手模型（请求用副本）。没有可用 Provider 时为 null。</summary>
        public ApiProfile ResolveAssistantApi()
        {
            return ModelSelection.ResolveAssistant(_workspace.ApiProfiles, _workspace.Settings.AssistantModel, Profile, Conversation);
        }

        private Task<string> CompleteTextAsync(string prompt, CancellationToken ct)
        {
            return CompleteTextAsync(prompt, 800, ct);
        }

        private Task<string> CompleteTextAsync(string prompt, int maxTokens, CancellationToken ct)
        {
            return CompleteTextAsync(prompt, maxTokens, 0, ct);
        }

        private async Task<string> CompleteTextAsync(string prompt, int maxTokens, double temperature, CancellationToken ct)
        {
            var api = ResolveAssistantApi();
            if (api == null || string.IsNullOrWhiteSpace(api.Model)) return null;
            var apiKey = _workspace.GetApiKey(api);
            if (api.RequiresApiKey && string.IsNullOrEmpty(apiKey)) return null;
            return await CompleteTextAsync(prompt, maxTokens, temperature, api, apiKey, ct).ConfigureAwait(false);
        }

        private async Task<string> CompleteTextAsync(
            string prompt, int maxTokens, double temperature, ApiProfile api, string apiKey, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(prompt) || api == null || string.IsNullOrWhiteSpace(api.Model)) return null;
            if (api.RequiresApiKey && string.IsNullOrEmpty(apiKey)) return null;

            var provider = ProviderFactory.Create(api, _http, _log);
            int outputLimit = api.ResolveMetadata(api.Model).MaxOutputTokens;
            if (outputLimit > 0) maxTokens = Math.Min(maxTokens, outputLimit);
            var request = new ChatRequest
            {
                Api = api,
                ApiKey = apiKey,
                RequestId = "assistant-" + Guid.NewGuid().ToString("N"),
                MaxTokens = maxTokens,
                Temperature = temperature
            };
            request.Turns.Add(ChatTurn.System("你是一个精确的文本处理助手，只输出被要求的内容，不要加解释。"));
            request.Turns.Add(ChatTurn.User(prompt));

            try
            {
                var result = await provider.CompleteAsync(request, ct).ConfigureAwait(false);
                if (result.Usage != null && result.Usage.Total > 0)
                    RecordUsage(new UsageInfo
                    {
                        InputTokens = result.Usage.InputTokens,
                        OutputTokens = result.Usage.OutputTokens,
                        CachedTokens = result.Usage.CachedTokens,
                        Estimated = result.Usage.Estimated,
                        RequestId = request.RequestId,
                        Purpose = "assistant",
                        Model = api.Model,
                        Provider = api.Provider,
                        Host = HostOf(api),
                        DurationMs = result.DurationMs,
                        FirstTokenMs = result.FirstTokenMs,
                        HttpRequests = result.HttpRequests,
                        ErrorCode = result.ErrorCode
                    });
                return result.Ok ? result.Content : null;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (_log != null) _log.Log(LogLevel.Warning, "assistant", "副手请求失败：" + ex.GetType().Name);
                return null;
            }
        }

        /// <summary>
        /// 一轮回复完成后的副手任务：必要时起 AI 标题、生成回复建议，然后落盘。
        /// 不放进 SendAsync：它们要多花一两次请求，不该让"正在生成"多转几秒。
        /// 调用方要保证它和下一次 SendAsync 不并发（两边都会保存同一个会话文件）。
        /// </summary>
        public async Task<FollowUpResult> RunFollowUpsAsync(CancellationToken ct)
        {
            var outcome = new FollowUpResult();
            var conversation = Conversation;
            if (Profile == null || conversation == null || conversation.Messages.Count == 0) return outcome;
            // 用户可能在等待期间切到别的会话；结果仍然属于、也只保存到发起时的那条会话
            var slug = Profile.Slug;
            outcome.ConversationId = conversation.Id;
            var last = conversation.Messages[conversation.Messages.Count - 1];
            if (last.Role != MessageRole.Assistant || string.IsNullOrWhiteSpace(last.Content)) return outcome;

            var settings = _workspace.Settings;
            bool changed = false;

            if (settings.AiTitles && conversation.TitleSource == "auto")
            {
                var title = AssistPrompts.CleanTitle(
                    await CompleteTextAsync(AssistPrompts.BuildTitlePrompt(conversation.Messages), 60, ct).ConfigureAwait(false));
                // 没拿到也要改掉 auto，免得之后每轮都再试一次
                conversation.TitleSource = "ai";
                if (!string.IsNullOrEmpty(title))
                {
                    conversation.Title = title;
                    outcome.Title = title;
                }
                changed = true;
            }

            if (settings.ReplySuggestions)
            {
                var persona = _workspace.ResolveUserPersona(Profile);
                var prompt = AssistPrompts.BuildSuggestionPrompt(conversation.Messages, Profile.Name, persona != null ? persona.Name : "");
                var suggestions = AssistPrompts.ParseSuggestions(await CompleteTextAsync(prompt, 200, 0.7, ct).ConfigureAwait(false));
                if (suggestions.Count > 0)
                {
                    conversation.Suggestions = suggestions;
                    conversation.SuggestionsFor = last.Id;
                    outcome.Suggestions = suggestions;
                    changed = true;
                }
            }

            if (changed)
            {
                await _workspace.SaveConversationAsync(slug, conversation).ConfigureAwait(false);
            }
            await FlushBackgroundUsageAsync(ct).ConfigureAwait(false);
            return outcome;
        }

        private sealed class MemoryExtractionSnapshot
        {
            public string ProfileId;
            public string ProfileSlug;
            public string ConversationId;
            public MemoryService Memory;
            public MemoryOptions Options;
            public string OptionsJson;
            public bool UseGlobal;
            public ApiProfile AssistantApi;
            public string AssistantApiKey;
            public List<Message> Recent;
            public int UserTurns;
            public string PermissionScope;
            public ToolPermissionLevel PermissionLevel;
        }

        private MemoryExtractionSnapshot CaptureMemoryExtractionSnapshot()
        {
            if (Profile == null || Conversation == null || Memory == null || !Profile.Memory.Enabled) return null;
            var assistantApi = ResolveAssistantApi();
            if (assistantApi == null || string.IsNullOrWhiteSpace(assistantApi.Model)) return null;
            var assistantKey = _workspace.GetApiKey(assistantApi);
            if (assistantApi.RequiresApiKey && string.IsNullOrEmpty(assistantKey)) return null;

            var recent = new List<Message>();
            int start = Math.Max(0, Conversation.Messages.Count - 12);
            for (int i = start; i < Conversation.Messages.Count; i++)
            {
                var message = Conversation.Messages[i];
                if (message != null) recent.Add(message.Clone());
            }
            if (recent.Count == 0) return null;

            int userTurns = 0;
            foreach (var message in Conversation.Messages)
                if (message != null && message.Role == MessageRole.User) userTurns++;

            var options = JsonBridge.Clone(Profile.Memory);
            return new MemoryExtractionSnapshot
            {
                ProfileId = Profile.Id,
                ProfileSlug = Profile.Slug,
                ConversationId = Conversation.Id,
                Memory = Memory,
                Options = options,
                OptionsJson = JsonStore.Serialize(options),
                UseGlobal = _workspace.Settings.GlobalMemoryEnabled && Profile.Memory.UseGlobal,
                AssistantApi = assistantApi.Clone(),
                AssistantApiKey = assistantKey,
                Recent = recent,
                UserTurns = userTurns,
                PermissionScope = PermissionScope,
                PermissionLevel = PermissionLevel
            };
        }

        private static bool ShouldExtractMemory(MemoryExtractionSnapshot snapshot)
        {
            if (snapshot == null || !snapshot.Options.Enabled) return false;
            int interval = snapshot.Options.MinMessagesForSummary;
            if (interval <= 0) interval = 10;
            return snapshot.UserTurns > 0 && snapshot.UserTurns % interval == 0;
        }

        /// <summary>
        /// 到点就抽一次记忆。用轮数取模控制频率，避免每轮都花一次副模型调用。
        /// </summary>
        private async Task ObserveMemoryExtractionAsync(MemoryExtractionSnapshot snapshot)
        {
            try { await ExtractMemoryAsync(snapshot, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex)
            {
                if (_log != null) _log.Log(LogLevel.Warning, "memory", "后台记忆抽取失败：" + ex.GetType().Name);
            }
        }

        public async Task<int> MaybeExtractMemoryAsync(CancellationToken ct)
        {
            var snapshot = CaptureMemoryExtractionSnapshot();
            if (!ShouldExtractMemory(snapshot)) return 0;
            return await ExtractMemoryAsync(snapshot, ct).ConfigureAwait(false);
        }

        public async Task<int> ExtractMemoryAsync(CancellationToken ct)
        {
            return await ExtractMemoryAsync(CaptureMemoryExtractionSnapshot(), ct).ConfigureAwait(false);
        }

        private async Task<int> ExtractMemoryAsync(MemoryExtractionSnapshot snapshot, CancellationToken ct)
        {
            if (snapshot == null || snapshot.Memory == null || snapshot.Recent == null || snapshot.Recent.Count == 0) return 0;
            await _memoryExtractionGate.WaitAsync(ct).ConfigureAwait(false);
            try { return await ExtractMemoryCoreAsync(snapshot, ct).ConfigureAwait(false); }
            finally { _memoryExtractionGate.Release(); }
        }

        private async Task<int> ExtractMemoryCoreAsync(MemoryExtractionSnapshot snapshot, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            var prompt = MemoryService.BuildExtractionPrompt(snapshot.Recent, 5);
            var output = await CompleteTextAsync(prompt, 400, 0,
                snapshot.AssistantApi, snapshot.AssistantApiKey, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(output)) return 0;

            var parsed = MemoryService.ParseExtraction(output, snapshot.ConversationId);
            if (parsed.Count == 0) return 0;
            if (!await MemorySnapshotStillCurrentAsync(snapshot, ct).ConfigureAwait(false)) return 0;

            int added = 0;
            foreach (var item in parsed)
            {
                var scope = snapshot.UseGlobal ? MemoryScope.Global : MemoryScope.Profile;
                var stored = snapshot.Memory.Add(item.Text, item.Category, item.Importance,
                    snapshot.ConversationId, scope);
                if (stored != null) added++;
            }

            if (added > 0)
            {
                await snapshot.Memory.SaveAsync().ConfigureAwait(false);
                if (snapshot.UseGlobal) await snapshot.Memory.SaveGlobalAsync().ConfigureAwait(false);
            }
            return added;
        }

        private async Task<bool> MemorySnapshotStillCurrentAsync(MemoryExtractionSnapshot snapshot, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var profile = _workspace.FindProfile(snapshot.ProfileId);
            if (profile == null || !string.Equals(profile.Slug, snapshot.ProfileSlug, StringComparison.Ordinal)) return false;
            if (!profile.Memory.Enabled || !string.Equals(JsonStore.Serialize(profile.Memory), snapshot.OptionsJson, StringComparison.Ordinal))
                return false;
            if (snapshot.UseGlobal != (_workspace.Settings.GlobalMemoryEnabled && profile.Memory.UseGlobal)) return false;
            var conversation = await _workspace.LoadConversationAsync(snapshot.ProfileSlug, snapshot.ConversationId).ConfigureAwait(false);
            return conversation != null && string.Equals(conversation.ProfileId, snapshot.ProfileId, StringComparison.Ordinal);
        }

        // ═════════════════════════════════════════════════════════════════
        // 附件
        // ═════════════════════════════════════════════════════════════════

        /// <summary>把图片附件读成 base64（只读一次，读完缓存在内存里，不落盘）。</summary>
        private async Task LoadImageAttachmentsAsync(Message message, CancellationToken ct)
        {
            if (message == null || message.Attachments == null) return;
            if (_device == null) return;

            foreach (var attachment in message.Attachments)
            {
                if (!attachment.IsImage) continue;
                if (!string.IsNullOrEmpty(attachment.ImageBase64)) continue;
                if (string.IsNullOrEmpty(attachment.Path)) continue;

                try
                {
                    var base64 = await _device.ReadImageAsBase64Async(attachment.Path, ct).ConfigureAwait(false);
                    attachment.ImageBase64 = base64;
                }
                catch (Exception) { }
            }
        }
    }
}
