<# Check whether the current campus-network exit is a good exit. #>
[CmdletBinding()]
param(
    [ValidateRange(1, 60)] [int]$TimeoutSeconds = 4,
    [ValidateRange(1, 10)] [int]$Count = 3,
    # Stop as soon as one probe fails instead of waiting out the remaining timeouts.
    # Only correct when the caller's verdict is "every probe must pass" (a round that has
    # already lost one probe can never reach that), which is how this script is judged.
    # Default off, so existing callers keep exactly the previous behaviour.
    [switch]$StopOnFailure
)

$ErrorActionPreference = 'Stop'

# Explicitly enable TLS 1.2 alongside SystemDefault for the .NET fallback path.
[System.Net.ServicePointManager]::SecurityProtocol = [System.Net.ServicePointManager]::SecurityProtocol -bor [System.Net.SecurityProtocolType]::Tls12

# Detection uses Douyu's API hosts as a canary: good exits reach them quickly,
# bad exits throttle them until the request times out.
$uris = @('https://abvolcapi.douyucdn.cn/', 'https://apiv2.douyucdn.cn/')

# Proxy/gateway failure status codes must NOT be treated as a healthy origin response.
$badGatewayCodes = @(407, 502, 503, 504)

function Get-CurlPath {
    $sysCurl = Join-Path $env:SystemRoot 'System32\curl.exe'
    if (Test-Path -LiteralPath $sysCurl) { return $sysCurl }
    $cmd = Get-Command 'curl.exe' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd) { return $cmd.Source }
    return $null
}

function Invoke-CurlProbe {
    param(
        [string]$CurlPath,
        [string]$Uri,
        [int]$TimeoutSec
    )

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $CurlPath
    # -4 pins IPv4 while preserving TLS SNI; --noproxy * bypasses WinINET and env proxies.
    $psi.Arguments = "-4 --noproxy * --connect-timeout $TimeoutSec --max-time $TimeoutSec -sS -o NUL -w `"%{http_code}`" `"$Uri`""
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
        $exited = $proc.WaitForExit(($TimeoutSec + 2) * 1000)
        if (-not $exited) {
            try { $proc.Kill() } catch { }
            try { [void]$proc.WaitForExit(1000) } catch { }
        }
        $outText = ''
        $errText = ''
        try { if ($outTask.Wait(1000)) { $outText = $outTask.Result.Trim() } } catch { }
        try { if ($errTask.Wait(1000)) { $errText = $errTask.Result.Trim() } } catch { }

        if ($exited -and $proc.ExitCode -eq 0 -and $outText -match '^\d{3}$') {
            $code = [int]$outText
            if ($badGatewayCodes -contains $code) {
                return [pscustomobject]@{ Ok = $false; Note = "HTTP $code (proxy/gateway error)" }
            }
            if ($code -ge 100 -and $code -lt 600) {
                return [pscustomobject]@{ Ok = $true; Note = "HTTP $code" }
            }
            return [pscustomobject]@{ Ok = $false; Note = "HTTP $code" }
        }

        if ($errText) {
            return [pscustomobject]@{ Ok = $false; Note = $errText }
        }
        if (-not $exited) {
            return [pscustomobject]@{ Ok = $false; Note = "Timed out after ${TimeoutSec}s" }
        }
        return [pscustomobject]@{ Ok = $false; Note = "curl exit $($proc.ExitCode)" }
    }
    finally {
        if ($proc) { $proc.Dispose() }
    }
}

function Initialize-DotNetIPv4Pin {
    if (-not ('CampusExitIPv4Pin' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Net;
using System.Net.Sockets;
public static class CampusExitIPv4Pin {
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
}
'@
    }
}

function Invoke-DotNetProbe {
    param(
        [string]$Uri,
        [int]$TimeoutSec
    )

    Add-Type -AssemblyName System.Net.Http
    Initialize-DotNetIPv4Pin
    [CampusExitIPv4Pin]::PinUri([Uri]$Uri)

    $handler = [System.Net.Http.HttpClientHandler]::new()
    $handler.UseProxy = $false
    $handler.Proxy = $null
    $client = [System.Net.Http.HttpClient]::new($handler)
    $resp = $null
    try {
        $client.Timeout = [TimeSpan]::FromSeconds($TimeoutSec)
        $resp = $client.GetAsync($Uri).GetAwaiter().GetResult()
        $code = [int]$resp.StatusCode
        if ($badGatewayCodes -contains $code) {
            return [pscustomobject]@{ Ok = $false; Note = "HTTP $code (proxy/gateway error)" }
        }
        return [pscustomobject]@{ Ok = $true; Note = "HTTP $code" }
    }
    catch {
        $inner = $_.Exception
        while ($inner.InnerException) { $inner = $inner.InnerException }
        return [pscustomobject]@{ Ok = $false; Note = $inner.Message }
    }
    finally {
        if ($resp) { $resp.Dispose() }
        $client.Dispose()
    }
}

$curlPath = Get-CurlPath

# A list (not the pipeline) so the optional early exit below stays unambiguous.
$results = New-Object System.Collections.ArrayList
foreach ($i in 1..$Count) {
    $uri = $uris[($i - 1) % $uris.Count]
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $probe = if ($curlPath) {
        Invoke-CurlProbe -CurlPath $curlPath -Uri $uri -TimeoutSec $TimeoutSeconds
    }
    else {
        Invoke-DotNetProbe -Uri $uri -TimeoutSec $TimeoutSeconds
    }
    $sw.Stop()
    [void]$results.Add([pscustomobject]@{ Try = $i; Url = $uri; Ok = $probe.Ok; ElapsedMs = [int]$sw.ElapsedMilliseconds; Note = $probe.Note })

    if ($StopOnFailure -and -not $probe.Ok) { break }
}

($results | Format-Table -AutoSize | Out-String -Width 4096).TrimEnd() | Write-Output
$passed = @($results | Where-Object Ok).Count
$stopped = $StopOnFailure -and ($results.Count -lt $Count)
$suffix = if ($stopped) { ' Stopped at the first failure.' } else { '' }
Write-Host "Campus exit probe passed $passed of $($results.Count).$suffix" -ForegroundColor $(if ($passed -ge $results.Count) { 'Green' } else { 'Red' })
if ($passed -lt $results.Count) { exit 1 }
