using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using LectureNotes.Core.Audio;
using LectureNotes.Core.Reports;

namespace LectureNotes.Core.Services;

public sealed record TranscriptionResult(string Text, SupportedLanguage? DetectedLanguage);
public sealed record OpenAIModels(IReadOnlyList<string> ReportModels, IReadOnlyList<string> TranslationModels);

public sealed partial class OpenAIClient(HttpClient http, string apiKey, AliasStore? aliases = null)
{
    private static readonly Uri BaseAddress = new("https://api.openai.com/v1/");
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(900);
    private static readonly TimeSpan ResourceTimeout = TimeSpan.FromHours(1);
    private static readonly string[] TranslationModels = ["gpt-6-luna", "gpt-5.4-nano", "gpt-4o-mini", "gpt-5.4-mini", "gpt-5.4"];
    private readonly HttpClient _http = http;
    private readonly List<UsageRecord> _usage = [];

    public UsageLedger Usage
    {
        get { lock (_usage) return new UsageLedger { Records = _usage.ToArray() }; }
    }

    public static HttpClient CreateHttpClient() => new() { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<OpenAIModels> GetModelsAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        using var request = Request(HttpMethod.Get, "models");
        using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = await ReadJsonAsync(response, timeout.Token).ConfigureAwait(false);
        var ids = json.RootElement.GetProperty("data").EnumerateArray()
            .Select(x => x.GetProperty("id").GetString()).OfType<string>().ToHashSet(StringComparer.Ordinal);
        string[] prefixes = ["gpt-5.4", "gpt-5.5", "gpt-5.6", "gpt-6"];
        return new OpenAIModels(ids.Where(id => prefixes.Any(p => id.StartsWith(p, StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal).ToArray(), TranslationModels.Where(ids.Contains).ToArray());
    }

    public async Task<TranscriptionResult> TranscribeAsync(ReadOnlyMemory<byte> audio, string filename,
        SupportedLanguage language = SupportedLanguage.Auto, string model = AppSettings.DefaultTranscriptionModel,
        double? audioSeconds = null, bool liveRetry = false, CancellationToken cancellationToken = default)
    {
        if (audio.IsEmpty || audio.Length > AudioChunker.UploadLimitBytes)
            throw new ArgumentOutOfRangeException(nameof(audio), "Audio uploads must contain 1 byte to 25 MiB.");
        var mime = Path.GetExtension(filename).ToLowerInvariant() switch
        {
            ".mp3" or ".mpeg" or ".mpga" => "audio/mpeg",
            ".mp4" or ".m4a" => "audio/mp4",
            ".wav" => "audio/wav",
            ".webm" => "audio/webm",
            _ => throw new ArgumentException("Unsupported upload file type.", nameof(filename))
        };
        var bytes = audio.ToArray();
        if (audioSeconds is null && mime == "audio/wav")
        {
            using var stream = new MemoryStream(bytes, writable: false);
            try { audioSeconds = AudioChunker.ReadPcmLength(stream) / (double)WavWriter.BytesPerSecond; }
            catch (Exception error) when (error is IOException or InvalidDataException)
            {
                // Other WAV encodings are accepted by the upload endpoint.
            }
        }

        int[] delays = liveRetry ? [2, 4, 8, 16, 30] : [3, 10];
        using var resource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        resource.CancelAfter(ResourceTimeout);
        for (var attempt = 0; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(resource.Token);
            timeout.CancelAfter(RequestTimeout);
            try
            {
                using var request = Request(HttpMethod.Post, "audio/transcriptions");
                using var multipart = new MultipartFormDataContent();
                request.Content = multipart;
                var file = new ByteArrayContent(bytes);
                file.Headers.ContentType = new MediaTypeHeaderValue(mime);
                multipart.Add(file, "file", Path.GetFileName(filename));
                multipart.Add(new StringContent(model), "model");
                multipart.Add(new StringContent(model == "whisper-1" ? "verbose_json" : "json"), "response_format");
                if (LanguageCode(language) is { } code)
                    multipart.Add(new StringContent(code), UsesPluralLanguageHint(model) ? "languages[]" : "language");

                using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                using var json = await ReadJsonAsync(response, timeout.Token).ConfigureAwait(false);
                var root = json.RootElement;
                var text = root.GetProperty("text").GetString() ?? "";
                var reportedSeconds = Number(root, "duration") ?? Number(Property(root, "usage"), "seconds");
                RecordUsage(root, "전사", model, "", text, reportedSeconds ?? audioSeconds ?? 0,
                    estimatedAudio: reportedSeconds is null);
                return new(text, ParseDetectedLanguage(root));
            }
            catch (Exception error) when (attempt < delays.Length && !resource.IsCancellationRequested && IsRetryable(error))
            {
                await Task.Delay(TimeSpan.FromSeconds(delays[attempt]), resource.Token).ConfigureAwait(false);
            }
        }
    }

    public async Task<string> TranslateAsync(string text, SupportedLanguage sourceLanguage,
        string model = AppSettings.ProductionModel, SupportedLanguage? detectedLanguage = null, CancellationToken cancellationToken = default)
    {
        var language = sourceLanguage == SupportedLanguage.Auto ? detectedLanguage ?? sourceLanguage : sourceLanguage;
        if (language is SupportedLanguage.Korean or SupportedLanguage.English || string.IsNullOrWhiteSpace(text))
            return text;
        var input = ReportPrompts.Translation(ApplyAliases(text), language);
        return ApplyAliases(await StreamResponseAsync(model, input, "번역", model == "gpt-4o-mini" ? null : AppSettings.ProductionReasoningEffort,
            WithHints(ReportPrompts.SourceInstructions), cancellationToken: cancellationToken).ConfigureAwait(false));
    }

    public async Task<ReportDetection> DetectReportAsync(SavedLecture lecture, string? ownCompany = null,
        CancellationToken cancellationToken = default)
    {
        var (source, translation) = ReportEvidence(lecture);
        var prompt = ReportPrompts.Detection(source, translation);
        try
        {
            var output = await StreamResponseAsync(AppSettings.ProductionModel, prompt, "보고서 유형 감지", AppSettings.ProductionReasoningEffort,
                WithHints(ReportPrompts.DetectionInstructions), cancellationToken: cancellationToken).ConfigureAwait(false);
            return ReportDetector.Parse(output, source + "\n" + translation, ownCompany);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException)
        {
            return ReportDetector.Heuristic(source, translation);
        }
    }

    public async Task<FinalReport> GenerateFinalAsync(SavedLecture lecture, ReportStyle style,
        AppSettings? settings = null, bool detailedMeeting = false, string? counterparty = null, string? ownCompany = null,
        Action<string>? onDelta = null, CancellationToken cancellationToken = default,
        ReportLanguage reportLanguage = ReportLanguage.Korean)
    {
        settings ??= new();
        var (source, translation) = ReportEvidence(lecture);
        var target = settings.SourceLanguage == SupportedLanguage.Korean ? SupportedLanguage.Korean : SupportedLanguage.English;
        var input = ReportPrompts.Final(style, source, translation, settings.SourceLanguage, lecture.DurationSeconds,
            detailedMeeting, counterparty, ownCompany, target, reportLanguage);
        var markdown = await StreamResponseAsync(settings.FinalReportModel, input, "최종 보고서",
            settings.FinalReasoningEffort, WithHints(ReportPrompts.GetFinalInstructions(reportLanguage)), onDelta, cancellationToken)
            .ConfigureAwait(false);
        return new FinalReport
        {
            Markdown = ApplyAliases(markdown), GeneratedBy = settings.FinalReportModel, Style = style,
            Language = reportLanguage,
            CounterpartyName = counterparty?.Trim(),
            IsDetailedSummary = style == ReportStyle.SeminarFull || detailedMeeting
        };
    }

    public async Task<IntermediateReport> GenerateIntermediateAsync(string previous, string newSource,
        string newTranslation, AppSettings? settings = null, int? sourceCharacterCount = null,
        CancellationToken cancellationToken = default)
    {
        settings ??= new();
        var target = settings.SourceLanguage == SupportedLanguage.Korean ? SupportedLanguage.Korean : SupportedLanguage.English;
        var input = ReportPrompts.Intermediate(previous, ApplyAliases(newSource), ApplyAliases(newTranslation),
            settings.SourceLanguage, target);
        var markdown = await StreamResponseAsync(settings.IntermediateReportModel, input, "중간 보고서",
            AppSettings.ProductionReasoningEffort, WithHints(ReportPrompts.IntermediateInstructions),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new IntermediateReport { Markdown = ApplyAliases(markdown), SourceCharacterCount = sourceCharacterCount ?? newSource.Length };
    }

    public async Task<FinalReport> ApplyBodyTemplateAsync(SavedLecture lecture, string? templateId,
        AppSettings? settings = null, CancellationToken cancellationToken = default)
    {
        var report = lecture.FinalReport ?? throw new InvalidOperationException("A final report is required.");
        var template = ReportBodyTemplate.Resolve(templateId, report.Style ?? ReportStyle.Meeting);
        if (report.BodyTemplateId == template.Id)
            return report;
        var baseMarkdown = report.BaseMarkdown ?? report.Markdown;
        var variants = report.BodyVariants ?? [];
        if (template.IsDefault)
        {
            if (template.Id != ReportBodyTemplate.Resolve(null, report.Style ?? ReportStyle.Meeting).Id)
                throw new ArgumentException("The default template must match the report style.", nameof(templateId));
            return report with { BodyTemplateId = template.Id, Markdown = baseMarkdown, BaseMarkdown = baseMarkdown };
        }
        if (variants.FirstOrDefault(x => x.TemplateId == template.Id) is { } cached)
            return report with { BodyTemplateId = template.Id, Markdown = cached.Markdown, BaseMarkdown = baseMarkdown };

        settings ??= new();
        var (source, translation) = ReportEvidence(lecture);
        var sections = string.Join("\n", template.Sections.Select(x => $"## {x.Title} — {x.Instruction}"));
        var reportLanguage = report.Language ?? ReportLanguage.Korean;
        var languageInstruction = reportLanguage == ReportLanguage.English
            ? "Preserve the report language as clear business English."
            : "";
        var prompt = $"""
            [선택한 본문 템플릿]
            {template.Title}: {template.Detail}
            아래 섹션 순서와 제목을 사용하되, 확인된 내용만 배치하세요.
            {sections}

            [현재 선택된 승인 본문]
            {report.Markdown}

            [승인된 기본 본문]
            {baseMarkdown}

            [원문 transcript]
            {source}

            [번역 transcript]
            {translation}

            근거 우선순위는 현재 수동 편집된 선택 본문, 승인된 기본 본문, 교정된 원문, 번역 순서입니다.
            승인된 수치·조건·결정·메타데이터를 유지하세요. 원문에 명시된 내용만 보완하고 새 해석을 만들지 마세요.
            {languageInstruction}
            {ReportPrompts.GetWritingStyle(reportLanguage)}
            """;
        var markdown = await StreamResponseAsync(settings.FinalReportModel, prompt, "본문 재구성",
            settings.FinalReasoningEffort,
            WithHints(reportLanguage == ReportLanguage.English
                ? "You are an editor preserving verified facts while restructuring the approved report into the selected template in natural English. Return Markdown only."
                : "현재 승인된 보고서의 사실을 유지하면서 선택한 본문 구조로 재배열하는 편집자입니다. Markdown만 반환하세요."),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        if (lines.Length >= 2 && (lines[0].Trim() is "```markdown" or "```md") && lines[^1].Trim() == "```")
            markdown = string.Join('\n', lines[1..^1]).Trim();
        if (!template.Sections.Any(x => markdown.Contains(x.Title, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The response did not contain a section from the selected template.");

        markdown = ApplyAliases(markdown);
        return report with
        {
            BodyTemplateId = template.Id, BaseMarkdown = baseMarkdown, Markdown = markdown,
            BodyVariants = [.. variants, new ReportBodyVariant(template.Id, markdown, DateTimeOffset.UtcNow)]
        };
    }

    public async Task<string> StreamResponseAsync(string model, string input, string operation, string? reasoningEffort = null,
        string? instructions = null, Action<string>? onDelta = null, CancellationToken cancellationToken = default)
    {
        var payload = new Dictionary<string, object>
        {
            ["model"] = model, ["input"] = input, ["store"] = false, ["stream"] = true
        };
        if (!string.IsNullOrWhiteSpace(reasoningEffort))
            payload["reasoning"] = new { effort = reasoningEffort };
        if (!string.IsNullOrWhiteSpace(instructions))
            payload["instructions"] = instructions;

        using var resource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        resource.CancelAfter(ResourceTimeout);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(resource.Token);
        timeout.CancelAfter(RequestTimeout);
        using var request = Request(HttpMethod.Post, "responses");
        request.Content = JsonContent.Create(payload);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        var data = new StringBuilder();
        var deltas = new StringBuilder();
        while (true)
        {
            timeout.CancelAfter(RequestTimeout);
            var line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            if (line is null)
                break;
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0)
                    data.Append('\n');
                data.Append(line.AsSpan(5).TrimStart());
            }
            else if (line.Length == 0 && data.Length > 0)
            {
                var message = data.ToString();
                data.Clear();
                if (message == "[DONE]")
                    break;
                using var item = JsonDocument.Parse(message);
                var root = item.RootElement;
                switch (String(root, "type"))
                {
                    case "response.output_text.delta":
                        var delta = String(root, "delta") ?? "";
                        deltas.Append(delta);
                        onDelta?.Invoke(delta);
                        break;
                    case "response.completed":
                        var completed = root.GetProperty("response");
                        var text = ExtractText(completed);
                        if (string.IsNullOrWhiteSpace(text))
                            text = deltas.ToString();
                        if (string.IsNullOrWhiteSpace(text))
                            throw new InvalidDataException("The response contains no output text.");
                        RecordUsage(completed, operation, model, instructions + "\n" + input, text);
                        return text.Trim();
                    case "response.failed":
                    case "response.incomplete":
                    case "error":
                        var details = Property(root, "response");
                        var error = String(Property(root, "error"), "message") ?? String(root, "message") ??
                            String(Property(details, "error"), "message") ?? String(Property(details, "incomplete_details"), "reason");
                        throw new InvalidDataException(error ?? "OpenAI response did not complete successfully.");
                }
            }
        }

        throw new EndOfStreamException("The Responses stream ended before response.completed.");
    }

    private (string Source, string Translation) ReportEvidence(SavedLecture lecture)
    {
        var source = new[] { lecture.FinalTranscript, lecture.SourceTranscript, lecture.PastedMinutes ?? "" }
            .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "";
        var corrections = (lecture.TranscriptCorrections ?? []).Select(x => new AliasEntry
        {
            Before = x.Original, After = x.Replacement
        }).ToArray();
        return (ApplyAliases(AliasStore.Replace(source, corrections)),
            ApplyAliases(AliasStore.Replace(lecture.TranslatedTranscript, corrections)));
    }

    private string ApplyAliases(string text) => aliases?.ApplyReplacements(text) ?? text;

    private string WithHints(string instructions)
    {
        var hints = aliases?.BuildPromptHints();
        var message = instructions == ReportPrompts.SourceInstructions ? instructions : instructions + "\n" + ReportPrompts.SourceInstructions;
        return string.IsNullOrEmpty(hints) ? message : message + "\n\n" + hints;
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("OpenAI API 키를 입력하세요.");
        var request = new HttpRequestMessage(method, new Uri(BaseAddress, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        return request;
    }

    private void RecordUsage(JsonElement response, string operation, string model, string input, string output,
        double audioSeconds = 0, bool estimatedAudio = false)
    {
        var usage = Property(response, "usage");
        var inputTokens = Integer(usage, "input_tokens");
        var outputTokens = Integer(usage, "output_tokens");
        var returned = inputTokens.HasValue && outputTokens.HasValue;
        var transcription = operation == "전사";
        lock (_usage)
            _usage.Add(new UsageRecord
            {
                Operation = operation, Model = model,
                InputTokens = inputTokens ?? (transcription ? 0 : EstimateTokens(input)),
                OutputTokens = outputTokens ?? (transcription ? 0 : EstimateTokens(output)),
                ReasoningTokens = Integer(Property(usage, "output_tokens_details"), "reasoning_tokens"),
                CachedInputTokens = Integer(Property(usage, "input_tokens_details"), "cached_tokens"),
                CacheWriteInputTokens = Integer(Property(usage, "input_tokens_details"), "cache_write_tokens"),
                AudioSeconds = audioSeconds, HasReturnedTokenCounts = returned,
                IsEstimated = estimatedAudio || (!transcription && !returned)
            });
    }

    private static string ExtractText(JsonElement response)
    {
        if (String(response, "output_text") is { } text)
            return text;
        var builder = new StringBuilder();
        foreach (var item in Array(Property(response, "output")))
            foreach (var content in Array(Property(item, "content")))
                if (String(content, "type") == "output_text")
                    builder.Append(String(content, "text"));
        return builder.ToString();
    }

    internal static string? LanguageCode(SupportedLanguage language) => language switch
    {
        SupportedLanguage.English => "en", SupportedLanguage.Japanese => "ja", SupportedLanguage.Chinese => "zh",
        SupportedLanguage.Korean => "ko", _ => null
    };

    private static bool UsesPluralLanguageHint(string model) =>
        model.StartsWith("gpt-transcribe", StringComparison.OrdinalIgnoreCase);

    private static SupportedLanguage? ParseDetectedLanguage(JsonElement root)
    {
        if (ParseLanguage(String(root, "language")) is { } single)
            return single;
        foreach (var item in Array(Property(root, "languages")))
            if (item.ValueKind == JsonValueKind.String && ParseLanguage(item.GetString()) is { } parsed)
                return parsed;
        return null;
    }

    private static SupportedLanguage? ParseLanguage(string? language) => language?.Trim().ToLowerInvariant() switch
    {
        "en" or "english" => SupportedLanguage.English, "ja" or "japanese" => SupportedLanguage.Japanese,
        "zh" or "chinese" or "mandarin" => SupportedLanguage.Chinese, "ko" or "korean" => SupportedLanguage.Korean,
        _ => null
    };

    private static bool IsRetryable(Exception error) => error is OperationCanceledException or IOException ||
        error is HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.Conflict or
            HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or
            HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout };

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static long EstimateTokens(string value) => (long)Math.Ceiling(Encoding.UTF8.GetByteCount(value) / 4.0);
    internal static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;
    internal static string? String(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
    private static long? Integer(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt64(out var number) ? number : null;
    private static double? Number(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.Number } field && field.TryGetDouble(out var number) ? number : null;
    private static IEnumerable<JsonElement> Array(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [];
}
