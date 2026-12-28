#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Tokra.Collectors;
using Tokra.Models;

namespace Tokra.Services;

/// <summary>
/// Orchestrates parallel collection across Antigravity, Codex, and DSH+Magpie,
/// caches normalized hourly usage events in memory, and builds time-sliced,
/// tool-filterable TokenSnapshots with real hourly/daily analytics and cost estimates.
/// </summary>
public sealed partial class TokenAggregatorService
{
    private static readonly ToolSource[] OrderedTools =
    {
        ToolSource.Antigravity,
        ToolSource.Codex,
        ToolSource.Dsh,
        ToolSource.ClaudeCode
    };

    private readonly AntigravityCollector _antigravityCollector;
    private readonly CodexCollector _codexCollector;
    private readonly DshMagpieCollector _dshMagpieCollector;
    private readonly ClaudeCodeCollector _claudeCodeCollector;
    private readonly CollectorIndexCache? _indexCache;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private volatile CachedDataset _dataset;

    public bool LastRefreshHadHeavyParse { get; private set; }

    private readonly Dictionary<string, ModelPrice> _prices;
    private readonly Dictionary<string, int> _cacheSeconds;
    private readonly int _defaultCacheSeconds;
    private readonly string? _configurationWarning;

    public TokenAggregatorService() : this(AnalysisOptions.Load()) { }

    public TokenAggregatorService(AnalysisOptions options)
        : this(options.ResolvePaths(), new CollectorIndexCache(), options)
    {
    }

    public TokenAggregatorService(DataSourcePaths paths)
        : this(paths, indexCache: null)
    {
    }

    public TokenAggregatorService(DataSourcePaths paths, CollectorIndexCache? indexCache, AnalysisOptions? options = null)
    {
        options ??= new();
        options.Validate();
        _configurationWarning = options.Warning;
        _prices = new(options.Prices, StringComparer.OrdinalIgnoreCase);
        _cacheSeconds = new(options.CacheSeconds, StringComparer.OrdinalIgnoreCase);
        _defaultCacheSeconds = options.DefaultCacheSeconds;
        var effectivePaths = paths ?? DataSourcePaths.CreateDefault();
        _indexCache = indexCache;
        _antigravityCollector = new AntigravityCollector(
            effectivePaths.AntigravityConversationsDir,
            indexCache,
            effectivePaths.AntigravitySummariesDbPath);
        _codexCollector = new CodexCollector(
            effectivePaths.CodexSessionsDir,
            effectivePaths.CodexArchivedSessionsDir,
            indexCache,
            effectivePaths.CodexSessionIndexPath);
        _dshMagpieCollector = new DshMagpieCollector(
            effectivePaths.DshLedgerPath,
            effectivePaths.MagpieUsagePath,
            indexCache);
        _claudeCodeCollector = new ClaudeCodeCollector(
            effectivePaths.ClaudeProjectsDir,
            effectivePaths.ClaudeSessionsDir,
            effectivePaths.ClaudeHistoryPath,
            effectivePaths.ClaudeStatsCachePath,
            effectivePaths.MagpieUsagePath,
            indexCache);

        _dataset = new CachedDataset(
            Events: Array.Empty<UsageEvent>(),
            Sessions: Array.Empty<CollectorSessionData>(),
            Diagnostics: Array.Empty<SourceDiagnostic>(),
            Warnings: Array.Empty<string>(),
            RefreshedAt: DateTimeOffset.Now,
            TotalElapsedMs: 0);
    }

    public Task<TokenSnapshot> RefreshAsync(TimeRangePreset range, CancellationToken cancellationToken = default)
        => RefreshAsync(range, toolFilter: null, cancellationToken);

    public async Task<TokenSnapshot> RefreshAsync(
        TimeRangePreset range,
        ToolSource? toolFilter,
        CancellationToken cancellationToken = default)
    {
        if (range == TimeRangePreset.Custom)
            throw new ArgumentException("自定义日期请先刷新 Today，再调用 QueryPeriod(from, to, tool)。", nameof(range));
        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var sw = Stopwatch.StartNew();

            var agTask = Task.Run(() => _antigravityCollector.Collect(cancellationToken), cancellationToken);
            var codexTask = Task.Run(() => _codexCollector.Collect(cancellationToken), cancellationToken);
            var dshTask = Task.Run(() => _dshMagpieCollector.Collect(cancellationToken), cancellationToken);
            var claudeTask = Task.Run(() => _claudeCodeCollector.Collect(cancellationToken), cancellationToken);

            var results = await Task.WhenAll(agTask, codexTask, dshTask, claudeTask).ConfigureAwait(false);
            sw.Stop();

            int totalEventCount = 0;
            int totalSessionCount = 0;
            foreach (var r in results)
            {
                totalEventCount += r.Events.Count;
                if (r.Sessions is not null)
                {
                    totalSessionCount += r.Sessions.Count;
                }
            }

            var combinedEvents = new List<UsageEvent>(totalEventCount);
            var combinedSessions = new List<CollectorSessionData>(totalSessionCount);
            var diagnostics = new List<SourceDiagnostic>(results.Length);
            var warnings = new List<string>();
            if (_configurationWarning != null) warnings.Add(_configurationWarning);

            foreach (var r in results)
            {
                if (r.Events.Count > 0)
                {
                    combinedEvents.AddRange(r.Events);
                }

                if (r.Sessions is { Count: > 0 })
                {
                    combinedSessions.AddRange(r.Sessions);
                }

                diagnostics.Add(r.Diagnostic);
                if (r.Warnings.Count > 0)
                {
                    warnings.AddRange(r.Warnings);
                }
            }

            var newDataset = new CachedDataset(
                Events: combinedEvents,
                Sessions: combinedSessions,
                Diagnostics: diagnostics,
                Warnings: warnings,
                RefreshedAt: DateTimeOffset.Now,
                TotalElapsedMs: sw.ElapsedMilliseconds);

            _dataset = newDataset;
            LastRefreshHadHeavyParse =
                _antigravityCollector.LastRunHadHeavyParse ||
                _codexCollector.LastRunHadHeavyParse ||
                _dshMagpieCollector.LastRunHadHeavyParse ||
                _claudeCodeCollector.LastRunHadHeavyParse;
            _indexCache?.Flush(forceImmediate: false);
            return BuildSnapshot(newDataset, range, toolFilter, nowOverride: null);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public void FlushIndexCache()
    {
        _indexCache?.Flush(forceImmediate: true);
    }

    public IReadOnlyList<CodexPassiveTurnSample> GetCodexRecentTurnSamples(int maxFiles = 18, int maxSamplesPerFile = 18)
    {
        return _codexCollector.CollectRecentTurnSamples(maxFiles, maxSamplesPerFile);
    }

    public TokenSnapshot QueryCached(TimeRangePreset range)
    {
        return BuildSnapshot(_dataset, range, toolFilter: null, nowOverride: null);
    }

    public TokenSnapshot QueryCached(TimeRangePreset range, ToolSource? toolFilter)
    {
        return BuildSnapshot(_dataset, range, toolFilter, nowOverride: null);
    }

    internal TokenSnapshot QueryCachedAt(TimeRangePreset range, ToolSource? toolFilter, DateTimeOffset nowOverride)
    {
        return BuildSnapshot(_dataset, range, toolFilter, nowOverride);
    }

    public TokenSnapshot GetTodaySnapshot()
    {
        return BuildSnapshot(_dataset, TimeRangePreset.Today, toolFilter: null, nowOverride: null);
    }

    public static string FormatTokens(long value, TokenUnitMode unitMode = TokenUnitMode.English)
    {
        if (value == 0)
        {
            return "0";
        }

        string sign = value < 0 ? "-" : string.Empty;
        double abs = Math.Abs((double)value);

        if (unitMode == TokenUnitMode.Chinese)
        {
            if (abs >= 100_000_000.0)
            {
                return $"{sign}{(abs / 100_000_000.0).ToString("0.00", CultureInfo.InvariantCulture)}亿";
            }

            if (abs >= 10_000.0)
            {
                return $"{sign}{(abs / 10_000.0).ToString("0.0", CultureInfo.InvariantCulture)}万";
            }

            return value.ToString(CultureInfo.InvariantCulture);
        }

        if (abs >= 1_000_000_000.0)
        {
            return $"{sign}{(abs / 1_000_000_000.0).ToString("0.00", CultureInfo.InvariantCulture)}B";
        }

        if (abs >= 1_000_000.0)
        {
            return $"{sign}{(abs / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture)}M";
        }

        if (abs >= 1_000.0)
        {
            return $"{sign}{(abs / 1_000.0).ToString("0.0", CultureInfo.InvariantCulture)}K";
        }

        return value.ToString(CultureInfo.InvariantCulture);
    }

    public static string FormatPercent(double ratio)
    {
        if (double.IsNaN(ratio) || double.IsInfinity(ratio))
        {
            return "0.0%";
        }

        double clamped = Math.Clamp(ratio, 0.0, 1.0);
        return $"{(clamped * 100.0).ToString("0.0", CultureInfo.InvariantCulture)}%";
    }

    private ModelPricingService.CostEstimate Estimate(string model, string provider,
        long input, long read, long write, long output)
    {
        _prices.TryGetValue(model, out var custom);
        return ModelPricingService.Estimate(model, provider, input, read, write, output, custom);
    }

    private TokenSnapshot BuildSnapshot(
        CachedDataset dataset,
        TimeRangePreset range,
        ToolSource? toolFilter,
        DateTimeOffset? nowOverride,
        DateOnly? from = null, DateOnly? to = null)
    {
        DateTimeOffset nowLocal = (nowOverride ?? DateTimeOffset.Now).ToLocalTime();
        DateTime localToday = nowLocal.Date;
        if (range == TimeRangePreset.Custom && (from is null || to is null || from > to))
            throw new ArgumentException("请指定有效起止日期");
        DateTime rangeEnd = to?.ToDateTime(TimeOnly.MinValue) ?? localToday;
        DateTime minLocalDate = range switch
        {
            TimeRangePreset.Today => localToday,
            TimeRangePreset.Last7Days => localToday.AddDays(-6),
            TimeRangePreset.Last30Days => localToday.AddDays(-29),
            TimeRangePreset.AllTime => DateTime.MinValue,
            TimeRangePreset.Custom => from!.Value.ToDateTime(TimeOnly.MinValue),
            _ => localToday
        };
        DateTime minHeatmapDate = localToday.AddDays(-363);

        DateTime nowHourStart = new(nowLocal.Year, nowLocal.Month, nowLocal.Day, nowLocal.Hour, 0, 0, DateTimeKind.Local);
        DateTime rolling5hStart = nowHourStart.AddHours(-4);
        DateTime prevHourStart = nowHourStart.AddHours(-1);

        var toolAccum = new Dictionary<ToolSource, Accumulator>(OrderedTools.Length);
        var toolLastActivity = new Dictionary<ToolSource, DateTimeOffset?>(OrderedTools.Length);
        foreach (var tool in OrderedTools)
        {
            toolAccum[tool] = new Accumulator(DataSourcePaths.GetToolDisplayName(tool), string.Empty);
            toolLastActivity[tool] = null;
        }

        var modelAccum = new Dictionary<ModelKey, Accumulator>();
        var allTimeModelAccum = new Dictionary<ModelKey, Accumulator>();

        var hourlyAccum = new HourAcc[24];
        for (int h = 0; h < 24; h++)
        {
            hourlyAccum[h] = new HourAcc();
        }

        var heatmapDailyAccum = new Dictionary<int, DailyAcc>();
        var rangeDailyAccum = new Dictionary<int, DailyAcc>();

        long totalCalls = 0;
        long totalUncached = 0;
        long totalCacheRead = 0;
        long totalCacheWrite = 0;
        long totalOutput = 0;
        long totalReasoning = 0;
        long unknownHourTokens = 0;

        DateTimeOffset? globalLastActivity = null;
        ToolSource? globalLastActivityTool = null;
        string? globalLastActivityModel = null;
        long rolling5hTotal = 0;
        long rolling5hAgy = 0;
        long rolling5hCodex = 0;
        long rolling5hDsh = 0;
        long rolling5hClaude = 0;
        long currentHourTokens = 0;
        long prevHourTokens = 0;

        foreach (var ev in dataset.Events)
        {
            if (toolFilter.HasValue && ev.Tool != toolFilter.Value)
            {
                continue;
            }

            long calls = ev.CallCount > 0 ? ev.CallCount : 1;
            long uncached = Math.Max(0, ev.UncachedInputTokens);
            long cacheRead = Math.Max(0, ev.CacheReadTokens);
            long cacheWrite = Math.Max(0, ev.CacheWriteTokens);
            long output = Math.Max(0, ev.OutputTokens);
            long reasoning = Math.Max(0, ev.ReasoningTokens);
            long evTotalTokens = uncached + cacheRead + cacheWrite + output;

            DateTimeOffset evLocal = ev.Timestamp.ToLocalTime();
            DateTime evDate = evLocal.Date;
            int evDateYmd = evDate.Year * 10000 + evDate.Month * 100 + evDate.Day;

            string modelName = ModelPricingService.NormalizeModelName(ev.Tool, ev.ModelName);
            var modelKey = new ModelKey(ev.Tool, modelName);

            var evCost = Estimate(modelName, ev.Provider, uncached, cacheRead, cacheWrite, output);

            // 全历史最省钱模型统计
            if (!allTimeModelAccum.TryGetValue(modelKey, out var allM))
            {
                allM = new Accumulator(modelName, ev.Provider);
                allTimeModelAccum[modelKey] = allM;
            }
            allM.Add(calls, uncached, cacheRead, cacheWrite, output, reasoning, ev.Provider, evCost);

            // 追踪最近一次真实活跃时间（优先使用毫秒级 LastEventTimestamp），并同步记录工具与模型供 HUD 准确展示
            DateTimeOffset? candidateActivity = ev.LastEventTimestamp?.ToLocalTime()
                ?? (ev.HasHourPrecision ? evLocal : null);
            if (candidateActivity.HasValue && candidateActivity.Value <= nowLocal.AddMinutes(5))
            {
                if (!globalLastActivity.HasValue || candidateActivity.Value > globalLastActivity.Value)
                {
                    globalLastActivity = candidateActivity.Value;
                    globalLastActivityTool = ev.Tool;
                    globalLastActivityModel = modelName;
                }

                var prevToolAct = toolLastActivity[ev.Tool];
                if (!prevToolAct.HasValue || candidateActivity.Value > prevToolAct.Value)
                {
                    toolLastActivity[ev.Tool] = candidateActivity.Value;
                }
            }

            bool inRange = evDate >= minLocalDate && evDate <= rangeEnd;
            // 近期 5 小时滑动窗口 & 实时速率桶（仅统计具备真实小时精度的事件）
            if (ev.HasHourPrecision)
            {
                DateTime evHourStart = new(evLocal.Year, evLocal.Month, evLocal.Day, evLocal.Hour, 0, 0, DateTimeKind.Local);
                if (inRange && evHourStart >= rolling5hStart && evHourStart <= nowHourStart)
                {
                    rolling5hTotal += evTotalTokens;
                    switch (ev.Tool)
                    {
                        case ToolSource.Antigravity: rolling5hAgy += evTotalTokens; break;
                        case ToolSource.Codex: rolling5hCodex += evTotalTokens; break;
                        case ToolSource.Dsh: rolling5hDsh += evTotalTokens; break;
                        case ToolSource.ClaudeCode: rolling5hClaude += evTotalTokens; break;
                    }
                }

                if (evHourStart == nowHourStart)
                {
                    currentHourTokens += evTotalTokens;
                }
                else if (evHourStart == prevHourStart)
                {
                    prevHourTokens += evTotalTokens;
                }
            }

            // 364 天热力图日桶（全历史窗口）
            if (evDate >= minHeatmapDate && evDate <= localToday)
            {
                if (!heatmapDailyAccum.TryGetValue(evDateYmd, out var hDay))
                {
                    hDay = new DailyAcc(evDateYmd);
                    heatmapDailyAccum[evDateYmd] = hDay;
                }

                hDay.Add(ev.Tool, calls, uncached, cacheRead, cacheWrite, output, reasoning, evCost.EstimatedCostUsd, evCost.CacheSavedUsd);
            }

            // 按选中时间范围过滤
            if (!inRange)
            {
                continue;
            }

            totalCalls += calls;
            totalUncached += uncached;
            totalCacheRead += cacheRead;
            totalCacheWrite += cacheWrite;
            totalOutput += output;
            totalReasoning += reasoning;

            toolAccum[ev.Tool].Add(calls, uncached, cacheRead, cacheWrite, output, reasoning, ev.Provider, evCost);

            if (!modelAccum.TryGetValue(modelKey, out var mAcc))
            {
                mAcc = new Accumulator(modelName, ev.Provider);
                modelAccum[modelKey] = mAcc;
            }
            mAcc.Add(calls, uncached, cacheRead, cacheWrite, output, reasoning, ev.Provider, evCost);

            // 选中范围内的 24 小时桶
            if (ev.HasHourPrecision)
            {
                int hour = Math.Clamp(evLocal.Hour, 0, 23);
                hourlyAccum[hour].Add(ev.Tool, calls, uncached, cacheRead, cacheWrite, output, reasoning);
            }
            else
            {
                unknownHourTokens += evTotalTokens;
            }

            // 选中范围内的日桶序列
            if (!rangeDailyAccum.TryGetValue(evDateYmd, out var rDay))
            {
                rDay = new DailyAcc(evDateYmd);
                rangeDailyAccum[evDateYmd] = rDay;
            }
            rDay.Add(ev.Tool, calls, uncached, cacheRead, cacheWrite, output, reasoning, evCost.EstimatedCostUsd, evCost.CacheSavedUsd);
        }

        // 先构建模型明细并精确汇总费用，确保 ByModel / ByTool / Snapshot 三级账目 100% 严丝合缝
        var toolEstCost = new Dictionary<ToolSource, double>(OrderedTools.Length);
        var toolCacheSaved = new Dictionary<ToolSource, double>(OrderedTools.Length);
        foreach (var tool in OrderedTools)
        {
            toolEstCost[tool] = 0.0;
            toolCacheSaved[tool] = 0.0;
        }

        double totalEstCost = 0.0;
        double totalCacheSaved = 0.0;
        var byModel = new List<ModelUsageRow>(modelAccum.Count);

        foreach (var kvp in modelAccum)
        {
            var tool = kvp.Key.Tool;
            var acc = kvp.Value;
            string providerHint = acc.ResolveProviderHint();

            totalEstCost += acc.EstimatedCostUsd;
            totalCacheSaved += acc.CacheSavedUsd;
            toolEstCost[tool] += acc.EstimatedCostUsd;
            toolCacheSaved[tool] += acc.CacheSavedUsd;

            byModel.Add(new ModelUsageRow(
                Tool: tool,
                ToolDisplayName: DataSourcePaths.GetToolDisplayName(tool),
                ModelName: acc.DisplayName,
                ProviderHint: providerHint,
                Calls: acc.Calls,
                UncachedInputTokens: acc.UncachedInputTokens,
                CacheReadTokens: acc.CacheReadTokens,
                CacheWriteTokens: acc.CacheWriteTokens,
                OutputTokens: acc.OutputTokens,
                ReasoningTokens: acc.ReasoningTokens,
                EstimatedCostUsd: acc.EstimatedCostUsd,
                CacheSavedUsd: acc.CacheSavedUsd,
                IsFreeModel: acc.IsAllFree,
                PriceSource: acc.Source));
        }

        byModel.Sort(static (a, b) =>
        {
            int cmp = b.TotalTokens.CompareTo(a.TotalTokens);
            if (cmp != 0) return cmp;
            cmp = b.Calls.CompareTo(a.Calls);
            if (cmp != 0) return cmp;
            return string.Compare(a.ModelName, b.ModelName, StringComparison.OrdinalIgnoreCase);
        });

        var byTool = new List<ToolSummary>(OrderedTools.Length);
        foreach (var tool in OrderedTools)
        {
            var acc = toolAccum[tool];
            byTool.Add(new ToolSummary(
                Tool: tool,
                DisplayName: DataSourcePaths.GetToolDisplayName(tool),
                Calls: acc.Calls,
                UncachedInputTokens: acc.UncachedInputTokens,
                CacheReadTokens: acc.CacheReadTokens,
                CacheWriteTokens: acc.CacheWriteTokens,
                OutputTokens: acc.OutputTokens,
                ReasoningTokens: acc.ReasoningTokens,
                EstimatedCostUsd: toolEstCost[tool],
                CacheSavedUsd: toolCacheSaved[tool],
                LastActivityAt: toolLastActivity[tool]));
        }

        // 构建 24 小时桶并找峰值时段
        var byHour = new HourlyBucketSummary[24];
        int peakHour = -1;
        long peakHourTokens = 0;
        for (int h = 0; h < 24; h++)
        {
            var ha = hourlyAccum[h];
            var summary = new HourlyBucketSummary(
                Hour: h,
                Calls: ha.Calls,
                UncachedInputTokens: ha.UncachedInput,
                CacheReadTokens: ha.CacheRead,
                CacheWriteTokens: ha.CacheWrite,
                OutputTokens: ha.Output,
                ReasoningTokens: ha.Reasoning,
                AntigravityTokens: ha.AgyTokens,
                CodexTokens: ha.CodexTokens,
                DshTokens: ha.DshTokens,
                ClaudeCodeTokens: ha.ClaudeCodeTokens);
            byHour[h] = summary;

            if (summary.TotalTokens > peakHourTokens)
            {
                peakHourTokens = summary.TotalTokens;
                peakHour = h;
            }
        }

        var dailyHistory = BuildSortedDailyList(heatmapDailyAccum);
        var rangeDailySeries = BuildSortedDailyList(rangeDailyAccum);

        // 基于 364 天真实日桶计算连续编码天数与峰值日
        ComputeStreaksAndPeakDay(dailyHistory, DateOnly.FromDateTime(localToday), out int longestStreak, out int currentStreak, out DailyBucketSummary? peakDay);

        // 计算最省钱主力模型（按模型名合并跨工具累计节省额）
        string? topSavingModel = null;
        double topSavingUsd = 0.0;
        double topSavingRate = 0.0;
        var savingByModelName = new Dictionary<string, (double Saved, long CacheRead, long TotalInput)>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in allTimeModelAccum)
        {
            var acc = kvp.Value;
            long totalIn = acc.UncachedInputTokens + acc.CacheReadTokens + acc.CacheWriteTokens;
            if (savingByModelName.TryGetValue(acc.DisplayName, out var prev))
            {
                savingByModelName[acc.DisplayName] = (prev.Saved + acc.CacheSavedUsd, prev.CacheRead + acc.CacheReadTokens, prev.TotalInput + totalIn);
            }
            else
            {
                savingByModelName[acc.DisplayName] = (acc.CacheSavedUsd, acc.CacheReadTokens, totalIn);
            }
        }
        foreach (var kv in savingByModelName)
        {
            if (kv.Value.Saved > topSavingUsd)
            {
                topSavingUsd = kv.Value.Saved;
                topSavingModel = kv.Key;
                topSavingRate = kv.Value.TotalInput > 0 ? (double)kv.Value.CacheRead / kv.Value.TotalInput : 0.0;
            }
        }

        // 计算近期真实平滑烧 Token 速率（tok/min）：超过 60 分钟无活动则返回 0（空闲）
        double recentBurnRate = 0.0;
        if (globalLastActivity.HasValue && (nowLocal - globalLastActivity.Value).TotalMinutes <= 60.0)
        {
            double elapsedInCurrentHour = nowLocal.Minute + nowLocal.Second / 60.0;
            if (elapsedInCurrentHour >= 10.0)
            {
                recentBurnRate = currentHourTokens / elapsedInCurrentHour;
            }
            else
            {
                double windowMinutes = Math.Max(5.0, 60.0 + elapsedInCurrentHour);
                recentBurnRate = (prevHourTokens + currentHourTokens) / windowMinutes;
            }
        }

        BuildProjectsAndSessions(
            dataset.Sessions,
            toolFilter,
            rangeEnd,
            minLocalDate,
            nowLocal,
            totalCalls,
            totalUncached,
            totalCacheRead,
            totalCacheWrite,
            totalOutput,
            totalEstCost,
            totalCacheSaved,
            toolAccum[ToolSource.Antigravity].TotalTokens,
            toolAccum[ToolSource.Codex].TotalTokens,
            toolAccum[ToolSource.Dsh].TotalTokens,
            toolAccum[ToolSource.ClaudeCode].TotalTokens,
            out var projects,
            out var recentSessions,
            out int bloatedSessionCount);

        var analytics = new AnalyticsSummary(
            EstimatedCostUsd: totalEstCost,
            CacheSavedUsd: totalCacheSaved,
            ByHour: byHour,
            DailyHistory: dailyHistory,
            RangeDailySeries: rangeDailySeries,
            UnknownHourTokens: unknownHourTokens,
            PeakHour: peakHour,
            LastActivityAt: globalLastActivity,
            RecentBurnRatePerMin: Math.Max(0.0, recentBurnRate),
            Rolling5HourTotalTokens: rolling5hTotal,
            Rolling5HourAntigravityTokens: rolling5hAgy,
            Rolling5HourCodexTokens: rolling5hCodex,
            Rolling5HourDshTokens: rolling5hDsh,
            LongestStreakDays: longestStreak,
            CurrentStreakDays: currentStreak,
            PeakDay: peakDay,
            TopSavingModelName: topSavingModel,
            TopSavingModelSavedUsd: topSavingUsd,
            TopSavingModelCacheRate: topSavingRate,
            Projects: projects,
            RecentSessions: recentSessions,
            BloatedSessionCount: bloatedSessionCount,
            LastActivityTool: globalLastActivityTool,
            LastActivityModelName: globalLastActivityModel,
            Rolling5HourClaudeCodeTokens: rolling5hClaude);

        return new TokenSnapshot(
            Range: range,
            RefreshedAt: dataset.RefreshedAt,
            TotalElapsedMs: dataset.TotalElapsedMs,
            TotalCalls: totalCalls,
            UncachedInputTokens: totalUncached,
            CacheReadTokens: totalCacheRead,
            CacheWriteTokens: totalCacheWrite,
            OutputTokens: totalOutput,
            ReasoningTokens: totalReasoning,
            ByTool: byTool,
            ByModel: byModel,
            Diagnostics: dataset.Diagnostics,
            Warnings: dataset.Warnings,
            Analytics: analytics,
            ToolFilter: toolFilter,
            From: range != TimeRangePreset.AllTime ? DateOnly.FromDateTime(minLocalDate)
                : rangeDailySeries.Count > 0 && TryDateOnlyFromYmd(rangeDailySeries[0].DateYmd, out var first)
                    ? first : DateOnly.FromDateTime(rangeEnd),
            To: DateOnly.FromDateTime(rangeEnd),
            CacheTtlSeconds: globalLastActivityModel != null && _cacheSeconds.TryGetValue(globalLastActivityModel, out int ttl)
                ? ttl : _defaultCacheSeconds);
    }

    private static List<DailyBucketSummary> BuildSortedDailyList(Dictionary<int, DailyAcc> map)
    {
        var list = new List<DailyBucketSummary>(map.Count);
        foreach (var kv in map)
        {
            var d = kv.Value;
            list.Add(new DailyBucketSummary(
                DateYmd: d.DateYmd,
                DateKey: CollectorIndexCache.DateKeyFromYmd(d.DateYmd),
                Calls: d.Calls,
                UncachedInputTokens: d.UncachedInput,
                CacheReadTokens: d.CacheRead,
                CacheWriteTokens: d.CacheWrite,
                OutputTokens: d.Output,
                ReasoningTokens: d.Reasoning,
                AntigravityTokens: d.AgyTokens,
                CodexTokens: d.CodexTokens,
                DshTokens: d.DshTokens,
                EstimatedCostUsd: d.EstCostUsd,
                CacheSavedUsd: d.CacheSavedUsd,
                ClaudeCodeTokens: d.ClaudeCodeTokens));
        }

        list.Sort(static (a, b) => a.DateYmd.CompareTo(b.DateYmd));
        return list;
    }

    private static void ComputeStreaksAndPeakDay(
        IReadOnlyList<DailyBucketSummary> sortedDaily,
        DateOnly today,
        out int longestStreak,
        out int currentStreak,
        out DailyBucketSummary? peakDay)
    {
        longestStreak = 0;
        currentStreak = 0;
        peakDay = null;

        var activeDates = new List<DateOnly>(sortedDaily.Count);
        foreach (var day in sortedDaily)
        {
            if (day.TotalTokens <= 0)
            {
                continue;
            }

            if (peakDay is null || day.TotalTokens > peakDay.TotalTokens)
            {
                peakDay = day;
            }

            if (TryDateOnlyFromYmd(day.DateYmd, out var dateOnly))
            {
                activeDates.Add(dateOnly);
            }
        }

        if (activeDates.Count == 0)
        {
            return;
        }

        int run = 1;
        longestStreak = 1;
        for (int i = 1; i < activeDates.Count; i++)
        {
            if (activeDates[i].DayNumber - activeDates[i - 1].DayNumber == 1)
            {
                run++;
                if (run > longestStreak)
                {
                    longestStreak = run;
                }
            }
            else if (activeDates[i].DayNumber != activeDates[i - 1].DayNumber)
            {
                run = 1;
            }
        }

        DateOnly lastActive = activeDates[^1];
        if (lastActive == today || lastActive == today.AddDays(-1))
        {
            currentStreak = 1;
            for (int i = activeDates.Count - 2; i >= 0; i--)
            {
                if (activeDates[i + 1].DayNumber - activeDates[i].DayNumber == 1)
                {
                    currentStreak++;
                }
                else
                {
                    break;
                }
            }
        }
    }

    private static bool TryDateOnlyFromYmd(int ymd, out DateOnly date)
    {
        int y = ymd / 10000;
        int m = (ymd / 100) % 100;
        int d = ymd % 100;
        if (y >= 2000 && y <= 2100 && m >= 1 && m <= 12 && d >= 1 && d <= DateTime.DaysInMonth(y, m))
        {
            date = new DateOnly(y, m, d);
            return true;
        }

        date = default;
        return false;
    }

    private void BuildProjectsAndSessions(
        IReadOnlyList<CollectorSessionData> rawSessions,
        ToolSource? toolFilter,
        DateTime localToday,
        DateTime minLocalDate,
        DateTimeOffset nowLocal,
        long scopeTotalCalls,
        long scopeUncached,
        long scopeCacheRead,
        long scopeCacheWrite,
        long scopeOutput,
        double scopeEstCostUsd,
        double scopeCacheSavedUsd,
        long scopeAgyTokens,
        long scopeCodexTokens,
        long scopeDshTokens,
        long scopeClaudeTokens,
        out List<ProjectSummary> projects,
        out List<SessionSummary> recentSessions,
        out int bloatedSessionCount)
    {
        int todayYmd = localToday.Year * 10000 + localToday.Month * 100 + localToday.Day;
        int minYmd = minLocalDate == DateTime.MinValue
            ? 0
            : minLocalDate.Year * 10000 + minLocalDate.Month * 100 + minLocalDate.Day;

        var projectMap = new Dictionary<string, ProjectAcc>(StringComparer.OrdinalIgnoreCase);
        var sessionList = new List<SessionSummary>(Math.Min(rawSessions.Count, 64));

        long attrCalls = 0;
        long attrUncached = 0;
        long attrCacheRead = 0;
        long attrCacheWrite = 0;
        long attrOutput = 0;
        long attrAgy = 0;
        long attrCodex = 0;
        long attrDsh = 0;
        long attrClaude = 0;
        double attrEstCost = 0.0;
        double attrCacheSaved = 0.0;

        for (int sIdx = 0; sIdx < rawSessions.Count; sIdx++)
        {
            var raw = rawSessions[sIdx];
            if (toolFilter.HasValue && raw.Tool != toolFilter.Value)
            {
                continue;
            }

            long calls = 0;
            long uncached = 0;
            long cacheRead = 0;
            long cacheWrite = 0;
            long output = 0;
            long reasoning = 0;
            double estCost = 0.0;
            double cacheSaved = 0.0;
            long maxBucketMs = 0;
            string dominantModel = string.IsNullOrWhiteSpace(raw.Meta.PrimaryModel)
                ? string.Empty
                : ModelPricingService.NormalizeModelName(raw.Tool, raw.Meta.PrimaryModel);
            long dominantModelTokens = -1;

            var buckets = raw.Buckets;
            for (int i = 0; i < buckets.Length; i++)
            {
                var b = buckets[i];
                bool inRange = b.DateYmd >= minYmd && b.DateYmd <= todayYmd;
                if (!inRange)
                {
                    continue;
                }

                long bUncached = Math.Max(0, b.UncachedIn);
                long bCacheRead = Math.Max(0, b.CacheRead);
                long bCacheWrite = Math.Max(0, b.CacheWrite);
                long bOutput = Math.Max(0, b.Out);
                long bTotal = bUncached + bCacheRead + bCacheWrite + bOutput;
                if (bTotal <= 0)
                {
                    continue;
                }

                calls += b.Calls > 0 ? b.Calls : 1;
                uncached += bUncached;
                cacheRead += bCacheRead;
                cacheWrite += bCacheWrite;
                output += bOutput;
                reasoning += Math.Max(0, b.Reasoning);

                string bucketModel = ModelPricingService.NormalizeModelName(raw.Tool, b.Model);
                var cost = Estimate(bucketModel, b.Provider, bUncached, bCacheRead, bCacheWrite, bOutput);
                estCost += cost.EstimatedCostUsd;
                cacheSaved += cost.CacheSavedUsd;

                if (b.LastEventUnixMs > maxBucketMs)
                {
                    maxBucketMs = b.LastEventUnixMs;
                }

                if (bTotal > dominantModelTokens && !string.IsNullOrWhiteSpace(b.Model))
                {
                    dominantModelTokens = bTotal;
                    dominantModel = bucketModel;
                }
            }

            long sessTotal = uncached + cacheRead + cacheWrite + output;
            if (sessTotal <= 0)
            {
                continue;
            }

            long effectiveLastMs = maxBucketMs > 0 ? maxBucketMs : raw.Meta.LastActivityUnixMs;
            DateTimeOffset lastActivity = effectiveLastMs > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(effectiveLastMs).ToLocalTime()
                : nowLocal;
            bool isActive = (nowLocal - lastActivity).TotalMinutes <= 5.0 && (nowLocal - lastActivity).TotalMinutes >= -5.0;

            string wsPath = CollectorIndexCache.NormalizeWorkspacePath(raw.Meta.WorkspacePath);
            string wsName = string.IsNullOrEmpty(wsPath)
                ? "未关联工作区"
                : CollectorIndexCache.ExtractProjectName(wsPath);

            long ctxWin = raw.Meta.ContextWindowTokens > 0
                ? raw.Meta.ContextWindowTokens
                : ModelPricingService.GetDefaultContextWindow(dominantModel);

            sessionList.Add(new SessionSummary(
                SessionId: raw.Meta.SessionId,
                Tool: raw.Tool,
                Title: string.IsNullOrWhiteSpace(raw.Meta.Title) ? $"{DataSourcePaths.GetToolDisplayName(raw.Tool)} 会话" : raw.Meta.Title,
                WorkspacePath: wsPath,
                WorkspaceName: wsName,
                ModelName: string.IsNullOrWhiteSpace(dominantModel) ? "unknown" : dominantModel,
                Calls: calls,
                UncachedInputTokens: uncached,
                CacheReadTokens: cacheRead,
                CacheWriteTokens: cacheWrite,
                OutputTokens: output,
                ReasoningTokens: reasoning,
                EstimatedCostUsd: estCost,
                CacheSavedUsd: cacheSaved,
                LastContextTokens: Math.Max(0L, raw.Meta.LastContextTokens),
                ContextWindowTokens: ctxWin,
                LastActivityAt: lastActivity,
                IsActiveNow: isActive,
                ContextWindowObserved: raw.Tool == ToolSource.Codex && raw.Meta.ContextWindowTokens > 0));

            if (!string.IsNullOrEmpty(wsPath))
            {
                if (!projectMap.TryGetValue(wsPath, out var pAcc))
                {
                    pAcc = new ProjectAcc(wsPath);
                    projectMap[wsPath] = pAcc;
                }

                pAcc.Add(raw.Tool, calls, uncached, cacheRead, cacheWrite, output, estCost, cacheSaved);

                attrCalls += calls;
                attrUncached += uncached;
                attrCacheRead += cacheRead;
                attrCacheWrite += cacheWrite;
                attrOutput += output;
                attrEstCost += estCost;
                attrCacheSaved += cacheSaved;
                switch (raw.Tool)
                {
                    case ToolSource.Antigravity: attrAgy += sessTotal; break;
                    case ToolSource.Codex: attrCodex += sessTotal; break;
                    case ToolSource.Dsh: attrDsh += sessTotal; break;
                    case ToolSource.ClaudeCode: attrClaude += sessTotal; break;
                }
            }
        }

        // 将工作区项目转换为有序列表，并补齐未关联工作区的消耗（主要为 dsh 代理/汇总及少量无目录记录的对话），确保总账 100% 严丝合缝
        projects = new List<ProjectSummary>(projectMap.Count + 1);
        foreach (var kv in projectMap)
        {
            var p = kv.Value;
            projects.Add(new ProjectSummary(
                ProjectName: CollectorIndexCache.ExtractProjectName(p.WorkspacePath),
                WorkspacePath: p.WorkspacePath,
                DisplayPath: CollectorIndexCache.FormatCompactWorkspacePath(p.WorkspacePath),
                DominantTool: p.DominantTool,
                AntigravityTokens: p.AgyTokens,
                CodexTokens: p.CodexTokens,
                DshTokens: p.DshTokens,
                Calls: p.Calls,
                UncachedInputTokens: p.UncachedInput,
                CacheReadTokens: p.CacheRead,
                CacheWriteTokens: p.CacheWrite,
                OutputTokens: p.Output,
                EstimatedCostUsd: p.EstCostUsd,
                CacheSavedUsd: p.CacheSavedUsd,
                SessionCount: p.SessionCount,
                IsUnattributed: false,
                ClaudeCodeTokens: p.ClaudeCodeTokens));
        }

        long remUncached = Math.Max(0L, scopeUncached - attrUncached);
        long remCacheRead = Math.Max(0L, scopeCacheRead - attrCacheRead);
        long remCacheWrite = Math.Max(0L, scopeCacheWrite - attrCacheWrite);
        long remOutput = Math.Max(0L, scopeOutput - attrOutput);
        long remTotal = remUncached + remCacheRead + remCacheWrite + remOutput;

        if (remTotal > 0)
        {
            long remAgy = Math.Max(0L, scopeAgyTokens - attrAgy);
            long remCodex = Math.Max(0L, scopeCodexTokens - attrCodex);
            long remDsh = Math.Max(0L, scopeDshTokens - attrDsh);
            long remClaude = Math.Max(0L, scopeClaudeTokens - attrClaude);
            long remCalls = Math.Max(1L, scopeTotalCalls - attrCalls);
            double remCost = Math.Max(0.0, scopeEstCostUsd - attrEstCost);
            double remSaved = Math.Max(0.0, scopeCacheSavedUsd - attrCacheSaved);

            bool dshOnly = remDsh > 0 && remAgy == 0 && remCodex == 0 && remClaude == 0;
            bool claudeOnly = remClaude > 0 && remAgy == 0 && remCodex == 0 && remDsh == 0;
            ToolSource dom = ResolveDominantTool(remAgy, remCodex, remDsh, remClaude);

            int unattrSessionCount = 0;
            for (int i = 0; i < sessionList.Count; i++)
            {
                if (string.IsNullOrEmpty(sessionList[i].WorkspacePath))
                {
                    unattrSessionCount++;
                }
            }

            projects.Add(new ProjectSummary(
                ProjectName: dshOnly
                    ? "dsh 代理与直连"
                    : (claudeOnly ? "Claude Code 历史与路由" : "未关联工作区 / 其他"),
                WorkspacePath: string.Empty,
                DisplayPath: dshOnly
                    ? "Magpie 路由 · Ledger 日汇总"
                    : (claudeOnly ? "Magpie 路由 · stats-cache 历史汇总" : "代理路由与无目录标记的会话"),
                DominantTool: dom,
                AntigravityTokens: remAgy,
                CodexTokens: remCodex,
                DshTokens: remDsh,
                Calls: remCalls,
                UncachedInputTokens: remUncached,
                CacheReadTokens: remCacheRead,
                CacheWriteTokens: remCacheWrite,
                OutputTokens: remOutput,
                EstimatedCostUsd: remCost,
                CacheSavedUsd: remSaved,
                SessionCount: unattrSessionCount,
                IsUnattributed: true,
                ClaudeCodeTokens: remClaude));
        }

        projects.Sort(static (a, b) =>
        {
            int cmp = b.TotalTokens.CompareTo(a.TotalTokens);
            if (cmp != 0) return cmp;
            return string.Compare(a.ProjectName, b.ProjectName, StringComparison.OrdinalIgnoreCase);
        });

        sessionList.Sort(static (a, b) =>
        {
            int cmp = b.LastActivityAt.CompareTo(a.LastActivityAt);
            if (cmp != 0) return cmp;
            return b.TotalTokens.CompareTo(a.TotalTokens);
        });

        // 保留足够多的会话供点击历史项目卡片准确联动筛选，默认列表展示条数由 UI 层折叠控制
        const int maxTrackedSessions = 500;
        if (sessionList.Count > maxTrackedSessions)
        {
            sessionList.RemoveRange(maxTrackedSessions, sessionList.Count - maxTrackedSessions);
        }

        bloatedSessionCount = 0;
        for (int i = 0; i < sessionList.Count; i++)
        {
            if (sessionList[i].IsContextBloated)
            {
                bloatedSessionCount++;
            }
        }

        recentSessions = sessionList;
    }

    private static ToolSource ResolveDominantTool(long agy, long codex, long dsh, long claude)
    {
        ToolSource best = ToolSource.Antigravity;
        long bestVal = agy;
        if (codex > bestVal) { bestVal = codex; best = ToolSource.Codex; }
        if (dsh > bestVal) { bestVal = dsh; best = ToolSource.Dsh; }
        if (claude > bestVal) { best = ToolSource.ClaudeCode; }
        return best;
    }

    private sealed class ProjectAcc
    {
        public string WorkspacePath { get; }
        public long Calls;
        public long UncachedInput;
        public long CacheRead;
        public long CacheWrite;
        public long Output;
        public long AgyTokens;
        public long CodexTokens;
        public long DshTokens;
        public long ClaudeCodeTokens;
        public double EstCostUsd;
        public double CacheSavedUsd;
        public int SessionCount;

        public ProjectAcc(string workspacePath)
        {
            WorkspacePath = workspacePath;
        }

        public ToolSource DominantTool => ResolveDominantTool(AgyTokens, CodexTokens, DshTokens, ClaudeCodeTokens);

        public void Add(
            ToolSource tool,
            long calls,
            long uncached,
            long cacheRead,
            long cacheWrite,
            long output,
            double estCostUsd,
            double cacheSavedUsd)
        {
            Calls += calls;
            UncachedInput += uncached;
            CacheRead += cacheRead;
            CacheWrite += cacheWrite;
            Output += output;
            EstCostUsd += estCostUsd;
            CacheSavedUsd += cacheSavedUsd;
            SessionCount++;

            long total = uncached + cacheRead + cacheWrite + output;
            switch (tool)
            {
                case ToolSource.Antigravity: AgyTokens += total; break;
                case ToolSource.Codex: CodexTokens += total; break;
                case ToolSource.Dsh: DshTokens += total; break;
                case ToolSource.ClaudeCode: ClaudeCodeTokens += total; break;
            }
        }
    }

    private sealed record CachedDataset(
        IReadOnlyList<UsageEvent> Events,
        IReadOnlyList<CollectorSessionData> Sessions,
        IReadOnlyList<SourceDiagnostic> Diagnostics,
        IReadOnlyList<string> Warnings,
        DateTimeOffset RefreshedAt,
        long TotalElapsedMs);

    private readonly struct ModelKey : IEquatable<ModelKey>
    {
        public ToolSource Tool { get; }
        public string ModelName { get; }

        public ModelKey(ToolSource tool, string modelName)
        {
            Tool = tool;
            ModelName = modelName;
        }

        public bool Equals(ModelKey other) =>
            Tool == other.Tool &&
            string.Equals(ModelName, other.ModelName, StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object? obj) => obj is ModelKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(Tool, StringComparer.OrdinalIgnoreCase.GetHashCode(ModelName));
    }

    private sealed class HourAcc
    {
        public long Calls;
        public long UncachedInput;
        public long CacheRead;
        public long CacheWrite;
        public long Output;
        public long Reasoning;
        public long AgyTokens;
        public long CodexTokens;
        public long DshTokens;
        public long ClaudeCodeTokens;

        public void Add(ToolSource tool, long calls, long uncached, long cacheRead, long cacheWrite, long output, long reasoning)
        {
            Calls += calls;
            UncachedInput += uncached;
            CacheRead += cacheRead;
            CacheWrite += cacheWrite;
            Output += output;
            Reasoning += reasoning;
            long total = uncached + cacheRead + cacheWrite + output;
            switch (tool)
            {
                case ToolSource.Antigravity: AgyTokens += total; break;
                case ToolSource.Codex: CodexTokens += total; break;
                case ToolSource.Dsh: DshTokens += total; break;
                case ToolSource.ClaudeCode: ClaudeCodeTokens += total; break;
            }
        }
    }

    private sealed class DailyAcc
    {
        public int DateYmd { get; }
        public long Calls;
        public long UncachedInput;
        public long CacheRead;
        public long CacheWrite;
        public long Output;
        public long Reasoning;
        public long AgyTokens;
        public long CodexTokens;
        public long DshTokens;
        public long ClaudeCodeTokens;
        public double EstCostUsd;
        public double CacheSavedUsd;

        public DailyAcc(int dateYmd)
        {
            DateYmd = dateYmd;
        }

        public void Add(
            ToolSource tool,
            long calls,
            long uncached,
            long cacheRead,
            long cacheWrite,
            long output,
            long reasoning,
            double estCostUsd,
            double cacheSavedUsd)
        {
            Calls += calls;
            UncachedInput += uncached;
            CacheRead += cacheRead;
            CacheWrite += cacheWrite;
            Output += output;
            Reasoning += reasoning;
            EstCostUsd += estCostUsd;
            CacheSavedUsd += cacheSavedUsd;
            long total = uncached + cacheRead + cacheWrite + output;
            switch (tool)
            {
                case ToolSource.Antigravity: AgyTokens += total; break;
                case ToolSource.Codex: CodexTokens += total; break;
                case ToolSource.Dsh: DshTokens += total; break;
                case ToolSource.ClaudeCode: ClaudeCodeTokens += total; break;
            }
        }
    }

    private sealed class Accumulator
    {
        public string DisplayName { get; }
        public long Calls { get; private set; }
        public long UncachedInputTokens { get; private set; }
        public long CacheReadTokens { get; private set; }
        public long CacheWriteTokens { get; private set; }
        public long OutputTokens { get; private set; }
        public long ReasoningTokens { get; private set; }
        public double EstimatedCostUsd { get; private set; }
        public double CacheSavedUsd { get; private set; }
        public PriceSource Source { get; private set; }
        public bool IsAllFree => _hasAnyCostSample && _allFree;
        public long TotalTokens => UncachedInputTokens + CacheReadTokens + CacheWriteTokens + OutputTokens;

        private string _primaryProvider;
        private Dictionary<string, long>? _providerWeights;
        private bool _hasAnyCostSample;
        private bool _allFree = true;

        public Accumulator(string displayName, string initialProvider)
        {
            DisplayName = displayName;
            _primaryProvider = initialProvider?.Trim() ?? string.Empty;
        }

        public void Add(
            long calls,
            long uncached,
            long cacheRead,
            long cacheWrite,
            long output,
            long reasoning,
            string? provider,
            ModelPricingService.CostEstimate costEstimate)
        {
            Calls += calls;
            UncachedInputTokens += uncached;
            CacheReadTokens += cacheRead;
            CacheWriteTokens += cacheWrite;
            OutputTokens += output;
            ReasoningTokens += reasoning;
            EstimatedCostUsd += costEstimate.EstimatedCostUsd;
            CacheSavedUsd += costEstimate.CacheSavedUsd;
            Source = _hasAnyCostSample && Source != costEstimate.Source ? PriceSource.Mixed : costEstimate.Source;
            _hasAnyCostSample = true;
            if (!costEstimate.IsFreeModel)
            {
                _allFree = false;
            }

            if (!string.IsNullOrWhiteSpace(provider))
            {
                var p = provider.Trim();
                long weight = uncached + cacheRead + cacheWrite + output;
                if (weight <= 0)
                {
                    weight = 1;
                }

                if (string.IsNullOrEmpty(_primaryProvider))
                {
                    _primaryProvider = p;
                }
                else if (!string.Equals(_primaryProvider, p, StringComparison.OrdinalIgnoreCase))
                {
                    _providerWeights ??= new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
                    {
                        [_primaryProvider] = Math.Max(1, (UncachedInputTokens + CacheReadTokens + CacheWriteTokens + OutputTokens) - weight)
                    };

                    _providerWeights.TryGetValue(p, out long existing);
                    _providerWeights[p] = existing + weight;
                }
                else if (_providerWeights is not null)
                {
                    _providerWeights.TryGetValue(p, out long existing);
                    _providerWeights[p] = existing + weight;
                }
            }
        }

        public string ResolveProviderHint()
        {
            if (_providerWeights is null || _providerWeights.Count == 0)
            {
                return _primaryProvider;
            }

            string best = _primaryProvider;
            long bestWeight = -1;
            foreach (var kv in _providerWeights)
            {
                if (kv.Value > bestWeight)
                {
                    bestWeight = kv.Value;
                    best = kv.Key;
                }
            }

            return best;
        }
    }
}
