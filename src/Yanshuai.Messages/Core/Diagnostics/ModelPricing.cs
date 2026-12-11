using System;
using System.Globalization;

namespace Yanshuai.Messages.Core
{
    public sealed class ModelCostEstimate
    {
        public double InputCost { get; set; }
        public double OutputCost { get; set; }
        public double CachedCost { get; set; }
        public double CacheWriteCost { get; set; }
        public double RequestCost { get; set; }
        public double Total { get { return InputCost + OutputCost + CachedCost + CacheWriteCost + RequestCost; } }
        public string Currency { get; set; } = "";
        public string Unit { get; set; } = "";
        public string Source { get; set; } = "";
        public bool Known { get; set; }
        public bool Partial { get; set; }
    }

    /// <summary>按模型价格元数据估算 token/请求成本；只用于本地参考，不代表服务端发票。</summary>
    public static class ModelPricing
    {
        public static ModelCostEstimate Estimate(TechLogEntry entry, ModelPrice price)
        {
            var result = new ModelCostEstimate
            {
                Currency = price != null ? price.Currency ?? "" : "",
                Unit = price != null ? price.Unit ?? "" : "",
                Source = price != null ? price.Source ?? "" : ""
            };
            if (entry == null || price == null || !price.HasAnyValue) return result;
            double units = UnitSize(price.Unit);
            if (units <= 0) units = 1000000;
            long inputTokens = Math.Max(0, entry.InputTokens);
            long cachedTokens = Math.Max(0, Math.Min(entry.CachedTokens, inputTokens));
            long billableInput = inputTokens;
            if (price.Input.HasValue && price.CachedInput.HasValue) billableInput = Math.Max(0, inputTokens - cachedTokens);
            if (price.Input.HasValue) result.InputCost = billableInput * price.Input.Value / units;
            if (price.Output.HasValue) result.OutputCost = Math.Max(0, entry.OutputTokens) * price.Output.Value / units;
            if (price.CachedInput.HasValue) result.CachedCost = cachedTokens * price.CachedInput.Value / units;
            if (price.Request.HasValue) result.RequestCost = Math.Max(0, entry.ModelCalls) * price.Request.Value;
            bool inputKnown = entry.InputTokens == 0 || price.Input.HasValue || (price.CachedInput.HasValue && cachedTokens >= inputTokens);
            bool outputKnown = entry.OutputTokens == 0 || price.Output.HasValue;
            bool requestKnown = entry.ModelCalls == 0 || price.Request.HasValue;
            result.Known = (entry.InputTokens > 0 && (price.Input.HasValue || price.CachedInput.HasValue))
                || (entry.OutputTokens > 0 && price.Output.HasValue)
                || (entry.ModelCalls > 0 && price.Request.HasValue);
            result.Partial = !inputKnown || !outputKnown || !requestKnown;
            return result;
        }

        private static double UnitSize(string unit)
        {
            unit = (unit ?? "").ToLowerInvariant();
            if (unit.IndexOf("million", StringComparison.Ordinal) >= 0 || unit.IndexOf("1m", StringComparison.Ordinal) >= 0) return 1000000;
            if (unit.IndexOf("1k", StringComparison.Ordinal) >= 0 || unit.IndexOf("thousand", StringComparison.Ordinal) >= 0) return 1000;
            return 1;
        }

        public static string Format(double value, string currency)
        {
            string prefix = string.IsNullOrEmpty(currency) ? "" : currency + " ";
            return prefix + value.ToString("0.000000", CultureInfo.InvariantCulture);
        }
    }
}
