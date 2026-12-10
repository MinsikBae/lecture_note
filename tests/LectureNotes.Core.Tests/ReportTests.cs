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
    [InlineData(ReportStyle.SeminarBrief, "교육(훈련) 결과보고서")]
    [InlineData(ReportStyle.SeminarFull, "교육(훈련) 결과보고서")]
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
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(doc));
        var body = doc.MainDocumentPart!.Document.Body!;
        Assert.Contains(title, body.InnerText);
        Assert.Contains("진행 중", body.InnerText);
        Assert.Equal(2, body.Descendants<W.Table>().Count());
        Assert.Equal(2, body.Descendants<W.NumberingProperties>().Count());
        if (style is ReportStyle.Meeting or ReportStyle.Partnering)
        {
            var rows = AssertMeetingTableLayout(body);
            Assert.Equal(11, rows.Length);
            const int actionHeaderIndex = 7;
            var blankRow = rows[actionHeaderIndex + 1];
            Assert.Empty(blankRow.InnerText);
            Assert.DoesNotContain("검토 자료", rows[^1].InnerText);
            Assert.Contains("논의", rows[^1].InnerText);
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
            Style = style,
            Markdown = """
                # 검토 회의

                ## 핵심 요약

                - **검토 결과**

                ## 토론내용

                ### 적용 범위

                - 단계별 적용

                ## 후속 조치

                - 자료 전달

                ## 참고 자료

                | 항목 | 상태 |
                | --- | --- |
                | 확인 | 완료 |

                ## Wrap-up 및 추후 팔로업

                ### 정리

                확인 사항을 공유함.

                ### 할 일 목록

                - 자료 전달

                ## 질의응답

                - 검증 조건을 확인함.
                """,
            CounterpartyName = "상대 기관"
        }, LectureNotes.Core.Export.DocumentFormat.Docx, new MeetingReportDraft
        {
            Author = "작성 담당", Reviewer = "검수 담당", Attendees = "회의 참석자",
            Discussion = "주요 논의", Qa = "질의 내용",
            FollowUps = [new(Guid.NewGuid(), "자료 전달", "자료 담당", "다음 회의")]
        }, settings: new AppSettings { DefaultCompany = "주관 기관" });

        using var document = WordprocessingDocument.Open(path, false);
        Assert.Empty(new OpenXmlValidator().Validate(document));
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(document));
        var body = document.MainDocumentPart!.Document.Body!;
        var table = Assert.Single(body.Elements<W.Table>());
        Assert.Empty(body.Elements<W.Paragraph>());
        var rows = AssertMeetingTableLayout(body);
        Assert.Equal(new uint[] { 420, 426, 300, 300, 304 },
            rows.Take(5).Select(row => row.TableRowProperties!.GetFirstChild<W.TableRowHeight>()!.Val!.Value));
        Assert.Equal("검토 회의", rows[1].Elements<W.TableCell>().Last().InnerText);
        Assert.Equal(banner, rows[0].InnerText);
        Assert.Equal(2, rows[2].Descendants<W.VerticalMerge>().Count(merge => merge.Val?.Value == W.MergedCellValues.Restart));
        Assert.All(rows.Skip(3).Take(2), row =>
            Assert.Equal(2, row.Descendants<W.VerticalMerge>().Count(merge => merge.Val?.Value == W.MergedCellValues.Continue)));
        foreach (var label in new[] { "주제", "참석자", "작성자/검수자", "날짜시간", "장소", "회사", "상대 회사",
            summaryLabel, "할 일 목록", "상세 진행 내용" })
            Assert.Contains(table.Descendants<W.TableCell>(), cell => cell.InnerText == label);
        Assert.Contains(rows, row => row.Elements<W.TableCell>().Select(cell => cell.InnerText)
            .SequenceEqual(new[] { "1", "자료 전달", "자료 담당", "다음 회의" }));
        Assert.Contains("작성 담당 / 검수 담당", table.InnerText);
        Assert.Contains("검토 결과", rows[^5].InnerText);
        var details = Assert.Single(rows[^1].Elements<W.TableCell>());
        foreach (var duplicate in new[] { "검토 회의", "핵심 요약", "검토 결과", "후속 조치", "할 일 목록", "자료 전달" })
            Assert.DoesNotContain(duplicate, details.InnerText);
        foreach (var retained in new[] { "토론내용", "적용 범위", "단계별 적용", "참고 자료", "확인 사항을 공유함.",
            "질의응답", "검증 조건을 확인함.", "주요 논의", "질의 내용" })
            Assert.Contains(retained, details.InnerText);
        Assert.Equal("항목상태확인완료", Assert.Single(details.Elements<W.Table>()).InnerText);
        Assert.All(table.Descendants<W.TableCell>(), cell => Assert.IsType<W.Paragraph>(cell.LastChild));
    }

    [Theory]
    [InlineData(ReportStyle.SeminarBrief, "안전 교육")]
    [InlineData(ReportStyle.SeminarFull, "별도 보고서 제목")]
    public async Task DefaultSeminarStylesUseBoxedTrainingReportTable(ReportStyle style, string heading)
    {
        using var temp = new TemporaryDirectory();
        var path = temp.FilePath("seminar.docx");
        await DocumentExporter.ExportAsync(path, new FinalReport
        {
            Style = style,
            Markdown = $"""
                # {heading}

                ## 교육 개요

                - 점검 절차

                | 항목 | 상태 |
                | --- | --- |
                | 확인 | 완료 |
                """
        }, LectureNotes.Core.Export.DocumentFormat.Docx, seminar: new SeminarReportDraft
        {
            TrainingName = "안전 교육", TrainingDate = "2026-01-05", TrainingTime = "14:00",
            Location = "교육실", TargetCount = "10명", Attendees = "8명", Instructors = "교육 담당",
            Category = "", Author = "작성 담당", Reviewer = "검토 담당", Approver = "승인 담당"
        });

        using var document = WordprocessingDocument.Open(path, false);
        Assert.Empty(new OpenXmlValidator().Validate(document));
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(document));
        var part = document.MainDocumentPart!;
        var body = part.Document.Body!;
        Assert.Empty(body.Elements<W.Paragraph>());
        Assert.Empty(part.ImageParts);
        var rows = AssertBoxedTableLayout(body, [1400, 2689, 1300, 850, 850, 850, 850]);
        Assert.Equal(new uint[] { 360, 620, 360, 360, 360, 360, 400, 360, 5200 },
            rows.Select(row => row.TableRowProperties!.GetFirstChild<W.TableRowHeight>()!.Val!.Value));

        var expected = new[]
        {
            new[] { "교육(훈련) 결과보고서", "결재", "작 성", "검 토", "승 인" },
            new[] { "", "", "작성 담당", "검토 담당", "승인 담당" },
            new[] { "교육 일자", "2026-01-05", "교육 구분", "□ 사내 교육   ■ 사외 교육" },
            new[] { "교육 시간", "14:00", "대상인원", "10명" },
            new[] { "교육 장소", "교육실", "참석인원", "8명" },
            new[] { "교육 자료", "-", "강 사", "교육 담당" },
            new[] { "교육 및 훈련명", "안전 교육" },
            new[] { "교 육 내 용" }
        };
        for (var i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], rows[i].Elements<W.TableCell>().Select(cell => cell.InnerText));

        var header = rows[0].Elements<W.TableCell>().ToArray();
        Assert.Equal(new[] { 3, 1, 1, 1, 1 }, header.Select(Span));
        Assert.Equal("28", Assert.Single(header[0].Descendants<W.FontSize>()).Val!.Value);
        Assert.All(header.Skip(1), cell => AssertFill(cell, "D9D9D9"));
        AssertFill(header[0], "F2F2F2");
        Assert.All(header.Take(2), cell => Assert.Equal(W.MergedCellValues.Restart,
            cell.TableCellProperties!.GetFirstChild<W.VerticalMerge>()!.Val!.Value));
        var approvals = rows[1].Elements<W.TableCell>().ToArray();
        Assert.Equal(new[] { 3, 1, 1, 1, 1 }, approvals.Select(Span));
        Assert.All(approvals.Take(2), cell => Assert.Equal(W.MergedCellValues.Continue,
            cell.TableCellProperties!.GetFirstChild<W.VerticalMerge>()!.Val!.Value));

        AssertHeight(rows[^1], 5200);
        var content = Assert.Single(rows[^1].Elements<W.TableCell>());
        Assert.Equal(7, Span(content));
        if (heading == "안전 교육")
            Assert.DoesNotContain(heading, content.InnerText);
        else
            Assert.Contains(heading, content.InnerText);
        Assert.Contains("교육 개요", content.InnerText);
        Assert.Contains("점검 절차", content.InnerText);
        Assert.Single(content.Descendants<W.NumberingProperties>());
        Assert.Equal("항목상태확인완료", Assert.Single(content.Elements<W.Table>()).InnerText);
        Assert.IsType<W.Paragraph>(content.LastChild);
    }

    private static W.TableRow[] AssertMeetingTableLayout(W.Body body)
    {
        var rows = AssertBoxedTableLayout(body, [643, 209, 4535, 142, 1276, 283, 1701]);
        var banner = Assert.Single(rows[0].Elements<W.TableCell>());
        AssertFill(banner, "AEAAAA");
        Assert.Equal("24", banner.Descendants<W.FontSize>().Single().Val!.Value);
        AssertFill(rows[1].Elements<W.TableCell>().First(), "D9D9D9");
        AssertFill(Assert.Single(rows[^2].Elements<W.TableCell>()), "FFF2CC");
        Assert.Equal("상세 진행 내용", rows[^2].InnerText);

        var actionHeaderIndex = Array.FindIndex(rows, row => row.Elements<W.TableCell>().First().InnerText == "할 일 목록");
        Assert.True(actionHeaderIndex >= 0);
        var headerCells = rows[actionHeaderIndex].Elements<W.TableCell>().ToArray();
        Assert.Equal(new[] { "할 일 목록", "담당자", "기한" }, headerCells.Select(cell => cell.InnerText));
        Assert.Equal(new[] { 4, 2, 1 }, headerCells.Select(Span));
        foreach (var row in rows.Skip(actionHeaderIndex + 1).SkipLast(2))
        {
            Assert.Equal(new[] { 1, 3, 2, 1 }, row.Elements<W.TableCell>().Select(Span));
            AssertHeight(row, 411);
        }

        AssertHeight(rows[actionHeaderIndex - 1], 1323);
        AssertHeight(rows[^1], 4950);
        return rows;
    }

    private static W.TableRow[] AssertBoxedTableLayout(W.Body body, int[] widths)
    {
        var section = Assert.IsType<W.SectionProperties>(body.LastChild);
        var size = section.GetFirstChild<W.PageSize>()!;
        Assert.Equal(11906u, size.Width!.Value);
        Assert.Equal(16838u, size.Height!.Value);
        var margins = section.GetFirstChild<W.PageMargin>()!;
        Assert.Equal(1701, margins.Top!.Value);
        Assert.Equal(1440u, margins.Right!.Value);
        Assert.Equal(1440, margins.Bottom!.Value);
        Assert.Equal(1440u, margins.Left!.Value);
        Assert.Equal(567u, margins.Header!.Value);
        Assert.Equal(992u, margins.Footer!.Value);
        Assert.Equal(0u, margins.Gutter!.Value);

        var table = Assert.Single(body.Elements<W.Table>());
        var properties = table.GetFirstChild<W.TableProperties>()!;
        var width = properties.GetFirstChild<W.TableWidth>()!;
        Assert.Equal("8789", width.Width!.Value);
        Assert.Equal(W.TableWidthUnitValues.Dxa, width.Type!.Value);
        Assert.Equal(W.TableLayoutValues.Fixed, properties.GetFirstChild<W.TableLayout>()!.Type!.Value);
        var borders = properties.GetFirstChild<W.TableBorders>()!.ChildElements;
        Assert.Equal(6, borders.Count);
        Assert.All(borders, element =>
        {
            var border = Assert.IsAssignableFrom<W.BorderType>(element);
            Assert.Equal(W.BorderValues.Single, border.Val!.Value);
            Assert.Equal("000000", border.Color!.Value);
            Assert.Equal(4u, border.Size!.Value);
            Assert.Equal(0u, border.Space!.Value);
        });

        Assert.Equal(widths, table.GetFirstChild<W.TableGrid>()!.Elements<W.GridColumn>()
            .Select(column => int.Parse(column.Width!.Value!)));
        var rows = table.Elements<W.TableRow>().ToArray();
        Assert.All(rows, row =>
        {
            var column = 0;
            foreach (var cell in row.Elements<W.TableCell>())
            {
                var span = Span(cell);
                Assert.Equal(widths.Skip(column).Take(span).Sum().ToString(),
                    cell.TableCellProperties!.GetFirstChild<W.TableCellWidth>()!.Width!.Value);
                Assert.IsType<W.Paragraph>(cell.LastChild);
                column += span;
            }
            Assert.Equal(7, column);
        });
        return rows;
    }

    private static int Span(W.TableCell cell) => cell.TableCellProperties!.GetFirstChild<W.GridSpan>()?.Val?.Value ?? 1;

    private static void AssertFill(W.TableCell cell, string fill)
    {
        var properties = cell.TableCellProperties!;
        Assert.Equal(fill, properties.GetFirstChild<W.Shading>()!.Fill!.Value);
        Assert.Equal(W.TableVerticalAlignmentValues.Center,
            properties.GetFirstChild<W.TableCellVerticalAlignment>()!.Val!.Value);
        var paragraph = Assert.Single(cell.Elements<W.Paragraph>());
        Assert.Equal(W.JustificationValues.Center, paragraph.ParagraphProperties!.Justification!.Val!.Value);
        Assert.Single(paragraph.Descendants<W.Bold>());
    }

    private static void AssertHeight(W.TableRow row, uint expected)
    {
        var height = row.TableRowProperties!.GetFirstChild<W.TableRowHeight>()!;
        Assert.Equal(expected, height.Val!.Value);
        Assert.Equal(W.HeightRuleValues.AtLeast, height.HeightType!.Value);
    }

    [Fact]
    public async Task CustomTemplatePreservesExistingBodyAndRejectsOverwritingTheTemplate()
    {
        using var temp = new TemporaryDirectory();
        var template = temp.FilePath("template.docx");
        using (var doc = WordprocessingDocument.Create(template, global::DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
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

    [Fact]
    public async Task EnglishReportsParseSectionsAndExportWithEnglishLabels()
    {
        using var temp = new TemporaryDirectory();
        const string markdown = """
            # Buyer Pattern Review

            ## Executive Summary
            - Confirmed 0.5mm grading adjustment.

            ## Discussion
            ### Grading
            - Updated position grading for XL sizes.

            ## Q&A
            - Q: Can we flip the press?
            - A: Yes, direction can be reversed.

            ## Wrap-Up & Follow-Up
            ### Summary
            - Proceed with revised mockups.
            ### Action Items
            - Send updated pattern files
            """;
        var parsed = ReportDraftParser.ParseMeeting(markdown);
        Assert.Equal("Buyer Pattern Review", parsed.Topic);
        Assert.Contains("Confirmed 0.5mm grading adjustment.", parsed.Summary);
        Assert.Contains("Updated position grading", parsed.Discussion);
        Assert.Contains("Can we flip the press?", parsed.Qa);
        Assert.Contains("Proceed with revised mockups.", parsed.WrapUp);
        Assert.Equal("Send updated pattern files", Assert.Single(parsed.FollowUps).Task);

        var meetingReport = new FinalReport { Style = ReportStyle.Meeting, Language = ReportLanguage.English, Markdown = markdown };
        var meetingDocx = temp.FilePath("meeting-en.docx");
        var meetingHtml = temp.FilePath("meeting-en.html");
        await DocumentExporter.ExportAsync(meetingDocx, meetingReport, LectureNotes.Core.Export.DocumentFormat.Docx);
        await DocumentExporter.ExportAsync(meetingHtml, meetingReport, LectureNotes.Core.Export.DocumentFormat.Html);
        using (var doc = WordprocessingDocument.Open(meetingDocx, false))
        {
            var text = doc.MainDocumentPart!.Document.InnerText;
            Assert.Contains("Meeting Minutes", text);
            Assert.Contains("Topic", text);
            Assert.Contains("Meeting Summary", text);
            Assert.Contains("Action Items", text);
            Assert.Contains("Detailed Notes", text);
            Assert.DoesNotContain("회의록", text);
            Assert.DoesNotContain("할 일 목록", text);
        }
        var html = await File.ReadAllTextAsync(meetingHtml);
        Assert.Contains("lang=\"en\"", html);
        Assert.Contains("Topic", html);
        Assert.DoesNotContain("주제", html);

        var seminarReport = new FinalReport
        {
            Style = ReportStyle.SeminarBrief,
            Language = ReportLanguage.English,
            Markdown = "# Drug Discovery Seminar\n\n## Overview\n- Overview bullet\n\n## Session Highlights\n### Session 1\n- Detail\n\n## Key Takeaways & Relevance\n- Takeaway"
        };
        var seminarDocx = temp.FilePath("seminar-en.docx");
        await DocumentExporter.ExportAsync(seminarDocx, seminarReport, LectureNotes.Core.Export.DocumentFormat.Docx);
        using (var doc = WordprocessingDocument.Open(seminarDocx, false))
        {
            var text = doc.MainDocumentPart!.Document.InnerText;
            Assert.Contains("Training / Seminar Report", text);
            Assert.Contains("Training Date", text);
            Assert.Contains("Training Details", text);
            Assert.DoesNotContain("교육(훈련) 결과보고서", text);
        }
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
                new() { Model = "gpt-transcribe", AudioSeconds = 60, IsEstimated = true },
                new() { Model = "unpriced-model", InputTokens = 500 },
                new() { Provider = "Codex CLI", Model = "gpt-4o-mini", OutputTokens = 1000 }
            ]
        });
        Assert.Equal(0.0135m, result.KnownUsd);
        Assert.Equal(1, result.UnpricedOperations);
        Assert.Equal(1, result.SubscriptionOperations);
        Assert.True(result.HasEstimatedUsage);
    }
}
