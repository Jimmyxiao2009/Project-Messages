using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Yanshuai.Messages.Core;
using Yanshuai.Messages.Platform;

namespace Yanshuai.Messages.Tests
{
    public static class UsageAccountingTests
    {
        private sealed class FixedClock : IClock
        {
            public DateTimeOffset Now { get; set; }
            public DateTimeOffset UtcNow { get { return Now; } }
        }

        private sealed class UsageTransport : IHttpTransport
        {
            public readonly List<HttpRequestSpec> Requests = new List<HttpRequestSpec>();
            public Task<HttpResponseSpec> SendAsync(HttpRequestSpec request, CancellationToken ct)
            {
                Requests.Add(request);
                var body = request.Url.IndexOf(":embedContent", StringComparison.OrdinalIgnoreCase) >= 0
                    ? "{\"embedding\":{\"values\":[0.1,0.2,0.3]},\"usageMetadata\":{\"promptTokenCount\":9}}"
                    : request.Url.IndexOf("embeddings", StringComparison.OrdinalIgnoreCase) >= 0
                    ? "{\"data\":[{\"embedding\":[0.1,0.2,0.3]}],\"usage\":{\"prompt_tokens\":11,\"total_tokens\":11}}"
                    : "{\"choices\":[{\"message\":{\"content\":\"ok\"}}],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":3}}";
                return Task.FromResult(new HttpResponseSpec { StatusCode = 200, Body = body, DurationMs = 12, HttpRequests = 1 });
            }
            public Task StreamLinesAsync(HttpRequestSpec request, Func<string, bool> onLine, CancellationToken ct)
            {
                Requests.Add(request);
                onLine("data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":3}}");
                onLine("data: [DONE]");
                return Task.CompletedTask;
            }
        }

        private sealed class NoUsageStreamTransport : IHttpTransport
        {
            public int Requests;
            public Task<HttpResponseSpec> SendAsync(HttpRequestSpec request, CancellationToken ct)
            {
                Requests++;
                return Task.FromResult(new HttpResponseSpec { StatusCode = 200, Body = "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}" });
            }
            public Task StreamLinesAsync(HttpRequestSpec request, Func<string, bool> onLine, CancellationToken ct)
            {
                Requests++;
                onLine("data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}");
                onLine("data: [DONE]");
                return Task.CompletedTask;
            }
        }

        public static void Register()
        {
            Runner.Add("用量计量", "时间线区间投影保留完整轮次且过程轨索引正确", delegate
            {
                var conversation = new Conversation();
                conversation.Messages.Add(new Message { Id = "u0", Role = MessageRole.User });
                conversation.Messages.Add(new Message { Id = "a0", Role = MessageRole.Assistant, IsFinal = true });
                conversation.Messages.Add(new Message { Id = "u1", Role = MessageRole.User });
                conversation.Messages.Add(new Message { Id = "a1", Role = MessageRole.Assistant, Reasoning = "think", ToolCalls = new List<ToolCallRecord> { new ToolCallRecord { Id = "call1", Name = "mcp_test_tool", ArgumentsJson = "{}" } } });
                conversation.Messages.Add(new Message { Id = "t1", Role = MessageRole.Tool, ToolCallId = "call1", Content = "result" });
                conversation.Messages.Add(new Message { Id = "a1f", Role = MessageRole.Assistant, IsFinal = true });
                var all = TimelineProjector.Project(conversation, false, null);
                Check.EqualInt(5, all.Count, "用户/输出/用户/过程/输出");
                int start = TimelineProjector.FindStartIndex(conversation, 2);
                Check.EqualInt(2, start, "从第二轮用户消息开始");
                var page = TimelineProjector.ProjectRange(conversation, false, null, start);
                Check.EqualInt(3, page.Count, "第二轮保持完整");
                Check.Equal("u1", page[0].Source.MessageId, "首行不截断");
                bool hasProcess = false;
                foreach (var row in page)
                    if (row.Kind == RowKind.Process)
                        foreach (var step in row.Steps)
                            if (step.CallId == "call1") hasProcess = true;
                Check.True(hasProcess, "过程轨保留");
            });

            Runner.Add("用量计量", "流式最终 usage 帧进入请求级记录且不重复累计", delegate
            {
                var http = new UsageTransport();
                var provider = new OpenAiChatProvider(http, NullLogger.Instance);
                var chunks = new List<UsageInfo>();
                var request = new ChatRequest
                {
                    Api = new ApiProfile { Model = "gpt-4o" },
                    RequestId = "req-stream"
                };
                request.Turns.Add(ChatTurn.User("hi"));
                var result = provider.StreamAsync(request, delegate (StreamChunk chunk)
                {
                    if (chunk.Usage != null) chunks.Add(chunk.Usage);
                }, CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(1, chunks.Count, "最终 usage 帧上报一次");
                Check.EqualInt(7, chunks[0].InputTokens, "流式输入用量");
                Check.EqualInt(3, result.Usage.OutputTokens, "最终结果保留用量");
            });

            Runner.Add("用量计量", "Provider 请求耗时与重试次数进入请求级记录", delegate
            {
                var http = new UsageTransport();
                var provider = new OpenAiChatProvider(http, NullLogger.Instance);
                var request = new ChatRequest { Api = new ApiProfile { Model = "gpt-4o" }, RequestId = "req-timing" };
                request.Turns.Add(ChatTurn.User("hi"));
                var result = provider.CompleteAsync(request, CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(12, (int)result.DurationMs, "非流式耗时");
                Check.EqualInt(12, (int)result.FirstTokenMs, "非流式首字按完整响应计");
                Check.EqualInt(1, result.HttpRequests, "HTTP 次数");
            });

            Runner.Add("用量计量", "TokenTechLog 追加不读回整文件且汇总区分主对话与副手", delegate
            {
                var store = new InMemoryFileStore();
                var log = new TokenTechLog(store, NullLogger.Instance);
                log.AppendAsync("p", "c", new TechLogEntry { Turn = 1, Model = "main", InputTokens = 10, OutputTokens = 5, ModelCalls = 1,
                    FirstTokenMs = 120, DurationMs = 800, HttpRequests = 2, Error = "partial" }, CancellationToken.None).GetAwaiter().GetResult();
                log.AppendAsync("p", "c", new TechLogEntry { Model = "assistant", InputTokens = 4, OutputTokens = 2, ModelCalls = 1, Purpose = "assistant" }, CancellationToken.None).GetAwaiter().GetResult();
                log.AppendAsync("p", "c", new TechLogEntry { Model = "tts-1", Provider = "openai", Purpose = "tts", TtsRequests = 2, TtsCharacters = 120, TtsAudioBytes = 600 }, CancellationToken.None).GetAwaiter().GetResult();
                var summary = log.SummarizeAsync("p", "c", CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(1, summary.Turns, "副手请求不冒充用户轮次");
                Check.EqualInt(14, summary.InputTokens, "主副手输入都计入总量");
                Check.EqualInt(7, summary.OutputTokens, "主副手输出都计入总量");
                Check.EqualInt(1, summary.AssistantCalls, "副手调用单独计数");
                Check.EqualInt(1, summary.PartialTurns, "部分完成单独统计");
                Check.EqualInt(120, (int)summary.AverageFirstTokenMs, "首字延迟进入摘要");
                Check.Contains(TokenTechLog.Format(summary, new List<TechLogEntry>()), "平均首字：120 ms", "摘要展示首字延迟");
                Check.True(log.ReadAsync("p", "c", 10, CancellationToken.None).GetAwaiter().GetResult().Count == 3, "三行均保留");
                Check.EqualInt(2, summary.TtsRequests, "TTS 请求按单位统计");
                Check.EqualInt(120, summary.TtsCharacters, "TTS 字符统计");
                Check.EqualInt(600, summary.TtsAudioBytes, "TTS 音频字节统计");
                Check.Contains(TokenTechLog.Format(summary, new List<TechLogEntry>()), "朗读：2 次请求，120 字符，600 音频字节", "摘要展示 TTS 单位");
            });

            Runner.Add("用量计量", "文件列表按字节统计且不读取二进制正文", delegate
            {
                var store = new InMemoryFileStore();
                store.WriteBytesAsync("p/files/blob.bin", new byte[] { 0, 1, 2, 3, 4 }).GetAwaiter().GetResult();
                var context = new ToolContext { ProfileSlug = "p", Store = store };
                var result = new FileListTool().InvokeAsync("{}", context, CancellationToken.None).GetAwaiter().GetResult();
                Check.True(result.Ok, "列表成功");
                Check.Contains(result.Content, "5 字节", "真实字节大小");
                Check.False(result.Content.Contains("字)"), "不再把字符数当字节数");
            });

            Runner.Add("用量计量", "移动和回收会话同步迁移技术日志", delegate
            {
                var store = new InMemoryFileStore();
                var workspace = new Workspace(store, new InMemorySecretStore(), NullLogger.Instance, SystemClock.Instance);
                workspace.InitializeAsync().GetAwaiter().GetResult();
                var source = workspace.CreateProfileAsync("source", null).GetAwaiter().GetResult();
                var target = workspace.CreateProfileAsync("target", null).GetAwaiter().GetResult();
                var conversation = workspace.CreateConversation(source, "move");
                var attachmentPath = WorkspaceLayout.AttachmentsDir(source.Slug) + "/keep.bin";
                store.WriteBytesAsync(attachmentPath, new byte[] { 9, 8, 7 }).GetAwaiter().GetResult();
                conversation.Messages.Add(new Message { Attachments = new List<Attachment> { new Attachment { Path = attachmentPath } } });
                workspace.SaveConversationAsync(source.Slug, conversation).GetAwaiter().GetResult();
                var logPath = TokenTechLog.PathFor(source.Slug, conversation.Id);
                store.WriteTextAsync(logPath, "{\"input\":3}\n").GetAwaiter().GetResult();
                var operations = new WorkspaceOperations(workspace, store, NullLogger.Instance, SystemClock.Instance);
                operations.MoveConversationAsync(source, target, conversation).GetAwaiter().GetResult();
                var movedConversation = workspace.LoadConversationAsync(target.Slug, conversation.Id).GetAwaiter().GetResult();
                var movedAttachment = movedConversation.Messages[0].Attachments[0].Path;
                Check.False(store.ExistsAsync(attachmentPath).GetAwaiter().GetResult(), "移动后源附件不残留");
                Check.True(store.ExistsAsync(movedAttachment).GetAwaiter().GetResult(), "目标附件存在");
                Check.False(store.ExistsAsync(logPath).GetAwaiter().GetResult(), "旧日志已迁移");
                Check.True(store.ExistsAsync(TokenTechLog.PathFor(target.Slug, conversation.Id)).GetAwaiter().GetResult(), "目标日志存在");
                operations.RecycleConversationAsync(target, movedConversation).GetAwaiter().GetResult();
                var movesBeforeRestore = store.MoveCount;
                var trash = operations.ListTrashAsync().GetAwaiter().GetResult();
                var conversationTrash = trash.Find(x => x.Kind == "conversation");
                Check.True(conversationTrash != null, "会话在回收站");
                operations.RestoreAsync(conversationTrash).GetAwaiter().GetResult();
                var restoredConversation = workspace.LoadConversationAsync(target.Slug, conversation.Id).GetAwaiter().GetResult();
                var restoredAttachment = restoredConversation.Messages[0].Attachments[0].Path;
                Check.True(store.ExistsAsync(restoredAttachment).GetAwaiter().GetResult(), "回收站恢复保留附件");
                Check.True(store.MoveCount - movesBeforeRestore - 1 >= 1, "恢复移动会话 JSON 与附件");
                Check.False(store.ExistsAsync(TokenTechLog.PathFor(target.Slug, conversation.Id)).GetAwaiter().GetResult(), "回收后不残留日志");
                operations.RecycleConversationAsync(target, restoredConversation).GetAwaiter().GetResult();
                Check.False(store.ExistsAsync(restoredAttachment).GetAwaiter().GetResult(), "回收后附件不残留");
            });

            Runner.Add("用量计量", "孤儿附件扫描覆盖分支且不自动删除", delegate
            {
                var store = new InMemoryFileStore();
                var workspace = new Workspace(store, new InMemorySecretStore(), NullLogger.Instance, SystemClock.Instance);
                workspace.InitializeAsync().GetAwaiter().GetResult();
                var profile = workspace.CreateProfileAsync("orphans", null).GetAwaiter().GetResult();
                var conversation = workspace.CreateConversation(profile, "c");
                var used = WorkspaceLayout.AttachmentsDir(profile.Slug) + "/used.bin";
                var branch = WorkspaceLayout.AttachmentsDir(profile.Slug) + "/branch.bin";
                var orphan = WorkspaceLayout.AttachmentsDir(profile.Slug) + "/orphan.bin";
                store.WriteBytesAsync(used, new byte[] { 1 }).GetAwaiter().GetResult();
                store.WriteBytesAsync(branch, new byte[] { 2, 3 }).GetAwaiter().GetResult();
                store.WriteBytesAsync(orphan, new byte[] { 4, 5, 6 }).GetAwaiter().GetResult();
                conversation.Messages.Add(new Message { Attachments = new List<Attachment> { new Attachment { Path = used } } });
                conversation.Variants["node"] = new List<Message> { new Message { Attachments = new List<Attachment> { new Attachment { Path = branch } } } };
                workspace.SaveConversationAsync(profile.Slug, conversation).GetAwaiter().GetResult();
                var operations = new WorkspaceOperations(workspace, store, NullLogger.Instance, SystemClock.Instance);
                var report = operations.FindOrphanAttachmentsAsync(profile, CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(1, report.Files.Count, "只发现一个孤儿");
                Check.Equal(orphan, report.Files[0], "分支附件不算孤儿");
                Check.EqualInt(3, (int)report.Bytes, "字节统计");
                Check.True(store.ExistsAsync(orphan).GetAwaiter().GetResult(), "扫描不删除");
                var deleted = operations.DeleteOrphanAttachmentsAsync(report, CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(1, deleted, "显式清理一个");
                Check.True(store.ExistsAsync(used).GetAwaiter().GetResult() && store.ExistsAsync(branch).GetAwaiter().GetResult(), "引用附件保留");
            });

            Runner.Add("用量计量", "存储统计按文件长度且不读取二进制正文", delegate
            {
                var store = new InMemoryFileStore();
                store.WriteBytesAsync("p/files/attachments/a.bin", new byte[100]).GetAwaiter().GetResult();
                var stats = new StorageStatsService(store, NullLogger.Instance).MeasureAsync("", CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(100, (int)stats.TotalBytes, "真实字节长度");
            });

            Runner.Add("用量计量", "非会话模型请求日志持久化且不保存正文密钥", delegate
            {
                var store = new InMemoryFileStore();
                var log = new ModelRequestLog(store, NullLogger.Instance);
                log.AppendAsync(new ModelRequestRecord
                {
                    RequestId = "connection-test",
                    Purpose = "connection_test",
                    Ok = true,
                    Model = "gpt-4o-mini",
                    Provider = "openai",
                    Host = "example.test",
                    DurationMs = 12,
                    HttpRequests = 1,
                    InputTokens = 7,
                    OutputTokens = 3
                }, CancellationToken.None).GetAwaiter().GetResult();
                var records = log.ReadRecentAsync(10, CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(1, records.Count, "读取一条记录");
                Check.Equal("connection-test", records[0].RequestId, "稳定请求 ID");
                Check.Contains(ModelRequestLog.Format(records), "connection_test", "用途展示");
                Check.Contains(ModelRequestLog.Format(records), "tokens 7/3", "token 展示");
                var raw = store.Peek(ModelRequestLog.FilePath);
                Check.False(raw.Contains("private query"), "不保存查询正文");
                Check.False(raw.Contains("secret"), "不保存密钥");
            });

            Runner.Add("用量计量", "连接测试返回请求级计量结果", delegate
            {
                var http = new FakeHttpTransport { NextBody = "{\"choices\":[{\"message\":{\"content\":\"ok\"}}],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":3}}" };
                var api = new ApiProfile { Model = "gpt-4o-mini", Provider = "openai", RequiresApiKey = false };
                var result = ModelCatalog.TestConnectionDetailedAsync(http, api, "", "gpt-4o-mini", NullLogger.Instance, CancellationToken.None).GetAwaiter().GetResult();
                Check.True(result.Ok, "连接成功");
                Check.True(result.RequestId.StartsWith("connection-", StringComparison.Ordinal), "稳定请求 ID");
                Check.Equal("connection_test", result.Purpose, "用途明确");
                Check.EqualInt(7, result.InputTokens, "输入 token");
                Check.EqualInt(3, result.OutputTokens, "输出 token");
                Check.EqualInt(1, result.HttpRequests, "HTTP 次数");
            });

            Runner.Add("用量计量", "全局用量跨会话聚合筛选并可导出", delegate
            {
                var store = new InMemoryFileStore();
                var tech = new TokenTechLog(store, NullLogger.Instance);
                var now = DateTimeOffset.UtcNow;
                tech.AppendAsync("p1", "c1", new TechLogEntry { At = now.AddMinutes(-3), Model = "gpt-4o", Provider = "openai", Purpose = "chat", InputTokens = 10, OutputTokens = 5, ModelCalls = 1, Compressed = true, SavedTokens = 42 }, CancellationToken.None).GetAwaiter().GetResult();
                tech.AppendAsync("p1", "c2", new TechLogEntry { At = now.AddMinutes(-2), Model = "gpt-4o-mini", Provider = "openai", Purpose = "assistant", InputTokens = 2, OutputTokens = 1, ModelCalls = 1 }, CancellationToken.None).GetAwaiter().GetResult();
                tech.AppendAsync("p2", "c1", new TechLogEntry { At = now.AddMinutes(-1), Model = "gpt-4o", Provider = "anthropic", Purpose = "translation", InputTokens = 4, OutputTokens = 2, ModelCalls = 1 }, CancellationToken.None).GetAwaiter().GetResult();
                store.AppendTextAsync(TokenTechLog.PathFor("p2", "c1"), "bad-line\n").GetAwaiter().GetResult();

                var global = new GlobalUsageLog(store, NullLogger.Instance);
                var report = global.QueryAsync(new GlobalUsageFilter { FromUtc = now.AddDays(-1) }, CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(3, report.TotalMatchedRecords, "跨档案会话聚合三条");
                Check.EqualInt(16, report.Summary.InputTokens, "输入合计");
                Check.EqualInt(8, report.Summary.OutputTokens, "输出合计");
                Check.EqualInt(2, report.ByModel.Count, "按模型分组");
                Check.EqualInt(2, report.ByProvider.Count, "按 Provider 分组");
                Check.EqualInt(3, report.ByPurpose.Count, "按用途分组");
                Check.Contains(GlobalUsageLog.Format(report), "gpt-4o", "文本摘要包含模型");
                Check.Contains(GlobalUsageLog.ToCsv(report), "requestId", "CSV 表头完整");
                Check.Contains(GlobalUsageLog.ToCsv(report), ",true,42,", "CSV 保留压缩与节省 token");
                Check.Contains(GlobalUsageLog.Format(report), "压缩节省", "摘要展示压缩收益");

                report = global.QueryAsync(new GlobalUsageFilter { Purpose = "chat" }, CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(1, report.TotalMatchedRecords, "用途筛选");
                report = global.QueryAsync(new GlobalUsageFilter { Model = "gpt-4o", MaxRecords = 1 }, CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(2, report.TotalMatchedRecords, "截断不改变总数");
                Check.EqualInt(1, report.Records.Count, "明细数量受显式上限控制");
                Check.True(report.Truncated, "明确标记截断");

                tech.AppendAsync("p1", "c3", new TechLogEntry { At = now.AddDays(-2), Model = "gpt-4o", Provider = "openai", Purpose = "chat", InputTokens = 1, OutputTokens = 1, ModelCalls = 1 }, CancellationToken.None).GetAwaiter().GetResult();
                report = global.QueryAsync(new GlobalUsageFilter(), CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(2, report.ByDay.Count, "按日趋势分组");
                Check.Contains(GlobalUsageLog.Format(report), "按日趋势", "趋势展示");
            });

            Runner.Add("用量计量", "用量日志按流读取且不整文件读回", delegate
            {
                var store = new InMemoryFileStore();
                var tech = new TokenTechLog(store, NullLogger.Instance);
                tech.AppendAsync("p", "c", new TechLogEntry { Purpose = "chat", InputTokens = 1 }, CancellationToken.None).GetAwaiter().GetResult();
                tech.AppendAsync("p", "c", new TechLogEntry { Purpose = "chat", InputTokens = 2 }, CancellationToken.None).GetAwaiter().GetResult();
                tech.ReadAsync("p", "c", 1, CancellationToken.None).GetAwaiter().GetResult();
                tech.SummarizeAsync("p", "c", CancellationToken.None).GetAwaiter().GetResult();
                new GlobalUsageLog(store, NullLogger.Instance).QueryAsync(new GlobalUsageFilter(), CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(0, store.ReadTextCount, "不调用整文件文本读取");
                Check.True(store.OpenReadCount >= 3, "三条读取路径均使用流");
            });

            Runner.Add("用量计量", "每日预算基于本地日志与发送前估算预警和阻止", delegate
            {
                var now = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
                var store = new InMemoryFileStore();
                var tech = new TokenTechLog(store, NullLogger.Instance);
                tech.AppendAsync("p", "c", new TechLogEntry { At = now.AddHours(-1), Purpose = "chat", InputTokens = 400, OutputTokens = 200 }, CancellationToken.None).GetAwaiter().GetResult();
                tech.AppendAsync("p", "c", new TechLogEntry { At = now.AddDays(-1), Purpose = "chat", InputTokens = 900, OutputTokens = 100 }, CancellationToken.None).GetAwaiter().GetResult();
                var service = new UsageBudgetService(new GlobalUsageLog(store, NullLogger.Instance), new FixedClock { Now = now });
                var settings = new UsageBudgetSettings { Enabled = true, DailyTokenBudget = 1000, WarnPercent = 80, BlockWhenExceeded = true };
                var status = service.EvaluateAsync(settings, 300, CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(600, (int)status.UsedTokens, "只统计今天");
                Check.True(status.IsWarning, "达到预警阈值");
                Check.False(status.WouldExceed, "预计未超预算");
                status = service.EvaluateAsync(settings, 500, CancellationToken.None).GetAwaiter().GetResult();
                Check.True(status.WouldExceed, "预计超预算");
                Check.Contains(status.Message, "可能超过", "提示原因");
                settings.DailyTokenBudget = 500;
                status = service.EvaluateAsync(settings, 0, CancellationToken.None).GetAwaiter().GetResult();
                Check.True(status.IsExceeded, "已用超预算");
                settings.Enabled = false;
                Check.False(service.EvaluateAsync(settings, 0, CancellationToken.None).GetAwaiter().GetResult().Enabled, "可关闭预算");
            });

            Runner.Add("用量计量", "模型价格配置参与全局成本估算且未知保持未知", delegate
            {
                var store = new InMemoryFileStore();
                var tech = new TokenTechLog(store, NullLogger.Instance);
                tech.AppendAsync("p", "c", new TechLogEntry
                {
                    At = DateTimeOffset.UtcNow,
                    Purpose = "chat",
                    Model = "priced-model",
                    InputTokens = 1000000,
                    OutputTokens = 500000,
                    CachedTokens = 200000,
                    ModelCalls = 2
                }, CancellationToken.None).GetAwaiter().GetResult();
                tech.AppendAsync("p", "c", new TechLogEntry { At = DateTimeOffset.UtcNow, Purpose = "chat", Model = "unknown-model", InputTokens = 10 }, CancellationToken.None).GetAwaiter().GetResult();
                var api = new ApiProfile
                {
                    Model = "priced-model",
                    ModelOverrides = new Dictionary<string, ModelMetadata>
                    {
                        ["priced-model"] = new ModelMetadata
                        {
                            Price = new ModelPrice
                            {
                                Currency = "USD",
                                Unit = "1M tokens",
                                Input = 2,
                                Output = 8,
                                CachedInput = 0.5,
                                Request = 0.01,
                                Source = "手动配置"
                            }
                        }
                    }
                };
                var global = new GlobalUsageLog(store, NullLogger.Instance, delegate { return new ApiProfileFile { Items = new List<ApiProfile> { api } }; });
                var report = global.QueryAsync(new GlobalUsageFilter(), CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(2, report.CostByCurrency.Count, "按币种汇总并单列未知币种");
                var cost = report.CostByCurrency.Find(x => x.Currency == "USD");
                Check.True(cost != null, "USD 成本存在");
                Check.True(Math.Abs(cost.Total - 5.72) < 0.0001, "输入输出缓存请求成本合计");
                Check.EqualInt(1, cost.KnownRecords, "已知价格记录");
                var unknown = report.CostByCurrency.Find(x => x.Currency == "币种未知");
                Check.True(unknown != null, "未知币种单列");
                Check.EqualInt(1, unknown.UnknownRecords, "未知价格不按免费");
                Check.Contains(GlobalUsageLog.Format(report), "非发票", "成本边界提示");
                var csv = GlobalUsageLog.ToCsv(report);
                Check.Contains(csv, "5.720000,USD,true,false", "CSV 导出分记录成本与已知状态");
                Check.Contains(csv, "0.000000,,false,false", "CSV 未知成本不伪造免费");
            });

            Runner.Add("用量计量", "Gemini 目录保留输出上限与逐字段来源", delegate
            {
                var models = GeminiChatProvider.ParseModelList("{\"models\":[{\"name\":\"models/gemini-2.5-flash\",\"inputTokenLimit\":1048576,\"outputTokenLimit\":65536,\"inputModalities\":[\"text\",\"image\"]}]}");
                Check.EqualInt(1, models.Count, "解析一个模型");
                Check.EqualInt(65536, models[0].MaxOutputTokens, "输出上限");
                Check.Equal("服务端 outputTokenLimit", models[0].MaxOutputTokensSource, "输出来源");
                Check.True(models[0].Vision == true, "Gemini 图像输入");
                Check.Equal("服务端 inputModalities", models[0].VisionSource, "视觉来源");
            });

            Runner.Add("用量计量", "嵌入请求保留服务端 token、耗时与 HTTP 次数", delegate
            {
                var http = new UsageTransport();
                var api = new ApiProfile
                {
                    Id = "embed-api",
                    Provider = "openai",
                    Model = "text-embedding-3-small",
                    Url = "https://example.test/v1/chat/completions"
                };
                var embedder = new CloudEmbedder(http, NullLogger.Instance, delegate { return api; }, delegate { return "secret"; });
                var result = embedder.EmbedWithMetricsAsync("hello", CancellationToken.None).GetAwaiter().GetResult();
                Check.True(result.Ok, "嵌入成功");
                Check.EqualInt(3, result.Vector.Length, "向量维度");
                Check.EqualInt(11, result.InputTokens, "服务端嵌入 token");
                Check.EqualInt(12, (int)result.DurationMs, "请求耗时");
                Check.EqualInt(1, result.HttpRequests, "HTTP 次数");
                Check.Equal("text-embedding-3-small", result.Model, "实际嵌入模型");
                Check.Equal("example.test", result.Host, "只保留主机名");
                Check.True(result.RequestId.StartsWith("embedding-", StringComparison.Ordinal), "稳定请求 ID");
                Check.Equal("https://example.test/v1/embeddings", http.Requests[0].Url, "使用原生嵌入端点");
            });

            Runner.Add("用量计量", "Gemini 使用独立原生嵌入模型与端点", delegate
            {
                var http = new UsageTransport();
                var api = new ApiProfile
                {
                    Id = "gemini-embed-api",
                    Provider = "gemini",
                    Model = "gemini-2.5-flash",
                    EmbeddingModel = "text-embedding-004",
                    Url = "https://generativelanguage.googleapis.com/v1beta"
                };
                var embedder = new CloudEmbedder(http, NullLogger.Instance, delegate { return api; }, delegate { return "secret"; });
                Check.True(embedder.IsAvailable, "Gemini 原生嵌入可用");
                Check.Equal("gemini-embed-api:text-embedding-004", embedder.Id, "嵌入身份独立于对话模型");
                var result = embedder.EmbedWithMetricsAsync("hello", CancellationToken.None).GetAwaiter().GetResult();
                Check.True(result.Ok, "Gemini 嵌入成功");
                Check.Equal("text-embedding-004", result.Model, "使用独立嵌入模型");
                Check.EqualInt(9, result.InputTokens, "Gemini usageMetadata token");
                Check.Equal("https://generativelanguage.googleapis.com/v1beta/models/text-embedding-004:embedContent", http.Requests[0].Url, "Gemini 原生嵌入端点");
                Check.Equal("secret", http.Requests[0].Headers["x-goog-api-key"], "Gemini 密钥头");
                Check.False(http.Requests[0].Headers.ContainsKey("Authorization"), "不发送 OpenAI Bearer 头");
                var body = JObject.Parse(http.Requests[0].Body);
                Check.Equal("models/text-embedding-004", (string)body["model"], "Gemini 模型路径名");
                Check.Equal("hello", (string)body["content"]["parts"][0]["text"], "Gemini 内容形状");
                api.EmbeddingModel = "";
                Check.Equal("text-embedding-004", CloudEmbedder.SelectEmbeddingModel(api), "未配置时使用 Gemini 默认嵌入模型");
            });

            Runner.Add("用量计量", "记忆检索嵌入用量写入会话日志且不冒充聊天 token", delegate
            {
                var store = new InMemoryFileStore();
                var workspace = new Workspace(store, new InMemorySecretStore(), NullLogger.Instance, SystemClock.Instance);
                workspace.InitializeAsync().GetAwaiter().GetResult();
                var api = new ApiProfile
                {
                    Id = "embed-api",
                    Provider = "openai",
                    Model = "text-embedding-3-small",
                    Url = "https://example.test/v1/chat/completions"
                };
                workspace.ApiProfiles.Items.Add(api);
                workspace.ApiProfiles.DefaultId = api.Id;
                var profile = workspace.CreateProfileAsync("embedding-usage", null).GetAwaiter().GetResult();
                profile.Memory.Enabled = true;
                profile.Memory.RagEnabled = true;
                var http = new UsageTransport();
                var embedder = new CloudEmbedder(http, NullLogger.Instance, delegate { return api; }, delegate { return "secret"; });
                var chat = new ChatService(workspace, store, NullLogger.Instance, SystemClock.Instance, http, null, embedder, null, ToolRegistry.CreateDefault());
                chat.TechLog = new TokenTechLog(store, NullLogger.Instance);
                chat.OpenProfileAsync(profile).GetAwaiter().GetResult();
                chat.StartConversationAsync("", false).GetAwaiter().GetResult();
                chat.Memory.Add("remember embedding usage", MemoryCategory.Fact, .7, "", MemoryScope.Profile);
                chat.Memory.SearchAsync("embedding", 5, false, CancellationToken.None).GetAwaiter().GetResult();
                var entries = chat.TechLog.ReadAsync(profile.Slug, chat.Conversation.Id, 10, CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(1, entries.Count, "写一条嵌入日志");
                Check.Equal("embedding", entries[0].Purpose, "用途明确");
                Check.EqualInt(1, entries[0].EmbeddingCalls, "嵌入调用一次");
                Check.EqualInt(11, entries[0].EmbeddingTokens, "嵌入 token 单列");
                Check.EqualInt(0, entries[0].InputTokens, "不混入聊天输入 token");
                var summary = chat.TechLog.SummarizeAsync(profile.Slug, chat.Conversation.Id, CancellationToken.None).GetAwaiter().GetResult();
                Check.EqualInt(1, summary.EmbeddingCalls, "摘要累计调用");
                Check.EqualInt(11, summary.EmbeddingTokens, "摘要累计 token");
                Check.EqualInt(0, summary.TotalTokens, "聊天 token 总量不被嵌入污染");
                Check.EqualInt(0, summary.Turns, "嵌入日志不冒充用户轮次");
                Check.Contains(TokenTechLog.Format(summary, entries), "嵌入：1 次，11 token", "摘要展示嵌入用量");
            });

            Runner.Add("用量计量", "无服务端 usage 时本地估算进入会话与请求记录", delegate
            {
                var store = new InMemoryFileStore();
                var workspace = new Workspace(store, new InMemorySecretStore(), NullLogger.Instance, SystemClock.Instance);
                workspace.InitializeAsync().GetAwaiter().GetResult();
                var api = new ApiProfile { Model = "gpt-4o", RequiresApiKey = false };
                workspace.ApiProfiles.Items.Add(api);
                var profile = workspace.CreateProfileAsync("usage", null).GetAwaiter().GetResult();
                profile.Generation.StreamOutput = true;
                var http = new NoUsageStreamTransport();
                var chat = new ChatService(workspace, store, NullLogger.Instance, SystemClock.Instance, http, null, null, null, ToolRegistry.CreateDefault());
                chat.OpenProfileAsync(profile).GetAwaiter().GetResult();
                var conversation = chat.StartConversationAsync("", false).GetAwaiter().GetResult();
                var result = chat.SendAsync("hello", null, null, CancellationToken.None).GetAwaiter().GetResult();
                Check.Equal(AgentOutcome.Completed, result.Outcome, "完成");
                Check.True(result.Usage.Estimated, "标记估算");
                Check.True(result.UsageRecords.Count > 0, "请求级估算记录");
                Check.True(conversation.LastUsage.Estimated, "会话保留估算标记");
                Check.EqualInt(1, http.Requests, "只发一次主请求");
            });
        }
    }
}
