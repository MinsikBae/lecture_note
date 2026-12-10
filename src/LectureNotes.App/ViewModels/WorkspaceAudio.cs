using System.Globalization;
using System.Threading.Channels;
using CommunityToolkit.Mvvm.Input;
using LectureNotes.App.Services;
using LectureNotes.Core;
using LectureNotes.Core.Audio;
using LectureNotes.Core.Services;

namespace LectureNotes.App.ViewModels;

public sealed partial class WorkspaceViewModel
{
    private sealed record AudioChunk(byte[] Pcm, bool HasSpeech);

    private WasapiAudioCaptureService? _capture;
    private CancellationTokenSource? _liveCancellation;
    private Task _liveTask = Task.CompletedTask;
    private Task _checkpointTask = Task.CompletedTask;
    private Task _stopTask = Task.CompletedTask;
    private Task _recordingReportTask = Task.CompletedTask;
    private CancellationTokenSource? _recordingReportCancellation;
    private SavedLecture? _recordingLecture;
    private Guid? _recordingLectureId;
    private string _recordingPreview = "";
    private string? _recordingFile;
    private bool _stopping;
    private bool _captureFinalized;
    private bool _offlineRecording;
    private bool _liveTranscriptionFailed;
    private DateTime _nextSnapshot;
    private bool _updatingPlayback;

    public const string RecordingDeleteMessage = "녹음 중인 기록은 먼저 정지한 뒤 삭제할 수 있습니다.";
    public bool IsRecordingSession(SessionRow row) => row.Lecture.Id == _recordingLectureId;
    private bool IsViewingRecording => _recordingLectureId is { } id && _lecture?.Id == id;
    private bool IsOfflineRecording => _offlineRecording || _liveTranscriptionFailed;
    private string ActiveCaptureLabel => IsOfflineRecording ? "오프라인 녹음 중" : "녹음 중";
    public bool IsViewingOtherRecordWhileRecording => IsRecording && !IsViewingRecording;
    public string RecordingTitle => _recordingLecture?.Title ?? "";
    public string RecordingLabel => _stopping ? "저장 중" : _captureFinalized ? "저장 대기" : IsPaused ? "일시정지됨"
        : IsOfflineRecording ? "● 오프라인 녹음 중" : "● 녹음 중";
    public string PauseLabel => IsPaused ? "재개" : "일시정지";
    public bool CanPauseCapture => IsRecording && !_stopping && !_captureFinalized;
    public bool CanStopCapture => IsRecording && !_stopping;

    [RelayCommand]
    private Task GoToRecordingAsync() =>
        _sessions.FirstOrDefault(row => row.IsRecording) is { } row ? SelectAsync(row) : Task.CompletedTask;

    [RelayCommand]
    private Task RecordAsync() => RunAsync(async _ =>
    {
        if (IsRecording) return;
        if (_lecture is null || _lecture.AudioPath is not null || !string.IsNullOrWhiteSpace(SourceText) ||
            _lecture.FinalReport is not null)
            await CreateAsync(_lecture is null || string.IsNullOrWhiteSpace(Title) ? DefaultDateTitle() :
                string.IsNullOrWhiteSpace(SourceText) && _lecture.AudioPath is null ? Title : DefaultDateTitle());
        await SaveAsync();
        var lecture = Snapshot();

        _playback.CloseFile();
        var settings = CaptureSettings();
        var source = SourceLanguage;
        var target = TargetLanguage;
        var key = _credentials.Load();
        var offline = !System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable();
        var mode = settings.LiveMode;
        var file = TemporaryAudio();
        var channel = Channel.CreateBounded<AudioChunk>(new BoundedChannelOptions(
            mode == LiveTranscriptionMode.Realtime ? 120 : 16)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait
        });

        var capture = new WasapiAudioCaptureService(file, CaptureSource, settings.SilenceThreshold);
        var pending = new MemoryStream();
        var threshold = mode == LiveTranscriptionMode.Realtime ? WavWriter.BytesPerSecond / 10
            : WavWriter.BytesPerSecond * Math.Clamp(settings.LiveChunkSeconds, 1, 60);
        var hasSpeech = false;
        var overflow = 0;

        void Publish()
        {
            if (Volatile.Read(ref overflow) == 0 && pending.Length > 0 && !channel.Writer.TryWrite(new(pending.ToArray(), hasSpeech)))
            {
                if (Interlocked.Exchange(ref overflow, 1) == 0)
                    channel.Writer.TryComplete(new IOException("실시간 전사 대기열이 가득 찼습니다."));
            }
            pending.SetLength(0);
            hasSpeech = false;
        }

        if (!offline && !string.IsNullOrWhiteSpace(key))
            capture.PcmAvailable += (pcm, silent) =>
            {
                pending.Write(pcm);
                hasSpeech |= !silent;
                if (pending.Length >= threshold) Publish();
            };

        try { capture.Start(CaptureSource); }
        catch
        {
            pending.Dispose();
            RemoveTemporaryAudio(file);
            throw;
        }

        _recordingFile = file;
        _capture = capture;
        _flushAudio = Publish;
        _finishAudio = () =>
        {
            Publish();
            pending.Dispose();
            channel.Writer.TryComplete();
        };
        _liveCancellation = new();
        var allowTranslatedAudio = CaptureSource == CaptureSourceMode.Microphone;
        _recordingLecture = lecture;
        _recordingLectureId = lecture.Id;
        _offlineRecording = offline;
        _liveTranscriptionFailed = false;
        UpdateList(lecture, recording: true);
        Elapsed = "00:00:00";
        OnPropertyChanged(nameof(RecordingTitle));
        IsRecording = true;
        NotifyCaptureControls();
        IsPaused = false;
        CaptureStatus = ActiveCaptureLabel;
        Status = offline ? "오프라인 상태입니다. 로컬 녹음만 진행하며, 연결 후 전체 재전사를 실행할 수 있습니다."
            : string.IsNullOrWhiteSpace(key) ? "로컬 녹음 중 · API 키 설정 후 전체 재전사를 실행할 수 있습니다."
            : !allowTranslatedAudio && mode == LiveTranscriptionMode.Realtime
                ? "실시간 연결 중 · 시스템 오디오 녹음에서는 번역 소리 재생을 끕니다."
                : mode == LiveTranscriptionMode.Realtime ? "실시간 연결 중" : "전사 대기 중";
        _nextSnapshot = DateTime.UtcNow.AddSeconds(Math.Max(30, settings.IntermediateIntervalSeconds));
        _liveTask = offline || string.IsNullOrWhiteSpace(key) ? Task.CompletedTask
            : ProcessLiveAsync(channel.Reader, key, mode, source, target, allowTranslatedAudio, _liveCancellation.Token);
    });

    private Action? _flushAudio;
    private Action? _finishAudio;

    [RelayCommand]
    private async Task PauseAsync()
    {
        if (!CanPauseCapture || _capture is not { } capture) return;
        if (!IsPaused) { PauseCapture(); return; }
        await _checkpointTask;
        if (!CanPauseCapture || !ReferenceEquals(capture, _capture)) return;
        try
        {
            capture.Resume();
            IsPaused = false;
            CaptureStatus = ActiveCaptureLabel;
        }
        catch (Exception error) { SetError("녹음을 재개할 수 없습니다", error); }
    }

    private void PauseCapture(TimeSpan? minimumSilence = null)
    {
        if (_capture is null || IsPaused || _stopping) return;
        try
        {
            if (!_capture.TryPause(minimumSilence)) return;
            _flushAudio?.Invoke();
            IsPaused = true;
            SilenceWarningVisible = false;
            SilenceWarningText = "";
            Level = 0;
            if (minimumSilence is null)
                CaptureStatus = "일시정지";
            else
                CaptureStatus = "5분 이상 무음이 감지되어 녹음을 자동 일시정지했습니다.";
            Elapsed = _capture.Duration.ToString(@"hh\:mm\:ss");
            _checkpointTask = CheckpointArchiveOnPauseAsync();
        }
        catch (Exception error) { SetError("녹음을 일시정지할 수 없습니다", error); }
    }

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool _silenceWarningVisible;

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private string _silenceWarningText = "";

    [RelayCommand]
    private void KeepRecording()
    {
        _capture?.ResetSilenceTimer();
        SilenceWarningVisible = false;
        SilenceWarningText = "";
        CaptureStatus = ActiveCaptureLabel;
        if (!IsBusy) Status = "녹음을 계속 진행합니다.";
    }

    private async Task CheckpointArchiveOnPauseAsync()
    {
        if (_capture is not { } capture || _recordingFile is not { } file) return;
        string? checkpoint = null;
        try
        {
            checkpoint = TemporaryAudio();
            // The paused writer still owns the source WAV. Copy its flushed header and PCM before resuming.
            await using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true))
            await using (var output = new FileStream(checkpoint, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await input.CopyToAsync(output);
            await SaveRecordingAsync(checkpoint, capture.Duration);
            if (!_stopping) CaptureStatus = "일시정지 · 안전 저장 완료";
        }
        catch (Exception error)
        {
            SetError("일시정지 안전 저장에 실패했습니다", error);
        }
        finally { if (checkpoint is not null) RemoveTemporaryAudio(checkpoint); }
    }

    [RelayCommand]
    private Task StopAsync()
    {
        if (!CanStopCapture) return Task.CompletedTask;
        _stopTask = StopFromWorkspaceAsync();
        return _stopTask;
    }

    private async Task StopFromWorkspaceAsync()
    {
        try { await StopCaptureAsync(); }
        catch (Exception error) { SetError("녹음을 저장할 수 없습니다", error); }
    }

    private async Task StopCaptureAsync(bool cancelLive = false)
    {
        if (_capture is not { } capture || _recordingFile is not { } file || _stopping) return;
        _stopping = true;
        NotifyCaptureControls();
        NotifyState();
        try
        {
            CaptureStatus = "녹음 저장 중";
            SilenceWarningVisible = false;
            var deviceFailed = capture.Failure is not null;
            if (!_captureFinalized)
            {
                _captureFinalized = true;
                try { capture.Dispose(); }
                finally { _finishAudio?.Invoke(); }
            }
            Elapsed = capture.Duration.ToString(@"hh\:mm\:ss");
            Level = 0;
            OnPropertyChanged(nameof(NeedsAudioUpdates));
            _recordingReportCancellation?.Cancel();
            if (cancelLive) _liveCancellation?.Cancel();
            await _checkpointTask;
            await SaveRecordingAsync(file, capture.Duration);
            CaptureStatus = "전사 마무리 중";
            await _liveTask;
            await _recordingReportTask;
            var saved = await SaveRecordingAsync(_recordingLecture!.AudioPath!, capture.Duration);
            if (saved.AudioPath != file) RemoveTemporaryAudio(file);

            var viewingRecording = IsViewingRecording;
            var wasOfflineRecording = IsOfflineRecording;
            _recordingLecture = null;
            _recordingLectureId = null;
            _recordingPreview = "";
            _capture = null;
            _flushAudio = null;
            _finishAudio = null;
            _recordingFile = null;
            _liveCancellation?.Dispose();
            _liveCancellation = null;
            _playback.StopTranslated();
            IsRecording = IsPaused = false;
            _captureFinalized = false;
            _offlineRecording = false;
            SilenceWarningVisible = false;
            SilenceWarningText = "";
            CaptureStatus = "대기";
            UpdateList(saved);
            if (viewingRecording) SetLecture(saved);
            if (!IsBusy)
                Status = wasOfflineRecording ? "녹음을 저장했습니다. 인터넷 연결 후 전체 재전사를 실행할 수 있습니다."
                    : deviceFailed ? "오디오 장치가 중지되었습니다. 중지 전까지의 녹음을 저장했습니다."
                    : "녹음을 저장했습니다.";
        }
        finally
        {
            _stopping = false;
            NotifyCaptureControls();
            NotifyState();
            OnPropertyChanged(nameof(NeedsAudioUpdates));
        }
    }

    private async Task<SavedLecture> SaveRecordingAsync(string audioPath, TimeSpan duration)
    {
        var saved = await _archive.SaveAsync(_recordingLecture! with
        {
            AudioPath = audioPath, DurationSeconds = (int)Math.Ceiling(duration.TotalSeconds),
            NeedsFinalTranscription = true, UpdatedAt = DateTimeOffset.UtcNow
        });
        // Live transcription can append while the archive is writing.
        UpdateRecording(lecture => lecture with
        {
            AudioPath = saved.AudioPath, SessionFolderPath = saved.SessionFolderPath,
            DurationSeconds = saved.DurationSeconds, NeedsFinalTranscription = true
        });
        UpdateList(_recordingLecture!, recording: true);
        return saved;
    }

    private async Task ProcessLiveAsync(ChannelReader<AudioChunk> reader, string key, LiveTranscriptionMode mode,
        SupportedLanguage source, SupportedLanguage target, bool allowTranslatedAudio, CancellationToken token)
    {
        try
        {
            if (mode == LiveTranscriptionMode.Realtime)
                await ProcessRealtimeAsync(reader, key, source, target, allowTranslatedAudio, token);
            else
            {
                var client = new OpenAIClient(_http, key, Aliases);
                await foreach (var chunk in reader.ReadAllAsync(token))
                {
                    if (!chunk.HasSpeech) continue;
                    using var wave = new MemoryStream();
                    using (var writer = new WavWriter(wave, leaveOpen: true))
                        writer.WritePcm(chunk.Pcm);
                    var result = await client.TranscribeAsync(wave.ToArray(), "chunk.wav", source, liveRetry: true,
                        cancellationToken: token);
                    AppendSource(result.Text);
                    UpdateRecording(lecture => WithUsage(lecture, client.Usage.Records.TakeLast(1)));
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            _liveTranscriptionFailed = true;
            if (!IsPaused && !_stopping && !_captureFinalized)
                CaptureStatus = ActiveCaptureLabel;
            NotifyCaptureControls();
            if (!IsBusy && IsViewingRecording)
                Status = "오프라인 또는 실시간 전사 연결이 중단되었습니다. 로컬 녹음은 계속되며, 저장 후 전체 재전사를 실행할 수 있습니다.";
        }
    }

    private async Task ProcessRealtimeAsync(ChannelReader<AudioChunk> reader, string key, SupportedLanguage source,
        SupportedLanguage target, bool allowTranslatedAudio, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var translate = source != target;
        var realtime = await RealtimeSession.ConnectAsync(key, source, translate, allowTranslatedAudio, timeout.Token, target);
        var dispatcher = System.Windows.Application.Current.Dispatcher;
        var audioFailed = false;
        try
        {
            if (translate)
            {
                realtime.SourceDelta += delta => dispatcher.InvokeAsync(() =>
                    UpdateRecording(lecture => lecture with { SourceTranscript = lecture.SourceTranscript + delta }));
                realtime.TranslationDelta += delta => dispatcher.InvokeAsync(() =>
                    UpdateRecording(lecture => lecture with { TranslatedTranscript = lecture.TranslatedTranscript + delta }));
            }
            else
            {
                realtime.SourceDelta += delta => dispatcher.InvokeAsync(() => SetRecordingPreview(_recordingPreview + delta));
                realtime.SourceCompleted += text => dispatcher.InvokeAsync(() =>
                {
                    SetRecordingPreview("");
                    AppendSource(text);
                });
            }
            realtime.AudioDelta += audio => dispatcher.InvokeAsync(() =>
            {
                if (!TranslatedPlayback || audioFailed) return;
                try { _playback.PlayTranslated(audio); }
                catch (Exception error) { audioFailed = true; SetError("번역 오디오를 재생할 수 없습니다", error); }
            });
            Status = allowTranslatedAudio ? "Realtime 연결됨" : "Realtime 연결됨 · 시스템 오디오 녹음 중 번역 재생 꺼짐";

            while (true)
            {
                var ready = reader.WaitToReadAsync(token).AsTask();
                if (await Task.WhenAny(ready, realtime.Completion) == realtime.Completion)
                {
                    await realtime.Completion;
                    throw new IOException("Realtime 연결이 종료되었습니다.");
                }
                if (!await ready) break;
                while (reader.TryRead(out var chunk))
                {
                    using var sendTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    sendTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                    await realtime.AppendAudioAsync(chunk.Pcm, sendTimeout.Token);
                }
            }
        }
        finally
        {
            try { await realtime.DisposeAsync(); }
            finally
            {
                // Let previously posted transcript deltas reach the editor before the final archive save.
                await dispatcher.InvokeAsync(() =>
                {
                    UpdateRecording(lecture => WithUsage(lecture with
                    {
                        SourceTranscript = Aliases.ApplyReplacements(lecture.SourceTranscript),
                        TranslatedTranscript = Aliases.ApplyReplacements(lecture.TranslatedTranscript)
                    }, [realtime.Usage]));
                    SetRecordingPreview("");
                });
            }
        }
    }

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private string _livePreview = "";

    private void AppendSource(string text)
    {
        if (!string.IsNullOrWhiteSpace(text))
            UpdateRecording(lecture => lecture with
            {
                SourceTranscript = lecture.SourceTranscript + (lecture.SourceTranscript.Length == 0 ? "" : "\n") +
                    Aliases.ApplyReplacements(text.Trim())
            });
    }

    private void SetRecordingPreview(string text)
    {
        _recordingPreview = text;
        if (IsViewingRecording) LivePreview = text;
    }

    private void UpdateRecording(Func<SavedLecture, SavedLecture> update)
    {
        if (_recordingLecture is not { } lecture) return;
        var updated = update(lecture);
        _recordingLecture = updated;
        if (!IsViewingRecording) return;
        _lecture = updated;
        _loading = true;
        try
        {
            SourceText = EffectiveSource(updated);
            TranslatedText = updated.TranslatedTranscript;
            if (!ReferenceEquals(lecture.IntermediateReports, updated.IntermediateReports))
                RefreshReportLists();
        }
        finally { _loading = false; }
    }

    public Task ImportAsync(string path) => RunAsync(async token =>
    {
        await SaveAsync();
        Status = "오디오 변환 중";
        var file = TemporaryAudio();
        try
        {
            var created = File.GetCreationTime(path);
            var createdAt = created.Year > 1970 ? new DateTimeOffset(created) : DateTimeOffset.Now;
            var duration = await Task.Run(() => AudioImportDecoder.Decode(path, file, token), token);
            SetLecture(new SavedLecture
            {
                Title = Path.GetFileNameWithoutExtension(path), AudioPath = file, DurationSeconds = duration,
                CreatedAt = createdAt,
                MeetingReportDraft = new MeetingReportDraft
                {
                    DateTime = createdAt.LocalDateTime.ToString("yyyy.MM.dd HH:mm", CultureInfo.InvariantCulture)
                },
                NeedsFinalTranscription = true
            });
            MarkDirty();
            await SaveAsync();
            Status = "오디오를 가져왔습니다. 전체 재전사로 원문을 만들 수 있습니다.";
            if (!string.IsNullOrWhiteSpace(_credentials.Load()))
                await TranscribeFileAsync(string.IsNullOrWhiteSpace(_settings.Core.FinalTranscriptionModel)
                    ? AppSettings.DefaultTranscriptionModel : _settings.Core.FinalTranscriptionModel, token);
        }
        finally
        {
            if (_lecture?.AudioPath != file) RemoveTemporaryAudio(file);
        }
    });

    [RelayCommand]
    private Task RetranscribeAsync() => RunAsync(token => TranscribeFileAsync(_settings.Core.FinalTranscriptionModel, token));

    private async Task TranscribeFileAsync(string model, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException("설정에서 전사 모델을 입력하세요.");
        var path = _lecture?.AudioPath ?? throw new InvalidOperationException("저장된 오디오가 없습니다.");
        var client = Client();
        var source = SourceLanguage;
        Status = "전체 재전사 중";
        var parts = new List<string>();
        var normalized = TemporaryAudio();
        try
        {
            await Task.Run(() => AudioImportDecoder.Decode(path, normalized, token), token);
            using var input = File.OpenRead(normalized);
            var chunks = AudioChunker.SplitWav(input).ToList();
            SetBusyProgress(0, chunks.Count);
            for (var i = 0; i < chunks.Count; i++)
            {
                Status = $"전체 재전사 중 ({i + 1}/{chunks.Count})";
                var output = await client.TranscribeAsync(chunks[i], "chunk.wav", source, model,
                    cancellationToken: token);
                parts.Add(output.Text.Trim());
                SetBusyProgress(i + 1, chunks.Count);
            }
            var transcript = Aliases.ApplyReplacements(string.Join("\n", parts.Where(x => x.Length > 0)));
            if (transcript.Length == 0)
                throw new InvalidDataException("전사 결과가 비어 있습니다.");

            _lecture = Snapshot() with { FinalTranscript = transcript, NeedsFinalTranscription = false };
            SourceText = transcript;
            Status = "전체 재전사를 완료했습니다.";
        }
        finally
        {
            AddUsage(client.Usage.Records);
            RemoveTemporaryAudio(normalized);
        }
        MarkDirty();
        await SaveAsync();
    }

    private static string TemporaryAudio() => Path.Combine(
        Directory.CreateDirectory(Path.Combine(AppSettingsStore.LocalFolder, "Audio", Guid.NewGuid().ToString("N"))).FullName,
        "recording.wav");

    private static void RemoveTemporaryAudio(string file)
    {
        try
        {
            File.Delete(file);
            Directory.Delete(Path.GetDirectoryName(file)!);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [RelayCommand]
    private void Play()
    {
        try
        {
            _playback.Open(_lecture?.AudioPath ?? throw new InvalidOperationException("저장된 오디오가 없습니다."));
            _playback.Play();
            UpdatePlayback();
            OnPropertyChanged(nameof(NeedsAudioUpdates));
        }
        catch (Exception error) { SetError("오디오를 재생할 수 없습니다", error); }
    }

    public bool NeedsAudioUpdates => (IsRecording && !IsPaused && !_captureFinalized) || _playback.IsPlaying;

    partial void OnIsPausedChanged(bool value)
    {
        NotifyCaptureControls();
        OnPropertyChanged(nameof(NeedsAudioUpdates));
    }

    private void NotifyCaptureControls()
    {
        OnPropertyChanged(nameof(RecordingLabel));
        OnPropertyChanged(nameof(PauseLabel));
        OnPropertyChanged(nameof(CanPauseCapture));
        OnPropertyChanged(nameof(CanStopCapture));
    }

    [RelayCommand]
    private void PausePlayback()
    {
        _playback.Pause();
        UpdatePlayback();
        OnPropertyChanged(nameof(NeedsAudioUpdates));
    }

    [RelayCommand]
    private void StopPlayback()
    {
        _playback.Stop();
        UpdatePlayback();
        OnPropertyChanged(nameof(NeedsAudioUpdates));
    }

    partial void OnPlaybackPositionChanged(double value)
    {
        if (_updatingPlayback) return;
        _playback.Seek(value);
        UpdatePlayback();
    }

    private void UpdatePlayback()
    {
        _updatingPlayback = true;
        try
        {
            PlaybackDuration = _playback.Duration;
            PlaybackPosition = _playback.Position;
            PlaybackTime = $"{TimeSpan.FromSeconds(PlaybackPosition):hh\\:mm\\:ss} / {TimeSpan.FromSeconds(PlaybackDuration):hh\\:mm\\:ss}";
        }
        finally { _updatingPlayback = false; }
    }

    public void UpdateAudio()
    {
        UpdatePlayback();
        if (_capture is not { } capture || _stopping || IsPaused || _captureFinalized) return;
        Elapsed = capture.Duration.ToString(@"hh\:mm\:ss");
        Level = capture.Level;
        if (capture.Failure is not null)
        {
            _ = StopAsync();
            return;
        }

        var silence = capture.Silence;
        var warnAfter = TimeSpan.FromMinutes(3);
        var pauseAfter = TimeSpan.FromMinutes(AppSettings.DefaultAutoPauseMinutes);
        if (_settings.Core.AutoPauseEnabled && silence >= pauseAfter)
        {
            SilenceWarningVisible = false;
            SilenceWarningText = "";
            PauseCapture(pauseAfter);
            return;
        }
        if (_settings.Core.AutoPauseEnabled && silence >= warnAfter)
        {
            var remaining = Math.Max(1, (int)Math.Ceiling((pauseAfter - silence).TotalSeconds));
            SilenceWarningVisible = true;
            SilenceWarningText = $"현재 세션이 녹음 중입니다. 대화가 계속되고 있나요? ({remaining}초 후 자동 일시정지 및 안전 저장)";
            CaptureStatus = "무음 확인 필요";
        }
        else
        {
            if (SilenceWarningVisible)
            {
                SilenceWarningVisible = false;
                SilenceWarningText = "";
            }
            CaptureStatus = silence.TotalSeconds >= 2 ? "무음 감지" : ActiveCaptureLabel;
        }
        if (AutoReports && _recordingReportTask.IsCompleted && DateTime.UtcNow >= _nextSnapshot)
        {
            _nextSnapshot = DateTime.UtcNow.AddSeconds(Math.Max(30, _settings.Core.IntermediateIntervalSeconds));
            if (_recordingLecture is { } lecture &&
                EffectiveSource(lecture).Length > (lecture.IntermediateReports.LastOrDefault()?.SourceCharacterCount ?? 0))
                _ = GenerateRecordingIntermediateAsync();
        }
    }
}
