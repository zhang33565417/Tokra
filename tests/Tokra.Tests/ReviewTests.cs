using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Tokra.Models;
using Tokra.Services;
using Tokra.UI;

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
                using var form = new DetailDashboardForm(TimeRangePreset.AllTime);
                form.ShowInTaskbar = false;
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new Point(-30000, -30000);
                form.Show();
                const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
                object Field(object owner, string name) => owner.GetType().GetField(name, fields)!.GetValue(owner)!;
                var header = Field(form, "_headerBar");
                var range = (Control)Field(header, "_rangeSelector");
                foreach (int width in new[] { 840, 880, 1049, 1050, 1200 })
                {
                    form.PrepareForCapture(width, 540);
                    using var bitmap = new Bitmap(range.Width, range.Height);
                    range.DrawToBitmap(bitmap, range.ClientRectangle);
                    var items = (List<RectangleF>)Field(range, "_itemRects");
                    AssertEqual(4, items.Count, "All range options");
                    AssertTrue(items[^1].Right <= range.Width + 0.5f, $"Last selector fits at width {width}");
                }
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw failure;
        return Task.CompletedTask;
    }
}
