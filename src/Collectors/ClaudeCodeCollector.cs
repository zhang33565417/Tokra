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
/// Collects Claude Code token usage (supporting both official Claude and domestic/custom models
/// such as DeepSeek, GLM, Kimi, MiniMax, Qwen, Doubao, Bailing Ling/Ring, etc.) by combining:
/// 1) Native Claude Code session JSONL logs under ~/.claude/projects/**/*.jsonl (incl. subagents),
///    with message.id streaming deduplication and direct-connection cost-state gap backfill;
/// 2) Magpie usage.jsonl records where agent is claude / claude-code (incremental byte-offset scan),
///    deduplicated against JSONL by exact response_id == message.id so proxied calls are never double-counted;
/// 3) ~/.claude/stats-cache.json historical fallback for dates already purged by Claude Code's 30-day cleanup.
/// </summary>
public sealed class ClaudeCodeCollector
{
    private const string DefaultModelName = "claude-unknown";
    private const int ReadBufferSize = 65536;
    private const int InitialLineBufferSize = 16384;
    private const int MaxJsonlLineBytes = 1024 * 1024;
    private const int MaxMagpieLineBytes = 512 * 1024;

    private static readonly byte[] AssistantMarker = Encoding.ASCII.GetBytes("\"assistant\"");
    private static readonly byte[] CostStateMarker = Encoding.ASCII.GetBytes("\"cost-state\"");
    private static readonly byte[] CustomTitleMarker = Encoding.ASCII.GetBytes("\"custom-title\"");
    private static readonly byte[] SummaryMarker = Encoding.ASCII.GetBytes("\"summary\"");
    private static readonly byte[] LastPromptMarker = Encoding.ASCII.GetBytes("\"last-prompt\"");
    private static readonly byte[] UserMarker = Encoding.ASCII.GetBytes("\"user\"");
    private static readonly byte[] CwdMarker = Encoding.ASCII.GetBytes("\"cwd\"");

    private readonly string _projectsDir;
    private readonly string _sessionsDir;
    private readonly string _historyPath;
    private readonly string _statsCachePath;
    private readonly string _magpieUsagePath;
    private readonly CollectorIndexCache? _indexCache;
    private readonly object _sync = new();

    private readonly ConcurrentDictionary<string, CachedProjectFile> _fileCache = new(StringComparer.OrdinalIgnoreCase);

    // Incremental state for Magpie usage.jsonl (agent == claude*)
    private long _magpieOffset;
    private string? _magpieBoundary;
    private long _magpieLastWriteTicksUtc;
    private long _magpieTotalCalls;
    private readonly Dictionary<BucketKey, BucketAcc> _magpieBuckets = new();
    private readonly HashSet<string> _magpieCoveredDates = new(StringComparer.Ordinal);
    private readonly HashSet<string> _magpieResponseIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MagpieSessionAcc> _magpieSessions = new(StringComparer.OrdinalIgnoreCase);
    private bool _magpieStateDirty;

    // Cached auxiliary metadata: ~/.claude/history.jsonl & ~/.claude/sessions/*.json
    private FileStamp _historyStamp;
    private Dictionary<string, SessionHint> _historyHints = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, SessionHint> _activeSessionHints = new(StringComparer.OrdinalIgnoreCase);

    // Cached ~/.claude/stats-cache.json
    private FileStamp _statsCacheStamp;
    private List<StatsCacheDayEntry> _statsCacheEntries = new();

    public bool LastRunHadHeavyParse { get; private set; }

    public ClaudeCodeCollector(
        string projectsDir,
        string sessionsDir,
        string historyPath,
        string statsCachePath,
        string magpieUsagePath,
        CollectorIndexCache? indexCache = null)
    {
        _projectsDir = projectsDir ?? string.Empty;
        _sessionsDir = sessionsDir ?? string.Empty;
        _historyPath = historyPath ?? string.Empty;
        _statsCachePath = statsCachePath ?? string.Empty;
        _magpieUsagePath = magpieUsagePath ?? string.Empty;
        _indexCache = indexCache;

        if (_indexCache is not null)
        {
            var data = _indexCache.Load();
            foreach (var kv in data.ClaudeFiles)
            {
                var c = kv.Value;
                _fileCache[kv.Key] = new CachedProjectFile(
                    new FileStamp(c.Len, c.Ticks),
                    c.SessionId ?? string.Empty,
                    c.IsSubagent,
                    c.WorkspacePath ?? string.Empty,
                    c.Title ?? string.Empty,
                    c.LastContextTokens,
                    c.ContextWindowTokens,
                    c.LastActivityUnixMs,
                    c.ZeroUsageAssistantCount,
                    c.Messages ?? Array.Empty<CollectorIndexCache.CachedClaudeMessage>(),
                    c.CostStateModels ?? Array.Empty<CollectorIndexCache.CachedClaudeCostModel>());
            }

            if (!string.IsNullOrWhiteSpace(_magpieUsagePath) &&
                data.ClaudeMagpieState is { } cached &&
                string.Equals(cached.FilePath, _magpieUsagePath, StringComparison.OrdinalIgnoreCase) &&
                cached.Offset >= 0)
            {
                RestoreMagpieState(cached);
            }
        }
    }

    public CollectorResult Collect(CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var warnings = new List<string>();

        lock (_sync)
        {
            LastRunHadHeavyParse = false;

            bool hasProjectsDir = !string.IsNullOrWhiteSpace(_projectsDir) && Directory.Exists(_projectsDir);
            bool hasMagpie = !string.IsNullOrWhiteSpace(_magpieUsagePath) && File.Exists(_magpieUsagePath);
            bool hasStatsCache = !string.IsNullOrWhiteSpace(_statsCachePath) && File.Exists(_statsCachePath);

            string displayPath = BuildDisplayPath();

            if (!hasProjectsDir && !hasMagpie && !hasStatsCache)
            {
                ResetMagpieCache();
                _fileCache.Clear();
                _statsCacheEntries.Clear();
                sw.Stop();
                return new CollectorResult(
                    Array.Empty<UsageEvent>(),
                    new SourceDiagnostic(
                        ToolSource.ClaudeCode,
                        displayPath,
                        FilesScanned: 0,
                        EventsLoaded: 0,
                        ElapsedMs: sw.ElapsedMilliseconds,
                        Available: false,
                        Note: "未找到 Claude Code 本地日志或 Magpie 记录"),
                    warnings);
            }

            // 1. 增量读取 Magpie usage.jsonl 中的 agent=="claude" 记录
            bool magpieHeavy = false;
            if (hasMagpie)
            {
                magpieHeavy = RefreshMagpieIncremental(warnings, cancellationToken);
            }
            else if (_magpieOffset > 0 || _magpieBuckets.Count > 0)
            {
                ResetMagpieCache();
                _magpieStateDirty = true;
            }

            if (_indexCache is not null && _magpieStateDirty)
            {
                _magpieStateDirty = false;
                PersistMagpieState();
            }

            // 2. 刷新会话标题与工作区辅助索引（sessions/*.json 与 history.jsonl）
            RefreshActiveSessionsMetadata();
            RefreshHistoryMetadata();

            // 3. 增量扫描 ~/.claude/projects/**/*.jsonl（含子代理日志）
            var jsonlFiles = new List<string>();
            var uniqueJsonlPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (hasProjectsDir)
            {
                CollectJsonlFiles(_projectsDir, uniqueJsonlPaths, jsonlFiles, warnings);
            }

            int cacheHits = 0;
            int parsedNow = 0;
            long parsedBytes = 0;
            int prunedCount = 0;
            byte[]? readBuffer = null;
            byte[]? lineBuffer = null;

            var parsedFiles = new List<(string FilePath, CachedProjectFile Data)>(jsonlFiles.Count);

            foreach (var filePath in jsonlFiles)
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
                    warnings.Add($"读取 Claude Code 文件属性失败 ({Path.GetFileName(filePath)}): {ex.Message}");
                    continue;
                }

                if (_fileCache.TryGetValue(filePath, out var cached) && cached.Stamp == stamp)
                {
                    cacheHits++;
                    parsedFiles.Add((filePath, cached));
                    continue;
                }

                readBuffer ??= new byte[ReadBufferSize];
                lineBuffer ??= new byte[InitialLineBufferSize];

                if (TryParseProjectJsonlFile(filePath, stamp, readBuffer, ref lineBuffer, out var parsed, out var fileWarning))
                {
                    parsedNow++;
                    parsedBytes += Math.Max(0, stamp.Length);
                    _fileCache[filePath] = parsed;
                    parsedFiles.Add((filePath, parsed));
                }
                else if (!string.IsNullOrWhiteSpace(fileWarning))
                {
                    warnings.Add($"读取 Claude Code 日志失败 ({Path.GetFileName(filePath)}): {fileWarning}");
                }
            }

            foreach (var key in _fileCache.Keys)
            {
                if (!uniqueJsonlPaths.Contains(key))
                {
                    if (_fileCache.TryRemove(key, out _))
                    {
                        prunedCount++;
                    }
                }
            }

            if (_indexCache is not null && (parsedNow > 0 || prunedCount > 0))
            {
                var persistMap = new Dictionary<string, CollectorIndexCache.CachedClaudeFile>(
                    _fileCache.Count,
                    StringComparer.OrdinalIgnoreCase);
                foreach (var kv in _fileCache)
                {
                    var v = kv.Value;
                    persistMap[kv.Key] = new CollectorIndexCache.CachedClaudeFile(
                        v.Stamp.Length,
                        v.Stamp.LastWriteTicksUtc,
                        v.SessionId,
                        v.IsSubagent,
                        v.WorkspacePath,
                        v.Title,
                        v.LastContextTokens,
                        v.ContextWindowTokens,
                        v.LastActivityUnixMs,
                        v.ZeroUsageAssistantCount,
                        v.Messages,
                        v.CostStateModels);
                }

                _indexCache.UpdateClaudeFiles(persistMap, deferPersist: true);
            }

            // 4. 刷新 stats-cache.json（用于已被 30 天清理机制删除的历史日期回退）
            if (hasStatsCache)
            {
                RefreshStatsCache(warnings, cancellationToken);
            }
            else
            {
                _statsCacheEntries.Clear();
                _statsCacheStamp = default;
            }

            // 5. 三源精准融合 + 精确 ID 防双算 + 直连 cost-state 差额回补
            var mergedEvents = new List<UsageEvent>(_magpieBuckets.Count + parsedFiles.Count * 2 + _statsCacheEntries.Count);
            var coveredDates = new HashSet<string>(_magpieCoveredDates, StringComparer.Ordinal);
            var sessionBuilders = new Dictionary<string, MergedSessionBuilder>(StringComparer.OrdinalIgnoreCase);

            // 5a. 放入 Magpie 侧全部有效事件与会话基座
            foreach (var kv in _magpieBuckets)
            {
                var b = kv.Value;
                DateTimeOffset? lastTs = b.LastEventUnixMs > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds(b.LastEventUnixMs).ToLocalTime()
                    : null;
                mergedEvents.Add(new UsageEvent(
                    Tool: ToolSource.ClaudeCode,
                    Timestamp: CollectorIndexCache.LocalTimeFromYmdHour(kv.Key.DateYmd, kv.Key.Hour),
                    ModelName: kv.Key.Model,
                    Provider: kv.Key.Provider,
                    UncachedInputTokens: b.UncachedInput,
                    CacheReadTokens: b.CacheRead,
                    CacheWriteTokens: b.CacheWrite,
                    OutputTokens: b.Output,
                    ReasoningTokens: b.Reasoning,
                    CallCount: b.Calls,
                    SourceTag: "magpie",
                    HasHourPrecision: kv.Key.Hour <= 23,
                    LastEventTimestamp: lastTs));
            }

            foreach (var kv in _magpieSessions)
            {
                var ms = kv.Value;
                var builder = GetOrCreateSessionBuilder(sessionBuilders, kv.Key);
                builder.HasMagpieRecords = true;
                if (ms.LastActivityUnixMs > builder.LastActivityUnixMs)
                {
                    builder.LastActivityUnixMs = ms.LastActivityUnixMs;
                }

                if (ms.LastContextTokens > 0 && builder.MagpieLastContextTokens == 0)
                {
                    builder.MagpieLastContextTokens = ms.LastContextTokens;
                }
                else if (ms.LastContextTokens > builder.MagpieLastContextTokens)
                {
                    builder.MagpieLastContextTokens = ms.LastContextTokens;
                }

                if (ms.ContextWindowTokens > builder.ContextWindowTokens)
                {
                    builder.ContextWindowTokens = ms.ContextWindowTokens;
                }

                if (string.IsNullOrEmpty(builder.PrimaryModel) && !string.IsNullOrEmpty(ms.PrimaryModel))
                {
                    builder.PrimaryModel = ms.PrimaryModel;
                }

                foreach (var bkv in ms.Buckets)
                {
                    builder.AddBucket(bkv.Key, bkv.Value);
                }
            }

            // 5b. 按 sessionId 归组 JSONL 文件（含主会话 + subagents/*.jsonl）
            var jsonlGroups = new Dictionary<string, List<CachedProjectFile>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (filePath, fileData) in parsedFiles)
            {
                string sid = !string.IsNullOrWhiteSpace(fileData.SessionId)
                    ? fileData.SessionId
                    : ExtractSessionIdFromPath(filePath);
                if (!jsonlGroups.TryGetValue(sid, out var list))
                {
                    list = new List<CachedProjectFile>(2);
                    jsonlGroups[sid] = list;
                }

                list.Add(fileData);
            }

            int dedupedWithMagpie = 0;
            long jsonlUniqueCalls = 0;
            int costBackfillCalls = 0;

            foreach (var kv in jsonlGroups)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string sid = kv.Key;
                var groupFiles = kv.Value;
                var builder = GetOrCreateSessionBuilder(sessionBuilders, sid);

                // 合并元数据（主文件优先于子代理文件）
                CachedClaudeCostModelAggregate? bestCostState = null;
                long bestCostStateTotal = 0;
                int zeroUsageCount = 0;
                var seenMsgKeysInSession = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var sessionJsonlBuckets = new Dictionary<BucketKey, BucketAcc>();

                long asstSumIn = 0;
                long asstSumCr = 0;
                long asstSumCw = 0;
                long asstSumOut = 0;
                long asstSumReas = 0;
                var asstByModel = new Dictionary<string, TokenTotals>(StringComparer.OrdinalIgnoreCase);

                for (int fi = 0; fi < groupFiles.Count; fi++)
                {
                    var f = groupFiles[fi];
                    zeroUsageCount += f.ZeroUsageAssistantCount;

                    if (!string.IsNullOrWhiteSpace(f.WorkspacePath) &&
                        (string.IsNullOrWhiteSpace(builder.WorkspacePath) || !f.IsSubagent))
                    {
                        builder.WorkspacePath = f.WorkspacePath;
                    }

                    if (!string.IsNullOrWhiteSpace(f.Title) &&
                        (string.IsNullOrWhiteSpace(builder.Title) || !f.IsSubagent))
                    {
                        builder.Title = f.Title;
                    }

                    if (!f.IsSubagent && f.LastContextTokens > 0)
                    {
                        builder.JsonlMainLastContextTokens = Math.Max(builder.JsonlMainLastContextTokens, f.LastContextTokens);
                    }
                    else if (f.LastContextTokens > 0 && builder.JsonlMainLastContextTokens == 0)
                    {
                        builder.JsonlMainLastContextTokens = f.LastContextTokens;
                    }

                    if (f.ContextWindowTokens > builder.ContextWindowTokens)
                    {
                        builder.ContextWindowTokens = f.ContextWindowTokens;
                    }

                    if (f.LastActivityUnixMs > builder.LastActivityUnixMs)
                    {
                        builder.LastActivityUnixMs = f.LastActivityUnixMs;
                    }

                    if (f.CostStateModels.Length > 0)
                    {
                        long csTot = 0;
                        for (int ci = 0; ci < f.CostStateModels.Length; ci++)
                        {
                            var cm = f.CostStateModels[ci];
                            csTot += cm.UncachedIn + cm.CacheRead + cm.CacheWrite + cm.Out;
                        }

                        if (csTot > bestCostStateTotal)
                        {
                            bestCostStateTotal = csTot;
                            bestCostState = new CachedClaudeCostModelAggregate(f.CostStateModels);
                        }
                    }

                    for (int mi = 0; mi < f.Messages.Length; mi++)
                    {
                        var m = f.Messages[mi];
                        long mTot = m.UncachedIn + m.CacheRead + m.CacheWrite + m.Out;
                        if (mTot <= 0)
                        {
                            continue;
                        }

                        // 同一会话内跨文件去重
                        string dedupId = !string.IsNullOrEmpty(m.ResponseId) ? m.ResponseId : m.RequestId;
                        if (!string.IsNullOrEmpty(dedupId) && !seenMsgKeysInSession.Add(dedupId))
                        {
                            continue;
                        }

                        coveredDates.Add(CollectorIndexCache.DateKeyFromYmd(m.DateYmd));

                        asstSumIn += m.UncachedIn;
                        asstSumCr += m.CacheRead;
                        asstSumCw += m.CacheWrite;
                        asstSumOut += m.Out;
                        asstSumReas += m.Reasoning;
                        AddTokenTotals(asstByModel, m.Model, m.UncachedIn, m.CacheRead, m.CacheWrite, m.Out, m.Reasoning);

                        // 精确防双算：若该响应已由 Magpie usage.jsonl 捕获，则跳过 JSONL 副本
                        if (IsCoveredByMagpie(m.ResponseId, m.RequestId))
                        {
                            dedupedWithMagpie++;
                            continue;
                        }

                        jsonlUniqueCalls++;
                        var bKey = new BucketKey(m.DateYmd, m.Hour, m.Model, m.Provider);
                        AddToBucketMap(sessionJsonlBuckets, bKey, 1, m.UncachedIn, m.CacheRead, m.CacheWrite, m.Out, m.Reasoning, m.UnixMs);
                    }
                }

                // 直连场景（未走 Magpie）若存在 cost-state 且大于已采集的 assistant 总和，做精确非负差额回补
                if (!builder.HasMagpieRecords && bestCostState is not null && bestCostStateTotal > (asstSumIn + asstSumCr + asstSumCw + asstSumOut))
                {
                    long remIn = Math.Max(0L, bestCostState.TotalIn - asstSumIn);
                    long remCr = Math.Max(0L, bestCostState.TotalCr - asstSumCr);
                    long remCw = Math.Max(0L, bestCostState.TotalCw - asstSumCw);
                    long remOut = Math.Max(0L, bestCostState.TotalOut - asstSumOut);
                    long remReas = Math.Max(0L, bestCostState.TotalReas - asstSumReas);

                    if (remIn + remCr + remCw + remOut > 0)
                    {
                        DateTimeOffset backfillTs = builder.LastActivityUnixMs > 0
                            ? DateTimeOffset.FromUnixTimeMilliseconds(builder.LastActivityUnixMs).ToLocalTime()
                            : DateTimeOffset.Now;
                        int bfYmd = CollectorIndexCache.ToDateYmd(backfillTs);
                        byte bfHour = (byte)Math.Clamp(backfillTs.Hour, 0, 23);
                        long bfMs = backfillTs.ToUnixTimeMilliseconds();
                        coveredDates.Add(CollectorIndexCache.DateKeyFromYmd(bfYmd));

                        int remainingEstCalls = Math.Max(1, zeroUsageCount);
                        var models = bestCostState.Models;
                        for (int i = 0; i < models.Length; i++)
                        {
                            var cm = models[i];
                            asstByModel.TryGetValue(cm.Model, out var already);
                            long dIn = Math.Min(remIn, Math.Max(0L, cm.UncachedIn - already.UncachedIn));
                            long dCr = Math.Min(remCr, Math.Max(0L, cm.CacheRead - already.CacheRead));
                            long dCw = Math.Min(remCw, Math.Max(0L, cm.CacheWrite - already.CacheWrite));
                            long dOut = Math.Min(remOut, Math.Max(0L, cm.Out - already.Out));
                            long dReas = Math.Min(remReas, Math.Max(0L, cm.Reasoning - already.Reasoning));

                            // 若因路由改名导致最后一个模型还有未吸收的全局净差额，安全吸纳到该模型
                            if (i == models.Length - 1)
                            {
                                dIn = remIn;
                                dCr = remCr;
                                dCw = remCw;
                                dOut = remOut;
                                dReas = remReas;
                            }

                            if (dIn + dCr + dCw + dOut <= 0)
                            {
                                continue;
                            }

                            remIn -= dIn;
                            remCr -= dCr;
                            remCw -= dCw;
                            remOut -= dOut;
                            remReas -= dReas;

                            int calls = i == models.Length - 1 ? Math.Max(1, remainingEstCalls) : 1;
                            remainingEstCalls = Math.Max(1, remainingEstCalls - calls);
                            costBackfillCalls += calls;

                            var bKey = new BucketKey(bfYmd, bfHour, cm.Model, cm.Provider);
                            AddToBucketMap(sessionJsonlBuckets, bKey, calls, dIn, dCr, dCw, dOut, dReas, bfMs);
                        }
                    }
                }

                // 将该会话保留的 JSONL 桶合入全局事件流与会话汇总
                foreach (var bkv in sessionJsonlBuckets)
                {
                    var v = bkv.Value;
                    builder.AddBucket(bkv.Key, v);
                    DateTimeOffset? lastTs = v.LastEventUnixMs > 0
                        ? DateTimeOffset.FromUnixTimeMilliseconds(v.LastEventUnixMs).ToLocalTime()
                        : null;
                    mergedEvents.Add(new UsageEvent(
                        Tool: ToolSource.ClaudeCode,
                        Timestamp: CollectorIndexCache.LocalTimeFromYmdHour(bkv.Key.DateYmd, bkv.Key.Hour),
                        ModelName: bkv.Key.Model,
                        Provider: bkv.Key.Provider,
                        UncachedInputTokens: v.UncachedInput,
                        CacheReadTokens: v.CacheRead,
                        CacheWriteTokens: v.CacheWrite,
                        OutputTokens: v.Output,
                        ReasoningTokens: v.Reasoning,
                        CallCount: v.Calls,
                        SourceTag: "jsonl",
                        HasHourPrecision: bkv.Key.Hour <= 23,
                        LastEventTimestamp: lastTs));
                }
            }

            // 5c. 历史 stats-cache.json 兜底（仅补入既无 JSONL 又无 Magpie 的早期被清理日期）
            int keptStatsEntries = 0;
            long keptStatsCalls = 0;
            foreach (var entry in _statsCacheEntries)
            {
                if (coveredDates.Contains(entry.DateKey))
                {
                    continue;
                }

                if (entry.UncachedInput + entry.CacheRead + entry.CacheWrite + entry.Output <= 0)
                {
                    continue;
                }

                keptStatsEntries++;
                keptStatsCalls += entry.Calls;
                mergedEvents.Add(new UsageEvent(
                    Tool: ToolSource.ClaudeCode,
                    Timestamp: entry.LocalNoon,
                    ModelName: entry.ModelName,
                    Provider: entry.Provider,
                    UncachedInputTokens: entry.UncachedInput,
                    CacheReadTokens: entry.CacheRead,
                    CacheWriteTokens: entry.CacheWrite,
                    OutputTokens: entry.Output,
                    ReasoningTokens: 0,
                    CallCount: entry.Calls,
                    SourceTag: "stats-cache",
                    HasHourPrecision: false,
                    LastEventTimestamp: null));
            }

            // 5d. 构建完整的 Claude Code 会话与项目归因列表
            var sessions = new List<CollectorSessionData>(sessionBuilders.Count);
            foreach (var kv in sessionBuilders)
            {
                var b = kv.Value;
                if (b.Buckets.Count == 0)
                {
                    continue;
                }

                EnrichSessionFromAuxiliaryHints(b);
                var sessionData = b.Build();
                if (sessionData is not null)
                {
                    sessions.Add(sessionData);
                }
            }

            LastRunHadHeavyParse = magpieHeavy || parsedNow >= 5 || parsedBytes >= 2L * 1024 * 1024;
            long totalCalls = _magpieTotalCalls + jsonlUniqueCalls + costBackfillCalls + keptStatsCalls;
            int filesScanned = jsonlFiles.Count + (hasMagpie ? 1 : 0) + (hasStatsCache ? 1 : 0);
            sw.Stop();

            var note =
                $"JSONL {jsonlFiles.Count} 个（命中 {cacheHits}，新解析 {parsedNow}，去重跳过 {dedupedWithMagpie}），" +
                $"Magpie {_magpieTotalCalls} 条，历史回退 {keptStatsEntries} 条";

            return new CollectorResult(
                mergedEvents,
                new SourceDiagnostic(
                    ToolSource.ClaudeCode,
                    displayPath,
                    FilesScanned: filesScanned,
                    EventsLoaded: (int)Math.Min(totalCalls, int.MaxValue),
                    ElapsedMs: sw.ElapsedMilliseconds,
                    Available: true,
                    Note: note),
                warnings,
                sessions);
        }
    }

    private string BuildDisplayPath()
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(_projectsDir)) parts.Add(_projectsDir);
        if (!string.IsNullOrWhiteSpace(_magpieUsagePath)) parts.Add(_magpieUsagePath);
        if (!string.IsNullOrWhiteSpace(_statsCachePath)) parts.Add(_statsCachePath);
        return string.Join("; ", parts);
    }

    private void EnrichSessionFromAuxiliaryHints(MergedSessionBuilder b)
    {
        if (_activeSessionHints.TryGetValue(b.SessionId, out var activeHint))
        {
            if (!string.IsNullOrWhiteSpace(activeHint.Title))
            {
                b.Title = activeHint.Title;
            }

            if (string.IsNullOrWhiteSpace(b.WorkspacePath) && !string.IsNullOrWhiteSpace(activeHint.WorkspacePath))
            {
                b.WorkspacePath = activeHint.WorkspacePath;
            }
        }

        if (_historyHints.TryGetValue(b.SessionId, out var histHint))
        {
            if (string.IsNullOrWhiteSpace(b.WorkspacePath) && !string.IsNullOrWhiteSpace(histHint.WorkspacePath))
            {
                b.WorkspacePath = histHint.WorkspacePath;
            }

            if (string.IsNullOrWhiteSpace(b.Title) && !string.IsNullOrWhiteSpace(histHint.Title))
            {
                b.Title = histHint.Title;
            }
        }
    }

    private bool IsCoveredByMagpie(string? responseId, string? requestId)
    {
        if (_magpieResponseIds.Count == 0)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(responseId))
        {
            if (_magpieResponseIds.Contains(responseId))
            {
                return true;
            }

            string bare = StripMsgPrefix(responseId);
            if (!string.IsNullOrEmpty(bare) && _magpieResponseIds.Contains(bare))
            {
                return true;
            }
        }

        if (!string.IsNullOrEmpty(requestId))
        {
            if (_magpieResponseIds.Contains(requestId))
            {
                return true;
            }

            string bare = StripMsgPrefix(requestId);
            if (!string.IsNullOrEmpty(bare) && _magpieResponseIds.Contains(bare))
            {
                return true;
            }
        }

        return false;
    }

    private void RegisterMagpieResponseId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        string trimmed = id.Trim();
        _magpieResponseIds.Add(trimmed);

        string bare = StripMsgPrefix(trimmed);
        if (!string.IsNullOrEmpty(bare) && !string.Equals(bare, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            _magpieResponseIds.Add(bare);
        }

        // 兼容 cc-switch:session:msg_xxx 格式
        int lastColon = trimmed.LastIndexOf(':');
        if (lastColon >= 0 && lastColon < trimmed.Length - 1)
        {
            string tail = trimmed[(lastColon + 1)..].Trim();
            if (tail.Length >= 8)
            {
                _magpieResponseIds.Add(tail);
                string tailBare = StripMsgPrefix(tail);
                if (!string.IsNullOrEmpty(tailBare))
                {
                    _magpieResponseIds.Add(tailBare);
                }
            }
        }
    }

    private static string StripMsgPrefix(string id)
    {
        if (id.StartsWith("msg_", StringComparison.OrdinalIgnoreCase) && id.Length > 8)
        {
            return id[4..];
        }

        return id;
    }

    // ==================== 源 A：Magpie usage.jsonl (agent == claude*) ====================

    private void ResetMagpieCache()
    {
        _magpieOffset = 0;
        _magpieBoundary = null;
        _magpieLastWriteTicksUtc = 0;
        _magpieTotalCalls = 0;
        _magpieBuckets.Clear();
        _magpieCoveredDates.Clear();
        _magpieResponseIds.Clear();
        _magpieSessions.Clear();
    }

    private void RestoreMagpieState(CollectorIndexCache.CachedClaudeMagpieState cached)
    {
        _magpieBoundary = cached.Boundary;
        _magpieOffset = cached.Offset;
        _magpieLastWriteTicksUtc = cached.LastWriteTicksUtc;
        _magpieTotalCalls = Math.Max(0, cached.TotalCalls);

        if (cached.Buckets is not null)
        {
            for (int i = 0; i < cached.Buckets.Length; i++)
            {
                var b = cached.Buckets[i];
                var (provider, model, _) = ModelPricingService.SplitProviderAndModel(b.Model, b.Provider);
                model = CollectorIndexCache.InternString(ModelPricingService.NormalizeModelName(ToolSource.ClaudeCode, model));
                provider = CollectorIndexCache.InternString(provider);
                var key = new BucketKey(b.DateYmd, b.Hour, model, provider);
                AddToBucketMap(_magpieBuckets, key, Math.Max(1, b.Calls), b.UncachedIn, b.CacheRead, b.CacheWrite, b.Out, b.Reasoning, b.LastEventUnixMs);
            }
        }

        if (cached.CoveredDates is not null)
        {
            for (int i = 0; i < cached.CoveredDates.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(cached.CoveredDates[i]))
                {
                    _magpieCoveredDates.Add(CollectorIndexCache.InternString(cached.CoveredDates[i]));
                }
            }
        }

        if (cached.ResponseIds is not null)
        {
            for (int i = 0; i < cached.ResponseIds.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(cached.ResponseIds[i]))
                {
                    _magpieResponseIds.Add(cached.ResponseIds[i]);
                }
            }
        }

        if (cached.Sessions is not null)
        {
            for (int i = 0; i < cached.Sessions.Length; i++)
            {
                var cs = cached.Sessions[i];
                if (string.IsNullOrWhiteSpace(cs.SessionId))
                {
                    continue;
                }

                var acc = new MagpieSessionAcc
                {
                    PrimaryModel = cs.PrimaryModel ?? string.Empty,
                    LastContextTokens = cs.LastContextTokens,
                    ContextWindowTokens = cs.ContextWindowTokens,
                    LastActivityUnixMs = cs.LastActivityUnixMs
                };

                if (cs.Buckets is not null)
                {
                    for (int bi = 0; bi < cs.Buckets.Length; bi++)
                    {
                        var b = cs.Buckets[bi];
                        var (provider, model, _) = ModelPricingService.SplitProviderAndModel(b.Model, b.Provider);
                        model = CollectorIndexCache.InternString(ModelPricingService.NormalizeModelName(ToolSource.ClaudeCode, model));
                        provider = CollectorIndexCache.InternString(provider);
                        var key = new BucketKey(b.DateYmd, b.Hour, model, provider);
                        AddToBucketMap(acc.Buckets, key, Math.Max(1, b.Calls), b.UncachedIn, b.CacheRead, b.CacheWrite, b.Out, b.Reasoning, b.LastEventUnixMs);
                    }
                }

                _magpieSessions[cs.SessionId] = acc;
            }
        }
    }

    private void PersistMagpieState()
    {
        if (_indexCache is null)
        {
            return;
        }

        if (_magpieOffset <= 0 || string.IsNullOrWhiteSpace(_magpieUsagePath))
        {
            _indexCache.UpdateClaudeMagpie(null, deferPersist: true);
            return;
        }

        var bucketsArr = ToCompactBuckets(_magpieBuckets);
        var datesArr = new string[_magpieCoveredDates.Count];
        _magpieCoveredDates.CopyTo(datesArr);

        var respIdsArr = new string[_magpieResponseIds.Count];
        _magpieResponseIds.CopyTo(respIdsArr);

        var sessionsArr = new CollectorIndexCache.CachedClaudeMagpieSession[_magpieSessions.Count];
        int sIdx = 0;
        foreach (var kv in _magpieSessions)
        {
            var s = kv.Value;
            sessionsArr[sIdx++] = new CollectorIndexCache.CachedClaudeMagpieSession(
                kv.Key,
                s.PrimaryModel,
                s.LastContextTokens,
                s.ContextWindowTokens,
                s.LastActivityUnixMs,
                ToCompactBuckets(s.Buckets));
        }

        _indexCache.UpdateClaudeMagpie(
            new CollectorIndexCache.CachedClaudeMagpieState(
                _magpieUsagePath,
                _magpieOffset,
                _magpieLastWriteTicksUtc,
                _magpieTotalCalls,
                bucketsArr,
                datesArr,
                respIdsArr,
                sessionsArr, _magpieBoundary),
            deferPersist: true);
    }

    private bool RefreshMagpieIncremental(List<string> warnings, CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(_magpieUsagePath);
            if (!info.Exists)
            {
                ResetMagpieCache();
                return false;
            }

            long currentLength = info.Length;
            long currentTicks = info.LastWriteTimeUtc.Ticks;

            using var stream = new FileStream(
                _magpieUsagePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: ReadBufferSize);

            if (currentLength == _magpieOffset && currentTicks == _magpieLastWriteTicksUtc &&
                (currentLength == 0 || _magpieBoundary == LogBoundary.Capture(stream, currentLength)))
                return false;

            // A changed stamp at the same size is a rewrite, not an append.
            if (_magpieOffset > 0 && (currentLength <= _magpieOffset ||
                _magpieBoundary != LogBoundary.Capture(stream, _magpieOffset)))
            {
                ResetMagpieCache();
                _magpieStateDirty = true;
            }
            bool readSubstantial = (currentLength - _magpieOffset) >= 2L * 1024 * 1024;
            stream.Seek(_magpieOffset, SeekOrigin.Begin);

            var readBuffer = new byte[ReadBufferSize];
            var lineBuffer = new byte[InitialLineBufferSize];
            int lineLen = 0;
            bool skipRestOfLine = false;
            long chunkBaseOffset = _magpieOffset;
            long consumedOffset = _magpieOffset;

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
                    int nlRel = readBuffer.AsSpan(chunkStart, bytesRead - chunkStart).IndexOf((byte)'\n');
                    if (nlRel >= 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!skipRestOfLine && lineLen + nlRel <= MaxMagpieLineBytes)
                        {
                            EnsureLineCapacity(ref lineBuffer, lineLen + nlRel, MaxMagpieLineBytes);
                            Buffer.BlockCopy(readBuffer, chunkStart, lineBuffer, lineLen, nlRel);
                            lineLen += nlRel;
                            TryProcessMagpieLine(lineBuffer, 0, lineLen, currentTicks, isFirstLineOfFile: consumedOffset == 0, isTrailingNoNewline: false);
                        }

                        consumedOffset = chunkBaseOffset + chunkStart + nlRel + 1;
                        lineLen = 0;
                        skipRestOfLine = false;
                        chunkStart += nlRel + 1;
                    }
                    else
                    {
                        int partLen = bytesRead - chunkStart;
                        if (!skipRestOfLine)
                        {
                            if (lineLen + partLen > MaxMagpieLineBytes)
                            {
                                skipRestOfLine = true;
                                lineLen = 0;
                            }
                            else
                            {
                                EnsureLineCapacity(ref lineBuffer, lineLen + partLen, MaxMagpieLineBytes);
                                Buffer.BlockCopy(readBuffer, chunkStart, lineBuffer, lineLen, partLen);
                                lineLen += partLen;
                            }
                        }

                        chunkStart = bytesRead;
                    }
                }

                chunkBaseOffset += bytesRead;
            }

            if (!skipRestOfLine && lineLen > 0)
            {
                if (TryProcessMagpieLine(lineBuffer, 0, lineLen, currentTicks, isFirstLineOfFile: consumedOffset == 0, isTrailingNoNewline: true))
                {
                    consumedOffset = chunkBaseOffset;
                }
            }

            if (consumedOffset != _magpieOffset || currentTicks != _magpieLastWriteTicksUtc)
            {
                _magpieBoundary = LogBoundary.Capture(stream, consumedOffset);
                _magpieOffset = consumedOffset;
                _magpieLastWriteTicksUtc = currentTicks;
                _magpieStateDirty = true;
            }

            return readSubstantial;
        }
        catch (OperationCanceledException)
        {
            ResetMagpieCache();
            _magpieStateDirty = true;
            throw;
        }
        catch (Exception ex)
        {
            ResetMagpieCache();
            _magpieStateDirty = true;
            warnings.Add($"读取 Magpie (Claude Code) usage.jsonl 失败: {ex.Message}");
            return false;
        }
    }

    private static bool ContainsClaudeAsciiIgnoreCase(ReadOnlySpan<byte> span)
    {
        int len = span.Length;
        for (int i = 0; i <= len - 6; i++)
        {
            if ((span[i] | 0x20) == (byte)'c' &&
                (span[i + 1] | 0x20) == (byte)'l' &&
                (span[i + 2] | 0x20) == (byte)'a' &&
                (span[i + 3] | 0x20) == (byte)'u' &&
                (span[i + 4] | 0x20) == (byte)'d' &&
                (span[i + 5] | 0x20) == (byte)'e')
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsClaudeAgent(string agent)
    {
        return string.Equals(agent, "claude", StringComparison.OrdinalIgnoreCase)
            || string.Equals(agent, "claude-code", StringComparison.OrdinalIgnoreCase)
            || string.Equals(agent, "claudecode", StringComparison.OrdinalIgnoreCase);
    }

    private bool TryProcessMagpieLine(
        byte[] buffer,
        int offset,
        int count,
        long fallbackTicksUtc,
        bool isFirstLineOfFile,
        bool isTrailingNoNewline)
    {
        if (isFirstLineOfFile && count >= 3 && buffer[offset] == 0xEF && buffer[offset + 1] == 0xBB && buffer[offset + 2] == 0xBF)
        {
            offset += 3;
            count -= 3;
        }

        while (count > 0 && (buffer[offset + count - 1] == (byte)'\r' || buffer[offset + count - 1] == (byte)' ' || buffer[offset + count - 1] == (byte)'\t'))
        {
            count--;
        }

        while (count > 0 && (buffer[offset] == (byte)' ' || buffer[offset] == (byte)'\t'))
        {
            offset++;
            count--;
        }

        if (count <= 0)
        {
            return true;
        }

        ReadOnlySpan<byte> span = buffer.AsSpan(offset, count);
        if (!isTrailingNoNewline && !ContainsClaudeAsciiIgnoreCase(span))
        {
            return true;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(buffer, offset, count));
        }
        catch (JsonException)
        {
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            if (!TryGetString(root, "agent", out var agent) || !IsClaudeAgent(agent))
            {
                return true;
            }

            long uncachedInput = Math.Max(0, ReadInt64(root, "in"));
            long cacheRead = Math.Max(0, ReadInt64(root, "cache_read"));
            long cacheWrite = Math.Max(0, ReadInt64(root, "cache_write"));
            long output = Math.Max(0, ReadInt64(root, "out"));
            long reasoning = Math.Max(0, ReadInt64(root, "reasoning"));

            if (uncachedInput + cacheRead + cacheWrite + output <= 0)
            {
                return true;
            }

            DateTimeOffset ts;
            if (TryGetString(root, "t", out var tStr) &&
                DateTimeOffset.TryParse(
                    tStr,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var parsedTs))
            {
                ts = parsedTs.ToLocalTime();
            }
            else
            {
                ts = new DateTimeOffset(fallbackTicksUtc, TimeSpan.Zero).ToLocalTime();
            }

            string rawModel = TryGetNonEmptyString(root, "served")
                ?? TryGetNonEmptyString(root, "model")
                ?? DefaultModelName;
            string? explicitProvider = TryGetNonEmptyString(root, "provider");
            var (resolvedProvider, splitModel, explicitCtx) = ModelPricingService.SplitProviderAndModel(rawModel, explicitProvider);
            string model = CollectorIndexCache.InternString(
                ModelPricingService.NormalizeModelName(ToolSource.ClaudeCode, splitModel));
            string provider = CollectorIndexCache.InternString(
                string.IsNullOrEmpty(resolvedProvider) ? "magpie" : resolvedProvider);

            var localTs = ts.ToLocalTime();
            int dateYmd = localTs.Year * 10000 + localTs.Month * 100 + localTs.Day;
            byte hour = (byte)Math.Clamp(localTs.Hour, 0, 23);
            long unixMs = localTs.ToUnixTimeMilliseconds();
            string dateKey = CollectorIndexCache.DateKeyFromYmd(dateYmd);
            _magpieCoveredDates.Add(dateKey);

            // 注册去重 ID，确保同一次调用绝不在 JSONL 中二次统计
            RegisterMagpieResponseId(TryGetNonEmptyString(root, "response_id"));
            RegisterMagpieResponseId(TryGetNonEmptyString(root, "rid"));

            var key = new BucketKey(dateYmd, hour, model, provider);
            AddToBucketMap(_magpieBuckets, key, 1, uncachedInput, cacheRead, cacheWrite, output, reasoning, unixMs);
            _magpieTotalCalls++;

            string? sid = TryGetNonEmptyString(root, "session") ?? TryGetNonEmptyString(root, "native_session");
            if (!string.IsNullOrEmpty(sid))
            {
                if (!_magpieSessions.TryGetValue(sid, out var sAcc))
                {
                    sAcc = new MagpieSessionAcc();
                    _magpieSessions[sid] = sAcc;
                }

                AddToBucketMap(sAcc.Buckets, key, 1, uncachedInput, cacheRead, cacheWrite, output, reasoning, unixMs);
                if (unixMs >= sAcc.LastActivityUnixMs)
                {
                    sAcc.LastActivityUnixMs = unixMs;
                    sAcc.PrimaryModel = model;
                }

                long reqCtx = uncachedInput + cacheRead + cacheWrite;
                if (reqCtx >= 4096 || sAcc.LastContextTokens == 0)
                {
                    if (sAcc.LastContextTokens == 0 ||
                        ((reqCtx > sAcc.LastContextTokens || unixMs >= sAcc.LastActivityUnixMs) &&
                         reqCtx >= Math.Max(4096L, sAcc.LastContextTokens / 2)))
                    {
                        sAcc.LastContextTokens = reqCtx;
                    }
                }

                long ctxWin = explicitCtx > 0
                    ? explicitCtx
                    : ModelPricingService.GetDefaultContextWindow(model, provider);
                if (ctxWin > sAcc.ContextWindowTokens)
                {
                    sAcc.ContextWindowTokens = ctxWin;
                }
            }

            return true;
        }
    }

    // ==================== 源 B：~/.claude/projects/**/*.jsonl ====================

    private static void CollectJsonlFiles(
        string rootDir,
        HashSet<string> uniquePaths,
        List<string> files,
        List<string> warnings)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(rootDir, "*.jsonl", SearchOption.AllDirectories))
            {
                var full = Path.GetFullPath(file);
                if (uniquePaths.Add(full))
                {
                    files.Add(full);
                }
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"扫描 Claude Code 目录失败 ({rootDir}): {ex.Message}");
        }
    }

    private static bool TryParseProjectJsonlFile(
        string filePath,
        FileStamp stamp,
        byte[] readBuffer,
        ref byte[] lineBuffer,
        out CachedProjectFile result,
        out string? warning)
    {
        result = default!;
        warning = null;

        var fallbackTime = stamp.LastWriteTicksUtc > 0
            ? new DateTimeOffset(stamp.LastWriteTicksUtc, TimeSpan.Zero).ToLocalTime()
            : DateTimeOffset.Now;

        bool isSubagent = IsSubagentPath(filePath);
        string sessionId = ExtractSessionIdFromPath(filePath);
        string workspacePath = string.Empty;
        string title = string.Empty;
        int titlePriority = 0; // 1=user prompt, 2=last-prompt, 3=summary, 4=custom-title
        long lastContextTokens = 0;
        long contextWindowTokens = 0;
        long lastActivityUnixMs = 0;

        var messageOrder = new List<string>(32);
        var messagesByKey = new Dictionary<string, AssistantMessageAcc>(StringComparer.OrdinalIgnoreCase);
        CollectorIndexCache.CachedClaudeCostModel[] costStateModels = Array.Empty<CollectorIndexCache.CachedClaudeCostModel>();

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
                        if (!skipRestOfLine && lineLen + partLen <= MaxJsonlLineBytes)
                        {
                            EnsureLineCapacity(ref lineBuffer, lineLen + partLen, MaxJsonlLineBytes);
                            Buffer.BlockCopy(readBuffer, chunkStart, lineBuffer, lineLen, partLen);
                            lineLen += partLen;

                            ProcessProjectJsonlLine(
                                lineBuffer,
                                lineLen,
                                fallbackTime,
                                isSubagent,
                                ref sessionId,
                                ref workspacePath,
                                ref title,
                                ref titlePriority,
                                ref contextWindowTokens,
                                ref lastActivityUnixMs,
                                messageOrder,
                                messagesByKey,
                                ref costStateModels);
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
                            if (lineLen + partLen > MaxJsonlLineBytes)
                            {
                                skipRestOfLine = true;
                                lineLen = 0;
                            }
                            else
                            {
                                EnsureLineCapacity(ref lineBuffer, lineLen + partLen, MaxJsonlLineBytes);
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
                ProcessProjectJsonlLine(
                    lineBuffer,
                    lineLen,
                    fallbackTime,
                    isSubagent,
                    ref sessionId,
                    ref workspacePath,
                    ref title,
                    ref titlePriority,
                    ref contextWindowTokens,
                    ref lastActivityUnixMs,
                    messageOrder,
                    messagesByKey,
                    ref costStateModels);
            }

            var compactMessages = new List<CollectorIndexCache.CachedClaudeMessage>(messageOrder.Count);
            int zeroUsageCount = 0;

            for (int i = 0; i < messageOrder.Count; i++)
            {
                var acc = messagesByKey[messageOrder[i]];
                long tot = acc.UncachedIn + acc.CacheRead + acc.CacheWrite + acc.Out;
                if (tot <= 0)
                {
                    zeroUsageCount++;
                    continue;
                }

                long ctxNow = acc.UncachedIn + acc.CacheRead + acc.CacheWrite;
                if (!acc.IsSidechain && ctxNow > 0)
                {
                    lastContextTokens = ctxNow;
                }
                else if (ctxNow > 0 && lastContextTokens == 0)
                {
                    lastContextTokens = ctxNow;
                }

                if (acc.UnixMs > lastActivityUnixMs)
                {
                    lastActivityUnixMs = acc.UnixMs;
                }

                var localTs = DateTimeOffset.FromUnixTimeMilliseconds(acc.UnixMs).ToLocalTime();
                int ymd = localTs.Year * 10000 + localTs.Month * 100 + localTs.Day;
                byte hour = (byte)Math.Clamp(localTs.Hour, 0, 23);

                compactMessages.Add(new CollectorIndexCache.CachedClaudeMessage(
                    ResponseId: acc.ResponseId,
                    RequestId: acc.RequestId,
                    DateYmd: ymd,
                    Hour: hour,
                    Model: acc.Model,
                    Provider: acc.Provider,
                    UncachedIn: acc.UncachedIn,
                    CacheRead: acc.CacheRead,
                    CacheWrite: acc.CacheWrite,
                    Out: acc.Out,
                    Reasoning: acc.Reasoning,
                    UnixMs: acc.UnixMs));
            }

            if (lastActivityUnixMs <= 0)
            {
                lastActivityUnixMs = fallbackTime.ToUnixTimeMilliseconds();
            }

            result = new CachedProjectFile(
                stamp,
                sessionId,
                isSubagent,
                workspacePath,
                title,
                lastContextTokens,
                contextWindowTokens,
                lastActivityUnixMs,
                zeroUsageCount,
                compactMessages.ToArray(),
                costStateModels);
            return true;
        }
        catch (Exception ex)
        {
            warning = ex.Message;
            return false;
        }
    }

    private static void ProcessProjectJsonlLine(
        byte[] lineBuffer,
        int lineLen,
        DateTimeOffset fallbackTime,
        bool fileIsSubagent,
        ref string sessionId,
        ref string workspacePath,
        ref string title,
        ref int titlePriority,
        ref long contextWindowTokens,
        ref long lastActivityUnixMs,
        List<string> messageOrder,
        Dictionary<string, AssistantMessageAcc> messagesByKey,
        ref CollectorIndexCache.CachedClaudeCostModel[] costStateModels)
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
        bool maybeAssistant = span.IndexOf(AssistantMarker) >= 0;
        bool maybeCostState = span.IndexOf(CostStateMarker) >= 0;
        bool maybeTitle = span.IndexOf(CustomTitleMarker) >= 0 || span.IndexOf(SummaryMarker) >= 0 || span.IndexOf(LastPromptMarker) >= 0;
        bool needMeta = string.IsNullOrEmpty(workspacePath) || titlePriority < 1;
        bool maybeUserOrCwd = needMeta && (span.IndexOf(UserMarker) >= 0 || span.IndexOf(CwdMarker) >= 0);

        if (!maybeAssistant && !maybeCostState && !maybeTitle && !maybeUserOrCwd)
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

            if (TryGetNonEmptyString(root, "sessionId") is { } rowSid)
            {
                sessionId = rowSid;
            }

            if (TryGetNonEmptyString(root, "cwd") is { } rawCwd)
            {
                string norm = CollectorIndexCache.NormalizeWorkspacePath(rawCwd);
                if (!string.IsNullOrEmpty(norm))
                {
                    workspacePath = norm;
                }
            }

            if (!TryGetString(root, "type", out var rootType))
            {
                return;
            }

            if (string.Equals(rootType, "custom-title", StringComparison.Ordinal))
            {
                if (TryGetNonEmptyString(root, "customTitle") is { } ct)
                {
                    title = CleanSessionTitle(ct);
                    titlePriority = 4;
                }

                return;
            }

            if (string.Equals(rootType, "summary", StringComparison.Ordinal))
            {
                if (titlePriority < 3 && TryGetNonEmptyString(root, "summary") is { } sum)
                {
                    string cleaned = CleanSessionTitle(sum);
                    if (!string.IsNullOrEmpty(cleaned))
                    {
                        title = cleaned;
                        titlePriority = 3;
                    }
                }

                return;
            }

            if (string.Equals(rootType, "last-prompt", StringComparison.Ordinal))
            {
                if (titlePriority < 2 && TryGetNonEmptyString(root, "lastPrompt") is { } lp)
                {
                    string cleaned = CleanSessionTitle(lp);
                    if (!string.IsNullOrEmpty(cleaned))
                    {
                        title = cleaned;
                        titlePriority = 2;
                    }
                }

                return;
            }

            if (string.Equals(rootType, "user", StringComparison.Ordinal))
            {
                if (titlePriority < 1 && !ReadBool(root, "isSidechain") && !ReadBool(root, "isMeta"))
                {
                    string? prompt = ExtractUserMessageText(root);
                    if (!string.IsNullOrEmpty(prompt))
                    {
                        string cleaned = CleanSessionTitle(prompt);
                        if (!string.IsNullOrEmpty(cleaned))
                        {
                            title = cleaned;
                            titlePriority = 1;
                        }
                    }
                }

                return;
            }

            if (string.Equals(rootType, "cost-state", StringComparison.Ordinal))
            {
                if (root.TryGetProperty("modelUsage", out var mu) && mu.ValueKind == JsonValueKind.Object)
                {
                    var list = new List<CollectorIndexCache.CachedClaudeCostModel>();
                    foreach (var prop in mu.EnumerateObject())
                    {
                        if (prop.Value.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        var (csProvider, splitModel, explicitCtx) = ModelPricingService.SplitProviderAndModel(prop.Name);
                        string normModel = CollectorIndexCache.InternString(
                            ModelPricingService.NormalizeModelName(ToolSource.ClaudeCode, splitModel));
                        string normProvider = CollectorIndexCache.InternString(csProvider);

                        if (explicitCtx > contextWindowTokens)
                        {
                            contextWindowTokens = explicitCtx;
                        }

                        long csIn = Math.Max(0, ReadInt64(prop.Value, "inputTokens"));
                        long csCr = Math.Max(0, ReadInt64(prop.Value, "cacheReadInputTokens"));
                        long csCw = Math.Max(0, ReadInt64(prop.Value, "cacheCreationInputTokens"));
                        if (csCw == 0)
                        {
                            csCw = Math.Max(0, ReadInt64(prop.Value, "cacheCreationEphemeral5mInputTokens"))
                                 + Math.Max(0, ReadInt64(prop.Value, "cacheCreationEphemeral1hInputTokens"));
                        }

                        long csOut = Math.Max(0, ReadInt64(prop.Value, "outputTokens"));
                        long csReas = Math.Max(0, ReadInt64(prop.Value, "thinkingTokens"));
                        if (csReas == 0)
                        {
                            csReas = Math.Max(0, ReadInt64(prop.Value, "reasoningTokens"));
                        }

                        if (csIn + csCr + csCw + csOut > 0)
                        {
                            list.Add(new CollectorIndexCache.CachedClaudeCostModel(
                                normModel,
                                normProvider,
                                csIn,
                                csCr,
                                csCw,
                                csOut,
                                csReas));
                        }
                    }

                    if (list.Count > 0)
                    {
                        costStateModels = list.ToArray();
                    }
                }

                return;
            }

            if (!string.Equals(rootType, "assistant", StringComparison.Ordinal))
            {
                return;
            }

            if (!root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            string rawModel = TryGetNonEmptyString(msg, "model") ?? string.Empty;
            if (string.Equals(rawModel, "<synthetic>", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!msg.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            string responseId = TryGetNonEmptyString(msg, "id") ?? string.Empty;
            string requestId = TryGetNonEmptyString(root, "requestId") ?? string.Empty;
            string uuid = TryGetNonEmptyString(root, "uuid") ?? string.Empty;

            string dedupKey = !string.IsNullOrEmpty(responseId)
                ? responseId
                : (!string.IsNullOrEmpty(requestId) ? "req:" + requestId : "uuid:" + uuid);
            if (string.Equals(dedupKey, "uuid:", StringComparison.Ordinal))
            {
                dedupKey = "row:" + messageOrder.Count.ToString(CultureInfo.InvariantCulture);
            }

            var (resolvedProvider, splitModelName, explicitCtxWin) = ModelPricingService.SplitProviderAndModel(
                string.IsNullOrEmpty(rawModel) ? DefaultModelName : rawModel);
            string model = CollectorIndexCache.InternString(
                ModelPricingService.NormalizeModelName(ToolSource.ClaudeCode, splitModelName));
            string provider = CollectorIndexCache.InternString(resolvedProvider);

            long ctxWin = explicitCtxWin > 0
                ? explicitCtxWin
                : ModelPricingService.GetDefaultContextWindow(model, provider);
            if (ctxWin > contextWindowTokens)
            {
                contextWindowTokens = ctxWin;
            }

            // Anthropic Messages API 口径：input_tokens 不含 cache_read_input_tokens 与 cache_creation_input_tokens
            long uncachedIn = Math.Max(0, ReadInt64(usage, "input_tokens"));
            long cacheRead = Math.Max(0, ReadInt64(usage, "cache_read_input_tokens"));
            long cacheWrite = Math.Max(0, ReadInt64(usage, "cache_creation_input_tokens"));
            if (cacheWrite == 0 &&
                usage.TryGetProperty("cache_creation", out var ccObj) &&
                ccObj.ValueKind == JsonValueKind.Object)
            {
                cacheWrite = Math.Max(0, ReadInt64(ccObj, "ephemeral_5m_input_tokens"))
                           + Math.Max(0, ReadInt64(ccObj, "ephemeral_1h_input_tokens"));
            }

            long output = Math.Max(0, ReadInt64(usage, "output_tokens"));
            long reasoning = ReadThinkingTokens(usage);

            DateTimeOffset ts = fallbackTime;
            if (TryGetString(root, "timestamp", out var tsStr) &&
                DateTimeOffset.TryParse(
                    tsStr,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var parsedTs))
            {
                ts = parsedTs.ToLocalTime();
            }

            long unixMs = ts.ToUnixTimeMilliseconds();
            if (unixMs > lastActivityUnixMs)
            {
                lastActivityUnixMs = unixMs;
            }

            bool isSidechain = fileIsSubagent || ReadBool(root, "isSidechain");

            if (!messagesByKey.TryGetValue(dedupKey, out var acc))
            {
                acc = new AssistantMessageAcc
                {
                    ResponseId = responseId,
                    RequestId = requestId,
                    Model = model,
                    Provider = provider,
                    IsSidechain = isSidechain,
                    UnixMs = unixMs
                };
                messagesByKey[dedupKey] = acc;
                messageOrder.Add(dedupKey);
            }

            // 多块流式写入按最大值合并，保证拿到该 message.id 的最终完整 usage 且绝不双算
            if (uncachedIn > acc.UncachedIn) acc.UncachedIn = uncachedIn;
            if (cacheRead > acc.CacheRead) acc.CacheRead = cacheRead;
            if (cacheWrite > acc.CacheWrite) acc.CacheWrite = cacheWrite;
            if (output > acc.Out) acc.Out = output;
            if (reasoning > acc.Reasoning) acc.Reasoning = reasoning;
            if (unixMs > acc.UnixMs) acc.UnixMs = unixMs;
            if (!string.IsNullOrEmpty(model) && !string.Equals(model, DefaultModelName, StringComparison.Ordinal))
            {
                acc.Model = model;
                if (!string.IsNullOrEmpty(provider))
                {
                    acc.Provider = provider;
                }
            }

            if (string.IsNullOrEmpty(acc.RequestId) && !string.IsNullOrEmpty(requestId))
            {
                acc.RequestId = requestId;
            }
        }
    }

    private static long ReadThinkingTokens(JsonElement usage)
    {
        if (usage.TryGetProperty("output_tokens_details", out var details) &&
            details.ValueKind == JsonValueKind.Object)
        {
            long t = ReadInt64(details, "thinking_tokens");
            if (t > 0) return t;
            t = ReadInt64(details, "reasoning_tokens");
            if (t > 0) return t;
        }

        long direct = ReadInt64(usage, "thinking_tokens");
        if (direct > 0) return direct;

        return Math.Max(0, ReadInt64(usage, "reasoning_tokens"));
    }

    private static string? ExtractUserMessageText(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!msg.TryGetProperty("content", out var content))
        {
            return null;
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString();
        }

        if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in content.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    TryGetString(item, "type", out var t) &&
                    string.Equals(t, "text", StringComparison.Ordinal) &&
                    TryGetNonEmptyString(item, "text") is { } text)
                {
                    if (!text.StartsWith("<system-reminder>", StringComparison.OrdinalIgnoreCase) &&
                        !text.StartsWith("<local-command", StringComparison.OrdinalIgnoreCase) &&
                        !text.StartsWith("<command-name>", StringComparison.OrdinalIgnoreCase))
                    {
                        return text;
                    }
                }
            }
        }

        return null;
    }

    private static string CleanSessionTitle(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string s = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (s.Contains("  ", StringComparison.Ordinal))
        {
            s = s.Replace("  ", " ", StringComparison.Ordinal);
        }

        if (s.StartsWith('/') || s.StartsWith('<') || ContainsSensitiveCredential(s))
        {
            return string.Empty;
        }

        const int maxLen = 48;
        if (s.Length > maxLen)
        {
            s = s[..(maxLen - 1)] + "…";
        }

        return s;
    }

    private static bool ContainsSensitiveCredential(string text)
    {
        return text.Contains("sk-", StringComparison.OrdinalIgnoreCase)
            || text.Contains("api key", StringComparison.OrdinalIgnoreCase)
            || text.Contains("api_key", StringComparison.OrdinalIgnoreCase)
            || text.Contains("apikey", StringComparison.OrdinalIgnoreCase)
            || text.Contains("bearer ", StringComparison.OrdinalIgnoreCase)
            || text.Contains("aiza", StringComparison.OrdinalIgnoreCase)
            || text.Contains("ghp_", StringComparison.Ordinal)
            || text.Contains("gho_", StringComparison.Ordinal)
            || text.Contains("xoxb-", StringComparison.OrdinalIgnoreCase)
            || text.Contains("akia", StringComparison.OrdinalIgnoreCase)
            || text.Contains("secret_key", StringComparison.OrdinalIgnoreCase);
    }

    // ==================== 辅助元数据：sessions/*.json & history.jsonl ====================

    private void RefreshActiveSessionsMetadata()
    {
        if (string.IsNullOrWhiteSpace(_sessionsDir) || !Directory.Exists(_sessionsDir))
        {
            _activeSessionHints.Clear();
            return;
        }

        try
        {
            var map = new Dictionary<string, SessionHint>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(_sessionsDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var doc = JsonDocument.Parse(fs);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    string? sid = TryGetNonEmptyString(root, "sessionId");
                    if (string.IsNullOrEmpty(sid))
                    {
                        continue;
                    }

                    string ws = CollectorIndexCache.NormalizeWorkspacePath(TryGetNonEmptyString(root, "cwd"));
                    string name = CleanSessionTitle(TryGetNonEmptyString(root, "name") ?? string.Empty);
                    map[sid] = new SessionHint(ws, name);
                }
                catch
                {
                    // 单个会话状态文件正在写入时安全忽略
                }
            }

            _activeSessionHints = map;
        }
        catch
        {
            // 忽略目录枚举异常
        }
    }

    private void RefreshHistoryMetadata()
    {
        if (string.IsNullOrWhiteSpace(_historyPath) || !File.Exists(_historyPath))
        {
            return;
        }

        FileStamp stamp;
        try
        {
            var info = new FileInfo(_historyPath);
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

        if (stamp == _historyStamp && _historyHints.Count > 0)
        {
            return;
        }

        try
        {
            var map = new Dictionary<string, SessionHint>(StringComparer.OrdinalIgnoreCase);
            using var fs = new FileStream(_historyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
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
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    string? sid = TryGetNonEmptyString(root, "sessionId");
                    if (string.IsNullOrEmpty(sid))
                    {
                        continue;
                    }

                    string ws = CollectorIndexCache.NormalizeWorkspacePath(TryGetNonEmptyString(root, "project"));
                    string display = CleanSessionTitle(TryGetNonEmptyString(root, "display") ?? string.Empty);

                    if (!map.TryGetValue(sid, out var prev))
                    {
                        map[sid] = new SessionHint(ws, display);
                    }
                    else
                    {
                        string nextWs = !string.IsNullOrEmpty(prev.WorkspacePath) ? prev.WorkspacePath : ws;
                        string nextTitle = !string.IsNullOrEmpty(prev.Title) ? prev.Title : display;
                        if (nextWs != prev.WorkspacePath || nextTitle != prev.Title)
                        {
                            map[sid] = new SessionHint(nextWs, nextTitle);
                        }
                    }
                }
                catch (JsonException)
                {
                    // 跳过残缺历史行
                }
            }

            _historyHints = map;
            _historyStamp = stamp;
        }
        catch
        {
            // history.jsonl 读取失败不影响主采集流程
        }
    }

    // ==================== 源 C：~/.claude/stats-cache.json 历史回退 ====================

    private void RefreshStatsCache(List<string> warnings, CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(_statsCachePath);
            if (!info.Exists)
            {
                _statsCacheEntries.Clear();
                _statsCacheStamp = default;
                return;
            }

            var stamp = new FileStamp(info.Length, info.LastWriteTimeUtc.Ticks);
            if (stamp == _statsCacheStamp && _statsCacheEntries.Count > 0)
            {
                return;
            }

            using var fs = new FileStream(_statsCachePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            // 1) 读取每日活跃消息数，供合理估算每日 Calls
            var dailyCallsHint = new Dictionary<string, int>(StringComparer.Ordinal);
            if (root.TryGetProperty("dailyActivity", out var actArr) && actArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in actArr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string? d = TryGetNonEmptyString(item, "date");
                    if (string.IsNullOrEmpty(d)) continue;
                    long msgCnt = ReadInt64(item, "messageCount");
                    long sessCnt = ReadInt64(item, "sessionCount");
                    int estCalls = msgCnt > 0
                        ? (int)Math.Clamp(Math.Max(1, msgCnt / 2), 1, int.MaxValue)
                        : (int)Math.Clamp(Math.Max(1, sessCnt), 1, int.MaxValue);
                    dailyCallsHint[d] = estCalls;
                }
            }

            // 2) 读取每个模型在各自然日的权重（dailyModelTokens）
            var modelDayWeights = new Dictionary<string, List<(string DateKey, DateOnly Date, long Weight)>>(StringComparer.OrdinalIgnoreCase);
            var dayTotalWeight = new Dictionary<string, long>(StringComparer.Ordinal);
            if (root.TryGetProperty("dailyModelTokens", out var dmtArr) && dmtArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var dayItem in dmtArr.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (dayItem.ValueKind != JsonValueKind.Object) continue;
                    string? dateKey = TryGetNonEmptyString(dayItem, "date");
                    if (string.IsNullOrEmpty(dateKey) ||
                        !DateOnly.TryParseExact(dateKey, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    {
                        continue;
                    }

                    if (!dayItem.TryGetProperty("tokensByModel", out var tbm) || tbm.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    foreach (var mProp in tbm.EnumerateObject())
                    {
                        long w = 0;
                        if (mProp.Value.ValueKind == JsonValueKind.Number && mProp.Value.TryGetInt64(out long iv))
                        {
                            w = Math.Max(0, iv);
                        }

                        if (w <= 0) continue;
                        if (!modelDayWeights.TryGetValue(mProp.Name, out var list))
                        {
                            list = new List<(string, DateOnly, long)>();
                            modelDayWeights[mProp.Name] = list;
                        }

                        list.Add((dateKey, date, w));
                        dayTotalWeight[dateKey] = dayTotalWeight.TryGetValue(dateKey, out long prevDayW) ? prevDayW + w : w;
                    }
                }
            }

            // 3) 按 modelUsage 守恒拆分至各历史日期（整数守恒，总和 100% 精准对齐）
            var parsedEntries = new List<StatsCacheDayEntry>();
            var handledModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (root.TryGetProperty("modelUsage", out var muObj) && muObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var mProp in muObj.EnumerateObject())
                {
                    if (mProp.Value.ValueKind != JsonValueKind.Object) continue;
                    handledModels.Add(mProp.Name);

                    long totIn = Math.Max(0, ReadInt64(mProp.Value, "inputTokens"));
                    long totOut = Math.Max(0, ReadInt64(mProp.Value, "outputTokens"));
                    long totCr = Math.Max(0, ReadInt64(mProp.Value, "cacheReadInputTokens"));
                    long totCw = Math.Max(0, ReadInt64(mProp.Value, "cacheCreationInputTokens"));
                    if (totIn + totOut + totCr + totCw <= 0)
                    {
                        continue;
                    }

                    var (provider, splitModel, _) = ModelPricingService.SplitProviderAndModel(mProp.Name);
                    string normModel = CollectorIndexCache.InternString(
                        ModelPricingService.NormalizeModelName(ToolSource.ClaudeCode, splitModel));
                    string normProvider = CollectorIndexCache.InternString(provider);

                    if (modelDayWeights.TryGetValue(mProp.Name, out var days) && days.Count > 0)
                    {
                        long weightSum = 0;
                        for (int i = 0; i < days.Count; i++) weightSum += days[i].Weight;
                        if (weightSum <= 0) continue;

                        long remIn = totIn;
                        long remOut = totOut;
                        long remCr = totCr;
                        long remCw = totCw;

                        for (int i = 0; i < days.Count; i++)
                        {
                            var (dateKey, date, w) = days[i];
                            bool isLast = i == days.Count - 1;
                            double ratio = (double)w / weightSum;

                            long dIn = isLast ? remIn : Math.Min(remIn, (long)Math.Round(totIn * ratio));
                            long dOut = isLast ? remOut : Math.Min(remOut, (long)Math.Round(totOut * ratio));
                            long dCr = isLast ? remCr : Math.Min(remCr, (long)Math.Round(totCr * ratio));
                            long dCw = isLast ? remCw : Math.Min(remCw, (long)Math.Round(totCw * ratio));

                            remIn -= dIn;
                            remOut -= dOut;
                            remCr -= dCr;
                            remCw -= dCw;

                            if (dIn + dOut + dCr + dCw <= 0) continue;

                            int calls = 1;
                            if (dailyCallsHint.TryGetValue(dateKey, out int dayCalls) && dayTotalWeight.TryGetValue(dateKey, out long dayW) && dayW > 0)
                            {
                                calls = Math.Max(1, (int)Math.Round(dayCalls * ((double)w / dayW)));
                            }

                            var localNoon = new DateTimeOffset(new DateTime(date.Year, date.Month, date.Day, 12, 0, 0, DateTimeKind.Local));
                            parsedEntries.Add(new StatsCacheDayEntry(
                                CollectorIndexCache.InternString(dateKey),
                                localNoon,
                                normModel,
                                normProvider,
                                dIn,
                                dCr,
                                dCw,
                                dOut,
                                calls));
                        }
                    }
                    else if (TryGetNonEmptyString(root, "lastComputedDate") is { } lcd &&
                             DateOnly.TryParseExact(lcd, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var lcdDate))
                    {
                        var localNoon = new DateTimeOffset(new DateTime(lcdDate.Year, lcdDate.Month, lcdDate.Day, 12, 0, 0, DateTimeKind.Local));
                        parsedEntries.Add(new StatsCacheDayEntry(
                            CollectorIndexCache.InternString(lcd),
                            localNoon,
                            normModel,
                            normProvider,
                            totIn,
                            totCr,
                            totCw,
                            totOut,
                            1));
                    }
                }
            }

            // 如果某些模型仅出现在 dailyModelTokens 而未出现在 modelUsage，也安全保留为输入消耗
            foreach (var kv in modelDayWeights)
            {
                if (handledModels.Contains(kv.Key)) continue;
                var (provider, splitModel, _) = ModelPricingService.SplitProviderAndModel(kv.Key);
                string normModel = CollectorIndexCache.InternString(
                    ModelPricingService.NormalizeModelName(ToolSource.ClaudeCode, splitModel));
                string normProvider = CollectorIndexCache.InternString(provider);

                foreach (var (dateKey, date, w) in kv.Value)
                {
                    if (w <= 0) continue;
                    var localNoon = new DateTimeOffset(new DateTime(date.Year, date.Month, date.Day, 12, 0, 0, DateTimeKind.Local));
                    parsedEntries.Add(new StatsCacheDayEntry(
                        CollectorIndexCache.InternString(dateKey),
                        localNoon,
                        normModel,
                        normProvider,
                        w,
                        0,
                        0,
                        0,
                        1));
                }
            }

            _statsCacheEntries = parsedEntries;
            _statsCacheStamp = stamp;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            warnings.Add($"读取 Claude Code stats-cache.json 失败: {ex.Message}");
        }
    }

    // ==================== 公共辅助方法 ====================

    private static bool IsSubagentPath(string filePath)
    {
        return filePath.Contains($"{Path.DirectorySeparatorChar}subagents{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            || filePath.Contains("/subagents/", StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractSessionIdFromPath(string filePath)
    {
        try
        {
            if (IsSubagentPath(filePath))
            {
                // <project>/<sessionId>/subagents/agent-xxx.jsonl -> 取 <sessionId>
                string? subDir = Path.GetDirectoryName(filePath);
                string? sessDir = subDir is not null ? Path.GetDirectoryName(subDir) : null;
                string parentName = Path.GetFileName(sessDir ?? string.Empty);
                if (!string.IsNullOrWhiteSpace(parentName))
                {
                    return parentName;
                }
            }

            string stem = Path.GetFileNameWithoutExtension(filePath);
            return string.IsNullOrWhiteSpace(stem) ? filePath : stem;
        }
        catch
        {
            return filePath;
        }
    }

    private static MergedSessionBuilder GetOrCreateSessionBuilder(
        Dictionary<string, MergedSessionBuilder> map,
        string sessionId)
    {
        if (!map.TryGetValue(sessionId, out var builder))
        {
            builder = new MergedSessionBuilder(sessionId);
            map[sessionId] = builder;
        }

        return builder;
    }

    private static void AddToBucketMap(
        Dictionary<BucketKey, BucketAcc> map,
        BucketKey key,
        int calls,
        long uncachedIn,
        long cacheRead,
        long cacheWrite,
        long output,
        long reasoning,
        long unixMs)
    {
        if (!map.TryGetValue(key, out var acc))
        {
            acc = new BucketAcc();
            map[key] = acc;
        }

        acc.Calls += calls;
        acc.UncachedInput += Math.Max(0, uncachedIn);
        acc.CacheRead += Math.Max(0, cacheRead);
        acc.CacheWrite += Math.Max(0, cacheWrite);
        acc.Output += Math.Max(0, output);
        acc.Reasoning += Math.Max(0, reasoning);
        if (unixMs > acc.LastEventUnixMs)
        {
            acc.LastEventUnixMs = unixMs;
        }
    }

    private static void AddTokenTotals(
        Dictionary<string, TokenTotals> map,
        string model,
        long uncachedIn,
        long cacheRead,
        long cacheWrite,
        long output,
        long reasoning)
    {
        map.TryGetValue(model, out var prev);
        map[model] = new TokenTotals(
            prev.UncachedIn + uncachedIn,
            prev.CacheRead + cacheRead,
            prev.CacheWrite + cacheWrite,
            prev.Out + output,
            prev.Reasoning + reasoning);
    }

    private static CollectorIndexCache.CompactBucket[] ToCompactBuckets(Dictionary<BucketKey, BucketAcc> map)
    {
        var arr = new CollectorIndexCache.CompactBucket[map.Count];
        int idx = 0;
        foreach (var kv in map)
        {
            var v = kv.Value;
            arr[idx++] = new CollectorIndexCache.CompactBucket(
                kv.Key.DateYmd,
                kv.Key.Hour,
                kv.Key.Model,
                kv.Key.Provider,
                v.Calls,
                v.UncachedInput,
                v.CacheRead,
                v.CacheWrite,
                v.Output,
                v.Reasoning,
                v.LastEventUnixMs);
        }

        return arr;
    }

    private static void EnsureLineCapacity(ref byte[] lineBuffer, int required, int maxBytes)
    {
        if (required <= lineBuffer.Length)
        {
            return;
        }

        int target = Math.Min(maxBytes, Math.Max(required, lineBuffer.Length * 2));
        Array.Resize(ref lineBuffer, target);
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

    private static bool ReadBool(JsonElement obj, string name)
    {
        return obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.True;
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

    private static string? TryGetNonEmptyString(JsonElement obj, string name)
    {
        if (TryGetString(obj, name, out var s))
        {
            string trimmed = s.Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                return trimmed;
            }
        }

        return null;
    }

    // ==================== 内部数据结构 ====================

    private readonly record struct FileStamp(long Length, long LastWriteTicksUtc);
    private readonly record struct SessionHint(string WorkspacePath, string Title);
    private readonly record struct TokenTotals(long UncachedIn, long CacheRead, long CacheWrite, long Out, long Reasoning);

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
        public long UncachedInput;
        public long CacheRead;
        public long CacheWrite;
        public long Output;
        public long Reasoning;
        public long LastEventUnixMs;
    }

    private sealed class MagpieSessionAcc
    {
        public string PrimaryModel = string.Empty;
        public long LastContextTokens;
        public long ContextWindowTokens;
        public long LastActivityUnixMs;
        public Dictionary<BucketKey, BucketAcc> Buckets { get; } = new();
    }

    private sealed class AssistantMessageAcc
    {
        public string ResponseId = string.Empty;
        public string RequestId = string.Empty;
        public string Model = DefaultModelName;
        public string Provider = string.Empty;
        public bool IsSidechain;
        public long UncachedIn;
        public long CacheRead;
        public long CacheWrite;
        public long Out;
        public long Reasoning;
        public long UnixMs;
    }

    private sealed record CachedProjectFile(
        FileStamp Stamp,
        string SessionId,
        bool IsSubagent,
        string WorkspacePath,
        string Title,
        long LastContextTokens,
        long ContextWindowTokens,
        long LastActivityUnixMs,
        int ZeroUsageAssistantCount,
        CollectorIndexCache.CachedClaudeMessage[] Messages,
        CollectorIndexCache.CachedClaudeCostModel[] CostStateModels);

    private sealed class CachedClaudeCostModelAggregate
    {
        public CollectorIndexCache.CachedClaudeCostModel[] Models { get; }
        public long TotalIn { get; }
        public long TotalCr { get; }
        public long TotalCw { get; }
        public long TotalOut { get; }
        public long TotalReas { get; }

        public CachedClaudeCostModelAggregate(CollectorIndexCache.CachedClaudeCostModel[] models)
        {
            Models = models;
            long i = 0, cr = 0, cw = 0, o = 0, r = 0;
            for (int idx = 0; idx < models.Length; idx++)
            {
                i += models[idx].UncachedIn;
                cr += models[idx].CacheRead;
                cw += models[idx].CacheWrite;
                o += models[idx].Out;
                r += models[idx].Reasoning;
            }

            TotalIn = i;
            TotalCr = cr;
            TotalCw = cw;
            TotalOut = o;
            TotalReas = r;
        }
    }

    private sealed record StatsCacheDayEntry(
        string DateKey,
        DateTimeOffset LocalNoon,
        string ModelName,
        string Provider,
        long UncachedInput,
        long CacheRead,
        long CacheWrite,
        long Output,
        int Calls);

    private sealed class MergedSessionBuilder
    {
        public string SessionId { get; }
        public bool HasMagpieRecords;
        public string WorkspacePath = string.Empty;
        public string Title = string.Empty;
        public string PrimaryModel = string.Empty;
        public long JsonlMainLastContextTokens;
        public long MagpieLastContextTokens;
        public long ContextWindowTokens;
        public long LastActivityUnixMs;
        public Dictionary<BucketKey, BucketAcc> Buckets { get; } = new();

        public MergedSessionBuilder(string sessionId)
        {
            SessionId = sessionId;
        }

        public void AddBucket(BucketKey key, BucketAcc v)
        {
            AddToBucketMap(Buckets, key, v.Calls, v.UncachedInput, v.CacheRead, v.CacheWrite, v.Output, v.Reasoning, v.LastEventUnixMs);
            if (v.LastEventUnixMs > LastActivityUnixMs)
            {
                LastActivityUnixMs = v.LastEventUnixMs;
            }
        }

        public CollectorSessionData? Build()
        {
            if (Buckets.Count == 0)
            {
                return null;
            }

            var compact = ToCompactBuckets(Buckets);
            string dominantModel = ResolveDominantModel(compact, PrimaryModel);
            long lastCtx = JsonlMainLastContextTokens > 0 ? JsonlMainLastContextTokens : MagpieLastContextTokens;
            long ctxWin = ContextWindowTokens > 0
                ? ContextWindowTokens
                : ModelPricingService.GetDefaultContextWindow(dominantModel);

            string title = CleanSessionTitle(Title);
            if (string.IsNullOrWhiteSpace(title))
            {
                string proj = CollectorIndexCache.ExtractProjectName(WorkspacePath);
                if (!string.IsNullOrWhiteSpace(proj))
                {
                    title = $"Claude Code · {proj}";
                }
                else
                {
                    string shortId = SessionId.Length > 8 ? SessionId[..8] : SessionId;
                    title = $"Claude Code 会话 {shortId}";
                }
            }

            var meta = new CollectorIndexCache.CachedSessionMeta(
                SessionId: SessionId,
                Title: title,
                WorkspacePath: WorkspacePath,
                PrimaryModel: dominantModel,
                LastContextTokens: lastCtx,
                ContextWindowTokens: ctxWin,
                LastActivityUnixMs: LastActivityUnixMs);

            return new CollectorSessionData(ToolSource.ClaudeCode, meta, compact);
        }

        private static string ResolveDominantModel(CollectorIndexCache.CompactBucket[] buckets, string fallback)
        {
            var totals = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < buckets.Length; i++)
            {
                long t = buckets[i].UncachedIn + buckets[i].CacheRead + buckets[i].CacheWrite + buckets[i].Out;
                if (t <= 0 || string.IsNullOrWhiteSpace(buckets[i].Model))
                {
                    continue;
                }

                totals[buckets[i].Model] = totals.TryGetValue(buckets[i].Model, out long prev) ? prev + t : t;
            }

            string best = string.IsNullOrWhiteSpace(fallback) ? DefaultModelName : fallback;
            long bestVal = -1;
            foreach (var kv in totals)
            {
                if (kv.Value > bestVal)
                {
                    bestVal = kv.Value;
                    best = kv.Key;
                }
            }

            return best;
        }
    }
}
