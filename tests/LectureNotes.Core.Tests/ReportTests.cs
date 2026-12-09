using System.Text.Json;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using LectureNotes.Core.Export;
using LectureNotes.Core.Reports;
using LectureNotes.Core.Services;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace LectureNotes.Core.Tests;

public sealed class ReportDetectorTests
{
    [Theory]
    [InlineData("월간 회의 안건과 담당자", ReportStyle.Meeting)]
    [InlineData("세미나 교육 강사", ReportStyle.SeminarBrief)]
    [InlineData("POC를 바탕으로 협업을 검토함", ReportStyle.Partnering)]
    [InlineData("POC POC POC", ReportStyle.Meeting)]
    [InlineData("라이선스 제휴 검토, 세미나 참석", ReportStyle.Partnering)]
    public void ClassifiesWeightedEvidenceOncePerKeyword(string text, ReportStyle expected)
    {
        var result = ReportDetector.Heuristic(text);
        Assert.True(result.IsHeuristic);
        Assert.Equal(expected, result.Style);
        Assert.Empty(result.CounterpartyName);
    }

    [Fact]
    public void ParsesFencesAndClampsConfidenceAndValidatesCompanyEvidence()
    {
        const string fenced = """
            ```json
            {"category":"partnering","counterpartyName":"외부 연구소","confidence":1.5,"rationale":"검증 논의"}
            ```
            """;
        var result = ReportDetector.Parse(fenced, "외부 연구소에서 검증을 요청함");
        Assert.Equal(ReportStyle.Partnering, result.Style);
        Assert.Equal(1, result.Confidence);
        Assert.Equal("외부 연구소", result.CounterpartyName);
        Assert.Empty(ReportDetector.Parse(fenced, "협업 논의").CounterpartyName);
        Assert.Empty(ReportDetector.Parse(fenced, ownCompany: "외부 연구소").CounterpartyName);
        Assert.Empty(ReportDetector.Parse(fenced.Replace("partnering", "meeting")).CounterpartyName);
    }

    [Fact]
    public void RejectsInvalidCategoriesAndMissingRequiredFields()
    {
        Assert.Throws<JsonException>(() => ReportDetector.Parse("""{"category":"unknown","counterpartyName":"","confidence":0,"rationale":""}"""));
        Assert.Throws<JsonException>(() => ReportDetector.Parse("""{"category":"meeting"}"""));
    }
}

public sealed class ReportDraftParserTests
{
    [Fact]
    public void ParsesMeetingHierarchyAndKeepsUserMetadata()
    {
        const string markdown = """
            # 검증 회의
            ## 핵심 요약
            - 논의 요약
            ## 토론내용
            ### 적용 범위
            - 단계별 적용
            ## Q&A
            - Q. 검증 조건은?
            - A. 기준에 따름.
            ## Wrap-up 및 추후 팔로업
            ### 정리
            - 계획을 확인했음.
            ### 후속 조치
            1. 자료 전달
            """;
        var draft = ReportDraftParser.ParseMeeting(markdown, new MeetingReportDraft { DateTime = "14:30", Location = "회의실" });
        Assert.Equal("검증 회의", draft.Topic);
        Assert.Equal("14:30", draft.DateTime);
        Assert.Equal("회의실", draft.Location);
        Assert.Contains("### 적용 범위", draft.Discussion);
        Assert.Contains("검증 조건", draft.Qa);
        Assert.DoesNotContain("자료 전달", draft.WrapUp);
        var task = Assert.Single(draft.FollowUps);
        Assert.Equal("자료 전달", task.Task);
        Assert.Empty(task.Owner);
        var updated = ReportDraftParser.ParseMeeting(markdown, draft with { FollowUps = [task with { Owner = "검토 담당" }] });
        Assert.Equal("검토 담당", Assert.Single(updated.FollowUps).Owner);
        Assert.Contains("### 후속 조치", ReportMarkdownRenderer.Render(updated));
    }

    [Fact]
    public void ParsesSeminarSequenceAndIgnoresHeadingsInsideCode()
    {
        const string markdown = """
            기술 교육
            =========
            ## 개요
            교육 목적
            ## 세션별 주요 내용
            ### 세션 A
            ```text
            ## 예제 출력
            ```
            ### 세션 B
            두 번째 설명
            ## 종합 요약 및 업무 연관성
            실무 검토
            """;
        var draft = ReportDraftParser.ParseSeminar(markdown);
        Assert.Equal("기술 교육", draft.TrainingName);
        Assert.Equal("교육 목적", draft.Overview);
        Assert.Contains("## 예제 출력", draft.Sessions);
        Assert.True(draft.Sessions.IndexOf("세션 A", StringComparison.Ordinal) < draft.Sessions.IndexOf("세션 B", StringComparison.Ordinal));
        Assert.Equal("실무 검토", draft.Summary);
        Assert.Empty(draft.Qa);
    }
}

public sealed class DocumentExporterTests
{
    [Theory]
    [InlineData(ReportStyle.Meeting, "회의록")]
    [InlineData(ReportStyle.Partnering, "파트너링 미팅 보고서")]
    [InlineData(ReportStyle.SeminarBrief, "교육 결과보고서")]
    [InlineData(ReportStyle.SeminarFull, "교육 결과보고서")]
    public async Task ExportsValidWordDocumentWithKoreanTypographyAndStructure(ReportStyle style, string title)
    {
        using var temp = new TemporaryDirectory();
        var destination = temp.FilePath("report.docx");
        var report = new FinalReport
        {
            Style = style,
            Markdown = "# 검토 자료\n\n## 논의\n\n- **핵심 내용**\n  - 세부 항목\n\n| 항목 | 상태 |\n| --- | --- |\n| 검토 | 진행 중 |"
        };
        await DocumentExporter.ExportAsync(destination, report, LectureNotes.Core.Export.DocumentFormat.Docx,
            new MeetingReportDraft { Location = "회의실" }, new SeminarReportDraft { TrainingDate = "2026-01-05" });
        using var doc = WordprocessingDocument.Open(destination, false);
        Assert.Empty(new OpenXmlValidator().Validate(doc));
        var body = doc.MainDocumentPart!.Document.Body!;
        Assert.Contains(title, body.InnerText);
        Assert.Contains("진행 중", body.InnerText);
        Assert.Equal(2, body.Descendants<W.Table>().Count());
        Assert.Equal(2, body.Descendants<W.NumberingProperties>().Count());
        if (style is ReportStyle.Meeting or ReportStyle.Partnering)
        {
            var rows = Assert.Single(body.Elements<W.Table>()).Elements<W.TableRow>().ToArray();
            var actionHeaderIndex = Array.FindIndex(rows, row => row.Elements<W.TableCell>()
                .Any(cell => cell.InnerText == "할 일 목록"));
            Assert.True(actionHeaderIndex >= 0);
            var blankRow = rows[actionHeaderIndex + 1];
            Assert.Equal(4, blankRow.Elements<W.TableCell>().Count());
            Assert.Empty(blankRow.InnerText);
        }
        Assert.Contains(body.Descendants<W.RunFonts>(), font => font.EastAsia?.Value == "맑은 고딕");
        Assert.IsType<W.SectionProperties>(body.LastChild);
    }

    [Theory]
    [InlineData(ReportStyle.Meeting, "회의록", "회의내용 (요약)")]
    [InlineData(ReportStyle.Partnering, "파트너링 미팅 보고서", "파트너링 내용 (요약)")]
    public async Task DefaultMeetingStylesUseOneBoxedTable(ReportStyle style, string banner, string summaryLabel)
    {
        using var temp = new TemporaryDirectory();
        var path = temp.FilePath("report.docx");
        await DocumentExporter.ExportAsync(path, new FinalReport
        {
            Style = style, Markdown = "# 검토 회의\n\n## 핵심 요약\n\n- **검토 결과**", CounterpartyName = "상대 기관"
        }, LectureNotes.Core.Export.DocumentFormat.Docx, new MeetingReportDraft
        {
            Author = "작성 담당", Reviewer = "검수 담당", Attendees = "회의 참석자",
            Discussion = "주요 논의", Qa = "질의 내용",
            FollowUps = [new(Guid.NewGuid(), "자료 전달", "자료 담당", "다음 회의")]
        }, settings: new AppSettings { DefaultCompany = "주관 기관" });

        using var document = WordprocessingDocument.Open(path, false);
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(document));
        var body = document.MainDocumentPart!.Document.Body!;
        var table = Assert.Single(body.Elements<W.Table>());
        Assert.Empty(body.Elements<W.Paragraph>());
        Assert.Equal("9706", table.GetFirstChild<W.TableProperties>()!.GetFirstChild<W.TableWidth>()!.Width!.Value);
        var rows = table.Elements<W.TableRow>().ToArray();
        Assert.Equal(banner, rows[0].InnerText);
        Assert.Equal(2, rows[2].Descendants<W.VerticalMerge>().Count(merge => merge.Val?.Value == W.MergedCellValues.Restart));
        Assert.All(rows.Skip(3).Take(2), row =>
            Assert.Equal(2, row.Descendants<W.VerticalMerge>().Count(merge => merge.Val?.Value == W.MergedCellValues.Continue)));
        Assert.All(rows, row => Assert.Equal(4, row.Elements<W.TableCell>()
            .Sum(cell => cell.TableCellProperties?.GetFirstChild<W.GridSpan>()?.Val?.Value ?? 1)));
        foreach (var label in new[] { "주제", "참석자", "작성자/검수자", "날짜시간", "장소", "회사", "상대 회사",
            summaryLabel, "할 일 목록", "상세 진행 내용" })
            Assert.Contains(table.Descendants<W.TableCell>(), cell => cell.InnerText == label);
        Assert.Contains(rows, row => row.Elements<W.TableCell>().Select(cell => cell.InnerText)
            .SequenceEqual(new[] { "1", "자료 전달", "자료 담당", "다음 회의" }));
        Assert.Contains("작성 담당 / 검수 담당", table.InnerText);
        Assert.Contains("주요 논의", rows[^1].InnerText);
        Assert.Contains("질의 내용", rows[^1].InnerText);
        Assert.All(table.Descendants<W.TableCell>(), cell => Assert.IsType<W.Paragraph>(cell.LastChild));
    }

    [Fact]
    public async Task CustomTemplatePreservesExistingBodyAndRejectsOverwritingTheTemplate()
    {
        using var temp = new TemporaryDirectory();
        var template = temp.FilePath("template.docx");
        using (var doc = WordprocessingDocument.Create(template, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
            doc.AddMainDocumentPart().Document = new W.Document(new W.Body(new W.Paragraph(new W.Run(new W.Text("서식 머리말")))));
        var report = new FinalReport { Markdown = "# 보고서 제목" };
        var destination = temp.FilePath("report.docx");
        await DocumentExporter.ExportAsync(destination, report, LectureNotes.Core.Export.DocumentFormat.Docx, templatePath: template);
        using var result = WordprocessingDocument.Open(destination, false);
        Assert.Contains("서식 머리말", result.MainDocumentPart!.Document.InnerText);
        Assert.Contains("보고서 제목", result.MainDocumentPart.Document.InnerText);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            DocumentExporter.ExportAsync(template, report, LectureNotes.Core.Export.DocumentFormat.Docx, templatePath: template));
    }

    [Fact]
    public async Task MarkdownAndHtmlExportsPreserveKoreanContentWithoutActiveMarkup()
    {
        using var temp = new TemporaryDirectory();
        const string text = "# 보고서\n\n<script>alert(1)</script>\n\n[위험](javascript:alert%281%29)";
        var report = new FinalReport { Markdown = text };
        await DocumentExporter.ExportAsync(temp.FilePath("report.md"), report, LectureNotes.Core.Export.DocumentFormat.Markdown);
        await DocumentExporter.ExportAsync(temp.FilePath("report.html"), report, LectureNotes.Core.Export.DocumentFormat.Html);
        Assert.Equal(text, await File.ReadAllTextAsync(temp.FilePath("report.md")));
        var html = await File.ReadAllTextAsync(temp.FilePath("report.html"));
        Assert.Contains("lang=\"ko\"", html);
        Assert.Contains("보고서", html);
        Assert.DoesNotContain("<script>", html);
        Assert.DoesNotContain("href=\"javascript:", html);
    }
}

public sealed class UsageCalculatorTests
{
    [Fact]
    public void PricesCacheBreakdownWithoutDoubleChargingReasoning()
    {
        var calculator = new UsageCalculator(new Dictionary<string, UsageRate> { ["example"] = new(2, 5, 1, 3) });
        var cost = calculator.Calculate(new UsageRecord
        {
            Model = "example", InputTokens = 1_000_000, OutputTokens = 500_000, CachedInputTokens = 250_000,
            CacheWriteInputTokens = 100_000, ReasoningTokens = 250_000, HasReturnedTokenCounts = true
        });
        Assert.Equal(4.35m, cost);
    }

    [Fact]
    public void SeparatesAudioCostUnknownPricesAndSubscriptionUsage()
    {
        var result = new UsageCalculator().Summarize(new UsageLedger
        {
            Records =
            [
                new() { Model = "whisper-1", AudioSeconds = 90, IsEstimated = true },
                new() { Model = "unpriced-model", InputTokens = 500 },
                new() { Provider = "Codex CLI", Model = "gpt-4o-mini", OutputTokens = 1000 }
            ]
        });
        Assert.Equal(0.009m, result.KnownUsd);
        Assert.Equal(1, result.UnpricedOperations);
        Assert.Equal(1, result.SubscriptionOperations);
        Assert.True(result.HasEstimatedUsage);
    }
}
