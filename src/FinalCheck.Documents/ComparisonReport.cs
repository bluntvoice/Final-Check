using System.Globalization;
using System.Text;
using System.Xml;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using FinalCheck.Core.Comparisons;

namespace FinalCheck.Documents;

public static class ComparisonReport
{
    private static readonly string[] Headers =
    [
        "序号", "修改类型", "审阅状态", "位置", "匹配可信度", "归并组", "原文", "现文", "格式差异明细",
        "批注", "Word 修订", "技术诊断提示", "修改项 ID"
    ];

    private static IEnumerable<string[]> Summary(ComparisonExportData data)
    {
        var record = data.Record;
        yield return ["基准合同", record.BaselineFile.Name];
        yield return ["当前合同", record.CurrentFile.Name];
        yield return ["比对时间", record.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture)];
        yield return ["导出范围", data.Scope == ComparisonExportScope.All ? "全部修改项" : "当前筛选结果"];
        yield return ["筛选条件", data.Filters];
        yield return ["忽略规则", data.IgnoreRules];
        yield return ["原始总变化", data.TotalChanges.ToString(CultureInfo.InvariantCulture)];
        yield return ["本次导出", Statistics(data.Rows.Select(r => record.ReviewStates[r.Change.ChangeId]))];
        yield return ["声明", "已审阅仅表示人工查看，不代表接受或采纳合同修改"];
        if (data.Diagnostics.Length > 0) yield return ["解析与匹配提示", data.Diagnostics];
    }

    private static string Statistics(IEnumerable<ComparisonReviewState> states)
    {
        var counts = states.CountBy(state => state).ToDictionary();
        return $"总变化 {counts.Values.Sum()} · 未处理 {counts.GetValueOrDefault(ComparisonReviewState.Unresolved)} · 已审阅 {counts.GetValueOrDefault(ComparisonReviewState.Confirmed)} · 忽略 {counts.GetValueOrDefault(ComparisonReviewState.Ignored)}";
    }

    private static IEnumerable<string[]> Details(ComparisonExportData data)
    {
        var groups = data.Groups.SelectMany(g => g.ChangeIds.Select(id => (id, g.GroupId))).ToLookup(x => x.id, x => x.GroupId);
        var number = 0;
        foreach (var row in data.Rows)
        {
            var item = row.Change;
            var review = data.Record.ReviewStates[item.ChangeId] switch
            {
                ComparisonReviewState.Confirmed => "已审阅",
                ComparisonReviewState.Ignored => "忽略",
                _ => "未处理"
            };
            var confidence = item.MatchConfidence switch
            {
                ComparisonConfidenceLevel.Exact => "精确",
                ComparisonConfidenceLevel.High => "高",
                ComparisonConfidenceLevel.Medium => "中，请人工确认",
                ComparisonConfidenceLevel.Low => "低，请人工确认",
                _ => "未提供"
            };
            yield return
            [
                (++number).ToString(CultureInfo.InvariantCulture), row.Type, review, row.Location, confidence,
                string.Join("、", groups[item.ChangeId]), item.BaselineText, item.CurrentText, row.Formats,
                row.Comments, row.Revisions, string.Join("、", item.DiagnosticCodes), item.ChangeId
            ];
        }
    }

    public static string Describe(ComparisonExportData data, bool markdown)
    {
        ArgumentNullException.ThrowIfNull(data);
        var text = new StringBuilder(markdown ? "# 合同修改说明\n\n" : "合同修改说明\n\n");
        // Indent every line of document content as a literal block, including embedded HTML and links.
        void Field(string label, string value)
        {
            if (markdown) text.Append("    ");
            text.Append(label).Append('：').Append(markdown ? value.ReplaceLineEndings("\n    ") : value).Append('\n');
        }
        foreach (var pair in Summary(data)) Field(pair[0], pair[1]);
        if (data.Rows.Count == 0) text.Append("\n本范围内没有修改项。\n");
        foreach (var location in Details(data).GroupBy(row => row[3]))
        {
            text.Append(markdown ? "\n## " : "\n").Append(location.Key).Append("\n\n");
            Field("修改概况", string.Join("、", location.GroupBy(r => r[1]).Select(g => $"{g.Key} {g.Count()} 处")));
            foreach (var row in location)
            {
                text.Append('\n');
                for (var i = 0; i < row.Length; i++)
                {
                    if (i == 3) continue;
                    if (row[i].Length > 0) Field(Headers[i], row[i]);
                    else if (i is 6 or 7) Field(Headers[i], "（空）");
                }
            }
        }
        return text.ToString();
    }

    public static byte[] Excel(ComparisonExportData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        using var stream = new MemoryStream();
        using (var package = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook))
        {
            var book = package.AddWorkbookPart();
            var sheets = new Sheets();
            book.Workbook = new Workbook(sheets);
            var styles = book.AddNewPart<WorkbookStylesPart>();
            styles.Stylesheet = new Stylesheet(
                new Fonts(new Font(), new Font(new Bold())),
                new Fills(new Fill(new PatternFill { PatternType = PatternValues.None }),
                    new Fill(new PatternFill { PatternType = PatternValues.Gray125 })),
                new Borders(new Border()),
                new CellStyleFormats(new CellFormat()),
                new CellFormats(CellStyle(0), CellStyle(1)));
            AddSheet("摘要", [20, 85], Summary(data), false);
            AddSheet("修改明细", [9, 16, 13, 38, 19, 24, 48, 48, 35, 34, 34, 28, 26], Details(data).Prepend(Headers), true);

            void AddSheet(string name, int[] widths, IEnumerable<string[]> rows, bool details)
            {
                var part = book.AddNewPart<WorksheetPart>();
                sheets.Append(new Sheet { Id = book.GetIdOfPart(part), SheetId = (uint)sheets.ChildElements.Count + 1, Name = name });
                using var output = part.GetStream(FileMode.Create, FileAccess.Write);
                // Literal CR must survive XML newline normalization on read-back.
                using var writer = XmlWriter.Create(output, new XmlWriterSettings { NewLineHandling = NewLineHandling.Entitize });
                var ns = new Worksheet().NamespaceUri;
                writer.WriteStartElement("x", "worksheet", ns);
                new Columns(widths.Select((w, i) => new Column
                    { Min = (uint)i + 1, Max = (uint)i + 1, Width = w, CustomWidth = true })).WriteTo(writer);
                writer.WriteStartElement("x", "sheetData", ns);
                var first = true;
                var count = 0;
                foreach (var row in rows)
                {
                    var offset = new int[row.Length];
                    var continued = false;
                    do
                    {
                        if (++count > 1048576) throw new InvalidOperationException("Excel row limit exceeded.");
                        writer.WriteStartElement("x", "row", ns);
                        for (var i = 0; i < row.Length; i++)
                        {
                            var value = continued && i == 0 ? row[0] + "（续）" : Chunk(row[i], ref offset[i]);
                            // Never infer a type from content or create a formula, even for leading control characters.
                            new Cell(new InlineString(new Text(value) { Space = SpaceProcessingModeValues.Preserve }))
                                { DataType = CellValues.InlineString, StyleIndex = (details ? first : i == 0) ? 1u : 0u }.WriteTo(writer);
                        }
                        writer.WriteEndElement();
                        first = false;
                        continued = true;
                    } while (row.Where((value, i) => offset[i] < value.Length).Any());
                }
                writer.WriteEndElement();
                writer.WriteEndElement();
            }
        }
        return stream.ToArray();
    }

    private static CellFormat CellStyle(uint font) => new(new Alignment { WrapText = true, Vertical = VerticalAlignmentValues.Top })
        { FontId = font, ApplyFont = true, ApplyAlignment = true };

    private static string Chunk(string value, ref int offset)
    {
        var length = Math.Min(32767, value.Length - offset);
        if (length == 32767 && char.IsHighSurrogate(value[offset + length - 1])) length--;
        var chunk = value.Substring(offset, length);
        offset += length;
        return chunk;
    }
}
