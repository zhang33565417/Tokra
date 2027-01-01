#nullable enable

using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Tokra.Models;
using Tokra.Services;
using Tokra.Theme;
using Tokra.UI.Controls;

namespace Tokra.UI;

public sealed class ExportDialog : Form
{
    private const float LogicalWidth = 556f;
    private const float LogicalHeight = 472f;
    private const float TitleBarHeight = 44f;
    private const float FooterHeight = 56f;

    private readonly string _rangeLabel;
    private readonly bool _isAllTime;
    private readonly DateOnly _from;
    private readonly DateOnly _to;
    private readonly ToolSource? _toolFilter;
    private readonly TokenSnapshot _snapshot;
    private readonly IReadOnlyList<ProjectDay> _projects;
    private readonly IReadOnlyList<ProbePoint> _probes;
    private readonly PeriodComparison _comparison;
    private readonly Icon _appIcon; // 外部传入，绝不在此窗体中 Dispose

    private readonly ThemedToolTip _toolTip;
    private readonly List<Font> _ownedFonts = [];
    private readonly ExportWheelFilter _wheelFilter;

    private readonly Panel _titleBar;
    private readonly WindowChromeButton _closeTitleBtn;
    private readonly ScrollableContentPanel _contentPanel;
    private readonly Panel _footerBar;
    private readonly Control _summaryCard;
    private readonly Label _formatHeading;

    private readonly FormatOptionCard _xlsxCard;
    private readonly FormatOptionCard _csvCard;
    private readonly FeedbackBannerPanel _noticeBanner;
    private readonly Label _noticeTitleLabel;
    private readonly Label _noticeDetailLabel;
    private readonly Label _footerHintLabel;
    private readonly ExportActionButton _secondaryFooterBtn;
    private readonly ExportActionButton _primaryFooterBtn;

    private ExportFormat _selectedFormat = ExportFormat.Xlsx;
    private bool _isExporting;
    private bool _exportSucceeded;

    public string? ExportedFilePath { get; private set; }

    public ExportDialog(
        string rangeLabel,
        DateOnly from,
        DateOnly to,
        ToolSource? toolFilter,
        TokenSnapshot snapshot,
        IReadOnlyList<ProjectDay> projects,
        IReadOnlyList<ProbePoint> probes,
        PeriodComparison comparison,
        Icon appIcon)
    {
        _rangeLabel = string.IsNullOrWhiteSpace(rangeLabel) ? "所选时间范围" : rangeLabel.Trim();
        _from = from;
        _to = to;
        _toolFilter = toolFilter;
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        _projects = projects ?? Array.Empty<ProjectDay>();
        _probes = probes ?? Array.Empty<ProbePoint>();
        _comparison = comparison ?? throw new ArgumentNullException(nameof(comparison));
        _isAllTime = _rangeLabel.Contains("全部时间", StringComparison.Ordinal)
            || _comparison.Previous.From == DateOnly.MinValue;
        _appIcon = appIcon ?? throw new ArgumentNullException(nameof(appIcon));

        _toolTip = new ThemedToolTip
        {
            AutoPopDelay = 10000,
            InitialDelay = 240,
            ReshowDelay = 100
        };

        Text = "导出本地报表 · Tokra";
        Icon = _appIcon;
        FormBorderStyle = FormBorderStyle.None;
        DialogBackdrop.Attach(this);
        BackColor = DarkPalette.WindowBg;
        ForeColor = DarkPalette.TextPrimary;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        KeyPreview = true;
        Padding = new Padding(1);
        ShowInTaskbar = false;

        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw,
            true);

        int dpi = DeviceDpi;
        Rectangle work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        int w = Math.Min(DarkPalette.S(LogicalWidth, dpi), (int)(work.Width * 0.92));
        int h = Math.Min(DarkPalette.S(LogicalHeight, dpi), (int)(work.Height * 0.90));
        Size = new Size(w, h);

        // 1. 顶部无边框标题栏
        _titleBar = new DoubleBufferedPanel
        {
            Dock = DockStyle.Top,
            Height = DarkPalette.S(TitleBarHeight, dpi),
            BackColor = DarkPalette.HeaderBg
        };
        _titleBar.Paint += PaintTitleBar;
        _titleBar.MouseDown += OnTitleBarMouseDown;

        _closeTitleBtn = new WindowChromeButton(WindowChromeKind.Close)
        {
            Size = new Size(DarkPalette.S(28, dpi), DarkPalette.S(28, dpi))
        };
        _closeTitleBtn.Click += (_, _) =>
        {
            if (!_isExporting)
            {
                DialogResult = _exportSucceeded ? DialogResult.OK : DialogResult.Cancel;
                Close();
            }
        };
        _toolTip.SetToolTip(_closeTitleBtn, "关闭窗口 (Esc)");
        _titleBar.Controls.Add(_closeTitleBtn);
        _titleBar.Resize += (_, _) => PositionTitleBarControls();

        // 2. 底部操作栏
        _footerBar = new DoubleBufferedPanel
        {
            Dock = DockStyle.Bottom,
            Height = DarkPalette.S(FooterHeight, dpi),
            BackColor = DarkPalette.HeaderBg
        };
        _footerBar.Paint += (_, e) =>
        {
            using var pen = new Pen(DarkPalette.Border, 1f);
            e.Graphics.DrawLine(pen, 0, 0, _footerBar.Width, 0);
        };

        _footerHintLabel = new Label
        {
            Text = "本地直接生成，绝不上传",
            ForeColor = DarkPalette.TextMuted,
            BackColor = Color.Transparent,
            Font = TrackFont(DarkPalette.CreateUiPixelFont(10.3f, dpi)),
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };

        _secondaryFooterBtn = new ExportActionButton("取消", primary: false);
        _secondaryFooterBtn.Click += OnSecondaryFooterClicked;

        _primaryFooterBtn = new ExportActionButton("选择保存位置并导出", primary: true);
        _primaryFooterBtn.Click += OnPrimaryFooterClicked;

        _footerBar.Controls.AddRange([_footerHintLabel, _secondaryFooterBtn, _primaryFooterBtn]);
        _footerBar.Resize += (_, _) => LayoutFooter();

        // 3. 主内容区（支持高 DPI 小屏纵向平滑滚动，绝不裁切遮挡隐私提醒与选项卡片）
        _contentPanel = new ScrollableContentPanel
        {
            Dock = DockStyle.Fill,
            BackColor = DarkPalette.WindowBg,
            AutoScroll = true
        };

        // 3.1 范围摘要卡片
        _summaryCard = BuildSummaryCard(dpi);

        // 3.2 格式标题 + 两张单选格式卡
        _formatHeading = new Label
        {
            Text = "选择导出格式",
            ForeColor = DarkPalette.TextPrimary,
            BackColor = Color.Transparent,
            Font = TrackFont(DarkPalette.CreateUiPixelFont(11.8f, dpi, FontStyle.Bold)),
            AutoSize = true
        };

        _xlsxCard = new FormatOptionCard(
            badge: ".xlsx",
            title: "Excel 多表分析工作簿",
            description: "含 5 张工作表：周期对比、每日用量、模型、项目每日用量、体检记录")
        {
            IsSelected = true
        };
        _xlsxCard.Click += (_, _) => SelectFormat(ExportFormat.Xlsx);

        _csvCard = new FormatOptionCard(
            badge: ".csv",
            title: "CSV 每日汇总表",
            description: "UTF-8 带 BOM 每日汇总，适合轻量统计与二次分析，不含项目路径")
        {
            IsSelected = false
        };
        _csvCard.Click += (_, _) => SelectFormat(ExportFormat.Csv);

        // 3.3 动态提示 / 进度 / 成功反馈条（完整多行展示，不因矮屏压扁截断）
        _noticeBanner = new FeedbackBannerPanel(FeedbackTone.Warning)
        {
            Padding = new Padding(DarkPalette.S(12, dpi), DarkPalette.S(8, dpi), DarkPalette.S(12, dpi), DarkPalette.S(8, dpi))
        };

        _noticeTitleLabel = new Label
        {
            ForeColor = DarkPalette.WarningAmber,
            BackColor = Color.Transparent,
            Font = TrackFont(DarkPalette.CreateUiPixelFont(10.8f, dpi, FontStyle.Bold)),
            AutoSize = false,
            Height = DarkPalette.S(19, dpi),
            Dock = DockStyle.Top,
            AutoEllipsis = true
        };

        _noticeDetailLabel = new Label
        {
            ForeColor = DarkPalette.TextSecondary,
            BackColor = Color.Transparent,
            Font = TrackFont(DarkPalette.CreateUiPixelFont(10.0f, dpi)),
            AutoSize = false,
            Dock = DockStyle.Fill
        };

        _noticeBanner.Controls.Add(_noticeDetailLabel);
        _noticeBanner.Controls.Add(_noticeTitleLabel);

        _contentPanel.Controls.AddRange([_summaryCard, _formatHeading, _xlsxCard, _csvCard, _noticeBanner]);
        _contentPanel.Resize += (_, _) => LayoutContent(_summaryCard, _formatHeading, DeviceDpi);

        Controls.Add(_contentPanel);
        Controls.Add(_footerBar);
        Controls.Add(_titleBar);

        PositionTitleBarControls();
        LayoutFooter();
        UpdateNoticeForSelectedFormat();
        LayoutContent(_summaryCard, _formatHeading, dpi);

        _wheelFilter = new ExportWheelFilter(this, _contentPanel);
        Application.AddMessageFilter(_wheelFilter);
    }

    // ==================== 界面构建与排版 ====================

    private Control BuildSummaryCard(int dpi)
    {
        return new ExportSummaryCard(
            _rangeLabel,
            _isAllTime,
            _from,
            _to,
            _toolFilter,
            activeDays: _snapshot.Analytics?.RangeDailySeries.Count ?? 0,
            modelCount: _snapshot.ByModel.Count,
            projectRowCount: _projects.Count,
            probeCount: _probes.Count);
    }

    private void LayoutContent(Control summaryCard, Control formatHeading, int dpi)
    {
        if (IsDisposed || _contentPanel.ClientSize.Width <= 0)
        {
            return;
        }

        // 若首轮计算引起垂直滚动条出现/消失，补跑一轮收敛内容宽度，防止出现水平滚动条
        for (int pass = 0; pass < 2; pass++)
        {
            bool hadVScroll = _contentPanel.VerticalScroll.Visible;
            int scrollX = _contentPanel.AutoScrollPosition.X;
            int scrollY = _contentPanel.AutoScrollPosition.Y;
            int padX = DarkPalette.S(18, dpi);
            int padTop = DarkPalette.S(14, dpi);
            int padBottom = DarkPalette.S(14, dpi);
            int scrollReserve = hadVScroll ? SystemInformation.VerticalScrollBarWidth : 0;
            int innerW = Math.Max(200, _contentPanel.Width - padX * 2 - scrollReserve);

            _contentPanel.SuspendLayout();
            try
            {
                int y = padTop;
                int summaryH = DarkPalette.S(_isAllTime ? 124 : 108, dpi);
                summaryCard.Bounds = new Rectangle(padX + scrollX, y + scrollY, innerW, summaryH);
                y += summaryH + DarkPalette.S(12, dpi);

                formatHeading.Location = new Point(padX + scrollX, y + scrollY);
                y += DarkPalette.S(22, dpi);

                int cardH = DarkPalette.S(56, dpi);
                int cardGap = DarkPalette.S(8, dpi);
                _xlsxCard.Bounds = new Rectangle(padX + scrollX, y + scrollY, innerW, cardH);
                y += cardH + cardGap;

                _csvCard.Bounds = new Rectangle(padX + scrollX, y + scrollY, innerW, cardH);
                y += cardH + DarkPalette.S(12, dpi);

                int noticePadX = DarkPalette.S(12, dpi);
                int noticePadY = DarkPalette.S(8, dpi);
                _noticeBanner.Padding = new Padding(noticePadX, noticePadY, noticePadX, noticePadY);
                _noticeTitleLabel.Height = DarkPalette.S(19, dpi);

                int detailW = Math.Max(120, innerW - noticePadX * 2);
                Size detailMeasured = TextRenderer.MeasureText(
                    _noticeDetailLabel.Text ?? string.Empty,
                    _noticeDetailLabel.Font,
                    new Size(detailW, int.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl);
                int noticeH = Math.Max(
                    DarkPalette.S(60, dpi),
                    noticePadY * 2 + _noticeTitleLabel.Height + DarkPalette.S(4, dpi) + detailMeasured.Height);
                _noticeBanner.Bounds = new Rectangle(padX + scrollX, y + scrollY, innerW, noticeH);
                y += noticeH + padBottom;

                _contentPanel.AutoScrollMinSize = new Size(0, y);
            }
            finally
            {
                _contentPanel.ResumeLayout(true);
            }

            if (_contentPanel.VerticalScroll.Visible == hadVScroll)
            {
                break;
            }
        }
    }

    private void PositionTitleBarControls()
    {
        int dpi = DeviceDpi;
        int pad = DarkPalette.S(12, dpi);
        int btnSize = DarkPalette.S(28, dpi);
        _closeTitleBtn.Bounds = new Rectangle(
            _titleBar.ClientSize.Width - pad - btnSize,
            (_titleBar.ClientSize.Height - btnSize) / 2,
            btnSize,
            btnSize);
    }

    private void LayoutFooter()
    {
        int dpi = DeviceDpi;
        int padX = DarkPalette.S(18, dpi);
        int gap = DarkPalette.S(8, dpi);
        int btnH = DarkPalette.S(32, dpi);
        int btnY = (_footerBar.ClientSize.Height - btnH) / 2;

        int primaryW = Math.Max(DarkPalette.S(92, dpi), _primaryFooterBtn.GetPreferredWidth(dpi));
        int secondaryW = Math.Max(DarkPalette.S(76, dpi), _secondaryFooterBtn.GetPreferredWidth(dpi));

        int right = _footerBar.ClientSize.Width - padX;
        _primaryFooterBtn.Bounds = new Rectangle(right - primaryW, btnY, primaryW, btnH);
        right = _primaryFooterBtn.Left - gap;

        _secondaryFooterBtn.Bounds = new Rectangle(right - secondaryW, btnY, secondaryW, btnH);

        int hintW = Math.Max(40, _secondaryFooterBtn.Left - padX - DarkPalette.S(10, dpi));
        _footerHintLabel.Bounds = new Rectangle(padX, btnY, hintW, btnH);
    }

    private void PaintTitleBar(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        DarkPalette.ConfigureHighQuality(g);
        int dpi = DeviceDpi;

        using (var bg = new SolidBrush(DarkPalette.HeaderBg))
        {
            g.FillRectangle(bg, _titleBar.ClientRectangle);
        }

        using (var line = new Pen(DarkPalette.Border, 1f))
        {
            g.DrawLine(line, 0, _titleBar.Height - 1, _titleBar.Width, _titleBar.Height - 1);
        }

        float padX = DarkPalette.Sf(16f, dpi);
        float logoSize = DarkPalette.Sf(20f, dpi);
        var logoRect = new RectangleF(padX, (_titleBar.Height - logoSize) * 0.5f, logoSize, logoSize);
        DarkPalette.PaintAppLogo(g, logoRect, dpi);

        using var titleFont = DarkPalette.CreateUiPixelFont(13f, dpi, FontStyle.Bold);
        using var brush = new SolidBrush(DarkPalette.TextPrimary);
        using var sf = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };
        g.DrawString("导出本地用量报表", titleFont, brush, new RectangleF(logoRect.Right + DarkPalette.Sf(9f, dpi), 0, _titleBar.Width - DarkPalette.Sf(84f, dpi), _titleBar.Height), sf);
    }

    private void OnTitleBarMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || !IsHandleCreated)
        {
            return;
        }

        const int WM_NCLBUTTONDOWN = 0x00A1;
        const int HTCAPTION = 2;
        ReleaseCapture();
        SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
    }

    // ==================== 交互与导出执行流 ====================

    private void SelectFormat(ExportFormat format)
    {
        if (_isExporting)
        {
            return;
        }

        _selectedFormat = format;
        _xlsxCard.IsSelected = format == ExportFormat.Xlsx;
        _csvCard.IsSelected = format == ExportFormat.Csv;

        if (_exportSucceeded)
        {
            // 若用户成功后再点选另一格式，切回可再次导出状态
            _exportSucceeded = false;
            _secondaryFooterBtn.Text = "取消";
            _primaryFooterBtn.Text = "选择保存位置并导出";
            _footerHintLabel.Text = "本地直接生成，绝不上传";
            LayoutFooter();
        }

        UpdateNoticeForSelectedFormat();
    }

    private void UpdateNoticeForSelectedFormat()
    {
        if (_selectedFormat == ExportFormat.Xlsx)
        {
            _noticeBanner.Tone = FeedbackTone.Warning;
            _noticeTitleLabel.ForeColor = DarkPalette.WarningAmber;
            _noticeTitleLabel.Text = "隐私检查提醒（Excel 多表工作簿）";
            _noticeDetailLabel.Text = _isAllTime
                ? "Excel 报表包含本机项目路径与体检信息，分享给他人前请先检查。全部时间无自然上一期对比，工作簿中上期为空基准。"
                : "Excel 报表包含本机项目路径与体检信息，分享给他人前请先检查。";
            _toolTip.SetToolTip(_noticeDetailLabel, _noticeDetailLabel.Text);
        }
        else
        {
            _noticeBanner.Tone = FeedbackTone.Info;
            _noticeTitleLabel.ForeColor = DarkPalette.Accent;
            _noticeTitleLabel.Text = "轻量每日汇总（CSV）";
            _noticeDetailLabel.Text = "仅包含每日 Token 与估算费用汇总，UTF-8 带 BOM 编码，不含本机项目路径。";
            _toolTip.SetToolTip(_noticeDetailLabel, _noticeDetailLabel.Text);
        }

        LayoutContent(_summaryCard, _formatHeading, DeviceDpi);
    }

    private void OnSecondaryFooterClicked(object? sender, EventArgs e)
    {
        if (_isExporting)
        {
            return;
        }

        if (_exportSucceeded && !string.IsNullOrWhiteSpace(ExportedFilePath))
        {
            OpenFolderAndSelectFile(ExportedFilePath);
            return;
        }

        DialogResult = DialogResult.Cancel;
        Close();
    }

    private async void OnPrimaryFooterClicked(object? sender, EventArgs e)
    {
        if (_isExporting)
        {
            return;
        }

        if (_exportSucceeded)
        {
            DialogResult = DialogResult.OK;
            Close();
            return;
        }

        await StartExportFlowAsync();
    }

    private async Task StartExportFlowAsync()
    {
        string expectedExt = _selectedFormat == ExportFormat.Xlsx ? ".xlsx" : ".csv";
        string defaultFileName = BuildSafeDefaultFileName(expectedExt);

        using var saveDlg = new SaveFileDialog
        {
            Title = _selectedFormat == ExportFormat.Xlsx ? "保存 Excel 用量报表" : "保存 CSV 每日汇总",
            Filter = _selectedFormat == ExportFormat.Xlsx
                ? "Excel 工作簿 (*.xlsx)|*.xlsx"
                : "CSV 逗号分隔文件 (*.csv)|*.csv",
            DefaultExt = expectedExt.TrimStart('.'),
            AddExtension = true,
            CheckPathExists = true,
            OverwritePrompt = false, // 禁用系统默认覆盖确认，改由 Tokra 明确拒绝覆盖已有文件
            FileName = defaultFileName
        };

        if (saveDlg.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        string targetPath = saveDlg.FileName.Trim();
        if (!targetPath.EndsWith(expectedExt, StringComparison.OrdinalIgnoreCase))
        {
            targetPath += expectedExt;
        }

        // 硬性安全防线：若目标文件已存在，明确提示并拒绝覆盖
        if (File.Exists(targetPath))
        {
            MessageBox.Show(
                this,
                $"目标文件已存在：\n{targetPath}\n\n为保护已有文件，Tokra 拒绝覆盖同名报表，请更改文件名后重试。",
                "Tokra · 拒绝覆盖同名文件",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        SetExportingState(true);
        try
        {
            // 防御性确保 Analytics 非空（UsageExport.Save 读取 snapshot.Analytics.RangeDailySeries）
            TokenSnapshot exportSnapshot = _snapshot.Analytics is null
                ? _snapshot with { Analytics = AnalyticsSummary.Empty }
                : _snapshot;

            await Task.Run(() => UsageExport.Save(targetPath, exportSnapshot, _projects, _probes, _comparison));

            if (IsDisposed)
            {
                return;
            }

            ExportedFilePath = Path.GetFullPath(targetPath);
            _exportSucceeded = true;
            ShowSuccessFeedback(ExportedFilePath);
        }
        catch (IOException ex) when (File.Exists(targetPath))
        {
            if (IsDisposed) return;
            ShowErrorFeedback("目标文件已存在，为保护已有文件已取消覆盖，请更换文件名后重试。", ex.Message);
        }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            ShowErrorFeedback("导出报表失败（未留下不完整文件），请检查目标目录写入权限后重试。", ex.Message);
        }
        finally
        {
            if (!IsDisposed)
            {
                SetExportingState(false);
            }
        }
    }

    private void SetExportingState(bool exporting)
    {
        _isExporting = exporting;
        _xlsxCard.Enabled = !exporting;
        _csvCard.Enabled = !exporting;
        _primaryFooterBtn.Enabled = !exporting;
        _secondaryFooterBtn.Enabled = !exporting;
        _closeTitleBtn.Enabled = !exporting;

        if (exporting)
        {
            _noticeBanner.Tone = FeedbackTone.Info;
            _noticeTitleLabel.ForeColor = DarkPalette.Accent;
            _noticeTitleLabel.Text = "正在后台生成本地报表...";
            _noticeDetailLabel.Text = "请稍候，正在写入结构化数据（全程在本机执行，无需等待外部服务）。";
            _footerHintLabel.Text = "正在导出...";
            LayoutContent(_summaryCard, _formatHeading, DeviceDpi);
        }
    }

    private void ShowSuccessFeedback(string fullPath)
    {
        _noticeBanner.Tone = FeedbackTone.Success;
        _noticeTitleLabel.ForeColor = DarkPalette.LiveGreen;
        _noticeTitleLabel.Text = "报表导出成功";
        _noticeDetailLabel.Text = fullPath;
        _toolTip.SetToolTip(_noticeDetailLabel, fullPath);

        _footerHintLabel.Text = "点击「打开所在文件夹」定位文件";
        _secondaryFooterBtn.Text = "打开所在文件夹";
        _primaryFooterBtn.Text = "关闭";
        LayoutFooter();
        LayoutContent(_summaryCard, _formatHeading, DeviceDpi);
    }

    private void ShowErrorFeedback(string summary, string detail)
    {
        _noticeBanner.Tone = FeedbackTone.Danger;
        _noticeTitleLabel.ForeColor = DarkPalette.DangerRed;
        _noticeTitleLabel.Text = summary;
        _noticeDetailLabel.Text = detail;
        _toolTip.SetToolTip(_noticeDetailLabel, detail);
        _footerHintLabel.Text = "导出未完成，可重试";
        LayoutContent(_summaryCard, _formatHeading, DeviceDpi);
    }

    private string BuildSafeDefaultFileName(string ext)
    {
        string scope = _toolFilter.HasValue
            ? DarkPalette.GetToolDisplayName(_toolFilter.Value).Replace(" ", string.Empty)
            : "用量";
        string datePart = _from == _to
            ? _from.ToString("yyyyMMdd")
            : $"{_from:yyyyMMdd}-{_to:yyyyMMdd}";
        string stamp = DateTime.Now.ToString("HHmmss");
        string raw = $"Tokra-{scope}-{datePart}-{stamp}{ext}";

        char[] invalid = Path.GetInvalidFileNameChars();
        var cleaned = new char[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            cleaned[i] = Array.IndexOf(invalid, raw[i]) >= 0 ? '_' : raw[i];
        }
        return new string(cleaned);
    }

    private void OpenFolderAndSelectFile(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
                return;
            }

            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法打开文件夹：{ex.Message}", "Tokra", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // ==================== 窗口生命周期 ====================

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        DarkPalette.ApplyDarkWindowFrame(Handle, roundedCorners: true, applyCaptionColors: false);
        if (_contentPanel.IsHandleCreated)
        {
            DarkPalette.ApplyDarkScrollBars(_contentPanel.Handle);
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        PositionTitleBarControls();
        LayoutFooter();
        LayoutContent(_summaryCard, _formatHeading, DeviceDpi);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(DarkPalette.BorderApp, 1f);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        int dpi = DeviceDpi;
        RebuildLabelFontsForDpi(dpi);
        _titleBar.Height = DarkPalette.S(TitleBarHeight, dpi);
        _footerBar.Height = DarkPalette.S(FooterHeight, dpi);
        PositionTitleBarControls();
        LayoutFooter();
        LayoutContent(_summaryCard, _formatHeading, dpi);
        Invalidate(true);
    }

    private void RebuildLabelFontsForDpi(int dpi)
    {
        var oldFonts = new List<Font>(_ownedFonts);
        _ownedFonts.Clear();
        _footerHintLabel.Font = TrackFont(DarkPalette.CreateUiPixelFont(10.3f, dpi));
        _formatHeading.Font = TrackFont(DarkPalette.CreateUiPixelFont(11.8f, dpi, FontStyle.Bold));
        _noticeTitleLabel.Font = TrackFont(DarkPalette.CreateUiPixelFont(10.8f, dpi, FontStyle.Bold));
        _noticeDetailLabel.Font = TrackFont(DarkPalette.CreateUiPixelFont(10.0f, dpi));
        foreach (Font f in oldFonts)
        {
            f.Dispose();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape && !_isExporting)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            DialogResult = _exportSucceeded ? DialogResult.OK : DialogResult.Cancel;
            Close();
            return;
        }

        base.OnKeyDown(e);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_isExporting)
        {
            e.Cancel = true;
            return;
        }

        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Application.RemoveMessageFilter(_wheelFilter);
            _toolTip.Dispose();
        }

        base.Dispose(disposing);

        if (disposing)
        {
            foreach (Font f in _ownedFonts)
            {
                f.Dispose();
            }
            _ownedFonts.Clear();
        }
    }

    private Font TrackFont(Font f)
    {
        _ownedFonts.Add(f);
        return f;
    }

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    // ==================== 内部自绘组件 ====================

    private enum ExportFormat { Xlsx, Csv }
    private enum FeedbackTone { Info, Warning, Success, Danger }

    private sealed class DoubleBufferedPanel : Panel
    {
        public DoubleBufferedPanel()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
    }

    private sealed class ScrollableContentPanel : Panel
    {
        public ScrollableContentPanel()
        {
            DoubleBuffered = true;
            AutoScroll = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            DarkPalette.ApplyDarkScrollBars(Handle);
        }

        public void ScrollByWheelDelta(int delta)
        {
            if (!VerticalScroll.Visible)
            {
                return;
            }

            int step = -(delta / 120) * DarkPalette.S(48, DeviceDpi);
            int current = -AutoScrollPosition.Y;
            int max = Math.Max(0, AutoScrollMinSize.Height - ClientSize.Height);
            int next = Math.Clamp(current + step, 0, max);
            AutoScrollPosition = new Point(0, next);
        }
    }

    private sealed class ExportWheelFilter(Form owner, ScrollableContentPanel scrollHost) : IMessageFilter
    {
        private const int WM_MOUSEWHEEL = 0x020A;

        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg != WM_MOUSEWHEEL || owner.IsDisposed || !owner.Visible || Form.ActiveForm != owner)
            {
                return false;
            }

            if (scrollHost.IsDisposed || !scrollHost.Visible || !scrollHost.IsHandleCreated)
            {
                return false;
            }

            Rectangle rect = scrollHost.RectangleToScreen(scrollHost.ClientRectangle);
            if (!rect.Contains(Cursor.Position))
            {
                return false;
            }

            int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
            scrollHost.ScrollByWheelDelta(delta);
            return true;
        }
    }

    private sealed class ExportSummaryCard : Control
    {
        private readonly string _rangeLabel;
        private readonly bool _isAllTime;
        private readonly DateOnly _from;
        private readonly DateOnly _to;
        private readonly ToolSource? _toolFilter;
        private readonly int _activeDays;
        private readonly int _modelCount;
        private readonly int _projectRowCount;
        private readonly int _probeCount;

        public ExportSummaryCard(
            string rangeLabel,
            bool isAllTime,
            DateOnly from,
            DateOnly to,
            ToolSource? toolFilter,
            int activeDays,
            int modelCount,
            int projectRowCount,
            int probeCount)
        {
            _rangeLabel = rangeLabel;
            _isAllTime = isAllTime;
            _from = from;
            _to = to;
            _toolFilter = toolFilter;
            _activeDays = activeDays;
            _modelCount = modelCount;
            _projectRowCount = projectRowCount;
            _probeCount = probeCount;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            using (var clear = new SolidBrush(DarkPalette.WindowBg))
            {
                g.FillRectangle(clear, ClientRectangle);
            }

            float shadowPad = DarkPalette.Current.IsLight ? DarkPalette.Sf(2f, dpi) : 0f;
            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Math.Max(2f, Height - 1f - shadowPad));
            DarkPalette.PaintBentoCard(g, rect, dpi, hovered: false);

            float padX = DarkPalette.Sf(14f, dpi);
            float topY = DarkPalette.Sf(11f, dpi);

            using var titleFont = DarkPalette.CreateUiPixelFont(11.6f, dpi, FontStyle.Bold);
            using var dateFont = DarkPalette.CreateMonoPixelFont(10.5f, dpi, FontStyle.Bold);
            using var pillFont = DarkPalette.CreateUiPixelFont(9.8f, dpi, FontStyle.Bold);
            using var statValFont = DarkPalette.CreateMonoPixelFont(13f, dpi, FontStyle.Bold);
            using var statLblFont = DarkPalette.CreateUiPixelFont(9.6f, dpi);
            using var hintFont = DarkPalette.CreateUiPixelFont(9.4f, dpi);
            using var sfL = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };

            int spanDays = Math.Max(1, _to.DayNumber - _from.DayNumber + 1);
            string dateRange = _from == _to
                ? $"{_from:yyyy-MM-dd}（1 天）"
                : $"{_from:yyyy-MM-dd} 至 {_to:yyyy-MM-dd}（{spanDays} 天）";

            // 当范围名本身已是自然日区间（如自定义日期 "2026-12-15 至 2026-12-28"）时，标题改写为「自定义区间」避免重复与截断
            string fromStr = _from.ToString("yyyy-MM-dd");
            string titleText = _isAllTime
                ? "全部时间"
                : (_rangeLabel.Contains(fromStr, StringComparison.Ordinal) || _rangeLabel.Contains('至')
                    ? "自定义区间"
                    : _rangeLabel);

            // 右上：工具筛选胶囊（先算位置，防止左侧日期范围与胶囊重叠）
            string toolName = _toolFilter.HasValue ? DarkPalette.GetToolDisplayName(_toolFilter.Value) : "全部工具";
            Color toolColor = _toolFilter.HasValue ? DarkPalette.GetToolColor(_toolFilter.Value) : DarkPalette.Accent;
            float pillTextW = g.MeasureString(toolName, pillFont, 120, StringFormat.GenericTypographic).Width;
            float dotD = DarkPalette.Sf(6f, dpi);
            float pillW = pillTextW + dotD + DarkPalette.Sf(20f, dpi);
            float pillH = DarkPalette.Sf(20f, dpi);
            var pillRect = new RectangleF(Width - padX - pillW, topY, pillW, pillH);

            // 左侧：范围名 + 自然日起止（精确裁切在工具胶囊左侧）
            float leftAvailW = Math.Max(60f, pillRect.Left - DarkPalette.Sf(10f, dpi) - padX);
            float rangeW = Math.Min(leftAvailW * 0.38f, g.MeasureString(titleText, titleFont, 140, StringFormat.GenericTypographic).Width + DarkPalette.Sf(4f, dpi));
            using (var tb = new SolidBrush(DarkPalette.TextPrimary))
            {
                g.DrawString(titleText, titleFont, tb, new RectangleF(padX, topY, rangeW, DarkPalette.Sf(20f, dpi)), sfL);
            }
            float dateX = padX + rangeW + DarkPalette.Sf(8f, dpi);
            float dateW = Math.Max(40f, pillRect.Left - DarkPalette.Sf(10f, dpi) - dateX);
            using (var db = new SolidBrush(DarkPalette.Accent))
            {
                g.DrawString(dateRange, dateFont, db, new RectangleF(dateX, topY, dateW, DarkPalette.Sf(20f, dpi)), sfL);
            }

            using (var pBg = new SolidBrush(DarkPalette.SubtleBg))
            using (var pBd = new Pen(DarkPalette.Border, 1f))
            {
                DarkPalette.FillRoundedRect(g, pBg, pillRect, pillH * 0.5f);
                DarkPalette.DrawRoundedRect(g, pBd, pillRect, pillH * 0.5f);
            }
            using (var dotB = new SolidBrush(toolColor))
            {
                g.FillEllipse(dotB, pillRect.X + DarkPalette.Sf(8f, dpi), pillRect.Y + (pillH - dotD) * 0.5f, dotD, dotD);
            }
            using (var tFg = new SolidBrush(DarkPalette.TextPrimary))
            {
                g.DrawString(toolName, pillFont, tFg, new RectangleF(pillRect.X + DarkPalette.Sf(17f, dpi), pillRect.Y, pillTextW + 4f, pillH), sfL);
            }

            // 全部时间无自然上一期同比对比说明行
            float extraTop = 0f;
            if (_isAllTime)
            {
                using var allTimeBrush = new SolidBrush(DarkPalette.TextSecondary);
                g.DrawString(
                    "全部时间（无自然上一期同比对比） · 工作簿中上期为空基准",
                    hintFont,
                    allTimeBrush,
                    new RectangleF(padX, DarkPalette.Sf(33f, dpi), Width - padX * 2f, DarkPalette.Sf(16f, dpi)),
                    sfL);
                extraTop = DarkPalette.Sf(16f, dpi);
            }

            // 分割线
            float divY = DarkPalette.Sf(38f, dpi) + extraTop;
            using (var divPen = new Pen(DarkPalette.BorderSubtle, 1f))
            {
                g.DrawLine(divPen, padX, divY, Width - padX, divY);
            }

            // 4 栏统计概览
            bool includesProbes = !_toolFilter.HasValue || _toolFilter == ToolSource.Codex;
            (string Label, string Val, Color ValColor)[] stats =
            [
                ("活跃天数", $"{_activeDays} 天", DarkPalette.TextPrimary),
                ("模型明细", $"{_modelCount} 个", DarkPalette.TextPrimary),
                ("项目趋势", $"{_projectRowCount} 条", DarkPalette.TextPrimary),
                ("体检记录", includesProbes ? $"{_probeCount} 条" : "0 条 (不含)", includesProbes ? DarkPalette.ToolCodex : DarkPalette.TextMuted)
            ];

            float colW = (Width - padX * 2f) / 4f;
            float statTop = divY + DarkPalette.Sf(8f, dpi);
            for (int i = 0; i < stats.Length; i++)
            {
                float cx = padX + i * colW;
                using var vb = new SolidBrush(stats[i].ValColor);
                using var lb = new SolidBrush(DarkPalette.TextMuted);
                g.DrawString(stats[i].Val, statValFont, vb, new RectangleF(cx, statTop, colW - 4f, DarkPalette.Sf(19f, dpi)), sfL);
                g.DrawString(stats[i].Label, statLblFont, lb, new RectangleF(cx, statTop + DarkPalette.Sf(20f, dpi), colW - 4f, DarkPalette.Sf(16f, dpi)), sfL);
            }

            // 底部一行说明（明确体检记录包含范围）
            string probeNote = includesProbes
                ? "体检记录按本地自然日筛选，仅在「全部工具」或「Codex」筛选下包含于 Excel。"
                : $"当前筛选为 {toolName}，体检记录仅在「全部工具」或「Codex」筛选下包含。";
            using (var hb = new SolidBrush(DarkPalette.TextMuted))
            {
                g.DrawString(probeNote, hintFont, hb, new RectangleF(padX, Height - DarkPalette.Sf(22f, dpi), Width - padX * 2f, DarkPalette.Sf(16f, dpi)), sfL);
            }
        }
    }

    private sealed class FormatOptionCard : Control
    {
        private readonly string _badge;
        private readonly string _title;
        private readonly string _description;
        private bool _selected;
        private bool _hovered;

        public bool IsSelected
        {
            get => _selected;
            set { if (_selected != value) { _selected = value; Invalidate(); } }
        }

        public FormatOptionCard(string badge, string title, string description)
        {
            _badge = badge;
            _title = title;
            _description = description;
            DoubleBuffered = true;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            using (var clear = new SolidBrush(DarkPalette.WindowBg))
            {
                g.FillRectangle(clear, ClientRectangle);
            }

            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            float r = DarkPalette.Sf(DarkPalette.ControlRadius + 1f, dpi);

            Color fill = _selected ? DarkPalette.PillActiveBg : _hovered && Enabled ? DarkPalette.SurfaceHover : DarkPalette.Surface;
            Color border = _selected ? DarkPalette.Accent : _hovered && Enabled ? DarkPalette.BorderHover : DarkPalette.Border;

            using (var bg = new SolidBrush(fill))
            using (var bd = new Pen(border, _selected ? 1.5f : 1f))
            {
                DarkPalette.FillRoundedRect(g, bg, rect, r);
                DarkPalette.DrawRoundedRect(g, bd, rect, r);
            }

            // 左侧单选圆环
            float radioD = DarkPalette.Sf(16f, dpi);
            float radioX = DarkPalette.Sf(14f, dpi);
            float radioY = (Height - radioD) * 0.5f;
            var radioRect = new RectangleF(radioX, radioY, radioD, radioD);
            using (var rp = new Pen(_selected ? DarkPalette.Accent : DarkPalette.BorderHover, _selected ? 2f : 1.3f))
            {
                g.DrawEllipse(rp, radioRect);
            }
            if (_selected)
            {
                float innerD = DarkPalette.Sf(8f, dpi);
                using var rb = new SolidBrush(DarkPalette.Accent);
                g.FillEllipse(rb, radioX + (radioD - innerD) * 0.5f, radioY + (radioD - innerD) * 0.5f, innerD, innerD);
            }

            float textX = radioRect.Right + DarkPalette.Sf(12f, dpi);
            using var titleFont = DarkPalette.CreateUiPixelFont(11.6f, dpi, FontStyle.Bold);
            using var badgeFont = DarkPalette.CreateMonoPixelFont(9.8f, dpi, FontStyle.Bold);
            using var descFont = DarkPalette.CreateUiPixelFont(9.9f, dpi);
            using var sf = new StringFormat(StringFormat.GenericTypographic) { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };

            float titleW = g.MeasureString(_title, titleFont, 260, sf).Width;
            using (var tb = new SolidBrush(_selected ? DarkPalette.PillActiveText : DarkPalette.TextPrimary))
            {
                g.DrawString(_title, titleFont, tb, new RectangleF(textX, DarkPalette.Sf(10f, dpi), titleW + 6f, DarkPalette.Sf(18f, dpi)), sf);
            }

            // 格式扩展名徽章
            float bx = textX + titleW + DarkPalette.Sf(8f, dpi);
            float bw = g.MeasureString(_badge, badgeFont, 80, sf).Width + DarkPalette.Sf(12f, dpi);
            float bh = DarkPalette.Sf(18f, dpi);
            var bRect = new RectangleF(bx, DarkPalette.Sf(10f, dpi), bw, bh);
            using (var bBg = new SolidBrush(_selected ? DarkPalette.WithAlpha(DarkPalette.Accent, 40) : DarkPalette.SubtleBg))
            using (var bBd = new Pen(_selected ? DarkPalette.Accent : DarkPalette.Border, 1f))
            using (var bFg = new SolidBrush(_selected ? DarkPalette.Accent : DarkPalette.TextSecondary))
            using (var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                DarkPalette.FillRoundedRect(g, bBg, bRect, DarkPalette.Sf(4.5f, dpi));
                DarkPalette.DrawRoundedRect(g, bBd, bRect, DarkPalette.Sf(4.5f, dpi));
                g.DrawString(_badge, badgeFont, bFg, bRect, sfC);
            }

            using (var db = new SolidBrush(DarkPalette.TextSecondary))
            {
                g.DrawString(_description, descFont, db, new RectangleF(textX, DarkPalette.Sf(31f, dpi), Math.Max(60f, Width - textX - DarkPalette.Sf(14f, dpi)), DarkPalette.Sf(18f, dpi)), sf);
            }
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered = false; Invalidate(); }
    }

    private sealed class FeedbackBannerPanel : Panel
    {
        private FeedbackTone _tone;

        public FeedbackTone Tone
        {
            get => _tone;
            set { if (_tone != value) { _tone = value; Invalidate(); } }
        }

        public FeedbackBannerPanel(FeedbackTone tone)
        {
            _tone = tone;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            using (var clear = new SolidBrush(DarkPalette.WindowBg))
            {
                g.FillRectangle(clear, ClientRectangle);
            }

            Color accent = _tone switch
            {
                FeedbackTone.Success => DarkPalette.LiveGreen,
                FeedbackTone.Warning => DarkPalette.WarningAmber,
                FeedbackTone.Danger => DarkPalette.DangerRed,
                _ => DarkPalette.Accent
            };

            Color fill = DarkPalette.Blend(accent, DarkPalette.Surface, DarkPalette.Current.IsLight ? 0.09f : 0.12f);
            Color border = DarkPalette.WithAlpha(accent, DarkPalette.Current.IsLight ? 125 : 120);

            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            float r = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);
            using var bg = new SolidBrush(fill);
            using var bd = new Pen(border, 1f);
            DarkPalette.FillRoundedRect(g, bg, rect, r);
            DarkPalette.DrawRoundedRect(g, bd, rect, r);
        }
    }

    private sealed class ExportActionButton : Control
    {
        private readonly bool _primary;
        private bool _hovered;
        private bool _pressed;

        public ExportActionButton(string text, bool primary)
        {
            Text = text;
            _primary = primary;
            DoubleBuffered = true;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        public int GetPreferredWidth(int dpi)
        {
            using var bmp = new Bitmap(1, 1);
            using var g = Graphics.FromImage(bmp);
            using var font = DarkPalette.CreateUiPixelFont(11f, dpi, _primary ? FontStyle.Bold : FontStyle.Regular);
            float w = g.MeasureString(Text, font, 320, StringFormat.GenericTypographic).Width;
            return (int)Math.Ceiling(w + DarkPalette.Sf(24f, dpi));
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Invalidate();
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DarkPalette.ConfigureHighQuality(g);
            int dpi = DeviceDpi;

            using (var clear = new SolidBrush(DarkPalette.HeaderBg))
            {
                g.FillRectangle(clear, ClientRectangle);
            }

            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            float r = DarkPalette.Sf(DarkPalette.ControlRadius, dpi);

            Color fill;
            Color border;
            Color fg;
            if (!Enabled)
            {
                fill = DarkPalette.SubtleBg;
                border = DarkPalette.BorderSubtle;
                fg = DarkPalette.TextMuted;
            }
            else if (_primary)
            {
                fill = _pressed
                    ? DarkPalette.Blend(Color.Black, DarkPalette.Accent, 0.18f)
                    : _hovered
                        ? DarkPalette.Blend(Color.White, DarkPalette.Accent, 0.12f)
                        : DarkPalette.Accent;
                border = DarkPalette.Accent;
                fg = DarkPalette.TextOnFill(fill);
            }
            else
            {
                fill = _pressed ? DarkPalette.SurfacePressed : _hovered ? DarkPalette.SurfaceHover : DarkPalette.SurfaceElevated;
                border = _hovered ? DarkPalette.BorderHover : DarkPalette.Border;
                fg = DarkPalette.TextPrimary;
            }

            using (var bg = new SolidBrush(fill))
            using (var bd = new Pen(border, 1f))
            {
                DarkPalette.FillRoundedRect(g, bg, rect, r);
                DarkPalette.DrawRoundedRect(g, bd, rect, r);
            }

            using var font = DarkPalette.CreateUiPixelFont(11f, dpi, _primary ? FontStyle.Bold : FontStyle.Regular);
            using var textBrush = new SolidBrush(fg);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            g.DrawString(Text, font, textBrush, rect, sf);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered = false; _pressed = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left && Enabled) { _pressed = true; Invalidate(); } }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
    }
}
