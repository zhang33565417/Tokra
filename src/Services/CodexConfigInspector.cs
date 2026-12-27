#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Tokra.Models;

namespace Tokra.Services;

/// <summary>
/// 只读解析本机 %USERPROFILE%\.codex\config.toml、auth.json（仅识别 auth_mode，绝不读取凭证值）
/// 并自动发现官方原生 codex.exe 路径（带 60 秒路径缓存，避免 UI 线程阻塞）。
/// </summary>
public sealed class CodexConfigInspector
{
    private static readonly TimeSpan ExeCacheTtl = TimeSpan.FromSeconds(60);

    private readonly string _codexHomeDir;
    private readonly object _exeCacheLock = new();
    private string? _cachedExePath;
    private string? _cachedCliHint;
    private long _cachedExeTickUtc;

    public CodexConfigInspector(string? codexHomeDir = null)
    {
        if (!string.IsNullOrWhiteSpace(codexHomeDir))
        {
            _codexHomeDir = codexHomeDir.Trim();
        }
        else
        {
            string? envHome = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (!string.IsNullOrWhiteSpace(envHome))
            {
                _codexHomeDir = envHome.Trim().Trim('"');
            }
            else
            {
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                _codexHomeDir = Path.Combine(userProfile, ".codex");
            }
        }
    }

    public string CodexHomeDir => _codexHomeDir;

    public CodexEffectiveConfig Inspect()
    {
        string configPath = Path.Combine(_codexHomeDir, "config.toml");
        string authPath = Path.Combine(_codexHomeDir, "auth.json");

        string model = string.Empty;
        string effort = "medium";
        string serviceTier = "default";
        string modelProvider = string.Empty;
        string? cliPathFromConfig = null;
        bool hasCustomBaseUrl = false;
        string activeProfile = string.Empty;
        bool configFound = false;

        if (File.Exists(configPath))
        {
            try
            {
                string text = File.ReadAllText(configPath, Encoding.UTF8);
                ParseConfigToml(
                    text,
                    out model,
                    out effort,
                    out serviceTier,
                    out modelProvider,
                    out cliPathFromConfig,
                    out hasCustomBaseUrl,
                    out activeProfile);
                configFound = true;
            }
            catch
            {
                // 配置读取异常时回退默认值，不影响主面板运行
            }
        }

        string authMode = InspectAuthModeSafely(authPath);
        string? exePath = ResolveCodexExecutableCached(cliPathFromConfig);

        return new CodexEffectiveConfig(
            Model: model,
            ReasoningEffort: string.IsNullOrWhiteSpace(effort) ? "medium" : effort,
            ServiceTier: string.IsNullOrWhiteSpace(serviceTier) ? "default" : serviceTier,
            ModelProvider: modelProvider,
            AuthMode: authMode,
            CodexExePath: exePath,
            ConfigPath: configPath,
            ConfigFound: configFound,
            HasCustomBaseUrl: hasCustomBaseUrl,
            ActiveProfile: activeProfile);
    }

    /// <summary>
    /// 只读加载本机 %USERPROFILE%\.codex\models_cache.json 官方模型目录，
    /// 并与 config.toml 当前默认模型、本地历史日志观测模型去重合并，供「模型体检」工作台手动选型。
    /// </summary>
    public IReadOnlyList<CodexCatalogModel> LoadModelCatalog(
        CodexEffectiveConfig? effectiveConfig = null,
        IEnumerable<string>? observedModelNames = null)
    {
        string cachePath = Path.Combine(_codexHomeDir, "models_cache.json");
        List<CodexCatalogModel> parsed = [];
        if (File.Exists(cachePath))
        {
            try
            {
                string json = File.ReadAllText(cachePath, Encoding.UTF8);
                parsed = ParseModelsCacheJson(json);
            }
            catch
            {
                // 缓存文件损坏或瞬时被写锁占用时安全回退
            }
        }

        return MergeModelCatalog(parsed, effectiveConfig, observedModelNames);
    }

    public static List<CodexCatalogModel> ParseModelsCacheJson(string json)
    {
        var list = new List<CodexCatalogModel>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return list;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement modelsArray;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                modelsArray = doc.RootElement;
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("models", out var mProp)
                && mProp.ValueKind == JsonValueKind.Array)
            {
                modelsArray = mProp;
            }
            else
            {
                return list;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int fallbackPriority = 100;
            foreach (var item in modelsArray.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string slug = item.TryGetProperty("slug", out var sp) && sp.ValueKind == JsonValueKind.String
                    ? (sp.GetString()?.Trim() ?? string.Empty)
                    : string.Empty;
                if (string.IsNullOrWhiteSpace(slug) || !seen.Add(slug))
                {
                    continue;
                }

                string displayName = item.TryGetProperty("display_name", out var dp) && dp.ValueKind == JsonValueKind.String
                    ? (dp.GetString()?.Trim() ?? string.Empty)
                    : string.Empty;
                if (string.IsNullOrWhiteSpace(displayName))
                {
                    displayName = FormatFriendlyModelName(slug);
                }

                string visibility = item.TryGetProperty("visibility", out var vp) && vp.ValueKind == JsonValueKind.String
                    ? (vp.GetString()?.Trim() ?? "list")
                    : "list";
                bool isHidden = !string.Equals(visibility, "list", StringComparison.OrdinalIgnoreCase);

                int priority = fallbackPriority++;
                if (item.TryGetProperty("priority", out var pp) && pp.ValueKind == JsonValueKind.Number && pp.TryGetInt32(out int pVal))
                {
                    priority = pVal;
                }

                long ctxWindow = 0;
                if (item.TryGetProperty("context_window", out var cw) && cw.ValueKind == JsonValueKind.Number && cw.TryGetInt64(out long cwVal))
                {
                    ctxWindow = Math.Max(0, cwVal);
                }

                string defaultLevel = item.TryGetProperty("default_reasoning_level", out var dl) && dl.ValueKind == JsonValueKind.String
                    ? (dl.GetString()?.Trim().ToLowerInvariant() ?? "medium")
                    : "medium";
                if (string.IsNullOrWhiteSpace(defaultLevel))
                {
                    defaultLevel = "medium";
                }

                var levels = new List<string>(8);
                var levelSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (item.TryGetProperty("supported_reasoning_levels", out var lvArr) && lvArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var lv in lvArr.EnumerateArray())
                    {
                        string? effort = null;
                        if (lv.ValueKind == JsonValueKind.String)
                        {
                            effort = lv.GetString();
                        }
                        else if (lv.ValueKind == JsonValueKind.Object
                            && lv.TryGetProperty("effort", out var ef)
                            && ef.ValueKind == JsonValueKind.String)
                        {
                            effort = ef.GetString();
                        }

                        if (!string.IsNullOrWhiteSpace(effort))
                        {
                            string normEf = effort.Trim().ToLowerInvariant();
                            if (levelSeen.Add(normEf))
                            {
                                levels.Add(normEf);
                            }
                        }
                    }
                }

                if (levels.Count == 0)
                {
                    levels.AddRange(["low", "medium", "high"]);
                }

                list.Add(new CodexCatalogModel(
                    Slug: slug,
                    DisplayName: displayName,
                    Family: ClassifyModelFamily(slug, displayName),
                    IsHidden: isHidden,
                    Priority: priority,
                    ContextWindowTokens: ctxWindow,
                    DefaultReasoningLevel: defaultLevel,
                    SupportedReasoningLevels: levels,
                    IsFromCache: true,
                    IsConfiguredDefault: false));
            }
        }
        catch
        {
            // 忽略非法 JSON
        }

        return list;
    }

    public static IReadOnlyList<CodexCatalogModel> MergeModelCatalog(
        IReadOnlyList<CodexCatalogModel> cacheModels,
        CodexEffectiveConfig? effectiveConfig,
        IEnumerable<string>? observedModelNames)
    {
        string configModel = effectiveConfig is not null && !string.IsNullOrWhiteSpace(effectiveConfig.Model)
            ? ModelPricingService.NormalizeModelName(ToolSource.Codex, effectiveConfig.Model.Trim())
            : string.Empty;
        string configEffort = effectiveConfig is not null && !string.IsNullOrWhiteSpace(effectiveConfig.ReasoningEffort)
            ? effectiveConfig.ReasoningEffort.Trim().ToLowerInvariant()
            : "medium";

        var merged = new List<CodexCatalogModel>(cacheModels.Count + 4);
        var bySlug = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in cacheModels)
        {
            bool isDef = !string.IsNullOrWhiteSpace(configModel)
                && string.Equals(
                    ModelPricingService.NormalizeModelName(ToolSource.Codex, item.Slug),
                    configModel,
                    StringComparison.OrdinalIgnoreCase);
            var updated = isDef ? item with { IsConfiguredDefault = true, IsHidden = false } : item;
            bySlug[updated.Slug] = merged.Count;
            merged.Add(updated);
        }

        if (!string.IsNullOrWhiteSpace(configModel) && !bySlug.ContainsKey(configModel))
        {
            var entry = new CodexCatalogModel(
                Slug: configModel,
                DisplayName: FormatFriendlyModelName(configModel),
                Family: ClassifyModelFamily(configModel, configModel),
                IsHidden: false,
                Priority: 0,
                ContextWindowTokens: ModelPricingService.GetDefaultContextWindow(configModel, "OpenAI"),
                DefaultReasoningLevel: configEffort,
                SupportedReasoningLevels: ["low", "medium", "high", "xhigh"],
                IsFromCache: false,
                IsConfiguredDefault: true);
            bySlug[entry.Slug] = merged.Count;
            merged.Add(entry);
        }

        if (observedModelNames is not null)
        {
            int nextPrio = 500;
            foreach (string rawName in observedModelNames)
            {
                if (string.IsNullOrWhiteSpace(rawName))
                {
                    continue;
                }

                string norm = ModelPricingService.NormalizeModelName(ToolSource.Codex, rawName.Trim());
                if (string.IsNullOrWhiteSpace(norm) || bySlug.ContainsKey(norm))
                {
                    continue;
                }

                bool hasSameNorm = merged.Any(m =>
                    string.Equals(ModelPricingService.NormalizeModelName(ToolSource.Codex, m.Slug), norm, StringComparison.OrdinalIgnoreCase));
                if (hasSameNorm)
                {
                    continue;
                }

                var entry = new CodexCatalogModel(
                    Slug: norm,
                    DisplayName: FormatFriendlyModelName(norm),
                    Family: ClassifyModelFamily(norm, norm),
                    IsHidden: true,
                    Priority: nextPrio++,
                    ContextWindowTokens: ModelPricingService.GetDefaultContextWindow(norm, "OpenAI"),
                    DefaultReasoningLevel: "medium",
                    SupportedReasoningLevels: ["low", "medium", "high", "xhigh"],
                    IsFromCache: false,
                    IsConfiguredDefault: false);
                bySlug[entry.Slug] = merged.Count;
                merged.Add(entry);
            }
        }

        return merged
            .OrderBy(m => m.IsHidden ? 1 : 0)
            .ThenBy(m => m.Priority)
            .ThenBy(m => m.Slug, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static string ClassifyModelFamily(string slug, string displayName)
    {
        string combined = $"{slug} {displayName}".ToLowerInvariant();
        if (combined.Contains("astra", StringComparison.Ordinal)) return "Astra";
        if (combined.Contains("sol", StringComparison.Ordinal)) return "Sol";
        if (combined.Contains("terra", StringComparison.Ordinal)) return "Terra";
        if (combined.Contains("luna", StringComparison.Ordinal)) return "Luna";
        return "其他";
    }

    public static string FormatFriendlyModelName(string slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return string.Empty;
        }

        string[] parts = slug.Trim().Split('-', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i];
            if (p.Equals("gpt", StringComparison.OrdinalIgnoreCase))
            {
                parts[i] = "GPT";
            }
            else if (p.Length > 0 && char.IsLetter(p[0]))
            {
                parts[i] = char.ToUpperInvariant(p[0]) + p[1..];
            }
        }

        return string.Join('-', parts);
    }

    /// <summary>
    /// 供兼容调用与单元测试使用的纯文本 TOML 解析器（5 输出重载）。
    /// </summary>
    public static void ParseConfigToml(
        string tomlText,
        out string model,
        out string reasoningEffort,
        out string serviceTier,
        out string modelProvider,
        out string? codexCliPath)
    {
        ParseConfigToml(
            tomlText,
            out model,
            out reasoningEffort,
            out serviceTier,
            out modelProvider,
            out codexCliPath,
            out _,
            out _);
    }

    /// <summary>
    /// 状态机式零依赖 TOML 解析器：
    /// - 剥离 UTF-8 BOM；
    /// - 跟踪多行数组 [...]、内联表 {...}、多行三引号字符串 """ / '''，杜绝数组内元素被误判为 [section]；
    /// - 支持根级与子段捕获 CODEX_CLI_PATH（根级优先）；
    /// - 支持顶层 profile 与 [profiles.&lt;name&gt;] 覆盖；
    /// - 检测 openai_base_url 与 [model_providers.&lt;active&gt;] 自定义 base_url。
    /// </summary>
    public static void ParseConfigToml(
        string tomlText,
        out string model,
        out string reasoningEffort,
        out string serviceTier,
        out string modelProvider,
        out string? codexCliPath,
        out bool hasCustomBaseUrl,
        out string activeProfile)
    {
        model = string.Empty;
        reasoningEffort = "medium";
        serviceTier = "default";
        modelProvider = string.Empty;
        codexCliPath = null;
        hasCustomBaseUrl = false;
        activeProfile = string.Empty;

        if (string.IsNullOrWhiteSpace(tomlText))
        {
            return;
        }

        string cleaned = tomlText.TrimStart('\uFEFF');
        string currentSection = string.Empty;
        int bracketDepth = 0;
        int braceDepth = 0;
        char multilineQuoteChar = '\0'; // '"' for """, '\'' for '''

        string? rootCliPath = null;
        string? sectionCliPath = null;
        bool rootHasCustomBaseUrl = false;
        var profileOverrides = new Dictionary<string, ProfileOverride>(StringComparer.OrdinalIgnoreCase);
        var providerHasBaseUrl = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        using var reader = new StringReader(cleaned);
        while (reader.ReadLine() is { } rawLine)
        {
            if (multilineQuoteChar != '\0')
            {
                ConsumeMultilineStringLine(rawLine, ref multilineQuoteChar);
                continue;
            }

            // 仅在不在多行数组/内联表内时识别表头与键值
            if (bracketDepth > 0 || braceDepth > 0)
            {
                UpdateMultilineDelimiters(rawLine, ref bracketDepth, ref braceDepth, ref multilineQuoteChar);
                continue;
            }

            string line = StripTomlComment(rawLine).Trim();
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            // 识别 [table] 或 [[array_of_tables]]（需成对闭合且不含顶层 '=' 赋值）
            if (TryParseSectionHeader(line, out string parsedSection))
            {
                currentSection = parsedSection;
                continue;
            }

            int eq = FindTopLevelEquals(line);
            if (eq <= 0)
            {
                UpdateMultilineDelimiters(line, ref bracketDepth, ref braceDepth, ref multilineQuoteChar);
                continue;
            }

            string key = UnquoteTomlKey(line[..eq].Trim());
            string valRaw = line[(eq + 1)..].Trim();

            // 先检查右值是否开启了多行三引号或跨行数组/内联表
            int nextBracket = 0;
            int nextBrace = 0;
            char nextMultiQuote = '\0';
            UpdateMultilineDelimiters(valRaw, ref nextBracket, ref nextBrace, ref nextMultiQuote);
            bracketDepth = nextBracket;
            braceDepth = nextBrace;
            multilineQuoteChar = nextMultiQuote;

            // 单行标量值才做字符串解引号解析
            if (bracketDepth > 0 || braceDepth > 0 || multilineQuoteChar != '\0')
            {
                continue;
            }

            string val = UnquoteTomlString(valRaw);

            if (string.IsNullOrEmpty(currentSection))
            {
                if (key.Equals("model", StringComparison.OrdinalIgnoreCase))
                {
                    model = val;
                }
                else if (key.Equals("model_reasoning_effort", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("reasoning_effort", StringComparison.OrdinalIgnoreCase))
                {
                    reasoningEffort = val;
                }
                else if (key.Equals("service_tier", StringComparison.OrdinalIgnoreCase))
                {
                    serviceTier = val;
                }
                else if (key.Equals("model_provider", StringComparison.OrdinalIgnoreCase))
                {
                    modelProvider = val;
                }
                else if (key.Equals("profile", StringComparison.OrdinalIgnoreCase))
                {
                    activeProfile = val;
                }
                else if (key.Equals("openai_base_url", StringComparison.OrdinalIgnoreCase) && IsCustomBaseUrlValue(val))
                {
                    rootHasCustomBaseUrl = true;
                }
                else if (key.Equals("CODEX_CLI_PATH", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(val))
                {
                    rootCliPath = val;
                }
            }
            else
            {
                if (key.Equals("CODEX_CLI_PATH", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(val))
                {
                    sectionCliPath ??= val;
                }

                // 检测 [profiles.<name>]
                if (TryExtractSubTableName(currentSection, "profiles", out string profileName))
                {
                    if (!profileOverrides.TryGetValue(profileName, out var ov))
                    {
                        ov = new ProfileOverride();
                        profileOverrides[profileName] = ov;
                    }

                    if (key.Equals("model", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(val))
                        ov.Model = val;
                    else if ((key.Equals("model_reasoning_effort", StringComparison.OrdinalIgnoreCase)
                        || key.Equals("reasoning_effort", StringComparison.OrdinalIgnoreCase)) && !string.IsNullOrWhiteSpace(val))
                        ov.ReasoningEffort = val;
                    else if (key.Equals("service_tier", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(val))
                        ov.ServiceTier = val;
                    else if (key.Equals("model_provider", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(val))
                        ov.ModelProvider = val;
                    else if ((key.Equals("openai_base_url", StringComparison.OrdinalIgnoreCase)
                        || key.Equals("base_url", StringComparison.OrdinalIgnoreCase)) && IsCustomBaseUrlValue(val))
                        ov.HasCustomBaseUrl = true;
                }

                // 检测 [model_providers.<name>] 的 base_url
                if (TryExtractSubTableName(currentSection, "model_providers", out string provName)
                    && key.Equals("base_url", StringComparison.OrdinalIgnoreCase)
                    && IsCustomBaseUrlValue(val))
                {
                    providerHasBaseUrl[provName] = true;
                }
            }
        }

        // 应用激活的 [profiles.<activeProfile>] 覆盖
        bool profileCustomBase = false;
        if (!string.IsNullOrWhiteSpace(activeProfile)
            && profileOverrides.TryGetValue(activeProfile, out var activeOv))
        {
            if (!string.IsNullOrWhiteSpace(activeOv.Model)) model = activeOv.Model!;
            if (!string.IsNullOrWhiteSpace(activeOv.ReasoningEffort)) reasoningEffort = activeOv.ReasoningEffort!;
            if (!string.IsNullOrWhiteSpace(activeOv.ServiceTier)) serviceTier = activeOv.ServiceTier!;
            if (!string.IsNullOrWhiteSpace(activeOv.ModelProvider)) modelProvider = activeOv.ModelProvider!;
            profileCustomBase = activeOv.HasCustomBaseUrl;
        }

        string effectiveProviderName = string.IsNullOrWhiteSpace(modelProvider) ? "openai" : modelProvider;
        bool providerSectionCustomBase = providerHasBaseUrl.TryGetValue(effectiveProviderName, out bool pBase) && pBase;

        codexCliPath = !string.IsNullOrWhiteSpace(rootCliPath) ? rootCliPath : sectionCliPath;
        hasCustomBaseUrl = rootHasCustomBaseUrl || profileCustomBase || providerSectionCustomBase;
    }

    public static string InspectAuthModeSafely(string authPath)
    {
        if (string.IsNullOrWhiteSpace(authPath) || !File.Exists(authPath))
        {
            return "unknown";
        }

        try
        {
            using var fs = new FileStream(authPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return "unknown";
            }

            if (root.TryGetProperty("auth_mode", out var modeProp) && modeProp.ValueKind == JsonValueKind.String)
            {
                string? m = modeProp.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(m))
                {
                    return m;
                }
            }

            // 仅检查字段结构存在性，绝不读取密钥或 Token 明文
            if (root.TryGetProperty("tokens", out var tokensProp) && tokensProp.ValueKind == JsonValueKind.Object)
            {
                return "chatgpt";
            }

            if (root.TryGetProperty("OPENAI_API_KEY", out var keyProp)
                && keyProp.ValueKind == JsonValueKind.String
                && keyProp.GetStringLength() > 0)
            {
                return "api_key";
            }
        }
        catch
        {
            // 忽略权限或解析错误
        }

        return "unknown";
    }

    private string? ResolveCodexExecutableCached(string? cliPathFromConfig)
    {
        long nowTicks = DateTime.UtcNow.Ticks;
        lock (_exeCacheLock)
        {
            if (string.Equals(_cachedCliHint, cliPathFromConfig, StringComparison.OrdinalIgnoreCase)
                && (nowTicks - _cachedExeTickUtc) < ExeCacheTtl.Ticks
                && !string.IsNullOrWhiteSpace(_cachedExePath)
                && File.Exists(_cachedExePath))
            {
                return _cachedExePath;
            }
        }

        string? resolved = ResolveCodexExecutable(cliPathFromConfig);
        lock (_exeCacheLock)
        {
            _cachedCliHint = cliPathFromConfig;
            _cachedExePath = resolved;
            _cachedExeTickUtc = nowTicks;
        }

        return resolved;
    }

    public static string? ResolveCodexExecutable(string? cliPathFromConfig)
    {
        if (!string.IsNullOrWhiteSpace(cliPathFromConfig) && File.Exists(cliPathFromConfig))
        {
            return UnwrapCmdToNativeExeIfAvailable(cliPathFromConfig);
        }

        // 1. 扫描桌面客户端自带的 Codex CLI 目录（取最新版本原生 exe）
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string binRoot = Path.Combine(localAppData, "OpenAI", "Codex", "bin");
            if (Directory.Exists(binRoot))
            {
                string? latestExe = Directory.EnumerateFiles(binRoot, "codex.exe", SearchOption.AllDirectories)
                    .OrderByDescending(p =>
                    {
                        try { return File.GetLastWriteTimeUtc(p).Ticks; }
                        catch { return 0L; }
                    })
                    .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(latestExe) && File.Exists(latestExe))
                {
                    return latestExe;
                }
            }
        }
        catch
        {
            // 忽略扫描异常
        }

        // 2. 扫描系统 PATH（优先原生 codex.exe；命中 npm codex.cmd 时尝试直连同级 vendor 原生 exe）
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            string[] candidates = OperatingSystem.IsWindows()
                ? ["codex.exe", "codex.cmd", "codex.bat"]
                : ["codex"];

            string? fallbackCmd = null;
            foreach (string rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string dir = rawDir.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(dir))
                {
                    continue;
                }

                foreach (string name in candidates)
                {
                    try
                    {
                        string full = Path.Combine(dir, name);
                        if (!File.Exists(full))
                        {
                            continue;
                        }

                        string unwrapped = UnwrapCmdToNativeExeIfAvailable(full);
                        if (unwrapped.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !OperatingSystem.IsWindows())
                        {
                            return unwrapped;
                        }

                        fallbackCmd ??= unwrapped;
                    }
                    catch
                    {
                        // 忽略非法 PATH 条目
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(fallbackCmd))
            {
                return fallbackCmd;
            }
        }

        return null;
    }

    /// <summary>
    /// 当定位到 npm 包装脚本 codex.cmd / codex.bat 时，优先寻找同级 node_modules\@openai\codex 内的原生 codex.exe，
    /// 彻底规避 Windows cmd.exe 批处理层对 '=' 与引号的破坏性拆参。
    /// </summary>
    public static string UnwrapCmdToNativeExeIfAvailable(string executablePath)
    {
        if (!OperatingSystem.IsWindows()
            || (!executablePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                && !executablePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            return executablePath;
        }

        try
        {
            string? dir = Path.GetDirectoryName(executablePath);
            if (string.IsNullOrWhiteSpace(dir))
            {
                return executablePath;
            }

            string[] searchRoots =
            [
                Path.Combine(dir, "node_modules", "@openai", "codex", "vendor"),
                Path.Combine(dir, "node_modules", "@openai", "codex-win32-x64", "vendor"),
                Path.Combine(dir, "node_modules", "@openai", "codex", "bin")
            ];

            foreach (string root in searchRoots)
            {
                if (!Directory.Exists(root))
                {
                    continue;
                }

                string? nativeExe = Directory.EnumerateFiles(root, "codex.exe", SearchOption.AllDirectories)
                    .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(nativeExe) && File.Exists(nativeExe))
                {
                    return nativeExe;
                }
            }
        }
        catch
        {
            // 回退保留原脚本路径
        }

        return executablePath;
    }

    private static bool IsCustomBaseUrlValue(string val)
    {
        if (string.IsNullOrWhiteSpace(val))
        {
            return false;
        }

        string trimmed = val.Trim();
        // 忽略指向标准官方默认域名的配置
        if (trimmed.Equals("https://api.openai.com/v1", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("https://api.openai.com/v1/", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("https://chatgpt.com/backend-api/codex", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseSectionHeader(string trimmedLine, out string sectionName)
    {
        sectionName = string.Empty;
        if (!trimmedLine.StartsWith('[') || !trimmedLine.EndsWith(']'))
        {
            return false;
        }

        // [[array_of_tables]]
        bool isArrayTable = trimmedLine.StartsWith("[[", StringComparison.Ordinal)
            && trimmedLine.EndsWith("]]", StringComparison.Ordinal)
            && trimmedLine.Length > 4;

        string inner = isArrayTable
            ? trimmedLine[2..^2].Trim()
            : trimmedLine[1..^1].Trim();

        if (string.IsNullOrEmpty(inner))
        {
            return false;
        }

        // 防止行内单行数组如 ["a", "b"] 被误识别为表头（表头不含顶层逗号或 '='）
        bool inDouble = false;
        bool inSingle = false;
        bool escaped = false;
        for (int i = 0; i < inner.Length; i++)
        {
            char c = inner[i];
            if (inDouble)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inDouble = false;
            }
            else if (inSingle)
            {
                if (c == '\'') inSingle = false;
            }
            else
            {
                if (c == '"') inDouble = true;
                else if (c == '\'') inSingle = true;
                else if (c == ',' || c == '=' || c == '[' || c == ']')
                {
                    return false;
                }
            }
        }

        sectionName = inner;
        return true;
    }

    private static bool TryExtractSubTableName(string sectionName, string parentPrefix, out string subName)
    {
        subName = string.Empty;
        string prefixDot = parentPrefix + ".";
        if (!sectionName.StartsWith(prefixDot, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string rest = sectionName[prefixDot.Length..].Trim();
        if (string.IsNullOrEmpty(rest))
        {
            return false;
        }

        // 仅提取直接子表（例如 profiles.work 或 model_providers."my-proxy"），忽略更深嵌套（如 .env）
        int dot = FindTopLevelDot(rest);
        if (dot >= 0)
        {
            return false;
        }

        subName = UnquoteTomlKey(rest);
        return !string.IsNullOrWhiteSpace(subName);
    }

    private static int FindTopLevelEquals(string line)
    {
        bool inDouble = false;
        bool inSingle = false;
        bool escaped = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inDouble)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inDouble = false;
            }
            else if (inSingle)
            {
                if (c == '\'') inSingle = false;
            }
            else
            {
                if (c == '"') inDouble = true;
                else if (c == '\'') inSingle = true;
                else if (c == '=') return i;
            }
        }

        return -1;
    }

    private static int FindTopLevelDot(string text)
    {
        bool inDouble = false;
        bool inSingle = false;
        bool escaped = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inDouble)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inDouble = false;
            }
            else if (inSingle)
            {
                if (c == '\'') inSingle = false;
            }
            else
            {
                if (c == '"') inDouble = true;
                else if (c == '\'') inSingle = true;
                else if (c == '.') return i;
            }
        }

        return -1;
    }

    private static void ConsumeMultilineStringLine(string line, ref char quoteChar)
    {
        string delim = quoteChar == '"' ? "\"\"\"" : "'''";
        bool escaped = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoteChar == '"')
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (c == '\\')
                {
                    escaped = true;
                    continue;
                }
            }

            if (i + 2 < line.Length
                && line[i] == delim[0]
                && line[i + 1] == delim[1]
                && line[i + 2] == delim[2])
            {
                quoteChar = '\0';
                return;
            }
        }
    }

    private static void UpdateMultilineDelimiters(
        string rawLine,
        ref int bracketDepth,
        ref int braceDepth,
        ref char multilineQuoteChar)
    {
        bool inDouble = false;
        bool inSingle = false;
        bool escaped = false;

        for (int i = 0; i < rawLine.Length; i++)
        {
            char c = rawLine[i];
            if (multilineQuoteChar != '\0')
            {
                if (multilineQuoteChar == '"')
                {
                    if (escaped) { escaped = false; continue; }
                    if (c == '\\') { escaped = true; continue; }
                }

                if (i + 2 < rawLine.Length
                    && rawLine[i] == multilineQuoteChar
                    && rawLine[i + 1] == multilineQuoteChar
                    && rawLine[i + 2] == multilineQuoteChar)
                {
                    multilineQuoteChar = '\0';
                    i += 2;
                }
                continue;
            }

            if (inDouble)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inDouble = false;
            }
            else if (inSingle)
            {
                if (c == '\'') inSingle = false;
            }
            else
            {
                if (c == '#')
                {
                    break;
                }

                if (i + 2 < rawLine.Length && ((c == '"' && rawLine[i + 1] == '"' && rawLine[i + 2] == '"')
                    || (c == '\'' && rawLine[i + 1] == '\'' && rawLine[i + 2] == '\'')))
                {
                    multilineQuoteChar = c;
                    i += 2;
                    continue;
                }

                if (c == '"') inDouble = true;
                else if (c == '\'') inSingle = true;
                else if (c == '[') bracketDepth++;
                else if (c == ']') bracketDepth = Math.Max(0, bracketDepth - 1);
                else if (c == '{') braceDepth++;
                else if (c == '}') braceDepth = Math.Max(0, braceDepth - 1);
            }
        }
    }

    private static string StripTomlComment(string line)
    {
        bool inDouble = false;
        bool inSingle = false;
        bool escaped = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inDouble)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inDouble = false;
                }
            }
            else if (inSingle)
            {
                if (c == '\'')
                {
                    inSingle = false;
                }
            }
            else
            {
                if (c == '"')
                {
                    inDouble = true;
                }
                else if (c == '\'')
                {
                    inSingle = true;
                }
                else if (c == '#')
                {
                    return line[..i];
                }
            }
        }

        return line;
    }

    private static string UnquoteTomlKey(string rawKey)
    {
        return UnquoteTomlString(rawKey.Trim());
    }

    /// <summary>
    /// 单趟字符状态机反转义，修复链式 Replace 二次吞噬 \\\" 的 Bug。
    /// </summary>
    public static string UnquoteTomlString(string raw)
    {
        if (raw.Length < 2)
        {
            return raw;
        }

        if (raw[0] == '\'' && raw[^1] == '\'')
        {
            return raw[1..^1];
        }

        if (raw[0] == '"' && raw[^1] == '"')
        {
            string inner = raw[1..^1];
            if (!inner.Contains('\\'))
            {
                return inner;
            }

            var sb = new StringBuilder(inner.Length);
            for (int i = 0; i < inner.Length; i++)
            {
                char c = inner[i];
                if (c == '\\' && i + 1 < inner.Length)
                {
                    char next = inner[++i];
                    switch (next)
                    {
                        case '\\': sb.Append('\\'); break;
                        case '"': sb.Append('"'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        default:
                            sb.Append('\\');
                            sb.Append(next);
                            break;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }

        return raw;
    }

    private sealed class ProfileOverride
    {
        public string? Model;
        public string? ReasoningEffort;
        public string? ServiceTier;
        public string? ModelProvider;
        public bool HasCustomBaseUrl;
    }
}

internal static class JsonElementStringLengthExtensions
{
    public static int GetStringLength(this JsonElement element)
    {
        return element.ValueKind == JsonValueKind.String
            ? (element.GetString()?.Length ?? 0)
            : 0;
    }
}
