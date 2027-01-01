#nullable enable

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Tokra.Models;

namespace Tokra.Theme;

public sealed record ThemePalette(
    AppThemeSkin Skin,
    string DisplayName,
    string FullLabel,
    bool IsLight,
    Color PreviewDot,
    Color WindowBg,
    Color HeaderBg,
    Color Surface,
    Color SurfaceAlt,
    Color SurfaceElevated,
    Color SurfaceHover,
    Color SurfaceSelected,
    Color SurfacePressed,
    Color SubtleBg,
    Color SubtleHover,
    Color PillActiveBg,
    Color PillActiveText,
    Color PillActiveBorder,
    Color BorderApp,
    Color Border,
    Color BorderHover,
    Color BorderSubtle,
    Color TextPrimary,
    Color TextSecondary,
    Color TextMuted,
    Color ToolAntigravity,
    Color ToolCodex,
    Color ToolDsh,
    Color ToolClaudeCode,
    Color AccentThink,
    Color CyanAccent,
    Color CacheHigh,
    Color CacheMedium,
    Color CacheLow,
    Color Accent,
    Color LiveGreen,
    Color WarningAmber,
    Color DangerRed,
    Color TrackBg,
    Color CacheReadText,
    Color HudBg,
    float CardRadius,
    float ControlRadius,
    bool ShowAurora,
    Color AuroraPrimary,
    Color AuroraSecondary,
    Color AuroraTertiary,
    bool ShowDotGrid,
    Color DotGridColor,
    bool ShowHudCorners,
    Color HudCornerTopLeft,
    Color HudCornerBottomRight);

public static class DarkPalette
{
    // 主题 1：曜石赛博 (Obsidian Cyber — 商业级深空蓝黑，精细明度阶梯与高对比文字)
    private static readonly ThemePalette ObsidianPalette = new(
        Skin: AppThemeSkin.Obsidian,
        DisplayName: "曜石赛博",
        FullLabel: "曜石赛博 · 默认暗夜",
        IsLight: false,
        PreviewDot: Color.FromArgb(0x81, 0x8C, 0xF8),
        WindowBg: Color.FromArgb(0x07, 0x0B, 0x13),
        HeaderBg: Color.FromArgb(0x0B, 0x10, 0x1C),
        Surface: Color.FromArgb(0x0F, 0x17, 0x27),
        SurfaceAlt: Color.FromArgb(0x0C, 0x12, 0x1F),
        SurfaceElevated: Color.FromArgb(0x16, 0x21, 0x38),
        SurfaceHover: Color.FromArgb(0x18, 0x24, 0x3C),
        SurfaceSelected: Color.FromArgb(0x17, 0x2A, 0x4E),
        SurfacePressed: Color.FromArgb(0x1C, 0x33, 0x5D),
        SubtleBg: Color.FromArgb(0x12, 0x19, 0x28),
        SubtleHover: Color.FromArgb(0x1B, 0x25, 0x3A),
        PillActiveBg: Color.FromArgb(0x16, 0x29, 0x4E),
        PillActiveText: Color.FromArgb(0x6C, 0xA6, 0xFF),
        PillActiveBorder: Color.FromArgb(0x2E, 0x56, 0x9E),
        BorderApp: Color.FromArgb(0x22, 0x2D, 0x42),
        Border: Color.FromArgb(0x26, 0x33, 0x48),
        BorderHover: Color.FromArgb(0x36, 0x60, 0xAA),
        BorderSubtle: Color.FromArgb(0x16, 0x1E, 0x2E),
        TextPrimary: Color.FromArgb(0xF3, 0xF6, 0xFB),
        TextSecondary: Color.FromArgb(0xB1, 0xC1, 0xD7),
        TextMuted: Color.FromArgb(0x92, 0xA5, 0xBF),
        ToolAntigravity: Color.FromArgb(0x4F, 0x8C, 0xFF),
        ToolCodex: Color.FromArgb(0x10, 0xB9, 0x81),
        ToolDsh: Color.FromArgb(0xF5, 0x9E, 0x0B),
        ToolClaudeCode: Color.FromArgb(0xFB, 0x71, 0x85),
        AccentThink: Color.FromArgb(0xC0, 0x84, 0xFC),
        CyanAccent: Color.FromArgb(0x22, 0xD3, 0xEE),
        CacheHigh: Color.FromArgb(0x34, 0xD3, 0x99),
        CacheMedium: Color.FromArgb(0x60, 0xA5, 0xFA),
        CacheLow: Color.FromArgb(0xFB, 0xBF, 0x24),
        Accent: Color.FromArgb(0x4F, 0x8C, 0xFF),
        LiveGreen: Color.FromArgb(0x34, 0xD3, 0x99),
        WarningAmber: Color.FromArgb(0xFB, 0xBF, 0x24),
        DangerRed: Color.FromArgb(0xEF, 0x44, 0x44),
        TrackBg: Color.FromArgb(0x1C, 0x26, 0x3A),
        CacheReadText: Color.FromArgb(0x6E, 0xE7, 0xB7),
        HudBg: Color.FromArgb(0x0B, 0x11, 0x1F),
        CardRadius: 14f,
        ControlRadius: 9f,
        ShowAurora: true,
        AuroraPrimary: Color.FromArgb(36, 0x4F, 0x46, 0xE5),
        AuroraSecondary: Color.FromArgb(28, 0x06, 0xB6, 0xD4),
        AuroraTertiary: Color.FromArgb(18, 0xF5, 0x9E, 0x0B),
        ShowDotGrid: false,
        DotGridColor: Color.Transparent,
        ShowHudCorners: false,
        HudCornerTopLeft: Color.Transparent,
        HudCornerBottomRight: Color.Transparent);

    // 主题 2：极客终端 (Terminal HUD — 精炼翠绿矩阵，高锐度边界与 HUD 角标)
    private static readonly ThemePalette TerminalPalette = new(
        Skin: AppThemeSkin.Terminal,
        DisplayName: "极客终端",
        FullLabel: "极客终端 · HUD 网格",
        IsLight: false,
        PreviewDot: Color.FromArgb(0x34, 0xD3, 0x99),
        WindowBg: Color.FromArgb(0x05, 0x08, 0x0A),
        HeaderBg: Color.FromArgb(0x06, 0x0B, 0x0D),
        Surface: Color.FromArgb(0x09, 0x11, 0x14),
        SurfaceAlt: Color.FromArgb(0x07, 0x0D, 0x0F),
        SurfaceElevated: Color.FromArgb(0x0E, 0x1A, 0x1D),
        SurfaceHover: Color.FromArgb(0x10, 0x1F, 0x22),
        SurfaceSelected: Color.FromArgb(0x0C, 0x2E, 0x25),
        SurfacePressed: Color.FromArgb(0x10, 0x3B, 0x30),
        SubtleBg: Color.FromArgb(0x08, 0x16, 0x13),
        SubtleHover: Color.FromArgb(0x0E, 0x26, 0x20),
        PillActiveBg: Color.FromArgb(0x0B, 0x2F, 0x25),
        PillActiveText: Color.FromArgb(0x3E, 0xDF, 0xA6),
        PillActiveBorder: Color.FromArgb(0x19, 0x76, 0x5B),
        BorderApp: Color.FromArgb(0x19, 0x6F, 0x57),
        Border: Color.FromArgb(0x15, 0x5B, 0x47),
        BorderHover: Color.FromArgb(0x28, 0xC4, 0xDA),
        BorderSubtle: Color.FromArgb(0x11, 0x41, 0x34),
        TextPrimary: Color.FromArgb(0xE6, 0xFE, 0xF6),
        TextSecondary: Color.FromArgb(0x98, 0xE4, 0xC6),
        TextMuted: Color.FromArgb(0x79, 0xB7, 0xA2),
        ToolAntigravity: Color.FromArgb(0x4F, 0x8C, 0xFF),
        ToolCodex: Color.FromArgb(0x10, 0xB9, 0x81),
        ToolDsh: Color.FromArgb(0xF5, 0x9E, 0x0B),
        ToolClaudeCode: Color.FromArgb(0xFB, 0x71, 0x85),
        AccentThink: Color.FromArgb(0xC0, 0x84, 0xFC),
        CyanAccent: Color.FromArgb(0x22, 0xD3, 0xEE),
        CacheHigh: Color.FromArgb(0x34, 0xD3, 0x99),
        CacheMedium: Color.FromArgb(0x22, 0xD3, 0xEE),
        CacheLow: Color.FromArgb(0xFB, 0xBF, 0x24),
        Accent: Color.FromArgb(0x34, 0xD3, 0x99),
        LiveGreen: Color.FromArgb(0x10, 0xB9, 0x81),
        WarningAmber: Color.FromArgb(0xFB, 0xBF, 0x24),
        DangerRed: Color.FromArgb(0xF8, 0x71, 0x71),
        TrackBg: Color.FromArgb(0x0D, 0x28, 0x22),
        CacheReadText: Color.FromArgb(0x6E, 0xE7, 0xB7),
        HudBg: Color.FromArgb(0x06, 0x0C, 0x0C),
        CardRadius: 3f,
        ControlRadius: 4f,
        ShowAurora: true,
        AuroraPrimary: Color.FromArgb(16, 0x10, 0xB9, 0x81),
        AuroraSecondary: Color.FromArgb(14, 0x06, 0xB6, 0xD4),
        AuroraTertiary: Color.FromArgb(0, 0, 0, 0),
        ShowDotGrid: true,
        DotGridColor: Color.FromArgb(44, 0x10, 0xB9, 0x81),
        ShowHudCorners: true,
        HudCornerTopLeft: Color.FromArgb(0x34, 0xD3, 0x99),
        HudCornerBottomRight: Color.FromArgb(0x22, 0xD3, 0xEE));

    // 主题 3：晨纸 (Morning Paper — 清爽商业级浅白，立体纸面层叠与高可读对比)
    private static readonly ThemePalette PaperPalette = new(
        Skin: AppThemeSkin.Paper,
        DisplayName: "晨纸",
        FullLabel: "晨纸 · 极简浅白",
        IsLight: true,
        PreviewDot: Color.FromArgb(0x25, 0x63, 0xEB),
        WindowBg: Color.FromArgb(0xF3, 0xF5, 0xFA),
        HeaderBg: Color.FromArgb(0xFF, 0xFF, 0xFF),
        Surface: Color.FromArgb(0xFF, 0xFF, 0xFF),
        SurfaceAlt: Color.FromArgb(0xF8, 0xFA, 0xFC),
        SurfaceElevated: Color.FromArgb(0xFF, 0xFF, 0xFF),
        SurfaceHover: Color.FromArgb(0xF1, 0xF5, 0xFB),
        SurfaceSelected: Color.FromArgb(0xE8, 0xF1, 0xFF),
        SurfacePressed: Color.FromArgb(0xDA, 0xE8, 0xFE),
        SubtleBg: Color.FromArgb(0xF1, 0xF4, 0xF9),
        SubtleHover: Color.FromArgb(0xE5, 0xEB, 0xF4),
        PillActiveBg: Color.FromArgb(0xEA, 0xF2, 0xFF),
        PillActiveText: Color.FromArgb(0x1D, 0x4E, 0xD8),
        PillActiveBorder: Color.FromArgb(0x93, 0xC5, 0xFD),
        BorderApp: Color.FromArgb(0xC9, 0xD4, 0xE3),
        Border: Color.FromArgb(0xD8, 0xE0, 0xEC),
        BorderHover: Color.FromArgb(0x5B, 0x96, 0xF5),
        BorderSubtle: Color.FromArgb(0xE6, 0xEC, 0xF4),
        TextPrimary: Color.FromArgb(0x0F, 0x17, 0x2A),
        TextSecondary: Color.FromArgb(0x47, 0x55, 0x69),
        TextMuted: Color.FromArgb(0x53, 0x61, 0x76),
        ToolAntigravity: Color.FromArgb(0x3B, 0x7A, 0xF0),
        ToolCodex: Color.FromArgb(0x0D, 0x94, 0x68),
        ToolDsh: Color.FromArgb(0xC2, 0x6D, 0x0E),
        ToolClaudeCode: Color.FromArgb(0xE1, 0x1D, 0x48),
        AccentThink: Color.FromArgb(0x7C, 0x3A, 0xED),
        CyanAccent: Color.FromArgb(0x0E, 0x74, 0x90),
        CacheHigh: Color.FromArgb(0x04, 0x78, 0x57),
        CacheMedium: Color.FromArgb(0x1D, 0x4E, 0xD8),
        CacheLow: Color.FromArgb(0xB4, 0x53, 0x09),
        Accent: Color.FromArgb(0x25, 0x63, 0xEB),
        LiveGreen: Color.FromArgb(0x05, 0x96, 0x69),
        WarningAmber: Color.FromArgb(0xB4, 0x53, 0x09),
        DangerRed: Color.FromArgb(0xDC, 0x26, 0x26),
        TrackBg: Color.FromArgb(0xE6, 0xEB, 0xF3),
        CacheReadText: Color.FromArgb(0x04, 0x78, 0x57),
        HudBg: Color.FromArgb(0xFF, 0xFF, 0xFF),
        CardRadius: 14f,
        ControlRadius: 9f,
        ShowAurora: false,
        AuroraPrimary: Color.Transparent,
        AuroraSecondary: Color.Transparent,
        AuroraTertiary: Color.Transparent,
        ShowDotGrid: false,
        DotGridColor: Color.Transparent,
        ShowHudCorners: false,
        HudCornerTopLeft: Color.Transparent,
        HudCornerBottomRight: Color.Transparent);

    // 主题 4：青雾 · 松石柔暗（静谧深海灰青，清晰卡面浮起感）
    private static readonly ThemePalette SlateMistPalette = new(
        Skin: AppThemeSkin.SlateMist,
        DisplayName: "青雾",
        FullLabel: "青雾 · 松石柔暗",
        IsLight: false,
        PreviewDot: Color.FromArgb(0x38, 0xBD, 0xF8),
        WindowBg: Color.FromArgb(0x12, 0x1A, 0x21),
        HeaderBg: Color.FromArgb(0x16, 0x20, 0x28),
        Surface: Color.FromArgb(0x1C, 0x27, 0x31),
        SurfaceAlt: Color.FromArgb(0x18, 0x22, 0x2B),
        SurfaceElevated: Color.FromArgb(0x23, 0x31, 0x3E),
        SurfaceHover: Color.FromArgb(0x26, 0x35, 0x43),
        SurfaceSelected: Color.FromArgb(0x21, 0x3C, 0x50),
        SurfacePressed: Color.FromArgb(0x2A, 0x49, 0x60),
        SubtleBg: Color.FromArgb(0x1A, 0x25, 0x2F),
        SubtleHover: Color.FromArgb(0x24, 0x32, 0x40),
        PillActiveBg: Color.FromArgb(0x1E, 0x3C, 0x52),
        PillActiveText: Color.FromArgb(0x62, 0xD0, 0xFC),
        PillActiveBorder: Color.FromArgb(0x34, 0x75, 0x99),
        BorderApp: Color.FromArgb(0x33, 0x46, 0x56),
        Border: Color.FromArgb(0x2E, 0x3F, 0x4F),
        BorderHover: Color.FromArgb(0x4A, 0x6E, 0x8A),
        BorderSubtle: Color.FromArgb(0x23, 0x32, 0x40),
        TextPrimary: Color.FromArgb(0xEB, 0xF3, 0xF6),
        TextSecondary: Color.FromArgb(0xA1, 0xB6, 0xC2),
        TextMuted: Color.FromArgb(0x94, 0xAC, 0xBB),
        ToolAntigravity: Color.FromArgb(0x60, 0xA5, 0xFA),
        ToolCodex: Color.FromArgb(0x2D, 0xD4, 0xBF),
        ToolDsh: Color.FromArgb(0xFB, 0xBF, 0x24),
        ToolClaudeCode: Color.FromArgb(0xF4, 0x72, 0xB6),
        AccentThink: Color.FromArgb(0xC0, 0x84, 0xFC),
        CyanAccent: Color.FromArgb(0x38, 0xBD, 0xF8),
        CacheHigh: Color.FromArgb(0x34, 0xD3, 0x99),
        CacheMedium: Color.FromArgb(0x38, 0xBD, 0xF8),
        CacheLow: Color.FromArgb(0xFB, 0xBF, 0x24),
        Accent: Color.FromArgb(0x38, 0xBD, 0xF8),
        LiveGreen: Color.FromArgb(0x34, 0xD3, 0x99),
        WarningAmber: Color.FromArgb(0xFB, 0xBF, 0x24),
        DangerRed: Color.FromArgb(0xF8, 0x71, 0x71),
        TrackBg: Color.FromArgb(0x27, 0x36, 0x44),
        CacheReadText: Color.FromArgb(0x7D, 0xD3, 0xFC),
        HudBg: Color.FromArgb(0x18, 0x23, 0x2C),
        CardRadius: 14f,
        ControlRadius: 9f,
        ShowAurora: true,
        AuroraPrimary: Color.FromArgb(24, 0x0E, 0xA5, 0xE9),
        AuroraSecondary: Color.FromArgb(18, 0x14, 0xB8, 0xA6),
        AuroraTertiary: Color.FromArgb(0, 0, 0, 0),
        ShowDotGrid: false,
        DotGridColor: Color.Transparent,
        ShowHudCorners: false,
        HudCornerTopLeft: Color.Transparent,
        HudCornerBottomRight: Color.Transparent);

    // 主题 5：暖沙 · 燕麦暖浅（温和护眼宣纸，高辨识度暖棕层次）
    private static readonly ThemePalette WarmSandPalette = new(
        Skin: AppThemeSkin.WarmSand,
        DisplayName: "暖沙",
        FullLabel: "暖沙 · 燕麦暖浅",
        IsLight: true,
        PreviewDot: Color.FromArgb(0xC2, 0x6D, 0x1F),
        WindowBg: Color.FromArgb(0xF3, 0xEF, 0xE6),
        HeaderBg: Color.FromArgb(0xFD, 0xFB, 0xF7),
        Surface: Color.FromArgb(0xFD, 0xFB, 0xF7),
        SurfaceAlt: Color.FromArgb(0xF8, 0xF4, 0xEC),
        SurfaceElevated: Color.FromArgb(0xFF, 0xFF, 0xFF),
        SurfaceHover: Color.FromArgb(0xEF, 0xE8, 0xDC),
        SurfaceSelected: Color.FromArgb(0xF2, 0xE4, 0xCE),
        SurfacePressed: Color.FromArgb(0xE8, 0xD5, 0xB8),
        SubtleBg: Color.FromArgb(0xF1, 0xEB, 0xDF),
        SubtleHover: Color.FromArgb(0xE8, 0xDF, 0xCF),
        PillActiveBg: Color.FromArgb(0xF4, 0xE4, 0xCC),
        PillActiveText: Color.FromArgb(0x9E, 0x4E, 0x0E),
        PillActiveBorder: Color.FromArgb(0xD6, 0x9E, 0x63),
        BorderApp: Color.FromArgb(0xD8, 0xCD, 0xBA),
        Border: Color.FromArgb(0xE2, 0xD9, 0xC8),
        BorderHover: Color.FromArgb(0xC8, 0x97, 0x66),
        BorderSubtle: Color.FromArgb(0xEC, 0xE5, 0xD7),
        TextPrimary: Color.FromArgb(0x24, 0x1F, 0x1A),
        TextSecondary: Color.FromArgb(0x5E, 0x54, 0x49),
        TextMuted: Color.FromArgb(0x69, 0x5E, 0x51),
        ToolAntigravity: Color.FromArgb(0x4F, 0x63, 0xD8),
        ToolCodex: Color.FromArgb(0x0F, 0x8A, 0x7B),
        ToolDsh: Color.FromArgb(0xC2, 0x6D, 0x1F),
        ToolClaudeCode: Color.FromArgb(0xC9, 0x4A, 0x4A),
        AccentThink: Color.FromArgb(0x93, 0x33, 0xEA),
        CyanAccent: Color.FromArgb(0x0F, 0x8A, 0x7B),
        CacheHigh: Color.FromArgb(0x15, 0x80, 0x3D),
        CacheMedium: Color.FromArgb(0x25, 0x63, 0xEB),
        CacheLow: Color.FromArgb(0xB4, 0x53, 0x09),
        Accent: Color.FromArgb(0xC2, 0x6D, 0x1F),
        LiveGreen: Color.FromArgb(0x15, 0x80, 0x3D),
        WarningAmber: Color.FromArgb(0xB4, 0x53, 0x09),
        DangerRed: Color.FromArgb(0xB9, 0x1C, 0x1C),
        TrackBg: Color.FromArgb(0xE6, 0xDE, 0xD0),
        CacheReadText: Color.FromArgb(0x16, 0x65, 0x34),
        HudBg: Color.FromArgb(0xFD, 0xFB, 0xF7),
        CardRadius: 14f,
        ControlRadius: 9f,
        ShowAurora: false,
        AuroraPrimary: Color.Transparent,
        AuroraSecondary: Color.Transparent,
        AuroraTertiary: Color.Transparent,
        ShowDotGrid: false,
        DotGridColor: Color.Transparent,
        ShowHudCorners: false,
        HudCornerTopLeft: Color.Transparent,
        HudCornerBottomRight: Color.Transparent);

    // 展示顺序：原型三套主打主题在前，完整保留的青雾/暖沙在后
    public static IReadOnlyList<ThemePalette> AllThemes { get; } =
    [
        ObsidianPalette,
        TerminalPalette,
        PaperPalette,
        SlateMistPalette,
        WarmSandPalette
    ];

    private static ThemePalette _current = ObsidianPalette;

    public static AppThemeSkin CurrentSkin => _current.Skin;
    public static ThemePalette Current => _current;

    public static void ApplySkin(AppThemeSkin skin)
    {
        _current = GetPalette(skin);
    }

    public static ThemePalette GetPalette(AppThemeSkin skin) => skin switch
    {
        AppThemeSkin.Terminal => TerminalPalette,
        AppThemeSkin.Paper => PaperPalette,
        AppThemeSkin.SlateMist => SlateMistPalette,
        AppThemeSkin.WarmSand => WarmSandPalette,
        _ => ObsidianPalette
    };

    // 动态代理属性：所有 UI 组件统一读取当前皮肤令牌
    public static Color WindowBg => _current.WindowBg;
    public static Color HeaderBg => _current.HeaderBg;
    public static Color Surface => _current.Surface;
    public static Color SurfaceAlt => _current.SurfaceAlt;
    public static Color SurfaceElevated => _current.SurfaceElevated;
    public static Color SurfaceHover => _current.SurfaceHover;
    public static Color SurfaceSelected => _current.SurfaceSelected;
    public static Color SurfacePressed => _current.SurfacePressed;
    public static Color SubtleBg => _current.SubtleBg;
    public static Color SubtleHover => _current.SubtleHover;
    public static Color PillActiveBg => _current.PillActiveBg;
    public static Color PillActiveText => _current.PillActiveText;
    public static Color PillActiveBorder => _current.PillActiveBorder;

    public static Color BorderApp => _current.BorderApp;
    public static Color Border => _current.Border;
    public static Color BorderHover => _current.BorderHover;
    public static Color BorderSubtle => _current.BorderSubtle;

    public static Color TextPrimary => _current.TextPrimary;
    public static Color TextSecondary => _current.TextSecondary;
    public static Color TextMuted => _current.TextMuted;

    public static Color ToolAntigravity => _current.ToolAntigravity;
    public static Color ToolCodex => _current.ToolCodex;
    public static Color ToolDsh => _current.ToolDsh;
    public static Color ToolClaudeCode => _current.ToolClaudeCode;
    public static Color AccentThink => _current.AccentThink;
    public static Color CyanAccent => _current.CyanAccent;

    public static Color CacheHigh => _current.CacheHigh;
    public static Color CacheMedium => _current.CacheMedium;
    public static Color CacheLow => _current.CacheLow;

    public static Color Accent => _current.Accent;

    private static double Luminance(Color c)
    {
        static double Linear(double channel) => channel <= .04045
            ? channel / 12.92 : Math.Pow((channel + .055) / 1.055, 2.4);
        return .2126 * Linear(c.R / 255d) + .7152 * Linear(c.G / 255d) + .0722 * Linear(c.B / 255d);
    }

    // 先混合成不透明的标签底色，避免 GDI+ 的透明混色模式改变最终底色和文字对比度。
    internal static Color BadgeFill(Color accent, Color? background = null, bool emphasized = false) =>
        Blend(accent, background ?? Surface, emphasized ? .21f : (Current.IsLight ? .09f : .14f));

    // 保持强调色的色相。只在文字和实际底色对比不足时，向高对比度前景色靠近。
    internal static Color ReadableText(Color foreground, Color background)
    {
        double bg = Luminance(background) + .05;
        bool Clear(Color c)
        {
            double fg = Luminance(c) + .05;
            return Math.Max(fg, bg) >= 4.5 * Math.Min(fg, bg);
        }

        if (Clear(foreground)) return foreground;
        var target = TextOnFill(background);
        for (int i = 1; i < 10; i++)
        {
            var adjusted = Blend(target, foreground, i * .1f);
            if (Clear(adjusted)) return adjusted;
        }
        return target;
    }

    // 按实际填充色选择文字颜色，悬停、按下也使用相同的对比度规则。
    public static Color TextOnFill(Color fill)
    {
        var ink = Color.FromArgb(6, 16, 20);
        double l = Luminance(fill);
        if ((l + .05) / (Luminance(ink) + .05) >= 4.5) return ink;
        return 1.05 / (l + .05) >= 4.5 ? Color.White : Color.Black;
    }
    public static Color LiveGreen => _current.LiveGreen;
    public static Color WarningAmber => _current.WarningAmber;
    public static Color DangerRed => _current.DangerRed;
    public static Color TrackBg => _current.TrackBg;
    public static Color CacheReadText => _current.CacheReadText;
    public static Color HudBg => _current.HudBg;

    // 壳层导航与弹出浮层派生令牌（纯新增，跟随当前 5 套主题自适应明暗层次）
    public static Color SidebarBg => _current.Skin switch
    {
        AppThemeSkin.Obsidian => Color.FromArgb(0x09, 0x0E, 0x19),
        AppThemeSkin.Terminal => Color.FromArgb(0x05, 0x0A, 0x0C),
        AppThemeSkin.Paper => Color.FromArgb(0xFB, 0xFC, 0xFE),
        AppThemeSkin.SlateMist => Color.FromArgb(0x14, 0x1E, 0x26),
        AppThemeSkin.WarmSand => Color.FromArgb(0xFA, 0xF7, 0xF0),
        _ => _current.HeaderBg
    };

    public static Color SidebarHoverBg => _current.IsLight
        ? Blend(Accent, SidebarBg, 0.06f)
        : SubtleHover;

    public static Color SidebarActiveBg => _current.IsLight
        ? PillActiveBg
        : Blend(Accent, SidebarBg, 0.16f);

    public static Color PopupSurfaceBg => _current.IsLight
        ? SurfaceElevated
        : Blend(SurfaceElevated, Surface, 0.45f);

    public static Color PopupBorderColor => _current.IsLight
        ? BorderApp
        : Blend(BorderHover, Border, 0.35f);

    public static float CardRadius => _current.CardRadius;
    public static float ControlRadius => _current.ControlRadius;

    public const string UiFontFamily = "Microsoft YaHei UI";
    private static readonly Lazy<string> MonoFontFamilyLazy = new(ResolveMonoFontFamily);

    public static string MonoFontFamily => MonoFontFamilyLazy.Value;

    public static int S(float px, int dpi)
    {
        float scale = (dpi <= 0 ? 96f : dpi) / 96f;
        return (int)Math.Round(px * scale);
    }

    public static float Sf(float px, int dpi)
    {
        float scale = (dpi <= 0 ? 96f : dpi) / 96f;
        return px * scale;
    }

    public static Font CreateUiPixelFont(float logicalPx, int dpi, FontStyle style = FontStyle.Regular)
    {
        return new Font(UiFontFamily, Math.Max(8f, Sf(logicalPx, dpi)), style, GraphicsUnit.Pixel);
    }

    public static Font CreateMonoPixelFont(float logicalPx, int dpi, FontStyle style = FontStyle.Regular)
    {
        return new Font(MonoFontFamily, Math.Max(8f, Sf(logicalPx, dpi)), style, GraphicsUnit.Pixel);
    }

    public static Font CreateControlFont(float pointSize, FontStyle style = FontStyle.Regular, bool mono = false)
    {
        return new Font(mono ? MonoFontFamily : UiFontFamily, pointSize, style, GraphicsUnit.Point);
    }

    public static Color WithAlpha(Color color, int alpha)
    {
        return Color.FromArgb(Math.Clamp(alpha, 0, 255), color.R, color.G, color.B);
    }

    public static Color Blend(Color foreground, Color background, float ratio)
    {
        float t = Math.Clamp(ratio, 0f, 1f);
        int r = (int)Math.Round(background.R + (foreground.R - background.R) * t);
        int g = (int)Math.Round(background.G + (foreground.G - background.G) * t);
        int b = (int)Math.Round(background.B + (foreground.B - background.B) * t);
        return Color.FromArgb(255, r, g, b);
    }

    public static Color GetToolColor(ToolSource tool) => tool switch
    {
        ToolSource.Antigravity => ToolAntigravity,
        ToolSource.Codex => ToolCodex,
        ToolSource.Dsh => ToolDsh,
        ToolSource.ClaudeCode => ToolClaudeCode,
        _ => Accent
    };

    public static string GetToolShortCode(ToolSource tool) => tool switch
    {
        ToolSource.Antigravity => "AGY",
        ToolSource.Codex => "CDX",
        ToolSource.Dsh => "DSH",
        ToolSource.ClaudeCode => "CLD",
        _ => "OTH"
    };

    public static string GetToolDisplayName(ToolSource tool) => tool switch
    {
        ToolSource.Antigravity => "Antigravity",
        ToolSource.Codex => "Codex",
        ToolSource.Dsh => "dsh",
        ToolSource.ClaudeCode => "Claude Code",
        _ => tool.ToString()
    };

    public static Color GetCacheRateColor(double hitRate, bool hasInput = true)
    {
        if (!hasInput)
        {
            return TextMuted;
        }

        if (hitRate >= 0.80)
        {
            return CacheHigh;
        }

        if (hitRate >= 0.50)
        {
            return CacheMedium;
        }

        return CacheLow;
    }

    public static void ConfigureHighQuality(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
    }

    public static GraphicsPath CreateRoundedRect(Rectangle bounds, float radius)
    {
        return CreateRoundedRect(new RectangleF(bounds.X, bounds.Y, bounds.Width, bounds.Height), radius);
    }

    public static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
        if (bounds.Width <= 0f || bounds.Height <= 0f)
        {
            return path;
        }

        float maxRadius = Math.Min(bounds.Width, bounds.Height) / 2f;
        float r = Math.Clamp(radius, 0f, maxRadius);
        if (r <= 0.1f)
        {
            path.AddRectangle(bounds);
            return path;
        }

        float d = r * 2f;
        path.AddArc(bounds.X, bounds.Y, d, d, 180f, 90f);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270f, 90f);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0f, 90f);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90f, 90f);
        path.CloseFigure();
        return path;
    }

    public static void FillRoundedRect(Graphics g, Brush brush, RectangleF bounds, float radius)
    {
        using var path = CreateRoundedRect(bounds, radius);
        g.FillPath(brush, path);
    }

    public static void DrawRoundedRect(Graphics g, Pen pen, RectangleF bounds, float radius)
    {
        using var path = CreateRoundedRect(bounds, radius);
        g.DrawPath(pen, path);
    }

    /// <summary>
    /// 统一绘制应用画布底色、极光环境光斑（Obsidian/Terminal/SlateMist）以及极客终端 22px 点阵网格。
    /// </summary>
    public static void PaintAppBackground(Graphics g, Rectangle bounds, int dpi)
    {
        using (var baseBrush = new SolidBrush(WindowBg))
        {
            g.FillRectangle(baseBrush, bounds);
        }

        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        ThemePalette theme = _current;

        if (theme.ShowAurora)
        {
            GraphicsState state = g.Save();
            g.SetClip(bounds);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            if (theme.AuroraPrimary.A > 0)
            {
                float r1 = Sf(420f, dpi);
                DrawRadialGlow(g, new RectangleF(bounds.X - r1 * 0.25f, bounds.Y - r1 * 0.45f, r1 * 1.45f, r1 * 1.25f), theme.AuroraPrimary);
            }

            if (theme.AuroraSecondary.A > 0)
            {
                float r2 = Sf(360f, dpi);
                DrawRadialGlow(g, new RectangleF(bounds.Right - r2 * 1.05f, bounds.Y - r2 * 0.15f, r2 * 1.3f, r2 * 1.15f), theme.AuroraSecondary);
            }

            if (theme.AuroraTertiary.A > 0)
            {
                float r3 = Sf(340f, dpi);
                DrawRadialGlow(g, new RectangleF(bounds.X + bounds.Width * 0.26f, bounds.Bottom - r3 * 0.72f, r3 * 1.35f, r3 * 1.05f), theme.AuroraTertiary);
            }

            g.Restore(state);
        }

        if (theme.ShowDotGrid && theme.DotGridColor.A > 0)
        {
            int step = Math.Max(14, S(22f, dpi));
            using var tile = new Bitmap(step, step, PixelFormat.Format32bppArgb);
            using (var tg = Graphics.FromImage(tile))
            {
                tg.Clear(Color.Transparent);
                tg.SmoothingMode = SmoothingMode.AntiAlias;
                float dotSize = Math.Max(1.3f, Sf(1.6f, dpi));
                using var dotBrush = new SolidBrush(theme.DotGridColor);
                tg.FillEllipse(dotBrush, step * 0.5f - dotSize * 0.5f, step * 0.5f - dotSize * 0.5f, dotSize, dotSize);
            }

            using var tex = new TextureBrush(tile, WrapMode.Tile);
            g.FillRectangle(tex, bounds);
        }
    }

    private static void DrawRadialGlow(Graphics g, RectangleF ellipseBounds, Color centerColor)
    {
        if (ellipseBounds.Width <= 1f || ellipseBounds.Height <= 1f)
        {
            return;
        }

        using var path = new GraphicsPath();
        path.AddEllipse(ellipseBounds);
        using var pgb = new PathGradientBrush(path)
        {
            CenterColor = centerColor,
            SurroundColors = [Color.FromArgb(0, centerColor.R, centerColor.G, centerColor.B)],
            FocusScales = new PointF(0.18f, 0.18f)
        };
        g.FillPath(pgb, path);
    }

    /// <summary>
    /// 统一绘制 Bento 卡片容器表面：跟随当前皮肤圆角、描边、浅色轻阴影、暗色顶部微高光与极客终端四角角标。
    /// </summary>
    public static void PaintBentoCard(Graphics g, RectangleF rect, int dpi, bool hovered = false, Color? customBg = null)
    {
        if (rect.Width <= 1f || rect.Height <= 1f)
        {
            return;
        }

        ConfigureHighQuality(g);
        ThemePalette theme = _current;
        float radius = Sf(theme.CardRadius, dpi);

        // 浅色主题绘制细腻双层底部投影增加纸面层叠立体感
        if (theme.IsLight)
        {
            var shadowOuter = new RectangleF(rect.X - Sf(0.5f, dpi), rect.Y + Sf(3f, dpi), rect.Width + Sf(1f, dpi), rect.Height);
            using (var outerBrush = new SolidBrush(Color.FromArgb(hovered ? 10 : 6, 15, 23, 42)))
            {
                FillRoundedRect(g, outerBrush, shadowOuter, radius + Sf(0.8f, dpi));
            }

            var shadowInner = new RectangleF(rect.X, rect.Y + Sf(1.4f, dpi), rect.Width, rect.Height);
            using var shadowBrush = new SolidBrush(Color.FromArgb(hovered ? 15 : 9, 15, 23, 42));
            FillRoundedRect(g, shadowBrush, shadowInner, radius);
        }

        Color fill = customBg ?? (hovered ? theme.SurfaceElevated : theme.Surface);
        Color border = hovered ? theme.BorderHover : theme.Border;

        using (var bgBrush = new SolidBrush(fill))
        {
            FillRoundedRect(g, bgBrush, rect, radius);
        }

        // 暗色主题顶部 1px 渐变玻璃微高光线（两端渐隐、中段柔和提亮）
        if (!theme.IsLight && !theme.ShowHudCorners && rect.Width > 12f)
        {
            using var clip = CreateRoundedRect(rect, radius);
            GraphicsState st = g.Save();
            g.SetClip(clip);
            float hx1 = rect.X + Math.Max(4f, radius * 0.45f);
            float hx2 = rect.Right - Math.Max(4f, radius * 0.45f);
            if (hx2 > hx1 + 4f)
            {
                int peakAlpha = hovered ? 36 : 22;
                using var grad = new LinearGradientBrush(
                    new PointF(hx1, rect.Y + 1f),
                    new PointF(hx2, rect.Y + 1f),
                    Color.FromArgb(0, 255, 255, 255),
                    Color.FromArgb(0, 255, 255, 255));
                grad.InterpolationColors = new ColorBlend
                {
                    Colors =
                    [
                        Color.FromArgb(0, 255, 255, 255),
                        Color.FromArgb(peakAlpha, 255, 255, 255),
                        Color.FromArgb(peakAlpha, 255, 255, 255),
                        Color.FromArgb(0, 255, 255, 255)
                    ],
                    Positions = [0f, 0.25f, 0.75f, 1f]
                };
                using var topHighlight = new Pen(grad, 1f);
                g.DrawLine(topHighlight, hx1, rect.Y + 1f, hx2, rect.Y + 1f);
            }
            g.Restore(st);
        }

        using (var borderPen = new Pen(border, 1f))
        {
            DrawRoundedRect(g, borderPen, rect, radius);
        }

        if (theme.ShowHudCorners)
        {
            PaintHudCorners(g, rect, dpi);
        }
    }

    /// <summary>
    /// 统一绘制商业级弹出浮层表面（下拉菜单 / 日期范围弹层）：跟随深浅皮肤、顶部微高光与极客终端角标。
    /// </summary>
    public static void PaintPopupSurface(Graphics g, RectangleF rect, int dpi, bool drawBorder = true)
    {
        if (rect.Width <= 1f || rect.Height <= 1f)
        {
            return;
        }

        ConfigureHighQuality(g);
        ThemePalette theme = _current;
        float radius = theme.ShowHudCorners ? Sf(3f, dpi) : Sf(11f, dpi);

        using (var bgBrush = new SolidBrush(PopupSurfaceBg))
        {
            FillRoundedRect(g, bgBrush, rect, radius);
        }

        if (!theme.IsLight && !theme.ShowHudCorners && rect.Width > 12f)
        {
            using var clip = CreateRoundedRect(rect, radius);
            GraphicsState st = g.Save();
            g.SetClip(clip);
            using var topPen = new Pen(Color.FromArgb(26, 255, 255, 255), 1f);
            g.DrawLine(topPen, rect.X + radius * 0.5f, rect.Y + 1f, rect.Right - radius * 0.5f, rect.Y + 1f);
            g.Restore(st);
        }

        if (drawBorder)
        {
            using var bdPen = new Pen(PopupBorderColor, 1f);
            DrawRoundedRect(g, bdPen, rect, radius);
        }

        if (theme.ShowHudCorners)
        {
            PaintHudCorners(g, rect, dpi);
        }
    }

    /// <summary>
    /// 获取当前主题对应的现代悬浮卡（Tooltip）调色板，保证全局 ThemedToolTip 与图表悬浮卡视觉完全统一。
    /// </summary>
    public static (Color BgTop, Color BgBottom, Color Border, Color TopHighlight, Color TitleAccent, Color TextPrimary, Color TextSecondary, Color TextMuted, Color Divider, float Radius, bool ShowMiniHudCorners) GetTooltipPalette()
    {
        return _current.Skin switch
        {
            AppThemeSkin.Terminal => (
                BgTop: Color.FromArgb(248, 0x07, 0x11, 0x0E),
                BgBottom: Color.FromArgb(250, 0x04, 0x09, 0x08),
                Border: Color.FromArgb(148, 0x10, 0xB9, 0x81),
                TopHighlight: Color.FromArgb(30, 0x34, 0xD3, 0x99),
                TitleAccent: Color.FromArgb(0x34, 0xD3, 0x99),
                TextPrimary: Color.FromArgb(0xEC, 0xFD, 0xF5),
                TextSecondary: Color.FromArgb(0x9C, 0xC5, 0xB8),
                TextMuted: Color.FromArgb(0x6E, 0x9B, 0x8E),
                Divider: Color.FromArgb(46, 0x10, 0xB9, 0x81),
                Radius: 3f,
                ShowMiniHudCorners: true),

            AppThemeSkin.Paper => (
                BgTop: Color.FromArgb(245, 0x13, 0x1C, 0x31),
                BgBottom: Color.FromArgb(249, 0x0B, 0x11, 0x20),
                Border: Color.FromArgb(52, 0xFF, 0xFF, 0xFF),
                TopHighlight: Color.FromArgb(38, 0xFF, 0xFF, 0xFF),
                TitleAccent: Color.FromArgb(0x7D, 0xD3, 0xFC),
                TextPrimary: Color.FromArgb(0xF8, 0xFA, 0xFC),
                TextSecondary: Color.FromArgb(0xA8, 0xB8, 0xCE),
                TextMuted: Color.FromArgb(0x7B, 0x8E, 0xA8),
                Divider: Color.FromArgb(34, 0xFF, 0xFF, 0xFF),
                Radius: 10f,
                ShowMiniHudCorners: false),

            AppThemeSkin.SlateMist => (
                BgTop: Color.FromArgb(247, 0x18, 0x23, 0x30),
                BgBottom: Color.FromArgb(250, 0x11, 0x19, 0x23),
                Border: Color.FromArgb(105, 0x76, 0xA9, 0xCC),
                TopHighlight: Color.FromArgb(32, 0xE2, 0xF1, 0xFF),
                TitleAccent: Color.FromArgb(0x88, 0xC6, 0xF0),
                TextPrimary: Color.FromArgb(0xF1, 0xF6, 0xFB),
                TextSecondary: Color.FromArgb(0x9E, 0xB3, 0xC6),
                TextMuted: Color.FromArgb(0x74, 0x8B, 0xA1),
                Divider: Color.FromArgb(36, 0x94, 0xB8, 0xD6),
                Radius: 10f,
                ShowMiniHudCorners: false),

            AppThemeSkin.WarmSand => (
                BgTop: Color.FromArgb(247, 0x2B, 0x22, 0x1B),
                BgBottom: Color.FromArgb(250, 0x1F, 0x18, 0x13),
                Border: Color.FromArgb(118, 0xD9, 0xA0, 0x66),
                TopHighlight: Color.FromArgb(30, 0xFF, 0xEC, 0xD1),
                TitleAccent: Color.FromArgb(0xF5, 0xB9, 0x71),
                TextPrimary: Color.FromArgb(0xFC, 0xF6, 0xEE),
                TextSecondary: Color.FromArgb(0xC9, 0xB9, 0xA6),
                TextMuted: Color.FromArgb(0x9B, 0x8B, 0x7A),
                Divider: Color.FromArgb(40, 0xE5, 0xB8, 0x87),
                Radius: 10f,
                ShowMiniHudCorners: false),

            _ => ( // Obsidian
                BgTop: Color.FromArgb(245, 0x0F, 0x18, 0x2E),
                BgBottom: Color.FromArgb(249, 0x09, 0x0E, 0x1C),
                Border: Color.FromArgb(92, 0x60, 0xA5, 0xFA),
                TopHighlight: Color.FromArgb(36, 0xFF, 0xFF, 0xFF),
                TitleAccent: Color.FromArgb(0x7D, 0xD3, 0xFC),
                TextPrimary: Color.FromArgb(0xF8, 0xFA, 0xFC),
                TextSecondary: Color.FromArgb(0x9E, 0xAE, 0xC5),
                TextMuted: Color.FromArgb(0x74, 0x86, 0xA3),
                Divider: Color.FromArgb(34, 0x94, 0xA3, 0xB8),
                Radius: 10f,
                ShowMiniHudCorners: false)
        };
    }

    /// <summary>
    /// 统一绘制现代悬浮卡（Tooltip）背景表面：多层柔和阴影 + 微妙玻璃渐变 + 顶部 1px 高光边 + 极客终端迷你 HUD 角标。
    /// </summary>
    public static void PaintTooltipSurface(Graphics g, RectangleF cardRect, int dpi, bool drawSoftShadow = true)
    {
        if (cardRect.Width <= 2f || cardRect.Height <= 2f)
        {
            return;
        }

        ConfigureHighQuality(g);
        var pal = GetTooltipPalette();
        float radius = Sf(pal.Radius, dpi);

        if (drawSoftShadow)
        {
            // 7 层超平滑递增衰减柔化投影，彻底避免浅色背景上出现外缘矩形轮廓
            (float Spread, float OffsetY, int Alpha)[] layers =
            [
                (Sf(10.5f, dpi), Sf(5.2f, dpi), 3),
                (Sf(8.5f, dpi), Sf(4.4f, dpi), 5),
                (Sf(6.6f, dpi), Sf(3.6f, dpi), 8),
                (Sf(4.8f, dpi), Sf(2.8f, dpi), 12),
                (Sf(3.2f, dpi), Sf(2.0f, dpi), 18),
                (Sf(1.9f, dpi), Sf(1.3f, dpi), 25),
                (Sf(0.9f, dpi), Sf(0.7f, dpi), 34)
            ];

            foreach (var (spread, offsetY, alpha) in layers)
            {
                var sRect = new RectangleF(
                    cardRect.X - spread,
                    cardRect.Y - spread * 0.35f + offsetY,
                    cardRect.Width + spread * 2f,
                    cardRect.Height + spread * 1.35f);
                using var sb = new SolidBrush(Color.FromArgb(alpha, 0x02, 0x06, 0x17));
                FillRoundedRect(g, sb, sRect, radius + spread * 0.6f);
            }
        }

        // 平滑纯净玻璃底（避免窄色差 LinearGradientBrush 在 GDI+ 下产生中段水平色阶断层）
        using (var bgBrush = new SolidBrush(pal.BgTop))
        {
            FillRoundedRect(g, bgBrush, cardRect, radius);
        }

        // 顶部 1px 细腻玻璃高光线
        using (var clip = CreateRoundedRect(cardRect, radius))
        {
            GraphicsState st = g.Save();
            g.SetClip(clip);
            using var topPen = new Pen(pal.TopHighlight, 1f);
            float insetX = pal.ShowMiniHudCorners ? Sf(5f, dpi) : radius * 0.65f;
            g.DrawLine(topPen, cardRect.Left + insetX, cardRect.Top + 1f, cardRect.Right - insetX, cardRect.Top + 1f);
            g.Restore(st);
        }

        using (var borderPen = new Pen(pal.Border, 1f))
        {
            DrawRoundedRect(g, borderPen, cardRect, radius);
        }

        if (pal.ShowMiniHudCorners)
        {
            float arm = Sf(6f, dpi);
            float stroke = Math.Max(1.4f, Sf(1.5f, dpi));
            float inset = stroke * 0.45f;
            float l = cardRect.Left + inset;
            float t = cardRect.Top + inset;
            float r = cardRect.Right - inset;
            float b = cardRect.Bottom - inset;

            using var tlPen = new Pen(_current.HudCornerTopLeft, stroke)
            {
                StartCap = LineCap.Flat,
                EndCap = LineCap.Flat,
                LineJoin = LineJoin.Miter
            };
            g.DrawLines(tlPen, [new PointF(l, t + arm), new PointF(l, t), new PointF(l + arm, t)]);

            using var brPen = new Pen(_current.HudCornerBottomRight, stroke)
            {
                StartCap = LineCap.Flat,
                EndCap = LineCap.Flat,
                LineJoin = LineJoin.Miter
            };
            g.DrawLines(brPen, [new PointF(r - arm, b), new PointF(r, b), new PointF(r, b - arm)]);
        }
    }

    /// <summary>
    /// 绘制极客终端主题专属的左上翠绿 + 右下霓虹青双色 L 型 HUD 角标。
    /// </summary>
    public static void PaintHudCorners(Graphics g, RectangleF rect, int dpi)
    {
        ThemePalette theme = _current;
        if (!theme.ShowHudCorners)
        {
            return;
        }

        float arm = Sf(8.5f, dpi);
        float stroke = Math.Max(1.6f, Sf(1.8f, dpi));
        float inset = stroke * 0.55f;
        float l = rect.Left + inset;
        float t = rect.Top + inset;
        float r = rect.Right - inset;
        float b = rect.Bottom - inset;

        using var tlPen = new Pen(theme.HudCornerTopLeft, stroke)
        {
            StartCap = LineCap.Flat,
            EndCap = LineCap.Flat,
            LineJoin = LineJoin.Miter
        };
        g.DrawLines(tlPen, [new PointF(l, t + arm), new PointF(l, t), new PointF(l + arm, t)]);

        using var brPen = new Pen(theme.HudCornerBottomRight, stroke)
        {
            StartCap = LineCap.Flat,
            EndCap = LineCap.Flat,
            LineJoin = LineJoin.Miter
        };
        g.DrawLines(brPen, [new PointF(r - arm, b), new PointF(r, b), new PointF(r, b - arm)]);
    }

    /// <summary>
    /// 绘制顶栏左侧应用图标：优先使用内嵌的高清透明 PNG，缺失时降级为矢量兜底绘制。
    /// </summary>
    public static void PaintAppLogo(Graphics g, RectangleF rect, int dpi)
    {
        if (Tokra.UI.AppIconFactory.TryPaintAppLogo(g, rect))
        {
            return;
        }

        ConfigureHighQuality(g);
        float outerR = Sf(9f, dpi);

        using (var grad = new LinearGradientBrush(rect, Color.FromArgb(0x3B, 0x82, 0xF6), Color.FromArgb(0x34, 0xD3, 0x99), 45f))
        {
            FillRoundedRect(g, grad, rect, outerR);
        }

        float inset = Math.Max(1.4f, Sf(1.6f, dpi));
        var inner = RectangleF.Inflate(rect, -inset, -inset);
        float innerR = Math.Max(2f, outerR - inset * 0.8f);
        using (var innerBg = new SolidBrush(Color.FromArgb(0x0B, 0x11, 0x20)))
        {
            FillRoundedRect(g, innerBg, inner, innerR);
        }

        float cx = inner.X + inner.Width * 0.5f;
        float cy = inner.Y + inner.Height * 0.5f;
        float rx = inner.Width * 0.30f;
        float ry = inner.Height * 0.14f;

        using var stroke = new Pen(Color.FromArgb(0x67, 0xE8, 0xF9), Math.Max(1.3f, Sf(1.5f, dpi)))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };

        // 上菱形
        float topY = cy - ry * 1.45f;
        PointF[] diamond =
        [
            new(cx, topY - ry),
            new(cx + rx, topY),
            new(cx, topY + ry),
            new(cx - rx, topY)
        ];
        g.DrawPolygon(stroke, diamond);

        // 中层 V 折线
        float midY = cy + ry * 0.15f;
        g.DrawLines(stroke, [new PointF(cx - rx, midY - ry * 0.2f), new PointF(cx, midY + ry * 0.85f), new PointF(cx + rx, midY - ry * 0.2f)]);

        // 底层 V 折线
        float botY = cy + ry * 1.45f;
        g.DrawLines(stroke, [new PointF(cx - rx, botY - ry * 0.2f), new PointF(cx, botY + ry * 0.85f), new PointF(cx + rx, botY - ry * 0.2f)]);
    }

    public static void EnableDoubleBuffering(Control control)
    {
        PropertyInfo? prop = typeof(Control).GetProperty(
            "DoubleBuffered",
            BindingFlags.Instance | BindingFlags.NonPublic);
        prop?.SetValue(control, true);
    }

    public static void ApplyDarkWindowFrame(IntPtr hwnd, bool roundedCorners = true, bool applyCaptionColors = true)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            int useDark = _current.IsLight ? 0 : 1;
            if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref useDark, sizeof(int));
            }

            if (roundedCorners)
            {
                int cornerPref = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));
            }

            if (applyCaptionColors)
            {
                int captionColor = ToColorRef(HeaderBg);
                int textColor = ToColorRef(TextPrimary);
                int borderColor = ToColorRef(BorderApp);
                DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));
                DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref textColor, sizeof(int));
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
            }
            else
            {
                int borderColor = ToColorRef(BorderApp);
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
            }
        }
        catch
        {
            // 旧版 Windows 系统不支持部分 DWM 属性时静默降级
        }
    }

    private static int ToColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);

    public static void ApplyDarkScrollBars(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            SetWindowTheme(hwnd, _current.IsLight ? "Explorer" : "DarkMode_Explorer", null);
        }
        catch
        {
            // 旧版系统不支持时静默降级
        }
    }

    public static Bitmap CreateSwatchIcon(Color color, int size = 12)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        ConfigureHighQuality(g);
        g.Clear(Color.Transparent);
        var rect = new RectangleF(1.5f, 1.5f, size - 3f, size - 3f);
        using var fill = new SolidBrush(color);
        using var ring = new Pen(WithAlpha(Color.Black, 45), 1f);
        g.FillEllipse(fill, rect);
        g.DrawEllipse(ring, rect);
        return bmp;
    }

    private static string ResolveMonoFontFamily()
    {
        try
        {
            using var collection = new InstalledFontCollection();
            var names = new HashSet<string>(
                collection.Families.Select(f => f.Name),
                StringComparer.OrdinalIgnoreCase);

            string[] candidates = ["JetBrains Mono", "Cascadia Mono", "Cascadia Code", "Consolas", "Segoe UI Semibold", UiFontFamily];
            foreach (string candidate in candidates)
            {
                if (names.Contains(candidate))
                {
                    return candidate;
                }
            }
        }
        catch
        {
            // 回退默认字体
        }

        return "Consolas";
    }

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWA_TEXT_COLOR = 36;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hWnd, string? pszSubAppName, string? pszSubIdList);
}

public sealed class DarkToolStripRenderer : ToolStripProfessionalRenderer
{
    public DarkToolStripRenderer() : base(new DynamicColorTable())
    {
        RoundedEdges = false;
    }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        using var bg = new SolidBrush(DarkPalette.Surface);
        e.Graphics.FillRectangle(bg, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        var rect = new Rectangle(0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
        using var pen = new Pen(DarkPalette.Border, 1f);
        e.Graphics.DrawRectangle(pen, rect);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        var g = e.Graphics;
        DarkPalette.ConfigureHighQuality(g);
        var bounds = new RectangleF(4f, 1f, e.Item.Width - 8f, e.Item.Height - 2f);
        if (e.Item.Selected && e.Item.Enabled)
        {
            using var brush = new SolidBrush(DarkPalette.SurfaceHover);
            DarkPalette.FillRoundedRect(g, brush, bounds, 5f);
        }
        else
        {
            using var brush = new SolidBrush(DarkPalette.Surface);
            g.FillRectangle(brush, new Rectangle(Point.Empty, e.Item.Size));
        }
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? DarkPalette.TextPrimary : DarkPalette.TextMuted;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = DarkPalette.TextSecondary;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        int y = e.Item.Height / 2;
        using var pen = new Pen(DarkPalette.BorderSubtle, 1f);
        e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var g = e.Graphics;
        DarkPalette.ConfigureHighQuality(g);

        int size = Math.Min(e.ImageRectangle.Width, e.ImageRectangle.Height);
        var box = new RectangleF(
            e.ImageRectangle.X + (e.ImageRectangle.Width - size) / 2f + 1f,
            e.ImageRectangle.Y + (e.ImageRectangle.Height - size) / 2f + 1f,
            Math.Max(12f, size - 2f),
            Math.Max(12f, size - 2f));

        using var fill = new SolidBrush(DarkPalette.WithAlpha(DarkPalette.Accent, DarkPalette.Current.IsLight ? 28 : 42));
        using var border = new Pen(DarkPalette.WithAlpha(DarkPalette.Accent, 170), 1f);
        DarkPalette.FillRoundedRect(g, fill, box, 4f);
        DarkPalette.DrawRoundedRect(g, border, box, 4f);

        using var checkPen = new Pen(DarkPalette.Accent, 1.8f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };

        float x1 = box.X + box.Width * 0.24f;
        float y1 = box.Y + box.Height * 0.52f;
        float x2 = box.X + box.Width * 0.44f;
        float y2 = box.Y + box.Height * 0.72f;
        float x3 = box.X + box.Width * 0.78f;
        float y3 = box.Y + box.Height * 0.30f;
        g.DrawLines(checkPen, [new PointF(x1, y1), new PointF(x2, y2), new PointF(x3, y3)]);
    }

    private sealed class DynamicColorTable : ProfessionalColorTable
    {
        public override Color MenuBorder => DarkPalette.Border;
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuItemSelected => DarkPalette.SurfaceHover;
        public override Color MenuStripGradientBegin => DarkPalette.Surface;
        public override Color MenuStripGradientEnd => DarkPalette.Surface;
        public override Color MenuItemSelectedGradientBegin => DarkPalette.SurfaceHover;
        public override Color MenuItemSelectedGradientEnd => DarkPalette.SurfaceHover;
        public override Color MenuItemPressedGradientBegin => DarkPalette.SurfaceSelected;
        public override Color MenuItemPressedGradientEnd => DarkPalette.SurfaceSelected;
        public override Color ToolStripDropDownBackground => DarkPalette.Surface;
        public override Color ImageMarginGradientBegin => DarkPalette.Surface;
        public override Color ImageMarginGradientMiddle => DarkPalette.Surface;
        public override Color ImageMarginGradientEnd => DarkPalette.Surface;
        public override Color SeparatorDark => DarkPalette.BorderSubtle;
        public override Color SeparatorLight => Color.Transparent;
    }
}
