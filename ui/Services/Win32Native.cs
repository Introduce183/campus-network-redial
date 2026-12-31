using System.Runtime.InteropServices;
using System.Text;

namespace CampusNetwork.Services;

internal static class Win32Native
{
    public const int AttachParentProcess = -1;
    public const int SwRestore = 9;
    public const uint MbIconError = 0x00000010;
    public const uint MbIconInfo = 0x00000040;
    public const uint ScClose = 0xF060;
    public const uint MfEnabled = 0x00000000;
    public const uint MfGrayedDisabled = 0x00000003;
    public const int WmNcActivate = 0x0086;
    public const int WmSysCommand = 0x0112;
    public const int ScSize = 0xF000;
    public const int DwmwaWindowCornerPreference = 33;
    public const int DwmwcpRound = 2;
    public const int WcaAccentPolicy = 19;
    public const int AccentDisabled = 0;
    public const int AccentEnableBlurBehind = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool AttachConsole(int dwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern IntPtr DefWindowProcW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessageW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void ApplyGlassBackdrop(IntPtr hwnd, bool enableBlur)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int round = DwmwcpRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));
        }
        catch { }

        try
        {
            var accent = new AccentPolicy
            {
                AccentState = enableBlur ? AccentEnableBlurBehind : AccentDisabled,
                AccentFlags = 0,
                GradientColor = 0,
                AnimationId = 0
            };
            int size = Marshal.SizeOf<AccentPolicy>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                var data = new WindowCompositionAttributeData
                {
                    Attribute = WcaAccentPolicy,
                    Data = ptr,
                    SizeOfData = size
                };
                SetWindowCompositionAttribute(hwnd, ref data);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch { }
    }

    public static void BeginWindowResize(IntPtr hwnd, int wmszEdge)
    {
        if (hwnd == IntPtr.Zero) return;
        SendMessageW(hwnd, WmSysCommand, new IntPtr(ScSize + wmszEdge), IntPtr.Zero);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindowW(string? lpClassName, string lpWindowName);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetSystemMenu(IntPtr hWnd, bool bRevert);

    [DllImport("user32.dll")]
    public static extern bool EnableMenuItem(IntPtr hMenu, uint uIDEnableItem, uint uEnable);

    [DllImport("shell32.dll", SetLastError = true)]
    public static extern int SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string appId);

    public static void SetCloseEnabled(IntPtr hwnd, bool enabled)
    {
        if (hwnd == IntPtr.Zero) return;
        IntPtr menu = GetSystemMenu(hwnd, false);
        if (menu == IntPtr.Zero) return;
        EnableMenuItem(menu, ScClose, enabled ? MfEnabled : MfGrayedDisabled);
    }

    // Native IPv4 route table query (instant <1ms vs 2000ms PowerShell Get-NetRoute)
    [StructLayout(LayoutKind.Sequential)]
    public struct MibIpForwardRow
    {
        public uint Dest;
        public uint Mask;
        public uint Policy;
        public uint NextHop;
        public uint IfIndex;
        public uint Type;
        public uint Proto;
        public uint Age;
        public uint NextHopAS;
        public uint Metric1;
        public uint Metric2;
        public uint Metric3;
        public uint Metric4;
        public uint Metric5;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    public static extern int GetIpForwardTable(IntPtr pIpForwardTable, ref int pdwSize, bool bOrder);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    public static extern int GetBestInterface(uint dwDestAddr, out uint pdwBestIfIndex);

    public static (uint? BestDefaultIfIndex, HashSet<uint> DefaultRouteIfIndices) QueryIpv4DefaultRoutes()
    {
        var defaultIfs = new HashSet<uint>();
        uint? bestIf = null;

        try
        {
            // 1.1.1.1 in network byte order = 0x01010101
            if (GetBestInterface(0x01010101u, out uint idx) == 0 && idx != 0)
            {
                bestIf = idx;
            }
        }
        catch { }

        int size = 0;
        try
        {
            GetIpForwardTable(IntPtr.Zero, ref size, true);
            if (size <= 0) return (bestIf, defaultIfs);

            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (GetIpForwardTable(buffer, ref size, true) == 0)
                {
                    int count = Marshal.ReadInt32(buffer);
                    int rowSize = Marshal.SizeOf<MibIpForwardRow>();
                    IntPtr rowPtr = IntPtr.Add(buffer, 4);
                    for (int i = 0; i < count; i++)
                    {
                        var row = Marshal.PtrToStructure<MibIpForwardRow>(IntPtr.Add(rowPtr, i * rowSize));
                        if (row.Dest == 0 && row.Mask == 0)
                        {
                            defaultIfs.Add(row.IfIndex);
                        }
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch { }

        return (bestIf, defaultIfs);
    }

    // Native Win32 WLAN SSID query (<1ms, zero netsh spawns)
    private const int WlanIntfOpcodeCurrentConnection = 7;
    private const int WlanInterfaceStateConnected = 1;

    [DllImport("wlanapi.dll")]
    private static extern uint WlanOpenHandle(
        uint dwClientVersion,
        IntPtr pReserved,
        out uint pdwNegotiatedVersion,
        out IntPtr phClientHandle);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanEnumInterfaces(
        IntPtr hClientHandle,
        IntPtr pReserved,
        out IntPtr ppInterfaceList);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanQueryInterface(
        IntPtr hClientHandle,
        ref Guid pInterfaceGuid,
        int opCode,
        IntPtr pReserved,
        out uint pdwDataSize,
        out IntPtr ppData,
        IntPtr pWlanOpcodeValueType);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr pMemory);

    public static string QueryConnectedWifiSsid(Guid? preferredInterfaceGuid = null)
    {
        IntPtr clientHandle = IntPtr.Zero;
        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out clientHandle) != 0 || clientHandle == IntPtr.Zero)
                return string.Empty;

            if (preferredInterfaceGuid.HasValue)
            {
                string direct = TryQuerySsidForInterface(clientHandle, preferredInterfaceGuid.Value);
                if (!string.IsNullOrEmpty(direct))
                    return direct;
            }

            IntPtr listPtr = IntPtr.Zero;
            try
            {
                if (WlanEnumInterfaces(clientHandle, IntPtr.Zero, out listPtr) != 0 || listPtr == IntPtr.Zero)
                    return string.Empty;

                int count = Marshal.ReadInt32(listPtr, 0);
                if (count <= 0 || count > 64) return string.Empty;

                // WLAN_INTERFACE_INFO_LIST header is 8 bytes; each WLAN_INTERFACE_INFO is 532 bytes
                // (16-byte GUID + 512-byte WCHAR[256] description + 4-byte WLAN_INTERFACE_STATE).
                const int headerSize = 8;
                const int itemStride = 532;
                byte[] guidBytes = new byte[16];

                for (int i = 0; i < count; i++)
                {
                    IntPtr itemPtr = IntPtr.Add(listPtr, headerSize + i * itemStride);
                    int state = Marshal.ReadInt32(itemPtr, 528);
                    if (state != WlanInterfaceStateConnected) continue;

                    Marshal.Copy(itemPtr, guidBytes, 0, 16);
                    var guid = new Guid(guidBytes);
                    string ssid = TryQuerySsidForInterface(clientHandle, guid);
                    if (!string.IsNullOrEmpty(ssid))
                        return ssid;
                }
            }
            finally
            {
                if (listPtr != IntPtr.Zero) WlanFreeMemory(listPtr);
            }
        }
        catch { }
        finally
        {
            if (clientHandle != IntPtr.Zero)
            {
                try { WlanCloseHandle(clientHandle, IntPtr.Zero); } catch { }
            }
        }

        return string.Empty;
    }

    private static string TryQuerySsidForInterface(IntPtr clientHandle, Guid interfaceGuid)
    {
        IntPtr dataPtr = IntPtr.Zero;
        try
        {
            uint ret = WlanQueryInterface(
                clientHandle,
                ref interfaceGuid,
                WlanIntfOpcodeCurrentConnection,
                IntPtr.Zero,
                out uint dataSize,
                out dataPtr,
                IntPtr.Zero);

            // WLAN_CONNECTION_ATTRIBUTES layout:
            //   0..3   : isState (4 bytes)
            //   4..7   : wlanConnectionMode (4 bytes)
            //   8..519 : strProfileName[256] (512 bytes)
            //   520..523: dot11Ssid.uSSIDLength (4 bytes)
            //   524..555: dot11Ssid.ucSSID[32] (32 bytes)
            if (ret != 0 || dataPtr == IntPtr.Zero || dataSize < 556)
                return string.Empty;

            int state = Marshal.ReadInt32(dataPtr, 0);
            if (state != WlanInterfaceStateConnected)
                return string.Empty;

            int ssidLen = Marshal.ReadInt32(dataPtr, 520);
            if (ssidLen <= 0 || ssidLen > 32)
                return string.Empty;

            byte[] ssidBytes = new byte[ssidLen];
            Marshal.Copy(IntPtr.Add(dataPtr, 524), ssidBytes, 0, ssidLen);
            return DecodeSsidBytes(ssidBytes);
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            if (dataPtr != IntPtr.Zero) WlanFreeMemory(dataPtr);
        }
    }

    private static string DecodeSsidBytes(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes).TrimEnd('\0').Trim();
        }
        catch
        {
            try
            {
                return Encoding.GetEncoding(936).GetString(bytes).TrimEnd('\0').Trim();
            }
            catch
            {
                return Encoding.UTF8.GetString(bytes).TrimEnd('\0').Trim();
            }
        }
    }
}
