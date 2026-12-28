#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Tokra.Models;

namespace Tokra.Services;

/// <summary>
/// 持久化管理用户的“个人满血基线”与最近 24 次 Codex 路由验真历史。
/// 独立落盘至 %LOCALAPPDATA%\Tokra\codex-health-state.json，绝不污染本地会话统计。
/// </summary>
public sealed class CodexHealthStore
{
    private const int MaxRecentProbes = 24;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _storePath;
    private readonly object _sync = new();
    private StoredState _state;

    public string StorePath => _storePath;

    public CodexHealthStore(string? storePath = null)
    {
        if (!string.IsNullOrWhiteSpace(storePath))
        {
            _storePath = storePath;
        }
        else
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _storePath = Path.Combine(localAppData, "Tokra", "codex-health-state.json");
        }

        _state = LoadNoLock();
    }

    /// <summary>
    /// 精确按 (model, effort) 查找个人满血基线；若不传或未命中，不再跨档位混用思考水位。
    /// 如需复用同模型其他档位的上下文窗口，请调用 <see cref="GetBaselineContextWindow"/> 或带 out 参数重载。
    /// </summary>
    public CodexFullBloodBaseline? GetBaseline(string modelName, string? effort = null)
    {
        return GetBaseline(modelName, effort, out _);
    }

    public CodexFullBloodBaseline? GetBaseline(string modelName, string? effort, out bool isExactEffortMatch)
    {
        isExactEffortMatch = false;
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return null;
        }

        string normModel = NormalizeKeyModel(modelName);
        string normEffort = NormalizeEffort(effort);

        lock (_sync)
        {
            string exactKey = BuildBaselineKey(normModel, normEffort);
            if (_state.Baselines.TryGetValue(exactKey, out var exact))
            {
                isExactEffortMatch = true;
                return exact;
            }

            // 跨档位回退：调用方必须根据 isExactEffortMatch == false 仅复用 ContextWindowTokens，严禁混用思考水位
            return _state.Baselines.Values
                .Where(b => string.Equals(NormalizeKeyModel(b.ModelName), normModel, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(b => b.SavedAt)
                .FirstOrDefault();
        }
    }

    public long GetBaselineContextWindow(string modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return 0;
        }

        string normModel = NormalizeKeyModel(modelName);
        lock (_sync)
        {
            long best = 0;
            foreach (var b in _state.Baselines.Values)
            {
                if (string.Equals(NormalizeKeyModel(b.ModelName), normModel, StringComparison.OrdinalIgnoreCase)
                    && b.ContextWindowTokens > best)
                {
                    best = b.ContextWindowTokens;
                }
            }

            return best;
        }
    }

    public IReadOnlyList<CodexFullBloodBaseline> GetAllBaselines()
    {
        lock (_sync)
        {
            return _state.Baselines.Values.ToArray();
        }
    }

    public bool SaveBaseline(CodexFullBloodBaseline baseline)
    {
        if (string.IsNullOrWhiteSpace(baseline.ModelName))
        {
            return false;
        }

        string key = BuildBaselineKey(NormalizeKeyModel(baseline.ModelName), NormalizeEffort(baseline.ReasoningEffort));
        lock (_sync)
        {
            bool hadPrev = _state.Baselines.TryGetValue(key, out var prev);
            _state.Baselines[key] = baseline;
            if (SaveNoLock())
            {
                return true;
            }

            // 落盘失败时回滚内存态，防止 UI 误报“已锁定”而重启丢失
            if (hadPrev && prev is not null)
            {
                _state.Baselines[key] = prev;
            }
            else
            {
                _state.Baselines.Remove(key);
            }

            return false;
        }
    }

    public bool RemoveBaseline(string modelName, string effort)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return false;
        }

        string key = BuildBaselineKey(NormalizeKeyModel(modelName), NormalizeEffort(effort));
        lock (_sync)
        {
            if (!_state.Baselines.TryGetValue(key, out var prev))
            {
                return true;
            }

            _state.Baselines.Remove(key);
            if (SaveNoLock())
            {
                return true;
            }

            _state.Baselines[key] = prev;
            return false;
        }
    }

    public bool RecordProbeResult(CodexProbeResult result)
    {
        lock (_sync)
        {
            _state.RecentProbes.Insert(0, result);
            if (_state.RecentProbes.Count > MaxRecentProbes)
            {
                _state.RecentProbes.RemoveRange(MaxRecentProbes, _state.RecentProbes.Count - MaxRecentProbes);
            }

            return SaveNoLock();
        }
    }

    public bool ClearRecentProbes()
    {
        lock (_sync)
        {
            if (_state.RecentProbes.Count == 0)
            {
                return true;
            }

            var backup = new List<CodexProbeResult>(_state.RecentProbes);
            _state.RecentProbes.Clear();
            if (SaveNoLock())
            {
                return true;
            }

            _state.RecentProbes.AddRange(backup);
            return false;
        }
    }

    public CodexProbeResult? GetLatestProbe(string modelName, string? effort = null)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return null;
        }

        string norm = NormalizeKeyModel(modelName);
        string? normEffort = string.IsNullOrWhiteSpace(effort) ? null : NormalizeEffort(effort);
        lock (_sync)
        {
            return _state.RecentProbes.FirstOrDefault(p =>
                string.Equals(NormalizeKeyModel(p.RequestedModel), norm, StringComparison.OrdinalIgnoreCase)
                && (normEffort is null || string.Equals(NormalizeEffort(p.ConfiguredEffort), normEffort, StringComparison.OrdinalIgnoreCase)));
        }
    }

    public IReadOnlyList<CodexProbeResult> GetRecentProbes()
    {
        lock (_sync)
        {
            return _state.RecentProbes.ToArray();
        }
    }

    public static string BuildBaselineKey(string modelName, string effort) =>
        $"{NormalizeKeyModel(modelName)}|{NormalizeEffort(effort)}";

    private static string NormalizeKeyModel(string modelName) =>
        ModelPricingService.NormalizeModelName(ToolSource.Codex, modelName).Trim().ToLowerInvariant();

    private static string NormalizeEffort(string? effort) =>
        string.IsNullOrWhiteSpace(effort) ? "medium" : effort.Trim().ToLowerInvariant();

    private StoredState LoadNoLock()
    {
        try
        {
            if (!File.Exists(_storePath))
            {
                return new StoredState();
            }

            string json = File.ReadAllText(_storePath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<StoredState>(json, JsonOptions);
            if (parsed is not null)
            {
                parsed.Baselines = new Dictionary<string, CodexFullBloodBaseline>(
                    parsed.Baselines ?? new Dictionary<string, CodexFullBloodBaseline>(),
                    StringComparer.OrdinalIgnoreCase);
                parsed.RecentProbes ??= new List<CodexProbeResult>();
                return parsed;
            }
        }
        catch
        {
            // 文件损坏时安全回退空状态
        }

        return new StoredState();
    }

    private bool SaveNoLock()
    {
        string tmpPath = $"{_storePath}.{Guid.NewGuid():N}.tmp";
        bool moved = false;
        try
        {
            string? dir = Path.GetDirectoryName(_storePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(_state, JsonOptions);
            File.WriteAllText(tmpPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            const int maxAttempts = 3;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    File.Move(tmpPath, _storePath, overwrite: true);
                    moved = true;
                    return true;
                }
                catch (IOException) when (attempt < maxAttempts)
                {
                    Thread.Sleep(25 * attempt);
                }
                catch (UnauthorizedAccessException) when (attempt < maxAttempts)
                {
                    Thread.Sleep(25 * attempt);
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (!moved)
            {
                try
                {
                    if (File.Exists(tmpPath))
                    {
                        File.Delete(tmpPath);
                    }
                }
                catch
                {
                    // 忽略临时文件清理异常
                }
            }
        }
    }

    private sealed class StoredState
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, CodexFullBloodBaseline> Baselines { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<CodexProbeResult> RecentProbes { get; set; } = new();
    }
}
