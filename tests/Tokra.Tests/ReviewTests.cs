using System.Drawing;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using System.Xml.Linq;
using Tokra.Models;
using Tokra.Services;
using Tokra.Theme;
using Tokra.UI;
using Tokra.UI.Controls;
using Tokra.UI.Views;

namespace Tokra.Tests;

internal static partial class Program
{
    private const string DemoMeta = """{"type":"session_meta","payload":{"id":"demo-id","cwd":"D:\\TokraDemo"}}""";
    private const string DemoModel = """{"type":"turn_context","payload":{"model":"gpt-6.2-sol","effort":"high"}}""";
    private static readonly DateTimeOffset Noon = new(2026, 3, 20, 12, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 3, 20)));
    private static string CountLine(DateTimeOffset ts, long total, long last) =>
        BuildCodexTokenCountLine(ts.ToString("O"), total, 0, 0, 0, 0, last, 0, 0, 0, 0);

    private static async Task TestCopiesAsync()
    {
        using var dir = new TempDirectory();
        var active = dir.CreateSubDir("active");
        var archive = dir.CreateSubDir("archive");
        var file = Path.Combine(active, "a.jsonl");
        var copy = Path.Combine(archive, "copy.jsonl");
        string fork = """{"type":"session_meta","payload":{"id":"demo-id","forked_from_id":"parent"}}""";
        File.WriteAllLines(file, [fork, DemoModel, CountLine(Noon, 8000, 100)]);
        File.Copy(file, copy);
        var paths = dir.CreatePaths(codexSessionsDir: active, codexArchivedDir: archive);
        string index = Path.Combine(dir.Root, "cache.json");
        using (var cache = new CollectorIndexCache(index))
        {
            var svc = new TokenAggregatorService(paths, cache);
            var first = await svc.RefreshAsync(TimeRangePreset.AllTime);
            AssertEqual(100L, first.TotalTokens, "Only new fork tokens, no archive duplicate");
            string next = CountLine(Noon.AddMinutes(1), 8300, 300);
            File.AppendAllText(file, next[..60]);
            AssertEqual(100L, (await svc.RefreshAsync(TimeRangePreset.AllTime)).TotalTokens, "No partial count");
            File.AppendAllText(file, next[60..] + "\n");
            var combined = await svc.RefreshAsync(TimeRangePreset.AllTime);
            AssertEqual(400L, combined.TotalTokens, "Overlapping copy, new turn once");
            AssertEqual(1, combined.Analytics!.SessionList.Count, "One session");
            AssertEqual(2, svc.GetCodexRecentTurnSamples().Count, "Tail sampling shares parsed turns");
            File.WriteAllLines(copy, [DemoMeta, DemoModel, CountLine(Noon.AddMinutes(1), 8300, 300),
                CountLine(Noon.AddMinutes(2), 8500, 200)]);
            AssertEqual(600L, (await svc.RefreshAsync(TimeRangePreset.AllTime)).TotalTokens, "Partially overlapping cumulative records");
            AssertEqual(600L, (await svc.RefreshAsync(TimeRangePreset.AllTime)).TotalTokens, "Reuse merged result");
            File.Delete(copy);
            File.AppendAllText(file, CountLine(Noon.AddMinutes(2), 400, 50) + "\n");
            AssertEqual(450L, (await svc.RefreshAsync(TimeRangePreset.AllTime)).TotalTokens, "Counter reset");
            File.AppendAllText(file, CountLine(Noon.AddMinutes(3), 500, 100) + "\n");
            AssertEqual(550L, (await svc.RefreshAsync(TimeRangePreset.AllTime)).TotalTokens, "Append after reset");
        }
        using var warm = new CollectorIndexCache(index);
        var restored = await new TokenAggregatorService(paths, warm).RefreshAsync(TimeRangePreset.AllTime);
        AssertEqual(550L, restored.TotalTokens, "Hot restart");
        AssertEqual(4L, restored.TotalCalls, "Hot restart calls");
    }

    private static async Task TestLargeAppendAsync()
    {
        using var dir = new TempDirectory();
        var folder = dir.CreateSubDir("large");
        var file = Path.Combine(folder, "rollout-1.jsonl");
        var svc = new TokenAggregatorService(dir.CreatePaths(codexSessionsDir: folder));
        File.WriteAllLines(file, [DemoMeta, DemoModel, new string('x', 3 * 1024 * 1024), CountLine(Noon, 100, 100)]);
        var initial = await svc.RefreshAsync(TimeRangePreset.AllTime);
        AssertTrue(svc.LastRefreshHadHeavyParse && initial.TotalTokens == 100, "Initial large scan");
        File.AppendAllText(file, CountLine(Noon.AddMinutes(1), 200, 100) + "\n");
        var appended = await svc.RefreshAsync(TimeRangePreset.AllTime);
        AssertTrue(!svc.LastRefreshHadHeavyParse && appended.TotalTokens == 200, "Parse only appended bytes");
        AssertEqual(2, svc.GetCodexRecentTurnSamples().Count, "Both turns available after append");
        File.WriteAllLines(file, [DemoMeta, DemoModel, new string('x', 4 * 1024 * 1024), CountLine(Noon, 300, 300)]);
        var replaced = await svc.RefreshAsync(TimeRangePreset.AllTime);
        AssertTrue(svc.LastRefreshHadHeavyParse && replaced.TotalTokens == 300, "Replacement invalidates checkpoint");
    }

    private static async Task TestRotationAsync()
    {
        using var dir = new TempDirectory();
        string file = Path.Combine(dir.Root, "usage.jsonl");
        var paths = dir.CreatePaths(magpieUsagePath: file);
        var index = Path.Combine(dir.Root, "index.json");
        void Replace(int input, int stamp, int repeat = 1)
        {
            string Row(string agent) => JsonSerializer.Serialize(new { agent, t = Noon.ToString("O"), served = "test", @in = input });
            File.WriteAllLines(file, Enumerable.Repeat(new[] { Row("claude"), Row("dsh") }, repeat).SelectMany(l => l));
            File.SetLastWriteTimeUtc(file, Noon.UtcDateTime.AddMinutes(stamp));
        }
        using (var cache = new CollectorIndexCache(index))
        {
            var svc = new TokenAggregatorService(paths, cache);
            Replace(100, 0);
            AssertEqual(200L, (await svc.RefreshAsync(TimeRangePreset.AllTime)).TotalTokens, "Initial");
            Replace(700, 0);
            AssertEqual(1400L, (await svc.RefreshAsync(TimeRangePreset.AllTime)).TotalTokens, "Preserved timestamp replacement");
            Replace(900, 1);
            var snap = await svc.RefreshAsync(TimeRangePreset.AllTime);
            AssertEqual(1800L, snap.TotalTokens, "Same length, different stamp");
            AssertEqual(900L, svc.QueryCached(TimeRangePreset.AllTime, ToolSource.ClaudeCode).TotalTokens, "Claude rewrite");
        }
        using var warm = new CollectorIndexCache(index);
        var service = new TokenAggregatorService(paths, warm);
        Replace(300, 2, 2);
        AssertEqual(1200L, (await service.RefreshAsync(TimeRangePreset.AllTime)).TotalTokens, "Larger replacement, not append");
        Replace(100, 3);
        AssertEqual(200L, (await service.RefreshAsync(TimeRangePreset.AllTime)).TotalTokens, "Truncate");
    }

    private static CodexProbeResult Probe(string field)
    {
        var suite = CodexRouteProbeService.GenerateMicroProbeSuite(123);
        string reply = JsonSerializer.Serialize(new { a = suite.ExpectedA, b = suite.ExpectedB, c = suite.ExpectedC });
        var telemetry = CodexRouteProbeService.ParseCodexExecJsonl(
            "{\"type\":\"turn.completed\",\"usage\":{\"output_tokens\":85" + field + "}}", reply);
        return CodexRouteProbeService.EvaluateProbeResult("gpt-6.2-sol", "high", "default", "test", suite, telemetry, 1234, null, 0);
    }

    private static async Task TestMissingMetricsAsync()
    {
        AssertEqual(CodexHealthLevel.Unknown, Probe("").Verdict, "Missing reasoning is unknown");
        AssertEqual(CodexHealthLevel.Unknown, Probe(",\"reasoning_tokens\":null").Verdict, "Null is unknown");
        AssertEqual(CodexHealthLevel.Degraded, Probe(",\"output_tokens_details\":{\"reasoning_tokens\":0}").Verdict, "Explicit zero");
        AssertEqual(CodexHealthLevel.Healthy, Probe(",\"reasoning_output_tokens\":53").Verdict, "Reported positive");
        using var dir = new TempDirectory();
        string session = dir.CreateSubDir("sessions");
        var line = """{"type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":50,"output_tokens":100}}}}""";
        File.WriteAllLines(Path.Combine(session, "demo.jsonl"), [DemoMeta, DemoModel, line, line, line]);
        var svc = new TokenAggregatorService(dir.CreatePaths(codexSessionsDir: session));
        var snap = await svc.RefreshAsync(TimeRangePreset.AllTime);
        var store = new CodexHealthStore(Path.Combine(dir.Root, "health.json"));
        var health = CodexPassiveHealthAnalyzer.BuildSnapshot(CodexEffectiveConfig.Empty(""), snap, snap, svc.GetCodexRecentTurnSamples(), store);
        var passive = health.TryGetModel("gpt-6.2-sol")!.Passive!;
        AssertEqual(0L, passive.BaselineContextWindow, "Guesses excluded from history");
        AssertEqual(0, passive.RecentSampleCount, "Unreported reasoning excluded");
        var probe = new CodexRouteProbeService(new CodexConfigInspector(dir.Root), store);
        AssertTrue(!probe.LockFullBloodBaseline("gpt-6.2-sol", passive, null).Succeeded, "Do not lock static window");
    }

    private static async Task<TokenAggregatorService> DemoService(TempDirectory dir, AnalysisOptions? options = null)
    {
        var path = dir.CreateSubDir("sessions");
        File.WriteAllLines(Path.Combine(path, "demo.jsonl"), [DemoMeta, DemoModel,
            CountLine(Noon.AddDays(-500), 50, 50), CountLine(Noon.AddHours(-13), 150, 100), CountLine(Noon, 350, 200)]);
        var svc = new TokenAggregatorService(dir.CreatePaths(codexSessionsDir: path), null, options);
        await svc.RefreshAsync(TimeRangePreset.AllTime);
        return svc;
    }

    private static async Task TestPeriodsAsync()
    {
        using var dir = new TempDirectory();
        var svc = await DemoService(dir);
        var midnight = Noon.AddHours(-11.5);
        var day = DateOnly.FromDateTime(Noon.Date);
        var today = svc.QueryCachedAt(TimeRangePreset.Today, null, midnight);
        AssertEqual(0L, today.Analytics!.Rolling5HourTotalTokens, "No yesterday in today's window");
        var week = svc.QueryCachedAt(TimeRangePreset.Last7Days, null, midnight);
        AssertEqual(100L, week.Analytics!.Rolling5HourTotalTokens, "Yesterday in week window");
        AssertEqual(501, svc.QueryCachedAt(TimeRangePreset.AllTime, null, Noon).BudgetDays, "Calendar days including gaps");
        var custom = svc.QueryPeriod(day, day);
        AssertEqual(200L, custom.TotalTokens, "Custom date");
        AssertEqual(200L, custom.Analytics!.ProjectList.Single().TotalTokens, "Project date");
        AssertEqual(200L, svc.ProjectTrend(day, day, @"D:\TokraDemo").Single().Usage.TotalTokens, "Project filter");
        AssertEqual(0L, svc.QueryPeriod(day, day, ToolSource.Dsh).TotalTokens, "Custom tool filter");
        AssertEqual(100L, svc.Compare(day, day).TokenDelta, "Yesterday comparison");
        AssertTrue(svc.Compare(day.AddDays(-5), day.AddDays(-5)).TokenChange == null, "No divide by zero");
        var selected = Tokra.Program.SelectSnapshot(today, TimeRangePreset.Last7Days, ToolSource.ClaudeCode, svc);
        AssertEqual(TimeRangePreset.Last7Days, selected.Range, "Late refresh keeps selection");
        AssertTrue(selected.ToolFilter == ToolSource.ClaudeCode, "Late refresh keeps filter");
        var cached = custom with { UncachedInputTokens = 0, CacheReadTokens = 500 };
        AssertEqual("全部命中", cached.CacheReuseText, "All cached");
    }

    private static async Task TestOptionsAsync()
    {
        using var dir = new TempDirectory();
        string path = Path.Combine(dir.Root, "options.json");
        string? prior = Environment.GetEnvironmentVariable("CODEX_HOME");
        try
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", dir.Root);
            AssertEqual(Path.Combine(dir.Root, "sessions"), DataSourcePaths.CreateDefault().CodexSessionsDir, "Custom home");
            AssertEqual(dir.Root, new CodexConfigInspector().CodexHomeDir, "Shared inspector root");
        }
        finally { Environment.SetEnvironmentVariable("CODEX_HOME", prior); }
        var options = new AnalysisOptions
        {
            Prices = { ["GPT-6.2-Sol"] = new(20, 1, 2, 3) },
            CacheSeconds = { ["GPT-6.2-Sol"] = 600 },
            HudMetric = HudMetric.Cost, BudgetAlerts = true, CodexHome = dir.Root
        };
        options.Save(path);
        var saved = AnalysisOptions.Load(path);
        AssertEqual(HudMetric.Cost, saved.HudMetric, "HUD metric");
        AssertEqual(Path.Combine(dir.Root, "archived_sessions"), saved.ResolvePaths().CodexArchivedSessionsDir, "Archive");
        var svc = await DemoService(dir, saved);
        var snap = svc.QueryCachedAt(TimeRangePreset.AllTime, null, Noon);
        AssertEqual(600, snap.CacheTtlSeconds, "Model TTL");
        AssertEqual(PriceSource.Custom, snap.ByModel.Single().PriceSource, "Rate source");
        AssertNear(0.007, snap.EstimatedCostUsd, 1e-10, "Custom rate");
        AssertNear(snap.EstimatedCostUsd, snap.Analytics!.ProjectList.Single().EstimatedCostUsd, 1e-10, "Project rate");
        AssertEqual(PriceSource.Fallback, ModelPricingService.Estimate("mystery", "", 10, 0, 0, 0).Source, "Unknown rate");
        File.WriteAllText(path, """{"DefaultCacheSeconds":0}""");
        AssertTrue(AnalysisOptions.Load(path).Warning != null, "Malformed configuration warns");
    }

    private static async Task TestExportAsync()
    {
        using var dir = new TempDirectory();
        var svc = await DemoService(dir);
        var day = DateOnly.FromDateTime(Noon.Date);
        string csv = Path.Combine(dir.Root, "report.csv");
        string book = Path.Combine(dir.Root, "report.xlsx");
        void Export(string path) => UsageExport.Save(path, svc.QueryPeriod(day, day), svc.ProjectTrend(day, day),
            ProbePoint.History([Probe("")]), svc.Compare(day, day));
        Export(csv);
        AssertTrue(File.ReadAllLines(csv)[1].Contains("200"), "CSV total");
        bool rejected = false;
        try { Export(csv); } catch (IOException) { rejected = true; }
        AssertTrue(rejected, "Preserve existing export");
        Export(book);
        using var zip = ZipFile.OpenRead(book);
        AssertEqual(5, zip.Entries.Count(e => e.FullName.StartsWith("xl/worksheets/")), "Workbook tabs");
        foreach (var entry in zip.Entries)
        {
            using var stream = entry.Open();
            _ = XDocument.Load(stream);
        }
    }

    private static Task TestAlertsAsync()
    {
        var budget = new BudgetMonitor();
        var day = new DateOnly(2026, 1, 1);
        AssertEqual(80, budget.Check(day, 24, 30), "Reached 80%");
        AssertEqual(0, budget.Check(day, 26, 30), "No repeat");
        AssertEqual(100, budget.Check(day, 31, 30), "Reached 100%");
        AssertEqual(80, budget.Check(day.AddDays(1), 24, 30), "Next day reset");
        var p = Probe(",\"reasoning_tokens\":0");
        var history = ProbePoint.History([p, p with { ProbedAt = p.ProbedAt.AddMinutes(2) },
            p with { ProbedAt = p.ProbedAt.AddMinutes(3), ConfiguredEffort = "medium" }]);
        AssertEqual(2, history[1].ConsecutiveAlerts, "Repeat same effort");
        AssertEqual(1, history[2].ConsecutiveAlerts, "Effort isolated");
        return Task.CompletedTask;
    }

    private static Task TestNarrowHeaderAsync()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var form = new DetailDashboardForm(DateRangeSelection.AllTime, TokenUnitMode.Chinese);
                form.ShowInTaskbar = false;
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new Point(-30000, -30000);
                form.Show();

                // 模拟模型体检告警徽章点亮，检查侧栏所有导航与操作按钮在各分辨率下可操作
                form.SidebarNav.SetCodexAlert(DarkPalette.DangerRed, "模型异常测试");
                form.SidebarNav.SetSettingsAlert(true, "数据源告警测试");

                (int W, int H, bool ExpectCollapsed)[] sizes =
                [
                    (840, 540, true),
                    (880, 540, true),
                    (900, 600, true),
                    (1049, 700, false),
                    (1050, 700, false),
                    (1200, 800, false)
                ];

                foreach (var (width, height, expectCollapsed) in sizes)
                {
                    form.SelectTab(DashboardTab.Overview);
                    form.SetDateSelectionForCapture(DateRangeSelection.AllTime);
                    form.SetToolFilterWithoutNotify(null);
                    form.PrepareForCapture(width, height);

                    var sidebar = form.SidebarNav;
                    var header = form.HeaderBar;

                    AssertEqual(expectCollapsed, sidebar.IsCollapsed, $"Sidebar collapsed state at {width}x{height}");
                    AssertTrue(sidebar.ClientSize.Width >= 48 && sidebar.ClientSize.Height >= 400, $"Sidebar size valid at {width}x{height}");

                    // 校验全部 5 个主导航项及底部 3 个入口均位于侧栏客户区内、尺寸充足且互不重叠
                    var sideRects = new List<Rectangle>
                    {
                        sidebar.GetNavItemBounds(DashboardTab.Overview),
                        sidebar.GetNavItemBounds(DashboardTab.Heatmap),
                        sidebar.GetNavItemBounds(DashboardTab.Projects),
                        sidebar.GetNavItemBounds(DashboardTab.Share),
                        sidebar.GetNavItemBounds(DashboardTab.ModelHealth),
                        sidebar.GetMiniHudItemBounds(),
                        sidebar.GetThemeItemBounds(),
                        sidebar.GetSettingsItemBounds()
                    };
                    foreach (var r in sideRects)
                    {
                        AssertTrue(r.Width >= 28 && r.Height >= 26, $"Sidebar item clickable size at {width}x{height}: {r}");
                        AssertTrue(sidebar.ClientRectangle.Contains(r), $"Sidebar item within bounds at {width}x{height}: {r}");
                    }
                    for (int i = 0; i < sideRects.Count; i++)
                    {
                        for (int j = i + 1; j < sideRects.Count; j++)
                        {
                            AssertTrue(!sideRects[i].IntersectsWith(sideRects[j]), $"Sidebar items {i}&{j} no overlap at {width}x{height}");
                        }
                    }

                    // 校验顶栏日期、工具、刷新按钮可见且不越界不重叠；严禁出现孤立“全部”
                    var rangeBtn = header.RangeTriggerControl;
                    var toolBtn = header.ToolTriggerControl;
                    var refreshBtn = header.RefreshTriggerControl;
                    AssertTrue(rangeBtn.Visible && toolBtn.Visible && refreshBtn.Visible, $"Header main controls visible at {width}x{height}");
                    AssertTrue(rangeBtn.Text.Contains("全部时间", StringComparison.Ordinal) && !string.Equals(rangeBtn.Text.Trim(), "全部", StringComparison.Ordinal),
                        $"Range label says 全部时间 not bare 全部 at {width}: '{rangeBtn.Text}'");
                    AssertTrue(toolBtn.Text.Contains("全部工具", StringComparison.Ordinal) && !string.Equals(toolBtn.Text.Trim(), "全部", StringComparison.Ordinal),
                        $"Tool label says 全部工具 not bare 全部 at {width}: '{toolBtn.Text}'");

                    var visibleHeaderBtns = new[]
                    {
                        rangeBtn, toolBtn, header.UnitTriggerControl, header.ExportTriggerControl, header.OverflowTriggerControl, refreshBtn
                    }.Where(c => c.Visible).ToArray();
                    foreach (var c in visibleHeaderBtns)
                    {
                        AssertTrue(c.Width >= 24 && c.Height >= 24, $"Header button {c.Name}/{c.Text} clickable at {width}x{height}");
                        AssertTrue(c.Left >= 0 && c.Right <= header.ClientSize.Width, $"Header button inside width at {width}x{height}");
                    }
                    for (int i = 0; i < visibleHeaderBtns.Length; i++)
                    {
                        for (int j = i + 1; j < visibleHeaderBtns.Length; j++)
                        {
                            AssertTrue(!visibleHeaderBtns[i].Bounds.IntersectsWith(visibleHeaderBtns[j].Bounds),
                                $"Header buttons no overlap at {width}x{height}");
                        }
                    }

                    // 切换到模型体检页：统计日期与工具筛选必须自动隐藏
                    form.SelectTab(DashboardTab.ModelHealth);
                    header.LayoutChildren();
                    AssertTrue(!rangeBtn.Visible && !toolBtn.Visible, $"Health tab hides date/tool filters at {width}x{height}");
                }

                // 验证 DPI 缩放工具函数在 100%/125%/150%/200% 单调递增且合法
                int[] dpis = [96, 120, 144, 192];
                for (int i = 1; i < dpis.Length; i++)
                {
                    AssertTrue(DarkPalette.S(840f, dpis[i]) > DarkPalette.S(840f, dpis[i - 1]), $"DPI monotonic {dpis[i]}");
                    AssertTrue(DarkPalette.S(AppSidebarNav.AutoCollapseBreakpointLogicalWidth, dpis[i]) > DarkPalette.S(AppSidebarNav.AutoCollapseBreakpointLogicalWidth, dpis[i - 1]),
                        $"Sidebar collapse breakpoint DPI monotonic {dpis[i]}");
                }

                form.AllowCloseForShutdown();
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw failure;
        return Task.CompletedTask;
    }

    /// <summary>
    /// 覆盖交接文档第 6 节：
    /// 1) 8 种日期范围预设 + 跨年自定义日期含首尾与等长前周期对比；
    /// 2) AppSettingsStore 成对持久化 CustomFromDate/CustomToDate，单 Custom 或非法范围回退 Today；
    /// 3) 刷新中快速切换筛选，滞后刷新不覆盖最后一次选择；
    /// 4) 自定义日期标签不显示为“全部”。
    /// </summary>
    private static async Task TestDatePresetsCustomAndConcurrentSelectionAsync()
    {
        using var dir = new TempDirectory();
        var codexDir = dir.CreateSubDir("codex-crossyear");
        var d20251225 = new DateTimeOffset(2025, 12, 25, 11, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2025, 12, 25)));
        var d20251230 = new DateTimeOffset(2025, 12, 30, 14, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2025, 12, 30)));
        var d20260102 = new DateTimeOffset(2026, 1, 2, 16, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 1, 2)));

        File.WriteAllLines(Path.Combine(codexDir, "rollout-crossyear.jsonl"),
        [
            DemoMeta,
            DemoModel,
            CountLine(d20251225, 1000, 1000), // 前周期 (2025-12-21..2025-12-27)
            CountLine(d20251230, 2500, 1500), // 本期 1 (2025-12-28..2026-01-03)
            CountLine(d20260102, 4500, 2000)  // 本期 2
        ]);

        var svc = new TokenAggregatorService(dir.CreatePaths(codexSessionsDir: codexDir));
        await svc.RefreshAsync(TimeRangePreset.Today);

        DateOnly today = new(2026, 1, 10);
        // 核验 8 种日期范围解析
        var (yFrom, yTo) = new DateRangeSelection(DateRangeKind.Yesterday).ResolveBounds(today);
        AssertEqual(new DateOnly(2026, 1, 9), yFrom!.Value, "Yesterday from");
        AssertEqual(new DateOnly(2026, 1, 9), yTo!.Value, "Yesterday to");
        var (lmFrom, lmTo) = new DateRangeSelection(DateRangeKind.LastMonth).ResolveBounds(today);
        AssertEqual(new DateOnly(2025, 12, 1), lmFrom!.Value, "LastMonth across year start");
        AssertEqual(new DateOnly(2025, 12, 31), lmTo!.Value, "LastMonth across year end");

        // 跨年自定义 7 天（含首尾）
        var crossYearSel = DateRangeSelection.FromCustom(new DateOnly(2025, 12, 28), new DateOnly(2026, 1, 3));
        AssertTrue(crossYearSel.UsesQueryPeriod, "Custom range uses QueryPeriod");
        AssertTrue(!crossYearSel.GetDisplayLabel(today).Contains("全部", StringComparison.Ordinal), "Custom label never shows 全部");

        var bundle = Tokra.Program.QueryDashboardSelection(crossYearSel, null, svc, today);
        AssertEqual(3500L, bundle.Snapshot.TotalTokens, "Cross-year custom tokens (1500+2000)");
        AssertEqual(7, bundle.Snapshot.BudgetDays, "Cross-year inclusive budget days == 7");
        AssertTrue(bundle.Comparison is not null, "Cross-year comparison computed");
        AssertEqual(1000L, bundle.Comparison!.Previous.Tokens, "Previous 7-day period tokens");
        AssertEqual(2500L, bundle.Comparison.TokenDelta, "Cross-year delta == +2500");
        AssertNear(2.5, bundle.Comparison.TokenChange!.Value, 1e-9, "Cross-year +250% change ratio");

        // AllTime 无自然上一期 -> Comparison 为 null
        var allBundle = Tokra.Program.QueryDashboardSelection(DateRangeSelection.AllTime, null, svc, today);
        AssertTrue(allBundle.Comparison is null, "AllTime has null comparison");

        // 结束日晚于今日必须判非法
        AssertTrue(!DateRangeSelection.IsValidCustomRange(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 11), today),
            "Future custom end date rejected");

        // AppSettingsStore 成对持久化 Custom 日期 + 孤立 Custom 回退 Today
        string settingsPath = Path.Combine(dir.Root, "range-settings.json");
        var store = new AppSettingsStore(settingsPath);
        var s = store.Load();
        s.ApplyDateRangeSelection(crossYearSel);
        store.Save(s);
        var loadedSel = new AppSettingsStore(settingsPath).Load().GetDateRangeSelection(today);
        AssertEqual(DateRangeKind.Custom, loadedSel.Kind, "Persisted custom kind");
        AssertEqual(new DateOnly(2025, 12, 28), loadedSel.CustomFrom!.Value, "Persisted custom from");
        AssertEqual(new DateOnly(2026, 1, 3), loadedSel.CustomTo!.Value, "Persisted custom to");

        await File.WriteAllTextAsync(settingsPath, """{"LastRange":"Custom","DatePresetKey":"custom"}""", Encoding.UTF8);
        var fallbackSel = new AppSettingsStore(settingsPath).Load().GetDateRangeSelection(today);
        AssertEqual(DateRangeKind.Today, fallbackSel.Kind, "Orphan Custom falls back to Today");

        // 并发快速切换模拟：先刷新 Today，但用户期间已依次切到 Last7Days -> Custom -> Codex -> 全部工具
        var finalBundle = Tokra.Program.QueryDashboardSelection(crossYearSel, ToolSource.Codex, svc, today);
        AssertEqual(TimeRangePreset.Custom, finalBundle.Snapshot.Range, "Final selection keeps Custom");
        AssertEqual(ToolSource.Codex, finalBundle.Snapshot.ToolFilter, "Final selection keeps Codex filter");
        AssertEqual(3500L, finalBundle.Snapshot.TotalTokens, "Final selection matches Codex cross-year data");
    }

    /// <summary>
    /// 覆盖交接文档第 6 节：
    /// 1) 跨午夜 00:30 今日不含昨日；昨天有量今天无量时 Rolling5h 在今日快照中严格为 0（绝不显示占今日 100%）；
    /// 2) 上期为零时 TokenChange/CostChange 为 null；
    /// 3) 全缓存命中显示「全部命中」；
    /// 4) 非零 <$0.01 保留高精度费用；
    /// 5) Free 模型现有计费逻辑零改动（dsh deepseek-v4.1-flash-free 仍归并并计费，其他 -free 仍为免费）。
    /// </summary>
    private static async Task TestMidnightZeroTodaySmallCostAndFreePricingAsync()
    {
        using var dir = new TempDirectory();
        var codexDir = dir.CreateSubDir("codex-mid");
        string magpiePath = Path.Combine(dir.Root, "magpie-mid.jsonl");

        var dayBase = new DateTime(2026, 5, 10);
        var yest2300 = new DateTimeOffset(dayBase.AddDays(-1).AddHours(23), TimeZoneInfo.Local.GetUtcOffset(dayBase.AddDays(-1)));
        var today0030 = new DateTimeOffset(dayBase.AddMinutes(30), TimeZoneInfo.Local.GetUtcOffset(dayBase));

        // 昨天 23:00 有量，今天 00:30 无量
        File.WriteAllLines(Path.Combine(codexDir, "rollout-yest.jsonl"),
        [
            DemoMeta,
            DemoModel,
            BuildCodexTokenCountLine(yest2300.ToString("O"), 5000, 5000, 0, 200, 50, 5000, 5000, 0, 200, 50)
        ]);

        // dsh 昨日写入一笔小额 deepseek-v4.1-flash-free（验证 Free 模型既有归并计费规则 + 小于 $0.01 非零精度）
        File.WriteAllLines(magpiePath,
        [
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["t"] = yest2300.ToString("O"),
                ["agent"] = "dsh",
                ["provider"] = "opencode-zen-free",
                ["served"] = "deepseek-v4.1-flash-free",
                ["in"] = 2000,
                ["cache_read"] = 18000,
                ["cache_write"] = 0,
                ["out"] = 400,
                ["reasoning"] = 0,
                ["status"] = 200
            }),
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["t"] = yest2300.AddMinutes(1).ToString("O"),
                ["agent"] = "dsh",
                ["provider"] = "openrouter",
                ["served"] = "qwen3-coder-free",
                ["in"] = 1000,
                ["cache_read"] = 9000,
                ["cache_write"] = 0,
                ["out"] = 200,
                ["reasoning"] = 0,
                ["status"] = 200
            })
        ]);

        var svc = new TokenAggregatorService(dir.CreatePaths(codexSessionsDir: codexDir, magpieUsagePath: magpiePath));
        await svc.RefreshAsync(TimeRangePreset.AllTime);

        var todayMidnight = svc.QueryCachedAt(TimeRangePreset.Today, null, today0030);
        AssertEqual(0L, todayMidnight.TotalTokens, "Cross-midnight Today excludes yesterday");
        AssertEqual(0L, todayMidnight.Analytics!.Rolling5HourTotalTokens, "Zero-today snapshot has Rolling5Hour == 0 (never 100%)");

        DateOnly yestDate = DateOnly.FromDateTime(yest2300.LocalDateTime);
        var yestSnap = svc.QueryPeriod(yestDate, yestDate);
        var yestCmp = svc.Compare(yestDate, yestDate);
        AssertTrue(yestCmp.TokenChange is null && yestCmp.CostChange is null, "Zero previous period yields null change ratios");

        var flashRow = AssertSingle(yestSnap.ByModel.Where(m => m.Tool == ToolSource.Dsh && m.ModelName == "deepseek-v4.1-flash"),
            "deepseek-v4.1-flash-free merged to deepseek-v4.1-flash");
        AssertTrue(!flashRow.IsFreeModel && flashRow.EstimatedCostUsd > 0.0 && flashRow.EstimatedCostUsd < 0.01,
            "deepseek-v4.1-flash-free preserves existing paid pricing and sub-cent precision");

        var freeOther = AssertSingle(yestSnap.ByModel.Where(m => m.ModelName == "qwen3-coder-free"), "Other -free model");
        AssertTrue(freeOther.IsFreeModel && freeOther.EstimatedCostUsd == 0.0, "Other -free model remains free");

        var codexOnlyYest = svc.QueryPeriod(yestDate, yestDate, ToolSource.Codex);
        AssertEqual("全部命中", codexOnlyYest.CacheReuseText, "100% cache hit displays 全部命中");
    }

    /// <summary>
    /// 覆盖交接文档第 6 节：同名不同路径项目按 WorkspacePath 严格隔离会话与趋势，绘图补零且未归属项目不画虚构趋势。
    /// </summary>
    private static async Task TestSameNameProjectsTrendAndUnattributedAsync()
    {
        using var dir = new TempDirectory();
        var codexDir = dir.CreateSubDir("codex-dupname");
        string magpiePath = Path.Combine(dir.Root, "magpie-unattr.jsonl");

        const string wsA = @"C:\Alpha\Tokra";
        const string wsB = @"D:\Beta\Tokra";
        DateOnly d1 = new(2026, 4, 1);
        DateOnly d3 = new(2026, 4, 3);
        DateTimeOffset At(DateOnly d, int h) => new(d.ToDateTime(new TimeOnly(h, 0)), TimeZoneInfo.Local.GetUtcOffset(d.ToDateTime(TimeOnly.MinValue)));

        File.WriteAllLines(Path.Combine(codexDir, "rollout-a.jsonl"),
        [
            JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = "sid-alpha", cwd = wsA } }),
            DemoModel,
            CountLine(At(d1, 10), 1000, 1000),
            CountLine(At(d3, 10), 2500, 1500) // 中间 4/2 无记录，需由趋势图补零
        ]);
        File.WriteAllLines(Path.Combine(codexDir, "rollout-b.jsonl"),
        [
            JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = "sid-beta", cwd = wsB } }),
            DemoModel,
            CountLine(At(d1.AddDays(1), 11), 800, 800)
        ]);
        File.WriteAllLines(magpiePath,
        [
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["t"] = At(d1, 12).ToString("O"),
                ["agent"] = "dsh",
                ["provider"] = "demo",
                ["served"] = "deepseek-v4.1-flash",
                ["in"] = 500,
                ["cache_read"] = 1000,
                ["cache_write"] = 0,
                ["out"] = 100,
                ["status"] = 200
            })
        ]);

        var svc = new TokenAggregatorService(dir.CreatePaths(codexSessionsDir: codexDir, magpieUsagePath: magpiePath));
        await svc.RefreshAsync(TimeRangePreset.AllTime);

        var snap = svc.QueryPeriod(d1, d3);
        var namedProjects = snap.Analytics!.ProjectList.Where(p => !p.IsUnattributed).ToList();
        AssertEqual(2, namedProjects.Count, "Two same-name projects kept separate by WorkspacePath");

        var trendA = svc.ProjectTrend(d1, d3, wsA);
        var trendB = svc.ProjectTrend(d1, d3, wsB);
        AssertEqual(2, trendA.Count, "Project A active days (4/1 and 4/3)");
        AssertEqual(2500L, trendA.Sum(x => x.Usage.TotalTokens), "Project A isolated total");
        AssertEqual(1, trendB.Count, "Project B active days (4/2)");
        AssertEqual(800L, trendB.Sum(x => x.Usage.TotalTokens), "Project B isolated total");

        // UI 渲染与趋势展开测试（1200x800 & 840x540）
        Exception? uiErr = null;
        var sta = new Thread(() =>
        {
            try
            {
                using var tip = new ThemedToolTip();
                using var view = new ProjectsPageView(tip);
                view.Size = new Size(1160, 720);
                view.UpdateData(snap, TokenUnitMode.Chinese, "2026-04-01 至 2026-04-03", d1, d3, ws => svc.ProjectTrend(d1, d3, ws));
                AssertTrue(view.SelectProjectForCapture(wsA), "Select first same-name project");
                using (var bmp = new Bitmap(view.Width, view.Height)) view.DrawToBitmap(bmp, view.ClientRectangle);
                AssertTrue(view.SelectProjectForCapture(wsB), "Select second same-name project");
                view.Size = new Size(780, 480);
                view.LayoutSections();
                using (var bmpNarrow = new Bitmap(view.Width, view.Height)) view.DrawToBitmap(bmpNarrow, view.ClientRectangle);
            }
            catch (Exception ex) { uiErr = ex; }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        if (uiErr != null) throw uiErr;
    }

    /// <summary>
    /// 覆盖交接文档第 6 节：预算提醒、悬浮窗与托盘始终基于未按工具筛选的今日全工具总消耗。
    /// </summary>
    private static async Task TestBudgetAndHudToolFilterIsolationAsync()
    {
        using var dir = new TempDirectory();
        var codexDir = dir.CreateSubDir("codex-budget");
        var claudeProjRoot = dir.CreateSubDir("claude-budget");
        var claudeSub = Path.Combine(claudeProjRoot, "demo-proj");
        Directory.CreateDirectory(claudeSub);

        var todayNoon = GetLocalNoon(DateTime.Now.Date);
        // Codex 少量消耗（远低于 $30 日预算的 80%）
        File.WriteAllLines(Path.Combine(codexDir, "rollout-low.jsonl"),
        [
            DemoMeta,
            DemoModel,
            BuildCodexTokenCountLine(todayNoon.ToString("O"), 10_000, 0, 0, 500, 0, 10_000, 0, 0, 500, 0)
        ]);
        // Claude Code 高额消耗（claude-opus-4-6 大量输出，触发 >$24 即 >80% 日预算）
        File.WriteAllLines(Path.Combine(claudeSub, "s1.jsonl"),
        [
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                sessionId = "sid-high-cost",
                cwd = @"C:\Demo\HighCost",
                timestamp = todayNoon.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                message = new
                {
                    id = "msg_high_1",
                    model = "claude-opus-4-6",
                    usage = new { input_tokens = 2_000_000, cache_read_input_tokens = 0, cache_creation_input_tokens = 0, output_tokens = 500_000 }
                }
            })
        ]);

        var svc = new TokenAggregatorService(dir.CreatePaths(codexSessionsDir: codexDir, claudeProjectsDir: claudeProjRoot));
        await svc.RefreshAsync(TimeRangePreset.Today);

        // 界面筛选到 Codex 或无数据的 Antigravity
        var codexView = Tokra.Program.QueryDashboardSelection(DateRangeSelection.Today, ToolSource.Codex, svc);
        var agyView = Tokra.Program.QueryDashboardSelection(DateRangeSelection.Today, ToolSource.Antigravity, svc);
        var hudAndBudgetToday = svc.GetTodaySnapshot();

        AssertTrue(codexView.Snapshot.EstimatedCostUsd < 5.0, "Filtered Codex view spend is low");
        AssertEqual(0.0, agyView.Snapshot.EstimatedCostUsd, "Filtered Antigravity view spend is zero");
        AssertTrue(hudAndBudgetToday.EstimatedCostUsd >= 24.0, "Unfiltered GetTodaySnapshot includes all tools spend");

        var monitor = new BudgetMonitor();
        DateOnly today = hudAndBudgetToday.To ?? DateOnly.FromDateTime(DateTime.Today);
        int alert1 = monitor.Check(today, hudAndBudgetToday.EstimatedCostUsd, 30.0);
        AssertTrue(alert1 is 80 or 100, "Budget alert fires from unfiltered total even when UI filters single tool");
        AssertEqual(0, monitor.Check(today, hudAndBudgetToday.EstimatedCostUsd, 30.0), "Same day/threshold does not double-notify");
    }

    /// <summary>
    /// 覆盖交接文档第 6 节：
    /// 1) 损坏 analysis.json 防静默覆盖、非法路径/空费率拦截；
    /// 2) 无 Codex CLI + 缺失推理断线 + 45 分钟连续异常历史在 ModelHealthPageView 宽/窄屏稳定渲染；
    /// 3) 导出 CSV（UTF-8 BOM 与合计校验）与 5 表 XLSX（各表行数/非 Codex 排除体检/拒覆盖/失败无 .tmp 残留）；
    /// 4) 新版主窗体 3 次关闭重开 + 5 套皮肤切换 + 5 页签切换 + 弹窗渲染无 DefaultFont/GDI 异常。
    /// </summary>
    private static async Task TestSettingsExportHealthAndLifecycleAsync()
    {
        using var dir = new TempDirectory();

        // 1) 损坏 analysis.json 不被静默覆盖，非法路径/空模型名被拦截
        string badOptPath = Path.Combine(dir.Root, "analysis.json");
        const string brokenContent = "{ \"DefaultCacheSeconds\": 0, \"Prices\": { \"\": {} }";
        File.WriteAllText(badOptPath, brokenContent, Encoding.UTF8);
        var loadedBad = AnalysisOptions.Load(badOptPath);
        AssertTrue(!string.IsNullOrWhiteSpace(loadedBad.Warning), "Corrupt analysis.json surfaces Warning");
        AssertEqual(brokenContent, File.ReadAllText(badOptPath, Encoding.UTF8), "Load does not overwrite corrupt file");

        bool relativeRejected = false;
        try { new AnalysisOptions { CodexHome = "relative/path" }.Save(Path.Combine(dir.Root, "rel.json")); }
        catch (InvalidDataException) { relativeRejected = true; }
        AssertTrue(relativeRejected, "Relative path rejected by AnalysisOptions.Validate");

        // 2) 导出 CSV（UTF-8 BOM + 行数/合计）与 5 表 XLSX（校验工作表结构 + 非 Codex 单工具排除体检 + 禁覆盖 + 无 .tmp 残留）
        var svc = await DemoService(dir);
        var day = DateOnly.FromDateTime(Noon.Date);
        var snap = svc.QueryPeriod(day, day);
        var cmp = svc.Compare(day, day);
        var projects = svc.ProjectTrend(day, day);
        var probes = ProbePoint.History([
            Probe(""),
            Probe(",\"reasoning_tokens\":0"),
            Probe(",\"reasoning_tokens\":0") with { ProbedAt = Probe("").ProbedAt.AddMinutes(10) }
        ]);
        AssertTrue(probes[0].Reasoning is null, "Missing reasoning stays null in ProbePoint (gap in trend)");
        AssertEqual(0L, probes[1].Reasoning!.Value, "Explicit 0 reasoning preserved as 0");

        string csvPath = Path.Combine(dir.Root, "check.csv");
        UsageExport.Save(csvPath, snap, projects, probes, cmp);
        byte[] csvBytes = File.ReadAllBytes(csvPath);
        AssertTrue(csvBytes.Length >= 3 && csvBytes[0] == 0xEF && csvBytes[1] == 0xBB && csvBytes[2] == 0xBF, "CSV uses UTF-8 BOM");
        string[] csvLines = File.ReadAllLines(csvPath, Encoding.UTF8);
        AssertEqual(2, csvLines.Length, "CSV header + 1 active day row");
        AssertTrue(csvLines[1].Contains(",200,", StringComparison.Ordinal), "CSV row matches snapshot total tokens");

        // 同名文件拒绝覆盖且不留 .tmp
        bool overwriteBlocked = false;
        try { UsageExport.Save(csvPath, snap, projects, probes, cmp); }
        catch (IOException) { overwriteBlocked = true; }
        AssertTrue(overwriteBlocked, "Existing CSV cannot be overwritten");
        AssertEqual(0, Directory.GetFiles(dir.Root, "*.tmp").Length, "No leftover .tmp files after rejected overwrite");

        // 非 Codex 单工具导出不含体检记录，且 XLSX 含完整 5 张表
        string xlsxPath = Path.Combine(dir.Root, "check.xlsx");
        UsageExport.Save(xlsxPath, svc.QueryPeriod(day, day, ToolSource.Dsh), Array.Empty<ProjectDay>(), Array.Empty<ProbePoint>(), svc.Compare(day, day, ToolSource.Dsh));
        using (var zip = ZipFile.OpenRead(xlsxPath))
        {
            AssertEqual(5, zip.Entries.Count(e => e.FullName.StartsWith("xl/worksheets/", StringComparison.Ordinal)), "XLSX has 5 sheets");
            using var probeStream = zip.GetEntry("xl/worksheets/sheet5.xml")!.Open();
            var probeDoc = XDocument.Load(probeStream);
            XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            AssertEqual(1, probeDoc.Descendants(ns + "row").Count(), "Non-Codex export sheet5 has only header row (0 probes)");
        }

        // 3) UI STA 生命周期压测：SettingsDialog（含损坏警告不覆盖原文件）+ ExportDialog + 无 CLI 体检页 + 新主窗 3 轮开关与 5 套主题切换
        Exception? staErr = null;
        var sta = new Thread(() =>
        {
            try
            {
                using Icon appIcon = AppIconFactory.CreateAppIcon();
                AppThemeSkin[] skins = [AppThemeSkin.Obsidian, AppThemeSkin.Terminal, AppThemeSkin.Paper, AppThemeSkin.SlateMist, AppThemeSkin.WarmSand];

                // 设置工作台 5 分区 & 损坏警告不覆写原文件
                using (var settingsDlg = new SettingsDialog(loadedBad, new AppSettings(), snap, appIcon, SettingsSection.DataSources, isCodexProbing: true, onRescanRequested: null, saveAnalysisToDisk: false))
                {
                    settingsDlg.AnalysisOptionsPathOverride = badOptPath;
                    settingsDlg.StartPosition = FormStartPosition.Manual;
                    settingsDlg.Location = new Point(-30000, -30000);
                    settingsDlg.Show();
                    foreach (SettingsSection sec in Enum.GetValues<SettingsSection>())
                    {
                        settingsDlg.SelectSection(sec);
                        using var bmp = new Bitmap(settingsDlg.Width, settingsDlg.Height);
                        settingsDlg.DrawToBitmap(bmp, settingsDlg.ClientRectangle);
                    }
                    settingsDlg.Close();
                }
                AssertEqual(brokenContent, File.ReadAllText(badOptPath, Encoding.UTF8), "Opening/closing SettingsDialog preserves corrupt file");

                // 验证以非首页 initialSection (Pricing) 直接打开 SettingsDialog 时右侧卡片满宽展开，无 200px 塌缩重影
                using (var directPricingDlg = new SettingsDialog(new AnalysisOptions(), new AppSettings(), snap, appIcon, SettingsSection.Pricing, isCodexProbing: false, onRescanRequested: null, saveAnalysisToDisk: false))
                {
                    directPricingDlg.StartPosition = FormStartPosition.Manual;
                    directPricingDlg.Location = new Point(-30000, -30000);
                    directPricingDlg.Show();
                    Application.DoEvents();
                    var sectionHostsField = typeof(SettingsDialog).GetField("_sectionHosts", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var hosts = (System.Collections.IDictionary)sectionHostsField.GetValue(directPricingDlg)!;
                    var pricingHost = (Control)hosts[SettingsSection.Pricing]!;
                    AssertTrue(pricingHost.Width >= 500, $"Direct Pricing section host width expanded: {pricingHost.Width}");
                    int maxCardW = pricingHost.Controls.Cast<Control>().Where(c => c is Panel).Select(c => c.Width).DefaultIfEmpty(0).Max();
                    AssertTrue(maxCardW >= 460, $"Direct Pricing section card width expanded without collapse: {maxCardW}");
                    directPricingDlg.Close();
                }

                // 导出向导渲染
                using (var exportDlg = new ExportDialog("2026-03-20", day, day, ToolSource.Codex, snap, projects, probes, cmp, appIcon))
                {
                    exportDlg.StartPosition = FormStartPosition.Manual;
                    exportDlg.Location = new Point(-30000, -30000);
                    exportDlg.Show();
                    using var bmp = new Bitmap(exportDlg.Width, exportDlg.Height);
                    exportDlg.DrawToBitmap(bmp, exportDlg.ClientRectangle);
                    exportDlg.Close();
                }

                // 无 CLI + 缺失推理 + 连续异常的模型体检页渲染
                var noCliCfg = new CodexEffectiveConfig("gpt-6.2-sol", "high", "default", "openai", "chatgpt", null, "", true);
                var noCliHealth = new CodexHealthStateSnapshot(
                    noCliCfg,
                    new Dictionary<string, CodexModelHealthView>(StringComparer.OrdinalIgnoreCase),
                    new CodexHudHealthIndicator(CodexHealthLevel.Degraded, "gpt-6.2-sol", "疑似异常", "测试", false),
                    false,
                    null,
                    [new CodexCatalogModel("gpt-6.2-sol", "GPT-6.2-Sol", "Sol", false, 1, 500_000, "high", ["low", "medium", "high"], true, true)],
                    [Probe(""), Probe(",\"reasoning_tokens\":0")],
                    Array.Empty<CodexFullBloodBaseline>());

                // 新版完整主壳 3 轮创建 -> 切 5 皮肤 -> 切 5 页签 -> 销毁，确认 DefaultFont 与所有字体/控件零异常
                for (int round = 0; round < 3; round++)
                {
                    using (var form = new DetailDashboardForm(DateRangeSelection.FromCustom(day, day), TokenUnitMode.Chinese))
                    {
                        form.ShowInTaskbar = false;
                        form.StartPosition = FormStartPosition.Manual;
                        form.Location = new Point(-30000, -30000);
                        form.UpdateSnapshot(snap, cmp, ws => svc.ProjectTrend(day, day, ws));
                        form.UpdateCodexHealth(noCliHealth);
                        form.Show();

                        foreach (AppThemeSkin skin in skins)
                        {
                            DarkPalette.ApplySkin(skin);
                            form.ApplyTheme();
                        }

                        foreach (DashboardTab tab in Enum.GetValues<DashboardTab>())
                        {
                            form.SelectTab(tab);
                            form.PrepareForCapture(round == 0 ? 1200 : 840, round == 0 ? 800 : 540);
                        }

                        AssertTrue(Control.DefaultFont.Height > 0, $"DefaultFont healthy inside round {round}");
                        form.AllowCloseForShutdown();
                    }

                    AssertTrue(Control.DefaultFont.Height > 0, $"DefaultFont healthy after round {round}");
                    using var probeTb = new TextBox();
                    AssertTrue(probeTb.PreferredHeight > 0, $"New TextBox healthy after round {round}");
                }

                DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
            }
            catch (Exception ex) { staErr = ex; }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        if (staErr != null) throw staErr;
    }

    /// <summary>
    /// 回归测试 #41：严格模拟真实 ShowDashboard() 启动流程——
    /// 在 form.Show() 之前调用 ApplySavedWindowGeometry 与 UpdateSnapshot，然后仅调用 form.Show()
    /// （严禁调用 PrepareForCapture），验证总览页核心区块全满宽且不塌缩为 320px，
    /// 以及切遍 Heatmap / Projects（含选中项目展示趋势区）/ Share / ModelHealth 再切回 Overview 后均满宽正常。
    /// </summary>
    private static async Task TestRealShowPathOverviewFullWidthAndTabRoundTripAsync()
    {
        using var dir = new TempDirectory();
        var svc = await DemoService(dir);
        DateOnly day = DateOnly.FromDateTime(Noon.Date);
        var snap = svc.QueryPeriod(day, day);
        var cmp = svc.Compare(day, day);
        AssertTrue(snap.TotalTokens > 0, "Test snapshot has positive tokens");

        Exception? staErr = null;
        var sta = new Thread(() =>
        {
            try
            {
                static T GetPrivateField<T>(object target, string name)
                {
                    FieldInfo field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
                        ?? throw new InvalidOperationException($"Missing field {target.GetType().Name}.{name}");
                    return (T)(field.GetValue(target) ?? throw new InvalidOperationException($"Null field {name}"));
                }

                void AssertOverviewFullWidth(DetailDashboardForm form, OverviewPageView overview, string stage)
                {
                    var kpi = GetPrivateField<Control>(overview, "_kpiStrip");
                    var charts = GetPrivateField<Control>(overview, "_chartsRow");
                    var table = GetPrivateField<Control>(overview, "_modelTableCard");
                    int minFullWidth = overview.ClientSize.Width - DarkPalette.S(32f, form.DeviceDpi);

                    AssertTrue(overview.ClientSize.Width >= 600, $"{stage}: overview ClientSize.Width valid ({overview.ClientSize.Width})");
                    AssertTrue(kpi.Visible && kpi.Width >= minFullWidth,
                        $"{stage}: OverviewKpiStrip full width ({kpi.Width} >= {minFullWidth}, Vis={kpi.Visible})");
                    AssertTrue(charts.Visible && charts.Width >= minFullWidth,
                        $"{stage}: OverviewChartsRow full width ({charts.Width} >= {minFullWidth}, Vis={charts.Visible})");
                    AssertTrue(table.Visible && table.Width >= minFullWidth,
                        $"{stage}: ModelBreakdownCard full width ({table.Width} >= {minFullWidth}, Vis={table.Visible})");
                }

                // 场景 A：已保存窗口几何（1500x1000）+ Show() 之前 UpdateSnapshot（严禁 PrepareForCapture）
                using (var form = new DetailDashboardForm(DateRangeSelection.FromCustom(day, day), TokenUnitMode.Chinese, 100))
                {
                    form.ShowInTaskbar = false;
                    Rectangle work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
                    form.ApplySavedWindowGeometry(work.Left + 40, work.Top + 40, 1500, 1000, false);
                    form.StartPosition = FormStartPosition.Manual;
                    form.Location = new Point(-30000, -30000);
                    form.UpdateSnapshot(snap, cmp, ws => svc.ProjectTrend(day, day, ws));

                    form.Show();
                    Application.DoEvents();

                    var overview = GetPrivateField<OverviewPageView>(form, "_overviewView");
                    var projects = GetPrivateField<ProjectsPageView>(form, "_projectsView");

                    AssertOverviewFullWidth(form, overview, "InitialShow_Saved1500x1000");

                    // 切遍所有页签并在 Projects 页选中项目展示趋势区
                    form.SelectTab(DashboardTab.Heatmap);
                    Application.DoEvents();

                    form.SelectTab(DashboardTab.Projects);
                    Application.DoEvents();
                    AssertTrue(form.SelectProjectForCapture(@"D:\TokraDemo"), "Select project on Projects tab");
                    Application.DoEvents();

                    var projSection = GetPrivateField<Control>(projects, "_projectsSection");
                    var trendCard = GetPrivateField<Control>(projects, "_trendCard");
                    var sessionsCard = GetPrivateField<Control>(projects, "_sessionsCard");
                    int projMinFullWidth = projects.ClientSize.Width - DarkPalette.S(32f, form.DeviceDpi);
                    AssertTrue(projSection.Visible && projSection.Width >= projMinFullWidth,
                        $"Projects_Section full width ({projSection.Width} >= {projMinFullWidth})");
                    AssertTrue(trendCard.Visible && trendCard.Width >= projMinFullWidth,
                        $"Projects_TrendCard full width ({trendCard.Width} >= {projMinFullWidth})");
                    AssertTrue(sessionsCard.Visible && sessionsCard.Width >= projMinFullWidth,
                        $"Projects_SessionsCard full width ({sessionsCard.Width} >= {projMinFullWidth})");

                    form.SelectTab(DashboardTab.Share);
                    Application.DoEvents();

                    form.SelectTab(DashboardTab.ModelHealth);
                    Application.DoEvents();

                    // 模拟在非总览页后台刷新后再切回 Overview 与 Projects
                    form.UpdateSnapshot(snap, cmp, ws => svc.ProjectTrend(day, day, ws));
                    Application.DoEvents();

                    form.SelectTab(DashboardTab.Overview);
                    Application.DoEvents();
                    AssertOverviewFullWidth(form, overview, "ReturnToOverview_AfterTabCycleAndHiddenUpdate");

                    form.SelectTab(DashboardTab.Projects);
                    Application.DoEvents();
                    int projMinAfterReturn = projects.ClientSize.Width - DarkPalette.S(32f, form.DeviceDpi);
                    AssertTrue(trendCard.Visible && trendCard.Width >= projMinAfterReturn,
                        $"Projects_TrendCard full width after return ({trendCard.Width} >= {projMinAfterReturn})");

                    form.AllowCloseForShutdown();
                    form.Close();
                }

                // 场景 B：首次默认启动（无 ApplySavedWindowGeometry）+ Show() 之前 UpdateSnapshot
                using (var freshForm = new DetailDashboardForm(DateRangeSelection.FromCustom(day, day), TokenUnitMode.Chinese, 100))
                {
                    freshForm.ShowInTaskbar = false;
                    freshForm.StartPosition = FormStartPosition.Manual;
                    freshForm.Location = new Point(-30000, -30000);
                    freshForm.UpdateSnapshot(snap, cmp, ws => svc.ProjectTrend(day, day, ws));

                    freshForm.Show();
                    Application.DoEvents();

                    var freshOverview = GetPrivateField<OverviewPageView>(freshForm, "_overviewView");
                    AssertOverviewFullWidth(freshForm, freshOverview, "InitialShow_DefaultFresh");

                    freshForm.AllowCloseForShutdown();
                    freshForm.Close();
                }
            }
            catch (Exception ex) { staErr = ex; }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        if (staErr != null) throw staErr;
    }

    private static T GetNonPublicField<T>(object target, string name)
    {
        FieldInfo field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Missing field {target.GetType().Name}.{name}");
        return (T)(field.GetValue(target) ?? throw new InvalidOperationException($"Null field {target.GetType().Name}.{name}"));
    }

    private static object? GetNonPublicFieldOrNull(object target, string name)
    {
        FieldInfo field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Missing field {target.GetType().Name}.{name}");
        return field.GetValue(target);
    }

    /// <summary>
    /// 回归测试 #42：
    /// 1) 热力图 364 自然日零漏绘（Count == 364、首日 today-363、末日 today、无重复）；
    /// 2) 全历史节省冠军与当前统计范围节省冠军不同时，「最省钱主力模型」严格只取当前统计范围冠军；
    /// 3) 含 .jsonl.zst 跳过归档 Note 时触发覆盖度警示胶囊，且点击触发 OpenDataSourcesRequested，并与主窗壳联调接线连通。
    /// </summary>
    private static Task TestHeatmap364DaysRangeTopModelAndZstAlertAsync()
    {
        Exception? staErr = null;
        var sta = new Thread(() =>
        {
            try
            {
                DateOnly today = DateOnly.FromDateTime(DateTime.Now.Date);
                DateOnly start364 = today.AddDays(-363);
                int todayYmd = today.Year * 10000 + today.Month * 100 + today.Day;
                int startYmd = start364.Year * 10000 + start364.Month * 100 + start364.Day;

                var dailyHistory = new[]
                {
                    new DailyBucketSummary(startYmd, start364.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        Calls: 4, UncachedInputTokens: 5_000, CacheReadTokens: 45_000, CacheWriteTokens: 0,
                        OutputTokens: 1_000, ReasoningTokens: 200, AntigravityTokens: 0, CodexTokens: 51_000, DshTokens: 0,
                        EstimatedCostUsd: 0.25, CacheSavedUsd: 0.90),
                    new DailyBucketSummary(todayYmd, today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        Calls: 6, UncachedInputTokens: 8_000, CacheReadTokens: 92_000, CacheWriteTokens: 0,
                        OutputTokens: 2_000, ReasoningTokens: 400, AntigravityTokens: 0, CodexTokens: 102_000, DshTokens: 0,
                        EstimatedCostUsd: 0.45, CacheSavedUsd: 1.80)
                };

                // Analytics.TopSavingModel 是全历史冠军（claude-opus-4-6, $99.90），但当日统计范围 ByModel 中只有 gpt-5.3-codex（$1.80）与 deepseek-v4（$0.40）
                var analytics = AnalyticsSummary.Empty with
                {
                    EstimatedCostUsd = 0.45,
                    CacheSavedUsd = 1.80,
                    DailyHistory = dailyHistory,
                    RangeDailySeries = [dailyHistory[1]],
                    LongestStreakDays = 2,
                    CurrentStreakDays = 1,
                    PeakDay = dailyHistory[1],
                    TopSavingModelName = "claude-opus-4-6",
                    TopSavingModelSavedUsd = 99.90,
                    TopSavingModelCacheRate = 0.96
                };

                var byModelToday = new[]
                {
                    new ModelUsageRow(ToolSource.Codex, "Codex", "gpt-5.3-codex", "OpenAI",
                        Calls: 4, UncachedInputTokens: 6_000, CacheReadTokens: 74_000, CacheWriteTokens: 0,
                        OutputTokens: 1_500, ReasoningTokens: 300, EstimatedCostUsd: 0.35, CacheSavedUsd: 1.80),
                    new ModelUsageRow(ToolSource.Dsh, "dsh", "deepseek-v4", "DeepSeek",
                        Calls: 2, UncachedInputTokens: 2_000, CacheReadTokens: 18_000, CacheWriteTokens: 0,
                        OutputTokens: 500, ReasoningTokens: 100, EstimatedCostUsd: 0.10, CacheSavedUsd: 0.40)
                };

                var diags = new[]
                {
                    new SourceDiagnostic(ToolSource.Antigravity, @"C:\demo\agy", 3, 20, 5, true, "正常"),
                    new SourceDiagnostic(ToolSource.Codex, @"C:\demo\codex", 12, 180, 9, true, "已跳过 3 个 .jsonl.zst 压缩归档"),
                    new SourceDiagnostic(ToolSource.Dsh, @"C:\demo\dsh", 1, 15, 2, true, "正常"),
                    new SourceDiagnostic(ToolSource.ClaudeCode, @"C:\demo\claude", 2, 10, 3, true, "正常")
                };

                var snap = new TokenSnapshot(
                    TimeRangePreset.Today,
                    DateTimeOffset.Now,
                    TotalElapsedMs: 19,
                    TotalCalls: 6,
                    UncachedInputTokens: 8_000,
                    CacheReadTokens: 92_000,
                    CacheWriteTokens: 0,
                    OutputTokens: 2_000,
                    ReasoningTokens: 400,
                    ByTool:
                    [
                        new ToolSummary(ToolSource.Antigravity, "Antigravity", 0, 0, 0, 0, 0, 0),
                        new ToolSummary(ToolSource.Codex, "Codex", 4, 6_000, 74_000, 0, 1_500, 300, 0.35, 1.80),
                        new ToolSummary(ToolSource.Dsh, "dsh", 2, 2_000, 18_000, 0, 500, 100, 0.10, 0.40),
                        new ToolSummary(ToolSource.ClaudeCode, "Claude Code", 0, 0, 0, 0, 0, 0)
                    ],
                    ByModel: byModelToday,
                    Diagnostics: diags,
                    Warnings: Array.Empty<string>(),
                    Analytics: analytics,
                    From: today,
                    To: today);

                using var tip = new ThemedToolTip();
                using var view = new HeatmapPageView(tip) { Size = new Size(1160, 720) };
                int openSourcesCount = 0;
                view.OpenDataSourcesRequested += () => openSourcesCount++;
                view.UpdateData(snap, TokenUnitMode.Chinese, "今日", today, today);

                // 1) 364 自然日零漏绘
                IReadOnlyList<DateOnly> renderedDates = view.GetRenderedDatesForTest();
                AssertEqual(364, renderedDates.Count, "Heatmap rendered dates count must be exactly 364");
                AssertEqual(start364, renderedDates[0], "Heatmap first rendered date must be today - 363");
                AssertEqual(today, renderedDates[^1], "Heatmap last rendered date must be today");
                AssertEqual(364, renderedDates.Distinct().Count(), "Heatmap rendered dates must contain no duplicates");

                // 2) 最省钱主力模型严格取当前范围冠军（gpt-5.3-codex），绝不误用全历史冠军（claude-opus-4-6）
                var topModelCard = GetNonPublicField<Control>(view, "_topModelCard");
                string topModelValue = GetNonPublicField<string>(topModelCard, "_value");
                AssertEqual("gpt-5.3-codex", topModelValue, "Top saving model must reflect current scope champion, not all-time champion");

                // 3) 含 .jsonl.zst Note 触发警示胶囊，点击精确触发 OpenDataSourcesRequested
                var matrixCard = GetNonPublicField<Control>(view, "_matrixCard");
                using (var bmp = new Bitmap(matrixCard.Width, matrixCard.Height))
                {
                    matrixCard.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                }

                AssertTrue(GetNonPublicField<bool>(matrixCard, "_hasDiagAlert"), ".jsonl.zst skip note must activate coverage alert pill");
                string alertText = GetNonPublicField<string>(matrixCard, "_diagAlertText");
                AssertTrue(alertText.Contains(".jsonl.zst", StringComparison.OrdinalIgnoreCase) && alertText.Contains('3'),
                    $"Alert text should mention 3 .jsonl.zst archives: {alertText}");

                RectangleF alertRect = GetNonPublicField<RectangleF>(matrixCard, "_diagAlertRect");
                AssertTrue(!alertRect.IsEmpty && alertRect.Width > 20f && alertRect.Height > 10f, "Alert pill hit rect must be computed on paint");

                MethodInfo onClick = matrixCard.GetType().GetMethod("OnMouseClick", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("Missing ContributionMatrixCard.OnMouseClick");
                int cx = (int)Math.Round(alertRect.X + alertRect.Width * 0.5f);
                int cy = (int)Math.Round(alertRect.Y + alertRect.Height * 0.5f);
                onClick.Invoke(matrixCard, [new MouseEventArgs(MouseButtons.Left, 1, cx, cy, 0)]);
                AssertEqual(1, openSourcesCount, "Clicking .jsonl.zst alert pill must raise OpenDataSourcesRequested");

                // 4) 核验主窗体 DetailDashboardForm 事件联调接线：_heatmapView.OpenDataSourcesRequested -> OpenSettingsRequested(DataSources)
                using var form = new DetailDashboardForm(DateRangeSelection.Today, TokenUnitMode.Chinese);
                form.ShowInTaskbar = false;
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new Point(-30000, -30000);
                string? openedSection = null;
                form.OpenSettingsRequested += sec => openedSection = sec;
                var formHeatmap = GetNonPublicField<HeatmapPageView>(form, "_heatmapView");
                var formMatrix = GetNonPublicField<Control>(formHeatmap, "_matrixCard");
                formHeatmap.Size = new Size(1120, 680);
                formHeatmap.UpdateData(snap, TokenUnitMode.Chinese, "今日", today, today);
                using (var bmp2 = new Bitmap(formMatrix.Width, formMatrix.Height))
                {
                    formMatrix.DrawToBitmap(bmp2, new Rectangle(0, 0, bmp2.Width, bmp2.Height));
                }
                RectangleF formAlertRect = GetNonPublicField<RectangleF>(formMatrix, "_diagAlertRect");
                onClick.Invoke(formMatrix, [new MouseEventArgs(MouseButtons.Left, 1,
                    (int)Math.Round(formAlertRect.X + formAlertRect.Width * 0.5f),
                    (int)Math.Round(formAlertRect.Y + formAlertRect.Height * 0.5f), 0)]);
                AssertEqual(SettingsSectionKeys.DataSources, openedSection, "DetailDashboardForm must wire heatmap OpenDataSourcesRequested to DataSources settings");
                form.AllowCloseForShutdown();
            }
            catch (Exception ex) { staErr = ex; }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        if (staErr != null) throw staErr;
        return Task.CompletedTask;
    }

    /// <summary>
    /// 回归测试 #43：损坏 settings.json 防静默覆盖：
    /// 1) Load() 后 LastLoadFailed == true，返回默认设置；
    /// 2) 默认 Save(settings) 抛出 InvalidOperationException 且损坏文件内容字节级未改；
    /// 3) 显式 allowOverwriteCorrupted: true 先生成 .corrupt.*.bak 备份再原子覆盖并清除失败标记。
    /// </summary>
    private static Task TestSettingsStoreCorruptJsonGuardAndBackupAsync()
    {
        using var dir = new TempDirectory();
        string settingsPath = Path.Combine(dir.Root, "settings.json");
        const string brokenJson = "{ \"ThemeSkin\": \"Obsidian\", \"DailyBudgetUsd\": BROKEN_VALUE ";
        File.WriteAllText(settingsPath, brokenJson, new UTF8Encoding(false));

        var store = new AppSettingsStore(settingsPath);
        AppSettings loaded = store.Load();
        AssertTrue(store.LastLoadFailed, "Corrupt settings.json must set LastLoadFailed = true");
        AssertTrue(!string.IsNullOrWhiteSpace(store.LastLoadWarning), "Corrupt settings.json must set LastLoadWarning");
        AssertNear(30.0, loaded.DailyBudgetUsd, 1e-6, "Corrupt settings fallback DailyBudgetUsd");

        bool threw = false;
        try
        {
            store.Save(loaded);
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }

        AssertTrue(threw, "Default Save() on corrupted settings must throw InvalidOperationException");
        AssertTrue(!store.TrySaveSafely(loaded, out string? safeErr) && !string.IsNullOrWhiteSpace(safeErr),
            "TrySaveSafely() must refuse silent overwrite");
        AssertEqual(brokenJson, File.ReadAllText(settingsPath, Encoding.UTF8), "Corrupt settings.json bytes must remain completely untouched");

        var replacement = new AppSettings
        {
            DailyBudgetUsd = 88.5,
            ThemeSkin = AppThemeSkin.Paper,
            UnitMode = TokenUnitMode.English
        };
        store.Save(replacement, allowOverwriteCorrupted: true);

        AssertTrue(!store.LastLoadFailed, "Successful backup+overwrite must clear LastLoadFailed");
        AssertEqual((string?)null, store.LastLoadWarning, "Successful backup+overwrite must clear LastLoadWarning");

        string[] backups = Directory.GetFiles(dir.Root, "settings.json.corrupt.*.bak");
        AssertEqual(1, backups.Length, "Must create exactly one .corrupt.*.bak backup file");
        AssertEqual(brokenJson, File.ReadAllText(backups[0], Encoding.UTF8), "Backup file must preserve exact original corrupt content");

        var verifyStore = new AppSettingsStore(settingsPath);
        AppSettings reloaded = verifyStore.Load();
        AssertTrue(!verifyStore.LastLoadFailed, "Rebuilt settings.json must load cleanly");
        AssertNear(88.5, reloaded.DailyBudgetUsd, 1e-6, "Rebuilt DailyBudgetUsd");
        AssertEqual(AppThemeSkin.Paper, reloaded.ThemeSkin, "Rebuilt ThemeSkin");
        AssertEqual(TokenUnitMode.English, reloaded.UnitMode, "Rebuilt UnitMode");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 回归测试 #44：模型体检 4 项硬规则：
    /// 1) 选中模型 A 时回放模型 B（无实测窗口/基线/目录）绝不混用模型 A 的窗口或基线；
    /// 2) 3/3 通过无推理但 Verdict == Degraded（窗口缩水）保留异常告警不被降级为 Unknown；
    /// 3) 原档位不在目录支持列表时复测被拦截（0 次 ProbeRequested）；
    /// 4) 10:00 / 10:40 / 11:20 跨 80 分钟按 45 分钟真实滑动窗计为 2（而非 3）。
    /// </summary>
    private static Task TestModelHealthReplayShrinkEffortAndSlidingWindowAsync()
    {
        Exception? staErr = null;
        var sta = new Thread(() =>
        {
            try
            {
                DateTimeOffset baseTime = new(2026, 6, 1, 10, 0, 0, TimeSpan.FromHours(8));

                var modelACatalog = new CodexCatalogModel(
                    Slug: "gpt-5.4",
                    DisplayName: "GPT-5.4",
                    Family: "GPT-5",
                    IsHidden: false,
                    Priority: 1,
                    ContextWindowTokens: 272_000,
                    DefaultReasoningLevel: "high",
                    SupportedReasoningLevels: ["medium", "high"],
                    IsFromCache: true,
                    IsConfiguredDefault: true);

                var modelAPassive = new CodexPassiveHealthSummary(
                    ModelName: "gpt-5.4",
                    Level: CodexHealthLevel.Healthy,
                    ShortStatus: "正常",
                    Reason: "近期推理稳定",
                    RecentReasoningShare: 0.62,
                    HistoricalReasoningShare: 0.60,
                    LatestContextWindow: 272_000,
                    BaselineContextWindow: 272_000,
                    RecentSampleCount: 12,
                    ConsecutiveLowReasoningTurns: 0,
                    CacheCliffCount: 0,
                    LatestActivityAt: baseTime);

                var modelABaseline = new CodexFullBloodBaseline(
                    ModelName: "gpt-5.4",
                    ReasoningEffort: "high",
                    SavedAt: baseTime.AddHours(-2),
                    ContextWindowTokens: 272_000,
                    ReferenceProbeReasoningTokens: 1200,
                    ReferencePassiveReasoningShare: 0.62,
                    ReferenceElapsedMs: 4200,
                    SourceNote: "满血基线");

                var probeA = new CodexProbeResult(
                    ProbedAt: baseTime.AddMinutes(5),
                    RequestedModel: "gpt-5.4",
                    ConfiguredEffort: "high",
                    ServiceTier: "default",
                    ChannelLabel: "官方直连",
                    Succeeded: true,
                    ErrorMessage: null,
                    Verdict: CodexHealthLevel.Healthy,
                    Headline: "满血正常",
                    DetailSummary: "3/3 全部通过",
                    ObservedContextWindow: 272_000,
                    InputTokens: 1000,
                    CachedInputTokens: 0,
                    OutputTokens: 800,
                    ReasoningTokens: 600,
                    ElapsedMs: 3800,
                    PassedChecks: 3,
                    TotalChecks: 3,
                    Cases: Array.Empty<CodexProbeCaseResult>(),
                    RawReplyPreview: "{}",
                    UsedBaselineComparison: true,
                    ReasoningRatioVsBaseline: 0.98,
                    ReasoningReported: true);

                // 模型 B：不在目录、无被动日志、无个人基线、ObservedContextWindow = 0
                var probeB = new CodexProbeResult(
                    ProbedAt: baseTime.AddMinutes(-30),
                    RequestedModel: "legacy-isolated-model",
                    ConfiguredEffort: "high",
                    ServiceTier: "default",
                    ChannelLabel: "第三方路由",
                    Succeeded: true,
                    ErrorMessage: null,
                    Verdict: CodexHealthLevel.Healthy,
                    Headline: "历史记录",
                    DetailSummary: "3/3 通过",
                    ObservedContextWindow: 0,
                    InputTokens: 900,
                    CachedInputTokens: 0,
                    OutputTokens: 700,
                    ReasoningTokens: 500,
                    ElapsedMs: 3100,
                    PassedChecks: 3,
                    TotalChecks: 3,
                    Cases: Array.Empty<CodexProbeCaseResult>(),
                    RawReplyPreview: "{}",
                    UsedBaselineComparison: false,
                    ReasoningRatioVsBaseline: null,
                    ReasoningReported: true);

                using var cliDir = new TempDirectory();
                string fakeCodexExe = Path.Combine(cliDir.Root, "codex.exe");
                File.WriteAllText(fakeCodexExe, string.Empty);

                var cfg = CodexEffectiveConfig.Empty(@"C:\demo\.codex") with
                {
                    CodexExePath = fakeCodexExe,
                    Model = "gpt-5.4",
                    ReasoningEffort = "high"
                };

                var modelAView = new CodexModelHealthView("gpt-5.4", cfg, modelAPassive, modelABaseline, probeA, IsProbing: false);
                var healthState = new CodexHealthStateSnapshot(
                    EffectiveConfig: cfg,
                    ByModel: new Dictionary<string, CodexModelHealthView>(StringComparer.OrdinalIgnoreCase) { ["gpt-5.4"] = modelAView },
                    HudIndicator: CodexHudHealthIndicator.None,
                    IsAnyProbing: false,
                    ProbingModelName: null,
                    CatalogModels: [modelACatalog],
                    RecentProbes: [probeA, probeB],
                    AllBaselines: [modelABaseline]);

                using var tip = new ThemedToolTip();
                using var view = new ModelHealthPageView(tip) { Size = new Size(1160, 760) };
                view.UpdateCodexHealth(healthState);

                // 1) 回放模型 B（当前仍选中模型 A）时绝不混用模型 A 的目录/日志窗口/基线
                FieldInfo replayField = typeof(ModelHealthPageView).GetField("_replayProbe", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("Missing _replayProbe");
                MethodInfo rebindMethod = typeof(ModelHealthPageView).GetMethod("RebindAllCards", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("Missing RebindAllCards");

                replayField.SetValue(view, probeB);
                rebindMethod.Invoke(view, [true]);

                var diagRow = GetNonPublicField<Control>(view, "_diagnosticRow");
                var reportCard = GetNonPublicField<Control>(diagRow, "_reportCard");
                AssertTrue(GetNonPublicField<bool>(reportCard, "_isReplay"), "Report card must be in replay mode");
                AssertEqual((object?)null, GetNonPublicFieldOrNull(reportCard, "_reportModel"), "Replay model B must not borrow model A catalog");
                AssertEqual((object?)null, GetNonPublicFieldOrNull(reportCard, "_reportHealthView"), "Replay model B must not borrow model A passive view");
                AssertEqual((object?)null, GetNonPublicFieldOrNull(reportCard, "_reportBaseline"), "Replay model B must not borrow model A baseline");

                MethodInfo resolveWin = reportCard.GetType().GetMethod("ResolveReportContextWindow", BindingFlags.Static | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("Missing ResolveReportContextWindow");
                var winTuple = (ITuple)(resolveWin.Invoke(null, [probeB, null, null, null, true])
                    ?? throw new InvalidOperationException("ResolveReportContextWindow returned null"));
                AssertEqual(0L, (long)winTuple[0]!, "Replay model B without window must report 0 tokens");
                AssertEqual("未报告", (string)winTuple[2]!, "Replay model B value text must be 未报告");
                AssertEqual("未知", (string)winTuple[4]!, "Replay model B source tag must be 未知");

                // 2) 3/3 通过且无推理上报，但 Verdict == Degraded（窗口缩水）绝不降级为 Unknown
                var shrinkNoReasoning = new CodexProbeResult(
                    ProbedAt: baseTime.AddMinutes(10),
                    RequestedModel: "gpt-5.4",
                    ConfiguredEffort: "high",
                    ServiceTier: "default",
                    ChannelLabel: "异常路由",
                    Succeeded: true,
                    ErrorMessage: null,
                    Verdict: CodexHealthLevel.Degraded,
                    Headline: "上下文窗口疑似缩水（128k < 272k）",
                    DetailSummary: "3/3 通过但窗口缩水且未上报推理用量",
                    ObservedContextWindow: 128_000,
                    InputTokens: 1000,
                    CachedInputTokens: 0,
                    OutputTokens: 200,
                    ReasoningTokens: 0,
                    ElapsedMs: 2500,
                    PassedChecks: 3,
                    TotalChecks: 3,
                    Cases: Array.Empty<CodexProbeCaseResult>(),
                    RawReplyPreview: "{}",
                    UsedBaselineComparison: false,
                    ReasoningRatioVsBaseline: null,
                    ReasoningReported: false);

                AssertEqual(CodexHealthLevel.Degraded, ModelHealthPageView.ResolveEffectiveProbeVerdict(shrinkNoReasoning),
                    "Degraded shrink probe without reasoning must stay Degraded");
                AssertTrue(ModelHealthPageView.IsAlertWithUnreportedReasoning(shrinkNoReasoning),
                    "IsAlertWithUnreportedReasoning must be true");
                AssertTrue(!ModelHealthPageView.IsInsufficientOnlyProbe(shrinkNoReasoning),
                    "IsInsufficientOnlyProbe must be false when verdict is Degraded");
                AssertEqual("疑似异常", ModelHealthPageView.ResolveProbeStatusLabel(shrinkNoReasoning),
                    "Status label must stay alert rather than falling back to 数据不足");

                var healthyNoReasoning = shrinkNoReasoning with { Verdict = CodexHealthLevel.Healthy, ObservedContextWindow = 272_000 };
                AssertEqual(CodexHealthLevel.Unknown, ModelHealthPageView.ResolveEffectiveProbeVerdict(healthyNoReasoning),
                    "Healthy probe without reasoning should still resolve to Unknown");
                AssertEqual("数据不足", ModelHealthPageView.ResolveProbeStatusLabel(healthyNoReasoning),
                    "Healthy probe without reasoning label");

                // 3) 原档位不在目录支持列表时拦截复测（0 次 ProbeRequested）
                var triggered = new List<(string Model, string Effort)>();
                view.ProbeRequested += (m, e) => triggered.Add((m, e));
                MethodInfo tryRetest = typeof(ModelHealthPageView).GetMethod("TryRetestHistoricalProbe", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("Missing TryRetestHistoricalProbe");

                tryRetest.Invoke(view, ["gpt-5.4", "xhigh"]);
                AssertEqual(0, triggered.Count, "Unsupported historical effort xhigh must be blocked with 0 ProbeRequested");

                tryRetest.Invoke(view, ["gpt-5.4", "high"]);
                AssertEqual(1, triggered.Count, "Supported historical effort high must trigger ProbeRequested");
                AssertEqual("gpt-5.4", triggered[0].Model, "Triggered model");
                AssertEqual("high", triggered[0].Effort, "Triggered effort");

                // 4) 10:00 / 10:40 / 11:20 跨 80 分钟按 45 分钟真实滑动窗计为 2
                static ProbePoint AlertAt(DateTimeOffset at) => new(
                    At: at, Model: "gpt-5.4", Effort: "high", Channel: "官方直连",
                    Completed: true, Level: CodexHealthLevel.Degraded,
                    Passed: 1, Checks: 3, Reasoning: 0, Output: 100, Window: 128_000, ElapsedMs: 2000, ConsecutiveAlerts: 0);

                int[] streaks80m = ModelHealthPageView.ComputeSlidingWindowAlertStreaks(
                [
                    AlertAt(baseTime),
                    AlertAt(baseTime.AddMinutes(40)),
                    AlertAt(baseTime.AddMinutes(80))
                ]);
                AssertEqual(3, streaks80m.Length, "80m streak length");
                AssertEqual(1, streaks80m[0], "10:00 streak == 1");
                AssertEqual(2, streaks80m[1], "10:40 streak == 2");
                AssertEqual(2, streaks80m[2], "11:20 streak must be 2 under true 45-min sliding window");

                int[] streaks45m = ModelHealthPageView.ComputeSlidingWindowAlertStreaks(
                [
                    AlertAt(baseTime),
                    AlertAt(baseTime.AddMinutes(20)),
                    AlertAt(baseTime.AddMinutes(45))
                ]);
                AssertEqual(3, streaks45m[2], "10:00/10:20/10:45 within inclusive 45-min window must be 3");
            }
            catch (Exception ex) { staErr = ex; }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        if (staErr != null) throw staErr;
        return Task.CompletedTask;
    }

    /// <summary>
    /// 回归测试 #45：
    /// 1) 高 DPI 小高度（等效 200% DPI 634px 高）下 ExportDialog 滚动容器开启，隐私提醒完整落在可滚动区域内不被裁切；
    /// 2) 正式 TokraAppContext.BuildExportContext：非 Codex 工具筛选过滤掉体检记录，AllTime 不构造伪造同日期上期，且能合法经 UsageExport.Save 写出 5 表 XLSX；
    /// 3) SettingsDialog 费率 0.00004 无损往返，并拦截 auth.json 作为日志路径。
    /// </summary>
    private static async Task TestExportHighDpiAllTimeAndSettingsPrecisionCredGuardAsync()
    {
        using var dir = new TempDirectory();
        var codexDir = dir.CreateSubDir("codex");
        var magpiePath = Path.Combine(dir.Root, "usage.jsonl");
        var healthStorePath = Path.Combine(dir.Root, "codex-health-state.json");

        DateOnly today = DateOnly.FromDateTime(DateTime.Now.Date);
        DateTimeOffset todayNoon = GetLocalNoon(DateTime.Now.Date);
        File.WriteAllLines(Path.Combine(codexDir, "r1.jsonl"),
        [
            DemoMeta,
            DemoModel,
            CountLine(todayNoon, 5000, 5000)
        ]);
        File.WriteAllLines(magpiePath,
        [
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["t"] = todayNoon.ToString("O", CultureInfo.InvariantCulture),
                ["agent"] = "dsh",
                ["provider"] = "deepseek",
                ["served"] = "deepseek-v4",
                ["in"] = 1000,
                ["cache_read"] = 4000,
                ["cache_write"] = 0,
                ["out"] = 500,
                ["reasoning"] = 100,
                ["status"] = 200
            })
        ]);

        var svc = new TokenAggregatorService(dir.CreatePaths(codexSessionsDir: codexDir, magpieUsagePath: magpiePath));
        await svc.RefreshAsync(TimeRangePreset.AllTime);

        var healthStore = new CodexHealthStore(healthStorePath);
        DateTimeOffset olderProbeTime = todayNoon.AddDays(-5);
        healthStore.RecordProbeResult(new CodexProbeResult(
            ProbedAt: olderProbeTime,
            RequestedModel: "gpt-5.4",
            ConfiguredEffort: "high",
            ServiceTier: "default",
            ChannelLabel: "官方直连",
            Succeeded: true,
            ErrorMessage: null,
            Verdict: CodexHealthLevel.Healthy,
            Headline: "正常",
            DetailSummary: "3/3 通过",
            ObservedContextWindow: 272_000,
            InputTokens: 800,
            CachedInputTokens: 0,
            OutputTokens: 500,
            ReasoningTokens: 350,
            ElapsedMs: 2800,
            PassedChecks: 3,
            TotalChecks: 3,
            Cases: Array.Empty<CodexProbeCaseResult>(),
            RawReplyPreview: "{}",
            UsedBaselineComparison: false,
            ReasoningRatioVsBaseline: null,
            ReasoningReported: true));

        // 2) 直接调用正式 TokraAppContext.BuildExportContext
        Type appCtxType = typeof(Tokra.Program).GetNestedType("TokraAppContext", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Missing Tokra.Program.TokraAppContext");
        object appCtx = RuntimeHelpers.GetUninitializedObject(appCtxType);
        (appCtxType.GetField("_aggregator", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Missing _aggregator")).SetValue(appCtx, svc);
        (appCtxType.GetField("_codexHealthStore", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Missing _codexHealthStore")).SetValue(appCtx, healthStore);

        MethodInfo buildExportCtx = appCtxType.GetMethod("BuildExportContext", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Missing BuildExportContext");

        object dshExportObj = buildExportCtx.Invoke(appCtx, [DateRangeSelection.AllTime, (ToolSource?)ToolSource.Dsh])
            ?? throw new InvalidOperationException("BuildExportContext(Dsh) returned null");
        var dshProbes = (IReadOnlyList<ProbePoint>)dshExportObj.GetType().GetProperty("Probes")!.GetValue(dshExportObj)!;
        AssertEqual(0, dshProbes.Count, "Non-Codex export context must filter out Codex health probes");

        object allExportObj = buildExportCtx.Invoke(appCtx, [DateRangeSelection.AllTime, null])
            ?? throw new InvalidOperationException("BuildExportContext(AllTime) returned null");
        Type bundleType = allExportObj.GetType();
        string allRangeLabel = (string)bundleType.GetProperty("RangeLabel")!.GetValue(allExportObj)!;
        DateOnly allFrom = (DateOnly)bundleType.GetProperty("From")!.GetValue(allExportObj)!;
        DateOnly allTo = (DateOnly)bundleType.GetProperty("To")!.GetValue(allExportObj)!;
        var allSnapshot = (TokenSnapshot)bundleType.GetProperty("Snapshot")!.GetValue(allExportObj)!;
        var allProjects = (IReadOnlyList<ProjectDay>)bundleType.GetProperty("Projects")!.GetValue(allExportObj)!;
        var allProbes = (IReadOnlyList<ProbePoint>)bundleType.GetProperty("Probes")!.GetValue(allExportObj)!;
        var allComparison = (PeriodComparison)bundleType.GetProperty("Comparison")!.GetValue(allExportObj)!;

        AssertEqual(1, allProbes.Count, "AllTime export context must retain Codex health probe");
        AssertTrue(allFrom <= DateOnly.FromDateTime(olderProbeTime.LocalDateTime), "AllTime From must widen to include earlier health probe");
        AssertEqual(DateOnly.MinValue, allComparison.Previous.From, "AllTime must not fabricate same-date previous period (From)");
        AssertEqual(DateOnly.MinValue, allComparison.Previous.To, "AllTime must not fabricate same-date previous period (To)");

        string xlsxPath = Path.Combine(dir.Root, "alltime-export.xlsx");
        UsageExport.Save(xlsxPath, allSnapshot, allProjects, allProbes, allComparison);
        AssertTrue(File.Exists(xlsxPath), "AllTime XLSX workbook must be written cleanly");
        using (var zip = ZipFile.OpenRead(xlsxPath))
        {
            var wbEntry = zip.GetEntry("xl/workbook.xml") ?? throw new InvalidOperationException("Missing xl/workbook.xml");
            using var reader = new StreamReader(wbEntry.Open(), Encoding.UTF8);
            XDocument doc = XDocument.Parse(reader.ReadToEnd());
            XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            string[] sheetNames = doc.Descendants(ns + "sheet").Select(s => (string?)s.Attribute("name") ?? string.Empty).ToArray();
            AssertEqual(5, sheetNames.Length, "Exported XLSX must contain 5 worksheets");
        }

        // 1) & 3) STA 线程验证 ExportDialog 小高度滚动 + SettingsDialog 费率精度与 auth.json 凭据拦截
        Exception? staErr = null;
        var sta = new Thread(() =>
        {
            try
            {
                using var icon = AppIconFactory.CreateAppIcon();

                // 1) ExportDialog 在模拟 200% DPI 634px 高（逻辑高 317px）下验证滚动容器与隐私提醒无裁切
                using (var exportDlg = new ExportDialog(
                    allRangeLabel, allFrom, allTo, toolFilter: null,
                    allSnapshot, allProjects, allProbes, allComparison, icon))
                {
                    exportDlg.ShowInTaskbar = false;
                    exportDlg.StartPosition = FormStartPosition.Manual;
                    exportDlg.Location = new Point(-30000, -30000);
                    int dpi = exportDlg.DeviceDpi;
                    exportDlg.Size = new Size(DarkPalette.S(556f, dpi), DarkPalette.S(317f, dpi));
                    exportDlg.Show();
                    Application.DoEvents();

                    var contentPanel = GetNonPublicField<ScrollableControl>(exportDlg, "_contentPanel");
                    var noticeBanner = GetNonPublicField<Control>(exportDlg, "_noticeBanner");
                    AssertTrue(contentPanel.AutoScroll, "ExportDialog contentPanel must enable AutoScroll");
                    AssertTrue(contentPanel.AutoScrollMinSize.Height > contentPanel.ClientSize.Height,
                        $"Small-height ExportDialog must activate vertical scroll ({contentPanel.AutoScrollMinSize.Height} > {contentPanel.ClientSize.Height})");
                    AssertTrue(ReferenceEquals(noticeBanner.Parent, contentPanel), "Privacy notice banner must live inside scrollable contentPanel");
                    AssertTrue(noticeBanner.Height >= DarkPalette.S(60, dpi), $"Privacy notice banner must not be squashed (Height={noticeBanner.Height})");
                    AssertTrue(noticeBanner.Bottom <= contentPanel.AutoScrollMinSize.Height,
                        $"Privacy notice banner must fit within scrollable extent ({noticeBanner.Bottom} <= {contentPanel.AutoScrollMinSize.Height})");
                    exportDlg.Close();
                }

                // 3) SettingsDialog 费率 0.00004 无损往返 & 拦截 auth.json
                var initialAnalysis = new AnalysisOptions
                {
                    Prices = new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["tiny-rate-model"] = new ModelPrice(0.00004, 0.000004, 0.00005, 0.00016)
                    }
                };
                using (var settingsDlg = new SettingsDialog(
                    initialAnalysis,
                    new AppSettings { DailyBudgetUsd = 12.3456 },
                    allSnapshot,
                    icon,
                    SettingsSection.Pricing,
                    saveAnalysisToDisk: false))
                {
                    settingsDlg.ShowInTaskbar = false;
                    settingsDlg.StartPosition = FormStartPosition.Manual;
                    settingsDlg.Location = new Point(-30000, -30000);

                    // 加载 0.00004 到编辑器并核对输入框无精度截断，再重新提交与构建候选配置无损往返
                    MethodInfo loadEditor = typeof(SettingsDialog).GetMethod("LoadModelIntoPriceEditor", BindingFlags.Instance | BindingFlags.NonPublic)
                        ?? throw new InvalidOperationException("Missing LoadModelIntoPriceEditor");
                    MethodInfo commitEditor = typeof(SettingsDialog).GetMethod("CommitPriceEditorToDrafts", BindingFlags.Instance | BindingFlags.NonPublic)
                        ?? throw new InvalidOperationException("Missing CommitPriceEditorToDrafts");
                    MethodInfo tryBuild = typeof(SettingsDialog).GetMethod("TryBuildCandidateOptions", BindingFlags.Instance | BindingFlags.NonPublic)
                        ?? throw new InvalidOperationException("Missing TryBuildCandidateOptions");

                    loadEditor.Invoke(settingsDlg, ["tiny-rate-model", null]);
                    var inputField = GetNonPublicField<Control>(settingsDlg, "_priceInputField");
                    var readField = GetNonPublicField<Control>(settingsDlg, "_priceReadField");
                    string inputVal = (string)(inputField.GetType().GetProperty("Value")!.GetValue(inputField) ?? string.Empty);
                    string readVal = (string)(readField.GetType().GetProperty("Value")!.GetValue(readField) ?? string.Empty);
                    AssertEqual("0.00004", inputVal, "Price editor must preserve 0.00004 without rounding");
                    AssertEqual("0.000004", readVal, "Price editor must preserve 0.000004 without rounding");

                    commitEditor.Invoke(settingsDlg, null);
                    object?[] buildArgs = [null, 0.0, 0.0];
                    bool built = (bool)(tryBuild.Invoke(settingsDlg, buildArgs) ?? false);
                    AssertTrue(built && buildArgs[0] is AnalysisOptions, "TryBuildCandidateOptions must succeed");
                    var builtOpts = (AnalysisOptions)buildArgs[0]!;
                    AssertTrue(builtOpts.Prices.TryGetValue("tiny-rate-model", out ModelPrice? rtPrice) && rtPrice is not null,
                        "Round-tripped custom price entry must exist");
                    AssertNear(0.00004, rtPrice!.Input, 1e-12, "Round-tripped Input price 0.00004");
                    AssertNear(0.000004, rtPrice.Read, 1e-12, "Round-tripped Read price 0.000004");
                    AssertNear(12.3456, (double)buildArgs[1]!, 1e-9, "Round-tripped DailyBudgetUsd full precision");

                    // 凭据文件拦截：将 DshLedger 指向 auth.json，必须被 ValidateAllSections 拦截
                    var dshField = GetNonPublicField<Control>(settingsDlg, "_dshLedgerField");
                    dshField.GetType().GetProperty("Value")!.SetValue(dshField, Path.Combine(dir.Root, "auth.json"));
                    MethodInfo validateAll = typeof(SettingsDialog).GetMethod("ValidateAllSections", BindingFlags.Instance | BindingFlags.NonPublic)
                        ?? throw new InvalidOperationException("Missing ValidateAllSections");
                    object report = validateAll.Invoke(settingsDlg, null)
                        ?? throw new InvalidOperationException("ValidateAllSections returned null");
                    bool isValid = (bool)report.GetType().GetProperty("IsValid")!.GetValue(report)!;
                    string? errMsg = (string?)report.GetType().GetProperty("ErrorMessage")!.GetValue(report);
                    AssertTrue(!isValid, "Setting DshLedger to auth.json must fail validation");
                    AssertTrue(!string.IsNullOrWhiteSpace(errMsg) && errMsg.Contains("auth.json", StringComparison.OrdinalIgnoreCase),
                        $"Validation error should mention blocked auth.json: {errMsg}");

                    // 诊断卡片正常去重统计 Note 不误标黄，真实 .jsonl.zst 跳过归档标黄
                    Type diagCardType = typeof(SettingsDialog).GetNestedType("SourceDiagnosticCard", BindingFlags.NonPublic)
                        ?? throw new InvalidOperationException("Missing SourceDiagnosticCard");
                    MethodInfo isWarnNote = diagCardType.GetMethod("IsDiagnosticNoteWarning", BindingFlags.Static | BindingFlags.NonPublic)
                        ?? throw new InvalidOperationException("Missing IsDiagnosticNoteWarning");
                    AssertTrue(!(bool)isWarnNote.Invoke(null, ["JSONL 1 个 (命中 0, 新解析 1, 去重跳过 0)"])!,
                        "Normal Claude dedup skip note must not be flagged as warning");
                    AssertTrue(!(bool)isWarnNote.Invoke(null, ["Magpie 明细 55 条 (26 天)，Ledger 保留 1 条，反双算跳过 12 条"])!,
                        "Normal dsh anti-double-count skip note must not be flagged as warning");
                    AssertTrue((bool)isWarnNote.Invoke(null, ["已跳过 3 个 .jsonl.zst 压缩归档"])!,
                        "Skipped .jsonl.zst archive note must be flagged as warning");
                }
            }
            catch (Exception ex) { staErr = ex; }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        if (staErr != null) throw staErr;
    }

    /// <summary>
    /// 回归测试 #46：
    /// 1) 极微额费用精度：FormatPreciseUsd(0.00000004) 不输出 "$0.000000"；
    /// 2) 命中率无输入防除零：上一期仅有输出无输入时不显示 0% 命中率环比；
    /// 3) 超 100% 上下文比例：会话 463k / 200k 进度条视觉截断到 100% 但文字诚实展示真实比例 232%。
    /// </summary>
    private static Task TestTinyUsdNoInputHitRateAndOver100ContextAsync()
    {
        // 1) 极微额费用精度
        string tinyFormatted = OverviewFormatHelper.FormatPreciseUsd(0.00000004);
        AssertTrue(!string.Equals(tinyFormatted, "$0.000000", StringComparison.Ordinal),
            $"FormatPreciseUsd(0.00000004) must not truncate to $0.000000 (got {tinyFormatted})");
        AssertEqual("$0.000000040", tinyFormatted, "FormatPreciseUsd(0.00000004) keeps 2 significant digits");
        double parsedTiny = double.Parse(tinyFormatted.TrimStart('$'), CultureInfo.InvariantCulture);
        AssertNear(0.00000004, parsedTiny, 1e-12, "Formatted tiny USD parses back accurately");

        string ultraTiny = OverviewFormatHelper.FormatPreciseUsd(4e-10);
        AssertTrue(ultraTiny != "$0.000000" && ultraTiny.Contains("e-10", StringComparison.OrdinalIgnoreCase),
            $"Sub-nano USD uses scientific notation (got {ultraTiny})");

        // 2) & 3) STA 线程验证 OverviewKpiStrip 命中率无输入防除零 & ProjectsPageView 463k/200k (232%)
        Exception? staErr = null;
        var sta = new Thread(() =>
        {
            try
            {
                DateOnly today = DateOnly.FromDateTime(DateTime.Now.Date);
                DateOnly yesterday = today.AddDays(-1);
                DateTimeOffset now = DateTimeOffset.Now;

                var bloatedSession = new SessionSummary(
                    SessionId: "sess-over-200k",
                    Tool: ToolSource.Codex,
                    Title: "超长上下文排查会话",
                    WorkspacePath: @"D:\TokraDemo",
                    WorkspaceName: "TokraDemo",
                    ModelName: "gpt-5.4",
                    Calls: 12,
                    UncachedInputTokens: 20_000,
                    CacheReadTokens: 80_000,
                    CacheWriteTokens: 0,
                    OutputTokens: 5_000,
                    ReasoningTokens: 1_500,
                    EstimatedCostUsd: 0.42,
                    CacheSavedUsd: 1.10,
                    LastContextTokens: 463_000,
                    ContextWindowTokens: 200_000,
                    LastActivityAt: now,
                    IsActiveNow: true,
                    ContextWindowObserved: false);

                var project = new ProjectSummary(
                    ProjectName: "TokraDemo",
                    WorkspacePath: @"D:\TokraDemo",
                    DisplayPath: @"D:\TokraDemo",
                    DominantTool: ToolSource.Codex,
                    AntigravityTokens: 0,
                    CodexTokens: 105_000,
                    DshTokens: 0,
                    Calls: 12,
                    UncachedInputTokens: 20_000,
                    CacheReadTokens: 80_000,
                    CacheWriteTokens: 0,
                    OutputTokens: 5_000,
                    EstimatedCostUsd: 0.42,
                    CacheSavedUsd: 1.10,
                    SessionCount: 1);

                var snap = new TokenSnapshot(
                    TimeRangePreset.Today,
                    now,
                    TotalElapsedMs: 12,
                    TotalCalls: 12,
                    UncachedInputTokens: 20_000,
                    CacheReadTokens: 80_000,
                    CacheWriteTokens: 0,
                    OutputTokens: 5_000,
                    ReasoningTokens: 1_500,
                    ByTool:
                    [
                        new ToolSummary(ToolSource.Antigravity, "Antigravity", 0, 0, 0, 0, 0, 0),
                        new ToolSummary(ToolSource.Codex, "Codex", 12, 20_000, 80_000, 0, 5_000, 1_500, 0.42, 1.10),
                        new ToolSummary(ToolSource.Dsh, "dsh", 0, 0, 0, 0, 0, 0),
                        new ToolSummary(ToolSource.ClaudeCode, "Claude Code", 0, 0, 0, 0, 0, 0)
                    ],
                    ByModel:
                    [
                        new ModelUsageRow(ToolSource.Codex, "Codex", "gpt-5.4", "OpenAI",
                            12, 20_000, 80_000, 0, 5_000, 1_500, 0.42, 1.10)
                    ],
                    Diagnostics: Array.Empty<SourceDiagnostic>(),
                    Warnings: Array.Empty<string>(),
                    Analytics: AnalyticsSummary.Empty with
                    {
                        EstimatedCostUsd = 0.42,
                        CacheSavedUsd = 1.10,
                        Projects = [project],
                        RecentSessions = [bloatedSession],
                        BloatedSessionCount = 1
                    },
                    From: today,
                    To: today);

                // 2) 上一期仅有输出无输入（Previous.Tokens == Previous.Output == 500 -> prevInput == 0），严禁展示命中率环比
                var cmpNoPrevInput = new PeriodComparison(
                    Current: new PeriodTotals(today, today, Tokens: 105_000, Calls: 12, Output: 5_000, CostUsd: 0.42, SavedUsd: 1.10, HitRate: 0.80),
                    Previous: new PeriodTotals(yesterday, yesterday, Tokens: 500, Calls: 1, Output: 500, CostUsd: 0.01, SavedUsd: 0.0, HitRate: 0.0));

                using var tip = new ThemedToolTip();
                using var kpiStrip = new OverviewKpiStrip(tip) { Size = new Size(1120, 160) };
                kpiStrip.UpdateData(snap, TokenUnitMode.Chinese, cmpNoPrevInput, "今日");

                var cacheCard = GetNonPublicField<Control>(kpiStrip, "_cacheCard");
                var captions = GetNonPublicField<Dictionary<Control, string>>(tip, "_captions");
                string deltaTextNoInput = GetNonPublicField<string>(cacheCard, "_deltaText");
                AssertEqual(string.Empty, deltaTextNoInput, "CacheHitKpiCard must suppress hit-rate delta when previous period has output-only (0 input)");
                string cacheTipNoInput = captions.GetValueOrDefault(cacheCard) ?? string.Empty;
                AssertTrue(!cacheTipNoInput.Contains("命中率环比", StringComparison.Ordinal),
                    "CacheHitKpiCard tooltip must not include fake 0% hit-rate comparison");

                // 对照：上一期有输入时正常展示命中率环比
                var cmpWithPrevInput = new PeriodComparison(
                    Current: new PeriodTotals(today, today, Tokens: 105_000, Calls: 12, Output: 5_000, CostUsd: 0.42, SavedUsd: 1.10, HitRate: 0.80),
                    Previous: new PeriodTotals(yesterday, yesterday, Tokens: 10_500, Calls: 2, Output: 500, CostUsd: 0.05, SavedUsd: 0.10, HitRate: 0.50));
                kpiStrip.UpdateData(snap, TokenUnitMode.Chinese, cmpWithPrevInput, "今日");
                string deltaTextValid = GetNonPublicField<string>(cacheCard, "_deltaText");
                AssertTrue(deltaTextValid.Contains("+30.0pp", StringComparison.Ordinal),
                    $"Valid previous input must display hit-rate delta (got {deltaTextValid})");

                // 3) 会话 463k / 200k：进度条截断至 1.0，但文字/Tooltip 诚实展示 232%
                AssertNear(1.0, bloatedSession.ContextOccupancy, 1e-9, "SessionSummary.ContextOccupancy clamps progress bar ratio to 1.0");
                using var projectsView = new ProjectsPageView(tip) { Size = new Size(1140, 760) };
                projectsView.UpdateData(snap, TokenUnitMode.Chinese, "今日", today, today, _ => Array.Empty<ProjectDay>());

                var sessionsCard = GetNonPublicField<Control>(projectsView, "_sessionsCard");
                using (var bmp = new Bitmap(Math.Max(600, sessionsCard.Width), Math.Max(220, sessionsCard.Height)))
                {
                    sessionsCard.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                }

                var hitBoxes = GetNonPublicField<List<(RectangleF Rect, SessionSummary Session)>>(sessionsCard, "_rowHitBoxes");
                AssertEqual(1, hitBoxes.Count, "SessionsCard must render 1 session row");
                RectangleF rowRect = hitBoxes[0].Rect;

                MethodInfo onMouseMove = sessionsCard.GetType().GetMethod("OnMouseMove", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("Missing SessionsCard.OnMouseMove");
                onMouseMove.Invoke(sessionsCard, [new MouseEventArgs(MouseButtons.None, 0,
                    (int)Math.Round(rowRect.X + rowRect.Width * 0.5f),
                    (int)Math.Round(rowRect.Y + rowRect.Height * 0.5f), 0)]);

                string sessionTip = captions.GetValueOrDefault(sessionsCard) ?? string.Empty;
                AssertTrue(sessionTip.Contains("463k / 200k (232%", StringComparison.Ordinal),
                    $"Session tooltip must show truthful 232% ratio instead of clamping to 100%: {sessionTip}");
                AssertTrue(sessionTip.Contains("超出估算窗口", StringComparison.Ordinal),
                    $"Session tooltip must note exceeding estimated window: {sessionTip}");
            }
            catch (Exception ex) { staErr = ex; }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        if (staErr != null) throw staErr;
        return Task.CompletedTask;
    }
}
