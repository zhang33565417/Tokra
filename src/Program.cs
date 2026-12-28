#nullable enable

using System.Drawing;
using System.Drawing.Imaging;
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

            return RunCaptureMode(captureDir);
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

    private static int RunCaptureMode(string outputDir)
    {
        EnsureConsoleAttached();
        try
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            ApplicationConfiguration.Initialize();

            Directory.CreateDirectory(outputDir);

            var service = new TokenAggregatorService();
            TokenSnapshot today = service.RefreshAsync(TimeRangePreset.Today).GetAwaiter().GetResult();
            TokenSnapshot allTime = service.QueryCached(TimeRangePreset.AllTime);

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

            // 2. 捕获阶段 3 总览完整视觉（5 套皮肤 1200x800 + 堆叠柱图 + 展开明细抽屉 + 最小窄窗 840x540）
            DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
            using (var dashboard = new DetailDashboardForm(TimeRangePreset.Today, TokenUnitMode.Chinese))
            {
                dashboard.ShowInTaskbar = false;
                dashboard.StartPosition = FormStartPosition.Manual;
                Rectangle work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
                dashboard.Location = new Point(work.Left + 24, work.Top + 24);

                dashboard.SetCapsuleVisibleState(true);
                dashboard.UpdateSnapshot(today);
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

                // 展开 4 段构成明细抽屉 + 精准定位到模型表顶展示完整搜索栏/表头/展开抽屉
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

                // 840x540 窄屏响应式（顶部 2x2 KPI + 中部来源占比额度卡 + 表格顶搜索栏与双行展开抽屉）
                DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
                dashboard.SetOverviewChartModeForCapture(Tokra.UI.Views.TrendChartMode.HourlyLine);
                dashboard.UpdateSnapshot(allTime);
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

                // 阶段 4：热力图页签（曜石 / 极客终端 / 晨纸 / 840x540 窄屏）与算力战绩卡（赛博 / 黑金 / 晨纸）
                dashboard.UpdateSnapshot(today);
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

                dashboard.SelectTab(DashboardTab.Share);
                DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
                dashboard.SetSharePosterStyleForCapture(Tokra.UI.Views.SharePosterStyle.Cyber);
                dashboard.SetShareTiltPreviewForCapture(null, null);
                dashboard.PrepareForCapture(1200, 800);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage4-share-cyber.png"));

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

                // 阶段 5：项目与会话页签（曜石 / 极客终端 / 晨纸 / 会话列表滚动视角 / 840x540 窄屏）
                dashboard.UpdateSnapshot(allTime);
                dashboard.SelectTab(DashboardTab.Projects);
                dashboard.ScrollProjectsForCapture(toSessions: false);

                DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
                dashboard.PrepareForCapture(1200, 800);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage5-projects-obsidian.png"));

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

                // 阶段 6：模型体检页签（曜石 / 极客终端 / 晨纸 / 840x540 窄屏）
                var capInspector = new CodexConfigInspector(AnalysisOptions.Load().CodexHome);
                var capStore = new CodexHealthStore();
                CodexEffectiveConfig capCfg = capInspector.Inspect();
                var capSamples = service.GetCodexRecentTurnSamples();
                var capCatalog = capInspector.LoadModelCatalog(capCfg);
                var capHealth = CodexPassiveHealthAnalyzer.BuildSnapshot(
                    capCfg, allTime, today, capSamples, capStore, catalogModels: capCatalog);
                dashboard.UpdateCodexHealth(capHealth);
                dashboard.SelectTab(DashboardTab.ModelHealth);
                dashboard.ScrollModelHealthForCapture(toBottom: false);

                DarkPalette.ApplySkin(AppThemeSkin.Obsidian);
                dashboard.PrepareForCapture(1200, 800);
                PumpUi(100);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage6-health-obsidian.png"));

                dashboard.ScrollModelHealthForCapture(toBottom: true);
                PumpUi(80);
                CaptureFormToPng(dashboard, Path.Combine(outputDir, "stage6-health-obsidian-bottom.png"));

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

                // 新版 ThemedToolTip 多主题实拍画廊（Obsidian / Terminal / Paper / WarmSand）
                CaptureTooltipShowcase(dashboard, today, AppThemeSkin.Obsidian, Path.Combine(outputDir, "tooltip-obsidian.png"));
                CaptureTooltipShowcase(dashboard, today, AppThemeSkin.Terminal, Path.Combine(outputDir, "tooltip-terminal.png"));
                CaptureTooltipShowcase(dashboard, today, AppThemeSkin.Paper, Path.Combine(outputDir, "tooltip-paper.png"));
                CaptureTooltipShowcase(dashboard, today, AppThemeSkin.WarmSand, Path.Combine(outputDir, "tooltip-warmsand.png"));

                dashboard.AllowCloseForShutdown();
                dashboard.Close();
            }

            Console.WriteLine($"[PASS] 已成功输出 36 张界面截图（含新版模型体检页与 Tooltip 画廊）至：{Path.GetFullPath(outputDir)}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] --capture-dir 失败：{ex}");
            return 1;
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
        private readonly TokenAggregatorService _aggregator;
        private readonly LocalUsageWatcher _usageWatcher;
        private readonly CodexConfigInspector _codexConfigInspector;
        private readonly CodexHealthStore _codexHealthStore;
        private readonly CodexRouteProbeService _codexProbeService;
        private readonly TrayController _tray;
        private readonly FloatingCapsuleForm _capsule;
        private DetailDashboardForm? _dashboard;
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
        private bool _refreshPending;
        private readonly BudgetMonitor _budget = new();
        private readonly AnalysisOptions _analysis = AnalysisOptions.Load();
        private string? _refreshIssue;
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

            var form = new DetailDashboardForm(_settings.LastRange, _settings.UnitMode, _settings.DailyBudgetUsd);
            form.ApplySavedWindowGeometry(
                _settings.DashboardX,
                _settings.DashboardY,
                _settings.DashboardWidth,
                _settings.DashboardHeight,
                _settings.DashboardMaximized);
            form.RangeChanged += range =>
            {
                _settings.LastRange = range;
                SaveSettingsSafely();
                ApplyCachedRangeImmediately(range, form.SelectedToolFilter);
                _ = RefreshDataAsync();
            };
            form.ToolFilterChanged += toolFilter =>
            {
                ApplyCachedRangeImmediately(form.SelectedRange, toolFilter);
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
            form.SetRefreshing(_isRefreshing);
            form.UpdateCodexHealth(_codexHealthState);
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
            try
            {
                TokenSnapshot cached = _aggregator.QueryCached(_settings.LastRange, dashboard.SelectedToolFilter);
                dashboard.UpdateSnapshot(cached);
            }
            catch
            {
                // 首次启动尚无缓存时等待异步刷新完成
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
                snap = _aggregator.QueryCached(_settings.LastRange);
            }
            catch
            {
                // 尚无缓存时显示空诊断提示
            }

            using Icon icon = AppIconFactory.CreateAppIcon();
            IWin32Window? owner = _dashboard is { IsDisposed: false, Visible: true } d ? d : null;
            DetailDashboardForm.ShowDiagnosticsDialog(snap, icon, owner);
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

        private void ApplyCachedRangeImmediately(TimeRangePreset range, ToolSource? toolFilter)
        {
            if (_dashboard is not { IsDisposed: false } dashboard)
            {
                return;
            }

            try
            {
                TokenSnapshot cached = _aggregator.QueryCached(range, toolFilter);
                dashboard.UpdateSnapshot(cached);
            }
            catch
            {
                // 首次启动尚无缓存时等待异步刷新完成
            }
        }

        private async Task RefreshDataAsync()
        {
            if (_exiting) return;
            if (_isRefreshing)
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
                TimeRangePreset activeRange = _dashboard is { IsDisposed: false } d1
                    ? d1.SelectedRange
                    : _settings.LastRange;
                ToolSource? activeFilter = _dashboard is { IsDisposed: false } d1f
                    ? d1f.SelectedToolFilter
                    : null;
                CancellationToken ct = _shutdownCts.Token;

                TokenSnapshot dashboardSnap = await Task.Run(
                    () => _aggregator.RefreshAsync(activeRange, activeFilter, ct),
                    ct);
                heavyParse = _aggregator.LastRefreshHadHeavyParse;

                if (_exiting || ct.IsCancellationRequested)
                {
                    return;
                }

                TokenSnapshot todaySnap = activeRange == TimeRangePreset.Today && activeFilter is null
                    ? dashboardSnap
                    : _aggregator.GetTodaySnapshot();

                TokenSnapshot allTimeSnap = activeRange == TimeRangePreset.AllTime && activeFilter is null
                    ? dashboardSnap
                    : _aggregator.QueryCached(TimeRangePreset.AllTime);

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

                // 若后台扫描期间发生过快检启停或锁基线操作，使用当前最新状态纯内存重算，防止过期快照覆盖锁死 UI
                CodexHealthStateSnapshot healthState = _codexHealthEpoch == epochBefore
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
                _capsule.UpdateSnapshot(todaySnap);
                _capsule.UpdateCodexHealth(healthState.HudIndicator);
                _tray.UpdateSummary(todaySnap, _settings.UnitMode, _settings.HudClickThrough);

                if (_dashboard is { IsDisposed: false } d2)
                {
                    // Read the current selection before UpdateSnapshot mutates the form.
                    d2.UpdateSnapshot(SelectSnapshot(dashboardSnap, d2.SelectedRange, d2.SelectedToolFilter, _aggregator));
                    d2.UpdateCodexHealth(healthState);
                }

                ReportRefreshIssue(todaySnap.Warnings.FirstOrDefault());
                if (_analysis.BudgetAlerts && todaySnap.Warnings.Count == 0)
                {
                    int crossed = _budget.Check(todaySnap.To ?? DateOnly.FromDateTime(DateTime.Today),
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
                    // 重扫描可能触发阻塞式压缩，主窗口交互期间留到关窗后统一回收。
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
                if (!_exiting) ReportRefreshIssue("刷新失败，当前数据可能过期。" + ex.Message);
            }
            finally
            {
                _isRefreshing = false;
                if (!_exiting && _dashboard is { IsDisposed: false } d3)
                {
                    d3.SetRefreshing(false);
                }
                if (_refreshPending && !_exiting)
                {
                    _refreshPending = false;
                    _ = RefreshDataAsync();
                }
            }
        }

        private void ReportRefreshIssue(string? issue)
        {
            if (_refreshIssue == issue) return;
            bool hadIssue = _refreshIssue != null;
            _refreshIssue = issue;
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

        private void SaveSettingsSafely()
        {
            try
            {
                _settingsStore.Save(_settings);
            }
            catch
            {
                // 配置写入失败不中断主界面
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
}
