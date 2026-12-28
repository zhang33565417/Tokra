#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Tokra.Models;

namespace Tokra.Services;

/// <summary>
/// 轻量本地 Token 日志变更监视器：通过 FileSystemWatcher + 防抖定时，
/// 在 Antigravity / Codex / dsh / Magpie 有新数据写入时 1.2s 内触发增量刷新。
/// </summary>
internal sealed class LocalUsageWatcher : IDisposable
{
    private const int DebounceMs = 1200;

    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly System.Threading.Timer _debounceTimer;
    private readonly object _sync = new();
    private bool _disposed;

    public event Action? DataChanged;

    public LocalUsageWatcher(DataSourcePaths paths)
    {
        _debounceTimer = new System.Threading.Timer(OnDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);

        TryWatchDirectory(paths.AntigravityConversationsDir, "*.*", includeSubdirectories: false);
        TryWatchDirectory(paths.CodexSessionsDir, "*.jsonl", includeSubdirectories: true);
        TryWatchDirectory(paths.CodexArchivedSessionsDir, "*.jsonl", includeSubdirectories: true);
        TryWatchSingleFile(paths.CodexSessionIndexPath);
        TryWatchDirectory(paths.ClaudeProjectsDir, "*.jsonl", includeSubdirectories: true);
        TryWatchSingleFile(paths.ClaudeStatsCachePath);
        TryWatchSingleFile(paths.DshLedgerPath);
        TryWatchSingleFile(paths.MagpieUsagePath);
    }

    private void TryWatchDirectory(string? dirPath, string filter, bool includeSubdirectories)
    {
        if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath))
        {
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(dirPath, filter)
            {
                IncludeSubdirectories = includeSubdirectories,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                InternalBufferSize = 16 * 1024
            };
            watcher.Changed += OnFileEvent;
            watcher.Created += OnFileEvent;
            watcher.Deleted += OnFileEvent;
            watcher.Renamed += OnFileEvent;
            watcher.Error += (_, _) => ScheduleNotify();
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
        catch
        {
            // 权限受限或路径不可监听时静默降级为定时轮询
        }
    }

    private void TryWatchSingleFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        string? dir = Path.GetDirectoryName(filePath);
        string fileName = Path.GetFileName(filePath);
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(fileName) || !Directory.Exists(dir))
        {
            return;
        }

        TryWatchDirectory(dir, fileName, includeSubdirectories: false);
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        ScheduleNotify();
    }

    private void ScheduleNotify()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _debounceTimer.Change(DebounceMs, Timeout.Infinite);
        }
    }

    private void OnDebounceElapsed(object? state)
    {
        if (_disposed)
        {
            return;
        }

        DataChanged?.Invoke();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _debounceTimer.Dispose();
        }

        foreach (FileSystemWatcher watcher in _watchers)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch
            {
                // 忽略清理异常
            }
        }

        _watchers.Clear();
    }
}
