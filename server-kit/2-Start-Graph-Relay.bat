@echo off
title Graph Blind Relay Server (Port 47210)
setlocal

set "RELAY_EXE=%~dp0Graph.Relay.exe"
if not exist "%RELAY_EXE%" set "RELAY_EXE=%~dp0..\dist\Graph-Relay\Graph.Relay.exe"

if not exist "%RELAY_EXE%" (
    echo [ERROR] Graph.Relay.exe not found!
    echo Extract Graph-Relay-win-x64.zip into one folder and run this script inside it.
    pause
    exit /b 1
)

:loop
cls
echo Starting Graph Blind Relay Server on TCP port 47210...
"%RELAY_EXE%" --port 47210
echo.
echo Relay stopped. Restarting in 3 seconds (Press Ctrl+C twice to close)...
timeout /t 3 /nobreak >nul
goto loop
