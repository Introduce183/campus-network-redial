<#
.SYNOPSIS
构建单文件 CampusNetwork.exe（默认：.NET 8 + lepoco/wpfui 4.3 Windows 11 Fluent Design 2 现代异步界面；可选 -LegacyWinForms 回退旧版）。

.DESCRIPTION
默认调用 .NET 8 SDK（dotnet publish）编译 ui\CampusNetwork.csproj：
  - 使用 lepoco/wpfui 4.3.0（Windows 11 Fluent Design 2，原生 Acrylic / Mica / Tabbed 材质与浅/暗主题）；
  - 进程内原生异步状态检测（<30ms），所有脚本操作后台异步执行，UI 永不卡死；
  - 将全部 6 个 .ps1 脚本与 app.ico 以 scripts.* 内嵌进同一个单文件 CampusNetwork.exe。

如在无 .NET 8 SDK 的机器上，可传 -LegacyWinForms 使用系统自带 .NET 4.8 csc.exe 编译 host.cs。

.PARAMETER OutPath
输出路径。默认是仓库根目录下的 CampusNetwork.exe。

.PARAMETER LegacyWinForms
使用旧版 host.cs + csc.exe（.NET 4.8）打包 WinForms 界面。

.PARAMETER SkipVerify
跳过编译后自检。
#>

[CmdletBinding()]
param(
    [string]$OutPath,
    [switch]$LegacyWinForms,
    [switch]$SkipVerify
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
if (-not $OutPath) { $OutPath = Join-Path $root 'CampusNetwork.exe' }

$scripts = @(
    'CampusNetworkUI.ps1'
    'Switch-NetworkPath.ps1'
    'Test-CampusExit.ps1'
    'Test-BothExits.ps1'
    'Set-AutoStart.ps1'
    'Redial-UntilCampusReady.ps1'
)

$assets = @($scripts)
$iconPath = Join-Path $root 'app.ico'
if (Test-Path -LiteralPath $iconPath) { $assets += 'app.ico' }
$manifest = Join-Path $root 'app.manifest'

function Find-DotNet {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $fallback = 'C:\Program Files\dotnet\dotnet.exe'
    if (Test-Path -LiteralPath $fallback) { return $fallback }
    return $null
}

function Find-Csc {
    $candidates = @(
        (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe')
        (Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe')
    )
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath $c) { return $c }
    }
    throw '找不到 csc.exe（Windows 自带的 .NET Framework 4.x 编译器）。'
}

Write-Output '=== 前置检查 ==='
$missing = @()
foreach ($s in $assets) {
    if (-not (Test-Path -LiteralPath (Join-Path $root $s))) { $missing += $s }
}
if (-not (Test-Path -LiteralPath $manifest)) { $missing += 'app.manifest' }
if ($missing.Count) {
    throw ("缺少源文件，无法编译：{0}" -f ($missing -join ', '))
}

foreach ($s in $assets) {
    $f = Get-Item -LiteralPath (Join-Path $root $s)
    Write-Output ('  {0,-30} {1,8} 字节' -f $s, $f.Length)
}

$tmpOut = $OutPath + '.new'
if (Test-Path -LiteralPath $tmpOut) {
    Remove-Item -LiteralPath $tmpOut -Force -ErrorAction Stop
}

$wpfProj = Join-Path $root 'ui\CampusNetwork.csproj'
$useWpf = (-not $LegacyWinForms) -and (Test-Path -LiteralPath $wpfProj)

try {
    if ($useWpf) {
        $dotnet = Find-DotNet
        if (-not $dotnet) {
            throw '找不到 dotnet SDK。请安装 .NET 8 SDK，或加 -LegacyWinForms 使用旧版 csc.exe 编译。'
        }
        $sdks = & $dotnet --list-sdks 2>$null
        if (-not $sdks) {
            throw '已安装 dotnet 运行时但未找到 SDK。请安装 .NET 8 SDK，或加 -LegacyWinForms。'
        }
        Write-Output ("dotnet: {0}" -f $dotnet)
        Write-Output ("        SDK: {0}" -f (($sdks | Select-Object -First 1)))

        Write-Output ''
        Write-Output '=== 编译（.NET 8 + lepoco/wpfui 4.3 原生单文件发布） ==='

        $pubDir = Join-Path $root 'ui\bin\Release\net8.0-windows7.0\win-x64\publish'
        & $dotnet publish $wpfProj -c Release -r win-x64 --nologo -p:PublishSingleFile=true -p:SelfContained=false -p:IncludeNativeLibrariesForSelfExtract=true
        if ($LASTEXITCODE -ne 0) { throw ("dotnet publish 失败，退出码 {0}" -f $LASTEXITCODE) }

        $pubExe = Join-Path $pubDir 'CampusNetwork.exe'
        if (-not (Test-Path -LiteralPath $pubExe)) { throw ("未找到发布产物：{0}" -f $pubExe) }
        Copy-Item -LiteralPath $pubExe -Destination $tmpOut -Force

        if (-not $SkipVerify) {
            Write-Output ''
            Write-Output '=== 自检 ==='
            $managedDll = Join-Path $root 'ui\bin\Release\net8.0-windows7.0\win-x64\CampusNetwork.dll'
            if (-not (Test-Path -LiteralPath $managedDll)) { throw ("未找到受管程序集：{0}" -f $managedDll) }

            $dllBytes = [IO.File]::ReadAllBytes($managedDll)
            $exeBytes = [IO.File]::ReadAllBytes($tmpOut)
            $ascii = [Text.Encoding]::ASCII.GetString($exeBytes)
            if ($ascii -notmatch 'requireAdministrator') {
                throw 'exe 里没找到 requireAdministrator 清单。'
            }
            if ($ascii -notmatch 'PerMonitorV2') {
                throw 'exe 里没找到 PerMonitorV2 高分屏清单。'
            }
            Write-Output '  管理员清单 requireAdministrator ✓'
            Write-Output '  高分屏清单 PerMonitorV2 ✓'

            $dllText = [Text.Encoding]::ASCII.GetString($dllBytes)
            $missingRes = @()
            foreach ($a in $assets) {
                if (-not $dllText.Contains('scripts.' + $a)) { $missingRes += ('scripts.' + $a) }
            }
            foreach ($wd in @('WinDivert.dll', 'WinDivert64.sys')) {
                if (-not $dllText.Contains('windivert.' + $wd)) { $missingRes += ('windivert.' + $wd) }
            }
            if ($missingRes.Count) {
                throw ('内嵌资源缺失：{0}' -f ($missingRes -join ', '))
            }
            Write-Output ('  内嵌资源 {0}/{1} + WinDivert 2/2 ✓' -f $assets.Count, $assets.Count)
        }
    }
    else {
        $csc = Find-Csc
        Write-Output ("csc   : {0}" -f $csc)
        Write-Output ("        {0}" -f (Get-Item -LiteralPath $csc).VersionInfo.FileVersion)
        if (-not (Test-Path -LiteralPath (Join-Path $root 'host.cs'))) {
            throw '缺少 host.cs，无法使用 -LegacyWinForms 编译。'
        }

        Write-Output ''
        Write-Output '=== 编译（旧版 .NET 4.8 host.cs） ==='
        $cscArgs = @(
            '/nologo'
            '/target:winexe'
            '/optimize+'
            '/platform:anycpu'
            '/codepage:65001'
            ('/win32manifest:' + $manifest)
            ('/out:' + $tmpOut)
        )
        if (Test-Path -LiteralPath $iconPath) { $cscArgs += ('/win32icon:' + $iconPath) }
        foreach ($s in $assets) {
            $cscArgs += ('/resource:{0},scripts.{1}' -f (Join-Path $root $s), $s)
        }
        $cscArgs += (Join-Path $root 'host.cs')

        & $csc @cscArgs
        if ($LASTEXITCODE -ne 0) { throw ("编译失败，csc 退出码 {0}" -f $LASTEXITCODE) }

        if (-not $SkipVerify) {
            Write-Output ''
            Write-Output '=== 自检 ==='
            $bytes = [IO.File]::ReadAllBytes($tmpOut)
            $expected = @($assets | ForEach-Object { 'scripts.' + $_ })
            $asm = $null
            try { $asm = [System.Reflection.Assembly]::ReflectionOnlyLoad($bytes) }
            catch [System.IO.FileLoadException] { $asm = [System.Reflection.Assembly]::Load($bytes) }
            $actual = @($asm.GetManifestResourceNames())
            $missingRes = @($expected | Where-Object { $actual -notcontains $_ })
            if ($missingRes.Count) { throw ('内嵌资源缺失：{0}' -f ($missingRes -join ', ')) }
            Write-Output ('  内嵌资源 {0}/{1} ✓' -f $actual.Count, $expected.Count)
            $ascii = [Text.Encoding]::ASCII.GetString($bytes)
            if ($ascii -notmatch 'requireAdministrator') { throw 'exe 里没找到 requireAdministrator 清单。' }
            Write-Output '  管理员清单 requireAdministrator ✓'
        }
    }

    try {
        Move-Item -LiteralPath $tmpOut -Destination $OutPath -Force -ErrorAction Stop
    }
    catch {
        # If CampusNetwork.exe is currently running (elevated), use Windows NTFS atomic rename hot-swap
        $oldOut = $OutPath + '.old'
        if (Test-Path -LiteralPath $oldOut) {
            Remove-Item -LiteralPath $oldOut -Force -ErrorAction SilentlyContinue
        }
        try {
            Move-Item -LiteralPath $OutPath -Destination $oldOut -Force -ErrorAction Stop
            Move-Item -LiteralPath $tmpOut -Destination $OutPath -Force -ErrorAction Stop
            Write-Output '  检测到旧版窗口仍在运行，已自动通过 NTFS 热替换写入新版（旧文件暂存为 .old）。'
        }
        catch {
            throw ("替换 {0} 失败：{1}" -f $OutPath, $_.Exception.Message)
        }
    }
}
finally {
    if (Test-Path -LiteralPath $tmpOut) {
        Remove-Item -LiteralPath $tmpOut -Force -ErrorAction SilentlyContinue
    }
}

$exe = Get-Item -LiteralPath $OutPath
Write-Output ''
Write-Output ("=== 产物 ===`n{0}`n{1} 字节 ({2:N1} KB)" -f $exe.FullName, $exe.Length, ($exe.Length / 1KB))
Write-Output ''
Write-Output '好了。双击这个 exe 即可（只弹一次 UAC，WPF-UI + 液态玻璃现代异步界面）。'
Write-Output '脚本会解到 %LOCALAPPDATA%\CampusNetworkRedial\scripts，日志在它的 logs\ 下。'
Write-Output '想手动看/改脚本副本：CampusNetwork.exe -ExtractScripts <目录>'
