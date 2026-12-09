using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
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
    private string _initialSavedKey = "";
    private bool _savingSettings;
    private string Key => VisibleSecret.Visibility == Visibility.Visible ? VisibleSecret.Text : Secret.Password;

    public SettingsWindow(WorkspaceViewModel workspace)
    {
        _workspace = workspace;
        InitializeComponent();
        var settings = workspace.CurrentSettings;
        var core = settings.Core;
        SilenceThreshold.Text = core.SilenceThreshold.ToString(CultureInfo.CurrentCulture);
        AutoPause.IsChecked = core.AutoPauseEnabled;
        StorageFolder.Text = core.StorageFolder ?? "";
        DefaultCompany.Text = core.DefaultCompany;
        DefaultAuthor.Text = core.DefaultAuthor;
        DefaultReviewer.Text = core.DefaultReviewer;
        TemplateCategory.SelectedIndex = 0;
        try
        {
            _initialSavedKey = _credentials.Load();
            Secret.Password = _initialSavedKey;
        }
        catch (Exception) { Feedback.Text = "저장된 키를 열 수 없습니다. 현재 Windows 계정에서 키를 다시 저장하세요."; }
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

    private void PickFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "기록 저장 폴더 선택" };
        if (Directory.Exists(StorageFolder.Text)) dialog.InitialDirectory = StorageFolder.Text;
        if (dialog.ShowDialog(this) == true) StorageFolder.Text = dialog.FolderName;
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
        var ready = !_savingSettings && _templateOperation is null;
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
            var mapping = await new DocxTemplateMapStore().GetOrAnalyzeAsync(hash, async cancellationToken =>
            {
                if (cells.Count == 0) return new Dictionary<string, CellTarget>();
                var targets = cells.Where(cell => cell.IsEmpty || cell.IsPlaceholder)
                    .Select(cell => new CellTarget(cell.TableIndex, cell.RowIndex, cell.ColIndex)).ToHashSet();
                var matches = await client.AnalyzeDocxTemplateAsync(
                    JsonSerializer.Serialize(cells, new JsonSerializerOptions(JsonSerializerDefaults.Web)), cancellationToken);
                return matches.Where(match => targets.Remove(match.Value)).ToDictionary(match => match.Key, match => match.Value);
            }, token, refresh);

            return refresh ? $"'{item.Name}' 템플릿의 {mapping.Cells.Count}개 항목을 매핑했습니다." :
                $"'{item.Name}' 템플릿을 추가하고 {mapping.Cells.Count}개 항목을 자동 매핑했습니다.";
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
        if (_savingSettings || _templateOperation is not null) return;

        try
        {
            var threshold = ReadThreshold();
            var current = _workspace.CurrentSettings;
            var storage = BlankToNull(StorageFolder.Text);
            if (storage is not null) storage = Directory.CreateDirectory(Path.GetFullPath(storage)).FullName;

            var core = current.Core with
            {
                StorageFolder = storage,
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
        Secret.Clear();
        VisibleSecret.Clear();
    }
}
