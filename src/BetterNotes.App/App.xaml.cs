using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Windows;

namespace BetterNotes.App;

public partial class App : Application
{
    private const string PipeName = "BetterNotes.OpenNotesPipe.v1";

    private static readonly List<string> PendingStartupFiles = [];
    private static readonly object EmergencyFlushLock = new();
    private static Action? _emergencyFlushAction;
    private static CancellationTokenSource? _pipeCts;
    private static SplashScreen? _startupSplash;
    private static bool _splashClosed;

    public static event Action<string>? ExternalNotesFileReceived;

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

    protected override void OnStartup(StartupEventArgs e)
    {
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

    internal static bool TryForwardFilesToRunningInstance(IReadOnlyList<string> filePaths)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.None);
            client.Connect(timeout: 350);
            using var writer = new StreamWriter(client, Encoding.UTF8, leaveOpen: false);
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
                        string path = line.Trim().Trim('"');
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
