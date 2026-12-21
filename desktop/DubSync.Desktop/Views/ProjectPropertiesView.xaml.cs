using System.Windows.Controls;
using System.Windows.Threading;

namespace DubSync.Desktop.Views;

public partial class ProjectPropertiesView : UserControl
{
    private readonly DispatcherTimer _progressTimer = new() { Interval = TimeSpan.FromSeconds(8) };

    public ProjectPropertiesView()
    {
        InitializeComponent();
        Loaded += View_Loaded;
        Unloaded += View_Unloaded;
        _progressTimer.Tick += ProgressTimer_Tick;
    }

    private async void View_Loaded(object sender, System.Windows.RoutedEventArgs e)
    {
        _progressTimer.Start();
        if (DataContext is MainWindow mainWindow)
            await mainWindow.RefreshSelectedProjectVideoProgressAsync();
    }

    private void View_Unloaded(object sender, System.Windows.RoutedEventArgs e) => _progressTimer.Stop();

    private async void ProgressTimer_Tick(object? sender, EventArgs e)
    {
        if (DataContext is MainWindow mainWindow)
            await mainWindow.RefreshSelectedProjectVideoProgressAsync();
    }
}
