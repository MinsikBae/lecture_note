namespace LectureNotes.Core.Services;

public sealed record UsageRate(decimal InputPerMillion = 0, decimal OutputPerMillion = 0,
    decimal? CachedInputPerMillion = null, decimal? CacheWritePerMillion = null, decimal AudioPerMinute = 0,
    bool AudioOnly = false);

public sealed record UsageEstimate(decimal KnownUsd, int UnpricedOperations, int SubscriptionOperations,
    bool HasEstimatedUsage);

public sealed class UsageCalculator(IReadOnlyDictionary<string, UsageRate>? rates = null)
{
    private readonly IReadOnlyDictionary<string, UsageRate> _rates = rates is null
        ? DefaultRates : new Dictionary<string, UsageRate>(rates, StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, UsageRate> DefaultRates = new(StringComparer.OrdinalIgnoreCase)
    {
        ["whisper-1"] = new(AudioPerMinute: 0.006m, AudioOnly: true),
        ["gpt-transcribe"] = new(AudioPerMinute: 0.0045m, AudioOnly: true),
        ["gpt-realtime-translate"] = new(AudioPerMinute: 0.034m, AudioOnly: true),
        ["gpt-realtime-whisper"] = new(AudioPerMinute: 0.017m, AudioOnly: true),
        ["gpt-4o-mini-transcribe"] = new(AudioPerMinute: 0.003m, AudioOnly: true),
        ["gpt-4o-transcribe"] = new(AudioPerMinute: 0.006m, AudioOnly: true),
        ["gpt-6-luna"] = new(0.10m, 0.50m, 0.01m, 0.125m)
    };

    public decimal? Calculate(UsageRecord record)
    {
        if (record.Provider != "OpenAI API" || !_rates.TryGetValue(record.Model, out var rate))
            return null;

        var audioCost = (decimal)Math.Max(0, record.AudioSeconds) / 60 * rate.AudioPerMinute;
        if (rate.AudioOnly)
            return audioCost;

        if (ReferenceEquals(_rates, DefaultRates) && string.Equals(record.Model, "gpt-6-luna", StringComparison.OrdinalIgnoreCase)
            && record.InputTokens > 272_000)
            rate = new UsageRate(0.20m, 0.75m, 0.02m, 0.25m);

        var inputTokens = Math.Max(0, record.InputTokens);
        var cached = Math.Clamp(record.CachedInputTokens ?? 0, 0, inputTokens);
        var writes = Math.Clamp(record.CacheWriteInputTokens ?? 0, 0, inputTokens - cached);
        var regular = inputTokens - cached - writes;
        return audioCost + (regular * rate.InputPerMillion +
            cached * (rate.CachedInputPerMillion ?? rate.InputPerMillion) +
            writes * (rate.CacheWritePerMillion ?? rate.InputPerMillion) +
            Math.Max(0, record.OutputTokens) * rate.OutputPerMillion) / 1_000_000;
    }

    public UsageEstimate Summarize(UsageLedger ledger)
    {
        decimal known = 0;
        var unpriced = 0;
        var subscription = 0;
        foreach (var record in ledger.Records)
        {
            if (record.Provider == "Codex CLI")
                subscription++;
            else if (Calculate(record) is { } cost)
                known += cost;
            else
                unpriced++;
        }

        return new(known, unpriced, subscription, ledger.Records.Any(x => x.IsEstimated));
    }
}
