#nullable enable

using System;
using System.Collections.Generic;
using System.IO;

namespace Tokra.Models;

public enum ToolSource
{
    Antigravity,
    Codex,
    Dsh,
    ClaudeCode
}

public enum TimeRangePreset
{
    Today,
    Last7Days,
    Last30Days,
    AllTime,
    Custom
}

public enum TokenUnitMode
{
    English, // K / M / B
    Chinese  // 万 / 亿
}

public enum AppThemeSkin
{
    Obsidian,  // 曜石赛博（Obsidian Cyber，默认）
    Paper,     // 晨纸 Pro（Morning Paper+）
    SlateMist, // 青雾 · 柔暗（保留）
    WarmSand,  // 暖沙 · 暖浅（保留）
    Terminal   // 极客终端（Terminal HUD）
}

public enum DashboardTab
{
    Overview,    // 总览
    Heatmap,     // 热力图
    Projects,    // 项目与会话
    Share,       // 算力战绩卡
    ModelHealth  // 模型体检
}

public enum HudPinMode
{
    PinToDesktop, // 模式 A：贴在桌面（桌面挂件模式）
    AlwaysOnTop   // 模式 B：全局置顶（抗 Win+D 悬浮球）
}

public enum HudDockEdge
{
    None,
    Left,
    Right,
    Top
}

public sealed record UsageEvent(
    ToolSource Tool,
    DateTimeOffset Timestamp,
    string ModelName,
    string Provider,
    long UncachedInputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long OutputTokens,
    long ReasoningTokens,
    int CallCount = 1,
    string? SourceTag = null,
    bool HasHourPrecision = true,
    DateTimeOffset? LastEventTimestamp = null)
{
    public long TotalInputTokens => UncachedInputTokens + CacheReadTokens + CacheWriteTokens;
    public long TotalTokens => TotalInputTokens + OutputTokens;
}

public sealed record ToolSummary(
    ToolSource Tool,
    string DisplayName,
    long Calls,
    long UncachedInputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long OutputTokens,
    long ReasoningTokens,
    double EstimatedCostUsd = 0.0,
    double CacheSavedUsd = 0.0,
    DateTimeOffset? LastActivityAt = null)
{
    public long TotalInputTokens => UncachedInputTokens + CacheReadTokens + CacheWriteTokens;
    public long TotalTokens => TotalInputTokens + OutputTokens;
    public double CacheHitRate => TotalInputTokens > 0 ? (double)CacheReadTokens / TotalInputTokens : 0.0;
}

public sealed record ModelUsageRow(
    ToolSource Tool,
    string ToolDisplayName,
    string ModelName,
    string ProviderHint,
    long Calls,
    long UncachedInputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long OutputTokens,
    long ReasoningTokens,
    double EstimatedCostUsd = 0.0,
    double CacheSavedUsd = 0.0,
    bool IsFreeModel = false,
    Services.PriceSource PriceSource = Services.PriceSource.Family)
{
    public long TotalInputTokens => UncachedInputTokens + CacheReadTokens + CacheWriteTokens;
    public long TotalTokens => TotalInputTokens + OutputTokens;
    public double CacheHitRate => TotalInputTokens > 0 ? (double)CacheReadTokens / TotalInputTokens : 0.0;
    public double ReasoningShare => OutputTokens > 0 ? (double)ReasoningTokens / OutputTokens : 0.0;
}

public sealed record HourlyBucketSummary(
    int Hour,
    long Calls,
    long UncachedInputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long OutputTokens,
    long ReasoningTokens,
    long AntigravityTokens,
    long CodexTokens,
    long DshTokens,
    long ClaudeCodeTokens = 0)
{
    public long TotalInputTokens => UncachedInputTokens + CacheReadTokens + CacheWriteTokens;
    public long TotalTokens => TotalInputTokens + OutputTokens;
    public double CacheHitRate => TotalInputTokens > 0 ? (double)CacheReadTokens / TotalInputTokens : 0.0;
}

public sealed record DailyBucketSummary(
    int DateYmd,
    string DateKey,
    long Calls,
    long UncachedInputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long OutputTokens,
    long ReasoningTokens,
    long AntigravityTokens,
    long CodexTokens,
    long DshTokens,
    double EstimatedCostUsd,
    double CacheSavedUsd,
    long ClaudeCodeTokens = 0)
{
    public long TotalInputTokens => UncachedInputTokens + CacheReadTokens + CacheWriteTokens;
    public long TotalTokens => TotalInputTokens + OutputTokens;
    public double CacheHitRate => TotalInputTokens > 0 ? (double)CacheReadTokens / TotalInputTokens : 0.0;

    public ToolSource? DominantTool
    {
        get
        {
            if (TotalTokens <= 0)
            {
                return null;
            }

            ToolSource best = ToolSource.Antigravity;
            long bestVal = AntigravityTokens;
            if (CodexTokens > bestVal) { bestVal = CodexTokens; best = ToolSource.Codex; }
            if (DshTokens > bestVal) { bestVal = DshTokens; best = ToolSource.Dsh; }
            if (ClaudeCodeTokens > bestVal) { best = ToolSource.ClaudeCode; }
            return best;
        }
    }
}

public sealed record SessionSummary(
    string SessionId,
    ToolSource Tool,
    string Title,
    string WorkspacePath,
    string WorkspaceName,
    string ModelName,
    long Calls,
    long UncachedInputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long OutputTokens,
    long ReasoningTokens,
    double EstimatedCostUsd,
    double CacheSavedUsd,
    long LastContextTokens,
    long ContextWindowTokens,
    DateTimeOffset LastActivityAt,
    bool IsActiveNow = false,
    bool ContextWindowObserved = false)
{
    public long TotalInputTokens => UncachedInputTokens + CacheReadTokens + CacheWriteTokens;
    public long TotalTokens => TotalInputTokens + OutputTokens;
    public double CacheHitRate => TotalInputTokens > 0 ? (double)CacheReadTokens / TotalInputTokens : 0.0;
    public double ContextOccupancy => ContextWindowTokens > 0
        ? Math.Clamp((double)LastContextTokens / ContextWindowTokens, 0.0, 1.0)
        : 0.0;
    public bool IsContextBloated => ContextWindowTokens > 0 && LastContextTokens > 0 && ContextOccupancy >= 0.70;
}

public sealed record ProjectSummary(
    string ProjectName,
    string WorkspacePath,
    string DisplayPath,
    ToolSource DominantTool,
    long AntigravityTokens,
    long CodexTokens,
    long DshTokens,
    long Calls,
    long UncachedInputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long OutputTokens,
    double EstimatedCostUsd,
    double CacheSavedUsd,
    int SessionCount,
    bool IsUnattributed = false,
    long ClaudeCodeTokens = 0)
{
    public long TotalInputTokens => UncachedInputTokens + CacheReadTokens + CacheWriteTokens;
    public long TotalTokens => TotalInputTokens + OutputTokens;
    public double CacheHitRate => TotalInputTokens > 0 ? (double)CacheReadTokens / TotalInputTokens : 0.0;
    public int EfficiencyScore => TotalInputTokens > 0 ? (int)Math.Round(CacheHitRate * 100.0) : 0;
}

public sealed record AnalyticsSummary(
    double EstimatedCostUsd,
    double CacheSavedUsd,
    IReadOnlyList<HourlyBucketSummary> ByHour,
    IReadOnlyList<DailyBucketSummary> DailyHistory,
    IReadOnlyList<DailyBucketSummary> RangeDailySeries,
    long UnknownHourTokens,
    int PeakHour,
    DateTimeOffset? LastActivityAt,
    double RecentBurnRatePerMin,
    long Rolling5HourTotalTokens,
    long Rolling5HourAntigravityTokens,
    long Rolling5HourCodexTokens,
    long Rolling5HourDshTokens,
    int LongestStreakDays,
    int CurrentStreakDays,
    DailyBucketSummary? PeakDay,
    string? TopSavingModelName,
    double TopSavingModelSavedUsd,
    double TopSavingModelCacheRate,
    IReadOnlyList<ProjectSummary>? Projects = null,
    IReadOnlyList<SessionSummary>? RecentSessions = null,
    int BloatedSessionCount = 0,
    ToolSource? LastActivityTool = null,
    string? LastActivityModelName = null,
    long Rolling5HourClaudeCodeTokens = 0)
{
    public IReadOnlyList<ProjectSummary> ProjectList => Projects ?? Array.Empty<ProjectSummary>();
    public IReadOnlyList<SessionSummary> SessionList => RecentSessions ?? Array.Empty<SessionSummary>();

    public static AnalyticsSummary Empty { get; } = new(
        EstimatedCostUsd: 0.0,
        CacheSavedUsd: 0.0,
        ByHour: Array.Empty<HourlyBucketSummary>(),
        DailyHistory: Array.Empty<DailyBucketSummary>(),
        RangeDailySeries: Array.Empty<DailyBucketSummary>(),
        UnknownHourTokens: 0,
        PeakHour: -1,
        LastActivityAt: null,
        RecentBurnRatePerMin: 0.0,
        Rolling5HourTotalTokens: 0,
        Rolling5HourAntigravityTokens: 0,
        Rolling5HourCodexTokens: 0,
        Rolling5HourDshTokens: 0,
        LongestStreakDays: 0,
        CurrentStreakDays: 0,
        PeakDay: null,
        TopSavingModelName: null,
        TopSavingModelSavedUsd: 0.0,
        TopSavingModelCacheRate: 0.0,
        Projects: Array.Empty<ProjectSummary>(),
        RecentSessions: Array.Empty<SessionSummary>(),
        BloatedSessionCount: 0,
        Rolling5HourClaudeCodeTokens: 0);
}

public sealed record SourceDiagnostic(
    ToolSource Tool,
    string DataPath,
    int FilesScanned,
    int EventsLoaded,
    long ElapsedMs,
    bool Available,
    string? Note);

public sealed record TokenSnapshot(
    TimeRangePreset Range,
    DateTimeOffset RefreshedAt,
    long TotalElapsedMs,
    long TotalCalls,
    long UncachedInputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long OutputTokens,
    long ReasoningTokens,
    IReadOnlyList<ToolSummary> ByTool,
    IReadOnlyList<ModelUsageRow> ByModel,
    IReadOnlyList<SourceDiagnostic> Diagnostics,
    IReadOnlyList<string> Warnings,
    AnalyticsSummary? Analytics = null,
    ToolSource? ToolFilter = null,
    DateOnly? From = null,
    DateOnly? To = null,
    int CacheTtlSeconds = 300)
{
    public int BudgetDays => From is { } start && To is { } end
        ? Math.Max(1, end.DayNumber - start.DayNumber + 1)
        : Range switch { TimeRangePreset.Last7Days => 7, TimeRangePreset.Last30Days => 30, _ => 1 };

    public string CacheReuseText => CacheReadTokens == 0 ? "未触发复用"
        : UncachedInputTokens == 0 ? (CacheWriteTokens == 0 ? "全部命中" : "已复用")
        : (double)CacheReadTokens / UncachedInputTokens < 0.1 ? "缓存复用 <0.1x"
        : $"缓存复用 {(double)CacheReadTokens / UncachedInputTokens:0.0}x";

    public long TotalInputTokens => UncachedInputTokens + CacheReadTokens + CacheWriteTokens;
    public long TotalTokens => TotalInputTokens + OutputTokens;
    public double CacheHitRate => TotalInputTokens > 0 ? (double)CacheReadTokens / TotalInputTokens : 0.0;
    public double ReasoningShare => OutputTokens > 0 ? (double)ReasoningTokens / OutputTokens : 0.0;
    public double EstimatedCostUsd => Analytics?.EstimatedCostUsd ?? 0.0;
    public double CacheSavedUsd => Analytics?.CacheSavedUsd ?? 0.0;
}

public sealed class DataSourcePaths
{
    public string AntigravityConversationsDir { get; set; } = string.Empty;
    public string AntigravitySummariesDbPath { get; set; } = string.Empty;
    public string CodexSessionsDir { get; set; } = string.Empty;
    public string CodexArchivedSessionsDir { get; set; } = string.Empty;
    public string CodexSessionIndexPath { get; set; } = string.Empty;
    public string DshLedgerPath { get; set; } = string.Empty;
    public string MagpieUsagePath { get; set; } = string.Empty;
    public string ClaudeProjectsDir { get; set; } = string.Empty;
    public string ClaudeSessionsDir { get; set; } = string.Empty;
    public string ClaudeHistoryPath { get; set; } = string.Empty;
    public string ClaudeStatsCachePath { get; set; } = string.Empty;

    public static string ResolveCodexHome()
    {
        string? home = Environment.GetEnvironmentVariable("CODEX_HOME")?.Trim().Trim('"');
        return string.IsNullOrWhiteSpace(home)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex")
            : home;
    }

    public static DataSourcePaths CreateDefault()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var codexRoot = ResolveCodexHome();
        var claudeConfigDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        var claudeRoot = string.IsNullOrWhiteSpace(claudeConfigDir)
            ? Path.Combine(userProfile, ".claude")
            : claudeConfigDir.Trim().Trim('"');

        return new DataSourcePaths
        {
            AntigravityConversationsDir = Path.Combine(userProfile, ".gemini", "antigravity", "conversations"),
            AntigravitySummariesDbPath = Path.Combine(userProfile, ".gemini", "antigravity", "conversation_summaries.db"),
            CodexSessionsDir = Path.Combine(codexRoot, "sessions"),
            CodexArchivedSessionsDir = Path.Combine(codexRoot, "archived_sessions"),
            CodexSessionIndexPath = Path.Combine(codexRoot, "session_index.jsonl"),
            DshLedgerPath = Path.Combine(userProfile, ".dsh", "storages", "cost-meter", "ledger.json"),
            MagpieUsagePath = Path.Combine(userProfile, ".config", "magpie", "usage.jsonl"),
            ClaudeProjectsDir = Path.Combine(claudeRoot, "projects"),
            ClaudeSessionsDir = Path.Combine(claudeRoot, "sessions"),
            ClaudeHistoryPath = Path.Combine(claudeRoot, "history.jsonl"),
            ClaudeStatsCachePath = Path.Combine(claudeRoot, "stats-cache.json")
        };
    }

    public static string GetToolDisplayName(ToolSource tool) => tool switch
    {
        ToolSource.Antigravity => "Antigravity",
        ToolSource.Codex => "Codex",
        ToolSource.Dsh => "dsh",
        ToolSource.ClaudeCode => "Claude Code",
        _ => tool.ToString()
    };
}
