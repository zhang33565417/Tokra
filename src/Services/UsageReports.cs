using Tokra.Models;

namespace Tokra.Services;

public sealed record PeriodTotals(DateOnly From, DateOnly To, long Tokens, long Calls,
    long Output, double CostUsd, double SavedUsd, double HitRate);

public sealed record PeriodComparison(PeriodTotals Current, PeriodTotals Previous)
{
    public long TokenDelta => Current.Tokens - Previous.Tokens;
    public double? TokenChange => Previous.Tokens > 0 ? (double)TokenDelta / Previous.Tokens : null;
    public double CostDeltaUsd => Current.CostUsd - Previous.CostUsd;
    public double? CostChange => Previous.CostUsd > 0 ? CostDeltaUsd / Previous.CostUsd : null;
}

public sealed record ProjectDay(string WorkspacePath, DailyBucketSummary Usage);

public sealed record ProbePoint(DateTimeOffset At, string Model, string Effort, string Channel,
    bool Completed, CodexHealthLevel Level, int Passed, int Checks, long? Reasoning, long Output,
    long? Window, long ElapsedMs, int ConsecutiveAlerts)
{
    // Compare separate manual probes only. Never send follow-up requests automatically.
    public static IReadOnlyList<ProbePoint> History(IEnumerable<CodexProbeResult> probes)
    {
        var streaks = new Dictionary<(string, string, string), (DateTimeOffset At, int Count)>();
        var points = new List<ProbePoint>();
        foreach (var p in probes.OrderBy(p => p.ProbedAt))
        {
            var key = (p.RequestedModel.ToUpperInvariant(), p.ConfiguredEffort.ToUpperInvariant(), p.ChannelLabel);
            var last = streaks.GetValueOrDefault(key);
            int count = p.Succeeded && p.Verdict is CodexHealthLevel.Suspected or CodexHealthLevel.Degraded
                ? 1 + (p.ProbedAt - last.At <= TimeSpan.FromMinutes(45) ? last.Count : 0) : 0;
            streaks[key] = (p.ProbedAt, count);
            points.Add(new(p.ProbedAt, p.RequestedModel, p.ConfiguredEffort, p.ChannelLabel, p.Succeeded,
                p.Verdict, p.PassedChecks, p.TotalChecks,
                p.ReasoningReported == true || p.ReasoningTokens > 0 ? p.ReasoningTokens : null,
                p.OutputTokens, p.ObservedContextWindow > 0 ? p.ObservedContextWindow : null, p.ElapsedMs, count));
        }
        return points;
    }
}

public sealed partial class TokenAggregatorService
{
    public TokenSnapshot QueryPeriod(DateOnly from, DateOnly to, ToolSource? tool = null) =>
        BuildSnapshot(_dataset, TimeRangePreset.Custom, tool, null, from, to);

    // Compare inclusive local calendar days against the immediately preceding equal-length period.
    public PeriodComparison Compare(DateOnly from, DateOnly to, ToolSource? tool = null)
    {
        int days = to.DayNumber - from.DayNumber + 1;
        if (days <= 0 || from.DayNumber < days) throw new ArgumentOutOfRangeException(nameof(from));
        var dataset = _dataset;
        var previousStart = from.AddDays(-days);
        var current = new DailyAcc(0);
        var previous = new DailyAcc(0);
        foreach (var e in dataset.Events)
        {
            if (tool.HasValue && e.Tool != tool) continue;
            var date = DateOnly.FromDateTime(e.Timestamp.LocalDateTime);
            if (date < previousStart || date > to) continue;
            var cost = Estimate(ModelPricingService.NormalizeModelName(e.Tool, e.ModelName), e.Provider,
                e.UncachedInputTokens, e.CacheReadTokens, e.CacheWriteTokens, e.OutputTokens);
            (date >= from ? current : previous).Add(e.Tool, Math.Max(1, e.CallCount),
                e.UncachedInputTokens, e.CacheReadTokens, e.CacheWriteTokens, e.OutputTokens, e.ReasoningTokens,
                cost.EstimatedCostUsd, cost.CacheSavedUsd);
        }
        static PeriodTotals Total(DateOnly start, DateOnly end, DailyAcc d)
        {
            long input = d.UncachedInput + d.CacheRead + d.CacheWrite;
            return new(start, end, input + d.Output, d.Calls, d.Output, d.EstCostUsd, d.CacheSavedUsd,
                input == 0 ? 0 : (double)d.CacheRead / input);
        }
        return new(Total(from, to, current), Total(previousStart, from.AddDays(-1), previous));
    }

    public IReadOnlyList<ProjectDay> ProjectTrend(DateOnly from, DateOnly to, string? workspace = null, ToolSource? tool = null)
    {
        if (to < from) throw new ArgumentOutOfRangeException(nameof(to));
        static int Key(DateOnly d) => d.Year * 10000 + d.Month * 100 + d.Day;
        int first = Key(from), last = Key(to);
        string? filter = workspace == null ? null : CollectorIndexCache.NormalizeWorkspacePath(workspace);
        var byProject = new Dictionary<string, Dictionary<int, DailyAcc>>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in _dataset.Sessions)
        {
            if (tool.HasValue && tool != s.Tool) continue;
            string path = CollectorIndexCache.NormalizeWorkspacePath(s.Meta.WorkspacePath);
            if (string.IsNullOrEmpty(path) || (filter != null && !path.Equals(filter, StringComparison.OrdinalIgnoreCase))) continue;
            foreach (var b in s.Buckets)
            {
                if (b.DateYmd < first || b.DateYmd > last) continue;
                if (!byProject.TryGetValue(path, out var days)) byProject[path] = days = new();
                if (!days.TryGetValue(b.DateYmd, out var day)) days[b.DateYmd] = day = new(b.DateYmd);
                var cost = Estimate(ModelPricingService.NormalizeModelName(s.Tool, b.Model), b.Provider,
                    b.UncachedIn, b.CacheRead, b.CacheWrite, b.Out);
                day.Add(s.Tool, Math.Max(1, b.Calls), b.UncachedIn, b.CacheRead, b.CacheWrite, b.Out,
                    b.Reasoning, cost.EstimatedCostUsd, cost.CacheSavedUsd);
            }
        }
        return byProject.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .SelectMany(p => BuildSortedDailyList(p.Value).Select(day => new ProjectDay(p.Key, day))).ToArray();
    }
}
