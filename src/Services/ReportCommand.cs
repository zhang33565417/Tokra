using System.Globalization;
using System.Text.Json;
using Tokra.Models;

namespace Tokra.Services;

internal static class ReportCommand
{
    public static int Run(string[] args, JsonSerializerOptions json)
    {
        try
        {
            var options = AnalysisOptions.Load();
            if (options.Warning != null) throw new InvalidDataException(options.Warning);
            var paths = options.ResolvePaths();
            var service = new TokenAggregatorService(paths, null, options);
            DateOnly today = DateOnly.FromDateTime(DateTime.Now);
            DateOnly from = today, to = today;
            ToolSource? tool = null;
            string? export = null;
            bool diagnostics = false;
            for (int i = 0; i < args.Length; i++)
            {
                string Value()
                {
                    if (++i >= args.Length || args[i].StartsWith("--")) throw new ArgumentException("缺少参数值");
                    return args[i];
                }
                switch (args[i].ToLowerInvariant())
                {
                    case "--report-json": break;
                    case "--sources": diagnostics = true; break;
                    case "--export": export = Value(); break;
                    case "--from": from = DateOnly.ParseExact(Value(), "yyyy-MM-dd", CultureInfo.InvariantCulture); break;
                    case "--to": to = DateOnly.ParseExact(Value(), "yyyy-MM-dd", CultureInfo.InvariantCulture); break;
                    case "--tool":
                        if (!Enum.TryParse(Value(), true, out ToolSource source) || !Enum.IsDefined(source))
                            throw new ArgumentException("工具需为 Codex、Antigravity、Dsh 或 ClaudeCode");
                        tool = source;
                        break;
                    default: throw new ArgumentException($"未知选项 {args[i]}");
                }
            }
            if (to < from || to > today || from.DayNumber <= to.DayNumber - from.DayNumber)
                throw new ArgumentException("请检查起止日期及上一个对比周期，结束日期不能晚于今天");
            if (diagnostics && export != null) throw new ArgumentException("--sources 与 --export 不能同时使用");
            var current = service.RefreshAsync(TimeRangePreset.Today, tool).GetAwaiter().GetResult();
            if (diagnostics)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { paths, current.Diagnostics, current.Warnings }, json));
                return 0;
            }
            var period = service.QueryPeriod(from, to, tool);
            var week = service.Compare(today.AddDays(-6), today, tool);
            var day = service.Compare(today, today, tool);
            var comparison = service.Compare(from, to, tool);
            var projects = service.ProjectTrend(from, to, tool: tool);
            var probes = ProbePoint.History(new CodexHealthStore().GetRecentProbes())
                .Where(p => (tool == null || tool == ToolSource.Codex) &&
                    DateOnly.FromDateTime(p.At.LocalDateTime) >= from && DateOnly.FromDateTime(p.At.LocalDateTime) <= to)
                .ToArray();
            if (export == null)
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    period, comparison, todayVsYesterday = day, last7VsPrevious7 = week, projects, probes
                }, json));
            }
            else
            {
                UsageExport.Save(export, period, projects, probes, comparison);
                Console.WriteLine(Path.GetFullPath(export));
                foreach (string warning in period.Warnings) Console.Error.WriteLine(warning);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Tokra: {ex.Message}");
            return 1;
        }
    }
}
