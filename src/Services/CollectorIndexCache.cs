#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using Tokra.Models;

namespace Tokra.Services;

/// <summary>
/// Compact pre-aggregated per-file hourly buckets persisted to disk so warm startups
/// skip re-parsing gigabytes of unchanged Antigravity SQLite DBs, Codex JSONL logs,
/// and Magpie usage logs while retaining real hourly distribution and last-activity timestamps.
/// </summary>
public sealed class CollectorIndexCache : IDisposable
{
    public const int CurrentVersion = 5;
    public const byte UnknownHour = 255;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private static readonly ConcurrentDictionary<string, string> StringPool = new(StringComparer.Ordinal);

    private readonly string _cachePath;
    private readonly int _persistDebounceMs;
    private readonly bool _usingDefaultPath;
    private readonly object _saveLock = new();
    private IndexData? _memoryData;
    private System.Threading.Timer? _flushTimer;
    private long _lastPersistTick = long.MinValue / 2;
    private bool _dirty;
    private bool _legacyCleaned;
    private bool _disposed;

    public CollectorIndexCache(string? cachePath = null, int persistDebounceMs = 0)
    {
        _persistDebounceMs = Math.Max(0, persistDebounceMs);
        if (!string.IsNullOrWhiteSpace(cachePath))
        {
            _cachePath = cachePath;
            _usingDefaultPath = false;
        }
        else
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _cachePath = Path.Combine(localAppData, "Tokra", "collector-index-v5.json");
            _usingDefaultPath = true;
        }
    }

    public string CachePath => _cachePath;

    public static string InternString(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        // Guard against unbounded pool growth on pathological inputs.
        if (StringPool.Count > 4096)
        {
            return value;
        }

        return StringPool.GetOrAdd(value, static s => s);
    }

    public static DateTimeOffset LocalTimeFromYmdHour(int dateYmd, byte hour)
    {
        int year = dateYmd / 10000;
        int month = (dateYmd / 100) % 100;
        int day = dateYmd % 100;
        if (year >= 2000 && year <= 2100 && month >= 1 && month <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month))
        {
            int effectiveHour = hour <= 23 ? hour : 12;
            try
            {
                return new DateTimeOffset(new DateTime(year, month, day, effectiveHour, 0, 0, DateTimeKind.Local));
            }
            catch (ArgumentException)
            {
                // 极端时区夏令时跳过小时时安全回退至正午
                return new DateTimeOffset(new DateTime(year, month, day, 12, 0, 0, DateTimeKind.Local));
            }
        }

        return DateTimeOffset.Now;
    }

    public static DateTimeOffset LocalNoonFromYmd(int dateYmd)
    {
        return LocalTimeFromYmdHour(dateYmd, UnknownHour);
    }

    public static int ToDateYmd(DateTimeOffset timestamp)
    {
        var local = timestamp.ToLocalTime();
        return local.Year * 10000 + local.Month * 100 + local.Day;
    }

    public static UsageEvent BucketToEvent(ToolSource tool, CompactBucket bucket, string sourceTag)
    {
        bool hasHour = bucket.Hour <= 23;
        DateTimeOffset ts = hasHour
            ? LocalTimeFromYmdHour(bucket.DateYmd, bucket.Hour)
            : LocalNoonFromYmd(bucket.DateYmd);
        DateTimeOffset? lastTs = bucket.LastEventUnixMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(bucket.LastEventUnixMs).ToLocalTime()
            : null;

        return new UsageEvent(
            Tool: tool,
            Timestamp: ts,
            ModelName: InternString(ModelPricingService.NormalizeModelName(tool, bucket.Model)),
            Provider: InternString(bucket.Provider ?? string.Empty),
            UncachedInputTokens: bucket.UncachedIn,
            CacheReadTokens: bucket.CacheRead,
            CacheWriteTokens: bucket.CacheWrite,
            OutputTokens: bucket.Out,
            ReasoningTokens: bucket.Reasoning,
            CallCount: bucket.Calls > 0 ? bucket.Calls : 1,
            SourceTag: sourceTag,
            HasHourPrecision: hasHour,
            LastEventTimestamp: lastTs);
    }

    public static CompactBucket[] EventsToBuckets(IReadOnlyList<UsageEvent> events)
    {
        if (events.Count == 0)
        {
            return Array.Empty<CompactBucket>();
        }

        var map = new Dictionary<BucketKey, BucketAcc>(Math.Min(events.Count, 48));
        for (int i = 0; i < events.Count; i++)
        {
            var ev = events[i];
            var local = ev.Timestamp.ToLocalTime();
            int ymd = local.Year * 10000 + local.Month * 100 + local.Day;
            byte hour = ev.HasHourPrecision ? (byte)Math.Clamp(local.Hour, 0, 23) : UnknownHour;
            string model = InternString(string.IsNullOrWhiteSpace(ev.ModelName) ? "unknown" : ev.ModelName.Trim());
            string provider = InternString(ev.Provider?.Trim() ?? string.Empty);
            var key = new BucketKey(ymd, hour, model, provider);
            if (!map.TryGetValue(key, out var acc))
            {
                acc = new BucketAcc();
                map[key] = acc;
            }

            acc.Calls += ev.CallCount > 0 ? ev.CallCount : 1;
            acc.UncachedIn += Math.Max(0, ev.UncachedInputTokens);
            acc.CacheRead += Math.Max(0, ev.CacheReadTokens);
            acc.CacheWrite += Math.Max(0, ev.CacheWriteTokens);
            acc.Out += Math.Max(0, ev.OutputTokens);
            acc.Reasoning += Math.Max(0, ev.ReasoningTokens);

            if (ev.HasHourPrecision || ev.LastEventTimestamp.HasValue)
            {
                long evMs = (ev.LastEventTimestamp ?? ev.Timestamp).ToUnixTimeMilliseconds();
                if (evMs > acc.LastEventUnixMs)
                {
                    acc.LastEventUnixMs = evMs;
                }
            }
        }

        var buckets = new CompactBucket[map.Count];
        int idx = 0;
        foreach (var kv in map)
        {
            buckets[idx++] = new CompactBucket(
                kv.Key.DateYmd,
                kv.Key.Hour,
                kv.Key.Model,
                kv.Key.Provider,
                kv.Value.Calls,
                kv.Value.UncachedIn,
                kv.Value.CacheRead,
                kv.Value.CacheWrite,
                kv.Value.Out,
                kv.Value.Reasoning,
                kv.Value.LastEventUnixMs);
        }

        return buckets;
    }

    public static IReadOnlyList<UsageEvent> AggregateEventsByDay(
        ToolSource tool,
        IReadOnlyList<UsageEvent> events,
        string sourceTag)
    {
        if (events.Count == 0)
        {
            return Array.Empty<UsageEvent>();
        }

        var buckets = EventsToBuckets(events);
        var result = new UsageEvent[buckets.Length];
        for (int i = 0; i < buckets.Length; i++)
        {
            result[i] = BucketToEvent(tool, buckets[i], sourceTag);
        }

        return result;
    }

    public IndexData Load()
    {
        lock (_saveLock)
        {
            if (_memoryData is not null)
            {
                return _memoryData;
            }

            CleanupLegacyCacheFilesNoLock();
            _memoryData = LoadNoLock();
            return _memoryData;
        }
    }

    public void UpdateAntigravity(Dictionary<string, CachedAntigravityFile> files, bool deferPersist = false)
    {
        lock (_saveLock)
        {
            var data = EnsureMemoryDataNoLock();
            data.Version = CurrentVersion;
            data.AntigravityFiles = files;
            _dirty = true;
            if (!deferPersist)
            {
                PersistOrScheduleNoLock(forceImmediate: false);
            }
        }
    }

    public void UpdateCodex(Dictionary<string, CachedCodexFile> files, bool deferPersist = false)
    {
        lock (_saveLock)
        {
            var data = EnsureMemoryDataNoLock();
            data.Version = CurrentVersion;
            data.CodexFiles = files;
            _dirty = true;
            if (!deferPersist)
            {
                PersistOrScheduleNoLock(forceImmediate: false);
            }
        }
    }

    public void UpdateMagpie(CachedMagpieState? state, bool deferPersist = false)
    {
        lock (_saveLock)
        {
            var data = EnsureMemoryDataNoLock();
            data.Version = CurrentVersion;
            data.MagpieState = state;
            _dirty = true;
            if (!deferPersist)
            {
                PersistOrScheduleNoLock(forceImmediate: false);
            }
        }
    }

    public void UpdateClaudeFiles(Dictionary<string, CachedClaudeFile> files, bool deferPersist = false)
    {
        lock (_saveLock)
        {
            var data = EnsureMemoryDataNoLock();
            data.Version = CurrentVersion;
            data.ClaudeFiles = files;
            _dirty = true;
            if (!deferPersist)
            {
                PersistOrScheduleNoLock(forceImmediate: false);
            }
        }
    }

    public void UpdateClaudeMagpie(CachedClaudeMagpieState? state, bool deferPersist = false)
    {
        lock (_saveLock)
        {
            var data = EnsureMemoryDataNoLock();
            data.Version = CurrentVersion;
            data.ClaudeMagpieState = state;
            _dirty = true;
            if (!deferPersist)
            {
                PersistOrScheduleNoLock(forceImmediate: false);
            }
        }
    }

    public void Flush(bool forceImmediate = true)
    {
        lock (_saveLock)
        {
            if (!_dirty || _memoryData is null)
            {
                return;
            }

            PersistOrScheduleNoLock(forceImmediate);
        }
    }

    public void Save(IndexData data)
    {
        lock (_saveLock)
        {
            data.Version = CurrentVersion;
            _memoryData = data;
            _dirty = false;
            SaveNoLock(data);
        }
    }

    private IndexData EnsureMemoryDataNoLock()
    {
        if (_memoryData is null)
        {
            CleanupLegacyCacheFilesNoLock();
            _memoryData = LoadNoLock();
        }

        return _memoryData;
    }

    private void PersistOrScheduleNoLock(bool forceImmediate)
    {
        if (_disposed || _memoryData is null || !_dirty)
        {
            return;
        }

        bool fileMissing = !File.Exists(_cachePath);
        long elapsed = Environment.TickCount64 - _lastPersistTick;
        if (forceImmediate || _persistDebounceMs <= 0 || fileMissing || elapsed >= _persistDebounceMs)
        {
            _flushTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _dirty = false;
            SaveNoLock(_memoryData);
            return;
        }

        int minWaitMs = Math.Min(1000, _persistDebounceMs);
        int waitMs = Math.Clamp((int)(_persistDebounceMs - elapsed), minWaitMs, _persistDebounceMs);
        if (_flushTimer is null)
        {
            _flushTimer = new System.Threading.Timer(_ => Flush(forceImmediate: true), null, waitMs, Timeout.Infinite);
        }
        else
        {
            _flushTimer.Change(waitMs, Timeout.Infinite);
        }
    }

    private void CleanupLegacyCacheFilesNoLock()
    {
        if (_legacyCleaned || !_usingDefaultPath)
        {
            return;
        }

        _legacyCleaned = true;
        try
        {
            string? dir = Path.GetDirectoryName(_cachePath);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                return;
            }

            string[] legacyNames = ["collector-index-v1.json", "collector-index-v2.json", "collector-index-v3.json"];
            foreach (string name in legacyNames)
            {
                string p = Path.Combine(dir, name);
                if (File.Exists(p))
                {
                    try
                    {
                        File.Delete(p);
                    }
                    catch
                    {
                        // 忽略占用或权限异常
                    }
                }
            }
        }
        catch
        {
            // 清理旧索引不影响主流程
        }
    }

    public void Dispose()
    {
        lock (_saveLock)
        {
            if (_disposed)
            {
                return;
            }

            if (_dirty && _memoryData is not null)
            {
                _dirty = false;
                SaveNoLock(_memoryData);
            }

            _disposed = true;
            _flushTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _flushTimer?.Dispose();
            _flushTimer = null;
        }
    }

    private IndexData LoadNoLock()
    {
        try
        {
            if (!File.Exists(_cachePath))
            {
                return new IndexData();
            }

            using var fs = new FileStream(
                _cachePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var data = JsonSerializer.Deserialize<IndexData>(fs, SerializerOptions);
            if (data is null || data.Version != CurrentVersion)
            {
                return new IndexData();
            }

            data.AntigravityFiles ??= new Dictionary<string, CachedAntigravityFile>(StringComparer.OrdinalIgnoreCase);
            data.CodexFiles ??= new Dictionary<string, CachedCodexFile>(StringComparer.OrdinalIgnoreCase);
            data.ClaudeFiles ??= new Dictionary<string, CachedClaudeFile>(StringComparer.OrdinalIgnoreCase);
            return data;
        }
        catch
        {
            return new IndexData();
        }
    }

    private void SaveNoLock(IndexData data)
    {
        try
        {
            var dir = Path.GetDirectoryName(_cachePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tempPath = $"{_cachePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(fs, data, SerializerOptions);
                }

                File.Move(tempPath, _cachePath, overwrite: true);
                _lastPersistTick = Environment.TickCount64;
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // Ignore temp cleanup failure.
                }
            }
        }
        catch
        {
            // Cache persistence is best-effort and must never break collection.
        }
    }

    public sealed class IndexData
    {
        public int Version { get; set; } = CurrentVersion;
        public Dictionary<string, CachedAntigravityFile> AntigravityFiles { get; set; } =
            new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, CachedCodexFile> CodexFiles { get; set; } =
            new(StringComparer.OrdinalIgnoreCase);
        public CachedMagpieState? MagpieState { get; set; }
        public Dictionary<string, CachedClaudeFile> ClaudeFiles { get; set; } =
            new(StringComparer.OrdinalIgnoreCase);
        public CachedClaudeMagpieState? ClaudeMagpieState { get; set; }
    }

    public sealed record CachedMagpieState(
        string FilePath,
        long Offset,
        long LastWriteTicksUtc,
        long TotalCalls,
        CompactBucket[] Buckets,
        string[] DshDates,
        string? Boundary = null);

    public sealed record CachedClaudeMessage(
        string ResponseId,
        string RequestId,
        int DateYmd,
        byte Hour,
        string Model,
        string Provider,
        long UncachedIn,
        long CacheRead,
        long CacheWrite,
        long Out,
        long Reasoning,
        long UnixMs);

    public sealed record CachedClaudeCostModel(
        string Model,
        string Provider,
        long UncachedIn,
        long CacheRead,
        long CacheWrite,
        long Out,
        long Reasoning);

    public sealed record CachedClaudeFile(
        long Len,
        long Ticks,
        string SessionId,
        bool IsSubagent,
        string WorkspacePath,
        string Title,
        long LastContextTokens,
        long ContextWindowTokens,
        long LastActivityUnixMs,
        int ZeroUsageAssistantCount,
        CachedClaudeMessage[] Messages,
        CachedClaudeCostModel[] CostStateModels);

    public sealed record CachedClaudeMagpieSession(
        string SessionId,
        string PrimaryModel,
        long LastContextTokens,
        long ContextWindowTokens,
        long LastActivityUnixMs,
        CompactBucket[] Buckets);

    public sealed record CachedClaudeMagpieState(
        string FilePath,
        long Offset,
        long LastWriteTicksUtc,
        long TotalCalls,
        CompactBucket[] Buckets,
        string[] CoveredDates,
        string[] ResponseIds,
        CachedClaudeMagpieSession[] Sessions,
        string? Boundary = null);

    public sealed record CachedSessionMeta(
        string SessionId,
        string Title,
        string WorkspacePath,
        string PrimaryModel,
        long LastContextTokens,
        long ContextWindowTokens,
        long LastActivityUnixMs);

    public sealed record CachedAntigravityFile(
        long DbLen,
        long DbTicks,
        long WalLen,
        long WalTicks,
        CompactBucket[] Buckets,
        CachedSessionMeta? Session = null);

    public sealed record CachedCodexFile(
        long Len,
        long Ticks,
        CompactBucket[] Buckets,
        CachedSessionMeta? Session = null);

    public static string NormalizeWorkspacePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string s = raw.Trim().Trim('"');
        if (s.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            s = TryDecodeWorkspaceUri(s);
            if (string.IsNullOrEmpty(s))
            {
                return string.Empty;
            }
        }

        if (s.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            s = s[4..];
        }
        else if (s.StartsWith("//?/", StringComparison.Ordinal))
        {
            s = s[4..];
        }

        s = s.Replace('/', '\\').Trim();
        while (s.Length > 3 && s.EndsWith('\\'))
        {
            s = s[..^1];
        }

        if (s.Length >= 2 && s[1] == ':' && char.IsAsciiLetterLower(s[0]))
        {
            s = char.ToUpperInvariant(s[0]) + s[1..];
        }

        return s;
    }

    public static string TryDecodeWorkspaceUri(string uriText)
    {
        if (string.IsNullOrWhiteSpace(uriText))
        {
            return string.Empty;
        }

        try
        {
            string decoded = Uri.UnescapeDataString(uriText.Trim());
            if (decoded.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
            {
                string rest = decoded[8..];
                if (rest.Length >= 2 && rest[1] == ':')
                {
                    return rest.Replace('/', '\\');
                }

                return "\\" + rest.Replace('/', '\\');
            }

            if (decoded.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                string rest = decoded[7..];
                if (rest.Length >= 2 && rest[1] == ':')
                {
                    return rest.Replace('/', '\\');
                }

                return @"\\" + rest.Replace('/', '\\');
            }

            if (Uri.TryCreate(decoded, UriKind.Absolute, out var uri) && uri.IsFile)
            {
                string local = Uri.UnescapeDataString(uri.LocalPath);
                if (local.Length >= 3 && local[0] == '\\' && local[2] == ':')
                {
                    local = local[1..];
                }

                return local;
            }

            return decoded.Replace('/', '\\');
        }
        catch
        {
            return string.Empty;
        }
    }

    public static string ExtractProjectName(string normalizedWorkspacePath)
    {
        if (string.IsNullOrWhiteSpace(normalizedWorkspacePath))
        {
            return string.Empty;
        }

        string trimmed = normalizedWorkspacePath.TrimEnd('\\', '/');
        if (trimmed.Length == 2 && trimmed[1] == ':')
        {
            return trimmed;
        }

        int sep = trimmed.LastIndexOfAny(['\\', '/']);
        if (sep >= 0 && sep < trimmed.Length - 1)
        {
            return trimmed[(sep + 1)..];
        }

        return trimmed;
    }

    public static string FormatCompactWorkspacePath(string normalizedWorkspacePath)
    {
        if (string.IsNullOrWhiteSpace(normalizedWorkspacePath))
        {
            return string.Empty;
        }

        string path = normalizedWorkspacePath;
        string userProfile = NormalizeWorkspacePath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (!string.IsNullOrEmpty(userProfile) &&
            path.StartsWith(userProfile, StringComparison.OrdinalIgnoreCase))
        {
            string suffix = path[userProfile.Length..];
            if (string.IsNullOrEmpty(suffix))
            {
                return "~";
            }

            if (suffix[0] == '\\')
            {
                path = "~" + suffix;
            }
        }

        if (path.Length <= 40)
        {
            return path;
        }

        string[] parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 4)
        {
            return $"{parts[0]}\\...\\{parts[^2]}\\{parts[^1]}";
        }

        return path[..18] + "..." + path[^18..];
    }

    public readonly record struct CompactBucket(
        int DateYmd,
        byte Hour,
        string Model,
        string Provider,
        int Calls,
        long UncachedIn,
        long CacheRead,
        long CacheWrite,
        long Out,
        long Reasoning,
        long LastEventUnixMs);

    private readonly struct BucketKey : IEquatable<BucketKey>
    {
        public int DateYmd { get; }
        public byte Hour { get; }
        public string Model { get; }
        public string Provider { get; }

        public BucketKey(int dateYmd, byte hour, string model, string provider)
        {
            DateYmd = dateYmd;
            Hour = hour;
            Model = model;
            Provider = provider;
        }

        public bool Equals(BucketKey other) =>
            DateYmd == other.DateYmd &&
            Hour == other.Hour &&
            string.Equals(Model, other.Model, StringComparison.Ordinal) &&
            string.Equals(Provider, other.Provider, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is BucketKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(DateYmd, Hour, Model, Provider);
    }

    private sealed class BucketAcc
    {
        public int Calls;
        public long UncachedIn;
        public long CacheRead;
        public long CacheWrite;
        public long Out;
        public long Reasoning;
        public long LastEventUnixMs;
    }

    public static string DateKeyFromYmd(int dateYmd)
    {
        int year = dateYmd / 10000;
        int month = (dateYmd / 100) % 100;
        int day = dateYmd % 100;
        return string.Create(10, (year, month, day), static (span, state) =>
        {
            state.year.TryFormat(span[..4], out _, "D4", CultureInfo.InvariantCulture);
            span[4] = '-';
            state.month.TryFormat(span.Slice(5, 2), out _, "D2", CultureInfo.InvariantCulture);
            span[7] = '-';
            state.day.TryFormat(span.Slice(8, 2), out _, "D2", CultureInfo.InvariantCulture);
        });
    }
}
