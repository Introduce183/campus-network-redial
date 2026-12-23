<#
.SYNOPSIS
Redials a Windows dial-up connection until the current exit is a good exit.

.DESCRIPTION
Each dial-up session is assigned a different egress. Good exits are unthrottled;
bad exits throttle a canary service's API hosts. The throttle can take a few
seconds to apply after a fresh dial, so this waits before judging and confirms
the probe three times (with a longer wait before the third check) before
trusting the exit.

The dial-up connection must already exist in Windows and have its credentials
saved. If -DialName is omitted, the connection name is detected automatically
(falls back to "宽带连接").

Use -HighBandwidthMode to keep redialling until the Xidian LibreSpeed download
test exceeds 150 Mbps.
#>

[CmdletBinding()]
param(
    [string]$DialName,
    [switch]$TestOnly,
    [switch]$HighBandwidthMode,
    [ValidateRange(1, 60)] [int]$TimeoutSeconds = 4,
    [ValidateRange(1, 10)] [int]$ProbeCount = 3,
    [ValidateRange(0, 300)] [int]$SettleSeconds = 3,
    [ValidateRange(0, 300)] [int]$ConfirmIntervalSeconds = 12,
    [ValidateRange(0, 600)] [int]$ThirdIntervalSeconds = 30,
    [ValidateRange(1, 600)] [int]$PauseSeconds = 2,
    [ValidateRange(0, 10000)] [int]$MaxAttempts = 0
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[System.Net.ServicePointManager]::SecurityProtocol = [System.Net.ServicePointManager]::SecurityProtocol -bor [System.Net.SecurityProtocolType]::Tls12

$TargetMbps = 150

function Get-CurlPath {
    $sysCurl = Join-Path $env:SystemRoot 'System32\curl.exe'
    if (Test-Path -LiteralPath $sysCurl) { return $sysCurl }
    $cmd = Get-Command 'curl.exe' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd) { return $cmd.Source }
    return $null
}

function Initialize-RedialNetHelper {
    if (-not ('RedialNetHelper' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Net;
using System.Net.Sockets;
public static class RedialNetHelper {
    private static IPEndPoint BindIPv4(ServicePoint sp, IPEndPoint remoteEndPoint, int retryCount) {
        if (remoteEndPoint.AddressFamily != AddressFamily.InterNetwork) {
            throw new SocketException((int)SocketError.AddressFamilyNotSupported);
        }
        return new IPEndPoint(IPAddress.Any, 0);
    }
    public static void PinUri(Uri uri) {
        ServicePoint sp = ServicePointManager.FindServicePoint(uri);
        sp.BindIPEndPointDelegate = BindIPv4;
    }
    public static Action CreateDisposeAction(IDisposable a, IDisposable b) {
        return delegate {
            try { if (a != null) a.Dispose(); } catch { }
            try { if (b != null) b.Dispose(); } catch { }
        };
    }
}
'@
    }
}

function Invoke-NativeCapture {
    param(
        [string]$FilePath,
        [string[]]$ArgumentList
    )
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & $FilePath @ArgumentList 2>&1 | Out-String
        $code = $LASTEXITCODE
        return [pscustomobject]@{ ExitCode = $code; Output = $output }
    }
    finally {
        $ErrorActionPreference = $prev
    }
}

function Test-CampusExit {
    foreach ($round in 1..3) {
        $prev = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'Test-CampusExit.ps1') -TimeoutSeconds $TimeoutSeconds -Count $ProbeCount | Out-Host
            $probeExit = $LASTEXITCODE
        }
        finally {
            $ErrorActionPreference = $prev
        }
        if ($probeExit -ne 0) { return $false }
        if ($round -eq 1) { Start-Sleep -Seconds $ConfirmIntervalSeconds }
        elseif ($round -eq 2) { Start-Sleep -Seconds $ThirdIntervalSeconds }
    }
    return $true
}

function Get-DialupName {
    $names = @()
    foreach ($p in @((Join-Path $env:ProgramData 'Microsoft\Network\Connections\Pbk\rasphone.pbk'), (Join-Path $env:APPDATA 'Microsoft\Network\Connections\Pbk\rasphone.pbk'))) {
        if (Test-Path -LiteralPath $p) {
            $names += @(Select-String -LiteralPath $p -Pattern '^\s*\[(.+?)\]\s*$' | ForEach-Object { $_.Matches[0].Groups[1].Value })
        }
    }
    return @($names | Select-Object -Unique)
}

function Get-ActiveRasdialLines {
    $r = Invoke-NativeCapture -FilePath 'rasdial.exe' -ArgumentList @()
    return @($r.Output -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' })
}

function Resolve-DialName {
    param([string]$DialName)
    if (-not [string]::IsNullOrWhiteSpace($DialName)) { return $DialName }
    $names = @(Get-DialupName)
    if ($names.Count -eq 1) { return $names[0] }
    if ($names.Count -gt 1) {
        $activeLines = @(Get-ActiveRasdialLines)
        foreach ($n in $names) {
            if ($activeLines -contains $n) { return $n }
        }
        throw "Multiple dial-up connections found ($($names -join ', ')). Specify one with -DialName."
    }
    return '宽带连接'
}

function Disconnect-Dialup {
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & rasdial.exe $DialName /disconnect 2>$null | Out-Host
    }
    finally {
        $ErrorActionPreference = $prev
    }
}

function Connect-Dialup {
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & rasdial.exe $DialName | Out-Host
        return ($LASTEXITCODE -eq 0)
    }
    finally {
        $ErrorActionPreference = $prev
    }
}

function Measure-XidianBandwidth {
    param(
        [string]$Uri = 'https://test.xidian.edu.cn/backend/garbage.php',
        [double]$WindowSeconds = 5.0,
        [switch]$ForceDotNet
    )

    $curlPath = if ($ForceDotNet) { $null } else { Get-CurlPath }
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $bytes = [int64]0
    $note = ''

    if ($curlPath) {
        try {
            while ($true) {
                $rem = $WindowSeconds - $sw.Elapsed.TotalSeconds
                if ($rem -le 0.15) { break }
                $remStr = $rem.ToString('0.00', [System.Globalization.CultureInfo]::InvariantCulture)
                $sep = if ($Uri.Contains('?')) { '&' } else { '?' }
                $requestUri = "$Uri${sep}r=$([Guid]::NewGuid().ToString('N'))&ckSize=100"

                $psi = New-Object System.Diagnostics.ProcessStartInfo
                $psi.FileName = $curlPath
                $psi.Arguments = "-4 --noproxy * --connect-timeout $remStr --max-time $remStr -sS -o NUL -w `"%{size_download}|%{http_code}`" `"$requestUri`""
                $psi.UseShellExecute = $false
                $psi.CreateNoWindow = $true
                $psi.RedirectStandardOutput = $true
                $psi.RedirectStandardError = $true
                $psi.StandardOutputEncoding = [System.Text.Encoding]::Default
                $psi.StandardErrorEncoding = [System.Text.Encoding]::Default

                $proc = $null
                try {
                    $proc = [System.Diagnostics.Process]::Start($psi)
                    $outTask = $proc.StandardOutput.ReadToEndAsync()
                    $errTask = $proc.StandardError.ReadToEndAsync()
                    $waitMs = [int]([Math]::Ceiling($rem * 1000.0)) + 2000
                    $exited = $proc.WaitForExit($waitMs)
                    if (-not $exited) {
                        try { $proc.Kill() } catch { }
                        try { [void]$proc.WaitForExit(1000) } catch { }
                    }

                    $outText = ''
                    $errText = ''
                    try { if ($outTask.Wait(1000)) { $outText = $outTask.Result.Trim() } } catch { }
                    try { if ($errTask.Wait(1000)) { $errText = $errTask.Result.Trim() } } catch { }

                    $parts = $outText -split '\|'
                    $dlBytes = [int64]0
                    $httpCode = 0
                    if ($parts.Count -ge 2) {
                        [void][int64]::TryParse($parts[0], [ref]$dlBytes)
                        [void][int]::TryParse($parts[1], [ref]$httpCode)
                    }

                    if ($httpCode -ge 200 -and $httpCode -lt 300) {
                        $bytes += $dlBytes
                        if (-not $exited -or $proc.ExitCode -eq 28) { break }
                        if ($proc.ExitCode -ne 0) {
                            if ($bytes -le 0 -and $errText) { $note = $errText }
                            break
                        }
                    }
                    else {
                        if ($httpCode -gt 0) { $note = "HTTP $httpCode" }
                        elseif ($errText) { $note = $errText }
                        elseif (-not $exited) { $note = '测速超时' }
                        else { $note = "curl exit $($proc.ExitCode)" }
                        break
                    }
                }
                finally {
                    if ($proc) { $proc.Dispose() }
                }
            }
            if (-not $note) { $note = "读取 $bytes 字节" }
        }
        catch {
            $note = $_.Exception.Message
        }
        finally {
            $sw.Stop()
        }
    }
    else {
        Add-Type -AssemblyName System.Net.Http
        Initialize-RedialNetHelper
        [RedialNetHelper]::PinUri([Uri]$Uri)

        $handler = [System.Net.Http.HttpClientHandler]::new()
        $handler.UseProxy = $false
        $handler.Proxy = $null
        $client = [System.Net.Http.HttpClient]::new($handler)
        $client.Timeout = [System.Threading.Timeout]::InfiniteTimeSpan
        $cts = [System.Threading.CancellationTokenSource]::new()
        $cts.CancelAfter([TimeSpan]::FromSeconds($WindowSeconds))
        try {
            $buffer = New-Object byte[] (128 * 1024)
            while (-not $cts.IsCancellationRequested) {
                $response = $null
                $stream = $null
                $reg = $null
                try {
                    $sep = if ($Uri.Contains('?')) { '&' } else { '?' }
                    $requestUri = "$Uri${sep}r=$([Guid]::NewGuid().ToString('N'))&ckSize=100"
                    $response = $client.GetAsync($requestUri, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead, $cts.Token).GetAwaiter().GetResult()
                    [void]$response.EnsureSuccessStatusCode()
                    $stream = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
                    # .NET 4.8 Stream.ReadAsync ignores CancellationToken on network streams;
                    # dispose the stream and response on cancellation so a stalled socket aborts immediately.
                    $reg = $cts.Token.Register([RedialNetHelper]::CreateDisposeAction($stream, $response))
                    while (-not $cts.IsCancellationRequested) {
                        $read = $stream.ReadAsync($buffer, 0, $buffer.Length, $cts.Token).GetAwaiter().GetResult()
                        if ($read -le 0) { break }
                        $bytes += $read
                    }
                }
                catch [System.OperationCanceledException] {
                    break
                }
                catch [System.ObjectDisposedException] {
                    if ($cts.IsCancellationRequested) { break }
                    throw
                }
                catch [System.IO.IOException] {
                    if ($cts.IsCancellationRequested) { break }
                    throw
                }
                finally {
                    if ($reg) { try { $reg.Dispose() } catch { } }
                    if ($stream) { try { $stream.Dispose() } catch { } }
                    if ($response) { try { $response.Dispose() } catch { } }
                }
            }
            $note = "读取 $bytes 字节"
        }
        catch {
            $inner = $_.Exception
            while ($inner.InnerException) { $inner = $inner.InnerException }
            $note = $inner.Message
        }
        finally {
            $sw.Stop()
            $cts.Dispose()
            $client.Dispose()
        }
    }

    $seconds = [Math]::Max($sw.Elapsed.TotalSeconds, 0.001)
    $mbps = ($bytes * 8.0) / $seconds / 1e6
    [pscustomobject]@{
        Mbps      = $mbps
        Bytes     = $bytes
        Seconds   = $seconds
        Succeeded = ($bytes -gt 0)
        Note      = $note
    }
}

function Test-HighBandwidth {
    $result = Measure-XidianBandwidth
    Write-Host ("测速结果：{0:N2} Mbps，耗时 {1:N2} 秒（{2}）。" -f $result.Mbps, $result.Seconds, $result.Note)
    if ($result.Succeeded -and $result.Mbps -gt $TargetMbps) {
        Write-Host "已达到 $TargetMbps Mbps 目标，停止重拨。" -ForegroundColor Green
        return $true
    }
    return $false
}

function Get-HighBandwidthExit {
    if (Test-HighBandwidth) { return $true }

    for ($attempt = 1; ($MaxAttempts -eq 0) -or ($attempt -le $MaxAttempts); $attempt++) {
        Write-Host "`n[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] 高速模式：第 $attempt 次连接尝试" -ForegroundColor Cyan
        Disconnect-Dialup
        Start-Sleep -Seconds 2

        if (-not (Connect-Dialup)) {
            Write-Warning "拨号失败，将在 $PauseSeconds 秒后重试。"
            Start-Sleep -Seconds $PauseSeconds
            continue
        }

        Write-Host "等待 $SettleSeconds 秒后开始测速（目标 > $TargetMbps Mbps）..."
        Start-Sleep -Seconds $SettleSeconds
        if (Test-HighBandwidth) { return $true }

        Write-Warning "带宽未超过 $TargetMbps Mbps，将重新拨号。"
        Start-Sleep -Seconds $PauseSeconds
    }
    return $false
}

function Get-GoodExit {
    for ($attempt = 1; ($MaxAttempts -eq 0) -or ($attempt -le $MaxAttempts); $attempt++) {
        Write-Host "`n[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] Attempt $attempt" -ForegroundColor Cyan
        Disconnect-Dialup
        Start-Sleep -Seconds 2

        if (-not (Connect-Dialup)) {
            Write-Warning "Dial-up failed. Retrying in $PauseSeconds seconds."
            Start-Sleep -Seconds $PauseSeconds
            continue
        }

        Write-Host "Waiting $SettleSeconds seconds for the new exit to settle before probing..."
        Start-Sleep -Seconds $SettleSeconds
        if (Test-CampusExit) {
            Write-Host 'Good campus-network exit found and confirmed.' -ForegroundColor Green
            Write-Host '好了喵' -ForegroundColor Green
            Write-Host '-- introduce'
            return $true
        }

        Write-Warning "This exit is throttled; redialling in $PauseSeconds seconds."
        Start-Sleep -Seconds $PauseSeconds
    }
    return $false
}

if ($TestOnly -and $HighBandwidthMode) {
    throw '-HighBandwidthMode 不能与 -TestOnly 同时使用。'
}

if ($TestOnly) {
    if (Test-CampusExit) {
        Write-Host 'Current exit is a good campus-network exit.' -ForegroundColor Green
        exit 0
    }
    Write-Host 'Current exit is a bad campus-network exit.' -ForegroundColor Red
    exit 1
}

# Single-instance mutex so two redial processes cannot run concurrently and fight over rasdial.
$script:WorkerMutex = $null
$script:WorkerMutexOwned = $false
try {
    $script:WorkerMutex = [System.Threading.Mutex]::new($false, 'Local\CampusNetworkRedialWorker')
    try {
        $script:WorkerMutexOwned = $script:WorkerMutex.WaitOne(0)
    }
    catch [System.Threading.AbandonedMutexException] {
        $script:WorkerMutexOwned = $true
    }
    if (-not $script:WorkerMutexOwned) {
        Write-Error '已有另一个重拨进程正在运行（Local\CampusNetworkRedialWorker），请勿同时运行多个重拨实例。'
        exit 1
    }

    $DialName = Resolve-DialName -DialName $DialName
    Write-Host "Using dial-up connection: $DialName"

    if ($HighBandwidthMode) {
        if (-not (Get-HighBandwidthExit)) {
            Write-Error "No good exit was found after $MaxAttempts attempts (high-bandwidth target > $TargetMbps Mbps)."
            exit 1
        }
        exit 0
    }

    if (-not (Get-GoodExit)) {
        Write-Error "No good exit was found after $MaxAttempts attempts."
        exit 1
    }

    while ($true) {
        $choice = Read-Host "是否继续测速或者重新拨号？输入 Y 继续，其它任意键退出"
        if ($choice -notmatch '^[Yy]$') {
            exit 0
        }

        if (Test-CampusExit) {
            Write-Host '测速通过：当前仍为好出口。' -ForegroundColor Green
        }
        else {
            Write-Warning '测速失败：当前出口已被限速，正在重新拨号...'
            if (-not (Get-GoodExit)) {
                Write-Error "No good exit was found after $MaxAttempts attempts."
                exit 1
            }
        }
    }
}
finally {
    if ($script:WorkerMutex -and $script:WorkerMutexOwned) {
        try { $script:WorkerMutex.ReleaseMutex() } catch { }
    }
    if ($script:WorkerMutex) {
        try { $script:WorkerMutex.Dispose() } catch { }
    }
}
