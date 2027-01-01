using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CampusNetwork.Models;

namespace CampusNetwork.Services;

/// <summary>
/// Ultra-fast in-process Windows network status reader (~10-20ms on a background thread),
/// completely replacing the legacy 8-second synchronous powershell.exe -StatusJson polling loop.
/// Never logs or exposes any PBK credentials; reads only section names and IpPrioritizeRemote.
/// </summary>
public sealed class NativeNetworkStatusService
{
    private readonly string _statusFilePath;
    private DateTime _lastWifiPingUtc = DateTime.MinValue;
    private string _lastWifiPingGateway = string.Empty;
    private bool _lastWifiPingAlive;

    public NativeNetworkStatusService(string statusFilePath)
    {
        _statusFilePath = statusFilePath;
    }

    public async Task<NetworkStatusSnapshot> QueryAsync(bool managerRunning, bool forceWifiPing = false, CancellationToken ct = default)
    {
        // Fast path: when Switch-NetworkPath.ps1 is running, read its live atomic status.json first
        NetworkStatusSnapshot? fromFile = null;
        if (managerRunning)
        {
            fromFile = await Task.Run(TryReadManagerStatusFile, ct).ConfigureAwait(false);
            if (fromFile != null)
            {
                return fromFile;
            }
        }

        // Native in-process query (~5-20ms, zero powershell.exe spawns)
        var snapshot = await Task.Run(() => QueryLocalInterfacesAndRoutes(), ct).ConfigureAwait(false);

        // Async non-blocking Wi-Fi gateway ping (throttled to every 4s unless forced)
        if (!string.IsNullOrEmpty(snapshot.WifiGateway) &&
            string.Equals(snapshot.WifiStatus, "Up", StringComparison.OrdinalIgnoreCase))
        {
            bool cacheValid = !forceWifiPing &&
                              string.Equals(_lastWifiPingGateway, snapshot.WifiGateway, StringComparison.Ordinal) &&
                              (DateTime.UtcNow - _lastWifiPingUtc).TotalSeconds < 4.0;
            if (cacheValid)
            {
                snapshot.WifiAlive = _lastWifiPingAlive;
            }
            else
            {
                bool alive = await PingHostAsync(snapshot.WifiGateway, 900, ct).ConfigureAwait(false);
                _lastWifiPingGateway = snapshot.WifiGateway;
                _lastWifiPingUtc = DateTime.UtcNow;
                _lastWifiPingAlive = alive;
                snapshot.WifiAlive = alive;
            }
        }
        else
        {
            snapshot.WifiAlive = false;
            _lastWifiPingAlive = false;
        }

        return snapshot;
    }

    private NetworkStatusSnapshot? TryReadManagerStatusFile()
    {
        try
        {
            if (!File.Exists(_statusFilePath)) return null;
            using var fs = new FileStream(_statusFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, new UTF8Encoding(false));
            string json = sr.ReadToEnd();
            if (string.IsNullOrWhiteSpace(json)) return null;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var snap = new NetworkStatusSnapshot
            {
                FromManagerFile = true,
                State = GetStr(root, "state", "idle"),
                CurrentPath = GetStr(root, "currentPath", "unknown"),
                DialConnected = GetBool(root, "dialConnected"),
                DialName = GetStr(root, "dialName", string.Empty),
                DialIp = GetStr(root, "dialIp", string.Empty),
                DialHasDefaultRoute = GetBool(root, "dialHasDefaultRoute"),
                ParkSwitch = GetStr(root, "parkSwitch", string.Empty),
                WifiAlive = GetBool(root, "wifiAlive"),
                WifiName = GetStr(root, "wifiName", string.Empty),
                WifiStatus = GetStr(root, "wifiStatus", string.Empty),
                WifiIp = GetStr(root, "wifiIp", string.Empty),
                HealthySeconds = GetInt(root, "healthySeconds"),
                FailCount = GetInt(root, "failCount"),
                LastProbePassed = GetInt(root, "lastProbePassed"),
                LastProbeTotal = GetInt(root, "lastProbeTotal"),
                LastCheckedAt = GetStr(root, "updatedAt", DateTime.Now.ToString("HH:mm:ss"))
            };
            if (snap.WifiAlive || string.Equals(snap.WifiStatus, "Up", StringComparison.OrdinalIgnoreCase))
            {
                snap.WifiSsid = Win32Native.QueryConnectedWifiSsid();
                snap.IsCampusWifi = IsCampusWifiSsid(snap.WifiSsid);
            }
            return snap;
        }
        catch
        {
            return null;
        }
    }

    private static NetworkStatusSnapshot QueryLocalInterfacesAndRoutes()
    {
        var snap = new NetworkStatusSnapshot
        {
            State = "idle",
            LastCheckedAt = DateTime.Now.ToString("HH:mm:ss")
        };

        var nics = NetworkInterface.GetAllNetworkInterfaces();
        var (bestIf, defaultIfs) = Win32Native.QueryIpv4DefaultRoutes();

        // Find active PPP/dial-up interface
        NetworkInterface? pppUp = nics.FirstOrDefault(n =>
            n.NetworkInterfaceType == NetworkInterfaceType.Ppp &&
            n.OperationalStatus == OperationalStatus.Up);

        if (pppUp != null)
        {
            snap.DialConnected = true;
            snap.DialName = pppUp.Name;
            var ipProps = pppUp.GetIPProperties();
            var v4 = ipProps.UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
            snap.DialIp = v4?.Address.ToString() ?? string.Empty;
            var v4Props = SafeGetIpv4Props(ipProps);
            if (v4Props != null)
            {
                uint pppIdx = (uint)v4Props.Index;
                snap.DialHasDefaultRoute = defaultIfs.Contains(pppIdx);
            }
        }

        // Read PBK section names & IpPrioritizeRemote (section-scoped, zero credentials touched)
        var (resolvedDialName, parkVal) = ReadPbkMetadata(snap.DialName);
        if (string.IsNullOrEmpty(snap.DialName))
        {
            snap.DialName = resolvedDialName;
        }
        snap.ParkSwitch = parkVal;

        // Find primary physical Wi-Fi adapter (exclude "Microsoft Wi-Fi Direct Virtual Adapter" / "本地连接* N")
        var wifiCandidates = nics.Where(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211).ToList();
        NetworkInterface? wifi = wifiCandidates.FirstOrDefault(n => !IsVirtualWifiAdapter(n) && n.OperationalStatus == OperationalStatus.Up)
                                 ?? wifiCandidates.FirstOrDefault(n => !IsVirtualWifiAdapter(n))
                                 ?? wifiCandidates.FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up)
                                 ?? wifiCandidates.FirstOrDefault();

        uint? wifiIfIdx = null;
        if (wifi != null)
        {
            snap.WifiName = wifi.Name;
            snap.WifiStatus = wifi.OperationalStatus == OperationalStatus.Up ? "Up" : wifi.OperationalStatus.ToString();
            if (wifi.OperationalStatus == OperationalStatus.Up)
            {
                Guid? wifiGuid = Guid.TryParse(wifi.Id, out var parsedGuid) ? parsedGuid : null;
                snap.WifiSsid = Win32Native.QueryConnectedWifiSsid(wifiGuid);
                snap.IsCampusWifi = IsCampusWifiSsid(snap.WifiSsid);

                var ipProps = wifi.GetIPProperties();
                var v4 = ipProps.UnicastAddresses.FirstOrDefault(a =>
                    a.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal));
                snap.WifiIp = v4?.Address.ToString() ?? string.Empty;
                var gw = ipProps.GatewayAddresses.FirstOrDefault(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.Any.Equals(g.Address));
                snap.WifiGateway = gw?.Address.ToString() ?? string.Empty;
                var v4Props = SafeGetIpv4Props(ipProps);
                if (v4Props != null) wifiIfIdx = (uint)v4Props.Index;
            }
        }

        // Determine winning default path
        uint? pppIfIdx = null;
        if (pppUp != null)
        {
            var v4Props = SafeGetIpv4Props(pppUp.GetIPProperties());
            if (v4Props != null) pppIfIdx = (uint)v4Props.Index;
        }

        if (bestIf.HasValue)
        {
            if (pppIfIdx.HasValue && bestIf.Value == pppIfIdx.Value)
            {
                snap.CurrentPath = "pppoe";
            }
            else if (wifiIfIdx.HasValue && bestIf.Value == wifiIfIdx.Value)
            {
                snap.CurrentPath = "wifi";
            }
            else
            {
                var other = nics.FirstOrDefault(n =>
                {
                    var p = SafeGetIpv4Props(n.GetIPProperties());
                    return p != null && (uint)p.Index == bestIf.Value;
                });
                snap.CurrentPath = other != null ? $"other:{other.Name}" : "unknown";
            }
        }
        else
        {
            snap.CurrentPath = "unknown";
        }

        return snap;
    }

    private static readonly string[] CampusWifiSsidTokens =
    [
        "stu-xdwlan",
        "tea-xdwlan",
        "xd-wlan",
        "xdwlan",
        "stu-xd",
        "tea-xd",
        "xidian",
        "xdu-wlan",
        "xduwlan",
        "eduroam",
        "campus",
        "校园网"
    ];

    public static bool IsCampusWifiSsid(string? ssid)
    {
        if (string.IsNullOrWhiteSpace(ssid)) return false;
        string trimmed = ssid.Trim();
        foreach (string token in CampusWifiSsidTokens)
        {
            if (trimmed.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }

    private static bool IsVirtualWifiAdapter(NetworkInterface n) =>
        n.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase) ||
        n.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
        n.Name.StartsWith("本地连接*", StringComparison.OrdinalIgnoreCase) ||
        n.Name.StartsWith("Local Area Connection*", StringComparison.OrdinalIgnoreCase);

    private static IPv4InterfaceProperties? SafeGetIpv4Props(IPInterfaceProperties props)
    {
        try { return props.GetIPv4Properties(); }
        catch { return null; }
    }

    private static (string DialName, string ParkSwitch) ReadPbkMetadata(string preferredName)
    {
        string[] paths =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Microsoft\Network\Connections\Pbk\rasphone.pbk"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Network\Connections\Pbk\rasphone.pbk")
        ];

        string fallbackName = string.Empty;
        string fallbackPark = string.Empty;

        foreach (string p in paths)
        {
            if (!File.Exists(p)) continue;
            try
            {
                string[] lines;
                using (var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8, true))
                {
                    lines = sr.ReadToEnd().Split(["\r\n", "\n"], StringSplitOptions.None);
                }

                string? currentSection = null;
                foreach (string raw in lines)
                {
                    string line = raw.Trim();
                    var m = Regex.Match(line, @"^\[(.+?)\]$");
                    if (m.Success)
                    {
                        currentSection = m.Groups[1].Value;
                        if (string.IsNullOrEmpty(fallbackName)) fallbackName = currentSection;
                        continue;
                    }

                    if (currentSection != null && line.StartsWith("IpPrioritizeRemote=", StringComparison.OrdinalIgnoreCase))
                    {
                        string val = line.Substring("IpPrioritizeRemote=".Length).Trim();
                        if (!string.IsNullOrEmpty(preferredName) &&
                            string.Equals(currentSection, preferredName, StringComparison.OrdinalIgnoreCase))
                        {
                            return (currentSection, val);
                        }
                        if (string.IsNullOrEmpty(fallbackPark) &&
                            string.Equals(currentSection, fallbackName, StringComparison.OrdinalIgnoreCase))
                        {
                            fallbackPark = val;
                        }
                    }
                }
            }
            catch { }
        }

        return (string.IsNullOrEmpty(preferredName) ? fallbackName : preferredName, fallbackPark);
    }

    private static async Task<bool> PingHostAsync(string host, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var ping = new Ping();
            using var reg = ct.Register(() => { try { ping.SendAsyncCancel(); } catch { } });
            var reply = await ping.SendPingAsync(host, timeoutMs).ConfigureAwait(false);
            return reply.Status == IPStatus.Success;
        }
        catch
        {
            return false;
        }
    }

    private static string GetStr(JsonElement el, string prop, string fallback)
    {
        if (el.TryGetProperty(prop, out var v))
        {
            return v.ValueKind switch
            {
                JsonValueKind.String => v.GetString() ?? fallback,
                JsonValueKind.Number => v.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => fallback
            };
        }
        return fallback;
    }

    private static bool GetBool(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var v))
        {
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            if (v.ValueKind == JsonValueKind.String) return string.Equals(v.GetString(), "true", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static int GetInt(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n))
        {
            return n;
        }
        return 0;
    }
}
