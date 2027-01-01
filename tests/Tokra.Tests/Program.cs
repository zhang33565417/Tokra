using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Tokra.Collectors;
using Tokra.Data;
using Tokra.Models;
using Tokra.Services;
using Tokra.Theme;
using Tokra.UI.Views;
using Tokra.UI.Win32;

namespace Tokra.Tests;

internal static partial class Program
{
    private static int _passed;
    private static int _failed;

    public static async Task<int> Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine("========================================");
        Console.WriteLine(" Tokra Unit Test Runner (.NET 8)");
        Console.WriteLine("========================================");

        var tests = new (string Name, Func<Task> Action)[]
        {
            ("1. ProtoWireReader_DirectVarintSubmessageStringAndSkip", TestProtoWireReaderDirectAsync),
            ("2. AntigravityCollector_SqliteProtoAndTimeSlice", TestAntigravityCollectorAsync),
            ("3. CodexCollector_CachedSplitDedupResetAndModelSwitch", TestCodexCollectorAsync),
            ("4. DshMagpieCollector_AntiDoubleCountAndFallback", TestDshMagpieCollectorAsync),
            ("5. TokenAggregatorService_CacheRateRangesAndFormat", TestAggregatorAndFormattingAsync),
            ("6. AppSettingsStore_RoundTripAndCorruptFallback", TestAppSettingsStoreAsync),
            ("7. MemoryOpt_LargeLineSkipAndIndexCache", TestMemoryOptLargeLineAndIndexCacheAsync),
            ("8. Stage2_HourlyBucketsPricingBurnRateAndToolFilter", TestStage2HourlyPricingAndFilterAsync),
            ("9. Stage2_StreaksPeakDayAndTopSavingModel", TestStage2StreaksAndRecordsAsync),
            ("10. Stage5_ProjectsSessionsCrossToolMergeAndContextBloat", TestStage5ProjectsSessionsAndBloatAsync),
            ("11. ModelNormalization_AntigravityGemini4AndDshSgMerge", TestModelNormalizationMergeAsync),
            ("12. HudSettings_RoundTripPinModeCompatibilityAndClamp", TestHudSettingsPersistenceAsync),
            ("13. HudLayoutMath_SnapExpandStripFullscreenOpacityAndTtlColors", TestHudLayoutMathAsync),
            ("14. AuditFixes_MagpieCacheNoFalseHeavyParseAndDshHudActivity", TestAuditMagpieCacheAndDshActivityAsync),
            ("15. AuditFixes_AgyPrimaryContextAndOver30SessionsTracking", TestAuditAgyContextAndSessionsTrackingAsync),
            ("16. BugFix_HudDragCollapseClampAndShortDebounce", TestHudDragCollapseClampAndShortDebounceAsync),
            ("17. ClaudeCode_DomesticModelsStreamingDedupSubagentsAndPricing", TestClaudeCodeDomesticModelsAndSubagentsAsync),
            ("18. ClaudeCode_MagpieAntiDoubleCountAndHotCacheRestart", TestClaudeCodeMagpieAntiDoubleCountAndCacheAsync),
            ("19. ClaudeCode_DirectCostStateBackfillAndStatsCacheFallback", TestClaudeCodeCostStateAndStatsCacheAsync),
            ("20. CodexHealth_TomlInspectorAndBaselineStoreRoundTrip", TestCodexHealthTomlAndStoreAsync),
            ("21. CodexHealth_PassiveReasoningCollapseWindowShrinkAndEffortNoneGuard", TestCodexPassiveHealthAnalyzerAsync),
            ("22. CodexHealth_MicroProbeGeneratorJsonlParserAndVerdictMatrix", TestCodexMicroProbeAndVerdictAsync),
            ("23. CodexHealth_CollectorSkipEmptyImportAndFirstTurnLastUsage", TestCodexCollectorTailSamplesAndFirstTurnAsync),
            ("24. CodexHealth_BaselineLockGuardEffectiveExpiryAndHudPriority", TestCodexBaselineLockExpiryAndUiWidthAsync),
            ("25. CodexHealth_ModelCatalogEffortOverrideStoreCleanupAndPageLayout", TestCodexModelCatalogAndHealthPageAsync),
            ("26. BugFix_DashboardReopenAndThemeSwitchPreservesDefaultFont", TestDashboardReopenPreservesDefaultFontAsync),
            ("27. Codex_CopiesForkAndPartialAppend", TestCopiesAsync),
            ("28. Magpie_OverwriteRotationAndRestart", TestRotationAsync),
            ("29. Health_MissingReasoningAndEstimatedWindow", TestMissingMetricsAsync),
            ("30. Reports_MidnightBudgetComparisonAndSelection", TestPeriodsAsync),
            ("31. Settings_CustomPathsPricesHudAndWarnings", TestOptionsAsync),
            ("32. Reports_CsvAndWorkbook", TestExportAsync),
            ("33. BudgetThresholdsAndProbeHistory", TestAlertsAsync),
            ("34. Header_MinimumWidthAndAllRanges", TestNarrowHeaderAsync),
            ("35. Codex_LargeAppendAndBoundaryRewrite", TestLargeAppendAsync),
            ("36. Shell_DatePresetsCustomCrossYearPersistenceAndConcurrentSelection", TestDatePresetsCustomAndConcurrentSelectionAsync),
            ("37. EdgeCases_MidnightZeroTodayFullCacheSmallCostAndFreePricing", TestMidnightZeroTodaySmallCostAndFreePricingAsync),
            ("38. Projects_SameNameDifferentPathsTrendZeroFillAndUnattributed", TestSameNameProjectsTrendAndUnattributedAsync),
            ("39. BudgetAndHud_ToolFilterIsolationAndSingleNotify", TestBudgetAndHudToolFilterIsolationAsync),
            ("40. SettingsExportAndHealth_CorruptGuardNoCliTrendXlsxAndReopenThemes", TestSettingsExportHealthAndLifecycleAsync),
            ("41. Layout_RealShowPathOverviewFullWidthAndTabRoundTrip", TestRealShowPathOverviewFullWidthAndTabRoundTripAsync),
            ("42. Heatmap_364DaysZeroMiss_RangeTopSavingModel_AndZstAlert", TestHeatmap364DaysRangeTopModelAndZstAlertAsync),
            ("43. SettingsStore_CorruptJsonGuardAndBackupOverwrite", TestSettingsStoreCorruptJsonGuardAndBackupAsync),
            ("44. ModelHealth_ReplayIsolation_ShrinkNoDowngrade_EffortCheck_SlidingWindow", TestModelHealthReplayShrinkEffortAndSlidingWindowAsync),
            ("45. ExportAndSettings_HighDpiScroll_NonCodexFilter_AllTimeXlsx_PrecisionAndCredGuard", TestExportHighDpiAllTimeAndSettingsPrecisionCredGuardAsync),
            ("46. OverviewAndProjects_TinyUsdPrecision_NoInputHitRateGuard_Over100Context", TestTinyUsdNoInputHitRateAndOver100ContextAsync),
            ("47. ShareCard_SevenEmbeddedAnimationsAndTransparentFallbacks", TestShareCardCharactersAsync),
            ("48. ShareCard_DailyLevelBoundariesAndCap", TestShareCardLevelsAsync),
            ("49. ShareCard_IndependentDailyTotalManualPreviewAndMidnight", TestShareCardDailyBindingAsync),
            ("50. GitHubUpdateChecker_NewerStableReleaseAndSilentFailures", TestGitHubUpdateCheckerAsync),
        };

        foreach (var (name, action) in tests)
        {
            try
            {
                // WinForms can install its own SynchronizationContext on a pool thread.
                // Keep subsequent async tests outside that context (no UI message pump here).
                await Task.Run(action).WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
                _passed++;
                Console.WriteLine($"[PASS] {name}");
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine($"[FAIL] {name}");
                Console.WriteLine($"       {ex.GetType().Name}: {ex.Message}");
                if (ex.StackTrace is not null)
                {
                    Console.WriteLine(ex.StackTrace);
                }
            }
        }

        Console.WriteLine("----------------------------------------");
        Console.WriteLine($"Result: {_passed} passed, {_failed} failed, {tests.Length} total");
        return _failed == 0 ? 0 : 1;
    }

    /// <summary>
    /// 直接白盒测试 ProtoWireReader：
    /// 1) 单字节与超大 64-bit Varint；
    /// 2) 多层嵌套 Submessage；
    /// 3) ASCII 与中文 UTF-8 字符串；
    /// 4) 跳过未知 WireType（Varint=0、Fixed64=1、LengthDelimited=2、Fixed32=5）不产生位置漂移；
    /// 5) 截断/畸形载荷安全返回 false 而不抛异常。
    /// </summary>
    private static Task TestProtoWireReaderDirectAsync()
    {
        var nestedInner = ProtoBuilder.Message(
            ProtoBuilder.Varint(1, 0),
            ProtoBuilder.Varint(2, 123_456_789_012L),
            ProtoBuilder.Fixed32(9, 0xCAFEBABEU),
            ProtoBuilder.String(3, "嵌套模型-Gemini Carbon (High)")
        );

        var payload = ProtoBuilder.Message(
            ProtoBuilder.Varint(1, 42),
            ProtoBuilder.Fixed64(90, 0x0102030405060708UL),              // unknown fixed64
            ProtoBuilder.String(2, "resp-wire-测试-01"),
            ProtoBuilder.Fixed32(91, 0xDEADBEEFU),                       // unknown fixed32
            ProtoBuilder.Bytes(92, new byte[] { 0xAA, 0xBB, 0xCC }),     // unknown length-delimited
            ProtoBuilder.Varint(93, 9876543210L),                        // unknown varint
            ProtoBuilder.Bytes(4, nestedInner),                          // nested submessage
            ProtoBuilder.Varint(5, 888888L)                              // trailing varint after skips
        );

        var reader = new ProtoWireReader(payload);
        long field1 = -1;
        string field2 = string.Empty;
        long field5 = -1;
        long nestedZero = -1;
        long nestedLarge = -1;
        string nestedStr = string.Empty;
        int skippedCount = 0;

        while (reader.TryReadTag(out int fn, out int wt))
        {
            switch (fn)
            {
                case 1:
                    AssertEqual(ProtoWireReader.WireTypeVarint, wt, "field 1 wireType");
                    AssertTrue(reader.TryReadInt64(out field1), "read field 1");
                    break;
                case 2:
                    AssertEqual(ProtoWireReader.WireTypeLengthDelimited, wt, "field 2 wireType");
                    AssertTrue(reader.TryReadString(out field2), "read field 2");
                    break;
                case 4:
                    AssertEqual(ProtoWireReader.WireTypeLengthDelimited, wt, "field 4 wireType");
                    AssertTrue(reader.TryReadSubMessage(out var sub), "read submessage");
                    while (sub.TryReadTag(out int sfn, out int swt))
                    {
                        if (sfn == 1 && swt == ProtoWireReader.WireTypeVarint)
                        {
                            AssertTrue(sub.TryReadInt64(out nestedZero), "nested field 1");
                        }
                        else if (sfn == 2 && swt == ProtoWireReader.WireTypeVarint)
                        {
                            AssertTrue(sub.TryReadInt64(out nestedLarge), "nested field 2");
                        }
                        else if (sfn == 3 && swt == ProtoWireReader.WireTypeLengthDelimited)
                        {
                            AssertTrue(sub.TryReadString(out nestedStr), "nested field 3");
                        }
                        else
                        {
                            AssertTrue(sub.SkipField(swt), $"nested skip field {sfn} wt={swt}");
                            skippedCount++;
                        }
                    }
                    break;
                case 5:
                    AssertEqual(ProtoWireReader.WireTypeVarint, wt, "field 5 wireType");
                    AssertTrue(reader.TryReadInt64(out field5), "read field 5");
                    break;
                default:
                    AssertTrue(reader.SkipField(wt), $"skip unknown field {fn} wt={wt}");
                    skippedCount++;
                    break;
            }
        }

        AssertTrue(!reader.HasMore, "reader consumed full buffer");
        AssertEqual(42L, field1, "field 1 value");
        AssertEqual("resp-wire-测试-01", field2, "field 2 UTF-8 string");
        AssertEqual(0L, nestedZero, "nested zero varint");
        AssertEqual(123_456_789_012L, nestedLarge, "nested large 64-bit varint");
        AssertEqual("嵌套模型-Gemini Carbon (High)", nestedStr, "nested UTF-8 string");
        AssertEqual(888888L, field5, "trailing field 5 after skips");
        AssertEqual(5, skippedCount, "skipped unknown fields count (4 outer + 1 nested)");

        // 截断 buffer 不应抛异常
        var truncated = new ProtoWireReader(new byte[] { 0x12, 0x0A, 0x01, 0x02 });
        AssertTrue(truncated.TryReadTag(out int tfn, out int twt), "truncated tag");
        AssertEqual(2, tfn, "truncated fieldNumber");
        AssertEqual(ProtoWireReader.WireTypeLengthDelimited, twt, "truncated wireType");
        AssertTrue(!truncated.TryReadString(out _), "truncated string returns false safely");

        return Task.CompletedTask;
    }

    /// <summary>
    /// 验证 AntigravityCollector：
    /// 1) uncached_input 与 cache_read 分离计数；
    /// 2) reasoning + text output 解析；
    /// 3) 模型展示名优先 field 21 > field 19；
    /// 4) 通过 steps.metadata 时间戳（response_id 与 last_step_index）正确切分 Yesterday vs Today。
    /// </summary>
    private static async Task TestAntigravityCollectorAsync()
    {
        using var dir = new TempDirectory();
        var agyDir = dir.CreateSubDir("antigravity");
        var dbPath = Path.Combine(agyDir, "conv-slice.db");

        var todayNoon = GetLocalNoon(DateTime.Now.Date);
        var yesterdayNoon = GetLocalNoon(DateTime.Now.Date.AddDays(-1));

        // Step 10 (Today, response_id in field 9.7)
        var stepToday1 = ProtoBuilder.Message(
            ProtoBuilder.Bytes(1, ProtoBuilder.Message(ProtoBuilder.Varint(1, todayNoon.ToUnixTimeSeconds()))),
            ProtoBuilder.Bytes(9, ProtoBuilder.Message(ProtoBuilder.String(7, "resp-today-1")))
        );

        // Step 25 (Today + 5min, matched by last_step_index=25)
        var stepToday2 = ProtoBuilder.Message(
            ProtoBuilder.Bytes(1, ProtoBuilder.Message(ProtoBuilder.Varint(1, todayNoon.AddMinutes(5).ToUnixTimeSeconds())))
        );

        // Step 5 (Yesterday, response_id in field 35)
        var stepYesterday = ProtoBuilder.Message(
            ProtoBuilder.Bytes(1, ProtoBuilder.Message(ProtoBuilder.Varint(1, yesterdayNoon.ToUnixTimeSeconds()))),
            ProtoBuilder.String(35, "resp-yesterday-1")
        );

        // Call A: Today, field 21 preferred over field 19
        var genToday1 = ProtoBuilder.Message(
            ProtoBuilder.Bytes(1, ProtoBuilder.Message(
                ProtoBuilder.Bytes(4, ProtoBuilder.Message(
                    ProtoBuilder.Varint(2, 1200),
                    ProtoBuilder.Varint(3, 500),
                    ProtoBuilder.Varint(5, 8800),
                    ProtoBuilder.String(7, "resp-today-1"),
                    ProtoBuilder.Varint(9, 200),
                    ProtoBuilder.Varint(10, 300)
                )),
                ProtoBuilder.String(19, "gemini-4-carbon"),
                ProtoBuilder.String(21, "Gemini Carbon (High)")
            ))
        );

        // Call B: Today, no field 21 -> fallback to field 19, timestamp via field 20 kv last_step_index=25
        var genToday2 = ProtoBuilder.Message(
            ProtoBuilder.Bytes(1, ProtoBuilder.Message(
                ProtoBuilder.Bytes(4, ProtoBuilder.Message(
                    ProtoBuilder.Varint(2, 300),
                    ProtoBuilder.Varint(3, 150),
                    ProtoBuilder.Varint(5, 700),
                    ProtoBuilder.Varint(9, 50),
                    ProtoBuilder.Varint(10, 100)
                )),
                ProtoBuilder.String(19, "gemini-fallback-slug"),
                ProtoBuilder.Bytes(20, ProtoBuilder.Message(
                    ProtoBuilder.String(1, "last_step_index"),
                    ProtoBuilder.String(2, "25")
                ))
            ))
        );

        // Call C: Yesterday, must NOT appear in Today, MUST appear in AllTime
        var genYesterday = ProtoBuilder.Message(
            ProtoBuilder.Bytes(1, ProtoBuilder.Message(
                ProtoBuilder.Bytes(4, ProtoBuilder.Message(
                    ProtoBuilder.Varint(2, 4000),
                    ProtoBuilder.Varint(3, 600),
                    ProtoBuilder.Varint(5, 6000),
                    ProtoBuilder.String(7, "resp-yesterday-1"),
                    ProtoBuilder.Varint(9, 100),
                    ProtoBuilder.Varint(10, 500)
                )),
                ProtoBuilder.String(19, "gemini-4-carbon"),
                ProtoBuilder.String(21, "Gemini Carbon (High)")
            ))
        );

        // Call D: Zero-usage row (must be skipped so Calls is not inflated)
        var genZeroUsage = ProtoBuilder.Message(
            ProtoBuilder.Bytes(1, ProtoBuilder.Message(
                ProtoBuilder.Bytes(4, ProtoBuilder.Message(
                    ProtoBuilder.Varint(2, 0),
                    ProtoBuilder.Varint(3, 0),
                    ProtoBuilder.Varint(5, 0),
                    ProtoBuilder.Varint(6, 24),
                    ProtoBuilder.String(7, "resp-today-1")
                )),
                ProtoBuilder.String(19, "gemini-4-carbon"),
                ProtoBuilder.String(21, "Gemini Carbon (High)")
            ))
        );

        SqliteTestDb.CreateAntigravityDb(
            dbPath,
            new[]
            {
                (5, 1, stepYesterday),
                (10, 1, stepToday1),
                (25, 1, stepToday2),
            },
            new[]
            {
                (0, genToday1),
                (1, genToday2),
                (2, genYesterday),
                (3, genZeroUsage),
            }
        );

        var service = new TokenAggregatorService(dir.CreatePaths(antigravityDir: agyDir));
        var today = await service.RefreshAsync(TimeRangePreset.Today);
        var allTime = service.QueryCached(TimeRangePreset.AllTime);

        var agyToday = AssertSingle(today.ByTool.Where(t => t.Tool == ToolSource.Antigravity), "AGY Today");
        AssertEqual(2L, agyToday.Calls, "AGY Today Calls");
        AssertEqual(1500L, agyToday.UncachedInputTokens, "AGY Today Uncached");
        AssertEqual(9500L, agyToday.CacheReadTokens, "AGY Today CacheRead");
        AssertEqual(11000L, agyToday.TotalInputTokens, "AGY Today TotalInput");
        AssertEqual(650L, agyToday.OutputTokens, "AGY Today Output");
        AssertEqual(250L, agyToday.ReasoningTokens, "AGY Today Reasoning");

        var carbonToday = AssertSingle(
            today.ByModel.Where(m => m.Tool == ToolSource.Antigravity && m.ModelName == "Gemini Carbon (High)"),
            "AGY Carbon Today");
        AssertEqual(1L, carbonToday.Calls, "Carbon Today Calls");
        AssertEqual(1200L, carbonToday.UncachedInputTokens, "Carbon Today Uncached");
        AssertEqual(8800L, carbonToday.CacheReadTokens, "Carbon Today CacheRead");

        var slugToday = AssertSingle(
            today.ByModel.Where(m => m.Tool == ToolSource.Antigravity && m.ModelName == "gemini-fallback-slug"),
            "AGY Fallback Slug Today");
        AssertEqual(1L, slugToday.Calls, "Fallback Slug Today Calls");
        AssertEqual(300L, slugToday.UncachedInputTokens, "Fallback Slug Today Uncached");

        var agyAll = AssertSingle(allTime.ByTool.Where(t => t.Tool == ToolSource.Antigravity), "AGY AllTime");
        AssertEqual(3L, agyAll.Calls, "AGY AllTime Calls");
        AssertEqual(5500L, agyAll.UncachedInputTokens, "AGY AllTime Uncached");
        AssertEqual(15500L, agyAll.CacheReadTokens, "AGY AllTime CacheRead");
        AssertEqual(1250L, agyAll.OutputTokens, "AGY AllTime Output");
        AssertEqual(350L, agyAll.ReasoningTokens, "AGY AllTime Reasoning");
    }

    /// <summary>
    /// 验证 CodexCollector：
    /// 1) input_tokens 包含 cached_input_tokens（UncachedInput = input - cached）；
    /// 2) 连续相同 total_token_usage 的重复 token_count 不重复计入；
    /// 3) 多轮增量计算精确；
    /// 4) turn_context 模型切换生效，且同时扫描 archived_sessions。
    /// </summary>
    private static async Task TestCodexCollectorAsync()
    {
        using var dir = new TempDirectory();
        var sessionsDir = dir.CreateSubDir("codex_sessions");
        var archivedDir = dir.CreateSubDir("codex_archived");

        var todayNoon = GetLocalNoon(DateTime.Now.Date);
        var yesterdayNoon = GetLocalNoon(DateTime.Now.Date.AddDays(-1));

        var dayFolder = Path.Combine(sessionsDir, todayNoon.ToString("yyyy"), todayNoon.ToString("MM"), todayNoon.ToString("dd"));
        Directory.CreateDirectory(dayFolder);
        var activeLog = Path.Combine(dayFolder, "rollout-active.jsonl");

        string Iso(DateTimeOffset dto) => dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

        var lines = new[]
        {
            "{ malformed json line that must be skipped gracefully",
            JsonSerializer.Serialize(new
            {
                timestamp = Iso(todayNoon),
                type = "turn_context",
                payload = new { model = "gpt-5.3-codex" }
            }),
            // Turn 1: input=10000 (cached=2000 -> uncached=8000), cache_write=500, out=400, reasoning=100
            BuildCodexTokenCountLine(Iso(todayNoon.AddSeconds(5)),
                totIn: 10000, totCached: 2000, totWrite: 500, totOut: 400, totReason: 100,
                lastIn: 10000, lastCached: 2000, lastWrite: 500, lastOut: 400, lastReason: 100),
            // Duplicate of Turn 1 with identical total_token_usage -> MUST NOT be counted again
            BuildCodexTokenCountLine(Iso(todayNoon.AddSeconds(6)),
                totIn: 10000, totCached: 2000, totWrite: 500, totOut: 400, totReason: 100,
                lastIn: 10000, lastCached: 2000, lastWrite: 500, lastOut: 400, lastReason: 100),
            // Turn 2: delta input=15000 (cached=12000 -> uncached=3000), write=0, out=500, reasoning=200
            BuildCodexTokenCountLine(Iso(todayNoon.AddSeconds(20)),
                totIn: 25000, totCached: 14000, totWrite: 500, totOut: 900, totReason: 300,
                lastIn: 15000, lastCached: 12000, lastWrite: 0, lastOut: 500, lastReason: 200),
            // Switch model mid-session
            JsonSerializer.Serialize(new
            {
                timestamp = Iso(todayNoon.AddSeconds(30)),
                type = "turn_context",
                payload = new { model = "gpt-5.4" }
            }),
            // Turn 3 under gpt-5.4: delta input=6000 (cached=5000 -> uncached=1000), write=200, out=300, reasoning=150
            BuildCodexTokenCountLine(Iso(todayNoon.AddSeconds(40)),
                totIn: 31000, totCached: 19000, totWrite: 700, totOut: 1200, totReason: 450,
                lastIn: 6000, lastCached: 5000, lastWrite: 200, lastOut: 300, lastReason: 150),
            // Duplicate of Turn 3 -> MUST NOT be counted again
            BuildCodexTokenCountLine(Iso(todayNoon.AddSeconds(41)),
                totIn: 31000, totCached: 19000, totWrite: 700, totOut: 1200, totReason: 450,
                lastIn: 6000, lastCached: 5000, lastWrite: 200, lastOut: 300, lastReason: 150),
            // Session-resume reset (total drops below previous total -> treat currTotal as step delta)
            BuildCodexTokenCountLine(Iso(todayNoon.AddSeconds(50)),
                totIn: 4000, totCached: 3000, totWrite: 0, totOut: 150, totReason: 50,
                lastIn: 4000, lastCached: 3000, lastWrite: 0, lastOut: 150, lastReason: 50),
        };
        await File.WriteAllLinesAsync(activeLog, lines, Encoding.UTF8);

        // Archived session from yesterday
        var archivedLog = Path.Combine(archivedDir, "rollout-archived.jsonl");
        var archivedLines = new[]
        {
            JsonSerializer.Serialize(new
            {
                timestamp = Iso(yesterdayNoon),
                type = "turn_context",
                payload = new { model = "gpt-5.3-codex" }
            }),
            BuildCodexTokenCountLine(Iso(yesterdayNoon.AddSeconds(10)),
                totIn: 5000, totCached: 4000, totWrite: 0, totOut: 250, totReason: 50,
                lastIn: 5000, lastCached: 4000, lastWrite: 0, lastOut: 250, lastReason: 50),
        };
        await File.WriteAllLinesAsync(archivedLog, archivedLines, Encoding.UTF8);

        var service = new TokenAggregatorService(dir.CreatePaths(codexSessionsDir: sessionsDir, codexArchivedDir: archivedDir));
        var today = await service.RefreshAsync(TimeRangePreset.Today);
        var allTime = service.QueryCached(TimeRangePreset.AllTime);

        var codexToday = AssertSingle(today.ByTool.Where(t => t.Tool == ToolSource.Codex), "Codex Today");
        AssertEqual(4L, codexToday.Calls, "Codex Today Calls (deduped + resume reset)");
        AssertEqual(13000L, codexToday.UncachedInputTokens, "Codex Today Uncached (8000+3000+1000+1000)");
        AssertEqual(22000L, codexToday.CacheReadTokens, "Codex Today CacheRead (2000+12000+5000+3000)");
        AssertEqual(700L, codexToday.CacheWriteTokens, "Codex Today CacheWrite (500+0+200+0)");
        AssertEqual(1350L, codexToday.OutputTokens, "Codex Today Output (400+500+300+150)");
        AssertEqual(500L, codexToday.ReasoningTokens, "Codex Today Reasoning (100+200+150+50)");

        var m53 = AssertSingle(
            today.ByModel.Where(m => m.Tool == ToolSource.Codex && m.ModelName == "gpt-5.3-codex"),
            "Codex gpt-5.3-codex Today");
        AssertEqual(2L, m53.Calls, "gpt-5.3-codex Calls");
        AssertEqual(11000L, m53.UncachedInputTokens, "gpt-5.3-codex Uncached");
        AssertEqual(14000L, m53.CacheReadTokens, "gpt-5.3-codex CacheRead");
        AssertEqual(900L, m53.OutputTokens, "gpt-5.3-codex Output");

        var m54 = AssertSingle(
            today.ByModel.Where(m => m.Tool == ToolSource.Codex && m.ModelName == "gpt-5.4"),
            "Codex gpt-5.4 Today");
        AssertEqual(2L, m54.Calls, "gpt-5.4 Calls (turn 3 + resume reset)");
        AssertEqual(2000L, m54.UncachedInputTokens, "gpt-5.4 Uncached (1000+1000)");
        AssertEqual(8000L, m54.CacheReadTokens, "gpt-5.4 CacheRead (5000+3000)");
        AssertEqual(450L, m54.OutputTokens, "gpt-5.4 Output (300+150)");

        var codexAll = AssertSingle(allTime.ByTool.Where(t => t.Tool == ToolSource.Codex), "Codex AllTime");
        AssertEqual(5L, codexAll.Calls, "Codex AllTime Calls (includes archived)");
        AssertEqual(14000L, codexAll.UncachedInputTokens, "Codex AllTime Uncached (+1000)");
        AssertEqual(26000L, codexAll.CacheReadTokens, "Codex AllTime CacheRead (+4000)");
        AssertEqual(1600L, codexAll.OutputTokens, "Codex AllTime Output (+250)");
    }

    /// <summary>
    /// 验证 DshMagpieCollector 防重复统计：
    /// 1) 当日 ledger.json 的 magpie:* 被 Magpie usage.jsonl 中 agent=="dsh" 的真实 served 模型替代，零重复统计；
    /// 2) 当日 ledger.json 中非 magpie: 直连模型完整保留；
    /// 3) Magpie 非 dsh 或零 token 行被过滤；
    /// 4) 早期无 Magpie 记录的日期平滑回退至 ledger.json。
    /// </summary>
    private static async Task TestDshMagpieCollectorAsync()
    {
        using var dir = new TempDirectory();
        var ledgerPath = Path.Combine(dir.Root, "ledger.json");
        var magpiePath = Path.Combine(dir.Root, "usage.jsonl");

        var todayLocal = GetLocalNoon(DateTime.Now.Date);
        var todayKey = todayLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var oldDateKey = todayLocal.AddDays(-5).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var ledgerObj = new
        {
            version = 1,
            days = new Dictionary<string, object>
            {
                [todayKey] = new
                {
                    date = todayKey,
                    byProviderModel = new Dictionary<string, object>
                    {
                        // 当日 magpie:* 应被跳过（若未跳过会导致 999999 / 7777777 污染）
                        ["magpie:group/never-stuck"] = new
                        {
                            input = 999999,
                            output = 88888,
                            cacheRead = 7777777,
                            cacheWrite = 0,
                            reasoning = 0,
                            calls = 50
                        },
                        // 当日 magpie-*（如 magpie-responses）同样已被 Magpie 记录，必须一并跳过防重
                        ["magpie-responses:codex/gpt-6.2-sol"] = new
                        {
                            input = 444444,
                            output = 33333,
                            cacheRead = 5555555,
                            cacheWrite = 0,
                            reasoning = 0,
                            calls = 19
                        },
                        // 当日非 magpie: 直连模型应完整保留
                        ["openai:gpt-5.4-direct"] = new
                        {
                            input = 2000,
                            output = 300,
                            cacheRead = 1000,
                            cacheWrite = 0,
                            reasoning = 50,
                            calls = 2
                        }
                    }
                },
                [oldDateKey] = new
                {
                    date = oldDateKey,
                    byProviderModel = new Dictionary<string, object>
                    {
                        // 早期无 Magpie 日志 -> 必须回退读取 ledger.json
                        ["magpie:group/never-stuck"] = new
                        {
                            input = 5000,
                            output = 800,
                            cacheRead = 15000,
                            cacheWrite = 0,
                            reasoning = 0,
                            calls = 4
                        }
                    }
                }
            }
        };
        await File.WriteAllTextAsync(ledgerPath, JsonSerializer.Serialize(ledgerObj), Encoding.UTF8);

        var t1 = todayLocal.ToString("O", CultureInfo.InvariantCulture);
        var t2 = todayLocal.AddMinutes(3).ToString("O", CultureInfo.InvariantCulture);
        var t3 = todayLocal.AddMinutes(5).ToString("O", CultureInfo.InvariantCulture);

        var magpieLines = new[]
        {
            // 有效 dsh 路由行 1（使用 served 真实模型）
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["t"] = t1,
                ["agent"] = "dsh",
                ["provider"] = "workbuddy-ai",
                ["model"] = "group/never-stuck",
                ["served"] = "deepseek-v4.1-flash-sg",
                ["in"] = 1200,
                ["cache_read"] = 8800,
                ["cache_write"] = 0,
                ["out"] = 450,
                ["reasoning"] = 200,
                ["status"] = 200
            }),
            // 有效 dsh 路由行 2（无 served 时回退 model）
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["t"] = t2,
                ["agent"] = "dsh",
                ["provider"] = "openrouter",
                ["model"] = "claude-sonnet-4-6",
                ["in"] = 800,
                ["cache_read"] = 3200,
                ["cache_write"] = 400,
                ["out"] = 250,
                ["reasoning"] = 0,
                ["status"] = 200
            }),
            // 失败的 0 token dsh 行（应忽略）
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["t"] = t3,
                ["agent"] = "dsh",
                ["provider"] = "workbuddy-ai",
                ["model"] = "deepseek-v4.1-flash-sg",
                ["served"] = "deepseek-v4.1-flash-sg",
                ["in"] = 0,
                ["cache_read"] = 0,
                ["cache_write"] = 0,
                ["out"] = 0,
                ["status"] = 502
            }),
            // 非 dsh（如 claude）行（应忽略）
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["t"] = t3,
                ["agent"] = "claude",
                ["provider"] = "workbuddy-ai",
                ["model"] = "claude-opus-4-6",
                ["served"] = "claude-opus-4-6",
                ["in"] = 50000,
                ["cache_read"] = 100000,
                ["cache_write"] = 0,
                ["out"] = 5000,
                ["status"] = 200
            })
        };
        await File.WriteAllLinesAsync(magpiePath, magpieLines, Encoding.UTF8);

        var service = new TokenAggregatorService(dir.CreatePaths(dshLedgerPath: ledgerPath, magpieUsagePath: magpiePath));
        var today = await service.RefreshAsync(TimeRangePreset.Today);
        var allTime = service.QueryCached(TimeRangePreset.AllTime);

        var dshToday = AssertSingle(today.ByTool.Where(t => t.Tool == ToolSource.Dsh), "DSH Today");
        AssertEqual(4L, dshToday.Calls, "DSH Today Calls (2 magpie + 2 direct)");
        AssertEqual(4000L, dshToday.UncachedInputTokens, "DSH Today Uncached (1200+800+2000, no 999999!)");
        AssertEqual(13000L, dshToday.CacheReadTokens, "DSH Today CacheRead (8800+3200+1000, no 7777777!)");
        AssertEqual(400L, dshToday.CacheWriteTokens, "DSH Today CacheWrite");
        AssertEqual(1000L, dshToday.OutputTokens, "DSH Today Output (450+250+300)");
        AssertEqual(250L, dshToday.ReasoningTokens, "DSH Today Reasoning (200+0+50)");

        // 确认当日虚拟路由名未泄露到模型明细
        var leakedVirtual = today.ByModel.Where(m =>
            m.Tool == ToolSource.Dsh && m.ModelName.Contains("never-stuck", StringComparison.OrdinalIgnoreCase)).ToList();
        AssertEqual(0, leakedVirtual.Count, "Today must not contain virtual magpie:group/never-stuck");

        // 确认真实 served 模型存在且已将 -sg 节点合并为 deepseek-v4.1-flash
        var deepseek = AssertSingle(
            today.ByModel.Where(m => m.Tool == ToolSource.Dsh && m.ModelName == "deepseek-v4.1-flash"),
            "DSH deepseek-v4.1-flash");
        AssertEqual(1L, deepseek.Calls, "deepseek calls");
        AssertEqual(1200L, deepseek.UncachedInputTokens, "deepseek uncached");
        AssertEqual(8800L, deepseek.CacheReadTokens, "deepseek cache_read");

        var sonnet = AssertSingle(
            today.ByModel.Where(m => m.Tool == ToolSource.Dsh && m.ModelName == "claude-sonnet-4-6"),
            "DSH claude-sonnet-4-6");
        AssertEqual(1L, sonnet.Calls, "sonnet calls");
        AssertEqual(800L, sonnet.UncachedInputTokens, "sonnet uncached");
        AssertEqual(3200L, sonnet.CacheReadTokens, "sonnet cache_read");
        AssertEqual(400L, sonnet.CacheWriteTokens, "sonnet cache_write");

        // 确认当日非 magpie 直连模型保留
        var direct = AssertSingle(
            today.ByModel.Where(m => m.Tool == ToolSource.Dsh && m.ModelName.Contains("gpt-5.4-direct", StringComparison.OrdinalIgnoreCase)),
            "DSH direct model preserved");
        AssertEqual(2L, direct.Calls, "direct calls");
        AssertEqual(2000L, direct.UncachedInputTokens, "direct uncached");

        // 确认 AllTime 包含了早期回退的 ledger.json 数据
        var dshAll = AssertSingle(allTime.ByTool.Where(t => t.Tool == ToolSource.Dsh), "DSH AllTime");
        AssertEqual(8L, dshAll.Calls, "DSH AllTime Calls (4 today + 4 fallback)");
        AssertEqual(9000L, dshAll.UncachedInputTokens, "DSH AllTime Uncached (+5000)");
        AssertEqual(28000L, dshAll.CacheReadTokens, "DSH AllTime CacheRead (+15000)");
        AssertEqual(1800L, dshAll.OutputTokens, "DSH AllTime Output (+800)");
    }

    /// <summary>
    /// 验证 TokenAggregatorService：
    /// 1) 零输入安全（无 NaN / Infinity，且 ByTool 始终包含全部 3 个工具）；
    /// 2) CacheHitRate 精确公式 CacheRead / (UncachedInput + CacheRead + CacheWrite)；
    /// 3) TimeRangePreset 过滤（Today vs AllTime）及 ByModel 降序排序；
    /// 4) FormatTokens（892 / 45.3K / 102.5M / 1.24B）与 FormatPercent。
    /// </summary>
    private static async Task TestAggregatorAndFormattingAsync()
    {
        // A. 零数据安全验证
        using var emptyDir = new TempDirectory();
        var emptyService = new TokenAggregatorService(emptyDir.CreatePaths());
        var emptySnap = await emptyService.RefreshAsync(TimeRangePreset.Today);

        AssertEqual(4, emptySnap.ByTool.Count, "Empty snapshot must still contain 4 tools");
        AssertEqual(0L, emptySnap.TotalTokens, "Empty TotalTokens");
        AssertTrue(!double.IsNaN(emptySnap.CacheHitRate) && !double.IsInfinity(emptySnap.CacheHitRate), "Empty CacheHitRate finite");
        AssertEqual(0.0, emptySnap.CacheHitRate, "Empty CacheHitRate == 0");
        AssertTrue(!double.IsNaN(emptySnap.ReasoningShare) && !double.IsInfinity(emptySnap.ReasoningShare), "Empty ReasoningShare finite");
        AssertEqual(0.0, emptySnap.ReasoningShare, "Empty ReasoningShare == 0");

        // B. 精确 CacheHitRate + TimeRange 过滤 + 降序排序
        using var dir = new TempDirectory();
        var magpiePath = Path.Combine(dir.Root, "usage.jsonl");
        var todayLocal = GetLocalNoon(DateTime.Now.Date);
        var oldLocal = GetLocalNoon(DateTime.Now.Date.AddDays(-40));

        // Today Model A (smaller total): uncached=1500, cache_read=8000, cache_write=500 -> TotalInput=10000, HitRate=0.80, Output=1000, Total=11000
        // Today Model B (larger total): uncached=2000, cache_read=18000, cache_write=0 -> TotalInput=20000, HitRate=0.90, Output=2000, Total=22000
        // Combined Today: uncached=3500, cache_read=26000, cache_write=500 -> TotalInput=30000, HitRate=26000/30000
        // Old (40 days ago): uncached=5000, cache_read=5000, cache_write=0 -> excluded from Today & Last30Days, included in AllTime
        var lines = new[]
        {
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["t"] = todayLocal.ToString("O", CultureInfo.InvariantCulture),
                ["agent"] = "dsh", ["provider"] = "p1", ["served"] = "model-small",
                ["in"] = 1500, ["cache_read"] = 8000, ["cache_write"] = 500, ["out"] = 1000, ["reasoning"] = 250
            }),
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["t"] = todayLocal.AddMinutes(1).ToString("O", CultureInfo.InvariantCulture),
                ["agent"] = "dsh", ["provider"] = "p2", ["served"] = "model-large",
                ["in"] = 2000, ["cache_read"] = 18000, ["cache_write"] = 0, ["out"] = 2000, ["reasoning"] = 500
            }),
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["t"] = oldLocal.ToString("O", CultureInfo.InvariantCulture),
                ["agent"] = "dsh", ["provider"] = "p3", ["served"] = "model-ancient",
                ["in"] = 5000, ["cache_read"] = 5000, ["cache_write"] = 0, ["out"] = 500, ["reasoning"] = 0
            })
        };
        await File.WriteAllLinesAsync(magpiePath, lines, Encoding.UTF8);

        var service = new TokenAggregatorService(dir.CreatePaths(magpieUsagePath: magpiePath));
        var today = await service.RefreshAsync(TimeRangePreset.Today);
        var todayQuick = service.GetTodaySnapshot();
        var last30 = service.QueryCached(TimeRangePreset.Last30Days);
        var allTime = service.QueryCached(TimeRangePreset.AllTime);

        AssertEqual(today.TotalTokens, todayQuick.TotalTokens, "GetTodaySnapshot matches Today");
        AssertEqual(30000L, today.TotalInputTokens, "Today TotalInput");
        AssertEqual(33000L, today.TotalTokens, "Today TotalTokens");
        AssertNear(26000.0 / 30000.0, today.CacheHitRate, 1e-9, "Today CacheHitRate formula");
        AssertNear(750.0 / 3000.0, today.ReasoningShare, 1e-9, "Today ReasoningShare formula");

        AssertEqual(2, today.ByModel.Count, "Today ByModel count");
        AssertEqual("model-large", today.ByModel[0].ModelName, "ByModel sorted descending #1");
        AssertEqual("model-small", today.ByModel[1].ModelName, "ByModel sorted descending #2");

        AssertEqual(33000L, last30.TotalTokens, "Last30Days excludes 40-day-old event");
        AssertEqual(43500L, allTime.TotalTokens, "AllTime includes 40-day-old event");

        // C. FormatTokens & FormatPercent
        AssertEqual("0", TokenAggregatorService.FormatTokens(0), "FormatTokens(0)");
        AssertEqual("892", TokenAggregatorService.FormatTokens(892), "FormatTokens(892)");
        AssertEqual("45.3K", TokenAggregatorService.FormatTokens(45_300), "FormatTokens(45_300)");
        AssertEqual("102.5M", TokenAggregatorService.FormatTokens(102_500_000), "FormatTokens(102_500_000)");
        AssertEqual("1.24B", TokenAggregatorService.FormatTokens(1_240_000_000), "FormatTokens(1_240_000_000)");

        AssertEqual("0", TokenAggregatorService.FormatTokens(0, TokenUnitMode.Chinese), "FormatTokens Chinese (0)");
        AssertEqual("-1.50亿", TokenAggregatorService.FormatTokens(-150_000_000, TokenUnitMode.Chinese), "FormatTokens Chinese (-150M)");
        AssertEqual("892", TokenAggregatorService.FormatTokens(892, TokenUnitMode.Chinese), "FormatTokens Chinese (892)");
        AssertEqual("9999", TokenAggregatorService.FormatTokens(9_999, TokenUnitMode.Chinese), "FormatTokens Chinese (9999)");
        AssertEqual("1.0万", TokenAggregatorService.FormatTokens(10_000, TokenUnitMode.Chinese), "FormatTokens Chinese (10K)");
        AssertEqual("4.5万", TokenAggregatorService.FormatTokens(45_300, TokenUnitMode.Chinese), "FormatTokens Chinese (45.3K)");
        AssertEqual("1260.1万", TokenAggregatorService.FormatTokens(12_601_191, TokenUnitMode.Chinese), "FormatTokens Chinese (12.6M)");
        AssertEqual("1.00亿", TokenAggregatorService.FormatTokens(100_000_000, TokenUnitMode.Chinese), "FormatTokens Chinese (100M)");
        AssertEqual("1.31亿", TokenAggregatorService.FormatTokens(130_570_307, TokenUnitMode.Chinese), "FormatTokens Chinese (130.57M)");
        AssertEqual("36.13亿", TokenAggregatorService.FormatTokens(3_613_122_243, TokenUnitMode.Chinese), "FormatTokens Chinese (3.61B)");

        AssertEqual("94.2%", TokenAggregatorService.FormatPercent(0.942), "FormatPercent(0.942)");
        AssertEqual("0.0%", TokenAggregatorService.FormatPercent(0.0), "FormatPercent(0.0)");
    }

    /// <summary>
    /// 验证 AppSettingsStore：默认值、完整字段保存与读取回环、以及损坏 JSON 的安全回退。
    /// </summary>
    private static async Task TestAppSettingsStoreAsync()
    {
        using var dir = new TempDirectory();
        var settingsPath = Path.Combine(dir.Root, "nested", "settings.json");

        var store = new AppSettingsStore(settingsPath);
        var defaults = store.Load();
        AssertTrue(defaults.CapsuleVisible, "Default CapsuleVisible");
        AssertTrue(defaults.CapsuleTopMost, "Default CapsuleTopMost");
        AssertEqual((int?)null, defaults.CapsuleX, "Default CapsuleX");
        AssertEqual((int?)null, defaults.CapsuleY, "Default CapsuleY");
        AssertEqual(TimeRangePreset.Today, defaults.LastRange, "Default LastRange");
        AssertEqual(TokenUnitMode.Chinese, defaults.UnitMode, "Default UnitMode");
        AssertEqual(AppThemeSkin.Obsidian, defaults.ThemeSkin, "Default ThemeSkin");
        AssertTrue(!defaults.StartWithWindows, "Default StartWithWindows");
        AssertNear(30.0, defaults.DailyBudgetUsd, 1e-6, "Default DailyBudgetUsd");

        var custom = new AppSettings
        {
            CapsuleVisible = false,
            CapsuleTopMost = false,
            CapsuleX = 1480,
            CapsuleY = 640,
            LastRange = TimeRangePreset.Last30Days,
            UnitMode = TokenUnitMode.English,
            ThemeSkin = AppThemeSkin.WarmSand,
            StartWithWindows = true,
            DailyBudgetUsd = 50.0
        };
        store.Save(custom);
        AssertTrue(File.Exists(settingsPath), "Settings file created");

        var reloaded = new AppSettingsStore(settingsPath).Load();
        AssertEqual(false, reloaded.CapsuleVisible, "RoundTrip CapsuleVisible");
        AssertEqual(false, reloaded.CapsuleTopMost, "RoundTrip CapsuleTopMost");
        AssertEqual((int?)1480, reloaded.CapsuleX, "RoundTrip CapsuleX");
        AssertEqual((int?)640, reloaded.CapsuleY, "RoundTrip CapsuleY");
        AssertEqual(TimeRangePreset.Last30Days, reloaded.LastRange, "RoundTrip LastRange");
        AssertEqual(TokenUnitMode.English, reloaded.UnitMode, "RoundTrip UnitMode");
        AssertEqual(AppThemeSkin.WarmSand, reloaded.ThemeSkin, "RoundTrip ThemeSkin");
        AssertEqual(true, reloaded.StartWithWindows, "RoundTrip StartWithWindows");
        AssertNear(50.0, reloaded.DailyBudgetUsd, 1e-6, "RoundTrip DailyBudgetUsd");

        // 验证新增 Terminal 主题持久化回环以及全部 5 套皮肤均完整注册（含保留的青雾/暖沙）
        custom.ThemeSkin = AppThemeSkin.Terminal;
        store.Save(custom);
        var reloadedTerminal = new AppSettingsStore(settingsPath).Load();
        AssertEqual(AppThemeSkin.Terminal, reloadedTerminal.ThemeSkin, "RoundTrip Terminal ThemeSkin");

        var registeredSkins = Tokra.Theme.DarkPalette.AllThemes.Select(t => t.Skin).ToHashSet();
        AssertEqual(5, Tokra.Theme.DarkPalette.AllThemes.Count, "Five theme skins registered");
        AssertTrue(registeredSkins.Contains(AppThemeSkin.Obsidian), "Obsidian registered");
        AssertTrue(registeredSkins.Contains(AppThemeSkin.Terminal), "Terminal registered");
        AssertTrue(registeredSkins.Contains(AppThemeSkin.Paper), "Paper registered");
        AssertTrue(registeredSkins.Contains(AppThemeSkin.SlateMist), "SlateMist retained");
        AssertTrue(registeredSkins.Contains(AppThemeSkin.WarmSand), "WarmSand retained");

        // 损坏 JSON 回退
        await File.WriteAllTextAsync(settingsPath, "{ invalid json ::: [", Encoding.UTF8);
        var fallback = new AppSettingsStore(settingsPath).Load();
        AssertTrue(fallback.CapsuleVisible, "Corrupt fallback CapsuleVisible");
        AssertTrue(fallback.CapsuleTopMost, "Corrupt fallback CapsuleTopMost");
        AssertEqual(TimeRangePreset.Today, fallback.LastRange, "Corrupt fallback LastRange");
        AssertEqual(TokenUnitMode.Chinese, fallback.UnitMode, "Corrupt fallback UnitMode");
        AssertEqual(AppThemeSkin.Obsidian, fallback.ThemeSkin, "Corrupt fallback ThemeSkin");
    }

    /// <summary>
    /// 验证低内存流式改造：Codex 跳过 >400KB 无关巨行零丢数据、以及 CollectorIndexCache 持久化命中与失效重解析。
    /// </summary>
    private static async Task TestMemoryOptLargeLineAndIndexCacheAsync()
    {
        using var dir = new TempDirectory();
        var codexDir = Path.Combine(dir.Root, "sessions");
        Directory.CreateDirectory(codexDir);
        var cachePath = Path.Combine(dir.Root, "collector-index-v1.json");
        var jsonlPath = Path.Combine(codexDir, "rollout-large.jsonl");

        string todayIso = GetLocalNoon(DateTime.Now).ToString("O", CultureInfo.InvariantCulture);
        string giantTrash = "{\"type\":\"response_item\",\"payload\":{\"blob\":\"" + new string('x', 420_000) + "\"}}";
        var lines = new[]
        {
            "{\"type\":\"turn_context\",\"payload\":{\"model\":\"gpt-6.2-sol\"}}",
            BuildCodexTokenCountLine(todayIso, 1000, 600, 0, 100, 20, 1000, 600, 0, 100, 20),
            giantTrash,
            BuildCodexTokenCountLine(todayIso, 2500, 1800, 0, 250, 50, 1500, 1200, 0, 150, 30)
        };
        await File.WriteAllTextAsync(jsonlPath, string.Join("\n", lines) + "\n", Encoding.UTF8);

        var paths = new DataSourcePaths
        {
            AntigravityConversationsDir = Path.Combine(dir.Root, "empty-agy"),
            CodexSessionsDir = codexDir,
            CodexArchivedSessionsDir = Path.Combine(dir.Root, "empty-arch"),
            DshLedgerPath = Path.Combine(dir.Root, "missing-ledger.json"),
            MagpieUsagePath = Path.Combine(dir.Root, "missing-usage.jsonl")
        };

        // 1) 冷启动解析：跳过 420KB 巨行，保留两条 token_count 并写入磁盘索引。
        var svc1 = new TokenAggregatorService(paths, new CollectorIndexCache(cachePath));
        var snap1 = await svc1.RefreshAsync(TimeRangePreset.Today);
        AssertEqual(2L, snap1.TotalCalls, "LargeLine Calls");
        AssertEqual(700L, snap1.UncachedInputTokens, "LargeLine UncachedInput");
        AssertEqual(1800L, snap1.CacheReadTokens, "LargeLine CacheRead");
        AssertEqual(250L, snap1.OutputTokens, "LargeLine Output");
        AssertEqual(50L, snap1.ReasoningTokens, "LargeLine Reasoning");
        AssertTrue(File.Exists(cachePath), "Index cache file created");

        // 2) 新实例热启动：应直接命中磁盘索引（零重解析）。
        var svc2 = new TokenAggregatorService(paths, new CollectorIndexCache(cachePath));
        var snap2 = await svc2.RefreshAsync(TimeRangePreset.Today);
        AssertEqual(2750L, snap2.TotalTokens, "Warm index TotalTokens");
        AssertTrue(!svc2.LastRefreshHadHeavyParse, "Warm index should hit cache without heavy parse");

        // 3) 文件变更后：缓存自动失效并增量重解析。
        string extraLine = BuildCodexTokenCountLine(todayIso, 3100, 2200, 0, 300, 60, 600, 400, 0, 50, 10);
        await File.AppendAllTextAsync(jsonlPath, extraLine + "\n", Encoding.UTF8);
        var snap3 = await svc2.RefreshAsync(TimeRangePreset.Today);
        AssertEqual(3L, snap3.TotalCalls, "Invalidated index Calls");
        AssertEqual(3400L, snap3.TotalTokens, "Invalidated index TotalTokens");
    }

    /// <summary>
    /// 验证阶段 2 核心数据层：
    /// 1) CollectorIndexCache v2 跨重启保留真实小时桶与最近活跃时间戳；
    /// 2) 无小时精度的 dsh ledger.json 计入 UnknownHourTokens 且绝不污染中午 12:00；
    /// 3) ModelPricingService 免费模型识别、缓存节省额与 ByModel/ByTool/Snapshot 三级账目一致；
    /// 4) 按工具过滤联动重算小时桶与费用；近 5 小时窗口与活跃/空闲实时速率边界。
    /// </summary>
    private static async Task TestStage2HourlyPricingAndFilterAsync()
    {
        using var dir = new TempDirectory();
        var codexDir = dir.CreateSubDir("codex");
        var magpiePath = Path.Combine(dir.Root, "magpie-usage.jsonl");
        var ledgerPath = Path.Combine(dir.Root, "ledger.json");
        var cachePath = Path.Combine(dir.Root, "collector-index-v2.json");

        DateTime todayDate = DateTime.Now.Date;
        DateTimeOffset h09 = new(DateTime.SpecifyKind(todayDate.AddHours(9).AddMinutes(15), DateTimeKind.Local));
        DateTimeOffset h14 = new(DateTime.SpecifyKind(todayDate.AddHours(14).AddMinutes(20), DateTimeKind.Local));
        DateTimeOffset h15 = new(DateTime.SpecifyKind(todayDate.AddHours(15).AddMinutes(30), DateTimeKind.Local));
        DateTimeOffset nowAt1540 = new(DateTime.SpecifyKind(todayDate.AddHours(15).AddMinutes(40), DateTimeKind.Local));
        DateTimeOffset idleAt1730 = new(DateTime.SpecifyKind(todayDate.AddHours(17).AddMinutes(30), DateTimeKind.Local));

        // Codex：09:15 一笔（6h 前，不应计入 15:40 的近 5h 窗口），14:20 一笔（应计入近 5h 窗口）
        string codexFile = Path.Combine(codexDir, "rollout-stage2.jsonl");
        await File.WriteAllLinesAsync(codexFile, new[]
        {
            "{\"type\":\"turn_context\",\"payload\":{\"model\":\"gpt-6.2-sol\"}}",
            BuildCodexTokenCountLine(h09.ToString("O", CultureInfo.InvariantCulture), 1_000_000, 900_000, 0, 50_000, 10_000, 1_000_000, 900_000, 0, 50_000, 10_000),
            BuildCodexTokenCountLine(h14.ToString("O", CultureInfo.InvariantCulture), 3_000_000, 2_700_000, 0, 150_000, 30_000, 2_000_000, 1_800_000, 0, 100_000, 20_000)
        }, Encoding.UTF8);

        // Magpie (dsh)：15:30 两笔（标准付费 flash + 免费 free 模型），15 点为峰值小时
        await File.WriteAllLinesAsync(magpiePath, new[]
        {
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["t"] = h15.ToString("O", CultureInfo.InvariantCulture),
                ["agent"] = "dsh", ["provider"] = "deepseek", ["served"] = "deepseek-v4.1-flash-sg",
                ["in"] = 200_000, ["cache_read"] = 4_800_000, ["cache_write"] = 0, ["out"] = 100_000, ["reasoning"] = 20_000
            }),
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["t"] = h15.AddMinutes(5).ToString("O", CultureInfo.InvariantCulture),
                ["agent"] = "dsh", ["provider"] = "openrouter", ["served"] = "qwen3-coder-free",
                ["in"] = 100_000, ["cache_read"] = 900_000, ["cache_write"] = 0, ["out"] = 50_000, ["reasoning"] = 0
            })
        }, Encoding.UTF8);

        // Ledger：同日直连 provider（非 magpie:*）保留但无小时精度，不能污染 12:00 桶
        string todayKey = todayDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string ledgerJson = JsonSerializer.Serialize(new
        {
            days = new Dictionary<string, object>
            {
                [todayKey] = new
                {
                    byProviderModel = new Dictionary<string, object>
                    {
                        ["direct:deepseek-chat"] = new { input = 50_000, cacheRead = 450_000, cacheWrite = 0, output = 10_000, reasoning = 0, calls = 2 }
                    }
                }
            }
        });
        await File.WriteAllTextAsync(ledgerPath, ledgerJson, Encoding.UTF8);

        var paths = dir.CreatePaths(codexSessionsDir: codexDir, dshLedgerPath: ledgerPath, magpieUsagePath: magpiePath);
        var svc1 = new TokenAggregatorService(paths, new CollectorIndexCache(cachePath));
        await svc1.RefreshAsync(TimeRangePreset.Today);

        // 新实例热加载 v2 磁盘缓存，确认小时与最近事件时间戳无损还原
        var svc2 = new TokenAggregatorService(paths, new CollectorIndexCache(cachePath));
        await svc2.RefreshAsync(TimeRangePreset.Today);
        AssertTrue(!svc2.LastRefreshHadHeavyParse, "v2 warm cache should skip heavy Codex parse");

        var snap = svc2.QueryCachedAt(TimeRangePreset.Today, toolFilter: null, nowAt1540);
        AssertTrue(snap.Analytics is not null, "Analytics populated");
        var a = snap.Analytics!;

        AssertEqual(24, a.ByHour.Count, "ByHour has 24 slots");
        AssertEqual(1_050_000L, a.ByHour[9].CodexTokens, "Hour 9 Codex tokens");
        AssertEqual(2_100_000L, a.ByHour[14].CodexTokens, "Hour 14 Codex tokens");
        AssertEqual(6_150_000L, a.ByHour[15].DshTokens, "Hour 15 dsh tokens");
        AssertEqual(0L, a.ByHour[12].TotalTokens, "Unknown-hour ledger must NOT pollute hour 12");
        AssertEqual(510_000L, a.UnknownHourTokens, "UnknownHourTokens tracks ledger direct entry");
        AssertEqual(15, a.PeakHour, "PeakHour is 15");
        AssertEqual(snap.TotalTokens, a.ByHour.Sum(x => x.TotalTokens) + a.UnknownHourTokens, "Hour + unknown == TotalTokens");

        // 三级费用严格一致 & free 模型识别
        double sumModelsCost = snap.ByModel.Sum(m => m.EstimatedCostUsd);
        double sumToolsCost = snap.ByTool.Sum(t => t.EstimatedCostUsd);
        AssertNear(sumModelsCost, snap.EstimatedCostUsd, 1e-9, "ByModel cost == Snapshot cost");
        AssertNear(sumToolsCost, snap.EstimatedCostUsd, 1e-9, "ByTool cost == Snapshot cost");
        AssertTrue(snap.EstimatedCostUsd > 0.0 && snap.CacheSavedUsd > 0.0, "Positive cost & cache savings");

        var freeRow = AssertSingle(snap.ByModel.Where(m => m.ModelName == "qwen3-coder-free"), "Free model row");
        AssertTrue(freeRow.IsFreeModel, "Free model flagged");
        AssertNear(0.0, freeRow.EstimatedCostUsd, 1e-9, "Free model cost == 0");

        // 近 5h 窗口（11:00..15:59）：含 14h Codex (2.1M) + 15h dsh (6.15M)，不含 09h Codex (1.05M)
        AssertEqual(8_250_000L, a.Rolling5HourTotalTokens, "Rolling 5h total excludes 09:00");
        AssertEqual(2_100_000L, a.Rolling5HourCodexTokens, "Rolling 5h Codex");
        AssertEqual(6_150_000L, a.Rolling5HourDshTokens, "Rolling 5h dsh");

        // 实时速率：15:40 活跃（40 分钟消耗 6.15M => 153,750 tok/min）；17:30 空闲 => 0
        AssertNear(6_150_000.0 / 40.0, a.RecentBurnRatePerMin, 1.0, "Active burn rate at 15:40");
        var idleSnap = svc2.QueryCachedAt(TimeRangePreset.Today, toolFilter: null, idleAt1730);
        AssertNear(0.0, idleSnap.Analytics!.RecentBurnRatePerMin, 1e-6, "Idle burn rate >60m == 0");

        // 单工具过滤联动：仅 Codex 时 15 点为 0、峰值变 14 点、不含 UnknownHour ledger
        var codexOnly = svc2.QueryCachedAt(TimeRangePreset.Today, ToolSource.Codex, nowAt1540);
        AssertEqual(ToolSource.Codex, codexOnly.ToolFilter, "ToolFilter echoed");
        AssertEqual(3_150_000L, codexOnly.TotalTokens, "Codex-only TotalTokens");
        AssertEqual(14, codexOnly.Analytics!.PeakHour, "Codex-only PeakHour is 14");
        AssertEqual(0L, codexOnly.Analytics.ByHour[15].TotalTokens, "Codex-only hour 15 == 0");
        AssertEqual(0L, codexOnly.Analytics.UnknownHourTokens, "Codex-only unknown hours == 0");
    }

    /// <summary>
    /// 验证阶段 2 热力图日桶与个人纪录：最长连击、当前连击、单日峰值、最省钱主力模型。
    /// </summary>
    private static async Task TestStage2StreaksAndRecordsAsync()
    {
        using var dir = new TempDirectory();
        var magpiePath = Path.Combine(dir.Root, "streaks-usage.jsonl");

        DateTime today = DateTime.Now.Date;
        // 构造两段活跃：[-12, -11, -10, -9]（连续 4 天，其中 -10 天是最高消耗峰值）和 [-1, 0]（当前连续 2 天）
        var spec = new (int DayOffset, string Model, long In, long CacheRead, long Out)[]
        {
            (-12, "deepseek-v4.1-flash-sg", 100_000, 1_000_000, 20_000),
            (-11, "deepseek-v4.1-flash-sg", 100_000, 1_200_000, 20_000),
            (-10, "gpt-6.2-sol",            500_000, 9_500_000, 100_000), // 单日峰值 10.1M 且缓存省最多
            (-9,  "deepseek-v4.1-flash-sg", 100_000, 1_000_000, 20_000),
            (-1,  "deepseek-v4.1-flash-sg", 100_000, 2_000_000, 30_000),
            (0,   "deepseek-v4.1-flash-sg", 100_000, 1_500_000, 25_000),
        };

        var lines = spec.Select(s =>
        {
            var ts = new DateTimeOffset(DateTime.SpecifyKind(today.AddDays(s.DayOffset).AddHours(10), DateTimeKind.Local));
            return JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["t"] = ts.ToString("O", CultureInfo.InvariantCulture),
                ["agent"] = "dsh",
                ["provider"] = "test",
                ["served"] = s.Model,
                ["in"] = s.In,
                ["cache_read"] = s.CacheRead,
                ["cache_write"] = 0,
                ["out"] = s.Out,
                ["reasoning"] = 0
            });
        });
        await File.WriteAllLinesAsync(magpiePath, lines, Encoding.UTF8);

        var svc = new TokenAggregatorService(dir.CreatePaths(magpieUsagePath: magpiePath));
        var todaySnap = await svc.RefreshAsync(TimeRangePreset.Today);
        var a = todaySnap.Analytics!;

        AssertEqual(6, a.DailyHistory.Count, "364-day heatmap tracks all 6 active days even on Today range");
        AssertEqual(1, a.RangeDailySeries.Count, "Today range daily series has 1 day");
        AssertEqual(4, a.LongestStreakDays, "Longest streak == 4");
        AssertEqual(2, a.CurrentStreakDays, "Current streak == 2");
        AssertTrue(a.PeakDay is not null, "PeakDay populated");
        AssertEqual(today.AddDays(-10).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), a.PeakDay!.DateKey, "PeakDay date");
        AssertEqual(10_100_000L, a.PeakDay.TotalTokens, "PeakDay total tokens");
        AssertEqual("gpt-6.2-sol", a.TopSavingModelName, "TopSavingModelName is gpt-6.2-sol");
        AssertTrue(a.TopSavingModelSavedUsd > 15.0, "TopSavingModelSavedUsd reflects realistic savings");
    }

    /// <summary>
    /// 验证阶段 5 项目与会话归因：
    /// 1) Antigravity (file:/// URI) 与 Codex (Windows 路径) 自动合并至同一工作区项目卡片；
    /// 2) dsh 无工作区调用归入独立卡片，项目总和 == 快照总和（100% 守恒）；
    /// 3) Codex 真实 model_context_window + last_token_usage 触发 >=70% 上下文膨胀告警；
    /// 4) v3 索引缓存持久化后温启动完整保留项目、会话、标题与上下文占用。
    /// </summary>
    private static async Task TestStage5ProjectsSessionsAndBloatAsync()
    {
        using var dir = new TempDirectory();
        var agyDir = dir.CreateSubDir("agy-convs");
        var agySumPath = Path.Combine(dir.Root, "conversation_summaries.db");
        var codexDir = dir.CreateSubDir("codex-sessions");
        var codexIndexPath = Path.Combine(dir.Root, "session_index.jsonl");
        var magpiePath = Path.Combine(dir.Root, "magpie-usage.jsonl");
        var cachePath = Path.Combine(dir.Root, "collector-index-v3.json");

        var nowLocal = DateTimeOffset.Now;
        long agyUnixSec = nowLocal.AddMinutes(-2).ToUnixTimeSeconds();
        string codexTs = nowLocal.AddMinutes(-1).ToString("O", CultureInfo.InvariantCulture);
        string dshTs = nowLocal.AddMinutes(-3).ToString("O", CultureInfo.InvariantCulture);

        // 1) Antigravity 会话（所属工作区：file:///d%3A/Workspace/Tokra）
        const string agyConvId = "6acf57a7-93a1-46f4-9960-f98389032301";
        var stepMeta = ProtoBuilder.Message(
            ProtoBuilder.Bytes(1, ProtoBuilder.Varint(1, agyUnixSec)),
            ProtoBuilder.Bytes(9, ProtoBuilder.String(7, "resp-stage5-agy"))
        );
        var genBlob = ProtoBuilder.Message(
            ProtoBuilder.Bytes(1, ProtoBuilder.Message(
                ProtoBuilder.Bytes(4, ProtoBuilder.Message(
                    ProtoBuilder.Varint(2, 10_000),
                    ProtoBuilder.Varint(3, 2_000),
                    ProtoBuilder.Varint(5, 70_000),
                    ProtoBuilder.String(7, "resp-stage5-agy")
                )),
                ProtoBuilder.String(19, "gemini-neon"),
                ProtoBuilder.String(21, "Gemini Neon (XHigh)")
            ))
        );
        SqliteTestDb.CreateAntigravityDb(
            Path.Combine(agyDir, agyConvId + ".db"),
            new[] { (0, 1, stepMeta) },
            new[] { (0, genBlob) });
        SqliteTestDb.CreateAntigravitySummariesDb(
            agySumPath,
            new[] { (agyConvId, "Token 统计界面重构计划", "[\"file:///d%3A/Workspace/Tokra\"]", string.Empty) });

        // 2) Codex 会话（同一工作区 D:\Workspace\Tokra，且上下文占用 152k / 200k = 76% 触发膨胀提醒）
        const string codexSid = "01a2a287-b0ca-7313-bc93-853a5bd88309";
        var codexLines = new[]
        {
            JsonSerializer.Serialize(new
            {
                timestamp = codexTs,
                type = "session_meta",
                payload = new { id = codexSid, cwd = @"\\?\D:\Workspace\Tokra", context_window = 200_000 }
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = codexTs,
                type = "turn_context",
                payload = new { model = "gpt-5.6-sol", cwd = @"D:\Workspace\Tokra" }
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = codexTs,
                type = "event_msg",
                payload = new
                {
                    type = "token_count",
                    info = new
                    {
                        model_context_window = 200_000,
                        total_token_usage = new { input_tokens = 200_000, cached_input_tokens = 180_000, cache_write_input_tokens = 0, output_tokens = 5_000, reasoning_output_tokens = 1_000, total_tokens = 205_000 },
                        last_token_usage = new { input_tokens = 152_000, cached_input_tokens = 140_000, cache_write_input_tokens = 0, output_tokens = 1_500, reasoning_output_tokens = 300, total_tokens = 153_500 }
                    }
                }
            })
        };
        await File.WriteAllLinesAsync(Path.Combine(codexDir, $"rollout-2026-12-23T18-00-00-{codexSid}.jsonl"), codexLines, Encoding.UTF8);
        await File.WriteAllTextAsync(
            codexIndexPath,
            JsonSerializer.Serialize(new { id = codexSid, thread_name = "重构 Bento 仪表盘与多主题引擎" }) + "\n",
            Encoding.UTF8);

        // 3) dsh 代理调用（无工作区）
        await File.WriteAllTextAsync(
            magpiePath,
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["t"] = dshTs,
                ["agent"] = "dsh",
                ["provider"] = "workbuddy-ai",
                ["served"] = "deepseek-v4.1-flash-sg",
                ["in"] = 5_000,
                ["cache_read"] = 45_000,
                ["cache_write"] = 0,
                ["out"] = 1_000,
                ["reasoning"] = 200
            }) + "\n",
            Encoding.UTF8);

        var paths = dir.CreatePaths(
            antigravityDir: agyDir,
            codexSessionsDir: codexDir,
            magpieUsagePath: magpiePath,
            antigravitySummariesDbPath: agySumPath,
            codexSessionIndexPath: codexIndexPath);

        // 首次冷加载并写 v3 缓存
        var svc1 = new TokenAggregatorService(paths, new CollectorIndexCache(cachePath));
        var snap1 = await svc1.RefreshAsync(TimeRangePreset.Today);
        VerifyStage5Snapshot(snap1, "Cold");

        // 二次温加载（命中 v3 磁盘缓存，仍保留项目/会话/膨胀标记）
        var svc2 = new TokenAggregatorService(paths, new CollectorIndexCache(cachePath));
        var snap2 = await svc2.RefreshAsync(TimeRangePreset.Today);
        AssertTrue(!svc2.LastRefreshHadHeavyParse, "Warm run should hit v3 disk cache");
        VerifyStage5Snapshot(snap2, "Warm");

        static void VerifyStage5Snapshot(TokenSnapshot snap, string phase)
        {
            var a = snap.Analytics!;
            AssertEqual(2, a.ProjectList.Count, $"{phase}: 1 merged workspace + 1 dsh unattributed");
            AssertEqual(snap.TotalTokens, a.ProjectList.Sum(p => p.TotalTokens), $"{phase}: project totalTokens == snapshot TotalTokens");

            var merged = AssertSingle(a.ProjectList.Where(p => !p.IsUnattributed), $"{phase}: merged workspace");
            AssertEqual("Tokra", merged.ProjectName, $"{phase}: project name");
            AssertEqual(2, merged.SessionCount, $"{phase}: merged AGY + Codex sessions");
            AssertEqual(82_000L, merged.AntigravityTokens, $"{phase}: AGY share in merged project");
            AssertEqual(205_000L, merged.CodexTokens, $"{phase}: Codex share in merged project");
            AssertEqual(ToolSource.Codex, merged.DominantTool, $"{phase}: dominant tool");

            var unattr = AssertSingle(a.ProjectList.Where(p => p.IsUnattributed), $"{phase}: dsh bucket");
            AssertEqual("dsh 代理与直连", unattr.ProjectName, $"{phase}: dsh-only project label");
            AssertEqual(51_000L, unattr.DshTokens, $"{phase}: dsh bucket tokens");

            AssertEqual(2, a.SessionList.Count, $"{phase}: 2 tracked sessions");
            AssertEqual(1, a.BloatedSessionCount, $"{phase}: 1 bloated session");

            var codexSess = AssertSingle(a.SessionList.Where(s => s.Tool == ToolSource.Codex), $"{phase}: Codex session");
            AssertEqual("重构 Bento 仪表盘与多主题引擎", codexSess.Title, $"{phase}: Codex session title from index");
            AssertEqual(152_000L, codexSess.LastContextTokens, $"{phase}: Codex last context");
            AssertEqual(200_000L, codexSess.ContextWindowTokens, $"{phase}: Codex context window");
            AssertTrue(codexSess.IsContextBloated, $"{phase}: Codex 76% occupancy triggers bloat");
            AssertTrue(codexSess.IsActiveNow, $"{phase}: Codex active within 5 min");

            var agySess = AssertSingle(a.SessionList.Where(s => s.Tool == ToolSource.Antigravity), $"{phase}: AGY session");
            AssertEqual("Token 统计界面重构计划", agySess.Title, $"{phase}: AGY title from summaries DB");
            AssertEqual(80_000L, agySess.LastContextTokens, $"{phase}: AGY last context (10k + 70k)");
            AssertTrue(!agySess.IsContextBloated, $"{phase}: AGY 80k/1000k not bloated");
        }
    }

    /// <summary>
    /// 验证模型归一化合并规则：
    /// 1) Antigravity 的 Gemini 4 Neon/Carbon/Hydrogen/Helium (...) 合并至去掉 4 的新名（含旧 v3 缓存温加载）；
    /// 2) dsh 的 deepseek-v4.1-flash-sg 与 deepseek-v4.1-flash-free 统一合并至 deepseek-v4.1-flash；
    /// 3) Codex 的 codex-auto-review 保持原名不变。
    /// </summary>
    private static async Task TestModelNormalizationMergeAsync()
    {
        // 纯函数边界验证
        AssertEqual("Gemini Neon (XHigh)", ModelPricingService.NormalizeModelName(ToolSource.Antigravity, "Gemini 4 Neon (XHigh)"), "AGY Neon XHigh");
        AssertEqual("Gemini Neon (High)", ModelPricingService.NormalizeModelName(ToolSource.Antigravity, "Gemini 4 Neon (High)"), "AGY Neon High");
        AssertEqual("Gemini Carbon (High)", ModelPricingService.NormalizeModelName(ToolSource.Antigravity, "Gemini 4 Carbon (High)"), "AGY Carbon High");
        AssertEqual("Gemini Hydrogen (High)", ModelPricingService.NormalizeModelName(ToolSource.Antigravity, "Gemini 4 Hydrogen (High)"), "AGY Hydrogen High");
        AssertEqual("Gemini Helium (Medium)", ModelPricingService.NormalizeModelName(ToolSource.Antigravity, "Gemini 4 Helium (Medium)"), "AGY Helium Medium");
        AssertEqual("Gemini 3.8 Flash (High)", ModelPricingService.NormalizeModelName(ToolSource.Antigravity, "Gemini 3.8 Flash (High)"), "AGY 3.8 untouched");
        AssertEqual("deepseek-v4.1-flash", ModelPricingService.NormalizeModelName(ToolSource.Dsh, "deepseek-v4.1-flash-sg"), "DSH sg merged");
        AssertEqual("workbuddy-ai/deepseek-v4.1-flash", ModelPricingService.NormalizeModelName(ToolSource.Dsh, "workbuddy-ai/deepseek-v4.1-flash-sg"), "DSH ledger sg merged");
        AssertEqual("deepseek-v4.1-flash", ModelPricingService.NormalizeModelName(ToolSource.Dsh, "deepseek-v4.1-flash-free"), "DSH free merged");
        AssertEqual("opencode-zen-free/deepseek-v4.1-flash", ModelPricingService.NormalizeModelName(ToolSource.Dsh, "opencode-zen-free/deepseek-v4.1-flash-free"), "DSH ledger free merged");
        AssertEqual("codex-auto-review", ModelPricingService.NormalizeModelName(ToolSource.Codex, "codex-auto-review"), "Codex auto-review untouched");
        AssertTrue(ModelPricingService.ResolveRate("other-model-free").IsFree, "Other -free models remain free in pricing");

        using var dir = new TempDirectory();
        var agyDir = dir.CreateSubDir("agy-norm");
        var codexDir = dir.CreateSubDir("codex-norm");
        var magpiePath = Path.Combine(dir.Root, "magpie-norm.jsonl");
        var cachePath = Path.Combine(dir.Root, "collector-index-v3.json");

        var nowLocal = DateTimeOffset.Now;
        int todayYmd = CollectorIndexCache.ToDateYmd(nowLocal);
        byte todayHour = (byte)nowLocal.Hour;

        // 1) 构造 1 个老缓存命中的 Antigravity DB（缓存里存旧名 Gemini 4 Neon (XHigh)）和 1 个新 DB（新名 Gemini Neon (XHigh)）
        string oldDbPath = Path.Combine(agyDir, "old-neon4.db");
        await File.WriteAllBytesAsync(oldDbPath, new byte[] { 1, 2, 3, 4 });
        var oldDbInfo = new FileInfo(oldDbPath);

        var seedCache = new CollectorIndexCache(cachePath);
        seedCache.Save(new CollectorIndexCache.IndexData
        {
            Version = CollectorIndexCache.CurrentVersion,
            AntigravityFiles = new Dictionary<string, CollectorIndexCache.CachedAntigravityFile>(StringComparer.OrdinalIgnoreCase)
            {
                [oldDbPath] = new CollectorIndexCache.CachedAntigravityFile(
                    DbLen: oldDbInfo.Length,
                    DbTicks: oldDbInfo.LastWriteTimeUtc.Ticks,
                    WalLen: 0,
                    WalTicks: 0,
                    Buckets: new[]
                    {
                        new CollectorIndexCache.CompactBucket(
                            DateYmd: todayYmd,
                            Hour: todayHour,
                            Model: "Gemini 4 Neon (XHigh)",
                            Provider: "Google",
                            Calls: 2,
                            UncachedIn: 100_000,
                            CacheRead: 900_000,
                            CacheWrite: 0,
                            Out: 20_000,
                            Reasoning: 5_000,
                            LastEventUnixMs: nowLocal.AddMinutes(-10).ToUnixTimeMilliseconds())
                    },
                    Session: new CollectorIndexCache.CachedSessionMeta(
                        SessionId: "old-neon4",
                        Title: "旧版 Neon4 会话",
                        WorkspacePath: string.Empty,
                        PrimaryModel: "Gemini 4 Neon (XHigh)",
                        LastContextTokens: 50_000,
                        ContextWindowTokens: 1_000_000,
                        LastActivityUnixMs: nowLocal.AddMinutes(-10).ToUnixTimeMilliseconds()))
            }
        });

        string newDbPath = Path.Combine(agyDir, "new-neon.db");
        var stepMeta = ProtoBuilder.Message(
            ProtoBuilder.Bytes(1, ProtoBuilder.Varint(1, nowLocal.AddMinutes(-5).ToUnixTimeSeconds())),
            ProtoBuilder.Bytes(9, ProtoBuilder.String(7, "resp-new-neon"))
        );
        var genBlob = ProtoBuilder.Message(
            ProtoBuilder.Bytes(1, ProtoBuilder.Message(
                ProtoBuilder.Bytes(4, ProtoBuilder.Message(
                    ProtoBuilder.Varint(2, 50_000),
                    ProtoBuilder.Varint(3, 10_000),
                    ProtoBuilder.Varint(5, 450_000),
                    ProtoBuilder.String(7, "resp-new-neon")
                )),
                ProtoBuilder.String(19, "gemini-4-neon"),
                ProtoBuilder.String(21, "Gemini Neon (XHigh)")
            ))
        );
        SqliteTestDb.CreateAntigravityDb(newDbPath, new[] { (0, 1, stepMeta) }, new[] { (0, genBlob) });

        // 2) 构造 Codex codex-auto-review 会话
        string codexTs = nowLocal.AddMinutes(-4).ToString("O", CultureInfo.InvariantCulture);
        await File.WriteAllLinesAsync(
            Path.Combine(codexDir, "rollout-auto-review.jsonl"),
            new[]
            {
                JsonSerializer.Serialize(new { timestamp = codexTs, type = "session_meta", payload = new { id = "sid-auto-review", cwd = @"D:\Projects\Demo" } }),
                JsonSerializer.Serialize(new { timestamp = codexTs, type = "turn_context", payload = new { model = "codex-auto-review", cwd = @"D:\Projects\Demo" } }),
                BuildCodexTokenCountLine(codexTs, 10_000, 8_000, 0, 500, 100, 10_000, 8_000, 0, 500, 100)
            },
            Encoding.UTF8);

        // 3) 构造 dsh Magpie：flash + flash-sg + flash-free
        string dshTs = nowLocal.AddMinutes(-2).ToString("O", CultureInfo.InvariantCulture);
        await File.WriteAllLinesAsync(
            magpiePath,
            new[]
            {
                JsonSerializer.Serialize(new Dictionary<string, object> { ["t"] = dshTs, ["agent"] = "dsh", ["provider"] = "workbuddy-ai", ["served"] = "deepseek-v4.1-flash", ["in"] = 100_000, ["cache_read"] = 900_000, ["cache_write"] = 0, ["out"] = 10_000, ["reasoning"] = 2_000 }),
                JsonSerializer.Serialize(new Dictionary<string, object> { ["t"] = dshTs, ["agent"] = "dsh", ["provider"] = "workbuddy-ai", ["served"] = "deepseek-v4.1-flash-sg", ["in"] = 200_000, ["cache_read"] = 1_800_000, ["cache_write"] = 0, ["out"] = 20_000, ["reasoning"] = 3_000 }),
                JsonSerializer.Serialize(new Dictionary<string, object> { ["t"] = dshTs, ["agent"] = "dsh", ["provider"] = "opencode-zen-free", ["served"] = "deepseek-v4.1-flash-free", ["in"] = 50_000, ["cache_read"] = 450_000, ["cache_write"] = 0, ["out"] = 5_000, ["reasoning"] = 1_000 })
            },
            Encoding.UTF8);

        var svc = new TokenAggregatorService(
            dir.CreatePaths(antigravityDir: agyDir, codexSessionsDir: codexDir, magpieUsagePath: magpiePath),
            new CollectorIndexCache(cachePath));
        var snap = await svc.RefreshAsync(TimeRangePreset.Today);

        // Antigravity: 老缓存与新解析合并为唯一一条 Gemini Neon (XHigh)
        var neonRow = AssertSingle(snap.ByModel.Where(m => m.Tool == ToolSource.Antigravity), "Single merged AGY Neon row");
        AssertEqual("Gemini Neon (XHigh)", neonRow.ModelName, "AGY merged model name");
        AssertEqual(3L, neonRow.Calls, "AGY merged calls (2 cached + 1 new)");
        AssertEqual(150_000L, neonRow.UncachedInputTokens, "AGY merged uncached");
        AssertEqual(1_350_000L, neonRow.CacheReadTokens, "AGY merged cache_read");
        AssertEqual(30_000L, neonRow.OutputTokens, "AGY merged output");

        // 老缓存会话的展示模型名也同步归一化
        var oldSession = AssertSingle(snap.Analytics!.SessionList.Where(s => s.SessionId == "old-neon4"), "Old cached AGY session");
        AssertEqual("Gemini Neon (XHigh)", oldSession.ModelName, "Old cached session model normalized");

        // dsh: flash、flash-sg 与 flash-free 统一合并为唯一一条 deepseek-v4.1-flash
        var dshModels = snap.ByModel.Where(m => m.Tool == ToolSource.Dsh).ToList();
        AssertEqual(1, dshModels.Count, "DSH has 1 merged row: flash + sg + free");
        var flashRow = AssertSingle(dshModels.Where(m => m.ModelName == "deepseek-v4.1-flash"), "Merged deepseek-v4.1-flash");
        AssertEqual(3L, flashRow.Calls, "DSH merged calls (flash + sg + free)");
        AssertEqual(350_000L, flashRow.UncachedInputTokens, "DSH merged uncached");
        AssertEqual(3_150_000L, flashRow.CacheReadTokens, "DSH merged cache_read");
        AssertEqual(35_000L, flashRow.OutputTokens, "DSH merged output");
        AssertTrue(!flashRow.IsFreeModel && flashRow.EstimatedCostUsd > 0.0, "Merged flash remains priced");

        // Codex: codex-auto-review 保持不变
        var reviewRow = AssertSingle(snap.ByModel.Where(m => m.Tool == ToolSource.Codex), "Codex row");
        AssertEqual("codex-auto-review", reviewRow.ModelName, "codex-auto-review unchanged");
    }

    /// <summary>
    /// 验证新版 HUD 偏好设置持久化回环、旧配置向后兼容映射（CapsuleTopMost -> HudPinMode）以及透明度越界钳制。
    /// </summary>
    private static async Task TestHudSettingsPersistenceAsync()
    {
        using var dir = new TempDirectory();
        var settingsPath = Path.Combine(dir.Root, "hud-settings.json");
        var store = new AppSettingsStore(settingsPath);

        // 1. 默认值核验
        var def = store.Load();
        AssertEqual(HudPinMode.AlwaysOnTop, def.HudPinMode, "Default HudPinMode");
        AssertEqual(HudDockEdge.None, def.HudDockEdge, "Default HudDockEdge");
        AssertEqual(false, def.HudEdgeAutoHide, "Default HudEdgeAutoHide");
        AssertEqual(false, def.HudClickThrough, "Default HudClickThrough");
        AssertEqual(false, def.HudLockPosition, "Default HudLockPosition");
        AssertEqual(true, def.HudAutoHideFullscreen, "Default HudAutoHideFullscreen");
        AssertNear(0.72, def.HudOpacity, 1e-6, "Default HudOpacity");

        // 2. 全字段保存与读取回环
        var custom = new AppSettings
        {
            CapsuleVisible = true,
            HudPinMode = HudPinMode.PinToDesktop,
            CapsuleX = 1700,
            CapsuleY = 420,
            HudDockEdge = HudDockEdge.Right,
            HudEdgeAutoHide = true,
            HudClickThrough = true,
            HudLockPosition = true,
            HudAutoHideFullscreen = false,
            HudOpacity = 0.55
        };
        AssertEqual(false, custom.CapsuleTopMost, "PinToDesktop syncs CapsuleTopMost=false");
        store.Save(custom);

        var loaded = new AppSettingsStore(settingsPath).Load();
        AssertEqual(HudPinMode.PinToDesktop, loaded.HudPinMode, "RoundTrip HudPinMode");
        AssertEqual(false, loaded.CapsuleTopMost, "RoundTrip CapsuleTopMost synced");
        AssertEqual(HudDockEdge.Right, loaded.HudDockEdge, "RoundTrip HudDockEdge");
        AssertEqual(true, loaded.HudEdgeAutoHide, "RoundTrip HudEdgeAutoHide");
        AssertEqual(true, loaded.HudClickThrough, "RoundTrip HudClickThrough");
        AssertEqual(true, loaded.HudLockPosition, "RoundTrip HudLockPosition");
        AssertEqual(false, loaded.HudAutoHideFullscreen, "RoundTrip HudAutoHideFullscreen");
        AssertNear(0.55, loaded.HudOpacity, 1e-6, "RoundTrip HudOpacity");

        // 3. 旧版 JSON 仅含 CapsuleTopMost:false 时自动映射到 PinToDesktop，且越界透明度安全钳制
        string legacyJson = """
        {
          "CapsuleVisible": true,
          "CapsuleTopMost": false,
          "HudOpacity": 0.05
        }
        """;
        await File.WriteAllTextAsync(settingsPath, legacyJson, Encoding.UTF8);
        var migrated = new AppSettingsStore(settingsPath).Load();
        AssertEqual(HudPinMode.PinToDesktop, migrated.HudPinMode, "Legacy CapsuleTopMost=false migrates to PinToDesktop");
        AssertNear(0.30, migrated.HudOpacity, 1e-6, "Opacity below min clamped to 0.30");

        string highOpacityJson = """
        {
          "HudOpacity": 2.5
        }
        """;
        await File.WriteAllTextAsync(settingsPath, highOpacityJson, Encoding.UTF8);
        var clampedHigh = new AppSettingsStore(settingsPath).Load();
        AssertNear(1.00, clampedHigh.HudOpacity, 1e-6, "Opacity above max clamped to 1.00");
    }

    /// <summary>
    /// 验证 HUD 几何与交互纯算法：左/右/上磁吸、四角向内侧展开、细光条几何、全屏避让、透明度与 TTL 颜色过渡。
    /// </summary>
    private static Task TestHudLayoutMathAsync()
    {
        var monitorBounds = new Rectangle(0, 0, 1920, 1080);
        var workArea = new Rectangle(0, 0, 1920, 1040);
        var compactSize = new Size(220, 30);
        var expandedSize = new Size(286, 148);

        // 1. 左 / 右 / 上边缘磁吸，底边仅钳制不吸附
        var snapLeft = HudLayoutMath.ClampAndSnapCapsule(new Point(10, 300), compactSize, workArea, snapDistancePx: 16);
        AssertEqual(0, snapLeft.Location.X, "Snap Left X");
        AssertEqual(HudDockEdge.Left, snapLeft.DockEdge, "Snap Left Edge");

        var snapRight = HudLayoutMath.ClampAndSnapCapsule(new Point(1690, 300), compactSize, workArea, snapDistancePx: 16);
        AssertEqual(1920 - 220, snapRight.Location.X, "Snap Right X");
        AssertEqual(HudDockEdge.Right, snapRight.DockEdge, "Snap Right Edge");

        var snapTop = HudLayoutMath.ClampAndSnapCapsule(new Point(700, 12), compactSize, workArea, snapDistancePx: 16);
        AssertEqual(0, snapTop.Location.Y, "Snap Top Y");
        AssertEqual(HudDockEdge.Top, snapTop.DockEdge, "Snap Top Edge");

        var nearBottom = HudLayoutMath.ClampAndSnapCapsule(new Point(700, 1005), compactSize, workArea, snapDistancePx: 16);
        AssertEqual(HudDockEdge.None, nearBottom.DockEdge, "Bottom edge does not auto-dock");

        // 2. 四角悬停向屏幕内侧展开，不超出工作区
        var bottomRightAnchor = new Rectangle(1680, 990, 220, 30);
        var expBR = HudLayoutMath.ComputeExpandedBounds(bottomRightAnchor, expandedSize, workArea);
        AssertTrue(expBR.ExpandsUpward, "Bottom-right expands upward");
        AssertTrue(expBR.ExpandsLeftward, "Bottom-right expands leftward");
        AssertEqual(bottomRightAnchor.Right, expBR.TargetBounds.Right, "Bottom-right aligns right edge");
        AssertEqual(bottomRightAnchor.Bottom, expBR.TargetBounds.Bottom, "Bottom-right aligns bottom edge");
        AssertTrue(workArea.Contains(expBR.TargetBounds), "Bottom-right expanded inside workArea");

        var topLeftAnchor = new Rectangle(0, 0, 220, 30);
        var expTL = HudLayoutMath.ComputeExpandedBounds(topLeftAnchor, expandedSize, workArea);
        AssertTrue(!expTL.ExpandsUpward, "Top-left expands downward");
        AssertTrue(!expTL.ExpandsLeftward, "Top-left expands rightward");
        AssertEqual(0, expTL.TargetBounds.Left, "Top-left aligns left edge");
        AssertEqual(0, expTL.TargetBounds.Top, "Top-left aligns top edge");

        // 3. 贴边 5px 细光条位置与尺寸
        var stripRight = HudLayoutMath.ComputeDockedStripBounds(new Rectangle(1700, 400, 220, 30), HudDockEdge.Right, workArea, 5, 68);
        AssertEqual(1920 - 5, stripRight.X, "Right strip hugs screen right");
        AssertEqual(5, stripRight.Width, "Right strip width == 5");
        AssertEqual(68, stripRight.Height, "Right strip height == 68");

        var stripTop = HudLayoutMath.ComputeDockedStripBounds(new Rectangle(800, 0, 220, 30), HudDockEdge.Top, workArea, 5, 86);
        AssertEqual(0, stripTop.Y, "Top strip hugs screen top");
        AssertEqual(86, stripTop.Width, "Top strip width == 86");
        AssertEqual(5, stripTop.Height, "Top strip height == 5");

        // 4. 全屏检测：普通最大化窗口（留任务栏 40px）返回 false；真正全屏覆盖返回 true
        AssertTrue(!HudLayoutMath.IsWindowCoveringMonitor(workArea, monitorBounds), "Maximized window with taskbar is not fullscreen");
        AssertTrue(HudLayoutMath.IsWindowCoveringMonitor(monitorBounds, monitorBounds), "Exact monitor cover is fullscreen");
        AssertTrue(HudLayoutMath.IsWindowCoveringMonitor(new Rectangle(-1, 0, 1922, 1080), monitorBounds), "Slightly oversized borderless fullscreen is fullscreen");

        // 5. 滚轮透明度调节与穿透/悬停有效透明度
        AssertNear(0.77, HudLayoutMath.AdjustOpacity(0.72, +120), 1e-6, "Wheel up +5%");
        AssertNear(0.67, HudLayoutMath.AdjustOpacity(0.72, -120), 1e-6, "Wheel down -5%");
        AssertNear(0.30, HudLayoutMath.AdjustOpacity(0.32, -120), 1e-6, "Wheel down clamps at 0.30");
        AssertNear(1.00, HudLayoutMath.ComputeEffectiveOpacity(0.72, isHovered: true, isClickThrough: false, isAltTemporaryInteractive: false, isWheelPreviewing: false), 1e-6, "Hover restores 100%");
        AssertTrue(HudLayoutMath.ComputeEffectiveOpacity(0.72, isHovered: false, isClickThrough: true, isAltTemporaryInteractive: false, isWheelPreviewing: false) < 0.60, "ClickThrough reduces opacity");
        AssertNear(1.00, HudLayoutMath.ComputeEffectiveOpacity(0.72, isHovered: false, isClickThrough: true, isAltTemporaryInteractive: true, isWheelPreviewing: false), 1e-6, "Alt override restores interactive 100%");

        // 6. Prompt Cache TTL 底边倒计时条颜色渐变（绿 -> 黄 -> 灰）
        Color green = Color.FromArgb(0x34, 0xD3, 0x99);
        Color yellow = Color.FromArgb(0xFB, 0xBF, 0x24);
        Color gray = Color.FromArgb(0x64, 0x74, 0x8B);
        AssertEqual(green, HudLayoutMath.ComputeCacheTtlBarColor(1.0, green, yellow, gray), "TTL 100% == green");
        AssertEqual(yellow, HudLayoutMath.ComputeCacheTtlBarColor(0.5, green, yellow, gray), "TTL 50% == yellow");
        AssertEqual(gray, HudLayoutMath.ComputeCacheTtlBarColor(0.0, green, yellow, gray), "TTL 0% == gray");

        return Task.CompletedTask;
    }

    /// <summary>
    /// 回归验证审核修复项：
    /// 1) DshMagpieCollector 接入 v3 持久化索引：温启动零重扫、增量追加零误触 HeavyParse；
    /// 2) 末尾半截无换行嵌套 JSON（以 '}' 截断且不含 dsh）不误推持久化偏移，补齐后完整计入；
    /// 3) 当日有较早 Codex 会话 + 较晚 dsh 调用时，Analytics.LastActivityTool/Model 正确指向最新 dsh 调用；
    /// 4) AppSettings 主窗口几何尺寸与位置持久化回环。
    /// </summary>
    private static async Task TestAuditMagpieCacheAndDshActivityAsync()
    {
        using var dir = new TempDirectory();
        var codexDir = dir.CreateSubDir("codex-hud");
        var magpiePath = Path.Combine(dir.Root, "magpie-cache.jsonl");
        var cachePath = Path.Combine(dir.Root, "collector-index-v3.json");
        var settingsPath = Path.Combine(dir.Root, "dash-settings.json");

        var now = DateTimeOffset.Now;
        var earlierCodex = now.AddMinutes(-20);
        var newerDsh = now.AddMinutes(-1);

        // 1) 较早的 Codex 会话
        await File.WriteAllLinesAsync(
            Path.Combine(codexDir, "rollout-earlier.jsonl"),
            new[]
            {
                JsonSerializer.Serialize(new { timestamp = earlierCodex.ToString("O", CultureInfo.InvariantCulture), type = "turn_context", payload = new { model = "gpt-5.4", cwd = @"D:\Projects\Alpha" } }),
                BuildCodexTokenCountLine(earlierCodex.ToString("O", CultureInfo.InvariantCulture), 20_000, 15_000, 0, 1_000, 200, 20_000, 15_000, 0, 1_000, 200)
            },
            Encoding.UTF8);

        // 2) 较晚的 dsh 调用 + 末尾一条停在嵌套对象 '}' 的未写完半截 JSON
        string dshLine1 = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["t"] = newerDsh.ToString("O", CultureInfo.InvariantCulture),
            ["agent"] = "dsh",
            ["provider"] = "workbuddy-ai",
            ["served"] = "deepseek-v4.1-flash-free",
            ["in"] = 10_000,
            ["cache_read"] = 90_000,
            ["cache_write"] = 0,
            ["out"] = 2_000,
            ["reasoning"] = 400
        });
        string partialPrefix = "{\"t\":\"" + newerDsh.AddSeconds(5).ToString("O", CultureInfo.InvariantCulture) + "\",\"meta\":{}";
        await File.WriteAllTextAsync(magpiePath, dshLine1 + "\n" + partialPrefix, Encoding.UTF8);

        var paths = dir.CreatePaths(codexSessionsDir: codexDir, magpieUsagePath: magpiePath);

        // 冷启动写索引（含 MagpieState），单文件小增量不应触发 HeavyParse
        using (var cache1 = new CollectorIndexCache(cachePath))
        {
            var svc1 = new TokenAggregatorService(paths, cache1);
            var snap1 = await svc1.RefreshAsync(TimeRangePreset.Today);
            AssertTrue(!svc1.LastRefreshHadHeavyParse, "Small single-file refresh must not trigger HeavyParse GC thrash");
            AssertEqual(ToolSource.Dsh, snap1.Analytics!.LastActivityTool, "Latest tool should track newer dsh call over older Codex session");
            AssertEqual("deepseek-v4.1-flash", snap1.Analytics.LastActivityModelName, "Latest model tracks normalized dsh model");
            AssertTrue(snap1.ByModel.Single(m => m.Tool == ToolSource.Dsh).EstimatedCostUsd > 0.0, "deepseek-v4.1-flash-free remains priced by equivalent API rate");
        }

        // 温启动从 v3 索引恢复 MagpieState，再补全之前截断的半截行后半段（带 agent=dsh 与换行）
        string partialSuffix = ",\"agent\":\"dsh\",\"provider\":\"openrouter\",\"served\":\"claude-sonnet-4-6\",\"in\":3000,\"cache_read\":7000,\"cache_write\":0,\"out\":500,\"reasoning\":0}\n";
        await File.AppendAllTextAsync(magpiePath, partialSuffix, Encoding.UTF8);

        using (var cache2 = new CollectorIndexCache(cachePath))
        {
            var svc2 = new TokenAggregatorService(paths, cache2);
            var snap2 = await svc2.RefreshAsync(TimeRangePreset.Today);
            AssertTrue(!svc2.LastRefreshHadHeavyParse, "Incremental small Magpie append must not trigger HeavyParse");
            var dshTool = AssertSingle(snap2.ByTool.Where(t => t.Tool == ToolSource.Dsh), "DSH after partial completion");
            AssertEqual(2L, dshTool.Calls, "Partial trailing JSON recovered cleanly without loss");
            AssertEqual(13_000L, dshTool.UncachedInputTokens, "Uncached tokens include recovered trailing call");
            AssertEqual("claude-sonnet-4-6", snap2.Analytics!.LastActivityModelName, "Latest model updated to recovered dsh call");
        }

        // 4) 主窗口几何尺寸持久化验证
        var store = new AppSettingsStore(settingsPath);
        store.Save(new AppSettings
        {
            DashboardX = 120,
            DashboardY = 80,
            DashboardWidth = 1360,
            DashboardHeight = 860,
            DashboardMaximized = true
        });
        var loaded = new AppSettingsStore(settingsPath).Load();
        AssertEqual((int?)120, loaded.DashboardX, "DashboardX roundtrip");
        AssertEqual((int?)80, loaded.DashboardY, "DashboardY roundtrip");
        AssertEqual((int?)1360, loaded.DashboardWidth, "DashboardWidth roundtrip");
        AssertEqual((int?)860, loaded.DashboardHeight, "DashboardHeight roundtrip");
        AssertEqual(true, loaded.DashboardMaximized, "DashboardMaximized roundtrip");
    }

    /// <summary>
    /// 回归验证：
    /// 1) Antigravity 会话主力模型上下文（750k）不被结尾轻量小模型调用（2k）冲掉，仍能准确触发膨胀告警；
    /// 2) 超过 35 个会话时不被 30 条硬截断，确保点击早期项目卡片仍可筛选到对应会话。
    /// </summary>
    private static async Task TestAuditAgyContextAndSessionsTrackingAsync()
    {
        using var dir = new TempDirectory();
        var agyDir = dir.CreateSubDir("agy-ctx");
        var codexDir = dir.CreateSubDir("codex-many");
        var now = DateTimeOffset.Now;

        // 1) Antigravity：先主力模型 750k 上下文，再尾部 1 次轻量辅助模型 2k 上下文
        var stepMain = ProtoBuilder.Message(
            ProtoBuilder.Bytes(1, ProtoBuilder.Varint(1, now.AddMinutes(-2).ToUnixTimeSeconds())),
            ProtoBuilder.Bytes(9, ProtoBuilder.String(7, "resp-main-750k")));
        var stepLite = ProtoBuilder.Message(
            ProtoBuilder.Bytes(1, ProtoBuilder.Varint(1, now.AddMinutes(-1).ToUnixTimeSeconds())),
            ProtoBuilder.Bytes(9, ProtoBuilder.String(7, "resp-lite-2k")));

        var genMain = ProtoBuilder.Message(
            ProtoBuilder.Bytes(1, ProtoBuilder.Message(
                ProtoBuilder.Bytes(4, ProtoBuilder.Message(
                    ProtoBuilder.Varint(2, 50_000),
                    ProtoBuilder.Varint(3, 3_000),
                    ProtoBuilder.Varint(5, 700_000),
                    ProtoBuilder.String(7, "resp-main-750k"))),
                ProtoBuilder.String(21, "Gemini Neon (XHigh)"))));
        var genLite = ProtoBuilder.Message(
            ProtoBuilder.Bytes(1, ProtoBuilder.Message(
                ProtoBuilder.Bytes(4, ProtoBuilder.Message(
                    ProtoBuilder.Varint(2, 2_000),
                    ProtoBuilder.Varint(3, 200),
                    ProtoBuilder.Varint(5, 0),
                    ProtoBuilder.String(7, "resp-lite-2k"))),
                ProtoBuilder.String(21, "Gemini Helium (Low)"))));

        SqliteTestDb.CreateAntigravityDb(
            Path.Combine(agyDir, "conv-primary-ctx.db"),
            new[] { (0, 1, stepMain), (1, 1, stepLite) },
            new[] { (0, genMain), (1, genLite) });

        // 2) 35 个 Codex 会话覆盖多个工作区，验证最早项目仍保留在 SessionList 供项目卡片点击筛选
        for (int i = 0; i < 35; i++)
        {
            var ts = now.AddMinutes(-(i + 5)).ToString("O", CultureInfo.InvariantCulture);
            string ws = i == 34 ? @"D:\Projects\LegacyRepo" : $@"D:\Projects\Repo{i % 5}";
            var lines = new[]
            {
                JsonSerializer.Serialize(new { timestamp = ts, type = "session_meta", payload = new { id = $"sid-{i:D2}", cwd = ws } }),
                JsonSerializer.Serialize(new { timestamp = ts, type = "turn_context", payload = new { model = "gpt-5.4", cwd = ws } }),
                BuildCodexTokenCountLine(ts, 5_000, 4_000, 0, 300, 50, 5_000, 4_000, 0, 300, 50)
            };
            await File.WriteAllLinesAsync(Path.Combine(codexDir, $"rollout-{i:D2}.jsonl"), lines, Encoding.UTF8);
        }

        var svc = new TokenAggregatorService(dir.CreatePaths(antigravityDir: agyDir, codexSessionsDir: codexDir));
        var snap = await svc.RefreshAsync(TimeRangePreset.AllTime);

        var agySess = AssertSingle(snap.Analytics!.SessionList.Where(s => s.Tool == ToolSource.Antigravity), "AGY session");
        AssertEqual(750_000L, agySess.LastContextTokens, "Primary model 750k context preserved over trailing 2k lite call");
        AssertTrue(agySess.IsContextBloated, "750k / 1M (75%) still triggers bloat warning");

        AssertEqual(36, snap.Analytics.SessionList.Count, "All 36 sessions tracked beyond old 30-item hard cap");
        AssertTrue(
            snap.Analytics.SessionList.Any(s => string.Equals(s.WorkspacePath, @"D:\Projects\LegacyRepo", StringComparison.OrdinalIgnoreCase)),
            "Oldest project session remains filterable when clicking its project card");
    }

    /// <summary>
    /// 回归验证：
    /// 1) 复现真实崩溃参数（CapsuleY=950, compactH=45 => 950-45=905 > cursorY=864），展开态/贴边态拖拽不再抛出 ArgumentException；
    /// 2) 鼠标位于原胶囊区域内拖动时保持 0px 瞬移，位于展开详情上方/左侧时胶囊平滑贴住鼠标且不溢出工作区；
    /// 3) 多屏负坐标与极小尺寸/大抓握边距边界安全；
    /// 4) CollectorIndexCache 在短防抖值 (<1000ms) 下连续落盘不触发 Math.Clamp 区间倒置。
    /// </summary>
    private static Task TestHudDragCollapseClampAndShortDebounceAsync()
    {
        var workArea = new Rectangle(0, 0, 2560, 1400);
        var compactSize = new Size(330, 45);
        var anchorStart = new Point(2230, 950);

        // 1) 精确复现现场：向上展开卡片后鼠标在 Y=864 处拖拽（旧代码 Math.Clamp(..., 905, 864) 崩溃）
        var upwardCursor = new Point(2320, 864);
        Point collapsedUp = HudLayoutMath.ComputeDragCollapseAnchor(upwardCursor, anchorStart, compactSize, workArea, gripPaddingX: 24, gripPaddingY: 15);
        var collapsedUpRect = new Rectangle(collapsedUp, compactSize);
        AssertEqual(2230, collapsedUp.X, "Upward drag preserves horizontal anchor without jump");
        AssertTrue(collapsedUpRect.Contains(upwardCursor), "Upward drag keeps cursor inside collapsed capsule");
        AssertTrue(workArea.Contains(collapsedUpRect), "Upward drag stays inside workArea");

        // 2) 向左且向上超出原锚点拖拽（横纵双向旧 Clamp 都会倒置）
        var topLeftCursor = new Point(2050, 820);
        Point collapsedTL = HudLayoutMath.ComputeDragCollapseAnchor(topLeftCursor, anchorStart, compactSize, workArea, gripPaddingX: 24, gripPaddingY: 15);
        var collapsedTLRect = new Rectangle(collapsedTL, compactSize);
        AssertTrue(collapsedTLRect.Contains(topLeftCursor), "Top-left drag keeps cursor inside collapsed capsule");
        AssertTrue(workArea.Contains(collapsedTLRect), "Top-left drag stays inside workArea");

        // 3) 直接在原胶囊区域内拖拽保持 0px 瞬移
        var insideCursor = new Point(2360, 972);
        Point collapsedInside = HudLayoutMath.ComputeDragCollapseAnchor(insideCursor, anchorStart, compactSize, workArea, gripPaddingX: 24, gripPaddingY: 15);
        AssertEqual(anchorStart, collapsedInside, "Drag inside original capsule preserves anchor with zero jump");

        // 4) 多屏左侧负坐标工作区拖拽
        var leftMonitorWork = new Rectangle(-1920, 0, 1920, 1040);
        var leftAnchor = new Point(-330, 600);
        var leftCursor = new Point(-1850, 120);
        Point collapsedLeftMon = HudLayoutMath.ComputeDragCollapseAnchor(leftCursor, leftAnchor, compactSize, leftMonitorWork, gripPaddingX: 24, gripPaddingY: 15);
        var collapsedLeftMonRect = new Rectangle(collapsedLeftMon, compactSize);
        AssertTrue(collapsedLeftMonRect.Contains(leftCursor), "Negative-coordinate monitor drag keeps cursor inside capsule");
        AssertTrue(leftMonitorWork.Contains(collapsedLeftMonRect), "Negative-coordinate monitor drag stays inside workArea");

        // 5) 极小尺寸 + 超大 gripPadding 不抛异常
        Point tiny = HudLayoutMath.ComputeDragCollapseAnchor(new Point(100, 100), new Point(500, 500), new Size(8, 6), workArea, gripPaddingX: 100, gripPaddingY: 100);
        AssertTrue(workArea.Contains(new Rectangle(tiny, new Size(8, 6))), "Tiny capsule with oversized padding stays valid");

        // 6) CollectorIndexCache 短防抖（< 1000ms）二次写入不抛 Math.Clamp 异常
        using var dir = new TempDirectory();
        string cachePath = Path.Combine(dir.Root, "short-debounce-cache.json");
        using (var cache = new CollectorIndexCache(cachePath, persistDebounceMs: 200))
        {
            var data = cache.Load();
            cache.Save(data);
            cache.UpdateMagpie(null, deferPersist: false);
            cache.Flush(forceImmediate: true);
        }

        AssertTrue(File.Exists(cachePath), "Short-debounce CollectorIndexCache persisted safely");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 验证 Claude Code 直连国产模型场景：
    /// 1) 同一 message.id 多块流式写入去重（含 0-usage 中间行与 thinking_tokens）；
    /// 2) 跳过 <synthetic> 内部合成消息；
    /// 3) 剥离 [1m] 上下文后缀与 provider/model 路由前缀，正确推断国产模型 Provider 与单价（绝不被误按 Claude 计费）；
    /// 4) 扫描 subagents/*.jsonl 归并到同一工作区与会话，并优先读取 sessions/*.json 会话标题。
    /// </summary>
    private static async Task TestClaudeCodeDomesticModelsAndSubagentsAsync()
    {
        using var dir = new TempDirectory();
        var projRoot = dir.CreateSubDir("claude_projects");
        var sessDir = dir.CreateSubDir("claude_sessions");
        var projDir = Path.Combine(projRoot, "D--Work-DomesticApp");
        var subDir = Path.Combine(projDir, "sess-dom-001", "subagents");
        Directory.CreateDirectory(subDir);

        var todayLocal = GetLocalNoon(DateTime.Now.Date);
        string Iso(DateTimeOffset dto) => dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

        // sessions/*.json 提供活跃会话标题
        await File.WriteAllTextAsync(
            Path.Combine(sessDir, "9001.json"),
            JsonSerializer.Serialize(new
            {
                sessionId = "sess-dom-001",
                cwd = @"D:\Work\DomesticApp",
                name = "国产模型联调任务"
            }),
            Encoding.UTF8);

        var mainLines = new[]
        {
            JsonSerializer.Serialize(new
            {
                type = "user",
                sessionId = "sess-dom-001",
                cwd = @"D:\Work\DomesticApp",
                timestamp = Iso(todayLocal),
                message = new { role = "user", content = "帮我重构缓存层" }
            }),
            // 同 message.id 写 3 行：第 1 行 0-usage，第 2 行部分输出，第 3 行最终完整值
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                sessionId = "sess-dom-001",
                cwd = @"D:\Work\DomesticApp",
                timestamp = Iso(todayLocal.AddSeconds(5)),
                message = new
                {
                    id = "msg_glm_1",
                    model = "glm-4.7",
                    usage = new { input_tokens = 0, output_tokens = 0 }
                }
            }),
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                sessionId = "sess-dom-001",
                cwd = @"D:\Work\DomesticApp",
                timestamp = Iso(todayLocal.AddSeconds(6)),
                message = new
                {
                    id = "msg_glm_1",
                    model = "glm-4.7",
                    usage = new { input_tokens = 3000, cache_read_input_tokens = 12000, output_tokens = 40 }
                }
            }),
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                sessionId = "sess-dom-001",
                cwd = @"D:\Work\DomesticApp",
                timestamp = Iso(todayLocal.AddSeconds(7)),
                message = new
                {
                    id = "msg_glm_1",
                    model = "glm-4.7",
                    stop_reason = "tool_use",
                    usage = new
                    {
                        input_tokens = 3000,
                        cache_read_input_tokens = 12000,
                        cache_creation_input_tokens = 0,
                        cache_creation = new { ephemeral_5m_input_tokens = 500, ephemeral_1h_input_tokens = 0 },
                        output_tokens = 250,
                        output_tokens_details = new { thinking_tokens = 120 }
                    }
                }
            }),
            // <synthetic> 合成消息必须跳过
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                sessionId = "sess-dom-001",
                cwd = @"D:\Work\DomesticApp",
                timestamp = Iso(todayLocal.AddSeconds(9)),
                message = new
                {
                    id = "msg_syn_0",
                    model = "<synthetic>",
                    usage = new { input_tokens = 9999, output_tokens = 999 }
                }
            }),
            // 带 provider 前缀与 [1m] 上下文标记的国产模型
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                sessionId = "sess-dom-001",
                cwd = @"D:\Work\DomesticApp",
                timestamp = Iso(todayLocal.AddSeconds(20)),
                message = new
                {
                    id = "msg_ds_1",
                    model = "deepseek/deepseek-reasoner[1m]",
                    stop_reason = "end_turn",
                    usage = new
                    {
                        input_tokens = 4000,
                        cache_read_input_tokens = 16000,
                        cache_creation_input_tokens = 0,
                        output_tokens = 600,
                        output_tokens_details = new { thinking_tokens = 350 }
                    }
                }
            })
        };
        await File.WriteAllLinesAsync(Path.Combine(projDir, "sess-dom-001.jsonl"), mainLines, Encoding.UTF8);

        // 子代理日志（Kimi + MiniMax）
        var subLines = new[]
        {
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                sessionId = "sess-dom-001",
                cwd = @"D:\Work\DomesticApp",
                isSidechain = true,
                timestamp = Iso(todayLocal.AddSeconds(25)),
                message = new
                {
                    id = "msg_kimi_sub",
                    model = "kimi-k2.5",
                    usage = new { input_tokens = 2000, cache_read_input_tokens = 8000, cache_creation_input_tokens = 0, output_tokens = 300 }
                }
            }),
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                sessionId = "sess-dom-001",
                cwd = @"D:\Work\DomesticApp",
                isSidechain = true,
                timestamp = Iso(todayLocal.AddSeconds(28)),
                message = new
                {
                    id = "msg_mm_sub",
                    model = "MiniMax-M2.5",
                    usage = new { input_tokens = 1000, cache_read_input_tokens = 4000, cache_creation_input_tokens = 0, output_tokens = 150 }
                }
            })
        };
        await File.WriteAllLinesAsync(Path.Combine(subDir, "agent-sub1.jsonl"), subLines, Encoding.UTF8);

        var svc = new TokenAggregatorService(dir.CreatePaths(claudeProjectsDir: projRoot, claudeSessionsDir: sessDir));
        var snap = await svc.RefreshAsync(TimeRangePreset.Today);

        var claudeTool = AssertSingle(snap.ByTool.Where(t => t.Tool == ToolSource.ClaudeCode), "ClaudeCode tool");
        AssertEqual(4L, claudeTool.Calls, "4 unique non-synthetic calls (2 main + 2 subagent)");
        AssertEqual(10_000L, claudeTool.UncachedInputTokens, "Uncached: 3000+4000+2000+1000");
        AssertEqual(40_000L, claudeTool.CacheReadTokens, "CacheRead: 12000+16000+8000+4000");
        AssertEqual(500L, claudeTool.CacheWriteTokens, "CacheWrite from ephemeral_5m fallback");
        AssertEqual(1_300L, claudeTool.OutputTokens, "Output: 250+600+300+150");
        AssertEqual(470L, claudeTool.ReasoningTokens, "Reasoning: 120+350");

        var glmRow = AssertSingle(snap.ByModel.Where(m => m.ModelName == "glm-4.7"), "glm-4.7 row");
        AssertEqual("Zhipu", glmRow.ProviderHint, "glm-4.7 inferred Zhipu provider");

        var dsRow = AssertSingle(snap.ByModel.Where(m => m.ModelName == "deepseek-reasoner"), "deepseek-reasoner stripped prefix & [1m]");
        AssertEqual("deepseek", dsRow.ProviderHint, "deepseek provider from prefix");

        // 确认国产模型哪怕带 anthropic-compatible hint 也不会错按 Claude Sonnet ($3/$15) 计价
        var glmRate = ModelPricingService.ResolveRate("glm-4.7", "anthropic-compatible");
        AssertTrue(glmRate.InputPer1M < 1.0 && glmRate.OutputPer1M < 3.0, "glm-4.7 priced as GLM, not Claude");
        var bailingRate = ModelPricingService.ResolveRate("Ling-3.3-flash-1225", "bailing");
        AssertTrue(!bailingRate.IsFallback && bailingRate.InputPer1M < 0.3, "Bailing Ling-3.3-flash recognized");

        var session = AssertSingle(snap.Analytics!.SessionList, "Merged domestic Claude session");
        AssertEqual("国产模型联调任务", session.Title, "Title from sessions/*.json");
        AssertEqual("DomesticApp", session.WorkspaceName, "Workspace attribution");
        AssertEqual(1_000_000L, session.ContextWindowTokens, "Explicit [1m] context window honored");
        AssertEqual(20_000L, session.LastContextTokens, "Main thread last context (4000+16000, unaffected by subagents)");

        // 验证 ToolSource.ClaudeCode 筛选
        var filtered = svc.QueryCached(TimeRangePreset.Today, ToolSource.ClaudeCode);
        AssertEqual(snap.TotalTokens, filtered.TotalTokens, "ClaudeCode filter preserves totals");
    }

    /// <summary>
    /// 验证 Claude Code JSONL 与 Magpie (agent=="claude") 协同防双算 + v4 索引缓存重启一致性：
    /// 1) 同一 response_id == message.id 绝不双算；
    /// 2) JSONL 落 0 的流式国产模型轮次自动由 Magpie 真实 token 补全；
    /// 3) Magpie 捕获的内部辅助调用 + JSONL 独有直连调用同时完整保留；
    /// 4) 工作区归因从 JSONL 合并到同一会话，重启热加载缓存结果 100% 一致。
    /// </summary>
    private static async Task TestClaudeCodeMagpieAntiDoubleCountAndCacheAsync()
    {
        using var dir = new TempDirectory();
        var projRoot = dir.CreateSubDir("claude_projects");
        var projDir = Path.Combine(projRoot, "D--Work-HybridApp");
        Directory.CreateDirectory(projDir);
        var magpiePath = Path.Combine(dir.Root, "magpie-usage.jsonl");
        var cachePath = Path.Combine(dir.Root, "collector-index-v4.json");

        var todayLocal = GetLocalNoon(DateTime.Now.Date);
        string Iso(DateTimeOffset dto) => dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        const string sid = "a03a8dcc-6867-4f5b-bdf2-410de1d3e1e8";

        var jsonlLines = new[]
        {
            // 1) 与 Magpie response_id 完全重合的调用（应被防双算跳过）
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                sessionId = sid,
                cwd = @"D:\Work\HybridApp",
                timestamp = Iso(todayLocal.AddSeconds(10)),
                message = new
                {
                    id = "0b45ad6017982723922102615ec97c",
                    model = "bailing/Ling-3.3-flash-1225",
                    usage = new { input_tokens = 1005, cache_read_input_tokens = 25344, output_tokens = 197 }
                }
            }),
            // 2) JSONL 写为 0-usage 的国产模型轮次（Magpie 里有真实值）
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                sessionId = sid,
                cwd = @"D:\Work\HybridApp",
                timestamp = Iso(todayLocal.AddSeconds(20)),
                message = new
                {
                    id = "0b4342e517982723966827426e532b",
                    model = "bailing/Ling-3.3-flash-1225",
                    usage = new { input_tokens = 0, output_tokens = 0 }
                }
            }),
            // 3) 同会话中未走 Magpie 的直连调用（应完整保留）
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                sessionId = sid,
                cwd = @"D:\Work\HybridApp",
                timestamp = Iso(todayLocal.AddSeconds(40)),
                message = new
                {
                    id = "msg_direct_extra_01",
                    model = "bailing/Ling-3.3-flash-1225",
                    usage = new { input_tokens = 2000, cache_read_input_tokens = 10000, output_tokens = 300 }
                }
            })
        };
        await File.WriteAllLinesAsync(Path.Combine(projDir, sid + ".jsonl"), jsonlLines, Encoding.UTF8);

        var magpieLines = new[]
        {
            // 重合项 1
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["t"] = Iso(todayLocal.AddSeconds(10)),
                ["agent"] = "claude",
                ["provider"] = "bailing",
                ["served"] = "Ling-3.3-flash-1225",
                ["response_id"] = "0b45ad6017982723922102615ec97c",
                ["session"] = sid,
                ["in"] = 1005, ["cache_read"] = 25344, ["cache_write"] = 0, ["out"] = 197, ["reasoning"] = 0, ["status"] = 200
            }),
            // 0-usage 轮次的真实代理数据
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["t"] = Iso(todayLocal.AddSeconds(20)),
                ["agent"] = "claude",
                ["provider"] = "bailing",
                ["served"] = "Ling-3.3-flash-1225",
                ["response_id"] = "0b4342e517982723966827426e532b",
                ["session"] = sid,
                ["in"] = 4400, ["cache_read"] = 26368, ["cache_write"] = 0, ["out"] = 229, ["reasoning"] = 0, ["status"] = 200
            }),
            // Claude Code 内部辅助调用（未写入 JSONL）
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["t"] = Iso(todayLocal.AddSeconds(25)),
                ["agent"] = "claude",
                ["provider"] = "workbuddy-ai",
                ["served"] = "deepseek-v4.1-flash",
                ["response_id"] = "msg_aux_title_01",
                ["session"] = sid,
                ["in"] = 835, ["cache_read"] = 0, ["cache_write"] = 0, ["out"] = 231, ["reasoning"] = 217, ["status"] = 200
            })
        };
        await File.WriteAllLinesAsync(magpiePath, magpieLines, Encoding.UTF8);

        var paths = dir.CreatePaths(claudeProjectsDir: projRoot, magpieUsagePath: magpiePath);

        TokenSnapshot snap1;
        using (var cache1 = new CollectorIndexCache(cachePath))
        {
            var svc1 = new TokenAggregatorService(paths, cache1);
            snap1 = await svc1.RefreshAsync(TimeRangePreset.Today);
            cache1.Flush(forceImmediate: true);
        }

        // 预期：3 条 Magpie + 1 条直连 JSONL = 4 次调用（重合项绝不双算）
        var claude1 = AssertSingle(snap1.ByTool.Where(t => t.Tool == ToolSource.ClaudeCode), "ClaudeCode cold");
        AssertEqual(4L, claude1.Calls, "3 Magpie + 1 unique direct JSONL");
        AssertEqual(8_240L, claude1.UncachedInputTokens, "1005 + 4400 + 835 + 2000");
        AssertEqual(61_712L, claude1.CacheReadTokens, "25344 + 26368 + 0 + 10000");
        AssertEqual(957L, claude1.OutputTokens, "197 + 229 + 231 + 300");
        AssertEqual(217L, claude1.ReasoningTokens, "Aux call reasoning preserved");

        // bailing/Ling-3.3-flash-1225 与 Magpie served Ling-3.3-flash-1225 必须合并为同一模型行
        var lingRow = AssertSingle(snap1.ByModel.Where(m => m.ModelName == "Ling-3.3-flash-1225"), "Unified Ling model row");
        AssertEqual(3L, lingRow.Calls, "2 Magpie + 1 direct merged into single Ling row");

        // 项目归因必须将整场 4 次调用归到 HybridApp 且总账 100% 吻合
        var proj = AssertSingle(snap1.Analytics!.ProjectList, "Single attributed project");
        AssertEqual("HybridApp", proj.ProjectName, "HybridApp attribution");
        AssertEqual(snap1.TotalTokens, proj.TotalTokens, "Project total == Snapshot total");

        // 重启热加载 v4 索引缓存，结果必须完全一致
        using (var cache2 = new CollectorIndexCache(cachePath))
        {
            var svc2 = new TokenAggregatorService(paths, cache2);
            var snap2 = await svc2.RefreshAsync(TimeRangePreset.Today);
            AssertEqual(snap1.TotalTokens, snap2.TotalTokens, "Warm cache restart TotalTokens exact match");
            AssertEqual(snap1.TotalCalls, snap2.TotalCalls, "Warm cache restart TotalCalls exact match");
            AssertEqual(snap1.ReasoningTokens, snap2.ReasoningTokens, "Warm cache restart Reasoning exact match");
        }
    }

    /// <summary>
    /// 验证直连场景 cost-state 差额回补 + stats-cache.json 历史被清理日期守恒回退：
    /// 1) 直连无 Magpie 时，cost-state 将隐藏辅助调用与 0-usage 轮次精准补齐且不超算；
    /// 2) stats-cache.json 跳过已被 JSONL 覆盖的今日日期，仅还原历史被清理日期，且整数之和 100% 守恒。
    /// </summary>
    private static async Task TestClaudeCodeCostStateAndStatsCacheAsync()
    {
        using var dir = new TempDirectory();
        var projRoot = dir.CreateSubDir("claude_projects");
        var projDir = Path.Combine(projRoot, "D--Work-DirectOnly");
        Directory.CreateDirectory(projDir);
        var statsPath = Path.Combine(dir.Root, "stats-cache.json");

        var todayLocal = GetLocalNoon(DateTime.Now.Date);
        var todayKey = todayLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var day1Key = todayLocal.AddDays(-10).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var day2Key = todayLocal.AddDays(-9).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string Iso(DateTimeOffset dto) => dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

        var lines = new[]
        {
            // 包含 API Key 的首条用户提示词必须被屏蔽，避免泄露到会话标题
            JsonSerializer.Serialize(new
            {
                type = "user",
                sessionId = "sess-direct-cs",
                cwd = @"D:\Work\DirectOnly",
                timestamp = Iso(todayLocal.AddSeconds(-5)),
                message = new { role = "user", content = "API Key: sk-secret1234567890abcdef" }
            }),
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                sessionId = "sess-direct-cs",
                cwd = @"D:\Work\DirectOnly",
                timestamp = Iso(todayLocal),
                message = new
                {
                    id = "msg_qwen_1",
                    model = "qwen3-coder-plus",
                    usage = new { input_tokens = 1000, cache_read_input_tokens = 5000, cache_creation_input_tokens = 0, output_tokens = 200 }
                }
            }),
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                sessionId = "sess-direct-cs",
                cwd = @"D:\Work\DirectOnly",
                timestamp = Iso(todayLocal.AddSeconds(10)),
                message = new
                {
                    id = "msg_qwen_zero",
                    model = "qwen3-coder-plus",
                    usage = new { input_tokens = 0, output_tokens = 0 }
                }
            }),
            JsonSerializer.Serialize(new
            {
                type = "cost-state",
                sessionId = "sess-direct-cs",
                modelUsage = new Dictionary<string, object>
                {
                    ["qwen3-coder-plus"] = new
                    {
                        inputTokens = 3500,
                        cacheReadInputTokens = 12000,
                        cacheCreationInputTokens = 200,
                        outputTokens = 550,
                        thinkingTokens = 90
                    },
                    ["doubao-seed-code"] = new
                    {
                        inputTokens = 500,
                        cacheReadInputTokens = 1000,
                        cacheCreationInputTokens = 0,
                        outputTokens = 150,
                        thinkingTokens = 40
                    }
                }
            })
        };
        await File.WriteAllLinesAsync(Path.Combine(projDir, "sess-direct-cs.jsonl"), lines, Encoding.UTF8);

        var statsObj = new
        {
            version = 1,
            lastComputedDate = todayKey,
            dailyActivity = new[]
            {
                new { date = day1Key, messageCount = 10, sessionCount = 1, toolCallCount = 2 },
                new { date = day2Key, messageCount = 20, sessionCount = 2, toolCallCount = 4 },
                new { date = todayKey, messageCount = 100, sessionCount = 5, toolCallCount = 10 }
            },
            dailyModelTokens = new object[]
            {
                new { date = day1Key, tokensByModel = new Dictionary<string, long> { ["glm-4.7"] = 1000 } },
                new { date = day2Key, tokensByModel = new Dictionary<string, long> { ["glm-4.7"] = 3000 } },
                // 今日已被 JSONL 覆盖，必须跳过，避免重复污染 Today
                new { date = todayKey, tokensByModel = new Dictionary<string, long> { ["qwen3-coder-plus"] = 999999 } }
            },
            modelUsage = new Dictionary<string, object>
            {
                ["glm-4.7"] = new
                {
                    inputTokens = 3600,
                    outputTokens = 400,
                    cacheReadInputTokens = 8000,
                    cacheCreationInputTokens = 0
                },
                ["qwen3-coder-plus"] = new
                {
                    inputTokens = 900000,
                    outputTokens = 99999,
                    cacheReadInputTokens = 500000,
                    cacheCreationInputTokens = 0
                }
            }
        };
        await File.WriteAllTextAsync(statsPath, JsonSerializer.Serialize(statsObj), Encoding.UTF8);

        var svc = new TokenAggregatorService(dir.CreatePaths(claudeProjectsDir: projRoot, claudeStatsCachePath: statsPath));
        var today = await svc.RefreshAsync(TimeRangePreset.Today);
        var allTime = svc.QueryCached(TimeRangePreset.AllTime);

        // Today 应精确对齐 cost-state（且绝不被 stats-cache 里的 999999 污染）
        var cToday = AssertSingle(today.ByTool.Where(t => t.Tool == ToolSource.ClaudeCode), "Today ClaudeCode");
        AssertEqual(4_000L, cToday.UncachedInputTokens, "Today uncached matches cost-state (3500+500)");
        var directSession = AssertSingle(today.Analytics!.SessionList, "Direct session");
        AssertTrue(!directSession.Title.Contains("sk-", StringComparison.OrdinalIgnoreCase), "Sensitive key stripped from session title");
        AssertEqual("Claude Code · DirectOnly", directSession.Title, "Fallback to clean project title when prompt contains API key");
        AssertEqual(13_000L, cToday.CacheReadTokens, "Today cacheRead matches cost-state (12000+1000)");
        AssertEqual(200L, cToday.CacheWriteTokens, "Today cacheWrite matches cost-state");
        AssertEqual(700L, cToday.OutputTokens, "Today output matches cost-state (550+150)");
        AssertEqual(130L, cToday.ReasoningTokens, "Today reasoning matches cost-state (90+40)");

        // AllTime 应精确包含历史两天 glm-4.7 守恒总量（3600 in + 8000 cr + 400 out = 12000）
        var glmAll = AssertSingle(allTime.ByModel.Where(m => m.ModelName == "glm-4.7"), "Historical glm-4.7 restored");
        AssertEqual(3_600L, glmAll.UncachedInputTokens, "Historical glm-4.7 uncached conserved");
        AssertEqual(8_000L, glmAll.CacheReadTokens, "Historical glm-4.7 cacheRead conserved");
        AssertEqual(400L, glmAll.OutputTokens, "Historical glm-4.7 output conserved");
        AssertEqual(12_000L, allTime.Analytics!.UnknownHourTokens, "Historical stats-cache counted in UnknownHourTokens");
        AssertEqual(allTime.TotalTokens, allTime.Analytics.ByHour.Sum(h => h.TotalTokens) + allTime.Analytics.UnknownHourTokens, "Hour + UnknownHour invariant holds");
    }

    /// <summary>
    /// 验证 CodexConfigInspector 状态机 TOML 解析（BOM/多行数组/转义/根级 CODEX_CLI_PATH/profiles/自定义 base_url/auth.json）
    /// 及 CodexHealthStore 跨 effort 隔离与损坏回退。
    /// </summary>
    private static Task TestCodexHealthTomlAndStoreAsync()
    {
        // 包含 UTF-8 BOM、顶层多行数组（含嵌套方括号行）、双反斜杠+引号反转义、根级 CODEX_CLI_PATH 与 [profiles.work] 覆盖
        string toml = "\uFEFF" + """
            # leading comment
            CODEX_CLI_PATH = "C:\\Tools\\Root\\\"Quoted\"\\codex.exe"
            notify = [
              "C:\\notify.exe",
              ["nested-bracket-not-section"],
              "model = fake-inside-array"
            ]
            model = "gpt-6.2-sol" # inline comment
            model_reasoning_effort = "high"
            service_tier = "priority"
            profile = "work"

            [profiles.work]
            model = "gpt-6.3-astra"
            model_reasoning_effort = "medium"
            openai_base_url = "http://127.0.0.1:8787/v1"

            [mcp_servers.node_repl.env]
            CODEX_CLI_PATH = 'C:\Tools\Section\codex.exe'
            model = "ignored-in-section"
            """;

        CodexConfigInspector.ParseConfigToml(
            toml,
            out string model,
            out string effort,
            out string tier,
            out string provider,
            out string? cliPath,
            out bool hasCustomBaseUrl,
            out string activeProfile);

        AssertEqual("gpt-6.3-astra", model, "Profile overrides root model after multiline array");
        AssertEqual("medium", effort, "Profile overrides reasoning effort");
        AssertEqual("priority", tier, "Inherited root service tier");
        AssertEqual(string.Empty, provider, "Default empty provider");
        AssertEqual("work", activeProfile, "Parsed active profile");
        AssertTrue(hasCustomBaseUrl, "Detected custom openai_base_url in active profile");
        AssertEqual(@"C:\Tools\Root\""Quoted""\codex.exe".Replace("\"\"", "\""), cliPath, "Root CODEX_CLI_PATH priority and single-pass unescape");

        // 单趟反转义测试：字面量 \\\" 必须还原为 \"（而不是被二次吞成 "）
        AssertEqual("\\\"", CodexConfigInspector.UnquoteTomlString("\"\\\\\\\"\""), "Single-pass unescape preserves escaped backslash + quote");

        using var dir = new TempDirectory();
        // 验证 auth.json 三态识别且不依赖密钥明文
        string authChatgpt = Path.Combine(dir.Root, "auth-chatgpt.json");
        File.WriteAllText(authChatgpt, "{\"auth_mode\":\"chatgpt\",\"tokens\":{\"access_token\":\"redacted\"}}", Encoding.UTF8);
        AssertEqual("chatgpt", CodexConfigInspector.InspectAuthModeSafely(authChatgpt), "Detect chatgpt auth_mode");

        string authApiKey = Path.Combine(dir.Root, "auth-key.json");
        File.WriteAllText(authApiKey, "{\"OPENAI_API_KEY\":\"sk-dummy\"}", Encoding.UTF8);
        AssertEqual("api_key", CodexConfigInspector.InspectAuthModeSafely(authApiKey), "Detect api_key fallback");

        string storePath = Path.Combine(dir.Root, "codex-health-state.json");
        var store = new CodexHealthStore(storePath);

        var baseline = new CodexFullBloodBaseline(
            ModelName: "gpt-6.2-sol",
            ReasoningEffort: "high",
            SavedAt: DateTimeOffset.Now,
            ContextWindowTokens: 475_000,
            ReferenceProbeReasoningTokens: 260,
            ReferencePassiveReasoningShare: 0.58,
            ReferenceElapsedMs: 2400,
            SourceNote: "单元测试基线");
        AssertTrue(store.SaveBaseline(baseline), "SaveBaseline returns true");

        // 重建实例确认落盘与跨档位精确隔离标记
        var reloaded = new CodexHealthStore(storePath);
        var exact = reloaded.GetBaseline("gpt-6.2-sol", "high", out bool exactHit);
        AssertTrue(exact is not null && exactHit, "Reloaded exact effort baseline");
        AssertEqual(260L, exact!.ReferenceProbeReasoningTokens, "Baseline probe reasoning tokens");

        var fallback = reloaded.GetBaseline("gpt-6.2-sol", "low", out bool lowExactHit);
        AssertTrue(fallback is not null && !lowExactHit, "Cross-effort lookup reports isExactEffortMatch=false");
        AssertEqual(475_000L, reloaded.GetBaselineContextWindow("gpt-6.2-sol"), "Cross-effort window helper returns 475K");

        // 写入损坏 JSON 验证安全回退不抛异常
        File.WriteAllText(storePath, "{broken-json", Encoding.UTF8);
        var corruptRecovered = new CodexHealthStore(storePath);
        AssertTrue(corruptRecovered.GetBaseline("gpt-6.2-sol", "high") is null, "Corrupt store recovers cleanly");

        return Task.CompletedTask;
    }

    /// <summary>
    /// 验证 0 Token 被动健康分析器：
    /// 1) 连续 3 轮思考占比断崖触发 Suspected；
    /// 2) effort=none 与 effort=low（无同档基线）时不误报；
    /// 3) 上下文窗口由 475K 缩水至 128K 触发窗口缩水警告；
    /// 4) 短输出 (<24 tok) 被过滤且同毫秒/3 分钟内缓存归零均计入 CacheCliffCount。
    /// </summary>
    private static Task TestCodexPassiveHealthAnalyzerAsync()
    {
        var cfg = new CodexEffectiveConfig(
            Model: "gpt-6.2-sol",
            ReasoningEffort: "medium",
            ServiceTier: "priority",
            ModelProvider: string.Empty,
            AuthMode: "chatgpt",
            CodexExePath: null,
            ConfigPath: string.Empty,
            ConfigFound: true);

        var histRow = new ModelUsageRow(
            Tool: ToolSource.Codex,
            ToolDisplayName: "Codex",
            ModelName: "gpt-6.2-sol",
            ProviderHint: "OpenAI",
            Calls: 25,
            UncachedInputTokens: 20_000,
            CacheReadTokens: 180_000,
            CacheWriteTokens: 0,
            OutputTokens: 10_000,
            ReasoningTokens: 6_000); // 历史思考占比 60%

        long baseTs = DateTimeOffset.Now.AddMinutes(-8).ToUnixTimeMilliseconds();

        // 场景 A：连续 3 轮有效输出思考暴跌 + 同毫秒缓存断崖 + 短回复过滤
        var collapseSamples = new List<CodexPassiveTurnSample>
        {
            new(baseTs + 0, "sess-1", "gpt-6.2-sol", "medium", 475_000, 10_000, 8_000, 300, 180),
            new(baseTs + 0, "sess-1", "gpt-6.2-sol", "medium", 475_000, 12_000, 0, 200, 10),         // gapMs==0 cache cliff #1
            new(baseTs + 60_000, "sess-1", "gpt-6.2-sol", "medium", 475_000, 12_000, 6_000, 12, 0),  // short output <24 ignored
            new(baseTs + 90_000, "sess-1", "gpt-6.2-sol", "medium", 475_000, 12_000, 0, 220, 8),     // cache cliff #2
            new(baseTs + 120_000, "sess-1", "gpt-6.2-sol", "medium", 475_000, 12_000, 0, 240, 0),    // low reasoning #3
        };

        var collapseSummary = CodexPassiveHealthAnalyzer.EvaluateModelPassive(
            "gpt-6.2-sol", cfg, collapseSamples, histRow, 475_000, exactEffortBaseline: null);
        AssertEqual(CodexHealthLevel.Suspected, collapseSummary.Level, "Reasoning collapse triggers Suspected");
        AssertEqual("疑似缩水", collapseSummary.ShortStatus, "Collapse status label");
        AssertTrue(collapseSummary.ConsecutiveLowReasoningTurns >= 3, "Consecutive low turns >= 3");
        AssertEqual(2, collapseSummary.CacheCliffCount, "Same-ms and <3min cache cliffs both counted");

        // 场景 B：effort=none 与 effort=low（无同档基线）不得拿历史 high/medium 均值误报
        var effortNoneSamples = collapseSamples.Select(s => s with { Effort = "none" }).ToList();
        var noneSummary = CodexPassiveHealthAnalyzer.EvaluateModelPassive(
            "gpt-6.2-sol", cfg with { ReasoningEffort = "none" }, effortNoneSamples, histRow, 475_000, exactEffortBaseline: null);
        AssertEqual(CodexHealthLevel.Healthy, noneSummary.Level, "Explicit effort=none must not false-alarm");

        var effortLowSamples = collapseSamples.Select(s => s with { Effort = "low" }).ToList();
        var lowSummary = CodexPassiveHealthAnalyzer.EvaluateModelPassive(
            "gpt-6.2-sol", cfg with { ReasoningEffort = "low" }, effortLowSamples, histRow, 475_000, exactEffortBaseline: null);
        AssertEqual(CodexHealthLevel.Healthy, lowSummary.Level, "Explicit effort=low without low baseline must not false-alarm against high history");

        // 场景 C：上下文窗口由 475K 缩水到 128K
        var shrunkSamples = new List<CodexPassiveTurnSample>
        {
            new(baseTs + 0, "sess-2", "gpt-6.2-sol", "medium", 128_000, 5_000, 3_000, 300, 180),
            new(baseTs + 30_000, "sess-2", "gpt-6.2-sol", "medium", 128_000, 6_000, 4_000, 280, 170),
        };
        var shrunkSummary = CodexPassiveHealthAnalyzer.EvaluateModelPassive(
            "gpt-6.2-sol", cfg, shrunkSamples, histRow, 475_000, exactEffortBaseline: null);
        AssertEqual(CodexHealthLevel.Suspected, shrunkSummary.Level, "Context window shrink triggers Suspected");
        AssertEqual("窗口缩水", shrunkSummary.ShortStatus, "Window shrink status label");

        return Task.CompletedTask;
    }

    /// <summary>
    /// 验证单次复合微探针生成自洽性、v1/v2 JSONL 与错误事件解析、前置 {..} 干扰提取、
    /// 无基线思考归零直报 Degraded、小基数方差保护以及 Windows 代理/NO_PROXY 清洗。
    /// </summary>
    private static Task TestCodexMicroProbeAndVerdictAsync()
    {
        for (int seed = 1001; seed <= 1010; seed++)
        {
            var s1 = CodexRouteProbeService.GenerateMicroProbeSuite(seed);
            var s2 = CodexRouteProbeService.GenerateMicroProbeSuite(seed);
            AssertEqual(s1.Prompt, s2.Prompt, $"Deterministic prompt seed={seed}");
            AssertEqual(s1.ExpectedA, s2.ExpectedA, $"Deterministic A seed={seed}");
            AssertEqual(s1.ExpectedB, s2.ExpectedB, $"Deterministic B seed={seed}");
            AssertEqual(s1.ExpectedC, s2.ExpectedC, $"Deterministic C seed={seed}");
            AssertEqual(3, s1.ExpectedB.Length, $"ExpectedB length=3 seed={seed}");
            AssertTrue(!string.IsNullOrWhiteSpace(s1.ExpectedC), $"ExpectedC non-empty seed={seed}");
        }

        var suite = CodexRouteProbeService.GenerateMicroProbeSuite(20261226);

        // 1) 验证前置含花括号干扰的回答可精准提取真正的答案 JSON
        string noisyReply = $"Step {{1}} done. Result: ```json\n{{\"a\":{suite.ExpectedA},\"b\":\"{suite.ExpectedB}\",\"c\":\"{suite.ExpectedC}\"}}\n```";
        AssertTrue(CodexRouteProbeService.TryExtractProbeAnswers(noisyReply, out string ea, out string eb, out string ec), "Extract JSON despite leading braces");
        AssertEqual(suite.ExpectedA.ToString(CultureInfo.InvariantCulture), ea, "Extracted a");
        AssertEqual(suite.ExpectedB, eb, "Extracted b");
        AssertEqual(suite.ExpectedC, ec, "Extracted c");

        // 2) 验证 v2 JSONL 输出解析
        string v2Jsonl = string.Join('\n',
        [
            "{\"type\":\"thread.started\",\"thread_id\":\"th_001\"}",
            "{\"type\":\"item.completed\",\"item\":{\"type\":\"reasoning\",\"text\":\"thinking...\"}}",
            JsonSerializer.Serialize(new { type = "item.completed", item = new { type = "agent_message", text = noisyReply } }),
            "{\"type\":\"turn.completed\",\"usage\":{\"input_tokens\":11800,\"cached_input_tokens\":9200,\"output_tokens\":260,\"reasoning_output_tokens\":240}}"
        ]);

        var telemetry = CodexRouteProbeService.ParseCodexExecJsonl(v2Jsonl);
        AssertEqual(11_800L, telemetry.InputTokens, "Parsed v2 input tokens");
        AssertEqual(9_200L, telemetry.CachedInputTokens, "Parsed v2 cached input tokens");
        AssertEqual(260L, telemetry.OutputTokens, "Parsed v2 output tokens");
        AssertEqual(240L, telemetry.ReasoningTokens, "Parsed v2 reasoning tokens");
        AssertTrue(telemetry.SawReasoningItem, "Parsed v2 reasoning item flag");

        // 3) 验证 v1 rollout 格式、turn.failed 错误消息与 lastMessageFileText 优先覆盖
        string v1AndErr = string.Join('\n',
        [
            "{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"model_context_window\":475000,\"last_token_usage\":{\"input_tokens\":500,\"cached_input_tokens\":200,\"output_tokens\":90,\"reasoning_output_tokens\":60}}}}",
            "{\"type\":\"event_msg\",\"payload\":{\"type\":\"agent_message\",\"message\":\"old-msg\"}}",
            "{\"type\":\"turn.failed\",\"error\":{\"message\":\"upstream 429 rate limited\"}}"
        ]);
        var v1Parsed = CodexRouteProbeService.ParseCodexExecJsonl(v1AndErr, lastMessageFileText: "{\"a\":1,\"b\":\"XYZ\",\"c\":\"Jade\"}");
        AssertEqual(475_000L, v1Parsed.ObservedContextWindow, "Parsed v1 model_context_window");
        AssertEqual(60L, v1Parsed.ReasoningTokens, "Parsed v1 last_token_usage reasoning");
        AssertEqual("upstream 429 rate limited", v1Parsed.ErrorMessage, "Parsed turn.failed error");
        AssertEqual("{\"a\":1,\"b\":\"XYZ\",\"c\":\"Jade\"}", v1Parsed.ReplyText, "lastMessageFileText overrides stdout");

        var fullBaseline = new CodexFullBloodBaseline(
            ModelName: "gpt-6.2-sol",
            ReasoningEffort: "medium",
            SavedAt: DateTimeOffset.Now.AddHours(-2),
            ContextWindowTokens: 475_000,
            ReferenceProbeReasoningTokens: 250,
            ReferencePassiveReasoningShare: 0.55,
            ReferenceElapsedMs: 2200,
            SourceNote: "test");

        // 裁决 A：3/3 通过 + 思考 240 vs 基线 250 -> Healthy（且详情包含基线耗时对比）
        var healthyRes = CodexRouteProbeService.EvaluateProbeResult(
            "gpt-6.2-sol", "medium", "priority", "ChatGPT OAuth", suite, telemetry, 2100, fullBaseline, 475_000);
        AssertEqual(CodexHealthLevel.Healthy, healthyRes.Verdict, "Full-blood probe verdict Healthy");
        AssertTrue(healthyRes.DetailSummary.Contains("基线 2.2s", StringComparison.Ordinal), "ReferenceElapsedMs displayed in summary");

        // 裁决 B：无任何基线时，已知推理模型(gpt-6.2-sol)在 medium 档思考归零 -> 必须直接判 Degraded（绝不能判 Healthy 洗白）
        var zeroNoBaseTelemetry = telemetry with { ReasoningTokens = 0, SawReasoningItem = false };
        var zeroNoBaseRes = CodexRouteProbeService.EvaluateProbeResult(
            "gpt-6.2-sol", "medium", "priority", "ChatGPT OAuth", suite, zeroNoBaseTelemetry, 600, exactEffortBaseline: null, 475_000);
        AssertEqual(CodexHealthLevel.Degraded, zeroNoBaseRes.Verdict, "Zero reasoning on known reasoning model without baseline triggers Degraded");

        // 裁决 C：小基数基线（如 45 tok）面对自然随机波动（20 tok，3/3 全对）不误报黄灯
        var smallBase = fullBaseline with { ReferenceProbeReasoningTokens = 45 };
        var mildVarTelemetry = telemetry with { ReasoningTokens = 20 };
        var mildVarRes = CodexRouteProbeService.EvaluateProbeResult(
            "gpt-6.2-sol", "medium", "priority", "ChatGPT OAuth", suite, mildVarTelemetry, 1800, smallBase, 475_000);
        AssertEqual(CodexHealthLevel.Healthy, mildVarRes.Verdict, "Small-base normal variance does not false-alarm");

        // 裁决 D：大基数基线（250 tok）大幅跌落至 50 tok (20%, 差值 200 >= 35) -> Suspected
        var shrunkThinkTelemetry = telemetry with { ReasoningTokens = 50 };
        var shrunkThinkRes = CodexRouteProbeService.EvaluateProbeResult(
            "gpt-6.2-sol", "medium", "priority", "ChatGPT OAuth", suite, shrunkThinkTelemetry, 900, fullBaseline, 475_000);
        AssertEqual(CodexHealthLevel.Suspected, shrunkThinkRes.Verdict, "Large reasoning drop vs baseline triggers Suspected");

        // 裁决 E：逻辑翻车（答错 2 项）-> Degraded
        var badReplyTelemetry = telemetry with { ReplyText = "{\"a\":-999,\"b\":\"ZZZ\",\"c\":\"" + suite.ExpectedC + "\"}" };
        var badReplyRes = CodexRouteProbeService.EvaluateProbeResult(
            "gpt-6.2-sol", "medium", "priority", "ChatGPT OAuth", suite, badReplyTelemetry, 1900, fullBaseline, 475_000);
        AssertEqual(CodexHealthLevel.Degraded, badReplyRes.Verdict, "1/3 passed triggers Degraded");

        // 4) 验证 Windows 系统代理字符串与 NO_PROXY 清洗
        AssertEqual("http://127.0.0.1:7890", CodexRouteProbeService.NormalizeWindowsProxyServer("127.0.0.1:7890"), "Simple host:port proxy");
        AssertEqual("http://127.0.0.1:7891", CodexRouteProbeService.NormalizeWindowsProxyServer("http=127.0.0.1:7890;https=127.0.0.1:7891"), "Prefer https proxy entry");
        AssertEqual("socks5://127.0.0.1:1080", CodexRouteProbeService.NormalizeWindowsProxyServer("socks=127.0.0.1:1080"), "Socks proxy fallback");
        string cleanedNoProxy = CodexRouteProbeService.NormalizeWindowsProxyOverride("192.168.*;10.*;*.corp.local;<local>;intranet.lan");
        AssertEqual("localhost,127.0.0.1,::1,.corp.local,intranet.lan", cleanedNoProxy, "Strip unsupported suffix wildcards and normalize *.domain");

        return Task.CompletedTask;
    }

    /// <summary>
    /// 回归测试 CodexCollector.CollectRecentTurnSamples：
    /// 1) 最新修改的 5 个外部导入空样本文件不得挤占有效配额；
    /// 2) 会话首条 token_count 优先取 last_token_usage 而非历史累计 total_token_usage；
    /// 3) 提取 collaboration_mode.settings.reasoning_effort 且同会话切模型分桶保留。
    /// </summary>
    private static Task TestCodexCollectorTailSamplesAndFirstTurnAsync()
    {
        using var dir = new TempDirectory();
        string sessDir = dir.CreateSubDir("sessions");
        DateTime utcNow = DateTime.UtcNow;

        // 写入 1 个真实主力会话（时间较早，包含历史累计首条 total_token_usage 远大于单轮 last_token_usage）
        string mainFile = Path.Combine(sessDir, "rollout-main.jsonl");
        string t1 = utcNow.AddMinutes(-10).ToString("O", CultureInfo.InvariantCulture);
        string t2 = utcNow.AddMinutes(-9).ToString("O", CultureInfo.InvariantCulture);
        string[] mainLines =
        [
            "{\"type\":\"session_meta\",\"payload\":{\"id\":\"sess-main\",\"context_window\":475000}}",
            "{\"type\":\"turn_context\",\"payload\":{\"model\":\"gpt-6.2-sol\",\"collaboration_mode\":{\"settings\":{\"reasoning_effort\":\"high\"}}}}",
            // 首条：total 累计 50000 in / 4000 out，但本轮真实 last 仅 12000 in / 120 out / 80 reasoning
            BuildCodexTokenCountLine(t1, 50_000, 40_000, 0, 4_000, 100, 12_000, 9_000, 0, 120, 80),
            // 第二条：切到 gpt-6.3-astra，差分 in=2000, out=200, reasoning=140
            "{\"type\":\"turn_context\",\"payload\":{\"model\":\"gpt-6.3-astra\",\"effort\":\"medium\"}}",
            BuildCodexTokenCountLine(t2, 52_000, 41_500, 0, 4_200, 240, 2_000, 1_500, 0, 200, 140)
        ];
        File.WriteAllLines(mainFile, mainLines, Encoding.UTF8);
        File.SetLastWriteTimeUtc(mainFile, utcNow.AddMinutes(-5));

        // 写入 5 个更新修改时间的外部同步空样本文件（input_tokens=0, output_tokens=0），模拟本机 external-agent-import 场景
        for (int i = 0; i < 5; i++)
        {
            string emptyFile = Path.Combine(sessDir, $"rollout-ext-empty-{i}.jsonl");
            File.WriteAllLines(emptyFile,
            [
                "{\"type\":\"session_meta\",\"payload\":{\"id\":\"ext-" + i + "\"}}",
                "{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"total_token_usage\":{\"input_tokens\":0,\"output_tokens\":0,\"total_tokens\":88000}}}}"
            ], Encoding.UTF8);
            File.SetLastWriteTimeUtc(emptyFile, utcNow.AddSeconds(-i));
        }

        var collector = new CodexCollector(sessDir, Path.Combine(dir.Root, "missing-arch"));
        var samples = collector.CollectRecentTurnSamples(maxFiles: 4, maxSamplesPerFile: 10);

        AssertEqual(2, samples.Count, "Skipped all 5 empty import files and extracted both real turns");
        AssertEqual("gpt-6.2-sol", samples[0].ModelName, "First turn model");
        AssertEqual("high", samples[0].Effort, "Extracted effort from collaboration_mode.settings");
        AssertEqual(120L, samples[0].OutputTokens, "First turn uses last_token_usage (120), not cumulative total (4000)");
        AssertEqual(80L, samples[0].ReasoningTokens, "First turn reasoning from last_token_usage");
        AssertEqual(475_000L, samples[0].ContextWindowTokens, "Session context window preserved");
        AssertEqual("gpt-6.3-astra", samples[1].ModelName, "Second turn switched model");
        AssertEqual(200L, samples[1].OutputTokens, "Second turn delta output");
        AssertEqual(140L, samples[1].ReasoningTokens, "Second turn delta reasoning");

        return Task.CompletedTask;
    }

    /// <summary>
    /// 回归测试：
    /// 1) LockFullBloodBaseline 拦截 15 分钟内刚测出的 Degraded 探针，且绝不固化静态 256K 默认窗口；
    /// 2) CodexModelHealthView 45 分钟探针有效期自动过期回退被动状态；
    /// 3) BuildSnapshot 的 HUD 风险提权与 ModelBreakdownCard 临界宽度 S(920, dpi) 一致性。
    /// </summary>
    private static Task TestCodexBaselineLockExpiryAndUiWidthAsync()
    {
        using var dir = new TempDirectory();
        string cfgDir = dir.CreateSubDir("codex-home");
        File.WriteAllText(Path.Combine(cfgDir, "config.toml"), "model = \"gpt-6.2-sol\"\nmodel_reasoning_effort = \"medium\"\n", Encoding.UTF8);

        var inspector = new CodexConfigInspector(cfgDir);
        var store = new CodexHealthStore(Path.Combine(dir.Root, "health.json"));
        var probeSvc = new CodexRouteProbeService(inspector, store);
        DateTimeOffset now = DateTimeOffset.Now;

        // 1) 刚测出 Degraded 时锁定基线必须被拦截
        var badProbe = new CodexProbeResult(
            ProbedAt: now.AddMinutes(-3),
            RequestedModel: "gpt-6.2-sol",
            ConfiguredEffort: "medium",
            ServiceTier: "default",
            ChannelLabel: "ChatGPT OAuth",
            Succeeded: true,
            ErrorMessage: null,
            Verdict: CodexHealthLevel.Degraded,
            Headline: "路由异常",
            DetailSummary: "思考归零",
            ObservedContextWindow: 0,
            InputTokens: 500,
            CachedInputTokens: 0,
            OutputTokens: 40,
            ReasoningTokens: 0,
            ElapsedMs: 1200,
            PassedChecks: 1,
            TotalChecks: 3,
            Cases: Array.Empty<CodexProbeCaseResult>(),
            RawReplyPreview: "{}",
            UsedBaselineComparison: false,
            ReasoningRatioVsBaseline: null);

        var blocked = probeSvc.LockFullBloodBaseline("gpt-6.2-sol", passive: null, latestProbe: badProbe, nowOverride: now);
        AssertTrue(!blocked.Succeeded, "LockFullBloodBaseline rejects recent Degraded probe");

        // 2) 满血 Healthy 探针（ObservedContextWindow=0，无被动窗口）锁定时，ContextWindowTokens 必须为 0（绝不写入静态猜测 256K）
        var goodProbe = badProbe with
        {
            ProbedAt = now.AddMinutes(-2),
            Verdict = CodexHealthLevel.Healthy,
            Headline = "状态满血",
            ReasoningTokens = 65,
            PassedChecks = 3
        };
        var locked = probeSvc.LockFullBloodBaseline("gpt-6.2-sol", passive: null, latestProbe: goodProbe, nowOverride: now);
        AssertTrue(locked.Succeeded && locked.Baseline is not null, "Healthy probe locks baseline cleanly");
        AssertEqual(0L, locked.Baseline!.ContextWindowTokens, "No real observed window -> persist 0 instead of static 256K guess");
        AssertEqual(65L, locked.Baseline.ReferenceProbeReasoningTokens, "Persisted probe reasoning tokens");

        // 3) EffectiveLevel 45 分钟过期回退被动状态 + HUD 风险提权
        var suspectedPassive = new CodexPassiveHealthSummary(
            ModelName: "gpt-6.2-sol",
            Level: CodexHealthLevel.Suspected,
            ShortStatus: "疑似缩水",
            Reason: "思考占比暴跌",
            RecentReasoningShare: 0.05,
            HistoricalReasoningShare: 0.55,
            LatestContextWindow: 475_000,
            BaselineContextWindow: 475_000,
            RecentSampleCount: 4,
            ConsecutiveLowReasoningTurns: 4,
            CacheCliffCount: 0,
            LatestActivityAt: now.AddMinutes(-1));

        var view = new CodexModelHealthView(
            ModelName: "gpt-6.2-sol",
            EffectiveConfig: inspector.Inspect(),
            Passive: suspectedPassive,
            Baseline: locked.Baseline,
            LatestProbe: goodProbe,
            IsProbing: false);

        AssertEqual(CodexHealthLevel.Healthy, view.GetEffectiveLevelAt(now), "Fresh Healthy probe overrides passive within 45 min");
        AssertEqual(CodexHealthLevel.Suspected, view.GetEffectiveLevelAt(now.AddMinutes(50)), "Probe expires after 45 min and falls back to passive Suspected");

        // HUD 提权：记录一条非默认模型的 Degraded 探针，BuildSnapshot 的 HudIndicator 应自动提权告警
        store.RecordProbeResult(badProbe with { RequestedModel = "gpt-6.3-astra", ProbedAt = now.AddMinutes(-1) });
        var snap = CodexPassiveHealthAnalyzer.BuildSnapshot(
            inspector.Inspect(),
            allTimeSnapshot: null,
            todaySnapshot: null,
            recentSamples: Array.Empty<CodexPassiveTurnSample>(),
            store,
            probingModelName: null,
            nowOverride: now);
        AssertEqual(CodexHealthLevel.Degraded, snap.HudIndicator.Level, "HUD escalates to highest Degraded alert across Codex models");
        AssertEqual("gpt-6.3-astra", snap.HudIndicator.ModelName, "HUD points to degraded model");

        // 4) 临界宽度 S(920, dpi) 布局判定一致性（96/120/144/192 DPI）
        foreach (int dpi in new[] { 96, 120, 144, 192 })
        {
            int boundaryW = DarkPalette.S(920f, dpi);
            AssertTrue(ModelBreakdownCard.IsCompactDrawerWidth(boundaryW, dpi), $"Boundary width {boundaryW} at {dpi} DPI consistently compact");
            AssertTrue(!ModelBreakdownCard.IsCompactDrawerWidth(boundaryW + 1, dpi), $"Boundary width+1 at {dpi} DPI consistently wide");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// 回归验证新版「模型体检」工作台核心逻辑：
    /// 1) models_cache.json 解析与家族分类（Astra/Sol/Terra/Luna）、隐藏标志、标称窗口与支持档位；
    /// 2) 显式指定思考档位覆盖 config.toml 默认模型档位；
    /// 3) CodexHealthStore 支持 24 条跨模型历史、按 (model, effort) 精准查询、RemoveBaseline 与 ClearRecentProbes；
    /// 4) LockFullBloodBaseline(explicitEffort) 精准锁定指定档位基线；
    /// 5) ModelHealthPageView 在 1200x800 与 840x540 尺寸下完成数据绑定、跳转选型与布局零异常。
    /// </summary>
    private static Task TestCodexModelCatalogAndHealthPageAsync()
    {
        using var dir = new TempDirectory();
        var codexHome = dir.CreateSubDir("codex-home");
        File.WriteAllText(
            Path.Combine(codexHome, "config.toml"),
            """
            model = "gpt-6.2-sol"
            model_reasoning_effort = "medium"
            """,
            Encoding.UTF8);

        File.WriteAllText(
            Path.Combine(codexHome, "models_cache.json"),
            """
            {
              "models": [
                {
                  "slug": "gpt-6.3-astra",
                  "display_name": "GPT-6.3-Astra",
                  "visibility": "list",
                  "priority": 1,
                  "context_window": 272000,
                  "default_reasoning_level": "low",
                  "supported_reasoning_levels": [{"effort":"low"},{"effort":"medium"},{"effort":"high"},{"effort":"persistent"}]
                },
                {
                  "slug": "gpt-6.2-sol",
                  "display_name": "GPT-6.2-Sol",
                  "visibility": "list",
                  "priority": 2,
                  "context_window": 500000,
                  "default_reasoning_level": "low",
                  "supported_reasoning_levels": [{"effort":"low"},{"effort":"medium"},{"effort":"high"},{"effort":"xhigh"}]
                },
                {
                  "slug": "gpt-6.1-sol",
                  "display_name": "GPT-6.1-Sol",
                  "visibility": "list",
                  "priority": 3,
                  "context_window": 500000,
                  "default_reasoning_level": "low",
                  "supported_reasoning_levels": ["low","medium","high"]
                },
                {
                  "slug": "gpt-5.6-sol",
                  "display_name": "GPT-5.6-Sol",
                  "visibility": "hide",
                  "priority": 10,
                  "context_window": 272000,
                  "default_reasoning_level": "medium",
                  "supported_reasoning_levels": [{"effort":"low"},{"effort":"medium"}]
                }
              ]
            }
            """,
            Encoding.UTF8);

        var inspector = new CodexConfigInspector(codexHome);
        var cfg = inspector.Inspect();
        var catalog = inspector.LoadModelCatalog(cfg, ["gpt-6.2-sol", "gpt-5.4-legacy"]);

        AssertEqual(5, catalog.Count, "Catalog merges 4 cache models + 1 historical observed model");
        var sol62 = AssertSingle(catalog.Where(m => m.Slug == "gpt-6.2-sol"), "gpt-6.2-sol in catalog");
        AssertEqual("Sol", sol62.Family, "Sol family classification");
        AssertEqual(500_000L, sol62.ContextWindowTokens, "Official 500K window parsed");
        AssertTrue(sol62.IsConfiguredDefault, "Configured default model tagged");
        AssertTrue(!sol62.IsHidden, "Configured default model visible");

        var astra63 = AssertSingle(catalog.Where(m => m.Slug == "gpt-6.3-astra"), "gpt-6.3-astra in catalog");
        AssertEqual("Astra", astra63.Family, "Astra family classification");
        AssertTrue(astra63.SupportedReasoningLevels.Contains("persistent"), "Persistent effort parsed");

        var hidden56 = AssertSingle(catalog.Where(m => m.Slug == "gpt-5.6-sol"), "gpt-5.6-sol hidden");
        AssertTrue(hidden56.IsHidden, "visibility=hide marked hidden");

        // 2) 显式 overrideEffort 优先覆盖 config.toml 默认模型档位
        AssertEqual("high", CodexRouteProbeService.ResolveTargetEffort("gpt-6.2-sol", cfg, "high"), "Explicit effort overrides default model config effort");
        AssertEqual("medium", CodexRouteProbeService.ResolveTargetEffort("gpt-6.2-sol", cfg, null), "Null override falls back to config effort");

        // 3) Store 支持 24 条记录、按档位精准查找、清除基线与清空历史
        var store = new CodexHealthStore(Path.Combine(dir.Root, "health-v2.json"));
        var probeSvc = new CodexRouteProbeService(inspector, store);
        var now = DateTimeOffset.Now;

        for (int i = 0; i < 28; i++)
        {
            store.RecordProbeResult(new CodexProbeResult(
                ProbedAt: now.AddMinutes(-(28 - i)),
                RequestedModel: i % 2 == 0 ? "gpt-6.2-sol" : "gpt-6.1-sol",
                ConfiguredEffort: i == 26 ? "high" : "medium",
                ServiceTier: "default",
                ChannelLabel: "ChatGPT OAuth",
                Succeeded: true,
                ErrorMessage: null,
                Verdict: CodexHealthLevel.Healthy,
                Headline: "状态满血",
                DetailSummary: "3/3",
                ObservedContextWindow: 0,
                InputTokens: 200,
                CachedInputTokens: 0,
                OutputTokens: 90,
                ReasoningTokens: 70,
                ElapsedMs: 4200,
                PassedChecks: 3,
                TotalChecks: 3,
                Cases: Array.Empty<CodexProbeCaseResult>(),
                RawReplyPreview: "{}",
                UsedBaselineComparison: false,
                ReasoningRatioVsBaseline: null));
        }

        AssertEqual(24, store.GetRecentProbes().Count, "Store retains up to 24 recent probes for cross-model comparison");
        var latestHigh = store.GetLatestProbe("gpt-6.2-sol", "high");
        AssertTrue(latestHigh is not null && latestHigh.ConfiguredEffort == "high", "GetLatestProbe matches exact effort");

        // 4) 按显式档位锁定并清除基线
        var lockHigh = probeSvc.LockFullBloodBaseline("gpt-6.2-sol", passive: null, latestProbe: null, nowOverride: now, explicitEffort: "high");
        AssertTrue(lockHigh.Succeeded && lockHigh.Baseline is { ReasoningEffort: "high", ReferenceProbeReasoningTokens: 70 }, "LockFullBloodBaseline locks exact high effort probe");
        AssertTrue(store.RemoveBaseline("gpt-6.2-sol", "high"), "RemoveBaseline deletes target effort baseline");
        AssertTrue(store.GetBaseline("gpt-6.2-sol", "high") is null, "Removed baseline no longer returned");

        // 5) BuildSnapshot 携带完整 Catalog + RecentProbes，并驱动 ModelHealthPageView 宽/窄屏布局不抛异常
        var snap = CodexPassiveHealthAnalyzer.BuildSnapshot(
            cfg,
            allTimeSnapshot: null,
            todaySnapshot: null,
            recentSamples: Array.Empty<CodexPassiveTurnSample>(),
            store,
            probingModelName: null,
            nowOverride: now,
            catalogModels: catalog);
        AssertTrue(snap.Catalog.Count >= 4, "Snapshot includes parsed model catalog");
        AssertEqual(24, snap.Probes.Count, "Snapshot includes recent probes");

        using (var tip = new Tokra.UI.Controls.ThemedToolTip())
        using (var page = new ModelHealthPageView(tip))
        {
            page.UpdateCodexHealth(snap);
            page.Size = new Size(1160, 700);
            page.LayoutSections();
            page.SelectModelAndFocus("gpt-6.1-sol");
            AssertEqual("gpt-6.1-sol", page.SelectedModelSlug, "SelectModelAndFocus switches selected model");

            page.Size = new Size(800, 480);
            page.LayoutSections();
        }

        AssertTrue(store.ClearRecentProbes(), "ClearRecentProbes clears probe history");
        AssertEqual(0, store.GetRecentProbes().Count, "Probe history empty after clear");

        return Task.CompletedTask;
    }

    /// <summary>
    /// 回归验证：
    /// 1) 多次创建、切换全部主题并销毁 DetailDashboardForm（含 ModelHealthPageView 内嵌 TextBox）绝不销毁全局 Control.DefaultFont；
    /// 2) 销毁主窗体后再新建 TextBox 与再次创建 DetailDashboardForm（模拟点击悬浮窗二次打开主面板）不抛出 ArgumentException；
    /// 3) ModelHealthPageView 多次调用 ApplyTheme 后内部控件字体句柄仍有效。
    /// </summary>
    private static Task TestDashboardReopenPreservesDefaultFontAsync()
    {
        Exception? staError = null;
        var thread = new Thread(() =>
        {
            try
            {
                AppThemeSkin[] skins =
                [
                    AppThemeSkin.Obsidian,
                    AppThemeSkin.Terminal,
                    AppThemeSkin.Paper,
                    AppThemeSkin.SlateMist,
                    AppThemeSkin.WarmSand
                ];

                // 模拟：首次点击悬浮窗打开主面板 -> 切主题 -> 关闭释放内存 -> 再次点击悬浮窗重建主面板（循环 3 轮）
                for (int round = 0; round < 3; round++)
                {
                    using (var dashboard = new Tokra.UI.DetailDashboardForm(TimeRangePreset.Today, TokenUnitMode.Chinese))
                    {
                        foreach (AppThemeSkin skin in skins)
                        {
                            DarkPalette.ApplySkin(skin);
                            dashboard.ApplyTheme();
                        }

                        dashboard.SelectTab(DashboardTab.ModelHealth);
                        dashboard.ApplyTheme();
                        AssertTrue(System.Windows.Forms.Control.DefaultFont.Height > 0, $"DefaultFont valid inside round {round}");

                        // 校验 ModelHealthPageView 及所有子 TextBox 的 Font 均未失效
                        foreach (System.Windows.Forms.Control c in EnumerateDescendants(dashboard))
                        {
                            if (c is System.Windows.Forms.TextBox tb)
                            {
                                AssertTrue(tb.Font.Height > 0, $"TextBox font valid in round {round}");
                                AssertTrue(tb.PreferredHeight > 0, $"TextBox PreferredHeight valid in round {round}");
                            }
                        }

                        dashboard.AllowCloseForShutdown();
                    }

                    // 关闭主面板后，全局 DefaultFont 与全新 TextBox（及 WinForms ThreadExceptionDialog 依赖路径）必须仍完好
                    AssertTrue(System.Windows.Forms.Control.DefaultFont.Height > 0, $"DefaultFont valid after dispose round {round}");
                    using var probeTb = new System.Windows.Forms.TextBox();
                    AssertTrue(probeTb.PreferredHeight > 0, $"Fresh TextBox PreferredHeight valid after round {round}");
                }

                DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
            }
            catch (Exception ex)
            {
                staError = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (staError is not null)
        {
            throw new InvalidOperationException($"STA UI regression failed: {staError.GetType().Name}: {staError.Message}", staError);
        }

        return Task.CompletedTask;
    }

    private static IEnumerable<System.Windows.Forms.Control> EnumerateDescendants(System.Windows.Forms.Control root)
    {
        foreach (System.Windows.Forms.Control child in root.Controls)
        {
            yield return child;
            foreach (System.Windows.Forms.Control grand in EnumerateDescendants(child))
            {
                yield return grand;
            }
        }
    }

    private static DateTimeOffset GetLocalNoon(DateTime localDate)
    {
        var dt = DateTime.SpecifyKind(localDate.Date.AddHours(12), DateTimeKind.Local);
        return new DateTimeOffset(dt);
    }

    private static string BuildCodexTokenCountLine(
        string timestampIso,
        long totIn, long totCached, long totWrite, long totOut, long totReason,
        long lastIn, long lastCached, long lastWrite, long lastOut, long lastReason)
    {
        var obj = new
        {
            timestamp = timestampIso,
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = new
                {
                    total_token_usage = new
                    {
                        input_tokens = totIn,
                        cached_input_tokens = totCached,
                        cache_write_input_tokens = totWrite,
                        output_tokens = totOut,
                        reasoning_output_tokens = totReason,
                        total_tokens = totIn + totOut
                    },
                    last_token_usage = new
                    {
                        input_tokens = lastIn,
                        cached_input_tokens = lastCached,
                        cache_write_input_tokens = lastWrite,
                        output_tokens = lastOut,
                        reasoning_output_tokens = lastReason,
                        total_tokens = lastIn + lastOut
                    }
                }
            }
        };
        return JsonSerializer.Serialize(obj);
    }

    private static void AssertTrue(bool condition, string label)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Assertion failed ({label}): expected true.");
        }
    }

    private static void AssertEqual<T>(T expected, T actual, string label)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"Assertion failed ({label}): expected <{expected}>, actual <{actual}>.");
        }
    }

    private static void AssertNear(double expected, double actual, double epsilon, string label)
    {
        if (double.IsNaN(actual) || double.IsInfinity(actual) || Math.Abs(expected - actual) > epsilon)
        {
            throw new InvalidOperationException($"Assertion failed ({label}): expected <{expected}> ± {epsilon}, actual <{actual}>.");
        }
    }

    private static T AssertSingle<T>(IEnumerable<T> source, string label)
    {
        var list = source.ToList();
        if (list.Count != 1)
        {
            throw new InvalidOperationException($"Assertion failed ({label}): expected 1 item, found {list.Count}.");
        }
        return list[0];
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Root { get; }

        public TempDirectory()
        {
            Root = Path.Combine(Path.GetTempPath(), "TokraTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string CreateSubDir(string name)
        {
            var path = Path.Combine(Root, name);
            Directory.CreateDirectory(path);
            return path;
        }

        public DataSourcePaths CreatePaths(
            string? antigravityDir = null,
            string? codexSessionsDir = null,
            string? codexArchivedDir = null,
            string? dshLedgerPath = null,
            string? magpieUsagePath = null,
            string? antigravitySummariesDbPath = null,
            string? codexSessionIndexPath = null,
            string? claudeProjectsDir = null,
            string? claudeSessionsDir = null,
            string? claudeHistoryPath = null,
            string? claudeStatsCachePath = null)
        {
            return new DataSourcePaths
            {
                AntigravityConversationsDir = antigravityDir ?? Path.Combine(Root, "missing-agy"),
                AntigravitySummariesDbPath = antigravitySummariesDbPath ?? Path.Combine(Root, "missing-agy-summaries.db"),
                CodexSessionsDir = codexSessionsDir ?? Path.Combine(Root, "missing-codex"),
                CodexArchivedSessionsDir = codexArchivedDir ?? Path.Combine(Root, "missing-codex-arch"),
                CodexSessionIndexPath = codexSessionIndexPath ?? Path.Combine(Root, "missing-session-index.jsonl"),
                DshLedgerPath = dshLedgerPath ?? Path.Combine(Root, "missing-ledger.json"),
                MagpieUsagePath = magpieUsagePath ?? Path.Combine(Root, "missing-usage.jsonl"),
                ClaudeProjectsDir = claudeProjectsDir ?? Path.Combine(Root, "missing-claude-projects"),
                ClaudeSessionsDir = claudeSessionsDir ?? Path.Combine(Root, "missing-claude-sessions"),
                ClaudeHistoryPath = claudeHistoryPath ?? Path.Combine(Root, "missing-claude-history.jsonl"),
                ClaudeStatsCachePath = claudeStatsCachePath ?? Path.Combine(Root, "missing-claude-stats.json"),
            };
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
                // 忽略临时目录释放偶发锁竞争
            }
        }
    }

    /// <summary>
    /// 标准 Protobuf Wire Format 编码器（仅用于构造测试夹具）。
    /// </summary>
    private static class ProtoBuilder
    {
        public static byte[] Message(params byte[][] fields)
        {
            using var ms = new MemoryStream();
            foreach (var f in fields)
            {
                ms.Write(f, 0, f.Length);
            }
            return ms.ToArray();
        }

        public static byte[] Varint(int fieldNumber, long value)
        {
            using var ms = new MemoryStream();
            WriteVarint(ms, (ulong)((fieldNumber << 3) | 0));
            WriteVarint(ms, unchecked((ulong)value));
            return ms.ToArray();
        }

        public static byte[] Fixed64(int fieldNumber, ulong value)
        {
            using var ms = new MemoryStream();
            WriteVarint(ms, (ulong)((fieldNumber << 3) | 1));
            Span<byte> buf = stackalloc byte[8];
            BitConverter.TryWriteBytes(buf, value);
            ms.Write(buf);
            return ms.ToArray();
        }

        public static byte[] Bytes(int fieldNumber, byte[] payload)
        {
            using var ms = new MemoryStream();
            WriteVarint(ms, (ulong)((fieldNumber << 3) | 2));
            WriteVarint(ms, (ulong)payload.Length);
            ms.Write(payload, 0, payload.Length);
            return ms.ToArray();
        }

        public static byte[] String(int fieldNumber, string value)
            => Bytes(fieldNumber, Encoding.UTF8.GetBytes(value));

        public static byte[] Fixed32(int fieldNumber, uint value)
        {
            using var ms = new MemoryStream();
            WriteVarint(ms, (ulong)((fieldNumber << 3) | 5));
            Span<byte> buf = stackalloc byte[4];
            BitConverter.TryWriteBytes(buf, value);
            ms.Write(buf);
            return ms.ToArray();
        }

        private static void WriteVarint(Stream stream, ulong value)
        {
            while (value >= 0x80)
            {
                stream.WriteByte((byte)((value & 0x7F) | 0x80));
                value >>= 7;
            }
            stream.WriteByte((byte)value);
        }
    }

    /// <summary>
    /// 通过 Windows 系统原生 winsqlite3.dll 创建临时 Antigravity 测试数据库，零第三方依赖。
    /// </summary>
    private static class SqliteTestDb
    {
        private const int SQLITE_OK = 0;
        private const int SQLITE_DONE = 101;
        private const int SQLITE_OPEN_READWRITE = 0x00000002;
        private const int SQLITE_OPEN_CREATE = 0x00000004;
        private static readonly IntPtr SQLITE_TRANSIENT = new(-1);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr zVfs);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close_v2(IntPtr db);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr callback, IntPtr arg, out IntPtr errMsg);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void sqlite3_free(IntPtr ptr);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int nByte, out IntPtr stmt, IntPtr pzTail);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_int(IntPtr stmt, int index, int value);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_blob(IntPtr stmt, int index, byte[] value, int nBytes, IntPtr destructor);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_text(IntPtr stmt, int index, byte[] value, int nBytes, IntPtr destructor);

        public static void CreateAntigravitySummariesDb(
            string dbPath,
            IReadOnlyList<(string ConvId, string Title, string WorkspaceUrisJson, string AgentName)> rows)
        {
            var pathBytes = ToUtf8NullTerminated(dbPath);
            int rc = sqlite3_open_v2(pathBytes, out var db, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE, IntPtr.Zero);
            if (rc != SQLITE_OK || db == IntPtr.Zero)
            {
                throw new InvalidOperationException($"sqlite3_open_v2 failed with rc={rc} for {dbPath}");
            }

            try
            {
                Exec(db, """
                    CREATE TABLE conversation_summaries (
                        conversation_id text PRIMARY KEY,
                        title text NOT NULL DEFAULT "",
                        workspace_uris text NOT NULL DEFAULT "[]",
                        agent_name text NOT NULL DEFAULT ""
                    );
                    """);

                var sql = ToUtf8NullTerminated(
                    "INSERT INTO conversation_summaries (conversation_id, title, workspace_uris, agent_name) VALUES (?1, ?2, ?3, ?4);");
                foreach (var (convId, title, wsJson, agent) in rows)
                {
                    CheckOk(sqlite3_prepare_v2(db, sql, -1, out var stmt, IntPtr.Zero), "prepare summaries");
                    try
                    {
                        BindUtf8(stmt, 1, convId);
                        BindUtf8(stmt, 2, title);
                        BindUtf8(stmt, 3, wsJson);
                        BindUtf8(stmt, 4, agent);
                        int stepRc = sqlite3_step(stmt);
                        if (stepRc != SQLITE_DONE)
                        {
                            throw new InvalidOperationException($"sqlite3_step(summaries) returned {stepRc}");
                        }
                    }
                    finally
                    {
                        _ = sqlite3_finalize(stmt);
                    }
                }
            }
            finally
            {
                _ = sqlite3_close_v2(db);
            }
        }

        private static void BindUtf8(IntPtr stmt, int index, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            CheckOk(sqlite3_bind_text(stmt, index, bytes, bytes.Length, SQLITE_TRANSIENT), $"bind text {index}");
        }

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_step(IntPtr stmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_finalize(IntPtr stmt);

        public static void CreateAntigravityDb(
            string dbPath,
            IReadOnlyList<(int Idx, int StepType, byte[] Metadata)> steps,
            IReadOnlyList<(int Idx, byte[] Data)> genMetadatas)
        {
            var pathBytes = ToUtf8NullTerminated(dbPath);
            int rc = sqlite3_open_v2(pathBytes, out var db, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE, IntPtr.Zero);
            if (rc != SQLITE_OK || db == IntPtr.Zero)
            {
                throw new InvalidOperationException($"sqlite3_open_v2 failed with rc={rc} for {dbPath}");
            }

            try
            {
                Exec(db, """
                    CREATE TABLE steps (
                        idx integer PRIMARY KEY,
                        step_type integer NOT NULL DEFAULT 0,
                        status integer NOT NULL DEFAULT 0,
                        metadata blob
                    );
                    CREATE TABLE gen_metadata (
                        idx integer PRIMARY KEY,
                        data blob,
                        size integer NOT NULL DEFAULT 0
                    );
                    """);

                foreach (var (idx, stepType, metadata) in steps)
                {
                    InsertStep(db, idx, stepType, metadata);
                }

                foreach (var (idx, data) in genMetadatas)
                {
                    InsertGenMetadata(db, idx, data);
                }
            }
            finally
            {
                _ = sqlite3_close_v2(db);
            }
        }

        private static void Exec(IntPtr db, string sql)
        {
            int rc = sqlite3_exec(db, ToUtf8NullTerminated(sql), IntPtr.Zero, IntPtr.Zero, out var errMsg);
            if (rc != SQLITE_OK)
            {
                string msg = errMsg != IntPtr.Zero ? (Marshal.PtrToStringUTF8(errMsg) ?? $"rc={rc}") : $"rc={rc}";
                if (errMsg != IntPtr.Zero) sqlite3_free(errMsg);
                throw new InvalidOperationException($"sqlite3_exec failed: {msg}");
            }
        }

        private static void InsertStep(IntPtr db, int idx, int stepType, byte[] metadata)
        {
            var sql = ToUtf8NullTerminated("INSERT INTO steps (idx, step_type, metadata) VALUES (?1, ?2, ?3);");
            CheckOk(sqlite3_prepare_v2(db, sql, -1, out var stmt, IntPtr.Zero), "prepare steps");
            try
            {
                CheckOk(sqlite3_bind_int(stmt, 1, idx), "bind step idx");
                CheckOk(sqlite3_bind_int(stmt, 2, stepType), "bind step_type");
                CheckOk(sqlite3_bind_blob(stmt, 3, metadata, metadata.Length, SQLITE_TRANSIENT), "bind step metadata");
                int stepRc = sqlite3_step(stmt);
                if (stepRc != SQLITE_DONE)
                {
                    throw new InvalidOperationException($"sqlite3_step(steps) returned {stepRc}");
                }
            }
            finally
            {
                _ = sqlite3_finalize(stmt);
            }
        }

        private static void InsertGenMetadata(IntPtr db, int idx, byte[] data)
        {
            var sql = ToUtf8NullTerminated("INSERT INTO gen_metadata (idx, data, size) VALUES (?1, ?2, ?3);");
            CheckOk(sqlite3_prepare_v2(db, sql, -1, out var stmt, IntPtr.Zero), "prepare gen_metadata");
            try
            {
                CheckOk(sqlite3_bind_int(stmt, 1, idx), "bind gen idx");
                CheckOk(sqlite3_bind_blob(stmt, 2, data, data.Length, SQLITE_TRANSIENT), "bind gen data");
                CheckOk(sqlite3_bind_int(stmt, 3, data.Length), "bind gen size");
                int stepRc = sqlite3_step(stmt);
                if (stepRc != SQLITE_DONE)
                {
                    throw new InvalidOperationException($"sqlite3_step(gen_metadata) returned {stepRc}");
                }
            }
            finally
            {
                _ = sqlite3_finalize(stmt);
            }
        }

        private static void CheckOk(int rc, string op)
        {
            if (rc != SQLITE_OK)
            {
                throw new InvalidOperationException($"SQLite {op} failed with rc={rc}");
            }
        }

        private static byte[] ToUtf8NullTerminated(string text)
        {
            var utf8 = Encoding.UTF8.GetBytes(text);
            var result = new byte[utf8.Length + 1];
            Buffer.BlockCopy(utf8, 0, result, 0, utf8.Length);
            return result;
        }
    }
}
