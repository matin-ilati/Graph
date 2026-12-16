param(
    [int]$Port = 47210,
    [int]$MaxCpuPercent = 60,
    [switch]$RegisterAutoStart
)

$ErrorActionPreference = "Stop"
Write-Host "=====================================================" -ForegroundColor Cyan
Write-Host "  Graph Silent Home Server Setup (i7 / Windows)" -ForegroundColor Cyan
Write-Host "=====================================================" -ForegroundColor Cyan

# 1. Open Windows Defender Firewall for TCP Port 47210
$ruleName = "Graph Relay Server TCP $Port"
$existing = Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue
if ($existing) {
    Remove-NetFirewallRule -DisplayName $ruleName
}
New-NetFirewallRule -DisplayName $ruleName -Direction Inbound -Protocol TCP -LocalPort $Port -Action Allow -Profile Any | Out-Null
Write-Host "[OK] Windows Firewall opened for TCP port $Port" -ForegroundColor Green

# 2. Configure silent, low-heat Windows Power Settings (AC / Plugged in)
# Cap CPU at 60% so Intel Turbo Boost doesn't spike and spin up the fan
powercfg /setacvalueindex SCHEME_CURRENT SUB_PROCESSOR PROCTHROTTLEMAX $MaxCpuPercent | Out-Null
# Never sleep when plugged in
powercfg /change standby-timeout-ac 0 | Out-Null
# Turn off display after 2 minutes to save power and heat
powercfg /change monitor-timeout-ac 2 | Out-Null
powercfg /setactive SCHEME_CURRENT | Out-Null
Write-Host "[OK] Silent power profile applied (Max CPU: ${MaxCpuPercent}%, Sleep: Never, Screen off: 2m)" -ForegroundColor Green

# 3. Optional Auto-Start on Windows Login
if ($RegisterAutoStart) {
    $relayExe = Join-Path $PSScriptRoot "Graph.Relay.exe"
    if (-not (Test-Path $relayExe)) {
        $relayExe = Join-Path (Split-Path $PSScriptRoot -Parent) "dist\Graph-Relay\Graph.Relay.exe"
    }
    if (Test-Path $relayExe) {
        $taskName = "GraphRelayAutoStart"
        $action = New-ScheduledTaskAction -Execute $relayExe -Argument "--port $Port"
        $trigger = New-ScheduledTaskTrigger -AtLogOn
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
        Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Settings $settings -Force | Out-Null
        Write-Host "[OK] Auto-start task '$taskName' registered" -ForegroundColor Green
    } else {
        Write-Host "[WARN] Graph.Relay.exe not found next to script; skipped auto-start task." -ForegroundColor Yellow
    }
}

# 4. Print Local LAN IP for Modem Port Forwarding
$ips = Get-NetIPAddress -AddressFamily IPv4 | Where-Object {
    $_.IPAddress -notlike "127.*" -and $_.IPAddress -notlike "169.254.*" -and $_.InterfaceAlias -notmatch "WSL|Hyper-V|vEthernet|Loopback"
} | Select-Object InterfaceAlias, IPAddress

Write-Host ""
Write-Host "Your Laptop Local IP(s) for Modem Port Forwarding (Port $Port TCP):" -ForegroundColor Yellow
$ips | Format-Table -AutoSize
Write-Host "Next: Forward TCP port $Port on your modem (192.168.1.1) to the Wi-Fi/Ethernet IP above,"
Write-Host "then double-click '2-Start-Graph-Relay.bat'."
Write-Host ""
Pause
