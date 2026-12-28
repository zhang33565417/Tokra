using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using Tokra.Models;

namespace Tokra.Services;

public static class UsageExport
{
    public static void Save(string path, TokenSnapshot snapshot, IReadOnlyList<ProjectDay> projects,
        IReadOnlyList<ProbePoint> probes, PeriodComparison comparison)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".csv" or ".xlsx")) throw new ArgumentException("导出文件扩展名需为 .csv 或 .xlsx");
        string temp = Path.GetFullPath(path) + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                if (ext == ".csv") WriteCsv(file, Days(snapshot));
                else WriteWorkbook(file, [
                    ("周期对比", Periods(comparison)), ("每日用量", Days(snapshot)), ("模型", Models(snapshot)),
                    ("项目每日用量", Projects(projects)), ("体检记录", Probes(probes))]);
            }
            File.Move(temp, path, overwrite: false);
        }
        finally { File.Delete(temp); }
    }

    private static IEnumerable<object?[]> Days(TokenSnapshot snapshot)
    {
        yield return ["日期", "调用", "总 Token", "新输入", "缓存读取", "缓存写入", "输出", "其中推理", "命中率 (0-1)",
            "预估 USD", "节省 USD", "Antigravity", "Codex", "dsh", "Claude Code"];
        foreach (var d in snapshot.Analytics!.RangeDailySeries)
            yield return [d.DateKey, d.Calls, d.TotalTokens, d.UncachedInputTokens, d.CacheReadTokens, d.CacheWriteTokens,
                d.OutputTokens, d.ReasoningTokens, d.CacheHitRate, d.EstimatedCostUsd, d.CacheSavedUsd,
                d.AntigravityTokens, d.CodexTokens, d.DshTokens, d.ClaudeCodeTokens];
    }

    private static IEnumerable<object?[]> Periods(PeriodComparison c)
    {
        yield return ["周期", "开始", "结束", "总 Token", "调用", "输出", "预估 USD", "节省 USD", "命中率 (0-1)"];
        foreach (var (name, p) in new[] { ("本期", c.Current), ("上期", c.Previous) })
            yield return [name, p.From.ToString("O"), p.To.ToString("O"), p.Tokens, p.Calls, p.Output,
                p.CostUsd, p.SavedUsd, p.HitRate];
    }

    private static IEnumerable<object?[]> Models(TokenSnapshot s)
    {
        yield return ["工具", "模型", "调用", "总 Token", "预估 USD", "费率来源", "节省 USD"];
        foreach (var m in s.ByModel)
            yield return [m.ToolDisplayName, m.ModelName, m.Calls, m.TotalTokens, m.EstimatedCostUsd, m.PriceSource.ToString(), m.CacheSavedUsd];
    }

    private static IEnumerable<object?[]> Projects(IReadOnlyList<ProjectDay> days)
    {
        yield return ["项目路径", "日期", "调用", "总 Token", "输出", "预估 USD"];
        foreach (var (path, d) in days)
            yield return [path, d.DateKey, d.Calls, d.TotalTokens, d.OutputTokens, d.EstimatedCostUsd];
    }

    private static IEnumerable<object?[]> Probes(IReadOnlyList<ProbePoint> probes)
    {
        yield return ["检测时间", "模型", "档位", "通道", "结果", "通过", "题数", "推理", "输出", "窗口", "耗时 ms", "连续异常"];
        foreach (var p in probes)
            yield return [p.At.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"), p.Model, p.Effort, p.Channel,
                p.Completed ? p.Level.ToString() : "失败", p.Passed, p.Checks, p.Reasoning, p.Output,
                p.Window, p.ElapsedMs, p.ConsecutiveAlerts];
    }

    private static string Value(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

    private static void WriteCsv(Stream stream, IEnumerable<object?[]> rows)
    {
        using var writer = new StreamWriter(stream, new UTF8Encoding(true));
        foreach (var row in rows)
            writer.WriteLine(string.Join(",", row.Select(v => v is string text
                ? "\"" + text.Replace("\"", "\"\"") + "\"" : Value(v))));
    }

    private static void WriteWorkbook(Stream stream, (string Name, IEnumerable<object?[]> Rows)[] tabs)
    {
        const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string package = "http://schemas.openxmlformats.org/package/2006/relationships";
        const string mime = "application/vnd.openxmlformats-officedocument.spreadsheetml";
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        void Part(string name, string xml)
        {
            using var output = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
            output.Write(xml);
        }
        string Each(Func<int, string> xml) => string.Concat(Enumerable.Range(1, tabs.Length).Select(xml));
        Part("[Content_Types].xml", "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
            "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
            $"<Override PartName=\"/xl/workbook.xml\" ContentType=\"{mime}.sheet.main+xml\"/>" +
            Each(i => $"<Override PartName=\"/xl/worksheets/sheet{i}.xml\" ContentType=\"{mime}.worksheet+xml\"/>") + "</Types>");
        Part("_rels/.rels", $"<Relationships xmlns=\"{package}\"><Relationship Id=\"rId1\" Type=\"{rel}/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
        Part("xl/workbook.xml", $"<workbook xmlns=\"{main}\" xmlns:r=\"{rel}\"><sheets>" +
            Each(i => $"<sheet name=\"{tabs[i-1].Name}\" sheetId=\"{i}\" r:id=\"rId{i}\"/>") + "</sheets></workbook>");
        Part("xl/_rels/workbook.xml.rels", $"<Relationships xmlns=\"{package}\">" +
            Each(i => $"<Relationship Id=\"rId{i}\" Type=\"{rel}/worksheet\" Target=\"worksheets/sheet{i}.xml\"/>") + "</Relationships>");

        for (int i = 0; i < tabs.Length; i++)
        {
            using var entry = zip.CreateEntry($"xl/worksheets/sheet{i + 1}.xml").Open();
            using var xml = XmlWriter.Create(entry, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
            xml.WriteStartElement("worksheet", main);
            xml.WriteStartElement("cols", main);
            xml.WriteStartElement("col", main);
            xml.WriteAttributeString("min", "1");
            xml.WriteAttributeString("max", "15");
            xml.WriteAttributeString("width", "22");
            xml.WriteAttributeString("customWidth", "1");
            xml.WriteEndElement();
            xml.WriteEndElement();
            xml.WriteStartElement("sheetData", main);
            int index = 0;
            foreach (var row in tabs[i].Rows)
            {
                if (++index > 1_048_576) throw new InvalidDataException("行数超过 Excel 限制，请缩小日期范围");
                xml.WriteStartElement("row", main);
                xml.WriteAttributeString("r", Value(index));
                for (int j = 0; j < row.Length; j++)
                {
                    object? cell = row[j];
                    if (cell is null) continue;
                    xml.WriteStartElement("c", main);
                    xml.WriteAttributeString("r", $"{(char)('A' + j)}{index}");
                    if (cell is string text)
                    {
                        xml.WriteAttributeString("t", "inlineStr");
                        xml.WriteStartElement("is", main);
                        xml.WriteElementString("t", main, text);
                        xml.WriteEndElement();
                    }
                    else xml.WriteElementString("v", main, Value(cell));
                    xml.WriteEndElement();
                }
                xml.WriteEndElement();
            }
            xml.WriteEndElement();
            xml.WriteEndElement();
        }
    }
}
