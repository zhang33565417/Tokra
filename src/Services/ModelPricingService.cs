#nullable enable

using System;
using System.Globalization;
using Tokra.Models;

namespace Tokra.Services;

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
        bool IsFallbackRate,
        bool IsCustom = false)
    {
        public PriceSource Source => IsFreeModel ? PriceSource.Free : IsCustom ? PriceSource.Custom :
            IsFallbackRate ? PriceSource.Fallback : PriceSource.Family;
    }

    private static readonly PricingRate FreeRate = new(0.0, 0.0, 0.0, 0.0, IsFree: true);
    private static readonly PricingRate FallbackRate = new(1.00, 0.15, 1.00, 4.00, IsFallback: true);

    /// <summary>
    /// 归一化同源异名模型：
    /// 1) Antigravity：官方改名去掉版本号 4（Gemini 4 Neon/Carbon/Hydrogen/Helium ... -> Gemini ...）；
    /// 2) dsh：合并同源渠道/节点后缀（deepseek-v4.1-flash-sg / deepseek-v4.1-flash-free -> deepseek-v4.1-flash）；
    /// 3) Claude Code：剥离上下文窗口后缀（如 [1m]）、统一 provider/model 路由前缀与 -sg 节点后缀，避免国产模型直连与代理分裂；
    /// 4) Codex 等其余模型保持原样（如 codex-auto-review）。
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

        if (tool == ToolSource.ClaudeCode)
        {
            var (_, normalized, _) = SplitProviderAndModel(trimmed);
            if (normalized.Equals("deepseek-v4.1-flash-sg", StringComparison.OrdinalIgnoreCase))
            {
                return normalized[..^3];
            }

            return normalized;
        }

        return trimmed;
    }

    /// <summary>
    /// 从原始模型串中拆分路由前缀、纯模型名与显式上下文窗口标记（如 [1m] / [200k]）。
    /// 例如："bailing/Ling-3.3-flash-1225" -> ("bailing", "Ling-3.3-flash-1225", 0)，
    /// "workbuddy-ai/deepseek-v4.1-flash[1m]" -> ("workbuddy-ai", "deepseek-v4.1-flash", 1_000_000)。
    /// </summary>
    public static (string Provider, string ModelName, long ExplicitContextWindow) SplitProviderAndModel(
        string? rawModel,
        string? explicitProvider = null)
    {
        string text = string.IsNullOrWhiteSpace(rawModel) ? "unknown" : rawModel.Trim();
        long explicitCtx = ExtractExplicitContextWindow(text, out string withoutCtx);
        text = string.IsNullOrWhiteSpace(withoutCtx) ? "unknown" : withoutCtx;

        string? prefixProvider = null;
        int slashIdx = text.LastIndexOf('/');
        if (slashIdx > 0 && slashIdx < text.Length - 1)
        {
            string right = text[(slashIdx + 1)..].Trim();
            string left = text[..slashIdx].Trim();
            // 避免把 "xxx/free" 的 /free 误当作模型名剥离
            if (!string.IsNullOrEmpty(right) && !right.Equals("free", StringComparison.OrdinalIgnoreCase))
            {
                prefixProvider = left;
                text = right;
            }
        }

        string? provider = CleanProviderHint(explicitProvider);
        if (string.IsNullOrEmpty(provider))
        {
            provider = CleanProviderHint(prefixProvider);
        }

        if (string.IsNullOrEmpty(provider))
        {
            provider = InferProviderFromModel(text);
        }

        return (provider, text, explicitCtx);
    }

    public static string InferProviderFromModel(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return string.Empty;
        }

        string m = modelName.Trim().ToLowerInvariant();
        if (m.Contains("deepseek", StringComparison.Ordinal)) return "DeepSeek";
        if (m.Contains("glm", StringComparison.Ordinal) || m.Contains("chatglm", StringComparison.Ordinal) || m.Contains("codegeex", StringComparison.Ordinal)) return "Zhipu";
        if (m.Contains("kimi", StringComparison.Ordinal) || m.Contains("moonshot", StringComparison.Ordinal)) return "Moonshot";
        if (m.Contains("minimax", StringComparison.Ordinal) || m.StartsWith("abab", StringComparison.Ordinal)) return "MiniMax";
        if (m.Contains("qwen", StringComparison.Ordinal) || m.StartsWith("qwq", StringComparison.Ordinal) || m.StartsWith("qvq", StringComparison.Ordinal)) return "Qwen";
        if (m.Contains("doubao", StringComparison.Ordinal) || m.StartsWith("seed-", StringComparison.Ordinal) || m.Contains("seed-code", StringComparison.Ordinal) || m.StartsWith("ark-", StringComparison.Ordinal) || m.Contains("skylark", StringComparison.Ordinal)) return "Doubao";
        if (m.Contains("bailing", StringComparison.Ordinal) || m.StartsWith("ling-", StringComparison.Ordinal) || m.StartsWith("ring-", StringComparison.Ordinal)) return "Bailing";
        if (m.StartsWith("step-", StringComparison.Ordinal) || m.Contains("stepfun", StringComparison.Ordinal)) return "StepFun";
        if (m.Contains("hunyuan", StringComparison.Ordinal)) return "Hunyuan";
        if (m.Contains("ernie", StringComparison.Ordinal)) return "Baidu";
        if (m.Contains("mimo", StringComparison.Ordinal)) return "Xiaomi";
        if (m.StartsWith("yi-", StringComparison.Ordinal)) return "01.AI";
        if (m.Contains("claude", StringComparison.Ordinal)) return "Anthropic";
        if (m.Contains("gemini", StringComparison.Ordinal) || m.Contains("helium", StringComparison.Ordinal) || m.Contains("neon", StringComparison.Ordinal) || m.Contains("carbon", StringComparison.Ordinal) || m.Contains("hydrogen", StringComparison.Ordinal)) return "Google";
        if (m.Contains("gpt", StringComparison.Ordinal) || m.Contains("codex", StringComparison.Ordinal) || m.StartsWith("o1", StringComparison.Ordinal) || m.StartsWith("o3", StringComparison.Ordinal) || m.StartsWith("o4", StringComparison.Ordinal)) return "OpenAI";
        return string.Empty;
    }

    private static string CleanProviderHint(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider))
        {
            return string.Empty;
        }

        string trimmed = provider.Trim();
        if (trimmed.Equals("customEndpoint", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("unknown", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("cc-switch-usage", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return trimmed;
    }

    private static long ExtractExplicitContextWindow(string text, out string stripped)
    {
        stripped = text;
        if (text.Length < 4 || text[^1] != ']')
        {
            return 0L;
        }

        int open = text.LastIndexOf('[');
        if (open <= 0)
        {
            return 0L;
        }

        string tag = text[(open + 1)..^1].Trim().ToLowerInvariant();
        long ctx = 0L;
        if (tag.Length >= 2 && tag[^1] == 'm'
            && double.TryParse(tag[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double millions)
            && millions > 0 && millions <= 10.0)
        {
            ctx = (long)Math.Round(millions * 1_000_000.0);
        }
        else if (tag.Length >= 2 && tag[^1] == 'k'
            && double.TryParse(tag[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double thousands)
            && thousands >= 8.0 && thousands <= 2000.0)
        {
            ctx = (long)Math.Round(thousands * 1_000.0);
        }

        if (ctx > 0)
        {
            stripped = text[..open].Trim();
        }

        return ctx;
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

        // 先按具体模型族匹配（避免国产模型走 Anthropic 兼容接口时被 providerHint 误按 Claude 费率估算）
        // DeepSeek 系列（含 flash / v3 / v4 / r1 / reasoner）
        if (m.Contains("deepseek", StringComparison.Ordinal))
        {
            return ResolveDeepSeekRate(m);
        }

        // 智谱 GLM 系列（glm-5 / glm-4.7 / glm-4.6 / glm-4.5 / air / flash）
        if (m.Contains("glm", StringComparison.Ordinal) || m.Contains("chatglm", StringComparison.Ordinal) || m.Contains("codegeex", StringComparison.Ordinal))
        {
            return ResolveGlmRate(m);
        }

        // 月之暗面 Kimi / Moonshot 系列（kimi-k2 / kimi-k2.5 / kimi-for-coding）
        if (m.Contains("kimi", StringComparison.Ordinal) || m.Contains("moonshot", StringComparison.Ordinal))
        {
            return new PricingRate(0.60, 0.10, 0.60, 2.50);
        }

        // MiniMax 系列（MiniMax-M2.7 / M2.5 / M2.1 / M2 / highspeed）
        if (m.Contains("minimax", StringComparison.Ordinal) || m.StartsWith("abab", StringComparison.Ordinal))
        {
            if (m.Contains("highspeed", StringComparison.Ordinal) || m.Contains("lightning", StringComparison.Ordinal) || m.Contains("flash", StringComparison.Ordinal))
            {
                return new PricingRate(0.25, 0.03, 0.25, 1.00);
            }

            return new PricingRate(0.30, 0.03, 0.30, 1.20);
        }

        // 阿里通义千问 Qwen 系列（qwen3-coder / qwen3.5-plus / qwen-max / qwen-turbo / qwq）
        if (m.Contains("qwen", StringComparison.Ordinal) || m.StartsWith("qwq", StringComparison.Ordinal) || m.StartsWith("qvq", StringComparison.Ordinal))
        {
            return ResolveQwenRate(m);
        }

        // 蚂蚁百灵 Bailing 系列（Ling-* / Ring-*）
        if (m.Contains("bailing", StringComparison.Ordinal) || m.StartsWith("ling-", StringComparison.Ordinal) || m.StartsWith("ring-", StringComparison.Ordinal))
        {
            return ResolveBailingRate(m);
        }

        // 字节豆包 / 阶跃星辰 / 腾讯混元 / 百度文心 / 小米 MiMo / 零一万物
        if (m.Contains("doubao", StringComparison.Ordinal)
            || m.StartsWith("seed-", StringComparison.Ordinal)
            || m.Contains("seed-code", StringComparison.Ordinal)
            || m.StartsWith("ark-", StringComparison.Ordinal)
            || m.Contains("skylark", StringComparison.Ordinal)
            || m.StartsWith("step-", StringComparison.Ordinal)
            || m.Contains("hunyuan", StringComparison.Ordinal)
            || m.Contains("ernie", StringComparison.Ordinal)
            || m.Contains("mimo", StringComparison.Ordinal)
            || m.StartsWith("yi-", StringComparison.Ordinal))
        {
            if (m.Contains("flash", StringComparison.Ordinal) || m.Contains("lite", StringComparison.Ordinal) || m.Contains("mini", StringComparison.Ordinal) || m.Contains("air", StringComparison.Ordinal))
            {
                return new PricingRate(0.15, 0.03, 0.15, 0.60);
            }

            return new PricingRate(0.40, 0.08, 0.40, 1.60);
        }

        // Anthropic Claude 系列
        if (m.Contains("claude", StringComparison.Ordinal))
        {
            return ResolveClaudeRate(m);
        }

        // Google Gemini 系列（含 Antigravity 展示名 Helium / Neon / Carbon / Hydrogen / Flash / Pro）
        if (m.Contains("gemini", StringComparison.Ordinal)
            || m.Contains("helium", StringComparison.Ordinal)
            || m.Contains("neon", StringComparison.Ordinal)
            || m.Contains("carbon", StringComparison.Ordinal)
            || m.Contains("hydrogen", StringComparison.Ordinal)
            || m.Contains("orchestrator", StringComparison.Ordinal))
        {
            return ResolveGeminiRate(m);
        }

        // OpenAI / Codex 系列（含 gpt-6 / gpt-5 / gpt-4o / o1 / o3 / o4 / codex-auto-review）
        if (m.Contains("gpt", StringComparison.Ordinal)
            || m.Contains("codex", StringComparison.Ordinal)
            || m.StartsWith("o1", StringComparison.Ordinal)
            || m.StartsWith("o3", StringComparison.Ordinal)
            || m.StartsWith("o4", StringComparison.Ordinal))
        {
            return ResolveOpenAiRate(m);
        }

        // 未命中已知模型名时，再按 providerHint 兜底
        if (p.Contains("deepseek", StringComparison.Ordinal)) return ResolveDeepSeekRate(m);
        if (p.Contains("zhipu", StringComparison.Ordinal) || p.Contains("bigmodel", StringComparison.Ordinal)) return ResolveGlmRate(m);
        if (p.Contains("moonshot", StringComparison.Ordinal) || p.Contains("kimi", StringComparison.Ordinal)) return new PricingRate(0.60, 0.10, 0.60, 2.50);
        if (p.Contains("minimax", StringComparison.Ordinal)) return new PricingRate(0.30, 0.03, 0.30, 1.20);
        if (p.Contains("dashscope", StringComparison.Ordinal) || p.Contains("qwen", StringComparison.Ordinal)) return ResolveQwenRate(m);
        if (p.Contains("bailing", StringComparison.Ordinal)) return ResolveBailingRate(m);
        if (p.Contains("volcengine", StringComparison.Ordinal) || p.Contains("doubao", StringComparison.Ordinal) || p.Contains("stepfun", StringComparison.Ordinal) || p.Contains("hunyuan", StringComparison.Ordinal) || p.Contains("xiaomi", StringComparison.Ordinal))
        {
            return new PricingRate(0.40, 0.08, 0.40, 1.60);
        }
        if (p.Contains("anthropic", StringComparison.Ordinal)) return ResolveClaudeRate(m);
        if (p.Contains("google", StringComparison.Ordinal)) return ResolveGeminiRate(m);
        if (p.Contains("openai", StringComparison.Ordinal)) return ResolveOpenAiRate(m);

        return FallbackRate;
    }

    private static PricingRate ResolveClaudeRate(string m)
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

    private static PricingRate ResolveDeepSeekRate(string m)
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

    private static PricingRate ResolveGlmRate(string m)
    {
        if (m.Contains("flash", StringComparison.Ordinal) || m.Contains("air", StringComparison.Ordinal) || m.Contains("lite", StringComparison.Ordinal))
        {
            return new PricingRate(0.14, 0.03, 0.14, 0.56);
        }

        return new PricingRate(0.60, 0.11, 0.60, 2.20);
    }

    private static PricingRate ResolveQwenRate(string m)
    {
        if (m.Contains("flash", StringComparison.Ordinal) || m.Contains("turbo", StringComparison.Ordinal) || m.Contains("lite", StringComparison.Ordinal))
        {
            return new PricingRate(0.15, 0.03, 0.15, 0.60);
        }

        if (m.Contains("max", StringComparison.Ordinal))
        {
            return new PricingRate(1.20, 0.24, 1.20, 4.80);
        }

        return new PricingRate(0.40, 0.08, 0.40, 1.60);
    }

    private static PricingRate ResolveBailingRate(string m)
    {
        if (m.Contains("flash", StringComparison.Ordinal) || m.Contains("lite", StringComparison.Ordinal) || m.Contains("mini", StringComparison.Ordinal))
        {
            return new PricingRate(0.14, 0.03, 0.14, 0.56);
        }

        return new PricingRate(0.40, 0.08, 0.40, 1.60);
    }

    private static PricingRate ResolveGeminiRate(string m)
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

    private static PricingRate ResolveOpenAiRate(string m)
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

    public static CostEstimate Estimate(
        string? modelName,
        string? providerHint,
        long uncachedInputTokens,
        long cacheReadTokens,
        long cacheWriteTokens,
        long outputTokens,
        ModelPrice? custom = null)
    {
        PricingRate rate = ResolveRate(modelName, providerHint);
        if (rate.IsFree)
        {
            return new CostEstimate(0.0, 0.0, IsFreeModel: true, IsFallbackRate: false);
        }

        if (custom != null)
            rate = new PricingRate(custom.Input, custom.Read, custom.Write, custom.Output);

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
            IsFallbackRate: rate.IsFallback, IsCustom: custom != null);
    }

    public static long GetDefaultContextWindow(string? modelName, string? providerHint = null)
    {
        if (!string.IsNullOrWhiteSpace(modelName))
        {
            long explicitCtx = ExtractExplicitContextWindow(modelName.Trim(), out _);
            if (explicitCtx > 0)
            {
                return explicitCtx;
            }
        }

        string m = (modelName ?? string.Empty).Trim().ToLowerInvariant();
        string p = (providerHint ?? string.Empty).Trim().ToLowerInvariant();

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

        if (m.Contains("kimi-k2", StringComparison.Ordinal)
            || m.Contains("qwen3", StringComparison.Ordinal)
            || m.Contains("minimax-m2", StringComparison.Ordinal)
            || m.Contains("glm-5", StringComparison.Ordinal)
            || m.Contains("glm-4.7", StringComparison.Ordinal)
            || m.Contains("glm-4.6", StringComparison.Ordinal))
        {
            return 200_000L;
        }

        if (m.Contains("claude", StringComparison.Ordinal)
            || m.Contains("gpt", StringComparison.Ordinal)
            || m.StartsWith("o1", StringComparison.Ordinal)
            || m.StartsWith("o3", StringComparison.Ordinal)
            || m.StartsWith("o4", StringComparison.Ordinal))
        {
            return 200_000L;
        }

        if (m.Contains("deepseek", StringComparison.Ordinal)
            || m.Contains("qwen", StringComparison.Ordinal)
            || m.Contains("kimi", StringComparison.Ordinal)
            || m.Contains("glm", StringComparison.Ordinal)
            || m.Contains("minimax", StringComparison.Ordinal)
            || m.Contains("doubao", StringComparison.Ordinal)
            || m.StartsWith("ling-", StringComparison.Ordinal)
            || m.StartsWith("ring-", StringComparison.Ordinal)
            || m.Contains("bailing", StringComparison.Ordinal))
        {
            return 128_000L;
        }

        if (p.Contains("anthropic", StringComparison.Ordinal) || p.Contains("openai", StringComparison.Ordinal))
        {
            return 200_000L;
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
