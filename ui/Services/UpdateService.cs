using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CampusNetwork.Services;

public sealed record UpdateInfo(
    bool HasUpdate,
    string CurrentVersion,
    string? LatestVersion,
    string? AssetUrl,
    long ExpectedSize,
    string? Sha256Hex,
    string? Notes,
    string? SourceName,
    string Error = "");

public sealed record UpdateDownloadOutcome(string? FilePath, string SourceName, string Error = "");

public sealed record UpdateDownloadProgress(string SourceName, string Stage, long BytesRead, long TotalBytes, double Percent);

/// <summary>
/// Checks GitHub Releases latest version and auto-downloads the single-file CampusNetwork.exe.
/// Falls back to repository latest.json and domestic GitHub mirrors (gh-proxy.com / ghproxy.io / ghproxy.net)
/// when GitHub is unreachable, and validates size, PE header and SHA-256 before replacing the exe.
/// </summary>
public static class UpdateService
{
    public const string RepoOwner = "Introduce183";
    public const string RepoName = "campus-network-redial";
    private const string AssetName = "CampusNetwork.exe";
    private const string ApiLatestUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    private const string RawLatestJsonUrl = $"https://raw.githubusercontent.com/{RepoOwner}/{RepoName}/main/latest.json";
    private const string DefaultReleaseUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/latest/download/{AssetName}";

    /// <summary>Tested domestic GitHub release mirrors (prefix style), tried in order after direct GitHub.</summary>
    public static readonly string[] DownloadMirrors =
    {
        "https://gh-proxy.com/",
        "https://ghproxy.io/",
        "https://ghproxy.net/"
    };

    public static readonly (string Name, string Url)[] LatestJsonSources =
    {
        ("GitHub Raw latest.json", RawLatestJsonUrl),
        ("gh-proxy latest.json", "https://gh-proxy.com/" + RawLatestJsonUrl),
        ("jsDelivr latest.json", $"https://cdn.jsdelivr.net/gh/{RepoOwner}/{RepoName}@main/latest.json")
    };

    public static string CurrentVersionText => FormatVersion(GetCurrentVersion());

    public static Version GetCurrentVersion()
    {
        try
        {
            var asm = Assembly.GetEntryAssembly() ?? typeof(UpdateService).Assembly;
            var v = asm.GetName().Version;
            if (v != null) return v;
        }
        catch { }
        return new Version(2, 0, 0, 0);
    }

    public static async Task<UpdateInfo> CheckLatestAsync(Version? currentOverride = null, CancellationToken ct = default)
    {
        var current = currentOverride ?? GetCurrentVersion();
        string currentText = FormatVersion(current);
        var errors = new List<string>();

        // 1. GitHub Releases API (also provides asset SHA-256 digest)
        try
        {
            using var http = CreateClient(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(4));
            using var req = new HttpRequestMessage(HttpMethod.Get, ApiLatestUrl);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var root = doc.RootElement;
            string? tag = GetString(root, "tag_name");
            if (!string.IsNullOrWhiteSpace(tag))
            {
                string? assetUrl = null;
                long size = 0;
                string? sha = null;
                if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in assets.EnumerateArray())
                    {
                        if (string.Equals(GetString(a, "name"), AssetName, StringComparison.OrdinalIgnoreCase))
                        {
                            assetUrl = GetString(a, "browser_download_url");
                            if (a.TryGetProperty("size", out var sz) && sz.TryGetInt64(out long s)) size = s;
                            string? digest = GetString(a, "digest");
                            if (!string.IsNullOrEmpty(digest) && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                            {
                                sha = digest.Substring(7).Trim();
                            }
                            break;
                        }
                    }
                }
                assetUrl ??= $"https://github.com/{RepoOwner}/{RepoName}/releases/download/{tag}/{AssetName}";
                return BuildInfo(current, tag, assetUrl, size, sha, GetString(root, "body"), "GitHub API");
            }
            errors.Add("GitHub API: 无 tag_name");
        }
        catch (Exception ex)
        {
            errors.Add("GitHub API: " + ShortError(ex));
        }

        // 2. latest.json fallbacks (direct raw -> gh-proxy -> jsDelivr)
        foreach (var (name, url) in LatestJsonSources)
        {
            try
            {
                using var http = CreateClient(TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(5));
                using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                var root = doc.RootElement;
                string? tag = GetString(root, "tag") ?? GetString(root, "version");
                if (!string.IsNullOrWhiteSpace(tag))
                {
                    if (!tag.StartsWith('v') && char.IsDigit(tag[0])) tag = "v" + tag;
                    string? assetUrl = GetString(root, "url");
                    long size = 0;
                    if (root.TryGetProperty("size", out var sz) && sz.TryGetInt64(out long s)) size = s;
                    string? sha = GetString(root, "sha256");
                    if (!string.IsNullOrEmpty(sha) && sha.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    {
                        sha = sha.Substring(7).Trim();
                    }
                    return BuildInfo(current, tag, assetUrl ?? DefaultReleaseUrl, size, sha, GetString(root, "notes"), name);
                }
                errors.Add($"{name}: 无 version/tag 字段");
            }
            catch (Exception ex)
            {
                errors.Add($"{name}: " + ShortError(ex));
            }
        }

        return new UpdateInfo(false, currentText, null, null, 0, null, null, null, string.Join("；", errors));
    }

    public static async Task<UpdateDownloadOutcome> DownloadAsync(
        UpdateInfo info,
        Action<string>? onProgress = null,
        CancellationToken ct = default,
        Action<UpdateDownloadProgress>? onDetailedProgress = null)
    {
        if (!info.HasUpdate || string.IsNullOrWhiteSpace(info.AssetUrl))
        {
            return new UpdateDownloadOutcome(null, string.Empty, "没有可下载的更新地址");
        }

        string updateDir = GetUpdateDir();
        Directory.CreateDirectory(updateDir);
        string tempPath = Path.Combine(updateDir, AssetName + ".download");
        var errors = new List<string>();
        var candidates = BuildDownloadCandidates(info.AssetUrl);

        foreach (var (name, url) in candidates)
        {
            bool isDirectGitHub = name == "GitHub 直连";
            TimeSpan totalTimeout = isDirectGitHub ? TimeSpan.FromSeconds(12) : TimeSpan.FromSeconds(75);
            TimeSpan connectTimeout = isDirectGitHub ? TimeSpan.FromSeconds(4) : TimeSpan.FromSeconds(6);
            try
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }

                onProgress?.Invoke($"正在下载 v{info.LatestVersion}（{name}）…");
                onDetailedProgress?.Invoke(new UpdateDownloadProgress(name, "connecting", 0, info.ExpectedSize, 0));
                using var http = CreateClient(totalTimeout, connectTimeout);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Accept.ParseAdd("application/octet-stream");
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                long contentTotal = resp.Content.Headers.ContentLength ?? info.ExpectedSize;
                long totalRead = 0;
                int lastPct = -1;
                long lastDetailTick = 0;
                onDetailedProgress?.Invoke(new UpdateDownloadProgress(name, "downloading", 0, contentTotal, 0));
                await using (var netStream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
                await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                {
                    var buffer = new byte[65536];
                    int read;
                    while ((read = await netStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cts.Token).ConfigureAwait(false)) > 0)
                    {
                        await fs.WriteAsync(buffer.AsMemory(0, read), cts.Token).ConfigureAwait(false);
                        totalRead += read;
                        if (contentTotal > 0)
                        {
                            double pctExact = Math.Clamp(totalRead * 100.0 / contentTotal, 0.0, 100.0);
                            int pct = (int)pctExact;
                            if (pct >= lastPct + 10 && pct < 100)
                            {
                                lastPct = pct;
                                onProgress?.Invoke($"正在下载 v{info.LatestVersion}（{name}）{pct}%…");
                            }
                            long now = Environment.TickCount64;
                            if (onDetailedProgress != null && (now - lastDetailTick >= 80 || totalRead >= contentTotal))
                            {
                                lastDetailTick = now;
                                onDetailedProgress(new UpdateDownloadProgress(name, "downloading", totalRead, contentTotal, pctExact));
                            }
                        }
                        else if (onDetailedProgress != null)
                        {
                            long now = Environment.TickCount64;
                            if (now - lastDetailTick >= 120)
                            {
                                lastDetailTick = now;
                                onDetailedProgress(new UpdateDownloadProgress(name, "downloading", totalRead, 0, 0));
                            }
                        }
                    }
                    await fs.FlushAsync(cts.Token).ConfigureAwait(false);
                }

                onDetailedProgress?.Invoke(new UpdateDownloadProgress(name, "verifying", totalRead, contentTotal, 100));
                string? verifyError = await ValidateDownloadedExeAsync(tempPath, totalRead, info.ExpectedSize, info.Sha256Hex, ct).ConfigureAwait(false);
                if (verifyError != null)
                {
                    errors.Add($"{name}: {verifyError}");
                    try { File.Delete(tempPath); } catch { }
                    continue;
                }

                onProgress?.Invoke($"更新 v{info.LatestVersion} 已下载并通过校验（{name}）");
                return new UpdateDownloadOutcome(tempPath, name);
            }
            catch (Exception ex)
            {
                errors.Add($"{name}: {ShortError(ex)}");
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        return new UpdateDownloadOutcome(null, string.Empty, string.Join("；", errors));
    }

    public static string? ResolveTargetExePath()
    {
        try
        {
            string? procPath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(procPath) &&
                Path.GetFileName(procPath).Equals(AssetName, StringComparison.OrdinalIgnoreCase))
            {
                return procPath;
            }
            string baseExe = Path.Combine(AppContext.BaseDirectory, AssetName);
            if (File.Exists(baseExe)) return baseExe;
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Spawns a hidden PowerShell helper that waits for the current process to exit, replaces
    /// the running exe atomically (retrying while the file lock clears), then relaunches it.
    /// </summary>
    public static void LaunchUpdater(string newExePath, string targetExePath)
    {
        string updateDir = Path.GetDirectoryName(newExePath) ?? GetUpdateDir();
        Directory.CreateDirectory(updateDir);
        string scriptPath = Path.Combine(updateDir, "apply_update.ps1");

        const string script = """
            param([int]$WaitPid, [string]$NewExe, [string]$TargetExe)
            try { Wait-Process -Id $WaitPid -Timeout 30 -ErrorAction SilentlyContinue } catch {}
            Start-Sleep -Milliseconds 400
            $ok = $false
            for ($i = 0; $i -lt 30; $i++) {
                try {
                    Move-Item -LiteralPath $NewExe -Destination $TargetExe -Force -ErrorAction Stop
                    $ok = $true
                    break
                } catch {
                    Start-Sleep -Milliseconds 300
                }
            }
            if ($ok) {
                try { Start-Process -FilePath $TargetExe -WorkingDirectory (Split-Path -Parent $TargetExe) } catch {}
            } else {
                try { Start-Process -FilePath $NewExe -WorkingDirectory (Split-Path -Parent $NewExe) } catch {}
            }
            Start-Sleep -Milliseconds 800
            Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue
            """;

        File.WriteAllText(scriptPath, script, new UTF8Encoding(true));

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\" -WaitPid {Environment.ProcessId} -NewExe \"{newExePath}\" -TargetExe \"{targetExePath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        var proc = Process.Start(psi);
        if (proc == null) throw new InvalidOperationException("无法启动更新替换进程");
    }

    private static List<(string Name, string Url)> BuildDownloadCandidates(string assetUrl)
    {
        var list = new List<(string Name, string Url)>();
        void Add(string name, string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            if (list.Any(c => string.Equals(c.Url, url, StringComparison.OrdinalIgnoreCase))) return;
            list.Add((name, url));
        }

        string firstLabel = Uri.TryCreate(assetUrl, UriKind.Absolute, out var firstUri)
            ? (firstUri.Host.Contains("github.com", StringComparison.OrdinalIgnoreCase) ? "GitHub 直连" : firstUri.Host)
            : "直连";
        Add(firstLabel, assetUrl);
        if (assetUrl.Contains("github.com/", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string mirror in DownloadMirrors)
            {
                string host = Uri.TryCreate(mirror, UriKind.Absolute, out var u) ? u.Host : mirror;
                Add(host, mirror + assetUrl);
            }
        }
        return list;
    }

    private static async Task<string?> ValidateDownloadedExeAsync(
        string path, long actualSize, long expectedSize, string? expectedSha256, CancellationToken ct)
    {
        if (actualSize < 1_000_000)
            return $"文件过小（{actualSize} B）";

        if (expectedSize > 0 && actualSize != expectedSize)
            return $"大小不匹配（{actualSize} != {expectedSize}）";

        try
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            var header = new byte[2];
            int n = await fs.ReadAsync(header.AsMemory(0, 2), ct).ConfigureAwait(false);
            if (n < 2 || header[0] != (byte)'M' || header[1] != (byte)'Z')
                return "不是有效的 Windows 可执行文件（缺少 MZ 头）";
        }
        catch (Exception ex)
        {
            return "读取文件失败：" + ShortError(ex);
        }

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            try
            {
                await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                byte[] hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
                string actual = Convert.ToHexString(hash);
                if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    return "SHA-256 校验失败";
            }
            catch (Exception ex)
            {
                return "SHA-256 校验异常：" + ShortError(ex);
            }
        }

        return null;
    }

    private static UpdateInfo BuildInfo(
        Version current, string tag, string? assetUrl, long size, string? sha, string? notes, string sourceName)
    {
        string currentText = FormatVersion(current);
        string cleanTag = tag.Trim();
        string versionPart = cleanTag.StartsWith('v') || cleanTag.StartsWith('V') ? cleanTag.Substring(1) : cleanTag;
        int dash = versionPart.IndexOf('-');
        if (dash >= 0) versionPart = versionPart.Substring(0, dash);

        if (!Version.TryParse(versionPart, out var remote))
        {
            return new UpdateInfo(false, currentText, null, null, 0, null, null, sourceName, $"无法解析版本号：{tag}");
        }

        string latestText = FormatVersion(remote);
        bool hasUpdate = remote > current;
        return new UpdateInfo(hasUpdate, currentText, latestText, assetUrl, size, sha, notes, sourceName);
    }

    private static string FormatVersion(Version v)
    {
        int build = v.Build >= 0 ? v.Build : 0;
        return $"{v.Major}.{Math.Max(0, v.Minor)}.{build}";
    }

    private static HttpClient CreateClient(TimeSpan timeout, TimeSpan connectTimeout)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            ConnectTimeout = connectTimeout
        };
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"CampusNetworkRedial/{CurrentVersionText}");
        client.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        return client;
    }

    public static string GetUpdateDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CampusNetworkRedial", "update");

    private static string? GetString(JsonElement el, string name)
    {
        if (el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String)
        {
            return p.GetString();
        }
        return null;
    }

    private static string ShortError(Exception ex)
    {
        if (ex is OperationCanceledException) return "超时";
        if (ex is HttpRequestException hre && hre.InnerException != null) return hre.InnerException.Message;
        return ex.Message.Split('\n', '\r')[0];
    }
}
