using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using LectureNotes.Core.Services;

namespace LectureNotes.App.Views;

public partial class MainWindow
{
    private readonly List<AssistantTurn> _assistantHistory = [];
    private Guid? _assistantRecordId;
    private bool _assistantSending;

    private void ResetAssistantForRecord()
    {
        var id = _workspace.Lecture?.Id;
        if (_assistantRecordId == id) return;
        _assistantRecordId = id;
        ClearAssistantChat();
        if (id is null) AssistantDrawer.Visibility = Visibility.Collapsed;
    }

    private void ToggleAssistant(object sender, RoutedEventArgs e)
    {
        var transform = (TranslateTransform)AssistantDrawer.RenderTransform;
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        if (AssistantDrawer.Visibility == Visibility.Visible)
        {
            CloseAssistantDrawer();
            return;
        }

        AssistantDrawer.Visibility = Visibility.Visible;
        if (SystemParameters.ClientAreaAnimation)
        {
            transform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(
                AssistantDrawer.Width, 0, new Duration(TimeSpan.FromMilliseconds(150)))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
        }
        AssistantInput.Focus();
    }

    private void AssistantDrawerKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseAssistantDrawer();
    }

    private void CloseAssistantDrawer()
    {
        AssistantDrawer.Visibility = Visibility.Collapsed;
        AssistantButton.Focus();
    }

    private void ClearAssistant(object sender, RoutedEventArgs e) => ClearAssistantChat();

    private void ClearAssistantChat()
    {
        _assistantHistory.Clear();
        AssistantMessages.Children.Clear();
        AssistantInput.Clear();
        AssistantQuickActions.Visibility = Visibility.Visible;
        AssistantScroll.ScrollToTop();
    }

    private async void SendQuickAction(object sender, RoutedEventArgs e) =>
        await SendAssistantAsync((string)((Button)sender).Content);

    private async void SendAssistant(object sender, RoutedEventArgs e) =>
        await SendAssistantAsync(AssistantInput.Text);

    private async void AssistantInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        e.Handled = true;
        if (!e.IsRepeat) await SendAssistantAsync(AssistantInput.Text);
    }

    private async Task SendAssistantAsync(string input)
    {
        if (_assistantSending || !_workspace.CanUseAssistant || string.IsNullOrWhiteSpace(input)) return;
        var message = input.Trim();
        var recordId = _assistantRecordId;
        _assistantSending = true;
        AssistantInput.Clear();
        AssistantQuickActions.Visibility = Visibility.Collapsed;
        AssistantLoading.Visibility = Visibility.Visible;
        AddBubble(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, "AccentSurface");
        var history = _assistantHistory.ToArray();
        _assistantHistory.Add(new("user", message));
        StackPanel? reply = null;
        try
        {
            await _workspace.AskAssistantAsync(message, history, markdown =>
            {
                if (recordId != _assistantRecordId) return;
                _assistantHistory.Add(new("assistant", markdown));
                reply = new StackPanel();
                reply.Children.Add(new FlowDocumentScrollViewer
                {
                    Document = MarkdownPreview.Create(markdown, compact: true),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
                });
                AddBubble(reply, "Sidebar");
            }, confirmation =>
            {
                if (reply is null || recordId != _assistantRecordId) return;
                reply.Children.Add(new Border
                {
                    Style = (Style)FindResource("Pill"),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 6, 0, 0),
                    Child = new TextBlock { Text = $"✓ {confirmation}", TextWrapping = TextWrapping.Wrap, FontSize = 12 }
                });
                AssistantScroll.ScrollToEnd();
            });
            if (recordId == _assistantRecordId && _workspace.Status != "AI 답변을 표시했습니다.")
                AddBubble(new TextBlock { Text = _workspace.Status, TextWrapping = TextWrapping.Wrap }, "Sidebar");
        }
        finally
        {
            _assistantSending = false;
            AssistantLoading.Visibility = Visibility.Collapsed;
            if (AssistantDrawer.Visibility == Visibility.Visible && AssistantDrawer.IsKeyboardFocusWithin)
                AssistantInput.Focus();
        }
    }

    private void AddBubble(UIElement content, string background)
    {
        AssistantMessages.Children.Add(new Border
        {
            Background = (Brush)FindResource(background),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 8),
            Child = content
        });
        AssistantScroll.ScrollToEnd();
    }
}
