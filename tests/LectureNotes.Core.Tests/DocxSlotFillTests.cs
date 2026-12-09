using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using LectureNotes.Core.Export;
using LectureNotes.Core.Services;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace LectureNotes.Core.Tests;

public sealed class DocxSlotFillTests
{
    [Fact]
    public async Task FillsMultiTableTemplateAndPreservesLabelsStylesAndFields()
    {
        using var temp = new TemporaryDirectory();
        var template = temp.FilePath("template.docx");
        var output = temp.FilePath("output.docx");
        var date = new W.Paragraph(
            new W.ParagraphProperties(new W.Justification { Val = W.JustificationValues.Center }),
            new W.Run(new W.RunProperties(new W.Italic(), new W.Color { Val = "234567" },
                new W.FontSize { Val = "24" }), new W.Text("202X.")),
            new W.Run(new W.Text("00.00")));
        var pageField = new W.SimpleField(new W.Run(new W.Text("1"))) { Instruction = "PAGE" };
        CreateTemplate(template, Paragraph("핵심 요약"), Paragraph("이전 예시 요약"), Paragraph(" "),
            Table(1, new W.TableRow(new W.TableCell(Paragraph("일시", bold: true), date))),
            Table(3, new W.TableRow(Cell("실행 과제"), Cell("담당자"), Cell("기한")),
                new W.TableRow(Cell("이전 과제 1"), Cell("홍길동"), Cell("202X.01.01")),
                new W.TableRow(Cell("이전 과제 2"), Cell("이전 담당자"), Cell("202X.02.02"))),
            Table(1, new W.TableRow(new W.TableCell(new W.Paragraph(pageField), Paragraph("필드와 같은 셀")))));

        string fieldXml;
        using (var original = WordprocessingDocument.Open(template, false))
            fieldXml = Assert.Single(original.MainDocumentPart!.Document.Descendants<W.SimpleField>()).OuterXml;

        var slots = DocxSlotFill.Extract(template);
        Assert.Equal(new DocxTextSlot("P0", "paragraph", null, null, null, 0, "핵심 요약", false, false), slots[0]);
        Assert.Equal("P1", slots[1].Id);
        Assert.Equal(new DocxTextSlot("T0R0C0P0", "cell_paragraph", 0, 0, 0, 0, "일시", false, true), slots[2]);
        Assert.Equal("202X.00.00", slots.Single(slot => slot.Id == "T0R0C0P1").Text);
        Assert.DoesNotContain(slots, slot => slot.Id == "P2" || slot.TableIndex == 2);

        var plan = new DocxAiFillPlan([
            new("P1", "새 요약\n다음 단계"),
            new("T0R0C0P1", "2026.12.09"),
            new("T1R1C0P0", "검토 자료 공유"), new("T1R1C1P0", "김연구"), new("T1R1C2P0", "12.10"),
            new("T1R2C0P0", ""), new("T1R2C1P0", " \n "), new("T1R2C2P0", ""),
            new("T2R0C0P0", "필드 변경 시도"), new("P999", "없는 슬롯")
        ], null);
        await DocumentExporter.ExportAsync(output, new FinalReport { Markdown = "# 새 회의" },
            LectureNotes.Core.Export.DocumentFormat.Docx, templatePath: template, aiFillPlan: plan);

        using var document = WordprocessingDocument.Open(output, false);
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(document));
        var body = document.MainDocumentPart!.Document.Body!;
        Assert.Equal("핵심 요약", body.Elements<W.Paragraph>().First().InnerText);
        var summary = body.Elements<W.Paragraph>().ElementAt(1);
        Assert.Equal(new[] { "새 요약", "다음 단계" }, summary.Descendants<W.Text>().Select(text => text.Text).ToArray());
        Assert.Single(summary.Descendants<W.Break>());
        var metadata = body.Elements<W.Table>().First().Descendants<W.Paragraph>().ToArray();
        Assert.Equal("일시", metadata[0].InnerText);
        Assert.NotNull(metadata[0].Descendants<W.Bold>().Single());
        Assert.Equal("2026.12.09", metadata[1].InnerText);
        Assert.Equal(W.JustificationValues.Center, metadata[1].ParagraphProperties!.Justification!.Val!.Value);
        var dateStyle = Assert.Single(metadata[1].Elements<W.Run>()).RunProperties!;
        Assert.NotNull(dateStyle.Italic);
        Assert.Equal("234567", dateStyle.Color!.Val!.Value);
        Assert.Equal("24", dateStyle.FontSize!.Val!.Value);
        var actions = body.Elements<W.Table>().ElementAt(1).Elements<W.TableRow>().ToArray();
        Assert.Equal("실행 과제", actions[0].Elements<W.TableCell>().First().InnerText);
        Assert.Equal(new[] { "검토 자료 공유", "김연구", "12.10" },
            actions[1].Elements<W.TableCell>().Select(cell => cell.InnerText).ToArray());
        Assert.All(actions[2].Elements<W.TableCell>(), cell => Assert.Equal("", Assert.Single(cell.Elements<W.Paragraph>()).InnerText));
        Assert.Equal(fieldXml, Assert.Single(body.Descendants<W.SimpleField>()).OuterXml);
        Assert.Contains("필드와 같은 셀", body.InnerText);
        Assert.DoesNotContain("이전 예시 요약", body.InnerText);
        Assert.DoesNotContain("202X", body.InnerText);
        Assert.DoesNotContain("이전 과제", body.InnerText);
        Assert.DoesNotContain("홍길동", body.InnerText);
        Assert.DoesNotContain("이전 담당자", body.InnerText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RichBodyInsertsFormattedDetailsAndSkipsConflictingReplacements(bool inCell)
    {
        using var temp = new TemporaryDirectory();
        var template = temp.FilePath("template.docx");
        var output = temp.FilePath("output.docx");
        CreateTemplate(template, Paragraph("상세 진행 내용"), inCell
            ? Table(1, new W.TableRow(new W.TableCell(Paragraph("이전 본문"), Paragraph("이전 둘째 문단"))))
            : Paragraph("이전 본문"));
        var report = new FinalReport
        {
            Markdown = """
                # 새 회의 제목

                ## 핵심 요약

                반복하지 않을 요약

                ## 토론 내용

                - 검토한 자료
                - 논의한 기준

                ## 후속 조치

                - 반복하지 않을 과제
                """
        };
        var slotId = inCell ? "T0R0C0P0" : "P1";
        var plan = new DocxAiFillPlan([new(slotId, "충돌"), new("T0R0C0P1", "충돌")], slotId);

        await DocumentExporter.ExportAsync(output, report, LectureNotes.Core.Export.DocumentFormat.Docx,
            templatePath: template, aiFillPlan: plan);

        using var document = WordprocessingDocument.Open(output, false);
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(document));
        var body = document.MainDocumentPart!.Document.Body!;
        var container = inCell ? (OpenXmlElement)Assert.Single(body.Descendants<W.TableCell>()) : body;
        if (inCell)
            Assert.IsType<W.Paragraph>(container.LastChild);
        Assert.Contains(container.Elements<W.Paragraph>(), paragraph =>
            paragraph.InnerText == "토론 내용" && paragraph.Descendants<W.Bold>().Any());
        Assert.Equal(2, container.Descendants<W.NumberingProperties>().Count());
        Assert.Contains("검토한 자료", container.InnerText);
        Assert.DoesNotContain("새 회의 제목", body.InnerText);
        Assert.DoesNotContain("반복하지 않을", body.InnerText);
        Assert.DoesNotContain("이전", body.InnerText);
        Assert.DoesNotContain("충돌", body.InnerText);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("T0R0C0P0")]
    public async Task RequestsStrictSchemaAndParsesFillPlan(string? richBodySlotId)
    {
        const string slots = """[{"id":"P1","kind":"paragraph"},{"id":"T0R0C0P0","kind":"cell_paragraph"}]""";
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.EndsWith("/responses", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = body.RootElement;
            Assert.Equal(AppSettings.ProductionModel, root.GetProperty("model").GetString());
            Assert.Equal(AppSettings.ProductionReasoningEffort, root.GetProperty("reasoning").GetProperty("effort").GetString());
            Assert.False(root.GetProperty("store").GetBoolean());
            using var input = JsonDocument.Parse(root.GetProperty("input").GetString()!);
            Assert.Equal("새 회의", input.RootElement.GetProperty("metadata").GetProperty("title").GetString());
            Assert.Equal("## 요약\n\n새 내용", input.RootElement.GetProperty("reportMarkdown").GetString());
            Assert.Equal("P1", input.RootElement.GetProperty("slots")[0].GetProperty("id").GetString());
            var format = root.GetProperty("text").GetProperty("format");
            Assert.Equal("json_schema", format.GetProperty("type").GetString());
            Assert.True(format.GetProperty("strict").GetBoolean());
            var schema = format.GetProperty("schema");
            Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
            Assert.Equal(2, schema.GetProperty("required").GetArrayLength());
            var properties = schema.GetProperty("properties");
            var item = properties.GetProperty("replacements").GetProperty("items");
            Assert.False(item.GetProperty("additionalProperties").GetBoolean());
            Assert.Equal(2, item.GetProperty("required").GetArrayLength());
            Assert.Equal("string", item.GetProperty("properties").GetProperty("slotId").GetProperty("type").GetString());
            Assert.Equal("string", item.GetProperty("properties").GetProperty("text").GetProperty("type").GetString());
            var types = properties.GetProperty("richBodySlotId").GetProperty("anyOf");
            Assert.Equal(new[] { "string", "null" }, types.EnumerateArray().Select(type => type.GetProperty("type").GetString()).ToArray());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    status = "completed",
                    output_text = JsonSerializer.Serialize(new
                    {
                        replacements = new[] { new { slotId = "P1", text = "새 내용" } },
                        richBodySlotId
                    })
                })
            };
        }));

        var plan = await new OpenAIClient(http, "test-key").FillDocxTemplateAsync(slots, "## 요약\n\n새 내용",
            new Dictionary<string, string> { ["title"] = "새 회의" });

        Assert.Equal(new DocxSlotReplacement("P1", "새 내용"), Assert.Single(plan.Replacements));
        Assert.Equal(richBodySlotId, plan.RichBodySlotId);
    }

    private static void CreateTemplate(string path, params OpenXmlElement[] blocks)
    {
        using var document = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var body = new W.Body(blocks);
        body.Append(new W.SectionProperties());
        document.AddMainDocumentPart().Document = new W.Document(body);
    }

    private static W.Table Table(int columns, params W.TableRow[] rows)
    {
        var table = new W.Table(new W.TableProperties(),
            new W.TableGrid(Enumerable.Range(0, columns).Select(_ => new W.GridColumn())));
        table.Append(rows);
        return table;
    }

    private static W.TableCell Cell(string text) => new(Paragraph(text));

    private static W.Paragraph Paragraph(string text, bool bold = false)
    {
        var run = new W.Run(new W.Text(text) { Space = SpaceProcessingModeValues.Preserve });
        if (bold)
            run.RunProperties = new W.RunProperties(new W.Bold());
        return new W.Paragraph(run);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
