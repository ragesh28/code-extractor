using System.Windows;
using System.Windows.Threading;

namespace ExeWorkbench;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += OnUnhandledException;
    }

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(
            $"EXE Workbench hit an unexpected error:\n\n{e.Exception.Message}\n\n{e.Exception.GetType().Name}",
            "EXE Workbench Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
