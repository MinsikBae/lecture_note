using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using LectureNotes.App.Services;
using LectureNotes.App.ViewModels;
using LectureNotes.Core;
using LectureNotes.Core.Services;
using Microsoft.Win32;

namespace LectureNotes.App.Views;

public partial class SettingsWindow : Window
{
    private readonly WorkspaceViewModel _workspace;
    private readonly DpapiCredentialStore _credentials = new();
    private CancellationTokenSource? _connectionTest;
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
        MeetingTemplate.Text = settings.MeetingTemplate ?? "";
        PartneringTemplate.Text = settings.PartneringTemplate ?? "";
        SeminarTemplate.Text = settings.SeminarTemplate ?? "";
        try { Secret.Password = _credentials.Load(); }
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
        try
        {
            _credentials.Save(Key);
            Feedback.Text = "현재 Windows 계정에 API 키를 암호화해 저장했습니다.";
        }
        catch (ArgumentException) { Feedback.Text = "OpenAI API 키를 입력하세요."; }
        catch (Exception) { Feedback.Text = "API 키를 암호화해 저장할 수 없습니다."; }
    }

    private async void TestConnection(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(Key))
        {
            Feedback.Text = "OpenAI API 키를 입력하세요.";
            return;
        }

        TestButton.IsEnabled = false;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _connectionTest = cancellation;
        using var http = OpenAIClient.CreateHttpClient();
        Feedback.Text = "OpenAI 연결 확인 중";
        try
        {
            await new OpenAIClient(http, Key).CheckConnectionAsync(cancellation.Token);
            Feedback.Text = "OpenAI 연결과 모델 접근 권한을 확인했습니다.";
        }
        catch (Exception) { Feedback.Text = "연결 테스트에 실패했습니다. API 키, 사용 권한, 인터넷 연결을 확인하세요."; }
        finally
        {
            _connectionTest = null;
            TestButton.IsEnabled = true;
        }
    }

    private void DeleteCredential(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "이 Windows 계정에 저장된 API 키를 삭제할까요?", Title,
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            _credentials.Delete();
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

    private void PickTemplate(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Word 문서|*.docx" };
        if (dialog.ShowDialog(this) == true && FindName((string)((Button)sender).Tag) is TextBox box)
            box.Text = dialog.FileName;
    }

    private void SaveSettings(object sender, RoutedEventArgs e)
    {
        try
        {
            var current = _workspace.CurrentSettings;
            var storage = BlankToNull(StorageFolder.Text);
            if (storage is not null) storage = Directory.CreateDirectory(Path.GetFullPath(storage)).FullName;

            var core = current.Core with
            {
                StorageFolder = storage,
                AutoPauseMinutes = AppSettings.DefaultAutoPauseMinutes,
                SilenceThreshold = ReadThreshold(),
                AutoPauseEnabled = AutoPause.IsChecked == true
            };
            _workspace.ApplySettings(current with
            {
                Core = core, MeetingTemplate = TemplatePath(MeetingTemplate), PartneringTemplate = TemplatePath(PartneringTemplate),
                SeminarTemplate = TemplatePath(SeminarTemplate)
            });
            _workspace.Status = "설정을 저장했습니다.";
            DialogResult = true;
        }
        catch (Exception error) { Feedback.Text = $"설정을 저장할 수 없습니다. {error.Message}"; }
    }

    private static string? BlankToNull(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    private double ReadThreshold() =>
        double.TryParse(SilenceThreshold.Text, out var value) && value >= 0 && value <= 1
            ? value : throw new ArgumentException("무음 임계값은 0~1 사이여야 합니다.");
    private static string? TemplatePath(TextBox input)
    {
        if (BlankToNull(input.Text) is not { } path) return null;
        if (!File.Exists(path) || !Path.GetExtension(path).Equals(".docx", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("존재하는 .docx 템플릿을 선택하세요.");
        return Path.GetFullPath(path);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;
        _connectionTest?.Cancel();
        Secret.Clear();
        VisibleSecret.Clear();
    }
}
