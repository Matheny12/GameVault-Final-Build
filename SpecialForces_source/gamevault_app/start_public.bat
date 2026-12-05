@echo off
setlocal
set "APP_DIR=%~dp0"
echo Starting GameVault PostgreSQL + Flask + Public HTTPS Tunnel...
wsl -d Debian -u root -- service postgresql start
start "GameVault Windows Monitor" powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%APP_DIR%windows_monitor.ps1"
start "GameVault Server (Local + Public)" wsl -d Debian --cd "/home/matheny12/Tyler Matheny-Tejas Jillea -- 2300 -- Database/SpecialForces_submission/SpecialForces_source/gamevault_app" bash -c "trap 'kill 0' EXIT; .venv/bin/python app.py & .venv/bin/python -u public_tunnel.py & wait"
echo.
echo GameVault is starting!
echo Local URL:  http://127.0.0.1:5000
echo Public URL: check the "GameVault Server" window or /monitor page once connected.
pause
