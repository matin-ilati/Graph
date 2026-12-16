@echo off
title Restore Normal Windows Power Settings
net session >nul 2>&1
if %errorlevel% neq 0 (
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
powercfg /setacvalueindex SCHEME_CURRENT SUB_PROCESSOR PROCTHROTTLEMAX 100
powercfg /change standby-timeout-ac 15
powercfg /change monitor-timeout-ac 10
powercfg /setactive SCHEME_CURRENT
schtasks /delete /tn "GraphRelayAutoStart" /f >nul 2>&1
echo Normal power settings restored (CPU 100%, Sleep 15m) and auto-start removed.
pause
