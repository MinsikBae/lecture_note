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
    public static Task ExportAsync(string destination, FinalReport report, LectureNotes.Core.Export.DocumentFormat format,
        MeetingReportDraft? meeting, SeminarReportDraft? seminar, string? templatePath,
        CancellationToken cancellationToken, DocxTemplateMapping? templateMap, AppSettings? settings) =>
        ExportAsync(destination, report, format, meeting, seminar, templatePath, cancellationToken, templateMap, settings,
            aiFillPlan: null);

    public static async Task ExportAsync(string destination, FinalReport report, LectureNotes.Core.Export.DocumentFormat format,
        MeetingReportDraft? meeting = null, SeminarReportDraft? seminar = null, string? templatePath = null,
        CancellationToken cancellationToken = default, DocxTemplateMapping? templateMap = null,
        AppSettings? settings = null, DocxAiFillPlan? aiFillPlan = null)
    {
        var style = report.Style ?? ReportStyle.Meeting;
        var reportLanguage = report.Language ?? ReportLanguage.Korean;
        var english = reportLanguage == ReportLanguage.English;
        var isSeminar = style is ReportStyle.SeminarBrief or ReportStyle.SeminarFull;
        var markdown = !string.IsNullOrWhiteSpace(report.Markdown) ? report.Markdown : isSeminar
            ? ReportMarkdownRenderer.Render(seminar ?? new(), reportLanguage)
            : ReportMarkdownRenderer.Render(meeting ?? new(), reportLanguage);
        settings ??= new();
        var parsedMeeting = ReportDraftParser.ParseMeeting(markdown);
        if (isSeminar)
            seminar ??= ReportDraftParser.ParseSeminar(markdown);
        else
            meeting ??= parsedMeeting;
        var followUps = meeting is { FollowUps.Count: > 0 } ? meeting.FollowUps : parsedMeeting.FollowUps;
        var fields = ExportFields(report, isSeminar ? null : meeting, isSeminar ? seminar : null, settings,
            parsedMeeting.Topic, followUps);
        var metadata = isSeminar
            ? SeminarFields(seminar!, fields, english)
            : MeetingHtmlFields(fields, english);
        if (format is LectureNotes.Core.Export.DocumentFormat.Markdown or LectureNotes.Core.Export.DocumentFormat.Html)
        {
            var output = format == LectureNotes.Core.Export.DocumentFormat.Markdown ? markdown : ToHtml(markdown, metadata, english);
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
                if (templatePath is null && isSeminar)
                {
                    var reportBlocks = Markdown.Parse(markdown, ReportMarkdownRenderer.Pipeline);
                    InsertReportBody(body, [CreateSeminarTable(fields, seminar!, renderer, reportBlocks, english)]);
                }
                else if (templatePath is null)
                {
                    InsertReportBody(body, [CreateMeetingTable(style, fields, meeting!, parsedMeeting, renderer, markdown, english)]);
                }
                else if (aiFillPlan is not null &&
                    (aiFillPlan.Replacements.Count > 0 || !string.IsNullOrWhiteSpace(aiFillPlan.RichBodySlotId)))
                {
                    IReadOnlyList<OpenXmlElement> detailBlocks = [];
                    if (!string.IsNullOrWhiteSpace(aiFillPlan.RichBodySlotId))
                    {
                        detailBlocks = isSeminar
                            ? SeminarDetailBlocks(fields, renderer, Markdown.Parse(markdown, ReportMarkdownRenderer.Pipeline)).ToArray()
                            : MeetingDetailBlocks(fields, meeting!, parsedMeeting, renderer, markdown);
                    }
                    DocxSlotFill.Apply(part, aiFillPlan, detailBlocks);
                }
                else
                {
                    var reportBlocks = renderer.Blocks(markdown).ToArray();
                    var filledFields = new HashSet<string>(StringComparer.Ordinal);
                    var bodyTargets = FillTemplate(part, fields, followUps, templateMap, filledFields, renderer, reportLanguage);
                    if (bodyTargets.Count > 0)
                    {
                        foreach (var target in bodyTargets)
                            FillReportBody(target, reportBlocks);
                    }
                    else if (!filledFields.Contains("summary") && !filledFields.Contains("discussion"))
                    {
                        var content = new List<OpenXmlElement>();
                        var remainingMetadata = metadata.Where(item =>
                            !filledFields.Contains(MetadataFieldKey(item.Label)) &&
                            !(filledFields.Contains("authorReviewer") && item.Label is ("작성자" or "검토자" or "Author" or "Reviewer"))).ToArray();
                        if (remainingMetadata.Length > 0)
                            content.Add(CreateTable(remainingMetadata.Select(x => new[] { x.Label, x.Value }), header: false, labelColumn: true));
                        content.AddRange(reportBlocks);
                        InsertReportBody(body, content);
                    }
                }
                ClearDocumentMetadata(document);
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

    private static void ClearDocumentMetadata(WordprocessingDocument document)
    {
        var props = document.PackageProperties;
        props.Title = null;
        props.Subject = null;
        props.Creator = null;
        props.Description = null;
        props.Keywords = null;
        props.Category = null;
        props.LastModifiedBy = null;
        props.ContentStatus = null;
        props.Revision = null;
        props.Created = null;
        props.Modified = null;

        if (document.ExtendedFilePropertiesPart?.Properties is { } ext)
        {
            ext.Template = null;
            ext.TotalTime = null;
            ext.Application = null;
            ext.HeadingPairs = null;
            ext.TitlesOfParts = null;
            ext.Manager = null;
            ext.Company = null;
            ext.HyperlinkBase = null;
            ext.Save();
        }

        if (document.CustomFilePropertiesPart?.Properties is { } custom)
        {
            custom.RemoveAllChildren();
            custom.Save();
        }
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
            new W.PageMargin { Top = 1701, Right = 1440, Bottom = 1440, Left = 1440, Header = 567, Footer = 992, Gutter = 0 })));
        return document;
    }

    private static string Label(ReportStyle style, bool english = false) => english
        ? style switch
        {
            ReportStyle.Meeting => "Meeting Minutes",
            ReportStyle.Partnering => "Partnering Meeting Report",
            _ => "Training / Seminar Report"
        }
        : style switch
        {
            ReportStyle.Meeting => "회의록",
            ReportStyle.Partnering => "파트너링 미팅 보고서",
            _ => "교육 결과보고서"
        };

    public static IReadOnlyDictionary<string, string> GetDocxTemplateMetadata(FinalReport report,
        MeetingReportDraft? meeting, SeminarReportDraft? seminar, AppSettings settings)
    {
        var parsedMeeting = ReportDraftParser.ParseMeeting(report.Markdown);
        var isSeminar = report.Style is ReportStyle.SeminarBrief or ReportStyle.SeminarFull;
        var fields = ExportFields(report, isSeminar ? null : meeting ?? parsedMeeting,
            isSeminar ? seminar ?? ReportDraftParser.ParseSeminar(report.Markdown) : null,
            settings, parsedMeeting.Topic, []);
        string[] keys = ["title", "dateTime", "location", "attendees", "company", "counterparty",
            "author", "reviewer", "authorReviewer"];
        return keys.ToDictionary(key => key, key => fields[key], StringComparer.Ordinal);
    }

    private static Dictionary<string, string> ExportFields(FinalReport report, MeetingReportDraft? meeting,
        SeminarReportDraft? seminar, AppSettings settings, string parsedTopic, IReadOnlyList<MeetingFollowUp> followUps)
    {
        var participants = meeting?.ParticipantMetadata;
        var attendees = seminar?.Attendees ?? ReportMarkdownRenderer.MeetingAttendees(meeting);
        var author = FirstValue(seminar?.Author, meeting?.Author, settings.DefaultAuthor);
        var reviewer = FirstValue(seminar?.Reviewer, meeting?.Reviewer, settings.DefaultReviewer);
        return new(StringComparer.Ordinal)
        {
            ["title"] = FirstValue(seminar?.TrainingName, meeting?.Topic, parsedTopic),
            ["dateTime"] = FirstValue(seminar?.DateTime, seminar is null ? meeting?.DateTime :
                string.Join(" ", new[] { seminar.TrainingDate, seminar.TrainingTime }.Where(x => !string.IsNullOrWhiteSpace(x)))),
            ["location"] = FirstValue(seminar?.Location, meeting?.Location),
            ["attendees"] = attendees,
            ["company"] = FirstValue(participants?.Own.Company, settings.DefaultCompany),
            ["author"] = author,
            ["reviewer"] = reviewer,
            ["authorReviewer"] = string.Join(" / ", new[] { author, reviewer }.Where(value => value.Length > 0)),
            ["counterparty"] = FirstValue(report.CounterpartyName),
            ["summary"] = FirstValue(seminar?.Summary, seminar?.Overview, meeting?.Summary),
            ["discussion"] = FirstValue(seminar?.Sessions, meeting?.Discussion),
            ["qa"] = FirstValue(seminar?.Qa, meeting?.Qa),
            ["followUps"] = string.Join("\n", followUps.Where(item => !string.IsNullOrWhiteSpace(item.Task)).Select(item => string.Join(" · ",
                new[] { item.Task, item.Owner, item.DueDate }.Where(x => !string.IsNullOrWhiteSpace(x)))))
        };
    }

    private static string FirstValue(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";

    private static List<(string Label, string Value)> MeetingHtmlFields(Dictionary<string, string> fields, bool english) => english
        ? Fields(("Topic", fields["title"]), ("Date & Time", fields["dateTime"]), ("Location", fields["location"]),
            ("Attendees", fields["attendees"]), ("Company", fields["company"]), ("Author", fields["author"]),
            ("Reviewer", fields["reviewer"]), ("Counterparty", fields["counterparty"]))
        : Fields(("주제", fields["title"]), ("일시", fields["dateTime"]), ("장소", fields["location"]),
            ("참석자", fields["attendees"]), ("회사", fields["company"]), ("작성자", fields["author"]),
            ("검토자", fields["reviewer"]), ("상대 회사", fields["counterparty"]));

    private static List<(string Label, string Value)> SeminarFields(SeminarReportDraft draft, Dictionary<string, string> fields,
        bool english) => english
        ? Fields(("Training Name", fields["title"]), ("Category", draft.Category == "internal" ? "Internal" : "External"),
            ("Date & Time", draft.DateTime), ("Training Date", string.IsNullOrWhiteSpace(draft.DateTime) ? draft.TrainingDate : null),
            ("Training Time", string.IsNullOrWhiteSpace(draft.DateTime) ? draft.TrainingTime : null),
            ("Location", fields["location"]), ("Instructors", draft.Instructors),
            ("Target / Headcount", draft.TargetCount), ("Attendees", fields["attendees"]), ("Materials", draft.Materials),
            ("Company", fields["company"]), ("Counterparty", fields["counterparty"]), ("Author", fields["author"]),
            ("Reviewer", fields["reviewer"]), ("Approver", draft.Approver))
        : Fields(("교육명", fields["title"]), ("구분", draft.Category == "internal" ? "사내" : "사외"),
            ("일시", draft.DateTime), ("교육일", string.IsNullOrWhiteSpace(draft.DateTime) ? draft.TrainingDate : null),
            ("교육 시간", string.IsNullOrWhiteSpace(draft.DateTime) ? draft.TrainingTime : null),
            ("장소", fields["location"]), ("강사", draft.Instructors),
            ("교육 인원", draft.TargetCount), ("참석자", fields["attendees"]), ("교재", draft.Materials),
            ("회사", fields["company"]), ("상대 회사", fields["counterparty"]), ("작성자", fields["author"]),
            ("검토자", fields["reviewer"]), ("승인", draft.Approver));

    private static List<(string Label, string Value)> Fields(params (string Label, string? Value)[] values) =>
        values.Where(x => !string.IsNullOrWhiteSpace(x.Value)).Select(x => (x.Label, x.Value!)).ToList();

    private static string ToHtml(string markdown, IReadOnlyList<(string Label, string Value)> metadata, bool english = false)
    {
        var table = metadata.Count == 0 ? "" : "<table><tbody>" + string.Concat(metadata.Select(x =>
            $"<tr><th scope=\"row\">{WebUtility.HtmlEncode(x.Label)}</th><td>{WebUtility.HtmlEncode(x.Value)}</td></tr>")) + "</tbody></table>";
        var html = ReportMarkdownRenderer.ToHtml(markdown);
        // Keep Markdown links readable even when the destination uses an executable URI scheme.
        html = System.Text.RegularExpressions.Regex.Replace(html, "<a\\b[^>]*>|</a>|<img\\b[^>]*>",
            "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var lang = english ? "en" : "ko";
        return $$"""
            <!doctype html>
            <html lang="{{lang}}">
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

    private static W.Table CreateMeetingTable(ReportStyle style, Dictionary<string, string> fields,
        MeetingReportDraft meeting, MeetingReportDraft parsed, WordRenderer renderer, string markdown, bool english)
    {
        int[] widths = [643, 209, 4535, 142, 1276, 283, 1701];
        const string gray = "D9D9D9";
        var table = CreateBoxedTable(widths);

        table.Append(
            Row(420, TextCell(0, 7, Label(style, english), fill: "AEAAAA", size: "24")),
            Row(426, TextCell(0, 2, english ? "Topic" : "주제", fill: gray), TextCell(2, 5, fields["title"])),
            Row(300, TextCell(0, 2, english ? "Attendees" : "참석자", fill: gray, merge: W.MergedCellValues.Restart),
                TextCell(2, 1, fields["attendees"], merge: W.MergedCellValues.Restart),
                TextCell(3, 2, english ? "Author / Reviewer" : "작성자/검수자", fill: gray), TextCell(5, 2, fields["authorReviewer"])),
            Row(300, TextCell(0, 2, "", fill: gray, merge: W.MergedCellValues.Continue),
                TextCell(2, 1, "", merge: W.MergedCellValues.Continue),
                TextCell(3, 2, english ? "Date & Time" : "날짜시간", fill: gray), TextCell(5, 2, fields["dateTime"])),
            Row(304, TextCell(0, 2, "", fill: gray, merge: W.MergedCellValues.Continue),
                TextCell(2, 1, "", merge: W.MergedCellValues.Continue),
                TextCell(3, 2, english ? "Location" : "장소", fill: gray), TextCell(5, 2, fields["location"])));

        foreach (var (label, value) in Fields((english ? "Company" : "회사", fields["company"]),
            (english ? "Counterparty" : "상대 회사", fields["counterparty"])))
            table.Append(new W.TableRow(TextCell(0, 2, label, fill: gray), TextCell(2, 5, value)));

        var summaryLabel = english
            ? (style == ReportStyle.Partnering ? "Partnering Summary" : "Meeting Summary")
            : (style == ReportStyle.Partnering ? "파트너링 내용 (요약)" : "회의내용 (요약)");
        var summary = FirstValue(meeting.Summary, parsed.Summary);
        table.Append(Row(320, TextCell(0, 7, summaryLabel, fill: gray)),
            ContentRow(1323, renderer.Blocks(summary, preserveSoftBreaks: true)),
            Row(407, TextCell(0, 4, english ? "Action Items" : "할 일 목록", fill: gray),
                TextCell(4, 2, english ? "Owner" : "담당자", fill: gray), TextCell(6, 1, english ? "Due Date" : "기한", fill: gray)));

        var tasks = (meeting.FollowUps.Count > 0 ? meeting.FollowUps : parsed.FollowUps)
            .Where(item => !string.IsNullOrWhiteSpace(item.Task)).ToArray();
        for (var i = 0; i < Math.Max(1, tasks.Length); i++)
        {
            var task = tasks.Length == 0 ? null : tasks[i];
            table.Append(new W.TableRow(RowHeight(411, W.HeightRuleValues.AtLeast),
                TextCell(0, 1, task is null ? "" : (i + 1).ToString(), fill: gray),
                TextCell(1, 3, task?.Task ?? ""), TextCell(4, 2, task?.Owner ?? "", centered: true),
                TextCell(6, 1, task?.DueDate ?? "", centered: true)));
        }

        var details = MeetingDetailBlocks(fields, meeting, parsed, renderer, markdown);
        table.Append(Row(320, TextCell(0, 7, english ? "Detailed Notes" : "상세 진행 내용", fill: "FFF2CC")),
            ContentRow(4950, details.Count == 0 ? renderer.Blocks(markdown) : details));
        return table;

        W.TableCell TextCell(int column, int span, string text, string? fill = null, string size = "18",
            W.MergedCellValues? merge = null, bool centered = false) =>
            BoxedTextCell(widths, column, span, text, fill, size, merge, centered);

        W.TableRow ContentRow(uint height, IEnumerable<OpenXmlElement> blocks) =>
            BoxedContentRow(widths, height, blocks);
    }

    private static IReadOnlyList<OpenXmlElement> MeetingDetailBlocks(Dictionary<string, string> fields,
        MeetingReportDraft meeting, MeetingReportDraft parsed, WordRenderer renderer, string markdown)
    {
        var document = Markdown.Parse(markdown, ReportMarkdownRenderer.Pipeline);
        var summary = FirstValue(meeting.Summary, parsed.Summary);
        var tasks = meeting.FollowUps.Count > 0 ? meeting.FollowUps : parsed.FollowUps;
        var details = renderer.Blocks(MeetingDetailBlocks(document, fields["title"].Length > 0,
            summary.Length > 0, tasks.Any(item => !string.IsNullOrWhiteSpace(item.Task)))).ToList();
        var additionalDetails = ReportMarkdownRenderer.Render(new MeetingReportDraft
        {
            Discussion = meeting.Discussion.Trim() == parsed.Discussion ? "" : meeting.Discussion,
            Qa = meeting.Qa.Trim() == parsed.Qa ? "" : meeting.Qa
        });
        details.AddRange(renderer.Blocks(additionalDetails));
        return details;
    }

    private static IEnumerable<OpenXmlElement> SeminarDetailBlocks(Dictionary<string, string> fields,
        WordRenderer renderer, MarkdownDocument reportBlocks)
    {
        var blocks = renderer.Blocks(reportBlocks).ToArray();
        var skipTitle = reportBlocks.FirstOrDefault() is HeadingBlock { Level: 1 } &&
            blocks.FirstOrDefault() is W.Paragraph title &&
            string.Equals(title.InnerText.Trim(), fields["title"].Trim(), StringComparison.Ordinal);
        return skipTitle ? blocks.Skip(1) : blocks;
    }

    private static W.Table CreateSeminarTable(Dictionary<string, string> fields, SeminarReportDraft seminar,
        WordRenderer renderer, MarkdownDocument reportBlocks, bool english)
    {
        int[] widths = [1400, 2689, 1300, 850, 850, 850, 850];
        const string gray = "D9D9D9";
        var categoryText = english
            ? (string.Equals(seminar.Category, "internal", StringComparison.OrdinalIgnoreCase)
                ? "■ Internal   □ External"
                : string.IsNullOrWhiteSpace(seminar.Category) || string.Equals(seminar.Category, "external", StringComparison.OrdinalIgnoreCase)
                    ? "□ Internal   ■ External"
                    : seminar.Category)
            : FirstValue(seminar.Category, "□ 사내 교육   ■ 사외 교육");
        var table = CreateBoxedTable(widths);
        table.Append(
            Row(360, TextCell(0, 3, english ? "Training / Seminar Report" : "교육(훈련) 결과보고서", "F2F2F2", english ? "24" : "28", W.MergedCellValues.Restart),
                TextCell(3, 1, english ? "Approval" : "결재", gray, merge: W.MergedCellValues.Restart),
                TextCell(4, 1, english ? "Author" : "작 성", gray), TextCell(5, 1, english ? "Reviewer" : "검 토", gray), TextCell(6, 1, english ? "Approver" : "승 인", gray)),
            Row(620, TextCell(0, 3, "", "F2F2F2", merge: W.MergedCellValues.Continue),
                TextCell(3, 1, "", gray, merge: W.MergedCellValues.Continue),
                TextCell(4, 1, fields["author"], centered: true), TextCell(5, 1, fields["reviewer"], centered: true),
                TextCell(6, 1, seminar.Approver ?? "", centered: true)),
            Row(360, TextCell(0, 1, english ? "Training Date" : "교육 일자", gray), TextCell(1, 1, FirstValue(seminar.TrainingDate, fields["dateTime"])),
                TextCell(2, 1, english ? "Category" : "교육 구분", gray), TextCell(3, 4, categoryText)),
            Row(360, TextCell(0, 1, english ? "Training Time" : "교육 시간", gray), TextCell(1, 1, seminar.TrainingTime ?? ""),
                TextCell(2, 1, english ? "Target" : "대상인원", gray), TextCell(3, 4, seminar.TargetCount ?? "")),
            Row(360, TextCell(0, 1, english ? "Location" : "교육 장소", gray), TextCell(1, 1, fields["location"]),
                TextCell(2, 1, english ? "Attendees" : "참석인원", gray), TextCell(3, 4, fields["attendees"])),
            Row(360, TextCell(0, 1, english ? "Materials" : "교육 자료", gray), TextCell(1, 1, FirstValue(seminar.Materials, "-")),
                TextCell(2, 1, english ? "Instructors" : "강 사", gray), TextCell(3, 4, seminar.Instructors ?? "")),
            Row(400, TextCell(0, 1, english ? "Training Name" : "교육 및 훈련명", gray), TextCell(1, 6, fields["title"])),
            Row(360, TextCell(0, 7, english ? "Training Details" : "교 육 내 용", gray)),
            BoxedContentRow(widths, 5200, SeminarDetailBlocks(fields, renderer, reportBlocks)));
        return table;

        W.TableCell TextCell(int column, int span, string text, string? fill = null, string size = "18",
            W.MergedCellValues? merge = null, bool centered = false) =>
            BoxedTextCell(widths, column, span, text, fill, size, merge, centered);
    }

    private static W.Table CreateBoxedTable(int[] widths)
    {
        const string border = "000000";
        return new W.Table(new W.TableProperties(
            new W.TableWidth { Width = widths.Sum().ToString(), Type = W.TableWidthUnitValues.Dxa },
            new W.TableBorders(
                new W.TopBorder { Val = W.BorderValues.Single, Color = border, Size = 4, Space = 0 },
                new W.LeftBorder { Val = W.BorderValues.Single, Color = border, Size = 4, Space = 0 },
                new W.BottomBorder { Val = W.BorderValues.Single, Color = border, Size = 4, Space = 0 },
                new W.RightBorder { Val = W.BorderValues.Single, Color = border, Size = 4, Space = 0 },
                new W.InsideHorizontalBorder { Val = W.BorderValues.Single, Color = border, Size = 4, Space = 0 },
                new W.InsideVerticalBorder { Val = W.BorderValues.Single, Color = border, Size = 4, Space = 0 }),
            new W.TableLayout { Type = W.TableLayoutValues.Fixed }),
            new W.TableGrid(widths.Select(width => new W.GridColumn { Width = width.ToString() })));
    }

    private static W.TableCell BoxedCell(int[] widths, int column, int span, string? fill = null,
        W.MergedCellValues? merge = null, bool verticallyCentered = false)
    {
        var properties = new W.TableCellProperties(
            new W.TableCellWidth { Width = widths.Skip(column).Take(span).Sum().ToString(), Type = W.TableWidthUnitValues.Dxa });
        if (span > 1)
            properties.Append(new W.GridSpan { Val = span });
        if (merge is { } value)
            properties.Append(new W.VerticalMerge { Val = value });
        if (fill is not null)
            properties.Append(new W.Shading { Val = W.ShadingPatternValues.Clear, Fill = fill });
        if (verticallyCentered)
            properties.Append(new W.TableCellVerticalAlignment { Val = W.TableVerticalAlignmentValues.Center });
        return new W.TableCell(properties);
    }

    private static W.TableCell BoxedTextCell(int[] widths, int column, int span, string text, string? fill,
        string size, W.MergedCellValues? merge, bool centered)
    {
        var cell = BoxedCell(widths, column, span, fill, merge, verticallyCentered: true);
        var paragraph = Paragraph(text, size, bold: fill is not null);
        if (centered || fill is not null)
            paragraph.ParagraphProperties = new W.ParagraphProperties(new W.Justification { Val = W.JustificationValues.Center });
        cell.Append(paragraph);
        return cell;
    }

    private static W.TableRow BoxedContentRow(int[] widths, uint height, IEnumerable<OpenXmlElement> blocks)
    {
        var cell = BoxedCell(widths, 0, widths.Length);
        cell.Append(blocks);
        if (cell.LastChild is not W.Paragraph)
            cell.Append(new W.Paragraph());
        return new W.TableRow(RowHeight(height, W.HeightRuleValues.AtLeast), cell);
    }

    private static W.TableRow Row(uint height, params W.TableCell[] cells)
    {
        var row = new W.TableRow(RowHeight(height));
        row.Append(cells);
        return row;
    }

    private static W.TableRowProperties RowHeight(uint height, W.HeightRuleValues? rule = null) =>
        new(new W.TableRowHeight { Val = height, HeightType = rule });

    private static IEnumerable<Block> MeetingDetailBlocks(MarkdownDocument document, bool hasTitle, bool hasSummary, bool hasTasks)
    {
        int? skippedSectionLevel = null;
        foreach (var block in document)
        {
            if (block is HeadingBlock heading)
            {
                if (hasTitle && heading.Level == 1 && ReferenceEquals(block, document[0]))
                    continue;
                if (heading.Level <= skippedSectionLevel)
                    skippedSectionLevel = null;

                var text = string.Concat(heading.Inline?.Descendants<LiteralInline>().Select(inline => inline.Content.ToString()) ?? []);
                var name = string.Concat(text.Where(char.IsLetterOrDigit)).ToLowerInvariant();
                if ((hasSummary && heading.Level == 2 && name is ("핵심요약" or "요약" or "executivesummary" or "summary" or "meetingsummary" or "partneringsummary")) ||
                    (hasTasks && heading.Level is (2 or 3) && name is ("후속조치" or "할일목록" or "실행과제" or "액션아이템" or "actionitems" or "followup" or "followups" or "nextsteps")))
                    skippedSectionLevel ??= heading.Level;
            }

            if (skippedSectionLevel is null)
                yield return block;
        }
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
        public IEnumerable<OpenXmlElement> Blocks(string markdown, bool preserveSoftBreaks = false) =>
            Blocks(Markdown.Parse(markdown, ReportMarkdownRenderer.Pipeline), preserveSoftBreaks: preserveSoftBreaks);

        public IEnumerable<OpenXmlElement> Blocks(IEnumerable<Block> blocks, int depth = 0, bool preserveSoftBreaks = false)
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
                        yield return new W.Paragraph(Runs(text.Inline, "18", preserveSoftBreaks: preserveSoftBreaks));
                        break;
                    case ListBlock list:
                        foreach (var element in List(list, depth, preserveSoftBreaks))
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
                        foreach (var element in Blocks(container, depth, preserveSoftBreaks))
                            yield return element;
                        break;
                }
            }
        }

        private IEnumerable<OpenXmlElement> List(ListBlock list, int depth, bool preserveSoftBreaks)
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
                foreach (var element in Blocks(item, depth + 1, preserveSoftBreaks))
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

        private static IEnumerable<W.Run> Runs(ContainerInline? inlines, string size, bool bold = false, bool italic = false,
            bool preserveSoftBreaks = false)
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
                        yield return lineBreak.IsHard || preserveSoftBreaks ? new W.Run(new W.Break()) : Run(" ", size, bold, italic);
                        break;
                    case HtmlEntityInline entity:
                        yield return Run(entity.Transcoded.ToString(), size, bold, italic);
                        break;
                    case EmphasisInline emphasis:
                        foreach (var run in Runs(emphasis, size, bold || emphasis.DelimiterCount >= 2, italic || emphasis.DelimiterCount == 1, preserveSoftBreaks))
                            yield return run;
                        break;
                    case ContainerInline container:
                        foreach (var run in Runs(container, size, bold, italic, preserveSoftBreaks))
                            yield return run;
                        break;
                }
            }
        }
    }
}
