using System.Windows;
using LectureNotes.Core.Export;

namespace LectureNotes.App.Views;

internal sealed record TemplateListEntry(DocxTemplateItem Item, bool IsDefault)
{
    public static TemplateListEntry[] Load(DocxTemplateLibraryStore library, DocxTemplateCategory category)
    {
        var items = library.List(category);
        var defaultId = library.GetDefaultId(category);
        if (!items.Any(item => item.Id == defaultId)) defaultId = items[0].Id;
        return items.Select(item => new TemplateListEntry(item, item.Id == defaultId)).ToArray();
    }
}

public partial class TemplatePickerDialog : Window
{
    public DocxTemplateItem? SelectedTemplate => (Templates.SelectedItem as TemplateListEntry)?.Item;
    public bool SetAsDefault => UseAsDefault.IsChecked == true;

    public TemplatePickerDialog(DocxTemplateLibraryStore library, DocxTemplateCategory category)
    {
        InitializeComponent();
        var label = category switch
        {
            DocxTemplateCategory.Partnering => "파트너링",
            DocxTemplateCategory.Seminar => "세미나",
            _ => "회의록"
        };
        Title = Header.Text = $"DOCX 템플릿 선택 ({label})";
        var rows = TemplateListEntry.Load(library, category);
        Templates.ItemsSource = rows;
        Templates.SelectedItem = rows.Single(row => row.IsDefault);
        Templates.ScrollIntoView(Templates.SelectedItem);
    }

    private void Confirm(object sender, RoutedEventArgs e)
    {
        if (SelectedTemplate is not null) DialogResult = true;
    }
}
