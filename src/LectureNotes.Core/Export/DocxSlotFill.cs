using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace LectureNotes.Core.Export;

public sealed record DocxTextSlot(string Id, string Kind, int? TableIndex, int? RowIndex, int? ColIndex,
    int ParagraphIndex, string Text, bool IsEmpty, bool IsBold);

public sealed record DocxSlotReplacement(string SlotId, string Text);

public sealed record DocxAiFillPlan(IReadOnlyList<DocxSlotReplacement> Replacements, string? RichBodySlotId);

public static class DocxSlotFill
{
    public static IReadOnlyList<DocxTextSlot> Extract(string path)
    {
        using var document = WordprocessingDocument.Open(path, false);
        var part = document.MainDocumentPart ?? throw new InvalidDataException("템플릿 본문을 열 수 없습니다.");
        return EnumerateSlots(part).Select(entry => entry.Slot).ToArray();
    }

    internal static IReadOnlyList<(DocxTextSlot Slot, W.Paragraph Paragraph)> EnumerateSlots(MainDocumentPart part)
    {
        var body = part.Document.Body ?? throw new InvalidDataException("템플릿 본문을 열 수 없습니다.");
        var slots = new List<(DocxTextSlot, W.Paragraph)>();
        foreach (var (paragraph, index) in body.Elements<W.Paragraph>().Select((value, index) => (value, index)))
        {
            if (!HasProtectedContent(paragraph))
                AddSlot($"P{index}", paragraph, index);
        }

        var tables = body.Descendants<W.Table>().Where(table => !table.Ancestors<W.TableCell>().Any());
        foreach (var (table, t) in tables.Select((value, index) => (value, index)))
        {
            var rows = table.Descendants<W.TableRow>().Where(row => row.Ancestors<W.Table>().First() == table);
            foreach (var (row, r) in rows.Select((value, index) => (value, index)))
            {
                var cells = row.Descendants<W.TableCell>().Where(cell => cell.Ancestors<W.TableRow>().First() == row);
                foreach (var (cell, c) in cells.Select((value, index) => (value, index)))
                {
                    if (cell.Descendants<W.Table>().Any() || HasProtectedContent(cell))
                        continue;

                    foreach (var (paragraph, p) in cell.Elements<W.Paragraph>().Select((value, index) => (value, index)))
                        AddSlot($"T{t}R{r}C{c}P{p}", paragraph, p, t, r, c);
                }
            }
        }

        return slots;

        void AddSlot(string id, W.Paragraph paragraph, int index, int? table = null, int? row = null, int? col = null)
        {
            var text = DocxTemplateMap.ParagraphText(paragraph);
            var isEmpty = string.IsNullOrWhiteSpace(text);
            if (isEmpty && table is null)
                return;

            var firstTextRun = paragraph.Descendants<W.Run>()
                .FirstOrDefault(run => !string.IsNullOrWhiteSpace(run.InnerText));
            var isBold = firstTextRun?.RunProperties?.Bold is { } bold && bold.Val?.Value != false;
            var limit = Math.Min(200, text.Length);
            if (limit < text.Length && char.IsHighSurrogate(text[limit - 1]))
                limit--;
            slots.Add((new DocxTextSlot(id, table is null ? "paragraph" : "cell_paragraph", table, row, col,
                index, text[..limit], isEmpty, isBold), paragraph));
        }
    }

    internal static void Apply(MainDocumentPart part, DocxAiFillPlan plan, IReadOnlyList<OpenXmlElement> detailBlocks)
    {
        var paragraphs = EnumerateSlots(part).ToDictionary(entry => entry.Slot.Id, entry => entry.Paragraph,
            StringComparer.Ordinal);
        W.TableCell? richBodyCell = null;
        if (!string.IsNullOrWhiteSpace(plan.RichBodySlotId) &&
            paragraphs.TryGetValue(plan.RichBodySlotId, out var richBodyParagraph))
        {
            richBodyCell = richBodyParagraph.Ancestors<W.TableCell>().FirstOrDefault();
            DocumentExporter.FillReportBody((OpenXmlElement?)richBodyCell ?? richBodyParagraph, detailBlocks);
            if (richBodyCell is null)
                richBodyParagraph.Remove();
        }

        foreach (var replacement in plan.Replacements)
        {
            if (!paragraphs.TryGetValue(replacement.SlotId, out var paragraph) || paragraph.Parent is null)
                continue;
            if (richBodyCell is not null && paragraph.Ancestors<W.TableCell>().Contains(richBodyCell))
                continue;

            var run = new W.Run();
            if (paragraph.Descendants<W.Run>().FirstOrDefault()?.RunProperties is { } properties)
                run.RunProperties = (W.RunProperties)properties.CloneNode(true);

            var text = string.IsNullOrWhiteSpace(replacement.Text) ? "" : replacement.Text;
            var lines = text.ReplaceLineEndings("\n").Split('\n');
            for (var index = 0; index < lines.Length; index++)
            {
                if (index > 0)
                    run.Append(new W.Break());
                run.Append(new W.Text(lines[index]) { Space = SpaceProcessingModeValues.Preserve });
            }

            foreach (var child in paragraph.ChildElements.Where(child => child is not W.ParagraphProperties).ToArray())
                child.Remove();
            paragraph.Append(run);
        }
    }

    private static bool HasProtectedContent(OpenXmlElement element) =>
        element.Descendants<W.Drawing>().Any() || element.Descendants<W.Picture>().Any() ||
        element.Descendants<W.FieldChar>().Any() || element.Descendants<W.SimpleField>().Any();
}
