using System.Runtime.InteropServices;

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

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool AttachConsole(int dwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern IntPtr DefWindowProcW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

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
}
