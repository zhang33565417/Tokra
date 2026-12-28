#nullable enable

using System;
using System.Collections.Generic;
using Tokra.Services;

namespace Tokra.Models;

/// <summary>
/// Codex 路由与思考健康等级。
/// </summary>
public enum CodexHealthLevel
{
    Unknown = 0,
    Healthy = 1,
    Suspected = 2,
    Degraded = 3
}

/// <summary>
/// 本机 %USERPROFILE%\.codex 只读配置快照（绝不存储任何 API Key 或 OAuth Token 明文）。
/// </summary>
public sealed record CodexEffectiveConfig(
    string Model,
    string ReasoningEffort,
    string ServiceTier,
    string ModelProvider,
    string AuthMode,
    string? CodexExePath,
    string ConfigPath,
    bool ConfigFound,
    bool HasCustomBaseUrl = false,
    string ActiveProfile = "")
{
    public bool HasCustomProvider =>
        !string.IsNullOrWhiteSpace(ModelProvider)
        && !string.Equals(ModelProvider, "openai", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 只要配置了非默认 model_provider、自定义 openai_base_url、或激活了带自定义路由的 profile，
    /// 即视为走自定义代理/网关路由，不可用 --ignore-user-config 洗掉用户网关配置。
    /// </summary>
    public bool UsesCustomRouting => HasCustomProvider || HasCustomBaseUrl;

    public string ChannelDisplayLabel
    {
        get
        {
            if (HasCustomProvider)
            {
                return $"自定义代理 · {ModelProvider}";
            }

            if (HasCustomBaseUrl)
            {
                return "自定义代理 · BaseURL";
            }

            if (string.Equals(AuthMode, "chatgpt", StringComparison.OrdinalIgnoreCase))
            {
                return "ChatGPT OAuth";
            }

            if (string.Equals(AuthMode, "api_key", StringComparison.OrdinalIgnoreCase))
            {
                return "OpenAI API Key";
            }

            return "Codex 默认通道";
        }
    }

    public static CodexEffectiveConfig Empty(string configPath) => new(
        Model: string.Empty,
        ReasoningEffort: "medium",
        ServiceTier: "default",
        ModelProvider: string.Empty,
        AuthMode: "unknown",
        CodexExePath: null,
        ConfigPath: configPath,
        ConfigFound: false,
        HasCustomBaseUrl: false,
        ActiveProfile: string.Empty);
}

/// <summary>
/// 从最近活跃 Codex JSONL 日志中轻量提取的单轮遥测样本（用于 0 Token 被动异常雷达）。
/// </summary>
public sealed record CodexPassiveTurnSample(
    long TimestampUnixMs,
    string SessionId,
    string ModelName,
    string Effort,
    long ContextWindowTokens,
    long InputTokens,
    long CacheReadTokens,
    long OutputTokens,
    long ReasoningTokens,
    bool ReasoningReported = true)
{
    public double ReasoningShare => OutputTokens > 0
        ? Math.Clamp((double)ReasoningTokens / OutputTokens, 0.0, 1.0)
        : 0.0;
}

/// <summary>
/// 单模型的 0 Token 被动健康评估结论。
/// </summary>
public sealed record CodexPassiveHealthSummary(
    string ModelName,
    CodexHealthLevel Level,
    string ShortStatus,
    string Reason,
    double RecentReasoningShare,
    double HistoricalReasoningShare,
    long LatestContextWindow,
    long BaselineContextWindow,
    int RecentSampleCount,
    int ConsecutiveLowReasoningTurns,
    int CacheCliffCount,
    DateTimeOffset? LatestActivityAt,
    string LatestObservedEffort = "");

/// <summary>
/// 单次复合微探针中的子项判分明细。
/// </summary>
public sealed record CodexProbeCaseResult(
    string Code,
    string Name,
    bool Passed,
    string Expected,
    string Actual);

/// <summary>
/// 手动点击触发的单次复合微探针实测结果。
/// </summary>
public sealed record CodexProbeResult(
    DateTimeOffset ProbedAt,
    string RequestedModel,
    string ConfiguredEffort,
    string ServiceTier,
    string ChannelLabel,
    bool Succeeded,
    string? ErrorMessage,
    CodexHealthLevel Verdict,
    string Headline,
    string DetailSummary,
    long ObservedContextWindow,
    long InputTokens,
    long CachedInputTokens,
    long OutputTokens,
    long ReasoningTokens,
    long ElapsedMs,
    int PassedChecks,
    int TotalChecks,
    IReadOnlyList<CodexProbeCaseResult> Cases,
    string RawReplyPreview,
    bool UsedBaselineComparison,
    double? ReasoningRatioVsBaseline,
    bool? ReasoningReported = null);

/// <summary>
/// 用户手动锁定（或由满血验真保存）的个人满血基线。
/// </summary>
public sealed record CodexFullBloodBaseline(
    string ModelName,
    string ReasoningEffort,
    DateTimeOffset SavedAt,
    long ContextWindowTokens,
    long ReferenceProbeReasoningTokens,
    double ReferencePassiveReasoningShare,
    long ReferenceElapsedMs,
    string SourceNote);

/// <summary>
/// 锁定个人满血基线的结果（区分成功、被残血拦截、落盘失败）。
/// </summary>
public sealed record CodexBaselineLockOutcome(
    bool Succeeded,
    CodexFullBloodBaseline? Baseline,
    string Message);

/// <summary>
/// 聚合给 UI 层（总览模型行/抽屉）的单个 Codex 模型完整健康视图。
/// </summary>
public sealed record CodexModelHealthView(
    string ModelName,
    CodexEffectiveConfig EffectiveConfig,
    CodexPassiveHealthSummary? Passive,
    CodexFullBloodBaseline? Baseline,
    CodexProbeResult? LatestProbe,
    bool IsProbing)
{
    public const double ActiveProbeFreshMinutes = 45.0;

    public CodexHealthLevel EffectiveLevel => GetEffectiveLevelAt(DateTimeOffset.Now);

    public CodexHealthLevel GetEffectiveLevelAt(DateTimeOffset now)
    {
        if (LatestProbe is { Succeeded: true } p
            && (now - p.ProbedAt).TotalMinutes <= ActiveProbeFreshMinutes)
        {
            return p.Verdict;
        }

        return Passive?.Level ?? CodexHealthLevel.Unknown;
    }

    public string BadgeText => GetBadgeTextAt(DateTimeOffset.Now);

    public string GetBadgeTextAt(DateTimeOffset now)
    {
        if (IsProbing)
        {
            return "验真中";
        }

        CodexHealthLevel level = GetEffectiveLevelAt(now);
        return level switch
        {
            CodexHealthLevel.Healthy => LatestProbe is { Succeeded: true } p && (now - p.ProbedAt).TotalMinutes <= ActiveProbeFreshMinutes
                ? "已验真"
                : "正常",
            CodexHealthLevel.Suspected => "疑似缩水",
            CodexHealthLevel.Degraded => "路由异常",
            _ => string.Empty
        };
    }
}

/// <summary>
/// 从本机 %USERPROFILE%\.codex\models_cache.json、config.toml 与本地日志合并出的可选 Codex 模型条目。
/// </summary>
public sealed record CodexCatalogModel(
    string Slug,
    string DisplayName,
    string Family,
    bool IsHidden,
    int Priority,
    long ContextWindowTokens,
    string DefaultReasoningLevel,
    IReadOnlyList<string> SupportedReasoningLevels,
    bool IsFromCache,
    bool IsConfiguredDefault);

/// <summary>
/// 给桌面悬浮窗消费的极简 Codex 健康状态摘要。
/// </summary>
public sealed record CodexHudHealthIndicator(
    CodexHealthLevel Level,
    string ModelName,
    string ShortTag,
    string HoverHint,
    bool IsProbing)
{
    public static CodexHudHealthIndicator None { get; } = new(
        CodexHealthLevel.Unknown,
        string.Empty,
        string.Empty,
        string.Empty,
        IsProbing: false);
}

/// <summary>
/// 整个 Tokra 运行态共享的 Codex 健康快照（按模型索引 + 模型目录 + 跨模型实测对比记录 + 全部基线）。
/// </summary>
public sealed record CodexHealthStateSnapshot(
    CodexEffectiveConfig EffectiveConfig,
    IReadOnlyDictionary<string, CodexModelHealthView> ByModel,
    CodexHudHealthIndicator HudIndicator,
    bool IsAnyProbing,
    string? ProbingModelName,
    IReadOnlyList<CodexCatalogModel>? CatalogModels = null,
    IReadOnlyList<CodexProbeResult>? RecentProbes = null,
    IReadOnlyList<CodexFullBloodBaseline>? AllBaselines = null,
    string? ProbingEffort = null,
    DateTimeOffset? ProbingStartedAt = null)
{
    public IReadOnlyList<CodexCatalogModel> Catalog => CatalogModels ?? Array.Empty<CodexCatalogModel>();
    public IReadOnlyList<CodexProbeResult> Probes => RecentProbes ?? Array.Empty<CodexProbeResult>();
    public IReadOnlyList<CodexFullBloodBaseline> Baselines => AllBaselines ?? Array.Empty<CodexFullBloodBaseline>();

    public bool HasAlert => HudIndicator.Level is CodexHealthLevel.Suspected or CodexHealthLevel.Degraded;

    public static CodexHealthStateSnapshot Empty { get; } = new(
        CodexEffectiveConfig.Empty(string.Empty),
        new Dictionary<string, CodexModelHealthView>(StringComparer.OrdinalIgnoreCase),
        CodexHudHealthIndicator.None,
        IsAnyProbing: false,
        ProbingModelName: null,
        CatalogModels: Array.Empty<CodexCatalogModel>(),
        RecentProbes: Array.Empty<CodexProbeResult>(),
        AllBaselines: Array.Empty<CodexFullBloodBaseline>(),
        ProbingEffort: null,
        ProbingStartedAt: null);

    public CodexModelHealthView? TryGetModel(string modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return null;
        }

        string trimmed = modelName.Trim();
        if (ByModel.TryGetValue(trimmed, out var direct))
        {
            return direct;
        }

        string normalized = ModelPricingService.NormalizeModelName(ToolSource.Codex, trimmed);
        if (!string.Equals(normalized, trimmed, StringComparison.OrdinalIgnoreCase)
            && ByModel.TryGetValue(normalized, out var normMatch))
        {
            return normMatch;
        }

        return null;
    }

    public CodexCatalogModel? TryGetCatalogModel(string modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return null;
        }

        string trimmed = modelName.Trim();
        string norm = ModelPricingService.NormalizeModelName(ToolSource.Codex, trimmed);
        foreach (var item in Catalog)
        {
            if (string.Equals(item.Slug, trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.Slug, norm, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }
        }

        return null;
    }

    public CodexFullBloodBaseline? TryGetBaseline(string modelName, string? effort, out bool isExactEffort)
    {
        isExactEffort = false;
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return null;
        }

        string normModel = ModelPricingService.NormalizeModelName(ToolSource.Codex, modelName).Trim();
        string normEffort = string.IsNullOrWhiteSpace(effort) ? "medium" : effort.Trim();

        CodexFullBloodBaseline? fallback = null;
        foreach (var b in Baselines)
        {
            string bModel = ModelPricingService.NormalizeModelName(ToolSource.Codex, b.ModelName).Trim();
            if (!string.Equals(bModel, normModel, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(b.ReasoningEffort?.Trim(), normEffort, StringComparison.OrdinalIgnoreCase))
            {
                isExactEffort = true;
                return b;
            }

            if (fallback is null || b.SavedAt > fallback.SavedAt)
            {
                fallback = b;
            }
        }

        return fallback;
    }

    public bool HasAnyBaselineForModel(string modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return false;
        }

        string normModel = ModelPricingService.NormalizeModelName(ToolSource.Codex, modelName).Trim();
        foreach (var b in Baselines)
        {
            string bModel = ModelPricingService.NormalizeModelName(ToolSource.Codex, b.ModelName).Trim();
            if (string.Equals(bModel, normModel, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
