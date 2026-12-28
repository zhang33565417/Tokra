#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Tokra.Models;

namespace Tokra.Services;

/// <summary>
/// 单次复合微探针主动验真引擎：
/// - 复用本机 %USERPROFILE%\.codex 现有登录态与路由配置，通过官方 codex.exe exec --ephemeral --json 发起无痕单轮探测；
/// - 兼容 0.178.x 正式版与 0.180.x 桌面内置版 CLI（使用跨版本 -c 参数并在退码 2 时自动降级重试）；
/// - 官方通道通过 --ignore-user-config 剥离 MCP / 插件 / notify；自定义代理通道保留网关配置并用 -c 剥离 MCP / notify / plugins；
/// - 1 次调用校验真实 reasoning_output_tokens 水位与 3 项动态微逻辑陷阱，并与同档位个人满血基线对比。
/// </summary>
public sealed class CodexRouteProbeService
{
    private const int DefaultTimeoutMs = 55_000;
    private const double BaselineProbeFreshMinutes = 60.0;
    private const double DegradedLockBlockMinutes = 15.0;
    private const string InternetSettingsSubKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    private readonly CodexConfigInspector _configInspector;
    private readonly CodexHealthStore _healthStore;
    private readonly SemaphoreSlim _probeLock = new(1, 1);

    public CodexRouteProbeService(CodexConfigInspector configInspector, CodexHealthStore healthStore)
    {
        _configInspector = configInspector;
        _healthStore = healthStore;
    }

    public sealed record MicroProbeSuite(
        int Seed,
        string Prompt,
        int ExpectedA,
        string ExpectedB,
        string ExpectedC);

    public sealed record ParsedExecTelemetry(
        string ReplyText,
        long ObservedContextWindow,
        long InputTokens,
        long CachedInputTokens,
        long OutputTokens,
        long ReasoningTokens,
        bool SawReasoningItem,
        string? ErrorMessage,
        bool ReasoningReported = true);

    /// <summary>
    /// 锁定个人满血基线：
    /// - 拒绝将近期刚测出的 Degraded 异常状态锁为满血基线；
    /// - 仅采纳 60 分钟内同模型且 3/3 满血 Healthy 的主动探针数据；
    /// - 严禁将静态默认窗口猜测值固化到基线（无真实观测窗口时存 0）。
    /// </summary>
    public CodexBaselineLockOutcome LockFullBloodBaseline(
        string modelName,
        CodexPassiveHealthSummary? passive,
        CodexProbeResult? latestProbe,
        DateTimeOffset? nowOverride = null,
        string? explicitEffort = null)
    {
        DateTimeOffset now = nowOverride ?? DateTimeOffset.Now;
        CodexEffectiveConfig config = _configInspector.Inspect();
        string normModel = ModelPricingService.NormalizeModelName(ToolSource.Codex, modelName);

        string effectiveEffort = !string.IsNullOrWhiteSpace(explicitEffort)
            ? explicitEffort.Trim().ToLowerInvariant()
            : ResolveTargetEffort(normModel, config, overrideEffort: passive?.LatestObservedEffort);

        // 若未显式传入同档位最新探针，从持久化历史里兜底查找该 (model, effort) 的最近一次探针
        CodexProbeResult? matchedProbe = latestProbe;
        if (matchedProbe is null
            || !string.Equals(ModelPricingService.NormalizeModelName(ToolSource.Codex, matchedProbe.RequestedModel), normModel, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(matchedProbe.ConfiguredEffort, effectiveEffort, StringComparison.OrdinalIgnoreCase))
        {
            matchedProbe = _healthStore.GetLatestProbe(normModel, effectiveEffort) ?? matchedProbe;
        }

        bool sameModelProbe = matchedProbe is not null
            && string.Equals(ModelPricingService.NormalizeModelName(ToolSource.Codex, matchedProbe.RequestedModel), normModel, StringComparison.OrdinalIgnoreCase);

        // 若刚刚主动验真判定为严重异常（Degraded），阻止误点覆盖满血基线
        if (sameModelProbe
            && matchedProbe is { Succeeded: true, Verdict: CodexHealthLevel.Degraded } recentBad
            && string.Equals(recentBad.ConfiguredEffort, effectiveEffort, StringComparison.OrdinalIgnoreCase)
            && (now - recentBad.ProbedAt).TotalMinutes <= DegradedLockBlockMinutes)
        {
            return new CodexBaselineLockOutcome(
                Succeeded: false,
                Baseline: null,
                Message: "当前模型刚测出路由/降智异常，已拦截锁定；请恢复满血状态并重新验真后再锁定基线。");
        }

        bool useProbe = sameModelProbe
            && matchedProbe is { Succeeded: true, Verdict: CodexHealthLevel.Healthy } goodProbe
            && goodProbe.PassedChecks == goodProbe.TotalChecks
            && (now - goodProbe.ProbedAt).TotalMinutes <= BaselineProbeFreshMinutes
            && string.Equals(goodProbe.ConfiguredEffort, effectiveEffort, StringComparison.OrdinalIgnoreCase);

        // 仅使用真实观测过的上下文窗口，严禁把 GetDefaultContextWindow 静态猜测值写入持久基线
        long realWindow = 0;
        if (useProbe && matchedProbe!.ObservedContextWindow > 0)
        {
            realWindow = matchedProbe.ObservedContextWindow;
        }
        else if (passive is { LatestContextWindow: > 0 })
        {
            realWindow = passive.LatestContextWindow;
        }
        else if (passive is { BaselineContextWindow: > 0 })
        {
            realWindow = passive.BaselineContextWindow;
        }
        else
        {
            realWindow = _healthStore.GetBaselineContextWindow(normModel);
        }

        if (passive is not null && !string.IsNullOrWhiteSpace(passive.LatestObservedEffort) &&
            !string.Equals(passive.LatestObservedEffort, effectiveEffort, StringComparison.OrdinalIgnoreCase))
            passive = null;

        long refProbeReasoning = useProbe ? matchedProbe!.ReasoningTokens : 0;
        long refElapsed = useProbe ? matchedProbe!.ElapsedMs : 0;
        double refPassiveShare = passive is { RecentSampleCount: >= 2, RecentReasoningShare: > 0.01 }
            ? passive.RecentReasoningShare
            : (passive is { HistoricalReasoningShare: > 0.01 } ? passive.HistoricalReasoningShare : 0.0);

        if (!useProbe && refPassiveShare <= 0.01 && realWindow <= 0)
        {
            return new CodexBaselineLockOutcome(
                Succeeded: false,
                Baseline: null,
                Message: $"尚无 {normModel} ({effectiveEffort}) 的有效满血验真或本地思考日志，请先运行一次检测再锁定基线。");
        }

        string sourceNote = useProbe
            ? $"锁定自满血验真（{effectiveEffort} · {matchedProbe!.PassedChecks}/{matchedProbe.TotalChecks} · 思考 {matchedProbe.ReasoningTokens} tok）"
            : $"锁定自本机日志（{effectiveEffort} · 思考占比 {refPassiveShare * 100.0:0.0}%）";

        var baseline = new CodexFullBloodBaseline(
            ModelName: normModel,
            ReasoningEffort: effectiveEffort,
            SavedAt: now,
            ContextWindowTokens: realWindow,
            ReferenceProbeReasoningTokens: refProbeReasoning,
            ReferencePassiveReasoningShare: refPassiveShare,
            ReferenceElapsedMs: refElapsed,
            SourceNote: sourceNote);

        bool saved = _healthStore.SaveBaseline(baseline);
        if (!saved)
        {
            return new CodexBaselineLockOutcome(
                Succeeded: false,
                Baseline: null,
                Message: "基线文件写入失败（可能被杀毒软件瞬时占用），请稍后重试。");
        }

        return new CodexBaselineLockOutcome(
            Succeeded: true,
            Baseline: baseline,
            Message: sourceNote);
    }

    /// <summary>
    /// 异步执行一次无痕 Codex 路由与智商快检。
    /// 若已有探测进行中，则返回 null 避免并发重复消耗。
    /// </summary>
    public async Task<CodexProbeResult?> RunQuickProbeAsync(
        string? overrideModelName = null,
        long fallbackHistoricalWindow = 0,
        string? overrideEffort = null,
        CancellationToken cancellationToken = default)
    {
        if (!await _probeLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            CodexEffectiveConfig config = _configInspector.Inspect();
            string targetModel = !string.IsNullOrWhiteSpace(overrideModelName)
                ? overrideModelName.Trim()
                : (!string.IsNullOrWhiteSpace(config.Model) ? config.Model.Trim() : "gpt-5");

            string effort = ResolveTargetEffort(targetModel, config, overrideEffort);
            bool isConfigDefaultModel = !string.IsNullOrWhiteSpace(config.Model)
                && string.Equals(
                    ModelPricingService.NormalizeModelName(ToolSource.Codex, config.Model),
                    ModelPricingService.NormalizeModelName(ToolSource.Codex, targetModel),
                    StringComparison.OrdinalIgnoreCase);

            // 自定义代理或探测非当前配置模型时，不强套官方专有 service_tier=priority，防止代理返回 HTTP 400
            string serviceTier = (!config.UsesCustomRouting && isConfigDefaultModel && !string.IsNullOrWhiteSpace(config.ServiceTier))
                ? config.ServiceTier.Trim()
                : "default";

            if (string.IsNullOrWhiteSpace(config.CodexExePath) || !File.Exists(config.CodexExePath))
            {
                var missingRes = BuildFailedResult(
                    targetModel,
                    effort,
                    serviceTier,
                    config.ChannelDisplayLabel,
                    "未在本机找到 codex.exe，请确认已安装 Codex CLI 或桌面客户端。");
                _healthStore.RecordProbeResult(missingRes);
                return missingRes;
            }

            MicroProbeSuite suite = GenerateMicroProbeSuite();
            var matchedBaseline = _healthStore.GetBaseline(targetModel, effort, out bool isExactEffortBaseline);
            CodexFullBloodBaseline? exactBaseline = isExactEffortBaseline ? matchedBaseline : null;

            long lockedWin = _healthStore.GetBaselineContextWindow(targetModel);
            long baselineWindow = lockedWin > 0
                ? lockedWin
                : fallbackHistoricalWindow > 0
                    ? fallbackHistoricalWindow
                    : ModelPricingService.GetDefaultContextWindow(targetModel, "OpenAI");

            var sw = Stopwatch.StartNew();
            (bool launched, string stdout, string stderr, string? lastMessageFileText, int exitCode, string? launchError) =
                await ExecuteCodexCliWithFallbackAsync(config, targetModel, effort, serviceTier, suite.Prompt, cancellationToken)
                    .ConfigureAwait(false);
            sw.Stop();

            if (!launched)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return null;
                }

                var failRes = BuildFailedResult(
                    targetModel,
                    effort,
                    serviceTier,
                    config.ChannelDisplayLabel,
                    launchError ?? "启动 codex.exe 失败。",
                    sw.ElapsedMilliseconds);
                _healthStore.RecordProbeResult(failRes);
                return failRes;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            ParsedExecTelemetry telemetry = ParseCodexExecJsonl(stdout, lastMessageFileText);

            if (string.IsNullOrWhiteSpace(telemetry.ReplyText))
            {
                string err = !string.IsNullOrWhiteSpace(telemetry.ErrorMessage)
                    ? telemetry.ErrorMessage!
                    : ExtractReadableStderr(stderr, exitCode);
                var emptyRes = BuildFailedResult(
                    targetModel,
                    effort,
                    serviceTier,
                    config.ChannelDisplayLabel,
                    err,
                    sw.ElapsedMilliseconds);
                _healthStore.RecordProbeResult(emptyRes);
                return emptyRes;
            }

            CodexProbeResult result = EvaluateProbeResult(
                requestedModel: targetModel,
                configuredEffort: effort,
                serviceTier: serviceTier,
                channelLabel: config.ChannelDisplayLabel,
                suite: suite,
                telemetry: telemetry,
                elapsedMs: sw.ElapsedMilliseconds,
                exactEffortBaseline: exactBaseline,
                baselineContextWindow: baselineWindow);

            _healthStore.RecordProbeResult(result);
            return result;
        }
        finally
        {
            _probeLock.Release();
        }
    }

    public static string ResolveTargetEffort(string targetModel, CodexEffectiveConfig config, string? overrideEffort)
    {
        // 用户在「模型体检」页显式选定的思考档位拥有最高优先级（允许覆盖默认模型档位）
        if (!string.IsNullOrWhiteSpace(overrideEffort))
        {
            return overrideEffort.Trim().ToLowerInvariant();
        }

        bool matchesDefault = !string.IsNullOrWhiteSpace(config.Model)
            && string.Equals(
                ModelPricingService.NormalizeModelName(ToolSource.Codex, config.Model),
                ModelPricingService.NormalizeModelName(ToolSource.Codex, targetModel),
                StringComparison.OrdinalIgnoreCase);

        if (matchesDefault && !string.IsNullOrWhiteSpace(config.ReasoningEffort))
        {
            return config.ReasoningEffort.Trim().ToLowerInvariant();
        }

        return "medium";
    }

    /// <summary>
    /// 识别主流 OpenAI / Codex 推理模型家族（用于在尚未手动锁基线时捕获“推理档位思考归零”）。
    /// </summary>
    public static bool IsKnownReasoningCodexModel(string modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return false;
        }

        string m = ModelPricingService.NormalizeModelName(ToolSource.Codex, modelName).ToLowerInvariant();
        return m.StartsWith("gpt-5", StringComparison.Ordinal)
            || m.StartsWith("gpt-6", StringComparison.Ordinal)
            || m.StartsWith("o1", StringComparison.Ordinal)
            || m.StartsWith("o3", StringComparison.Ordinal)
            || m.StartsWith("o4", StringComparison.Ordinal)
            || m.Contains("codex", StringComparison.Ordinal);
    }

    /// <summary>
    /// 生成一次确定性、防缓存、防背题库的三合一动态微探针。
    /// 净问题载荷约 115 Tokens，限制输出单行 JSON 约 18 Tokens。
    /// </summary>
    public static MicroProbeSuite GenerateMicroProbeSuite(int? seed = null)
    {
        int effectiveSeed = seed ?? RandomNumberGenerator.GetInt32(100_000, int.MaxValue);
        var rng = new Random(effectiveSeed);

        // 子题 A：4 步带条件分支状态寄存器逆推（无浮点歧义、非负取模）
        int x0 = rng.Next(13, 40);
        int k1 = rng.Next(5, 20);
        int k2 = rng.Next(7, 26);
        int k3 = rng.Next(3, 22);

        int x = x0 * 3 + k1;
        x = (x % 2 != 0) ? (x + k2) : (x / 2);
        int modVal = (x * 5 - k3) % 97;
        if (modVal < 0) modVal += 97;
        int expectedA = modVal + (modVal % 7) * 4;

        // 子题 B：无重复随机串反转 + 精确 1-based 位置拼接
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        char[] pool = alphabet.ToCharArray();
        Shuffle(rng, pool);
        string rawStr = new(pool, 0, 11);
        char[] reversed = rawStr.ToCharArray();
        Array.Reverse(reversed);

        int[] posPool = [2, 3, 4, 5, 6, 7, 8, 9, 10];
        Shuffle(rng, posPool);
        int p1 = posPool[0];
        int p2 = posPool[1];
        int p3 = posPool[2];
        string expectedB = new([reversed[p1 - 1], reversed[p2 - 1], reversed[p3 - 1]]);

        // 子题 C：数学保证唯一解的三元排他逻辑消解
        string[] entities = ["Alpha", "Beta", "Gamma"];
        string[][] roleSets =
        [
            ["Amber", "Cobalt", "Jade"],
            ["North", "South", "West"],
            ["Cipher", "Pulse", "Relay"],
            ["Quartz", "Obsidian", "Topaz"]
        ];
        string[] roles = (string[])roleSets[rng.Next(roleSets.Length)].Clone();
        Shuffle(rng, entities);
        Shuffle(rng, roles);

        bool askFirst = rng.Next(2) == 0;
        string targetEntity = askFirst ? entities[0] : entities[1];
        string expectedC = askFirst ? roles[0] : roles[1];

        string[] clues =
        [
            $"{entities[0]} is not {roles[1]}",
            $"{entities[2]} is neither {roles[0]} nor {roles[1]}"
        ];
        if (rng.Next(2) == 1)
        {
            (clues[0], clues[1]) = (clues[1], clues[0]);
        }

        string[] displayRoles = (string[])roles.Clone();
        Shuffle(rng, displayRoles);

        string prompt =
            "Do not use any tools or files. Reply with ONLY one minified JSON object matching " +
            "{\"a\":<int>,\"b\":\"<3 uppercase chars>\",\"c\":\"<word>\"}. No markdown, no explanation.\n" +
            "Tasks:\n" +
            $"1) Start x={x0}. Step1: x=x*3+{k1}. Step2: if x is odd then x=x+{k2} else x=x/2. " +
            $"Step3: x=(x*5-{k3}) mod 97 (non-negative). Step4: a=x+(x mod 7)*4.\n" +
            $"2) Reverse \"{rawStr}\", then concatenate its 1-based positions {p1}, {p2}, {p3} in order as uppercase b.\n" +
            $"3) {entities[0]}, {entities[1]}, and {entities[2]} each hold a unique role among " +
            $"{displayRoles[0]}, {displayRoles[1]}, {displayRoles[2]}. Clues: {clues[0]}; {clues[1]}. " +
            $"Set c to {targetEntity}'s role.";

        return new MicroProbeSuite(effectiveSeed, prompt, expectedA, expectedB, expectedC);
    }

    /// <summary>
    /// 解析 codex exec --json 输出流（同时兼容 v2 thread/item/turn 事件与 v1 rollout event_msg/response_item 格式）。
    /// </summary>
    public static ParsedExecTelemetry ParseCodexExecJsonl(string stdoutText, string? lastMessageFileText = null)
    {
        string lastReply = string.Empty;
        long contextWindow = 0;
        long inputTokens = 0;
        long cachedInputTokens = 0;
        long outputTokens = 0;
        long reasoningTokens = -1;
        bool sawReasoningItem = false;
        string? errorMessage = null;

        if (!string.IsNullOrWhiteSpace(stdoutText))
        {
            using var reader = new StringReader(stdoutText);
            while (reader.ReadLine() is { } rawLine)
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line[0] != '{')
                {
                    continue;
                }

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    long rootWin = ReadInt64(root, "model_context_window");
                    if (rootWin <= 0) rootWin = ReadInt64(root, "context_window");
                    if (rootWin > 0) contextWindow = rootWin;

                    string type = ReadString(root, "type");

                    // 1) 错误事件
                    if (type.Equals("error", StringComparison.OrdinalIgnoreCase)
                        || type.Equals("turn.failed", StringComparison.OrdinalIgnoreCase))
                    {
                        string msg = ReadString(root, "message");
                        if (string.IsNullOrWhiteSpace(msg)
                            && root.TryGetProperty("error", out var errObj)
                            && errObj.ValueKind == JsonValueKind.Object)
                        {
                            msg = ReadString(errObj, "message");
                        }

                        if (!string.IsNullOrWhiteSpace(msg))
                        {
                            errorMessage = msg;
                        }
                    }

                    // 2) v2 item.completed / item.updated（提取 agent_message 与 reasoning）
                    if (root.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object)
                    {
                        string itemType = ReadString(item, "type");
                        if (itemType.Equals("reasoning", StringComparison.OrdinalIgnoreCase))
                        {
                            sawReasoningItem = true;
                        }
                        else if (itemType.Equals("agent_message", StringComparison.OrdinalIgnoreCase)
                            || itemType.Equals("message", StringComparison.OrdinalIgnoreCase))
                        {
                            string extracted = ExtractTextFromElement(item);
                            if (!string.IsNullOrWhiteSpace(extracted))
                            {
                                lastReply = extracted;
                            }
                        }
                    }

                    // 3) v2 turn.completed usage
                    if (root.TryGetProperty("usage", out var usageObj) && usageObj.ValueKind == JsonValueKind.Object)
                    {
                        ReadUsageInto(usageObj, ref inputTokens, ref cachedInputTokens, ref outputTokens, ref reasoningTokens);
                    }

                    // 4) v1 rollout / event_msg / response_item 格式兼容
                    if (root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object)
                    {
                        long pWin = ReadInt64(payload, "model_context_window");
                        if (pWin <= 0) pWin = ReadInt64(payload, "context_window");
                        if (pWin > 0) contextWindow = pWin;

                        string pType = ReadString(payload, "type");
                        if (type.Equals("event_msg", StringComparison.OrdinalIgnoreCase))
                        {
                            if (pType.Equals("token_count", StringComparison.OrdinalIgnoreCase)
                                && payload.TryGetProperty("info", out var info)
                                && info.ValueKind == JsonValueKind.Object)
                            {
                                long iWin = ReadInt64(info, "model_context_window");
                                if (iWin > 0) contextWindow = iWin;

                                if (info.TryGetProperty("last_token_usage", out var lastU) && lastU.ValueKind == JsonValueKind.Object)
                                {
                                    ReadUsageInto(lastU, ref inputTokens, ref cachedInputTokens, ref outputTokens, ref reasoningTokens);
                                }
                                else if (info.TryGetProperty("total_token_usage", out var totalU) && totalU.ValueKind == JsonValueKind.Object)
                                {
                                    ReadUsageInto(totalU, ref inputTokens, ref cachedInputTokens, ref outputTokens, ref reasoningTokens);
                                }
                            }
                            else if (pType.Equals("agent_message", StringComparison.OrdinalIgnoreCase))
                            {
                                string msg = ReadString(payload, "message");
                                if (!string.IsNullOrWhiteSpace(msg))
                                {
                                    lastReply = msg;
                                }
                            }
                            else if (pType.Equals("task_complete", StringComparison.OrdinalIgnoreCase))
                            {
                                string msg = ReadString(payload, "last_agent_message");
                                if (!string.IsNullOrWhiteSpace(msg))
                                {
                                    lastReply = msg;
                                }
                            }
                        }
                        else if (type.Equals("response_item", StringComparison.OrdinalIgnoreCase))
                        {
                            if (pType.Equals("reasoning", StringComparison.OrdinalIgnoreCase))
                            {
                                sawReasoningItem = true;
                            }
                            else if (pType.Equals("message", StringComparison.OrdinalIgnoreCase)
                                && ReadString(payload, "role").Equals("assistant", StringComparison.OrdinalIgnoreCase))
                            {
                                string extracted = ExtractTextFromElement(payload);
                                if (!string.IsNullOrWhiteSpace(extracted))
                                {
                                    lastReply = extracted;
                                }
                            }
                        }
                    }
                }
                catch (JsonException)
                {
                    // 忽略非 JSON 日志行
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(lastMessageFileText))
        {
            lastReply = lastMessageFileText.Trim();
        }

        return new ParsedExecTelemetry(
            ReplyText: lastReply.Trim(),
            ObservedContextWindow: contextWindow,
            InputTokens: Math.Max(0, inputTokens),
            CachedInputTokens: Math.Max(0, cachedInputTokens),
            OutputTokens: Math.Max(0, outputTokens),
            ReasoningTokens: Math.Max(0, reasoningTokens),
            SawReasoningItem: sawReasoningItem,
            ErrorMessage: errorMessage,
            ReasoningReported: reasoningTokens >= 0);
    }

    /// <summary>
    /// 结合三合一微探针客观判分 + 思考水位（无基线也可抓思考归零）+ 同档位满血基线双条件保护做出最终裁决。
    /// </summary>
    public static CodexProbeResult EvaluateProbeResult(
        string requestedModel,
        string configuredEffort,
        string serviceTier,
        string channelLabel,
        MicroProbeSuite suite,
        ParsedExecTelemetry telemetry,
        long elapsedMs,
        CodexFullBloodBaseline? exactEffortBaseline,
        long baselineContextWindow)
    {
        bool parsedJson = TryExtractProbeAnswers(telemetry.ReplyText, out string actualA, out string actualB, out string actualC);

        bool passA = parsedJson && int.TryParse(actualA, NumberStyles.Integer, CultureInfo.InvariantCulture, out int numA) && numA == suite.ExpectedA;
        bool passB = parsedJson && string.Equals(actualB.Trim(), suite.ExpectedB, StringComparison.OrdinalIgnoreCase);
        bool passC = parsedJson && string.Equals(actualC.Trim(), suite.ExpectedC, StringComparison.OrdinalIgnoreCase);

        var cases = new List<CodexProbeCaseResult>(3)
        {
            new("A", "多步状态逆推", passA, suite.ExpectedA.ToString(CultureInfo.InvariantCulture), parsedJson ? actualA : "解析失败"),
            new("B", "精确反转索引", passB, suite.ExpectedB, parsedJson ? actualB : "解析失败"),
            new("C", "三元排他消解", passC, suite.ExpectedC, parsedJson ? actualC : "解析失败")
        };

        int passed = (passA ? 1 : 0) + (passB ? 1 : 0) + (passC ? 1 : 0);
        bool explicitNoReasoning = string.Equals(configuredEffort, "none", StringComparison.OrdinalIgnoreCase);

        bool windowShrunk = baselineContextWindow >= 200_000
            && telemetry.ObservedContextWindow > 0
            && telemetry.ObservedContextWindow < baselineContextWindow * 0.70;

        bool usedBaseline = telemetry.ReasoningReported && exactEffortBaseline is { ReferenceProbeReasoningTokens: >= 12 };
        double? ratioVsBaseline = usedBaseline && telemetry.ReasoningTokens > 0
            ? (double)telemetry.ReasoningTokens / exactEffortBaseline!.ReferenceProbeReasoningTokens
            : (usedBaseline ? 0.0 : null);

        // 非 none 档位且产出有效回复时，检测是否彻底丢失思考链（不依赖必须先手动锁过基线！）
        bool confirmedZeroReasoning = telemetry.ReasoningReported && !explicitNoReasoning
            && telemetry.ReasoningTokens == 0
            && !telemetry.SawReasoningItem
            && (usedBaseline || telemetry.OutputTokens > 0);

        bool expectsReasoningModel = usedBaseline
            || exactEffortBaseline is { ReferencePassiveReasoningShare: >= 0.15 }
            || IsKnownReasoningCodexModel(requestedModel);

        // 对小基数基线加入绝对差值保护，防止 40-70 tok 区间因随机种子难度自然波动误报黄灯
        bool reasoningSignificantlyShrunk = usedBaseline
            && ratioVsBaseline.HasValue
            && ((exactEffortBaseline!.ReferenceProbeReasoningTokens >= 50
                    && ratioVsBaseline.Value < 0.35
                    && (exactEffortBaseline.ReferenceProbeReasoningTokens - telemetry.ReasoningTokens) >= 35)
                || (exactEffortBaseline.ReferenceProbeReasoningTokens >= 15
                    && telemetry.ReasoningTokens <= 5));

        CodexHealthLevel verdict;
        string headline;
        var detailParts = new List<string>(5);

        if (windowShrunk)
        {
            verdict = CodexHealthLevel.Degraded;
            headline = $"路由异常 · 窗口缩水至 {FormatWindowK(telemetry.ObservedContextWindow)}";
            detailParts.Add($"上下文窗口 {FormatWindowK(telemetry.ObservedContextWindow)} 低于基准 {FormatWindowK(baselineContextWindow)}");
        }
        else if (passed <= 1)
        {
            verdict = CodexHealthLevel.Degraded;
            headline = $"本次测试仅 {passed}/3 通过，建议复测";
            detailParts.Add($"3 项微逻辑探针仅答对 {passed} 项");
        }
        else if (!explicitNoReasoning && !telemetry.ReasoningReported && passed == 3)
        {
            verdict = CodexHealthLevel.Unknown;
            headline = "数据不足 · 3/3 通过，未报告推理用量";
            detailParts.Add("未提供推理 Token 数，无法比较推理水平");
        }
        else if (confirmedZeroReasoning)
        {
            if (expectsReasoningModel)
            {
                verdict = CodexHealthLevel.Degraded;
                headline = usedBaseline
                    ? $"路由异常 · 思考归零（满血基线 {exactEffortBaseline!.ReferenceProbeReasoningTokens} tok）"
                    : $"路由异常 · {configuredEffort} 档思考归零";
                detailParts.Add("本次明确报告推理用量为零，请在同一档位复测，单次结果无法证明模型发生切换");
            }
            else
            {
                verdict = CodexHealthLevel.Suspected;
                headline = $"未观测到思考链 · 微探针 {passed}/3 通过";
                detailParts.Add("该模型返回 0 思考 Token，请确认当前路由是否开启推理");
            }
        }
        else if (passed == 2)
        {
            verdict = CodexHealthLevel.Suspected;
            headline = "轻度波动 · 微探针 2/3 通过";
            detailParts.Add("存在 1 项逻辑/注意力失误，建议再测一次确认");
        }
        else if (reasoningSignificantlyShrunk)
        {
            verdict = CodexHealthLevel.Suspected;
            headline = $"疑似思考缩水 · 思考 {telemetry.ReasoningTokens} tok（基线 {ratioVsBaseline!.Value * 100.0:0}%）";
            detailParts.Add($"3/3 探针通过，但思考水位显著低于同档基线 {exactEffortBaseline!.ReferenceProbeReasoningTokens} tok");
        }
        else
        {
            verdict = CodexHealthLevel.Healthy;
            string thinkSnippet = telemetry.ReasoningTokens > 0
                ? $"思考 {telemetry.ReasoningTokens} tok"
                : (telemetry.SawReasoningItem ? "思考链已触发" : $"输出 {telemetry.OutputTokens} tok");
            headline = $"本次正常 · 3/3 通过 · {thinkSnippet}";
            if (usedBaseline && ratioVsBaseline.HasValue)
            {
                detailParts.Add($"思考水位达基线 {ratioVsBaseline.Value * 100.0:0}%");
            }
        }

        string elapsedText = $"耗时 {elapsedMs / 1000.0:0.0}s";
        if (exactEffortBaseline is { ReferenceElapsedMs: >= 500 } eb)
        {
            elapsedText += $"（基线 {eb.ReferenceElapsedMs / 1000.0:0.0}s）";
        }
        detailParts.Add(elapsedText);

        long uncachedIn = Math.Max(0, telemetry.InputTokens - telemetry.CachedInputTokens);
        if (telemetry.InputTokens + telemetry.OutputTokens > 0)
        {
            detailParts.Add($"新入 {uncachedIn} / 缓存 {telemetry.CachedInputTokens} / 出 {telemetry.OutputTokens} tok");
        }

        string preview = telemetry.ReplyText.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (preview.Length > 120)
        {
            preview = preview[..120] + "...";
        }

        return new CodexProbeResult(
            ProbedAt: DateTimeOffset.Now,
            RequestedModel: requestedModel,
            ConfiguredEffort: configuredEffort,
            ServiceTier: serviceTier,
            ChannelLabel: channelLabel,
            Succeeded: true,
            ErrorMessage: null,
            Verdict: verdict,
            Headline: headline,
            DetailSummary: string.Join(" · ", detailParts),
            ObservedContextWindow: telemetry.ObservedContextWindow,
            InputTokens: telemetry.InputTokens,
            CachedInputTokens: telemetry.CachedInputTokens,
            OutputTokens: telemetry.OutputTokens,
            ReasoningTokens: telemetry.ReasoningTokens,
            ElapsedMs: elapsedMs,
            PassedChecks: passed,
            TotalChecks: 3,
            Cases: cases,
            RawReplyPreview: preview,
            UsedBaselineComparison: usedBaseline,
            ReasoningRatioVsBaseline: ratioVsBaseline,
            ReasoningReported: telemetry.ReasoningReported);
    }

    /// <summary>
    /// 鲁棒提取回答中的探针 JSON：从最后一个 '}' 向前枚举所有 '{' 尝试解析包含 a/b/c 键的对象，
    /// 避免模型前置解释中含有 "{1}" 等花括号时误判解析失败。
    /// </summary>
    public static bool TryExtractProbeAnswers(string rawReply, out string a, out string b, out string c)
    {
        a = string.Empty;
        b = string.Empty;
        c = string.Empty;

        if (string.IsNullOrWhiteSpace(rawReply))
        {
            return false;
        }

        string trimmed = rawReply.Trim();
        int searchEnd = trimmed.Length - 1;

        while (searchEnd > 0)
        {
            int closeIdx = trimmed.LastIndexOf('}', searchEnd);
            if (closeIdx <= 0)
            {
                break;
            }

            int openSearch = closeIdx - 1;
            while (openSearch >= 0)
            {
                int openIdx = trimmed.LastIndexOf('{', openSearch);
                if (openIdx < 0)
                {
                    break;
                }

                string slice = trimmed.Substring(openIdx, closeIdx - openIdx + 1);
                if (TryParseProbeJsonObject(slice, out a, out b, out c))
                {
                    return true;
                }

                openSearch = openIdx - 1;
            }

            searchEnd = closeIdx - 1;
        }

        return false;
    }

    private static bool TryParseProbeJsonObject(string jsonSlice, out string a, out string b, out string c)
    {
        a = string.Empty;
        b = string.Empty;
        c = string.Empty;

        try
        {
            using var doc = JsonDocument.Parse(jsonSlice);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            bool hasA = TryGetPropertyCaseInsensitive(root, "a", out var pa);
            bool hasB = TryGetPropertyCaseInsensitive(root, "b", out var pb);
            bool hasC = TryGetPropertyCaseInsensitive(root, "c", out var pc);
            if (!hasA && !hasB && !hasC)
            {
                return false;
            }

            if (hasA)
            {
                a = pa.ValueKind == JsonValueKind.Number ? pa.GetRawText().Trim() : (pa.GetString()?.Trim() ?? string.Empty);
            }

            if (hasB)
            {
                b = pb.ValueKind == JsonValueKind.String ? (pb.GetString()?.Trim() ?? string.Empty) : pb.GetRawText().Trim('"');
            }

            if (hasC)
            {
                c = pc.ValueKind == JsonValueKind.String ? (pc.GetString()?.Trim() ?? string.Empty) : pc.GetRawText().Trim('"');
            }

            return !string.IsNullOrEmpty(a) || !string.IsNullOrEmpty(b) || !string.IsNullOrEmpty(c);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<(bool Launched, string Stdout, string Stderr, string? LastMessage, int ExitCode, string? LaunchError)>
        ExecuteCodexCliWithFallbackAsync(
            CodexEffectiveConfig config,
            string targetModel,
            string effort,
            string serviceTier,
            string prompt,
            CancellationToken outerToken)
    {
        var first = await ExecuteCodexCliAsync(
            config,
            targetModel,
            effort,
            serviceTier,
            prompt,
            minimalCompatMode: false,
            outerToken).ConfigureAwait(false);

        // 若因旧版 CLI（如 0.178.x）不识别个别标志返回退出码 2，自动降级为最小跨版本兼容参数重试一次
        if (first.Launched
            && first.ExitCode == 2
            && !outerToken.IsCancellationRequested
            && (first.Stderr.Contains("unexpected argument", StringComparison.OrdinalIgnoreCase)
                || first.Stderr.Contains("unknown flag", StringComparison.OrdinalIgnoreCase)
                || first.Stderr.Contains("unrecognized", StringComparison.OrdinalIgnoreCase)))
        {
            return await ExecuteCodexCliAsync(
                config,
                targetModel,
                effort,
                serviceTier,
                prompt,
                minimalCompatMode: true,
                outerToken).ConfigureAwait(false);
        }

        return first;
    }

    private async Task<(bool Launched, string Stdout, string Stderr, string? LastMessage, int ExitCode, string? LaunchError)>
        ExecuteCodexCliAsync(
            CodexEffectiveConfig config,
            string targetModel,
            string effort,
            string serviceTier,
            string prompt,
            bool minimalCompatMode,
            CancellationToken outerToken)
    {
        string probeDir = Path.Combine(Path.GetTempPath(), "TokraCodexProbe");
        Directory.CreateDirectory(probeDir);
        CleanupStaleReplyFiles(probeDir);
        string outFile = Path.Combine(probeDir, $"reply-{Guid.NewGuid():N}.txt");

        bool isBatchWrapper = config.CodexExePath!.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
            || config.CodexExePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

        var psi = new ProcessStartInfo
        {
            FileName = config.CodexExePath!,
            WorkingDirectory = probeDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        psi.Environment["CODEX_HOME"] = _configInspector.CodexHomeDir;
        psi.ArgumentList.Add("exec");
        psi.ArgumentList.Add("--ephemeral");
        psi.ArgumentList.Add("--json");
        psi.ArgumentList.Add("--skip-git-repo-check");
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add("read-only");
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(probeDir);
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(outFile);
        psi.ArgumentList.Add("-m");
        psi.ArgumentList.Add(targetModel);

        if (!minimalCompatMode && !isBatchWrapper)
        {
            // 使用跨版本通用 -c 覆写（兼容 0.178.x 正式版与 0.180.x 桌面版），不依赖 alpha 独有 CLI 标志
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("approval_policy=never");

            if (!string.IsNullOrWhiteSpace(effort))
            {
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add($"model_reasoning_effort={effort}");
            }

            if (!config.UsesCustomRouting)
            {
                if (!string.IsNullOrWhiteSpace(serviceTier)
                    && !serviceTier.Equals("default", StringComparison.OrdinalIgnoreCase))
                {
                    psi.ArgumentList.Add("-c");
                    psi.ArgumentList.Add($"service_tier={serviceTier}");
                }

                // 官方通道：彻底跳过用户 config.toml 里的重型 MCP / 插件 / notify，同时继续复用 auth.json 登录态
                psi.ArgumentList.Add("--ignore-user-config");
            }
            else
            {
                // 自定义代理/BaseURL 通道：保留用户路由配置，显式剥离 MCP / 外部 notify 钩子 / 插件
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("mcp_servers={}");
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("notify=[]");
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("plugins={}");
            }
        }
        else if (!minimalCompatMode && !config.UsesCustomRouting)
        {
            // 若未能解包 .cmd 批处理，避免传含 '=' 的 -c 参数被 cmd.exe 拆分
            psi.ArgumentList.Add("--ignore-user-config");
        }

        // 若进程环境未显式配置代理，自动透传 Windows 系统代理（含规范化 NO_PROXY）
        ApplyWindowsSystemProxyIfNeeded(psi);

        // 通过 stdin 传入 prompt（使用 '-' 参数），避免 Windows 命令行引号转义风险
        psi.ArgumentList.Add("-");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        timeoutCts.CancelAfter(DefaultTimeoutMs);

        Process? proc = null;
        Task<string>? stdoutTask = null;
        Task<string>? stderrTask = null;

        try
        {
            proc = new Process { StartInfo = psi };
            if (!proc.Start())
            {
                return (false, string.Empty, string.Empty, null, -1, "无法拉起 codex.exe 进程。");
            }

            // 立即先启动 stdout/stderr 异步读取，避免写 stdin 时出现管道缓冲区死锁
            stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await proc.StandardInput.WriteAsync(prompt.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
                await proc.StandardInput.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
                proc.StandardInput.Close();
            }
            catch
            {
                // 进程可能提前退出，继续读取错误流定位原因
            }

            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            string? fileReply = null;
            if (File.Exists(outFile))
            {
                try
                {
                    fileReply = await File.ReadAllTextAsync(outFile, Encoding.UTF8, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // 忽略临时文件读取异常
                }
            }

            return (true, stdout, stderr, fileReply, proc.ExitCode, null);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(proc);
            await DrainStreamTasksSafelyAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            string msg = outerToken.IsCancellationRequested
                ? "验真已取消。"
                : $"Codex 探针超时（>{DefaultTimeoutMs / 1000}s），请检查网络或代理连通性。";
            return (false, string.Empty, string.Empty, null, -1, msg);
        }
        catch (Exception ex)
        {
            TryKillProcessTree(proc);
            await DrainStreamTasksSafelyAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            return (false, string.Empty, string.Empty, null, -1, $"执行 codex.exe 失败：{ex.Message}");
        }
        finally
        {
            proc?.Dispose();
            try
            {
                if (File.Exists(outFile))
                {
                    File.Delete(outFile);
                }
            }
            catch
            {
                // 忽略临时文件清理失败
            }
        }
    }

    private static async Task DrainStreamTasksSafelyAsync(Task<string>? stdoutTask, Task<string>? stderrTask)
    {
        var pending = new List<Task>(2);
        if (stdoutTask is not null) pending.Add(stdoutTask);
        if (stderrTask is not null) pending.Add(stderrTask);
        if (pending.Count == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAny(Task.WhenAll(pending), Task.Delay(500)).ConfigureAwait(false);
        }
        catch
        {
            // 吞掉取消与流关闭异常，防止未观察异常
        }
    }

    private static void CleanupStaleReplyFiles(string probeDir)
    {
        try
        {
            DateTime cutoff = DateTime.UtcNow.AddMinutes(-15);
            foreach (string file in Directory.EnumerateFiles(probeDir, "reply-*.txt"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        File.Delete(file);
                    }
                }
                catch
                {
                    // 忽略并发占用文件
                }
            }
        }
        catch
        {
            // 忽略目录清理异常
        }
    }

    private static void TryKillProcessTree(Process? proc)
    {
        if (proc is null)
        {
            return;
        }

        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 忽略进程已退出或权限边界
        }
    }

    private static void ApplyWindowsSystemProxyIfNeeded(ProcessStartInfo psi)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HTTPS_PROXY"))
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("https_proxy"))
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HTTP_PROXY"))
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("http_proxy"))
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ALL_PROXY"))
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("all_proxy")))
        {
            return;
        }

        var (proxyUrl, noProxy) = ReadWindowsSystemProxy();
        if (string.IsNullOrWhiteSpace(proxyUrl))
        {
            return;
        }

        psi.Environment["HTTPS_PROXY"] = proxyUrl;
        psi.Environment["HTTP_PROXY"] = proxyUrl;
        if (!string.IsNullOrWhiteSpace(noProxy)
            && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NO_PROXY"))
            && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("no_proxy")))
        {
            psi.Environment["NO_PROXY"] = noProxy;
        }
    }

    [SupportedOSPlatform("windows")]
    private static (string? ProxyUrl, string? NoProxy) ReadWindowsSystemProxy()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsSubKey, writable: false);
            if (key is null)
            {
                return (null, null);
            }

            object? enabledObj = key.GetValue("ProxyEnable");
            int enabled = enabledObj switch
            {
                int i => i,
                long l => (int)l,
                _ => 0
            };
            if (enabled == 0)
            {
                return (null, null);
            }

            string? rawServer = key.GetValue("ProxyServer") as string;
            string? resolved = NormalizeWindowsProxyServer(rawServer);
            if (string.IsNullOrWhiteSpace(resolved))
            {
                return (null, null);
            }

            string? rawOverride = key.GetValue("ProxyOverride") as string;
            string? noProxy = NormalizeWindowsProxyOverride(rawOverride);
            return (resolved, noProxy);
        }
        catch
        {
            return (null, null);
        }
    }

    /// <summary>
    /// 规范化 Windows 注册表 ProxyServer 字符串（支持 "127.0.0.1:7890" 与 "http=...;https=...;socks=..."）。
    /// </summary>
    public static string? NormalizeWindowsProxyServer(string? rawProxyServer)
    {
        if (string.IsNullOrWhiteSpace(rawProxyServer))
        {
            return null;
        }

        string trimmed = rawProxyServer.Trim();
        string? candidate = null;
        string schemePrefix = "http://";

        if (trimmed.Contains('='))
        {
            string? httpsVal = null;
            string? httpVal = null;
            string? socksVal = null;

            foreach (string part in trimmed.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0 || eq >= part.Length - 1)
                {
                    continue;
                }

                string proto = part[..eq].Trim().ToLowerInvariant();
                string addr = part[(eq + 1)..].Trim();
                if (string.IsNullOrWhiteSpace(addr))
                {
                    continue;
                }

                if (proto == "https") httpsVal = addr;
                else if (proto == "http") httpVal = addr;
                else if (proto == "socks") socksVal = addr;
            }

            if (!string.IsNullOrWhiteSpace(httpsVal))
            {
                candidate = httpsVal;
            }
            else if (!string.IsNullOrWhiteSpace(httpVal))
            {
                candidate = httpVal;
            }
            else if (!string.IsNullOrWhiteSpace(socksVal))
            {
                candidate = socksVal;
                schemePrefix = "socks5://";
            }
        }
        else
        {
            candidate = trimmed;
        }

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        if (candidate.Contains("://", StringComparison.Ordinal))
        {
            return candidate;
        }

        return schemePrefix + candidate;
    }

    /// <summary>
    /// 将 Windows ProxyOverride 清洗为标准 Rust reqwest / curl 兼容的 NO_PROXY 列表：
    /// - 始终保留 localhost, 127.0.0.1, ::1；
    /// - 将 "*.corp.local" 规范为 ".corp.local"；
    /// - 过滤掉 standard NO_PROXY 不支持的后缀星号项（如 "192.168.*" / "10.*"）避免解析异常。
    /// </summary>
    public static string NormalizeWindowsProxyOverride(string? rawOverride)
    {
        var items = new List<string> { "localhost", "127.0.0.1", "::1" };
        var seen = new HashSet<string>(items, StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(rawOverride))
        {
            return string.Join(',', items);
        }

        foreach (string rawPart in rawOverride.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawPart.Equals("<local>", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string part = rawPart;
            if (part.StartsWith("*.", StringComparison.Ordinal))
            {
                part = part[1..]; // "*.corp.local" -> ".corp.local"
            }

            // 剔除剩余通配符 '*'（例如 "192.168.*" / "10.*" / "foo*bar"），防止破坏 reqwest NO_PROXY 匹配
            if (part.Contains('*') || string.IsNullOrWhiteSpace(part))
            {
                continue;
            }

            if (seen.Add(part))
            {
                items.Add(part);
            }
        }

        return string.Join(',', items);
    }

    private static CodexProbeResult BuildFailedResult(
        string model,
        string effort,
        string serviceTier,
        string channelLabel,
        string errorMessage,
        long elapsedMs = 0)
    {
        return new CodexProbeResult(
            ProbedAt: DateTimeOffset.Now,
            RequestedModel: model,
            ConfiguredEffort: effort,
            ServiceTier: serviceTier,
            ChannelLabel: channelLabel,
            Succeeded: false,
            ErrorMessage: errorMessage,
            Verdict: CodexHealthLevel.Unknown,
            Headline: "验真未完成",
            DetailSummary: errorMessage,
            ObservedContextWindow: 0,
            InputTokens: 0,
            CachedInputTokens: 0,
            OutputTokens: 0,
            ReasoningTokens: 0,
            ElapsedMs: elapsedMs,
            PassedChecks: 0,
            TotalChecks: 3,
            Cases: Array.Empty<CodexProbeCaseResult>(),
            RawReplyPreview: string.Empty,
            UsedBaselineComparison: false,
            ReasoningRatioVsBaseline: null);
    }

    private static string ExtractReadableStderr(string stderr, int exitCode)
    {
        if (!string.IsNullOrWhiteSpace(stderr))
        {
            var lines = stderr
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(l => !l.StartsWith("WARNING:", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            string candidate = lines.Length > 0 ? lines[^1] : stderr.Trim();
            if (candidate.Length > 140)
            {
                candidate = candidate[..140] + "...";
            }

            return $"codex.exe 退出码 {exitCode}：{candidate}";
        }

        return $"codex.exe 未返回有效回答（退出码 {exitCode}）。";
    }

    private static void ReadUsageInto(
        JsonElement usageObj,
        ref long inputTokens,
        ref long cachedInputTokens,
        ref long outputTokens,
        ref long reasoningTokens)
    {
        long inTok = ReadInt64(usageObj, "input_tokens");
        long cacheTok = ReadInt64(usageObj, "cached_input_tokens");
        if (cacheTok <= 0 && usageObj.TryGetProperty("input_tokens_details", out var inDetails) && inDetails.ValueKind == JsonValueKind.Object)
        {
            cacheTok = ReadInt64(inDetails, "cached_tokens");
        }

        long outTok = ReadInt64(usageObj, "output_tokens");
        static long Count(JsonElement obj, string key) =>
            obj.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.Number &&
            n.TryGetInt64(out long value) && value >= 0 ? value : -1;
        long reasTok = Math.Max(Count(usageObj, "reasoning_output_tokens"), Count(usageObj, "reasoning_tokens"));
        foreach (string key in new[] { "output_tokens_details", "completion_tokens_details" })
        {
            if (usageObj.TryGetProperty(key, out var details) && details.ValueKind == JsonValueKind.Object)
                reasTok = Math.Max(reasTok, Count(details, "reasoning_tokens"));
        }

        if (inTok > 0) inputTokens = inTok;
        if (cacheTok > 0) cachedInputTokens = cacheTok;
        if (outTok > 0) outputTokens = outTok;
        if (reasTok >= 0) reasoningTokens = reasTok;
    }

    private static string ExtractTextFromElement(JsonElement obj)
    {
        string direct = ReadString(obj, "text");
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        string msg = ReadString(obj, "message");
        if (!string.IsNullOrWhiteSpace(msg))
        {
            return msg;
        }

        if (obj.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.String)
            {
                return content.GetString() ?? string.Empty;
            }

            if (content.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind == JsonValueKind.Object)
                    {
                        string t = ReadString(part, "text");
                        if (!string.IsNullOrWhiteSpace(t))
                        {
                            sb.Append(t);
                        }
                    }
                    else if (part.ValueKind == JsonValueKind.String)
                    {
                        sb.Append(part.GetString());
                    }
                }

                return sb.ToString();
            }
        }

        return string.Empty;
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string ReadString(JsonElement obj, string propName)
    {
        return obj.TryGetProperty(propName, out var p) && p.ValueKind == JsonValueKind.String
            ? (p.GetString() ?? string.Empty)
            : string.Empty;
    }

    private static long ReadInt64(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var p))
        {
            return 0;
        }

        if (p.ValueKind == JsonValueKind.Number)
        {
            if (p.TryGetInt64(out long v)) return v;
            if (p.TryGetDouble(out double d) && !double.IsNaN(d) && !double.IsInfinity(d)) return (long)d;
        }

        return 0;
    }

    private static void Shuffle<T>(Random rng, T[] array)
    {
        for (int i = array.Length - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (array[i], array[j]) = (array[j], array[i]);
        }
    }

    private static string FormatWindowK(long tokens)
    {
        if (tokens >= 1_000_000)
        {
            return $"{tokens / 1_000_000.0:0.##}M";
        }

        return $"{tokens / 1000.0:0}K";
    }
}
