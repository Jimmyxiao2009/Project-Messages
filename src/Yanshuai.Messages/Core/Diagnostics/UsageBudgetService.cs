using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Yanshuai.Messages.Core
{
    public sealed class UsageBudgetStatus
    {
        public bool Enabled { get; set; }
        public long DailyBudget { get; set; }
        public long UsedTokens { get; set; }
        public long EstimatedNextTokens { get; set; }
        public long ProjectedTokens { get { return UsedTokens + EstimatedNextTokens; } }
        public long RemainingTokens { get { return Math.Max(0, DailyBudget - UsedTokens); } }
        public int WarnPercent { get; set; }
        public bool IsWarning { get; set; }
        public bool IsExceeded { get; set; }
        public bool WouldExceed { get; set; }
        public bool BlockWhenExceeded { get; set; }
        public string Message { get; set; } = "";
    }

    /// <summary>每日 token 预算只基于本地技术日志与发送前估算，不代表服务端余额或发票。</summary>
    public sealed class UsageBudgetService
    {
        private readonly GlobalUsageLog _usage;
        private readonly IClock _clock;

        public UsageBudgetService(GlobalUsageLog usage, IClock clock)
        {
            _usage = usage;
            _clock = clock ?? SystemClock.Instance;
        }

        public async Task<UsageBudgetStatus> EvaluateAsync(UsageBudgetSettings settings, long estimatedNextTokens, CancellationToken ct)
        {
            settings = settings ?? new UsageBudgetSettings();
            var status = new UsageBudgetStatus
            {
                Enabled = settings.Enabled && settings.DailyTokenBudget > 0,
                DailyBudget = Math.Max(0, settings.DailyTokenBudget),
                EstimatedNextTokens = Math.Max(0, estimatedNextTokens),
                WarnPercent = settings.WarnPercent < 1 || settings.WarnPercent > 100 ? 80 : settings.WarnPercent,
                BlockWhenExceeded = settings.BlockWhenExceeded
            };
            if (!status.Enabled) return status;
            var now = _clock.UtcNow;
            var local = now.ToLocalTime();
            var from = new DateTimeOffset(local.Date, local.Offset);
            var report = await _usage.QueryAsync(new GlobalUsageFilter { FromUtc = from, ToUtc = now }, ct).ConfigureAwait(false);
            status.UsedTokens = report.Summary.TotalTokens;
            long threshold = status.DailyBudget * status.WarnPercent / 100;
            status.IsWarning = status.ProjectedTokens >= threshold;
            status.IsExceeded = status.UsedTokens >= status.DailyBudget;
            status.WouldExceed = status.ProjectedTokens > status.DailyBudget;
            if (status.IsExceeded)
                status.Message = "今日本地估算用量已达到每日预算 " + status.DailyBudget.ToString(CultureInfo.InvariantCulture) + " token。";
            else if (status.WouldExceed)
                status.Message = "按当前上下文估算，本轮可能超过每日预算 " + status.DailyBudget.ToString(CultureInfo.InvariantCulture) + " token。";
            else if (status.IsWarning)
                status.Message = "今日本地估算用量已接近每日预算：" + status.UsedTokens.ToString(CultureInfo.InvariantCulture)
                    + " / " + status.DailyBudget.ToString(CultureInfo.InvariantCulture) + " token。";
            return status;
        }

        public static string Format(UsageBudgetStatus status)
        {
            if (status == null || !status.Enabled) return "每日预算未启用。";
            return "今日本地估算 " + status.UsedTokens.ToString(CultureInfo.InvariantCulture)
                + " / " + status.DailyBudget.ToString(CultureInfo.InvariantCulture) + " token"
                + " · 剩余 " + status.RemainingTokens.ToString(CultureInfo.InvariantCulture)
                + (string.IsNullOrEmpty(status.Message) ? "" : "\n" + status.Message);
        }
    }
}
