# 仅结束本目录发布的应用，MySQL 独立保留运行，防止强制结束数据库损坏数据。
$root = Split-Path $PSScriptRoot -Parent
foreach ($name in 'Tray','Worker','Api') {
    $exe=Join-Path $root "artifacts\$name\$name.exe"
    Get-Process -Name $name -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | ForEach-Object {
        Stop-Process -InputObject $_
    }
}
