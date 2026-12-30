using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Validation;
using FinalCheck.Core.Comparisons;

namespace FinalCheck.Documents.Tests;

public sealed class ComparisonReportTests
{
    private static ComparisonExportData Sample(bool filtered)
    {
        var file = new ComparisonFile("合同.docx", "合同.docx", 1, DateTimeOffset.UnixEpoch, "hash");
        var record = new ComparisonRecord(2, Guid.NewGuid(), file with { Name = "基准.docx" }, file, Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UnixEpoch, new Dictionary<string, ComparisonReviewState>
            {
                ["a"] = ComparisonReviewState.Confirmed, ["b"] = ComparisonReviewState.Ignored, ["c"] = ComparisonReviewState.Unresolved
            });
        var change = new ComparisonChangeItem("a", ComparisonChangeKind.TextReplace, "p", "p", null, null,
            "=1+1", "+60日", [], null, ["r"], ["c"], [], ComparisonConfidenceLevel.Low, ["Ambiguous"]);
        var row = new ComparisonExportRow(change, "文字修改", "正文第 1 段", "字号：12 → 10", "王：核实付款", "Word 插入修订：60日");
        var second = row with { Change = change with { ChangeId = "b", BaselineText = "-30", CurrentText = "@新" }, Type = "字符格式" };
        var third = row with { Change = change with { ChangeId = "c", BaselineText = "\t=2", CurrentText = "\r=3" }, Location = "正文第 2 段" };
        return new(record, filtered ? ComparisonExportScope.Filtered : ComparisonExportScope.All,
            filtered ? "状态 已审阅 · 搜索「付款」" : "无", "忽略标点", 3,
            [new("归并一", change.Kind, "", "", ["a", "b"])], filtered ? [row] : [row, second, third], "部分匹配需人工确认。");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExcelValidatesAndPreservesLiteralCellsAndScope(bool filtered)
    {
        var data = Sample(filtered);
        using var stream = new MemoryStream(ComparisonReport.Excel(data));
        using var file = SpreadsheetDocument.Open(stream, false);
        Assert.Empty(new OpenXmlValidator().Validate(file).Select(e => e.Description));
        var book = file.WorkbookPart!;
        string[][] ReadSheet(string name)
        {
            var sheet = book.Workbook!.Descendants<Sheet>().Single(s => s.Name == name);
            var worksheet = ((WorksheetPart)book.GetPartById(sheet.Id!)).Worksheet!;
            Assert.Empty(worksheet.Descendants<CellFormula>());
            return worksheet.Descendants<Row>().Select(r => r.Elements<Cell>().Select(c =>
            {
                Assert.Equal(CellValues.InlineString, c.DataType!.Value);
                return c.InlineString!.InnerText;
            }).ToArray()).ToArray();
        }
        var summary = ReadSheet("摘要").ToDictionary(r => r[0], r => r[1]);
        Assert.Equal("基准.docx", summary["基准合同"]);
        Assert.Equal("合同.docx", summary["当前合同"]);
        Assert.Equal("1970-01-01 00:00:00 +00:00", summary["比对时间"]);
        Assert.Equal(filtered ? "当前筛选结果" : "全部修改项", summary["导出范围"]);
        Assert.Equal(data.Filters, summary["筛选条件"]);
        Assert.Equal("忽略标点", summary["忽略规则"]);
        Assert.Equal("3", summary["原始总变化"]);
        Assert.Equal(filtered ? "总变化 1 · 未处理 0 · 已审阅 1 · 忽略 0" : "总变化 3 · 未处理 1 · 已审阅 1 · 忽略 1", summary["本次导出"]);
        Assert.Equal("已审阅仅表示人工查看，不代表接受或采纳合同修改", summary["声明"]);
        var rows = ReadSheet("修改明细");
        Assert.Equal(filtered ? 2 : 4, rows.Length);
        Assert.Equal(["1", "文字修改", "已审阅", "正文第 1 段", "低，请人工确认", "归并一", "=1+1", "+60日",
            "字号：12 → 10", "王：核实付款", "Word 插入修订：60日", "Ambiguous", "a"], rows[1]);
        if (!filtered)
        {
            Assert.Equal("忽略", rows[2][2]);
            Assert.Equal("-30", rows[2][6]); Assert.Equal("@新", rows[2][7]);
            Assert.Equal("\t=2", rows[3][6]); Assert.Equal("\r=3", rows[3][7]);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DescriptionGroupsParagraphsAndPreservesEvidence(bool markdown)
    {
        var data = Sample(false);
        var text = ComparisonReport.Describe(data, markdown);
        Assert.Equal(text, ComparisonReport.Describe(data, markdown));
        Assert.StartsWith(markdown ? "# 合同修改说明" : "合同修改说明", text, StringComparison.Ordinal);
        Assert.Contains("修改概况：文字修改 1 处、字符格式 1 处", text);
        foreach (var expected in new[] { "基准.docx", "合同.docx", "已审阅", "忽略标点", "归并一", "原文：=1+1", "现文：+60日",
            "字号：12 → 10", "王：核实付款", "Word 插入修订：60日", "Ambiguous", "低，请人工确认", "审阅状态：忽略" })
            Assert.Contains(expected, text);
        Assert.True(text.IndexOf("原文：=1", StringComparison.Ordinal) < text.IndexOf("原文：-30", StringComparison.Ordinal));
        Assert.True(text.IndexOf("原文：-30", StringComparison.Ordinal) < text.IndexOf("正文第 2 段", StringComparison.Ordinal));
        var filtered = ComparisonReport.Describe(Sample(true), markdown);
        Assert.DoesNotContain("-30", filtered); Assert.Contains("搜索「付款」", filtered);
    }

    [Fact]
    public void LongCellContinuesWithoutSplittingUnicode()
    {
        var data = Sample(true);
        var value = new string('甲', 32766) + "😀尾";
        var row = data.Rows[0] with { Change = data.Rows[0].Change with { CurrentText = value } };
        using var stream = new MemoryStream(ComparisonReport.Excel(data with { Rows = [row] }));
        using var file = SpreadsheetDocument.Open(stream, false);
        var sheet = file.WorkbookPart!.WorksheetParts.Single(p => p.Worksheet!.Descendants<Cell>().First().InnerText == "序号");
        var rows = sheet.Worksheet!.Descendants<Row>().Skip(1).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Equal(value, string.Concat(rows.Select(r => r.Elements<Cell>().ElementAt(7).InnerText)));
    }
}
