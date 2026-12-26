using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using BetterNotes.Core.Models;
using BetterNotes.Core.Search;
using Windows.Foundation;
using Windows.UI.Input.Inking;
using InkStroke = BetterNotes.Core.Models.InkStroke;
using WinInkPoint = Windows.UI.Input.Inking.InkPoint;

namespace BetterNotes.App.Search;

/// <summary>
/// Out-of-process sandbox for Microsoft's native <c>Windows.UI.Input.Inking.dll</c>.
///
/// Why this exists:
/// Windows.UI.Input.Inking.dll is closed-source native C++ that can occasionally hit uncatchable
/// 0xC0000005 Access Violations or accumulate hundreds of MB of native heap on dense ink geometry.
/// By hosting recognition in a tiny headless child process (<c>BetterNotes.exe --ink-worker</c>):
///   1. A native 0xC0000005 in Windows.UI.Input.Inking.dll can NEVER crash BetterNotes.exe!
///   2. A stalled cluster (>6s) is cleanly killed without freezing or leaking threads!
///   3. Recycling the worker every ~150 clusters or >280 MB releases 100% of native heap back to Windows!
/// </summary>
internal static class InkRecognizerWorkerProcess
{
    private sealed record WorkerRequest(string Cmd, double Ox, double Oy, double[][][]? Strokes);
    private sealed record WorkerWordDto(string[] C, double L, double T, double R, double B);
    private sealed record WorkerResponse(bool Ok, bool Unavailable, string? Summary, WorkerWordDto[]? Words);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private const long MaxWorkerWorkingSetBytes = 280L * 1024 * 1024;

    public static int RunWorkerLoop(int? parentPid)
    {
        // Program.Main is [STAThread]; run the WinRT ink loop on an explicit MTA thread so
        // synchronous GetResult() on WinRT IAsyncOperation never blocks an STA apartment!
        int exitCode = 0;
        var mtaThread = new Thread(() => exitCode = RunWorkerLoopMta(parentPid))
        {
            IsBackground = false,
            Name = "InkWorker.MtaMain"
        };
        mtaThread.SetApartmentState(ApartmentState.MTA);
        mtaThread.Start();
        mtaThread.Join();
        return exitCode;
    }

    private static int RunWorkerLoopMta(int? parentPid)
    {
        // Exit automatically if the parent BetterNotes.exe ever terminates unexpectedly
        if (parentPid is int pid && pid > 0)
        {
            var parentGuard = new Thread(() =>
            {
                try
                {
                    using var parent = Process.GetProcessById(pid);
                    parent.WaitForExit();
                }
                catch { }
                Environment.Exit(0);
            })
            {
                IsBackground = true,
                Name = "InkWorker.ParentGuard"
            };
            parentGuard.Start();
        }

        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = Encoding.UTF8;

        InkRecognizerContainer? container = null;
        bool unavailable = false;
        string summary = "Windows Ink recognizer ready.";

        void EnsureInit()
        {
            if (container != null || unavailable) return;
            try
            {
                var created = new InkRecognizerContainer();
                var recognizers = created.GetRecognizers();
                if (recognizers == null || recognizers.Count == 0)
                {
                    unavailable = true;
                    summary = "No Windows Ink handwriting recognizer installed on this PC.";
                    return;
                }
                container = created;
                summary = $"Active recognizer: {recognizers[0].Name}";
            }
            catch (Exception ex)
            {
                unavailable = true;
                summary = $"Windows Ink recognizer unavailable ({ex.Message})";
            }
        }

        try
        {
            string? line;
            while ((line = Console.In.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                line = line.TrimStart('\uFEFF');

                WorkerRequest? req;
                try
                {
                    req = JsonSerializer.Deserialize<WorkerRequest>(line, JsonOptions);
                }
                catch
                {
                    WriteResponse(new WorkerResponse(false, unavailable, summary, null));
                    continue;
                }

                if (req == null)
                {
                    WriteResponse(new WorkerResponse(false, unavailable, summary, null));
                    continue;
                }

                if (req.Cmd == "exit")
                {
                    break;
                }

                if (req.Cmd == "summary")
                {
                    EnsureInit();
                    WriteResponse(new WorkerResponse(!unavailable, unavailable, summary, null));
                    continue;
                }

                if (req.Cmd == "recognize")
                {
                    EnsureInit();
                    if (unavailable || container == null || req.Strokes == null || req.Strokes.Length == 0)
                    {
                        WriteResponse(new WorkerResponse(!unavailable, unavailable, summary, []));
                        continue;
                    }

                    try
                    {
                        var strokeContainer = new InkStrokeContainer();
                        var builder = new InkStrokeBuilder();

                        for (int si = 0; si < req.Strokes.Length; si++)
                        {
                            var pts = req.Strokes[si];
                            if (pts == null || pts.Length == 0) continue;

                            var winPoints = new List<WinInkPoint>(Math.Max(2, pts.Length));
                            for (int pi = 0; pi < pts.Length; pi++)
                            {
                                var p = pts[pi];
                                if (p.Length < 2) continue;
                                double lx = Math.Clamp(p[0], 0.0, 1600.0);
                                double ly = Math.Clamp(p[1], 0.0, 1600.0);
                                float pr = p.Length >= 3 ? (float)Math.Clamp(p[2], 0.05, 1.0) : 0.5f;
                                if (!double.IsFinite(lx) || !double.IsFinite(ly)) continue;
                                winPoints.Add(new WinInkPoint(new Point(lx, ly), pr));
                            }

                            if (winPoints.Count == 0) continue;
                            if (winPoints.Count == 1)
                            {
                                var p0 = winPoints[0].Position;
                                winPoints.Add(new WinInkPoint(new Point(p0.X + 0.5, p0.Y + 0.5), winPoints[0].Pressure));
                            }

                            var ws = builder.CreateStrokeFromInkPoints(winPoints, System.Numerics.Matrix3x2.Identity);
                            strokeContainer.AddStroke(ws);
                        }

                        if (strokeContainer.GetStrokes().Count == 0)
                        {
                            WriteResponse(new WorkerResponse(true, false, summary, []));
                            continue;
                        }

                        var results = container
                            .RecognizeAsync(strokeContainer, InkRecognitionTarget.All)
                            .AsTask()
                            .GetAwaiter()
                            .GetResult();

                        var outWords = new List<WorkerWordDto>(results.Count);
                        foreach (var r in results)
                        {
                            var rawCandidates = r.GetTextCandidates();
                            if (rawCandidates == null || rawCandidates.Count == 0) continue;

                            var top = new List<string>(4);
                            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            foreach (var cand in rawCandidates)
                            {
                                if (string.IsNullOrWhiteSpace(cand)) continue;
                                string trimmedCand = cand.Trim();
                                if (seen.Add(trimmedCand))
                                {
                                    top.Add(trimmedCand);
                                    if (top.Count >= 4) break;
                                }
                            }
                            if (top.Count == 0) continue;

                            var rect = r.BoundingRect;
                            outWords.Add(new WorkerWordDto(
                                top.ToArray(),
                                Math.Max(0.0, rect.X + req.Ox - 4.0),
                                Math.Max(0.0, rect.Y + req.Oy - 4.0),
                                rect.X + rect.Width + req.Ox + 4.0,
                                rect.Y + rect.Height + req.Oy + 4.0));
                        }

                        try { strokeContainer.Clear(); } catch { }

                        WriteResponse(new WorkerResponse(true, false, summary, outWords.ToArray()));
                    }
                    catch
                    {
                        WriteResponse(new WorkerResponse(false, unavailable, summary, []));
                    }

                    // Self-recycle cleanly if native Windows.UI.Input.Inking heap grew past 280 MB
                    if (Environment.WorkingSet > MaxWorkerWorkingSetBytes)
                    {
                        break;
                    }
                }
            }
        }
        catch { }

        return 0;
    }

    private static void WriteResponse(WorkerResponse response)
    {
        Console.Out.WriteLine(JsonSerializer.Serialize(response, JsonOptions));
        Console.Out.Flush();
    }

    /// <summary>
    /// Persistent client managing the isolated <c>--ink-worker</c> child process.
    /// Thread-safe, crash-proof, leak-proof, and timeout-protected.
    /// </summary>
    public sealed class Client : IDisposable
    {
        private const int MaxClustersPerWorkerLifetime = 150;
        private const int PerClusterTimeoutMs = 6000;

        private readonly object _gate = new();
        private Process? _proc;
        private int _clustersHandled;
        private bool _unavailable;
        private string? _summary;
        private volatile bool _disposed;

        public bool IsUnavailable => _unavailable;

        public string GetActiveRecognizerSummary()
        {
            if (_summary != null) return _summary;
            lock (_gate)
            {
                if (_summary != null) return _summary;
                var resp = SendRequestLocked(new WorkerRequest("summary", 0, 0, null), timeoutMs: 5000);
                if (resp != null)
                {
                    _unavailable = resp.Unavailable;
                    _summary = resp.Summary ?? "Windows Ink recognizer ready.";
                    return _summary;
                }
                return "Windows Ink recognizer ready.";
            }
        }

        public (List<IndexedInkWord> Words, bool Succeeded) RecognizeCluster(List<InkStroke> cluster)
        {
            if (_disposed || _unavailable || cluster.Count == 0)
            {
                return ([], !_unavailable);
            }

            // Decimate/cap pathological clusters (e.g. 50,000-point scribbles) BEFORE sending to Windows Ink
            var safeCluster = InkSearchHelpers.NormalizeClusterForWinRt(cluster, maxTotalPoints: 4000, maxPointsPerStroke: 64);
            if (safeCluster.Count == 0)
            {
                return ([], true);
            }

            double minX = double.PositiveInfinity;
            double minY = double.PositiveInfinity;
            for (int i = 0; i < safeCluster.Count; i++)
            {
                var b = safeCluster[i].Bounds;
                if (b.Left < minX) minX = b.Left;
                if (b.Top < minY) minY = b.Top;
            }

            const double pad = 20.0;
            double offsetX = minX - pad;
            double offsetY = minY - pad;

            var encodedStrokes = new List<double[][]>(safeCluster.Count);
            for (int si = 0; si < safeCluster.Count; si++)
            {
                var s = safeCluster[si];
                int ptCount = s.Points.Count;
                if (ptCount == 0) continue;

                var pts = new List<double[]>(ptCount);
                for (int pi = 0; pi < ptCount; pi++)
                {
                    var pt = s.Points[pi];
                    double lx = Math.Max(0.0, pt.X - offsetX);
                    double ly = Math.Max(0.0, pt.Y - offsetY);
                    if (!double.IsFinite(lx) || !double.IsFinite(ly)) continue;
                    pts.Add([Math.Round(lx, 1), Math.Round(ly, 1), Math.Round(Math.Clamp(pt.Pressure, 0.05f, 1.0f), 2)]);
                }
                if (pts.Count > 0) encodedStrokes.Add(pts.ToArray());
            }

            if (encodedStrokes.Count == 0)
            {
                return ([], true);
            }

            lock (_gate)
            {
                if (_disposed || _unavailable) return ([], false);

                var resp = SendRequestLocked(
                    new WorkerRequest("recognize", offsetX, offsetY, encodedStrokes.ToArray()),
                    timeoutMs: PerClusterTimeoutMs);

                if (resp == null)
                {
                    // Worker crashed (e.g. native 0xC0000005 in Windows.UI.Input.Inking.dll) or timed out.
                    // BetterNotes.exe stays 100% alive! Skip this cluster cleanly; next call auto-respawns worker.
                    return ([], false);
                }

                if (resp.Unavailable)
                {
                    _unavailable = true;
                    _summary = resp.Summary;
                    return ([], false);
                }

                if (_summary == null && !string.IsNullOrWhiteSpace(resp.Summary))
                {
                    _summary = resp.Summary;
                }

                _clustersHandled++;
                if (_clustersHandled >= MaxClustersPerWorkerLifetime)
                {
                    RecycleWorkerLocked();
                }

                if (resp.Words == null || resp.Words.Length == 0)
                {
                    return ([], resp.Ok);
                }

                var list = new List<IndexedInkWord>(resp.Words.Length);
                for (int i = 0; i < resp.Words.Length; i++)
                {
                    var w = resp.Words[i];
                    if (w.C is { Length: > 0 })
                    {
                        list.Add(new IndexedInkWord(w.C, new WorldRect(w.L, w.T, w.R, w.B)));
                    }
                }
                return (list, resp.Ok);
            }
        }

        private WorkerResponse? SendRequestLocked(WorkerRequest req, int timeoutMs)
        {
            if (!EnsureWorkerStartedLocked())
            {
                return null;
            }

            var proc = _proc!;
            try
            {
                string json = JsonSerializer.Serialize(req, JsonOptions);
                proc.StandardInput.WriteLine(json);
                proc.StandardInput.Flush();

                var readTask = proc.StandardOutput.ReadLineAsync();
                if (!readTask.Wait(timeoutMs))
                {
                    // Timed out inside Windows.UI.Input.Inking.dll -> kill hung worker cleanly
                    KillWorkerLocked();
                    return null;
                }

                string? line = readTask.Result;
                if (string.IsNullOrWhiteSpace(line))
                {
                    // EOF = worker exited (crash or memory self-recycle)
                    KillWorkerLocked();
                    return null;
                }

                return JsonSerializer.Deserialize<WorkerResponse>(line, JsonOptions);
            }
            catch
            {
                KillWorkerLocked();
                return null;
            }
        }

        private bool EnsureWorkerStartedLocked()
        {
            if (_proc != null && !_proc.HasExited)
            {
                return true;
            }

            KillWorkerLocked();

            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                return false;
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"--ink-worker --parent-pid {Environment.ProcessId}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                    StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
                };

                var p = Process.Start(psi);
                if (p == null) return false;
                try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                _proc = p;
                _clustersHandled = 0;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void RecycleWorkerLocked()
        {
            if (_proc == null) return;
            try
            {
                if (!_proc.HasExited)
                {
                    _proc.StandardInput.WriteLine("{\"Cmd\":\"exit\",\"Ox\":0,\"Oy\":0}");
                    _proc.StandardInput.Flush();
                    _proc.WaitForExit(300);
                }
            }
            catch { }
            KillWorkerLocked();
        }

        private void KillWorkerLocked()
        {
            if (_proc == null) return;
            try
            {
                if (!_proc.HasExited)
                {
                    _proc.Kill(entireProcessTree: true);
                }
            }
            catch { }
            try { _proc.Dispose(); } catch { }
            _proc = null;
            _clustersHandled = 0;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (_gate)
            {
                RecycleWorkerLocked();
            }
        }
    }
}
