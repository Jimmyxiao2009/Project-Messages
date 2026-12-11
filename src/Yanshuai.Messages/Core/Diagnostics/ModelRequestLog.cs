using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace Yanshuai.Messages.Core
{
    /// <summary>非会话模型请求的诊断记录；不保存提示词、响应正文或密钥。</summary>
    public sealed class ModelRequestRecord
    {
        [JsonProperty("at")] public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
        [JsonProperty("requestId")] public string RequestId { get; set; } = "";
        [JsonProperty("purpose")] public string Purpose { get; set; } = "";
        [JsonProperty("ok")] public bool Ok { get; set; }
        [JsonProperty("model")] public string Model { get; set; } = "";
        [JsonProperty("provider")] public string Provider { get; set; } = "";
        [JsonProperty("host")] public string Host { get; set; } = "";
        [JsonProperty("durationMs")] public long DurationMs { get; set; }
        [JsonProperty("firstTokenMs")] public long FirstTokenMs { get; set; }
        [JsonProperty("httpRequests")] public int HttpRequests { get; set; }
        [JsonProperty("inputTokens")] public int InputTokens { get; set; }
        [JsonProperty("outputTokens")] public int OutputTokens { get; set; }
        [JsonProperty("cachedTokens")] public int CachedTokens { get; set; }
        [JsonProperty("estimated")] public bool Estimated { get; set; }
        [JsonProperty("errorCode")] public string ErrorCode { get; set; } = "";
        [JsonIgnore] public string Message { get; set; } = "";
    }

    public sealed class ModelRequestLog
    {
        public const string FilePath = "_diagnostics/model-requests.jsonl";
        private readonly IFileStore _store;
        private readonly ILogger _log;
        private readonly SemaphoreSlim _writeGate = new SemaphoreSlim(1, 1);

        public ModelRequestLog(IFileStore store, ILogger log)
        {
            _store = store;
            _log = log ?? NullLogger.Instance;
        }

        public async Task AppendAsync(ModelRequestRecord record, CancellationToken ct)
        {
            if (record == null || _store == null) return;
            await _writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _store.AppendTextAsync(FilePath, JsonStore.SerializeCompact(record) + "\n").ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log.Log(LogLevel.Warning, "model-request-log", "写入失败：" + ex.GetType().Name);
            }
            finally { _writeGate.Release(); }
        }

        public async Task<IReadOnlyList<ModelRequestRecord>> ReadRecentAsync(int max, CancellationToken ct)
        {
            var result = new List<ModelRequestRecord>();
            if (_store == null) return result;
            try
            {
                if (!await _store.ExistsAsync(FilePath).ConfigureAwait(false)) return result;
                var text = await _store.ReadTextAsync(FilePath).ConfigureAwait(false);
                foreach (var raw in (text ?? "").Split('\n'))
                {
                    ct.ThrowIfCancellationRequested();
                    var line = raw.Trim();
                    if (line.Length == 0) continue;
                    try
                    {
                        var record = JsonBridge.Deserialize<ModelRequestRecord>(line);
                        if (record != null) result.Add(record);
                    }
                    catch (Exception) { }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log.Log(LogLevel.Warning, "model-request-log", "读取失败：" + ex.GetType().Name);
            }
            if (max > 0 && result.Count > max) result.RemoveRange(0, result.Count - max);
            return result;
        }

        public async Task ClearAsync(CancellationToken ct)
        {
            if (_store == null) return;
            try { await _store.DeleteAsync(FilePath).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _log.Log(LogLevel.Warning, "model-request-log", "清除失败：" + ex.GetType().Name); }
        }

        public static string Format(IReadOnlyList<ModelRequestRecord> records)
        {
            if (records == null || records.Count == 0) return "没有模型请求记录。";
            var lines = new List<string>();
            for (int i = records.Count - 1; i >= 0; i--)
            {
                var r = records[i];
                lines.Add(r.At.ToLocalTime().ToString("MM-dd HH:mm:ss") + " · " + r.Purpose + " · " + (r.Ok ? "成功" : "失败")
                    + " · " + r.Model + " · " + r.Provider + " · " + r.DurationMs + " ms · HTTP " + r.HttpRequests
                    + (r.InputTokens + r.OutputTokens > 0 ? " · tokens " + r.InputTokens + "/" + r.OutputTokens : "")
                    + (string.IsNullOrEmpty(r.ErrorCode) ? "" : " · " + r.ErrorCode));
            }
            return string.Join("\n", lines.ToArray());
        }
    }
}
