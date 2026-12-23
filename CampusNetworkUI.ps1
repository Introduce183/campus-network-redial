<#
.SYNOPSIS
校园网网络管理器 —— WinForms 图形界面（两个模式：正常重拨 / 游戏模式）。

.DESCRIPTION
这一层**只做界面和调度**，一行业务逻辑都不重复实现：判定、停放开关、/32 引导、双断言、
退避、健康检查判据全都留在旁边那几个脚本里（那些是一整轮实机测出来的结论）。

两个大模式（互斥，不能同时跑 —— 两边都会抢 rasdial）：

  1. **正常重拨模式** = `Redial-UntilCampusReady.ps1`
       重新拨号，直到三轮探测确认拿到好出口；运行方式二选一（普通重拨 / 高速模式；普通重拨支持勾选「继续盯着」）。
       它的输出会实时显示在下面日志区（同一次运行的完整输出另外留一份在 logs\redial-*.out.txt）。

  2. **游戏模式** = `Switch-NetworkPath.ps1`（常驻管理器）
       把拨号停放到 Wi-Fi 旁边、确认好出口后再提为主用，出口变坏立刻退回 Wi-Fi。
       硬前提是**先连上热点**，没连上时开关会置灰（其它功能不受影响）。

共用的几件小事：实时状态面板、恢复拨号优先、测一轮双出口。

几个刻意的设计：
  - **停管理器走"优雅退出"**（写 logs\stop.req 让它自己退），不是直接杀进程 —— 直接杀会跳过它的还原逻辑，
    电话簿会留在停放态、晋升残留路由也会留下。
  - **停重拨模式是真杀进程**（重拨脚本没有需要收尾的资源），但杀完会检查拨号是否还连着，没连就补拨一次。
  - **定时刷新只读文件**，不每 2 秒 spawn 一个 powershell；要实时值时才主动跑一次 -StatusJson。
  - 子进程一律无窗口，避免 GUI 旁边闪控制台。
#>

[CmdletBinding()]
param(
    [switch]$HostedByExe
)

$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()

# Win32 辅助：单实例窗口激活 + 标题栏关闭按钮控制
Add-Type -Namespace Win32 -Name Frame -MemberDefinition @'
[DllImport("user32.dll")] public static extern IntPtr GetSystemMenu(IntPtr hWnd, bool bRevert);
[DllImport("user32.dll")] public static extern bool EnableMenuItem(IntPtr hMenu, uint uIDEnableItem, uint uEnable);
[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowW(string lpClassName, string lpWindowName);
[DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
[DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
public static void SetCloseEnabled(IntPtr hwnd, bool enabled) {
    IntPtr menu = GetSystemMenu(hwnd, false);
    if (menu == IntPtr.Zero) return;
    // MF_BYCOMMAND=0；MF_GRAYED(0x1)|MF_DISABLED(0x2)=0x3；SC_CLOSE=0xF060
    EnableMenuItem(menu, 0xF060, enabled ? 0u : 0x3u);
}
'@

# 单实例互斥体（直接以 .ps1 启动时由本脚本持有；通过 CampusNetwork.exe 启动时由宿主进程全程持有）
$script:GuiMutex = $null
$script:GuiMutexOwned = $false
if (-not $HostedByExe) {
    $script:GuiMutex = [System.Threading.Mutex]::new($false, 'Local\CampusNetworkRedialGui')
    try {
        $script:GuiMutexOwned = $script:GuiMutex.WaitOne(0)
    }
    catch [System.Threading.AbandonedMutexException] {
        $script:GuiMutexOwned = $true
    }
    if (-not $script:GuiMutexOwned) {
        $activated = $false
        for ($i = 0; $i -lt 6; $i++) {
            $hwnd = [Win32.Frame]::FindWindowW($null, '校园网网络管理器')
            if ($hwnd -ne [IntPtr]::Zero) {
                [void][Win32.Frame]::ShowWindow($hwnd, 9)
                [void][Win32.Frame]::SetForegroundWindow($hwnd)
                $activated = $true
                break
            }
            Start-Sleep -Milliseconds 150
        }
        if (-not $activated) {
            [System.Windows.Forms.MessageBox]::Show(
                '校园网网络管理器已经在运行了。',
                '校园网网络管理器', 'OK', 'Information') | Out-Null
        }
        try { $script:GuiMutex.Dispose() } catch { }
        exit 0
    }
}

# 给这个进程一个**自己的任务栏身份**。
# 界面是跑在 powershell.exe 里的，默认会继承 PowerShell 的 AppUserModelID ——
# 任务栏就会按 PowerShell 来归类，按钮图标也可能跟着用宿主的（实测系统里连一条
# 属于本程序的图标记录都没有）。设了自己的 ID 之后，Windows 按窗口自己的图标来画。
# 必须在创建任何窗口之前调用。
$script:AppIdResult = 0
try {
    Add-Type -Namespace Win32 -Name AppId -MemberDefinition @'
[DllImport("shell32.dll", SetLastError = true)]
public static extern int SetCurrentProcessExplicitAppUserModelID(
    [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string AppID);
'@ -ErrorAction Stop
    $hr = [Win32.AppId]::SetCurrentProcessExplicitAppUserModelID('Introduce183.CampusNetworkRedial')
    $script:AppIdResult = $hr      # 0 = S_OK；非 0 时在 Add_Shown 写进 logs\ui.log
}
catch {
    # 这里不能用 Write-UiError：它定义在下面的路径段之后，此刻还不存在（纯可选功能，静默即可）
}

# ---------------------------------------------------------------- 路径

$script:Root = $PSScriptRoot
$script:EnginePath = Join-Path $script:Root 'Switch-NetworkPath.ps1'
$script:RedialPath = Join-Path $script:Root 'Redial-UntilCampusReady.ps1'
$script:AutoStartPath = Join-Path $script:Root 'Set-AutoStart.ps1'
$script:BothExitsPath = Join-Path $script:Root 'Test-BothExits.ps1'
$script:LogDir = Join-Path $script:Root 'logs'
$script:StatusFile = Join-Path $script:LogDir 'status.json'
$script:StopFile = Join-Path $script:LogDir 'stop.req'

foreach ($p in @($script:EnginePath, $script:RedialPath, $script:AutoStartPath, $script:BothExitsPath)) {
    if (-not (Test-Path -LiteralPath $p)) { throw "找不到脚本：$p" }
}
if (-not (Test-Path -LiteralPath $script:LogDir)) {
    New-Item -ItemType Directory -Path $script:LogDir -Force | Out-Null
}

# 子进程的输出编码坑：powershell 在**重定向**（不是控制台）时按系统的 ANSI 码页写 stdout，
# 不是 UTF-8。实测子进程写出的中文用 UTF-8 去读会变成乱码，按 ANSI 码页读才对
# （本机 = 936/GBK）。所以凡是读子进程输出的地方都显式用这个编码，不靠默认值。
$script:ChildEncoding = [Text.Encoding]::GetEncoding([System.Globalization.CultureInfo]::CurrentCulture.TextInfo.ANSICodePage)

function Write-UiError {
    # WinForms 会把事件处理器里的异常吞掉（或弹一个模态框），界面看着还在、其实那一步没生效。
    # 所以凡是可能抛的地方都往 logs\ui-error.log 留一条 —— 不然只能靠猜。
    param([string]$Where, $Err)
    $msg = ''
    $stack = ''
    try {
        if ($Err -is [System.Management.Automation.ErrorRecord]) {
            $msg = $Err.Exception.Message
            $stack = [string]$Err.ScriptStackTrace
        }
        elseif ($Err -is [Exception]) { $msg = $Err.Message; $stack = [string]$Err.StackTrace }
        else { $msg = [string]$Err }
    }
    catch { $msg = '(取异常信息都失败了)' }
    try {
        [IO.File]::AppendAllText((Join-Path $script:LogDir 'ui-error.log'),
            ('{0} [{1}] {2}{3}{4}{3}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Where, $msg, [Environment]::NewLine, $stack),
            [Text.UTF8Encoding]::new($false))
    }
    catch { }
}

# 定时器/按钮回调里的异常默认会弹模态框并顶掉窗口标题，捕获模式改成自己处理 + 落盘。
[System.Windows.Forms.Application]::SetUnhandledExceptionMode([System.Windows.Forms.UnhandledExceptionMode]::CatchException)
[System.Windows.Forms.Application]::add_ThreadException({
    param($sender, $e)
    Write-UiError -Where 'ThreadException' -Err $e.Exception
})

function Read-FileShared {
    # 读一个"可能正被别的进程写着"的文件。
    # ⚠️ 关键：不能直接用 [IO.File]::ReadAllText —— 它对**正被占用写入**的文件会抛
    # IOException（实测重拨脚本运行期间就是这样），一旦异常被吞掉，界面就一条输出都收不到、
    # "尝试次数"永远停在 0（这就是用户报的"跑了两分钟还是 0 次"）。
    # 用 FileShare.ReadWrite 打开才能边写边读。
    param([string]$Path, [System.Text.Encoding]$Encoding)
    if (-not $Encoding) { $Encoding = $script:ChildEncoding }
    $fs = $null
    $sr = $null
    try {
        $fs = New-Object System.IO.FileStream($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        $sr = New-Object System.IO.StreamReader($fs, $Encoding)
        return $sr.ReadToEnd()
    }
    catch { return $null }
    finally {
        if ($sr) { try { $sr.Dispose() } catch { } }
        elseif ($fs) { try { $fs.Dispose() } catch { } }
    }
}

# ---------------------------------------------------------------- 通用

$script:PowerShellExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
if (-not (Test-Path -LiteralPath $script:PowerShellExe)) { $script:PowerShellExe = 'powershell.exe' }
$script:RasdialExe = Join-Path $env:SystemRoot 'System32\rasdial.exe'
if (-not (Test-Path -LiteralPath $script:RasdialExe)) { $script:RasdialExe = 'rasdial.exe' }
$script:TaskkillExe = Join-Path $env:SystemRoot 'System32\taskkill.exe'
if (-not (Test-Path -LiteralPath $script:TaskkillExe)) { $script:TaskkillExe = 'taskkill.exe' }
$script:CurlExe = Join-Path $env:SystemRoot 'System32\curl.exe'
if (-not (Test-Path -LiteralPath $script:CurlExe)) { $script:CurlExe = 'curl.exe' }

function Format-ProcessArg {
    param([string]$Arg)
    if ($null -eq $Arg -or $Arg -eq '') { return '""' }
    $escaped = $Arg -replace '(\\*)"', '$1$1\"'
    $escaped = $escaped -replace '(\\+)$', '$1$1'
    return '"' + $escaped + '"'
}

function Stop-ProcessTree {
    param([System.Diagnostics.Process]$Process)
    if (-not $Process) { return }
    $pidVal = $null
    try { $pidVal = $Process.Id } catch { }
    if ($pidVal) {
        try {
            $tk = New-Object System.Diagnostics.ProcessStartInfo
            $tk.FileName = $script:TaskkillExe
            $tk.Arguments = "/PID $pidVal /T /F"
            $tk.UseShellExecute = $false
            $tk.CreateNoWindow = $true
            $tkProc = [System.Diagnostics.Process]::Start($tk)
            if ($tkProc) {
                try { [void]$tkProc.WaitForExit(5000) } finally { $tkProc.Dispose() }
            }
        }
        catch { }
    }
    try {
        if (-not $Process.HasExited) { $Process.Kill() }
    }
    catch { }
}

function Invoke-ProcessHidden {
    # 同步跑一个子进程：无窗口，立刻关闭 stdin 防止子进程阻塞在交互提示，
    # 超时时杀掉整棵进程树并限时等待管道排空（绝不无限期卡死 UI 线程）。
    param(
        [string]$FilePath,
        [string[]]$ArgumentList = @(),
        [int]$TimeoutSeconds = 90,
        [switch]$KeepStderr
    )

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FilePath
    $psi.Arguments = (@($ArgumentList | ForEach-Object { Format-ProcessArg $_ })) -join ' '
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.RedirectStandardInput = $true
    $psi.StandardOutputEncoding = $script:ChildEncoding
    $psi.StandardErrorEncoding = $script:ChildEncoding

    $proc = [System.Diagnostics.Process]::Start($psi)
    try {
        # 立刻关掉 stdin：子进程若意外触发提示会直接收到 EOF，而不是挂到超时。
        try { $proc.StandardInput.Close() } catch { }

        $outTask = $proc.StandardOutput.ReadToEndAsync()
        $errTask = $proc.StandardError.ReadToEndAsync()
        $exited = $proc.WaitForExit($TimeoutSeconds * 1000)
        if (-not $exited) {
            Stop-ProcessTree -Process $proc
            try { [void]$proc.WaitForExit(3000) } catch { }
        }

        $output = ''
        $errText = ''
        try { if ($outTask.Wait(3000)) { $output = $outTask.Result } } catch { }
        try { if ($errTask.Wait(3000)) { $errText = $errTask.Result } } catch { }
        if ($KeepStderr -and $errText) {
            if ($output -and -not $output.EndsWith("`n")) { $output += [Environment]::NewLine }
            $output += $errText
        }
        $code = if ($proc.HasExited) { $proc.ExitCode } else { $null }
        return [pscustomobject]@{ ExitCode = $code; Output = $output; Error = $errText; Exited = $exited }
    }
    finally {
        try { $proc.Dispose() } catch { }
    }
}

function Invoke-Hidden {
    # 同步跑一个 powershell 子进程：无窗口，拿回 stdout / stderr 和真正的退出码。
    param([string[]]$Target, [int]$TimeoutSeconds = 90, [switch]$KeepStderr)
    return (Invoke-ProcessHidden -FilePath $script:PowerShellExe `
        -ArgumentList (@('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File') + $Target) `
        -TimeoutSeconds $TimeoutSeconds -KeepStderr:$KeepStderr)
}

function Test-NamedMutexHeld {
    # 探查某个跨进程互斥体是否正被占用；若拿到则立即释放（同时清理遗弃状态）。
    param([string]$Name)
    $m = $null
    $got = $false
    try {
        $m = [System.Threading.Mutex]::new($false, $Name)
        try {
            $got = $m.WaitOne(0)
        }
        catch [System.Threading.AbandonedMutexException] {
            # 上一个实例被硬杀过：互斥体被"遗弃"→ 拿的时候抛异常，但确实没有实例在跑。
            # 这里当成"拿到了"（好让 finally 把它释放掉，把遗弃状态清干净）。
            $got = $true
        }
        return (-not $got)
    }
    catch { return $false }
    finally {
        if ($m -and $got) { try { $m.ReleaseMutex() } catch { } }
        if ($m) { try { $m.Dispose() } catch { } }
    }
}

function Test-ManagerRunning {
    # 单实例互斥体是管理器的"我在跑"标志。
    return (Test-NamedMutexHeld -Name 'Local\CampusNetworkPath')
}

function Test-OwnRedialRunning {
    return [bool]($script:RedialProc -and -not $script:RedialProc.HasExited)
}

function Test-RedialRunning {
    # 同时检查本 GUI 拉起的重拨子进程与跨进程互斥体（CLI 或其它实例拉起的重拨脚本）。
    if (Test-OwnRedialRunning) { return $true }
    return (Test-NamedMutexHeld -Name 'Local\CampusNetworkRedialWorker')
}

function Get-StatusObject {
    # -Fresh：真跑一次 -StatusJson（要起一个进程，只在需要实时值时才用）。
    # 否则读管理器写的 logs\status.json —— 纯文件读。注意这个文件是引擎用 **UTF-8** 写的，
    # 和"子进程重定向输出用 ANSI 码页"是两回事，别混。
    param([switch]$Fresh)

    if (-not $Fresh) {
        if (-not (Test-Path -LiteralPath $script:StatusFile)) { return $null }
        # 引擎可能正在重写这个文件，所以同样用共享读（status.json 是 UTF-8）。
        $fileText = Read-FileShared -Path $script:StatusFile -Encoding ([Text.UTF8Encoding]::new($false))
        if (-not $fileText) { return $null }
        try { return ($fileText | ConvertFrom-Json) } catch { return $null }
    }
    $r = Invoke-Hidden -Target @($script:EnginePath, '-StatusJson') -TimeoutSeconds 60
    try { return ($r.Output | ConvertFrom-Json) } catch { return $null }
}

function Invoke-RestoreDialPriority {
    $r = Invoke-Hidden -Target @($script:EnginePath, '-RestoreDialPriority') -TimeoutSeconds 180
    $lines = @($r.Output -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    # 优先匹配实际的恢复结果行，避免抓到末尾 Write-Status 打印的 "已连接 ..."
    $summary = $lines | Where-Object {
        $_ -match '已经是拨号优先|写回电话簿失败|已重连，拨号重新成为默认网关|电话簿已还原|已经有一个网络管理器在运行'
    } | Select-Object -Last 1
    if (-not $summary) {
        $summary = $lines | Where-Object { $_ -match '失败|错误|ERROR|WARN|还原|恢复' } | Select-Object -Last 1
    }
    if (-not $r.Exited) {
        return [pscustomobject]@{ Ok = $false; Message = '执行超时（180 秒）'; Result = $r }
    }
    $ok = ($r.ExitCode -eq 0)
    $msg = if ($summary) { $summary } else { ('退出码 {0}' -f $r.ExitCode) }
    if (-not $ok -and $summary -and $summary -notmatch '退出码') {
        $msg = ('{0}（退出码 {1}）' -f $summary, $r.ExitCode)
    }
    return [pscustomobject]@{ Ok = $ok; Message = $msg; Result = $r }
}

function Restore-DialPriorityIfParked {
    param([pscustomobject]$Status = $null)
    $st = if ($Status) { $Status } else { Get-StatusObject -Fresh }
    if ($st) { $script:LastStatus = $st }
    if ($st -and [string]$st.parkSwitch -eq '0') {
        Add-Important '退出前检测到电话簿仍处于停放态（IpPrioritizeRemote=0），正在自动恢复拨号优先…'
        [System.Windows.Forms.Application]::DoEvents()
        $res = Invoke-RestoreDialPriority
        if ($res.Ok) {
            Add-Important ('退出前恢复拨号优先成功：{0}' -f $res.Message)
            return $true
        }
        Add-Important ('退出前恢复拨号优先失败：{0}' -f $res.Message)
        return $false
    }
    return $true
}

# ---------------------------------------------------------------- 游戏模式

function Start-GameMode {
    if (Test-ManagerRunning) { return 'already' }
    if (Test-RedialRunning) { return 'redial-running' }

    # 硬前提：热点必须先连上。这正是引擎自己的启动守卫，这里只是提前告诉用户为什么。
    $status = Get-StatusObject -Fresh
    if ($status) { $script:LastStatus = $status }
    if (-not $status -or -not $status.wifiAlive) { return 'no-wifi' }

    if (Test-Path -LiteralPath $script:StopFile) {
        Remove-Item -LiteralPath $script:StopFile -Force -ErrorAction SilentlyContinue
    }
    $engineProc = Start-Process -FilePath $script:PowerShellExe `
        -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Format-ProcessArg $script:EnginePath)) `
        -WindowStyle Hidden -PassThru
    try {
        # 短暂轮询互斥体以确认引擎确实拉起（而不是启动即报错退出）
        foreach ($i in 1..25) {
            if (Test-ManagerRunning) { return 'started' }
            if ($engineProc -and $engineProc.HasExited) { return 'failed' }
            Start-Sleep -Milliseconds 200
        }
        if (Test-ManagerRunning) { return 'started' }
        if ($engineProc -and $engineProc.HasExited) { return 'failed' }
        return 'starting'
    }
    finally {
        if ($engineProc) { try { $engineProc.Dispose() } catch { } }
    }
}

function Stop-GameMode {
    if (-not (Test-ManagerRunning)) { return 'not-running' }
    Enter-UiBusy
    try {
        Set-Content -LiteralPath $script:StopFile -Value ((Get-Date).ToString('s')) -Encoding ASCII
        $missingStopCount = 0
        foreach ($i in 1..60) {
            if (-not (Test-ManagerRunning)) {
                if (Test-Path -LiteralPath $script:StopFile) {
                    Remove-Item -LiteralPath $script:StopFile -Force -ErrorAction SilentlyContinue
                }
                return 'stopped'
            }
            # 若引擎处于启动窗口误清了 stop.req，连续两次未见且互斥体仍在时补写一次
            if (-not (Test-Path -LiteralPath $script:StopFile)) {
                $missingStopCount++
                if ($missingStopCount -ge 2 -and $i -lt 56 -and (Test-ManagerRunning)) {
                    try { Set-Content -LiteralPath $script:StopFile -Value ((Get-Date).ToString('s')) -Encoding ASCII } catch { }
                    $missingStopCount = 0
                }
            }
            else {
                $missingStopCount = 0
            }
            Start-Sleep -Milliseconds 500
            [System.Windows.Forms.Application]::DoEvents()
        }
        return 'timeout'
    }
    finally {
        Exit-UiBusy
    }
}

# ---------------------------------------------------------------- 重拨模式

function Remove-RedialStdinFile {
    if ($script:RedialStdinFile) {
        try {
            if (Test-Path -LiteralPath $script:RedialStdinFile) {
                Remove-Item -LiteralPath $script:RedialStdinFile -Force -ErrorAction SilentlyContinue
            }
        }
        catch { }
        $script:RedialStdinFile = $null
    }
}

function Clear-RedialFiles {
    $script:RedialOutFile = $null
    $script:RedialErrFile = $null
    $script:TailByteOffsets = @{}
    $script:TailDecoders = @{}
    $script:TailLineBuffers = @{}
}

function Get-RedialArgs {
    if ($script:RadioHighBandwidth.Checked) { return @('-HighBandwidthMode') }
    return @()
}

function Start-Redial {
    if (Test-RedialRunning) { return 'already' }
    if (Test-ManagerRunning) { return 'game-running' }

    Remove-RedialStdinFile

    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $script:RedialOutFile = Join-Path $script:LogDir ("redial-$stamp.out.txt")
    $script:RedialErrFile = Join-Path $script:LogDir ("redial-$stamp.err.txt")
    # 子进程的 stdin：
    #   - 勾了「继续盯着」→ 喂一长串 Y，等于替用户一直按脚本那个"输入 Y 继续测速或者重新拨号"
    #     的询问：拿到好出口不退出，隔一轮再探一次，探到坏的就自动重新拨号。
    #   - 没勾 → 给个空文件，读到 EOF 就按"其它键"处理并正常退出（一次性模式）。
    # 高速模式跑完自己就退，用不到这个输入。
    $script:KeepWatching = [bool]($script:ChkWatch.Checked -and -not $script:RadioHighBandwidth.Checked)
    $script:WatchNoticeShown = $false
    $script:RedialStdinFile = Join-Path $env:TEMP ("redial-$stamp.in.txt")
    if ($script:KeepWatching) {
        Set-Content -LiteralPath $script:RedialStdinFile -Value ((1..20000 | ForEach-Object { 'y' }) -join "`r`n") -Encoding ASCII
    }
    else {
        Set-Content -LiteralPath $script:RedialStdinFile -Value '' -Encoding ASCII
    }

    $script:RedialAllText = ''
    $script:TailByteOffsets = @{}
    $script:TailDecoders = @{}
    $script:TailLineBuffers = @{}
    $script:RedialDone = $false
    $script:RedialStartedAt = Get-Date   # 「已持续」从这里起算
    $script:RedialAttempts = 0           # 「已尝试 N 次」每个 run 从 0 起
    $script:RedialCycleAttempt = 0       # 盯着模式下当前周期的 Attempt 序号

    $extraArgs = @(Get-RedialArgs)
    $argl = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Format-ProcessArg $script:RedialPath)) +
        @($extraArgs | ForEach-Object { Format-ProcessArg $_ })
    $script:RedialArgText = if ($extraArgs.Count) { $extraArgs -join ' ' } else { '（默认：重拨到好出口）' }
    try {
        $script:RedialProc = Start-Process -FilePath $script:PowerShellExe -ArgumentList $argl -PassThru `
            -WindowStyle Hidden -RedirectStandardOutput $script:RedialOutFile `
            -RedirectStandardError $script:RedialErrFile -RedirectStandardInput $script:RedialStdinFile
    }
    catch {
        Remove-RedialStdinFile
        Clear-RedialFiles
        throw
    }
    Add-Important ('重拨模式已启动（{0}，pid={1}）。{2}' -f $script:RedialArgText, $script:RedialProc.Id, $(if ($script:KeepWatching) { '拿到好出口后会继续盯着。' } else { '拿到好出口就收工。' }))
    return 'started'
}

function Stop-Redial {
    param([string]$Reason = '你点了停止')

    if (-not (Test-OwnRedialRunning)) {
        Remove-RedialStdinFile
        return 'not-running'
    }
    Stop-ProcessTree -Process $script:RedialProc
    foreach ($i in 1..20) {
        Start-Sleep -Milliseconds 250
        if ($script:RedialProc.HasExited) { break }
    }
    Append-NewOutput -Path $script:RedialOutFile -Tag '重拨' -Flush
    Append-NewOutput -Path $script:RedialErrFile -Tag '重拨!' -Flush
    Remove-RedialStdinFile
    Clear-RedialFiles
    Add-Important ('重拨模式已停止（{0}）。' -f $Reason)
    $script:RedialDone = $true
    # 重拨脚本是先 disconnect 再 connect 的，如果在"断开之后、拨上之前"被杀，
    # 拨号会留在断开状态 —— 补拨一次，避免用户莫名其妙回到没拨号的状态。
    $st = Get-StatusObject -Fresh
    if ($st) { $script:LastStatus = $st }
    if ($st -and -not $st.dialConnected -and $st.dialName) {
        Add-Important ('检测到拨号是断开的，补拨一次：{0}' -f $st.dialName)
        $rd = Invoke-ProcessHidden -FilePath $script:RasdialExe -ArgumentList @($st.dialName) -TimeoutSeconds 45 -KeepStderr
        if ($rd.Exited -and $rd.ExitCode -eq 0) {
            Add-Important ('补拨成功：{0}' -f $st.dialName)
        }
        elseif (-not $rd.Exited) {
            Add-Important ('补拨超时（45 秒）：{0}' -f $st.dialName)
        }
        else {
            Add-Important ('补拨失败（rasdial 退出码 {0}）：{1}' -f $rd.ExitCode, $st.dialName)
        }
    }
    return 'stopped'
}

function Update-Redial {
    if (-not $script:RedialOutFile -and -not $script:RedialErrFile) { return }

    Append-NewOutput -Path $script:RedialOutFile -Tag '重拨'
    Append-NewOutput -Path $script:RedialErrFile -Tag '重拨!'

    $running = Test-OwnRedialRunning

    # 脚本找到好出口后会打印"好了喵"，然后停在 Read-Host 等你按键 ——
    # GUI 里没有键盘给它，所以看到这句就当作完成，顺手把那个进程树收掉（此时拨号是连着的，杀掉没有副作用）。
    # 勾了「继续盯着」时**不能**在这里收掉它：脚本那个 Read-Host 循环正是靠继续跑下去
    # 才实现"隔一轮再探一次"。只有一次性模式才在拿到好出口后把它收掉。
    if ($running -and $script:KeepWatching -and -not $script:WatchNoticeShown -and $script:RedialAllText -like '*好了喵*') {
        $script:WatchNoticeShown = $true
        Add-Important '重拨模式：已经拿到好出口 —— 按「继续盯着」在跑，之后隔一轮再探一次，坏了会自动重新拨号。'
    }
    if ($running -and -not $script:KeepWatching -and $script:RedialAllText -like '*好了喵*') {
        Stop-ProcessTree -Process $script:RedialProc
        Start-Sleep -Milliseconds 300
        Append-NewOutput -Path $script:RedialOutFile -Tag '重拨' -Flush
        Append-NewOutput -Path $script:RedialErrFile -Tag '重拨!' -Flush
        $script:RedialDone = $true
        Remove-RedialStdinFile
        Clear-RedialFiles
        Add-Important '重拨模式：已确认拿到好出口（好了喵）—— 本次完成。'
        $running = $false
    }

    if (-not $running -and -not $script:RedialDone -and $script:RedialProc) {
        Append-NewOutput -Path $script:RedialOutFile -Tag '重拨' -Flush
        Append-NewOutput -Path $script:RedialErrFile -Tag '重拨!' -Flush
        # 盯着模式下进程本不该退出（Stop-Redial 会先置 RedialDone，所以走到这里=提前退了）
        if ($script:KeepWatching) {
            Add-Important '⚠ 盯着模式下子进程提前退出了 —— 机制没生效，看上面的输出。'
        }
        # 不看退出码（Start-Process -PassThru 拿不到），直接看脚本自己打印的结论 —— 反而更准。
        $t = $script:RedialAllText
        $verdict =
        if ($t -like '*Current exit is a good campus-network exit*') { '当前出口是**好出口**（只测完成）' }
        elseif ($t -like '*Current exit is a bad campus-network exit*') { '当前出口是**坏出口**（只测完成）' }
        elseif ($t -like '*已达到*Mbps 目标*') { '已达速，高速模式完成' }
        elseif ($t -like '*No good exit was found*') { '尝试次数用完，没找到好出口（失败）' }
        elseif ($t -like '*好了喵*') { '找到好出口并确认，完成' }
        else { '进程已退出 —— 结论看上面的输出' }
        Add-Important ('重拨模式：结束 —— {0}' -f $verdict)
        $script:RedialDone = $true
        Remove-RedialStdinFile
        Clear-RedialFiles
    }
    elseif ($script:RedialDone) {
        Append-NewOutput -Path $script:RedialOutFile -Tag '重拨' -Flush
        Append-NewOutput -Path $script:RedialErrFile -Tag '重拨!' -Flush
        Remove-RedialStdinFile
        Clear-RedialFiles
    }
}

function Append-NewOutput {
    param([string]$Path, [string]$Tag, [switch]$Flush)

    if (-not $Path -or -not (Test-Path -LiteralPath $Path)) { return }

    if (-not $script:TailByteOffsets.ContainsKey($Tag)) { $script:TailByteOffsets[$Tag] = [int64]0 }
    if (-not $script:TailDecoders.ContainsKey($Tag)) { $script:TailDecoders[$Tag] = $script:ChildEncoding.GetDecoder() }
    if (-not $script:TailLineBuffers.ContainsKey($Tag)) { $script:TailLineBuffers[$Tag] = '' }

    # 按字节偏移增量读取 + 有状态 Decoder 解码，避免每 1s 从头重读整文件或撕裂多字节 GBK 字符。
    $chunk = ''
    $fs = $null
    try {
        $fs = New-Object System.IO.FileStream($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        $off = [int64]$script:TailByteOffsets[$Tag]
        if ($fs.Length -lt $off) {
            $off = [int64]0
            $script:TailDecoders[$Tag] = $script:ChildEncoding.GetDecoder()
            $script:TailLineBuffers[$Tag] = ''
        }
        $remaining = $fs.Length - $off
        if ($remaining -gt 0) {
            [void]$fs.Seek($off, [System.IO.SeekOrigin]::Begin)
            $bufSize = [int][Math]::Min($remaining, 262144)
            $buf = New-Object byte[] $bufSize
            $sb = New-Object System.Text.StringBuilder
            $decoder = $script:TailDecoders[$Tag]
            while ($remaining -gt 0) {
                $toRead = [int][Math]::Min($remaining, $buf.Length)
                $n = $fs.Read($buf, 0, $toRead)
                if ($n -le 0) { break }
                $off += $n
                $remaining -= $n
                $charCount = $decoder.GetCharCount($buf, 0, $n, $false)
                if ($charCount -gt 0) {
                    $chars = New-Object char[] $charCount
                    $got = $decoder.GetChars($buf, 0, $n, $chars, 0, $false)
                    if ($got -gt 0) { [void]$sb.Append($chars, 0, $got) }
                }
            }
            $script:TailByteOffsets[$Tag] = $off
            $chunk = $sb.ToString()
        }
        if ($Flush) {
            $decoder = $script:TailDecoders[$Tag]
            $empty = New-Object byte[] 0
            $charCount = $decoder.GetCharCount($empty, 0, 0, $true)
            if ($charCount -gt 0) {
                $chars = New-Object char[] $charCount
                $got = $decoder.GetChars($empty, 0, 0, $chars, 0, $true)
                if ($got -gt 0) { $chunk += (New-Object string($chars, 0, $got)) }
            }
        }
    }
    catch { return }
    finally {
        if ($fs) { try { $fs.Dispose() } catch { } }
    }

    if ($Tag -eq '重拨' -and $chunk.Length -gt 0) {
        $script:RedialAllText += $chunk
        # 盯着模式可能连跑几小时：不设上限这个字符串会把内存吃掉。
        # 只留最近 2MB —— "好了喵"这类标记是一出现就立刻处理的，削前面不影响判定。
        if ($script:RedialAllText.Length -gt 2MB) {
            $script:RedialAllText = $script:RedialAllText.Substring($script:RedialAllText.Length - 2MB)
        }
    }

    # 只在收到完整换行符时切行输出，未换行的尾部片段留在行缓冲里等下次补齐。
    $combined = $script:TailLineBuffers[$Tag] + $chunk
    $completeLines = @()
    if ($combined.Length -gt 0) {
        $lastNl = $combined.LastIndexOf("`n")
        if ($lastNl -ge 0) {
            $readyPart = $combined.Substring(0, $lastNl)
            $script:TailLineBuffers[$Tag] = $combined.Substring($lastNl + 1)
            $completeLines = @($readyPart -split "`n")
        }
        else {
            $script:TailLineBuffers[$Tag] = $combined
        }
    }
    if ($Flush -and $script:TailLineBuffers[$Tag].Length -gt 0) {
        $completeLines += $script:TailLineBuffers[$Tag]
        $script:TailLineBuffers[$Tag] = ''
    }

    foreach ($line in $completeLines) {
        $t = $line.TrimEnd("`r", ' ', "`t")
        if (-not $t) { continue }

        if ($Tag -eq '重拨') {
            # 重拨脚本每换一个出口就会打一行 "Attempt N"（高速模式是"第 N 次连接尝试"）。
            # 盯着模式下新一轮重拨会从 Attempt 1 重新计数：检测周期重置并累加总尝试次数，不卡高水位。
            $m = [regex]::Match($t, 'Attempt\s+(\d+)|第\s*(\d+)\s*次连接尝试')
            if ($m.Success) {
                $v = if ($m.Groups[1].Success) { [int]$m.Groups[1].Value } else { [int]$m.Groups[2].Value }
                if ($script:KeepWatching) {
                    if ($v -le $script:RedialCycleAttempt) {
                        $script:RedialAttempts++
                    }
                    else {
                        $script:RedialAttempts += ($v - $script:RedialCycleAttempt)
                    }
                    $script:RedialCycleAttempt = $v
                }
                else {
                    if ($v -gt $script:RedialAttempts) { $script:RedialAttempts = $v }
                    $script:RedialCycleAttempt = $v
                }
            }
            if ($t -like '*好了喵*') {
                $script:RedialCycleAttempt = 0
            }
        }

        # 「继续盯着」模式下 Read-Host 会把喂进去的那个 y 回显出来（每轮一行），别让它刷屏
        if ($t -match '^\s*y\s*$') { continue }
        # 探测表 / 测速结果不进日志（用户 2026-09-19 要求：盯着时每轮一张表会把日志淹掉）。
        # 原始输出**始终完整**留在 logs\redial-*.out.txt，要看去那个文件。
        # 结论类（好了喵 / 找到好出口 / 已达标 / 拨号失败）照常显示 —— 那是状态不是表格。
        if ($t -match '^\s*Try Url\b') { continue }
        if ($t -match '^\s*-{2,}\s+-{2,}') { continue }
        if ($t -match '^\s*\d+\s+https?://') { continue }
        if ($t -match 'Campus exit probe passed') { continue }
        if ($t -match '测速结果：') { continue }
        Add-LogLine ('[{0}] {1}' -f $Tag, $t)
    }
}

# ---------------------------------------------------------------- 界面

$form = New-Object System.Windows.Forms.Form
$form.Text = '校园网网络管理器'
$form.Size = New-Object System.Drawing.Size(560, 745)
$form.StartPosition = 'CenterScreen'
$form.FormBorderStyle = 'FixedDialog'
$form.MaximizeBox = $false

$fontUi = New-Object System.Drawing.Font('Microsoft YaHei UI', 9)
$fontMono = New-Object System.Drawing.Font('Consolas', 9)

function New-UiLabel {
    param([string]$Text, [int]$X, [int]$Y, [int]$W, [int]$H = 22, [bool]$Bold = $false, [System.Drawing.Color]$Color = [System.Drawing.Color]::Black)
    $l = New-Object System.Windows.Forms.Label
    $l.Text = $Text
    $l.Location = New-Object System.Drawing.Point($X, $Y)
    $l.Size = New-Object System.Drawing.Size($W, $H)
    $l.Font = if ($Bold) { New-Object System.Drawing.Font('Microsoft YaHei UI', 9, [System.Drawing.FontStyle]::Bold) } else { $fontUi }
    $l.ForeColor = $Color
    return $l
}

$form.Controls.Add((New-UiLabel -Text '实时状态' -X 16 -Y 12 -W 200 -Bold $true))

$lblStatus = New-Object System.Windows.Forms.Label
$lblStatus.Location = New-Object System.Drawing.Point(16, 36)
$lblStatus.Size = New-Object System.Drawing.Size(505, 140)
$lblStatus.Font = $fontMono
$lblStatus.Text = '读取中...'
$form.Controls.Add($lblStatus)

$btnRefresh = New-Object System.Windows.Forms.Button
$btnRefresh.Text = '重新检测'
$btnRefresh.Location = New-Object System.Drawing.Point(410, 178)
$btnRefresh.Size = New-Object System.Drawing.Size(110, 26)
$form.Controls.Add($btnRefresh)

# ---------------------------------------------------------------- 模式（两个标签页）

$tabs = New-Object System.Windows.Forms.TabControl
$tabs.Location = New-Object System.Drawing.Point(16, 208)
$tabs.Size = New-Object System.Drawing.Size(508, 292)
$tabs.Font = $fontUi
$form.Controls.Add($tabs)

# ---- 标签页 1：正常重拨模式
$pageRedial = New-Object System.Windows.Forms.TabPage
$pageRedial.Text = '正常重拨模式'
$pageRedial.UseVisualStyleBackColor = $true
$tabs.Controls.Add($pageRedial)

$pageRedial.Controls.Add((New-UiLabel -Text '重新拨号，直到三轮探测确认拿到好出口。' -X 12 -Y 10 -W 470))

$grpMode = New-Object System.Windows.Forms.GroupBox
$grpMode.Text = '运行方式'
$grpMode.Location = New-Object System.Drawing.Point(12, 38)
$grpMode.Size = New-Object System.Drawing.Size(470, 90)
$grpMode.Font = $fontUi
$pageRedial.Controls.Add($grpMode)

$script:RadioPlain = New-Object System.Windows.Forms.RadioButton
$script:RadioPlain.Text = '普通重拨（默认）：一直换出口，直到拿到好出口'
$script:RadioPlain.Location = New-Object System.Drawing.Point(12, 18)
$script:RadioPlain.Size = New-Object System.Drawing.Size(440, 22)
$script:RadioPlain.Font = $fontUi
$script:RadioPlain.Checked = $true
$grpMode.Controls.Add($script:RadioPlain)

$script:RadioHighBandwidth = New-Object System.Windows.Forms.RadioButton
$script:RadioHighBandwidth.Text = '高速模式：重拨到西电测速超过 150 Mbps'
$script:RadioHighBandwidth.Location = New-Object System.Drawing.Point(12, 40)
$script:RadioHighBandwidth.Size = New-Object System.Drawing.Size(440, 22)
$script:RadioHighBandwidth.Font = $fontUi
$grpMode.Controls.Add($script:RadioHighBandwidth)

# 「继续盯着」的开关：勾上时给脚本喂一串 Y，等于替用户一直按它那个
# "输入 Y 继续测速或者重新拨号"的询问 —— 于是拿到好出口之后它不会退出，
# 而是隔一轮再探一次，探到坏的就自动重新拨号。
$script:ChkWatch = New-Object System.Windows.Forms.CheckBox
$script:ChkWatch.Text = '拿到好出口后继续盯着（不退出；坏了自动重新拨号）'
$script:ChkWatch.Location = New-Object System.Drawing.Point(12, 64)
$script:ChkWatch.Size = New-Object System.Drawing.Size(440, 22)
$script:ChkWatch.Font = $fontUi
$script:ChkWatch.Checked = $true
$grpMode.Controls.Add($script:ChkWatch)

$btnRedialStart = New-Object System.Windows.Forms.Button
$btnRedialStart.Text = '开始'
$btnRedialStart.Location = New-Object System.Drawing.Point(12, 136)
$btnRedialStart.Size = New-Object System.Drawing.Size(96, 30)
$pageRedial.Controls.Add($btnRedialStart)

$btnRedialStop = New-Object System.Windows.Forms.Button
$btnRedialStop.Text = '停止'
$btnRedialStop.Location = New-Object System.Drawing.Point(116, 136)
$btnRedialStop.Size = New-Object System.Drawing.Size(96, 30)
$btnRedialStop.Enabled = $false
$pageRedial.Controls.Add($btnRedialStop)

$lblRedialState = New-Object System.Windows.Forms.Label
$lblRedialState.Location = New-Object System.Drawing.Point(224, 142)
$lblRedialState.Size = New-Object System.Drawing.Size(258, 22)
$lblRedialState.Font = $fontUi
$lblRedialState.ForeColor = [System.Drawing.Color]::DimGray
$lblRedialState.Text = '未运行'
$pageRedial.Controls.Add($lblRedialState)

$lblRedialHint = New-Object System.Windows.Forms.Label
$lblRedialHint.Location = New-Object System.Drawing.Point(12, 170)
$lblRedialHint.Size = New-Object System.Drawing.Size(470, 38)
$lblRedialHint.Font = New-Object System.Drawing.Font('Microsoft YaHei UI', 8)
$lblRedialHint.ForeColor = [System.Drawing.Color]::DimGray
$lblRedialHint.Text = '输出会实时显示在下面的日志区；完整输出另外留在 logs\redial-*.out.txt。'
$pageRedial.Controls.Add($lblRedialHint)

# ---- 标签页 2：游戏模式
$pageGame = New-Object System.Windows.Forms.TabPage
$pageGame.Text = '游戏模式'
$pageGame.UseVisualStyleBackColor = $true
$tabs.Controls.Add($pageGame)

$pageGame.Controls.Add((New-UiLabel -Text '常驻后台：Wi-Fi 保底 + 拨号主用自动切换，换出口时你几乎无感。' -X 12 -Y 10 -W 470))

$chkAutoStart = New-Object System.Windows.Forms.CheckBox
$chkAutoStart.Text = '开机自启（登录后自动开游戏模式，走最高权限计划任务）'
$chkAutoStart.Location = New-Object System.Drawing.Point(14, 40)
$chkAutoStart.Size = New-Object System.Drawing.Size(460, 24)
$chkAutoStart.Font = $fontUi
$pageGame.Controls.Add($chkAutoStart)

$btnGameToggle = New-Object System.Windows.Forms.Button
$btnGameToggle.Text = '开启游戏模式'
$btnGameToggle.Location = New-Object System.Drawing.Point(12, 74)
$btnGameToggle.Size = New-Object System.Drawing.Size(150, 34)
$pageGame.Controls.Add($btnGameToggle)

$lblGameHint = New-Object System.Windows.Forms.Label
$lblGameHint.Location = New-Object System.Drawing.Point(12, 116)
$lblGameHint.Size = New-Object System.Drawing.Size(470, 84)
$lblGameHint.Font = New-Object System.Drawing.Font('Microsoft YaHei UI', 8)
$lblGameHint.ForeColor = [System.Drawing.Color]::DimGray
$lblGameHint.Text = '只保证一直都有可用网络，可能会在校园网与热点之间切换，不保证游戏时的稳定性。'
$pageGame.Controls.Add($lblGameHint)

# ---------------------------------------------------------------- 日志区 + 共用工具

$form.Controls.Add((New-UiLabel -Text '日志' -X 16 -Y 508 -W 200 -Bold $true))

$txtOutput = New-Object System.Windows.Forms.RichTextBox
$txtOutput.Location = New-Object System.Drawing.Point(16, 530)
$txtOutput.Size = New-Object System.Drawing.Size(508, 126)
# 用 RichTextBox 才能逐段上色（普通 TextBox 整块只能一个颜色）。
# WordWrap 关掉、双滚动条：探测表那种长行不折行，横向滚过去看（按计划定的）。
$txtOutput.ReadOnly = $true
$txtOutput.WordWrap = $false
$txtOutput.ScrollBars = 'Both'
$txtOutput.DetectUrls = $false
$txtOutput.Font = $fontMono
$txtOutput.BackColor = [System.Drawing.Color]::White
$form.Controls.Add($txtOutput)

$btnRestore = New-Object System.Windows.Forms.Button
$btnRestore.Text = '恢复拨号优先'
$btnRestore.Location = New-Object System.Drawing.Point(16, 664)
$btnRestore.Size = New-Object System.Drawing.Size(121, 30)
$form.Controls.Add($btnRestore)

$btnBoth = New-Object System.Windows.Forms.Button
$btnBoth.Text = '测试出口'
$btnBoth.Location = New-Object System.Drawing.Point(145, 664)
$btnBoth.Size = New-Object System.Drawing.Size(121, 30)
$form.Controls.Add($btnBoth)

# 一个按钮干两件事：拨号连着就断开、断开就拨上（标签跟着状态变）。
# 断开不碰电话簿开关 —— 下次拨上来照样是"拨号优先"。
$btnDial = New-Object System.Windows.Forms.Button
$btnDial.Text = '断开拨号'
$btnDial.Location = New-Object System.Drawing.Point(274, 664)
$btnDial.Size = New-Object System.Drawing.Size(121, 30)
$form.Controls.Add($btnDial)

# 真正退出（会先问要不要把正在跑的模式一起停掉）
$btnExit = New-Object System.Windows.Forms.Button
$btnExit.Text = '退出'
$btnExit.Location = New-Object System.Drawing.Point(403, 664)
$btnExit.Size = New-Object System.Drawing.Size(121, 30)
$form.Controls.Add($btnExit)

# 日志配色（按计划）：重点=橙，普通=黑。
# 重点 = 模式开停与结果 / 「测试出口」的结果 / 失败与警告；
# 普通 = 重拨探测表流、"正在…"这类过程、界面诊断。
$script:LogOrange = [System.Drawing.Color]::DarkOrange

function Add-LogLine {
    param([string]$Text, [System.Drawing.Color]$Color = [System.Drawing.Color]::Black)
    # **先落盘再写界面**：界面那半句万一抛（控件状态异常之类），日志不该跟着一起丢。
    # 落盘是纯文本、不带颜色。
    try {
        $logFile = Join-Path $script:LogDir 'ui.log'
        # 注意别写成 `if (Test-Path X -and (Get-Item X).Length ...)`：
        # -and 会被当成 Test-Path 的参数，后面的 Get-Item **无条件求值**、短路失效，
        # 文件不存在时直接抛 ItemNotFoundException —— 实测踩过，整句日志都会没。
        if (Test-Path -LiteralPath $logFile) {
            if ((Get-Item -LiteralPath $logFile).Length -gt 256KB) {
                Move-Item -LiteralPath $logFile -Destination (Join-Path $script:LogDir 'ui.log.1') -Force
            }
        }
        [IO.File]::AppendAllText($logFile,
            ('{0} {1}{2}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Text, [Environment]::NewLine),
            [Text.UTF8Encoding]::new($false))
    }
    catch { }
    try {
        # RichTextBox 靠 SelectionColor 指定这段文字的颜色：
        # 定位到末尾 → 设色 → 追加 → **复位回黑**（否则后面全跟着变色）→ 滚到末尾。
        $txtOutput.SelectionStart = $txtOutput.TextLength
        $txtOutput.SelectionLength = 0
        $txtOutput.SelectionColor = $Color
        $txtOutput.AppendText(('[{0}] {1}{2}' -f (Get-Date -Format 'HH:mm:ss'), $Text, [Environment]::NewLine))
        $txtOutput.SelectionColor = [System.Drawing.Color]::Black
        $txtOutput.ScrollToCaret()
        # 上限：重拨"盯着"时日志会一直涨，从头削掉一段（只保最近的）。
        # RichTextBox 在 ReadOnly=$true 时写 SelectedText 是静默空操作，必须临时解除只读。
        if ($txtOutput.TextLength -gt 120000) {
            $txtOutput.ReadOnly = $false
            try {
                $txtOutput.SelectionStart = 0
                $txtOutput.SelectionLength = 40000
                $txtOutput.SelectedText = ''
            }
            finally {
                $txtOutput.ReadOnly = $true
                $txtOutput.SelectionStart = $txtOutput.TextLength
                $txtOutput.SelectionLength = 0
                $txtOutput.ScrollToCaret()
            }
        }
    }
    catch { }
}

function Add-Important {
    # 重点行：和 Add-LogLine 同样写盘，只是标成橙色。
    # 想改"什么算重点/什么颜色"只动这里，不用到处手写 -Color。
    param([string]$Text)
    Add-LogLine -Text $Text -Color $script:LogOrange
}

# ---------------------------------------------------------------- 刷新

$script:SuppressEvents = $false
$script:UiBusyDepth = 0
$script:RedialProc = $null
$script:RedialOutFile = $null
$script:RedialErrFile = $null
$script:RedialStdinFile = $null
$script:RedialAllText = ''
$script:RedialDone = $false
$script:KeepWatching = $false       # 本轮重拨是否启用了「拿到好出口后继续盯着」
$script:WatchNoticeShown = $false   # 那条"已拿到好出口、继续盯着"的日志只写一次
$script:TailByteOffsets = @{}
$script:TailDecoders = @{}
$script:TailLineBuffers = @{}
$script:LastStatus = $null
$script:FreshStatusDue = [datetime]::MinValue
$script:CarrierEvidence = ''   # 「重新检测」时做一次行为确认（curl 看源地址），显示在状态面板最后一行
$script:RedialStartedAt = $null         # 重拨模式这一轮的起点（用来算"已持续"）
$script:RedialAttempts = 0              # 从重拨脚本输出里抓到的累计尝试次数
$script:RedialCycleAttempt = 0          # 盯着模式下当前重拨周期内的 Attempt 序号
$script:EngineRunningForStatus = $false # 面板上的时长只在引擎真的在跑时外推，否则会一直往上飘

function Enter-UiBusy {
    $script:UiBusyDepth++
    if ($script:UiBusyDepth -eq 1) {
        try { $timer.Stop() } catch { }
        try { $form.UseWaitCursor = $true } catch { }
        foreach ($ctrl in @($btnRefresh, $btnRedialStart, $btnRedialStop, $btnGameToggle, $chkAutoStart, $btnRestore, $btnBoth, $btnDial, $btnExit, $script:RadioPlain, $script:RadioHighBandwidth, $script:ChkWatch)) {
            try { $ctrl.Enabled = $false } catch { }
        }
        Update-CloseButton -AllowClose $false
    }
}

function Exit-UiBusy {
    if ($script:UiBusyDepth -gt 0) { $script:UiBusyDepth-- }
    if ($script:UiBusyDepth -eq 0) {
        try { $form.UseWaitCursor = $false } catch { }
        if (-not $script:ReallyExiting -and -not $form.IsDisposed) {
            try { $btnRefresh.Enabled = $true } catch { }
            try { $btnExit.Enabled = $true } catch { }
            try { Update-UiStates -S $script:LastStatus } catch { }
            try { $timer.Start() } catch { }
        }
    }
}

function Format-Elapsed {
    # 和引擎控制台那行一个口径：X 分 Y 秒 / X 小时 Y 分 Y 秒
    param([int]$Seconds)
    if ($Seconds -lt 0) { $Seconds = 0 }
    $h = [int][Math]::Floor($Seconds / 3600)
    $m = [int][Math]::Floor(($Seconds % 3600) / 60)
    $s = $Seconds % 60
    if ($h -gt 0) { return ('{0} 小时 {1} 分 {2} 秒' -f $h, $m, $s) }
    if ($m -gt 0) { return ('{0} 分 {1} 秒' -f $m, $s) }
    return ('{0} 秒' -f $s)
}

function Format-StatusText {
    param([pscustomobject]$S)

    $carrierText = switch -Wildcard ($S.carrier) {
        'pppoe' { '拨号（校园网）' }
        'wifi' { 'Wi-Fi（热点）' }
        default { [string]$S.carrier }
    }
    # 把引擎内部的状态名翻成人话 —— 原来直接把 parked/primary 打出来，
    # 再加上"流量跟着 Wi-Fi 走"那句固定文案，主用时会显得自相矛盾。
    $stateText = switch -Wildcard ($S.state) {
        'idle' { '未运行' }
        'starting' { '启动中' }
        'dialing' { '正在拨号换出口：流量还在 Wi-Fi 上，你不受影响' }
        'verifying' { '正在验证出口' }
        'parked' { '停放中：流量走 Wi-Fi，拨号在后台当候选' }
        'primary' { '主用中：流量走拨号' }
        'stopping' { '正在停止' }
        'stopped' { '已停止' }
        default { [string]$S.state }
    }
    $dialText = if ($S.dialConnected) { ('已连接 {0}' -f $S.dialIp) } else { '未连接' }
    # 主用时拨号是引擎临时加的路由，电话簿开关仍然是 0，所以别把 0 一律叫"停放态"。
    $parkText = if ($S.parkSwitch -eq '0') {
        '0（拨号自己不装默认路由；引擎要切主用时才临时加一条）'
    }
    else { '1（拨号一连上就是默认网关）' }
    # 这一对刻意分开显示：电话簿说"停放"、而拨号仍握着默认路由，就是引擎在主用。
    $holdsText = if ($S.dialHoldsDefault) { '是' } else { '否' }
    # 「健康已持续」要每秒都在走：引擎每轮才重写一次状态，所以这里按状态里的时间戳本地外推。
    # 只在引擎确实在跑时外推（否则引擎一停这个数会一直往上飘），并且最多补 20 秒。
    $healthSecs = 0
    if ($S.healthySeconds) { $healthSecs = [int]$S.healthySeconds }
    if ($healthSecs -gt 0 -and $script:EngineRunningForStatus) {
        try {
            $takenAt = [datetime]::ParseExact([string]$S.time, 'yyyy-MM-dd HH:mm:ss', $null)
            $delta = ((Get-Date) - $takenAt).TotalSeconds
            if ($delta -gt 0) { $healthSecs += [int][Math]::Floor([Math]::Min($delta, 20)) }
        }
        catch { }
    }
    $healthyText = if ($healthSecs -gt 0) { Format-Elapsed -Seconds $healthSecs } else { '—' }

    $lines = @(
        ('当前承载   ：{0}' -f $carrierText)
        ('运行状态   ：{0}' -f $stateText)
        ('健康已持续 ：{0}' -f $healthyText)
        ('最近检查   ：{0}' -f $(if ($S.lastCheck) { $S.lastCheck } else { '—' }))
        ('拨号       ：{0}' -f $dialText)
        ('拨号尝试   ：本会话第 {0} 次{1}' -f [int]$S.dialAttempts, $(if ([int]$S.dialFailStreak -gt 0) { ('（当前连续失败 {0} 次）' -f [int]$S.dialFailStreak) } else { '' }))
        ('电话簿开关 ：{0}' -f $parkText)
        ('拨号握默认 ：{0}' -f $holdsText)
        ('Wi-Fi      ：{0} {1} {2}   保底可用：{3}' -f $S.wifiName, $S.wifiStatus, $S.wifiIp, $(if ($S.wifiAlive) { '是' } else { '否' }))
    )
    if ($script:CarrierEvidence) { $lines += ('行为确认   ：{0}' -f $script:CarrierEvidence) }
    $lines += ('状态时间   ：{0}' -f $S.time)
    return ($lines -join [Environment]::NewLine)
}

function Get-CarrierEvidence {
    # "当前承载"是路由表算出来的（预选），这里补一次**行为真相**：发一个请求，看源地址是哪条路。
    # 这是唯一可信的判据（路由表在两种"没有默认路由"的状态下会说谎）。
    param([pscustomobject]$S)
    if (-not $S) { return '拿不到状态，没法做行为确认' }
    try {
        $cr = Invoke-ProcessHidden -FilePath $script:CurlExe `
            -ArgumentList @('--noproxy', '*', '-s', '-o', 'NUL', '--max-time', '6', '-4', '-w', '%{http_code}|%{local_ip}', 'https://kernel.org/') `
            -TimeoutSeconds 12
        $raw = $cr.Output
    }
    catch { return '行为确认失败：curl 起不来' }
    $parts = ([string]$raw) -split '\|'
    $src = if ($parts.Count -ge 2) { $parts[1].Trim() } else { '' }
    if (-not $src) { return '没拿到源地址（目标不可达？）' }
    $which = if ($src -eq $S.dialIp) { '拨号' } elseif ($src -eq $S.wifiIp) { 'Wi-Fi' } else { ('未知接口 ' + $src) }
    $match = if (($S.carrier -eq 'pppoe' -and $which -eq '拨号') -or ($S.carrier -eq 'wifi' -and $which -eq 'Wi-Fi')) { '与上面的承载一致 ✓' } else { '⚠ 与上面的承载不一致！' }
    return ('这次请求源地址 = {0}（{1}）{2}' -f $src, $which, $match)
}

function Update-UiStates {
    param([pscustomobject]$S)

    $gameRunning = Test-ManagerRunning
    $ownRedialRunning = Test-OwnRedialRunning
    $externalRedialRunning = (-not $ownRedialRunning) -and (Test-RedialRunning)
    $redialRunning = $ownRedialRunning -or $externalRedialRunning
    $wifiOk = [bool]($S -and $S.wifiAlive)

    $script:SuppressEvents = $true
    try {
        # ---- 重拨模式
        $btnRedialStart.Enabled = (-not $redialRunning) -and (-not $gameRunning)
        $btnRedialStop.Enabled = $ownRedialRunning
        $script:RadioPlain.Enabled = -not $redialRunning
        $script:RadioHighBandwidth.Enabled = -not $redialRunning
        $script:ChkWatch.Enabled = (-not $redialRunning) -and (-not $script:RadioHighBandwidth.Checked)

        if ($ownRedialRunning) {
            # 定时器 1 秒一轮，所以这两项是每秒在走字的：已尝试几次 + 已持续多久。
            $elapsed = '—'
            if ($script:RedialStartedAt) {
                $elapsed = Format-Elapsed -Seconds ([int]((Get-Date) - $script:RedialStartedAt).TotalSeconds)
            }
            # 启用了「继续盯着」就用「盯着中」代替「运行中」—— 字数一样，标签宽度不用改。
            $head = if ($script:KeepWatching) { '盯着中' } else { '运行中' }
            $lblRedialState.Text = ('{0} · 尝试 {1} 次 · {2}' -f $head, $script:RedialAttempts, $elapsed)
            $lblRedialState.ForeColor = [System.Drawing.Color]::DarkGreen
            $lblRedialHint.Text = if ($script:KeepWatching) {
                '盯着中：拿到好出口不退出，隔一轮再探一次，坏了自动重拨；要收工点「停止」。'
            }
            else {
                '正在跑，日志区会实时更新；要停就点「停止」。'
            }
        }
        elseif ($externalRedialRunning) {
            $lblRedialState.Text = '外部重拨脚本运行中'
            $lblRedialState.ForeColor = [System.Drawing.Color]::Firebrick
            $lblRedialHint.Text = '检测到另一个重拨脚本正在运行（互斥）。请等它结束或先关闭那个窗口。'
        }
        elseif ($gameRunning) {
            $lblRedialState.Text = '被游戏模式占用'
            $lblRedialState.ForeColor = [System.Drawing.Color]::Firebrick
            $lblRedialHint.Text = '游戏模式在跑（两个模式都要动拨号，所以互斥）。先关掉游戏模式再重拨。'
        }
        elseif ($script:RedialDone) {
            $lblRedialState.Text = '已结束（看日志区）'
            $lblRedialState.ForeColor = [System.Drawing.Color]::DimGray
            $lblRedialHint.Text = '输出会实时显示在下面的日志区；这次的完整输出另外留在 logs\redial-*.out.txt。'
        }
        else {
            $lblRedialState.Text = '未运行'
            $lblRedialState.ForeColor = [System.Drawing.Color]::DimGray
            $lblRedialHint.Text = '输出会实时显示在下面的日志区；这次的完整输出另外留在 logs\redial-*.out.txt。'
        }

        # ---- 游戏模式
        $btnGameToggle.Text = if ($gameRunning) { '关闭游戏模式' } else { '开启游戏模式' }
        # 热点没连时置灰；已经在跑时不置灰，否则热点掉了用户就没法从界面把它关掉。
        $btnGameToggle.Enabled = (-not $redialRunning) -and ($wifiOk -or $gameRunning)
        $chkAutoStart.Enabled = -not $redialRunning

        if ($gameRunning) {
            # 文案必须跟着真实状态走：原来固定写"流量跟着 Wi-Fi 走"，
            # 可一旦它把拨号晋升成主用（state=primary），那句话就是错的。
            $modeLine = switch -Wildcard ([string]$S.state) {
                'primary' { '游戏模式运行中：【拨号正在承载】—— 这个出口已通过三轮验证；变坏会立刻退回 Wi-Fi。' }
                'parked' { '游戏模式运行中：【流量走 Wi-Fi】—— 拨号在后台当候选，确认到好出口才会切过去。' }
                'dialing' { '游戏模式运行中：正在换出口（流量还在 Wi-Fi 上，你不受影响）。' }
                'verifying' { '游戏模式运行中：正在验证新出口（还在 Wi-Fi 上）。' }
                default { '游戏模式运行中：正在启动或切换（看上面的状态行）。' }
            }
            $lblGameHint.Text = $modeLine + [Environment]::NewLine + '只保证一直都有可用网络，可能会在校园网与热点之间切换，不保证游戏时的稳定性。'
            $lblGameHint.ForeColor = [System.Drawing.Color]::DimGray
        }
        elseif ($redialRunning) {
            $lblGameHint.Text = '重拨模式在跑（两个模式都要动拨号，所以互斥）。先停掉重拨再开游戏模式。'
            $lblGameHint.ForeColor = [System.Drawing.Color]::Firebrick
        }
        elseif (-not $wifiOk) {
            $lblGameHint.Text = '⚠ 请先连上热点（Wi-Fi）再开游戏模式：它靠"把拨号停放到 Wi-Fi 旁边"工作，没有 Wi-Fi 会让流量没有出路。'
            $lblGameHint.ForeColor = [System.Drawing.Color]::Firebrick
        }
        else {
            $lblGameHint.Text = '只保证一直都有可用网络，可能会在校园网与热点之间切换，不保证游戏时的稳定性。'
            $lblGameHint.ForeColor = [System.Drawing.Color]::DimGray
        }

        # ---- 恢复拨号优先：有任一模式在跑时置灰，避免跟管理器/重拨抢电话簿与拨号。
        $btnRestore.Enabled = (-not $redialRunning) -and (-not $gameRunning)
        # ---- 测试出口：游戏模式会拿同一批 canary 做 /32 验证、重拨模式在不停换出口 ——
        #      两边都会让这一轮数字不可信（错的可用性 / 错的网速），所以直接置灰，比事后警告可靠。
        $btnBoth.Enabled = (-not $redialRunning) -and (-not $gameRunning)
        # ---- 拨号开关按钮：跑着模式时别去跟它们抢拨号
        $btnDial.Enabled = (-not $redialRunning) -and (-not $gameRunning)
        $btnDial.Text = if ($S -and $S.dialConnected) { '断开拨号' } else { '拨号' }
        # ---- 标题栏 X：有本界面管理的模式在跑就不给关（系统菜单置灰；FormClosing 另外拦一道）
        if ($script:UiBusyDepth -gt 0) {
            foreach ($ctrl in @($btnRefresh, $btnRedialStart, $btnRedialStop, $btnGameToggle, $chkAutoStart, $btnRestore, $btnBoth, $btnDial, $btnExit, $script:RadioPlain, $script:RadioHighBandwidth, $script:ChkWatch)) {
                $ctrl.Enabled = $false
            }
            Update-CloseButton -AllowClose $false
        }
        else {
            Update-CloseButton -AllowClose (-not ($gameRunning -or $ownRedialRunning))
        }
    }
    finally { $script:SuppressEvents = $false }
}

function Update-AutoStartSwitch {
    $r = Invoke-Hidden -Target @($script:AutoStartPath, '-StatusJson') -TimeoutSeconds 30
    $script:SuppressEvents = $true
    try {
        try { $chkAutoStart.Checked = [bool](($r.Output | ConvertFrom-Json).manager) } catch { }
    }
    finally { $script:SuppressEvents = $false }
}

function Update-Status {
    # 定时调用。要点：**管理器没在跑的时候不能信 logs\status.json** ——
    # 那是上一次运行留下的快照，可能过期很久（实测碰到过面板显示一天前的状态，
    # 表现就是"明明连着 Wi-Fi 却开不了游戏模式"）。没在跑就自己实时查，但别每秒起进程：最多 8 秒一次。
    param([switch]$Fresh)

    $s = $null
    $script:EngineRunningForStatus = Test-ManagerRunning
    if ($script:EngineRunningForStatus) {
        # 管理器在跑：status.json 每轮都在重写，读文件最省。
        $s = Get-StatusObject
    }
    elseif ($Fresh -or $script:FreshStatusDue -le (Get-Date)) {
        $script:FreshStatusDue = (Get-Date).AddSeconds(8)
        $s = Get-StatusObject -Fresh
    }

    if (-not $s) { $s = $script:LastStatus }   # 这次没查到就先用上一次的
    if (-not $s) {
        $lblStatus.Text = '正在读取状态…（管理器没在跑时每 8 秒实时查一次）'
        Update-UiStates -S $null
        return $null
    }
    $script:LastStatus = $s
    $lblStatus.Text = Format-StatusText -S $s
    Update-UiStates -S $s
    return $s
}

# ---------------------------------------------------------------- 事件

$onRedialModeChanged = {
    if ($script:SuppressEvents) { return }
    $script:ChkWatch.Enabled = (-not (Test-RedialRunning)) -and (-not $script:RadioHighBandwidth.Checked)
}
$script:RadioPlain.Add_CheckedChanged($onRedialModeChanged)
$script:RadioHighBandwidth.Add_CheckedChanged($onRedialModeChanged)

$btnRefresh.Add_Click({
    if ($script:UiBusyDepth -gt 0) { return }
    Enter-UiBusy
    try {
        $s = Get-StatusObject -Fresh
        $script:FreshStatusDue = (Get-Date).AddSeconds(8)
        if ($s) {
            $script:LastStatus = $s
            # 顺手做一次行为确认：路由表只能"预选"，源地址才是真相。
            $script:CarrierEvidence = Get-CarrierEvidence -S $s
            $script:FreshStatusDue = (Get-Date).AddSeconds(8)
            Update-Status | Out-Null
            Update-AutoStartSwitch
            Add-Important ('已重新检测。行为确认：' + $script:CarrierEvidence)
        }
        else {
            $script:CarrierEvidence = ''
            Update-Status | Out-Null
            Update-AutoStartSwitch
            Add-Important '重新检测失败：未能获取实时状态。'
        }
    }
    finally { Exit-UiBusy }
})

$btnRedialStart.Add_Click({
    if ($script:UiBusyDepth -gt 0) { return }
    Enter-UiBusy
    try {
        $r = Start-Redial
        switch ($r) {
            'game-running' {
                [System.Windows.Forms.MessageBox]::Show(
                    '游戏模式正在跑。两个模式都会动拨号，同时跑会互相抢，所以只能开一个。',
                    '先关掉游戏模式', 'OK', 'Warning') | Out-Null
            }
            'already' { Add-Important '重拨模式已经在跑了（包含其它窗口或 CLI 启动的实例）。' }
        }
        Update-Status -Fresh | Out-Null
    }
    finally { Exit-UiBusy }
})

$btnRedialStop.Add_Click({
    if ($script:UiBusyDepth -gt 0) { return }
    Enter-UiBusy
    try {
        [void](Stop-Redial)
        Update-Status -Fresh | Out-Null
    }
    finally { Exit-UiBusy }
})

$btnGameToggle.Add_Click({
    if ($script:UiBusyDepth -gt 0) { return }
    Enter-UiBusy
    try {
        if (Test-ManagerRunning) {
            $r = Stop-GameMode
            if ($r -eq 'stopped') {
                Add-Important '游戏模式已关闭（优雅退出：电话簿开关会还原成拨号优先）。'
            }
            else {
                Add-Important '停止超时：管理器还在跑。可以再点一次，或检查 logs\network-path.log。'
            }
        }
        else {
            $r = Start-GameMode
            switch ($r) {
                'started' { Add-Important '游戏模式已开启（管理器已在后台运行）。' }
                'starting' { Add-Important '游戏模式已拉起，正在初始化（稍候刷新状态确认）。' }
                'failed' { Add-Important '游戏模式启动失败：后台进程已提前退出，请查看 logs\network-path.log。' }
                'redial-running' {
                    [System.Windows.Forms.MessageBox]::Show(
                        '重拨模式正在跑。两个模式都会动拨号，同时跑会互相抢，所以只能开一个。',
                        '先停掉重拨模式', 'OK', 'Warning') | Out-Null
                }
                'no-wifi' {
                    # 别咬定"热点没连" —— 可能是 Wi-Fi 网卡/路由有、只是这一次网关 ping 不通。
                    # 把当下的事实一起打出来，免得用户对着"请先连热点"发呆。
                    $d = $script:LastStatus
                    $detail = if ($d) {
                        ('Wi-Fi「{0}」状态 {1}、IP {2}；网关探测没通过（每 8 秒会自动重查）' -f $d.wifiName, $d.wifiStatus, $d.wifiIp)
                    }
                    else { '读不到 Wi-Fi 状态' }
                    Add-Important ('开不了游戏模式：判定 Wi-Fi（热点）当前不可用 —— {0}' -f $detail)
                    [System.Windows.Forms.MessageBox]::Show(
                        ('游戏模式需要 Wi-Fi（热点）可用。' + [Environment]::NewLine + [Environment]::NewLine +
                         '它靠"把拨号停放到 Wi-Fi 旁边、流量跑在 Wi-Fi 上、拨号只做后台候选"工作；' + [Environment]::NewLine +
                         '没有 Wi-Fi 时停放等于把流量丢进黑洞（拨号让出了默认路由，而 Wi-Fi 给不出路由）。' + [Environment]::NewLine + [Environment]::NewLine +
                         ('当前：' + $detail) + [Environment]::NewLine + [Environment]::NewLine +
                         '如果热点明明是连着的，点一下「重新检测」再看；还不行就看下面日志区/ logs\ui.log。'),
                        'Wi-Fi（热点）当前不可用', 'OK', 'Warning') | Out-Null
                }
            }
        }
        Update-Status -Fresh | Out-Null
    }
    finally { Exit-UiBusy }
})

$chkAutoStart.Add_CheckedChanged({
    if ($script:SuppressEvents -or $script:UiBusyDepth -gt 0) { return }
    Enter-UiBusy
    try {
        $want = if ($chkAutoStart.Checked) { 'On' } else { 'Off' }
        $r = Invoke-Hidden -Target @($script:AutoStartPath, '-ManagerAutostart', $want) -TimeoutSeconds 120
        $msg = @($r.Output -split "`r?`n" | Where-Object { $_ } | Select-Object -Last 1)
        Add-Important ('开机自启 -> {0}：{1}' -f $want, $(if ($msg.Count) { $msg[0].Trim() } else { '退出码 ' + $r.ExitCode }))
        Update-AutoStartSwitch
    }
    finally { Exit-UiBusy }
})

$btnRestore.Add_Click({
    if ($script:UiBusyDepth -gt 0) { return }
    Enter-UiBusy
    try {
        $res = Invoke-RestoreDialPriority
        $prefix = if ($res.Ok) { '恢复拨号优先：' } else { '恢复拨号优先失败：' }
        Add-Important ($prefix + $res.Message)
        Update-Status -Fresh | Out-Null
    }
    finally { Exit-UiBusy }
})

$btnBoth.Add_Click({
    if ($script:UiBusyDepth -gt 0) { return }
    Enter-UiBusy
    try {
        Add-LogLine '正在测双出口（每出口：2 个探针 + 出口源地址确认 + 5 秒网速）…… 约 15-20 秒'
        [System.Windows.Forms.Application]::DoEvents()
        $r = Invoke-Hidden -Target @($script:BothExitsPath, '-Once', '-Json') -TimeoutSeconds 240
        try {
            $j = $r.Output | ConvertFrom-Json
            $dSpeed = if ($null -ne $j.dial.mbps) { ('{0:N2} Mbps' -f $j.dial.mbps) } elseif ($j.dial.speedNote) { $j.dial.speedNote } else { '—' }
            $wSpeed = if ($null -ne $j.wifi.mbps) { ('{0:N2} Mbps' -f $j.wifi.mbps) } elseif ($j.wifi.speedNote) { $j.wifi.speedNote } else { '—' }
            Add-Important ('  拨号  {0}  {1}  通过 {2}/{3}  测速 {4}  源={5}' -f $j.dial.ip, $(if ($j.dial.ok) { '可用' } else { '不可用' }), $j.dial.passed, $j.dial.total, $dSpeed, $j.dial.egress)
            Add-Important ('  Wi-Fi {0}  {1}  通过 {2}/{3}  测速 {4}  源={5}' -f $j.wifi.ip, $(if ($j.wifi.ok) { '可用' } else { '不可用' }), $j.wifi.passed, $j.wifi.total, $wSpeed, $j.wifi.egress)
            Add-Important ('  => {0}' -f $j.verdict)
        }
        catch {
            $extra = if ($r.Error) { ('  错误：{0}' -f (($r.Error -replace "`r?`n", ' '))) } else { '' }
            Add-Important ('测一轮失败：拿不到 JSON（退出码 {0}）。{1}原始输出：{2}' -f $r.ExitCode, $extra, ($r.Output -replace "`r?`n", ' '))
        }
        # 子进程的 stderr 单独存在 $r.Error 里（不能并进 stdout，否则 JSON 解析会被警告污染）。
        # 里面典型的是"网络管理器正在运行"那条 WARN —— 按橙色显示。
        if ($r.Error) {
            foreach ($eLine in ($r.Error -split "`r?`n")) {
                if ($eLine.Trim()) { Add-Important ('  [警告] {0}' -f $eLine.Trim()) }
            }
        }
        Update-Status -Fresh | Out-Null
    }
    finally { Exit-UiBusy }
})

$btnDial.Add_Click({
    if ($script:UiBusyDepth -gt 0) { return }
    Enter-UiBusy
    try {
        $st = Get-StatusObject -Fresh
        if ($st) { $script:LastStatus = $st }
        elseif ($script:LastStatus) { $st = $script:LastStatus }
        if (-not $st -or -not $st.dialName) {
            Add-Important '拿不到拨号连接名，先点一下「重新检测」。'
            return
        }

        if (-not $st.dialConnected) {
            Add-LogLine ('拨号（{0}）现在是断开的，正在拨上…' -f $st.dialName)
            [System.Windows.Forms.Application]::DoEvents()
            $rd = Invoke-ProcessHidden -FilePath $script:RasdialExe -ArgumentList @($st.dialName) -TimeoutSeconds 45 -KeepStderr
            $after = Update-Status -Fresh
            if (-not $rd.Exited) {
                Add-Important '  结果：rasdial 拨号超时（45 秒）。'
            }
            elseif ($rd.ExitCode -ne 0) {
                Add-Important ('  结果：rasdial 拨号失败（退出码 {0}）。' -f $rd.ExitCode)
            }
            elseif ($after -and [string]$after.parkSwitch -eq '0') {
                Add-Important '  结果：拨号已连上，但电话簿开关 = 0（停放态），当前不是默认网关；如需拨号优先请点「恢复拨号优先」。'
            }
            elseif ($after -and $after.dialConnected) {
                Add-Important ('  结果：拨号已连上（{0}），当前为拨号优先（电话簿开关 = {1}）。' -f $after.dialIp, $after.parkSwitch)
            }
            else {
                Add-Important '  结果：rasdial 返回 0，但刷新后未检测到拨号连接，请点「重新检测」确认。'
            }
        }
        else {
            Add-LogLine ('正在断开拨号（{0}）…' -f $st.dialName)
            [System.Windows.Forms.Application]::DoEvents()
            $rd = Invoke-ProcessHidden -FilePath $script:RasdialExe -ArgumentList @($st.dialName, '/disconnect') -TimeoutSeconds 45 -KeepStderr
            $after = Update-Status -Fresh
            if (-not $rd.Exited) {
                Add-Important '  结果：rasdial 断开超时（45 秒）。'
            }
            elseif ($rd.ExitCode -ne 0) {
                Add-Important ('  结果：rasdial 断开失败（退出码 {0}）。' -f $rd.ExitCode)
            }
            else {
                $sw = if ($after) { [string]$after.parkSwitch } else { [string]$st.parkSwitch }
                if ($sw -eq '0') {
                    Add-Important '  结果：拨号已断开。电话簿开关仍为 0（停放态），下次拨上不会自动成为默认网关。'
                }
                else {
                    Add-Important ('  结果：拨号已断开。电话簿开关不变（{0}），下次拨上仍是拨号优先。' -f $sw)
                }
            }
        }
    }
    finally { Exit-UiBusy }
})

# ------------------------------------------- 图标 / 退出（关窗守卫）

# 图标：exe 里内嵌了 app.ico，启动时解到脚本旁边，这里拿它当窗口图标。
# 文件不在也不影响使用（退回系统默认图标）。
$iconPath = Join-Path $script:Root 'app.ico'
if (Test-Path -LiteralPath $iconPath) {
    try { $form.Icon = New-Object System.Drawing.Icon($iconPath) } catch { }
}

function Exit-App {
    # 「是」= 退出，并停掉正在跑的模式，且确保退出前电话簿恢复为拨号优先（IpPrioritizeRemote=1）。
    if ($script:UiBusyDepth -gt 0) { return }
    Enter-UiBusy
    try {
        $gameRunning = Test-ManagerRunning
        $ownRedialRunning = Test-OwnRedialRunning
        $preStatus = if (-not $gameRunning) { Get-StatusObject -Fresh } else { $script:LastStatus }
        if ($preStatus) { $script:LastStatus = $preStatus }
        $isParked = [bool]($preStatus -and [string]$preStatus.parkSwitch -eq '0')

        if ($gameRunning -or $ownRedialRunning -or $isParked) {
            $names = @()
            if ($gameRunning) { $names += '游戏模式' }
            if ($ownRedialRunning) { $names += '重拨模式' }
            $msg = if ($names.Count -gt 0) {
                '要退出吗？正在跑的 {0} 会一起停掉，并在退出前确保电话簿还原为拨号优先（IpPrioritizeRemote=1）。' -f ($names -join ' 和 ')
            }
            else {
                '当前检测到电话簿仍处于停放态（IpPrioritizeRemote=0）。退出时会自动恢复拨号优先（IpPrioritizeRemote=1），确定退出吗？'
            }
            $answer = [System.Windows.Forms.MessageBox]::Show($msg, '退出', 'YesNo', 'Question')
            if ($answer -ne 'Yes') { return }
        }

        if ($ownRedialRunning) {
            [void](Stop-Redial -Reason '退出时一起停掉')
        }

        if ($gameRunning) {
            while ($true) {
                $stopRes = Stop-GameMode
                if ($stopRes -eq 'stopped' -or $stopRes -eq 'not-running') {
                    Add-Important '退出前已停止游戏模式。'
                    break
                }
                # 超时时严禁静默关窗孤立后台管理器：提示重试或取消退出，保持窗口打开。
                Add-Important '退出中止：停止游戏模式超时，后台管理器仍在运行。'
                $retry = [System.Windows.Forms.MessageBox]::Show(
                    ('停止游戏模式超时（30 秒），后台管理器仍在运行。' + [Environment]::NewLine + [Environment]::NewLine +
                     '为避免孤立后台进程或让电话簿停留在停放态，本次已取消退出。' + [Environment]::NewLine +
                     '点击「重试」继续等待停止，或点击「取消」留在界面。'),
                    '停止游戏模式超时', 'RetryCancel', 'Warning')
                if ($retry -ne 'Retry') { return }
            }
        }

        # 无论游戏模式之前是否在跑，退出前都确认真实状态：只要仍停放在 0，就自动恢复拨号优先。
        $postStatus = if ($gameRunning -or $ownRedialRunning -or -not $preStatus) {
            Get-StatusObject -Fresh
        }
        else {
            $preStatus
        }
        if ($postStatus) { $script:LastStatus = $postStatus }
        $restoredOk = Restore-DialPriorityIfParked -Status $postStatus
        if (-not $restoredOk) {
            $forceExit = [System.Windows.Forms.MessageBox]::Show(
                ('退出前自动恢复拨号优先失败（电话簿可能仍处于 IpPrioritizeRemote=0）。' + [Environment]::NewLine +
                 '仍要强制退出吗？选「否」将留在界面，可查看日志或稍后重试。'),
                '恢复拨号优先失败', 'YesNo', 'Warning')
            if ($forceExit -ne 'Yes') { return }
        }

        Remove-RedialStdinFile
        $script:ReallyExiting = $true
        try { Add-LogLine '正在退出。' } catch { }
        try { $timer.Stop() } catch { }
        $form.Close()
    }
    finally {
        Exit-UiBusy
    }
}

# 真正退出的开关：Exit-App 或 FormClosing 收尾通过后置它放行。
$script:ReallyExiting = $false

$btnExit.Add_Click({ Exit-App })

function Update-CloseButton {
    param([bool]$AllowClose)
    if (-not $form.IsHandleCreated) { return }
    try { [Win32.Frame]::SetCloseEnabled($form.Handle, $AllowClose) } catch { }
}

$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = 1000
$timer.Add_Tick({
    if ($script:UiBusyDepth -gt 0) { return }
    Update-Status | Out-Null
    Update-Redial
})
$timer.Start()

$form.Add_Shown({
    try {
        $s = Update-Status -Fresh
        Update-AutoStartSwitch
        Add-LogLine '界面已就绪。'
        if ($script:AppIdResult -ne 0) {
            Add-LogLine ('[提示] 设置任务栏 AppUserModelID 返回 0x{0:X8}（不影响功能）。' -f $script:AppIdResult)
        }
        if ($s -and -not $s.wifiAlive) {
            Add-Important '提示：Wi-Fi（热点）当前不可用 —— 游戏模式暂时开不了，重拨模式和其它按钮照常可用。'
        }
    }
    catch { Write-UiError -Where 'Add_Shown' -Err $_ }
})

$form.Add_FormClosing({
    param($sender, $e)
    # 「退出」按钮或本回调收尾通过后走的是 ReallyExiting：这里放行。
    if ($script:ReallyExiting) {
        $timer.Stop()
        return
    }
    if ($script:UiBusyDepth -gt 0) {
        $e.Cancel = $true
        return
    }
    # 有任一模式在跑：不给关。托盘已经去掉了，关掉就没人知道模式还活着。
    # 标题栏那个 X 没法只把它变灰（非客户区是系统画的），所以：
    #   1) 这里直接拦下关闭并弹提示（真正保证行为的一层）；
    #   2) Update-CloseButton 把系统菜单里的「关闭」置灰（Alt+Space→关闭 同样点不动）。
    $gameRunning = Test-ManagerRunning
    $ownRedialRunning = Test-OwnRedialRunning
    if ($gameRunning -or $ownRedialRunning) {
        $e.Cancel = $true
        $names = @()
        if ($gameRunning) { $names += '游戏模式' }
        if ($ownRedialRunning) { $names += '重拨模式' }
        [System.Windows.Forms.MessageBox]::Show(
            ('还有 {0} 在跑，窗口关不掉。先关掉它，或者点最下面的「退出」（会问你要不要一起停掉）。' -f ($names -join ' 和 ')),
            '先别关', 'OK', 'Information') | Out-Null
        return
    }
    # 没有活动模式：关闭前同样检查 parkSwitch，若仍停在 0 则自动恢复拨号优先！
    Enter-UiBusy
    try {
        $st = Get-StatusObject -Fresh
        if ($st) { $script:LastStatus = $st }
        if ($st -and [string]$st.parkSwitch -eq '0') {
            $restoredOk = Restore-DialPriorityIfParked -Status $st
            if (-not $restoredOk) {
                $forceClose = [System.Windows.Forms.MessageBox]::Show(
                    ('关闭前自动恢复拨号优先失败（电话簿可能仍处于 IpPrioritizeRemote=0）。' + [Environment]::NewLine +
                     '仍要关闭窗口吗？选「否」将留在界面，可查看日志或稍后重试。'),
                    '恢复拨号优先失败', 'YesNo', 'Warning')
                if ($forceClose -ne 'Yes') {
                    $e.Cancel = $true
                    return
                }
            }
        }
        Remove-RedialStdinFile
        $script:ReallyExiting = $true
        $timer.Stop()
    }
    finally {
        Exit-UiBusy
    }
})

try {
    [void]$form.ShowDialog()
}
finally {
    try { $timer.Stop(); $timer.Dispose() } catch { }
    Remove-RedialStdinFile
    if ($script:GuiMutex) {
        if ($script:GuiMutexOwned) { try { $script:GuiMutex.ReleaseMutex() } catch { } }
        try { $script:GuiMutex.Dispose() } catch { }
    }
}
