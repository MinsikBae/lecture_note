using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using LectureNotes.App.Services;
using LectureNotes.App.ViewModels;
using LectureNotes.Core;
using LectureNotes.Core.Export;
using LectureNotes.Core.Services;
using Microsoft.Win32;

namespace LectureNotes.App.Views;

public partial class SettingsWindow : Window
{
    private readonly WorkspaceViewModel _workspace;
    private readonly DpapiCredentialStore _credentials = new();
    private CancellationTokenSource? _connectionTest;
    private CancellationTokenSource? _templateOperation;
    private CancellationTokenSource? _backupOperation;
    private CancellationTokenSource? _updateOperation;
    private ReleaseCheckResult? _availableRelease;
    private bool HasMaintenanceOperation => _backupOperation is not null || _updateOperation is not null;
    private string _initialSavedKey = "";
    private bool _savingSettings;
    private string Key => VisibleSecret.Visibility == Visibility.Visible ? VisibleSecret.Text : Secret.Password;

    public SettingsWindow(WorkspaceViewModel workspace)
    {
        _workspace = workspace;
        InitializeComponent();
        CurrentVersionBadge.Text = WindowsSelfUpdater.CurrentVersionTag;
        RefreshSettingsFields();
        TemplateCategory.SelectedIndex = 0;
        try
        {
            _initialSavedKey = _credentials.Load();
            Secret.Password = _initialSavedKey;
        }
        catch (Exception) { Feedback.Text = "저장된 키를 열 수 없습니다. 현재 Windows 계정에서 키를 다시 저장하세요."; }
    }

    private void RefreshSettingsFields()
    {
        var core = _workspace.CurrentSettings.Core;
        SilenceThreshold.Text = core.SilenceThreshold.ToString(CultureInfo.CurrentCulture);
        AutoPause.IsChecked = core.AutoPauseEnabled;
        StorageFolder.Text = core.StorageFolder ?? LectureArchiveStore.DefaultDocumentsFolder;
        ExportFolder.Text = core.ExportFolder ?? "";
        DefaultCompany.Text = core.DefaultCompany;
        DefaultAuthor.Text = core.DefaultAuthor;
        DefaultReviewer.Text = core.DefaultReviewer;
    }

    private bool CanStartMaintenance(TextBlock feedback)
    {
        if (_workspace.IsRecording || _workspace.IsBusy || !_workspace.CanConfigure)
        {
            feedback.Text = "녹음을 중지하거나 진행 중인 작업이 끝날 때까지 기다려 주세요.";
            return false;
        }

        return !HasMaintenanceOperation && !_savingSettings && _templateOperation is null;
    }

    private async void ExportBackup(object sender, RoutedEventArgs e)
    {
        if (!CanStartMaintenance(BackupFeedback)) return;
        var dialog = new SaveFileDialog
        {
            Title = "전체 데이터 ZIP 백업", Filter = "ZIP 파일|*.zip", DefaultExt = ".zip",
            FileName = $"LectureNotes-backup-{DateTime.Now:yyyyMMdd-HHmmss}.zip"
        };
        if (dialog.ShowDialog(this) != true || !CanStartMaintenance(BackupFeedback)) return;

        await RunMaintenanceAsync(BackupFeedback, backup: true, async token =>
        {
            BackupFeedback.Text = "전체 데이터를 백업하는 중…";
            var summary = await _workspace.ExportBackupAsync(dialog.FileName, WindowsSelfUpdater.CurrentVersionTag, token);
            return $"백업을 완료했습니다. 파일 {summary.FileCount:N0}개 · {summary.TotalBytes:N0}바이트";
        }, "백업을 만들 수 없습니다.");
    }

    private async void RestoreBackup(object sender, RoutedEventArgs e)
    {
        if (!CanStartMaintenance(BackupFeedback)) return;
        var dialog = new OpenFileDialog { Title = "백업에서 복원", Filter = "ZIP 파일|*.zip" };
        if (dialog.ShowDialog(this) != true) return;
        if (MessageBox.Show(this, "백업과 이름이 같은 파일은 백업 내용으로 덮어씁니다. 복원할까요?", Title,
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes ||
            !CanStartMaintenance(BackupFeedback)) return;

        await RunMaintenanceAsync(BackupFeedback, backup: true, async token =>
        {
            BackupFeedback.Text = "백업에서 복원하는 중…";
            var summary = await _workspace.RestoreBackupAsync(dialog.FileName, token);
            if (IsVisible)
            {
                RefreshSettingsFields();
                RefreshTemplates();
                TemplateFeedback.Text = "";
            }
            return $"복원을 완료했습니다. 파일 {summary.FileCount:N0}개 · {summary.TotalBytes:N0}바이트";
        }, "백업에서 복원할 수 없습니다.");
    }

    private async void CheckUpdate(object sender, RoutedEventArgs e)
    {
        if (!CanStartMaintenance(UpdateFeedback)) return;
        _availableRelease = null;
        InstallUpdateButton.Visibility = Visibility.Collapsed;
        await RunMaintenanceAsync(UpdateFeedback, backup: false, async token =>
        {
            UpdateFeedback.Text = "최신 버전을 확인하는 중…";
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            var release = await AppUpdater.CheckLatestAsync(http, WindowsSelfUpdater.CurrentVersionTag,
                RuntimeInformation.OSArchitecture, token);
            token.ThrowIfCancellationRequested();
            if (!release.IsUpdateAvailable) return "최신 버전을 사용 중입니다.";
            if (release.DownloadUrl is null)
                return $"{release.LatestTag} 버전이 출시됐지만 이 Windows에 설치할 파일을 찾을 수 없습니다.";

            _availableRelease = release;
            InstallUpdateButton.Visibility = Visibility.Visible;
            return $"{release.LatestTag} 버전을 설치할 수 있습니다.";
        }, "업데이트를 확인할 수 없습니다.");
    }

    private async void InstallUpdate(object sender, RoutedEventArgs e)
    {
        if (!CanStartMaintenance(UpdateFeedback) || _availableRelease is not { } release) return;
        await RunMaintenanceAsync(UpdateFeedback, backup: false, async token =>
        {
            UpdateFeedback.Text = "업데이트를 다운로드하는 중…";
            var progress = new Progress<double>(value =>
            {
                if (!token.IsCancellationRequested && _updateOperation?.Token == token)
                    UpdateFeedback.Text = $"업데이트 다운로드 중 · {value:P0}";
            });
            var path = await WindowsSelfUpdater.DownloadUpdateAsync(release, progress, token);
            if (_workspace.IsRecording || !_workspace.CanConfigure)
                return "녹음을 중지하거나 진행 중인 작업이 끝날 때까지 기다려 주세요.";

            _workspace.SetSkippedUpdateVersion(null);
            await _workspace.SaveAsync();
            token.ThrowIfCancellationRequested();
            WindowsSelfUpdater.LaunchReplacementAndExit(path);
            return "새 버전으로 다시 시작합니다.";
        }, "업데이트를 설치할 수 없습니다.");
    }

    private async Task RunMaintenanceAsync(TextBlock feedback, bool backup, Func<CancellationToken, Task<string>> operation,
        string failure)
    {
        using var cancellation = new CancellationTokenSource();
        if (backup) _backupOperation = cancellation;
        else _updateOperation = cancellation;
        UpdateTemplateButtons();
        try
        {
            var message = await operation(cancellation.Token);
            if (!cancellation.IsCancellationRequested) feedback.Text = message;
        }
        catch (Exception error)
        {
            if (!cancellation.IsCancellationRequested) feedback.Text = $"{failure} {error.Message}";
        }
        finally
        {
            if (backup) _backupOperation = null;
            else _updateOperation = null;
            UpdateTemplateButtons();
        }
    }

    private void Reveal(object sender, RoutedEventArgs e)
    {
        if (VisibleSecret.Visibility == Visibility.Visible)
        {
            Secret.Password = VisibleSecret.Text;
            VisibleSecret.Clear();
            VisibleSecret.Visibility = Visibility.Collapsed;
            Secret.Visibility = Visibility.Visible;
            RevealButton.Content = "표시";
        }
        else
        {
            VisibleSecret.Text = Secret.Password;
            Secret.Clear();
            Secret.Visibility = Visibility.Collapsed;
            VisibleSecret.Visibility = Visibility.Visible;
            RevealButton.Content = "숨기기";
        }
    }

    private void SaveCredential(object sender, RoutedEventArgs e)
    {
        if (_savingSettings) return;
        try
        {
            _credentials.Save(Key);
            _initialSavedKey = Key.Trim();
            Feedback.Text = "현재 Windows 계정에 API 키를 암호화해 저장했습니다.";
        }
        catch (ArgumentException) { Feedback.Text = "OpenAI API 키를 입력하세요."; }
        catch (Exception) { Feedback.Text = "API 키를 암호화해 저장할 수 없습니다."; }
    }

    private async void TestConnection(object sender, RoutedEventArgs e)
    {
        if (_savingSettings || _connectionTest is not null) return;
        if (string.IsNullOrWhiteSpace(Key))
        {
            Feedback.Text = "OpenAI API 키를 입력하세요.";
            return;
        }

        using var http = OpenAIClient.CreateHttpClient();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _connectionTest = cancellation;
        TestButton.IsEnabled = false;
        Feedback.Text = "OpenAI 연결 확인 중";
        try
        {
            await new OpenAIClient(http, Key).CheckConnectionAsync(cancellation.Token);
            if (_connectionTest == cancellation && IsVisible)
                Feedback.Text = "OpenAI 연결과 모델 접근 권한을 확인했습니다.";
        }
        catch (Exception)
        {
            if (_connectionTest == cancellation && IsVisible)
                Feedback.Text = "연결 테스트에 실패했습니다. API 키, 사용 권한, 인터넷 연결을 확인하세요.";
        }
        finally
        {
            if (_connectionTest == cancellation)
            {
                _connectionTest = null;
                TestButton.IsEnabled = !_savingSettings;
            }
        }
    }

    private void DeleteCredential(object sender, RoutedEventArgs e)
    {
        if (_savingSettings) return;
        if (MessageBox.Show(this, "이 Windows 계정에 저장된 API 키를 삭제할까요?", Title,
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            _credentials.Delete();
            _initialSavedKey = "";
            Secret.Clear();
            VisibleSecret.Clear();
            Feedback.Text = "저장된 API 키를 삭제했습니다.";
        }
        catch (Exception) { Feedback.Text = "저장된 API 키를 삭제할 수 없습니다."; }
    }

    private void PickFolder(object sender, RoutedEventArgs e) =>
        PickDirectory(StorageFolder, "기록 저장 폴더 선택");

    private void ResetStorageFolder(object sender, RoutedEventArgs e) =>
        StorageFolder.Text = LectureArchiveStore.DefaultDocumentsFolder;

    private void PickExportFolder(object sender, RoutedEventArgs e) =>
        PickDirectory(ExportFolder, "내보내기 기본 폴더 선택");

    private void ResetExportFolder(object sender, RoutedEventArgs e) => ExportFolder.Text = "";

    private void PickDirectory(TextBox field, string title)
    {
        var dialog = new OpenFolderDialog { Title = title };
        if (Directory.Exists(field.Text)) dialog.InitialDirectory = field.Text;
        if (dialog.ShowDialog(this) == true) field.Text = dialog.FolderName;
    }

    private DocxTemplateCategory Category => (DocxTemplateCategory)((ComboBoxItem)TemplateCategory.SelectedItem).Tag;
    private TemplateListEntry? SelectedTemplate => Templates.SelectedItem as TemplateListEntry;

    private void ChangeTemplateCategory(object sender, SelectionChangedEventArgs e)
    {
        if (Templates is null || TemplateCategory.SelectedItem is null) return;
        TemplateFeedback.Text = "";
        try { RefreshTemplates(); }
        catch (Exception) { TemplateFeedback.Text = "템플릿 목록을 불러올 수 없습니다."; }
    }

    private void SelectTemplate(object sender, SelectionChangedEventArgs e) => UpdateTemplateButtons();

    private void RefreshTemplates(string? selectedId = null)
    {
        var rows = TemplateListEntry.Load(_workspace.TemplateLibrary, Category);
        Templates.ItemsSource = rows;
        Templates.SelectedItem = rows.FirstOrDefault(row => row.Item.Id == selectedId) ?? rows.Single(row => row.IsDefault);
        Templates.ScrollIntoView(Templates.SelectedItem);
        UpdateTemplateButtons();
    }

    private void UpdateTemplateButtons()
    {
        if (AddTemplateButton is null) return;
        var ready = !_savingSettings && _templateOperation is null && !HasMaintenanceOperation;
        ExportBackupButton.IsEnabled = RestoreBackupButton.IsEnabled =
            CheckUpdateButton.IsEnabled = InstallUpdateButton.IsEnabled = ready;
        var selected = SelectedTemplate;
        var custom = selected?.Item.IsBuiltIn == false;
        TestButton.IsEnabled = !_savingSettings && _connectionTest is null;
        AddTemplateButton.IsEnabled = TemplateCategory.IsEnabled = Templates.IsEnabled = SaveSettingsButton.IsEnabled = ready;
        DefaultTemplateButton.IsEnabled = ready && selected?.IsDefault == false;
        AnalyzeTemplateButton.IsEnabled = RemoveTemplateButton.IsEnabled = ready && custom;
    }

    private async void PickTemplate(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "DOCX 템플릿 추가", Filter = "Word 문서|*.docx" };
        if (dialog.ShowDialog(this) != true) return;
        var key = Key;
        await RunTemplateOperationAsync(async token =>
        {
            var item = await _workspace.TemplateLibrary.AddAsync(Category, dialog.FileName, ct: token);
            token.ThrowIfCancellationRequested();
            RefreshTemplates(item.Id);
            return string.IsNullOrWhiteSpace(key) ? $"'{item.Name}' 템플릿을 추가했습니다." :
                await AnalyzeTemplateAsync(item, key, refresh: false, token: token);
        }, "템플릿을 추가할 수 없습니다.");
    }

    private void SetDefaultTemplate(object sender, RoutedEventArgs e)
    {
        if (SelectedTemplate?.Item is not { } item) return;
        try
        {
            _workspace.TemplateLibrary.SetDefault(Category, item.Id);
            RefreshTemplates(item.Id);
            TemplateFeedback.Text = item.IsBuiltIn ? "기본 템플릿을 기본값으로 설정했습니다." :
                $"'{item.Name}' 템플릿을 기본값으로 설정했습니다.";
        }
        catch (Exception) { TemplateFeedback.Text = "기본 템플릿을 설정할 수 없습니다."; }
    }

    private void RemoveTemplate(object sender, RoutedEventArgs e)
    {
        if (SelectedTemplate?.Item is not { IsBuiltIn: false } item ||
            MessageBox.Show(this, $"'{item.Name}' 템플릿을 삭제할까요?", Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            _workspace.TemplateLibrary.Remove(Category, item.Id);
            RefreshTemplates();
            TemplateFeedback.Text = $"'{item.Name}' 템플릿을 삭제했습니다.";
        }
        catch (Exception) { TemplateFeedback.Text = "템플릿을 삭제할 수 없습니다."; }
    }

    private async void AnalyzeTemplate(object sender, RoutedEventArgs e)
    {
        if (SelectedTemplate?.Item is not { IsBuiltIn: false } item) return;
        var key = Key;
        if (string.IsNullOrWhiteSpace(key))
        {
            TemplateFeedback.Text = "AI 분석을 하려면 OpenAI API 키를 입력하세요.";
            return;
        }
        await RunTemplateOperationAsync(token => AnalyzeTemplateAsync(item, key, refresh: true, token: token),
            "템플릿을 분석할 수 없습니다.");
    }

    private async Task<string> AnalyzeTemplateAsync(DocxTemplateItem item, string key, bool refresh, CancellationToken token)
    {
        TemplateFeedback.Text = "템플릿 분석 중…";
        try
        {
            var (hash, cells) = await Task.Run(() => DocxTemplateMap.Extract(item.StoredPath!), token);
            using var http = OpenAIClient.CreateHttpClient();
            var client = new OpenAIClient(http, key);
            var mapping = await new DocxTemplateMapStore().GetOrAnalyzeAsync(hash,
                cancellationToken => client.AnalyzeDocxTemplateAsync(cells, cancellationToken), token, refresh);

            var mappedCount = mapping.Cells.Count;
            return refresh ? $"'{item.Name}' 템플릿의 값 셀 {mappedCount}개를 매핑했습니다." :
                $"'{item.Name}' 템플릿을 추가하고 값 셀 {mappedCount}개를 자동 매핑했습니다.";
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return refresh ? "템플릿 분석에 실패했습니다. 저장된 매핑과 항목 이름을 내보내기에 사용합니다." :
                $"'{item.Name}' 템플릿을 추가했습니다. AI 분석에 실패해 내보낼 때 항목 이름으로 입력 위치를 찾습니다.";
        }
    }

    private async Task RunTemplateOperationAsync(Func<CancellationToken, Task<string>> operation, string failure)
    {
        using var cancellation = new CancellationTokenSource();
        _templateOperation = cancellation;
        UpdateTemplateButtons();
        try
        {
            var feedback = await operation(cancellation.Token);
            if (!cancellation.IsCancellationRequested) TemplateFeedback.Text = feedback;
        }
        catch (Exception)
        {
            if (!cancellation.IsCancellationRequested) TemplateFeedback.Text = failure;
        }
        finally
        {
            _templateOperation = null;
            UpdateTemplateButtons();
        }
    }

    private async void SaveSettings(object sender, RoutedEventArgs e)
    {
        if (_savingSettings || _templateOperation is not null || HasMaintenanceOperation) return;

        try
        {
            var threshold = ReadThreshold();
            var current = _workspace.CurrentSettings;
            var storage = BlankToNull(StorageFolder.Text);
            if (storage is not null)
            {
                var fullPath = Path.GetFullPath(storage);
                var defaultPath = LectureArchiveStore.DefaultDocumentsFolder;
                storage = string.Equals(
                    fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    defaultPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase)
                    ? null
                    : Directory.CreateDirectory(fullPath).FullName;
            }

            var export = BlankToNull(ExportFolder.Text);
            if (export is not null) export = Directory.CreateDirectory(Path.GetFullPath(export)).FullName;

            var core = current.Core with
            {
                StorageFolder = storage,
                ExportFolder = export,
                DefaultCompany = DefaultCompany.Text.Trim(),
                DefaultAuthor = DefaultAuthor.Text.Trim(),
                DefaultReviewer = DefaultReviewer.Text.Trim(),
                AutoPauseMinutes = AppSettings.DefaultAutoPauseMinutes,
                SilenceThreshold = threshold,
                AutoPauseEnabled = AutoPause.IsChecked == true
            };

            var keyVerified = false;
            var trimmedKey = Key.Trim();
            if (!string.IsNullOrWhiteSpace(trimmedKey) && !string.Equals(trimmedKey, _initialSavedKey, StringComparison.Ordinal))
            {
                _savingSettings = true;
                UpdateTemplateButtons();
                Feedback.Text = "API 키 저장 중…";
                try { _credentials.Save(trimmedKey); }
                catch (Exception)
                {
                    Feedback.Text = "API 키를 암호화해 저장할 수 없습니다.";
                    return;
                }
                _initialSavedKey = trimmedKey;

                Feedback.Text = "API 키 연결 확인 중…";
                _connectionTest?.Cancel();
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                _connectionTest = cancellation;
                try
                {
                    using var http = OpenAIClient.CreateHttpClient();
                    await new OpenAIClient(http, trimmedKey).CheckConnectionAsync(cancellation.Token);
                    if (!IsVisible) return;
                    Feedback.Text = "API 키 저장 및 연결 확인 완료";
                    keyVerified = true;
                }
                catch (OperationCanceledException) when (!IsVisible) { return; }
                catch (Exception)
                {
                    Feedback.Text = "API 키는 저장됐지만 연결 테스트에 실패했습니다. 키와 인터넷 연결을 확인하세요.";
                    return;
                }
                finally { _connectionTest = null; }
            }

            _workspace.ApplySettings(current with { Core = core });
            _workspace.Status = keyVerified ? "API 키 확인 및 설정 저장을 완료했습니다." : "설정을 저장했습니다.";
            if (IsVisible) DialogResult = true;
        }
        catch (Exception error) { Feedback.Text = $"설정을 저장할 수 없습니다. {error.Message}"; }
        finally
        {
            _savingSettings = false;
            UpdateTemplateButtons();
        }
    }

    private static string? BlankToNull(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    private double ReadThreshold() =>
        double.TryParse(SilenceThreshold.Text, out var value) && value >= 0 && value <= 1
            ? value : throw new ArgumentException("무음 임계값은 0~1 사이여야 합니다.");
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;
        _connectionTest?.Cancel();
        _templateOperation?.Cancel();
        _updateOperation?.Cancel();
        _backupOperation?.Cancel();
        Secret.Clear();
        VisibleSecret.Clear();
    }
}
