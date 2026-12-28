#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Tokra.Models;

namespace Tokra.Services;

/// <summary>
/// 第 0 级 0 Token 被动降智分析器：
/// 直接基于 CodexCollector 增量提取的最近活跃轮次样本 + 全历史模型统计 + 同档位个人满血基线，
/// 评估上下文窗口缩水、思考占比断崖下跌（Reasoning Collapse）与会话内缓存断裂。
/// </summary>
public static class CodexPassiveHealthAnalyzer
{
    private const long MinValidOutputTokens = 24;
    private const long CacheCliffThresholdTokens = 2000;
    private const long CacheCliffMaxGapMs = 180_000; // 3 分钟内（远小于 5 分钟 TTL）

    public static CodexHealthStateSnapshot BuildSnapshot(
        CodexEffectiveConfig effectiveConfig,
        TokenSnapshot? allTimeSnapshot,
        TokenSnapshot? todaySnapshot,
        IReadOnlyList<CodexPassiveTurnSample> recentSamples,
        CodexHealthStore store,
        string? probingModelName = null,
        DateTimeOffset? nowOverride = null,
        IReadOnlyList<CodexCatalogModel>? catalogModels = null,
        string? probingEffort = null,
        DateTimeOffset? probingStartedAt = null)
    {
        DateTimeOffset now = nowOverride ?? DateTimeOffset.Now;

        var historicalModels = new Dictionary<string, ModelUsageRow>(StringComparer.OrdinalIgnoreCase);
        if (allTimeSnapshot?.ByModel is not null)
        {
            foreach (var row in allTimeSnapshot.ByModel)
            {
                if (row.Tool == ToolSource.Codex && !string.IsNullOrWhiteSpace(row.ModelName))
                {
                    historicalModels[row.ModelName] = row;
                }
            }
        }

        // 从全历史会话里收集每个模型的最大真实观测上下文窗口
        var historicalMaxWindow = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var sessions = allTimeSnapshot?.Analytics?.SessionList;
        if (sessions is not null)
        {
            foreach (var s in sessions)
            {
                if (s.Tool != ToolSource.Codex || !s.ContextWindowObserved || string.IsNullOrWhiteSpace(s.ModelName) || s.ContextWindowTokens <= 0)
                {
                    continue;
                }

                string norm = ModelPricingService.NormalizeModelName(ToolSource.Codex, s.ModelName);
                if (!historicalMaxWindow.TryGetValue(norm, out long prev) || s.ContextWindowTokens > prev)
                {
                    historicalMaxWindow[norm] = s.ContextWindowTokens;
                }
            }
        }

        // 按归一化模型名分组最近轮次样本
        var samplesByModel = new Dictionary<string, List<CodexPassiveTurnSample>>(StringComparer.OrdinalIgnoreCase);
        foreach (var sample in recentSamples)
        {
            if (string.IsNullOrWhiteSpace(sample.ModelName))
            {
                continue;
            }

            string norm = ModelPricingService.NormalizeModelName(ToolSource.Codex, sample.ModelName);
            if (!samplesByModel.TryGetValue(norm, out var list))
            {
                list = new List<CodexPassiveTurnSample>(16);
                samplesByModel[norm] = list;
            }

            list.Add(sample with { ModelName = norm });
        }

        // 汇总所有需要展示健康状态的 Codex 模型名
        var allModelNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string m in historicalModels.Keys) allModelNames.Add(m);
        foreach (string m in samplesByModel.Keys) allModelNames.Add(m);
        if (todaySnapshot?.ByModel is not null)
        {
            foreach (var row in todaySnapshot.ByModel)
            {
                if (row.Tool == ToolSource.Codex && !string.IsNullOrWhiteSpace(row.ModelName))
                {
                    allModelNames.Add(row.ModelName);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(effectiveConfig.Model))
        {
            allModelNames.Add(ModelPricingService.NormalizeModelName(ToolSource.Codex, effectiveConfig.Model));
        }

        var allProbes = store.GetRecentProbes();
        var allBaselines = store.GetAllBaselines();

        // 同步纳入近期主动探针记录的模型，确保即便该模型暂无本地近期日志也能在 HUD 提权告警
        foreach (var probe in allProbes)
        {
            if (!string.IsNullOrWhiteSpace(probe.RequestedModel)
                && (now - probe.ProbedAt).TotalMinutes <= CodexModelHealthView.ActiveProbeFreshMinutes)
            {
                allModelNames.Add(ModelPricingService.NormalizeModelName(ToolSource.Codex, probe.RequestedModel));
            }
        }

        // 建立目录官方上下文窗口查找表（models_cache.json 给出的官方真实窗口）
        var mergedCatalog = catalogModels is { Count: > 0 }
            ? CodexConfigInspector.MergeModelCatalog(catalogModels, effectiveConfig, allModelNames)
            : CodexConfigInspector.MergeModelCatalog(Array.Empty<CodexCatalogModel>(), effectiveConfig, allModelNames);

        var catalogWindowMap = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var cm in mergedCatalog)
        {
            if (cm.ContextWindowTokens > 0)
            {
                catalogWindowMap[ModelPricingService.NormalizeModelName(ToolSource.Codex, cm.Slug)] = cm.ContextWindowTokens;
            }
        }

        var views = new Dictionary<string, CodexModelHealthView>(StringComparer.OrdinalIgnoreCase);
        foreach (string modelName in allModelNames)
        {
            samplesByModel.TryGetValue(modelName, out var modelSamples);
            historicalModels.TryGetValue(modelName, out var histRow);
            historicalMaxWindow.TryGetValue(modelName, out long histWin);
            catalogWindowMap.TryGetValue(modelName, out long catalogWin);

            string effectiveEffortForModel = ResolveModelEffort(modelName, effectiveConfig, modelSamples);
            var matchedBaseline = store.GetBaseline(modelName, effectiveEffortForModel, out bool isExactEffortBaseline);
            CodexFullBloodBaseline? exactBaseline = isExactEffortBaseline ? matchedBaseline : null;
            long lockedWindow = store.GetBaselineContextWindow(modelName);
            var latestProbe = store.GetLatestProbe(modelName);

            var passive = EvaluateModelPassive(
                modelName,
                effectiveConfig,
                modelSamples ?? (IReadOnlyList<CodexPassiveTurnSample>)Array.Empty<CodexPassiveTurnSample>(),
                histRow,
                histWin,
                exactBaseline,
                lockedWindow,
                catalogWin);

            bool isThisProbing = !string.IsNullOrWhiteSpace(probingModelName)
                && string.Equals(
                    ModelPricingService.NormalizeModelName(ToolSource.Codex, probingModelName),
                    modelName,
                    StringComparison.OrdinalIgnoreCase);

            views[modelName] = new CodexModelHealthView(
                ModelName: modelName,
                EffectiveConfig: effectiveConfig,
                Passive: passive,
                Baseline: exactBaseline,
                LatestProbe: latestProbe,
                IsProbing: isThisProbing);
        }

        var hudIndicator = ResolveHudIndicator(effectiveConfig, todaySnapshot, views, probingModelName, now);
        return new CodexHealthStateSnapshot(
            EffectiveConfig: effectiveConfig,
            ByModel: views,
            HudIndicator: hudIndicator,
            IsAnyProbing: !string.IsNullOrWhiteSpace(probingModelName),
            ProbingModelName: probingModelName,
            CatalogModels: mergedCatalog,
            RecentProbes: allProbes,
            AllBaselines: allBaselines,
            ProbingEffort: probingEffort,
            ProbingStartedAt: probingStartedAt);
    }

    public static CodexPassiveHealthSummary EvaluateModelPassive(
        string modelName,
        CodexEffectiveConfig effectiveConfig,
        IReadOnlyList<CodexPassiveTurnSample> rawSamples,
        ModelUsageRow? historicalRow,
        long historicalMaxWindow,
        CodexFullBloodBaseline? exactEffortBaseline,
        long lockedWindowFallback = 0,
        long catalogContextWindow = 0)
    {
        var ordered = rawSamples
            .OrderBy(s => s.TimestampUnixMs)
            .ToList();

        DateTimeOffset? latestAt = ordered.Count > 0 && ordered[^1].TimestampUnixMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(ordered[^1].TimestampUnixMs).ToLocalTime()
            : null;

        long latestWindow = 0;
        for (int i = ordered.Count - 1; i >= 0; i--)
        {
            if (ordered[i].ContextWindowTokens > 0)
            {
                latestWindow = ordered[i].ContextWindowTokens;
                break;
            }
        }

        // 仅记录真实观测过的窗口基准（锁定真实窗口 -> 全历史最大窗口 -> 样本内最大窗口），绝不固化静态猜测值
        long sampleMaxWindow = ordered.Count > 0 ? ordered.Max(s => s.ContextWindowTokens) : 0;
        long lockedWin = exactEffortBaseline is { ContextWindowTokens: > 0 }
            ? exactEffortBaseline.ContextWindowTokens
            : Math.Max(0, lockedWindowFallback);

        long realBaselineWindow = lockedWin > 0
            ? lockedWin
            : Math.Max(historicalMaxWindow, sampleMaxWindow);

        // 仅用于窗口缩水对比时的兜底阈值（不写入持久基线；优先采用 models_cache.json 标称窗口）
        long compareBaselineWindow = realBaselineWindow > 0
            ? realBaselineWindow
            : catalogContextWindow > 0
                ? catalogContextWindow
                : ModelPricingService.GetDefaultContextWindow(modelName, "OpenAI");

        // 统计同会话 3 分钟内前缀缓存无故归零次数（包含同毫秒/同秒先后落盘记录 gapMs >= 0）
        int cacheCliffCount = 0;
        for (int i = 1; i < ordered.Count; i++)
        {
            var prev = ordered[i - 1];
            var cur = ordered[i];
            if (string.IsNullOrEmpty(prev.SessionId) || !string.Equals(prev.SessionId, cur.SessionId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            long gapMs = cur.TimestampUnixMs - prev.TimestampUnixMs;
            if (gapMs >= 0 && gapMs <= CacheCliffMaxGapMs
                && prev.CacheReadTokens >= CacheCliffThresholdTokens
                && cur.CacheReadTokens == 0
                && cur.InputTokens >= CacheCliffThresholdTokens)
            {
                cacheCliffCount++;
            }
        }

        // 仅保留有效生成轮次，避免极短 tool call 确认造成误报
        string? sampleEffort = ordered.LastOrDefault(s => !string.IsNullOrWhiteSpace(s.Effort))?.Effort;
        var validTurns = ordered.Where(s => s.ReasoningReported && s.OutputTokens >= MinValidOutputTokens &&
            (string.IsNullOrWhiteSpace(sampleEffort) || string.Equals(sampleEffort, s.Effort, StringComparison.OrdinalIgnoreCase))).ToList();
        var recentWindowTurns = validTurns.Count > 5
            ? validTurns.GetRange(validTurns.Count - 5, 5)
            : validTurns;

        long recentOutSum = recentWindowTurns.Sum(t => t.OutputTokens);
        long recentReasonSum = recentWindowTurns.Sum(t => t.ReasoningTokens);
        double recentShare = recentOutSum > 0
            ? Math.Clamp((double)recentReasonSum / recentOutSum, 0.0, 1.0)
            : 0.0;

        string latestObservedEffort = string.Empty;
        for (int i = ordered.Count - 1; i >= 0; i--)
        {
            if (!string.IsNullOrWhiteSpace(ordered[i].Effort))
            {
                latestObservedEffort = ordered[i].Effort.Trim();
                break;
            }
        }

        string effectiveEffort = !string.IsNullOrWhiteSpace(latestObservedEffort)
            ? latestObservedEffort
            : effectiveConfig.ReasoningEffort;

        bool explicitNoReasoning = string.Equals(effectiveEffort, "none", StringComparison.OrdinalIgnoreCase);
        bool explicitLowEffort = string.Equals(effectiveEffort, "low", StringComparison.OrdinalIgnoreCase)
            || string.Equals(effectiveEffort, "minimal", StringComparison.OrdinalIgnoreCase);

        // 计算历史基准思考占比（仅同 effort 锁定基线可覆盖，避免 high 基线误杀 low 档）
        double historicalShare = 0.0;
        bool hasExactLockedShare = exactEffortBaseline is { ReferencePassiveReasoningShare: >= 0.05 };
        if (hasExactLockedShare)
        {
            historicalShare = Math.Clamp(exactEffortBaseline!.ReferencePassiveReasoningShare, 0.0, 1.0);
        }
        else if (!explicitLowEffort && historicalRow is { Calls: >= 6, OutputTokens: >= 800 })
        {
            historicalShare = Math.Clamp(historicalRow.ReasoningShare, 0.0, 1.0);
        }
        else if (validTurns.Count >= 6)
        {
            var early = validTurns.Take(validTurns.Count / 2);
            long eOut = early.Sum(t => t.OutputTokens);
            long eReas = early.Sum(t => t.ReasoningTokens);
            if (eOut > 0)
            {
                historicalShare = Math.Clamp((double)eReas / eOut, 0.0, 1.0);
            }
        }

        // 判定 1：上下文窗口明显缩水（以被动 rollout 实测窗口为核心依据）
        if (compareBaselineWindow >= 200_000 && latestWindow > 0 && latestWindow < compareBaselineWindow * 0.70)
        {
            string winReason = $"实测上下文窗口 {FormatWindowK(latestWindow)} 低于基准 {FormatWindowK(compareBaselineWindow)}，疑似发生模型路由回退";
            return new CodexPassiveHealthSummary(
                ModelName: modelName,
                Level: CodexHealthLevel.Suspected,
                ShortStatus: "窗口缩水",
                Reason: winReason,
                RecentReasoningShare: recentShare,
                HistoricalReasoningShare: historicalShare,
                LatestContextWindow: latestWindow,
                BaselineContextWindow: realBaselineWindow,
                RecentSampleCount: recentWindowTurns.Count,
                ConsecutiveLowReasoningTurns: 0,
                CacheCliffCount: cacheCliffCount,
                LatestActivityAt: latestAt,
                LatestObservedEffort: latestObservedEffort);
        }

        // 判定 2：推理模型思考占比断崖式下跌
        int consecutiveLow = 0;
        bool canCompareReasoning = !explicitNoReasoning
            && (!explicitLowEffort || hasExactLockedShare)
            && historicalShare >= 0.25
            && validTurns.Count >= 3;

        if (canCompareReasoning)
        {
            double lowTurnThreshold = Math.Max(0.08, historicalShare * 0.30);
            for (int i = validTurns.Count - 1; i >= 0; i--)
            {
                if (validTurns[i].ReasoningShare < lowTurnThreshold)
                {
                    consecutiveLow++;
                }
                else
                {
                    break;
                }
            }

            bool sustainedDrop = consecutiveLow >= 3
                || (recentWindowTurns.Count >= 4 && recentShare < Math.Min(0.16, historicalShare * 0.32));

            if (sustainedDrop)
            {
                string cliffSuffix = cacheCliffCount >= 2 ? $"，且会话内缓存异常断崖 {cacheCliffCount} 次" : string.Empty;
                string reason = $"近 {recentWindowTurns.Count} 轮思考占比 {recentShare * 100.0:0.0}%（历史基准 {historicalShare * 100.0:0.0}%）{cliffSuffix}";
                return new CodexPassiveHealthSummary(
                    ModelName: modelName,
                    Level: CodexHealthLevel.Suspected,
                    ShortStatus: "疑似缩水",
                    Reason: reason,
                    RecentReasoningShare: recentShare,
                    HistoricalReasoningShare: historicalShare,
                    LatestContextWindow: latestWindow,
                    BaselineContextWindow: realBaselineWindow,
                    RecentSampleCount: recentWindowTurns.Count,
                    ConsecutiveLowReasoningTurns: consecutiveLow,
                    CacheCliffCount: cacheCliffCount,
                    LatestActivityAt: latestAt,
                    LatestObservedEffort: latestObservedEffort);
            }
        }

        // 样本充足且无异常 -> 健康
        if (recentWindowTurns.Count >= 2)
        {
            string shareInfo = historicalShare > 0.01
                ? $"近期思考占比 {recentShare * 100.0:0.0}%（基准 {historicalShare * 100.0:0.0}%）"
                : explicitLowEffort
                    ? $"低思考档位 ({effectiveEffort}) · 近期思考占比 {recentShare * 100.0:0.0}%"
                    : $"近期思考占比 {recentShare * 100.0:0.0}%";
            string cliffNote = cacheCliffCount >= 2 ? $" · 缓存切流 {cacheCliffCount} 次" : string.Empty;
            return new CodexPassiveHealthSummary(
                ModelName: modelName,
                Level: CodexHealthLevel.Healthy,
                ShortStatus: "思考正常",
                Reason: shareInfo + cliffNote,
                RecentReasoningShare: recentShare,
                HistoricalReasoningShare: historicalShare,
                LatestContextWindow: latestWindow,
                BaselineContextWindow: realBaselineWindow,
                RecentSampleCount: recentWindowTurns.Count,
                ConsecutiveLowReasoningTurns: consecutiveLow,
                CacheCliffCount: cacheCliffCount,
                LatestActivityAt: latestAt,
                LatestObservedEffort: latestObservedEffort);
        }

        string fallbackInfo = historicalRow is { Calls: > 0 }
            ? $"历史累计 {historicalRow.Calls:N0} 次调用 · 平均思考占比 {historicalRow.ReasoningShare * 100.0:0.0}%"
            : "近期活跃轮次较少，可点击右侧按钮主动验真";

        return new CodexPassiveHealthSummary(
            ModelName: modelName,
            Level: CodexHealthLevel.Unknown,
            ShortStatus: "待验真",
            Reason: fallbackInfo,
            RecentReasoningShare: recentShare,
            HistoricalReasoningShare: historicalShare,
            LatestContextWindow: latestWindow,
            BaselineContextWindow: realBaselineWindow,
            RecentSampleCount: recentWindowTurns.Count,
            ConsecutiveLowReasoningTurns: 0,
            CacheCliffCount: cacheCliffCount,
            LatestActivityAt: latestAt,
            LatestObservedEffort: latestObservedEffort);
    }

    private static string ResolveModelEffort(
        string modelName,
        CodexEffectiveConfig config,
        List<CodexPassiveTurnSample>? samples)
    {
        if (samples is { Count: > 0 })
        {
            for (int i = samples.Count - 1; i >= 0; i--)
            {
                if (!string.IsNullOrWhiteSpace(samples[i].Effort))
                {
                    return samples[i].Effort.Trim();
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(config.Model)
            && string.Equals(
                ModelPricingService.NormalizeModelName(ToolSource.Codex, config.Model),
                modelName,
                StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(config.ReasoningEffort) ? "medium" : config.ReasoningEffort.Trim();
        }

        return "medium";
    }

    private static CodexHudHealthIndicator ResolveHudIndicator(
        CodexEffectiveConfig config,
        TokenSnapshot? todaySnapshot,
        IReadOnlyDictionary<string, CodexModelHealthView> views,
        string? probingModelName,
        DateTimeOffset now)
    {
        if (!string.IsNullOrWhiteSpace(probingModelName))
        {
            return new CodexHudHealthIndicator(
                Level: CodexHealthLevel.Unknown,
                ModelName: probingModelName,
                ShortTag: "快检中",
                HoverHint: $"正在无痕验真 {probingModelName}...",
                IsProbing: true);
        }

        string? focusModel = null;
        if (todaySnapshot?.Analytics is { LastActivityTool: ToolSource.Codex } a && !string.IsNullOrWhiteSpace(a.LastActivityModelName))
        {
            focusModel = a.LastActivityModelName;
        }
        else if (!string.IsNullOrWhiteSpace(config.Model))
        {
            focusModel = ModelPricingService.NormalizeModelName(ToolSource.Codex, config.Model);
        }

        CodexModelHealthView? candidate = null;
        if (!string.IsNullOrWhiteSpace(focusModel) && views.TryGetValue(focusModel, out var focused))
        {
            candidate = focused;
        }

        // 若任意其他近期活跃 Codex 模型已出现实锤异常或疑似缩水，优先提权提示最高风险项
        CodexModelHealthView? highestAlert = views.Values
            .Where(v => v.GetEffectiveLevelAt(now) is CodexHealthLevel.Degraded or CodexHealthLevel.Suspected)
            .OrderByDescending(v => v.GetEffectiveLevelAt(now))
            .ThenByDescending(v => v.LatestProbe?.ProbedAt ?? v.Passive?.LatestActivityAt ?? DateTimeOffset.MinValue)
            .FirstOrDefault();

        if (highestAlert is not null
            && (candidate is null || highestAlert.GetEffectiveLevelAt(now) > candidate.GetEffectiveLevelAt(now)))
        {
            candidate = highestAlert;
        }

        if (candidate is null)
        {
            return CodexHudHealthIndicator.None;
        }

        CodexHealthLevel level = candidate.GetEffectiveLevelAt(now);
        if (level == CodexHealthLevel.Unknown)
        {
            return CodexHudHealthIndicator.None;
        }

        string shortTag = level switch
        {
            CodexHealthLevel.Degraded => "路由异常",
            CodexHealthLevel.Suspected => "疑似缩水",
            CodexHealthLevel.Healthy => candidate.LatestProbe is { Succeeded: true } p
                && (now - p.ProbedAt).TotalMinutes <= CodexModelHealthView.ActiveProbeFreshMinutes
                ? "已验真"
                : "正常",
            _ => string.Empty
        };

        string? activeHeadline = candidate.LatestProbe is { Succeeded: true } latest &&
            (now - latest.ProbedAt).TotalMinutes <= CodexModelHealthView.ActiveProbeFreshMinutes
            ? latest.Headline : null;
        string hint = level switch
        {
            CodexHealthLevel.Degraded => $"{candidate.ModelName}：{activeHeadline ?? candidate.Passive?.Reason ?? "检测到路由异常"}（可打开主窗口「模型体检」复测）",
            CodexHealthLevel.Suspected => $"{candidate.ModelName}：{activeHeadline ?? candidate.Passive?.Reason ?? "思考水位偏低"}（可打开主窗口「模型体检」验真）",
            CodexHealthLevel.Healthy => $"{candidate.ModelName}：{activeHeadline ?? candidate.Passive?.Reason ?? "思考与路由正常"}",
            _ => string.Empty
        };

        return new CodexHudHealthIndicator(
            Level: level,
            ModelName: candidate.ModelName,
            ShortTag: shortTag,
            HoverHint: hint,
            IsProbing: false);
    }

    private static string FormatWindowK(long tokens)
    {
        if (tokens >= 1_000_000)
        {
            return $"{tokens / 1_000_000.0:0.##}M";
        }

        return $"{tokens / 1000.0:0}K";
    }
}
