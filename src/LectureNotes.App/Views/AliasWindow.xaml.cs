using System.Windows;
using System.Windows.Controls;
using LectureNotes.App.ViewModels;
using LectureNotes.Core;
using Microsoft.Win32;

namespace LectureNotes.App.Views;

public partial class AliasWindow : Window
{
    private readonly WorkspaceViewModel _workspace;

    public AliasWindow(WorkspaceViewModel workspace)
    {
        _workspace = workspace;
        InitializeComponent();
        ApplyButton.IsEnabled = workspace.Lecture is not null;
        Refresh();
    }

    private void Refresh()
    {
        Rules.ItemsSource = _workspace.Aliases.Entries;
        Feedback.Text = _workspace.Aliases.Entries.Count == 0 ? "등록된 치환 규칙이 없습니다." : $"치환 규칙 {_workspace.Aliases.Entries.Count}개";
    }

    private async Task ChangeAsync(Func<Task> action)
    {
        Panel.IsEnabled = false;
        try { await action(); }
        catch (Exception error)
        {
            Refresh();
            Feedback.Text = $"치환 사전을 변경할 수 없습니다. {error.Message}";
            return;
        }
        finally { Panel.IsEnabled = true; }
        Refresh();
    }

    private async void Add(object sender, RoutedEventArgs e) => await ChangeAsync(async () =>
    {
        await _workspace.AddAliasAsync(BeforeInput.Text, AfterInput.Text);
        BeforeInput.Clear();
        AfterInput.Clear();
        BeforeInput.Focus();
    });

    private async void Toggle(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: AliasEntry entry } toggle)
            await ChangeAsync(() => _workspace.Aliases.UpsertAsync(entry with { Enabled = toggle.IsChecked == true }));
    }

    private async void Delete(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AliasEntry entry })
            await ChangeAsync(() => _workspace.Aliases.DeleteAsync(entry.Id));
    }

    private async void Apply(object sender, RoutedEventArgs e)
    {
        await ChangeAsync(() => _workspace.RunAsync(async _ =>
        {
            _workspace.ApplyAliases();
            await _workspace.SaveAsync();
        }));
        Feedback.Text = _workspace.Status;
    }

    private async void Export(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { FileName = "aliases.json", Filter = "JSON 파일|*.json" };
        if (dialog.ShowDialog(this) == true)
            await ChangeAsync(() => File.WriteAllTextAsync(dialog.FileName, _workspace.Aliases.ExportJson()));
    }

    private async void Import(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "JSON 파일|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        if (_workspace.Aliases.Entries.Count > 0 && MessageBox.Show(this,
                "현재 사전을 선택한 JSON 파일로 교체할까요?", Title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await ChangeAsync(async () => await _workspace.Aliases.ImportJsonAsync(await File.ReadAllTextAsync(dialog.FileName)));
    }
}
