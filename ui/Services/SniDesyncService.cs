using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CampusNetwork.Models;

namespace CampusNetwork.Services;

public enum SniScope
{
    SteamAndLive = 0,
    AllExceptExcluded = 1
}

public sealed record SniStats(bool IsRunning, SniScope Scope, long TotalMatched, long TotalSplit, string LastHost, string LastError);

/// <summary>
/// Zero-speed-loss Windows SNI / HTTP Host fragmentation engine powered by signed WinDivert 2.2.2.
///
/// Key design property:
///   The WinDivert kernel filter matches ONLY outbound TCP 443 TLS ClientHello packets (Payload[0]==0x16 &amp;&amp; Payload[5]==0x01)
///   and outbound TCP 80 HTTP request headers (GET/HEAD/POST). All inbound download data (100% of Steam downloads),
///   outbound pure ACKs, outbound TLS application records (0x17), and all UDP/game traffic NEVER leave the Windows kernel.
///   Therefore bulk download throughput and game latency suffer 0.0% overhead.
/// </summary>
public sealed class SniDesyncService : IDisposable
{
    public const string KernelFilter =
        "outbound and !impostor and (ip or ipv6) and tcp and (" +
        "(tcp.DstPort == 443 and tcp.PayloadLength >= 40 and tcp.Payload[0] == 22 and tcp.Payload[5] == 1) or " +
        "(tcp.DstPort == 80 and tcp.PayloadLength >= 16 and (tcp.Payload[0] == 71 or tcp.Payload[0] == 72 or tcp.Payload[0] == 80))" +
        ")";

    private static readonly string[] SteamAndLiveDomains =
    {
        // Steam download CDNs & core services
        "steamcontent.com",
        "steamstatic.com",
        "steampowered.com",
        "steamcommunity.com",
        "steamserver.net",
        "steamconnecttest.com",
        "steampipe.akamaized.net",
        "st.dl.eccdnx.com",
        "dl.steam.clngaa.com",
        "xz.pphimalayanrt.com",
        "steamcdn-a.akamaihd.net",
        "valvesoftware.com",
        // Live streaming & video platforms commonly throttled by campus DPI
        "douyu.com",
        "douyucdn.cn",
        "huya.com",
        "msstatic.com",
        "douyin.com",
        "douyinvod.com",
        "bilivideo.com",
        "hdslb.com"
    };

    private static readonly string[] GlobalExcludedDomains =
    {
        "qq.com",
        "gtimg.com",
        "qpic.cn",
        "weixin.qq.com",
        "xidian.edu.cn",
        "localhost",
        "msftconnecttest.com",
        "msftncsi.com"
    };

    // ==================== WinDivert 2.2 ABI (exact 80-byte WINDIVERT_ADDRESS) ====================

    [StructLayout(LayoutKind.Explicit, Size = 80)]
    public struct WinDivertAddress
    {
        [FieldOffset(0)] public long Timestamp;
        [FieldOffset(8)] public uint Flags;
        [FieldOffset(12)] public uint Reserved2;
        [FieldOffset(16)] public uint IfIdx;
        [FieldOffset(20)] public uint SubIfIdx;

        public bool Outbound
        {
            readonly get => (Flags & (1u << 17)) != 0;
            set => Flags = value ? (Flags | (1u << 17)) : (Flags & ~(1u << 17));
        }

        public bool Impostor
        {
            readonly get => (Flags & (1u << 19)) != 0;
            set => Flags = value ? (Flags | (1u << 19)) : (Flags & ~(1u << 19));
        }

        public bool IPv6
        {
            readonly get => (Flags & (1u << 20)) != 0;
            set => Flags = value ? (Flags | (1u << 20)) : (Flags & ~(1u << 20));
        }
    }

    private static readonly IntPtr InvalidHandle = new(-1);
    private const int WinDivertLayerNetwork = 0;
    private const int WinDivertShutdownBoth = 3;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate IntPtr WinDivertOpenDelegate([MarshalAs(UnmanagedType.LPStr)] string filter, int layer, short priority, ulong flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate bool WinDivertRecvDelegate(IntPtr handle, byte[] pPacket, uint packetLen, out uint pRecvLen, ref WinDivertAddress pAddr);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate bool WinDivertSendDelegate(IntPtr handle, byte[] pPacket, uint packetLen, out uint pSendLen, ref WinDivertAddress pAddr);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate bool WinDivertShutdownDelegate(IntPtr handle, int how);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate bool WinDivertCloseDelegate(IntPtr handle);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate bool WinDivertHelperCalcChecksumsDelegate(byte[] pPacket, uint packetLen, ref WinDivertAddress pAddr, ulong flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate bool WinDivertHelperCompileFilterDelegate(
        [MarshalAs(UnmanagedType.LPStr)] string filter,
        int layer,
        IntPtr obj,
        uint objLen,
        out IntPtr errorStr,
        out uint errorPos);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate bool WinDivertHelperEvalFilterDelegate(
        [MarshalAs(UnmanagedType.LPStr)] string filter,
        byte[] pPacket,
        uint packetLen,
        ref WinDivertAddress pAddr);

    private sealed class NativeApi
    {
        public required WinDivertOpenDelegate Open { get; init; }
        public required WinDivertRecvDelegate Recv { get; init; }
        public required WinDivertSendDelegate Send { get; init; }
        public required WinDivertShutdownDelegate Shutdown { get; init; }
        public required WinDivertCloseDelegate Close { get; init; }
        public required WinDivertHelperCalcChecksumsDelegate CalcChecksums { get; init; }
        public required WinDivertHelperCompileFilterDelegate CompileFilter { get; init; }
        public required WinDivertHelperEvalFilterDelegate EvalFilter { get; init; }
    }

    private static readonly object NativeLock = new();
    private static NativeApi? _native;
    private static string? _loadedDllPath;

    private readonly object _stateLock = new();
    private IntPtr _handle = InvalidHandle;
    private Thread? _worker;
    private volatile bool _running;
    private volatile SniScope _scope = SniScope.SteamAndLive;
    private long _totalMatched;
    private long _totalSplit;
    private string _lastHost = string.Empty;
    private string _lastError = string.Empty;

    public event Action<string, LogLevel>? LogEmitted;
    public event Action? StateChanged;

    public bool IsRunning => _running;
    public SniScope Scope
    {
        get => _scope;
        set
        {
            _scope = value;
            StateChanged?.Invoke();
        }
    }

    public SniStats GetStats() => new(
        _running,
        _scope,
        Interlocked.Read(ref _totalMatched),
        Interlocked.Read(ref _totalSplit),
        Volatile.Read(ref _lastHost),
        Volatile.Read(ref _lastError));

    public static string DefaultWinDivertDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CampusNetworkRedial", "windivert");

    public static string EnsureWinDivertExtracted(string? targetDir = null)
    {
        string dir = targetDir ?? DefaultWinDivertDir();
        Directory.CreateDirectory(dir);
        ExtractResourceIfChanged("windivert.WinDivert.dll", Path.Combine(dir, "WinDivert.dll"));
        ExtractResourceIfChanged("windivert.WinDivert64.sys", Path.Combine(dir, "WinDivert64.sys"));
        return Path.Combine(dir, "WinDivert.dll");
    }

    private static void ExtractResourceIfChanged(string logicalName, string destPath)
    {
        var asm = typeof(SniDesyncService).Assembly;
        using var stream = asm.GetManifestResourceStream(logicalName)
            ?? throw new FileNotFoundException($"未在程序中发现内嵌组件：{logicalName}");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        byte[] desired = ms.ToArray();

        if (File.Exists(destPath))
        {
            try
            {
                var fi = new FileInfo(destPath);
                if (fi.Length == desired.Length)
                {
                    byte[] existing = File.ReadAllBytes(destPath);
                    if (CryptographicOperations.FixedTimeEquals(SHA256.HashData(existing), SHA256.HashData(desired)))
                        return;
                }
            }
            catch
            {
                // File may be in use by loaded kernel driver; if present and non-empty, keep existing
                return;
            }
        }

        string tmp = destPath + ".tmp";
        File.WriteAllBytes(tmp, desired);
        try
        {
            File.Move(tmp, destPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            if (!File.Exists(destPath)) throw;
        }
    }

    private static NativeApi LoadNative(string? overrideDir = null)
    {
        lock (NativeLock)
        {
            if (_native != null) return _native;
            string dllPath = EnsureWinDivertExtracted(overrideDir);
            IntPtr lib = NativeLibrary.Load(dllPath);
            _loadedDllPath = dllPath;
            _native = new NativeApi
            {
                Open = Marshal.GetDelegateForFunctionPointer<WinDivertOpenDelegate>(NativeLibrary.GetExport(lib, "WinDivertOpen")),
                Recv = Marshal.GetDelegateForFunctionPointer<WinDivertRecvDelegate>(NativeLibrary.GetExport(lib, "WinDivertRecv")),
                Send = Marshal.GetDelegateForFunctionPointer<WinDivertSendDelegate>(NativeLibrary.GetExport(lib, "WinDivertSend")),
                Shutdown = Marshal.GetDelegateForFunctionPointer<WinDivertShutdownDelegate>(NativeLibrary.GetExport(lib, "WinDivertShutdown")),
                Close = Marshal.GetDelegateForFunctionPointer<WinDivertCloseDelegate>(NativeLibrary.GetExport(lib, "WinDivertClose")),
                CalcChecksums = Marshal.GetDelegateForFunctionPointer<WinDivertHelperCalcChecksumsDelegate>(NativeLibrary.GetExport(lib, "WinDivertHelperCalcChecksums")),
                CompileFilter = Marshal.GetDelegateForFunctionPointer<WinDivertHelperCompileFilterDelegate>(NativeLibrary.GetExport(lib, "WinDivertHelperCompileFilter")),
                EvalFilter = Marshal.GetDelegateForFunctionPointer<WinDivertHelperEvalFilterDelegate>(NativeLibrary.GetExport(lib, "WinDivertHelperEvalFilter"))
            };
            return _native;
        }
    }

    /// <summary>Validates our kernel filter syntax via WinDivert.dll in user mode (no admin required).</summary>
    public static (bool Ok, string Error) CompileFilterSelfTest(string? overrideDir = null)
    {
        var api = LoadNative(overrideDir);
        bool ok = api.CompileFilter(KernelFilter, WinDivertLayerNetwork, IntPtr.Zero, 0, out IntPtr errPtr, out uint errPos);
        if (ok) return (true, string.Empty);
        string msg = errPtr != IntPtr.Zero ? (Marshal.PtrToStringAnsi(errPtr) ?? "compile failed") : "compile failed";
        return (false, $"{msg} (pos {errPos})");
    }

    /// <summary>Evaluates whether a raw packet matches our kernel filter via WinDivert.dll (user mode test helper).</summary>
    public static bool EvalKernelFilter(byte[] packet, WinDivertAddress addr, string? overrideDir = null)
    {
        var api = LoadNative(overrideDir);
        return api.EvalFilter(KernelFilter, packet, (uint)packet.Length, ref addr);
    }

    /// <summary>Recalculates IP/TCP checksums on a packet buffer via WinDivert.dll (user mode test helper).</summary>
    public static bool CalcChecksums(byte[] packet, ref WinDivertAddress addr, string? overrideDir = null)
    {
        var api = LoadNative(overrideDir);
        return api.CalcChecksums(packet, (uint)packet.Length, ref addr, 0);
    }

    public (bool Ok, string Message) Start(SniScope scope)
    {
        lock (_stateLock)
        {
            _scope = scope;
            if (_running)
                return (true, "SNI 加速已在运行中。");

            try
            {
                var api = LoadNative();
                IntPtr h = api.Open(KernelFilter, WinDivertLayerNetwork, priority: 0, flags: 0);
                if (h == IntPtr.Zero || h == InvalidHandle)
                {
                    int err = Marshal.GetLastWin32Error();
                    string detail = err switch
                    {
                        5 => "权限不足（错误 5）：请以管理员身份运行本程序。",
                        577 => "驱动签名被系统拦截（错误 577）：请检查内核完整性/驱动签名设置。",
                        2 => $"未找到 WinDivert64.sys（错误 2，路径：{_loadedDllPath}）。",
                        87 => "WinDivert 过滤规则参数无效（错误 87）。",
                        _ => $"打开 WinDivert 驱动失败（Win32 错误码 {err}）。"
                    };
                    Volatile.Write(ref _lastError, detail);
                    return (false, detail);
                }

                _handle = h;
                _running = true;
                Volatile.Write(ref _lastError, string.Empty);
                Interlocked.Exchange(ref _totalMatched, 0);
                Interlocked.Exchange(ref _totalSplit, 0);
                Volatile.Write(ref _lastHost, string.Empty);

                _worker = new Thread(() => WorkerLoop(api, h))
                {
                    IsBackground = true,
                    Name = "CampusSniDesync",
                    Priority = ThreadPriority.AboveNormal
                };
                _worker.Start();

                string scopeLabel = scope == SniScope.SteamAndLive ? "Steam + 直播精准模式" : "全域名模式（自动排除 QQ/内网）";
                Emit($"SNI 分片加速已开启（{scopeLabel} · 仅拦截首包 ClientHello/HTTP 头，下载数据流内核直通零降速）。", LogLevel.Success);
                StateChanged?.Invoke();
                return (true, $"已开启（{scopeLabel}）");
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _lastError, ex.Message);
                return (false, $"启动 SNI 加速异常：{ex.Message}");
            }
        }
    }

    public void Stop()
    {
        IntPtr h;
        Thread? worker;
        NativeApi? api;

        lock (_stateLock)
        {
            if (!_running && _handle == InvalidHandle)
                return;

            _running = false;
            h = _handle;
            _handle = InvalidHandle;
            worker = _worker;
            _worker = null;
            api = _native;
        }

        try
        {
            if (api != null && h != IntPtr.Zero && h != InvalidHandle)
                api.Shutdown(h, WinDivertShutdownBoth);
        }
        catch { }

        try
        {
            if (worker != null && worker.IsAlive)
                worker.Join(1500);
        }
        catch { }

        try
        {
            if (api != null && h != IntPtr.Zero && h != InvalidHandle)
                api.Close(h);
        }
        catch { }

        Emit("SNI 分片加速已关闭（WinDivert 驱动句柄已安全释放）。", LogLevel.Normal);
        StateChanged?.Invoke();
    }

    private void WorkerLoop(NativeApi api, IntPtr handle)
    {
        byte[] packet = new byte[65536];
        var addr = new WinDivertAddress();
        long lastUiNotifyTick = 0;
        int consecutiveErr = 0;

        while (_running)
        {
            bool ok = api.Recv(handle, packet, (uint)packet.Length, out uint recvLen, ref addr);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                if (!_running || err == 995 || err == 6 || err == 10004 || err == 232)
                    break; // Shutdown / closed / broken pipe handle

                consecutiveErr++;
                if (consecutiveErr >= 8)
                {
                    string detail = $"WinDivert 接收异常中断（Win32 错误码 {err}），已自动停止 SNI 分片。";
                    Volatile.Write(ref _lastError, detail);
                    bool shouldClose = false;
                    lock (_stateLock)
                    {
                        if (_handle == handle)
                        {
                            _running = false;
                            _handle = InvalidHandle;
                            _worker = null;
                            shouldClose = true;
                        }
                    }
                    if (shouldClose)
                    {
                        try { api.Shutdown(handle, WinDivertShutdownBoth); } catch { }
                        try { api.Close(handle); } catch { }
                    }
                    Emit(detail, LogLevel.Error);
                    StateChanged?.Invoke();
                    break;
                }
                Thread.Sleep(20);
                continue;
            }

            consecutiveErr = 0;
            if (recvLen == 0) continue;

            Interlocked.Increment(ref _totalMatched);
            var scope = _scope;

            if (TryBuildSplitSegments(packet, (int)recvLen, scope, out List<byte[]>? segments, out string? host) &&
                segments != null && segments.Count > 1)
            {
                foreach (var seg in segments)
                {
                    var segAddr = addr;
                    segAddr.Impostor = false;
                    api.CalcChecksums(seg, (uint)seg.Length, ref segAddr, 0);
                    api.Send(handle, seg, (uint)seg.Length, out _, ref segAddr);
                }

                long splits = Interlocked.Increment(ref _totalSplit);
                if (!string.IsNullOrEmpty(host))
                    Volatile.Write(ref _lastHost, host);

                long now = Environment.TickCount64;
                if (splits <= 3 || now - lastUiNotifyTick >= 1000)
                {
                    lastUiNotifyTick = now;
                    StateChanged?.Invoke();
                }
            }
            else
            {
                // Non-matching domain / private IP / non-splittable packet: forward unmodified immediately
                api.Send(handle, packet, recvLen, out _, ref addr);
            }
        }
    }

    // ==================== Pure Packet Parser & Multi-Split Engine ====================

    public static bool TryBuildSplitSegments(
        byte[] packet,
        int packetLen,
        SniScope scope,
        out List<byte[]>? segments,
        out string? matchedHost)
    {
        segments = null;
        matchedHost = null;

        if (packetLen < 40) return false;

        int version = (packet[0] >> 4) & 0x0F;
        bool isIpv6;
        int tcpOffset;

        if (version == 4)
        {
            isIpv6 = false;
            int ihl = (packet[0] & 0x0F) * 4;
            if (ihl < 20 || ihl + 20 > packetLen) return false;
            if (packet[9] != 6) return false; // TCP only
            if (IsPrivateOrLoopbackIPv4(packet.AsSpan(16, 4))) return false;
            tcpOffset = ihl;
        }
        else if (version == 6)
        {
            isIpv6 = true;
            if (packetLen < 60) return false;
            if (IsPrivateOrLoopbackIPv6(packet.AsSpan(24, 16))) return false;
            if (!TryFindIpv6TcpOffset(packet, packetLen, out tcpOffset)) return false;
        }
        else
        {
            return false;
        }

        if (tcpOffset + 20 > packetLen) return false;
        int tcpHdrLen = ((packet[tcpOffset + 12] >> 4) & 0x0F) * 4;
        if (tcpHdrLen < 20 || tcpOffset + tcpHdrLen >= packetLen) return false;

        int payloadOffset = tcpOffset + tcpHdrLen;
        int payloadLen = packetLen - payloadOffset;
        if (payloadLen < 16) return false;

        ushort dstPort = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(tcpOffset + 2, 2));
        ReadOnlySpan<byte> payload = packet.AsSpan(payloadOffset, payloadLen);

        int split1;
        int split2;
        bool reverseOrder;

        if (dstPort == 443)
        {
            if (TryExtractTlsSni(payload, out string host, out int sniOff, out int sniLen))
            {
                if (!ShouldDesyncHost(host, scope))
                    return false;

                matchedHost = host;
                split1 = 1;
                split2 = sniOff + Math.Max(1, sniLen / 2);
                if (split2 <= split1 || split2 >= payloadLen) return false;
                // Reverse order (multidisorder: seg2, seg1, seg0) matches router zapret's proven Xidian desync strategy
                reverseOrder = true;
            }
            else if (scope == SniScope.AllExceptExcluded && IsTruncatedMultiSegmentClientHello(payload))
            {
                // Post-quantum TLS (e.g. Chrome/Edge X25519MLKEM768) ClientHello > MSS where SNI lands in TCP seg 2:
                // splitting the TLS record header in disorder breaks stateful DPI handshake anchoring with 0% bulk overhead.
                matchedHost = "(pq-tls)";
                split1 = 1;
                split2 = Math.Min(16, payloadLen - 1);
                if (split2 <= split1 || split2 >= payloadLen) return false;
                reverseOrder = true;
            }
            else
            {
                return false;
            }
        }
        else if (dstPort == 80)
        {
            if (!TryExtractHttpHost(payload, out string host, out int hostOff, out int hostLen))
                return false;
            if (!ShouldDesyncHost(host, scope))
                return false;

            matchedHost = host;
            split1 = 2; // method+2 (e.g. "GE" | "T ...")
            split2 = hostOff + Math.Max(1, hostLen / 2);
            if (split2 <= split1 || split2 >= payloadLen) return false;
            reverseOrder = false;
        }
        else
        {
            return false;
        }

        uint origSeq = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(tcpOffset + 4, 4));
        ushort origIpId = isIpv6 ? (ushort)0 : BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(4, 2));

        var seg0 = BuildTcpSegment(packet, isIpv6, tcpOffset, payloadOffset, 0, split1, origSeq, origIpId, 0, isFinalLogical: false);
        var seg1 = BuildTcpSegment(packet, isIpv6, tcpOffset, payloadOffset, split1, split2 - split1, origSeq, origIpId, 1, isFinalLogical: false);
        var seg2 = BuildTcpSegment(packet, isIpv6, tcpOffset, payloadOffset, split2, payloadLen - split2, origSeq, origIpId, 2, isFinalLogical: true);

        segments = reverseOrder
            ? new List<byte[]>(3) { seg2, seg1, seg0 }
            : new List<byte[]>(3) { seg0, seg1, seg2 };
        return true;
    }

    private static byte[] BuildTcpSegment(
        byte[] origPacket,
        bool isIpv6,
        int tcpOffset,
        int payloadOffset,
        int sliceStart,
        int sliceLen,
        uint origSeq,
        ushort origIpId,
        ushort idDelta,
        bool isFinalLogical)
    {
        int totalLen = payloadOffset + sliceLen;
        byte[] seg = new byte[totalLen];

        // Copy IP + TCP headers verbatim
        Buffer.BlockCopy(origPacket, 0, seg, 0, payloadOffset);
        // Copy sliced TCP payload
        Buffer.BlockCopy(origPacket, payloadOffset + sliceStart, seg, payloadOffset, sliceLen);

        if (!isIpv6)
        {
            // IPv4 Total Length & Identification
            BinaryPrimitives.WriteUInt16BigEndian(seg.AsSpan(2, 2), (ushort)totalLen);
            BinaryPrimitives.WriteUInt16BigEndian(seg.AsSpan(4, 2), unchecked((ushort)(origIpId + idDelta)));
            // Clear IPv4 header checksum before WinDivertHelperCalcChecksums
            seg[10] = 0;
            seg[11] = 0;
        }
        else
        {
            // IPv6 Payload Length = bytes after 40-byte fixed IPv6 header
            BinaryPrimitives.WriteUInt16BigEndian(seg.AsSpan(4, 2), (ushort)(totalLen - 40));
        }

        // TCP Sequence Number
        BinaryPrimitives.WriteUInt32BigEndian(seg.AsSpan(tcpOffset + 4, 4), unchecked(origSeq + (uint)sliceStart));

        // Clear PSH (0x08) on non-final logical segments
        if (!isFinalLogical)
            seg[tcpOffset + 13] = (byte)(seg[tcpOffset + 13] & ~0x08);

        // Clear TCP checksum before WinDivertHelperCalcChecksums
        seg[tcpOffset + 16] = 0;
        seg[tcpOffset + 17] = 0;

        return seg;
    }

    public static bool TryExtractTlsSni(ReadOnlySpan<byte> payload, out string hostname, out int sniOffset, out int sniLength)
    {
        hostname = string.Empty;
        sniOffset = 0;
        sniLength = 0;

        // TLS Handshake record (0x16), legacy version 0x03 0x00..0x04, HandshakeType ClientHello (0x01)
        if (payload.Length < 43) return false;
        if (payload[0] != 0x16 || payload[1] != 0x03 || payload[5] != 0x01) return false;

        int recordLen = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(3, 2));
        int limit = Math.Min(payload.Length, 5 + recordLen);
        if (limit < 43) return false;

        int pos = 5 + 4 + 2 + 32; // record(5) + hsHdr(4) + clientVer(2) + random(32)
        if (pos >= limit) return false;

        // Session ID
        int sidLen = payload[pos];
        pos += 1 + sidLen;
        if (pos + 2 > limit) return false;

        // Cipher Suites
        int csLen = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(pos, 2));
        pos += 2 + csLen;
        if (pos + 1 > limit) return false;

        // Compression Methods
        int compLen = payload[pos];
        pos += 1 + compLen;
        if (pos + 2 > limit) return false;

        // Extensions
        int extTotalLen = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(pos, 2));
        pos += 2;
        int extEnd = Math.Min(limit, pos + extTotalLen);

        while (pos + 4 <= extEnd)
        {
            ushort extType = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(pos, 2));
            int extLen = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(pos + 2, 2));
            pos += 4;
            if (pos + extLen > extEnd) break;

            if (extType == 0x0000 && extLen >= 5)
            {
                int listLen = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(pos, 2));
                int p = pos + 2;
                int listEnd = Math.Min(pos + extLen, p + listLen);
                while (p + 3 <= listEnd)
                {
                    byte nameType = payload[p];
                    int nameLen = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(p + 1, 2));
                    p += 3;
                    if (p + nameLen > listEnd) break;
                    if (nameType == 0x00 && nameLen >= 2 && nameLen <= 253)
                    {
                        hostname = Encoding.ASCII.GetString(payload.Slice(p, nameLen)).Trim().ToLowerInvariant();
                        sniOffset = p;
                        sniLength = nameLen;
                        return hostname.Length >= 2 && hostname.Contains('.');
                    }
                    p += nameLen;
                }
            }

            pos += extLen;
        }

        return false;
    }

    public static bool IsTruncatedMultiSegmentClientHello(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 43) return false;
        if (payload[0] != 0x16 || payload[1] != 0x03 || payload[5] != 0x01) return false;
        int recordLen = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(3, 2));
        return recordLen >= 512 && 5 + recordLen > payload.Length;
    }

    public static bool TryExtractHttpHost(ReadOnlySpan<byte> payload, out string hostname, out int hostOffset, out int hostLength)
    {
        hostname = string.Empty;
        hostOffset = 0;
        hostLength = 0;

        if (payload.Length < 16) return false;
        // Must begin with GET / HEAD / POST / PUT
        bool validVerb =
            (payload[0] == 'G' && payload[1] == 'E' && payload[2] == 'T' && payload[3] == ' ') ||
            (payload[0] == 'H' && payload[1] == 'E' && payload[2] == 'A' && payload[3] == 'D' && payload[4] == ' ') ||
            (payload[0] == 'P' && payload[1] == 'O' && payload[2] == 'S' && payload[3] == 'T' && payload[4] == ' ') ||
            (payload[0] == 'P' && payload[1] == 'U' && payload[2] == 'T' && payload[3] == ' ');
        if (!validVerb) return false;

        int scanLimit = Math.Min(payload.Length, 1024);
        for (int i = 4; i + 7 < scanLimit; i++)
        {
            if (payload[i] == '\r' && payload[i + 1] == '\n')
            {
                // End of HTTP headers
                if (i + 3 < scanLimit && payload[i + 2] == '\r' && payload[i + 3] == '\n')
                    break;

                if ((payload[i + 2] == 'H' || payload[i + 2] == 'h') &&
                    (payload[i + 3] == 'O' || payload[i + 3] == 'o') &&
                    (payload[i + 4] == 'S' || payload[i + 4] == 's') &&
                    (payload[i + 5] == 'T' || payload[i + 5] == 't') &&
                    payload[i + 6] == ':')
                {
                    int start = i + 7;
                    while (start < scanLimit && (payload[start] == ' ' || payload[start] == '\t'))
                        start++;

                    int end = start;
                    while (end < scanLimit && payload[end] != '\r' && payload[end] != '\n' && payload[end] != ':')
                        end++;

                    int len = end - start;
                    if (len >= 2 && len <= 253)
                    {
                        hostname = Encoding.ASCII.GetString(payload.Slice(start, len)).Trim().ToLowerInvariant();
                        hostOffset = start;
                        hostLength = len;
                        return hostname.Length >= 2 && hostname.Contains('.');
                    }
                    return false;
                }
            }
        }

        return false;
    }

    public static bool ShouldDesyncHost(string host, SniScope scope)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;

        if (scope == SniScope.SteamAndLive)
        {
            foreach (var d in SteamAndLiveDomains)
            {
                if (HostMatchesSuffix(host, d)) return true;
            }
            return false;
        }

        foreach (var ex in GlobalExcludedDomains)
        {
            if (HostMatchesSuffix(host, ex)) return false;
        }
        return true;
    }

    private static bool HostMatchesSuffix(string host, string suffix)
    {
        if (host.Equals(suffix, StringComparison.OrdinalIgnoreCase)) return true;
        return host.Length > suffix.Length + 1 &&
               host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
               host[host.Length - suffix.Length - 1] == '.';
    }

    private static bool TryFindIpv6TcpOffset(byte[] pkt, int pktLen, out int tcpOffset)
    {
        tcpOffset = 0;
        byte nextHdr = pkt[6];
        int off = 40;

        for (int guard = 0; guard < 8; guard++)
        {
            if (nextHdr == 6)
            {
                tcpOffset = off;
                return off + 20 <= pktLen;
            }

            if (nextHdr == 0 || nextHdr == 43 || nextHdr == 60) // HopByHop, Routing, DestOpts
            {
                if (off + 2 > pktLen) return false;
                nextHdr = pkt[off];
                int hdrLen = (pkt[off + 1] + 1) * 8;
                off += hdrLen;
                if (off > pktLen) return false;
            }
            else if (nextHdr == 44) // Fragment
            {
                if (off + 8 > pktLen) return false;
                nextHdr = pkt[off];
                off += 8;
            }
            else
            {
                return false;
            }
        }
        return false;
    }

    private static bool IsPrivateOrLoopbackIPv4(ReadOnlySpan<byte> ip)
    {
        byte a = ip[0], b = ip[1];
        return a == 10 ||
               a == 127 ||
               (a == 192 && b == 168) ||
               (a == 172 && b >= 16 && b <= 31) ||
               (a == 169 && b == 254);
    }

    private static bool IsPrivateOrLoopbackIPv6(ReadOnlySpan<byte> ip)
    {
        // ::1
        bool isLoopback = true;
        for (int i = 0; i < 15; i++)
        {
            if (ip[i] != 0) { isLoopback = false; break; }
        }
        if (isLoopback && ip[15] == 1) return true;
        // fe80::/10 link-local, fc00::/7 ULA, ff00::/8 multicast
        return (ip[0] == 0xFE && (ip[1] & 0xC0) == 0x80) ||
               (ip[0] & 0xFE) == 0xFC ||
               ip[0] == 0xFF;
    }

    private void Emit(string text, LogLevel level)
    {
        try { LogEmitted?.Invoke(text, level); } catch { }
    }

    public void Dispose()
    {
        Stop();
    }
}
