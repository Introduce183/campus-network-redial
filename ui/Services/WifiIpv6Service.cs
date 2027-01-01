using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using CampusNetwork.Models;
using Microsoft.Win32;

namespace CampusNetwork.Services;

public sealed record WifiIpv6Snapshot(
    bool WifiConnected,
    string WifiAlias,
    bool Ipv6Supported,
    bool GlobalRegDisabled,
    bool PreferIpv4Reg,
    string GlobalIpv6Address,
    string PrefixSummary,
    bool HasIpv6Gateway)
{
    public bool HasUsableAddress =>
        WifiConnected &&
        Ipv6Supported &&
        !GlobalRegDisabled &&
        !string.IsNullOrEmpty(GlobalIpv6Address) &&
        HasIpv6Gateway;
}

public sealed record Ipv6ProbeOutcome(
    bool Reachable,
    int Passed,
    int Total,
    string Detail);

/// <summary>
/// Fast native IPv6 inspection, one-click WLAN IPv6 enablement, and IPv6-pinned reachability check
/// for the standalone PC "WiFi 模式".
/// </summary>
public static class WifiIpv6Service
{
    private static readonly (string Name, string Url)[] ProbeTargets =
    {
        ("Steam TYO3", "https://cache2-tyo3.steamcontent.com/"),
        ("斗鱼", "https://www.douyu.com/")
    };

    public static WifiIpv6Snapshot InspectLocalWifiIpv6()
    {
        var (globalDisabled, preferIpv4) = ReadTcpip6DisabledFlags();

        NetworkInterface? wifi = null;
        try
        {
            var all = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                .ToList();
            static bool IsVirtual(NetworkInterface n) =>
                n.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase) ||
                n.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                n.Name.StartsWith("本地连接*", StringComparison.OrdinalIgnoreCase) ||
                n.Name.StartsWith("Local Area Connection*", StringComparison.OrdinalIgnoreCase);

            wifi = all.FirstOrDefault(n => !IsVirtual(n) && n.OperationalStatus == OperationalStatus.Up)
                   ?? all.FirstOrDefault(n => !IsVirtual(n))
                   ?? all.FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up)
                   ?? all.FirstOrDefault();
        }
        catch { }

        if (wifi == null)
            return new WifiIpv6Snapshot(false, string.Empty, false, globalDisabled, preferIpv4, string.Empty, string.Empty, false);

        bool connected = wifi.OperationalStatus == OperationalStatus.Up;
        bool ipv6Supported = false;
        string globalV6 = string.Empty;
        bool hasV6Gw = false;

        try
        {
            ipv6Supported = wifi.Supports(NetworkInterfaceComponent.IPv6);
            var ipProps = wifi.GetIPProperties();

            var candidates = ipProps.UnicastAddresses
                .Where(u => u.Address.AddressFamily == AddressFamily.InterNetworkV6 && IsGlobalUnicast(u.Address))
                .ToList();

            // Prefer non-temporary (/64 or /128) global IPv6 address
            var best = candidates.FirstOrDefault(u => u.SuffixOrigin == SuffixOrigin.Random)
                       ?? candidates.FirstOrDefault();
            if (best != null)
                globalV6 = best.Address.ToString();

            hasV6Gw = ipProps.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetworkV6);
        }
        catch { }

        string prefix = FormatPrefixSummary(globalV6);
        return new WifiIpv6Snapshot(connected, wifi.Name, ipv6Supported, globalDisabled, preferIpv4, globalV6, prefix, hasV6Gw);
    }

    public static async Task<Ipv6ProbeOutcome> ProbeIpv6ConnectivityAsync(string? localIpv6, CancellationToken ct = default)
    {
        IPAddress? bindAddr = null;
        if (!string.IsNullOrWhiteSpace(localIpv6) &&
            IPAddress.TryParse(localIpv6, out var parsed) &&
            parsed.AddressFamily == AddressFamily.InterNetworkV6)
        {
            bindAddr = parsed;
        }

        int passed = 0;
        var parts = new List<string>();

        foreach (var (name, url) in ProbeTargets)
        {
            var (ok, note) = await ProbeSingleIpv6Async(url, bindAddr, 3500, ct).ConfigureAwait(false);
            if (ok) passed++;
            parts.Add($"{name}:{note}");
        }

        return new Ipv6ProbeOutcome(passed > 0, passed, ProbeTargets.Length, string.Join(" · ", parts));
    }

    /// <summary>
    /// Attempts to enable IPv6 on the WLAN interface only (never touches Ethernet/PPPoE):
    /// Enable-NetAdapterBinding ms_tcpip6 + RouterDiscovery/Dhcp + ipconfig /renew6.
    /// </summary>
    public static async Task<(WifiIpv6Snapshot Snapshot, Ipv6ProbeOutcome? Probe, string Summary)> TryEnableAndVerifyAsync(
        Action<string, LogLevel>? log = null,
        CancellationToken ct = default)
    {
        var before = InspectLocalWifiIpv6();
        if (string.IsNullOrEmpty(before.WifiAlias))
        {
            return (before, null, "未检测到无线网卡（WLAN）。");
        }

        if (!before.WifiConnected)
        {
            return (before, null, $"无线网卡「{before.WifiAlias}」当前未连接 Wi-Fi。");
        }

        if (before.GlobalRegDisabled)
        {
            log?.Invoke("检测到系统注册表 Tcpip6\\Parameters\\DisabledComponents 全局禁用了 IPv6（需解除并重启系统才能生效）。", LogLevel.Warning);
        }
        else if (before.PreferIpv4Reg)
        {
            log?.Invoke("提示：系统注册表设置了「优先 IPv4」（DisabledComponents 含 0x20），可能影响应用优先使用 IPv6。", LogLevel.Warning);
        }

        if (!before.HasUsableAddress)
        {
            log?.Invoke($"正在尝试在「{before.WifiAlias}」上启用 IPv6 绑定与路由通告（不动有线以太网）…", LogLevel.Highlight);
            string escapedAlias = before.WifiAlias.Replace("'", "''");
            string script =
                $"Enable-NetAdapterBinding -Name '{escapedAlias}' -ComponentID 'ms_tcpip6' -ErrorAction SilentlyContinue; " +
                $"Set-NetIPInterface -InterfaceAlias '{escapedAlias}' -AddressFamily IPv6 -RouterDiscovery Enabled -Dhcp Enabled -ErrorAction SilentlyContinue; " +
                $"netsh interface ipv6 set interface '{escapedAlias}' routerdiscovery=enabled advertise=disabled | Out-Null; " +
                $"ipconfig /renew6 '{escapedAlias}' | Out-Null";

            await RunHiddenPowerShellAsync(script, 12000, ct).ConfigureAwait(false);
            // Allow 2.5s for Router Advertisement (SLAAC) / DHCPv6 prefix to settle
            try { await Task.Delay(2500, ct).ConfigureAwait(false); } catch { }
        }

        var after = InspectLocalWifiIpv6();
        if (!after.HasUsableAddress)
        {
            string reason = after.GlobalRegDisabled
                ? "系统注册表全局禁用了 IPv6"
                : !after.Ipv6Supported
                    ? "网卡 IPv6 协议仍未启用（可能需要管理员权限）"
                    : "已启用 IPv6，但当前 Wi-Fi 未下发公网 IPv6 前缀/网关";
            return (after, null, $"{reason}，可按需开启下方 SNI 分片。");
        }

        log?.Invoke($"已检测到「{after.WifiAlias}」原生 IPv6（{after.PrefixSummary}），正在测试 IPv6 连通性…", LogLevel.Normal);
        var probe = await ProbeIpv6ConnectivityAsync(after.GlobalIpv6Address, ct).ConfigureAwait(false);
        string summary = probe.Reachable
            ? $"IPv6 可用（{after.PrefixSummary}，{probe.Detail}），Steam/直播可直接走原生 IPv6"
            : $"虽有 IPv6 地址（{after.PrefixSummary}）但外网探测未通（{probe.Detail}），建议开启下方 SNI 分片";

        return (after, probe, summary);
    }

    private static async Task<(bool Ok, string Note)> ProbeSingleIpv6Async(string url, IPAddress? bindAddr, int timeoutMs, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromMilliseconds(timeoutMs),
                PooledConnectionLifetime = TimeSpan.Zero,
                ConnectCallback = async (context, token) =>
                {
                    var addrs = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, AddressFamily.InterNetworkV6, token).ConfigureAwait(false);
                    var target = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetworkV6)
                        ?? throw new SocketException((int)SocketError.HostNotFound);

                    var sock = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true
                    };
                    try
                    {
                        if (bindAddr != null)
                            sock.Bind(new IPEndPoint(bindAddr, 0));
                        await sock.ConnectAsync(new IPEndPoint(target, context.DnsEndPoint.Port), token).ConfigureAwait(false);
                        return new NetworkStream(sock, ownsSocket: true);
                    }
                    catch
                    {
                        sock.Dispose();
                        throw;
                    }
                }
            };

            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(timeoutMs) };
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            sw.Stop();
            return (true, $"HTTP {(int)resp.StatusCode} ({sw.ElapsedMilliseconds}ms)");
        }
        catch (Exception)
        {
            sw.Stop();
            return (false, $"不通({sw.ElapsedMilliseconds}ms)");
        }
    }

    private static async Task RunHiddenPowerShellAsync(string command, int timeoutMs, CancellationToken ct)
    {
        string psExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
        if (!File.Exists(psExe)) psExe = "powershell.exe";

        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        var psi = new ProcessStartInfo
        {
            FileName = psExe,
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {encoded}",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi);
        if (proc == null) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        try { await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
        catch
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
        }
    }

    private static (bool GlobalDisabled, bool PreferIpv4) ReadTcpip6DisabledFlags()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters");
            if (key?.GetValue("DisabledComponents") is int val)
            {
                bool disabled = (val & 0xFF) == 0xFF || (val & 0x10) != 0;
                bool preferV4 = (val & 0x20) != 0;
                return (disabled, preferV4);
            }
        }
        catch { }
        return (false, false);
    }

    private static bool IsGlobalUnicast(IPAddress addr)
    {
        if (addr.AddressFamily != AddressFamily.InterNetworkV6) return false;
        if (IPAddress.IsLoopback(addr) || addr.IsIPv6LinkLocal || addr.IsIPv6SiteLocal || addr.IsIPv6Multicast || addr.IsIPv6Teredo)
            return false;
        byte[] b = addr.GetAddressBytes();
        // Exclude ULA (fc00::/7) and unspecified (::)
        if ((b[0] & 0xFE) == 0xFC) return false;
        // Global unicast is 2000::/3
        return (b[0] & 0xE0) == 0x20;
    }

    private static string FormatPrefixSummary(string ipv6)
    {
        if (string.IsNullOrEmpty(ipv6)) return string.Empty;
        string[] parts = ipv6.Split(':');
        if (parts.Length >= 4)
            return $"{parts[0]}:{parts[1]}:{parts[2]}:{parts[3]}::";
        return ipv6;
    }
}
