using System.Text.Json;
using System.Text.Json.Serialization;
using Tokra.Models;

namespace Tokra.Services;

public enum HudMetric { Tokens, Cost, Output, Rate }
public enum PriceSource { Family, Fallback, Free, Custom, Mixed }

public sealed record ModelPrice(
    [property: JsonRequired] double Input,
    [property: JsonRequired] double Read,
    [property: JsonRequired] double Write,
    [property: JsonRequired] double Output)
{
    internal bool Valid => new[] { Input, Read, Write, Output }.All(v => double.IsFinite(v) && v >= 0 && v <= 1_000_000);
}

// Separate from window preferences so a running older version cannot overwrite user rates.
public sealed class AnalysisOptions
{
    public string? CodexHome { get; init; }
    public string? ClaudeHome { get; init; }
    public string? AntigravityHome { get; init; }
    public string? DshLedger { get; init; }
    public string? MagpieLog { get; init; }
    public Dictionary<string, ModelPrice> Prices { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> CacheSeconds { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public int DefaultCacheSeconds { get; init; } = 300;
    public bool BudgetAlerts { get; init; }
    public HudMetric HudMetric { get; init; }
    [JsonIgnore] public string? Warning { get; private init; }
    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Tokra", "analysis.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static AnalysisOptions Load(string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path)) return new();
        try
        {
            var settings = JsonSerializer.Deserialize<AnalysisOptions>(File.ReadAllText(path), Json)
                ?? throw new InvalidDataException("缺少配置内容");
            settings.Validate();
            return settings;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            return new() { Warning = $"分析配置读取失败，已使用默认值。{ex.Message}" };
        }
    }

    public void Save(string? path = null)
    {
        Validate();
        path = Path.GetFullPath(path ?? DefaultPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    internal void Validate()
    {
        foreach (var path in new[] { CodexHome, ClaudeHome, AntigravityHome, DshLedger, MagpieLog })
            if (path != null && (!Path.IsPathFullyQualified(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0))
                throw new InvalidDataException("数据源需要绝对路径");
        if (!Enum.IsDefined(HudMetric) || DefaultCacheSeconds is < 1 or > 86400 ||
            CacheSeconds is null || CacheSeconds.Any(k => string.IsNullOrWhiteSpace(k.Key) || k.Value is < 1 or > 86400))
            throw new InvalidDataException("请检查悬浮窗指标和缓存秒数（1–86400）");
        if (Prices is null || Prices.Any(k => string.IsNullOrWhiteSpace(k.Key) || k.Value is null || !k.Value.Valid))
            throw new InvalidDataException("请检查模型名和每百万 Token 费率");
        if (Prices.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != Prices.Count ||
            CacheSeconds.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != CacheSeconds.Count)
            throw new InvalidDataException("模型名重复");
    }

    public DataSourcePaths ResolvePaths()
    {
        var paths = DataSourcePaths.CreateDefault();
        if (CodexHome != null)
        {
            paths.CodexSessionsDir = Path.Combine(CodexHome, "sessions");
            paths.CodexArchivedSessionsDir = Path.Combine(CodexHome, "archived_sessions");
            paths.CodexSessionIndexPath = Path.Combine(CodexHome, "session_index.jsonl");
        }
        if (ClaudeHome != null)
        {
            paths.ClaudeProjectsDir = Path.Combine(ClaudeHome, "projects");
            paths.ClaudeSessionsDir = Path.Combine(ClaudeHome, "sessions");
            paths.ClaudeStatsCachePath = Path.Combine(ClaudeHome, "stats-cache.json");
            paths.ClaudeHistoryPath = Path.Combine(ClaudeHome, "history.jsonl");
        }
        if (AntigravityHome != null)
        {
            paths.AntigravityConversationsDir = Path.Combine(AntigravityHome, "conversations");
            paths.AntigravitySummariesDbPath = Path.Combine(AntigravityHome, "conversation_summaries.db");
        }
        paths.DshLedgerPath = DshLedger ?? paths.DshLedgerPath;
        paths.MagpieUsagePath = MagpieLog ?? paths.MagpieUsagePath;
        return paths;
    }
}

public sealed class BudgetMonitor
{
    private DateOnly _day;
    private double _limit;
    private int _notified;

    public int Check(DateOnly day, double spend, double limit)
    {
        if (limit <= 0 || !double.IsFinite(limit) || !double.IsFinite(spend)) return 0;
        if (day != _day || _limit != limit)
        {
            _day = day;
            _limit = limit;
            _notified = 0;
        }
        int threshold = spend >= limit ? 100 : spend >= limit * 0.8 ? 80 : 0;
        if (threshold <= _notified) return 0;
        return _notified = threshold;
    }
}
