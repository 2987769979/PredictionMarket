# 使用项目专用账号进行一致性逻辑备份，不导出 MySQL 系统库和账号口令。
param([string]$Destination=(Join-Path $env:LOCALAPPDATA 'SignalLab\backups'))
$ErrorActionPreference='Stop'
if ($env:SIGNALLAB_DB -or $env:SIGNALLAB_VALIDATION) { throw 'Only the default dedicated local database is supported.' }
$folder=Join-Path $env:LOCALAPPDATA 'SignalLab'
$dump=Join-Path $env:ProgramFiles 'MySQL\MySQL Server 8.0\bin\mysqldump.exe'
if (!(Test-Path $Destination)) { New-Item -ItemType Directory -Path $Destination | Out-Null }
$file=Join-Path (Resolve-Path $Destination).Path ('signal_lab-'+(Get-Date -Format 'yyyyMMdd-HHmmss-fff')+'.sql')
Add-Type -AssemblyName System.Security
$cs=[Text.Encoding]::UTF8.GetString([Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes((Join-Path $folder 'connection.bin')),$null,[Security.Cryptography.DataProtectionScope]::CurrentUser))
$previous=$env:MYSQL_PWD
try {
    # 仅本次子进程使用，不将凭据写到备份文件或命令行。
    $env:MYSQL_PWD=(($cs -split 'Password=')[1] -split ';')[0]
    & $dump --no-defaults --protocol=tcp --host=127.0.0.1 --port=33876 --user=signal_app --ssl-mode=REQUIRED --no-tablespaces --single-transaction --set-gtid-purged=OFF --skip-lock-tables --default-character-set=utf8mb4 --skip-add-drop-table "--result-file=$file.part" signal_lab
    if ($LASTEXITCODE -ne 0) { throw 'Backup failed' }
    Rename-Item -LiteralPath "$file.part" -NewName ([IO.Path]::GetFileName($file))
    Write-Host "Backup saved to $file"
} finally {
    $env:MYSQL_PWD=$previous
}
