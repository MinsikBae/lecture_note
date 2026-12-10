using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LectureNotes.App.Services;
using LectureNotes.App.ViewModels;
using LectureNotes.Core.Services;
using Microsoft.Win32;

namespace LectureNotes.App.Views;

public partial class MainWindow : Window
{
    private readonly WorkspaceViewModel _workspace = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private CancellationTokenSource? _startupUpdateCheck;
    private bool _closing;
    private bool _allowClose;
    private bool _initialized;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _workspace;
        _workspace.PropertyChanged += WorkspaceChanged;
        _timer.Tick += Tick;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_initialized) return;
        _initialized = true;
        IsEnabled = false;
        try { await _workspace.InitializeAsync(); }
        finally { IsEnabled = true; }
        ShowReportView();
        SyncAudioTimer();
        _ = CheckForUpdateOnStartupAsync();
    }

    private async Task CheckForUpdateOnStartupAsync()
    {
        var check = new CancellationTokenSource();
        _startupUpdateCheck = check;
        ReleaseCheckResult release;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            release = await AppUpdater.CheckLatestAsync(http, WindowsSelfUpdater.CurrentVersionTag,
                RuntimeInformation.OSArchitecture, check.Token);
        }
        catch
        {
            return;
        }
        finally
        {
            if (ReferenceEquals(_startupUpdateCheck, check))
                _startupUpdateCheck = null;
            check.Dispose();
        }

        if (_closing || !IsLoaded || !IsVisible ||
            !AppUpdater.ShouldPromptOnStartup(release, _workspace.CurrentSettings.Core.SkippedUpdateVersion))
            return;
        if (_workspace.IsRecording || _workspace.IsBusy || !_workspace.CanConfigure || OwnedWindows.Count > 0)
            return;

        var dialog = new UpdatePromptDialog(release) { Owner = this };
        dialog.ShowDialog();
        if (dialog.Choice == UpdatePromptChoice.SkipVersion)
        {
            _workspace.SetSkippedUpdateVersion(release.LatestTag);
            return;
        }
        if (dialog.Choice != UpdatePromptChoice.UpdateNow)
            return;

        _workspace.SetSkippedUpdateVersion(null);
        if (_closing || _workspace.IsRecording || !_workspace.CanConfigure)
            return;

        await _workspace.RunAsync(async token =>
        {
            _workspace.Status = "업데이트를 다운로드하는 중…";
            var progress = new Progress<double>(value =>
            {
                if (!token.IsCancellationRequested)
                    _workspace.Status = $"업데이트 다운로드 중 · {value:P0}";
            });
            var path = await WindowsSelfUpdater.DownloadUpdateAsync(release, progress, token);
            if (_workspace.IsRecording || !_workspace.CanConfigure)
            {
                _workspace.Status = "녹음을 중지하거나 진행 중인 작업이 끝난 뒤 설정에서 업데이트를 진행해 주세요.";
                return;
            }

            await _workspace.SaveAsync();
            token.ThrowIfCancellationRequested();
            WindowsSelfUpdater.LaunchReplacementAndExit(path);
        });
    }

    private void Tick(object? sender, EventArgs e)
    {
        _workspace.UpdateAudio();
        SyncAudioTimer();
    }

    private void SyncAudioTimer()
    {
        if (!_closing && _workspace.NeedsAudioUpdates)
        {
            if (!_timer.IsEnabled) _timer.Start();
        }
        else if (_timer.IsEnabled) _timer.Stop();
    }

    private void WorkspaceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceViewModel.Lecture)) ResetAssistantForRecord();
        if (e.PropertyName == nameof(WorkspaceViewModel.HasRecord) && !_workspace.HasRecord)
            DocumentInfoToggle.IsChecked = false;
        if (e.PropertyName == nameof(WorkspaceViewModel.NeedsAudioUpdates)) SyncAudioTimer();
        if (e.PropertyName == nameof(WorkspaceViewModel.Markdown) && ReportViewMode.SelectedIndex == 0)
            ReportPreview.Document = MarkdownPreview.Create(_workspace.Markdown);
    }

    private void RefreshDocumentDefault(object sender, RoutedEventArgs e) =>
        ((TextBox)sender).GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();

    private async void ImportAudio(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "오디오 가져오기",
            Filter = "오디오 및 동영상|*.mp3;*.wav;*.m4a;*.aac;*.wma;*.mp4|모든 파일|*.*"
        };
        if (dialog.ShowDialog(this) == true)
            await _workspace.ImportAsync(dialog.FileName);
    }

    private async void PasteText(object sender, RoutedEventArgs e)
    {
        var dialog = new PasteTextDialog { Owner = this };
        if (dialog.ShowDialog() == true)
            await _workspace.PasteAsync(dialog.LectureTitle, dialog.Transcript);
    }

    private async void RenameSession(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SessionRow row) return;
        var dialog = new PasteTextDialog(row.Title) { Owner = this };
        if (dialog.ShowDialog() == true)
            await _workspace.RenameAsync(row, dialog.LectureTitle);
    }

    private async void DeleteSession(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SessionRow row) return;
        if (_workspace.IsRecordingSession(row))
        {
            MessageBox.Show(this, WorkspaceViewModel.RecordingDeleteMessage, "기록 삭제",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show(this, $"‘{row.Title}’ 기록을 목록에서 삭제할까요? 저장 폴더의 파일은 유지됩니다.",
            "기록 삭제", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            await _workspace.DeleteAsync(row);
    }

    private void OpenAliases(object sender, RoutedEventArgs e) =>
        new AliasWindow(_workspace) { Owner = this }.ShowDialog();

    private void OpenSettings(object sender, RoutedEventArgs e) =>
        new SettingsWindow(_workspace) { Owner = this }.ShowDialog();

    private async void AddAlias(object sender, RoutedEventArgs e)
    {
        try
        {
            await _workspace.AddAliasAsync(AliasBefore.Text, AliasAfter.Text);
            AliasBefore.Clear();
            AliasAfter.Clear();
        }
        catch (Exception error) { _workspace.SetError("치환 규칙을 저장할 수 없습니다", error); }
    }

    private void SearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        FindTranscript(sender, e);
    }

    private void FindTranscript(object sender, RoutedEventArgs e)
    {
        var query = TranscriptQuery.Text.Trim();
        if (query.Length == 0) return;
        var text = TranscriptEditor.Text;
        var start = TranscriptEditor.SelectionStart + TranscriptEditor.SelectionLength;
        var index = text.IndexOf(query, start, StringComparison.CurrentCultureIgnoreCase);
        if (index < 0) index = text.IndexOf(query, StringComparison.CurrentCultureIgnoreCase);
        if (index < 0) { _workspace.Status = "원문에서 일치하는 문구를 찾지 못했습니다."; return; }
        TranscriptEditor.Focus();
        TranscriptEditor.Select(index, query.Length);
        var line = TranscriptEditor.GetLineIndexFromCharacterIndex(index);
        if (line >= 0) TranscriptEditor.ScrollToLine(line);
        _workspace.Status = "원문에서 검색 문구를 찾았습니다.";
    }

    private void ChangeReportView(object sender, SelectionChangedEventArgs e)
    {
        if (ReportPreview is not null && NotionPanel is not null) ShowReportView();
    }

    private void GenerateReport(object sender, RoutedEventArgs e)
    {
        if (_workspace.HasFinalReport && MessageBox.Show(this,
            "이미 생성된 보고서가 있습니다. 새로 다시 생성할까요?\n\n(문서 정보만 수정한 경우 다시 생성 없이 바로 DOCX·HTML로 저장하면 반영됩니다.)",
            "보고서 다시 생성", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        if (_workspace.GenerateReportCommand.CanExecute(null))
            _workspace.GenerateReportCommand.Execute(null);
    }

    private void ShowReportView()
    {
        var mode = ReportViewMode.SelectedIndex;
        ReportPreview.Visibility = mode == 0 ? Visibility.Visible : Visibility.Collapsed;
        NotionPanel.Visibility = mode == 1 ? Visibility.Visible : Visibility.Collapsed;
        if (mode == 0) ReportPreview.Document = MarkdownPreview.Create(_workspace.Markdown);
    }

    private void CopyNotionTemplate(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_workspace.Markdown))
        {
            _workspace.Status = "먼저 보고서를 작성하세요.";
            return;
        }

        CopyMarkdown(_workspace.Markdown, saved: false);
    }

    private void CopyMarkdown(string markdown, bool saved)
    {
        try
        {
            Clipboard.SetText(markdown);
            _workspace.Status = saved ? "노션 템플릿을 저장하고 클립보드에 복사했습니다."
                : "노션 템플릿을 클립보드에 복사했습니다.";
        }
        catch (System.Runtime.InteropServices.ExternalException error)
        {
            _workspace.SetError(saved ? "노션 템플릿을 저장했지만 클립보드에 복사할 수 없습니다"
                : "클립보드에 복사할 수 없습니다", error);
        }
    }

    private async void ResetReportEdits(object sender, RoutedEventArgs e) =>
        await _workspace.RunAsync(async _ =>
        {
            if (!_workspace.HasReportEditHistory) return;
            if (MessageBox.Show(this, "편집 내용을 초기화하고 처음 생성된 보고서로 되돌릴까요?",
                "편집 초기화", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                await _workspace.ResetReportEditsAsync();
        });

    private async void ExportReport(object sender, RoutedEventArgs e) =>
        await _workspace.RunAsync(async token =>
        {
            if (_workspace.Lecture is null || string.IsNullOrWhiteSpace(_workspace.Markdown))
            {
                _workspace.Status = "먼저 보고서를 작성하세요.";
                return;
            }

            var format = Enum.Parse<LectureNotes.Core.Export.DocumentFormat>((string)((Button)sender).Tag);
            string? templatePath = null;
            if (format == LectureNotes.Core.Export.DocumentFormat.Docx)
            {
                var category = _workspace.ExportTemplateCategory;
                var library = _workspace.TemplateLibrary;
                if (library.HasCustomTemplates(category))
                {
                    var picker = new TemplatePickerDialog(library, category) { Owner = this };
                    if (picker.ShowDialog() != true || picker.SelectedTemplate is not { } selection) return;
                    if (picker.SetAsDefault) library.SetDefault(category, selection.Id);
                    templatePath = selection.StoredPath;
                }
            }

            var extension = format switch
            {
                LectureNotes.Core.Export.DocumentFormat.Docx => ".docx",
                LectureNotes.Core.Export.DocumentFormat.Html => ".html",
                _ => ".md"
            };
            var label = format == LectureNotes.Core.Export.DocumentFormat.Markdown ? "노션 템플릿" : format.ToString();
            var dialog = new SaveFileDialog
            {
                FileName = LectureArchiveStore.SanitizeTitle(_workspace.Title),
                DefaultExt = extension, Filter = $"{label} (*{extension})|*{extension}",
                InitialDirectory = _workspace.ResolveExportDirectory()
            };
            if (dialog.ShowDialog(this) != true) return;

            var markdown = await _workspace.ExportAsync(dialog.FileName, format, token, templatePath);
            _workspace.RememberExportDirectory(dialog.FileName);
            if (format == LectureNotes.Core.Export.DocumentFormat.Markdown)
                CopyMarkdown(markdown, saved: true);
        });

    private async void SaveAudio(object sender, RoutedEventArgs e) =>
        await _workspace.RunAsync(async token =>
        {
            if (_workspace.Lecture is not { AudioPath: { } source } || !File.Exists(source))
            {
                _workspace.Status = "저장된 오디오가 없습니다.";
                return;
            }

            var extension = Path.GetExtension(source);
            var dialog = new SaveFileDialog
            {
                Title = "녹음본 저장",
                FileName = LectureArchiveStore.SanitizeTitle(_workspace.Title) + extension,
                DefaultExt = extension,
                Filter = extension.Length == 0 ? "모든 파일|*.*" : $"녹음본 (*{extension})|*{extension}",
                InitialDirectory = _workspace.ResolveExportDirectory()
            };
            if (dialog.ShowDialog(this) == true)
            {
                await _workspace.SaveAudioAsync(dialog.FileName, token);
                _workspace.RememberExportDirectory(dialog.FileName);
            }
        });

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _allowClose) return;
        e.Cancel = true;
        if (_closing) return;
        if (_workspace.IsRecording)
        {
            if (MessageBox.Show(this,
                "세션 녹음 중입니다. 정말로 종료하시겠습니까?\n\n'예'를 누르면 현재까지의 녹음을 안전하게 저장한 뒤 종료합니다.",
                "녹음 종료 확인", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                != MessageBoxResult.Yes) return;
        }
        else if (_workspace.IsBusy &&
            MessageBox.Show(this, "보고서 생성 또는 전사 등의 작업이 진행 중입니다. 작업을 취소하고 종료할까요?",
                "작업 종료 확인", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                != MessageBoxResult.Yes) return;

        _closing = true;
        _startupUpdateCheck?.Cancel();
        IsEnabled = false;
        _timer.Stop();
        try
        {
            await _workspace.CloseAsync();
            // Avoid reentering Window.Close while the original Closing event is on the stack.
            await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
            _allowClose = true;
            Close();
        }
        catch (Exception error)
        {
            _workspace.SetError("종료 전에 변경 내용을 저장할 수 없습니다", error);
            IsEnabled = true;
            _closing = false;
            _workspace.ResumeAutosave();
            SyncAudioTimer();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _startupUpdateCheck?.Cancel();
        _timer.Stop();
        _workspace.Dispose();
        base.OnClosed(e);
    }
}
