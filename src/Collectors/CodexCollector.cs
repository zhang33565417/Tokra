#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using Tokra.Models;
using Tokra.Services;

namespace Tokra.Collectors;

/// <summary>
/// Collects token usage from Codex rollout JSONL files under sessions and archived_sessions.
/// Uses a zero-LOH byte-stream line scanner that skips oversized non-usage lines (>256 KB),
/// deduplicates repeated token_count snapshots via total_token_usage delta, converts Codex's
/// inclusive input_tokens into separate UncachedInput/CacheRead buckets, and pre-aggregates
/// parsed records into compact per-day model buckets.
/// </summary>
public sealed class CodexCollector
{
    private const string DefaultModelName = "codex-unknown";
    private const int ReadBufferSize = 65536;
    private const int InitialLineBufferSize = 16384;
    private const int MaxRelevantLineBytes = 256 * 1024;

    private static readonly byte[] SessionMetaMarker = Encoding.ASCII.GetBytes("session_meta");
    private static readonly byte[] TurnContextMarker = Encoding.ASCII.GetBytes("turn_context");
    private static readonly byte[] TokenCountMarker = Encoding.ASCII.GetBytes("token_count");

    private readonly string _sessionsDir;
    private readonly string _archivedSessionsDir;
    private readonly string _sessionIndexPath;
    private readonly CollectorIndexCache? _indexCache;
    private readonly ConcurrentDictionary<string, CachedJsonlEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedTailSamples> _tailSamplesCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _tailSamplesSync = new();

    private FileStamp _sessionIndexStamp;
    private Dictionary<string, string> _sessionTitles = new(StringComparer.OrdinalIgnoreCase);

    public bool LastRunHadHeavyParse { get; private set; }

    public CodexCollector(
        string sessionsDir,
        string archivedSessionsDir,
        CollectorIndexCache? indexCache = null,
        string? sessionIndexPath = null)
    {
        _sessionsDir = sessionsDir ?? string.Empty;
        _archivedSessionsDir = archivedSessionsDir ?? string.Empty;
        _sessionIndexPath = sessionIndexPath ?? string.Empty;
        _indexCache = indexCache;

        if (_indexCache is not null)
        {
            var data = _indexCache.Load();
            foreach (var kv in data.CodexFiles)
            {
                var entry = kv.Value;
                var events = BucketsToEvents(entry.Buckets);
                _cache[kv.Key] = new CachedJsonlEntry(new FileStamp(entry.Len, entry.Ticks), events, entry.Buckets, entry.Session);
            }
        }
    }

    public CollectorResult Collect(CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var warnings = new List<string>();
        var allEvents = new List<UsageEvent>();
        LastRunHadHeavyParse = false;

        bool hasSessionsDir = !string.IsNullOrWhiteSpace(_sessionsDir) && Directory.Exists(_sessionsDir);
        bool hasArchivedDir = !string.IsNullOrWhiteSpace(_archivedSessionsDir) && Directory.Exists(_archivedSessionsDir);

        string displayPath = string.IsNullOrWhiteSpace(_archivedSessionsDir)
            ? _sessionsDir
            : $"{_sessionsDir}; {_archivedSessionsDir}";

        if (!hasSessionsDir && !hasArchivedDir)
        {
            sw.Stop();
            return new CollectorResult(
                allEvents,
                new SourceDiagnostic(
                    ToolSource.Codex,
                    displayPath,
                    FilesScanned: 0,
                    EventsLoaded: 0,
                    ElapsedMs: sw.ElapsedMilliseconds,
                    Available: false,
                    Note: "未找到 Codex sessions 目录"),
                warnings);
        }

        var files = new List<string>();
        var uniquePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uniqueZstPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (hasSessionsDir)
        {
            CollectJsonlFiles(_sessionsDir, uniquePaths, uniqueZstPaths, files, warnings);
        }

        if (hasArchivedDir)
        {
            CollectJsonlFiles(_archivedSessionsDir, uniquePaths, uniqueZstPaths, files, warnings);
        }

        RefreshSessionIndex();
        var sessions = new List<CollectorSessionData>(files.Count);

        int cacheHits = 0;
        int parsedNow = 0;
        long parsedBytes = 0;
        int prunedCount = 0;
        long totalCallsLoaded = 0;
        byte[]? readBuffer = null;
        byte[]? lineBuffer = null;

        foreach (var filePath in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            FileStamp stamp;
            try
            {
                var info = new FileInfo(filePath);
                if (!info.Exists)
                {
                    continue;
                }

                stamp = new FileStamp(info.Length, info.LastWriteTimeUtc.Ticks);
            }
            catch (Exception ex)
            {
                warnings.Add($"读取 Codex 文件属性失败 ({Path.GetFileName(filePath)}): {ex.Message}");
                continue;
            }

            if (_cache.TryGetValue(filePath, out var cached) && cached.Stamp == stamp)
            {
                cacheHits++;
                if (cached.Events.Length > 0)
                {
                    allEvents.AddRange(cached.Events);
                    for (int i = 0; i < cached.Events.Length; i++)
                    {
                        totalCallsLoaded += cached.Events[i].CallCount;
                    }

                    var enriched = EnrichSessionMeta(filePath, cached.Buckets, cached.Session);
                    if (enriched is not null)
                    {
                        sessions.Add(new CollectorSessionData(ToolSource.Codex, enriched, cached.Buckets));
                    }
                }

                continue;
            }

            readBuffer ??= new byte[ReadBufferSize];
            lineBuffer ??= new byte[InitialLineBufferSize];

            if (TryParseJsonlFile(filePath, stamp, readBuffer, ref lineBuffer, out var fileBuckets, out var parsedSession, out var fileWarning))
            {
                parsedNow++;
                parsedBytes += Math.Max(0, stamp.Length);
                var fileEvents = BucketsToEvents(fileBuckets);
                var enriched = fileBuckets.Length > 0 ? EnrichSessionMeta(filePath, fileBuckets, parsedSession) : null;
                _cache[filePath] = new CachedJsonlEntry(stamp, fileEvents, fileBuckets, enriched);
                if (fileEvents.Length > 0)
                {
                    allEvents.AddRange(fileEvents);
                    for (int i = 0; i < fileEvents.Length; i++)
                    {
                        totalCallsLoaded += fileEvents[i].CallCount;
                    }

                    if (enriched is not null)
                    {
                        sessions.Add(new CollectorSessionData(ToolSource.Codex, enriched, fileBuckets));
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(fileWarning))
            {
                warnings.Add($"读取 Codex 日志失败 ({Path.GetFileName(filePath)}): {fileWarning}");
            }
        }

        foreach (var key in _cache.Keys)
        {
            if (!uniquePaths.Contains(key))
            {
                if (_cache.TryRemove(key, out _))
                {
                    prunedCount++;
                }
            }
        }

        if (_indexCache is not null && (parsedNow > 0 || prunedCount > 0))
        {
            var persistMap = new Dictionary<string, CollectorIndexCache.CachedCodexFile>(
                _cache.Count,
                StringComparer.OrdinalIgnoreCase);
            foreach (var kv in _cache)
            {
                persistMap[kv.Key] = new CollectorIndexCache.CachedCodexFile(
                    kv.Value.Stamp.Length,
                    kv.Value.Stamp.LastWriteTicksUtc,
                    kv.Value.Buckets,
                    kv.Value.Session);
            }

            _indexCache.UpdateCodex(persistMap, deferPersist: true);
        }

        LastRunHadHeavyParse = parsedNow >= 5 || parsedBytes >= 2L * 1024 * 1024;
        sw.Stop();

        string zstSuffix = uniqueZstPaths.Count > 0
            ? $"（另跳过 {uniqueZstPaths.Count} 个 .jsonl.zst 压缩归档）"
            : string.Empty;
        var note = files.Count == 0
            ? $"暂无 Codex JSONL 会话日志{zstSuffix}"
            : $"缓存命中 {cacheHits}/{files.Count}，新解析 {parsedNow}{zstSuffix}";

        return new CollectorResult(
            allEvents,
            new SourceDiagnostic(
                ToolSource.Codex,
                displayPath,
                FilesScanned: files.Count,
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
            events[i] = CollectorIndexCache.BucketToEvent(ToolSource.Codex, buckets[i], "jsonl");
        }

        return events;
    }

    private static void CollectJsonlFiles(
        string rootDir,
        HashSet<string> uniquePaths,
        HashSet<string> uniqueZstPaths,
        List<string> files,
        List<string> warnings)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(rootDir, "*.jsonl*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                {
                    var full = Path.GetFullPath(file);
                    if (uniquePaths.Add(full))
                    {
                        files.Add(full);
                    }
                }
                else if (file.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase))
                {
                    uniqueZstPaths.Add(Path.GetFullPath(file));
                }
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"扫描 Codex 目录失败 ({rootDir}): {ex.Message}");
        }
    }

    private static bool TryParseJsonlFile(
        string filePath,
        FileStamp stamp,
        byte[] readBuffer,
        ref byte[] lineBuffer,
        out CollectorIndexCache.CompactBucket[] buckets,
        out CollectorIndexCache.CachedSessionMeta? sessionMeta,
        out string? warning)
    {
        buckets = Array.Empty<CollectorIndexCache.CompactBucket>();
        sessionMeta = null;
        warning = null;

        var fallbackTime = stamp.LastWriteTicksUtc > 0
            ? new DateTimeOffset(stamp.LastWriteTicksUtc, TimeSpan.Zero).ToLocalTime()
            : DateTimeOffset.Now;

        string currentModel = CollectorIndexCache.InternString(DefaultModelName);
        bool hasPrevTotal = false;
        UsageCounters prevTotal = default;
        var sessionState = new SessionParseState();
        List<UsageEvent>? rawEvents = null;

        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: ReadBufferSize);

            int lineLen = 0;
            bool skipRestOfLine = false;

            while (true)
            {
                int bytesRead = stream.Read(readBuffer, 0, readBuffer.Length);
                if (bytesRead <= 0)
                {
                    break;
                }

                int chunkStart = 0;
                while (chunkStart < bytesRead)
                {
                    int nlOffset = readBuffer.AsSpan(chunkStart, bytesRead - chunkStart).IndexOf((byte)'\n');
                    if (nlOffset >= 0)
                    {
                        int partLen = nlOffset;
                        if (!skipRestOfLine)
                        {
                            if (lineLen + partLen <= MaxRelevantLineBytes)
                            {
                                EnsureLineCapacity(ref lineBuffer, lineLen + partLen);
                                Buffer.BlockCopy(readBuffer, chunkStart, lineBuffer, lineLen, partLen);
                                lineLen += partLen;

                                ProcessUtf8Line(
                                    lineBuffer,
                                    lineLen,
                                    fallbackTime,
                                    ref currentModel,
                                    ref hasPrevTotal,
                                    ref prevTotal,
                                    sessionState,
                                    ref rawEvents);
                            }
                        }

                        lineLen = 0;
                        skipRestOfLine = false;
                        chunkStart += nlOffset + 1;
                    }
                    else
                    {
                        int partLen = bytesRead - chunkStart;
                        if (!skipRestOfLine)
                        {
                            if (lineLen + partLen > MaxRelevantLineBytes)
                            {
                                // Skip oversized lines (>256 KB) without allocating on the LOH.
                                skipRestOfLine = true;
                                lineLen = 0;
                            }
                            else
                            {
                                EnsureLineCapacity(ref lineBuffer, lineLen + partLen);
                                Buffer.BlockCopy(readBuffer, chunkStart, lineBuffer, lineLen, partLen);
                                lineLen += partLen;
                            }
                        }

                        chunkStart = bytesRead;
                    }
                }
            }

            if (!skipRestOfLine && lineLen > 0)
            {
                ProcessUtf8Line(
                    lineBuffer,
                    lineLen,
                    fallbackTime,
                    ref currentModel,
                    ref hasPrevTotal,
                    ref prevTotal,
                    sessionState,
                    ref rawEvents);
            }

            if (rawEvents is { Count: > 0 })
            {
                buckets = CollectorIndexCache.EventsToBuckets(rawEvents);
                string sid = !string.IsNullOrWhiteSpace(sessionState.SessionId)
                    ? sessionState.SessionId
                    : ExtractSessionIdFromFileName(filePath);
                string primaryModel = ResolveDominantModel(buckets, currentModel);
                long ctxWin = sessionState.ContextWindowTokens > 0
                    ? sessionState.ContextWindowTokens
                    : ModelPricingService.GetDefaultContextWindow(primaryModel, "OpenAI");

                sessionMeta = new CollectorIndexCache.CachedSessionMeta(
                    SessionId: sid,
                    Title: string.Empty,
                    WorkspacePath: sessionState.WorkspacePath,
                    PrimaryModel: primaryModel,
                    LastContextTokens: sessionState.LastContextTokens,
                    ContextWindowTokens: ctxWin,
                    LastActivityUnixMs: sessionState.LastActivityUnixMs > 0
                        ? sessionState.LastActivityUnixMs
                        : fallbackTime.ToUnixTimeMilliseconds());
            }

            return true;
        }
        catch (Exception ex)
        {
            warning = ex.Message;
            return false;
        }
    }

    private static void EnsureLineCapacity(ref byte[] lineBuffer, int required)
    {
        if (required <= lineBuffer.Length)
        {
            return;
        }

        int target = Math.Min(MaxRelevantLineBytes, Math.Max(required, lineBuffer.Length * 2));
        Array.Resize(ref lineBuffer, target);
    }

    private static void ProcessUtf8Line(
        byte[] lineBuffer,
        int lineLen,
        DateTimeOffset fallbackTime,
        ref string currentModel,
        ref bool hasPrevTotal,
        ref UsageCounters prevTotal,
        SessionParseState sessionState,
        ref List<UsageEvent>? rawEvents)
    {
        int offset = 0;
        if (lineLen >= 3 && lineBuffer[0] == 0xEF && lineBuffer[1] == 0xBB && lineBuffer[2] == 0xBF)
        {
            offset = 3;
            lineLen -= 3;
        }

        while (lineLen > 0 && lineBuffer[offset + lineLen - 1] == (byte)'\r')
        {
            lineLen--;
        }

        if (lineLen <= 0)
        {
            return;
        }

        ReadOnlySpan<byte> span = lineBuffer.AsSpan(offset, lineLen);
        bool maybeSessionMeta = string.IsNullOrEmpty(sessionState.SessionId) && span.IndexOf(SessionMetaMarker) >= 0;
        bool maybeTurnContext = span.IndexOf(TurnContextMarker) >= 0;
        bool maybeTokenCount = span.IndexOf(TokenCountMarker) >= 0;
        if (!maybeSessionMeta && !maybeTurnContext && !maybeTokenCount)
        {
            return;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(lineBuffer, offset, lineLen));
        }
        catch (JsonException)
        {
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (!TryGetString(root, "type", out var rootType))
            {
                return;
            }

            if (string.Equals(rootType, "session_meta", StringComparison.Ordinal))
            {
                if (root.TryGetProperty("payload", out var metaPayload) &&
                    metaPayload.ValueKind == JsonValueKind.Object)
                {
                    if (TryGetString(metaPayload, "id", out var sid) && !string.IsNullOrWhiteSpace(sid))
                    {
                        sessionState.SessionId = sid.Trim();
                    }
                    else if (TryGetString(metaPayload, "session_id", out var altSid) && !string.IsNullOrWhiteSpace(altSid))
                    {
                        sessionState.SessionId = altSid.Trim();
                    }

                    if (TryGetString(metaPayload, "cwd", out var cwd) && !string.IsNullOrWhiteSpace(cwd))
                    {
                        sessionState.WorkspacePath = CollectorIndexCache.NormalizeWorkspacePath(cwd);
                    }

                    long ctxWin = ReadInt64(metaPayload, "context_window");
                    if (ctxWin > 0)
                    {
                        sessionState.ContextWindowTokens = ctxWin;
                    }
                }

                return;
            }

            if (string.Equals(rootType, "turn_context", StringComparison.Ordinal))
            {
                if (root.TryGetProperty("payload", out var payload) &&
                    payload.ValueKind == JsonValueKind.Object)
                {
                    if (TryGetString(payload, "model", out var model) && !string.IsNullOrWhiteSpace(model))
                    {
                        currentModel = CollectorIndexCache.InternString(model.Trim());
                    }

                    if (TryGetString(payload, "cwd", out var cwd) && !string.IsNullOrWhiteSpace(cwd))
                    {
                        string normalizedCwd = CollectorIndexCache.NormalizeWorkspacePath(cwd);
                        if (!string.IsNullOrEmpty(normalizedCwd))
                        {
                            sessionState.WorkspacePath = normalizedCwd;
                        }
                    }
                }

                return;
            }

            if (!string.Equals(rootType, "event_msg", StringComparison.Ordinal))
            {
                return;
            }

            if (!root.TryGetProperty("payload", out var evPayload) ||
                evPayload.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (!TryGetString(evPayload, "type", out var payloadType) ||
                !string.Equals(payloadType, "token_count", StringComparison.Ordinal))
            {
                return;
            }

            if (!evPayload.TryGetProperty("info", out var info) ||
                info.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            long modelCtxWin = ReadInt64(info, "model_context_window");
            if (modelCtxWin > 0)
            {
                sessionState.ContextWindowTokens = modelCtxWin;
            }

            bool hasTotal = TryReadUsageCounters(info, "total_token_usage", out var totalUsage);
            bool hasLast = TryReadUsageCounters(info, "last_token_usage", out var lastUsage);

            if (hasLast && lastUsage.InputTokens > 0)
            {
                sessionState.LastContextTokens = lastUsage.InputTokens;
            }

            if (!hasTotal && !hasLast)
            {
                return;
            }

            UsageCounters effective;
            if (hasTotal)
            {
                if (hasPrevTotal && totalUsage.EqualsCounters(prevTotal))
                {
                    return;
                }

                if (!hasPrevTotal ||
                    totalUsage.EffectiveTotal < prevTotal.EffectiveTotal ||
                    totalUsage.InputTokens < prevTotal.InputTokens ||
                    totalUsage.OutputTokens < prevTotal.OutputTokens)
                {
                    effective = totalUsage;
                }
                else
                {
                    effective = totalUsage.SubtractNonNegative(prevTotal);
                }

                prevTotal = totalUsage;
                hasPrevTotal = true;
            }
            else
            {
                effective = lastUsage;
            }

            // Codex accounting rule: input_tokens INCLUDES cached_input_tokens.
            long cacheRead = Math.Max(0, effective.CachedInputTokens);
            long uncachedInput = Math.Max(0, effective.InputTokens - cacheRead);
            long cacheWrite = Math.Max(0, effective.CacheWriteInputTokens);
            long output = Math.Max(0, effective.OutputTokens);
            long reasoning = Math.Max(0, effective.ReasoningOutputTokens);

            if (uncachedInput + cacheRead + cacheWrite + output <= 0)
            {
                return;
            }

            var ts = fallbackTime;
            if (TryGetString(root, "timestamp", out var tsText) &&
                DateTimeOffset.TryParse(
                    tsText,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var parsedTs))
            {
                ts = parsedTs.ToLocalTime();
            }

            long evMs = ts.ToUnixTimeMilliseconds();
            if (evMs > sessionState.LastActivityUnixMs)
            {
                sessionState.LastActivityUnixMs = evMs;
            }

            rawEvents ??= new List<UsageEvent>(16);
            rawEvents.Add(new UsageEvent(
                Tool: ToolSource.Codex,
                Timestamp: ts,
                ModelName: currentModel,
                Provider: "OpenAI",
                UncachedInputTokens: uncachedInput,
                CacheReadTokens: cacheRead,
                CacheWriteTokens: cacheWrite,
                OutputTokens: output,
                ReasoningTokens: reasoning,
                CallCount: 1,
                SourceTag: "jsonl"));
        }
    }

    private void RefreshSessionIndex()
    {
        if (string.IsNullOrWhiteSpace(_sessionIndexPath) || !File.Exists(_sessionIndexPath))
        {
            return;
        }

        FileStamp stamp;
        try
        {
            var info = new FileInfo(_sessionIndexPath);
            if (!info.Exists)
            {
                return;
            }

            stamp = new FileStamp(info.Length, info.LastWriteTimeUtc.Ticks);
        }
        catch
        {
            return;
        }

        if (stamp == _sessionIndexStamp && _sessionTitles.Count > 0)
        {
            return;
        }

        try
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var fs = new FileStream(
                _sessionIndexPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            while (sr.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object &&
                        TryGetString(root, "id", out var id) &&
                        !string.IsNullOrWhiteSpace(id) &&
                        TryGetString(root, "thread_name", out var title) &&
                        !string.IsNullOrWhiteSpace(title))
                    {
                        map[id.Trim()] = title.Trim();
                    }
                }
                catch (JsonException)
                {
                    // 忽略单行残缺记录
                }
            }

            _sessionTitles = map;
            _sessionIndexStamp = stamp;
        }
        catch
        {
            // 标题索引读取失败不影响主采集流程
        }
    }

    private CollectorIndexCache.CachedSessionMeta? EnrichSessionMeta(
        string filePath,
        CollectorIndexCache.CompactBucket[] buckets,
        CollectorIndexCache.CachedSessionMeta? existing)
    {
        if (buckets.Length == 0)
        {
            return null;
        }

        string sid = !string.IsNullOrWhiteSpace(existing?.SessionId)
            ? existing.SessionId
            : ExtractSessionIdFromFileName(filePath);
        string workspace = existing?.WorkspacePath ?? string.Empty;
        string primaryModel = !string.IsNullOrWhiteSpace(existing?.PrimaryModel)
            ? existing.PrimaryModel
            : ResolveDominantModel(buckets, DefaultModelName);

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
        if (_sessionTitles.TryGetValue(sid, out var idxTitle) && !string.IsNullOrWhiteSpace(idxTitle))
        {
            title = idxTitle;
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            string proj = CollectorIndexCache.ExtractProjectName(workspace);
            if (!string.IsNullOrWhiteSpace(proj))
            {
                title = $"Codex · {proj}";
            }
            else
            {
                string shortId = sid.Length > 8 ? sid[..8] : sid;
                title = $"Codex 会话 {shortId}";
            }
        }

        long ctxUsed = existing?.LastContextTokens ?? 0;
        long ctxWin = existing is { ContextWindowTokens: > 0 }
            ? existing.ContextWindowTokens
            : ModelPricingService.GetDefaultContextWindow(primaryModel, "OpenAI");

        return new CollectorIndexCache.CachedSessionMeta(
            SessionId: sid,
            Title: title,
            WorkspacePath: workspace,
            PrimaryModel: primaryModel,
            LastContextTokens: ctxUsed,
            ContextWindowTokens: ctxWin,
            LastActivityUnixMs: lastMs);
    }

    private static string ExtractSessionIdFromFileName(string filePath)
    {
        string name = Path.GetFileNameWithoutExtension(filePath);
        // 典型文件名：rollout-2026-12-23T18-52-11-01a2a287-b0ca-7313-bc93-853a5bd88309
        if (name.Length > 36 && name.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase))
        {
            string tail = name[^36..];
            if (Guid.TryParse(tail, out _))
            {
                return tail;
            }
        }

        return name;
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

        return string.IsNullOrWhiteSpace(bestModel) ? DefaultModelName : bestModel;
    }

    private static bool TryReadUsageCounters(JsonElement parent, string propertyName, out UsageCounters counters)
    {
        counters = default;
        if (!parent.TryGetProperty(propertyName, out var elem) || elem.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        long input = ReadInt64(elem, "input_tokens");
        long cached = ReadInt64(elem, "cached_input_tokens");
        long cacheWrite = ReadInt64(elem, "cache_write_input_tokens");
        long output = ReadInt64(elem, "output_tokens");
        long reasoning = ReadInt64(elem, "reasoning_output_tokens");
        long total = ReadInt64(elem, "total_tokens");

        counters = new UsageCounters(input, cached, cacheWrite, output, reasoning, total);
        return true;
    }

    private static long ReadInt64(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop))
        {
            return 0;
        }

        if (prop.ValueKind == JsonValueKind.Number)
        {
            if (prop.TryGetInt64(out long v))
            {
                return v;
            }

            if (prop.TryGetDouble(out double d) && !double.IsNaN(d) && !double.IsInfinity(d))
            {
                return (long)d;
            }
        }

        return 0;
    }

    private static bool TryGetString(JsonElement obj, string name, out string value)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            value = prop.GetString() ?? string.Empty;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private readonly record struct FileStamp(long Length, long LastWriteTicksUtc);

    private sealed class SessionParseState
    {
        public string SessionId = string.Empty;
        public string WorkspacePath = string.Empty;
        public long LastContextTokens;
        public long ContextWindowTokens;
        public long LastActivityUnixMs;
    }

    private sealed record CachedJsonlEntry(
        FileStamp Stamp,
        UsageEvent[] Events,
        CollectorIndexCache.CompactBucket[] Buckets,
        CollectorIndexCache.CachedSessionMeta? Session);

    private sealed record CachedTailSamples(
        FileStamp Stamp,
        CodexPassiveTurnSample[] Samples);

    /// <summary>
    /// 轻量提取最近活跃非空 Codex JSONL 文件中的逐轮遥测样本（按 FileStamp 缓存，未变化文件零磁盘 I/O）。
    /// - 自动跳过产出 0 条有效样本的文件（如外部 Agent 导入同步空文件），防止挤占主力模型槽位；
    /// - 单个会话文件内按模型分桶保留尾部样本，防止中途切模型互相裁剪；
    /// - 首条或重置记录优先采用 last_token_usage，杜绝 fork/resume 累计总额污染单轮权重。
    /// </summary>
    public IReadOnlyList<CodexPassiveTurnSample> CollectRecentTurnSamples(int maxFiles = 18, int maxSamplesPerFile = 18)
    {
        var result = new List<CodexPassiveTurnSample>(Math.Max(16, maxFiles * 8));
        var candidates = new List<(string Path, FileStamp Stamp)>();

        if (Directory.Exists(_sessionsDir))
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(_sessionsDir, "*.jsonl", SearchOption.AllDirectories))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        if (!info.Exists || info.Length == 0)
                        {
                            continue;
                        }

                        candidates.Add((Path.GetFullPath(file), new FileStamp(info.Length, info.LastWriteTimeUtc.Ticks)));
                    }
                    catch
                    {
                        // 忽略并发删除或权限受限文件
                    }
                }
            }
            catch
            {
                return result;
            }
        }

        if (candidates.Count == 0)
        {
            return result;
        }

        candidates.Sort(static (a, b) => b.Stamp.LastWriteTicksUtc.CompareTo(a.Stamp.LastWriteTicksUtc));

        int maxNonEmptyFiles = Math.Max(1, maxFiles);
        int maxFilesToInspect = Math.Min(candidates.Count, Math.Max(60, maxNonEmptyFiles * 3));

        lock (_tailSamplesSync)
        {
            byte[]? readBuffer = null;
            byte[]? lineBuffer = null;
            var inspectedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int nonEmptyFilesCollected = 0;

            for (int i = 0; i < maxFilesToInspect && nonEmptyFilesCollected < maxNonEmptyFiles; i++)
            {
                var (filePath, stamp) = candidates[i];
                inspectedKeys.Add(filePath);

                CodexPassiveTurnSample[] parsed;
                if (_tailSamplesCache.TryGetValue(filePath, out var cached) && cached.Stamp == stamp)
                {
                    parsed = cached.Samples;
                }
                else
                {
                    readBuffer ??= new byte[ReadBufferSize];
                    lineBuffer ??= new byte[InitialLineBufferSize];

                    parsed = ParseTailTurnSamples(filePath, stamp, readBuffer, ref lineBuffer, maxSamplesPerFile);
                    _tailSamplesCache[filePath] = new CachedTailSamples(stamp, parsed);
                }

                if (parsed.Length > 0)
                {
                    nonEmptyFilesCollected++;
                    result.AddRange(parsed);
                }
            }

            // 清理超出扫描窗口的陈旧缓存条目，控制内存极小
            foreach (string key in _tailSamplesCache.Keys)
            {
                if (!inspectedKeys.Contains(key))
                {
                    _tailSamplesCache.TryRemove(key, out _);
                }
            }
        }

        result.Sort(static (a, b) => a.TimestampUnixMs.CompareTo(b.TimestampUnixMs));
        return result;
    }

    private static CodexPassiveTurnSample[] ParseTailTurnSamples(
        string filePath,
        FileStamp stamp,
        byte[] readBuffer,
        ref byte[] lineBuffer,
        int maxSamples)
    {
        var fallbackTime = stamp.LastWriteTicksUtc > 0
            ? new DateTimeOffset(stamp.LastWriteTicksUtc, TimeSpan.Zero).ToLocalTime()
            : DateTimeOffset.Now;

        string sessionId = ExtractSessionIdFromFileName(filePath);
        string currentModel = DefaultModelName;
        string currentEffort = string.Empty;
        long currentContextWindow = 0;
        bool hasPrevTotal = false;
        UsageCounters prevTotal = default;
        var samples = new List<CodexPassiveTurnSample>(Math.Max(8, maxSamples));

        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: ReadBufferSize);

            int lineLen = 0;
            bool skipRestOfLine = false;

            while (true)
            {
                int bytesRead = stream.Read(readBuffer, 0, readBuffer.Length);
                if (bytesRead <= 0)
                {
                    break;
                }

                int chunkStart = 0;
                while (chunkStart < bytesRead)
                {
                    int nlOffset = readBuffer.AsSpan(chunkStart, bytesRead - chunkStart).IndexOf((byte)'\n');
                    if (nlOffset >= 0)
                    {
                        int partLen = nlOffset;
                        if (!skipRestOfLine && lineLen + partLen <= MaxRelevantLineBytes)
                        {
                            EnsureLineCapacity(ref lineBuffer, lineLen + partLen);
                            Buffer.BlockCopy(readBuffer, chunkStart, lineBuffer, lineLen, partLen);
                            lineLen += partLen;

                            ProcessTailSampleLine(
                                lineBuffer,
                                lineLen,
                                fallbackTime,
                                ref sessionId,
                                ref currentModel,
                                ref currentEffort,
                                ref currentContextWindow,
                                ref hasPrevTotal,
                                ref prevTotal,
                                samples);
                        }

                        lineLen = 0;
                        skipRestOfLine = false;
                        chunkStart += nlOffset + 1;
                    }
                    else
                    {
                        int partLen = bytesRead - chunkStart;
                        if (!skipRestOfLine)
                        {
                            if (lineLen + partLen > MaxRelevantLineBytes)
                            {
                                skipRestOfLine = true;
                                lineLen = 0;
                            }
                            else
                            {
                                EnsureLineCapacity(ref lineBuffer, lineLen + partLen);
                                Buffer.BlockCopy(readBuffer, chunkStart, lineBuffer, lineLen, partLen);
                                lineLen += partLen;
                            }
                        }

                        chunkStart = bytesRead;
                    }
                }
            }

            if (!skipRestOfLine && lineLen > 0)
            {
                ProcessTailSampleLine(
                    lineBuffer,
                    lineLen,
                    fallbackTime,
                    ref sessionId,
                    ref currentModel,
                    ref currentEffort,
                    ref currentContextWindow,
                    ref hasPrevTotal,
                    ref prevTotal,
                    samples);
            }
        }
        catch
        {
            return Array.Empty<CodexPassiveTurnSample>();
        }

        if (samples.Count == 0)
        {
            return Array.Empty<CodexPassiveTurnSample>();
        }

        // 按模型分桶保留每模型最后 maxSamples 条，避免单会话中途切模型导致另一模型尾部被裁空
        int limit = Math.Max(1, maxSamples);
        var byModel = new Dictionary<string, List<CodexPassiveTurnSample>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            string key = string.IsNullOrWhiteSpace(s.ModelName) ? DefaultModelName : s.ModelName;
            if (!byModel.TryGetValue(key, out var list))
            {
                list = new List<CodexPassiveTurnSample>(Math.Min(limit, 16));
                byModel[key] = list;
            }

            list.Add(s);
        }

        var trimmed = new List<CodexPassiveTurnSample>(Math.Min(samples.Count, byModel.Count * limit));
        foreach (var list in byModel.Values)
        {
            if (list.Count <= limit)
            {
                trimmed.AddRange(list);
            }
            else
            {
                trimmed.AddRange(list.GetRange(list.Count - limit, limit));
            }
        }

        trimmed.Sort(static (a, b) => a.TimestampUnixMs.CompareTo(b.TimestampUnixMs));
        return trimmed.ToArray();
    }

    private static void ProcessTailSampleLine(
        byte[] lineBuffer,
        int lineLen,
        DateTimeOffset fallbackTime,
        ref string sessionId,
        ref string currentModel,
        ref string currentEffort,
        ref long currentContextWindow,
        ref bool hasPrevTotal,
        ref UsageCounters prevTotal,
        List<CodexPassiveTurnSample> samples)
    {
        int offset = 0;
        if (lineLen >= 3 && lineBuffer[0] == 0xEF && lineBuffer[1] == 0xBB && lineBuffer[2] == 0xBF)
        {
            offset = 3;
            lineLen -= 3;
        }

        while (lineLen > 0 && lineBuffer[offset + lineLen - 1] == (byte)'\r')
        {
            lineLen--;
        }

        if (lineLen <= 0)
        {
            return;
        }

        ReadOnlySpan<byte> span = lineBuffer.AsSpan(offset, lineLen);
        bool maybeSessionMeta = span.IndexOf(SessionMetaMarker) >= 0;
        bool maybeTurnContext = span.IndexOf(TurnContextMarker) >= 0;
        bool maybeTokenCount = span.IndexOf(TokenCountMarker) >= 0;
        if (!maybeSessionMeta && !maybeTurnContext && !maybeTokenCount)
        {
            return;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(lineBuffer, offset, lineLen));
        }
        catch (JsonException)
        {
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !TryGetString(root, "type", out var rootType))
            {
                return;
            }

            if (string.Equals(rootType, "session_meta", StringComparison.Ordinal))
            {
                if (root.TryGetProperty("payload", out var meta) && meta.ValueKind == JsonValueKind.Object)
                {
                    if (TryGetString(meta, "id", out var id) && !string.IsNullOrWhiteSpace(id))
                    {
                        sessionId = id.Trim();
                    }
                    else if (TryGetString(meta, "session_id", out var sid) && !string.IsNullOrWhiteSpace(sid))
                    {
                        sessionId = sid.Trim();
                    }

                    long ctxWin = ReadInt64(meta, "context_window");
                    if (ctxWin > 0)
                    {
                        currentContextWindow = ctxWin;
                    }
                }

                return;
            }

            if (string.Equals(rootType, "turn_context", StringComparison.Ordinal))
            {
                if (root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object)
                {
                    if (TryGetString(payload, "model", out var model) && !string.IsNullOrWhiteSpace(model))
                    {
                        currentModel = model.Trim();
                    }

                    if (TryGetString(payload, "effort", out var eff) && !string.IsNullOrWhiteSpace(eff))
                    {
                        currentEffort = eff.Trim();
                    }
                    else if (TryGetString(payload, "reasoning_effort", out var reff) && !string.IsNullOrWhiteSpace(reff))
                    {
                        currentEffort = reff.Trim();
                    }
                    else if (payload.TryGetProperty("collaboration_mode", out var cm)
                        && cm.ValueKind == JsonValueKind.Object
                        && cm.TryGetProperty("settings", out var settings)
                        && settings.ValueKind == JsonValueKind.Object
                        && TryGetString(settings, "reasoning_effort", out var ceff)
                        && !string.IsNullOrWhiteSpace(ceff))
                    {
                        currentEffort = ceff.Trim();
                    }
                }

                return;
            }

            if (!string.Equals(rootType, "event_msg", StringComparison.Ordinal)
                || !root.TryGetProperty("payload", out var evPayload)
                || evPayload.ValueKind != JsonValueKind.Object
                || !TryGetString(evPayload, "type", out var payloadType)
                || !string.Equals(payloadType, "token_count", StringComparison.Ordinal)
                || !evPayload.TryGetProperty("info", out var info)
                || info.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            long modelCtxWin = ReadInt64(info, "model_context_window");
            if (modelCtxWin > 0)
            {
                currentContextWindow = modelCtxWin;
            }

            bool hasTotal = TryReadUsageCounters(info, "total_token_usage", out var totalUsage);
            bool hasLast = TryReadUsageCounters(info, "last_token_usage", out var lastUsage);
            if (!hasTotal && !hasLast)
            {
                return;
            }

            UsageCounters effective;
            if (hasTotal)
            {
                if (hasPrevTotal && totalUsage.EqualsCounters(prevTotal))
                {
                    return;
                }

                bool isFirstOrReset = !hasPrevTotal
                    || totalUsage.EffectiveTotal < prevTotal.EffectiveTotal
                    || totalUsage.InputTokens < prevTotal.InputTokens
                    || totalUsage.OutputTokens < prevTotal.OutputTokens;

                if (isFirstOrReset)
                {
                    // 首条或 fork/resume 重置记录优先取单轮 last_token_usage，避免把历史累计总额计为单轮巨无霸样本
                    effective = (hasLast && (lastUsage.InputTokens + lastUsage.OutputTokens > 0))
                        ? lastUsage
                        : totalUsage;
                }
                else
                {
                    effective = totalUsage.SubtractNonNegative(prevTotal);
                }

                prevTotal = totalUsage;
                hasPrevTotal = true;
            }
            else
            {
                effective = lastUsage;
            }

            if (effective.InputTokens + effective.OutputTokens <= 0)
            {
                return;
            }

            var ts = fallbackTime;
            if (TryGetString(root, "timestamp", out var tsText)
                && DateTimeOffset.TryParse(tsText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedTs))
            {
                ts = parsedTs.ToLocalTime();
            }

            samples.Add(new CodexPassiveTurnSample(
                TimestampUnixMs: ts.ToUnixTimeMilliseconds(),
                SessionId: sessionId,
                ModelName: currentModel,
                Effort: currentEffort,
                ContextWindowTokens: currentContextWindow,
                InputTokens: Math.Max(0, effective.InputTokens),
                CacheReadTokens: Math.Max(0, effective.CachedInputTokens),
                OutputTokens: Math.Max(0, effective.OutputTokens),
                ReasoningTokens: Math.Max(0, effective.ReasoningOutputTokens)));
        }
    }

    private readonly record struct UsageCounters(
        long InputTokens,
        long CachedInputTokens,
        long CacheWriteInputTokens,
        long OutputTokens,
        long ReasoningOutputTokens,
        long TotalTokens)
    {
        public long EffectiveTotal => TotalTokens > 0
            ? TotalTokens
            : InputTokens + CacheWriteInputTokens + OutputTokens;

        public bool EqualsCounters(UsageCounters other) =>
            InputTokens == other.InputTokens &&
            CachedInputTokens == other.CachedInputTokens &&
            CacheWriteInputTokens == other.CacheWriteInputTokens &&
            OutputTokens == other.OutputTokens &&
            ReasoningOutputTokens == other.ReasoningOutputTokens;

        public UsageCounters SubtractNonNegative(UsageCounters prev) => new(
            InputTokens: Math.Max(0, InputTokens - prev.InputTokens),
            CachedInputTokens: Math.Max(0, CachedInputTokens - prev.CachedInputTokens),
            CacheWriteInputTokens: Math.Max(0, CacheWriteInputTokens - prev.CacheWriteInputTokens),
            OutputTokens: Math.Max(0, OutputTokens - prev.OutputTokens),
            ReasoningOutputTokens: Math.Max(0, ReasoningOutputTokens - prev.ReasoningOutputTokens),
            TotalTokens: Math.Max(0, EffectiveTotal - prev.EffectiveTotal));
    }
}
