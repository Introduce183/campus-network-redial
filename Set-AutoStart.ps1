# 校园网拨号 - 开机自启设置
#
# 两个自启条目互斥（都会抢 rasdial），开启其中一个时会自动关闭另一个：
#   - 自动重拨脚本：HKCU Run 键（普通权限）
#   - 网络管理器：计划任务 + 最高权限（无黑窗运行）
#     管理器要改电话簿里的 IpPrioritizeRemote、要加删默认路由和 /32 引导路由，
#     这些都需要管理员权限。Run 键没法让进程提权，用 Run 键启会每次登录弹一次 UAC，
#     所以只能用"以最高权限运行"的计划任务。
#
# 三种用法：
#   1) 无参数                    → 交互菜单（原来的行为）
#   2) -StatusJson               → 打印两个条目的开关状态（JSON，给 GUI 读）
#   3) -ManagerAutostart On|Off  → 非交互地开关"网络管理器"这一项（GUI 用）
[CmdletBinding()]
param(
    [ValidateSet('', 'On', 'Off')] [string]$ManagerAutostart = '',
    [switch]$StatusJson,
    [string]$TargetUser = ''
)

$ErrorActionPreference = 'Stop'

$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$taskName = 'CampusNetworkManager'
$redialPath = Join-Path $PSScriptRoot 'Redial-UntilCampusReady.ps1'
$managerPath = Join-Path $PSScriptRoot 'Switch-NetworkPath.ps1'

# 开机自启给管理器带的参数（-WindowStyle Hidden 避免登录时弹出黑窗）。
# 注意这里【不带】-KeepParkedOnExit：管理器退出时会把电话簿里的停放开关还原成
# IpPrioritizeRemote=1 并重连，也就是让拨号重新当默认网关（拨号优先级最高）。
# 想让退出后一直待在 Wi-Fi 上，才需要加 -KeepParkedOnExit。
$managerTaskArgs = '-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "{0}"'

# 必须在脚本作用域取好两样：
#   - $script:SelfPath：函数内部的 $MyInvocation.MyCommand 是那个函数本身而不是脚本文件，
#     取 .Path 在 StrictMode 下会直接抛 "在此对象上找不到属性 Path"。
#   - $script:SubmitArgs：函数里的 $PSBoundParameters 指的是本函数的参数（空集），
#     不在脚本作用域先取好，提权重启时参数会被丢掉（-ManagerAutostart 就白传了）。
$script:SelfPath = $PSCommandPath
$script:SubmitArgs = @{}
foreach ($k in $PSBoundParameters.Keys) {
    $script:SubmitArgs[$k] = $PSBoundParameters[$k]
}

$script:EffectiveUser = if (-not [string]::IsNullOrWhiteSpace($TargetUser)) {
    $TargetUser
}
else {
    "$env:USERDOMAIN\$env:USERNAME"
}

function Format-ProcessArg {
    param([string]$Arg)
    if ($null -eq $Arg -or $Arg -eq '') { return '""' }
    if ($Arg -notmatch '[\s"]') { return $Arg }
    $escaped = [regex]::Replace($Arg, '(\\*)"', '$1$1\"')
    $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
    return '"' + $escaped + '"'
}

function Test-Elevated {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    return ([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Restart-Elevated {
    Write-Host ''
    Write-Host '注册"最高权限计划任务"需要管理员权限，正在请求提权...' -ForegroundColor Yellow
    if (-not $script:SelfPath) {
        Write-Host '拿不到脚本自身路径，请用管理员身份手动运行本脚本。' -ForegroundColor Red
        return 1
    }
    # 把这次收到的参数一起传给提权后的实例，否则 -ManagerAutostart / -StatusJson 会被丢掉。
    # 同时记录提权前的当前用户，避免独立管理员 UAC 提权时把登录触发器注册到管理员名下。
    $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $script:SelfPath)
    foreach ($key in $script:SubmitArgs.Keys) {
        $value = $script:SubmitArgs[$key]
        if ($value -is [System.Management.Automation.SwitchParameter] -or $value -is [switch]) {
            if ($value.IsPresent) { $arguments += "-$key" }
        }
        elseif ("$value" -ne '') {
            $arguments += @("-$key", "$value")
        }
    }
    if (-not $script:SubmitArgs.ContainsKey('TargetUser')) {
        $arguments += @('-TargetUser', $script:EffectiveUser)
    }

    $argString = ($arguments | ForEach-Object { Format-ProcessArg $_ }) -join ' '
    try {
        $proc = Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList $argString -Wait -PassThru
        if ($proc) { return [int]$proc.ExitCode }
        return 0
    }
    catch [System.ComponentModel.Win32Exception] {
        if ($_.Exception.NativeErrorCode -eq 1223) {
            Write-Host '已取消 UAC 提权请求，未做任何改动。' -ForegroundColor Yellow
        }
        else {
            Write-Host ('请求提权失败：{0}' -f $_.Exception.Message) -ForegroundColor Red
        }
        return 1
    }
    catch {
        Write-Host ('请求提权失败：{0}' -f $_.Exception.Message) -ForegroundColor Red
        return 1
    }
}

function Test-RedialEnabled {
    return $null -ne (Get-ItemProperty -Path $runKey -Name 'CampusNetworkRedial' -ErrorAction SilentlyContinue)
}

function Test-ManagerTaskExists {
    return $null -ne (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue)
}

function Test-ManagerEnabled {
    $task = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
    if (-not $task) { return $false }
    if ($task.State -eq 'Disabled') { return $false }

    $expectedFull = [System.IO.Path]::GetFullPath($managerPath)
    foreach ($act in @($task.Actions)) {
        $argText = [string]$act.Arguments
        if ([string]::IsNullOrWhiteSpace($argText)) { continue }
        if ($argText -match '-File\s+"([^"]+)"' -or $argText -match '-File\s+(\S+)') {
            try {
                $actualFull = [System.IO.Path]::GetFullPath($Matches[1])
                if ($actualFull.Equals($expectedFull, [System.StringComparison]::OrdinalIgnoreCase)) {
                    return $true
                }
            }
            catch { }
        }
    }
    return $false
}

function Set-RedialEnabled {
    param([bool]$Enabled)
    if ($Enabled) {
        if (-not (Test-Path -LiteralPath $redialPath)) { throw "找不到脚本：$redialPath" }
        if (Test-ManagerTaskExists) {
            Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
            Write-Host '检测到网络管理器计划任务已存在，为避免与自动重拨脚本争抢 rasdial，已自动关闭它。' -ForegroundColor Yellow
        }
        $command = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$redialPath`""
        Set-ItemProperty -Path $runKey -Name 'CampusNetworkRedial' -Value $command
    }
    else {
        Remove-ItemProperty -Path $runKey -Name 'CampusNetworkRedial' -ErrorAction SilentlyContinue
    }
}

function Set-ManagerEnabled {
    param([bool]$Enabled)
    if ($Enabled) {
        if (-not (Test-Path -LiteralPath $managerPath)) { throw "找不到脚本：$managerPath" }
        if (Test-RedialEnabled) {
            Remove-ItemProperty -Path $runKey -Name 'CampusNetworkRedial' -ErrorAction SilentlyContinue
            Write-Host '检测到自动重拨脚本（HKCU Run）已开启，为避免与网络管理器争抢 rasdial，已自动关闭它。' -ForegroundColor Yellow
        }
        $action = New-ScheduledTaskAction -Execute 'powershell.exe' `
            -Argument ($managerTaskArgs -f $managerPath)
        $trigger = New-ScheduledTaskTrigger -AtLogOn -User $script:EffectiveUser
        # 延迟 20 秒启动，给系统登录后的 Wi-Fi 自动关联留出时间。
        $trigger.Delay = 'PT20S'
        $principal = New-ScheduledTaskPrincipal -UserId $script:EffectiveUser -LogonType Interactive -RunLevel Highest
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
            -StartWhenAvailable -ExecutionTimeLimit ([TimeSpan]::Zero) `
            -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
        Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger `
            -Principal $principal -Settings $settings -Force `
            -Description '校园网网络管理器：Wi-Fi 保底 + 拨号主用自动切换。需要管理员权限改电话簿与路由。' | Out-Null
    }
    else {
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    }
}

# 早期版本把管理器放在 Run 键里（无法提权、会弹 UAC），这里顺手清理掉。
function Remove-LegacyManagerRunKey {
    if (Get-ItemProperty -Path $runKey -Name 'CampusNetworkManager' -ErrorAction SilentlyContinue) {
        Remove-ItemProperty -Path $runKey -Name 'CampusNetworkManager' -ErrorAction SilentlyContinue
        return $true
    }
    return $false
}

# -StatusJson 是只读的（读 Run 键和计划任务都不需要管理员权限），所以放在提权检查之前 ——
# 免得只想问一句状态就弹一次 UAC。
if ($StatusJson) {
    [pscustomobject]@{
        redial      = (Test-RedialEnabled)
        manager     = (Test-ManagerEnabled)
        taskName    = $taskName
        runKeyValue = 'CampusNetworkRedial'
    } | ConvertTo-Json -Depth 3
    exit 0
}

if (-not (Test-Elevated)) {
    $elevCode = Restart-Elevated
    exit $elevCode
}

$migrated = Remove-LegacyManagerRunKey

# ---- 非交互模式（GUI 调用）：开关"网络管理器"自启 --------------------------------
if ($ManagerAutostart -ne '') {
    $want = ($ManagerAutostart -eq 'On')
    if ($want) {
        if ((Test-ManagerEnabled) -and (-not (Test-RedialEnabled))) {
            Write-Host '网络管理器自启已经是 On 状态，无需改动。'
            exit 0
        }
        Set-ManagerEnabled -Enabled $true
        $now = Test-ManagerEnabled
        if ($now) {
            Write-Host '网络管理器自启已开启。'
            exit 0
        }
        Write-Host ("设置失败：期望 True，实际 {0}。" -f $now) -ForegroundColor Red
        exit 1
    }
    else {
        if (-not (Test-ManagerTaskExists)) {
            Write-Host '网络管理器自启已经是 Off 状态，无需改动。'
            exit 0
        }
        Set-ManagerEnabled -Enabled $false
        $stillThere = Test-ManagerTaskExists
        if (-not $stillThere) {
            Write-Host '网络管理器自启已关闭。'
            exit 0
        }
        Write-Host '设置失败：计划任务未能移除。' -ForegroundColor Red
        exit 1
    }
}

while ($true) {
    if ($migrated) {
        Clear-Host
        Write-Host '已清理旧版遗留：Run 键里的 CampusNetworkManager。'
        Write-Host '管理器改用计划任务运行，否则每次登录都要点一次 UAC。'
        $migrated = $false
        Start-Sleep -Seconds 2
    }

    Clear-Host
    Write-Host '================================================'
    Write-Host '    校园网拨号 - 开机自启设置'
    Write-Host '================================================'
    Write-Host ''
    Write-Host '    当前状态：'
    Write-Host ("      [{0}] 自动重拨脚本（HKCU Run）" -f $(if (Test-RedialEnabled) { '已开启' } else { '未开启' }))
    Write-Host ("      [{0}] 网络管理器（最高权限计划任务）" -f $(if (Test-ManagerEnabled) { '已开启' } else { '未开启' }))
    Write-Host ''
    Write-Host '    提示：两个条目互斥（避免争抢 rasdial），开启其一会自动关闭另一个。'
    Write-Host ''
    Write-Host '    [1] 开启 / 关闭  自动重拨脚本'
    Write-Host '    [2] 开启 / 关闭  网络管理器'
    Write-Host '    [3] 退出'
    Write-Host ''
    $choice = Read-Host '请输入选项 (1/2/3)'

    if ($choice -eq '3') { break }
    if ($choice -ne '1' -and $choice -ne '2') { continue }

    $isRedial = ($choice -eq '1')
    $wasEnabled = if ($isRedial) { Test-RedialEnabled } else { Test-ManagerEnabled }
    $label = if ($isRedial) { '自动重拨脚本' } else { '网络管理器' }

    try {
        if ($isRedial) { Set-RedialEnabled -Enabled (-not $wasEnabled) }
        else { Set-ManagerEnabled -Enabled (-not $wasEnabled) }
        Write-Host ''
        if ($wasEnabled) {
            Write-Host ("    [成功] 已关闭：{0}" -f $label) -ForegroundColor Green
        }
        else {
            Write-Host ("    [成功] 已开启：{0}" -f $label) -ForegroundColor Green
        }
    }
    catch {
        Write-Host ''
        Write-Host ("    [失败] {0}" -f $_.Exception.Message) -ForegroundColor Red
    }

    Write-Host ''
    Read-Host '按回车返回菜单'
}
