using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StitchInk.V2.App.Services;

public sealed record UpdateReleaseInfo(
    string TagName,
    Version ParsedVersion,
    string ReleaseNotes,
    string DownloadUrl,
    string AssetName,
    string? Sha256AssetUrl,
    string HtmlUrl);

public sealed record UpdateCheckResult(
    bool Succeeded,
    bool UpdateAvailable,
    Version CurrentVersion,
    UpdateReleaseInfo? LatestRelease,
    string? ErrorMessage = null);

/// <summary>
/// Checks GitHub Releases for newer StitchInk v2 builds over standard HTTPS (no token needed for public repos),
/// downloads & verifies SHA-256, and applies in-place self-update cleanly after process exit.
/// </summary>
public sealed class AutoUpdateService : IDisposable
{
    public const string DefaultOwner = "TheNghiazz";
    public const string DefaultRepo = "StitchInk";

    private readonly string _owner;
    private readonly string _repo;
    private readonly HttpClient _http;

    public AutoUpdateService(string owner = DefaultOwner, string repo = DefaultRepo, HttpClient? httpClient = null)
    {
        _owner = owner;
        _repo = repo;
        _http = httpClient ?? CreateDefaultClient();
    }

    private static HttpClient CreateDefaultClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("StitchInkV2", GetCurrentVersionString()));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static Version GetCurrentVersion()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(2, 0, 0);
        return NormalizeVersion(v);
    }

    public static string GetCurrentVersionString()
    {
        var v = GetCurrentVersion();
        return $"{v.Major}.{v.Minor}.{v.Build}";
    }

    public static Version NormalizeVersion(Version v) =>
        new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));

    public static bool TryParseTagVersion(string? tagName, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tagName)) return false;

        string cleaned = tagName.Trim();
        if (cleaned.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[1..];

        int dashIdx = cleaned.IndexOf('-');
        if (dashIdx >= 0) cleaned = cleaned[..dashIdx];

        if (!Version.TryParse(cleaned, out var parsed))
            return false;

        version = NormalizeVersion(parsed);
        return true;
    }

    public static bool IsNewerVersion(Version remote, Version current) =>
        NormalizeVersion(remote) > NormalizeVersion(current);

    public static UpdateReleaseInfo? ParseLatestReleaseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("draft", out var draftProp) && draftProp.GetBoolean())
            return null;
        if (root.TryGetProperty("prerelease", out var preProp) && preProp.GetBoolean())
            return null;

        string tagName = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? string.Empty) : string.Empty;
        if (!TryParseTagVersion(tagName, out var parsedVer))
            return null;

        string notes = root.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? string.Empty) : string.Empty;
        string htmlUrl = root.TryGetProperty("html_url", out var htmlEl) ? (htmlEl.GetString() ?? string.Empty) : string.Empty;

        string? zipUrl = null;
        string? zipName = null;
        string? shaUrl = null;

        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsEl.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? string.Empty) : string.Empty;
                string url = asset.TryGetProperty("browser_download_url", out var uEl) ? (uEl.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) continue;

                if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    if (zipUrl is null || name.Contains("win-x64", StringComparison.OrdinalIgnoreCase))
                    {
                        zipUrl = url;
                        zipName = name;
                    }
                }
                else if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)
                         || name.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
                {
                    shaUrl = url;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(zipUrl) || string.IsNullOrWhiteSpace(zipName))
            return null;

        return new UpdateReleaseInfo(tagName, parsedVer, notes.Trim(), zipUrl, zipName, shaUrl, htmlUrl);
    }

    public static bool VerifySha256SumsText(string sha256SumsContent, string fileName, string actualHexHash)
    {
        if (string.IsNullOrWhiteSpace(sha256SumsContent) || string.IsNullOrWhiteSpace(actualHexHash))
            return false;

        foreach (var rawLine in sha256SumsContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length < 64) continue;
            var parts = line.Split([' ', '\t', '*'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 &&
                parts[^1].Equals(fileName, StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(parts[0], actualHexHash, StringComparison.OrdinalIgnoreCase);
            }
            if (parts.Length == 1 && parts[0].Length == 64)
            {
                return string.Equals(parts[0], actualHexHash, StringComparison.OrdinalIgnoreCase);
            }
        }
        return false;
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        var current = GetCurrentVersion();
        string endpoint = $"https://api.github.com/repos/{_owner}/{_repo}/releases/latest";
        try
        {
            using var resp = await _http.GetAsync(endpoint, ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult(true, false, current, null);
            }
            resp.EnsureSuccessStatusCode();
            string json = await resp.Content.ReadAsStringAsync(ct);
            var latest = ParseLatestReleaseJson(json);
            if (latest is null)
            {
                return new UpdateCheckResult(true, false, current, null);
            }

            bool newer = IsNewerVersion(latest.ParsedVersion, current);
            return new UpdateCheckResult(true, newer, current, latest);
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult(false, false, current, null, "Đã hủy kiểm tra cập nhật.");
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(false, false, current, null, $"Không thể kết nối máy chủ cập nhật: {ex.Message}");
        }
    }

    public async Task<string> DownloadAndStageUpdateAsync(
        UpdateReleaseInfo release,
        IProgress<double>? progress,
        CancellationToken ct = default)
    {
        string stageRoot = Path.Combine(Path.GetTempPath(), "StitchInkV2_Update", release.TagName);
        if (Directory.Exists(stageRoot))
        {
            Directory.Delete(stageRoot, recursive: true);
        }
        Directory.CreateDirectory(stageRoot);

        string zipPath = Path.Combine(stageRoot, release.AssetName);

        using (var dlClient = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
        {
            dlClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("StitchInkV2", GetCurrentVersionString()));
            using var resp = await dlClient.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            long totalBytes = resp.Content.Headers.ContentLength ?? -1L;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(zipPath);

            byte[] buffer = new byte[81920];
            long copied = 0;
            int read;
            while ((read = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                copied += read;
                if (totalBytes > 0)
                {
                    progress?.Report(Math.Clamp((double)copied / totalBytes * 100.0, 0.0, 100.0));
                }
            }
        }

        progress?.Report(100.0);

        // Verify SHA-256 checksum if published alongside the release
        if (!string.IsNullOrWhiteSpace(release.Sha256AssetUrl))
        {
            string shaText = await _http.GetStringAsync(release.Sha256AssetUrl, ct);
            string actualHash;
            await using (var fs = File.OpenRead(zipPath))
            {
                byte[] hashBytes = await SHA256.HashDataAsync(fs, ct);
                actualHash = Convert.ToHexString(hashBytes);
            }
            if (!VerifySha256SumsText(shaText, release.AssetName, actualHash))
            {
                throw new InvalidDataException("Mã kiểm tra toàn vẹn SHA-256 của gói cập nhật không khớp.");
            }
        }

        string extractDir = Path.Combine(stageRoot, "extracted");
        ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

        // Support both flat zip and single-root-folder zip layouts
        string payloadDir = ResolvePayloadDirectory(extractDir);
        string exeCandidate = Path.Combine(payloadDir, "StitchInkV2.exe");
        if (!File.Exists(exeCandidate))
        {
            throw new FileNotFoundException("Gói cập nhật không chứa StitchInkV2.exe hợp lệ.");
        }

        return payloadDir;
    }

    private static string ResolvePayloadDirectory(string extractDir)
    {
        if (File.Exists(Path.Combine(extractDir, "StitchInkV2.exe")))
            return extractDir;

        var subDirs = Directory.GetDirectories(extractDir);
        if (subDirs.Length == 1 && File.Exists(Path.Combine(subDirs[0], "StitchInkV2.exe")))
            return subDirs[0];

        return extractDir;
    }

    /// <summary>
    /// Spawns a detached hidden PowerShell updater that waits for the current app process to exit,
    /// copies new files into the application folder (preserving %LocalAppData%\StitchInkV2 notes),
    /// and automatically relaunches StitchInkV2.exe.
    /// </summary>
    public static void LaunchUpdaterAndRestart(string extractedPayloadDir, string? targetAppDir = null)
    {
        string appDir = (targetAppDir ?? AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        int pid = Environment.ProcessId;
        string scriptPath = Path.Combine(Path.GetTempPath(), "StitchInkV2_Update", "apply_update.ps1");
        Directory.CreateDirectory(Path.GetDirectoryName(scriptPath)!);

        string safeSrc = extractedPayloadDir.Replace("'", "''");
        string safeDst = appDir.Replace("'", "''");
        string exePath = Path.Combine(appDir, "StitchInkV2.exe").Replace("'", "''");

        string script = $$"""
            $ErrorActionPreference = 'SilentlyContinue'
            $targetPid = {{pid}}
            for ($i = 0; $i -lt 60; $i++) {
                if (-not (Get-Process -Id $targetPid -ErrorAction SilentlyContinue)) { break }
                Start-Sleep -Milliseconds 250
            }
            Start-Sleep -Milliseconds 350

            $src = '{{safeSrc}}'
            $dst = '{{safeDst}}'
            for ($attempt = 0; $attempt -lt 6; $attempt++) {
                try {
                    Get-ChildItem -Path $src -Force | ForEach-Object {
                        Copy-Item -Path $_.FullName -Destination $dst -Recurse -Force -ErrorAction Stop
                    }
                    break
                } catch {
                    Start-Sleep -Milliseconds 500
                }
            }

            if (Test-Path '{{exePath}}') {
                Start-Process -FilePath '{{exePath}}'
            }
            """;

        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        Process.Start(psi);
    }

    public void Dispose() => _http.Dispose();
}
