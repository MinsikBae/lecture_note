using System.Net;
using System.Text;
using System.Text.Json;
using LectureNotes.Core.Export;
using LectureNotes.Core.Services;

namespace LectureNotes.Core.Tests;

public sealed class OpenAIClientTests
{
    [Fact]
    public async Task StreamsDeltasAndUsesCompletedResponseAndUsage()
    {
        const string events = """
            data: {"type":"response.output_text.delta","delta":"임시"}

            data: {"type":"response.completed","response":{"output":[{"content":[{"type":"output_text","text":"최종 결과"}]}],"usage":{"input_tokens":50,"output_tokens":20,"input_tokens_details":{"cached_tokens":8},"output_tokens_details":{"reasoning_tokens":5}}}}

            data: [DONE]

            """;
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.Equal("/v1/responses", request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.False(body.RootElement.GetProperty("store").GetBoolean());
            Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
            Assert.Equal("gpt-6-luna", body.RootElement.GetProperty("model").GetString());
            Assert.Equal("low", body.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
            return Sse(events);
        }));
        var client = new OpenAIClient(http, Guid.NewGuid().ToString("N"));
        var deltas = new List<string>();
        var result = await client.GenerateFinalAsync(new SavedLecture { SourceTranscript = "회의 내용" },
            ReportStyle.Meeting, onDelta: deltas.Add);
        Assert.Equal("최종 결과", result.Markdown);
        Assert.Equal("임시", Assert.Single(deltas));
        var usage = Assert.Single(client.Usage.Records);
        Assert.Equal(50L, usage.InputTokens);
        Assert.Equal(8L, usage.CachedInputTokens);
        Assert.Equal(5L, usage.ReasoningTokens);
        Assert.True(usage.HasReturnedTokenCounts);
    }

    [Fact]
    public async Task PrematureEofFailsAndKoreanTranslationSkipsTheNetwork()
    {
        using var http = new HttpClient(new Handler((_, _) =>
            Task.FromResult(Sse("data: {\"type\":\"response.output_text.delta\",\"delta\":\"부분\"}\n\n"))));
        var client = new OpenAIClient(http, Guid.NewGuid().ToString("N"));
        Assert.Equal("원문", await client.TranslateAsync("원문", SupportedLanguage.Korean));
        Assert.Empty(client.Usage.Records);
        await Assert.ThrowsAsync<EndOfStreamException>(() => client.StreamResponseAsync("example", "입력", "최종 보고서"));
        Assert.Empty(client.Usage.Records);
    }

    [Fact]
    public async Task AssistantUsesStrictSchemaAndParsesAllRecordActions()
    {
        const string reply = """
            {"markdown":"**답변**","actions":[
              {"type":"add_alias","before":"지란명","after":"질환명"},
              {"type":"change_report_style","style":"Partnering","regenerate":true},
              {"type":"update_report","markdown":"## 요약"},
              {"type":"update_title","title":"새 제목"},
              {"type":"apply_replacements"}
            ]}
            """;
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/v1/responses", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = body.RootElement;
            Assert.Equal("gpt-6-luna", root.GetProperty("model").GetString());
            Assert.Equal("low", root.GetProperty("reasoning").GetProperty("effort").GetString());
            Assert.False(root.GetProperty("store").GetBoolean());
            var format = root.GetProperty("text").GetProperty("format");
            Assert.Equal("json_schema", format.GetProperty("type").GetString());
            Assert.True(format.GetProperty("strict").GetBoolean());
            Assert.Equal(5, format.GetProperty("schema").GetProperty("properties").GetProperty("actions")
                .GetProperty("items").GetProperty("anyOf").GetArrayLength());
            using var input = JsonDocument.Parse(root.GetProperty("input").GetString()!);
            Assert.Equal("현재 기록", input.RootElement.GetProperty("record").GetProperty("title").GetString());
            Assert.Equal("전사 원문", input.RootElement.GetProperty("record").GetProperty("source").GetString());
            Assert.Equal("이전 질문", input.RootElement.GetProperty("history")[0].GetProperty("text").GetString());
            Assert.Equal("새 요청", input.RootElement.GetProperty("request").GetString());
            return AssistantResponse(reply);
        }));

        var client = new OpenAIClient(http, Guid.NewGuid().ToString("N"));
        var result = await client.AskAssistantAsync(
            new SavedLecture { Title = "현재 기록", SourceTranscript = "전사 원문" }, "새 요청", [new("user", "이전 질문")]);

        Assert.Equal("**답변**", result.Markdown);
        Assert.Collection(result.Actions,
            action => Assert.Equal(new AddAliasAction("지란명", "질환명"), Assert.IsType<AddAliasAction>(action)),
            action => Assert.Equal(new ChangeReportStyleAction(ReportStyle.Partnering, true), Assert.IsType<ChangeReportStyleAction>(action)),
            action => Assert.Equal(new UpdateReportAction("## 요약"), Assert.IsType<UpdateReportAction>(action)),
            action => Assert.Equal(new UpdateTitleAction("새 제목"), Assert.IsType<UpdateTitleAction>(action)),
            action => Assert.IsType<ApplyReplacementsAction>(action));
    }

    [Theory]
    [InlineData("""{"type":"unknown"}""")]
    [InlineData("""{"type":"add_alias","before":"","after":"질환명"}""")]
    [InlineData("""{"type":"change_report_style","style":"Partnering","regenerate":"true"}""")]
    public async Task AssistantRejectsMalformedOrUnsupportedActions(string action)
    {
        var reply = "{\"markdown\":\"답변\",\"actions\":[" + action + "]}";
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(AssistantResponse(reply))));
        var client = new OpenAIClient(http, Guid.NewGuid().ToString("N"));

        await Assert.ThrowsAsync<InvalidDataException>(() => client.AskAssistantAsync(new SavedLecture(), "요청"));
    }

    [Fact]
    public async Task AssistantPolicyAUsesTheExactSessionOnlyReplyAndSuppressesActions()
    {
        const string refusal = "현재 열려 있는 세션의 요약·수정·양식 변경·용어 치환을 도와드릴 수 있습니다. 회의록에 관련된 질문을 해주시면 도와드리겠습니다.";
        var reply = JsonSerializer.Serialize(new
        {
            markdown = refusal,
            actions = new[] { new { type = "update_title", title = "날씨" } }
        });
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var instructions = body.RootElement.GetProperty("instructions").GetString()!;
            Assert.Contains(refusal, instructions);
            Assert.Contains("actions: []", instructions);
            Assert.Contains("날씨, 일반 상식, 기록과 무관한 코딩, 잡담", instructions);
            Assert.Contains("기록에 근거한 질문에만", instructions);
            return AssistantResponse(reply);
        }));
        var client = new OpenAIClient(http, Guid.NewGuid().ToString("N"));

        var result = await client.AskAssistantAsync(new SavedLecture(), "오늘 날씨 알려줘");

        Assert.Equal(refusal, result.Markdown);
        Assert.Empty(result.Actions);
    }

    [Fact]
    public async Task AnalyzesTemplateUsingStrictNullableCellCoordinates()
    {
        const string input = """[{"tableIndex":0,"rowIndex":1,"colIndex":2,"text":"","isEmpty":true}]""";
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = body.RootElement;
            Assert.Equal(input, root.GetProperty("input").GetString());
            Assert.Equal(AppSettings.ProductionModel, root.GetProperty("model").GetString());
            Assert.Equal(AppSettings.ProductionReasoningEffort, root.GetProperty("reasoning").GetProperty("effort").GetString());
            Assert.False(root.GetProperty("store").GetBoolean());
            var format = root.GetProperty("text").GetProperty("format");
            Assert.True(format.GetProperty("strict").GetBoolean());
            Assert.Equal(14, format.GetProperty("schema").GetProperty("required").GetArrayLength());
            return AssistantResponse("""{"title":{"tableIndex":0,"rowIndex":1,"colIndex":2},"body":null}""");
        }));
        var client = new OpenAIClient(http, Guid.NewGuid().ToString("N"));

        var targets = await client.AnalyzeDocxTemplateAsync(input);

        Assert.Equal(new CellTarget(0, 1, 2), Assert.Single(targets).Value);
    }

    [Fact]
    public async Task TranscribeDefaultsToGptTranscribeWithLanguagesArrayHintAndUsage()
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/v1/audio/transcriptions", request.RequestUri!.AbsolutePath);
            var multipart = Assert.IsType<MultipartFormDataContent>(request.Content);
            foreach (var part in multipart)
            {
                var name = part.Headers.ContentDisposition?.Name?.Trim('"');
                if (!string.IsNullOrEmpty(name) && name != "file")
                    fields[name] = await part.ReadAsStringAsync(token);
            }
            return JsonResponse("""{"text":"전사 결과","languages":["ko"],"usage":{"type":"tokens","input_tokens":14,"output_tokens":45}}""");
        }));
        var client = new OpenAIClient(http, Guid.NewGuid().ToString("N"));

        var result = await client.TranscribeAsync(new byte[] { 1, 2, 3 }, "sample.mp3", SupportedLanguage.Korean, audioSeconds: 60);

        Assert.Equal("gpt-transcribe", fields["model"]);
        Assert.Equal("json", fields["response_format"]);
        Assert.Equal("ko", fields["languages[]"]);
        Assert.False(fields.ContainsKey("language"));
        Assert.Equal("전사 결과", result.Text);
        Assert.Equal(SupportedLanguage.Korean, result.DetectedLanguage);
        var usage = Assert.Single(client.Usage.Records);
        Assert.Equal("gpt-transcribe", usage.Model);
        Assert.Equal(60.0, usage.AudioSeconds);
        Assert.True(usage.IsEstimated);
    }

    [Fact]
    public async Task TranscribeUsesSingularLanguageAndVerboseJsonForWhisper1()
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            var multipart = Assert.IsType<MultipartFormDataContent>(request.Content);
            foreach (var part in multipart)
            {
                var name = part.Headers.ContentDisposition?.Name?.Trim('"');
                if (!string.IsNullOrEmpty(name) && name != "file")
                    fields[name] = await part.ReadAsStringAsync(token);
            }
            return JsonResponse("""{"text":"hello","language":"english","duration":12.5}""");
        }));
        var client = new OpenAIClient(http, Guid.NewGuid().ToString("N"));

        var result = await client.TranscribeAsync(new byte[] { 1, 2, 3 }, "sample.mp3", SupportedLanguage.English, "whisper-1");

        Assert.Equal("whisper-1", fields["model"]);
        Assert.Equal("verbose_json", fields["response_format"]);
        Assert.Equal("en", fields["language"]);
        Assert.False(fields.ContainsKey("languages[]"));
        Assert.Equal(SupportedLanguage.English, result.DetectedLanguage);
        var usage = Assert.Single(client.Usage.Records);
        Assert.Equal(12.5, usage.AudioSeconds);
        Assert.False(usage.IsEstimated);
    }

    [Fact]
    public async Task GenerateFinalEnglishSetsLanguageAndPromptInstructions()
    {
        var capturedPrompt = "";
        var capturedInstructions = "";
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            capturedPrompt = body.RootElement.GetProperty("input").GetString() ?? "";
            capturedInstructions = body.RootElement.GetProperty("instructions").GetString() ?? "";
            return Sse("data: {\"type\":\"response.completed\",\"response\":{\"output\":[{\"content\":[{\"type\":\"output_text\",\"text\":\"# Topic\\n\\n## Executive Summary\\n- Done\"}]}]}}\n\n");
        }));
        var client = new OpenAIClient(http, Guid.NewGuid().ToString("N"));

        var report = await client.GenerateFinalAsync(
            new SavedLecture { SourceTranscript = "English discussion" },
            ReportStyle.Meeting,
            reportLanguage: ReportLanguage.English);

        Assert.Equal(ReportLanguage.English, report.Language);
        Assert.Contains("Executive Summary", capturedPrompt);
        Assert.Contains("clear, natural English", capturedInstructions);
    }

    [Fact]
    public async Task FillDocxTemplateEnglishRequestsKoreanLabelTranslation()
    {
        var capturedInstructions = "";
        var capturedReportLanguage = "";
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            capturedInstructions = body.RootElement.GetProperty("instructions").GetString() ?? "";
            using var input = JsonDocument.Parse(body.RootElement.GetProperty("input").GetString()!);
            capturedReportLanguage = input.RootElement.GetProperty("reportLanguage").GetString() ?? "";
            return AssistantResponse("""{"replacements":[{"slotId":"T0R0C0P0","text":"Author"}],"richBodySlotId":null}""");
        }));
        var client = new OpenAIClient(http, Guid.NewGuid().ToString("N"));

        var plan = await client.FillDocxTemplateAsync(
            """[{"id":"T0R0C0P0","kind":"cell_paragraph","tableIndex":0,"rowIndex":0,"colIndex":0,"paragraphIndex":0,"text":"작성자","isEmpty":false,"isBold":true}]""",
            "# Topic\n\n## Executive Summary\n- Summary",
            new Dictionary<string, string> { ["author"] = "Kim" },
            reportLanguage: ReportLanguage.English);

        Assert.Equal("English", capturedReportLanguage);
        Assert.Contains("번역해 함께 바꾸세요", capturedInstructions);
        Assert.Equal("Author", Assert.Single(plan.Replacements).Text);
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage AssistantResponse(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            status = "completed",
            output = new[] { new { content = new[] { new { type = "output_text", text } } } }
        }), Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage Sse(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "text/event-stream")
    };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
