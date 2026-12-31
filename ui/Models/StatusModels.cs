namespace CampusNetwork.Models;

public sealed class NetworkStatusSnapshot
{
    public string State { get; set; } = "idle";
    public string CurrentPath { get; set; } = "unknown";
    public bool DialConnected { get; set; }
    public string DialName { get; set; } = string.Empty;
    public string DialIp { get; set; } = string.Empty;
    public bool DialHasDefaultRoute { get; set; }
    public string ParkSwitch { get; set; } = string.Empty;
    public bool WifiAlive { get; set; }
    public string WifiName { get; set; } = string.Empty;
    public string WifiSsid { get; set; } = string.Empty;
    public bool IsCampusWifi { get; set; }
    public string WifiStatus { get; set; } = string.Empty;
    public string WifiIp { get; set; } = string.Empty;
    public string WifiGateway { get; set; } = string.Empty;
    public int HealthySeconds { get; set; }
    public int FailCount { get; set; }
    public int LastProbePassed { get; set; }
    public int LastProbeTotal { get; set; }
    public string LastCheckedAt { get; set; } = string.Empty;
    public bool FromManagerFile { get; set; }
}

public sealed class ExitTestSide
{
    public string Ip { get; set; } = string.Empty;
    public bool Ok { get; set; }
    public int Passed { get; set; }
    public int Total { get; set; }
    public double? Mbps { get; set; }
    public string SpeedNote { get; set; } = string.Empty;
    public string Egress { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
}

public sealed class BothExitsResult
{
    public ExitTestSide Dial { get; set; } = new();
    public ExitTestSide Wifi { get; set; } = new();
    public string Verdict { get; set; } = string.Empty;
}

public sealed class ProcessRunResult
{
    public int ExitCode { get; set; } = -1;
    public bool TimedOut { get; set; }
    public string Output { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;
}

public enum LogLevel
{
    Normal,
    Highlight,
    Success,
    Warning,
    Error
}
