using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using LectureNotes.Core.Export;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace LectureNotes.Core.Tests;

public sealed class DocxTemplateMapTests
{
    [Fact]
    public void ExtractsIndexedCellsWithTrimmedTextAndPlaceholderFlags()
    {
        using var temp = new TemporaryDirectory();
        var path = temp.FilePath("template.docx");
        CreateTemplate(path, new W.Table(new W.TableRow(Cell("  작성자  "), Cell("{{작성자}}"), Cell(" "))),
            new W.Table(new W.TableRow(Cell("장소"))));

        var (hash, cells) = DocxTemplateMap.Extract(path);

        Assert.Equal(DocxTemplateMap.ComputeHash(path), hash);
        Assert.Matches("^[0-9A-F]{64}$", hash);
        Assert.Equal(new DocxTemplateCell[]
        {
            new(0, 0, 0, "작성자", false, false),
            new(0, 0, 1, "{{작성자}}", false, true),
            new(0, 0, 2, "", true, false),
            new(1, 0, 0, "장소", false, false)
        }, cells.ToArray());
    }

    [Fact]
    public async Task ReplacesSplitPlaceholdersAndRendersBodyInsideATable()
    {
        using var temp = new TemporaryDirectory();
        var path = temp.FilePath("template.docx");
        var output = temp.FilePath("report.docx");
        CreateTemplate(path, new W.Paragraph(new W.Run(new W.Text("제목: {{제")), new W.Run(new W.Text("목}}"))),
            new W.Table(new W.TableRow(Cell("{{작성자}}")), new W.TableRow(Cell("{{본문}}"))));
        await DocumentExporter.ExportAsync(output, Report, LectureNotes.Core.Export.DocumentFormat.Docx,
            templatePath: path, settings: new AppSettings { DefaultAuthor = "기본 작성자" });

        using var document = WordprocessingDocument.Open(output, false);
        Assert.Empty(new OpenXmlValidator().Validate(document));
        var body = document.MainDocumentPart!.Document.Body!;
        Assert.Contains("제목: 검토 회의", body.InnerText);
        var cells = body.Descendants<W.TableCell>().ToArray();
        Assert.Equal("기본 작성자", cells[0].InnerText);
        Assert.Contains("본문 내용", cells[1].InnerText);
        Assert.Single(cells[1].Descendants<W.NumberingProperties>());
        Assert.DoesNotContain("{{", body.InnerText);
        Assert.Single(body.Elements<W.Table>());
        Assert.IsType<W.SectionProperties>(body.LastChild);
    }

    [Fact]
    public async Task AppliesMappedCellsAndFillsOtherFieldsFromKoreanLabels()
    {
        using var temp = new TemporaryDirectory();
        var path = temp.FilePath("template.docx");
        var output = temp.FilePath("report.docx");
        var styled = Cell("");
        styled.TableCellProperties = new W.TableCellProperties(
            new W.Shading { Val = W.ShadingPatternValues.Clear, Fill = "EDF3FA" });
        CreateTemplate(path, new W.Table(
            new W.TableRow(Cell("업무 담당"), styled),
            new W.TableRow(Cell("장소:"), Cell("")),
            new W.TableRow(Cell("보고 내용"), Cell(""))));
        var map = new DocxTemplateMapping(DocxTemplateMap.ComputeHash(path), new Dictionary<string, CellTarget>
        {
            ["author"] = new(0, 0, 1),
            ["body"] = new(0, 2, 1)
        });
        await DocumentExporter.ExportAsync(output, Report, LectureNotes.Core.Export.DocumentFormat.Docx,
            meeting: new MeetingReportDraft { Author = "기록 작성자", Location = "회의실" }, templatePath: path,
            templateMap: map, settings: new AppSettings { DefaultAuthor = "기본 작성자" });

        using var document = WordprocessingDocument.Open(output, false);
        Assert.Empty(new OpenXmlValidator().Validate(document));
        var body = document.MainDocumentPart!.Document.Body!;
        var cells = body.Descendants<W.TableCell>().ToArray();
        Assert.Equal("업무 담당", cells[0].InnerText);
        Assert.Equal("기록 작성자", cells[1].InnerText);
        Assert.Equal("EDF3FA", cells[1].TableCellProperties!.GetFirstChild<W.Shading>()!.Fill!.Value);
        Assert.Equal("회의실", cells[3].InnerText);
        Assert.Contains("본문 내용", cells[5].InnerText);
        Assert.Single(body.Elements<W.Table>());
    }

    [Fact]
    public async Task FillsAdjacentBlankCellsAndInsertsBodyBeforeSectionProperties()
    {
        using var temp = new TemporaryDirectory();
        var path = temp.FilePath("template.docx");
        var output = temp.FilePath("report.docx");
        CreateTemplate(path, new W.Table(new W.TableRow(Cell("일시"), Cell(""), Cell("회사"), Cell("")),
            new W.TableRow(Cell("검토자"), Cell("기존 값"), Cell("참석자"), Cell(""))));
        var staleMap = new DocxTemplateMapping(new string('0', 64),
            new Dictionary<string, CellTarget> { ["body"] = new(0, 0, 1) });
        await DocumentExporter.ExportAsync(output, Report, LectureNotes.Core.Export.DocumentFormat.Docx,
            meeting: new MeetingReportDraft { DateTime = "09:00", Attendees = "김 연구원" }, templatePath: path,
            templateMap: staleMap, settings: new AppSettings { DefaultCompany = "우리 회사" });

        using var document = WordprocessingDocument.Open(output, false);
        Assert.Empty(new OpenXmlValidator().Validate(document));
        var body = document.MainDocumentPart!.Document.Body!;
        var table = body.Elements<W.Table>().First();
        Assert.Equal(new[] { "일시", "09:00", "회사", "우리 회사", "검토자", "기존 값", "참석자", "김 연구원" },
            table.Descendants<W.TableCell>().Select(cell => cell.InnerText).ToArray());
        Assert.Contains(body.Elements<W.Paragraph>(), paragraph => paragraph.InnerText == "본문 내용");
        Assert.IsType<W.SectionProperties>(body.LastChild);
    }

    [Fact]
    public async Task CachesMappingsAcrossStoreInstancesByHash()
    {
        using var temp = new TemporaryDirectory();
        var path = temp.FilePath("template-maps.json");
        var hash = new string('F', 64);
        var expected = new CellTarget(0, 1, 2);
        var calls = 0;
        Task<IReadOnlyDictionary<string, CellTarget>> Analyze(CancellationToken token)
        {
            calls++;
            return Task.FromResult<IReadOnlyDictionary<string, CellTarget>>(
                new Dictionary<string, CellTarget> { ["author"] = expected });
        }

        var first = new DocxTemplateMapStore(path).GetOrAnalyzeAsync(hash, Analyze, CancellationToken.None);
        var second = new DocxTemplateMapStore(path).GetOrAnalyzeAsync(hash, Analyze, CancellationToken.None);
        await Task.WhenAll(first, second);
        Assert.Equal(1, calls);
        var store = new DocxTemplateMapStore(path);
        Assert.Equal(expected, store.Find(hash)!.Cells["author"]);

        expected = new CellTarget(1, 2, 3);
        await store.GetOrAnalyzeAsync(hash, Analyze, CancellationToken.None, refresh: true);
        Assert.Equal(2, calls);
        Assert.Equal(expected, new DocxTemplateMapStore(path).Find(hash)!.Cells["author"]);
    }

    private static FinalReport Report => new() { Style = ReportStyle.Partnering, Markdown = "# 검토 회의\n\n- 본문 내용" };

    private static W.TableCell Cell(string text) => new(new W.Paragraph(new W.Run(new W.Text(text))));

    private static void CreateTemplate(string path, params OpenXmlElement[] content)
    {
        using var document = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var body = new W.Body(content);
        foreach (var table in body.Descendants<W.Table>())
        {
            var columns = table.Elements<W.TableRow>().Max(row => row.Elements<W.TableCell>().Count());
            table.PrependChild(new W.TableGrid(Enumerable.Range(0, columns).Select(_ => new W.GridColumn())));
            table.PrependChild(new W.TableProperties());
        }
        body.Append(new W.SectionProperties());
        document.AddMainDocumentPart().Document = new W.Document(body);
    }
}
