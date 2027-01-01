#nullable enable

using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Forms;
using Tokra.Models;
using Tokra.Services;
using Tokra.Theme;
using Tokra.UI;
using Tokra.UI.Controls;
using Tokra.UI.Win32;

namespace Tokra;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Global\Tokra_SingleInstance";
    private const string ActivateEventName = @"Global\Tokra_ActivateDashboard";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    [STAThread]
    private static int Main(string[] args)
    {
        // CLI 模式在单实例 Mutex 之前优先处理，确保应用驻留期间也可执行验证/导出/截图
        if (HasFlag(args, "--report-json") || HasFlag(args, "--sources") || HasFlag(args, "--export"))
        {
            EnsureConsoleAttached();
            return ReportCommand.Run(args, JsonOptions);
        }

        if (HasFlag(args, "--smoke-test"))
        {
            return RunSmokeTest();
        }

        if (HasFlag(args, "--dump-json"))
        {
            return RunDumpJson();
        }

        if (TryGetArgValue(args, "--capture-dir", out string? captureDir))
        {
            if (string.IsNullOrWhiteSpace(captureDir))
            {
                EnsureConsoleAttached();
                Console.Error.WriteLine("错误：--capture-dir 缺少输出目录参数。");
                return 1;
            }

            bool useSynthetic = HasFlag(args, "--synthetic");
            return RunCaptureMode(captureDir, useSynthetic);
        }

        // GUI 模式：必须先于 ApplicationConfiguration.Initialize() 设置 PerMonitorV2
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        ApplicationConfiguration.Initialize();

        using var singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            SignalExistingInstance();
            return 0;
        }

        try
        {
            using var context = new TokraAppContext();
            Application.Run(context);
            return 0;
        }
        finally
        {
            try
            {
                singleInstanceMutex.ReleaseMutex();
            }
            catch
            {
                // 忽略异常退出时的释放状态
            }
        }
    }

    internal static TokenSnapshot SelectSnapshot(TokenSnapshot completed, TimeRangePreset selected,
        ToolSource? filter, TokenAggregatorService service) =>
        selected == completed.Range && filter == completed.ToolFilter ? completed : service.QueryCached(selected, filter);

    internal sealed record DashboardQueryBundle(
        TokenSnapshot Snapshot,
        PeriodComparison? Comparison,
        DateOnly? From,
        DateOnly? To,
        Func<string, IReadOnlyList<ProjectDay>> ProjectTrendProvider);

    /// <summary>
    /// 统一解析任意日期选择（含昨日 / 本月 / 上月 / 成对自定义）与工具筛选：
    /// 绝不将 TimeRangePreset.Custom 直接传入 RefreshAsync 或 QueryCached，全部从内存缓存安全取数。
    /// </summary>
    internal static DashboardQueryBundle QueryDashboardSelection(
        DateRangeSelection selection,
        ToolSource? filter,
        TokenAggregatorService service,
        DateOnly? todayOverride = null)
    {
        DateOnly today = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
        TokenSnapshot snap;
        PeriodComparison? comparison = null;
        DateOnly? from;
        DateOnly? to;

        if (selection.Kind == DateRangeKind.AllTime)
        {
            snap = service.QueryCached(TimeRangePreset.AllTime, filter);
            from = snap.From;
            to = snap.To;
            // AllTime 无自然上一期，Comparison 固定为 null
            comparison = null;
        }
        else if (!selection.UsesQueryPeriod)
        {
            TimeRangePreset preset = selection.ToTimeRangePreset();
            snap = service.QueryCached(preset, filter);
            (from, to) = selection.ResolveBounds(today);
            if (from is { } f && to is { } t)
            {
                comparison = SafeCompare(service, f, t, filter);
            }
        }
        else
        {
            (from, to) = selection.ResolveBounds(today);
            DateOnly effectiveFrom = from ?? today;
            DateOnly effectiveTo = to ?? today;
            snap = service.QueryPeriod(effectiveFrom, effectiveTo, filter);
            comparison = SafeCompare(service, effectiveFrom, effectiveTo, filter);
            from = effectiveFrom;
            to = effectiveTo;
        }

        DateOnly trendFrom = from ?? snap.From ?? today;
        DateOnly trendTo = to ?? snap.To ?? today;
        if (trendTo < trendFrom)
        {
            trendFrom = trendTo;
        }

        Func<string, IReadOnlyList<ProjectDay>> projectTrendProvider = workspacePath =>
        {
            if (string.IsNullOrWhiteSpace(workspacePath))
            {
                return Array.Empty<ProjectDay>();
            }

            return service.ProjectTrend(trendFrom, trendTo, workspacePath, filter);
        };

        return new DashboardQueryBundle(snap, comparison, from, to, projectTrendProvider);
    }

    private static PeriodComparison? SafeCompare(TokenAggregatorService service, DateOnly from, DateOnly to, ToolSource? filter)
    {
        try
        {
            int days = to.DayNumber - from.DayNumber + 1;
            if (days <= 0 || from.DayNumber <= days)
            {
                return null;
            }

            return service.Compare(from, to, filter);
        }
        catch
        {
            return null;
        }
    }

    private static int RunSmokeTest()
    {
        EnsureConsoleAttached();
        try
        {
            var options = AnalysisOptions.Load();
            var service = new TokenAggregatorService(options.ResolvePaths(), null, options);
            TokenSnapshot today = service.RefreshAsync(TimeRangePreset.Today).GetAwaiter().GetResult();
            TokenSnapshot allTime = service.QueryCached(TimeRangePreset.AllTime);

            var errors = new List<string>();
            ValidateSnapshot(today, "Today", errors);
            ValidateSnapshot(allTime, "AllTime", errors);

            Console.WriteLine("=== Tokra Smoke Test ===");
            PrintSnapshotSummary("今日 (Today)", today);
            Console.WriteLine();
            PrintSnapshotSummary("全部 (AllTime)", allTime);

            if (errors.Count > 0)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine($"[FAIL] 发现 {errors.Count} 项断言失败：");
                foreach (string err in errors)
                {
                    Console.Error.WriteLine($"  - {err}");
                }

                return 1;
            }

            Console.WriteLine();
            Console.WriteLine("[PASS] 所有统计不变量与数据源健康校验通过。");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] Smoke test 抛出异常：{ex}");
            return 1;
        }
    }

    private static int RunDumpJson()
    {
        EnsureConsoleAttached();
        try
        {
            var service = new TokenAggregatorService();
            TokenSnapshot today = service.RefreshAsync(TimeRangePreset.Today).GetAwaiter().GetResult();
            TokenSnapshot allTime = service.QueryCached(TimeRangePreset.AllTime);

            var payload = new
            {
                GeneratedAt = DateTimeOffset.Now,
                Today = today,
                AllTime = allTime
            };

            string json = JsonSerializer.Serialize(payload, JsonOptions);
            Console.WriteLine(json);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] --dump-json 失败：{ex}");
            return 1;
        }
    }

    private static int RunCaptureMode(string outputDir, bool useSynthetic = false)
    {
        EnsureConsoleAttached();
        string? syntheticTempRoot = null;
        try
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            ApplicationConfiguration.Initialize();

            Directory.CreateDirectory(outputDir);

            TokenAggregatorService service;
            CodexHealthStateSnapshot capHealth;
            CodexHealthStateSnapshot? noCliHealth = null;
            DateOnly todayDate = DateOnly.FromDateTime(DateTime.Today);

            if (useSynthetic)
            {
                syntheticTempRoot = Path.Combine(Path.GetTempPath(), "TokraSynthetic_" + Guid.NewGuid().ToString("N"));
                var syntheticPaths = SyntheticCaptureDataBuilder.CreateSyntheticDataSources(syntheticTempRoot, todayDate);
                service = new TokenAggregatorService(syntheticPaths);
                _ = service.RefreshAsync(TimeRangePreset.Today).GetAwaiter().GetResult();

                // 创建一个真实存在的占位 CLI 路径，确保有 CLI 正常态与无 CLI 禁灰防护态都能如实渲染
                string fakeCliDir = Path.Combine(syntheticTempRoot, "bin");
                Directory.CreateDirectory(fakeCliDir);
                string fakeCliPath = Path.Combine(fakeCliDir, "codex.exe");
                File.WriteAllText(fakeCliPath, string.Empty);

                capHealth = SyntheticCaptureDataBuilder.CreateSyntheticCodexHealth(todayDate, fakeCliPath);
                noCliHealth = SyntheticCaptureDataBuilder.CreateSyntheticCodexHealth(todayDate, codexExePath: null);
            }
            else
            {
                service = new TokenAggregatorService();
                _ = service.RefreshAsync(TimeRangePreset.Today).GetAwaiter().GetResult();
                var capInspector = new CodexConfigInspector(AnalysisOptions.Load().CodexHome);
                var capStore = new CodexHealthStore();
                CodexEffectiveConfig capCfg = capInspector.Inspect();
                var capSamples = service.GetCodexRecentTurnSamples();
                var capCatalog = capInspector.LoadModelCatalog(capCfg);
                TokenSnapshot realAll = service.QueryCached(TimeRangePreset.AllTime);
                TokenSnapshot realToday = service.GetTodaySnapshot();
                capHealth = CodexPassiveHealthAnalyzer.BuildSnapshot(
                    capCfg, realAll, realToday, capSamples, capStore, catalogModels: capCatalog);
            }

            var todayBundle = QueryDashboardSelection(DateRangeSelection.Today, null, service, todayDate);
            var allTimeBundle = QueryDashboardSelection(DateRangeSelection.AllTime, null, service, todayDate);
            var customSelection = DateRangeSelection.FromCustom(todayDate.AddDays(-13), todayDate);
            var customBundle = QueryDashboardSelection(customSelection, null, service, todayDate);
            TokenSnapshot today = todayBundle.Snapshot;

            // 1. 捕获新版三态悬浮窗（曜石赛博 / 极客终端 / 晨纸 Pro：极简胶囊 + 悬停展开详情 + 贴边细光条）
            using (var capsule = new FloatingCapsuleForm())
            {
                capsule.EnableCaptureMode();
                capsule.SetUnitMode(TokenUnitMode.Chinese);
                capsule.ApplySavedPositionOrDefault(null, null);
                capsule.UpdateSnapshot(today);

                DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
                capsule.ApplyTheme();
                using (Bitmap cleanDark = capsule.RenderStateBitmap(HudVisualMode.CompactCapsule))
                {
                    cleanDark.Save(Path.Combine(outputDir, "capsule-obsidian.png"), ImageFormat.Png);
                }
                using (Bitmap expDark = capsule.RenderStateBitmap(HudVisualMode.ExpandedCard, expandsUpward: true))
                {
                    expDark.Save(Path.Combine(outputDir, "capsule-expanded-obsidian.png"), ImageFormat.Png);
                }

                DarkPalette.ApplySkin(AppThemeSkin.Terminal);
                capsule.ApplyTheme();
                using (Bitmap cleanTerminal = capsule.RenderStateBitmap(HudVisualMode.CompactCapsule))
                {
                    cleanTerminal.Save(Path.Combine(outputDir, "capsule-terminal.png"), ImageFormat.Png);
                }
                using (Bitmap expTerminal = capsule.RenderStateBitmap(HudVisualMode.ExpandedCard, expandsUpward: true))
                {
                    expTerminal.Save(Path.Combine(outputDir, "capsule-expanded-terminal.png"), ImageFormat.Png);
                }

                DarkPalette.ApplySkin(AppThemeSkin.Paper);
                capsule.ApplyTheme();
                using (Bitmap cleanPaper = capsule.RenderStateBitmap(HudVisualMode.CompactCapsule))
                {
                    cleanPaper.Save(Path.Combine(outputDir, "capsule-paper.png"), ImageFormat.Png);
                }
                using (Bitmap expPaper = capsule.RenderStateBitmap(HudVisualMode.ExpandedCard, expandsUpward: false))
                {
                    expPaper.Save(Path.Combine(outputDir, "capsule-expanded-paper.png"), ImageFormat.Png);
                }

                CaptureHudShowcase(capsule, Path.Combine(outputDir, "capsule-states-showcase.png"));

                capsule.AllowCloseForShutdown();
                capsule.Close();
            }

            // 2. 捕获商业级新主壳（左侧自适应导航栏 + 单行语境顶栏）与全部 5 套皮肤 / 多分辨率截图
            DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
            using (var dashboard = new DetailDashboardForm(DateRangeSelection.Today, TokenUnitMode.Chinese))
            {
                dashboard.ShowInTaskbar = false;
                dashboard.StartPosition = FormStartPosition.Manual;
                Rectangle work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
                dashboard.Location = new Point(work.Left + 24, work.Top + 24);

                dashboard.SetCapsuleVisibleState(true);
                dashboard.UpdateSnapshot(todayBundle.Snapshot, todayBundle.Comparison, todayBundle.ProjectTrendProvider);
                dashboard.UpdateCodexHealth(capHealth);
                dashboard.Show();

                (AppThemeSkin Skin, string FileName)[] skins =
                [
                    (AppThemeSkin.Obsidian, "dashboard-obsidian.png"),
                    (AppThemeSkin.Terminal, "dashboard-terminal.png"),
                    (AppThemeSkin.Paper, "dashboard-paper.png"),
                    (AppThemeSkin.SlateMist, "dashboard-slatemist.png"),
                    (AppThemeSkin.WarmSand, "dashboard-warmsand.png")
                ];
                foreach (var (skin, fileName) in skins)
                {
                    DarkPalette.ApplySkin(skin);
                    dashboard.SetOverviewChartModeForCapture(Tokra.UI.Views.TrendChartMode.HourlyLine);
                    dashboard.CollapseAllOverviewModelRowsForCapture();
                    dashboard.ScrollOverviewForCapture(toBottom: false);
                    dashboard.PrepareForCapture(1200, 800);
                    PumpUi(100);
                    CaptureFormToPng(dashboard, Path.Combine(outputDir, fileName));
                }

                // 自定义日期范围 + 日期弹层展开态 + 顶部状态横幅验收图
                DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
                dashboard.SetDateSelectionForCapture(customSelection);
                dashboard.UpdateSnapshot(customBundle.Snapshot, customBundle.Comparison, customBundle.ProjectTrendProvider);
                dashboard.PrepareForCapture(1200, 800);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "shell-custom-date-obsidian.png"));

                // 日期范围双栏弹层展开态合成图（使用真实 DateRangePickerCanvas 渲染叠加于顶栏日期按钮下方）
                CaptureFormWithDatePickerOverlay(dashboard, customSelection, todayDate, Path.Combine(outputDir, "shell-datepicker-open.png"));

                dashboard.SetRefreshIssueForCapture("部分数据源路径不可用（示例告警），当前仅展示已成功读取的数据。", isFatal: false);
                PumpUi(80);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "shell-banner-warning.png"));
                dashboard.SetRefreshIssueForCapture(null);

                // 900x600 收折侧栏与 1050x700 展开侧栏验收图
                dashboard.SetDateSelectionForCapture(DateRangeSelection.Today);
                dashboard.UpdateSnapshot(todayBundle.Snapshot, todayBundle.Comparison, todayBundle.ProjectTrendProvider);
                dashboard.PrepareForCapture(900, 600);
                PumpUi(80);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "shell-narrow-900x600.png"));

                dashboard.PrepareForCapture(1050, 700);
                PumpUi(80);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "shell-wide-1050x700.png"));

                // 展开 4 段构成明细抽屉 + 精准定位到模型表顶
                DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
                dashboard.PrepareForCapture(1200, 800);
                dashboard.ExpandFirstOverviewModelRowForCapture();
                dashboard.ScrollOverviewToModelTableForCapture();
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "dashboard-obsidian-drawer.png"));

                // 极客终端按来源堆叠柱图模式
                DarkPalette.ApplySkin(AppThemeSkin.Terminal);
                dashboard.CollapseAllOverviewModelRowsForCapture();
                dashboard.ScrollOverviewForCapture(toBottom: false);
                dashboard.SetOverviewChartModeForCapture(Tokra.UI.Views.TrendChartMode.StackedBySource);
                dashboard.PrepareForCapture(1200, 800);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "dashboard-terminal-stacked.png"));

                // 840x540 窄屏响应式（收折图标轨 + 顶部溢出菜单 + 2x2 KPI）
                DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
                dashboard.SetOverviewChartModeForCapture(Tokra.UI.Views.TrendChartMode.HourlyLine);
                dashboard.SetDateSelectionForCapture(DateRangeSelection.AllTime);
                dashboard.UpdateSnapshot(allTimeBundle.Snapshot, allTimeBundle.Comparison, allTimeBundle.ProjectTrendProvider);
                dashboard.ScrollOverviewForCapture(toBottom: false);
                dashboard.PrepareForCapture(840, 540);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "dashboard-narrow-top.png"));

                dashboard.ScrollOverviewToSourceQuotaForCapture();
                PumpUi(80);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "dashboard-narrow-mid.png"));

                dashboard.ExpandFirstOverviewModelRowForCapture();
                dashboard.ScrollOverviewToModelTableForCapture();
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "dashboard-narrow-table.png"));

                // 热力图页签
                dashboard.SetDateSelectionForCapture(DateRangeSelection.Today);
                dashboard.UpdateSnapshot(todayBundle.Snapshot, todayBundle.Comparison, todayBundle.ProjectTrendProvider);
                dashboard.SelectTab(DashboardTab.Heatmap);
                dashboard.SetHeatmapMetricForCapture(Tokra.UI.Views.HeatmapMetric.Tokens);

                DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
                dashboard.PrepareForCapture(1200, 800);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage4-heatmap-obsidian.png"));

                DarkPalette.ApplySkin(AppThemeSkin.Terminal);
                dashboard.PrepareForCapture(1200, 800);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage4-heatmap-terminal.png"));

                DarkPalette.ApplySkin(AppThemeSkin.Paper);
                dashboard.PrepareForCapture(1200, 800);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage4-heatmap-paper.png"));

                DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
                dashboard.PrepareForCapture(840, 540);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage4-heatmap-narrow.png"));

                // 战绩卡页签（含自定义日期范围同步验收图）
                dashboard.SelectTab(DashboardTab.Share);
                DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
                dashboard.SetSharePosterStyleForCapture(Tokra.UI.Views.SharePosterStyle.Cyber);
                dashboard.SetShareTiltPreviewForCapture(null, null);
                dashboard.PrepareForCapture(1200, 800);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage4-share-cyber.png"));

                dashboard.SetDateSelectionForCapture(customSelection);
                dashboard.UpdateSnapshot(customBundle.Snapshot, customBundle.Comparison, customBundle.ProjectTrendProvider);
                dashboard.PrepareForCapture(1200, 800);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage4-share-custom-date.png"));

                dashboard.SetDateSelectionForCapture(DateRangeSelection.Today);
                dashboard.UpdateSnapshot(todayBundle.Snapshot, todayBundle.Comparison, todayBundle.ProjectTrendProvider);
                dashboard.SetShareTiltPreviewForCapture(0.84f, 0.22f);
                PumpUi(80);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage5-share-3d-tilt.png"));

                dashboard.SetShareTiltPreviewForCapture(null, null);
                dashboard.SetSharePosterStyleForCapture(Tokra.UI.Views.SharePosterStyle.Gold);
                PumpUi(80);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage4-share-gold.png"));

                DarkPalette.ApplySkin(AppThemeSkin.Paper);
                dashboard.SetSharePosterStyleForCapture(Tokra.UI.Views.SharePosterStyle.Paper);
                dashboard.PrepareForCapture(1200, 800);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage4-share-paper.png"));

                // 项目与会话页签（含同名不同路径项目选中展开每日趋势图：1200x800 与 840x540）
                dashboard.SetDateSelectionForCapture(customSelection);
                dashboard.UpdateSnapshot(customBundle.Snapshot, customBundle.Comparison, customBundle.ProjectTrendProvider);
                dashboard.SelectTab(DashboardTab.Projects);
                dashboard.ScrollProjectsForCapture(toSessions: false);

                DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
                dashboard.PrepareForCapture(1200, 800);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage5-projects-obsidian.png"));

                string? trendTargetWorkspace = customBundle.Snapshot.Analytics?.ProjectList
                    .FirstOrDefault(p => !p.IsUnattributed && !string.IsNullOrWhiteSpace(p.WorkspacePath))?.WorkspacePath;
                if (!string.IsNullOrWhiteSpace(trendTargetWorkspace) && dashboard.SelectProjectForCapture(trendTargetWorkspace))
                {
                    dashboard.ScrollProjectsToTrendForCapture();
                    PumpUi(100);
                    CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage5-projects-trend-1200.png"));

                    dashboard.PrepareForCapture(840, 540);
                    dashboard.ScrollProjectsToTrendForCapture();
                    PumpUi(100);
                    CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage5-projects-trend-840.png"));

                    // 还原 1200 宽屏并取消选中继续拍全项目图
                    dashboard.PrepareForCapture(1200, 800);
                    dashboard.SetDateSelectionForCapture(DateRangeSelection.AllTime);
                    dashboard.UpdateSnapshot(allTimeBundle.Snapshot, allTimeBundle.Comparison, allTimeBundle.ProjectTrendProvider);
                }
                else
                {
                    dashboard.SetDateSelectionForCapture(DateRangeSelection.AllTime);
                    dashboard.UpdateSnapshot(allTimeBundle.Snapshot, allTimeBundle.Comparison, allTimeBundle.ProjectTrendProvider);
                }

                dashboard.ScrollProjectsForCapture(toSessions: true);
                PumpUi(80);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage5-projects-sessions.png"));

                dashboard.ScrollProjectsToBloatedForCapture();
                PumpUi(80);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage5-projects-bloated.png"));

                DarkPalette.ApplySkin(AppThemeSkin.Terminal);
                dashboard.ScrollProjectsForCapture(toSessions: false);
                dashboard.PrepareForCapture(1200, 800);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage5-projects-terminal.png"));

                DarkPalette.ApplySkin(AppThemeSkin.Paper);
                dashboard.PrepareForCapture(1200, 800);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage5-projects-paper.png"));

                DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
                dashboard.PrepareForCapture(840, 540);
                dashboard.ScrollProjectsForCapture(toSessions: false);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage5-projects-narrow.png"));

                dashboard.ScrollProjectsForCapture(toSessions: true);
                PumpUi(80);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage5-projects-narrow-sessions.png"));

                // 模型体检页签（含重复检测趋势折线断线 + 45 分钟连续异常告警 + 无 CLI 禁用防护态）
                dashboard.SelectTab(DashboardTab.ModelHealth);
                dashboard.ScrollModelHealthForCapture(toBottom: false);

                DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
                dashboard.PrepareForCapture(1200, 800);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage6-health-obsidian.png"));

                dashboard.SelectCodexModelForCapture("gpt-6.2-sol");
                dashboard.ScrollModelHealthToTrendForCapture();
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage6-health-trend-gap.png"));

                dashboard.SelectCodexModelForCapture("gpt-6.3-astra");
                dashboard.ScrollModelHealthToTrendForCapture();
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage6-health-trend-alert.png"));

                dashboard.ScrollModelHealthForCapture(toBottom: true);
                PumpUi(80);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage6-health-obsidian-bottom.png"));

                if (noCliHealth is not null)
                {
                    dashboard.UpdateCodexHealth(noCliHealth);
                    dashboard.ScrollModelHealthForCapture(toBottom: false);
                    dashboard.PrepareForCapture(1200, 800);
                    PumpUi(100);
                    CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage6-health-nocli.png"));
                    dashboard.UpdateCodexHealth(capHealth);
                }

                DarkPalette.ApplySkin(AppThemeSkin.Terminal);
                dashboard.ScrollModelHealthForCapture(toBottom: false);
                dashboard.PrepareForCapture(1200, 800);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage6-health-terminal.png"));

                DarkPalette.ApplySkin(AppThemeSkin.Paper);
                dashboard.PrepareForCapture(1200, 800);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage6-health-paper.png"));

                DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
                dashboard.PrepareForCapture(840, 540);
                dashboard.ScrollModelHealthForCapture(toBottom: false);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage6-health-narrow.png"));

                // 总览空状态验收图（无日志源 vs 当前筛选范围无记录）
                dashboard.SelectTab(DashboardTab.Overview);
                DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
                string missingRoot = Path.Combine(syntheticTempRoot ?? Path.GetTempPath(), "missing_sources_demo");
                var emptyPaths = new DataSourcePaths
                {
                    AntigravityConversationsDir = Path.Combine(missingRoot, "antigravity"),
                    AntigravitySummariesDbPath = Path.Combine(missingRoot, "agy_summaries.db"),
                    CodexSessionsDir = Path.Combine(missingRoot, "codex", "sessions"),
                    CodexArchivedSessionsDir = Path.Combine(missingRoot, "codex", "archived_sessions"),
                    CodexSessionIndexPath = Path.Combine(missingRoot, "codex", "session_index.jsonl"),
                    DshLedgerPath = Path.Combine(missingRoot, "dsh", "ledger.json"),
                    MagpieUsagePath = Path.Combine(missingRoot, "magpie", "usage.jsonl"),
                    ClaudeProjectsDir = Path.Combine(missingRoot, "claude", "projects"),
                    ClaudeSessionsDir = Path.Combine(missingRoot, "claude", "sessions"),
                    ClaudeHistoryPath = Path.Combine(missingRoot, "claude", "history.jsonl"),
                    ClaudeStatsCachePath = Path.Combine(missingRoot, "claude", "stats-cache.json")
                };
                var emptyService = new TokenAggregatorService(emptyPaths);
                TokenSnapshot noSourceSnap = emptyService.RefreshAsync(TimeRangePreset.Today).GetAwaiter().GetResult();
                dashboard.SetDateSelectionForCapture(DateRangeSelection.Today);
                dashboard.UpdateSnapshot(noSourceSnap, comparison: null);
                dashboard.PrepareForCapture(1200, 800);
                PumpUi(80);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "overview-empty-nosources.png"));

                TokenSnapshot noRecordSnap = service.QueryPeriod(todayDate.AddYears(-2), todayDate.AddYears(-2));
                dashboard.SetDateSelectionForCapture(DateRangeSelection.FromCustom(todayDate.AddYears(-2), todayDate.AddYears(-2)));
                dashboard.UpdateSnapshot(noRecordSnap, comparison: null);
                dashboard.PrepareForCapture(1200, 800);
                PumpUi(80);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "overview-empty-norecords.png"));

                // 还原今日快照
                dashboard.SetDateSelectionForCapture(DateRangeSelection.Today);
                dashboard.UpdateSnapshot(todayBundle.Snapshot, todayBundle.Comparison, todayBundle.ProjectTrendProvider);

                // Tooltip 多主题实拍画廊
                CaptureTooltipShowcase(dashboard, today, AppThemeSkin.Obsidian, Path.Combine(outputDir, "tooltip-obsidian.png"));
                CaptureTooltipShowcase(dashboard, today, AppThemeSkin.Terminal, Path.Combine(outputDir, "tooltip-terminal.png"));
                CaptureTooltipShowcase(dashboard, today, AppThemeSkin.Paper, Path.Combine(outputDir, "tooltip-paper.png"));
                CaptureTooltipShowcase(dashboard, today, AppThemeSkin.WarmSand, Path.Combine(outputDir, "tooltip-warmsand.png"));

                dashboard.AllowCloseForShutdown();
                dashboard.Close();
            }

            // 3. 捕获 5 分区偏好设置工作台与本地报表导出向导（深色曜石 + 浅色晨纸）
            CaptureSettingsAndExportDialogs(outputDir, service, customSelection, customBundle, capHealth, todayDate);

            string modeLabel = useSynthetic ? "（合成脱敏演示数据）" : "（本机数据）";
            Console.WriteLine($"[PASS] 已成功输出全矩阵界面截图{modeLabel}至：{Path.GetFullPath(outputDir)}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] --capture-dir 失败：{ex}");
            return 1;
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(syntheticTempRoot) && Directory.Exists(syntheticTempRoot))
            {
                try
                {
                    Directory.Delete(syntheticTempRoot, recursive: true);
                }
                catch
                {
                    // 忽略临时目录清理竞争
                }
            }
        }
    }

    private static void CaptureHudShowcase(FloatingCapsuleForm capsule, string filePath)
    {
        int dpi = capsule.DeviceDpi > 0 ? capsule.DeviceDpi : 96;
        AppThemeSkin[] skins = [AppThemeSkin.Obsidian, AppThemeSkin.Terminal, AppThemeSkin.Paper];
        int colW = DarkPalette.S(326f, dpi);
        int gap = DarkPalette.S(20f, dpi);
        int pad = DarkPalette.S(22f, dpi);
        int innerPad = DarkPalette.S(16f, dpi);
        int canvasW = pad * 2 + colW * 3 + gap * 2;
        int canvasH = DarkPalette.S(338f, dpi);

        using var canvas = new Bitmap(canvasW, canvasH, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(canvas);
        DarkPalette.ConfigureHighQuality(g);
        DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
        DarkPalette.PaintAppBackground(g, new Rectangle(0, 0, canvasW, canvasH), dpi);

        for (int i = 0; i < skins.Length; i++)
        {
            AppThemeSkin skin = skins[i];
            DarkPalette.ApplySkin(skin);
            capsule.ApplyTheme();

            int x = pad + i * (colW + gap);
            var cellRect = new Rectangle(x, pad, colW, canvasH - pad * 2);
            using (var cellBg = new SolidBrush(DarkPalette.WindowBg))
            using (var cellBorder = new Pen(DarkPalette.Border, 1f))
            {
                DarkPalette.FillRoundedRect(g, cellBg, cellRect, DarkPalette.Sf(12f, dpi));
                DarkPalette.DrawRoundedRect(g, cellBorder, cellRect, DarkPalette.Sf(12f, dpi));
            }

            using (var titleFont = DarkPalette.CreateUiPixelFont(11.5f, dpi, FontStyle.Bold))
            using (var titleBrush = new SolidBrush(DarkPalette.TextSecondary))
            using (var tagFont = DarkPalette.CreateUiPixelFont(9.0f, dpi, FontStyle.Regular))
            using (var tagBrush = new SolidBrush(DarkPalette.TextMuted))
            {
                g.DrawString(DarkPalette.Current.FullLabel, titleFont, titleBrush, x + innerPad, pad + DarkPalette.S(12f, dpi));

                using Bitmap compact = capsule.RenderStateBitmap(HudVisualMode.CompactCapsule, simulatePulse: i == 0);
                g.DrawImageUnscaled(compact, x + innerPad, pad + DarkPalette.S(42f, dpi));

                using Bitmap stripV = capsule.RenderStateBitmap(HudVisualMode.DockedStrip, HudDockEdge.Right, simulatePulse: i == 0);
                int svX = x + colW - stripV.Width - innerPad;
                int svY = pad + DarkPalette.S(38f, dpi);
                g.DrawImageUnscaled(stripV, svX, svY);

                using Bitmap stripH = capsule.RenderStateBitmap(HudVisualMode.DockedStrip, HudDockEdge.Top);
                int shY = pad + DarkPalette.S(86f, dpi);
                g.DrawImageUnscaled(stripH, x + innerPad, shY);
                g.DrawString("贴边自动收起细光条（上 / 侧边）", tagFont, tagBrush, x + innerPad + stripH.Width + DarkPalette.S(8f, dpi), shY - DarkPalette.S(4f, dpi));

                // 三套皮肤统一采用向上展开结构，确保并排对比行对齐清晰
                using Bitmap expanded = capsule.RenderStateBitmap(HudVisualMode.ExpandedCard, expandsUpward: true);
                g.DrawImageUnscaled(expanded, x + innerPad, pad + DarkPalette.S(112f, dpi));
            }
        }

        DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
        canvas.Save(filePath, ImageFormat.Png);
    }

    private static void CaptureTooltipShowcase(DetailDashboardForm dashboard, TokenSnapshot snap, AppThemeSkin skin, string filePath)
    {
        DarkPalette.ApplySkin(skin);
        dashboard.ApplyTheme();

        string[] samples =
        [
            "立即刷新本地日志 (F5)",
            $"切换主题：{DarkPalette.Current.FullLabel}",
            $"总消耗：{snap.TotalTokens:N0} tokens（{snap.TotalCalls:N0} 次调用）\nAntigravity：94,350,200\nCodex：67,920,100\ndsh：106,430,800\nClaude Code：28,540,600",
            $"Tokra\n路径：D:\\Workspace\\Tokra\\submodules\\telemetry-core\n累计消耗：128,450,000 tokens（842 次调用）\n缓存命中率：94.6% · 估算 $34.18\n工具分布：Antigravity 82.1万 · Codex 46.3万\n点击卡片可筛选下方对应工作区会话",
            $"今日总消耗：{snap.TotalTokens:N0} tokens（{snap.TotalCalls:N0} 次调用）\nPrompt Cache 命中率：{TokenAggregatorService.FormatPercent(snap.CacheHitRate)} · 估算 {ModelPricingService.FormatUsd(snap.EstimatedCostUsd)}\n────\nAntigravity：94,350,200（412 次 · 缓存 95.8%）\nCodex：67,920,100（238 次 · 缓存 94.2%）\ndsh：106,430,800（743 次 · 缓存 94.7%）\nClaude Code：28,540,600（156 次 · 缓存 91.5%）\n左键展开仪表盘 · 拖拽吸边 · 点 × 隐藏 · 右键菜单"
        ];

        var cards = new List<Bitmap>(samples.Length);
        try
        {
            foreach (string s in samples)
            {
                cards.Add(dashboard.RenderToolTipPreviewForCapture(s));
            }

            int pad = 22;
            int topRowH = Math.Max(cards[0].Height, cards[1].Height);
            int row2Y = pad + topRowH + 14;
            // 右列下方：悬浮胶囊完整多行卡片 + 新版独立顶层 FloatingToastPopup（成功 & 警示）
            int col2X = Math.Max(pad + cards[2].Width + 24, pad + cards[3].Width + 24);
            using Bitmap toastOk = Tokra.UI.Controls.FloatingToastPopup.RenderPreviewBitmap("已复制算力战绩摘要到剪贴板！", isWarning: false, dpi: 96);
            using Bitmap toastWarn = Tokra.UI.Controls.FloatingToastPopup.RenderPreviewBitmap("剪贴板暂时被占用，请重试", isWarning: true, dpi: 96);

            int canvasW = Math.Max(
                Math.Max(pad + cards[0].Width + 16 + cards[1].Width + pad, col2X + Math.Max(cards[4].Width, toastOk.Width) + pad),
                1080);
            int rightColH = row2Y + cards[4].Height + 12 + toastOk.Height + 6 + toastWarn.Height + pad;
            int canvasH = Math.Max(row2Y + cards[2].Height + 12 + cards[3].Height + pad, rightColH);

            using var canvas = new Bitmap(canvasW, canvasH, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(canvas);
            DarkPalette.ConfigureHighQuality(g);
            DarkPalette.PaintAppBackground(g, new Rectangle(0, 0, canvas.Width, canvas.Height), 96);

            // 第一行：2 个单行气泡（完整显示，无任何遮挡）
            g.DrawImageUnscaled(cards[0], pad, pad);
            g.DrawImageUnscaled(cards[1], pad + cards[0].Width + 16, pad);

            // 左列下方：多行 KPI 卡片 + 多行项目卡片（带长路径换行，完整展示底部阴影）
            g.DrawImageUnscaled(cards[2], pad, row2Y);
            g.DrawImageUnscaled(cards[3], pad, row2Y + cards[2].Height + 12);

            // 右列下方：悬浮胶囊完整多行卡片 + 顶层 Toast 浮窗预览
            g.DrawImageUnscaled(cards[4], col2X, row2Y);
            int toastY = row2Y + cards[4].Height + 12;
            g.DrawImageUnscaled(toastOk, col2X, toastY);
            g.DrawImageUnscaled(toastWarn, col2X, toastY + toastOk.Height + 6);

            canvas.Save(filePath, System.Drawing.Imaging.ImageFormat.Png);
        }
        finally
        {
            foreach (Bitmap b in cards)
            {
                b.Dispose();
            }
        }
    }

    private static void CaptureFormWithDatePickerOverlay(
        DetailDashboardForm dashboard,
        DateRangeSelection selection,
        DateOnly today,
        string filePath)
    {
        dashboard.PerformLayout();
        dashboard.Invalidate(true);
        dashboard.Update();
        Application.DoEvents();

        int width = Math.Max(1, dashboard.Width);
        int height = Math.Max(1, dashboard.Height);
        using var baseBmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        bool captured = false;
        if (dashboard.IsHandleCreated)
        {
            using var gBase = Graphics.FromImage(baseBmp);
            IntPtr hdc = gBase.GetHdc();
            try
            {
                const uint PW_RENDERFULLCONTENT = 0x00000002;
                captured = PrintWindow(dashboard.Handle, hdc, PW_RENDERFULLCONTENT);
            }
            finally
            {
                gBase.ReleaseHdc(hdc);
            }
        }
        if (!captured)
        {
            dashboard.DrawToBitmap(baseBmp, new Rectangle(0, 0, width, height));
        }

        using var popupBmp = dashboard.RenderDatePickerPopupPreviewForCapture(selection, today);
        Control anchor = dashboard.HeaderBar.RangeTriggerControl;
        Point anchorTopLeft = dashboard.PointToClient(anchor.PointToScreen(Point.Empty));
        int gap = DarkPalette.S(6f, dashboard.DeviceDpi);
        int x = Math.Clamp(anchorTopLeft.X + anchor.Width - popupBmp.Width, gap, Math.Max(gap, width - popupBmp.Width - gap));
        int y = Math.Clamp(anchorTopLeft.Y + anchor.Height + gap, gap, Math.Max(gap, height - popupBmp.Height - gap));

        using (var g = Graphics.FromImage(baseBmp))
        {
            DarkPalette.ConfigureHighQuality(g);
            // 绘制柔和弹窗投影后叠加真实 DateRangePickerCanvas 位图
            using var shadowBrush = new SolidBrush(Color.FromArgb(88, 0, 0, 0));
            DarkPalette.FillRoundedRect(
                g,
                shadowBrush,
                new RectangleF(x + 4, y + 6, popupBmp.Width, popupBmp.Height),
                DarkPalette.Sf(DarkPalette.Current.ShowHudCorners ? 4f : 12f, dashboard.DeviceDpi));
            g.DrawImageUnscaled(popupBmp, x, y);
        }

        baseBmp.Save(filePath, ImageFormat.Png);
    }

    private static void CaptureSettingsAndExportDialogs(
        string outputDir,
        TokenAggregatorService service,
        DateRangeSelection selection,
        DashboardQueryBundle bundle,
        CodexHealthStateSnapshot healthState,
        DateOnly todayDate)
    {
        using Icon icon = AppIconFactory.CreateAppIcon();
        var demoAnalysis = new AnalysisOptions
        {
            CodexHome = @"C:\Demo\.codex",
            DefaultCacheSeconds = 300,
            BudgetAlerts = true,
            HudMetric = HudMetric.Tokens,
            Prices =
            {
                ["gpt-6.2-sol"] = new ModelPrice(2.5, 0.25, 3.0, 12.0)
            },
            CacheSeconds =
            {
                ["claude-opus-4-6"] = 600
            }
        };
        var demoAppSettings = new AppSettings
        {
            DailyBudgetUsd = 30.0,
            CapsuleVisible = true,
            HudPinMode = HudPinMode.AlwaysOnTop,
            HudAutoHideFullscreen = true,
            HudOpacity = 0.78
        };

        Rectangle work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Point loc = new(work.Left + 48, work.Top + 48);

        // 1) 设置工作台 5 分区（Obsidian）
        DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
        using (var settingsDlg = new SettingsDialog(
            demoAnalysis, demoAppSettings, bundle.Snapshot, icon,
            SettingsSection.DataSources, isCodexProbing: false, onRescanRequested: null, saveAnalysisToDisk: false))
        {
            settingsDlg.StartPosition = FormStartPosition.Manual;
            settingsDlg.Location = loc;
            settingsDlg.Show();

            (SettingsSection Sec, string FileName)[] sections =
            [
                (SettingsSection.DataSources, "dialog-settings-datasources.png"),
                (SettingsSection.Pricing, "dialog-settings-pricing.png"),
                (SettingsSection.BudgetAndCache, "dialog-settings-budget.png"),
                (SettingsSection.FloatingHud, "dialog-settings-hud.png"),
                (SettingsSection.About, "dialog-settings-about.png")
            ];
            foreach (var (sec, fileName) in sections)
            {
                settingsDlg.SelectSection(sec);
                PumpUi(80);
                CaptureFormToPng(settingsDlg, Path.Combine(outputDir, fileName));
            }
            settingsDlg.Close();
        }

        // 2) 设置工作台晨纸浅色（Paper）
        DarkPalette.ApplySkin(AppThemeSkin.Paper);
        using (var settingsPaper = new SettingsDialog(
            demoAnalysis, demoAppSettings, bundle.Snapshot, icon,
            SettingsSection.Pricing, isCodexProbing: false, onRescanRequested: null, saveAnalysisToDisk: false))
        {
            settingsPaper.StartPosition = FormStartPosition.Manual;
            settingsPaper.Location = loc;
            settingsPaper.Show();
            PumpUi(80);
            CaptureFormToPng(settingsPaper, Path.Combine(outputDir, "dialog-settings-paper.png"));
            settingsPaper.Close();
        }

        // 3) 导出报表向导（Excel 隐私提示态：Obsidian 与 Paper）
        DateOnly from = bundle.From ?? bundle.Snapshot.From ?? todayDate;
        DateOnly to = bundle.To ?? bundle.Snapshot.To ?? todayDate;
        if (to < from) from = to;
        PeriodComparison comparison = selection.Kind == DateRangeKind.AllTime
            ? new PeriodComparison(
                new PeriodTotals(from, to, bundle.Snapshot.TotalTokens, bundle.Snapshot.TotalCalls, bundle.Snapshot.OutputTokens, bundle.Snapshot.EstimatedCostUsd, bundle.Snapshot.CacheSavedUsd, bundle.Snapshot.CacheHitRate),
                new PeriodTotals(DateOnly.MinValue, DateOnly.MinValue, 0, 0, 0, 0, 0, 0))
            : (bundle.Comparison
                ?? SafeCompare(service, from, to, null)
                ?? new PeriodComparison(
                    new PeriodTotals(from, to, bundle.Snapshot.TotalTokens, bundle.Snapshot.TotalCalls, bundle.Snapshot.OutputTokens, bundle.Snapshot.EstimatedCostUsd, bundle.Snapshot.CacheSavedUsd, bundle.Snapshot.CacheHitRate),
                    new PeriodTotals(DateOnly.MinValue, DateOnly.MinValue, 0, 0, 0, 0, 0, 0)));
        IReadOnlyList<ProjectDay> projects = service.ProjectTrend(from, to);
        IReadOnlyList<ProbePoint> probes = ProbePoint.History(healthState.Probes)
            .Where(p =>
            {
                DateOnly d = DateOnly.FromDateTime(p.At.LocalDateTime);
                return d >= from && d <= to;
            })
            .ToArray();
        string rangeLabel = selection.GetDisplayLabel(todayDate);

        foreach (var (skin, fileName) in new[] { (AppThemeSkin.Obsidian, "dialog-export-xlsx.png"), (AppThemeSkin.Paper, "dialog-export-paper.png") })
        {
            DarkPalette.ApplySkin(skin);
            using var exportDlg = new ExportDialog(
                rangeLabel, from, to, null, bundle.Snapshot, projects, probes, comparison, icon);
            exportDlg.StartPosition = FormStartPosition.Manual;
            exportDlg.Location = loc;
            exportDlg.Show();
            PumpUi(80);
            CaptureFormToPng(exportDlg, Path.Combine(outputDir, fileName));
            exportDlg.Close();
        }

        DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
    }

    private static void PumpUi(int waitMs)
    {
        Application.DoEvents();
        Thread.Sleep(waitMs);
        Application.DoEvents();
    }

    private static void CaptureFormToPng(Form form, string filePath)
    {
        form.PerformLayout();
        form.Invalidate(true);
        form.Update();
        Application.DoEvents();

        int width = Math.Max(1, form.Width);
        int height = Math.Max(1, form.Height);
        using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        bool captured = false;

        if (form.IsHandleCreated)
        {
            using var g = Graphics.FromImage(bmp);
            IntPtr hdc = g.GetHdc();
            try
            {
                const uint PW_RENDERFULLCONTENT = 0x00000002;
                captured = PrintWindow(form.Handle, hdc, PW_RENDERFULLCONTENT);
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }

        if (!captured)
        {
            form.DrawToBitmap(bmp, new Rectangle(0, 0, width, height));
        }

        bmp.Save(filePath, ImageFormat.Png);
    }

    private static void ValidateSnapshot(TokenSnapshot snap, string label, List<string> errors)
    {
        if (snap.TotalCalls < 0) errors.Add($"{label}: TotalCalls < 0");
        if (snap.UncachedInputTokens < 0) errors.Add($"{label}: UncachedInputTokens < 0");
        if (snap.CacheReadTokens < 0) errors.Add($"{label}: CacheReadTokens < 0");
        if (snap.CacheWriteTokens < 0) errors.Add($"{label}: CacheWriteTokens < 0");
        if (snap.OutputTokens < 0) errors.Add($"{label}: OutputTokens < 0");
        if (snap.ReasoningTokens < 0) errors.Add($"{label}: ReasoningTokens < 0");

        long expectedInput = snap.UncachedInputTokens + snap.CacheReadTokens + snap.CacheWriteTokens;
        if (snap.TotalInputTokens != expectedInput)
        {
            errors.Add($"{label}: TotalInputTokens ({snap.TotalInputTokens}) != 拆分之和 ({expectedInput})");
        }

        long expectedTotal = snap.TotalInputTokens + snap.OutputTokens;
        if (snap.TotalTokens != expectedTotal)
        {
            errors.Add($"{label}: TotalTokens ({snap.TotalTokens}) != TotalInput + Output ({expectedTotal})");
        }

        if (double.IsNaN(snap.CacheHitRate) || double.IsInfinity(snap.CacheHitRate) || snap.CacheHitRate < 0.0 || snap.CacheHitRate > 1.0)
        {
            errors.Add($"{label}: CacheHitRate 超界 ({snap.CacheHitRate})");
        }

        if (double.IsNaN(snap.ReasoningShare) || double.IsInfinity(snap.ReasoningShare) || snap.ReasoningShare < 0.0)
        {
            errors.Add($"{label}: ReasoningShare 非法 ({snap.ReasoningShare})");
        }

        if (snap.ByTool.Count != 4)
        {
            errors.Add($"{label}: ByTool 应包含 4 个工具，实际 {snap.ByTool.Count}");
        }

        foreach (ToolSummary t in snap.ByTool)
        {
            if (t.Calls < 0 || t.UncachedInputTokens < 0 || t.CacheReadTokens < 0 || t.CacheWriteTokens < 0 || t.OutputTokens < 0 || t.ReasoningTokens < 0)
            {
                errors.Add($"{label}/{t.DisplayName}: 存在负值计数");
            }

            if (double.IsNaN(t.CacheHitRate) || double.IsInfinity(t.CacheHitRate) || t.CacheHitRate < 0.0 || t.CacheHitRate > 1.0)
            {
                errors.Add($"{label}/{t.DisplayName}: CacheHitRate 超界 ({t.CacheHitRate})");
            }
        }

        long prevModelTotal = long.MaxValue;
        foreach (ModelUsageRow m in snap.ByModel)
        {
            if (m.Calls < 0 || m.UncachedInputTokens < 0 || m.CacheReadTokens < 0 || m.CacheWriteTokens < 0 || m.OutputTokens < 0 || m.ReasoningTokens < 0)
            {
                errors.Add($"{label}/{m.ToolDisplayName}/{m.ModelName}: 存在负值计数");
            }

            if (double.IsNaN(m.CacheHitRate) || double.IsInfinity(m.CacheHitRate) || m.CacheHitRate < 0.0 || m.CacheHitRate > 1.0)
            {
                errors.Add($"{label}/{m.ToolDisplayName}/{m.ModelName}: CacheHitRate 超界 ({m.CacheHitRate})");
            }

            if (m.TotalTokens > prevModelTotal)
            {
                errors.Add($"{label}: ByModel 未按 TotalTokens 降序排列 ({m.ModelName})");
            }

            prevModelTotal = m.TotalTokens;
        }

        if (snap.Analytics is AnalyticsSummary analytics)
        {
            if (double.IsNaN(analytics.EstimatedCostUsd) || double.IsInfinity(analytics.EstimatedCostUsd) || analytics.EstimatedCostUsd < 0.0)
            {
                errors.Add($"{label}: EstimatedCostUsd 非法 ({analytics.EstimatedCostUsd})");
            }

            if (double.IsNaN(analytics.CacheSavedUsd) || double.IsInfinity(analytics.CacheSavedUsd) || analytics.CacheSavedUsd < 0.0)
            {
                errors.Add($"{label}: CacheSavedUsd 非法 ({analytics.CacheSavedUsd})");
            }

            if (analytics.ByHour.Count != 24)
            {
                errors.Add($"{label}: ByHour 应为 24 项，实际 {analytics.ByHour.Count}");
            }

            if (analytics.Rolling5HourTotalTokens > snap.TotalTokens ||
                analytics.RangeDailySeries.Sum(d => d.TotalTokens) != snap.TotalTokens ||
                snap.ByModel.Sum(m => m.TotalTokens) != snap.TotalTokens || snap.ByTool.Sum(t => t.TotalTokens) != snap.TotalTokens)
                errors.Add($"{label}: 范围内窗口、日期、模型或来源统计不一致");

            long hourSum = analytics.ByHour.Sum(h => h.TotalTokens) + analytics.UnknownHourTokens;
            if (hourSum != snap.TotalTokens)
            {
                errors.Add($"{label}: ByHour + UnknownHour ({hourSum}) != TotalTokens ({snap.TotalTokens})");
            }

            if (analytics.LongestStreakDays < analytics.CurrentStreakDays || analytics.CurrentStreakDays < 0)
            {
                errors.Add($"{label}: Streak 天数非法 (longest={analytics.LongestStreakDays}, current={analytics.CurrentStreakDays})");
            }

            if (double.IsNaN(analytics.RecentBurnRatePerMin) || double.IsInfinity(analytics.RecentBurnRatePerMin) || analytics.RecentBurnRatePerMin < 0.0)
            {
                errors.Add($"{label}: RecentBurnRatePerMin 非法 ({analytics.RecentBurnRatePerMin})");
            }

            long projTokenSum = analytics.ProjectList.Sum(p => p.TotalTokens);
            if (projTokenSum != snap.TotalTokens)
            {
                errors.Add($"{label}: ProjectList 总 Token ({projTokenSum}) != Snapshot TotalTokens ({snap.TotalTokens})");
            }

            int actualBloated = analytics.SessionList.Count(s => s.IsContextBloated);
            if (analytics.BloatedSessionCount != actualBloated)
            {
                errors.Add($"{label}: BloatedSessionCount ({analytics.BloatedSessionCount}) != SessionList 膨胀数 ({actualBloated})");
            }
        }
    }

    private static void PrintSnapshotSummary(string title, TokenSnapshot snap)
    {
        Console.WriteLine($"[{title}] 总消耗: {TokenAggregatorService.FormatTokens(snap.TotalTokens)} ({snap.TotalTokens:N0}) | 调用: {snap.TotalCalls:N0} | 缓存命中率: {TokenAggregatorService.FormatPercent(snap.CacheHitRate)} | 耗时: {snap.TotalElapsedMs}ms");
        Console.WriteLine($"  输入: {snap.TotalInputTokens:N0} (新输入 {snap.UncachedInputTokens:N0} + 缓存命中 {snap.CacheReadTokens:N0} + 缓存写入 {snap.CacheWriteTokens:N0}) | 输出: {snap.OutputTokens:N0} (思考 {snap.ReasoningTokens:N0})");
        if (snap.Analytics is AnalyticsSummary a)
        {
            string peakText = a.PeakHour >= 0 ? $"{a.PeakHour:D2}:00-{(a.PeakHour + 1) % 24:D2}:00" : "--";
            string burnText = a.RecentBurnRatePerMin > 0
                ? $"{TokenAggregatorService.FormatTokens((long)Math.Round(a.RecentBurnRatePerMin), TokenUnitMode.Chinese)} tok/min"
                : "空闲";
            Console.WriteLine($"  估算账单: {ModelPricingService.FormatUsd(a.EstimatedCostUsd)} (缓存已省 {ModelPricingService.FormatUsd(a.CacheSavedUsd)}) | 峰值时段: {peakText} | 近期速率: {burnText}");
            Console.WriteLine($"  近5h窗口: {TokenAggregatorService.FormatTokens(a.Rolling5HourTotalTokens, TokenUnitMode.Chinese)} | 364天活跃: {a.DailyHistory.Count} 天 (连击 {a.CurrentStreakDays} / 最长 {a.LongestStreakDays} 天)");
            Console.WriteLine($"  工作区归因: {a.ProjectList.Count} 项 | 近期会话: {a.SessionList.Count} 个 (上下文膨胀 {a.BloatedSessionCount} 个)");
            foreach (ProjectSummary p in a.ProjectList.Take(3))
            {
                Console.WriteLine($"    # [{DarkPalette.GetToolShortCode(p.DominantTool)}] {p.ProjectName} => {TokenAggregatorService.FormatTokens(p.TotalTokens, TokenUnitMode.Chinese)} | 效率 {p.EfficiencyScore}% | {ModelPricingService.FormatUsd(p.EstimatedCostUsd)}");
            }
        }

        foreach (ToolSummary t in snap.ByTool)
        {
            Console.WriteLine($"  - {t.DisplayName,-11}: 总 {TokenAggregatorService.FormatTokens(t.TotalTokens),7} ({t.TotalTokens,12:N0}) | 调用 {t.Calls,5:N0} | 缓存 {TokenAggregatorService.FormatPercent(t.CacheHitRate),6}");
        }

        Console.WriteLine($"  模型条目: {snap.ByModel.Count} 个，告警: {snap.Warnings.Count} 条");
        foreach (ModelUsageRow m in snap.ByModel.Take(5))
        {
            Console.WriteLine($"    * [{m.ToolDisplayName}] {m.ModelName} => 总 {TokenAggregatorService.FormatTokens(m.TotalTokens)} | 缓存 {TokenAggregatorService.FormatPercent(m.CacheHitRate)} | 调用 {m.Calls}");
        }
    }

    private static bool HasFlag(string[] args, string flag)
    {
        return args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryGetArgValue(string[] args, string key, out string? value)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                value = i + 1 < args.Length ? args[i + 1] : null;
                return true;
            }

            string prefix = key + "=";
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                value = arg[prefix.Length..].Trim('"');
                return true;
            }
        }

        value = null;
        return false;
    }

    private static void SignalExistingInstance()
    {
        try
        {
            using var ev = EventWaitHandle.OpenExisting(ActivateEventName);
            ev.Set();
        }
        catch
        {
            // 已有实例尚未创建事件句柄时静默忽略
        }
    }

    private static void EnsureConsoleAttached()
    {
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        if (!Console.IsOutputRedirected && !Console.IsErrorRedirected)
        {
            AttachConsole(ATTACH_PARENT_PROCESS);
            try
            {
                Console.OutputEncoding = utf8NoBom;
            }
            catch
            {
                // 无有效父控制台句柄时静默忽略
            }

            return;
        }

        if (Console.IsOutputRedirected)
        {
            try
            {
                Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8NoBom)
                {
                    AutoFlush = true
                });
            }
            catch
            {
                // 保持默认输出流
            }
        }

        if (Console.IsErrorRedirected)
        {
            try
            {
                Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8NoBom)
                {
                    AutoFlush = true
                });
            }
            catch
            {
                // 保持默认错误流
            }
        }
    }

    private const int ATTACH_PARENT_PROCESS = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    // ==================== 后台托盘与悬浮胶囊主应用上下文 ====================

    private sealed class TokraAppContext : ApplicationContext
    {
        private const int RefreshIntervalMs = 30_000;

        private readonly AppSettingsStore _settingsStore;
        private readonly AppSettings _settings;
        private readonly CollectorIndexCache _indexCache;
        private TokenAggregatorService _aggregator;
        private LocalUsageWatcher _usageWatcher;
        private CodexConfigInspector _codexConfigInspector;
        private readonly CodexHealthStore _codexHealthStore;
        private CodexRouteProbeService _codexProbeService;
        private readonly TrayController _tray;
        private readonly FloatingCapsuleForm _capsule;
        private DetailDashboardForm? _dashboard;
        private SettingsDialog? _activeSettingsDialog;
        // UI 线程维护可交互状态，后台回收任务执行时读取，避免跨线程查询窗体属性。
        private volatile bool _dashboardActive;
        private readonly System.Windows.Forms.Timer _refreshTimer;
        private readonly CancellationTokenSource _shutdownCts = new();
        private CancellationTokenSource? _activeProbeCts;
        private readonly EventWaitHandle? _activateEvent;
        private readonly Thread? _activateListenerThread;

        private CodexHealthStateSnapshot _codexHealthState = CodexHealthStateSnapshot.Empty;
        private CodexEffectiveConfig _cachedCodexConfig = CodexEffectiveConfig.Empty(string.Empty);
        private IReadOnlyList<CodexCatalogModel> _cachedCodexCatalog = Array.Empty<CodexCatalogModel>();
        private IReadOnlyList<CodexPassiveTurnSample> _cachedCodexRecentSamples = Array.Empty<CodexPassiveTurnSample>();
        private volatile string? _probingCodexModel;
        private volatile string? _probingCodexEffort;
        private DateTimeOffset? _probingStartedAt;
        private int _codexHealthEpoch;
        private bool _isRefreshing;
        private bool _isReloadingAnalysis;
        private bool _refreshPending;
        private bool _hasCompletedFirstRefresh;
        private readonly BudgetMonitor _budget = new();
        private AnalysisOptions _analysis = AnalysisOptions.Load();
        private AnalysisOptions? _pendingAnalysisReload;
        private AnalysisOptions? _deferredCodexHomeReload;
        private string? _refreshIssue;
        private bool _refreshIssueFatal;
        private bool _exiting;
        private bool _disposed;
        private bool _initialTrimDone;

        public TokraAppContext()
        {
            _settingsStore = new AppSettingsStore();
            _settings = _settingsStore.Load();

            // 与系统实际注册表自启项保持同步（校验路径指向当前可执行文件），并先应用已保存皮肤
            string currentExePath = Environment.ProcessPath ?? Application.ExecutablePath;
            bool realAutoStart = _settingsStore.IsAutoStartEnabled(currentExePath);
            _settings.StartWithWindows = realAutoStart;
            DarkPalette.ApplySkin(_settings.ThemeSkin);

            var dataPaths = _analysis.ResolvePaths();
            _indexCache = new CollectorIndexCache(persistDebounceMs: 30_000);
            _aggregator = new TokenAggregatorService(dataPaths, _indexCache, _analysis);
            _usageWatcher = new LocalUsageWatcher(dataPaths);
            _codexConfigInspector = new CodexConfigInspector(_analysis.CodexHome);
            _codexHealthStore = new CodexHealthStore();
            _codexProbeService = new CodexRouteProbeService(_codexConfigInspector, _codexHealthStore);

            _tray = new TrayController(BuildTrayMenuState());
            _capsule = new FloatingCapsuleForm(_tray.ContextMenu) { Metric = _analysis.HudMetric };
            _capsule.SetUnitMode(_settings.UnitMode);
            _capsule.ApplySavedPositionOrDefault(_settings.CapsuleX, _settings.CapsuleY, _settings.HudDockEdge);
            _capsule.ApplyPreferences(
                _settings.HudPinMode,
                _settings.HudEdgeAutoHide,
                _settings.HudClickThrough,
                _settings.HudLockPosition,
                _settings.HudAutoHideFullscreen,
                _settings.HudOpacity,
                _settings.HudDockEdge);

            WireEvents();

            // 建立单实例二次启动唤起监听
            try
            {
                _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
                _activateListenerThread = new Thread(ListenForActivationSignal)
                {
                    IsBackground = true,
                    Name = "Tokra.ActivateListener"
                };
                _activateListenerThread.Start();
            }
            catch
            {
                _activateEvent = null;
            }

            _capsule.SetUserVisible(_settings.CapsuleVisible);

            _refreshTimer = new System.Windows.Forms.Timer
            {
                Interval = RefreshIntervalMs
            };
            _refreshTimer.Tick += async (_, _) => await RefreshDataAsync();
            _refreshTimer.Start();

            // 启动后立即异步刷新一次，不阻塞 UI 启动帧
            _ = RefreshDataAsync();
            _ = CheckForUpdatesAsync();
        }

        private async Task CheckForUpdatesAsync()
        {
            Version assemblyVersion = typeof(Program).Assembly.GetName().Version!;
            var currentVersion = new Version(assemblyVersion.Major, assemblyVersion.Minor, assemblyVersion.Build);
            using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            GitHubUpdateChecker.Release? release =
                await GitHubUpdateChecker.CheckAsync(client, currentVersion, _shutdownCts.Token);
            if (_exiting || release is null)
            {
                return;
            }

            DialogResult choice = MessageBox.Show(
                $"发现新版本 v{release.Version}，当前版本为 v{currentVersion}。\n\n是否打开 GitHub 发布页下载？",
                "Tokra · 发现新版本", MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button2);
            if (choice == DialogResult.Yes && !_exiting)
            {
                try
                {
                    using var browser = System.Diagnostics.Process.Start(
                        new System.Diagnostics.ProcessStartInfo(release.DownloadPage.AbsoluteUri) { UseShellExecute = true });
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    MessageBox.Show($"无法打开浏览器。可手动访问：\n{release.DownloadPage}",
                        "Tokra · 下载更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private TrayMenuState BuildTrayMenuState()
        {
            bool dashboardVisible = _dashboard is { IsDisposed: false, Visible: true } d
                && d.WindowState != FormWindowState.Minimized;

            return new TrayMenuState(
                DashboardVisible: dashboardVisible,
                CapsuleVisible: _settings.CapsuleVisible,
                PinMode: _settings.HudPinMode,
                EdgeAutoHide: _settings.HudEdgeAutoHide,
                ClickThrough: _settings.HudClickThrough,
                LockPosition: _settings.HudLockPosition,
                AutoHideFullscreen: _settings.HudAutoHideFullscreen,
                AutoStartEnabled: _settings.StartWithWindows,
                UnitMode: _settings.UnitMode,
                ThemeSkin: _settings.ThemeSkin);
        }

        private void SyncTrayState()
        {
            _tray.SyncMenuState(BuildTrayMenuState());
        }

        private void WireEvents()
        {
            _tray.ShowDashboardRequested += ShowDashboard;
            _tray.ToggleDashboardRequested += ToggleDashboard;
            _tray.ToggleCapsuleRequested += ToggleCapsuleVisibility;
            _tray.PinModeSelected += ApplyHudPinMode;
            _tray.ToggleEdgeAutoHideRequested += ToggleEdgeAutoHide;
            _tray.ToggleClickThroughRequested += ToggleClickThrough;
            _tray.ToggleLockPositionRequested += ToggleLockPosition;
            _tray.ToggleFullscreenAutoHideRequested += ToggleFullscreenAutoHide;
            _tray.ResetPositionRequested += ResetCapsulePosition;
            _tray.RefreshRequested += () => _ = RefreshDataAsync();
            _tray.ToggleUnitModeRequested += () =>
            {
                TokenUnitMode next = _settings.UnitMode == TokenUnitMode.Chinese
                    ? TokenUnitMode.English
                    : TokenUnitMode.Chinese;
                ApplyUnitMode(next);
            };
            _tray.ThemeSkinSelected += ApplyThemeSkin;
            _tray.ToggleAutoStartRequested += ToggleAutoStart;
            _tray.ShowDiagnosticsRequested += ShowDiagnosticsFromTray;
            _tray.ExitRequested += ExitApplication;

            _capsule.ShowDashboardRequested += ShowDashboard;
            _capsule.PositionCommitted += (pos, edge) =>
            {
                _settings.CapsuleX = pos.X;
                _settings.CapsuleY = pos.Y;
                _settings.HudDockEdge = edge;
                SaveSettingsSafely();
            };
            _capsule.OpacityCommitted += opacity =>
            {
                _settings.HudOpacity = opacity;
                SaveSettingsSafely();
            };

            _usageWatcher.DataChanged += OnLocalUsageChanged;
        }

        private void OnLocalUsageChanged()
        {
            if (_exiting || _capsule.IsDisposed || !_capsule.IsHandleCreated)
            {
                return;
            }

            try
            {
                _capsule.BeginInvoke(() =>
                {
                    if (!_exiting)
                    {
                        _ = RefreshDataAsync();
                    }
                });
            }
            catch
            {
                // 忽略退出竞态
            }
        }

        private DetailDashboardForm EnsureDashboard()
        {
            if (_dashboard is { IsDisposed: false })
            {
                return _dashboard;
            }

            DateRangeSelection initialSelection = _settings.GetDateRangeSelection();
            var form = new DetailDashboardForm(initialSelection, _settings.UnitMode, _settings.DailyBudgetUsd);
            form.ApplySavedWindowGeometry(
                _settings.DashboardX,
                _settings.DashboardY,
                _settings.DashboardWidth,
                _settings.DashboardHeight,
                _settings.DashboardMaximized);

            // 统一筛选变更：仅读内存缓存不扫盘，同时持久化日期预设与成对自定义日期
            form.FilterSelectionChanged += (selection, toolFilter) =>
            {
                _settings.ApplyDateRangeSelection(selection);
                SaveSettingsSafely();
                ApplyCachedSelectionImmediately(selection, toolFilter);
            };
            form.UnitModeChanged += ApplyUnitMode;
            form.ThemeSkinChanged += ApplyThemeSkin;
            form.DailyBudgetChanged += budgetUsd =>
            {
                _settings.DailyBudgetUsd = budgetUsd;
                SaveSettingsSafely();
            };
            form.ToggleCapsuleRequested += ToggleCapsuleVisibility;
            form.RefreshRequested += () => _ = RefreshDataAsync();
            form.RescanRequested += () => _ = RefreshDataAsync();
            form.DiagnosticsRequested += ShowDiagnosticsFromTray;
            form.OpenSettingsRequested += HandleOpenSettingsRequested;
            form.ExportRequested += HandleExportRequested;
            form.CodexProbeRequested += (model, effort) => _ = TriggerCodexProbeAsync(model, effort);
            form.CodexProbeCancelRequested += CancelActiveCodexProbe;
            form.CodexSetBaselineRequested += (model, effort) => _ = LockCodexBaselineAsync(model, effort);
            form.CodexClearBaselineRequested += (model, effort) => _ = ClearCodexBaselineAsync(model, effort);
            form.CodexClearProbeHistoryRequested += () => _ = ClearCodexProbeHistoryAsync();
            form.CodexRefreshCatalogRequested += () => _ = RefreshCodexCatalogAsync();
            form.CloseRequested += CloseDashboardToFreeMemory;
            void UpdateTrimState(object? sender, EventArgs e)
            {
                _dashboardActive = form.Visible && form.WindowState != FormWindowState.Minimized;
            }
            form.VisibleChanged += UpdateTrimState;
            form.Resize += UpdateTrimState;
            form.SetCapsuleVisibleState(_settings.CapsuleVisible);
            form.SetRefreshing(_isRefreshing || _isReloadingAnalysis || !_hasCompletedFirstRefresh);
            form.UpdateCodexHealth(_codexHealthState);
            if (_settingsStore.LastLoadFailed && !string.IsNullOrWhiteSpace(_settingsStore.LastLoadWarning))
            {
                form.SetSettingsConfigWarning(_settingsStore.LastLoadWarning);
            }
            if (!string.IsNullOrWhiteSpace(_refreshIssue))
            {
                form.SetRefreshIssue(_refreshIssue, _refreshIssueFatal);
            }
            else if (!string.IsNullOrWhiteSpace(_analysis.Warning))
            {
                form.SetRefreshIssue(_analysis.Warning, isFatalError: false);
            }

            _dashboard = form;
            return form;
        }

        private void ToggleDashboard()
        {
            if (_exiting)
            {
                return;
            }

            if (_dashboard is { IsDisposed: false, Visible: true } d && d.WindowState != FormWindowState.Minimized)
            {
                CloseDashboardToFreeMemory();
            }
            else
            {
                ShowDashboard();
            }
        }

        private void ShowDashboard()
        {
            if (_exiting)
            {
                return;
            }

            DetailDashboardForm dashboard = EnsureDashboard();
            if (!_hasCompletedFirstRefresh)
            {
                // 首次加载完成前严禁将空缓存塞给 UpdateSnapshot，保持加载骨架避免误判「当前范围无记录」
                dashboard.SetRefreshing(true);
            }
            else
            {
                try
                {
                    var bundle = QueryDashboardSelection(dashboard.SelectedDateRange, dashboard.SelectedToolFilter, _aggregator);
                    dashboard.UpdateSnapshot(bundle.Snapshot, bundle.Comparison, bundle.ProjectTrendProvider);
                }
                catch
                {
                    // 容错回退
                }
            }

            if (!dashboard.Visible)
            {
                dashboard.Show();
            }

            if (dashboard.WindowState == FormWindowState.Minimized || HudWindowNative.IsIconic(dashboard.Handle))
            {
                dashboard.WindowState = FormWindowState.Normal;
                HudWindowNative.ShowWindow(dashboard.Handle, HudWindowNative.SW_RESTORE);
            }

            dashboard.BringToFront();
            dashboard.Activate();
            HudWindowNative.SetForegroundWindow(dashboard.Handle);
            SyncTrayState();
        }

        private void CloseDashboardToFreeMemory()
        {
            DetailDashboardForm? form = _dashboard;
            _dashboard = null;
            if (form is not null && !form.IsDisposed)
            {
                SaveDashboardGeometry(form);
                form.AllowCloseForShutdown();
                form.Close();
                form.Dispose();
            }

            _dashboardActive = false;
            SyncTrayState();
            ScheduleTrim(delayMs: 250, compactLoh: true);
        }

        private void SaveDashboardGeometry(DetailDashboardForm form)
        {
            var (x, y, w, h, max) = form.GetWindowGeometry();
            _settings.DashboardX = x;
            _settings.DashboardY = y;
            _settings.DashboardWidth = w;
            _settings.DashboardHeight = h;
            _settings.DashboardMaximized = max;
            SaveSettingsSafely();
        }

        private void ToggleCapsuleVisibility()
        {
            _settings.CapsuleVisible = !_settings.CapsuleVisible;
            if (_settings.CapsuleVisible)
            {
                _capsule.ApplySavedPositionOrDefault(_settings.CapsuleX, _settings.CapsuleY, _settings.HudDockEdge);
                _capsule.SetUserVisible(true);
            }
            else
            {
                Point anchor = _capsule.GetAnchorLocation();
                _settings.CapsuleX = anchor.X;
                _settings.CapsuleY = anchor.Y;
                _settings.HudDockEdge = _capsule.DockEdge;
                _capsule.SetUserVisible(false);
            }

            SaveSettingsSafely();
            SyncTrayState();
            if (_dashboard is { IsDisposed: false } dashboard)
            {
                dashboard.SetCapsuleVisibleState(_settings.CapsuleVisible);
            }
        }

        private void ApplyHudPinMode(HudPinMode mode)
        {
            _settings.HudPinMode = mode;
            _capsule.SetPinMode(mode);
            SaveSettingsSafely();
            SyncTrayState();
        }

        private void ToggleEdgeAutoHide()
        {
            _settings.HudEdgeAutoHide = !_settings.HudEdgeAutoHide;
            _capsule.SetEdgeAutoHide(_settings.HudEdgeAutoHide);
            SaveSettingsSafely();
            SyncTrayState();
        }

        private void ToggleClickThrough()
        {
            _settings.HudClickThrough = !_settings.HudClickThrough;
            _capsule.SetClickThrough(_settings.HudClickThrough);
            SaveSettingsSafely();
            SyncTrayState();
            UpdateTrayTooltipFromCache();
        }

        private void ToggleLockPosition()
        {
            _settings.HudLockPosition = !_settings.HudLockPosition;
            _capsule.SetLockPosition(_settings.HudLockPosition);
            SaveSettingsSafely();
            SyncTrayState();
        }

        private void ToggleFullscreenAutoHide()
        {
            _settings.HudAutoHideFullscreen = !_settings.HudAutoHideFullscreen;
            _capsule.SetAutoHideFullscreen(_settings.HudAutoHideFullscreen);
            SaveSettingsSafely();
            SyncTrayState();
        }

        private void ResetCapsulePosition()
        {
            _settings.CapsuleVisible = true;
            _capsule.ResetToDefaultPosition();
            Point anchor = _capsule.GetAnchorLocation();
            _settings.CapsuleX = anchor.X;
            _settings.CapsuleY = anchor.Y;
            _settings.HudDockEdge = _capsule.DockEdge;
            SaveSettingsSafely();
            SyncTrayState();
            if (_dashboard is { IsDisposed: false } dashboard)
            {
                dashboard.SetCapsuleVisibleState(true);
            }
        }

        private void ApplyThemeSkin(AppThemeSkin skin)
        {
            if (!Enum.IsDefined(typeof(AppThemeSkin), skin))
            {
                skin = AppThemeSkin.Obsidian;
            }

            _settings.ThemeSkin = skin;
            SaveSettingsSafely();
            DarkPalette.ApplySkin(skin);

            _capsule.ApplyTheme();
            _tray.SyncTheme(skin);
            if (_dashboard is { IsDisposed: false } dashboard)
            {
                dashboard.ApplyTheme();
            }
        }

        private void ShowDiagnosticsFromTray()
        {
            TokenSnapshot? snap = null;
            try
            {
                DateRangeSelection sel = _dashboard is { IsDisposed: false } dCur
                    ? dCur.SelectedDateRange
                    : _settings.GetDateRangeSelection();
                ToolSource? tool = _dashboard is { IsDisposed: false } dTool ? dTool.SelectedToolFilter : null;
                snap = QueryDashboardSelection(sel, tool, _aggregator).Snapshot;
            }
            catch
            {
                // 尚无缓存时显示空诊断提示
            }

            using Icon icon = AppIconFactory.CreateAppIcon();
            IWin32Window? owner = _dashboard is { IsDisposed: false, Visible: true } d ? d : null;
            DetailDashboardForm.ShowDiagnosticsDialog(snap, icon, owner);
        }

        /// <summary>
        /// 打开 5 分区偏好设置工作台，并在确认保存后同步 AppSettings、悬浮窗/托盘/注册表自启以及 AnalysisOptions 安全热重载。
        /// </summary>
        private void HandleOpenSettingsRequested(string? sectionKey)
        {
            if (_exiting)
            {
                return;
            }

            if (_activeSettingsDialog is { IsDisposed: false } existing)
            {
                if (!string.IsNullOrWhiteSpace(sectionKey) && Enum.TryParse<SettingsSection>(sectionKey, true, out var targetSec))
                {
                    existing.SelectSection(targetSec);
                }
                existing.BringToFront();
                existing.Activate();
                return;
            }

            SettingsSection initialSection = !string.IsNullOrWhiteSpace(sectionKey)
                && Enum.TryParse<SettingsSection>(sectionKey, true, out var parsed)
                ? parsed
                : SettingsSection.DataSources;

            TokenSnapshot? latestSnap = null;
            try
            {
                DateRangeSelection sel = _dashboard is { IsDisposed: false } dCur
                    ? dCur.SelectedDateRange
                    : _settings.GetDateRangeSelection();
                ToolSource? tool = _dashboard is { IsDisposed: false } dTool ? dTool.SelectedToolFilter : null;
                latestSnap = QueryDashboardSelection(sel, tool, _aggregator).Snapshot;
            }
            catch
            {
                // 首次启动尚无缓存时允许传入 null
            }

            bool isProbing = !string.IsNullOrWhiteSpace(_probingCodexModel);
            IWin32Window? owner = _dashboard is { IsDisposed: false, Visible: true } d ? d : null;

            using Icon icon = AppIconFactory.CreateAppIcon();
            using var dlg = new SettingsDialog(
                _analysis,
                _settings,
                latestSnap,
                icon,
                initialSection,
                isCodexProbing: isProbing,
                onRescanRequested: () => _ = RefreshDataAsync(),
                saveAnalysisToDisk: true,
                settingsLoadWarning: _settingsStore.LastLoadFailed ? _settingsStore.LastLoadWarning : null);

            _activeSettingsDialog = dlg;
            try
            {
                DialogResult dr = owner is not null ? dlg.ShowDialog(owner) : dlg.ShowDialog();
                if (dr == DialogResult.OK && dlg.Result is { } res)
                {
                    ApplySettingsDialogResult(res, allowOverwriteCorruptedSettings: dlg.ConfirmedOverwriteCorruptedSettings);
                }
            }
            finally
            {
                if (ReferenceEquals(_activeSettingsDialog, dlg))
                {
                    _activeSettingsDialog = null;
                }
            }
        }

        private void ApplySettingsDialogResult(SettingsDialogResult res, bool allowOverwriteCorruptedSettings = false)
        {
            // 1. 同步日预算（保留完整精度）
            bool budgetChanged = Math.Abs(_settings.DailyBudgetUsd - res.DailyBudgetUsd) > 1e-12;
            _settings.DailyBudgetUsd = res.DailyBudgetUsd;

            // 2. 同步悬浮窗可见性与偏好
            bool capsuleVisibilityChanged = _settings.CapsuleVisible != res.CapsuleVisible;
            _settings.CapsuleVisible = res.CapsuleVisible;
            _settings.HudPinMode = res.HudPinMode;
            _settings.HudEdgeAutoHide = res.HudEdgeAutoHide;
            _settings.HudClickThrough = res.HudClickThrough;
            _settings.HudLockPosition = res.HudLockPosition;
            _settings.HudAutoHideFullscreen = res.HudAutoHideFullscreen;
            _settings.HudOpacity = res.HudOpacity;

            _capsule.ApplyPreferences(
                _settings.HudPinMode,
                _settings.HudEdgeAutoHide,
                _settings.HudClickThrough,
                _settings.HudLockPosition,
                _settings.HudAutoHideFullscreen,
                _settings.HudOpacity,
                _settings.HudDockEdge);

            if (capsuleVisibilityChanged)
            {
                if (_settings.CapsuleVisible)
                {
                    _capsule.ApplySavedPositionOrDefault(_settings.CapsuleX, _settings.CapsuleY, _settings.HudDockEdge);
                    _capsule.SetUserVisible(true);
                }
                else
                {
                    Point anchor = _capsule.GetAnchorLocation();
                    _settings.CapsuleX = anchor.X;
                    _settings.CapsuleY = anchor.Y;
                    _settings.HudDockEdge = _capsule.DockEdge;
                    _capsule.SetUserVisible(false);
                }
            }

            // 3. 同步开机自启注册表项
            if (_settings.StartWithWindows != res.StartWithWindows)
            {
                string exePath = Environment.ProcessPath ?? Application.ExecutablePath;
                try
                {
                    _settingsStore.SetAutoStart(res.StartWithWindows, exePath);
                    _settings.StartWithWindows = _settingsStore.IsAutoStartEnabled(exePath);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(
                        $"设置开机自动启动失败：{ex.Message}",
                        "Tokra",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
            }

            bool wasCorruptedSettings = _settingsStore.LastLoadFailed;
            bool savedSettings = SaveSettingsSafely(allowOverwriteCorrupted: allowOverwriteCorruptedSettings);
            if (wasCorruptedSettings && savedSettings && !_settingsStore.LastLoadFailed)
            {
                _dashboard?.SetSettingsConfigWarning(null);
            }

            SyncTrayState();
            UpdateTrayTooltipFromCache();

            if (_dashboard is { IsDisposed: false } dashboard)
            {
                dashboard.SetCapsuleVisibleState(_settings.CapsuleVisible);
                if (budgetChanged)
                {
                    dashboard.DailyBudgetUsd = _settings.DailyBudgetUsd;
                }
            }

            // 4. 若分析配置（数据源/费率/缓存/预算提醒/HUD指标）变更或已从损坏配置修复，执行后台原子热重载
            bool recoveredFromWarning = !string.IsNullOrWhiteSpace(_analysis.Warning)
                && string.IsNullOrWhiteSpace(res.UpdatedAnalysisOptions.Warning);
            if (res.AnalysisOptionsChanged || recoveredFromWarning)
            {
                ApplyAnalysisOptionsAndReload(res.UpdatedAnalysisOptions);
            }
            else if (wasCorruptedSettings && savedSettings)
            {
                _dashboard?.ShowShellToast("界面配置已重建", "已备份原损坏 settings.json 并同步最新偏好。", ToastSeverity.Success, durationMs: 2800);
            }
            else
            {
                _dashboard?.ShowShellToast("偏好设置已保存", "主窗与悬浮窗配置已同步生效。", ToastSeverity.Success, durationMs: 2400);
            }
        }

        /// <summary>
        /// 打开本地报表导出向导（CSV / Excel 工作簿），所有数据来自同一日期范围与工具筛选。
        /// </summary>
        private void HandleExportRequested()
        {
            if (_dashboard is not { IsDisposed: false } dashboard)
            {
                return;
            }

            if (!_hasCompletedFirstRefresh)
            {
                dashboard.ShowShellToast("正在加载初始数据", "请稍候片刻待首次刷新完成后再导出报表。", ToastSeverity.Warning);
                return;
            }

            var ctx = BuildExportContext(dashboard.SelectedDateRange, dashboard.SelectedToolFilter);
            if (ctx is null)
            {
                dashboard.ShowShellToast("暂无可导出的数据", "请先等待数据刷新完成或调整日期范围。", ToastSeverity.Warning);
                return;
            }

            using Icon icon = AppIconFactory.CreateAppIcon();
            using var dlg = new ExportDialog(
                ctx.RangeLabel,
                ctx.From,
                ctx.To,
                ctx.ToolFilter,
                ctx.Snapshot,
                ctx.Projects,
                ctx.Probes,
                ctx.Comparison,
                icon);

            if (dlg.ShowDialog(dashboard) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.ExportedFilePath))
            {
                dashboard.ShowShellToast("报表导出成功", Path.GetFileName(dlg.ExportedFilePath), ToastSeverity.Success, durationMs: 3200);
            }
        }

        internal sealed record ExportContextBundle(
            string RangeLabel,
            DateOnly From,
            DateOnly To,
            ToolSource? ToolFilter,
            TokenSnapshot Snapshot,
            IReadOnlyList<ProjectDay> Projects,
            IReadOnlyList<ProbePoint> Probes,
            PeriodComparison Comparison);

        /// <summary>
        /// 统一构造同一日期范围与工具筛选下的导出数据包：
        /// - 固定单一本地日期与聚合器引用，并在跨刷窗口时核对 RefreshedAt 重试读取，保证 Snapshot/Comparison/Projects 同源一致；
        /// - AllTime 不伪造等长上期或同日期零值上期，使用 DateOnly.MinValue 空基准，且在无 Token 用量但存在体检历史时自动放宽覆盖最早体检日期。
        /// </summary>
        internal ExportContextBundle? BuildExportContext(DateRangeSelection selection, ToolSource? toolFilter)
        {
            TokenAggregatorService aggregator = _aggregator;
            DateOnly today = DateOnly.FromDateTime(DateTime.Today);

            // 体检记录按当前筛选范围准备（仅在全部工具或 Codex 筛选下包含）
            IReadOnlyList<ProbePoint> allEligibleProbes = (toolFilter is null || toolFilter == ToolSource.Codex)
                ? ProbePoint.History(_codexHealthStore.GetRecentProbes())
                : Array.Empty<ProbePoint>();

            DashboardQueryBundle bundle = null!;
            DateOnly from = today;
            DateOnly to = today;
            PeriodComparison comparison = null!;
            IReadOnlyList<ProjectDay> projects = Array.Empty<ProjectDay>();

            // 最多重试 3 次，确保 Snapshot、Comparison 与 Projects 读取自同一后台刷新批次（RefreshedAt 一致）
            for (int attempt = 0; attempt < 3; attempt++)
            {
                bundle = QueryDashboardSelection(selection, toolFilter, aggregator, today);
                DateTimeOffset anchorRefreshedAt = bundle.Snapshot.RefreshedAt;

                DateOnly? snapFrom = bundle.From ?? bundle.Snapshot.From;
                DateOnly? snapTo = bundle.To ?? bundle.Snapshot.To;
                from = snapFrom ?? today;
                to = snapTo ?? today;

                if (selection.Kind == DateRangeKind.AllTime && allEligibleProbes.Count > 0)
                {
                    DateOnly minProbeDay = allEligibleProbes.Min(p => DateOnly.FromDateTime(p.At.LocalDateTime));
                    DateOnly maxProbeDay = allEligibleProbes.Max(p => DateOnly.FromDateTime(p.At.LocalDateTime));

                    if (!snapFrom.HasValue || minProbeDay < from)
                    {
                        from = minProbeDay;
                    }

                    if (!snapTo.HasValue)
                    {
                        to = maxProbeDay > today ? maxProbeDay : today;
                    }
                    else if (maxProbeDay > to)
                    {
                        to = maxProbeDay;
                    }
                }

                if (to < from)
                {
                    from = to;
                }

                var currentTotals = new PeriodTotals(
                    from,
                    to,
                    bundle.Snapshot.TotalTokens,
                    bundle.Snapshot.TotalCalls,
                    bundle.Snapshot.OutputTokens,
                    bundle.Snapshot.EstimatedCostUsd,
                    bundle.Snapshot.CacheSavedUsd,
                    bundle.Snapshot.CacheHitRate);

                if (selection.Kind == DateRangeKind.AllTime)
                {
                    // AllTime 无自然上一期，构造诚实空基准（不伪造同日期或虚假等长上期）
                    comparison = new PeriodComparison(
                        currentTotals,
                        new PeriodTotals(DateOnly.MinValue, DateOnly.MinValue, 0, 0, 0, 0, 0, 0));
                }
                else
                {
                    comparison = bundle.Comparison
                        ?? SafeCompare(aggregator, from, to, toolFilter)
                        ?? new PeriodComparison(
                            currentTotals,
                            new PeriodTotals(DateOnly.MinValue, DateOnly.MinValue, 0, 0, 0, 0, 0, 0));
                }

                projects = aggregator.ProjectTrend(from, to, workspace: null, tool: toolFilter);

                DateTimeOffset afterRefreshedAt = aggregator.QueryCached(TimeRangePreset.Today).RefreshedAt;
                if (afterRefreshedAt == anchorRefreshedAt)
                {
                    break;
                }
            }

            IReadOnlyList<ProbePoint> probes = allEligibleProbes
                .Where(p =>
                {
                    DateOnly d = DateOnly.FromDateTime(p.At.LocalDateTime);
                    return d >= from && d <= to;
                })
                .ToArray();

            return new ExportContextBundle(
                RangeLabel: selection.GetDisplayLabel(today),
                From: from,
                To: to,
                ToolFilter: toolFilter,
                Snapshot: bundle.Snapshot,
                Projects: projects,
                Probes: probes,
                Comparison: comparison);
        }

        /// <summary>
        /// 安全原子热重载 AnalysisOptions：
        /// - 若正在主动体检且改了 CodexHome，暂缓切换 Codex 目录并提示，体检结束后自动应用；
        /// - 先在后台创建并完成新聚合器首刷，全部就绪后再在 UI 线程原子替换 _aggregator、_usageWatcher 与 Codex 服务；
        /// - 若后台首刷失败，完整保留旧 _aggregator 与旧监听不变并向用户提示失败原因。
        /// </summary>
        internal void ApplyAnalysisOptionsAndReload(AnalysisOptions updatedOptions)
        {
            updatedOptions.Validate();

            bool codexHomeChanged = !PathsEqualNormalized(_analysis.CodexHome, updatedOptions.CodexHome);
            bool isProbing = !string.IsNullOrWhiteSpace(_probingCodexModel);
            AnalysisOptions effectiveOptions = updatedOptions;

            if (isProbing && codexHomeChanged)
            {
                _deferredCodexHomeReload = updatedOptions;
                effectiveOptions = new AnalysisOptions
                {
                    CodexHome = _analysis.CodexHome,
                    ClaudeHome = updatedOptions.ClaudeHome,
                    AntigravityHome = updatedOptions.AntigravityHome,
                    DshLedger = updatedOptions.DshLedger,
                    MagpieLog = updatedOptions.MagpieLog,
                    Prices = new Dictionary<string, ModelPrice>(updatedOptions.Prices, StringComparer.OrdinalIgnoreCase),
                    CacheSeconds = new Dictionary<string, int>(updatedOptions.CacheSeconds, StringComparer.OrdinalIgnoreCase),
                    DefaultCacheSeconds = updatedOptions.DefaultCacheSeconds,
                    BudgetAlerts = updatedOptions.BudgetAlerts,
                    HudMetric = updatedOptions.HudMetric
                };

                _dashboard?.ShowTransientNotice(
                    "正在执行模型体检，已暂缓切换 Codex 目录；其余配置已生效，体检结束后将自动完成切换。",
                    StatusBannerSeverity.Info);
            }
            else
            {
                _deferredCodexHomeReload = null;
            }

            if (_isRefreshing || _isReloadingAnalysis)
            {
                _pendingAnalysisReload = effectiveOptions;
                return;
            }

            _ = PerformAnalysisReloadAtomicAsync(effectiveOptions);
        }

        private async Task PerformAnalysisReloadAtomicAsync(AnalysisOptions newOptions)
        {
            if (_exiting)
            {
                return;
            }

            _isReloadingAnalysis = true;
            if (_dashboard is { IsDisposed: false } d0)
            {
                d0.SetRefreshing(true);
            }

            LocalUsageWatcher? newWatcher = null;
            try
            {
                CancellationToken ct = _shutdownCts.Token;
                DateOnly startDay = DateOnly.FromDateTime(DateTime.Today);

                DataSourcePaths newPaths = newOptions.ResolvePaths();
                var newAggregator = new TokenAggregatorService(newPaths, _indexCache, newOptions);
                var newInspector = new CodexConfigInspector(newOptions.CodexHome);
                var newProbeService = new CodexRouteProbeService(newInspector, _codexHealthStore);

                // 1. 在后台完成新聚合器的完整首个数据集刷新，期间旧 _aggregator 与旧监听持续正常服务
                TokenSnapshot refreshedToday = await Task.Run(
                    () => newAggregator.RefreshAsync(TimeRangePreset.Today, toolFilter: null, ct),
                    ct);
                if (_exiting || ct.IsCancellationRequested)
                {
                    return;
                }

                TokenSnapshot todaySnap = newAggregator.GetTodaySnapshot();
                TokenSnapshot allTimeSnap = newAggregator.QueryCached(TimeRangePreset.AllTime);

                int epochBefore = _codexHealthEpoch;
                string? probingAtStart = _probingCodexModel;
                string? probingEffortAtStart = _probingCodexEffort;
                DateTimeOffset? probingStartedAt = _probingStartedAt;

                var (freshCfg, freshCatalog, freshSamples, computedHealth) = await Task.Run(() =>
                {
                    CodexEffectiveConfig cfg = newInspector.Inspect();
                    var catalog = newInspector.LoadModelCatalog(cfg);
                    var samples = newAggregator.GetCodexRecentTurnSamples();
                    var health = CodexPassiveHealthAnalyzer.BuildSnapshot(
                        cfg,
                        allTimeSnap,
                        todaySnap,
                        samples,
                        _codexHealthStore,
                        probingAtStart,
                        catalogModels: catalog,
                        probingEffort: probingEffortAtStart,
                        probingStartedAt: probingStartedAt);
                    return (cfg, catalog, samples, health);
                }, ct);

                if (_exiting || ct.IsCancellationRequested)
                {
                    return;
                }

                // 2. 先成功构造新监听器，防止构造失败导致旧监听器已被释放
                newWatcher = new LocalUsageWatcher(newPaths);

                // 3. 跨午夜一致性核对
                DateOnly nowDay = DateOnly.FromDateTime(DateTime.Today);
                bool crossedMidnight = nowDay != startDay || (todaySnap.To.HasValue && todaySnap.To.Value != nowDay);
                if (crossedMidnight)
                {
                    todaySnap = newAggregator.GetTodaySnapshot();
                    allTimeSnap = newAggregator.QueryCached(TimeRangePreset.AllTime);
                }

                // 4. 在 UI 线程一次性原子替换服务、监听器与所有视图快照
                LocalUsageWatcher oldWatcher = _usageWatcher;
                oldWatcher.DataChanged -= OnLocalUsageChanged;
                oldWatcher.Dispose();

                _analysis = newOptions;
                _aggregator = newAggregator;
                _usageWatcher = newWatcher;
                _usageWatcher.DataChanged += OnLocalUsageChanged;
                newWatcher = null;
                _codexConfigInspector = newInspector;
                _codexProbeService = newProbeService;
                _cachedCodexConfig = freshCfg;
                _cachedCodexCatalog = freshCatalog;
                _cachedCodexRecentSamples = freshSamples;
                _codexHealthEpoch++;
                _hasCompletedFirstRefresh = true;

                CodexHealthStateSnapshot healthState = (_codexHealthEpoch - 1 == epochBefore && !crossedMidnight)
                    ? computedHealth
                    : CodexPassiveHealthAnalyzer.BuildSnapshot(
                        _cachedCodexConfig,
                        allTimeSnap,
                        todaySnap,
                        _cachedCodexRecentSamples,
                        _codexHealthStore,
                        _probingCodexModel,
                        catalogModels: _cachedCodexCatalog,
                        probingEffort: _probingCodexEffort,
                        probingStartedAt: _probingStartedAt);

                _codexHealthState = healthState;
                _capsule.SetMetric(_analysis.HudMetric);
                _capsule.UpdateSnapshot(todaySnap);
                _capsule.UpdateCodexHealth(healthState.HudIndicator);
                _tray.UpdateSummary(todaySnap, _settings.UnitMode, _settings.HudClickThrough);

                ReportRefreshIssue(refreshedToday.Warnings.FirstOrDefault(), isFatal: false);

                if (_dashboard is { IsDisposed: false } d2)
                {
                    var bundle = QueryDashboardSelection(d2.SelectedDateRange, d2.SelectedToolFilter, _aggregator, todayOverride: nowDay);
                    d2.SetRefreshIssue(_refreshIssue, _refreshIssueFatal);
                    d2.UpdateShareCardToday(todaySnap);
                    d2.UpdateSnapshot(bundle.Snapshot, bundle.Comparison, bundle.ProjectTrendProvider);
                    d2.UpdateCodexHealth(healthState);
                    if (_activeSettingsDialog is { IsDisposed: false } settingsDlg)
                    {
                        settingsDlg.UpdateSnapshotDiagnostics(bundle.Snapshot);
                    }
                }
                else if (_activeSettingsDialog is { IsDisposed: false } settingsDlgNoDash)
                {
                    settingsDlgNoDash.UpdateSnapshotDiagnostics(todaySnap);
                }

                if (_analysis.BudgetAlerts && todaySnap.Warnings.Count == 0)
                {
                    int crossed = _budget.Check(todaySnap.To ?? nowDay, todaySnap.EstimatedCostUsd, _settings.DailyBudgetUsd);
                    if (crossed > 0)
                    {
                        _tray.Notify($"今日预估用量达到预算的 {crossed}%",
                            $"预估 {ModelPricingService.FormatUsd(todaySnap.EstimatedCostUsd)} / 日预算 {ModelPricingService.FormatUsd(_settings.DailyBudgetUsd)}");
                    }
                }

                _dashboard?.ShowShellToast("偏好配置已生效", "已重建数据源监听并同步最新统计参数。", ToastSeverity.Success, durationMs: 2600);
            }
            catch (OperationCanceledException)
            {
                // 退出时取消属正常流程
            }
            catch (Exception ex)
            {
                if (!_exiting)
                {
                    // 保留旧 _aggregator 与旧 _usageWatcher 不变，明确提示失败原因
                    string reason = $"配置热重载失败，已保留原有数据源与统计：{ex.Message}";
                    _dashboard?.ShowTransientNotice(reason, StatusBannerSeverity.Danger);
                    _dashboard?.ShowShellToast("偏好配置应用失败", ex.Message, ToastSeverity.Danger, durationMs: 4200);
                    _tray.Notify("Tokra · 配置热重载失败", ex.Message, warning: true);
                }
            }
            finally
            {
                newWatcher?.Dispose();
                _isReloadingAnalysis = false;
                if (!_exiting && _dashboard is { IsDisposed: false } d3 && !_isRefreshing)
                {
                    d3.SetRefreshing(false);
                }

                if (!_exiting && _pendingAnalysisReload is { } pendingReload)
                {
                    _pendingAnalysisReload = null;
                    _refreshPending = false;
                    _ = PerformAnalysisReloadAtomicAsync(pendingReload);
                }
                else if (_refreshPending && !_exiting)
                {
                    _refreshPending = false;
                    _ = RefreshDataAsync();
                }
            }
        }

        private static bool PathsEqualNormalized(string? a, string? b)
        {
            string na = string.IsNullOrWhiteSpace(a) ? string.Empty : Path.GetFullPath(a.Trim()).TrimEnd('\\', '/');
            string nb = string.IsNullOrWhiteSpace(b) ? string.Empty : Path.GetFullPath(b.Trim()).TrimEnd('\\', '/');
            return string.Equals(na, nb, StringComparison.OrdinalIgnoreCase);
        }

        private void ApplyUnitMode(TokenUnitMode mode)
        {
            if (!Enum.IsDefined(typeof(TokenUnitMode), mode))
            {
                mode = TokenUnitMode.Chinese;
            }

            _settings.UnitMode = mode;
            SaveSettingsSafely();

            _capsule.SetUnitMode(mode);
            if (_dashboard is { IsDisposed: false } dashboard)
            {
                dashboard.SetUnitModeWithoutNotify(mode);
            }
            SyncTrayState();
            UpdateTrayTooltipFromCache();
        }

        private void UpdateTrayTooltipFromCache()
        {
            try
            {
                TokenSnapshot todaySnap = _aggregator.GetTodaySnapshot();
                _tray.UpdateSummary(todaySnap, _settings.UnitMode, _settings.HudClickThrough);
            }
            catch
            {
                // 首次启动尚无缓存时等待异步刷新完成后更新
            }
        }

        private void ToggleAutoStart()
        {
            bool target = !_settings.StartWithWindows;
            string exePath = Environment.ProcessPath ?? Application.ExecutablePath;
            try
            {
                _settingsStore.SetAutoStart(target, exePath);
                _settings.StartWithWindows = _settingsStore.IsAutoStartEnabled(exePath);
                SaveSettingsSafely();
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"设置开机自动启动失败：{ex.Message}",
                    "Tokra",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }

            SyncTrayState();
        }

        private void ApplyCachedSelectionImmediately(DateRangeSelection selection, ToolSource? toolFilter)
        {
            if (_dashboard is not { IsDisposed: false } dashboard)
            {
                return;
            }

            if (!_hasCompletedFirstRefresh)
            {
                dashboard.SetRefreshing(true);
                return;
            }

            try
            {
                var bundle = QueryDashboardSelection(selection, toolFilter, _aggregator);
                dashboard.UpdateSnapshot(bundle.Snapshot, bundle.Comparison, bundle.ProjectTrendProvider);
            }
            catch
            {
                // 首次启动尚无缓存时等待异步刷新完成
            }
        }

        private async Task RefreshDataAsync()
        {
            if (_exiting) return;
            if (_isRefreshing || _isReloadingAnalysis)
            {
                _refreshPending = true;
                return;
            }

            _isRefreshing = true;
            if (_dashboard is { IsDisposed: false } d0)
            {
                d0.SetRefreshing(true);
            }

            bool heavyParse = false;
            try
            {
                CancellationToken ct = _shutdownCts.Token;
                DateOnly startDay = DateOnly.FromDateTime(DateTime.Today);

                // 绝不将 TimeRangePreset.Custom 传给 RefreshAsync：始终刷新 Today 全量底层数据集，再从缓存按最新选择取数
                TokenSnapshot refreshedToday = await Task.Run(
                    () => _aggregator.RefreshAsync(TimeRangePreset.Today, toolFilter: null, ct),
                    ct);
                heavyParse = _aggregator.LastRefreshHadHeavyParse;

                if (_exiting || ct.IsCancellationRequested)
                {
                    return;
                }

                // 悬浮窗、托盘与预算提醒始终使用未按工具筛选的今日全量数据
                TokenSnapshot todaySnap = _aggregator.GetTodaySnapshot();
                TokenSnapshot allTimeSnap = _aggregator.QueryCached(TimeRangePreset.AllTime);

                int epochBefore = _codexHealthEpoch;
                string? probingAtStart = _probingCodexModel;
                string? probingEffortAtStart = _probingCodexEffort;
                DateTimeOffset? probingStartedAt = _probingStartedAt;
                var (freshCfg, freshCatalog, freshSamples, computedHealth) = await Task.Run(
                    () => CollectAndBuildCodexHealth(allTimeSnap, todaySnap, probingAtStart, probingEffortAtStart, probingStartedAt),
                    ct);

                if (_exiting || ct.IsCancellationRequested)
                {
                    return;
                }

                _cachedCodexConfig = freshCfg;
                _cachedCodexCatalog = freshCatalog;
                _cachedCodexRecentSamples = freshSamples;

                // 跨午夜一致性：若后台体检分析结束后本地日期已切换，立即从同一缓存以新日期重取 todaySnap / allTimeSnap
                DateOnly nowDay = DateOnly.FromDateTime(DateTime.Today);
                bool crossedMidnight = nowDay != startDay || (todaySnap.To.HasValue && todaySnap.To.Value != nowDay);
                if (crossedMidnight)
                {
                    todaySnap = _aggregator.GetTodaySnapshot();
                    allTimeSnap = _aggregator.QueryCached(TimeRangePreset.AllTime);
                }

                CodexHealthStateSnapshot healthState = (_codexHealthEpoch == epochBefore && !crossedMidnight)
                    ? computedHealth
                    : CodexPassiveHealthAnalyzer.BuildSnapshot(
                        _cachedCodexConfig,
                        allTimeSnap,
                        todaySnap,
                        _cachedCodexRecentSamples,
                        _codexHealthStore,
                        _probingCodexModel,
                        catalogModels: _cachedCodexCatalog,
                        probingEffort: _probingCodexEffort,
                        probingStartedAt: _probingStartedAt);

                _hasCompletedFirstRefresh = true;
                _codexHealthState = healthState;
                _capsule.UpdateSnapshot(todaySnap);
                _capsule.UpdateCodexHealth(healthState.HudIndicator);
                _tray.UpdateSummary(todaySnap, _settings.UnitMode, _settings.HudClickThrough);

                ReportRefreshIssue(refreshedToday.Warnings.FirstOrDefault(), isFatal: false);

                if (_dashboard is { IsDisposed: false } d2)
                {
                    // 后台任务结束时读取窗体此刻最新的日期与工具选择，并使用同一 nowDay 保证全端日期 100% 同步
                    var bundle = QueryDashboardSelection(d2.SelectedDateRange, d2.SelectedToolFilter, _aggregator, todayOverride: nowDay);
                    d2.SetRefreshIssue(_refreshIssue, _refreshIssueFatal);
                    d2.UpdateShareCardToday(todaySnap);
                    d2.UpdateSnapshot(bundle.Snapshot, bundle.Comparison, bundle.ProjectTrendProvider);
                    d2.UpdateCodexHealth(healthState);
                    if (_activeSettingsDialog is { IsDisposed: false } settingsDlg)
                    {
                        settingsDlg.UpdateSnapshotDiagnostics(bundle.Snapshot);
                    }
                }
                else if (_activeSettingsDialog is { IsDisposed: false } settingsDlgNoDash)
                {
                    settingsDlgNoDash.UpdateSnapshotDiagnostics(todaySnap);
                }

                if (_analysis.BudgetAlerts && todaySnap.Warnings.Count == 0)
                {
                    int crossed = _budget.Check(todaySnap.To ?? nowDay,
                        todaySnap.EstimatedCostUsd, _settings.DailyBudgetUsd);
                    if (crossed > 0)
                        _tray.Notify($"今日预估用量达到预算的 {crossed}%",
                            $"预估 {ModelPricingService.FormatUsd(todaySnap.EstimatedCostUsd)} / 日预算 {ModelPricingService.FormatUsd(_settings.DailyBudgetUsd)}");
                }

                if (!_initialTrimDone)
                {
                    _initialTrimDone = true;
                    ScheduleTrim(delayMs: 500, compactLoh: true);
                }
                else
                {
                    _ = Task.Run(() =>
                    {
                        if (!_dashboardActive) MemoryTrimmer.TrimIfNeeded(heavyParse);
                    });
                }
            }
            catch (OperationCanceledException)
            {
                // 退出时取消任务属正常流程
            }
            catch (Exception ex)
            {
                if (!_exiting)
                {
                    ReportRefreshIssue("刷新失败，已保留上次有效统计。" + ex.Message, isFatal: true);
                    if (_dashboard is { IsDisposed: false } dErr)
                    {
                        dErr.SetRefreshIssue(_refreshIssue, isFatalError: true);
                    }
                }
            }
            finally
            {
                _isRefreshing = false;
                if (!_exiting && _dashboard is { IsDisposed: false } d3 && !_isReloadingAnalysis)
                {
                    d3.SetRefreshing(false);
                }

                if (!_exiting && _pendingAnalysisReload is { } pendingReload)
                {
                    _pendingAnalysisReload = null;
                    _refreshPending = false;
                    _ = PerformAnalysisReloadAtomicAsync(pendingReload);
                }
                else if (_refreshPending && !_exiting)
                {
                    _refreshPending = false;
                    _ = RefreshDataAsync();
                }
            }
        }

        private void ReportRefreshIssue(string? issue, bool isFatal = false)
        {
            bool changed = !string.Equals(_refreshIssue, issue, StringComparison.Ordinal) || _refreshIssueFatal != isFatal;
            bool hadIssue = _refreshIssue != null;
            _refreshIssue = issue;
            _refreshIssueFatal = isFatal && issue != null;
            if (!changed)
            {
                return;
            }

            if (issue != null) _tray.Notify("Tokra · 数据可能不完整", issue, warning: true);
            else if (hadIssue) _tray.Notify("Tokra", "数据刷新已恢复");
        }

        private (CodexEffectiveConfig Config, IReadOnlyList<CodexCatalogModel> Catalog, IReadOnlyList<CodexPassiveTurnSample> Samples, CodexHealthStateSnapshot Snapshot)
            CollectAndBuildCodexHealth(
                TokenSnapshot? allTimeSnap,
                TokenSnapshot? todaySnap,
                string? probingModelName,
                string? probingEffort,
                DateTimeOffset? probingStartedAt)
        {
            CodexEffectiveConfig cfg = _codexConfigInspector.Inspect();
            var catalog = _codexConfigInspector.LoadModelCatalog(cfg);
            var recentSamples = _aggregator.GetCodexRecentTurnSamples();
            var snapshot = CodexPassiveHealthAnalyzer.BuildSnapshot(
                cfg,
                allTimeSnap,
                todaySnap,
                recentSamples,
                _codexHealthStore,
                probingModelName,
                catalogModels: catalog,
                probingEffort: probingEffort,
                probingStartedAt: probingStartedAt);
            return (cfg, catalog, recentSamples, snapshot);
        }

        /// <summary>
        /// 纯内存 0ms 合成最新 Codex 健康状态（严禁在 WinForms UI 线程同步扫盘或遍历 PATH）。
        /// </summary>
        private void RefreshCodexHealthUiFromMemory()
        {
            if (_exiting)
            {
                return;
            }

            try
            {
                TokenSnapshot allTimeSnap = _aggregator.QueryCached(TimeRangePreset.AllTime);
                TokenSnapshot todaySnap = _aggregator.GetTodaySnapshot();
                _codexHealthState = CodexPassiveHealthAnalyzer.BuildSnapshot(
                    _cachedCodexConfig,
                    allTimeSnap,
                    todaySnap,
                    _cachedCodexRecentSamples,
                    _codexHealthStore,
                    _probingCodexModel,
                    catalogModels: _cachedCodexCatalog,
                    probingEffort: _probingCodexEffort,
                    probingStartedAt: _probingStartedAt);
            }
            catch
            {
                _codexHealthState = CodexPassiveHealthAnalyzer.BuildSnapshot(
                    _cachedCodexConfig,
                    allTimeSnapshot: null,
                    todaySnapshot: null,
                    _cachedCodexRecentSamples,
                    _codexHealthStore,
                    _probingCodexModel,
                    catalogModels: _cachedCodexCatalog,
                    probingEffort: _probingCodexEffort,
                    probingStartedAt: _probingStartedAt);
            }

            _capsule.UpdateCodexHealth(_codexHealthState.HudIndicator);
            if (_dashboard is { IsDisposed: false } d)
            {
                d.UpdateCodexHealth(_codexHealthState);
            }
        }

        private async Task RefreshCodexCatalogAsync()
        {
            if (_exiting)
            {
                return;
            }

            try
            {
                var (cfg, catalog, samples) = await Task.Run(() =>
                {
                    var c = _codexConfigInspector.Inspect();
                    var cat = _codexConfigInspector.LoadModelCatalog(c);
                    var smp = _aggregator.GetCodexRecentTurnSamples();
                    return (c, cat, smp);
                }, _shutdownCts.Token);

                if (_exiting)
                {
                    return;
                }

                _cachedCodexConfig = cfg;
                _cachedCodexCatalog = catalog;
                _cachedCodexRecentSamples = samples;
                _codexHealthEpoch++;
                RefreshCodexHealthUiFromMemory();

                _dashboard?.ShowModelHealthToast(
                    "已同步本机 Codex 模型目录",
                    $"共加载 {catalog.Count} 个模型（通道：{cfg.ChannelDisplayLabel}）",
                    ToastSeverity.Success,
                    durationMs: 2400);
            }
            catch (OperationCanceledException)
            {
                // 忽略退出取消
            }
        }

        private async Task LockCodexBaselineAsync(string modelName, string effort)
        {
            if (_exiting || string.IsNullOrWhiteSpace(modelName))
            {
                return;
            }

            CodexModelHealthView? view = _codexHealthState.TryGetModel(modelName);
            CodexProbeResult? exactProbe = _codexHealthStore.GetLatestProbe(modelName, effort);
            CodexBaselineLockOutcome outcome;
            try
            {
                outcome = await Task.Run(
                    () => _codexProbeService.LockFullBloodBaseline(modelName, view?.Passive, exactProbe ?? view?.LatestProbe, explicitEffort: effort),
                    _shutdownCts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                outcome = new CodexBaselineLockOutcome(false, null, $"锁定基线失败：{ex.Message}");
            }

            if (_exiting)
            {
                return;
            }

            _codexHealthEpoch++;
            RefreshCodexHealthUiFromMemory();

            string title = outcome.Succeeded && outcome.Baseline is not null
                ? $"已锁定 {outcome.Baseline.ModelName} ({outcome.Baseline.ReasoningEffort}) 满血基线"
                : "未锁定满血基线";
            ToastSeverity sev = outcome.Succeeded ? ToastSeverity.Success : ToastSeverity.Warning;
            _dashboard?.ShowModelHealthToast(title, outcome.Message, sev, durationMs: outcome.Succeeded ? 3000 : 4200);
        }

        private async Task ClearCodexBaselineAsync(string modelName, string effort)
        {
            if (_exiting || string.IsNullOrWhiteSpace(modelName))
            {
                return;
            }

            bool ok = await Task.Run(() => _codexHealthStore.RemoveBaseline(modelName, effort), _shutdownCts.Token);
            if (_exiting)
            {
                return;
            }

            _codexHealthEpoch++;
            RefreshCodexHealthUiFromMemory();
            _dashboard?.ShowModelHealthToast(
                ok ? "已清除满血基线" : "清除基线失败",
                ok ? $"{modelName} ({effort}) 的锁定基线已移除。" : "文件暂时被占用，请稍后重试。",
                ok ? ToastSeverity.Info : ToastSeverity.Warning,
                durationMs: 2600);
        }

        private async Task ClearCodexProbeHistoryAsync()
        {
            if (_exiting)
            {
                return;
            }

            bool ok = await Task.Run(() => _codexHealthStore.ClearRecentProbes(), _shutdownCts.Token);
            if (_exiting)
            {
                return;
            }

            _codexHealthEpoch++;
            RefreshCodexHealthUiFromMemory();
            _dashboard?.ShowModelHealthToast(
                ok ? "已清空实测对比记录" : "清空记录失败",
                ok ? "已锁定的个人满血基线不受影响。" : "文件暂时被占用，请稍后重试。",
                ok ? ToastSeverity.Info : ToastSeverity.Warning,
                durationMs: 2400);
        }

        private void CancelActiveCodexProbe()
        {
            try
            {
                _activeProbeCts?.Cancel();
            }
            catch
            {
                // 忽略已释放竞态
            }
        }

        private async Task TriggerCodexProbeAsync(string modelSlug, string effort)
        {
            if (_exiting || !string.IsNullOrWhiteSpace(_probingCodexModel) || string.IsNullOrWhiteSpace(modelSlug))
            {
                return;
            }

            CodexEffectiveConfig cfg = _cachedCodexConfig.ConfigFound
                ? _cachedCodexConfig
                : await Task.Run(() => _codexConfigInspector.Inspect(), _shutdownCts.Token);
            if (_exiting)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(cfg.CodexExePath) || !File.Exists(cfg.CodexExePath))
            {
                _dashboard?.ShowModelHealthToast("无法体检", "请先安装 Codex CLI 并刷新。", ToastSeverity.Warning);
                return;
            }
            if (!string.IsNullOrWhiteSpace(_probingCodexModel)) return;
            _cachedCodexConfig = cfg;

            string targetModel = modelSlug.Trim();
            string targetEffort = string.IsNullOrWhiteSpace(effort) ? "medium" : effort.Trim().ToLowerInvariant();
            CodexModelHealthView? targetView = _codexHealthState.TryGetModel(targetModel);
            CodexCatalogModel? catalogItem = _codexHealthState.TryGetCatalogModel(targetModel);
            long fallbackWin = targetView?.Passive?.BaselineContextWindow > 0
                ? targetView.Passive.BaselineContextWindow
                : (catalogItem?.ContextWindowTokens ?? 0);

            _activeProbeCts?.Dispose();
            _activeProbeCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            CancellationToken probeCt = _activeProbeCts.Token;

            _probingCodexModel = targetModel;
            _probingCodexEffort = targetEffort;
            _probingStartedAt = DateTimeOffset.Now;
            _codexHealthEpoch++;
            RefreshCodexHealthUiFromMemory();

            CodexProbeResult? result = null;
            bool userCancelled = false;
            try
            {
                result = await Task.Run(
                    () => _codexProbeService.RunQuickProbeAsync(targetModel, fallbackWin, targetEffort, probeCt),
                    probeCt);
                if (result is null && probeCt.IsCancellationRequested && !_shutdownCts.IsCancellationRequested)
                {
                    userCancelled = true;
                }
            }
            catch (OperationCanceledException)
            {
                userCancelled = !_shutdownCts.IsCancellationRequested;
            }
            catch (Exception ex)
            {
                if (!_exiting && !probeCt.IsCancellationRequested)
                {
                    var errResult = new CodexProbeResult(
                        ProbedAt: DateTimeOffset.Now,
                        RequestedModel: targetModel,
                        ConfiguredEffort: targetEffort,
                        ServiceTier: cfg.ServiceTier,
                        ChannelLabel: cfg.ChannelDisplayLabel,
                        Succeeded: false,
                        ErrorMessage: ex.Message,
                        Verdict: CodexHealthLevel.Unknown,
                        Headline: "验真未完成",
                        DetailSummary: ex.Message,
                        ObservedContextWindow: 0,
                        InputTokens: 0,
                        CachedInputTokens: 0,
                        OutputTokens: 0,
                        ReasoningTokens: 0,
                        ElapsedMs: 0,
                        PassedChecks: 0,
                        TotalChecks: 3,
                        Cases: Array.Empty<CodexProbeCaseResult>(),
                        RawReplyPreview: string.Empty,
                        UsedBaselineComparison: false,
                        ReasoningRatioVsBaseline: null);
                    _codexHealthStore.RecordProbeResult(errResult);
                    result = errResult;
                }
            }
            finally
            {
                _probingCodexModel = null;
                _probingCodexEffort = null;
                _probingStartedAt = null;
                _activeProbeCts?.Dispose();
                _activeProbeCts = null;
                _codexHealthEpoch++;
                if (!_exiting)
                {
                    RefreshCodexHealthUiFromMemory();
                    if (_deferredCodexHomeReload is { } deferred)
                    {
                        _deferredCodexHomeReload = null;
                        ApplyAnalysisOptionsAndReload(deferred);
                    }
                }
            }

            if (_exiting)
            {
                return;
            }

            if (userCancelled)
            {
                _dashboard?.ShowModelHealthToast("已取消检测", $"已终止 {targetModel} ({targetEffort}) 探测进程。", ToastSeverity.Info, durationMs: 2200);
                return;
            }

            if (result is not null)
            {
                ToastSeverity severity = !result.Succeeded
                    ? ToastSeverity.Warning
                    : result.Verdict switch
                    {
                        CodexHealthLevel.Healthy => ToastSeverity.Success,
                        CodexHealthLevel.Suspected => ToastSeverity.Warning,
                        CodexHealthLevel.Degraded => ToastSeverity.Danger,
                        _ => ToastSeverity.Info
                    };
                _dashboard?.ShowModelHealthToast($"{result.RequestedModel} ({result.ConfiguredEffort}) · {result.Headline}", result.DetailSummary, severity, durationMs: 3600);
            }
        }

        private void ScheduleTrim(int delayMs, bool compactLoh)
        {
            CancellationToken ct = _shutdownCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                    // 首次扫描或关窗后排队的任务执行前，用户可能已打开主窗口。
                    if (!_exiting && !ct.IsCancellationRequested && !_dashboardActive)
                    {
                        MemoryTrimmer.TrimSelf(compactLoh);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Exiting normally.
                }
            });
        }

        private void ListenForActivationSignal()
        {
            if (_activateEvent is null)
            {
                return;
            }

            WaitHandle[] handles = [_activateEvent, _shutdownCts.Token.WaitHandle];
            while (!_exiting)
            {
                int signaled = WaitHandle.WaitAny(handles);
                if (signaled != 0 || _exiting)
                {
                    break;
                }

                try
                {
                    Control? target = _dashboard is { IsDisposed: false, IsHandleCreated: true } d
                        ? d
                        : (_capsule.IsDisposed ? null : _capsule);
                    if (target is not null && !target.IsDisposed && target.IsHandleCreated)
                    {
                        target.BeginInvoke(ShowDashboard);
                    }
                }
                catch
                {
                    // 忽略关闭竞争
                }
            }
        }

        private bool SaveSettingsSafely(bool allowOverwriteCorrupted = false)
        {
            if (_settingsStore.LastLoadFailed && !allowOverwriteCorrupted)
            {
                // 原 settings.json 损坏时，自动回写一律静默跳过，绝不静默覆盖原文件
                return false;
            }

            try
            {
                _settingsStore.Save(_settings, allowOverwriteCorrupted);
                return true;
            }
            catch
            {
                // 配置写入失败不中断主界面
                return false;
            }
        }

        private void ExitApplication()
        {
            if (_exiting || _disposed)
            {
                return;
            }

            _exiting = true;
            _refreshTimer.Stop();
            _usageWatcher.Dispose();
            SafeCancel(_activeProbeCts);
            SafeCancel(_shutdownCts);
            _aggregator.FlushIndexCache();

            if (!_capsule.IsDisposed)
            {
                Point anchor = _capsule.GetAnchorLocation();
                _settings.CapsuleX = anchor.X;
                _settings.CapsuleY = anchor.Y;
                _settings.HudDockEdge = _capsule.DockEdge;
                _settings.HudOpacity = _capsule.BaseOpacity;
                SaveSettingsSafely();

                _capsule.AllowCloseForShutdown();
                _capsule.Close();
            }

            if (_dashboard is { IsDisposed: false } d)
            {
                SaveDashboardGeometry(d);
                d.AllowCloseForShutdown();
                d.Close();
                d.Dispose();
                _dashboard = null;
            }

            _tray.Dispose();
            ExitThread();
        }

        private static void SafeCancel(CancellationTokenSource? cts)
        {
            if (cts is null)
            {
                return;
            }

            try
            {
                if (!cts.IsCancellationRequested)
                {
                    cts.Cancel();
                }
            }
            catch (ObjectDisposedException)
            {
                // 已释放时静默忽略
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                _exiting = true;
                _refreshTimer.Stop();
                _refreshTimer.Dispose();
                _usageWatcher.Dispose();
                SafeCancel(_activeProbeCts);
                _activeProbeCts?.Dispose();
                _activeProbeCts = null;
                SafeCancel(_shutdownCts);
                _activateEvent?.Dispose();
                _shutdownCts.Dispose();
                _indexCache.Dispose();
                _tray.Dispose();
                if (!_capsule.IsDisposed) _capsule.Dispose();
                if (_dashboard is { IsDisposed: false } d) d.Dispose();
                _dashboard = null;
            }

            base.Dispose(disposing);
        }
    }

    // ==================== --capture-dir --synthetic 脱敏合成演示数据生成器 ====================

    private static class SyntheticCaptureDataBuilder
    {
        public static DataSourcePaths CreateSyntheticDataSources(string rootDir, DateOnly today)
        {
            Directory.CreateDirectory(rootDir);
            string agyDir = Path.Combine(rootDir, "agy");
            string agySumDb = Path.Combine(rootDir, "agy_summaries.db");
            string codexSessions = Path.Combine(rootDir, "codex_sessions");
            string codexArchived = Path.Combine(rootDir, "codex_archived");
            string claudeProjects = Path.Combine(rootDir, "claude_projects");
            string claudeSessions = Path.Combine(rootDir, "claude_sessions");
            string dshLedger = Path.Combine(rootDir, "ledger.json");
            string magpieUsage = Path.Combine(rootDir, "usage.jsonl");

            Directory.CreateDirectory(agyDir);
            Directory.CreateDirectory(codexSessions);
            Directory.CreateDirectory(codexArchived);
            Directory.CreateDirectory(claudeProjects);
            Directory.CreateDirectory(claudeSessions);

            // 含两个同名不同路径项目 + 一个核心分析项目（彻底脱敏，绝不触碰本机真实路径）
            const string wsAlphaWeb = @"C:\Demo\alpha\web-app";
            const string wsBetaWeb = @"D:\Archive\beta\web-app";
            const string wsOmegaCore = @"C:\Demo\omega\analytics-core";

            // 1. 生成 Antigravity 合成 SQLite 对话库与摘要库
            CreateSyntheticAntigravity(agyDir, agySumDb, today, wsAlphaWeb, wsOmegaCore);

            // 2. 生成 Codex JSONL（覆盖过去 45 天、昨日、今日多小时、同名不同路径项目、以及 82% 上下文膨胀会话）
            CreateSyntheticCodex(codexSessions, codexArchived, today, wsAlphaWeb, wsBetaWeb, wsOmegaCore);

            // 3. 生成 Claude Code 原生项目 JSONL（覆盖今日与过去 21 天）
            CreateSyntheticClaude(claudeProjects, today, wsAlphaWeb, wsOmegaCore);

            // 4. 生成 DSH + Magpie 日志（包含 deepseek-v4.1-flash-free 与多天历史，保证 4 工具齐全与同比/环比真实）
            CreateSyntheticDshAndMagpie(dshLedger, magpieUsage, today);

            return new DataSourcePaths
            {
                AntigravityConversationsDir = agyDir,
                AntigravitySummariesDbPath = agySumDb,
                CodexSessionsDir = codexSessions,
                CodexArchivedSessionsDir = codexArchived,
                CodexSessionIndexPath = Path.Combine(rootDir, "missing-index.jsonl"),
                DshLedgerPath = dshLedger,
                MagpieUsagePath = magpieUsage,
                ClaudeProjectsDir = claudeProjects,
                ClaudeSessionsDir = claudeSessions,
                ClaudeHistoryPath = Path.Combine(rootDir, "missing-history.jsonl"),
                ClaudeStatsCachePath = Path.Combine(rootDir, "missing-stats.json")
            };
        }

        public static CodexHealthStateSnapshot CreateSyntheticCodexHealth(DateOnly today, string? codexExePath = @"C:\Demo\bin\codex.exe")
        {
            DateTimeOffset now = new(today.ToDateTime(new TimeOnly(15, 20)), TimeZoneInfo.Local.GetUtcOffset(DateTime.Now));
            var cfg = new CodexEffectiveConfig(
                Model: "gpt-6.2-sol",
                ReasoningEffort: "high",
                ServiceTier: "default",
                ModelProvider: "openai",
                AuthMode: "chatgpt",
                CodexExePath: codexExePath,
                ConfigPath: @"C:\Demo\.codex\config.toml",
                ConfigFound: true);

            IReadOnlyList<CodexCatalogModel> catalog =
            [
                new("gpt-6.3-astra", "GPT-6.3-Astra", "Astra", false, 1, 272_000, "medium", ["low", "medium", "high", "persistent"], true, false),
                new("gpt-6.2-sol", "GPT-6.2-Sol", "Sol", false, 2, 500_000, "high", ["low", "medium", "high", "xhigh"], true, true),
                new("gpt-6.1-sol", "GPT-6.1-Sol", "Sol", false, 3, 500_000, "medium", ["low", "medium", "high"], true, false),
                new("gpt-5.4-codex", "GPT-5.4-Codex", "Codex", false, 4, 256_000, "medium", ["low", "medium", "high"], true, false),
                new("gpt-5.3-mini", "GPT-5.3-Mini", "Mini", true, 10, 128_000, "low", ["low", "medium"], true, false)
            ];

            CodexProbeCaseResult[] passAll =
            [
                new("A", "逻辑递推校验", true, "42", "42"),
                new("B", "约束逆推校验", true, "K9", "K9"),
                new("C", "结构化输出校验", true, "JSON", "JSON")
            ];
            CodexProbeCaseResult[] partialPass =
            [
                new("A", "逻辑递推校验", true, "42", "42"),
                new("B", "约束逆推校验", false, "K9", "K7"),
                new("C", "结构化输出校验", true, "JSON", "JSON")
            ];

            // 8 条跨时间点历史记录：包含正常、波动、45 分钟内连续异常、执行失败与「3/3 通过但未报告推理用量」样本
            IReadOnlyList<CodexProbeResult> probes =
            [
                new(now.AddHours(-6), "gpt-6.2-sol", "high", "default", cfg.ChannelDisplayLabel, true, null, CodexHealthLevel.Healthy, "状态满血", "3/3 通过 · 思考充沛", 500_000, 320, 0, 145, 92, 3420, 3, 3, passAll, "{}", true, 1.04, true),
                new(now.AddHours(-4), "gpt-6.2-sol", "high", "default", cfg.ChannelDisplayLabel, true, null, CodexHealthLevel.Healthy, "状态满血", "3/3 通过 · 思考稳定", 500_000, 318, 0, 138, 86, 3680, 3, 3, passAll, "{}", true, 0.98, true),
                new(now.AddHours(-2), "gpt-6.2-sol", "high", "default", cfg.ChannelDisplayLabel, true, null, CodexHealthLevel.Unknown, "未报告推理用量", "3/3 通过，但上游未返回 reasoning_tokens", 500_000, 315, 0, 128, 0, 3190, 3, 3, passAll, "{}", false, null, false),
                new(now.AddMinutes(-38), "gpt-6.3-astra", "medium", "default", cfg.ChannelDisplayLabel, true, null, CodexHealthLevel.Suspected, "存在波动", "3/3 通过，思考深度较基线偏低", 272_000, 290, 0, 74, 24, 2610, 3, 3, passAll, "{}", true, 0.42, true),
                new(now.AddMinutes(-18), "gpt-6.3-astra", "medium", "default", cfg.ChannelDisplayLabel, true, null, CodexHealthLevel.Degraded, "疑似异常", "推理用量显著衰减且第 2 题失误", 200_000, 295, 0, 48, 0, 1840, 2, 3, partialPass, "{}", true, 0.0, true),
                new(now.AddMinutes(-12), "gpt-6.1-sol", "medium", "default", cfg.ChannelDisplayLabel, false, "上游网关超时 (HTTP 504)", CodexHealthLevel.Unknown, "执行失败", "上游网关超时 (HTTP 504)", 0, 0, 0, 0, 0, 15000, 0, 3, Array.Empty<CodexProbeCaseResult>(), "", false, null, null),
                new(now.AddMinutes(-5), "gpt-6.2-sol", "high", "default", cfg.ChannelDisplayLabel, true, null, CodexHealthLevel.Healthy, "状态满血", "3/3 通过 · 500K 窗口与深度思考均正常", 500_000, 322, 0, 152, 95, 3510, 3, 3, passAll, "{}", true, 1.07, true)
            ];

            IReadOnlyList<CodexFullBloodBaseline> baselines =
            [
                new("gpt-6.2-sol", "high", now.AddDays(-2), 500_000, 88, 0.62, 3400, "来自满血微探针实测锁定"),
                new("gpt-6.3-astra", "medium", now.AddDays(-5), 272_000, 58, 0.54, 2900, "")
            ];

            var passiveSol = new CodexPassiveHealthSummary("gpt-6.2-sol", CodexHealthLevel.Healthy, "正常", "近 12 轮思考稳定、窗口保持 500K", 0.61, 0.60, 500_000, 500_000, 12, 0, 0, now.AddMinutes(-3), "high");
            var passiveAstra = new CodexPassiveHealthSummary("gpt-6.3-astra", CodexHealthLevel.Suspected, "存在波动", "近 4 轮思考占比下降明显", 0.18, 0.54, 272_000, 272_000, 4, 3, 0, now.AddMinutes(-18), "medium");

            var byModel = new Dictionary<string, CodexModelHealthView>(StringComparer.OrdinalIgnoreCase)
            {
                ["gpt-6.2-sol"] = new("gpt-6.2-sol", cfg, passiveSol, baselines[0], probes[^1], false),
                ["gpt-6.3-astra"] = new("gpt-6.3-astra", cfg, passiveAstra, baselines[1], probes[4], false),
                ["gpt-6.1-sol"] = new("gpt-6.1-sol", cfg, null, null, probes[5], false)
            };

            var hud = new CodexHudHealthIndicator(
                CodexHealthLevel.Degraded,
                "gpt-6.3-astra",
                "疑似异常",
                "gpt-6.3-astra (medium) 近 45 分钟连续出现 2 次波动/异常",
                IsProbing: false);

            return new CodexHealthStateSnapshot(
                EffectiveConfig: cfg,
                ByModel: byModel,
                HudIndicator: hud,
                IsAnyProbing: false,
                ProbingModelName: null,
                CatalogModels: catalog,
                RecentProbes: probes,
                AllBaselines: baselines);
        }

        private static void CreateSyntheticCodex(
            string sessionsDir,
            string archivedDir,
            DateOnly today,
            string wsAlpha,
            string wsBeta,
            string wsOmega)
        {
            static string Iso(DateTimeOffset dto) => dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

            string BuildCount(DateTimeOffset ts, long totIn, long totCached, long totWrite, long totOut, long totReason,
                long lastIn, long lastCached, long lastWrite, long lastOut, long lastReason, long ctxWin) =>
                JsonSerializer.Serialize(new
                {
                    timestamp = Iso(ts),
                    type = "event_msg",
                    payload = new
                    {
                        type = "token_count",
                        info = new
                        {
                            model_context_window = ctxWin,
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
                });

            string todayFolder = Path.Combine(sessionsDir, today.Year.ToString("D4"), today.Month.ToString("D2"), today.Day.ToString("D2"));
            Directory.CreateDirectory(todayFolder);

            DateTimeOffset LocalAt(DateOnly d, int hour, int min)
            {
                var dt = DateTime.SpecifyKind(d.ToDateTime(new TimeOnly(hour, min)), DateTimeKind.Local);
                return new DateTimeOffset(dt);
            }

            // 今日会话 1：alpha/web-app（主开发项目，含 82% 上下文膨胀）
            var s1Lines = new List<string>
            {
                JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = "demo-codex-alpha-01", cwd = wsAlpha } }),
                JsonSerializer.Serialize(new { timestamp = Iso(LocalAt(today, 9, 10)), type = "turn_context", payload = new { model = "gpt-6.2-sol", effort = "high" } })
            };
            long accIn = 0, accCache = 0, accOut = 0, accReas = 0;
            int[] hours = [9, 10, 11, 13, 14, 15];
            for (int i = 0; i < hours.Length; i++)
            {
                long stepIn = 340_000 + i * 24_000;
                long stepCache = (long)(stepIn * 0.92);
                long stepOut = 14_500 + i * 1_600;
                long stepReas = (long)(stepOut * 0.56);
                accIn += stepIn; accCache += stepCache; accOut += stepOut; accReas += stepReas;
                // 最后一轮模拟高上下文占用（415K / 500K = 83% 膨胀）
                long lastIn = i == hours.Length - 1 ? 415_000 : stepIn;
                long lastCache = i == hours.Length - 1 ? 390_000 : stepCache;
                s1Lines.Add(BuildCount(LocalAt(today, hours[i], 18), accIn, accCache, 18_000, accOut, accReas, lastIn, lastCache, 3_000, stepOut, stepReas, 500_000));
            }
            File.WriteAllLines(Path.Combine(todayFolder, "rollout-demo-alpha.jsonl"), s1Lines, Encoding.UTF8);

            // 今日 + 近 14 天会话 2：beta/web-app（同名不同路径！）
            var s2Lines = new List<string>
            {
                JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = "demo-codex-beta-02", cwd = wsBeta } }),
                JsonSerializer.Serialize(new { timestamp = Iso(LocalAt(today.AddDays(-14), 10, 0)), type = "turn_context", payload = new { model = "gpt-6.3-astra", effort = "medium" } })
            };
            accIn = 0; accCache = 0; accOut = 0; accReas = 0;
            for (int dOffset = 14; dOffset >= 0; dOffset--)
            {
                if (dOffset % 2 == 1 && dOffset > 2) continue;
                DateOnly d = today.AddDays(-dOffset);
                long stepIn = 210_000 + (14 - dOffset) * 18_000;
                long stepCache = (long)(stepIn * 0.89);
                long stepOut = 9_200 + (14 - dOffset) * 700;
                long stepReas = (long)(stepOut * 0.44);
                accIn += stepIn; accCache += stepCache; accOut += stepOut; accReas += stepReas;
                s2Lines.Add(BuildCount(LocalAt(d, 11 + (dOffset % 5), 25), accIn, accCache, 6_000, accOut, accReas, stepIn, stepCache, 1_000, stepOut, stepReas, 272_000));
            }
            File.WriteAllLines(Path.Combine(todayFolder, "rollout-demo-beta.jsonl"), s2Lines, Encoding.UTF8);

            // 归档多天历史会话（覆盖 45 天热力图 + 昨日可比基期）
            var archLines = new List<string>
            {
                JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = "demo-codex-omega-hist", cwd = wsOmega } }),
                JsonSerializer.Serialize(new { timestamp = Iso(LocalAt(today.AddDays(-45), 14, 0)), type = "turn_context", payload = new { model = "gpt-6.2-sol", effort = "medium" } })
            };
            accIn = 0; accCache = 0; accOut = 0; accReas = 0;
            for (int dOffset = 45; dOffset >= 1; dOffset--)
            {
                DateOnly d = today.AddDays(-dOffset);
                long stepIn = 260_000 + ((dOffset * 37) % 190) * 1_800;
                long stepCache = (long)(stepIn * 0.91);
                long stepOut = 11_000 + ((dOffset * 19) % 80) * 120;
                long stepReas = (long)(stepOut * 0.50);
                accIn += stepIn; accCache += stepCache; accOut += stepOut; accReas += stepReas;
                archLines.Add(BuildCount(LocalAt(d, 10 + (dOffset % 9), 40), accIn, accCache, 0, accOut, accReas, stepIn, stepCache, 0, stepOut, stepReas, 500_000));
            }
            File.WriteAllLines(Path.Combine(archivedDir, "rollout-demo-omega-archive.jsonl"), archLines, Encoding.UTF8);
        }

        private static void CreateSyntheticClaude(string projectsDir, DateOnly today, string wsAlpha, string wsOmega)
        {
            string projSub = Path.Combine(projectsDir, "demo-omega-analytics");
            Directory.CreateDirectory(projSub);
            var lines = new List<string>();
            int msgSeq = 1;
            for (int dOffset = 20; dOffset >= 0; dOffset--)
            {
                DateOnly d = today.AddDays(-dOffset);
                string ws = dOffset % 3 == 0 ? wsAlpha : wsOmega;
                string model = dOffset % 2 == 0 ? "claude-opus-4-6" : "claude-sonnet-4-6";
                int turns = dOffset == 0 ? 4 : 2;
                for (int t = 0; t < turns; t++)
                {
                    var ts = new DateTimeOffset(DateTime.SpecifyKind(d.ToDateTime(new TimeOnly(10 + t * 2, 15)), DateTimeKind.Local));
                    lines.Add(JsonSerializer.Serialize(new
                    {
                        type = "assistant",
                        sessionId = dOffset == 0 ? "demo-claude-live-01" : $"demo-claude-d{dOffset}",
                        cwd = ws,
                        timestamp = ts.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                        message = new
                        {
                            id = $"msg_demo_{msgSeq++}",
                            model,
                            usage = new
                            {
                                input_tokens = 18_500 + t * 3_200,
                                cache_read_input_tokens = 285_000 + t * 42_000,
                                cache_creation_input_tokens = 14_000,
                                output_tokens = 9_600 + t * 1_400
                            }
                        }
                    }));
                }
            }

            File.WriteAllLines(Path.Combine(projSub, "demo-claude-session.jsonl"), lines, Encoding.UTF8);
        }

        private static void CreateSyntheticDshAndMagpie(string ledgerPath, string magpiePath, DateOnly today)
        {
            var magpieLines = new List<string>();
            for (int dOffset = 25; dOffset >= 0; dOffset--)
            {
                DateOnly d = today.AddDays(-dOffset);
                int rows = dOffset == 0 ? 5 : 2;
                for (int r = 0; r < rows; r++)
                {
                    var ts = new DateTimeOffset(DateTime.SpecifyKind(d.ToDateTime(new TimeOnly(9 + r * 2, 32)), DateTimeKind.Local));
                    string model = r % 2 == 0 ? "deepseek-v4.1-flash-free" : "deepseek-v4.1-pro";
                    magpieLines.Add(JsonSerializer.Serialize(new Dictionary<string, object>
                    {
                        ["t"] = ts.ToString("O", CultureInfo.InvariantCulture),
                        ["agent"] = "dsh",
                        ["provider"] = "demo-gateway",
                        ["model"] = model,
                        ["served"] = model,
                        ["in"] = 24_000 + r * 4_500,
                        ["cache_read"] = 390_000 + r * 55_000,
                        ["cache_write"] = 8_000,
                        ["out"] = 11_200 + r * 1_800,
                        ["reasoning"] = 4_800 + r * 600,
                        ["status"] = 200
                    }));
                }
            }
            File.WriteAllLines(magpiePath, magpieLines, Encoding.UTF8);

            // 补充 35 天前 ledger 历史记录
            string oldKey = today.AddDays(-35).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var ledger = new
            {
                version = 1,
                days = new Dictionary<string, object>
                {
                    [oldKey] = new
                    {
                        date = oldKey,
                        byProviderModel = new Dictionary<string, object>
                        {
                            ["demo:deepseek-v4.1-flash-free"] = new
                            {
                                input = 48_000,
                                output = 18_500,
                                cacheRead = 620_000,
                                cacheWrite = 12_000,
                                reasoning = 6_400,
                                calls = 14
                            }
                        }
                    }
                }
            };
            File.WriteAllText(ledgerPath, JsonSerializer.Serialize(ledger), Encoding.UTF8);
        }

        private static void CreateSyntheticAntigravity(string agyDir, string summariesDbPath, DateOnly today, string wsAlpha, string wsOmega)
        {
            const string conv1 = "demo-agy-alpha";
            const string conv2 = "demo-agy-omega";

            string UriFromPath(string path) => "file:///" + path.Replace('\\', '/');
            CreateSummariesSqlite(summariesDbPath,
            [
                (conv1, "重构前端图表与主题壳层", JsonSerializer.Serialize(new[] { UriFromPath(wsAlpha) }), "Antigravity"),
                (conv2, "分析聚合流水线性能调优", JsonSerializer.Serialize(new[] { UriFromPath(wsOmega) }), "Antigravity")
            ]);

            CreateConversationSqlite(Path.Combine(agyDir, conv1 + ".db"), today, [0, 1, 2, 4, 7, 12, 18], "Gemini Carbon (High)", "gemini-4-carbon");
            CreateConversationSqlite(Path.Combine(agyDir, conv2 + ".db"), today, [0, 1, 3, 6, 10, 15, 24], "Gemini Neon (Flash)", "gemini-4-neon");
        }

        private static void CreateConversationSqlite(string dbPath, DateOnly today, int[] dayOffsets, string displayName, string slug)
        {
            var steps = new List<(int Idx, byte[] Meta)>();
            var gens = new List<(int Idx, byte[] Data)>();
            int stepIdx = 1;
            int genIdx = 0;

            foreach (int off in dayOffsets)
            {
                DateOnly d = today.AddDays(-off);
                int count = off == 0 ? 4 : 2;
                for (int k = 0; k < count; k++)
                {
                    var ts = new DateTimeOffset(DateTime.SpecifyKind(d.ToDateTime(new TimeOnly(9 + k * 2, 45)), DateTimeKind.Local));
                    string respId = $"demo-resp-{off}-{k}";
                    byte[] stepBlob = PbMsg(
                        PbBytes(1, PbMsg(PbVarint(1, ts.ToUnixTimeSeconds()))),
                        PbBytes(9, PbMsg(PbStr(7, respId))));
                    steps.Add((stepIdx++, stepBlob));

                    byte[] genBlob = PbMsg(
                        PbBytes(1, PbMsg(
                            PbBytes(4, PbMsg(
                                PbVarint(2, 32_000 + k * 6_000),
                                PbVarint(3, 14_000 + k * 2_200),
                                PbVarint(5, 420_000 + k * 65_000),
                                PbStr(7, respId),
                                PbVarint(9, 5_500 + k * 900),
                                PbVarint(10, 8_500 + k * 1_300))),
                            PbStr(19, slug),
                            PbStr(21, displayName))));
                    gens.Add((genIdx++, genBlob));
                }
            }

            byte[] pathBytes = Utf8Z(dbPath);
            if (sqlite3_open_v2(pathBytes, out IntPtr db, 0x06, IntPtr.Zero) != 0 || db == IntPtr.Zero)
            {
                return;
            }

            try
            {
                ExecSql(db, "CREATE TABLE steps (idx integer PRIMARY KEY, step_type integer NOT NULL DEFAULT 1, status integer NOT NULL DEFAULT 0, metadata blob); CREATE TABLE gen_metadata (idx integer PRIMARY KEY, data blob, size integer NOT NULL DEFAULT 0);");
                foreach (var (idx, meta) in steps)
                {
                    if (sqlite3_prepare_v2(db, Utf8Z("INSERT INTO steps (idx, step_type, metadata) VALUES (?1, 1, ?2);"), -1, out IntPtr stmt, IntPtr.Zero) == 0)
                    {
                        try
                        {
                            sqlite3_bind_int(stmt, 1, idx);
                            sqlite3_bind_blob(stmt, 2, meta, meta.Length, new IntPtr(-1));
                            sqlite3_step(stmt);
                        }
                        finally { sqlite3_finalize(stmt); }
                    }
                }
                foreach (var (idx, data) in gens)
                {
                    if (sqlite3_prepare_v2(db, Utf8Z("INSERT INTO gen_metadata (idx, data, size) VALUES (?1, ?2, ?3);"), -1, out IntPtr stmt, IntPtr.Zero) == 0)
                    {
                        try
                        {
                            sqlite3_bind_int(stmt, 1, idx);
                            sqlite3_bind_blob(stmt, 2, data, data.Length, new IntPtr(-1));
                            sqlite3_bind_int(stmt, 3, data.Length);
                            sqlite3_step(stmt);
                        }
                        finally { sqlite3_finalize(stmt); }
                    }
                }
            }
            finally
            {
                sqlite3_close_v2(db);
            }
        }

        private static void CreateSummariesSqlite(string dbPath, IReadOnlyList<(string Id, string Title, string WorkspaceJson, string Agent)> rows)
        {
            if (sqlite3_open_v2(Utf8Z(dbPath), out IntPtr db, 0x06, IntPtr.Zero) != 0 || db == IntPtr.Zero)
            {
                return;
            }

            try
            {
                ExecSql(db, "CREATE TABLE conversation_summaries (conversation_id text PRIMARY KEY, title text NOT NULL DEFAULT '', workspace_uris text NOT NULL DEFAULT '[]', agent_name text NOT NULL DEFAULT '');");
                foreach (var (id, title, wsJson, agent) in rows)
                {
                    if (sqlite3_prepare_v2(db, Utf8Z("INSERT INTO conversation_summaries (conversation_id, title, workspace_uris, agent_name) VALUES (?1, ?2, ?3, ?4);"), -1, out IntPtr stmt, IntPtr.Zero) == 0)
                    {
                        try
                        {
                            BindText(stmt, 1, id);
                            BindText(stmt, 2, title);
                            BindText(stmt, 3, wsJson);
                            BindText(stmt, 4, agent);
                            sqlite3_step(stmt);
                        }
                        finally { sqlite3_finalize(stmt); }
                    }
                }
            }
            finally
            {
                sqlite3_close_v2(db);
            }
        }

        private static void BindText(IntPtr stmt, int index, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            sqlite3_bind_text(stmt, index, bytes, bytes.Length, new IntPtr(-1));
        }

        private static void ExecSql(IntPtr db, string sql)
        {
            sqlite3_exec(db, Utf8Z(sql), IntPtr.Zero, IntPtr.Zero, out IntPtr err);
            if (err != IntPtr.Zero) sqlite3_free(err);
        }

        private static byte[] Utf8Z(string s)
        {
            byte[] raw = Encoding.UTF8.GetBytes(s);
            byte[] z = new byte[raw.Length + 1];
            Buffer.BlockCopy(raw, 0, z, 0, raw.Length);
            return z;
        }

        private static byte[] PbMsg(params byte[][] fields)
        {
            using var ms = new MemoryStream();
            foreach (byte[] f in fields) ms.Write(f, 0, f.Length);
            return ms.ToArray();
        }

        private static byte[] PbVarint(int fieldNumber, long value)
        {
            using var ms = new MemoryStream();
            WriteVarint(ms, (ulong)((fieldNumber << 3) | 0));
            WriteVarint(ms, unchecked((ulong)value));
            return ms.ToArray();
        }

        private static byte[] PbBytes(int fieldNumber, byte[] payload)
        {
            using var ms = new MemoryStream();
            WriteVarint(ms, (ulong)((fieldNumber << 3) | 2));
            WriteVarint(ms, (ulong)payload.Length);
            ms.Write(payload, 0, payload.Length);
            return ms.ToArray();
        }

        private static byte[] PbStr(int fieldNumber, string val) => PbBytes(fieldNumber, Encoding.UTF8.GetBytes(val));

        private static void WriteVarint(Stream s, ulong v)
        {
            while (v >= 0x80)
            {
                s.WriteByte((byte)((v & 0x7F) | 0x80));
                v >>= 7;
            }
            s.WriteByte((byte)v);
        }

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

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_step(IntPtr stmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_finalize(IntPtr stmt);
    }
}
