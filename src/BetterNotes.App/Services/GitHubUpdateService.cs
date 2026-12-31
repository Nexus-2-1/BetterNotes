using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using BetterNotes.Core.Models;

namespace BetterNotes.App.Services;

/// <summary>
/// Checks the configured GitHub repository's Latest Release for newer BetterNotes builds
/// (matching Installed Setup vs Portable mode automatically) and prompts the user before downloading.
/// </summary>
public static class GitHubUpdateService
{
    /// <summary>
    /// Master feature flag for the experimental handwriting beautifier UI &amp; ONNX model loader.
    /// Disabled in public releases until the handwriting beautifier reaches release quality.
    /// </summary>
    public const bool EnableBeautifyHandwritingFeature = false;

    public sealed record ReleaseAssetInfo(
        string Name,
        string DownloadUrl,
        long SizeBytes);

    public sealed record UpdateCheckResult(
        bool Success,
        string? ErrorMessage,
        string? LatestTag,
        string? ReleaseName,
        string? ReleaseNotes,
        string? HtmlUrl,
        bool HasAppUpdate,
        bool HasModelUpdate,
        ReleaseAssetInfo? AppExeAsset,
        ReleaseAssetInfo? SetupExeAsset,
        ReleaseAssetInfo? PortableExeAsset,
        ReleaseAssetInfo? ModelOnnxAsset,
        ReleaseAssetInfo? ModelVocabAsset);

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"BetterNotes/{GetCurrentVersion().ToString(3)}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static Version GetCurrentVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
        var ver = asm.GetName().Version;
        if (ver == null) return new Version(1, 0, 0);
        return new Version(Math.Max(0, ver.Major), Math.Max(0, ver.Minor), Math.Max(0, ver.Build));
    }

    public static string GetCurrentVersionDisplay()
    {
        var v = GetCurrentVersion();
        return $"v{v.Major}.{v.Minor}.{v.Build}";
    }

    /// <summary>
    /// Detects whether this copy of BetterNotes was installed via the Windows Installer
    /// (Inno Setup creates unins000.exe in the install folder) vs running as a standalone Portable .exe.
    /// </summary>
    public static bool IsInstalledApp()
    {
        try
        {
            string? procDir = Path.GetDirectoryName(Environment.ProcessPath);
            if (string.IsNullOrWhiteSpace(procDir)) return false;

            if (File.Exists(Path.Combine(procDir, "unins000.exe")))
            {
                return true;
            }

            string localPrograms = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "BetterNotes");
            string progFiles = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "BetterNotes");

            string normProc = Path.GetFullPath(procDir).TrimEnd(Path.DirectorySeparatorChar);
            return normProc.Equals(Path.GetFullPath(localPrograms).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
                || normProc.Equals(Path.GetFullPath(progFiles).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static string NormalizeRepoSlug(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return AppSettings.DefaultGitHubUpdateRepo;
        }
        string s = raw.Trim();
        const string ghPrefixHttps = "https://github.com/";
        const string ghPrefixHttp = "http://github.com/";
        if (s.StartsWith(ghPrefixHttps, StringComparison.OrdinalIgnoreCase))
        {
            s = s[ghPrefixHttps.Length..];
        }
        else if (s.StartsWith(ghPrefixHttp, StringComparison.OrdinalIgnoreCase))
        {
            s = s[ghPrefixHttp.Length..];
        }
        s = s.Trim('/');
        if (s.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            s = s[..^4];
        }
        string[] parts = s.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $"{parts[0]}/{parts[1]}" : string.Empty;
    }

    public static bool TryParseSemVer(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag)) return false;
        string clean = tag.Trim();
        if (clean.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            clean = clean[1..];
        }
        int dashIdx = clean.IndexOfAny(['-', '+']);
        if (dashIdx > 0) clean = clean[..dashIdx];

        string[] parts = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts.Length > 4) return false;
        if (!int.TryParse(parts[0], out int maj) || !int.TryParse(parts[1], out int min)) return false;
        int pat = parts.Length >= 3 && int.TryParse(parts[2], out int p) ? p : 0;
        version = new Version(Math.Max(0, maj), Math.Max(0, min), Math.Max(0, pat));
        return true;
    }

    public static async Task<UpdateCheckResult> CheckLatestReleaseAsync(
        string? repoInput,
        string? lastDownloadedModelTag,
        bool hasLocalModel,
        CancellationToken ct = default)
    {
        string slug = NormalizeRepoSlug(repoInput);
        if (string.IsNullOrWhiteSpace(slug))
        {
            return new UpdateCheckResult(
                false,
                "Set a GitHub repository (owner/repo) in Settings → About & Updates first.",
                null, null, null, null, false, false, null, null, null, null, null);
        }

        try
        {
            string url = $"https://api.github.com/repos/{slug}/releases/latest";
            using var resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                string reason = resp.StatusCode == System.Net.HttpStatusCode.NotFound
                    ? $"No published GitHub release found for '{slug}'."
                    : $"GitHub API returned {(int)resp.StatusCode} ({resp.ReasonPhrase}).";
                return new UpdateCheckResult(false, reason, null, null, null, null, false, false, null, null, null, null, null);
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "") : "";
            string name = root.TryGetProperty("name", out var nameEl) ? (nameEl.GetString() ?? tag) : tag;
            string body = root.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? "") : "";
            string htmlUrl = root.TryGetProperty("html_url", out var htmlEl) ? (htmlEl.GetString() ?? "") : "";

            ReleaseAssetInfo? setupExe = null;
            ReleaseAssetInfo? portableExe = null;
            ReleaseAssetInfo? anyExe = null;
            ReleaseAssetInfo? modelOnnx = null;
            ReleaseAssetInfo? modelVocab = null;

            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assetsEl.EnumerateArray())
                {
                    string aName = a.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                    string aUrl = a.TryGetProperty("browser_download_url", out var uEl) ? (uEl.GetString() ?? "") : "";
                    long aSize = a.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out long sz) ? sz : 0;
                    if (string.IsNullOrWhiteSpace(aName) || string.IsNullOrWhiteSpace(aUrl)) continue;

                    var info = new ReleaseAssetInfo(aName, aUrl, aSize);
                    if (aName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        anyExe ??= info;
                        if (aName.Contains("setup", StringComparison.OrdinalIgnoreCase) ||
                            aName.Contains("installer", StringComparison.OrdinalIgnoreCase))
                        {
                            setupExe ??= info;
                        }
                        else if (aName.Contains("portable", StringComparison.OrdinalIgnoreCase))
                        {
                            portableExe ??= info;
                        }
                    }
                    else if (EnableBeautifyHandwritingFeature &&
                             aName.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase) &&
                             modelOnnx == null)
                    {
                        modelOnnx = info;
                    }
                    else if (EnableBeautifyHandwritingFeature &&
                             string.Equals(aName, "vocab.json", StringComparison.OrdinalIgnoreCase) &&
                             modelVocab == null)
                    {
                        modelVocab = info;
                    }
                }
            }

            bool installed = IsInstalledApp();
            // Pick the matching asset for this installation mode (Setup for Installed, Portable for Portable)
            ReleaseAssetInfo? preferredAppAsset = installed
                ? (setupExe ?? portableExe ?? anyExe)
                : (portableExe ?? anyExe ?? setupExe);

            var currentVer = GetCurrentVersion();
            bool tagIsNewer = TryParseSemVer(tag, out var latestVer) && latestVer > currentVer;
            bool hasAppUpdate = preferredAppAsset != null && tagIsNewer;
            bool hasModelUpdate = EnableBeautifyHandwritingFeature &&
                modelOnnx != null &&
                (!hasLocalModel || !string.Equals(tag, lastDownloadedModelTag, StringComparison.OrdinalIgnoreCase));

            return new UpdateCheckResult(
                true,
                null,
                tag,
                string.IsNullOrWhiteSpace(name) ? tag : name,
                body,
                htmlUrl,
                hasAppUpdate,
                hasModelUpdate,
                preferredAppAsset,
                setupExe,
                portableExe,
                modelOnnx,
                modelVocab);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(
                false,
                $"Update check failed: {ex.Message}",
                null, null, null, null, false, false, null, null, null, null, null);
        }
    }

    public static async Task<string> DownloadFileAsync(
        ReleaseAssetInfo asset,
        string destinationPath,
        IProgress<(long BytesRead, long TotalBytes)>? progress = null,
        CancellationToken ct = default)
    {
        string? dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = destinationPath + ".download.tmp";
        try
        {
            using var resp = await Http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            long totalBytes = resp.Content.Headers.ContentLength ?? asset.SizeBytes;
            progress?.Report((0, totalBytes));

            await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

            byte[] buffer = new byte[81920];
            long totalRead = 0;
            long lastReportTick = Environment.TickCount64;

            int read;
            while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                totalRead += read;

                long now = Environment.TickCount64;
                if (now - lastReportTick >= 40)
                {
                    lastReportTick = now;
                    progress?.Report((totalRead, totalBytes > 0 ? totalBytes : totalRead));
                }
            }

            await dst.FlushAsync(ct).ConfigureAwait(false);
            progress?.Report((totalRead, totalBytes > 0 ? totalBytes : totalRead));
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }

        if (File.Exists(destinationPath))
        {
            File.Delete(destinationPath);
        }
        File.Move(tempPath, destinationPath);
        return destinationPath;
    }

    public static string GetDefaultModelDirectory()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BetterNotes");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string ResolveAppUpdateDownloadPath(ReleaseAssetInfo appAsset, bool isInstallerAsset)
    {
        string safeName = Path.GetFileName(appAsset.Name);
        if (isInstallerAsset)
        {
            string tempUpdates = Path.Combine(Path.GetTempPath(), "BetterNotes", "Updates");
            Directory.CreateDirectory(tempUpdates);
            return Path.Combine(tempUpdates, safeName);
        }

        string? currentExeDir = null;
        try
        {
            string? procPath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(procPath))
            {
                currentExeDir = Path.GetDirectoryName(procPath);
            }
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(currentExeDir) && Directory.Exists(currentExeDir))
        {
            string candidate = Path.Combine(currentExeDir, safeName);
            if (!string.Equals(candidate, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        string fallbackDir = Path.Combine(GetDefaultModelDirectory(), "Updates");
        Directory.CreateDirectory(fallbackDir);
        return Path.Combine(fallbackDir, safeName);
    }

    public static void LaunchInstallerUpgrade(string installerExePath)
    {
        // Inno Setup unattended in-place upgrade: closes any lingering handles, suppresses OS reboot,
        // and instructs BetterNotes.iss [Run] to relaunch BetterNotes automatically once installation completes.
        Process.Start(new ProcessStartInfo
        {
            FileName = installerExePath,
            Arguments = "/SILENT /CLOSEAPPLICATIONS /NORESTART /LAUNCHAFTERUPDATE=1",
            UseShellExecute = true
        });
    }

    public static void LaunchDownloadedExecutable(string exePath)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = true
        });
    }
}
