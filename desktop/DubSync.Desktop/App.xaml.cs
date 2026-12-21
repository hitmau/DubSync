using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace DubSync.Desktop;

public partial class App : Application
{
    private static readonly object CrashLogLock = new();
    private int _errorDialogOpen;

    public App()
    {
        // Some Windows graphics drivers leave WPF windows white while the UIA
        // tree remains populated. The desktop shell is lightweight; prefer a
        // reliably visible software-composed UI over a blank D3D surface.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        // Many UI handlers are `async void`. Without these hooks a single
        // unexpected exception (API offline, malformed JSON, disposed window)
        // closes the whole app without any trace.
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    public static string CrashLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "DubSync", "Desktop", "desktop-errors.log");

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteCrashLog("ui", e.Exception);
        e.Handled = true;
        // Avoid stacking dialogs when a timer keeps failing.
        if (Interlocked.Exchange(ref _errorDialogOpen, 1) == 1) return;
        try
        {
            MessageBox.Show(
                $"Ocorreu um erro inesperado, mas o DubSync continua aberto.\n\n{e.Exception.Message}\n\nDetalhes: {CrashLogPath}",
                "DubSync", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            Interlocked.Exchange(ref _errorDialogOpen, 0);
        }
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
            WriteCrashLog(e.IsTerminating ? "fatal" : "domain", exception);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteCrashLog("task", e.Exception);
        e.SetObserved();
    }

    internal static void WriteCrashLog(string source, Exception exception)
    {
        try
        {
            lock (CrashLogLock)
            {
                var path = CrashLogPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // Keep the log bounded: rotate once it passes 1 MiB.
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 1024 * 1024)
                    File.Move(path, path + ".old", overwrite: true);
                File.AppendAllText(path,
                    $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] [{source}] {exception}{Environment.NewLine}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never raise a second failure.
        }
    }
}
