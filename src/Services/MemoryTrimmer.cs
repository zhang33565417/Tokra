#nullable enable

using System;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;
using TokenStatistic.Data;

namespace TokenStatistic.Services;

/// <summary>
/// Gently releases native SQLite caches, compacts the managed LOH when appropriate,
/// and trims cold working-set pages back to Windows so the tray/capsule stays ultra-light.
/// </summary>
public static class MemoryTrimmer
{
    private const long TrimThresholdBytes = 38L * 1024L * 1024L;
    private const long CooldownMs = 15_000L;

    private static long _lastTrimTick = long.MinValue / 2;

    public static void TrimSelf(bool compactLoh = true)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            WinSqliteReader.ReleaseNativeMemory();

            if (compactLoh)
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }
            else
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: false);
            }

            IntPtr currentProcess = GetCurrentProcess();
            if (!EmptyWorkingSet(currentProcess))
            {
                SetProcessWorkingSetSizeEx(currentProcess, new IntPtr(-1), new IntPtr(-1), 0);
            }

            Interlocked.Exchange(ref _lastTrimTick, Environment.TickCount64);
        }
        catch
        {
            // Memory trimming is best-effort and must never interrupt the app.
        }
    }

    public static void TrimIfNeeded(bool forceAfterHeavyScan)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastTrimTick);
        if (!forceAfterHeavyScan && (now - last) < CooldownMs)
        {
            return;
        }

        try
        {
            if (forceAfterHeavyScan)
            {
                TrimSelf(compactLoh: true);
                return;
            }

            using var proc = Process.GetCurrentProcess();
            if (proc.WorkingSet64 > TrimThresholdBytes)
            {
                TrimSelf(compactLoh: false);
            }
        }
        catch
        {
            // Ignore monitoring failures.
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSizeEx(
        IntPtr hProcess,
        IntPtr dwMinimumWorkingSetSize,
        IntPtr dwMaximumWorkingSetSize,
        uint flags);
}
