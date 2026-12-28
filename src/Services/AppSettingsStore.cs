#nullable enable

using System;
using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using Tokra.Models;

namespace Tokra.Services;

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
    public TokenUnitMode UnitMode { get; set; } = TokenUnitMode.Chinese;
    public AppThemeSkin ThemeSkin { get; set; } = AppThemeSkin.Obsidian;
    public bool StartWithWindows { get; set; } = false;
    public double DailyBudgetUsd { get; set; } = 30.0;
    public int? DashboardX { get; set; }
    public int? DashboardY { get; set; }
    public int? DashboardWidth { get; set; }
    public int? DashboardHeight { get; set; }
    public bool DashboardMaximized { get; set; } = false;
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

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                return new AppSettings();
            }

            var json = File.ReadAllText(_settingsPath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new AppSettings();
            }

            var loaded = JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions);
            if (loaded is null)
            {
                return new AppSettings();
            }

            if (!Enum.IsDefined(typeof(TimeRangePreset), loaded.LastRange) || loaded.LastRange == TimeRangePreset.Custom)
            {
                loaded.LastRange = TimeRangePreset.Today;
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
        catch
        {
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        if (settings is null)
        {
            throw new ArgumentNullException(nameof(settings));
        }

        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(settings, SerializerOptions);
        var tempPath = $"{_settingsPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, _settingsPath, overwrite: true);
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

            File.WriteAllText(_settingsPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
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
