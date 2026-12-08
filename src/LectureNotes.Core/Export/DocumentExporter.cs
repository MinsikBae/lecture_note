using System.Net;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using LectureNotes.Core.Reports;
using LectureNotes.Core.Services;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace LectureNotes.Core.Export;

public enum DocumentFormat { Markdown, Html, Docx }

public static partial class DocumentExporter
{
    public static async Task ExportAsync(string destination, FinalReport report, LectureNotes.Core.Export.DocumentFormat format,
        MeetingReportDraft? meeting = null, SeminarReportDraft? seminar = null, string? templatePath = null,
        CancellationToken cancellationToken = default, DocxTemplateMapping? templateMap = null,
        AppSettings? settings = null)
    {
        var style = report.Style ?? ReportStyle.Meeting;
        var isSeminar = style is ReportStyle.SeminarBrief or ReportStyle.SeminarFull;
        var markdown = !string.IsNullOrWhiteSpace(report.Markdown) ? report.Markdown : isSeminar
            ? ReportMarkdownRenderer.Render(seminar ?? new())
            : ReportMarkdownRenderer.Render(meeting ?? new());
        settings ??= new();
        if (isSeminar)
            seminar ??= ReportDraftParser.ParseSeminar(markdown);
        else
            meeting ??= ReportDraftParser.ParseMeeting(markdown);
        var fields = ExportFields(report, isSeminar ? null : meeting, isSeminar ? seminar : null, settings, markdown);
        var metadata = isSeminar
            ? SeminarFields(seminar!, fields)
            : Fields(("주제", fields["title"]), ("일시", fields["dateTime"]), ("장소", fields["location"]),
                ("참석자", fields["attendees"]), ("회사", fields["company"]), ("작성자", fields["author"]),
                ("검토자", fields["reviewer"]), ("상대 회사", fields["counterparty"]));
        if (format is LectureNotes.Core.Export.DocumentFormat.Markdown or LectureNotes.Core.Export.DocumentFormat.Html)
        {
            var output = format == LectureNotes.Core.Export.DocumentFormat.Markdown ? markdown : ToHtml(markdown, metadata);
            await AtomicFile.WriteAsync(destination, Encoding.UTF8.GetBytes(output), cancellationToken).ConfigureAwait(false);
            return;
        }

        if (format != LectureNotes.Core.Export.DocumentFormat.Docx)
            throw new ArgumentOutOfRangeException(nameof(format));
        if (templatePath is not null && string.Equals(ResolveFile(templatePath), ResolveFile(destination),
                StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The destination must differ from the template.", nameof(destination));

        cancellationToken.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(destination);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var staging = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (templatePath is not null)
            {
                File.Copy(templatePath, staging);
                if (templateMap is not null && !string.Equals(templateMap.TemplateHash,
                        DocxTemplateMap.ComputeHash(staging), StringComparison.OrdinalIgnoreCase))
                    templateMap = null;
            }
            using (var document = OpenDocument(staging, templatePath))
            {
                var part = document.MainDocumentPart ?? throw new InvalidDataException("Template has no main document.");
                var body = part.Document.Body ?? throw new InvalidDataException("Template has no document body.");
                var renderer = new WordRenderer(part);
                var reportBlocks = renderer.Blocks(Markdown.Parse(markdown, ReportMarkdownRenderer.Pipeline), depth: 0).ToArray();
                var filledFields = new HashSet<string>(StringComparer.Ordinal);
                IReadOnlyList<OpenXmlElement> bodyTargets = templatePath is null ? [] : FillTemplate(part, fields, templateMap, filledFields);
                var content = new List<OpenXmlElement>();
                if (templatePath is null)
                    content.Add(Paragraph(Label(style), size: "26", bold: true));
                var remainingMetadata = metadata.Where(item =>
                    !filledFields.Contains(Labels.GetValueOrDefault(item.Label) ?? "")).ToArray();
                if (remainingMetadata.Length > 0)
                    content.Add(CreateTable(remainingMetadata.Select(x => new[] { x.Label, x.Value }), header: false, labelColumn: true));
                content.AddRange(reportBlocks);
                if (bodyTargets.Count == 0)
                    InsertReportBody(body, content);
                else
                    foreach (var target in bodyTargets)
                        FillReportBody(target, content);
                part.Document.Save();

                var error = new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(document).FirstOrDefault();
                if (error is not null)
                    throw new InvalidDataException($"Invalid DOCX: {error.Description}");
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(staging, fullPath, overwrite: true);
        }
        finally { File.Delete(staging); }
    }

    public static Task ExportTranscriptAsync(string destination, SavedLecture lecture, CancellationToken cancellationToken = default)
    {
        if (lecture.NeedsFinalTranscription == true && string.IsNullOrWhiteSpace(lecture.FinalTranscript))
            throw new InvalidOperationException("전체 원문을 내보내기 전에 전사를 완료하세요.");
        var source = string.IsNullOrWhiteSpace(lecture.FinalTranscript) ? lecture.SourceTranscript : lecture.FinalTranscript;
        return AtomicFile.WriteAsync(destination, Encoding.UTF8.GetBytes(source), cancellationToken);
    }

    public static Task ExportAudioAsync(string destination, SavedLecture lecture, CancellationToken cancellationToken = default)
    {
        var source = lecture.AudioPath ?? throw new InvalidOperationException("저장된 오디오가 없습니다.");
        if (!string.Equals(Path.GetExtension(source), Path.GetExtension(destination), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("오디오 파일 확장자를 유지하세요.", nameof(destination));
        return AtomicFile.CopyAsync(source, destination, cancellationToken);
    }

    private static string ResolveFile(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? info.FullName : info.FullName;
    }

    private static WordprocessingDocument OpenDocument(string staging, string? template)
    {
        if (template is not null)
            return WordprocessingDocument.Open(staging, true);

        var document = WordprocessingDocument.Create(staging, WordprocessingDocumentType.Document);
        var part = document.AddMainDocumentPart();
        part.Document = new W.Document(new W.Body(new W.SectionProperties(
            new W.PageSize { Width = 11906, Height = 16838 },
            new W.PageMargin { Top = 1100, Right = 1100, Bottom = 1100, Left = 1100, Header = 550, Footer = 550, Gutter = 0 })));
        return document;
    }

    private static string Label(ReportStyle style) => style switch
    {
        ReportStyle.Meeting => "회의록",
        ReportStyle.Partnering => "파트너링 미팅 보고서",
        _ => "교육 결과보고서"
    };

    private static Dictionary<string, string> ExportFields(FinalReport report, MeetingReportDraft? meeting,
        SeminarReportDraft? seminar, AppSettings settings, string markdown)
    {
        var participants = meeting?.ParticipantMetadata;
        var attendees = seminar?.Attendees ?? ReportMarkdownRenderer.MeetingAttendees(meeting);
        return new(StringComparer.Ordinal)
        {
            ["title"] = FirstValue(seminar?.TrainingName, meeting?.Topic, ReportDraftParser.ParseMeeting(markdown).Topic),
            ["dateTime"] = FirstValue(seminar?.DateTime, seminar is null ? meeting?.DateTime :
                string.Join(" ", new[] { seminar.TrainingDate, seminar.TrainingTime }.Where(x => !string.IsNullOrWhiteSpace(x)))),
            ["location"] = FirstValue(seminar?.Location, meeting?.Location),
            ["attendees"] = attendees,
            ["company"] = FirstValue(participants?.Own.Company, settings.DefaultCompany),
            ["author"] = FirstValue(seminar?.Author, meeting?.Author, settings.DefaultAuthor),
            ["reviewer"] = FirstValue(seminar?.Reviewer, meeting?.Reviewer, settings.DefaultReviewer),
            ["counterparty"] = FirstValue(report.CounterpartyName),
            ["summary"] = FirstValue(seminar?.Summary, seminar?.Overview, meeting?.Summary),
            ["discussion"] = FirstValue(seminar?.Sessions, meeting?.Discussion),
            ["qa"] = FirstValue(seminar?.Qa, meeting?.Qa),
            ["followUps"] = string.Join("\n", (meeting?.FollowUps ?? []).Select(item => string.Join(" · ",
                new[] { item.Task, item.Owner, item.DueDate }.Where(x => !string.IsNullOrWhiteSpace(x)))))
        };
    }

    private static string FirstValue(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";

    private static List<(string Label, string Value)> SeminarFields(SeminarReportDraft draft, Dictionary<string, string> fields) =>
        Fields(("교육명", fields["title"]), ("구분", draft.Category == "internal" ? "사내" : "사외"),
            ("일시", draft.DateTime), ("교육일", string.IsNullOrWhiteSpace(draft.DateTime) ? draft.TrainingDate : null),
            ("교육 시간", string.IsNullOrWhiteSpace(draft.DateTime) ? draft.TrainingTime : null),
            ("장소", fields["location"]), ("강사", draft.Instructors),
            ("교육 인원", draft.TargetCount), ("참석자", fields["attendees"]), ("교재", draft.Materials),
            ("회사", fields["company"]), ("상대 회사", fields["counterparty"]), ("작성자", fields["author"]),
            ("검토자", fields["reviewer"]), ("승인", draft.Approver));

    private static List<(string Label, string Value)> Fields(params (string Label, string? Value)[] values) =>
        values.Where(x => !string.IsNullOrWhiteSpace(x.Value)).Select(x => (x.Label, x.Value!)).ToList();

    private static string ToHtml(string markdown, IReadOnlyList<(string Label, string Value)> metadata)
    {
        var table = metadata.Count == 0 ? "" : "<table><tbody>" + string.Concat(metadata.Select(x =>
            $"<tr><th scope=\"row\">{WebUtility.HtmlEncode(x.Label)}</th><td>{WebUtility.HtmlEncode(x.Value)}</td></tr>")) + "</tbody></table>";
        var html = ReportMarkdownRenderer.ToHtml(markdown);
        // Keep Markdown links readable even when the destination uses an executable URI scheme.
        html = System.Text.RegularExpressions.Regex.Replace(html, "<a\\b[^>]*>|</a>|<img\\b[^>]*>",
            "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return $$"""
            <!doctype html>
            <html lang="ko">
            <head><meta charset="utf-8"><title>Lecture Notes</title>
            <style>
            body{max-width:52rem;margin:3rem auto;padding:0 1.5rem;font:16px/1.7 "Malgun Gothic","Noto Sans KR",sans-serif;color:#182236}
            h1,h2,h3{line-height:1.35;color:#17365D}h2{border-bottom:1px solid #d8e0ea;padding-bottom:.35rem}
            table{width:100%;border-collapse:collapse;margin:1.25rem 0}th,td{padding:.5rem .75rem;border:1px solid #d8e0ea;text-align:left;white-space:pre-line}
            th{background:#edf3fa}pre{overflow:auto;background:#edf3fa;padding:1rem}
            </style></head><body>{{table}}{{html}}</body></html>
            """;
    }

    private static W.Paragraph Paragraph(string text, string size = "18", bool bold = false) =>
        new(Run(text, size, bold));

    private static W.Run Run(string text, string size, bool bold = false, bool italic = false)
    {
        var properties = new W.RunProperties(new W.RunFonts
        {
            Ascii = "Malgun Gothic", HighAnsi = "Malgun Gothic", EastAsia = "맑은 고딕"
        });
        if (bold)
            properties.Append(new W.Bold());
        if (italic)
            properties.Append(new W.Italic());
        properties.Append(new W.FontSize { Val = size }, new W.FontSizeComplexScript { Val = size },
            new W.Languages { Val = "ko-KR", EastAsia = "ko-KR" });
        var run = new W.Run(properties);
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
                run.Append(new W.Break());
            run.Append(new W.Text(lines[i]) { Space = SpaceProcessingModeValues.Preserve });
        }

        return run;
    }

    private static W.Table CreateTable(IEnumerable<string[]> rows, bool header, bool labelColumn = false)
    {
        var table = new W.Table(new W.TableProperties(
            new W.TableWidth { Width = "5000", Type = W.TableWidthUnitValues.Pct },
            new W.TableBorders(new W.TopBorder { Val = W.BorderValues.Single }, new W.LeftBorder { Val = W.BorderValues.Single },
                new W.BottomBorder { Val = W.BorderValues.Single }, new W.RightBorder { Val = W.BorderValues.Single },
                new W.InsideHorizontalBorder { Val = W.BorderValues.Single }, new W.InsideVerticalBorder { Val = W.BorderValues.Single })));
        var data = rows.ToArray();
        var columns = data.Length == 0 ? 0 : data.Max(x => x.Length);
        table.Append(new W.TableGrid(Enumerable.Range(0, columns).Select(_ => new W.GridColumn()).ToArray()));
        for (var i = 0; i < data.Length; i++)
        {
            var row = new W.TableRow();
            if (header && i == 0)
                row.Append(new W.TableRowProperties(new W.TableHeader()));
            for (var j = 0; j < data[i].Length; j++)
            {
                var label = (header && i == 0) || (labelColumn && j == 0);
                var cell = new W.TableCell();
                if (label)
                    cell.Append(new W.TableCellProperties(new W.Shading { Val = W.ShadingPatternValues.Clear, Fill = "EDF3FA" }));
                cell.Append(Paragraph(data[i][j], label ? "20" : "18", label));
                row.Append(cell);
            }
            table.Append(row);
        }

        return table;
    }

    private sealed class WordRenderer(MainDocumentPart part)
    {
        public IEnumerable<OpenXmlElement> Blocks(ContainerBlock blocks, int depth)
        {
            foreach (var block in blocks)
            {
                switch (block)
                {
                    case HeadingBlock heading:
                        var paragraph = new W.Paragraph(new W.ParagraphProperties(new W.KeepNext(),
                            new W.OutlineLevel { Val = Math.Clamp(heading.Level - 1, 0, 8) }));
                        paragraph.Append(Runs(heading.Inline, heading.Level == 1 ? "28" : heading.Level == 2 ? "24" : "20", true));
                        yield return paragraph;
                        break;
                    case ParagraphBlock text:
                        yield return new W.Paragraph(Runs(text.Inline, "18"));
                        break;
                    case ListBlock list:
                        foreach (var element in List(list, depth))
                            yield return element;
                        break;
                    case Table table:
                        yield return CreateTable(table.OfType<TableRow>().Select(row => row.OfType<TableCell>()
                            .Select(cell => string.Join("\n", cell.OfType<ParagraphBlock>()
                                .Select(x => string.Concat(Runs(x.Inline, "18").Select(y => y.InnerText))))).ToArray()),
                            table.OfType<TableRow>().FirstOrDefault()?.IsHeader == true);
                        break;
                    case CodeBlock code:
                        yield return Paragraph(code.Lines.ToString());
                        break;
                    case ContainerBlock container:
                        foreach (var element in Blocks(container, depth))
                            yield return element;
                        break;
                }
            }
        }

        private IEnumerable<OpenXmlElement> List(ListBlock list, int depth)
        {
            var numberingPart = part.NumberingDefinitionsPart ?? part.AddNewPart<NumberingDefinitionsPart>();
            var numbering = numberingPart.Numbering ??= new W.Numbering();
            var abstractId = numbering.Elements<W.AbstractNum>().Max(x => x.AbstractNumberId?.Value) ?? 0;
            var numberId = numbering.Elements<W.NumberingInstance>().Max(x => x.NumberID?.Value) ?? 0;
            abstractId++;
            numberId++;
            var start = int.TryParse(list.OrderedStart, out var parsed) ? parsed : 1;
            var definition = new W.AbstractNum(new W.Level(
                new W.StartNumberingValue { Val = start },
                new W.NumberingFormat { Val = list.IsOrdered ? W.NumberFormatValues.Decimal : W.NumberFormatValues.Bullet },
                new W.LevelText { Val = list.IsOrdered ? "%1." : "•" },
                new W.PreviousParagraphProperties(new W.Indentation { Left = ((depth + 1) * 420).ToString(), Hanging = "260" }))
            { LevelIndex = 0 }) { AbstractNumberId = abstractId };
            var cleanup = numbering.ChildElements.FirstOrDefault(element => element.LocalName == "numIdMacAtCleanup");
            var firstInstance = (OpenXmlElement?)numbering.Elements<W.NumberingInstance>().FirstOrDefault() ?? cleanup;
            if (firstInstance is null)
                numbering.AppendChild(definition);
            else
                numbering.InsertBefore(definition, firstInstance);
            var instance = new W.NumberingInstance(new W.AbstractNumId { Val = abstractId }) { NumberID = numberId };
            if (cleanup is null)
                numbering.AppendChild(instance);
            else
                numbering.InsertBefore(instance, cleanup);

            foreach (var item in list.OfType<ListItemBlock>())
            {
                var first = true;
                foreach (var element in Blocks(item, depth + 1))
                {
                    if (first && element is W.Paragraph paragraph)
                    {
                        paragraph.ParagraphProperties ??= new W.ParagraphProperties();
                        paragraph.ParagraphProperties.NumberingProperties = new W.NumberingProperties(
                            new W.NumberingLevelReference { Val = 0 }, new W.NumberingId { Val = numberId });
                    }
                    first = false;
                    yield return element;
                }
            }
        }

        private static IEnumerable<W.Run> Runs(ContainerInline? inlines, string size, bool bold = false, bool italic = false)
        {
            if (inlines is null)
                yield break;
            foreach (var inline in inlines)
            {
                switch (inline)
                {
                    case LiteralInline literal:
                        yield return Run(literal.Content.ToString(), size, bold, italic);
                        break;
                    case CodeInline code:
                        yield return Run(code.Content, size, bold, italic);
                        break;
                    case LineBreakInline lineBreak:
                        yield return lineBreak.IsHard ? new W.Run(new W.Break()) : Run(" ", size, bold, italic);
                        break;
                    case HtmlEntityInline entity:
                        yield return Run(entity.Transcoded.ToString(), size, bold, italic);
                        break;
                    case EmphasisInline emphasis:
                        foreach (var run in Runs(emphasis, size, bold || emphasis.DelimiterCount >= 2, italic || emphasis.DelimiterCount == 1))
                            yield return run;
                        break;
                    case ContainerInline container:
                        foreach (var run in Runs(container, size, bold, italic))
                            yield return run;
                        break;
                }
            }
        }
    }
}
