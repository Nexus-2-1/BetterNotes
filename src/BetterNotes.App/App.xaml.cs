using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using BetterNotes.App.Dialogs;
using BetterNotes.App.Services;

namespace BetterNotes.App;

public partial class App : Application
{
    private const string PipeName = "BetterNotes.OpenNotesPipe.v1";
    private const string ActivateCommand = "__BETTERNOTES_ACTIVATE__";
    internal const string ExternalSyncCommandPrefix = "__BETTERNOTES_SYNC__:";

    private static readonly List<string> PendingStartupFiles = [];
    private static readonly object EmergencyFlushLock = new();
    private static Action? _emergencyFlushAction;
    private static CancellationTokenSource? _pipeCts;
    private static SplashScreen? _startupSplash;
    private static bool _splashClosed;

    public static event Action<string>? ExternalNotesFileReceived;
    public static event Action? ActivateWindowRequested;
    public static event Action<string>? ExternalSyncRequested;

    internal static void RegisterEmergencyFlush(Action flushAction)
    {
        lock (EmergencyFlushLock)
        {
            _emergencyFlushAction = flushAction;
        }
    }

    internal static void RunEmergencyFlush()
    {
        Action? action;
        lock (EmergencyFlushLock)
        {
            action = _emergencyFlushAction;
        }
        try
        {
            action?.Invoke();
        }
        catch { }
    }

    static App()
    {
        // Enable Windows 10/11 native WM_POINTER stack so Pen, Touch, and Mouse are cleanly differentiated
        AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.EnablePointerSupport", true);

        // Automatically localize every dialog/window when loaded using the active UI language
        EventManager.RegisterClassHandler(
            typeof(Window),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is Window w && w is not BetterNotes.App.MainWindow)
                {
                    AppLocalization.TranslateVisualTree(w);
                }
            }));
    }

    internal static void AttachStartupSplash(SplashScreen? splash)
    {
        _startupSplash = splash;
        _splashClosed = splash == null;
    }

    internal static void CloseStartupSplash(int fadeDurationMs = 240)
    {
        if (_splashClosed) return;
        _splashClosed = true;
        var splash = _startupSplash;
        _startupSplash = null;
        if (splash != null)
        {
            try
            {
                splash.Close(TimeSpan.FromMilliseconds(Math.Max(0, fadeDurationMs)));
            }
            catch { }
        }
    }

    public static List<string> ConsumeStartupNotesFiles()
    {
        lock (PendingStartupFiles)
        {
            var copy = PendingStartupFiles.ToList();
            PendingStartupFiles.Clear();
            return copy;
        }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        var fileArgs = e.Args
            .Select(a => a.Trim().Trim('"'))
            .Where(a => !string.IsNullOrWhiteSpace(a) && File.Exists(a))
            .ToList();

        if (fileArgs.Count > 0)
        {
            lock (PendingStartupFiles)
            {
                PendingStartupFiles.AddRange(fileArgs);
            }
        }

        StartPipeServer();
        base.OnStartup(e);

        StartupSplashWindow? liveSplash = null;
        try
        {
            liveSplash = new StartupSplashWindow();
            liveSplash.Show();
            liveSplash.SetProgress(0.12, "Starting workspace...", creepCeiling: 0.30);

            // Hand off seamlessly from the static Win32 PNG splash to our live progress splash window
            CloseStartupSplash(0);

            // Yield briefly so WPF paints the live splash immediately before constructing MainWindow
            await Dispatcher.Yield(DispatcherPriority.Render);

            liveSplash.SetProgress(0.24, "Preparing workspace...", creepCeiling: 0.42);
            var mainWindow = new MainWindow();
            MainWindow = mainWindow;

            await mainWindow.InitializeForStartupAsync((fraction, status) =>
            {
                // Map notebook loading [0..1] into splash progress [0.28..0.96]
                double mapped = 0.28 + Math.Clamp(fraction, 0.0, 1.0) * 0.68;
                liveSplash.SetProgress(mapped, status, creepCeiling: Math.Min(0.95, mapped + 0.14));
            });

            liveSplash.SetProgress(1.0, "Ready");

            ShutdownMode = ShutdownMode.OnMainWindowClose;
            mainWindow.Show();
            mainWindow.Activate();

            liveSplash.Close();
            liveSplash = null;
        }
        catch
        {
            CloseStartupSplash(0);
            try { liveSplash?.Close(); } catch { }
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            throw;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        RunEmergencyFlush();
        CloseStartupSplash(0);
        if (_pipeCts != null)
        {
            try { _pipeCts.Cancel(); } catch { }
            _pipeCts.Dispose();
            _pipeCts = null;
        }
        base.OnExit(e);
    }

    internal static bool TryActivateOrForwardToRunningInstance(IReadOnlyList<string> filePaths)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.None);
            client.Connect(timeout: 500);
            using var writer = new StreamWriter(client, Encoding.UTF8, leaveOpen: false);
            writer.WriteLine(ActivateCommand);
            foreach (var path in filePaths)
            {
                writer.WriteLine(path);
            }
            writer.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static void NotifyRunningInstanceExternalChange(string? pageId = null)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.None);
            client.Connect(timeout: 250);
            using var writer = new StreamWriter(client, Encoding.UTF8, leaveOpen: false);
            writer.WriteLine(ExternalSyncCommandPrefix + (pageId ?? string.Empty));
            writer.Flush();
        }
        catch
        {
            // Running GUI instance not open — ignore cleanly
        }
    }

    private void StartPipeServer()
    {
        _pipeCts = new CancellationTokenSource();
        var ct = _pipeCts.Token;

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        PipeName,
                        PipeDirection.In,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                    {
                        string trimmed = line.Trim();
                        if (string.IsNullOrEmpty(trimmed)) continue;

                        if (string.Equals(trimmed, ActivateCommand, StringComparison.Ordinal))
                        {
                            _ = Dispatcher.BeginInvoke(() => ActivateWindowRequested?.Invoke());
                            continue;
                        }

                        if (trimmed.StartsWith(ExternalSyncCommandPrefix, StringComparison.Ordinal))
                        {
                            string pageId = trimmed[ExternalSyncCommandPrefix.Length..].Trim();
                            _ = Dispatcher.BeginInvoke(() => ExternalSyncRequested?.Invoke(pageId));
                            continue;
                        }

                        string path = trimmed.Trim('"');
                        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                        {
                            _ = Dispatcher.BeginInvoke(() => ExternalNotesFileReceived?.Invoke(path));
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    try { await Task.Delay(250, ct).ConfigureAwait(false); } catch { break; }
                }
            }
        }, ct);
    }
}
