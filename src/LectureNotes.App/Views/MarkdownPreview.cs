using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Block = System.Windows.Documents.Block;
using Inline = System.Windows.Documents.Inline;
using MarkdownTable = Markdig.Extensions.Tables.Table;

namespace LectureNotes.App.Views;

internal static class MarkdownPreview
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().DisableHtml().Build();

    public static FlowDocument Create(string text, bool compact = false)
    {
        var document = new FlowDocument
        {
            PagePadding = compact ? new Thickness(0) : new Thickness(16, 10, 16, 10),
            FontFamily = new FontFamily("Malgun Gothic, Segoe UI"),
            FontSize = compact ? 14 : 15, LineHeight = compact ? 21 : 24,
            Foreground = new SolidColorBrush(Color.FromRgb(23, 36, 58))
        };
        if (string.IsNullOrWhiteSpace(text))
            document.Blocks.Add(new Paragraph(new Run("보고서를 생성하거나 마크다운 편집에서 작성하세요.")) { Foreground = Brushes.SlateGray });
        else
            foreach (var node in Blocks(Markdown.Parse(text, Pipeline))) document.Blocks.Add(node);
        return document;
    }

    private static IEnumerable<Block> Blocks(ContainerBlock container)
    {
        foreach (var block in container)
        {
            switch (block)
            {
                case HeadingBlock heading:
                    var title = ParagraphOf(heading.Inline);
                    title.FontSize = heading.Level == 1 ? 26 : heading.Level == 2 ? 21 : 17;
                    title.FontWeight = FontWeights.SemiBold;
                    title.Margin = new Thickness(0, 14, 0, 7);
                    yield return title;
                    break;
                case ParagraphBlock paragraph:
                    yield return ParagraphOf(paragraph.Inline);
                    break;
                case ListBlock list:
                    var view = new List { MarkerStyle = list.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc };
                    if (list.IsOrdered && int.TryParse(list.OrderedStart, out var start) && start > 0)
                        view.StartIndex = start;
                    foreach (var item in list.OfType<ListItemBlock>())
                    {
                        var row = new ListItem();
                        foreach (var nested in Blocks(item)) row.Blocks.Add(nested);
                        view.ListItems.Add(row);
                    }
                    yield return view;
                    break;
                case MarkdownTable table:
                    var display = new System.Windows.Documents.Table { CellSpacing = 0 };
                    var rows = new TableRowGroup();
                    foreach (var row in table.OfType<Markdig.Extensions.Tables.TableRow>())
                    {
                        var viewRow = new System.Windows.Documents.TableRow();
                        foreach (var cell in row.OfType<Markdig.Extensions.Tables.TableCell>())
                        {
                            var viewCell = new System.Windows.Documents.TableCell
                            {
                                Padding = new Thickness(7), BorderBrush = Brushes.LightSlateGray, BorderThickness = new Thickness(.5)
                            };
                            if (row.IsHeader)
                            {
                                viewCell.FontWeight = FontWeights.SemiBold;
                                viewCell.Background = Brushes.AliceBlue;
                            }
                            foreach (var nested in Blocks(cell)) viewCell.Blocks.Add(nested);
                            viewRow.Cells.Add(viewCell);
                        }
                        rows.Rows.Add(viewRow);
                    }
                    display.RowGroups.Add(rows);
                    yield return display;
                    break;
                case CodeBlock code:
                    yield return new Paragraph(new Run(code.Lines.ToString()))
                    { FontFamily = new FontFamily("Consolas, Malgun Gothic"), Background = Brushes.AliceBlue };
                    break;
                case ContainerBlock nested:
                    foreach (var item in Blocks(nested)) yield return item;
                    break;
            }
        }
    }

    private static Paragraph ParagraphOf(ContainerInline? source)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0, 4, 0, 6) };
        foreach (var child in Inlines(source)) paragraph.Inlines.Add(child);
        return paragraph;
    }

    private static IEnumerable<Inline> Inlines(ContainerInline? source)
    {
        if (source is null) yield break;
        foreach (var item in source)
        {
            switch (item)
            {
                case LiteralInline literal:
                    yield return new Run(literal.Content.ToString());
                    break;
                case LineBreakInline line:
                    if (line.IsHard) yield return new LineBreak();
                    else yield return new Run(" ");
                    break;
                case CodeInline code:
                    yield return new Run(code.Content) { FontFamily = new FontFamily("Consolas") };
                    break;
                case HtmlEntityInline entity:
                    yield return new Run(entity.Transcoded.ToString());
                    break;
                case EmphasisInline emphasis:
                    Span span = emphasis.DelimiterCount >= 2 ? new Bold() : new Italic();
                    foreach (var child in Inlines(emphasis)) span.Inlines.Add(child);
                    yield return span;
                    break;
                case ContainerInline nested:
                    foreach (var child in Inlines(nested)) yield return child;
                    break;
            }
        }
    }
}
