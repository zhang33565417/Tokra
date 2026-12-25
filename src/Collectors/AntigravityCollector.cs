#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using Tokra.Data;
using Tokra.Models;
using Tokra.Services;

namespace Tokra.Collectors;

public sealed record CollectorSessionData(
    ToolSource Tool,
    CollectorIndexCache.CachedSessionMeta Meta,
    CollectorIndexCache.CompactBucket[] Buckets);

public sealed record CollectorResult(
    IReadOnlyList<UsageEvent> Events,
    SourceDiagnostic Diagnostic,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<CollectorSessionData>? Sessions = null);

/// <summary>
/// Collects token usage from Antigravity conversation SQLite databases (*.db)
/// via read-only winsqlite3.dll P/Invoke and Protobuf wire decoding.
/// Caches parsed events per DB file using (db size, db mtime, wal size, wal mtime).
/// </summary>
public sealed class AntigravityCollector
{
    private const long MinValidUnixSeconds = 946684800L;   // 2000-01-01T00:00:00Z
    private const long MaxValidUnixSeconds = 4102444800L;  // 2100-01-01T00:00:00Z

    private readonly string _conversationsDir;
    private readonly string _summariesDbPath;
    private readonly CollectorIndexCache? _indexCache;
    private readonly ConcurrentDictionary<string, CachedDbEntry> _cache = new(StringComparer.OrdinalIgnoreCase);

    private DbFileStamp _summariesStamp;
    private Dictionary<string, ConversationSummaryRow> _summariesMap = new(StringComparer.OrdinalIgnoreCase);

    public bool LastRunHadHeavyParse { get; private set; }

    public AntigravityCollector(
        string conversationsDir,
        CollectorIndexCache? indexCache = null,
        string? summariesDbPath = null)
    {
        _conversationsDir = conversationsDir ?? string.Empty;
        _summariesDbPath = summariesDbPath ?? string.Empty;
        _indexCache = indexCache;

        if (_indexCache is not null)
        {
            var data = _indexCache.Load();
            foreach (var kv in data.AntigravityFiles)
            {
                var entry = kv.Value;
                var events = BucketsToEvents(entry.Buckets);
                _cache[kv.Key] = new CachedDbEntry(
                    new DbFileStamp(entry.DbLen, entry.DbTicks, entry.WalLen, entry.WalTicks),
                    events,
                    entry.Buckets,
                    entry.Session);
            }
        }
    }

    public CollectorResult Collect(CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var warnings = new List<string>();
        var allEvents = new List<UsageEvent>();
        LastRunHadHeavyParse = false;

        if (string.IsNullOrWhiteSpace(_conversationsDir) || !Directory.Exists(_conversationsDir))
        {
            sw.Stop();
            return new CollectorResult(
                allEvents,
                new SourceDiagnostic(
                    ToolSource.Antigravity,
                    _conversationsDir,
                    FilesScanned: 0,
                    EventsLoaded: 0,
                    ElapsedMs: sw.ElapsedMilliseconds,
                    Available: false,
                    Note: "未找到 Antigravity 对话目录"),
                warnings);
        }

        if (!WinSqliteReader.IsAvailable())
        {
            sw.Stop();
            const string msg = "winsqlite3.dll 不可用，跳过 Antigravity SQLite 采集。";
            warnings.Add(msg);
            return new CollectorResult(
                allEvents,
                new SourceDiagnostic(
                    ToolSource.Antigravity,
                    _conversationsDir,
                    FilesScanned: 0,
                    EventsLoaded: 0,
                    ElapsedMs: sw.ElapsedMilliseconds,
                    Available: false,
                    Note: msg),
                warnings);
        }

        string[] dbFiles;
        try
        {
            dbFiles = Directory.GetFiles(_conversationsDir, "*.db", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex)
        {
            sw.Stop();
            warnings.Add($"枚举 Antigravity 目录失败: {ex.Message}");
            return new CollectorResult(
                allEvents,
                new SourceDiagnostic(
                    ToolSource.Antigravity,
                    _conversationsDir,
                    FilesScanned: 0,
                    EventsLoaded: 0,
                    ElapsedMs: sw.ElapsedMilliseconds,
                    Available: false,
                    Note: ex.Message),
                warnings);
        }

        var seenPaths = new HashSet<string>(dbFiles.Length, StringComparer.OrdinalIgnoreCase);
        var sessions = new List<CollectorSessionData>(dbFiles.Length);
        RefreshConversationSummaries();

        int cacheHits = 0;
        int parsedNow = 0;
        long parsedBytes = 0;
        int prunedCount = 0;
        long totalCallsLoaded = 0;
        byte[]? blobBuffer = null;

        foreach (var dbPath in dbFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            seenPaths.Add(dbPath);

            DbFileStamp stamp;
            try
            {
                stamp = ReadStamp(dbPath);
            }
            catch (Exception ex)
            {
                warnings.Add($"读取文件属性失败 ({Path.GetFileName(dbPath)}): {ex.Message}");
                continue;
            }

            if (_cache.TryGetValue(dbPath, out var cached) && cached.Stamp == stamp)
            {
                cacheHits++;
                if (cached.Events.Length > 0)
                {
                    allEvents.AddRange(cached.Events);
                    for (int i = 0; i < cached.Events.Length; i++)
                    {
                        totalCallsLoaded += cached.Events[i].CallCount;
                    }

                    var enriched = EnrichSessionMeta(dbPath, cached.Buckets, cached.Session);
                    if (enriched is not null)
                    {
                        sessions.Add(new CollectorSessionData(ToolSource.Antigravity, enriched, cached.Buckets));
                    }
                }

                continue;
            }

            if (TryParseDatabase(dbPath, stamp, ref blobBuffer, out var dbBuckets, out var parsedSession, out var dbWarning))
            {
                parsedNow++;
                parsedBytes += Math.Max(0, stamp.DbLength) + Math.Max(0, stamp.WalLength);
                var dbEvents = BucketsToEvents(dbBuckets);
                var enriched = dbBuckets.Length > 0 ? EnrichSessionMeta(dbPath, dbBuckets, parsedSession) : null;
                _cache[dbPath] = new CachedDbEntry(stamp, dbEvents, dbBuckets, enriched);
                if (dbEvents.Length > 0)
                {
                    allEvents.AddRange(dbEvents);
                    for (int i = 0; i < dbEvents.Length; i++)
                    {
                        totalCallsLoaded += dbEvents[i].CallCount;
                    }

                    if (enriched is not null)
                    {
                        sessions.Add(new CollectorSessionData(ToolSource.Antigravity, enriched, dbBuckets));
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(dbWarning))
            {
                warnings.Add($"跳过 Antigravity DB ({Path.GetFileName(dbPath)}): {dbWarning}");
            }
        }

        // Prune removed files from cache.
        foreach (var key in _cache.Keys)
        {
            if (!seenPaths.Contains(key))
            {
                if (_cache.TryRemove(key, out _))
                {
                    prunedCount++;
                }
            }
        }

        if (parsedNow > 0)
        {
            WinSqliteReader.ReleaseNativeMemory();
        }

        if (_indexCache is not null && (parsedNow > 0 || prunedCount > 0))
        {
            var persistMap = new Dictionary<string, CollectorIndexCache.CachedAntigravityFile>(
                _cache.Count,
                StringComparer.OrdinalIgnoreCase);
            foreach (var kv in _cache)
            {
                persistMap[kv.Key] = new CollectorIndexCache.CachedAntigravityFile(
                    kv.Value.Stamp.DbLength,
                    kv.Value.Stamp.DbLastWriteTicksUtc,
                    kv.Value.Stamp.WalLength,
                    kv.Value.Stamp.WalLastWriteTicksUtc,
                    kv.Value.Buckets,
                    kv.Value.Session);
            }

            _indexCache.UpdateAntigravity(persistMap, deferPersist: true);
        }

        LastRunHadHeavyParse = parsedNow >= 5 || parsedBytes >= 2L * 1024 * 1024;
        sw.Stop();
        var note = dbFiles.Length == 0
            ? "目录下暂无对话数据库"
            : $"缓存命中 {cacheHits}/{dbFiles.Length}，新解析 {parsedNow}";

        return new CollectorResult(
            allEvents,
            new SourceDiagnostic(
                ToolSource.Antigravity,
                _conversationsDir,
                FilesScanned: dbFiles.Length,
                EventsLoaded: (int)Math.Min(totalCallsLoaded, int.MaxValue),
                ElapsedMs: sw.ElapsedMilliseconds,
                Available: true,
                Note: note),
            warnings,
            sessions);
    }

    private static UsageEvent[] BucketsToEvents(CollectorIndexCache.CompactBucket[] buckets)
    {
        if (buckets.Length == 0)
        {
            return Array.Empty<UsageEvent>();
        }

        var events = new UsageEvent[buckets.Length];
        for (int i = 0; i < buckets.Length; i++)
        {
            events[i] = CollectorIndexCache.BucketToEvent(ToolSource.Antigravity, buckets[i], "gen_metadata");
        }

        return events;
    }

    private static DbFileStamp ReadStamp(string dbPath)
    {
        var dbInfo = new FileInfo(dbPath);
        long dbLen = dbInfo.Exists ? dbInfo.Length : 0;
        long dbTicks = dbInfo.Exists ? dbInfo.LastWriteTimeUtc.Ticks : 0;

        var walPath = dbPath + "-wal";
        long walLen = 0;
        long walTicks = 0;
        if (File.Exists(walPath))
        {
            var walInfo = new FileInfo(walPath);
            if (walInfo.Exists)
            {
                walLen = walInfo.Length;
                walTicks = walInfo.LastWriteTimeUtc.Ticks;
            }
        }

        return new DbFileStamp(dbLen, dbTicks, walLen, walTicks);
    }

    private static bool TryParseDatabase(
        string dbPath,
        DbFileStamp stamp,
        ref byte[]? blobBuffer,
        out CollectorIndexCache.CompactBucket[] buckets,
        out CollectorIndexCache.CachedSessionMeta? sessionMeta,
        out string? warning)
    {
        buckets = Array.Empty<CollectorIndexCache.CompactBucket>();
        sessionMeta = null;
        warning = null;

        if (!WinSqliteReader.TryOpenReadOnly(dbPath, out var db, out var openError) || db is null)
        {
            warning = openError ?? "无法只读打开数据库";
            return false;
        }

        using (db)
        {
            if (!db.TableExists("gen_metadata"))
            {
                return true;
            }

            var responseIdToTime = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            var stepIdxToTime = new Dictionary<long, DateTimeOffset>();

            if (db.TableExists("steps"))
            {
                if (db.TryPrepare("SELECT idx, metadata FROM steps;", out var stepStmt, out _))
                {
                    using (stepStmt)
                    {
                        while (true)
                        {
                            int rc = stepStmt!.Step();
                            if (rc == WinSqliteReader.SQLITE_ROW)
                            {
                                long stepIdx = stepStmt.GetInt64(0);
                                int metaLen = stepStmt.ReadBlobInto(1, ref blobBuffer);
                                if (metaLen > 0 && blobBuffer is not null)
                                {
                                    ParseStepMetadata(
                                        new ReadOnlyMemory<byte>(blobBuffer, 0, metaLen),
                                        stepIdx,
                                        responseIdToTime,
                                        stepIdxToTime);
                                }
                            }
                            else
                            {
                                break;
                            }
                        }
                    }
                }
            }

            long fallbackTicks = Math.Max(stamp.DbLastWriteTicksUtc, stamp.WalLastWriteTicksUtc);
            var fallbackTime = fallbackTicks > 0
                ? new DateTimeOffset(fallbackTicks, TimeSpan.Zero).ToLocalTime()
                : DateTimeOffset.Now;

            if (!db.TryPrepare("SELECT idx, data FROM gen_metadata ORDER BY idx ASC;", out var gmStmt, out var prepErr) || gmStmt is null)
            {
                warning = prepErr ?? "查询 gen_metadata 失败";
                return false;
            }

            List<UsageEvent>? rawEvents = null;
            Dictionary<string, (long LastMs, long LastCtx)>? lastContextByModel = null;
            long lastContextTokens = 0;
            long lastActivityMs = 0;
            string lastModel = string.Empty;
            string lastProvider = string.Empty;
            using (gmStmt)
            {
                while (true)
                {
                    int rc = gmStmt.Step();
                    if (rc == WinSqliteReader.SQLITE_ROW)
                    {
                        int dataLen = gmStmt.ReadBlobInto(1, ref blobBuffer);
                        if (dataLen > 0 && blobBuffer is not null)
                        {
                            var ev = ParseGenMetadata(
                                new ReadOnlyMemory<byte>(blobBuffer, 0, dataLen),
                                responseIdToTime,
                                stepIdxToTime,
                                fallbackTime);
                            if (ev is not null)
                            {
                                rawEvents ??= new List<UsageEvent>(16);
                                rawEvents.Add(ev);

                                long evMs = ev.Timestamp.ToUnixTimeMilliseconds();
                                long evCtx = Math.Max(0L, ev.UncachedInputTokens + ev.CacheReadTokens);
                                if (evCtx > 0 && !string.IsNullOrWhiteSpace(ev.ModelName))
                                {
                                    lastContextByModel ??= new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
                                    if (!lastContextByModel.TryGetValue(ev.ModelName, out var prevM) || evMs >= prevM.LastMs)
                                    {
                                        lastContextByModel[ev.ModelName] = (evMs, evCtx);
                                    }
                                }

                                if (evMs >= lastActivityMs)
                                {
                                    lastActivityMs = evMs;
                                    lastContextTokens = evCtx;
                                    lastModel = ev.ModelName;
                                    lastProvider = ev.Provider;
                                }
                            }
                        }
                    }
                    else if (rc == WinSqliteReader.SQLITE_DONE)
                    {
                        break;
                    }
                    else
                    {
                        warning = $"读取 gen_metadata 中断 (rc={rc}): {gmStmt.LastError}";
                        return false;
                    }
                }
            }

            if (rawEvents is { Count: > 0 })
            {
                buckets = CollectorIndexCache.EventsToBuckets(rawEvents);
                string convId = Path.GetFileNameWithoutExtension(dbPath);
                string primaryModel = ResolveDominantModel(buckets, lastModel);
                // 优先取主力模型最近一次请求的上下文占用，避免结尾轻量辅助小模型请求覆盖真实上下文长度
                long effectiveContextTokens = lastContextTokens;
                if (lastContextByModel is not null && lastContextByModel.TryGetValue(primaryModel, out var primaryCtx))
                {
                    effectiveContextTokens = primaryCtx.LastCtx;
                }

                long ctxWin = ModelPricingService.GetDefaultContextWindow(primaryModel, lastProvider);
                if (effectiveContextTokens > ctxWin && ctxWin < 1_000_000L)
                {
                    ctxWin = 1_000_000L;
                }

                sessionMeta = new CollectorIndexCache.CachedSessionMeta(
                    SessionId: convId,
                    Title: string.Empty,
                    WorkspacePath: string.Empty,
                    PrimaryModel: primaryModel,
                    LastContextTokens: effectiveContextTokens,
                    ContextWindowTokens: ctxWin,
                    LastActivityUnixMs: lastActivityMs > 0 ? lastActivityMs : fallbackTime.ToUnixTimeMilliseconds());
            }

            return true;
        }
    }

    private void RefreshConversationSummaries()
    {
        if (string.IsNullOrWhiteSpace(_summariesDbPath) || !File.Exists(_summariesDbPath))
        {
            return;
        }

        DbFileStamp stamp;
        try
        {
            stamp = ReadStamp(_summariesDbPath);
        }
        catch
        {
            return;
        }

        if (stamp == _summariesStamp && _summariesMap.Count > 0)
        {
            return;
        }

        if (!WinSqliteReader.TryOpenReadOnly(_summariesDbPath, out var db, out _) || db is null)
        {
            return;
        }

        using (db)
        {
            if (!db.TableExists("conversation_summaries"))
            {
                return;
            }

            if (!db.TryPrepare(
                "SELECT conversation_id, title, workspace_uris, agent_name FROM conversation_summaries;",
                out var stmt,
                out _) || stmt is null)
            {
                return;
            }

            var nextMap = new Dictionary<string, ConversationSummaryRow>(StringComparer.OrdinalIgnoreCase);
            using (stmt)
            {
                while (stmt.Step() == WinSqliteReader.SQLITE_ROW)
                {
                    string? convId = stmt.GetString(0);
                    if (string.IsNullOrWhiteSpace(convId))
                    {
                        continue;
                    }

                    string title = (stmt.GetString(1) ?? string.Empty).Trim();
                    string wsJson = stmt.GetString(2) ?? string.Empty;
                    string agentName = (stmt.GetString(3) ?? string.Empty).Trim();
                    string wsPath = ExtractFirstWorkspaceFromJson(wsJson);

                    nextMap[convId.Trim()] = new ConversationSummaryRow(title, wsPath, agentName);
                }
            }

            _summariesMap = nextMap;
            _summariesStamp = stamp;
        }
    }

    private CollectorIndexCache.CachedSessionMeta? EnrichSessionMeta(
        string dbPath,
        CollectorIndexCache.CompactBucket[] buckets,
        CollectorIndexCache.CachedSessionMeta? existing)
    {
        if (buckets.Length == 0)
        {
            return null;
        }

        string convId = !string.IsNullOrWhiteSpace(existing?.SessionId)
            ? existing.SessionId
            : Path.GetFileNameWithoutExtension(dbPath);

        string primaryModel = !string.IsNullOrWhiteSpace(existing?.PrimaryModel)
            ? existing.PrimaryModel
            : ResolveDominantModel(buckets, "antigravity-unknown");
        primaryModel = CollectorIndexCache.InternString(
            ModelPricingService.NormalizeModelName(ToolSource.Antigravity, primaryModel));

        long lastMs = existing?.LastActivityUnixMs ?? 0;
        if (lastMs <= 0)
        {
            for (int i = 0; i < buckets.Length; i++)
            {
                if (buckets[i].LastEventUnixMs > lastMs)
                {
                    lastMs = buckets[i].LastEventUnixMs;
                }
            }
        }

        string title = existing?.Title ?? string.Empty;
        string workspace = existing?.WorkspacePath ?? string.Empty;

        if (_summariesMap.TryGetValue(convId, out var summary))
        {
            if (!string.IsNullOrWhiteSpace(summary.Title))
            {
                title = summary.Title;
            }
            else if (string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(summary.AgentName))
            {
                title = $"子代理 · {summary.AgentName}";
            }

            if (!string.IsNullOrWhiteSpace(summary.WorkspacePath))
            {
                workspace = summary.WorkspacePath;
            }
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            string shortId = convId.Length > 8 ? convId[..8] : convId;
            title = $"Antigravity 对话 {shortId}";
        }

        long ctxUsed = existing?.LastContextTokens ?? 0;
        long ctxWin = existing is { ContextWindowTokens: > 0 }
            ? existing.ContextWindowTokens
            : ModelPricingService.GetDefaultContextWindow(primaryModel);

        return new CollectorIndexCache.CachedSessionMeta(
            SessionId: convId,
            Title: title,
            WorkspacePath: workspace,
            PrimaryModel: primaryModel,
            LastContextTokens: ctxUsed,
            ContextWindowTokens: ctxWin,
            LastActivityUnixMs: lastMs);
    }

    private static string ExtractFirstWorkspaceFromJson(string wsJson)
    {
        if (string.IsNullOrWhiteSpace(wsJson))
        {
            return string.Empty;
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(wsJson);
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var elem in doc.RootElement.EnumerateArray())
                {
                    if (elem.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        string normalized = CollectorIndexCache.NormalizeWorkspacePath(elem.GetString());
                        if (!string.IsNullOrEmpty(normalized))
                        {
                            return normalized;
                        }
                    }
                }
            }
        }
        catch
        {
            // 非法 JSON 时静默忽略
        }

        return string.Empty;
    }

    private static string ResolveDominantModel(CollectorIndexCache.CompactBucket[] buckets, string fallback)
    {
        string bestModel = fallback;
        long bestTokens = -1;
        for (int i = 0; i < buckets.Length; i++)
        {
            var b = buckets[i];
            long t = b.UncachedIn + b.CacheRead + b.CacheWrite + b.Out;
            if (t > bestTokens && !string.IsNullOrWhiteSpace(b.Model))
            {
                bestTokens = t;
                bestModel = b.Model;
            }
        }

        return string.IsNullOrWhiteSpace(bestModel) ? "antigravity-unknown" : bestModel;
    }

    private static void ParseStepMetadata(
        ReadOnlyMemory<byte> blob,
        long stepIdx,
        Dictionary<string, DateTimeOffset> responseIdToTime,
        Dictionary<long, DateTimeOffset> stepIdxToTime)
    {
        var reader = new ProtoWireReader(blob);
        DateTimeOffset? stepTime = null;
        string? ridFromField9_7 = null;
        string? ridFromField9_11 = null;
        string? ridFromField9_12 = null;
        string? ridFromField35 = null;

        while (reader.TryReadTag(out int fieldNum, out int wireType))
        {
            if (fieldNum == 1 && wireType == ProtoWireReader.WireTypeLengthDelimited)
            {
                if (!reader.TryReadSubMessage(out var tsReader))
                {
                    break;
                }

                while (tsReader.TryReadTag(out int tsField, out int tsWire))
                {
                    if (tsField == 1 && tsWire == ProtoWireReader.WireTypeVarint)
                    {
                        if (tsReader.TryReadInt64(out long unixSec) &&
                            unixSec >= MinValidUnixSeconds &&
                            unixSec <= MaxValidUnixSeconds)
                        {
                            stepTime = DateTimeOffset.FromUnixTimeSeconds(unixSec).ToLocalTime();
                        }
                    }
                    else if (!tsReader.SkipField(tsWire))
                    {
                        break;
                    }
                }
            }
            else if (fieldNum == 9 && wireType == ProtoWireReader.WireTypeLengthDelimited)
            {
                if (!reader.TryReadSubMessage(out var u9Reader))
                {
                    break;
                }

                while (u9Reader.TryReadTag(out int uField, out int uWire))
                {
                    if ((uField == 7 || uField == 11 || uField == 12) &&
                        uWire == ProtoWireReader.WireTypeLengthDelimited)
                    {
                        if (u9Reader.TryReadString(out var s) && !string.IsNullOrWhiteSpace(s))
                        {
                            if (uField == 7) ridFromField9_7 = s;
                            else if (uField == 11) ridFromField9_11 = s;
                            else if (uField == 12) ridFromField9_12 = s;
                        }
                    }
                    else if (!u9Reader.SkipField(uWire))
                    {
                        break;
                    }
                }
            }
            else if (fieldNum == 35 && wireType == ProtoWireReader.WireTypeLengthDelimited)
            {
                if (reader.TryReadString(out var s) && !string.IsNullOrWhiteSpace(s))
                {
                    ridFromField35 = s;
                }
            }
            else if (!reader.SkipField(wireType))
            {
                break;
            }
        }

        if (stepTime is DateTimeOffset ts)
        {
            stepIdxToTime[stepIdx] = ts;
            if (!string.IsNullOrEmpty(ridFromField9_7))
            {
                responseIdToTime.TryAdd(ridFromField9_7, ts);
            }

            if (!string.IsNullOrEmpty(ridFromField9_11))
            {
                responseIdToTime.TryAdd(ridFromField9_11, ts);
            }

            if (!string.IsNullOrEmpty(ridFromField9_12))
            {
                responseIdToTime.TryAdd(ridFromField9_12, ts);
            }

            if (!string.IsNullOrEmpty(ridFromField35))
            {
                responseIdToTime.TryAdd(ridFromField35, ts);
            }
        }
    }

    private static UsageEvent? ParseGenMetadata(
        ReadOnlyMemory<byte> blob,
        Dictionary<string, DateTimeOffset> responseIdToTime,
        Dictionary<long, DateTimeOffset> stepIdxToTime,
        DateTimeOffset fallbackTime)
    {
        var topReader = new ProtoWireReader(blob);

        while (topReader.TryReadTag(out int topField, out int topWire))
        {
            if (topField == 1 && topWire == ProtoWireReader.WireTypeLengthDelimited)
            {
                if (!topReader.TryReadSubMessage(out var inner))
                {
                    return null;
                }

                return ParseGenMetadataInner(ref inner, responseIdToTime, stepIdxToTime, fallbackTime);
            }

            if (!topReader.SkipField(topWire))
            {
                break;
            }
        }

        return null;
    }

    private static UsageEvent? ParseGenMetadataInner(
        ref ProtoWireReader inner,
        Dictionary<string, DateTimeOffset> responseIdToTime,
        Dictionary<long, DateTimeOffset> stepIdxToTime,
        DateTimeOffset fallbackTime)
    {
        long uncachedInput = 0;
        long outputTotal = 0;
        long cacheRead = 0;
        long reasoningTokens = 0;
        long textOutputTokens = 0;

        string? rid7 = null;
        string? rid11 = null;
        string? rid12 = null;
        string? modelSlug = null;
        string? displayName = null;
        string? modelEnum = null;
        long? lastStepIndex = null;

        while (inner.TryReadTag(out int fieldNum, out int wireType))
        {
            if (fieldNum == 4 && wireType == ProtoWireReader.WireTypeLengthDelimited)
            {
                if (!inner.TryReadSubMessage(out var usage))
                {
                    break;
                }

                while (usage.TryReadTag(out int uField, out int uWire))
                {
                    if (uWire == ProtoWireReader.WireTypeVarint)
                    {
                        if (!usage.TryReadInt64(out long val))
                        {
                            break;
                        }

                        switch (uField)
                        {
                            case 2:
                                uncachedInput = Math.Max(0, val);
                                break;
                            case 3:
                                outputTotal = Math.Max(0, val);
                                break;
                            case 5:
                                cacheRead = Math.Max(0, val);
                                break;
                            case 9:
                                reasoningTokens = Math.Max(0, val);
                                break;
                            case 10:
                                textOutputTokens = Math.Max(0, val);
                                break;
                        }
                    }
                    else if (uWire == ProtoWireReader.WireTypeLengthDelimited &&
                             (uField == 7 || uField == 11 || uField == 12))
                    {
                        if (!usage.TryReadString(out var s))
                        {
                            break;
                        }

                        if (!string.IsNullOrWhiteSpace(s))
                        {
                            if (uField == 7) rid7 = s;
                            else if (uField == 11) rid11 = s;
                            else if (uField == 12) rid12 = s;
                        }
                    }
                    else if (!usage.SkipField(uWire))
                    {
                        break;
                    }
                }
            }
            else if (fieldNum == 19 && wireType == ProtoWireReader.WireTypeLengthDelimited)
            {
                if (inner.TryReadString(out var s) && !string.IsNullOrWhiteSpace(s))
                {
                    modelSlug = s.Trim();
                }
            }
            else if (fieldNum == 21 && wireType == ProtoWireReader.WireTypeLengthDelimited)
            {
                if (inner.TryReadString(out var s) && !string.IsNullOrWhiteSpace(s))
                {
                    displayName = s.Trim();
                }
            }
            else if (fieldNum == 20 && wireType == ProtoWireReader.WireTypeLengthDelimited)
            {
                if (!inner.TryReadSubMessage(out var kv))
                {
                    break;
                }

                string? k = null;
                string? v = null;
                while (kv.TryReadTag(out int kvField, out int kvWire))
                {
                    if (kvField == 1 && kvWire == ProtoWireReader.WireTypeLengthDelimited)
                    {
                        kv.TryReadString(out k);
                    }
                    else if (kvField == 2 && kvWire == ProtoWireReader.WireTypeLengthDelimited)
                    {
                        kv.TryReadString(out v);
                    }
                    else if (!kv.SkipField(kvWire))
                    {
                        break;
                    }
                }

                if (string.Equals(k, "last_step_index", StringComparison.Ordinal) &&
                    long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out long idxVal))
                {
                    lastStepIndex = idxVal;
                }
                else if (string.Equals(k, "model_enum", StringComparison.Ordinal) &&
                         !string.IsNullOrWhiteSpace(v))
                {
                    modelEnum = v.Trim();
                }
            }
            else if (!inner.SkipField(wireType))
            {
                break;
            }
        }

        if (outputTotal == 0 && (reasoningTokens > 0 || textOutputTokens > 0))
        {
            outputTotal = reasoningTokens + textOutputTokens;
        }

        if (uncachedInput == 0 && cacheRead == 0 && outputTotal == 0)
        {
            return null;
        }

        DateTimeOffset timestamp = ResolveTimestamp(
            rid7,
            rid11,
            rid12,
            lastStepIndex,
            responseIdToTime,
            stepIdxToTime,
            fallbackTime);

        string rawModelName = !string.IsNullOrWhiteSpace(displayName)
            ? displayName
            : !string.IsNullOrWhiteSpace(modelSlug)
                ? modelSlug
                : !string.IsNullOrWhiteSpace(modelEnum)
                    ? modelEnum
                    : "antigravity-unknown";
        string modelName = CollectorIndexCache.InternString(
            ModelPricingService.NormalizeModelName(ToolSource.Antigravity, rawModelName));

        string provider = CollectorIndexCache.InternString(InferProvider(modelName, modelSlug));

        return new UsageEvent(
            Tool: ToolSource.Antigravity,
            Timestamp: timestamp,
            ModelName: modelName,
            Provider: provider,
            UncachedInputTokens: uncachedInput,
            CacheReadTokens: cacheRead,
            CacheWriteTokens: 0,
            OutputTokens: outputTotal,
            ReasoningTokens: reasoningTokens,
            CallCount: 1,
            SourceTag: "gen_metadata");
    }

    private static DateTimeOffset ResolveTimestamp(
        string? rid7,
        string? rid11,
        string? rid12,
        long? lastStepIndex,
        Dictionary<string, DateTimeOffset> responseIdToTime,
        Dictionary<long, DateTimeOffset> stepIdxToTime,
        DateTimeOffset fallbackTime)
    {
        if (!string.IsNullOrEmpty(rid7) && responseIdToTime.TryGetValue(rid7, out var ts))
        {
            return ts;
        }

        if (!string.IsNullOrEmpty(rid11) && responseIdToTime.TryGetValue(rid11, out ts))
        {
            return ts;
        }

        if (!string.IsNullOrEmpty(rid12) && responseIdToTime.TryGetValue(rid12, out ts))
        {
            return ts;
        }

        if (lastStepIndex.HasValue && stepIdxToTime.TryGetValue(lastStepIndex.Value, out ts))
        {
            return ts;
        }

        return fallbackTime;
    }

    private static string InferProvider(string modelName, string? modelSlug)
    {
        if (modelName.Contains("claude", StringComparison.OrdinalIgnoreCase) ||
            (modelSlug is not null && modelSlug.Contains("claude", StringComparison.OrdinalIgnoreCase)))
        {
            return "Anthropic";
        }

        if (modelName.Contains("gemini", StringComparison.OrdinalIgnoreCase) ||
            (modelSlug is not null && modelSlug.Contains("gemini", StringComparison.OrdinalIgnoreCase)))
        {
            return "Google";
        }

        return "Antigravity";
    }

    private readonly record struct DbFileStamp(
        long DbLength,
        long DbLastWriteTicksUtc,
        long WalLength,
        long WalLastWriteTicksUtc);

    private sealed record ConversationSummaryRow(
        string Title,
        string WorkspacePath,
        string AgentName);

    private sealed record CachedDbEntry(
        DbFileStamp Stamp,
        UsageEvent[] Events,
        CollectorIndexCache.CompactBucket[] Buckets,
        CollectorIndexCache.CachedSessionMeta? Session);
}
