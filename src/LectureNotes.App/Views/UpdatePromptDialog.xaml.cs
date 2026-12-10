using System.Windows;
using LectureNotes.Core.Services;

namespace LectureNotes.App.Views;

public enum UpdatePromptChoice
{
    Later,
    SkipVersion,
    UpdateNow
}

public partial class UpdatePromptDialog : Window
{
    public UpdatePromptChoice Choice { get; private set; } = UpdatePromptChoice.Later;

    public UpdatePromptDialog(ReleaseCheckResult release)
    {
        InitializeComponent();
        HeadingText.Text = $"{release.LatestTag} 업데이트가 나왔습니다.";
        if (!string.IsNullOrWhiteSpace(release.ReleaseSummary))
        {
            SummaryText.Text = release.ReleaseSummary;
            SummaryText.Visibility = Visibility.Visible;
        }
    }

    private void SkipVersion(object sender, RoutedEventArgs e)
    {
        Choice = UpdatePromptChoice.SkipVersion;
        DialogResult = true;
    }

    private void ChooseLater(object sender, RoutedEventArgs e)
    {
        Choice = UpdatePromptChoice.Later;
        DialogResult = false;
    }

    private void UpdateNow(object sender, RoutedEventArgs e)
    {
        Choice = UpdatePromptChoice.UpdateNow;
        DialogResult = true;
    }
}
