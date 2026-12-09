using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace LectureNotes.Core.Export;

public static partial class DocumentExporter
{
    private static readonly Dictionary<string, string> Labels = new(StringComparer.Ordinal)
    {
        ["날짜시간"] = "dateTime", ["일시/시간"] = "dateTime",
        ["작성자/검수자"] = "authorReviewer", ["작성자/검토자"] = "authorReviewer",
        ["회의내용 (요약)"] = "summary", ["회의내용(요약)"] = "summary", ["파트너링 내용 (요약)"] = "summary",
        ["상세 진행 내용"] = "body", ["상세내용"] = "body", ["할 일 목록"] = "followUps",
        ["제목"] = "title", ["주제"] = "title", ["교육명"] = "title", ["일시"] = "dateTime",
        ["장소"] = "location", ["회사"] = "company", ["우리 회사"] = "company", ["상대회사"] = "counterparty",
        ["상대 회사"] = "counterparty", ["외부 회사"] = "counterparty",
        ["작성자"] = "author", ["작성"] = "author", ["검토자"] = "reviewer", ["검토"] = "reviewer",
        ["참석자"] = "attendees", ["요약"] = "summary", ["핵심 요약"] = "summary",
        ["토론내용"] = "discussion", ["질의응답"] = "qa", ["Q&A"] = "qa", ["후속 조치"] = "followUps",
        ["본문"] = "body"
    };

    private static readonly Regex Placeholders = new(@"\{\{([^{}]+)\}\}");

    private static IReadOnlyList<OpenXmlElement> FillTemplate(MainDocumentPart part, Dictionary<string, string> fields,
        DocxTemplateMapping? mapping, HashSet<string> filledFields, WordRenderer renderer)
    {
        var cells = DocxTemplateMap.EnumerateCells(part).ToDictionary(x => x.Target, x => x.Cell);
        var occupied = new HashSet<W.TableCell>();
        var bodyTargets = new List<OpenXmlElement>();
        foreach (var paragraph in DocxTemplateMap.Roots(part).SelectMany(root => root.Descendants<W.Paragraph>()).ToArray())
        {
            if (paragraph.Parent is null) continue;
            var cell = paragraph.Ancestors<W.TableCell>().FirstOrDefault();
            if (cell is not null && !CanFillCell(cell, allowOverwriteExisting: true)) continue;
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

    private static void ReplaceCellContent(W.TableCell cell, string field, string value, WordRenderer renderer)
    {
        var paragraphs = cell.Elements<W.Paragraph>().ToArray();
        var paragraph = paragraphs.FirstOrDefault();
        if (paragraph is null)
            cell.Append(paragraph = new W.Paragraph());
        var runProperties = paragraph.Descendants<W.RunProperties>().FirstOrDefault();
        foreach (var extra in paragraphs.Skip(1))
            extra.Remove();

        if (!string.IsNullOrWhiteSpace(value) && field is ("summary" or "discussion" or "qa" or "followUps"))
        {
            var blocks = renderer.Blocks(value, preserveSoftBreaks: true).ToArray();
            if (blocks.Length > 0 && (blocks.Length > 1 || blocks[0].InnerText != value || blocks[0] is not W.Paragraph))
            {
                if (runProperties is not null)
                    foreach (var run in blocks.SelectMany(block => block.Descendants<W.Run>()))
                    {
                        var properties = (W.RunProperties)runProperties.CloneNode(true);
                        if (run.RunProperties?.Bold is not null)
                            properties.Bold = new W.Bold();
                        if (run.RunProperties?.Italic is not null)
                            properties.Italic = new W.Italic();
                        run.RunProperties = properties;
                    }
                FillReportBody(cell, blocks);
                return;
            }
        }

        var replacement = Run(string.IsNullOrWhiteSpace(value) ? "" : value, "18");
        if (runProperties is not null)
            replacement.RunProperties = (W.RunProperties)runProperties.CloneNode(true);
        foreach (var child in paragraph.ChildElements.Where(child => child is not W.ParagraphProperties).ToArray())
            child.Remove();
        paragraph.Append(replacement);
    }

    private static void FillReportBody(OpenXmlElement target, IReadOnlyList<OpenXmlElement> content)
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

    private static bool CanFillCell(W.TableCell cell, bool allowOverwriteExisting)
    {
        if (!cell.ChildElements.All(child => child is W.TableCellProperties or W.Paragraph) ||
            cell.Descendants<W.Table>().Any() || cell.Descendants<W.Drawing>().Any() || cell.Descendants<W.Picture>().Any() ||
            cell.Descendants<W.FieldChar>().Any() || cell.Descendants<W.SimpleField>().Any())
            return false;

        var text = CellLabel(cell);
        if (Labels.ContainsKey(text) || text is "회의록" or "파트너링 미팅 보고서" or "교육 결과보고서" or "No." or "담당자" or "기한")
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
