using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace AntizinClips.Services;

public sealed class UpdateManifest
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = "";

    [JsonPropertyName("installer_url")]
    public string? InstallerUrl { get; set; }

    [JsonPropertyName("exe_url")]
    public string? ExeUrl { get; set; }

    [JsonPropertyName("notes")]
    public string? Notes { get; set; }
}

public static class UpdateChecker
{
    private const string GitHubManifestUrl =
        "https://github.com/Antizin0/antizin-clips/releases/latest/download/latest.json";

    public static Version CurrentVersion
    {
        get
        {
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            if (ver == null) return new Version(1, 0, 0);
            return new Version(ver.Major, ver.Minor, Math.Max(0, ver.Build));
        }
    }

    public static string CurrentVersionString =>
        $"{CurrentVersion.Major}.{CurrentVersion.Minor}.{CurrentVersion.Build}";

    public static async Task<UpdateManifest?> CheckForUpdateAsync(string siteBaseUrl, CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"AntizinClips/{CurrentVersionString}");

        string[] urls =
        {
            $"{siteBaseUrl.TrimEnd('/')}/app/latest.json",
            GitHubManifestUrl,
        };

        foreach (string url in urls)
        {
            try
            {
                using var res = await http.GetAsync(url, ct);
                if (!res.IsSuccessStatusCode) continue;

                string body = await res.Content.ReadAsStringAsync(ct);
                var manifest = JsonSerializer.Deserialize<UpdateManifest>(body);
                if (manifest == null || string.IsNullOrWhiteSpace(manifest.Version)) continue;

                if (TryParseVersion(manifest.Version, out var remoteVer) && remoteVer > CurrentVersion)
                {
                    return manifest;
                }
                return null;
            }
            catch
            {
                // Try fallback manifest URL
            }
        }

        return null;
    }

    public static async Task DownloadAndInstallAsync(
        UpdateManifest manifest,
        Action<string> onProgress,
        Action exitApp,
        CancellationToken ct = default)
    {
        bool isInstalledWithInno = File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));
        bool useInstaller = isInstalledWithInno && !string.IsNullOrWhiteSpace(manifest.InstallerUrl);
        string? downloadUrl = useInstaller
            ? manifest.InstallerUrl
            : (!string.IsNullOrWhiteSpace(manifest.ExeUrl) ? manifest.ExeUrl : manifest.InstallerUrl);

        if (string.IsNullOrWhiteSpace(downloadUrl))
        {
            throw new InvalidOperationException("No download URL provided in update manifest.");
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "AntizinClipsUpdate");
        Directory.CreateDirectory(tempDir);

        bool downloadingInstaller = useInstaller || string.IsNullOrWhiteSpace(manifest.ExeUrl);
        string fileName = downloadingInstaller ? "AntizinClips-Setup.exe" : "AntizinClips.exe";
        string destPath = Path.Combine(tempDir, fileName);

        onProgress($"Downloading v{manifest.Version}...");

        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"AntizinClips/{CurrentVersionString}");
            using var res = await http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            res.EnsureSuccessStatusCode();

            await using var fs = File.Create(destPath);
            await res.Content.CopyToAsync(fs, ct);
        }

        onProgress($"Installing v{manifest.Version}...");

        if (downloadingInstaller)
        {
            Process.Start(new ProcessStartInfo(destPath, "/SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS")
            {
                UseShellExecute = true,
            });
            exitApp();
            return;
        }

        string? currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe))
        {
            throw new InvalidOperationException("Could not determine current executable path.");
        }

        string scriptPath = Path.Combine(tempDir, "apply_update.cmd");
        int pid = Environment.ProcessId;
        string script = $"""
@echo off
:waitloop
tasklist /FI "PID eq {pid}" 2>NUL | find /I "{pid}" >NUL
if not errorlevel 1 (
    timeout /t 1 /nobreak >NUL
    goto waitloop
)
copy /Y "{destPath}" "{currentExe}" >NUL
start "" "{currentExe}"
del "%~f0"
""";
        await File.WriteAllTextAsync(scriptPath, script, Encoding.ASCII, ct);

        Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{scriptPath}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        });

        exitApp();
    }

    private static bool TryParseVersion(string raw, out Version parsed)
    {
        string clean = raw.Trim().TrimStart('v', 'V');
        int dash = clean.IndexOf('-');
        if (dash > 0) clean = clean[..dash];
        return Version.TryParse(clean, out parsed!);
    }
}
