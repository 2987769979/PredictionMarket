@echo off
rem Start the local app in the current Windows login session.
powershell.exe -NoProfile -File "%~dp0deploy\Start.ps1"
if errorlevel 1 pause
