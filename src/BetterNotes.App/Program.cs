using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace BetterNotes.App;

public static class Program
{
    public static string CrashLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BetterNotes",
        "crash.log");

    // Keep native callback delegate rooted for the lifetime of the process so GC never collects it
    private static UnhandledExceptionFilterDelegate? _nativeExceptionFilter;
    private static volatile string _lastBreadcrumb = "Startup";
    private static long _lastUiHeartbeatTicks;
    private static volatile bool _hangWatchdogStop;
    private static bool _hangLoggedForCurrentStall;

    internal static void SetBreadcrumb(string action)
    {
        _lastBreadcrumb = $"{DateTime.Now:HH:mm:ss.fff} {action}";
    }

    internal static void StartUiHangWatchdog(Dispatcher uiDispatcher)
    {
        _lastUiHeartbeatTicks = Stopwatch.GetTimestamp();
        _hangWatchdogStop = false;

        var heartbeatTimer = new DispatcherTimer(DispatcherPriority.Normal, uiDispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        heartbeatTimer.Tick += (_, _) =>
        {
            Interlocked.Exchange(ref _lastUiHeartbeatTicks, Stopwatch.GetTimestamp());
            _hangLoggedForCurrentStall = false;
        };
        heartbeatTimer.Start();

        var watchdog = new Thread(() =>
        {
            while (!_hangWatchdogStop)
            {
                Thread.Sleep(2500);
                if (_hangWatchdogStop) break;
                long last = Interlocked.Read(ref _lastUiHeartbeatTicks);
                double stallSec = (Stopwatch.GetTimestamp() - last) / (double)Stopwatch.Frequency;
                if (stallSec >= 8.0 && !_hangLoggedForCurrentStall)
                {
                    _hangLoggedForCurrentStall = true;
                    LogRawCrashEntry(
                        "UI_HANG_WATCHDOG",
                        $"UI thread unresponsive for {stallSec:F1}s.\nLastBreadcrumb: {_lastBreadcrumb}\nWorkingSetMB: {Environment.WorkingSet / (1024.0 * 1024.0):F1}");
                }
            }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "BetterNotes.UiHangWatchdog"
        };
        watchdog.Start();
    }

    internal static void StopUiHangWatchdog()
    {
        _hangWatchdogStop = true;
    }

    public const string SingleInstanceMutexName = @"Local\BetterNotes.SingleInstance.v1";

    [STAThread]
    public static int Main(string[] args)
    {
        // Headless sandboxed Windows Ink worker mode: runs BEFORE WPF/SplashScreen/SingleInstance
        // so native crashes or memory spikes inside Windows.UI.Input.Inking.dll can NEVER crash BetterNotes!
        if (args.Length >= 1 && string.Equals(args[0], "--ink-worker", StringComparison.Ordinal))
        {
            int? parentPid = null;
            for (int i = 1; i + 1 < args.Length; i++)
            {
                if (string.Equals(args[i], "--parent-pid", StringComparison.Ordinal) &&
                    int.TryParse(args[i + 1], out int parsed))
                {
                    parentPid = parsed;
                    break;
                }
            }
            return BetterNotes.App.Search.InkRecognizerWorkerProcess.RunWorkerLoop(parentPid);
        }

        // Headless MCP (Model Context Protocol) stdio JSON-RPC 2.0 server mode:
        // Runs BEFORE WPF/SingleInstance so AI clients can launch `BetterNotes.exe --mcp` alongside the GUI!
        if (args.Length >= 1 && string.Equals(args[0], "--mcp", StringComparison.OrdinalIgnoreCase))
        {
            return RunMcpServerMode();
        }

        // Collect any .notes file arguments passed on launch
        var fileArgs = args
            .Select(a => a.Trim().Trim('"'))
            .Where(a => !string.IsNullOrWhiteSpace(a) && File.Exists(a))
            .ToList();

        // Enforce single GUI instance so two BetterNotes processes can never race on SQLite / .notes saves.
        // If another instance is already running, bring it to the foreground (and forward any opened files) and exit cleanly.
        bool ownsMutex = false;
        using var singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out ownsMutex);
        if (!ownsMutex)
        {
            if (App.TryActivateOrForwardToRunningInstance(fileArgs))
            {
                return 0;
            }

            // If the previous instance is currently shutting down (e.g. during an update restart),
            // wait briefly for it to release the mutex instead of exiting unexpectedly.
            try
            {
                ownsMutex = singleInstanceMutex.WaitOne(TimeSpan.FromSeconds(4));
            }
            catch (AbandonedMutexException)
            {
                ownsMutex = true;
            }

            if (!ownsMutex)
            {
                // Still running (e.g. busy starting up): retry forwarding once more and exit cleanly
                App.TryActivateOrForwardToRunningInstance(fileArgs);
                return 0;
            }
        }

        InstallNativeCrashFilter();

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            App.RunEmergencyFlush();
            if (e.ExceptionObject is Exception ex)
            {
                LogCrash("AppDomain.UnhandledException", ex);
            }
            else
            {
                LogRawCrashEntry("AppDomain.UnhandledException", $"Non-CLR exception object: {e.ExceptionObject}");
            }
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogCrash("TaskScheduler.UnobservedTaskException", e.Exception);
            e.SetObserved();
        };

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            StopUiHangWatchdog();
            App.RunEmergencyFlush();
        };

        // Enable Windows 10/11 native WM_POINTER stack before WPF initializes
        AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.EnablePointerSupport", true);

        // Let App.OnStartup show StartupSplashWindow directly so there is never a duplicate static splash flash!
        App.AttachStartupSplash(null);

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
        finally
        {
            if (ownsMutex)
            {
                try { singleInstanceMutex.ReleaseMutex(); } catch { }
            }
        }
    }

    private static int RunMcpServerMode()
    {
        var utf8NoBom = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.InputEncoding = utf8NoBom;
        Console.OutputEncoding = utf8NoBom;

        string dbFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BetterNotes");
        string defaultNotebooksDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "BetterNotes");

        var repo = new BetterNotes.Core.Storage.NotebookRepository(
            Path.Combine(dbFolder, "betternotes.db"),
            defaultNotebooksDir,
            enableMultiUserSync: true);

        using var appHost = new BetterNotes.App.Services.BetterNotesMcpAppHost(
            repo,
            Path.Combine(dbFolder, "search_index.db"));

        try
        {
            string ver = BetterNotes.App.Services.GitHubUpdateService.GetCurrentVersion().ToString(3);
            var server = new BetterNotes.Core.Mcp.BetterNotesMcpServer(
                repo,
                onMutation: pageId => App.NotifyRunningInstanceExternalChange(pageId),
                serverVersion: ver,
                appHost: appHost);
            return server.RunStdioLoop(Console.In, Console.Out);
        }
        finally
        {
            try { repo.ShutdownSync(); } catch { }
        }
    }

    private static void InstallNativeCrashFilter()
    {
        try
        {
            _nativeExceptionFilter = OnNativeUnhandledException;
            SetUnhandledExceptionFilter(_nativeExceptionFilter);
        }
        catch { }
    }

    private static int OnNativeUnhandledException(nint exceptionPointersPtr)
    {
        try
        {
            uint code = 0;
            nint addr = 0;
            string moduleName = "unknown";

            if (exceptionPointersPtr != 0)
            {
                nint recordPtr = Marshal.ReadIntPtr(exceptionPointersPtr);
                if (recordPtr != 0)
                {
                    code = (uint)Marshal.ReadInt32(recordPtr, 0);
                    addr = Marshal.ReadIntPtr(recordPtr, IntPtr.Size == 8 ? 16 : 12);
                    moduleName = ResolveModuleNameForAddress(addr);
                }
            }

            LogRawCrashEntry(
                "NATIVE_SEH_CRASH",
                $"ExceptionCode: 0x{code:X8}\nExceptionAddress: 0x{addr.ToInt64():X}\nFaultingModule: {moduleName}\nThreadId: {Environment.CurrentManagedThreadId}\nLastBreadcrumb: {_lastBreadcrumb}\nManagedStack:\n{Environment.StackTrace}");
        }
        catch { }

        // EXCEPTION_CONTINUE_SEARCH = 0 (allow Windows Error Reporting / default termination to finish)
        return 0;
    }

    private static string ResolveModuleNameForAddress(nint address)
    {
        if (address == 0) return "unknown";
        try
        {
            if (GetModuleHandleEx(0x00000004 | 0x00000002, address, out nint hMod) && hMod != 0)
            {
                char[] buf = new char[512];
                int len = GetModuleFileName(hMod, buf, buf.Length);
                if (len > 0)
                {
                    return new string(buf, 0, len);
                }
            }
        }
        catch { }
        return "unknown";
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
        LogRawCrashEntry(source, $"LastBreadcrumb: {_lastBreadcrumb}\n{ex}");
    }

    internal static void LogRawCrashEntry(string source, string details)
    {
        string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] ({source})\n{details}\n\n";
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

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int UnhandledExceptionFilterDelegate(nint exceptionPointers);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint SetUnhandledExceptionFilter(UnhandledExceptionFilterDelegate filter);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetModuleHandleEx(uint dwFlags, nint lpModuleName, out nint phModule);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetModuleFileName(nint hModule, [Out] char[] lpFilename, int nSize);
}
