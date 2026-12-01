using System.Windows;
using System.Windows.Threading;

namespace GeoCam;

public partial class App : Application
{
    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.Message, "GeoCam error", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
