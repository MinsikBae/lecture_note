using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LectureNotes.App.Services;
using LectureNotes.Core;
using LectureNotes.Core.Services;

namespace LectureNotes.App.ViewModels;

public sealed record Choice<T>(T Value, string Label);

public sealed record SessionRow(SavedLecture Lecture, bool IsRecording = false)
{
    public string Title => Lecture.Title;
    public string Date => Lecture.CreatedAt.ToLocalTime().ToString("yyyy.MM.dd HH:mm");
    public string Duration => TimeSpan.FromSeconds(Lecture.DurationSeconds).ToString(@"hh\:mm\:ss");
    public string Style => ReportStyleLabel(Lecture.FinalReport?.Style);

    internal static string ReportStyleLabel(ReportStyle? style) => style switch
    {
        ReportStyle.Meeting => "회의록",
        ReportStyle.Partnering => "파트너링",
        ReportStyle.SeminarBrief or ReportStyle.SeminarFull => "세미나",
        _ => "기록"
    };
}

public sealed partial class WorkspaceViewModel : ObservableObject, IDisposable
{
    private readonly HttpClient _http = OpenAIClient.CreateHttpClient();
    private readonly AppSettingsStore _settingsStore = new();
    private readonly DpapiCredentialStore _credentials = new();
    private readonly ObservableCollection<SessionRow> _sessions = [];
    private readonly AudioPlaybackService _playback = new();
    private LectureArchiveStore _archive = new();
    private DesktopSettings _settings = new();
    private SavedLecture? _lecture;
    private CancellationTokenSource? _operationCancellation;
    private Task _operation = Task.CompletedTask;
    private readonly DispatcherTimer _busyTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTimeOffset _busyStartedAt;
    private int _busyCompletedSteps;
    private int _busyTotalSteps;
    private FinalReport? _lastSavedReport;
    private bool _loading;
    private bool _dirty;
    private bool _saving;
    private CancellationTokenSource? _autosave;
    private bool _closingWorkspace;

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _sourceText = "";
    [ObservableProperty] private string _translatedText = "";
    [ObservableProperty] private string _markdown = "";
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private string _status = "준비";
    [ObservableProperty] private string _captureStatus = "대기";
    [ObservableProperty] private string _elapsed = "00:00:00";
    [ObservableProperty] private double _level;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _busyTimingText = "";
    [ObservableProperty] private bool _hasBusyProgress;
    [ObservableProperty] private double _busyProgressPercent;
    [ObservableProperty] private bool _isRecording;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private bool _autoReports = true;
    [ObservableProperty] private bool _translatedPlayback = true;
    [ObservableProperty] private CaptureSourceMode _captureSource;
    [ObservableProperty] private SupportedLanguage _sourceLanguage;
    [ObservableProperty] private SupportedLanguage _targetLanguage = SupportedLanguage.Korean;
    [ObservableProperty] private Choice<ReportStyle?>? _selectedReportChoice = ReportTypes[0];
    [ObservableProperty] private bool _detailedSummary;
    [ObservableProperty] private ReportLanguage _reportLanguage = ReportLanguage.Korean;
    [ObservableProperty] private SessionRow? _selectedSession;
    [ObservableProperty] private IntermediateReport? _selectedSnapshot;
    [ObservableProperty] private double _playbackPosition;
    [ObservableProperty] private double _playbackDuration;
    [ObservableProperty] private string _playbackTime = "00:00 / 00:00";

    private static readonly IReadOnlyList<Choice<ReportStyle?>> ReportTypes =
    [
        new(null, "자동 감지"), new(ReportStyle.Meeting, "회의록"),
        new(ReportStyle.Partnering, "파트너링"), new(ReportStyle.SeminarBrief, "세미나")
    ];

    public IReadOnlyList<Choice<ReportStyle?>> ReportChoices => ReportTypes;
    private ReportStyle? ReportType => SelectedReportChoice?.Value;

    public IReadOnlyList<Choice<bool>> SummaryDetailChoices { get; } =
    [
        new(false, "기본 요약"), new(true, "상세 요약")
    ];
    public IReadOnlyList<Choice<ReportLanguage>> ReportLanguageChoices { get; } =
    [
        new(ReportLanguage.Korean, "한국어"), new(ReportLanguage.English, "English")
    ];
    public IReadOnlyList<Choice<CaptureSourceMode>> CaptureChoices { get; } =
    [
        new(CaptureSourceMode.Microphone, "마이크"), new(CaptureSourceMode.SystemAudio, "시스템 오디오"),
        new(CaptureSourceMode.Both, "마이크 + 시스템")
    ];
    public IReadOnlyList<Choice<SupportedLanguage>> TargetChoices { get; } =
    [
        new(SupportedLanguage.Korean, "한국어"), new(SupportedLanguage.English, "영어"),
        new(SupportedLanguage.Japanese, "일본어"), new(SupportedLanguage.Chinese, "중국어")
    ];
    public IReadOnlyList<Choice<SupportedLanguage>> SourceChoices =>
        [new(SupportedLanguage.Auto, "자동 감지"), .. TargetChoices];

    public ICollectionView Sessions { get; }
    public ObservableCollection<IntermediateReport> Snapshots { get; } = [];
    public AliasStore Aliases { get; } = new();
    public SavedLecture? Lecture => _lecture;
    public bool HasReportEditHistory => _lecture?.ReportRevisions is { Count: > 0 };
    public bool CanSaveAudio => !IsViewingRecording && File.Exists(_lecture?.AudioPath);
    public bool CanNavigate => !IsBusy && !_saving;
    public bool CanUseSavedRecord => HasRecord && CanNavigate && !IsViewingRecording;
    public bool CanEdit => HasRecord && CanNavigate && (!IsViewingRecording || !_stopping);
    public bool CanConfigure => !IsRecording && CanNavigate;
    public bool CanEditReport => CanUseSavedRecord;
    public DesktopSettings CurrentSettings => _settings with { Core = CaptureSettings(), TargetLanguage = TargetLanguage };

    public WorkspaceViewModel()
    {
        _busyTimer.Tick += (_, _) => UpdateBusyTiming();
        Sessions = CollectionViewSource.GetDefaultView(_sessions);
        Sessions.Filter = item => item is SessionRow row &&
            (row.IsRecording || row.Title.Contains(Search.Trim(), StringComparison.CurrentCultureIgnoreCase));
    }

    public async Task InitializeAsync()
    {
        try { ApplySettings(_settingsStore.Load(), persist: false); }
        catch (Exception error) { SetError("설정을 불러올 수 없습니다", error); }
        await ReloadWorkspaceAsync();
    }

    private async Task ReloadWorkspaceAsync(bool continueOnError = true)
    {
        try { await MigrateLegacyTemplatesAsync(); }
        catch (Exception error) when (continueOnError) { SetError("이전 DOCX 템플릿을 가져올 수 없습니다", error); }
        try { await Aliases.LoadAsync(); }
        catch (Exception error) when (continueOnError) { SetError("치환 사전을 불러올 수 없습니다", error); }
        try
        {
            var lectures = await _archive.ListAsync();
            _loading = true;
            try
            {
                _sessions.Clear();
                foreach (var lecture in lectures) _sessions.Add(new(lecture));
                SetLecture(_sessions.FirstOrDefault()?.Lecture);
            }
            finally { _loading = false; }
        }
        catch (Exception error) when (continueOnError) { SetError("기록을 불러올 수 없습니다", error); }
    }

    public async Task<BackupSummary> ExportBackupAsync(string destination, string appVersion, CancellationToken ct)
    {
        IsBusy = true;
        try
        {
            await SaveAsync();
            return await _archive.ExportBackupAsync(destination, appVersion, ct);
        }
        finally { IsBusy = false; }
    }

    public async Task<BackupSummary> RestoreBackupAsync(string source, CancellationToken ct)
    {
        IsBusy = true;
        try
        {
            await SaveAsync();
            _playback.CloseFile();
            UpdatePlayback();
            var local = _settings.Core;
            var summary = await _archive.RestoreBackupAsync(source, ct);
            var restored = _settingsStore.Load();
            // Restored files live in the destination workspace, including across Windows accounts.
            ApplySettings(restored with
            {
                Core = restored.Core with
                {
                    StorageFolder = local.StorageFolder,
                    ExportFolder = local.ExportFolder,
                    LastExportFolder = local.LastExportFolder,
                    SkippedUpdateVersion = local.SkippedUpdateVersion
                }
            });
            await ReloadWorkspaceAsync(continueOnError: false);
            return summary;
        }
        finally { IsBusy = false; }
    }

    public string ResolveExportDirectory() => LectureArchiveStore.ResolveExportDirectory(_settings.Core);

    public void RememberExportDirectory(string filePath)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) ||
            string.Equals(folder, _settings.Core.LastExportFolder, StringComparison.OrdinalIgnoreCase))
            return;

        var settings = _settings with { Core = _settings.Core with { LastExportFolder = folder } };
        _settingsStore.Save(settings);
        _settings = settings;
    }

    public void SetSkippedUpdateVersion(string? version)
    {
        var normalized = string.IsNullOrWhiteSpace(version) ? null : AppUpdater.FormatTag(version);
        if (string.Equals(_settings.Core.SkippedUpdateVersion, normalized, StringComparison.OrdinalIgnoreCase))
            return;

        var settings = _settings with { Core = _settings.Core with { SkippedUpdateVersion = normalized } };
        _settingsStore.Save(settings);
        _settings = settings;
    }

    public void ApplySettings(DesktopSettings value, bool persist = true)
    {
        if (persist) _settingsStore.Save(value);
        _settings = value;
        _archive = new(documentsRoot: value.Core.StorageFolder);
        CaptureSource = value.Core.CaptureSource;
        SourceLanguage = value.Core.SourceLanguage;
        TargetLanguage = value.TargetLanguage;
        AutoReports = value.Core.IntermediateReportsEnabled;
        TranslatedPlayback = value.Core.RealtimePlaybackEnabled;
        RefreshDocumentInfo();
    }

    private AppSettings CaptureSettings() => _settings.Core with
    {
        SourceLanguage = SourceLanguage, CaptureSource = CaptureSource,
        LiveMode = LiveTranscriptionMode.CostEfficient,
        AutoPauseMinutes = AppSettings.DefaultAutoPauseMinutes,
        TranslationModel = AppSettings.ProductionModel,
        FinalReportModel = AppSettings.ProductionModel,
        IntermediateReportModel = AppSettings.ProductionModel,
        FinalReasoningEffort = AppSettings.ProductionReasoningEffort,
        IntermediateReportsEnabled = AutoReports, RealtimePlaybackEnabled = TranslatedPlayback
    };

    partial void OnSearchChanged(string value)
    {
        _loading = true;
        try { Sessions.Refresh(); }
        finally { _loading = false; }
    }
    partial void OnTitleChanged(string value) => MarkDirty();
    partial void OnSourceTextChanged(string value) => MarkDirty();
    partial void OnTranslatedTextChanged(string value) => MarkDirty();
    partial void OnMarkdownChanged(string value) => MarkDirty();
    partial void OnIsBusyChanged(bool value) => NotifyState();
    partial void OnIsRecordingChanged(bool value)
    {
        NotifyState();
        OnPropertyChanged(nameof(NeedsAudioUpdates));
    }
    partial void OnSelectedSessionChanged(SessionRow? value)
    {
        if (!_loading && value is not null && value.Lecture.Id != _lecture?.Id)
            _ = SelectAsync(value);
    }
    partial void OnTranslatedPlaybackChanged(bool value)
    {
        if (!value) _playback.StopTranslated();
    }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(CanNavigate));
        OnPropertyChanged(nameof(CanSaveAudio));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanConfigure));
        OnPropertyChanged(nameof(CanEditReport));
        OnPropertyChanged(nameof(CanUseSavedRecord));
        OnPropertyChanged(nameof(CanGenerateIntermediate));
        OnPropertyChanged(nameof(IsViewingOtherRecordWhileRecording));
        OnPropertyChanged(nameof(CanUseAssistant));
        OnPropertyChanged(nameof(HasRecord));
        ScheduleAutosave();
    }

    private void MarkDirty()
    {
        if (_loading || _lecture is null)
            return;
        if (IsViewingRecording)
        {
            var updated = Snapshot();
            var titleChanged = _recordingLecture!.Title != updated.Title;
            _recordingLecture = _lecture = updated;
            if (titleChanged)
            {
                OnPropertyChanged(nameof(RecordingTitle));
                UpdateList(updated, recording: true);
            }
            return;
        }
        _dirty = true;
        ScheduleAutosave();
    }

    private void ScheduleAutosave()
    {
        _autosave?.Cancel();
        if (!_closingWorkspace && _dirty && !_saving && !IsBusy)
            _ = AutosaveAsync();
    }

    private async Task AutosaveAsync()
    {
        using var pending = new CancellationTokenSource();
        _autosave = pending;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1), pending.Token);
            _autosave = null;
            await SaveAsync();
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
        catch (Exception error)
        {
            _autosave?.Cancel();
            SetError("변경 사항을 저장할 수 없습니다", error);
        }
        finally
        {
            if (ReferenceEquals(_autosave, pending)) _autosave = null;
        }
    }

    private void SetLecture(SavedLecture? lecture)
    {
        if (lecture?.Id == _recordingLectureId && _recordingLecture is not null)
            lecture = _recordingLecture;
        _playback.CloseFile();
        UpdatePlayback();
        OnPropertyChanged(nameof(NeedsAudioUpdates));
        _loading = true;
        try
        {
            _lecture = lecture;
            _lastSavedReport = lecture?.FinalReport;
            Title = lecture?.Title ?? "";
            SourceText = lecture is null ? "" : EffectiveSource(lecture);
            TranslatedText = lecture?.TranslatedTranscript ?? "";
            Markdown = lecture?.FinalReport?.Markdown ?? "";
            LivePreview = IsViewingRecording ? _recordingPreview : "";
            var style = lecture?.FinalReport?.Style;
            var reportType = style is null ? (ReportStyle?)null : FinalReportStyle(style, detailed: false);
            SelectedReportChoice = ReportChoices.Single(choice => choice.Value == reportType);
            DetailedSummary = style == ReportStyle.SeminarFull || lecture?.FinalReport?.IsDetailedSummary == true;
            ReportLanguage = lecture?.FinalReport?.Language ?? ReportLanguage.Korean;
            SetSelection(lecture);
            RefreshReportLists();
            if (!IsRecording)
                Elapsed = TimeSpan.FromSeconds(lecture?.DurationSeconds ?? 0).ToString(@"hh\:mm\:ss");
            _dirty = false;
        }
        finally { _loading = false; }
        OnPropertyChanged(nameof(Lecture));
        RefreshReportGeneration();
        RefreshDocumentInfo();
        NotifyState();
    }

    private void SetSelection(SavedLecture? lecture) =>
        SelectedSession = _sessions.FirstOrDefault(x => x.Lecture.Id == lecture?.Id);

    private void RefreshReportLists()
    {
        Snapshots.Clear();
        foreach (var item in _lecture?.IntermediateReports.Reverse() ?? [])
            Snapshots.Add(item);
        SelectedSnapshot = Snapshots.FirstOrDefault();
        OnPropertyChanged(nameof(HasReportEditHistory));
    }

    private static string EffectiveSource(SavedLecture lecture) =>
        string.IsNullOrEmpty(lecture.FinalTranscript) ? lecture.SourceTranscript : lecture.FinalTranscript;

    private SavedLecture Snapshot()
    {
        var lecture = _lecture ?? throw new InvalidOperationException("먼저 기록을 선택하세요.");
        if (lecture.FinalReport?.Markdown != Markdown && (lecture.FinalReport is not null || Markdown.Length > 0))
        {
            var report = (lecture.FinalReport ?? new FinalReport { Style = FinalReportStyle(ReportType, DetailedSummary) })
                with { Markdown = Markdown };
            lecture = ParseDrafts(lecture with { FinalReport = report });
        }

        return lecture with
        {
            Title = string.IsNullOrWhiteSpace(Title) ? "제목 없는 기록" : Title.Trim(),
            SourceTranscript = lecture.FinalTranscript.Length == 0 || SourceText.Length == 0 ? SourceText : lecture.SourceTranscript,
            FinalTranscript = lecture.FinalTranscript.Length == 0 ? "" : SourceText,
            TranslatedTranscript = TranslatedText,
            UpdatedAt = DateTimeOffset.UtcNow
        };
    }

    public async Task SaveAsync()
    {
        if (!_dirty || _lecture is null || _saving)
            return;
        var reportAtStart = _lecture.FinalReport;
        var snapshot = Snapshot();
        if (reportAtStart is { } previous && previous != snapshot.FinalReport)
            snapshot = snapshot with { ReportRevisions = AddRevision(_lecture, "마크다운 편집 전").ReportRevisions };
        var playback = _lecture.AudioPath;
        if (!string.Equals(snapshot.SessionFolderPath, _archive.GetSessionFolder(snapshot), StringComparison.OrdinalIgnoreCase))
            _playback.CloseFile();

        _saving = true;
        _dirty = false;
        NotifyState();
        try
        {
            var saved = await _archive.SaveAsync(snapshot);
            _lecture = saved;
            if (!string.Equals(playback, saved.AudioPath, StringComparison.OrdinalIgnoreCase))
                _playback.CloseFile();
            UpdateList(saved);
            if (snapshot.FinalReport != _lastSavedReport)
            {
                _lastSavedReport = snapshot.FinalReport;
                RefreshReportLists();
                RefreshReportGeneration();
                RefreshDocumentInfo();
            }
        }
        catch
        {
            _dirty = true;
            throw;
        }
        finally
        {
            _saving = false;
            NotifyState();
        }
    }

    private void UpdateList(SavedLecture saved, bool recording = false)
    {
        _loading = true;
        try
        {
            var existing = _sessions.FirstOrDefault(x => x.Lecture.Id == saved.Id);
            if (existing is not null) _sessions.Remove(existing);
            _sessions.Insert(recording || _sessions.FirstOrDefault()?.IsRecording != true ? 0 : 1,
                new(saved, recording));
            SetSelection(_lecture);
        }
        finally { _loading = false; }
    }

    private Task SelectAsync(SessionRow row) => RunAsync(async _ =>
    {
        try
        {
            await SaveAsync();
            SetLecture(_sessions.FirstOrDefault(item => item.Lecture.Id == row.Lecture.Id)?.Lecture);
        }
        finally
        {
            _loading = true;
            try { SetSelection(_lecture); }
            finally { _loading = false; }
        }
    });

    private static string DefaultDateTitle() => $"{DateTime.Now:yyMMdd}_";

    [RelayCommand]
    private Task NewSessionAsync() => RunAsync(_ => CreateAsync(DefaultDateTitle()));

    public Task PasteAsync(string title, string text) => RunAsync(_ => CreateAsync(title, text));

    private async Task CreateAsync(string title, string text = "")
    {
        await SaveAsync();
        SetLecture(new SavedLecture { Title = title, SourceTranscript = text, PastedMinutes = text.Length == 0 ? null : text });
        MarkDirty();
        await SaveAsync();
    }

    public Task RenameAsync(SessionRow row, string title) => RunAsync(async _ =>
    {
        await SaveAsync();
        SetLecture(_sessions.FirstOrDefault(x => x.Lecture.Id == row.Lecture.Id)?.Lecture ?? row.Lecture);
        Title = title;
        await SaveAsync();
    });

    public Task DeleteAsync(SessionRow row) => RunAsync(async _ =>
    {
        if (IsRecordingSession(row)) { Status = RecordingDeleteMessage; return; }
        await SaveAsync();
        await _archive.DeleteAsync(row.Lecture.Id);
        var item = _sessions.FirstOrDefault(x => x.Lecture.Id == row.Lecture.Id);
        if (item is not null) _sessions.Remove(item);
        if (_lecture?.Id == row.Lecture.Id) SetLecture(_sessions.FirstOrDefault()?.Lecture);
    });

    public void ApplyAliases()
    {
        if (!CanEdit) return;
        SourceText = Aliases.ApplyReplacements(SourceText);
        TranslatedText = Aliases.ApplyReplacements(TranslatedText);
        Status = "현재 기록에 치환 사전을 적용했습니다.";
    }

    public async Task AddAliasAsync(string before, string after)
    {
        if (string.IsNullOrWhiteSpace(before))
            throw new ArgumentException("수정 전 문구를 입력하세요.");
        var existing = Aliases.Entries.FirstOrDefault(item => item.Before == before.Trim());
        await Aliases.UpsertAsync((existing ?? new AliasEntry()) with { Before = before.Trim(), After = after.Trim(), Enabled = true });
        Status = "치환 규칙을 저장했습니다.";
    }

    private OpenAIClient Client()
    {
        var key = _credentials.Load();
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("설정에서 OpenAI API 키를 저장하세요.");
        return new(_http, key, Aliases);
    }

    private void AddUsage(IEnumerable<UsageRecord> records)
    {
        var incoming = records.ToArray();
        if (_lecture is not { } lecture || incoming.Length == 0) return;
        _lecture = WithUsage(lecture, incoming);
        MarkDirty();
    }

    private static SavedLecture WithUsage(SavedLecture lecture, IEnumerable<UsageRecord> records) =>
        lecture with { Usage = new UsageLedger { Records = [.. lecture.Usage?.Records ?? [], .. records] } };

    public Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_closingWorkspace || IsBusy || _saving) return Task.CompletedTask;
        _operation = PerformAsync(action);
        return _operation;
    }

    private async Task PerformAsync(Func<CancellationToken, Task> action)
    {
        using var cancellation = new CancellationTokenSource();
        _operationCancellation = cancellation;
        IsBusy = true;
        try
        {
            _busyStartedAt = DateTimeOffset.UtcNow;
            SetBusyProgress(0, 0);
            _busyTimer.Start();
            await action(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { Status = "작업을 취소했습니다."; }
        catch (Exception error) { SetError("작업을 완료할 수 없습니다", error); }
        finally
        {
            _busyTimer.Stop();
            _operationCancellation = null;
            IsBusy = false;
            HasBusyProgress = false;
            BusyProgressPercent = 0;
            BusyTimingText = "";
        }
    }

    private void SetBusyProgress(int completed, int total)
    {
        _busyCompletedSteps = completed;
        _busyTotalSteps = total;
        HasBusyProgress = total > 0;
        BusyProgressPercent = total > 0 ? Math.Clamp(completed * 100.0 / total, 0, 100) : 0;
        UpdateBusyTiming();
    }

    private void UpdateBusyTiming()
    {
        var elapsed = DateTimeOffset.UtcNow - _busyStartedAt;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;

        string Format(TimeSpan span) => span.TotalHours >= 1 ? span.ToString(@"hh\:mm\:ss") : span.ToString(@"mm\:ss");

        if (_busyTotalSteps > 0 && _busyCompletedSteps > 0 && _busyCompletedSteps < _busyTotalSteps)
        {
            var remaining = TimeSpan.FromSeconds(Math.Max(1, elapsed.TotalSeconds / _busyCompletedSteps * (_busyTotalSteps - _busyCompletedSteps)));
            BusyTimingText = $"경과 {Format(elapsed)} · 예상 남은 시간 약 {Format(remaining)}";
        }
        else if (_busyTotalSteps > 0 && _busyCompletedSteps == 0)
        {
            BusyTimingText = $"경과 {Format(elapsed)} · 예상 시간 계산 중…";
        }
        else
        {
            BusyTimingText = $"경과 {Format(elapsed)}";
        }
    }

    [RelayCommand]
    private void Cancel() => _operationCancellation?.Cancel();

    public void SetError(string context, Exception error)
    {
        Status = error switch
        {
            HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden }
                => "OpenAI 연결이 거부되었습니다. API 키와 모델 접근 권한을 확인하세요.",
            HttpRequestException => "OpenAI 요청에 실패했습니다. 네트워크 연결과 API 계정 상태를 확인하세요.",
            OperationCanceledException => "요청 시간이 초과되었습니다.",
            _ => $"{context} · {error.Message}"
        };
    }

    public async Task CloseAsync()
    {
        _closingWorkspace = true;
        _autosave?.Cancel();
        Cancel();
        await _operation;
        while (_saving) await Task.Delay(30);
        _liveCancellation?.Cancel();
        await _stopTask;
        if (IsRecording) await StopCaptureAsync(cancelLive: true);
        await SaveAsync();
        _settingsStore.Save(CurrentSettings);
    }

    public void ResumeAutosave()
    {
        _closingWorkspace = false;
        ScheduleAutosave();
    }

    public void Dispose()
    {
        _busyTimer.Stop();
        _autosave?.Cancel();
        _playback.Dispose();
        _http.Dispose();
    }
}
