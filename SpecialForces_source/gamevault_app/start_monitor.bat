@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0windows_monitor.ps1" -ServerUrl "https://gamevault-tyler-tejas.vercel.app" %*
