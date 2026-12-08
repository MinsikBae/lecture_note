using System.Windows;
using System.Windows.Threading;

namespace LectureNotes.App;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(
            $"앱 실행 중 오류가 발생했습니다.\n\n{e.Exception.GetBaseException().Message}",
            "Lecture Notes 오류",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
