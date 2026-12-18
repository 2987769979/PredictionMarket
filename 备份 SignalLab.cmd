@echo off
rem Create a timestamped logical backup of the project database.
powershell.exe -NoProfile -File "%~dp0deploy\Backup.ps1"
pause
