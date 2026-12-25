using System.IO;
using System.Windows;

namespace BetterNotes.App;

public static class Program
{
    public static string CrashLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BetterNotes",
        "crash.log");

    [STAThread]
    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            App.RunEmergencyFlush();
            if (e.ExceptionObject is Exception ex)
            {
                LogCrash("AppDomain.UnhandledException", ex);
            }
        };

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            App.RunEmergencyFlush();
        };

        // Enable Windows 10/11 native WM_POINTER stack before WPF initializes
        AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.EnablePointerSupport", true);

        // If user double-clicked a .notes file while BetterNotes is already open,
        // forward it silently to the running instance without flashing a splash screen.
        var fileArgs = args
            .Select(a => a.Trim().Trim('"'))
            .Where(a => !string.IsNullOrWhiteSpace(a) && File.Exists(a))
            .ToList();

        if (fileArgs.Count > 0 && App.TryForwardFilesToRunningInstance(fileArgs))
        {
            return 0;
        }

        // Show native Win32-backed WPF SplashScreen IMMEDIATELY — before App.xaml parsing,
        // SQLite startup, SkiaSharp init, or MainWindow construction.
        SplashScreen? splash = null;
        try
        {
            splash = new SplashScreen("Assets/SplashScreen.png");
            splash.Show(autoClose: false, topMost: true);
        }
        catch
        {
            splash = null;
        }

        App.AttachStartupSplash(splash);

        try
        {
            var app = new App();
            app.DispatcherUnhandledException += (_, e) =>
            {
                // Known WPF EnablePointerSupport race when a stylus/touch tap triggers a UI rebuild/visibility change:
                // swallow safely instead of crashing the app.
                if (e.Exception is NullReferenceException nre &&
                    (nre.StackTrace?.Contains("StylusPointer.PointerLogic", StringComparison.Ordinal) == true ||
                     nre.StackTrace?.Contains("HwndPointerInputProvider", StringComparison.Ordinal) == true))
                {
                    e.Handled = true;
                    return;
                }

                App.RunEmergencyFlush();
                LogCrash("DispatcherUnhandledException", e.Exception);
                App.CloseStartupSplash(0);
                ShowCrashDialog(e.Exception);
                e.Handled = true;
                app.Shutdown(1);
            };
            app.InitializeComponent();
            return app.Run();
        }
        catch (Exception ex)
        {
            App.RunEmergencyFlush();
            App.CloseStartupSplash(0);
            LogCrash("Main", ex);
            ShowCrashDialog(ex);
            return 1;
        }
    }

    private static void ShowCrashDialog(Exception ex)
    {
        try
        {
            var inner = ex.InnerException ?? ex;
            MessageBox.Show(
                $"BetterNotes encountered an unexpected error:\n\n{inner.GetType().Name}: {inner.Message}\n\nFull stack trace saved to:\n{CrashLogPath}",
                "BetterNotes Crash Report",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch { }
    }

    internal static void LogCrash(string source, Exception ex)
    {
        string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] ({source})\n{ex}\n\n";
        try
        {
            Console.Error.WriteLine(entry);
        }
        catch { }

        try
        {
            string? dir = Path.GetDirectoryName(CrashLogPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.AppendAllText(CrashLogPath, entry);
        }
        catch { }
    }
}
