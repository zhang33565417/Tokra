#nullable enable

using System;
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
/// Collects DSH token usage by combining Magpie's per-call usage.jsonl (agent == "dsh")
/// with DSH's cost-meter ledger.json, applying strict anti-double-counting so virtual
/// Magpie router entries (magpie:* / magpie-responses:*) in ledger.json are replaced by
/// Magpie's real served model breakdown on any local date covered by usage.jsonl.
/// Streams Magpie logs via a fixed 64 KB buffer and aggregates into compact daily buckets.
/// </summary>
public sealed class DshMagpieCollector
{
    private const int ReadBufferSize = 65536;
    private const int InitialLineBufferSize = 8192;
    private const int MaxLineBufferBytes = 512 * 1024;

    private readonly string _dshLedgerPath;
    private readonly string _magpieUsagePath;
    private readonly CollectorIndexCache? _indexCache;
    private readonly object _sync = new();

    // Incremental state for Magpie usage.jsonl
    private long _magpieOffset;
    private string? _magpieBoundary;
    private long _magpieLastWriteTicksUtc;
    private long _magpieTotalCalls;
    private readonly Dictionary<MagpieBucketKey, MagpieBucketAcc> _magpieBuckets = new();
    private readonly HashSet<string> _magpieDshDates = new(StringComparer.Ordinal);
    private bool _magpieStateDirty;

    // File-stamp cache for DSH ledger.json
    private long _ledgerLength = -1;
    private long _ledgerLastWriteTicksUtc = -1;
    private List<LedgerDayEntry> _ledgerEntries = new();

    public bool LastRunHadHeavyParse { get; private set; }

    public DshMagpieCollector(string dshLedgerPath, string magpieUsagePath, CollectorIndexCache? indexCache = null)
    {
        _dshLedgerPath = dshLedgerPath ?? string.Empty;
        _magpieUsagePath = magpieUsagePath ?? string.Empty;
        _indexCache = indexCache;

        if (_indexCache is not null && !string.IsNullOrWhiteSpace(_magpieUsagePath))
        {
            var data = _indexCache.Load();
            if (data.MagpieState is { } cached &&
                string.Equals(cached.FilePath, _magpieUsagePath, StringComparison.OrdinalIgnoreCase) &&
                cached.Offset >= 0)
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
                        string model = CollectorIndexCache.InternString(
                            ModelPricingService.NormalizeModelName(ToolSource.Dsh, b.Model));
                        string provider = CollectorIndexCache.InternString(b.Provider ?? "magpie");
                        var key = new MagpieBucketKey(b.DateYmd, b.Hour, model, provider);
                        if (!_magpieBuckets.TryGetValue(key, out var acc))
                        {
                            acc = new MagpieBucketAcc();
                            _magpieBuckets[key] = acc;
                        }

                        acc.Calls += Math.Max(1, b.Calls);
                        acc.UncachedInput += Math.Max(0, b.UncachedIn);
                        acc.CacheRead += Math.Max(0, b.CacheRead);
                        acc.CacheWrite += Math.Max(0, b.CacheWrite);
                        acc.Output += Math.Max(0, b.Out);
                        acc.Reasoning += Math.Max(0, b.Reasoning);
                        if (b.LastEventUnixMs > acc.LastEventUnixMs)
                        {
                            acc.LastEventUnixMs = b.LastEventUnixMs;
                        }
                    }
                }

                if (cached.DshDates is not null)
                {
                    for (int i = 0; i < cached.DshDates.Length; i++)
                    {
                        if (!string.IsNullOrWhiteSpace(cached.DshDates[i]))
                        {
                            _magpieDshDates.Add(CollectorIndexCache.InternString(cached.DshDates[i]));
                        }
                    }
                }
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
            bool hasMagpie = !string.IsNullOrWhiteSpace(_magpieUsagePath) && File.Exists(_magpieUsagePath);
            bool hasLedger = !string.IsNullOrWhiteSpace(_dshLedgerPath) && File.Exists(_dshLedgerPath);

            int filesScanned = (hasMagpie ? 1 : 0) + (hasLedger ? 1 : 0);
            string dataPath = $"{_dshLedgerPath}; {_magpieUsagePath}";

            if (!hasMagpie && !hasLedger)
            {
                ResetMagpieCache();
                ResetLedgerCache();
                sw.Stop();
                return new CollectorResult(
                    Array.Empty<UsageEvent>(),
                    new SourceDiagnostic(
                        ToolSource.Dsh,
                        dataPath,
                        FilesScanned: 0,
                        EventsLoaded: 0,
                        ElapsedMs: sw.ElapsedMilliseconds,
                        Available: false,
                        Note: "未找到 dsh ledger.json 或 Magpie usage.jsonl"),
                    warnings);
            }

            bool magpieParsed = false;
            bool ledgerParsed = false;

            if (hasMagpie)
            {
                magpieParsed = RefreshMagpieIncremental(warnings, cancellationToken);
            }
            else if (_magpieOffset > 0 || _magpieBuckets.Count > 0)
            {
                ResetMagpieCache();
                _magpieStateDirty = true;
            }

            if (_indexCache is not null && _magpieStateDirty)
            {
                _magpieStateDirty = false;
                if (hasMagpie && _magpieOffset > 0)
                {
                    var persistBuckets = new CollectorIndexCache.CompactBucket[_magpieBuckets.Count];
                    int bIdx = 0;
                    foreach (var kv in _magpieBuckets)
                    {
                        var v = kv.Value;
                        persistBuckets[bIdx++] = new CollectorIndexCache.CompactBucket(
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

                    var datesArr = new string[_magpieDshDates.Count];
                    _magpieDshDates.CopyTo(datesArr);
                    _indexCache.UpdateMagpie(
                        new CollectorIndexCache.CachedMagpieState(
                            _magpieUsagePath,
                            _magpieOffset,
                            _magpieLastWriteTicksUtc,
                            _magpieTotalCalls,
                            persistBuckets,
                            datesArr, _magpieBoundary),
                        deferPersist: true);
                }
                else
                {
                    _indexCache.UpdateMagpie(null, deferPersist: true);
                }
            }

            if (hasLedger)
            {
                ledgerParsed = RefreshLedgerCached(warnings, cancellationToken);
            }
            else
            {
                ResetLedgerCache();
            }

            LastRunHadHeavyParse = magpieParsed || ledgerParsed;

            var merged = new List<UsageEvent>(_magpieBuckets.Count + _ledgerEntries.Count);
            foreach (var kv in _magpieBuckets)
            {
                var b = kv.Value;
                DateTimeOffset? lastTs = b.LastEventUnixMs > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds(b.LastEventUnixMs).ToLocalTime()
                    : null;
                merged.Add(new UsageEvent(
                    Tool: ToolSource.Dsh,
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

            int skippedProxied = 0;
            int keptLedger = 0;
            long keptLedgerCalls = 0;

            foreach (var entry in _ledgerEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Anti-double-count rule: skip magpie:* and magpie-responses:* entries on dates
                // where Magpie usage.jsonl already provides real served-model call records for dsh.
                if (entry.IsMagpieProxied && _magpieDshDates.Contains(entry.DateKey))
                {
                    skippedProxied++;
                    continue;
                }

                if (entry.UncachedInput + entry.CacheRead + entry.CacheWrite + entry.Output <= 0)
                {
                    continue;
                }

                keptLedger++;
                keptLedgerCalls += entry.Calls;
                merged.Add(new UsageEvent(
                    Tool: ToolSource.Dsh,
                    Timestamp: entry.LocalNoon,
                    ModelName: entry.ModelName,
                    Provider: entry.Provider,
                    UncachedInputTokens: entry.UncachedInput,
                    CacheReadTokens: entry.CacheRead,
                    CacheWriteTokens: entry.CacheWrite,
                    OutputTokens: entry.Output,
                    ReasoningTokens: entry.Reasoning,
                    CallCount: entry.Calls,
                    SourceTag: "ledger",
                    HasHourPrecision: false,
                    LastEventTimestamp: null));
            }

            long totalCalls = _magpieTotalCalls + keptLedgerCalls;
            sw.Stop();
            var note = $"Magpie 明细 {_magpieTotalCalls} 条 ({_magpieDshDates.Count} 天)，Ledger 保留 {keptLedger} 条，反双算跳过 {skippedProxied} 条";

            return new CollectorResult(
                merged,
                new SourceDiagnostic(
                    ToolSource.Dsh,
                    dataPath,
                    FilesScanned: filesScanned,
                    EventsLoaded: (int)Math.Min(totalCalls, int.MaxValue),
                    ElapsedMs: sw.ElapsedMilliseconds,
                    Available: true,
                    Note: note),
                warnings);
        }
    }

    private void ResetMagpieCache()
    {
        _magpieOffset = 0;
        _magpieBoundary = null;
        _magpieLastWriteTicksUtc = 0;
        _magpieTotalCalls = 0;
        _magpieBuckets.Clear();
        _magpieDshDates.Clear();
    }

    private void ResetLedgerCache()
    {
        _ledgerLength = -1;
        _ledgerLastWriteTicksUtc = -1;
        _ledgerEntries.Clear();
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
                        if (!skipRestOfLine && lineLen + nlRel <= MaxLineBufferBytes)
                        {
                            EnsureLineCapacity(ref lineBuffer, lineLen + nlRel);
                            Buffer.BlockCopy(readBuffer, chunkStart, lineBuffer, lineLen, nlRel);
                            lineLen += nlRel;
                            TryProcessCompleteMagpieLine(lineBuffer, 0, lineLen, currentTicks, isFirstLineOfFile: consumedOffset == 0, isTrailingNoNewline: false);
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
                            if (lineLen + partLen > MaxLineBufferBytes)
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

                chunkBaseOffset += bytesRead;
            }

            // Handle trailing line without newline (common in unit tests or final flushed entry).
            // Only advance consumedOffset if the trailing line parses as a complete JSON object.
            if (!skipRestOfLine && lineLen > 0)
            {
                if (TryProcessCompleteMagpieLine(lineBuffer, 0, lineLen, currentTicks, isFirstLineOfFile: consumedOffset == 0, isTrailingNoNewline: true))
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
            warnings.Add($"读取 Magpie usage.jsonl 失败: {ex.Message}");
            return false;
        }
    }

    private static void EnsureLineCapacity(ref byte[] lineBuffer, int required)
    {
        if (required <= lineBuffer.Length)
        {
            return;
        }

        int target = Math.Min(MaxLineBufferBytes, Math.Max(required, lineBuffer.Length * 2));
        Array.Resize(ref lineBuffer, target);
    }

    private static bool ContainsDshAsciiIgnoreCase(ReadOnlySpan<byte> span)
    {
        int len = span.Length;
        for (int i = 0; i <= len - 3; i++)
        {
            byte b0 = span[i];
            if ((b0 | 0x20) == (byte)'d' &&
                (span[i + 1] | 0x20) == (byte)'s' &&
                (span[i + 2] | 0x20) == (byte)'h')
            {
                return true;
            }
        }

        return false;
    }

    private bool TryProcessCompleteMagpieLine(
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
        if (!isTrailingNoNewline && !ContainsDshAsciiIgnoreCase(span))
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

            if (!TryGetString(root, "agent", out var agent) ||
                !string.Equals(agent, "dsh", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // In Magpie usage.jsonl, `in` and `cache_read` are separate fields.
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
                ?? "dsh-unknown";
            string model = CollectorIndexCache.InternString(
                ModelPricingService.NormalizeModelName(ToolSource.Dsh, rawModel));

            string provider = CollectorIndexCache.InternString(
                TryGetNonEmptyString(root, "provider") ?? "magpie");

            var localTs = ts.ToLocalTime();
            int dateYmd = localTs.Year * 10000 + localTs.Month * 100 + localTs.Day;
            byte hour = (byte)Math.Clamp(localTs.Hour, 0, 23);
            string dateKey = CollectorIndexCache.DateKeyFromYmd(dateYmd);
            _magpieDshDates.Add(dateKey);

            var key = new MagpieBucketKey(dateYmd, hour, model, provider);
            if (!_magpieBuckets.TryGetValue(key, out var acc))
            {
                acc = new MagpieBucketAcc();
                _magpieBuckets[key] = acc;
            }

            acc.Calls++;
            acc.UncachedInput += uncachedInput;
            acc.CacheRead += cacheRead;
            acc.CacheWrite += cacheWrite;
            acc.Output += output;
            acc.Reasoning += reasoning;
            long unixMs = localTs.ToUnixTimeMilliseconds();
            if (unixMs > acc.LastEventUnixMs)
            {
                acc.LastEventUnixMs = unixMs;
            }
            _magpieTotalCalls++;

            return true;
        }
    }

    private bool RefreshLedgerCached(List<string> warnings, CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(_dshLedgerPath);
            if (!info.Exists)
            {
                ResetLedgerCache();
                return false;
            }

            long length = info.Length;
            long ticks = info.LastWriteTimeUtc.Ticks;

            if (length == _ledgerLength && ticks == _ledgerLastWriteTicksUtc)
            {
                return false;
            }

            using var stream = new FileStream(
                _dshLedgerPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);

            var parsed = new List<LedgerDayEntry>();
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("days", out var daysProp) &&
                daysProp.ValueKind == JsonValueKind.Object)
            {
                foreach (var dayObj in daysProp.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    string dayKey = dayObj.Name;
                    if (!DateOnly.TryParseExact(
                            dayKey,
                            "yyyy-MM-dd",
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.None,
                            out var dayDate))
                    {
                        continue;
                    }

                    if (dayObj.Value.ValueKind != JsonValueKind.Object ||
                        !dayObj.Value.TryGetProperty("byProviderModel", out var bpmProp) ||
                        bpmProp.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var localNoon = new DateTimeOffset(
                        new DateTime(dayDate.Year, dayDate.Month, dayDate.Day, 12, 0, 0, DateTimeKind.Local));

                    foreach (var pmProp in bpmProp.EnumerateObject())
                    {
                        if (pmProp.Value.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        string rawKey = pmProp.Name;
                        bool isMagpieProxied =
                            rawKey.StartsWith("magpie:", StringComparison.OrdinalIgnoreCase) ||
                            rawKey.StartsWith("magpie-", StringComparison.OrdinalIgnoreCase);

                        var (provider, rawModel) = SplitProviderModelKey(rawKey);
                        string model = ModelPricingService.NormalizeModelName(ToolSource.Dsh, rawModel);

                        long input = Math.Max(0, ReadInt64(pmProp.Value, "input"));
                        long cacheRead = Math.Max(0, ReadInt64(pmProp.Value, "cacheRead"));
                        long cacheWrite = Math.Max(0, ReadInt64(pmProp.Value, "cacheWrite"));
                        long output = Math.Max(0, ReadInt64(pmProp.Value, "output"));
                        long reasoning = Math.Max(0, ReadInt64(pmProp.Value, "reasoning"));
                        long rawCalls = ReadInt64(pmProp.Value, "calls");
                        int calls = rawCalls > 0 ? (int)Math.Min(rawCalls, int.MaxValue) : 1;

                        parsed.Add(new LedgerDayEntry(
                            DateKey: CollectorIndexCache.InternString(dayKey),
                            LocalNoon: localNoon,
                            IsMagpieProxied: isMagpieProxied,
                            Provider: CollectorIndexCache.InternString(provider),
                            ModelName: CollectorIndexCache.InternString(model),
                            UncachedInput: input,
                            CacheRead: cacheRead,
                            CacheWrite: cacheWrite,
                            Output: output,
                            Reasoning: reasoning,
                            Calls: calls));
                    }
                }
            }

            _ledgerEntries = parsed;
            _ledgerLength = length;
            _ledgerLastWriteTicksUtc = ticks;
            return length > 256 * 1024;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            warnings.Add($"读取 dsh ledger.json 失败: {ex.Message}");
            return false;
        }
    }

    private static (string Provider, string Model) SplitProviderModelKey(string rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            return ("dsh", "dsh-unknown");
        }

        int colonIdx = rawKey.IndexOf(':');
        if (colonIdx <= 0 || colonIdx >= rawKey.Length - 1)
        {
            return ("dsh", rawKey.Trim());
        }

        string provider = rawKey[..colonIdx].Trim();
        string model = rawKey[(colonIdx + 1)..].Trim();
        return (
            string.IsNullOrEmpty(provider) ? "dsh" : provider,
            string.IsNullOrEmpty(model) ? rawKey.Trim() : model);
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

    private static string? TryGetNonEmptyString(JsonElement obj, string name)
    {
        if (TryGetString(obj, name, out var s))
        {
            var trimmed = s.Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                return trimmed;
            }
        }

        return null;
    }

    private readonly struct MagpieBucketKey : IEquatable<MagpieBucketKey>
    {
        public int DateYmd { get; }
        public byte Hour { get; }
        public string Model { get; }
        public string Provider { get; }

        public MagpieBucketKey(int dateYmd, byte hour, string model, string provider)
        {
            DateYmd = dateYmd;
            Hour = hour;
            Model = model;
            Provider = provider;
        }

        public bool Equals(MagpieBucketKey other) =>
            DateYmd == other.DateYmd &&
            Hour == other.Hour &&
            string.Equals(Model, other.Model, StringComparison.Ordinal) &&
            string.Equals(Provider, other.Provider, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is MagpieBucketKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(DateYmd, Hour, Model, Provider);
    }

    private sealed class MagpieBucketAcc
    {
        public int Calls;
        public long UncachedInput;
        public long CacheRead;
        public long CacheWrite;
        public long Output;
        public long Reasoning;
        public long LastEventUnixMs;
    }

    private sealed record LedgerDayEntry(
        string DateKey,
        DateTimeOffset LocalNoon,
        bool IsMagpieProxied,
        string Provider,
        string ModelName,
        long UncachedInput,
        long CacheRead,
        long CacheWrite,
        long Output,
        long Reasoning,
        int Calls);
}
