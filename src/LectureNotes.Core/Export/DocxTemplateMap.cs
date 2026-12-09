using System.Security.Cryptography;
using System.Text.Json;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using LectureNotes.Core.Services;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace LectureNotes.Core.Export;

public sealed record CellTarget(int TableIndex, int RowIndex, int ColIndex);

public sealed record DocxTemplateMapping(string TemplateHash, IReadOnlyDictionary<string, CellTarget> Cells, int SchemaVersion = 0)
{
    public const int CurrentSchemaVersion = 2;

    internal static IReadOnlyList<string> Fields { get; } =
        ["title", "dateTime", "location", "company", "counterparty", "author", "reviewer", "authorReviewer",
            "attendees", "summary", "discussion", "qa", "followUps", "body"];
}

public sealed record DocxTemplateCell(int TableIndex, int RowIndex, int ColIndex, string Text, bool IsEmpty, bool IsPlaceholder);

public static class DocxTemplateMap
{
    public static string ComputeHash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static (string Hash, IReadOnlyList<DocxTemplateCell> Cells) Extract(string path)
    {
        using var stream = File.OpenRead(path);
        var hash = Convert.ToHexString(SHA256.HashData(stream));
        stream.Position = 0;
        using var document = WordprocessingDocument.Open(stream, false);
        var part = document.MainDocumentPart ?? throw new InvalidDataException("템플릿 본문을 열 수 없습니다.");
        var cells = EnumerateCells(part).Select(entry =>
        {
            var (target, cell) = entry;
            var value = CellText(cell);
            return new DocxTemplateCell(target.TableIndex, target.RowIndex, target.ColIndex,
                value[..Math.Min(120, value.Length)], string.IsNullOrWhiteSpace(value), IsPlaceholder(value));
        }).ToArray();
        return (hash, cells);
    }

    internal static IEnumerable<OpenXmlElement> Roots(MainDocumentPart part)
    {
        if (part.Document.Body is { } body) yield return body;
        foreach (var header in part.HeaderParts.OrderBy(x => x.Uri.ToString(), StringComparer.Ordinal))
            yield return header.Header;
        foreach (var footer in part.FooterParts.OrderBy(x => x.Uri.ToString(), StringComparer.Ordinal))
            yield return footer.Footer;
        if (part.FootnotesPart?.Footnotes is { } footnotes) yield return footnotes;
        if (part.EndnotesPart?.Endnotes is { } endnotes) yield return endnotes;
    }

    internal static IEnumerable<(CellTarget Target, W.TableCell Cell)> EnumerateCells(MainDocumentPart part)
    {
        var tables = Roots(part).SelectMany(root => root.Descendants<W.Table>());
        foreach (var (table, tableIndex) in tables.Select((item, index) => (item, index)))
        {
            var rows = table.Descendants<W.TableRow>().Where(row => row.Ancestors<W.Table>().First() == table);
            foreach (var (row, rowIndex) in rows.Select((item, index) => (item, index)))
            {
                var cells = row.Descendants<W.TableCell>().Where(cell => cell.Ancestors<W.TableRow>().First() == row);
                foreach (var (cell, colIndex) in cells.Select((item, index) => (item, index)))
                    yield return (new CellTarget(tableIndex, rowIndex, colIndex), cell);
            }
        }
    }

    internal static string CellText(W.TableCell cell) => string.Join(" ", cell.Descendants<W.Paragraph>()
        .Where(paragraph => paragraph.Ancestors<W.TableCell>().First() == cell)
        .Select(ParagraphText)).Trim();

    internal static string ParagraphText(W.Paragraph paragraph) => string.Concat(TextNodes(paragraph).Select(text => text.Text));

    internal static IEnumerable<W.Text> TextNodes(W.Paragraph paragraph) =>
        paragraph.Descendants<W.Text>().Where(text => text.Ancestors<W.Paragraph>().First() == paragraph);

    private static bool IsPlaceholder(string text) => text.Contains("{{", StringComparison.Ordinal) &&
        text.Contains("}}", StringComparison.Ordinal);
}

public sealed class DocxTemplateMapStore
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly string _path;
    private readonly string? _legacyPath;

    public DocxTemplateMapStore(string? path = null)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lecture Notes");
        _path = path ?? Path.Combine(folder, "docx-template-maps.json");
        _legacyPath = path is null ? Path.Combine(folder, "template-maps.json") : null;
    }

    public DocxTemplateMapping? Find(string hash) =>
        Load().GetValueOrDefault(hash) is { SchemaVersion: >= DocxTemplateMapping.CurrentSchemaVersion } mapping
            ? mapping : null;

    public async Task<DocxTemplateMapping> GetOrAnalyzeAsync(string hash,
        Func<CancellationToken, Task<IReadOnlyDictionary<string, CellTarget>>> analyze, CancellationToken cancellationToken,
        bool refresh = false)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var mappings = Load();
            if (!refresh && mappings.GetValueOrDefault(hash) is
                { SchemaVersion: >= DocxTemplateMapping.CurrentSchemaVersion } existing)
                return existing;
            var mapping = new DocxTemplateMapping(hash, await analyze(cancellationToken).ConfigureAwait(false),
                DocxTemplateMapping.CurrentSchemaVersion);
            mappings[hash] = mapping;
            await AtomicFile.WriteJsonAsync(_path, mappings, cancellationToken).ConfigureAwait(false);
            return mapping;
        }
        finally { Gate.Release(); }
    }

    private Dictionary<string, DocxTemplateMapping> Load()
    {
        var path = File.Exists(_path) ? _path : _legacyPath;
        if (path is null) return new();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<Dictionary<string, DocxTemplateMapping>>(stream, ArchiveJson.Options) ?? new();
        }
        catch (JsonException) { return new(); }
        catch (FileNotFoundException) { return new(); }
    }
}
