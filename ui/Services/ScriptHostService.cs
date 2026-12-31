using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CampusNetwork.Models;

namespace CampusNetwork.Services;

public sealed class ScriptHostService : IDisposable
{
    public const string AppDirName = "CampusNetworkRedial";
    public const string ResourcePrefix = "scripts.";
    public const string VersionFile = ".version";
    public const string GuiMutexName = @"Local\CampusNetworkRedialGui";
    public const string ExtractMutexName = @"Local\CampusNetworkRedialExtract";
    public const string ManagerMutexName = @"Local\CampusNetworkPath";
    public const string RedialMutexName = @"Local\CampusNetworkRedialWorker";
    public const string WindowTitle = "校园网网络管理器";

    private readonly Encoding _childEncoding;
    private readonly string _psExe;
    private readonly string _rasdialExe;
    private readonly string _taskkillExe;
    private readonly string _curlExe;

    private Process? _redialProc;
    private string? _redialOutFile;
    private string? _redialErrFile;
    private string? _redialStdinFile;
    private long _outByteOffset;
    private long _errByteOffset;
    private Decoder? _outDecoder;
    private Decoder? _errDecoder;
    private string _outLineBuf = string.Empty;
    private string _errLineBuf = string.Empty;
    private bool _redialDone;
    private bool _watchNoticeShown;
    private bool _keepWatching;
    private int _redialAttempts;
    private int _redialCycleAttempt;
    private DateTime? _redialStartedAt;
    private string _redialAllText = string.Empty;

    public string ScriptsDir { get; }
    public string LogDir { get; }
    public string StatusFile { get; }
    public string StopFile { get; }
    public string UiLogFile { get; }
    public string EnginePath => Path.Combine(ScriptsDir, "Switch-NetworkPath.ps1");
    public string RedialPath => Path.Combine(ScriptsDir, "Redial-UntilCampusReady.ps1");
    public string AutoStartPath => Path.Combine(ScriptsDir, "Set-AutoStart.ps1");
    public string BothExitsPath => Path.Combine(ScriptsDir, "Test-BothExits.ps1");
    public string IconPath => Path.Combine(ScriptsDir, "app.ico");

    public bool IsRedialLocalRunning => _redialProc != null && !SafeHasExited(_redialProc);
    public int RedialAttempts => _redialAttempts;
    public DateTime? RedialStartedAt => _redialStartedAt;
    public bool KeepWatching => _keepWatching;

    public event Action<string, LogLevel>? LogEmitted;
    public event Action? RedialStateChanged;

    public ScriptHostService(string scriptsDir)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _childEncoding = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage);

        ScriptsDir = scriptsDir;
        LogDir = Path.Combine(scriptsDir, "logs");
        Directory.CreateDirectory(LogDir);
        StatusFile = Path.Combine(LogDir, "status.json");
        StopFile = Path.Combine(LogDir, "stop.req");
        UiLogFile = Path.Combine(LogDir, "ui.log");

        string sys = Environment.SystemDirectory;
        _psExe = File.Exists(Path.Combine(sys, @"WindowsPowerShell\v1.0\powershell.exe"))
            ? Path.Combine(sys, @"WindowsPowerShell\v1.0\powershell.exe")
            : "powershell.exe";
        _rasdialExe = File.Exists(Path.Combine(sys, "rasdial.exe")) ? Path.Combine(sys, "rasdial.exe") : "rasdial.exe";
        _taskkillExe = File.Exists(Path.Combine(sys, "taskkill.exe")) ? Path.Combine(sys, "taskkill.exe") : "taskkill.exe";
        _curlExe = File.Exists(Path.Combine(sys, "curl.exe")) ? Path.Combine(sys, "curl.exe") : "curl.exe";
    }

    public static string DefaultExtractDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppDirName, "scripts");

    public static string ExtractEmbeddedScripts(string dir, bool force)
    {
        var scripts = ReadEmbeddedScripts();
        using var mutex = new Mutex(false, ExtractMutexName);
        bool held = false;
        try
        {
            try { held = mutex.WaitOne(TimeSpan.FromSeconds(30)); }
            catch (AbandonedMutexException) { held = true; }
            if (!held) throw new InvalidOperationException("另一个实例正在准备脚本，稍后再试。");

            Directory.CreateDirectory(dir);
            if (!force && IsUpToDate(dir, scripts)) return dir;

            foreach (var kv in scripts)
            {
                string path = Path.Combine(dir, kv.Key);
                if (File.Exists(path))
                {
                    try { File.SetAttributes(path, FileAttributes.Normal); } catch { }
                }
                File.WriteAllBytes(path, kv.Value);
                try { File.SetAttributes(path, FileAttributes.ReadOnly); } catch { }
            }
            File.WriteAllText(Path.Combine(dir, VersionFile), VersionOf(scripts), Encoding.ASCII);
            return dir;
        }
        finally
        {
            if (held) { try { mutex.ReleaseMutex(); } catch { } }
        }
    }

    private static Dictionary<string, byte[]> ReadEmbeddedScripts()
    {
        var asm = Assembly.GetExecutingAssembly();
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (string full in asm.GetManifestResourceNames())
        {
            if (!full.StartsWith(ResourcePrefix, StringComparison.Ordinal)) continue;
            using var s = asm.GetManifestResourceStream(full);
            if (s == null) continue;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            map[full.Substring(ResourcePrefix.Length)] = ms.ToArray();
        }
        if (map.Count == 0)
            throw new InvalidOperationException("exe 内未找到任何内嵌脚本资源，请重新运行 build.ps1。");
        return map;
    }

    private static string HashOf(byte[] data)
    {
        byte[] h = SHA256.HashData(data);
        var sb = new StringBuilder(16);
        for (int i = 0; i < 8; i++) sb.Append(h[i].ToString("x2"));
        return sb.ToString();
    }

    private static string VersionOf(Dictionary<string, byte[]> scripts)
    {
        var sb = new StringBuilder();
        foreach (string name in scripts.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            sb.Append(name).Append(':').Append(HashOf(scripts[name])).Append(';');
        }
        return HashOf(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    private static bool IsUpToDate(string dir, Dictionary<string, byte[]> scripts)
    {
        foreach (var kv in scripts)
        {
            string path = Path.Combine(dir, kv.Key);
            if (!File.Exists(path)) return false;
            try
            {
                if (HashOf(File.ReadAllBytes(path)) != HashOf(kv.Value)) return false;
            }
            catch { return false; }
        }
        return true;
    }

    public static bool IsMutexHeldElsewhere(string name)
    {
        try
        {
            if (!Mutex.TryOpenExisting(name, out var existing)) return false;
            using (existing)
            {
                bool acquired = false;
                try
                {
                    acquired = existing.WaitOne(0);
                    return !acquired;
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                    return false;
                }
                finally
                {
                    if (acquired) { try { existing.ReleaseMutex(); } catch { } }
                }
            }
        }
        catch
        {
            return false;
        }
    }

    public bool TestManagerRunning() => IsMutexHeldElsewhere(ManagerMutexName);

    public bool TestRedialRunning() => IsRedialLocalRunning || IsMutexHeldElsewhere(RedialMutexName);

    public void AppendUiLogDisk(string text)
    {
        try
        {
            if (File.Exists(UiLogFile) && new FileInfo(UiLogFile).Length > 256 * 1024)
            {
                File.Move(UiLogFile, Path.Combine(LogDir, "ui.log.1"), true);
            }
            File.AppendAllText(UiLogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}{Environment.NewLine}", new UTF8Encoding(false));
        }
        catch { }
    }

    private void EmitLog(string text, LogLevel level = LogLevel.Normal)
    {
        AppendUiLogDisk(text);
        LogEmitted?.Invoke(text, level);
    }

    public static string FormatArg(string arg)
    {
        if (string.IsNullOrEmpty(arg)) return "\"\"";
        string escaped = Regex.Replace(arg, @"(\\*)" + "\"", "$1$1\\\"");
        escaped = Regex.Replace(escaped, @"(\\+)$", "$1$1");
        return "\"" + escaped + "\"";
    }

    private void StopProcessTree(Process? proc)
    {
        if (proc == null) return;
        int? pid = null;
        try { pid = proc.Id; } catch { }
        if (pid.HasValue)
        {
            try
            {
                using var tk = Process.Start(new ProcessStartInfo
                {
                    FileName = _taskkillExe,
                    Arguments = $"/PID {pid.Value} /T /F",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                tk?.WaitForExit(5000);
            }
            catch { }
        }
        try { if (!proc.HasExited) proc.Kill(); } catch { }
    }

    public Task<ProcessRunResult> RunPowerShellAsync(string[] targetArgs, int timeoutSeconds = 60, CancellationToken ct = default)
    {
        var all = new List<string> { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File" };
        all.AddRange(targetArgs);
        return RunProcessAsync(_psExe, all.ToArray(), timeoutSeconds, ct);
    }

    public Task<ProcessRunResult> RunProcessAsync(string filePath, string[] args, int timeoutSeconds = 60, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var psi = new ProcessStartInfo
            {
                FileName = filePath,
                Arguments = string.Join(" ", args.Select(FormatArg)),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardOutputEncoding = _childEncoding,
                StandardErrorEncoding = _childEncoding,
                WorkingDirectory = ScriptsDir
            };

            using var proc = new Process { StartInfo = psi };
            proc.Start();
            try { proc.StandardInput.Close(); } catch { }

            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();

            using var reg = ct.Register(() => StopProcessTree(proc));
            bool exited = proc.WaitForExit(timeoutSeconds * 1000);
            if (!exited)
            {
                StopProcessTree(proc);
                try { proc.WaitForExit(2000); } catch { }
            }

            string stdOut = outTask.Wait(3000) ? outTask.Result : string.Empty;
            string stdErr = errTask.Wait(3000) ? errTask.Result : string.Empty;
            int exitCode = exited ? proc.ExitCode : -1;

            return new ProcessRunResult
            {
                ExitCode = exitCode,
                TimedOut = !exited,
                Output = stdOut,
                Error = stdErr
            };
        }, ct);
    }

    // --- Game Mode ---

    public async Task<(string Status, string Message)> StartGameModeAsync(NetworkStatusSnapshot? latestStatus)
    {
        if (TestManagerRunning()) return ("already", "游戏模式已经在运行。");
        if (TestRedialRunning()) return ("redial-running", "正常重拨模式正在运行，请先停止它。");
        if (latestStatus == null || !latestStatus.WifiAlive) return ("no-wifi", "Wi-Fi（热点）当前不可用。");

        try { if (File.Exists(StopFile)) File.Delete(StopFile); } catch { }

        var psi = new ProcessStartInfo
        {
            FileName = _psExe,
            Arguments = string.Join(" ", new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", EnginePath }.Select(FormatArg)),
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = ScriptsDir
        };

        var proc = Process.Start(psi);
        if (proc == null) return ("start-failed", "未能启动游戏模式后台进程。");

        for (int i = 0; i < 20; i++)
        {
            if (TestManagerRunning()) return ("started", "游戏模式已开启（后台常驻，自动双出口切换）。");
            if (SafeHasExited(proc)) return ("start-failed", $"游戏模式启动后立即退出（退出码 {proc.ExitCode}），请查看 logs\\network-path.log。");
            await Task.Delay(250).ConfigureAwait(false);
        }

        return TestManagerRunning()
            ? ("started", "游戏模式已开启（后台常驻，自动双出口切换）。")
            : ("start-failed", "游戏模式进程已拉起但 5 秒内未就绪，请检查日志。");
    }

    public async Task<string> StopGameModeAsync()
    {
        if (!TestManagerRunning()) return "not-running";
        WriteStopRequest();

        for (int i = 0; i < 60; i++)
        {
            if (!TestManagerRunning()) return "stopped";
            if (!File.Exists(StopFile)) WriteStopRequest();
            await Task.Delay(500).ConfigureAwait(false);
        }
        return TestManagerRunning() ? "timeout" : "stopped";
    }

    private void WriteStopRequest()
    {
        try { File.WriteAllText(StopFile, DateTime.Now.ToString("s"), Encoding.ASCII); } catch { }
    }

    // --- Redial Mode ---

    public (string Status, string Message) StartRedial(bool highBandwidth, bool keepWatching)
    {
        if (TestRedialRunning()) return ("already", "重拨模式已经在运行。");
        if (TestManagerRunning()) return ("game-running", "游戏模式正在运行，请先关闭游戏模式。");

        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        _redialOutFile = Path.Combine(LogDir, $"redial-{stamp}.out.txt");
        _redialErrFile = Path.Combine(LogDir, $"redial-{stamp}.err.txt");
        _redialStdinFile = Path.Combine(Path.GetTempPath(), $"redial-{stamp}.in.txt");
        _keepWatching = keepWatching && !highBandwidth;
        _watchNoticeShown = false;
        _redialDone = false;
        _redialAttempts = 0;
        _redialCycleAttempt = 0;
        _redialStartedAt = DateTime.Now;
        _redialAllText = string.Empty;
        _outByteOffset = 0;
        _errByteOffset = 0;
        _outDecoder = _childEncoding.GetDecoder();
        _errDecoder = _childEncoding.GetDecoder();
        _outLineBuf = string.Empty;
        _errLineBuf = string.Empty;

        if (_keepWatching)
        {
            var sb = new StringBuilder(20000 * 3);
            for (int i = 0; i < 20000; i++) sb.Append("y\r\n");
            File.WriteAllText(_redialStdinFile, sb.ToString(), Encoding.ASCII);
        }
        else
        {
            File.WriteAllText(_redialStdinFile, string.Empty, Encoding.ASCII);
        }

        // Launch via cmd redirection so stdin/stdout/stderr stream to files cleanly just like PS UI
        var psArgs = new List<string> { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", RedialPath };
        if (highBandwidth) psArgs.Add("-HighBandwidthMode");

        string cmdLine = $"\"{_psExe}\" {string.Join(" ", psArgs.Select(FormatArg))} < \"{_redialStdinFile}\" > \"{_redialOutFile}\" 2> \"{_redialErrFile}\"";
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = $"/d /c \"{cmdLine}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = ScriptsDir
        };

        _redialProc = Process.Start(psi);
        if (_redialProc == null)
        {
            CleanupRedialStdin();
            return ("failed", "未能启动重拨进程。");
        }

        string modeLabel = highBandwidth ? "高速模式 >150 Mbps" : (_keepWatching ? "普通重拨 · 继续盯着" : "普通重拨 · 一次性");
        EmitLog($"重拨模式已启动（{modeLabel}，pid={_redialProc.Id}）。", LogLevel.Highlight);
        RedialStateChanged?.Invoke();
        return ("started", "已启动");
    }

    public async Task<string> StopRedialAsync(string reason, NetworkStatusSnapshot? currentStatus)
    {
        if (!IsRedialLocalRunning)
        {
            CleanupRedialStdin();
            return "not-running";
        }

        await Task.Run(() =>
        {
            StopProcessTree(_redialProc);
            for (int i = 0; i < 20; i++)
            {
                if (SafeHasExited(_redialProc)) break;
                Thread.Sleep(150);
            }
        }).ConfigureAwait(false);

        _redialDone = true;
        CleanupRedialStdin();
        EmitLog($"重拨模式已停止（{reason}）。", LogLevel.Highlight);

        // If stopped mid-disconnect, reconnect dialup automatically
        if (currentStatus != null && !currentStatus.DialConnected && !string.IsNullOrEmpty(currentStatus.DialName))
        {
            EmitLog($"检测到拨号已断开，自动补拨：{currentStatus.DialName}", LogLevel.Warning);
            var r = await RunProcessAsync(_rasdialExe, [currentStatus.DialName], 45).ConfigureAwait(false);
            EmitLog(r.ExitCode == 0 ? "  补拨成功。" : $"  补拨失败（退出码 {r.ExitCode}）。", r.ExitCode == 0 ? LogLevel.Success : LogLevel.Warning);
        }

        RedialStateChanged?.Invoke();
        return "stopped";
    }

    public void PollRedialOutput()
    {
        if (string.IsNullOrEmpty(_redialOutFile)) return;

        ReadNewLines(_redialOutFile, ref _outByteOffset, ref _outDecoder, ref _outLineBuf, "重拨", false);
        if (!string.IsNullOrEmpty(_redialErrFile))
        {
            ReadNewLines(_redialErrFile, ref _errByteOffset, ref _errDecoder, ref _errLineBuf, "重拨!", true);
        }

        bool running = IsRedialLocalRunning;
        if (running && _keepWatching && !_watchNoticeShown && _redialAllText.Contains("好了喵"))
        {
            _watchNoticeShown = true;
            EmitLog("重拨模式：已拿到好出口，正按「继续盯着」定期复检（变坏自动重拨）。", LogLevel.Success);
        }
        if (running && !_keepWatching && _redialAllText.Contains("好了喵"))
        {
            StopProcessTree(_redialProc);
            running = false;
        }

        if (!running && !_redialDone)
        {
            _redialDone = true;
            // Final drain
            ReadNewLines(_redialOutFile, ref _outByteOffset, ref _outDecoder, ref _outLineBuf, "重拨", false, flushTail: true);
            if (!string.IsNullOrEmpty(_redialErrFile))
            {
                ReadNewLines(_redialErrFile, ref _errByteOffset, ref _errDecoder, ref _errLineBuf, "重拨!", true, flushTail: true);
            }

            if (_redialAllText.Contains("好了喵") || _redialAllText.Contains("已达到 150 Mbps 目标") || _redialAllText.Contains("Good campus-network exit found"))
            {
                EmitLog("重拨完成：已确认拿到好出口。", LogLevel.Success);
            }
            else
            {
                int code = _redialProc != null && SafeHasExited(_redialProc) ? _redialProc.ExitCode : -1;
                EmitLog($"重拨进程已结束（退出码 {code}）。", code == 0 ? LogLevel.Highlight : LogLevel.Warning);
            }

            CleanupRedialStdin();
            _redialOutFile = null;
            _redialErrFile = null;
            RedialStateChanged?.Invoke();
        }
    }

    private void ReadNewLines(string path, ref long byteOffset, ref Decoder? decoder, ref string lineBuf, string tag, bool isErr, bool flushTail = false)
    {
        if (!File.Exists(path)) return;
        string chunk = string.Empty;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < byteOffset)
            {
                byteOffset = 0;
                decoder = _childEncoding.GetDecoder();
                lineBuf = string.Empty;
            }
            long avail = fs.Length - byteOffset;
            if (avail > 0)
            {
                fs.Seek(byteOffset, SeekOrigin.Begin);
                int toRead = (int)Math.Min(avail, 256 * 1024);
                byte[] buf = new byte[toRead];
                int read = fs.Read(buf, 0, toRead);
                byteOffset += read;
                decoder ??= _childEncoding.GetDecoder();
                char[] chars = new char[_childEncoding.GetMaxCharCount(read) + 4];
                int charCount = decoder.GetChars(buf, 0, read, chars, 0, flushTail);
                chunk = new string(chars, 0, charCount);
            }
        }
        catch
        {
            return;
        }

        if (string.IsNullOrEmpty(chunk) && (!flushTail || string.IsNullOrEmpty(lineBuf))) return;

        string combined = lineBuf + chunk;
        var lines = new List<string>();
        int start = 0;
        for (int i = 0; i < combined.Length; i++)
        {
            if (combined[i] == '\n')
            {
                lines.Add(combined.Substring(start, i - start).TrimEnd('\r'));
                start = i + 1;
            }
        }
        lineBuf = combined.Substring(start);
        if (flushTail && !string.IsNullOrEmpty(lineBuf))
        {
            lines.Add(lineBuf.TrimEnd('\r'));
            lineBuf = string.Empty;
        }

        foreach (string line in lines)
        {
            string t = line.TrimEnd();
            if (string.IsNullOrWhiteSpace(t)) continue;

            if (!isErr)
            {
                _redialAllText += t + "\n";
                if (_redialAllText.Length > 32768) _redialAllText = _redialAllText.Substring(_redialAllText.Length - 16384);

                var m = Regex.Match(t, @"(?:Attempt\s+(\d+)|第\s*(\d+)\s*次连接尝试)");
                if (m.Success)
                {
                    int v = int.Parse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
                    if (_keepWatching)
                    {
                        if (v <= _redialCycleAttempt || _redialCycleAttempt == 0) _redialAttempts++;
                        else _redialAttempts += (v - _redialCycleAttempt);
                        _redialCycleAttempt = v;
                    }
                    else if (v > _redialAttempts)
                    {
                        _redialAttempts = v;
                    }
                    RedialStateChanged?.Invoke();
                }
                if (t.Contains("好了喵")) _redialCycleAttempt = 0;
            }

            // Keep probe tables out of UI log (still saved in logs\redial-*.out.txt)
            if (Regex.IsMatch(t, @"^\s*y\s*$")) continue;
            if (Regex.IsMatch(t, @"^\s*Try\s+Url\b")) continue;
            if (Regex.IsMatch(t, @"^\s*-{2,}\s+-{2,}")) continue;
            if (Regex.IsMatch(t, @"^\s*\d+\s+https?://")) continue;
            if (t.Contains("Campus exit probe passed")) continue;
            if (t.Contains("测速结果：")) continue;

            var lvl = isErr ? LogLevel.Error
                : (t.Contains("好了喵") || t.Contains("已达到 150 Mbps")) ? LogLevel.Success
                : (t.Contains("失败") || t.Contains("throttled") || t.Contains("限速")) ? LogLevel.Warning
                : LogLevel.Normal;
            EmitLog($"[{tag}] {t}", lvl);
        }
    }

    public void CleanupRedialStdin()
    {
        if (string.IsNullOrEmpty(_redialStdinFile)) return;
        try { if (File.Exists(_redialStdinFile)) File.Delete(_redialStdinFile); } catch { }
        _redialStdinFile = null;
    }

    // --- One-shot async actions ---

    public async Task<string> ProbeCarrierEvidenceAsync(NetworkStatusSnapshot snap, CancellationToken ct = default)
    {
        string localIp = await QueryCurlLocalIpAsync("https://abvolcapi.douyucdn.cn/", 4, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(localIp))
            localIp = await QueryCurlLocalIpAsync("https://www.baidu.com/", 3, ct).ConfigureAwait(false);

        if (string.IsNullOrEmpty(localIp)) return "行为探测未拿到源地址（可能超时）";
        if (!string.IsNullOrEmpty(snap.DialIp) && localIp == snap.DialIp) return $"实际源地址 {localIp}（校园网拨号 ✓）";
        if (!string.IsNullOrEmpty(snap.WifiIp) && localIp == snap.WifiIp)
        {
            string wifiLabel = snap.IsCampusWifi
                ? (string.IsNullOrEmpty(snap.WifiSsid) ? "校园网 Wi-Fi" : $"校园网 Wi-Fi · {snap.WifiSsid}")
                : (string.IsNullOrEmpty(snap.WifiSsid) ? "Wi-Fi 热点" : $"Wi-Fi 热点 · {snap.WifiSsid}");
            return $"实际源地址 {localIp}（{wifiLabel} ✓）";
        }
        return $"实际源地址 {localIp}（其它接口）";
    }

    private async Task<string> QueryCurlLocalIpAsync(string url, int maxTimeSec, CancellationToken ct)
    {
        var r = await RunProcessAsync(_curlExe,
            ["-s", "-4", "--noproxy", "*", "--max-time", maxTimeSec.ToString(), "-o", "NUL", "--write-out", "%{http_code}|%{local_ip}", url],
            maxTimeSec + 4, ct).ConfigureAwait(false);
        string[] parts = r.Output.Trim().Split('|');
        return parts.Length >= 2 ? parts[1].Trim() : string.Empty;
    }

    public async Task<(bool Ok, string Summary)> RestoreDialPriorityAsync(CancellationToken ct = default)
    {
        var r = await RunPowerShellAsync([EnginePath, "-RestoreDialPriority"], 180, ct).ConfigureAwait(false);
        string[] lines = r.Output.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        string? pick = lines.LastOrDefault(l => Regex.IsMatch(l, @"还原|已是|失败|重连|补拨|默认网关|目标"))
                       ?? lines.LastOrDefault();
        bool ok = !r.TimedOut && r.ExitCode == 0;
        string summary = r.TimedOut ? "超时（180s）" : (pick?.Trim() ?? $"退出码 {r.ExitCode}");
        return (ok, summary);
    }

    public async Task<(BothExitsResult? Result, string RawOutput, string RawError, int ExitCode)> TestBothExitsAsync(CancellationToken ct = default)
    {
        var r = await RunPowerShellAsync([BothExitsPath, "-Once", "-Json"], 240, ct).ConfigureAwait(false);
        if (r.TimedOut || string.IsNullOrWhiteSpace(r.Output))
        {
            return (null, r.Output, r.TimedOut ? "测速超时（240s）" : r.Error, r.ExitCode);
        }

        try
        {
            using var doc = JsonDocument.Parse(r.Output);
            var root = doc.RootElement;
            var res = new BothExitsResult
            {
                Dial = ParseSide(root.GetProperty("dial")),
                Wifi = ParseSide(root.GetProperty("wifi")),
                Verdict = root.TryGetProperty("verdict", out var v) ? (v.GetString() ?? string.Empty) : string.Empty
            };
            return (res, r.Output, r.Error, r.ExitCode);
        }
        catch
        {
            return (null, r.Output, r.Error, r.ExitCode);
        }
    }

    private static ExitTestSide ParseSide(JsonElement el)
    {
        double? mbps = null;
        if (el.TryGetProperty("mbps", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetDouble(out double d))
            mbps = d;

        return new ExitTestSide
        {
            Ip = el.TryGetProperty("ip", out var ip) ? (ip.GetString() ?? string.Empty) : string.Empty,
            Ok = el.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True,
            Passed = el.TryGetProperty("passed", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0,
            Total = el.TryGetProperty("total", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt32() : 0,
            Mbps = mbps,
            SpeedNote = el.TryGetProperty("speedNote", out var sn) ? (sn.GetString() ?? string.Empty) : string.Empty,
            Egress = el.TryGetProperty("egress", out var eg) ? (eg.GetString() ?? string.Empty) : string.Empty,
            Note = el.TryGetProperty("note", out var nt) ? (nt.GetString() ?? string.Empty) : string.Empty
        };
    }

    public async Task<ProcessRunResult> ToggleDialAsync(string dialName, bool disconnect, CancellationToken ct = default)
    {
        string[] args = disconnect ? [dialName, "/disconnect"] : [dialName];
        return await RunProcessAsync(_rasdialExe, args, 45, ct).ConfigureAwait(false);
    }

    public async Task<bool?> QueryAutoStartAsync(CancellationToken ct = default)
    {
        var r = await RunPowerShellAsync([AutoStartPath, "-StatusJson"], 25, ct).ConfigureAwait(false);
        if (r.TimedOut || string.IsNullOrWhiteSpace(r.Output)) return null;
        try
        {
            using var doc = JsonDocument.Parse(r.Output);
            if (doc.RootElement.TryGetProperty("manager", out var m))
                return m.ValueKind == JsonValueKind.True;
        }
        catch { }
        return null;
    }

    public async Task<(bool Ok, string Message)> SetAutoStartAsync(bool enable, CancellationToken ct = default)
    {
        var r = await RunPowerShellAsync([AutoStartPath, "-ManagerAutostart", enable ? "On" : "Off"], 60, ct).ConfigureAwait(false);
        string? line = r.Output.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        return (!r.TimedOut && r.ExitCode == 0, line?.Trim() ?? $"退出码 {r.ExitCode}");
    }

    private static bool SafeHasExited(Process? p)
    {
        if (p == null) return true;
        try { return p.HasExited; } catch { return true; }
    }

    public void Dispose()
    {
        CleanupRedialStdin();
        try { _redialProc?.Dispose(); } catch { }
    }
}
