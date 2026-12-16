@echo off
title Graph Silent Server Setup
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting Administrator permission to configure Firewall & Power Plan...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp01-Setup-Server-Silent.ps1" -Port 47210 -MaxCpuPercent 60 -RegisterAutoStart
