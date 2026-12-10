using System.Text.Json;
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
        }, DocxTemplateMapping.CurrentSchemaVersion);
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
    public async Task FillsAdjacentValuesAndInsertsBodyBeforeSectionProperties()
    {
        using var temp = new TemporaryDirectory();
        var path = temp.FilePath("template.docx");
        var output = temp.FilePath("report.docx");
        CreateTemplate(path, new W.Table(new W.TableRow(Cell("일시"), Cell(""), Cell("회사"), Cell("")),
            new W.TableRow(Cell("검토자"), Cell("기존 값"), Cell("참석자"), Cell(""))));
        var staleMap = new DocxTemplateMapping(new string('0', 64),
            new Dictionary<string, CellTarget> { ["body"] = new(0, 0, 1) }, DocxTemplateMapping.CurrentSchemaVersion);
        await DocumentExporter.ExportAsync(output, Report, LectureNotes.Core.Export.DocumentFormat.Docx,
            meeting: new MeetingReportDraft { DateTime = "09:00", Attendees = "연구 담당" }, templatePath: path,
            templateMap: staleMap, settings: new AppSettings { DefaultCompany = "우리 회사" });

        using var document = WordprocessingDocument.Open(output, false);
        Assert.Empty(new OpenXmlValidator().Validate(document));
        var body = document.MainDocumentPart!.Document.Body!;
        var table = body.Elements<W.Table>().First();
        Assert.Equal(new[] { "일시", "09:00", "회사", "우리 회사", "검토자", "", "참석자", "연구 담당" },
            table.Descendants<W.TableCell>().Select(cell => cell.InnerText).ToArray());
        Assert.Contains(body.Elements<W.Paragraph>(), paragraph => paragraph.InnerText == "본문 내용");
        Assert.IsType<W.SectionProperties>(body.LastChild);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ReplacesCompletedTemplateValuesAndKeepsReportInsideTheTable(bool useMapping, bool hasBodyCell)
    {
        using var temp = new TemporaryDirectory();
        var path = temp.FilePath("template.docx");
        var output = temp.FilePath("report.docx");
        var oldTitle = new W.TableCell(new W.Paragraph(
            new W.Run(new W.RunProperties(new W.Bold()), new W.Text("이전 주제"))));
        var oldDetails = Cell("이전 상세 첫 문단");
        oldDetails.Descendants<W.Run>().Single().RunProperties =
            new W.RunProperties(new W.Bold(), new W.Italic(), new W.FontSize { Val = "24" });
        oldDetails.Append(new W.Paragraph(new W.Run(new W.Text("이전 상세 둘째 문단"))));
        CreateTemplate(path, new W.Table(
            new W.TableRow(Cell("회의록")),
            new W.TableRow(Cell("주제"), oldTitle),
            new W.TableRow(Cell("작성자/검수자"), Cell("이전 작성 및 검수")),
            new W.TableRow(Cell("날짜시간"), Cell("이전 날짜")),
            new W.TableRow(Cell("장소"), Cell("이전 장소")),
            new W.TableRow(Cell("회의내용 (요약)")),
            new W.TableRow(Cell("이전 요약")),
            new W.TableRow(Cell(hasBodyCell ? "상세 진행 내용" : "토론내용")),
            new W.TableRow(oldDetails),
            new W.TableRow(new W.TableCell(new W.Paragraph(
                new W.SimpleField(new W.Run(new W.Text("페이지 번호"))) { Instruction = "PAGE" })))));
        var map = new DocxTemplateMapping(DocxTemplateMap.ComputeHash(path), new Dictionary<string, CellTarget>
        {
            ["title"] = new(0, 1, 1),
            ["authorReviewer"] = new(0, 2, 1),
            ["dateTime"] = new(0, 3, 1),
            ["location"] = new(0, 4, 1),
            ["summary"] = new(0, 6, 0),
            [hasBodyCell ? "body" : "discussion"] = new(0, 8, 0),
            ["company"] = new(0, 0, 0),
            ["counterparty"] = new(0, 9, 0)
        }, DocxTemplateMapping.CurrentSchemaVersion);
        await DocumentExporter.ExportAsync(output, Report with { Style = ReportStyle.Meeting },
            LectureNotes.Core.Export.DocumentFormat.Docx, new MeetingReportDraft
            {
                Author = "작성 담당", Reviewer = "검수 담당", Summary = "- **새 요약**\n- 검토 사항",
                Discussion = "- 본문 내용\n- 후속 논의"
            }, templatePath: path, templateMap: useMapping ? map : null);

        using var document = WordprocessingDocument.Open(output, false);
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(document));
        var body = document.MainDocumentPart!.Document.Body!;
        var rows = Assert.Single(body.Elements<W.Table>()).Elements<W.TableRow>().ToArray();
        Assert.Equal("회의록", rows[0].InnerText);
        Assert.Equal("검토 회의", rows[1].Elements<W.TableCell>().Last().InnerText);
        Assert.Single(rows[1].Descendants<W.Bold>());
        Assert.Equal("작성자/검수자작성 담당 / 검수 담당", rows[2].InnerText);
        Assert.Empty(rows[3].Elements<W.TableCell>().Last().InnerText);
        Assert.Empty(rows[4].Elements<W.TableCell>().Last().InnerText);
        Assert.Equal(2, rows[6].Descendants<W.NumberingProperties>().Count());
        Assert.Contains("새 요약", rows[6].InnerText);
        Assert.Contains("본문 내용", rows[8].InnerText);
        Assert.Equal("페이지 번호", Assert.Single(rows[9].Descendants<W.SimpleField>()).InnerText);
        var bodyRun = Assert.Single(body.Descendants<W.Run>(), run => run.InnerText == "본문 내용");
        Assert.Null(bodyRun.RunProperties?.Bold);
        Assert.Null(bodyRun.RunProperties?.Italic);
        Assert.Equal("18", bodyRun.RunProperties?.FontSize?.Val?.Value);
        Assert.DoesNotContain("이전", body.InnerText);
        Assert.Empty(body.Elements<W.Paragraph>());
        Assert.All(body.Descendants<W.TableCell>(), cell => Assert.IsType<W.Paragraph>(cell.LastChild));
    }

    [Theory]
    [InlineData(true, "할 일 목록")]
    [InlineData(false, "할 일 목록")]
    [InlineData(true, "실행 과제")]
    [InlineData(false, "액션 아이템")]
    public async Task ReplacesAllSampleActionItemsAndKeepsDetailsFormatting(bool hasFollowUps, string actionHeader)
    {
        using var temp = new TemporaryDirectory();
        var path = temp.FilePath("template.docx");
        var output = temp.FilePath("report.docx");
        var firstNumber = Cell("1");
        firstNumber.TableCellProperties = new W.TableCellProperties(
            new W.TableCellWidth { Width = "750", Type = W.TableWidthUnitValues.Dxa });
        firstNumber.GetFirstChild<W.Paragraph>()!.ParagraphProperties =
            new W.ParagraphProperties(new W.Justification { Val = W.JustificationValues.Center });
        var oldTask = StyledCell("이전 할 일 1");
        oldTask.Append(new W.Paragraph(new W.Run(new W.Text("이전 추가 문단"))));
        CreateTemplate(path, new W.Table(
            new W.TableRow(Cell(actionHeader), Cell("담당자"), Cell("기한")),
            new W.TableRow(firstNumber, oldTask, Cell("이전 담당 1"), Cell("이전 기한 1")),
            new W.TableRow(Cell("2"), Cell("이전 할 일 2"), Cell("이전 담당 2"), Cell("이전 기한 2")),
            new W.TableRow(Cell("3"), Cell("이전 할 일 3"), Cell("이전 담당 3"), Cell("이전 기한 3")),
            new W.TableRow(StyledCell("상세 진행 내용"), StyledCell("이전 상세 내용"))));
        var mapping = new DocxTemplateMapping(DocxTemplateMap.ComputeHash(path),
            new Dictionary<string, CellTarget> { ["body"] = new(0, 4, 1), ["followUps"] = new(0, 1, 1) },
            DocxTemplateMapping.CurrentSchemaVersion);
        var report = new FinalReport { Style = ReportStyle.Meeting, Markdown = "## 새 소제목\n\n- 일반 항목\n- **강조 항목**" };
        await DocumentExporter.ExportAsync(output, report, LectureNotes.Core.Export.DocumentFormat.Docx,
            meeting: new MeetingReportDraft
            {
                FollowUps = hasFollowUps
                    ? [new(Guid.NewGuid(), "새 할 일 1", "새 담당 1", "12/10"),
                        new(Guid.NewGuid(), "새 할 일 2", "새 담당 2", "12/11")]
                    : []
            }, templatePath: path, templateMap: hasFollowUps ? mapping : null);

        using var document = WordprocessingDocument.Open(output, false);
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(document));
        var body = document.MainDocumentPart!.Document.Body!;
        var rows = Assert.Single(body.Elements<W.Table>()).Elements<W.TableRow>().ToArray();
        Assert.Equal(new[] { actionHeader, "담당자", "기한" }, CellValues(rows[0]));
        Assert.Equal(hasFollowUps ? 4 : 3, rows.Length);
        if (hasFollowUps)
        {
            Assert.Equal(new[] { "1", "새 할 일 1", "새 담당 1", "12/10" }, CellValues(rows[1]));
            Assert.Equal(new[] { "2", "새 할 일 2", "새 담당 2", "12/11" }, CellValues(rows[2]));
        }
        else
            Assert.Equal(new[] { "", "", "", "" }, CellValues(rows[1]));

        foreach (var row in rows[1..^1])
        {
            var cells = row.Elements<W.TableCell>().ToArray();
            Assert.Equal("750", cells[0].TableCellProperties?.TableCellWidth?.Width?.Value);
            Assert.Equal(W.JustificationValues.Center, cells[0].GetFirstChild<W.Paragraph>()!.ParagraphProperties?.Justification?.Val?.Value);
            Assert.Single(cells[1].Elements<W.Paragraph>());
            Assert.Empty(cells[1].Descendants<W.Bold>());
        }
        Assert.DoesNotContain("이전", body.InnerText);

        var details = rows[^1].Elements<W.TableCell>().Last();
        Assert.Equal("상세 진행 내용", rows[^1].Elements<W.TableCell>().First().InnerText);
        var runs = details.Descendants<W.Run>().ToDictionary(run => run.InnerText);
        Assert.Null(runs["일반 항목"].RunProperties?.Bold);
        Assert.Equal("18", runs["일반 항목"].RunProperties?.FontSize?.Val?.Value);
        Assert.Equal("맑은 고딕", runs["일반 항목"].RunProperties?.RunFonts?.EastAsia?.Value);
        Assert.NotNull(runs["새 소제목"].RunProperties?.Bold);
        Assert.NotNull(runs["강조 항목"].RunProperties?.Bold);

        static W.TableCell StyledCell(string text) => new(new W.Paragraph(
            new W.Run(new W.RunProperties(new W.Bold(), new W.FontSize { Val = "24" }), new W.Text(text))));
        static string[] CellValues(W.TableRow row) => row.Elements<W.TableCell>().Select(cell => cell.InnerText).ToArray();
    }

    [Fact]
    public async Task UsesMarkdownFollowUpsInThreeColumnRowsAndStopsAtWordFields()
    {
        using var temp = new TemporaryDirectory();
        var path = temp.FilePath("template.docx");
        var output = temp.FilePath("report.docx");
        CreateTemplate(path, new W.Table(
            new W.TableRow(Cell("후속 조치:"), Cell("담당자"), Cell("기한")),
            new W.TableRow(Cell("이전 할 일"), Cell("이전 담당"), Cell("이전 기한")),
            new W.TableRow(new W.TableCell(new W.Paragraph(
                new W.SimpleField(new W.Run(new W.Text("페이지 번호"))) { Instruction = "PAGE" }))),
            new W.TableRow(Cell("상세 진행 내용"), Cell("이전 상세"))));

        await DocumentExporter.ExportAsync(output, Report with { Markdown = "# 검토 회의\n\n## 후속 조치\n\n- 마크다운 할 일" },
            LectureNotes.Core.Export.DocumentFormat.Docx, meeting: new MeetingReportDraft(), templatePath: path);

        using var document = WordprocessingDocument.Open(output, false);
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(document));
        var table = Assert.Single(document.MainDocumentPart!.Document.Body!.Elements<W.Table>());
        var rows = table.Elements<W.TableRow>().ToArray();
        Assert.Equal(new[] { "마크다운 할 일", "", "" }, rows[1].Elements<W.TableCell>().Select(cell => cell.InnerText).ToArray());
        Assert.Equal("페이지 번호", Assert.Single(rows[2].Descendants<W.SimpleField>()).InnerText);
        Assert.DoesNotContain("이전", table.InnerText);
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

    [Fact]
    public async Task ReanalyzesLegacyMappingsWithoutSchemaVersion()
    {
        using var temp = new TemporaryDirectory();
        var path = temp.FilePath("docx-template-maps.json");
        const string hash = "legacy-hash";
        const string legacyJson = """
            {
              "legacy-hash": {
                "templateHash": "legacy-hash",
                "cells": { "author": { "tableIndex": 0, "rowIndex": 0, "colIndex": 1 } }
              }
            }
            """;
        await File.WriteAllTextAsync(path, legacyJson);
        var legacy = JsonSerializer.Deserialize<Dictionary<string, DocxTemplateMapping>>(legacyJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(0, legacy![hash].SchemaVersion);

        var store = new DocxTemplateMapStore(path);
        Assert.Null(store.Find(hash));

        var expected = new CellTarget(0, 1, 2);
        var updated = await store.GetOrAnalyzeAsync(hash, _ => Task.FromResult<IReadOnlyDictionary<string, CellTarget>>(
            new Dictionary<string, CellTarget> { ["author"] = expected }), CancellationToken.None);
        Assert.Equal(2, updated.SchemaVersion);

        var saved = Assert.IsType<DocxTemplateMapping>(new DocxTemplateMapStore(path).Find(hash));
        Assert.Equal(2, saved.SchemaVersion);
        Assert.Equal(expected, saved.Cells["author"]);
    }

    [Fact]
    public async Task TranslatesKoreanTemplateLabelsWhenExportingEnglishReport()
    {
        using var temp = new TemporaryDirectory();
        var template = temp.FilePath("korean-template.docx");
        CreateTemplate(template, new W.Table(
            new W.TableRow(Cell("회의록"), Cell("")),
            new W.TableRow(Cell("작성자"), Cell("")),
            new W.TableRow(Cell("일시"), Cell("")),
            new W.TableRow(Cell("핵심 요약"), Cell(""))));

        var destination = temp.FilePath("english-filled.docx");
        var report = new FinalReport
        {
            Style = ReportStyle.Meeting,
            Language = ReportLanguage.English,
            Markdown = "# Sync\n\n## Executive Summary\n- Aligned next steps"
        };
        var meeting = new MeetingReportDraft { Author = "Minsik Bae", DateTime = "2026.12.10 11:00" };

        await DocumentExporter.ExportAsync(destination, report, LectureNotes.Core.Export.DocumentFormat.Docx, meeting: meeting, templatePath: template);

        using var output = WordprocessingDocument.Open(destination, false);
        var text = output.MainDocumentPart!.Document.InnerText;
        Assert.Contains("Meeting Minutes", text);
        Assert.Contains("Author", text);
        Assert.Contains("Minsik Bae", text);
        Assert.Contains("Date & Time", text);
        Assert.Contains("Executive Summary", text);
        Assert.DoesNotContain("작성자", text);
        Assert.DoesNotContain("핵심 요약", text);
    }

    [Fact]
    public async Task StripsAuthorTitleAndSummaryMetadataFromTemplateExports()
    {
        using var temp = new TemporaryDirectory();
        var template = temp.FilePath("leaky-template.docx");
        CreateTemplate(template, new W.Table(new W.TableRow(Cell("회의록"), Cell("")), new W.TableRow(Cell("제목"), Cell(""))));
        using (var seeded = WordprocessingDocument.Open(template, true))
        {
            seeded.PackageProperties.Creator = "choi yuna";
            seeded.PackageProperties.LastModifiedBy = "choi yuna";
            seeded.PackageProperties.Title = "Old Secret Title";
            seeded.PackageProperties.Subject = "Old Subject";
            seeded.PackageProperties.Description = "Old Summary";
            seeded.PackageProperties.Keywords = "secret";
            var extPart = seeded.AddExtendedFilePropertiesPart();
            extPart.Properties = new DocumentFormat.OpenXml.ExtendedProperties.Properties(
                new DocumentFormat.OpenXml.ExtendedProperties.Company { Text = "Basgenbio" },
                new DocumentFormat.OpenXml.ExtendedProperties.Manager { Text = "choi yuna" });
            extPart.Properties.Save();
        }

        var destination = temp.FilePath("sanitized.docx");
        await DocumentExporter.ExportAsync(destination, Report, LectureNotes.Core.Export.DocumentFormat.Docx, templatePath: template);

        using var output = WordprocessingDocument.Open(destination, false);
        Assert.Empty(new OpenXmlValidator().Validate(output));
        Assert.True(string.IsNullOrEmpty(output.PackageProperties.Creator));
        Assert.True(string.IsNullOrEmpty(output.PackageProperties.LastModifiedBy));
        Assert.True(string.IsNullOrEmpty(output.PackageProperties.Title));
        Assert.True(string.IsNullOrEmpty(output.PackageProperties.Subject));
        Assert.True(string.IsNullOrEmpty(output.PackageProperties.Description));
        Assert.True(string.IsNullOrEmpty(output.PackageProperties.Keywords));
        Assert.Null(output.ExtendedFilePropertiesPart?.Properties?.Company);
        Assert.Null(output.ExtendedFilePropertiesPart?.Properties?.Manager);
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
