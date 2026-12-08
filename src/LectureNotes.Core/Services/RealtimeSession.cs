using System.Net.WebSockets;
using System.Text.Json;
using LectureNotes.Core.Audio;

namespace LectureNotes.Core.Services;

public sealed class RealtimeSession : IAsyncDisposable
{
    private readonly ClientWebSocket _socket = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _sendGate = new(1);
    private readonly bool _translate;
    private readonly bool _playTranslation;
    private readonly bool _suppressTranslation;
    private readonly SupportedLanguage _language;
    private readonly string _outputLanguage;
    private Task _receiver = Task.CompletedTask;
    private Task _committer = Task.CompletedTask;
    private const int MinimumCommitBytes = WavWriter.BytesPerSecond / 10;
    private int _pendingAudioBytes;
    private int _committedTurns;
    private int _completedTurns;
    private readonly TaskCompletionSource _transcriptionDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _closing;
    private volatile bool _allTurnsCommitted;
    private long _audioBytes;

    private RealtimeSession(string apiKey, SupportedLanguage language, bool translate, bool playTranslation, SupportedLanguage? targetLanguage)
    {
        _language = language;
        _translate = translate;
        _playTranslation = playTranslation;
        _suppressTranslation = targetLanguage is null
            ? language is SupportedLanguage.Korean or SupportedLanguage.English
            : language == targetLanguage;
        _outputLanguage = targetLanguage is { } target
            ? OpenAIClient.LanguageCode(target) ?? "ko"
            : _suppressTranslation ? "ko" : "en";
        _socket.Options.SetRequestHeader("Authorization", "Bearer " + apiKey.Trim());
    }

    public event Action<string>? SourceDelta;
    public event Action<string>? SourceCompleted;
    public event Action<string>? TranslationDelta;
    public event Action<ReadOnlyMemory<byte>>? AudioDelta;
    public Task Completion => Task.WhenAll(_receiver, _committer);

    public UsageRecord Usage => new()
    {
        Operation = "Realtime",
        Model = _translate ? "gpt-realtime-translate" : "gpt-realtime-whisper",
        AudioSeconds = Interlocked.Read(ref _audioBytes) / (double)WavWriter.BytesPerSecond,
        IsEstimated = true
    };

    public static Task<RealtimeSession> ConnectAsync(string apiKey, SupportedLanguage language = SupportedLanguage.Auto,
        bool translate = false, bool playTranslation = true, CancellationToken cancellationToken = default) =>
        ConnectAsync(apiKey, language, translate, playTranslation, cancellationToken, null);

    public static async Task<RealtimeSession> ConnectAsync(string apiKey, SupportedLanguage language,
        bool translate, bool playTranslation, CancellationToken cancellationToken, SupportedLanguage? targetLanguage)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("OpenAI API 키를 입력하세요.");

        var session = new RealtimeSession(apiKey, language, translate, playTranslation, targetLanguage);
        try
        {
            var endpoint = translate ? "translations?model=gpt-realtime-translate" : "?model=gpt-realtime-whisper";
            var address = new Uri("wss://api.openai.com/v1/realtime" + (translate ? "/" : "") + endpoint);
            await session._socket.ConnectAsync(address, cancellationToken).ConfigureAwait(false);
            await session.SendAsync(session.Configuration(), cancellationToken).ConfigureAwait(false);
            session._receiver = session.ReceiveAsync();
            if (!translate)
                session._committer = session.CommitPeriodicallyAsync();
            return session;
        }
        catch
        {
            session._socket.Dispose();
            session._lifetime.Dispose();
            session._sendGate.Dispose();
            throw;
        }
    }

    public async Task AppendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken = default)
    {
        if (pcm.IsEmpty)
            return;
        if (pcm.Length % 2 != 0)
            throw new ArgumentException("PCM16 data must contain complete samples.", nameof(pcm));
        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_closing)
                throw new InvalidOperationException("The Realtime session is closing.");
            await SendAsync(new
            {
                type = _translate ? "session.input_audio_buffer.append" : "input_audio_buffer.append",
                audio = Convert.ToBase64String(pcm.Span)
            }, cancellationToken).ConfigureAwait(false);
            Interlocked.Add(ref _audioBytes, pcm.Length);
            if (!_translate) _pendingAudioBytes += pcm.Length;
        }
        finally { _sendGate.Release(); }
    }

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_closing)
                return;
            _closing = true;
            if (_socket.State != WebSocketState.Open)
                return;
            if (_translate)
                await SendAsync(new { type = "session.close" }, cancellationToken).ConfigureAwait(false);
            else
            {
                if (_pendingAudioBytes is > 0 and < MinimumCommitBytes)
                {
                    await SendAsync(new
                    {
                        type = "input_audio_buffer.append",
                        audio = Convert.ToBase64String(new byte[MinimumCommitBytes - _pendingAudioBytes])
                    }, cancellationToken).ConfigureAwait(false);
                    _pendingAudioBytes = MinimumCommitBytes;
                }
                await CommitLockedAsync(cancellationToken).ConfigureAwait(false);
                _allTurnsCommitted = true;
                CheckTranscriptionDrained();
            }
        }
        finally { _sendGate.Release(); }

        try
        {
            var wait = Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            if (_translate)
                await Task.WhenAny(_receiver, wait).ConfigureAwait(false);
            else
                await Task.WhenAny(_receiver, _transcriptionDrained.Task, wait).ConfigureAwait(false);
            if (_socket.State == WebSocketState.Open)
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cancellationToken).ConfigureAwait(false);
        }
        finally { _lifetime.Cancel(); }
    }

    private void CheckTranscriptionDrained()
    {
        if (_allTurnsCommitted && Volatile.Read(ref _completedTurns) >= Volatile.Read(ref _committedTurns))
            _transcriptionDrained.TrySetResult();
    }

    private object Configuration()
    {
        var transcription = new Dictionary<string, string> { ["model"] = "gpt-realtime-whisper" };
        if (OpenAIClient.LanguageCode(_language) is { } language)
            transcription["language"] = language;
        if (_translate)
            return new
            {
                type = "session.update",
                session = new
                {
                    audio = new
                    {
                        input = new { transcription },
                        output = new { language = _outputLanguage }
                    }
                }
            };

        transcription["delay"] = "low";
        return new
        {
            type = "session.update",
            session = new
            {
                type = "transcription",
                audio = new
                {
                    input = new
                    {
                        format = new { type = "audio/pcm", rate = WavWriter.SampleRate },
                        transcription,
                        turn_detection = (object?)null
                    }
                }
            }
        };
    }

    private async Task ReceiveAsync()
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                var result = await _socket.ReceiveAsync(buffer.AsMemory(), _lifetime.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if (!_closing)
                        throw new WebSocketException("The Realtime connection closed unexpectedly.");
                    return;
                }

                message.Write(buffer, 0, result.Count);
                if (message.Length > 4 * 1024 * 1024)
                    throw new InvalidDataException("Realtime message exceeded the size limit.");
                if (!result.EndOfMessage)
                    continue;

                message.Position = 0;
                using var json = await JsonDocument.ParseAsync(message, cancellationToken: _lifetime.Token).ConfigureAwait(false);
                message.SetLength(0);
                if (Dispatch(json.RootElement))
                    return;
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally { _lifetime.Cancel(); }
    }

    private bool Dispatch(JsonElement message)
    {
        var delta = OpenAIClient.String(message, "delta") ?? "";
        switch (OpenAIClient.String(message, "type"))
        {
            case "session.input_transcript.delta":
            case "conversation.item.input_audio_transcription.delta":
                SourceDelta?.Invoke(delta);
                break;
            case "conversation.item.input_audio_transcription.completed":
                SourceCompleted?.Invoke(OpenAIClient.String(message, "transcript") ?? "");
                Interlocked.Increment(ref _completedTurns);
                CheckTranscriptionDrained();
                break;
            case "conversation.item.input_audio_transcription.failed":
                throw new InvalidDataException("Realtime transcription failed.");
            case "session.output_transcript.delta" when !_suppressTranslation:
                TranslationDelta?.Invoke(delta);
                break;
            case "session.output_audio.delta" when !_suppressTranslation && _playTranslation:
                AudioDelta?.Invoke(Convert.FromBase64String(delta));
                break;
            case "error":
                throw new InvalidDataException(OpenAIClient.String(OpenAIClient.Property(message, "error"), "message")
                    ?? "Realtime session error.");
            case "session.closed":
                return true;
        }

        return false;
    }

    private async Task CommitPeriodicallyAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1.5));
        try
        {
            while (await timer.WaitForNextTickAsync(_lifetime.Token).ConfigureAwait(false))
            {
                await _sendGate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
                try
                {
                    if (!_closing)
                        await CommitLockedAsync(_lifetime.Token).ConfigureAwait(false);
                }
                finally { _sendGate.Release(); }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch
        {
            _lifetime.Cancel();
            throw;
        }
    }

    private async Task CommitLockedAsync(CancellationToken cancellationToken)
    {
        if (_pendingAudioBytes < MinimumCommitBytes)
            return;
        Interlocked.Increment(ref _committedTurns);
        await SendAsync(new { type = "input_audio_buffer.commit" }, cancellationToken).ConfigureAwait(false);
        _pendingAudioBytes = 0;
    }

    private ValueTask SendAsync(object message, CancellationToken cancellationToken) =>
        _socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message).AsMemory(), WebSocketMessageType.Text,
            endOfMessage: true, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await CloseAsync(timeout.Token).ConfigureAwait(false); }
        finally
        {
            _lifetime.Cancel();
            _socket.Dispose();
            try { await Completion.ConfigureAwait(false); }
            finally
            {
                _lifetime.Dispose();
                _sendGate.Dispose();
            }
        }
    }
}
