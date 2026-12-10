using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace LectureNotes.Core.Export;

public static partial class DocumentExporter
{
    private static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["날짜시간"] = "dateTime", ["일시/시간"] = "dateTime", ["Date & Time"] = "dateTime", ["Date/Time"] = "dateTime",
        ["작성자/검수자"] = "authorReviewer", ["작성자/검토자"] = "authorReviewer", ["Author / Reviewer"] = "authorReviewer", ["Author/Reviewer"] = "authorReviewer",
        ["회의내용 (요약)"] = "summary", ["회의내용(요약)"] = "summary", ["파트너링 내용 (요약)"] = "summary",
        ["Meeting Summary"] = "summary", ["Partnering Summary"] = "summary", ["Executive Summary"] = "summary",
        ["상세 진행 내용"] = "body", ["상세내용"] = "body", ["Detailed Notes"] = "body", ["Training Details"] = "body",
        ["할 일 목록"] = "followUps", ["실행 과제"] = "followUps", ["액션 아이템"] = "followUps",
        ["Action Items"] = "followUps", ["Follow-Up"] = "followUps", ["Follow-Ups"] = "followUps",
        ["제목"] = "title", ["주제"] = "title", ["교육명"] = "title", ["Topic"] = "title", ["Title"] = "title", ["Training Name"] = "title",
        ["일시"] = "dateTime", ["Date"] = "dateTime", ["장소"] = "location", ["Location"] = "location",
        ["회사"] = "company", ["우리 회사"] = "company", ["Company"] = "company",
        ["상대회사"] = "counterparty", ["상대 회사"] = "counterparty", ["외부 회사"] = "counterparty", ["Counterparty"] = "counterparty",
        ["작성자"] = "author", ["작성"] = "author", ["Author"] = "author",
        ["검토자"] = "reviewer", ["검토"] = "reviewer", ["Reviewer"] = "reviewer",
        ["참석자"] = "attendees", ["Attendees"] = "attendees",
        ["요약"] = "summary", ["핵심 요약"] = "summary", ["Summary"] = "summary",
        ["토론내용"] = "discussion", ["Discussion"] = "discussion",
        ["질의응답"] = "qa", ["Q&A"] = "qa", ["후속 조치"] = "followUps",
        ["본문"] = "body", ["Body"] = "body"
    };

    private static readonly Dictionary<string, string> KoreanToEnglishLabels = new(StringComparer.Ordinal)
    {
        ["회의록"] = "Meeting Minutes", ["파트너링 미팅 보고서"] = "Partnering Meeting Report",
        ["교육 결과보고서"] = "Training / Seminar Report", ["교육(훈련) 결과보고서"] = "Training / Seminar Report",
        ["제목"] = "Title", ["주제"] = "Topic", ["일시"] = "Date & Time", ["날짜시간"] = "Date & Time", ["일시/시간"] = "Date & Time",
        ["장소"] = "Location", ["참석자"] = "Attendees", ["참석인원"] = "Attendees",
        ["작성자"] = "Author", ["작성"] = "Author", ["작 성"] = "Author",
        ["검토자"] = "Reviewer", ["검토"] = "Reviewer", ["검 토"] = "Reviewer",
        ["승인자"] = "Approver", ["승인"] = "Approver", ["승 인"] = "Approver", ["결재"] = "Approval",
        ["작성자/검수자"] = "Author / Reviewer", ["작성자/검토자"] = "Author / Reviewer",
        ["회사"] = "Company", ["우리 회사"] = "Company", ["상대회사"] = "Counterparty", ["상대 회사"] = "Counterparty", ["외부 회사"] = "Counterparty",
        ["요약"] = "Summary", ["핵심 요약"] = "Executive Summary", ["회의내용 (요약)"] = "Meeting Summary",
        ["회의내용(요약)"] = "Meeting Summary", ["파트너링 내용 (요약)"] = "Partnering Summary",
        ["토론내용"] = "Discussion", ["상세 진행 내용"] = "Detailed Notes", ["상세내용"] = "Detailed Notes", ["교 육 내 용"] = "Training Details",
        ["질의응답"] = "Q&A", ["할 일 목록"] = "Action Items", ["후속 조치"] = "Action Items", ["실행 과제"] = "Action Items", ["액션 아이템"] = "Action Items",
        ["담당자"] = "Owner", ["기한"] = "Due Date", ["진행 상태"] = "Status", ["산출물"] = "Deliverable",
        ["구분"] = "Category", ["교육 구분"] = "Category", ["교육명"] = "Training Name", ["교육 및 훈련명"] = "Training Name",
        ["교육 일자"] = "Training Date", ["교육일"] = "Training Date", ["교육 시간"] = "Training Time",
        ["대상인원"] = "Target", ["교육 인원"] = "Target", ["교육 장소"] = "Location", ["교육 자료"] = "Materials", ["강 사"] = "Instructors",
        ["개요"] = "Overview", ["본문"] = "Body"
    };

    private static string MetadataFieldKey(string label) => Labels.GetValueOrDefault(label) ?? "";

    private static readonly Regex Placeholders = new(@"\{\{([^{}]+)\}\}");

    private static IReadOnlyList<OpenXmlElement> FillTemplate(MainDocumentPart part, Dictionary<string, string> fields,
        IReadOnlyList<MeetingFollowUp> followUps, DocxTemplateMapping? mapping, HashSet<string> filledFields, WordRenderer renderer,
        ReportLanguage reportLanguage = ReportLanguage.Korean)
    {
        // Mappings use the original template's row indices.
        var cells = DocxTemplateMap.EnumerateCells(part).ToDictionary(x => x.Target, x => x.Cell);
        var actionItemCells = ReplaceActionItemRows(part, followUps, filledFields);
        var occupied = new HashSet<W.TableCell>(actionItemCells);
        var bodyTargets = new List<OpenXmlElement>();
        foreach (var paragraph in DocxTemplateMap.Roots(part).SelectMany(root => root.Descendants<W.Paragraph>()).ToArray())
        {
            if (paragraph.Parent is null) continue;
            var cell = paragraph.Ancestors<W.TableCell>().FirstOrDefault();
            if (cell is not null && (actionItemCells.Contains(cell) ||
                !CanFillCell(cell, allowOverwriteExisting: true))) continue;
            var text = DocxTemplateMap.ParagraphText(paragraph);
            var matches = Placeholders.Matches(text);
            if (cell is not null && paragraph == cell.GetFirstChild<W.Paragraph>() && matches.Count == 1 &&
                matches[0].Value == text.Trim() && Labels.TryGetValue(matches[0].Groups[1].Value, out var cellField) &&
                FillCell(cellField, cell, allowOverwriteExisting: paragraph.NextSibling<W.Paragraph>() is not null))
                continue;
            foreach (Match match in matches.Cast<Match>().Reverse())
            {
                if (!Labels.TryGetValue(match.Groups[1].Value, out var field)) continue;
                if (field == "body")
                {
                    ReplaceText(paragraph, match, "");
                    if (!bodyTargets.Contains(paragraph))
                        bodyTargets.Add(paragraph);
                }
                else
                    ReplaceText(paragraph, match, fields[field]);

                filledFields.Add(field);
                if (cell is not null)
                    occupied.Add(cell);
            }
        }

        if (mapping is not null)
            foreach (var field in DocxTemplateMapping.Fields)
                if (mapping.Cells.TryGetValue(field, out var target) && cells.TryGetValue(target, out var cell))
                    FillCell(field, cell, allowOverwriteExisting: true);

        foreach (var (target, labelCell) in cells)
        {
            if (occupied.Contains(labelCell)) continue;
            var label = CellLabel(labelCell);
            if (!Labels.TryGetValue(label, out var field)) continue;
            if (!cells.TryGetValue(target with { ColIndex = target.ColIndex + 1 }, out var valueCell) &&
                target.ColIndex == 0 && field is ("summary" or "discussion" or "qa" or "followUps" or "body"))
                cells.TryGetValue(target with { RowIndex = target.RowIndex + 1, ColIndex = 0 }, out valueCell);
            if (valueCell is not null)
                FillCell(field, valueCell, allowOverwriteExisting: true);
        }
        if (reportLanguage == ReportLanguage.English)
            TranslateKoreanTemplateLabels(part);
        return bodyTargets;

        bool FillCell(string field, W.TableCell cell, bool allowOverwriteExisting)
        {
            if (filledFields.Contains(field) || occupied.Contains(cell) || !CanFillCell(cell, allowOverwriteExisting))
                return false;
            if (field == "body")
                bodyTargets.Add(cell);
            else
                ReplaceCellContent(cell, field, fields[field], renderer);
            occupied.Add(cell);
            filledFields.Add(field);
            return true;
        }
    }

    private static HashSet<W.TableCell> ReplaceActionItemRows(MainDocumentPart part,
        IReadOnlyList<MeetingFollowUp> followUps, HashSet<string> filledFields)
    {
        var occupied = new HashSet<W.TableCell>();
        var items = followUps.Where(item => !string.IsNullOrWhiteSpace(item.Task)).ToArray();
        foreach (var table in DocxTemplateMap.Roots(part).SelectMany(root => root.Descendants<W.Table>()).ToArray())
        {
            var rows = table.Descendants<W.TableRow>().Where(row => row.Ancestors<W.Table>().First() == table)
                .Select(row => (Row: row, Cells: RowCells(row))).ToArray();
            for (var index = 0; index < rows.Length; index++)
            {
                var (header, headerCells) = rows[index];
                if (!IsActionItemHeader(headerCells))
                    continue;

                var start = index + 1;
                while (index + 1 < rows.Length)
                {
                    var (row, cells) = rows[index + 1];
                    if (cells.Length == 0 || IsSectionLabel(CellLabel(cells[0])) ||
                        IsActionItemHeader(cells) || HasProtectedContent(row))
                        break;
                    index++;
                }
                if (index < start)
                    continue;

                var templateRow = (W.TableRow)rows[start].Row.CloneNode(true);
                foreach (var (row, cells) in rows[start..(index + 1)])
                {
                    occupied.UnionWith(cells);
                    row.Remove();
                }

                occupied.UnionWith(headerCells);
                OpenXmlElement anchor = header;
                for (var itemIndex = 0; itemIndex < Math.Max(1, items.Length); itemIndex++)
                {
                    var newRow = (W.TableRow)templateRow.CloneNode(true);
                    var cells = RowCells(newRow);
                    string[] values = [];
                    if (items.Length > 0)
                    {
                        var item = items[itemIndex];
                        var number = (itemIndex + 1).ToString();
                        values = cells.Length switch
                        {
                            >= 4 => [number, item.Task, item.Owner, item.DueDate],
                            3 => [item.Task, item.Owner, item.DueDate],
                            2 => [number, item.Task],
                            _ => [item.Task]
                        };
                    }
                    for (var column = 0; column < cells.Length; column++)
                        ReplaceCellText(cells[column], column < values.Length ? values[column] : "");
                    anchor = anchor.InsertAfterSelf(newRow);
                    occupied.UnionWith(cells);
                }
                filledFields.Add("followUps");
            }
        }
        return occupied;

        static W.TableCell[] RowCells(W.TableRow row) => row.Descendants<W.TableCell>()
            .Where(cell => cell.Ancestors<W.TableRow>().First() == row).ToArray();

        static bool IsActionItemHeader(W.TableCell[] cells)
        {
            var labels = cells.Select(CellLabel).ToArray();
            return labels.Contains("할 일 목록") || labels.Contains("Action Items", StringComparer.OrdinalIgnoreCase) ||
                (labels.Any(label => label is "후속 조치" or "실행 과제" or "액션 아이템" or "Follow-Up" or "Follow-Ups" or "Action Items") &&
                labels.Any(label => label is "담당자" or "기한" or "Owner" or "Due Date"));
        }
    }

    private static void ReplaceCellContent(W.TableCell cell, string field, string value, WordRenderer renderer)
    {
        if (field is "summary" or "discussion" or "qa" or "followUps")
        {
            FillReportBody(cell, renderer.Blocks(value, preserveSoftBreaks: true).ToArray());
            return;
        }

        ReplaceCellText(cell, value, preserveRunProperties: true);
    }

    private static void ReplaceCellText(W.TableCell cell, string value, bool preserveRunProperties = false)
    {
        var paragraph = cell.GetFirstChild<W.Paragraph>() ?? cell.AppendChild(new W.Paragraph());
        var replacement = Run(string.IsNullOrWhiteSpace(value) ? "" : value, "18");
        if (preserveRunProperties && paragraph.Descendants<W.RunProperties>().FirstOrDefault() is { } runProperties)
            replacement.RunProperties = (W.RunProperties)runProperties.CloneNode(true);
        foreach (var child in cell.ChildElements.Where(child => child is not W.TableCellProperties && child != paragraph).ToArray())
            child.Remove();
        foreach (var child in paragraph.ChildElements.Where(child => child is not W.ParagraphProperties).ToArray())
            child.Remove();
        paragraph.Append(replacement);
    }

    internal static void FillReportBody(OpenXmlElement target, IReadOnlyList<OpenXmlElement> content)
    {
        if (target is W.TableCell cell)
        {
            foreach (var paragraph in cell.Elements<W.Paragraph>().ToArray())
                paragraph.Remove();
            foreach (var block in content)
                cell.Append(block.CloneNode(true));
            if (cell.LastChild is not W.Paragraph)
                cell.Append(new W.Paragraph());
            return;
        }

        var placeholder = (W.Paragraph)target;
        if (placeholder.Parent is W.Body or W.TableCell or W.Header or W.Footer
            or W.SdtContentBlock or W.TextBoxContent or W.CustomXmlBlock or W.Footnote or W.Endnote)
        {
            OpenXmlElement anchor = placeholder;
            foreach (var block in content)
                anchor = anchor.InsertAfterSelf(block.CloneNode(true));
            if (placeholder.Parent is W.TableCell && anchor is W.Table && anchor.NextSibling() is null)
                anchor.InsertAfterSelf(new W.Paragraph());
        }
        else
        {
            placeholder.Append(Run(string.Join("\n", content.Select(block => block.InnerText)), "18"));
        }
    }

    private static string CellLabel(W.TableCell cell) => DocxTemplateMap.CellText(cell).TrimEnd(':', '：', ' ');

    private static void TranslateKoreanTemplateLabels(MainDocumentPart part)
    {
        foreach (var (_, cell) in DocxTemplateMap.EnumerateCells(part))
        {
            if (HasProtectedContent(cell))
                continue;
            var raw = DocxTemplateMap.CellText(cell).Trim();
            var label = raw.TrimEnd(':', '：', ' ');
            if (KoreanToEnglishLabels.TryGetValue(label, out var english))
                ReplaceCellText(cell, english, preserveRunProperties: true);
        }
    }

    private static bool IsSectionLabel(string text) =>
        Labels.ContainsKey(text) || text is "회의록" or "파트너링 미팅 보고서" or "교육 결과보고서"
            or "Meeting Minutes" or "Partnering Meeting Report" or "Training / Seminar Report";

    private static bool HasProtectedContent(OpenXmlElement element) =>
        element.Descendants<W.Table>().Any() || element.Descendants<W.Drawing>().Any() ||
        element.Descendants<W.Picture>().Any() || element.Descendants<W.FieldChar>().Any() ||
        element.Descendants<W.SimpleField>().Any();

    private static bool CanFillCell(W.TableCell cell, bool allowOverwriteExisting)
    {
        if (!cell.ChildElements.All(child => child is W.TableCellProperties or W.Paragraph) || HasProtectedContent(cell))
            return false;

        var text = CellLabel(cell);
        if (IsSectionLabel(text) || text is "No." or "담당자" or "기한" or "Owner" or "Due Date")
            return false;

        return allowOverwriteExisting || string.IsNullOrWhiteSpace(text) ||
            (cell.Elements<W.Paragraph>().Count() == 1 && Placeholders.Match(text) is
                { Success: true, Index: 0 } match && match.Length == text.Length);
    }

    private static void ReplaceText(W.Paragraph paragraph, Match match, string value)
    {
        var offset = 0;
        foreach (var node in DocxTemplateMap.TextNodes(paragraph).ToArray())
        {
            var end = offset + node.Text.Length;
            if (end > match.Index && offset < match.Index + match.Length)
            {
                var startInNode = Math.Max(0, match.Index - offset);
                var endInNode = Math.Min(node.Text.Length, match.Index + match.Length - offset);
                SetText(node, node.Text[..startInNode] + (offset <= match.Index ? value : "") + node.Text[endInNode..]);
            }
            offset = end;
        }
    }

    private static void SetText(W.Text node, string value)
    {
        var lines = value.ReplaceLineEndings("\n").Split('\n');
        node.Text = lines[0];
        node.Space = SpaceProcessingModeValues.Preserve;
        OpenXmlElement anchor = node;
        foreach (var line in lines.Skip(1))
        {
            anchor = anchor.InsertAfterSelf(new W.Break());
            anchor = anchor.InsertAfterSelf(new W.Text(line) { Space = SpaceProcessingModeValues.Preserve });
        }
    }

    private static void InsertReportBody(W.Body body, IEnumerable<OpenXmlElement> content)
    {
        var placeholder = body.Descendants<W.SdtBlock>().FirstOrDefault(block =>
            block.SdtProperties?.GetFirstChild<W.Tag>()?.Val?.Value == "LectureNotes.ReportBody");
        var anchor = (OpenXmlElement?)placeholder ?? body.Elements<W.SectionProperties>().LastOrDefault();
        foreach (var element in content)
            if (anchor is null)
                body.AppendChild(element);
            else
                anchor.InsertBeforeSelf(element);
        var cell = placeholder?.Parent as W.TableCell;
        placeholder?.Remove();
        if (cell is { LastChild: W.Table })
            cell.Append(new W.Paragraph());
    }
}
