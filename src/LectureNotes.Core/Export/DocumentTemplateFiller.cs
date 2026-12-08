using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace LectureNotes.Core.Export;

public static partial class DocumentExporter
{
    private static readonly Dictionary<string, string> Labels = new(StringComparer.Ordinal)
    {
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
        DocxTemplateMapping? mapping, HashSet<string> filledFields)
    {
        var cells = DocxTemplateMap.EnumerateCells(part).ToDictionary(x => x.Target, x => x.Cell);
        var occupied = new HashSet<W.TableCell>();
        var bodyTargets = new List<OpenXmlElement>();
        foreach (var paragraph in DocxTemplateMap.Roots(part).SelectMany(root => root.Descendants<W.Paragraph>()).ToArray())
        {
            var matches = Placeholders.Matches(DocxTemplateMap.ParagraphText(paragraph));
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
                if (paragraph.Ancestors<W.TableCell>().FirstOrDefault() is { } cell)
                    occupied.Add(cell);
            }
        }

        if (mapping is not null)
            foreach (var field in DocxTemplateMapping.Fields)
                if (mapping.Cells.TryGetValue(field, out var target) && cells.TryGetValue(target, out var cell))
                    FillCell(field, cell);

        foreach (var (target, labelCell) in cells)
        {
            if (occupied.Contains(labelCell)) continue;
            var label = DocxTemplateMap.CellText(labelCell).TrimEnd(':', '：', ' ');
            if (Labels.TryGetValue(label, out var field) &&
                cells.TryGetValue(target with { ColIndex = target.ColIndex + 1 }, out var valueCell))
                FillCell(field, valueCell);
        }
        return bodyTargets;

        void FillCell(string field, W.TableCell cell)
        {
            if (filledFields.Contains(field) || occupied.Contains(cell) || !CanFillCell(cell)) return;
            if (field != "body" && string.IsNullOrWhiteSpace(fields[field])) return;
            if (field == "body")
                bodyTargets.Add(cell);
            else
            {
                var paragraph = cell.Elements<W.Paragraph>().FirstOrDefault();
                if (paragraph is null)
                    cell.Append(paragraph = new W.Paragraph());
                var nodes = DocxTemplateMap.TextNodes(paragraph).ToArray();
                if (nodes.Length == 0)
                    paragraph.Append(Run(fields[field], "18"));
                else
                {
                    SetText(nodes[0], fields[field]);
                    foreach (var node in nodes.Skip(1))
                        node.Text = "";
                }
            }
            occupied.Add(cell);
            filledFields.Add(field);
        }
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

    private static bool CanFillCell(W.TableCell cell) =>
        cell.ChildElements.All(child => child is W.TableCellProperties or W.Paragraph) &&
        !cell.Descendants<W.Drawing>().Any() && !cell.Descendants<W.Picture>().Any() &&
        !cell.Descendants<W.FieldChar>().Any() && !cell.Descendants<W.SimpleField>().Any() &&
        (string.IsNullOrWhiteSpace(DocxTemplateMap.CellText(cell)) ||
            (cell.Elements<W.Paragraph>().Count() == 1 && Placeholders.Match(DocxTemplateMap.CellText(cell)) is
                { Success: true, Index: 0 } match && match.Length == DocxTemplateMap.CellText(cell).Length));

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
