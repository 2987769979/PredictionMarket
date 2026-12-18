@echo off
rem Stop only this project's desktop programs.
powershell.exe -NoProfile -File "%~dp0deploy\Stop.ps1"
if errorlevel 1 pause
