using System.IO;
using System.Text;
using System.Windows;
using CampusNetwork.Services;

namespace CampusNetwork;

public partial class App : Application
{
    private Mutex? _guiMutex;
    private bool _guiMutexOwned;
    private ScriptHostService? _host;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            Win32Native.SetCurrentProcessExplicitAppUserModelID("Introduce183.CampusNetworkRedial");
        }
        catch { }

        try
        {
            // CLI: CampusNetwork.exe -ExtractScripts [dir]
            if (e.Args.Length > 0 && IsArg(e.Args[0], "-ExtractScripts"))
            {
                string target = (e.Args.Length > 1 && !string.IsNullOrWhiteSpace(e.Args[1]))
                    ? e.Args[1]
                    : ScriptHostService.DefaultExtractDir();
                ScriptHostService.ExtractEmbeddedScripts(target, force: true);
                string[] files = Directory.GetFiles(target).OrderBy(f => f, StringComparer.Ordinal).Select(f => "  " + f).ToArray();
                Say("脚本已导出到：" + target + Environment.NewLine + string.Join(Environment.NewLine, files));
                Shutdown(0);
                return;
            }

            // Single-instance GUI guard
            _guiMutex = new Mutex(false, ScriptHostService.GuiMutexName);
            try { _guiMutexOwned = _guiMutex.WaitOne(0); }
            catch (AbandonedMutexException) { _guiMutexOwned = true; }

            if (!_guiMutexOwned)
            {
                if (!ActivateExistingWindow())
                {
                    Win32Native.MessageBoxW(IntPtr.Zero,
                        "校园网网络管理器已经在运行了。",
                        ScriptHostService.WindowTitle, Win32Native.MbIconInfo);
                }
                Shutdown(0);
                return;
            }

            string scriptsDir = ScriptHostService.ExtractEmbeddedScripts(ScriptHostService.DefaultExtractDir(), force: false);
            _host = new ScriptHostService(scriptsDir);

            var mainWindow = new MainWindow(_host);
            MainWindow = mainWindow;
            mainWindow.Show();
        }
        catch (Exception ex)
        {
            string log = Path.Combine(ScriptHostService.DefaultExtractDir(), "logs", "host-error.log");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(log)!);
                File.AppendAllText(log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {ex}{Environment.NewLine}", new UTF8Encoding(false));
            }
            catch { }

            Win32Native.MessageBoxW(IntPtr.Zero,
                ex.Message + Environment.NewLine + Environment.NewLine + "详情：" + log,
                "校园网网络管理器：启动失败", Win32Native.MbIconError);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _host?.Dispose(); } catch { }
        if (_guiMutex != null)
        {
            if (_guiMutexOwned) { try { _guiMutex.ReleaseMutex(); } catch { } }
            try { _guiMutex.Dispose(); } catch { }
        }
        base.OnExit(e);
    }

    private static bool IsArg(string value, string expected) =>
        string.Equals(value, expected, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "/" + expected.TrimStart('-'), StringComparison.OrdinalIgnoreCase);

    private static bool ActivateExistingWindow()
    {
        for (int i = 0; i < 6; i++)
        {
            IntPtr hwnd = Win32Native.FindWindowW(null, ScriptHostService.WindowTitle);
            if (hwnd != IntPtr.Zero)
            {
                Win32Native.ShowWindow(hwnd, Win32Native.SwRestore);
                Win32Native.SetForegroundWindow(hwnd);
                return true;
            }
            Thread.Sleep(150);
        }
        return false;
    }

    private static void Say(string text)
    {
        bool attached = Console.IsOutputRedirected || Win32Native.AttachConsole(Win32Native.AttachParentProcess);
        if (!attached)
        {
            Win32Native.MessageBoxW(IntPtr.Zero, text, ScriptHostService.WindowTitle, Win32Native.MbIconInfo);
            return;
        }
        try
        {
            Console.WriteLine(text);
        }
        catch
        {
            Win32Native.MessageBoxW(IntPtr.Zero, text, ScriptHostService.WindowTitle, Win32Native.MbIconInfo);
        }
    }
}
