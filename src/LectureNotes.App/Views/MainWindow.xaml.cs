using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LectureNotes.App.ViewModels;
using LectureNotes.Core.Export;
using Microsoft.Win32;

namespace LectureNotes.App.Views;

public partial class MainWindow : Window
{
    private readonly WorkspaceViewModel _workspace = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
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
        if (e.PropertyName == nameof(WorkspaceViewModel.NeedsAudioUpdates)) SyncAudioTimer();
        if (e.PropertyName is nameof(WorkspaceViewModel.Lecture) or nameof(WorkspaceViewModel.ReportType))
        {
            if (ReportViewMode.SelectedIndex == 2) PopulateStructured();
        }
        if (e.PropertyName == nameof(WorkspaceViewModel.Markdown) && ReportViewMode.SelectedIndex == 0)
            ReportPreview.Document = MarkdownPreview.Create(_workspace.Markdown);
        if (e.PropertyName == nameof(WorkspaceViewModel.IsPaused))
            RecordButton.Content = _workspace.IsPaused ? "● 녹음 재개" : "● 녹음";
    }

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
        if (ReportPreview is not null) ShowReportView();
    }

    private void ShowReportView()
    {
        var mode = ReportViewMode.SelectedIndex;
        ReportPreview.Visibility = mode == 0 ? Visibility.Visible : Visibility.Collapsed;
        MarkdownEditor.Visibility = mode == 1 ? Visibility.Visible : Visibility.Collapsed;
        StructuredPanel.Visibility = mode == 2 ? Visibility.Visible : Visibility.Collapsed;
        if (mode == 0) ReportPreview.Document = MarkdownPreview.Create(_workspace.Markdown);
        if (mode == 2) PopulateStructured();
    }

    private async void ExportReport(object sender, RoutedEventArgs e)
    {
        if (_workspace.Lecture is null || string.IsNullOrWhiteSpace(_workspace.Markdown))
        {
            _workspace.Status = "먼저 보고서를 작성하세요.";
            return;
        }

        var format = Enum.Parse<LectureNotes.Core.Export.DocumentFormat>((string)((Button)sender).Tag);
        var extension = format switch { LectureNotes.Core.Export.DocumentFormat.Docx => "docx", LectureNotes.Core.Export.DocumentFormat.Html => "html", _ => "md" };
        var dialog = new SaveFileDialog
        {
            FileName = LectureNotes.Core.Services.LectureArchiveStore.SanitizeTitle(_workspace.Title),
            DefaultExt = "." + extension, Filter = $"{format} (*.{extension})|*.{extension}",
            InitialDirectory = _workspace.Lecture.SessionFolderPath ?? ""
        };
        if (dialog.ShowDialog(this) == true) await _workspace.ExportAsync(dialog.FileName, format);
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_allowClose) return;
        e.Cancel = true;
        if (_closing) return;
        if ((_workspace.IsRecording || _workspace.IsBusy) &&
            MessageBox.Show(this, "녹음 또는 처리 작업이 진행 중입니다. 작업을 중지하고 변경 내용을 저장한 뒤 종료할까요?",
                "Lecture Notes 종료", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            != MessageBoxResult.Yes) return;

        _closing = true;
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
            MessageBox.Show(this, _workspace.Status, "저장 오류", MessageBoxButton.OK, MessageBoxImage.Error);
            IsEnabled = true;
            _closing = false;
            _workspace.ResumeAutosave();
            SyncAudioTimer();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        _workspace.Dispose();
        base.OnClosed(e);
    }
}
