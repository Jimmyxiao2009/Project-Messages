using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace Yanshuai.Messages.Core
{
    /// <summary>一次脚本执行的诊断记录；只保存截断预览，不保存源码。</summary>
    public sealed class ScriptExecutionRecord
    {
        [JsonProperty("at")] public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
        [JsonProperty("durationMs")] public long DurationMs { get; set; }
        [JsonProperty("exitCode")] public int ExitCode { get; set; }
        [JsonProperty("ok")] public bool Ok { get; set; }
        [JsonProperty("timedOut")] public bool TimedOut { get; set; }
        [JsonProperty("outputTruncated")] public bool OutputTruncated { get; set; }
        [JsonProperty("errorCode")] public string ErrorCode { get; set; } = "";
        [JsonProperty("sourceLength")] public int SourceLength { get; set; }
        [JsonProperty("workingDirectory")] public string WorkingDirectory { get; set; } = "";
        [JsonProperty("stdOutPreview")] public string StdOutPreview { get; set; } = "";
        [JsonProperty("stdErrPreview")] public string StdErrPreview { get; set; } = "";

        public static ScriptExecutionRecord From(ScriptRequest request, ScriptResult result, DateTimeOffset startedAt)
        {
            var record = new ScriptExecutionRecord
            {
                At = startedAt,
                DurationMs = result != null ? result.DurationMs : 0,
                ExitCode = result != null ? result.ExitCode : 1,
                Ok = result != null && result.Ok,
                TimedOut = result != null && result.TimedOut,
                OutputTruncated = result != null && result.OutputTruncated,
                ErrorCode = result != null ? result.ErrorCode ?? "" : "runtime_error",
                SourceLength = request != null && request.Source != null ? request.Source.Length : 0,
                WorkingDirectory = request != null ? request.WorkingDirectory ?? "" : "",
                StdOutPreview = Preview(result != null ? result.StdOut : ""),
                StdErrPreview = Preview(result != null ? result.StdErr : "")
            };
            return record;
        }

        private static string Preview(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string flat = text.Replace("\r", " ").Replace("\n", " ");
            return flat.Length <= 800 ? flat : flat.Substring(0, 800) + "…";
        }
    }

    /// <summary>JSONL 持久化脚本执行历史，供 Python 页面诊断与重启后查看。</summary>
    public sealed class ScriptRuntimeHistory
    {
        public const string FilePath = "_diagnostics/python-runtime.jsonl";
        private readonly IFileStore _store;
        private readonly ILogger _log;
        private readonly SemaphoreSlim _writeGate = new SemaphoreSlim(1, 1);

        public ScriptRuntimeHistory(IFileStore store, ILogger log)
        {
            _store = store;
            _log = log ?? NullLogger.Instance;
        }

        public async Task AppendAsync(ScriptExecutionRecord record, CancellationToken ct)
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
                _log.Log(LogLevel.Warning, "python-history", "写入失败：" + ex.GetType().Name);
            }
            finally { _writeGate.Release(); }
        }

        public async Task<IReadOnlyList<ScriptExecutionRecord>> ReadAsync(int max, CancellationToken ct)
        {
            var result = new List<ScriptExecutionRecord>();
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
                        var record = JsonBridge.Deserialize<ScriptExecutionRecord>(line);
                        if (record != null) result.Add(record);
                    }
                    catch (Exception) { }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log.Log(LogLevel.Warning, "python-history", "读取失败：" + ex.GetType().Name);
            }
            if (max > 0 && result.Count > max) result.RemoveRange(0, result.Count - max);
            return result;
        }

        public async Task ClearAsync(CancellationToken ct)
        {
            if (_store == null) return;
            try { await _store.DeleteAsync(FilePath).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _log.Log(LogLevel.Warning, "python-history", "清除失败：" + ex.GetType().Name); }
        }
    }
}
