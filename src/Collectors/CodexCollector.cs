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
    private readonly ConcurrentDictionary<string, ReadCheckpoint> _checkpoints = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _tailSamplesSync = new();

    private readonly Dictionary<string, MergedSession> _mergedSessions = new(StringComparer.OrdinalIgnoreCase);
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
        var parsedFiles = new List<(string Path, CachedJsonlEntry Entry)>(files.Count);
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
                if (cached.Events.Length > 0) parsedFiles.Add((filePath, cached));
                continue;
            }

            readBuffer ??= new byte[ReadBufferSize];
            lineBuffer ??= new byte[InitialLineBufferSize];
            _checkpoints.TryGetValue(filePath, out var prior);
            if (TryParseJsonlFile(filePath, stamp, readBuffer, ref lineBuffer, out var entry,
                    out var checkpoint, out var fileWarning, prior, 18))
            {
                parsedNow++;
                parsedBytes += checkpoint.BytesRead;
                _cache[filePath] = entry;
                if (_checkpoints.Count < 60 || prior is not null) _checkpoints[filePath] = checkpoint;
                if (entry.Events.Length > 0) parsedFiles.Add((filePath, entry));
            }
            else if (!string.IsNullOrWhiteSpace(fileWarning))
            {
                warnings.Add($"读取 Codex 日志失败 ({Path.GetFileName(filePath)}): {fileWarning}");
            }
        }

        // Copies can coexist during archiving. Resolve overlaps at turn precision only
        // for colliding session IDs so two different turns in one hour are preserved.
        var activeMerges = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in parsedFiles.GroupBy(x => x.Entry.Session!.SessionId, StringComparer.OrdinalIgnoreCase))
        {
            var latest = group.MaxBy(x => x.Entry.Session!.LastActivityUnixMs);
            var buckets = latest.Entry.Buckets;
            var events = latest.Entry.Events;
            if (group.Count() > 1)
            {
                activeMerges.Add(group.Key);
                var sources = group.Select(f => (f.Path, f.Entry.Stamp)).OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToArray();
                if (!_mergedSessions.TryGetValue(group.Key, out var merged) || !sources.SequenceEqual(merged.Sources))
                {
                    var parts = new List<List<Turn>>();
                    foreach (var file in sources)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBuffer ??= new byte[ReadBufferSize];
                        lineBuffer ??= new byte[InitialLineBufferSize];
                        var turns = new List<Turn>();
                        if (!TryParseJsonlFile(file.Path, file.Stamp, readBuffer, ref lineBuffer,
                            out _, out _, out var error, null, 1, turns))
                        {
                            warnings.Add($"合并 Codex 副本失败 ({Path.GetFileName(file.Path)}): {error}");
                            break;
                        }
                        parsedBytes += file.Stamp.Length;
                        parts.Add(turns);
                    }
                    merged = parts.Count == sources.Length
                        ? new MergedSession(sources, MergeTurns(parts)) : null;
                    if (merged != null) _mergedSessions[group.Key] = merged;
                }
                if (merged != null)
                {
                    buckets = merged.Buckets;
                    events = BucketsToEvents(buckets);
                }
            }
            var meta = EnrichSessionMeta(latest.Path, buckets, latest.Entry.Session);
            if (meta is not null) sessions.Add(new CollectorSessionData(ToolSource.Codex, meta, buckets));
            allEvents.AddRange(events);
            foreach (var ev in events) totalCallsLoaded += ev.CallCount;
        }

        foreach (var key in _mergedSessions.Keys.Where(k => !activeMerges.Contains(k)).ToArray())
            _mergedSessions.Remove(key);

        foreach (var key in _cache.Keys)
        {
            if (!uniquePaths.Contains(key))
            {
                if (_cache.TryRemove(key, out _))
                {
                    _checkpoints.TryRemove(key, out _);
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
        out CachedJsonlEntry entry,
        out ReadCheckpoint checkpoint,
        out string? warning,
        ReadCheckpoint? prior,
        int sampleLimit,
        List<Turn>? turns = null)
    {
        entry = null!;
        checkpoint = null!;
        warning = null;
        CollectorIndexCache.CachedSessionMeta? sessionMeta = null;
        CollectorIndexCache.CompactBucket[] buckets = [];
        var fallbackTime = stamp.LastWriteTicksUtc > 0
            ? new DateTimeOffset(stamp.LastWriteTicksUtc, TimeSpan.Zero).ToLocalTime()
            : DateTimeOffset.Now;

        string currentModel = CollectorIndexCache.InternString(DefaultModelName);
        bool hasPrevTotal = false;
        UsageCounters prevTotal = default;
        var sessionState = new SessionParseState { SessionId = ExtractSessionIdFromFileName(filePath) };
        List<UsageEvent>? rawEvents = null;

        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: ReadBufferSize);

            sessionState.Turns = turns;
            long start = 0;
            if (prior is { Boundary: not null } && prior.Limit >= sampleLimit &&
                prior.Entry.Stamp.Length < stamp.Length &&
                LogBoundary.Capture(stream, prior.Entry.Stamp.Length) == prior.Boundary)
            {
                start = prior.Entry.Stamp.Length;
                stream.Position = start;
                currentModel = prior.Model;
                hasPrevTotal = prior.HasTotal;
                prevTotal = prior.Total;
                sessionState = prior.State.Copy();
                rawEvents = new List<UsageEvent>(prior.Entry.Events);
            }
            int lineLen = 0;
            bool skipRestOfLine = false;

            while (true)
            {
                int bytesRead = stream.Read(readBuffer, 0, (int)Math.Min(readBuffer.Length, stamp.Length - stream.Position));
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
                long ctxWin = sessionState.ContextWindowTokens;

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

            if (stream.Position != stamp.Length) throw new IOException("采集期间文件长度发生变化");
            // An unterminated line can be a partial write. Only resume after a newline.
            string? boundary = lineLen == 0 && !skipRestOfLine && stamp.Length > 0
                ? LogBoundary.Capture(stream, stamp.Length) : null;
            sessionState.Samples = TrimSamples(sessionState.Samples, sampleLimit).ToList();
            entry = new CachedJsonlEntry(stamp, BucketsToEvents(buckets), buckets, sessionMeta);
            checkpoint = new ReadCheckpoint(entry, boundary, currentModel, hasPrevTotal, prevTotal,
                sessionState, sampleLimit, stamp.Length - start);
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
                    sessionState.Inherited |= new[] { "forked_from_id", "parent_session_id", "resumed_from", "forked_from" }
                        .Any(key => TryGetString(metaPayload, key, out var parent) && !string.IsNullOrWhiteSpace(parent));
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

                    if (TryGetString(payload, "effort", out var eff) && !string.IsNullOrWhiteSpace(eff))
                    {
                        sessionState.Effort = eff.Trim();
                    }
                    else if (TryGetString(payload, "reasoning_effort", out var reff) && !string.IsNullOrWhiteSpace(reff))
                    {
                        sessionState.Effort = reff.Trim();
                    }
                    else if (payload.TryGetProperty("collaboration_mode", out var cm)
                        && cm.ValueKind == JsonValueKind.Object
                        && cm.TryGetProperty("settings", out var settings)
                        && settings.ValueKind == JsonValueKind.Object
                        && TryGetString(settings, "reasoning_effort", out var ceff)
                        && !string.IsNullOrWhiteSpace(ceff))
                    {
                        sessionState.Effort = ceff.Trim();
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
            bool firstOrReset = !hasPrevTotal || (hasTotal && (totalUsage.EffectiveTotal < prevTotal.EffectiveTotal ||
                totalUsage.InputTokens < prevTotal.InputTokens || totalUsage.OutputTokens < prevTotal.OutputTokens));
            bool hasTurn = hasLast && lastUsage.InputTokens + lastUsage.OutputTokens + lastUsage.CacheWriteInputTokens > 0;
            if (hasTotal)
            {
                if (hasPrevTotal && totalUsage.EqualsCounters(prevTotal))
                {
                    return;
                }

                if (firstOrReset)
                {
                    // A normal file may start with a multi-call snapshot. Only discard prior
                    // usage when a reset or explicit fork/resume proves the counters are inherited.
                    effective = (hasPrevTotal || sessionState.Inherited) && hasTurn ? lastUsage : totalUsage;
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

            var turn = hasTurn && firstOrReset ? lastUsage : effective;
            if (turn.InputTokens + turn.OutputTokens > 0)
            {
                sessionState.Samples.Add(new CodexPassiveTurnSample(evMs, sessionState.SessionId, currentModel,
                    sessionState.Effort, sessionState.ContextWindowTokens, Math.Max(0, turn.InputTokens),
                    Math.Max(0, turn.CachedInputTokens), Math.Max(0, turn.OutputTokens),
                    Math.Max(0, turn.ReasoningOutputTokens), turn.ReasoningReported));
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
            // Keep raw identities only when resolving multiple files for the same session.
            sessionState.Turns?.Add(new Turn(rawEvents[^1], hasTotal ? totalUsage : lastUsage,
                firstOrReset && hasTurn ? lastUsage : null));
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
        long ctxWin = existing?.ContextWindowTokens ?? 0;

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

        counters = new UsageCounters(input, cached, cacheWrite, output, reasoning, total,
            elem.TryGetProperty("reasoning_output_tokens", out var count) &&
            count.ValueKind == JsonValueKind.Number && count.TryGetInt64(out long n) && n >= 0);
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

    private sealed record Turn(UsageEvent Event, UsageCounters Counters, UsageCounters? InitialTurn);
    private sealed record MergedSession((string Path, FileStamp Stamp)[] Sources, CollectorIndexCache.CompactBucket[] Buckets);

    private static CollectorIndexCache.CompactBucket[] MergeTurns(List<List<Turn>> parts)
    {
        var result = new List<UsageEvent>();
        var seen = new HashSet<(DateTimeOffset, string, UsageCounters, int)>();
        foreach (var part in parts.Where(p => p.Count > 0).OrderBy(p => p[0].Event.Timestamp))
        {
            // Keep repeated independent calls within a single file. Remove only copies in other files.
            var occurrences = new Dictionary<(DateTimeOffset, string, UsageCounters), int>();
            foreach (var turn in part)
            {
                var ev = turn.Event;
                var key = (ev.Timestamp, ev.ModelName, turn.Counters);
                int n = occurrences[key] = occurrences.GetValueOrDefault(key) + 1;
                if (!seen.Add((ev.Timestamp, ev.ModelName, turn.Counters, n))) continue;
                if (result.Count > 0 && turn.InitialTurn is { } last)
                {
                    ev = ev with
                    {
                        UncachedInputTokens = Math.Max(0, last.InputTokens - last.CachedInputTokens),
                        CacheReadTokens = Math.Max(0, last.CachedInputTokens),
                        CacheWriteTokens = Math.Max(0, last.CacheWriteInputTokens),
                        OutputTokens = Math.Max(0, last.OutputTokens),
                        ReasoningTokens = Math.Max(0, last.ReasoningOutputTokens)
                    };
                }
                result.Add(ev);
            }
        }
        return CollectorIndexCache.EventsToBuckets(result);
    }

    private readonly record struct FileStamp(long Length, long LastWriteTicksUtc);

    private sealed class SessionParseState
    {
        public string SessionId = string.Empty;
        public string WorkspacePath = string.Empty;
        public long LastContextTokens;
        public long ContextWindowTokens;
        public long LastActivityUnixMs;
        public List<Turn>? Turns;
        public bool Inherited;
        public string Effort = string.Empty;
        public List<CodexPassiveTurnSample> Samples = [];
        public SessionParseState Copy()
        {
            var copy = (SessionParseState)MemberwiseClone();
            copy.Samples = new(Samples);
            return copy;
        }
    }

    private sealed record CachedJsonlEntry(
        FileStamp Stamp,
        UsageEvent[] Events,
        CollectorIndexCache.CompactBucket[] Buckets,
        CollectorIndexCache.CachedSessionMeta? Session);

    private sealed record ReadCheckpoint(CachedJsonlEntry Entry, string? Boundary,
        string Model, bool HasTotal, UsageCounters Total, SessionParseState State, int Limit, long BytesRead);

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
                int limit = Math.Max(1, maxSamplesPerFile);
                _checkpoints.TryGetValue(filePath, out var cached);
                if (cached is null || cached.Entry.Stamp != stamp || cached.Limit < limit)
                {
                    readBuffer ??= new byte[ReadBufferSize];
                    lineBuffer ??= new byte[InitialLineBufferSize];
                    if (!TryParseJsonlFile(filePath, stamp, readBuffer, ref lineBuffer, out _, out var fresh,
                        out _, cached, Math.Max(18, limit))) continue;
                    _checkpoints[filePath] = cached = fresh;
                }
                parsed = TrimSamples(cached.State.Samples, limit);
                if (parsed.Length > 0)
                {
                    nonEmptyFilesCollected++;
                    result.AddRange(parsed);
                }
            }

            // 清理超出扫描窗口的陈旧缓存条目，控制内存极小
            foreach (string key in _checkpoints.Keys)
            {
                if (!inspectedKeys.Contains(key))
                {
                    _checkpoints.TryRemove(key, out _);
                }
            }
        }

        result.Sort(static (a, b) => a.TimestampUnixMs.CompareTo(b.TimestampUnixMs));
        return result.Distinct().ToArray();
    }

    private static CodexPassiveTurnSample[] TrimSamples(List<CodexPassiveTurnSample> samples, int maxSamples)
    {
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

    private readonly record struct UsageCounters(
        long InputTokens,
        long CachedInputTokens,
        long CacheWriteInputTokens,
        long OutputTokens,
        long ReasoningOutputTokens,
        long TotalTokens,
        bool ReasoningReported)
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
            TotalTokens: Math.Max(0, EffectiveTotal - prev.EffectiveTotal),
            ReasoningReported: ReasoningReported && prev.ReasoningReported);
    }
}
