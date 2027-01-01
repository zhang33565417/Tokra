#nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using Tokra.Models;

namespace Tokra.Services;

public enum DateRangeKind
{
    Today,
    Yesterday,
    Last7Days,
    Last30Days,
    ThisMonth,
    LastMonth,
    AllTime,
    Custom
}

public static class DateRangePresetKeys
{
    public const string Today = "today";
    public const string Yesterday = "yesterday";
    public const string Last7Days = "last7";
    public const string Last30Days = "last30";
    public const string ThisMonth = "this_month";
    public const string LastMonth = "last_month";
    public const string AllTime = "all_time";
    public const string Custom = "custom";
}

/// <summary>
/// 统一的界面日期范围选择模型（涵盖 7 种常用预设 + 本地自然日成对自定义范围）。
/// 所有边界均按本地自然日且含首尾，结束日绝不晚于今日。
/// </summary>
public readonly record struct DateRangeSelection(
    DateRangeKind Kind,
    DateOnly? CustomFrom = null,
    DateOnly? CustomTo = null)
{
    public static DateRangeSelection Today => new(DateRangeKind.Today);
    public static DateRangeSelection Yesterday => new(DateRangeKind.Yesterday);
    public static DateRangeSelection Last7Days => new(DateRangeKind.Last7Days);
    public static DateRangeSelection Last30Days => new(DateRangeKind.Last30Days);
    public static DateRangeSelection ThisMonth => new(DateRangeKind.ThisMonth);
    public static DateRangeSelection LastMonth => new(DateRangeKind.LastMonth);
    public static DateRangeSelection AllTime => new(DateRangeKind.AllTime);

    public static DateRangeSelection FromCustom(DateOnly from, DateOnly to) =>
        new(DateRangeKind.Custom, from, to);

    public static DateRangeSelection FromPreset(TimeRangePreset preset) => preset switch
    {
        TimeRangePreset.Last7Days => Last7Days,
        TimeRangePreset.Last30Days => Last30Days,
        TimeRangePreset.AllTime => AllTime,
        _ => Today
    };

    public string PresetKey => Kind switch
    {
        DateRangeKind.Today => DateRangePresetKeys.Today,
        DateRangeKind.Yesterday => DateRangePresetKeys.Yesterday,
        DateRangeKind.Last7Days => DateRangePresetKeys.Last7Days,
        DateRangeKind.Last30Days => DateRangePresetKeys.Last30Days,
        DateRangeKind.ThisMonth => DateRangePresetKeys.ThisMonth,
        DateRangeKind.LastMonth => DateRangePresetKeys.LastMonth,
        DateRangeKind.AllTime => DateRangePresetKeys.AllTime,
        DateRangeKind.Custom => DateRangePresetKeys.Custom,
        _ => DateRangePresetKeys.Today
    };

    /// <summary>
    /// 映射到旧版 TimeRangePreset；注意 Custom/Yesterday/ThisMonth/LastMonth 映射为 TimeRangePreset.Custom，
    /// 严禁把 TimeRangePreset.Custom 直接传给 RefreshAsync 或 QueryCached，必须通过 QueryPeriod(from, to, tool) 查询。
    /// </summary>
    public TimeRangePreset ToTimeRangePreset() => Kind switch
    {
        DateRangeKind.Today => TimeRangePreset.Today,
        DateRangeKind.Last7Days => TimeRangePreset.Last7Days,
        DateRangeKind.Last30Days => TimeRangePreset.Last30Days,
        DateRangeKind.AllTime => TimeRangePreset.AllTime,
        _ => TimeRangePreset.Custom
    };

    public bool UsesQueryPeriod => Kind is DateRangeKind.Yesterday
        or DateRangeKind.ThisMonth
        or DateRangeKind.LastMonth
        or DateRangeKind.Custom;

    public (DateOnly? From, DateOnly? To) ResolveBounds(DateOnly today)
    {
        switch (Kind)
        {
            case DateRangeKind.Today:
                return (today, today);
            case DateRangeKind.Yesterday:
            {
                DateOnly y = today.AddDays(-1);
                return (y, y);
            }
            case DateRangeKind.Last7Days:
                return (today.AddDays(-6), today);
            case DateRangeKind.Last30Days:
                return (today.AddDays(-29), today);
            case DateRangeKind.ThisMonth:
                return (new DateOnly(today.Year, today.Month, 1), today);
            case DateRangeKind.LastMonth:
            {
                DateOnly firstOfThisMonth = new(today.Year, today.Month, 1);
                DateOnly endOfLastMonth = firstOfThisMonth.AddDays(-1);
                DateOnly startOfLastMonth = new(endOfLastMonth.Year, endOfLastMonth.Month, 1);
                return (startOfLastMonth, endOfLastMonth);
            }
            case DateRangeKind.AllTime:
                return (null, null);
            case DateRangeKind.Custom:
                if (CustomFrom is { } f && CustomTo is { } t && IsValidCustomRange(f, t, today))
                {
                    return (f, t);
                }
                return (today, today);
            default:
                return (today, today);
        }
    }

    public string GetDisplayLabel(DateOnly today)
    {
        return Kind switch
        {
            DateRangeKind.Today => "今日",
            DateRangeKind.Yesterday => "昨日",
            DateRangeKind.Last7Days => "近 7 天",
            DateRangeKind.Last30Days => "近 30 天",
            DateRangeKind.ThisMonth => "本月",
            DateRangeKind.LastMonth => "上月",
            DateRangeKind.AllTime => "全部时间",
            DateRangeKind.Custom => FormatCustomDisplay(ResolveBounds(today)),
            _ => "今日"
        };
    }

    public string GetCompactLabel(DateOnly today)
    {
        if (Kind != DateRangeKind.Custom)
        {
            return GetDisplayLabel(today);
        }

        var (from, to) = ResolveBounds(today);
        if (from is not { } f || to is not { } t)
        {
            return "今日";
        }

        if (f == t)
        {
            return f.Year == today.Year
                ? f.ToString("MM-dd", CultureInfo.InvariantCulture)
                : f.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (f.Year == t.Year && f.Year == today.Year)
        {
            return $"{f.ToString("MM-dd", CultureInfo.InvariantCulture)} 至 {t.ToString("MM-dd", CultureInfo.InvariantCulture)}";
        }

        return $"{f.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} 至 {t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
    }

    private static string FormatCustomDisplay((DateOnly? From, DateOnly? To) bounds)
    {
        if (bounds.From is not { } f || bounds.To is not { } t)
        {
            return "今日";
        }

        return f == t
            ? f.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : $"{f.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} 至 {t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
    }

    public static bool TryParseIsoDate(string? raw, out DateOnly date)
    {
        if (!string.IsNullOrWhiteSpace(raw)
            && DateOnly.TryParseExact(raw.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
        {
            return true;
        }

        date = default;
        return false;
    }

    public static bool IsValidCustomRange(DateOnly from, DateOnly to, DateOnly today)
    {
        if (from > to || to > today || from.Year < 2000)
        {
            return false;
        }

        int days = to.DayNumber - from.DayNumber + 1;
        return days > 0 && from.DayNumber > days;
    }

    public static bool TryParsePresetKey(string? key, out DateRangeKind kind)
    {
        switch (key?.Trim().ToLowerInvariant())
        {
            case DateRangePresetKeys.Today:
                kind = DateRangeKind.Today;
                return true;
            case DateRangePresetKeys.Yesterday:
                kind = DateRangeKind.Yesterday;
                return true;
            case DateRangePresetKeys.Last7Days:
                kind = DateRangeKind.Last7Days;
                return true;
            case DateRangePresetKeys.Last30Days:
                kind = DateRangeKind.Last30Days;
                return true;
            case DateRangePresetKeys.ThisMonth:
                kind = DateRangeKind.ThisMonth;
                return true;
            case DateRangePresetKeys.LastMonth:
                kind = DateRangeKind.LastMonth;
                return true;
            case DateRangePresetKeys.AllTime:
                kind = DateRangeKind.AllTime;
                return true;
            case DateRangePresetKeys.Custom:
                kind = DateRangeKind.Custom;
                return true;
            default:
                kind = DateRangeKind.Today;
                return false;
        }
    }
}

public sealed class AppSettings
{
    private HudPinMode _hudPinMode = HudPinMode.AlwaysOnTop;

    public bool CapsuleVisible { get; set; } = true;

    public bool CapsuleTopMost
    {
        get => _hudPinMode == HudPinMode.AlwaysOnTop;
        set => _hudPinMode = value ? HudPinMode.AlwaysOnTop : HudPinMode.PinToDesktop;
    }

    public HudPinMode HudPinMode
    {
        get => _hudPinMode;
        set => _hudPinMode = Enum.IsDefined(typeof(HudPinMode), value) ? value : HudPinMode.AlwaysOnTop;
    }

    public int? CapsuleX { get; set; }
    public int? CapsuleY { get; set; }
    public HudDockEdge HudDockEdge { get; set; } = HudDockEdge.None;
    public bool HudEdgeAutoHide { get; set; } = false;
    public bool HudClickThrough { get; set; } = false;
    public bool HudLockPosition { get; set; } = false;
    public bool HudAutoHideFullscreen { get; set; } = true;
    public double HudOpacity { get; set; } = 0.72;
    public TimeRangePreset LastRange { get; set; } = TimeRangePreset.Today;
    public string? DatePresetKey { get; set; }
    public string? CustomFromDate { get; set; }
    public string? CustomToDate { get; set; }
    public TokenUnitMode UnitMode { get; set; } = TokenUnitMode.Chinese;
    public AppThemeSkin ThemeSkin { get; set; } = AppThemeSkin.Obsidian;
    public bool StartWithWindows { get; set; } = false;
    public double DailyBudgetUsd { get; set; } = 30.0;
    public int? DashboardX { get; set; }
    public int? DashboardY { get; set; }
    public int? DashboardWidth { get; set; }
    public int? DashboardHeight { get; set; }
    public bool DashboardMaximized { get; set; } = false;

    public DateRangeSelection GetDateRangeSelection(DateOnly? todayOverride = null)
    {
        DateOnly today = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
        if (DateRangeSelection.TryParsePresetKey(DatePresetKey, out DateRangeKind kind))
        {
            if (kind == DateRangeKind.Custom)
            {
                if (DateRangeSelection.TryParseIsoDate(CustomFromDate, out DateOnly from)
                    && DateRangeSelection.TryParseIsoDate(CustomToDate, out DateOnly to)
                    && DateRangeSelection.IsValidCustomRange(from, to, today))
                {
                    return DateRangeSelection.FromCustom(from, to);
                }

                return DateRangeSelection.Today;
            }

            return new DateRangeSelection(kind);
        }

        if (LastRange == TimeRangePreset.Custom)
        {
            if (DateRangeSelection.TryParseIsoDate(CustomFromDate, out DateOnly from)
                && DateRangeSelection.TryParseIsoDate(CustomToDate, out DateOnly to)
                && DateRangeSelection.IsValidCustomRange(from, to, today))
            {
                return DateRangeSelection.FromCustom(from, to);
            }

            return DateRangeSelection.Today;
        }

        return DateRangeSelection.FromPreset(LastRange);
    }

    public void ApplyDateRangeSelection(DateRangeSelection selection, DateOnly? todayOverride = null)
    {
        DateOnly today = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
        DatePresetKey = selection.PresetKey;
        LastRange = selection.ToTimeRangePreset();

        if (selection.UsesQueryPeriod)
        {
            var (from, to) = selection.ResolveBounds(today);
            if (from is { } f && to is { } t && DateRangeSelection.IsValidCustomRange(f, t, today))
            {
                CustomFromDate = f.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                CustomToDate = t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return;
            }

            LastRange = TimeRangePreset.Today;
            DatePresetKey = DateRangePresetKeys.Today;
        }

        CustomFromDate = null;
        CustomToDate = null;
    }
}

public sealed class AppSettingsStore
{
    private const string RunRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "Tokra";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _settingsPath;

    public AppSettingsStore(string? settingsPath = null)
    {
        if (!string.IsNullOrWhiteSpace(settingsPath))
        {
            _settingsPath = settingsPath;
        }
        else
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _settingsPath = Path.Combine(localAppData, "Tokra", "settings.json");
        }
    }

    public string SettingsPath => _settingsPath;

    public string? LastLoadWarning { get; private set; }

    public bool LastLoadFailed { get; private set; }

    public AppSettings Load()
    {
        LastLoadFailed = false;
        LastLoadWarning = null;

        try
        {
            if (!File.Exists(_settingsPath))
            {
                return new AppSettings();
            }

            var json = File.ReadAllText(_settingsPath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
            {
                LastLoadFailed = true;
                LastLoadWarning = "检测到 settings.json 内容为空，已临时使用默认界面偏好且未覆盖原文件；在偏好设置中点击保存可备份并重建。";
                return new AppSettings();
            }

            var loaded = JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions);
            if (loaded is null)
            {
                LastLoadFailed = true;
                LastLoadWarning = "检测到 settings.json 结构无效，已临时使用默认界面偏好且未覆盖原文件；在偏好设置中点击保存可备份并重建。";
                return new AppSettings();
            }

            DateOnly today = DateOnly.FromDateTime(DateTime.Today);
            DateOnly parsedTo = default;
            bool hasValidCustomPair = DateRangeSelection.TryParseIsoDate(loaded.CustomFromDate, out DateOnly parsedFrom)
                && DateRangeSelection.TryParseIsoDate(loaded.CustomToDate, out parsedTo)
                && DateRangeSelection.IsValidCustomRange(parsedFrom, parsedTo, today);

            if (hasValidCustomPair)
            {
                loaded.CustomFromDate = parsedFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                loaded.CustomToDate = parsedTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            else
            {
                loaded.CustomFromDate = null;
                loaded.CustomToDate = null;
            }

            bool hasValidPresetKey = DateRangeSelection.TryParsePresetKey(loaded.DatePresetKey, out DateRangeKind parsedKind);

            if (!Enum.IsDefined(typeof(TimeRangePreset), loaded.LastRange))
            {
                loaded.LastRange = TimeRangePreset.Today;
                loaded.DatePresetKey = null;
                loaded.CustomFromDate = null;
                loaded.CustomToDate = null;
            }
            else if (loaded.LastRange == TimeRangePreset.Custom)
            {
                // 保留既有回退规则：单独的 Custom 且无有效成对日期时必须回退为 Today
                if (!hasValidCustomPair)
                {
                    loaded.LastRange = TimeRangePreset.Today;
                    loaded.DatePresetKey = null;
                    loaded.CustomFromDate = null;
                    loaded.CustomToDate = null;
                }
                else if (!hasValidPresetKey || parsedKind is not (DateRangeKind.Custom or DateRangeKind.Yesterday or DateRangeKind.ThisMonth or DateRangeKind.LastMonth))
                {
                    loaded.DatePresetKey = DateRangePresetKeys.Custom;
                }
                else
                {
                    loaded.DatePresetKey = new DateRangeSelection(parsedKind).PresetKey;
                }
            }
            else
            {
                // LastRange 为 Today / Last7Days / Last30Days / AllTime 时同步清理不一致的 PresetKey
                if (hasValidPresetKey)
                {
                    DateRangeSelection fromKey = new(parsedKind);
                    if (fromKey.ToTimeRangePreset() != loaded.LastRange)
                    {
                        loaded.DatePresetKey = DateRangeSelection.FromPreset(loaded.LastRange).PresetKey;
                    }
                    else
                    {
                        loaded.DatePresetKey = fromKey.PresetKey;
                    }
                }
                else
                {
                    loaded.DatePresetKey = null;
                }
            }

            if (!Enum.IsDefined(typeof(TokenUnitMode), loaded.UnitMode))
            {
                loaded.UnitMode = TokenUnitMode.Chinese;
            }

            if (!Enum.IsDefined(typeof(AppThemeSkin), loaded.ThemeSkin))
            {
                loaded.ThemeSkin = AppThemeSkin.Obsidian;
            }

            if (!Enum.IsDefined(typeof(HudPinMode), loaded.HudPinMode))
            {
                loaded.HudPinMode = HudPinMode.AlwaysOnTop;
            }

            if (!Enum.IsDefined(typeof(HudDockEdge), loaded.HudDockEdge))
            {
                loaded.HudDockEdge = HudDockEdge.None;
            }

            if (double.IsNaN(loaded.HudOpacity) || double.IsInfinity(loaded.HudOpacity))
            {
                loaded.HudOpacity = 0.72;
            }
            else
            {
                loaded.HudOpacity = Math.Clamp(loaded.HudOpacity, 0.30, 1.00);
            }

            if (double.IsNaN(loaded.DailyBudgetUsd) || double.IsInfinity(loaded.DailyBudgetUsd) || loaded.DailyBudgetUsd <= 0.0)
            {
                loaded.DailyBudgetUsd = 30.0;
            }

            return loaded;
        }
        catch (Exception ex)
        {
            LastLoadFailed = true;
            LastLoadWarning = $"检测到 settings.json 损坏或无法读取（{ex.Message}），已临时使用默认界面偏好且未覆盖原文件；在偏好设置中点击保存可备份并重建。";
            return new AppSettings();
        }
    }

    public bool TrySaveSafely(AppSettings settings, out string? error, bool allowOverwriteCorrupted = false)
    {
        if (settings is null)
        {
            throw new ArgumentNullException(nameof(settings));
        }

        if (LastLoadFailed && !allowOverwriteCorrupted)
        {
            error = LastLoadWarning ?? "检测到原 settings.json 损坏，已拒绝静默覆盖。";
            return false;
        }

        try
        {
            Save(settings, allowOverwriteCorrupted);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public void Save(AppSettings settings, bool allowOverwriteCorrupted = false)
    {
        if (settings is null)
        {
            throw new ArgumentNullException(nameof(settings));
        }

        if (LastLoadFailed && !allowOverwriteCorrupted)
        {
            throw new InvalidOperationException(
                "检测到原 settings.json 损坏，已拒绝静默覆盖；请在偏好设置中确认保存以备份并重建配置文件。");
        }

        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (LastLoadFailed && allowOverwriteCorrupted && File.Exists(_settingsPath))
        {
            string stamp = DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            string backupPath = $"{_settingsPath}.corrupt.{stamp}.bak";
            if (File.Exists(backupPath))
            {
                backupPath = $"{_settingsPath}.corrupt.{stamp}.{Guid.NewGuid():N}.bak";
            }

            File.Copy(_settingsPath, backupPath, overwrite: false);
        }

        var json = JsonSerializer.Serialize(settings, SerializerOptions);
        var tempPath = $"{_settingsPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, _settingsPath, overwrite: true);
            LastLoadFailed = false;
            LastLoadWarning = null;
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Ignore temp cleanup failure.
            }

            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    public bool IsAutoStartEnabled(string? expectedExePath = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistrySubKey, writable: false);
            var value = key?.GetValue(RunValueName) as string;
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(expectedExePath))
            {
                return true;
            }

            string registered = value.Trim().Trim('"');
            string expected = expectedExePath.Trim().Trim('"');
            return string.Equals(registered, expected, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    public void SetAutoStart(bool enabled, string exePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistrySubKey, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunRegistrySubKey, writable: true);

            if (key is null)
            {
                return;
            }

            if (enabled)
            {
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    return;
                }

                var trimmed = exePath.Trim().Trim('"');
                key.SetValue(RunValueName, $"\"{trimmed}\"", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Ignore registry permission errors gracefully.
        }
    }
}
