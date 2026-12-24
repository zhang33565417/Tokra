#nullable enable

using System;
using System.Globalization;
using TokenStatistic.Models;

namespace TokenStatistic.Services;

/// <summary>
/// 基于主流公开 API 定价表的本地等效费用与 Prompt Cache 节省额估算引擎（100% 本地纯计算，零网络请求）。
/// </summary>
public static class ModelPricingService
{
    public readonly record struct PricingRate(
        double InputPer1M,
        double CacheReadPer1M,
        double CacheWritePer1M,
        double OutputPer1M,
        bool IsFree = false,
        bool IsFallback = false);

    public readonly record struct CostEstimate(
        double EstimatedCostUsd,
        double CacheSavedUsd,
        bool IsFreeModel,
        bool IsFallbackRate);

    private static readonly PricingRate FreeRate = new(0.0, 0.0, 0.0, 0.0, IsFree: true);
    private static readonly PricingRate FallbackRate = new(1.00, 0.15, 1.00, 4.00, IsFallback: true);

    /// <summary>
    /// 归一化同源异名模型：
    /// 1) Antigravity：官方改名去掉版本号 4（Gemini 4 Neon/Carbon/Hydrogen/Helium ... -> Gemini ...）；
    /// 2) dsh：合并同源渠道/节点后缀（deepseek-v4.1-flash-sg / deepseek-v4.1-flash-free -> deepseek-v4.1-flash）；
    /// 3) Codex 等其余模型保持原样（如 codex-auto-review）。
    /// </summary>
    public static string NormalizeModelName(ToolSource tool, string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return "unknown";
        }

        string trimmed = modelName.Trim();

        if (tool == ToolSource.Antigravity)
        {
            const string prefix = "Gemini 4 ";
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                string rest = trimmed[prefix.Length..];
                if (StartsWithAntigravityCodename(rest))
                {
                    return "Gemini " + rest;
                }
            }

            return trimmed;
        }

        if (tool == ToolSource.Dsh)
        {
            if (trimmed.Equals("deepseek-v4.1-flash-sg", StringComparison.OrdinalIgnoreCase)
                || trimmed.EndsWith("/deepseek-v4.1-flash-sg", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed[..^3];
            }

            if (trimmed.Equals("deepseek-v4.1-flash-free", StringComparison.OrdinalIgnoreCase)
                || trimmed.EndsWith("/deepseek-v4.1-flash-free", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed[..^5];
            }

            return trimmed;
        }

        return trimmed;
    }

    private static bool StartsWithAntigravityCodename(string rest)
    {
        return StartsWithWord(rest, "Neon")
            || StartsWithWord(rest, "Carbon")
            || StartsWithWord(rest, "Hydrogen")
            || StartsWithWord(rest, "Helium");
    }

    private static bool StartsWithWord(string text, string word)
    {
        if (!text.StartsWith(word, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return text.Length == word.Length || text[word.Length] == ' ' || text[word.Length] == '(';
    }

    public static PricingRate ResolveRate(string? modelName, string? providerHint = null)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return FallbackRate;
        }

        string m = modelName.Trim().ToLowerInvariant();
        string p = (providerHint ?? string.Empty).Trim().ToLowerInvariant();

        // 明确标注为免费档位的路由或模型
        if (m.EndsWith("-free", StringComparison.Ordinal)
            || m.EndsWith(":free", StringComparison.Ordinal)
            || m.Contains("/free", StringComparison.Ordinal)
            || m.Contains("(free)", StringComparison.Ordinal))
        {
            return FreeRate;
        }

        // Anthropic Claude 系列
        if (m.Contains("claude", StringComparison.Ordinal) || p.Contains("anthropic", StringComparison.Ordinal))
        {
            if (m.Contains("opus", StringComparison.Ordinal))
            {
                return new PricingRate(15.00, 1.50, 18.75, 75.00);
            }

            if (m.Contains("haiku", StringComparison.Ordinal))
            {
                return new PricingRate(0.80, 0.08, 1.00, 4.00);
            }

            return new PricingRate(3.00, 0.30, 3.75, 15.00);
        }

        // DeepSeek 系列（含 flash / v3 / v4 / r1 / reasoner）
        if (m.Contains("deepseek", StringComparison.Ordinal) || p.Contains("deepseek", StringComparison.Ordinal))
        {
            if (m.Contains("reasoner", StringComparison.Ordinal) || m.Contains("-r1", StringComparison.Ordinal))
            {
                return new PricingRate(0.55, 0.14, 0.55, 2.19);
            }

            if (m.Contains("flash", StringComparison.Ordinal))
            {
                return new PricingRate(0.20, 0.04, 0.20, 0.80);
            }

            return new PricingRate(0.27, 0.07, 0.27, 1.10);
        }

        // Google Gemini 系列（含 Antigravity 展示名 Helium / Neon / Carbon / Hydrogen / Flash / Pro）
        if (m.Contains("gemini", StringComparison.Ordinal)
            || m.Contains("helium", StringComparison.Ordinal)
            || m.Contains("neon", StringComparison.Ordinal)
            || m.Contains("carbon", StringComparison.Ordinal)
            || m.Contains("hydrogen", StringComparison.Ordinal)
            || m.Contains("orchestrator", StringComparison.Ordinal)
            || p.Contains("google", StringComparison.Ordinal))
        {
            if (m.Contains("flash-lite", StringComparison.Ordinal) || m.Contains("lite", StringComparison.Ordinal))
            {
                return new PricingRate(0.10, 0.025, 0.10, 0.40);
            }

            if (m.Contains("flash", StringComparison.Ordinal) || m.Contains("helium", StringComparison.Ordinal))
            {
                return new PricingRate(0.30, 0.075, 0.30, 2.50);
            }

            if (m.Contains("xhigh", StringComparison.Ordinal) || m.Contains("ultra", StringComparison.Ordinal))
            {
                return new PricingRate(2.00, 0.40, 2.00, 12.00);
            }

            return new PricingRate(1.25, 0.31, 1.25, 10.00);
        }

        // OpenAI / Codex 系列（含 gpt-6 / gpt-5 / gpt-4o / o1 / o3 / o4 / codex-auto-review）
        if (m.Contains("gpt", StringComparison.Ordinal)
            || m.Contains("codex", StringComparison.Ordinal)
            || m.StartsWith("o1", StringComparison.Ordinal)
            || m.StartsWith("o3", StringComparison.Ordinal)
            || m.StartsWith("o4", StringComparison.Ordinal)
            || p.Contains("openai", StringComparison.Ordinal))
        {
            if (m.Contains("nano", StringComparison.Ordinal))
            {
                return new PricingRate(0.15, 0.04, 0.15, 0.60);
            }

            if (m.Contains("mini", StringComparison.Ordinal) || m.Contains("auto-review", StringComparison.Ordinal))
            {
                return new PricingRate(0.40, 0.10, 0.40, 1.60);
            }

            if (m.Contains("gpt-6", StringComparison.Ordinal) || m.Contains("gpt-5", StringComparison.Ordinal) || m.Contains("sol", StringComparison.Ordinal))
            {
                return new PricingRate(2.00, 0.20, 2.00, 8.00);
            }

            return new PricingRate(2.50, 0.625, 2.50, 10.00);
        }

        // Qwen / Kimi / GLM / MiniMax 常见模型
        if (m.Contains("qwen", StringComparison.Ordinal)
            || m.Contains("kimi", StringComparison.Ordinal)
            || m.Contains("glm", StringComparison.Ordinal)
            || m.Contains("minimax", StringComparison.Ordinal))
        {
            if (m.Contains("flash", StringComparison.Ordinal) || m.Contains("turbo", StringComparison.Ordinal) || m.Contains("air", StringComparison.Ordinal))
            {
                return new PricingRate(0.20, 0.05, 0.20, 0.80);
            }

            return new PricingRate(0.60, 0.15, 0.60, 2.40);
        }

        return FallbackRate;
    }

    public static CostEstimate Estimate(
        string? modelName,
        string? providerHint,
        long uncachedInputTokens,
        long cacheReadTokens,
        long cacheWriteTokens,
        long outputTokens)
    {
        PricingRate rate = ResolveRate(modelName, providerHint);
        if (rate.IsFree)
        {
            return new CostEstimate(0.0, 0.0, IsFreeModel: true, IsFallbackRate: false);
        }

        long uncached = Math.Max(0L, uncachedInputTokens);
        long cacheRead = Math.Max(0L, cacheReadTokens);
        long cacheWrite = Math.Max(0L, cacheWriteTokens);
        long output = Math.Max(0L, outputTokens);

        const double perMillion = 1_000_000.0;
        double estCost =
            (uncached * rate.InputPer1M
             + cacheRead * rate.CacheReadPer1M
             + cacheWrite * rate.CacheWritePer1M
             + output * rate.OutputPer1M) / perMillion;

        double readSavings = cacheRead * Math.Max(0.0, rate.InputPer1M - rate.CacheReadPer1M) / perMillion;
        double writePremium = cacheWrite * Math.Max(0.0, rate.CacheWritePer1M - rate.InputPer1M) / perMillion;
        double saved = Math.Max(0.0, readSavings - writePremium);

        return new CostEstimate(
            EstimatedCostUsd: Math.Max(0.0, estCost),
            CacheSavedUsd: saved,
            IsFreeModel: false,
            IsFallbackRate: rate.IsFallback);
    }

    public static long GetDefaultContextWindow(string? modelName, string? providerHint = null)
    {
        string m = (modelName ?? string.Empty).Trim().ToLowerInvariant();
        string p = (providerHint ?? string.Empty).Trim().ToLowerInvariant();

        if (m.Contains("claude", StringComparison.Ordinal) || p.Contains("anthropic", StringComparison.Ordinal))
        {
            return 200_000L;
        }

        if (m.Contains("gemini", StringComparison.Ordinal)
            || m.Contains("helium", StringComparison.Ordinal)
            || m.Contains("neon", StringComparison.Ordinal)
            || m.Contains("carbon", StringComparison.Ordinal)
            || m.Contains("hydrogen", StringComparison.Ordinal)
            || m.Contains("orchestrator", StringComparison.Ordinal)
            || p.Contains("google", StringComparison.Ordinal))
        {
            return 1_000_000L;
        }

        if (m.Contains("gpt-6", StringComparison.Ordinal)
            || m.Contains("gpt-5", StringComparison.Ordinal)
            || m.Contains("codex", StringComparison.Ordinal)
            || m.Contains("sol", StringComparison.Ordinal))
        {
            return 256_000L;
        }

        if (m.Contains("gpt", StringComparison.Ordinal)
            || m.StartsWith("o1", StringComparison.Ordinal)
            || m.StartsWith("o3", StringComparison.Ordinal)
            || m.StartsWith("o4", StringComparison.Ordinal)
            || p.Contains("openai", StringComparison.Ordinal))
        {
            return 200_000L;
        }

        if (m.Contains("deepseek", StringComparison.Ordinal)
            || m.Contains("qwen", StringComparison.Ordinal)
            || m.Contains("kimi", StringComparison.Ordinal)
            || m.Contains("glm", StringComparison.Ordinal)
            || m.Contains("minimax", StringComparison.Ordinal))
        {
            return 128_000L;
        }

        return 128_000L;
    }

    public static string FormatUsd(double usd)
    {
        if (double.IsNaN(usd) || double.IsInfinity(usd) || usd <= 0.0)
        {
            return "$0.00";
        }

        if (usd >= 1000.0)
        {
            return "$" + usd.ToString("N2", CultureInfo.InvariantCulture);
        }

        return "$" + usd.ToString("0.00", CultureInfo.InvariantCulture);
    }
}
