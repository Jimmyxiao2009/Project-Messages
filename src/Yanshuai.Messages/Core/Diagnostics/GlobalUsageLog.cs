using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Yanshuai.Messages.Core
{
    public sealed class GlobalUsageFilter
    {
        public DateTimeOffset? FromUtc { get; set; }
        public DateTimeOffset? ToUtc { get; set; }
        public string Model { get; set; } = "";
        public string Provider { get; set; } = "";
        public string Purpose { get; set; } = "";
        public string ProfileSlug { get; set; } = "";
        /// <summary>0 表示不限；UI 明确显示截断数量。</summary>
        public int MaxRecords { get; set; }
    }

    public sealed class GlobalUsageRecord
    {
        public string ProfileSlug { get; set; } = "";
        public string ConversationId { get; set; } = "";
        public TechLogEntry Entry { get; set; }
        public ModelCostEstimate Cost { get; set; }
    }

    public sealed class GlobalUsageGroup
    {
        public string Key { get; set; } = "";
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public long CachedTokens { get; set; }
        public long TotalTokens { get { return InputTokens + OutputTokens; } }
        public int ModelCalls { get; set; }
        public int ToolCalls { get; set; }
        public int SearchQueries { get; set; }
        public int EmbeddingCalls { get; set; }
        public int EmbeddingTokens { get; set; }
        public int TtsRequests { get; set; }
        public int EstimatedRecords { get; set; }
        public int FailedRecords { get; set; }
        public long DurationMs { get; set; }
    }

    public sealed class CurrencyUsageCost
    {
        public string Currency { get; set; } = "";
        public double Total { get; set; }
        public int KnownRecords { get; set; }
        public int PartialRecords { get; set; }
        public int UnknownRecords { get; set; }
    }

    public sealed class GlobalUsageReport
    {
        public TechLogSummary Summary { get; set; } = new TechLogSummary();
        public List<GlobalUsageRecord> Records { get; set; } = new List<GlobalUsageRecord>();
        public List<GlobalUsageGroup> ByModel { get; set; } = new List<GlobalUsageGroup>();
        public List<GlobalUsageGroup> ByProvider { get; set; } = new List<GlobalUsageGroup>();
        public List<GlobalUsageGroup> ByPurpose { get; set; } = new List<GlobalUsageGroup>();
        public List<GlobalUsageGroup> ByDay { get; set; } = new List<GlobalUsageGroup>();
        public List<CurrencyUsageCost> CostByCurrency { get; set; } = new List<CurrencyUsageCost>();
        public int ScannedFiles { get; set; }
        public int SkippedFiles { get; set; }
        public bool Truncated { get; set; }
        public int TotalMatchedRecords { get; set; }
    }

    /// <summary>跨会话读取技术日志并聚合；一次只读一个文件，不把全部正文同时载入内存。</summary>
    public sealed class GlobalUsageLog
    {
        private readonly IFileStore _store;
        private readonly ILogger _log;
        private readonly Func<ApiProfileFile> _profiles;

        public GlobalUsageLog(IFileStore store, ILogger log, Func<ApiProfileFile> profiles = null)
        {
            _store = store;
            _log = log ?? NullLogger.Instance;
            _profiles = profiles;
        }

        public async Task<GlobalUsageReport> QueryAsync(GlobalUsageFilter filter, CancellationToken ct)
        {
            filter = filter ?? new GlobalUsageFilter();
            var report = new GlobalUsageReport();
            if (_store == null) return report;
            var priceMap = new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase);
            var ambiguousPrices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var apiFile = _profiles != null ? _profiles() : await JsonStore.TryReadAsync<ApiProfileFile>(_store, WorkspaceLayout.SharedApiProfiles, _log).ConfigureAwait(false);
            BuildPriceMap(apiFile, priceMap, ambiguousPrices);
            var costs = new Dictionary<string, CurrencyUsageCost>(StringComparer.OrdinalIgnoreCase);
            var files = await _store.ListFilesAsync("", true).ConfigureAwait(false);
            var modelGroups = new Dictionary<string, GlobalUsageGroup>(StringComparer.OrdinalIgnoreCase);
            var providerGroups = new Dictionary<string, GlobalUsageGroup>(StringComparer.OrdinalIgnoreCase);
            var purposeGroups = new Dictionary<string, GlobalUsageGroup>(StringComparer.OrdinalIgnoreCase);
            var dayGroups = new Dictionary<DateTime, GlobalUsageGroup>();

            foreach (var path in files)
            {
                ct.ThrowIfCancellationRequested();
                string slug, conversationId;
                if (!TryParsePath(path, out slug, out conversationId)) continue;
                if (!string.IsNullOrEmpty(filter.ProfileSlug) && !string.Equals(slug, filter.ProfileSlug, StringComparison.OrdinalIgnoreCase)) continue;
                report.ScannedFiles++;
                try
                {
                    using (var stream = await _store.OpenReadAsync(path).ConfigureAwait(false))
                    using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8, true, 4096))
                    {
                        string raw;
                        while ((raw = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
                        {
                            ct.ThrowIfCancellationRequested();
                            var line = raw.Trim();
                            if (line.Length == 0) continue;
                            TechLogEntry entry;
                            try { entry = JsonBridge.Deserialize<TechLogEntry>(line); }
                            catch (Exception) { continue; }
                            if (entry == null || !Matches(entry, filter)) continue;
                            report.TotalMatchedRecords++;
                            TokenTechLog.Accumulate(report.Summary, entry);
                            AddGroup(modelGroups, string.IsNullOrWhiteSpace(entry.Model) ? "unknown" : entry.Model, entry);
                            AddGroup(providerGroups, string.IsNullOrWhiteSpace(entry.Provider) ? "unknown" : entry.Provider, entry);
                            AddGroup(purposeGroups, string.IsNullOrEmpty(entry.Purpose) ? "chat" : entry.Purpose, entry);
                            AddGroup(dayGroups, entry.At.UtcDateTime.Date, entry);
                            var cost = AddCost(costs, entry, priceMap, ambiguousPrices);
                            if (filter.MaxRecords <= 0 || report.Records.Count < filter.MaxRecords)
                                report.Records.Add(new GlobalUsageRecord { ProfileSlug = slug, ConversationId = conversationId, Entry = entry, Cost = cost });
                            else report.Truncated = true;
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    report.SkippedFiles++;
                    _log.Log(LogLevel.Warning, "usage", "读取用量文件失败：" + ex.GetType().Name);
                }
            }

            report.Records.Sort(delegate (GlobalUsageRecord a, GlobalUsageRecord b)
            {
                return b.Entry.At.CompareTo(a.Entry.At);
            });
            report.ByModel = modelGroups.Values.OrderByDescending(x => x.TotalTokens).ToList();
            report.ByProvider = providerGroups.Values.OrderByDescending(x => x.TotalTokens).ToList();
            report.ByPurpose = purposeGroups.Values.OrderByDescending(x => x.TotalTokens).ToList();
            report.ByDay = dayGroups.OrderBy(x => x.Key).Select(x => x.Value).ToList();
            report.CostByCurrency = costs.Values.OrderBy(x => x.Currency).ToList();
            return report;
        }

        private static bool Matches(TechLogEntry entry, GlobalUsageFilter filter)
        {
            if (filter.FromUtc.HasValue && entry.At < filter.FromUtc.Value) return false;
            if (filter.ToUtc.HasValue && entry.At > filter.ToUtc.Value) return false;
            if (!string.IsNullOrWhiteSpace(filter.Model) && !string.Equals(entry.Model, filter.Model, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrWhiteSpace(filter.Provider) && !string.Equals(entry.Provider, filter.Provider, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrWhiteSpace(filter.Purpose) && !string.Equals(entry.Purpose, filter.Purpose, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        private static bool TryParsePath(string path, out string slug, out string conversationId)
        {
            slug = ""; conversationId = "";
            if (string.IsNullOrEmpty(path)) return false;
            var parts = path.Split('/');
            if (parts.Length != 4 || parts[1] != "conversations" || parts[2] != "tech") return false;
            if (!parts[3].EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) return false;
            slug = parts[0];
            conversationId = parts[3].Substring(0, parts[3].Length - 6);
            return slug.Length > 0 && conversationId.Length > 0;
        }

        private static void BuildPriceMap(ApiProfileFile file, Dictionary<string, ModelPrice> map, HashSet<string> ambiguous)
        {
            if (file == null || file.Items == null) return;
            foreach (var api in file.Items)
            {
                if (api == null) continue;
                var models = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(api.Model)) models.Add(api.Model);
                if (api.ManualModels != null) foreach (var model in api.ManualModels) if (!string.IsNullOrWhiteSpace(model)) models.Add(model);
                if (api.CachedModels != null) foreach (var model in api.CachedModels) if (!string.IsNullOrWhiteSpace(model)) models.Add(model);
                if (api.ModelMetadataCache != null) foreach (var model in api.ModelMetadataCache.Keys) models.Add(model);
                if (api.ModelOverrides != null) foreach (var model in api.ModelOverrides.Keys) models.Add(model);
                foreach (var model in models)
                {
                    var price = api.ResolveMetadata(model).Price;
                    if (price == null || !price.HasAnyValue) continue;
                    if (map.ContainsKey(model)) { ambiguous.Add(model); continue; }
                    map[model] = price;
                }
            }
        }

        private static ModelCostEstimate AddCost(Dictionary<string, CurrencyUsageCost> costs, TechLogEntry entry,
            Dictionary<string, ModelPrice> prices, HashSet<string> ambiguous)
        {
            ModelPrice price;
            if (string.IsNullOrWhiteSpace(entry.Model) || ambiguous.Contains(entry.Model) || !prices.TryGetValue(entry.Model, out price)) price = null;
            var estimate = ModelPricing.Estimate(entry, price);
            string currency = string.IsNullOrWhiteSpace(estimate.Currency) ? "币种未知" : estimate.Currency;
            CurrencyUsageCost cost;
            if (!costs.TryGetValue(currency, out cost))
            {
                cost = new CurrencyUsageCost { Currency = currency };
                costs[currency] = cost;
            }
            if (!estimate.Known) cost.UnknownRecords++;
            else
            {
                cost.Total += estimate.Total;
                cost.KnownRecords++;
                if (estimate.Partial) cost.PartialRecords++;
            }
            return estimate;
        }

        private static void AddGroup(Dictionary<string, GlobalUsageGroup> groups, string key, TechLogEntry entry)
        {
            GlobalUsageGroup group;
            if (!groups.TryGetValue(key, out group))
            {
                group = new GlobalUsageGroup { Key = key };
                groups[key] = group;
            }
            AccumulateGroup(group, entry);
        }

        private static void AddGroup(Dictionary<DateTime, GlobalUsageGroup> groups, DateTime key, TechLogEntry entry)
        {
            GlobalUsageGroup group;
            if (!groups.TryGetValue(key, out group))
            {
                group = new GlobalUsageGroup { Key = key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
                groups[key] = group;
            }
            AccumulateGroup(group, entry);
        }

        private static void AccumulateGroup(GlobalUsageGroup group, TechLogEntry entry)
        {
            group.InputTokens += entry.InputTokens;
            group.OutputTokens += entry.OutputTokens;
            group.CachedTokens += entry.CachedTokens;
            group.ModelCalls += entry.ModelCalls;
            group.ToolCalls += entry.ToolCalls;
            group.SearchQueries += entry.SearchQueries;
            group.EmbeddingCalls += entry.EmbeddingCalls;
            group.EmbeddingTokens += entry.EmbeddingTokens;
            group.TtsRequests += entry.TtsRequests;
            group.DurationMs += entry.DurationMs;
            if (entry.Estimated) group.EstimatedRecords++;
            if (!string.IsNullOrEmpty(entry.Error)) group.FailedRecords++;
        }

        public static string Format(GlobalUsageReport report)
        {
            if (report == null) return "没有用量数据。";
            var s = report.Summary;
            var sb = new StringBuilder();
            sb.Append("【全局用量】\n");
            sb.Append("记录：").Append(report.TotalMatchedRecords).Append(" 条，文件：").Append(report.ScannedFiles).Append('\n');
            sb.Append("输入：").Append(s.InputTokens).Append(" token，输出：").Append(s.OutputTokens)
                .Append("，合计：").Append(s.TotalTokens).Append('\n');
            sb.Append("模型调用：").Append(s.ModelCalls).Append("，工具调用：").Append(s.ToolCalls)
                .Append("，搜索：").Append(s.SearchQueries).Append("，嵌入：").Append(s.EmbeddingCalls)
                .Append("，TTS：").Append(s.TtsRequests).Append('\n');
            sb.Append("估算记录：").Append(s.EstimatedTurns).Append("，失败记录：").Append(s.FailedTurns)
                .Append("，总耗时：").Append(s.TotalSeconds).Append(" 秒\n");
            if (s.SavedTokens > 0) sb.Append("压缩节省：约 ").Append(s.SavedTokens).Append(" token\n");
            if (report.SkippedFiles > 0) sb.Append("无法读取文件：").Append(report.SkippedFiles).Append('\n');
            if (report.Truncated) sb.Append("明细已截断，仅显示前 ").Append(report.Records.Count).Append(" 条\n");
            if (report.ByModel.Count > 0)
            {
                sb.Append("\n按模型：\n");
                foreach (var g in report.ByModel) sb.Append(g.Key).Append(" · ").Append(g.TotalTokens).Append(" token · ").Append(g.ModelCalls).Append(" 次\n");
            }
            if (report.ByProvider.Count > 0)
            {
                sb.Append("\n按 Provider：\n");
                foreach (var g in report.ByProvider) sb.Append(g.Key).Append(" · ").Append(g.TotalTokens).Append(" token · ").Append(g.ModelCalls).Append(" 次\n");
            }
            if (report.ByPurpose.Count > 0)
            {
                sb.Append("\n按用途：\n");
                foreach (var g in report.ByPurpose) sb.Append(g.Key).Append(" · ").Append(g.TotalTokens).Append(" token · ").Append(g.ModelCalls).Append(" 次\n");
            }
            if (report.ByDay.Count > 0)
            {
                sb.Append("\n按日趋势：\n");
                foreach (var g in report.ByDay) sb.Append(g.Key).Append(" · ").Append(g.TotalTokens).Append(" token · ").Append(g.ModelCalls).Append(" 次\n");
            }
            if (report.CostByCurrency.Count > 0)
            {
                sb.Append("\n估算成本（按当前价格，非发票）：\n");
                foreach (var c in report.CostByCurrency)
                    sb.Append(c.Currency).Append(" · ").Append(ModelPricing.Format(c.Total, c.Currency))
                        .Append(" · 已知 ").Append(c.KnownRecords).Append(" 条，部分 ").Append(c.PartialRecords)
                        .Append("，未知 ").Append(c.UnknownRecords).Append('\n');
            }
            return sb.ToString().TrimEnd();
        }

        public static string ToCsv(GlobalUsageReport report)
        {
            var sb = new StringBuilder();
            sb.Append("at,profile,conversation,purpose,model,provider,input,output,cached,estimated,durationMs,firstTokenMs,httpRequests,modelCalls,toolCalls,compressed,savedTokens,cost,costCurrency,costKnown,costPartial,error,requestId\n");
            if (report == null) return sb.ToString();
            foreach (var record in report.Records)
            {
                var e = record.Entry;
                sb.Append(Csv(e.At.ToString("o", CultureInfo.InvariantCulture))).Append(',')
                    .Append(Csv(record.ProfileSlug)).Append(',')
                    .Append(Csv(record.ConversationId)).Append(',')
                    .Append(Csv(e.Purpose)).Append(',')
                    .Append(Csv(e.Model)).Append(',')
                    .Append(Csv(e.Provider)).Append(',')
                    .Append(e.InputTokens.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(e.OutputTokens.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(e.CachedTokens.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(e.Estimated ? "true" : "false").Append(',')
                    .Append(e.DurationMs.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(e.FirstTokenMs.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(e.HttpRequests.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(e.ModelCalls.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(e.ToolCalls.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(e.Compressed ? "true" : "false").Append(',')
                    .Append(e.SavedTokens.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append((record.Cost != null ? record.Cost.Total : 0).ToString("0.000000", CultureInfo.InvariantCulture)).Append(',')
                    .Append(Csv(record.Cost != null ? record.Cost.Currency : "")).Append(',')
                    .Append(record.Cost != null && record.Cost.Known ? "true" : "false").Append(',')
                    .Append(record.Cost != null && record.Cost.Partial ? "true" : "false").Append(',')
                    .Append(Csv(e.Error)).Append(',')
                    .Append(Csv(e.RequestId)).Append('\n');
            }
            return sb.ToString();
        }

        private static string Csv(string value)
        {
            value = value ?? "";
            return value.IndexOf(',') >= 0 || value.IndexOf('"') >= 0 || value.IndexOf('\n') >= 0 || value.IndexOf('\r') >= 0
                ? "\"" + value.Replace("\"", "\"\"") + "\""
                : value;
        }
    }
}
