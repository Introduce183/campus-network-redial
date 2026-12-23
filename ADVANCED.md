# 进阶使用方法（不推荐普通用户）

> **提示**：绝大多数用户直接下载运行 [Releases](https://github.com/Introduce183/campus-network-redial/releases/latest) 中的 **`CampusNetwork.exe`** 即可，无需手动折腾脚本。  
> 本文档面向需要命令行自动化、查看底层原理或从源码自行构建的进阶用户。仓库中的所有 `.ps1` / `.bat` 脚本均与 `CampusNetwork.exe` 内嵌核心**保持同步更新**。

---

## 一、从源码自行构建 `CampusNetwork.exe`

### 默认方式（.NET 8 + WPF-UI 4.3 现代单文件版）

需要安装 [.NET 8 SDK](https://dotnet.microsoft.com/zh-cn/download/dotnet/8.0)：

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

构建脚本会自动：
1. 调用 `dotnet publish` 编译 `ui\CampusNetwork.csproj`（单文件、内嵌全部 6 个 `.ps1` + `app.ico`）；
2. 校验 `requireAdministrator` 与 `PerMonitorV2` 清单及全部 7 项内嵌资源；
3. 若旧版 `CampusNetwork.exe` 正在运行，自动通过 Windows NTFS 原子重命名热替换写入根目录 `CampusNetwork.exe`。

### 零 SDK 回退方式（旧版 .NET 4.8 WinForms）

在未安装 .NET 8 SDK 的机器上，可加 `-LegacyWinForms` 调用系统自带的 `csc.exe` 编译 `host.cs`：

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -LegacyWinForms
```

### 导出 exe 内嵌脚本副本

```powershell
.\CampusNetwork.exe -ExtractScripts D:\临时目录
```

---

## 二、命令行脚本用法

### 1. 只检测当前出口（不拨号，免提权）

```powershell
powershell -ExecutionPolicy Bypass -File .\Test-CampusExit.ps1
```

- 默认轮询斗鱼双金丝雀接口（`abvolcapi.douyucdn.cn`、`apiv2.douyucdn.cn`），强制 IPv4 且绕过系统/环境变量代理。
- 可选 `-StopOnFailure`：首个探针失败立即中止，减少等待时间。

### 2. 自动重拨直到拿到好出口

直接双击 `Redial-UntilCampusReady.bat`，或在 PowerShell 中运行：

```powershell
# 普通重拨（三轮确认）
powershell -ExecutionPolicy Bypass -File .\Redial-UntilCampusReady.ps1

# 手动指定拨号连接名
powershell -ExecutionPolicy Bypass -File .\Redial-UntilCampusReady.ps1 -DialName "校园网-1"

# 高速模式：重拨直到西电测速超过 150 Mbps（与 -TestOnly 互斥）
powershell -ExecutionPolicy Bypass -File .\Redial-UntilCampusReady.ps1 -HighBandwidthMode
```

按 `Ctrl+C` 可随时停止。

#### `Redial-UntilCampusReady.ps1` 参数表

| 参数 | 默认 | 说明 |
| --- | --- | --- |
| `-DialName` | 自动识别 | 拨号连接名（可用 `rasdial` 查看） |
| `-TestOnly` | 关 | 只测当前网络，不拨号 |
| `-HighBandwidthMode` | 关 | 高速模式：重拨直到测速超过 150 Mbps |
| `-TimeoutSeconds` | 4 | 每次探测超时秒数 |
| `-ProbeCount` | 3 | 每轮探测次数 |
| `-SettleSeconds` | 3 | 拨号后等待秒数再探测 |
| `-ConfirmIntervalSeconds` | 12 | 第 1、2 轮确认间隔秒数 |
| `-ThirdIntervalSeconds` | 30 | 第 2、3 轮确认间隔秒数 |
| `-PauseSeconds` | 2 | 重拨之间的等待秒数 |
| `-MaxAttempts` | 0 | 最大重拨次数，0 表示一直重拨直到成功 |

### 3. 常驻双出口管理器（Wi-Fi 保底 + 拨号主用，需管理员）

> **硬前提**：必须先连上可用 Wi-Fi 热点，否则脚本会拒绝启动并直接退出（不会改动电话簿）。

直接双击 `Switch-NetworkPath.bat`（弹一次 UAC），或通过命令操作：

```powershell
# 只读查询当前状态（免提权、不拨号）
powershell -ExecutionPolicy Bypass -File .\Switch-NetworkPath.ps1 -Status
powershell -ExecutionPolicy Bypass -File .\Switch-NetworkPath.ps1 -StatusJson

# 一次性恢复拨号优先（将电话簿 IpPrioritizeRemote 写回 1 并重连）
powershell -ExecutionPolicy Bypass -File .\Switch-NetworkPath.ps1 -RestoreDialPriority
```

运行日志在 `logs\network-path.log`（超过 1 MB 自动轮转 `.1`），同目录维护 `status.json` 与优雅停止信号 `stop.req`。

#### `Switch-NetworkPath.ps1` 参数表

| 参数 | 默认 | 说明 |
| --- | --- | --- |
| `-DialName` | 自动识别 | 拨号连接名 |
| `-WifiName` | 自动识别 | 无线网卡名（优先匹配已连接的 802.11 适配器） |
| `-TimeoutSeconds` | 4 | 晋升验证时的单次探测超时秒数 |
| `-ProbeCount` | 2 | 每轮探测次数（双金丝雀各一票，不建议设为 3） |
| `-SettleSeconds` | 3 | 拨上后等待秒数再验证 |
| `-ConfirmIntervalSeconds` | 12 | 第 1、2 轮确认间隔 |
| `-ThirdIntervalSeconds` | 30 | 第 2、3 轮确认间隔 |
| `-HealthIntervalSeconds` | 3 | 主用态健康检查周期（最小 1 秒） |
| `-HealthPassThreshold` | 0 | 一轮需通过的探针数，0 = 全部通过 |
| `-HealthTimeoutSeconds` | 2 | 健康检查单探针超时 |
| `-FailThreshold` | 1 | 连续几轮不健康即降级回 Wi-Fi |
| `-PauseSeconds` | 2 | 坏出口重拨前停顿秒数 |
| `-MaxDialBackoffSeconds` | 60 | 拨号失败时的指数退避上限 |
| `-KeepParkedOnExit` | 关 | 退出时不还原电话簿开关（默认关闭即自动恢复拨号优先） |
| `-RestoreDialPriority` | — | 将电话簿恢复为 `1` 并重连后退出 |
| `-LogPath` | `logs\network-path.log` | 日志路径（`status.json` / `stop.req` 同目录） |
| `-Status` / `-StatusJson` | — | 只读输出文本或 JSON 状态（免提权） |

### 4. 双出口对比测速

双击 `Test-BothExits.bat`，或：

```powershell
powershell -ExecutionPolicy Bypass -File .\Test-BothExits.ps1 -Once
powershell -ExecutionPolicy Bypass -File .\Test-BothExits.ps1 -Once -Json
```

### 5. 命令行管理开机自启

双击 `Set-AutoStart.bat`（弹一次 UAC），或在命令行查询/切换：

```powershell
powershell -ExecutionPolicy Bypass -File .\Set-AutoStart.ps1 -StatusJson
powershell -ExecutionPolicy Bypass -File .\Set-AutoStart.ps1 -ManagerAutostart On
powershell -ExecutionPolicy Bypass -File .\Set-AutoStart.ps1 -ManagerAutostart Off
```

- 管理器自启注册为最高权限计划任务（登录后延迟 20 秒、`-WindowStyle Hidden` 无窗口启动）；与普通重拨的 HKCU Run 键互斥，避免互抢 `rasdial`。

---

## 三、双出口无感切换原理解析

### 主备切换三步法

1. **停放（一次性写电话簿）**：自动备份 `rasphone.pbk` 至 `logs\rasphone.pbk.bak` 后，仅修改目标拨号节的 `IpPrioritizeRemote=0`（关闭“在远程网络上使用默认网关”）并重连一次。此后拨号始终能拿到 IP 但不抢默认路由，流量留在 Wi-Fi 上。
2. **停放态定向探测**：给探针域名解析出的 IPv4 临时添加 `/32` 主机路由指向拨号接口，做三轮确认并校验实际出站源地址，测完在 `finally` 中自动清理 `/32` 路由。
3. **无感晋升与降级**：确认好出口后用 `New-NetRoute` 写入比 Wi-Fi 跃点更优的拨号默认路由，流量立刻切回拨号且**不断开、不换 IP**；一旦主用态健康检查失败，用 `Remove-NetRoute` 删掉该默认路由秒退回 Wi-Fi，再于后台重拨换出口。运行中若 Wi-Fi 意外断开，管理器会进入恢复等待并保留拨号默认路由，避免无网死循环。

### 为什么不靠修改跃点（Metric）切换

实机验证结论：在 `IpPrioritizeRemote=1` 时，Windows RAS 安装的默认路由不受接口跃点控制（无论用 `Set-NetIPInterface`、`IpInterfaceMetric` 还是事后删路由都会失效或断网），因此必须通过 `IpPrioritizeRemote=0` + `ActiveStore` 默认路由精确控制。

同样，`Find-NetRoute` 对动态跃点变化不敏感，因此所有最终出口归属确认均采用强制 IPv4、绕过代理的 `curl.exe -4 --noproxy * -w '%{local_ip}'` 实测出站源地址。

---

## 四、历史实测留档（2026-09-11）

- **无感切换验证**：停放态（拨号 IP `10.194.175.183`）流量走 Wi-Fi（`172.29.81.43`）→ 晋升后流量切回拨号（IP 不变）→ 降级删路由后流量回落 Wi-Fi（拨号 IP 仍不变）。
- **协议族隔离**：校园网出口限速按协议族独立发生（曾观测到同出口 IPv4 双金丝雀 4 秒全超时、IPv6 却 0.14 秒返回 200），因此所有探针均严格钉死在 IPv4 上避免误判。
