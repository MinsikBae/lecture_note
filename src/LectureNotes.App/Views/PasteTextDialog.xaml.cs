using System.Windows;

namespace LectureNotes.App.Views;

public partial class PasteTextDialog : Window
{
    private readonly bool _rename;
    public string LectureTitle => TitleInput.Text.Trim();
    public string Transcript => Body.Text.Trim();

    public PasteTextDialog(string? existingTitle = null)
    {
        InitializeComponent();
        _rename = existingTitle is not null;
        TitleInput.Text = existingTitle ?? "붙여넣은 기록";
        if (_rename)
        {
            Title = Heading.Text = "기록 이름 변경";
            Body.Visibility = Visibility.Collapsed;
            Confirm.Content = "저장";
            Height = 232;
        }
        Loaded += (_, _) =>
        {
            if (_rename) { TitleInput.Focus(); TitleInput.SelectAll(); }
            else Body.Focus();
        };
    }

    private void Submit(object sender, RoutedEventArgs e)
    {
        if (LectureTitle.Length == 0 || (!_rename && Transcript.Length == 0))
        {
            MessageBox.Show(this, _rename ? "제목을 입력하세요." : "제목과 전사 텍스트를 입력하세요.", Title);
            return;
        }
        DialogResult = true;
    }
}
