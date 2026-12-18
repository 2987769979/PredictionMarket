# 启动本机专属 MySQL、采集服务、管理页和桌面通知。重复启动不会创建第二组进程。
param([switch]$NoBrowser,[string]$Csv = (Join-Path $HOME 'Downloads\BTC_30d_extended.csv'))
$ErrorActionPreference='Stop'
$root = Split-Path $PSScriptRoot -Parent
$dir = Join-Path $env:LOCALAPPDATA 'SignalLab'
if ($env:SIGNALLAB_VALIDATION) { throw 'Run the launcher outside the test environment.' }
if (!(Test-Path $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null }
if (!(Test-Path "$root\artifacts\Api\wwwroot\index.html") -or !(Test-Path "$root\artifacts\Worker\Worker.exe") -or !(Test-Path "$root\artifacts\Tray\Tray.exe")) {
    & "$PSScriptRoot\Build.ps1"
}
& "$PSScriptRoot\Database.ps1"
$worker = Join-Path $root 'artifacts\Worker\Worker.exe'
& $worker --init $Csv
if ($LASTEXITCODE -ne 0) { throw 'Database initialization failed.' }

# 匹配完整程序路径，避免误识别用户其他同名程序。
function Start-LabProgram([string]$Name) {
    $folder = Join-Path $root "artifacts\$Name"
    $exe = Join-Path $folder "$Name.exe"
    $current = Get-Process -Name $Name -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }
    if ($current) { return }
    $proc = Start-Process -FilePath $exe -WorkingDirectory $folder -WindowStyle Hidden -PassThru -RedirectStandardError "$dir\$Name.err"
    Start-Sleep -Milliseconds 400
    if ($proc.HasExited) { throw "Unable to start $Name. See $dir\$Name.err" }
}
Start-LabProgram 'Worker'
Start-LabProgram 'Tray'
Start-LabProgram 'Api'
$url='http://127.0.0.1:5288/'
for ($i=0;$i -lt 20;$i++) {
    try {
        $check=Invoke-RestMethod -Uri ($url+'api/session') -TimeoutSec 3
        if ($null -ne $check.ready) {
            Write-Host "Signal Lab is ready at $url"
            if (!$NoBrowser) { Start-Process $url }
            return
        }
    } catch { Start-Sleep -Milliseconds 500 }
}
throw "API not ready. Check $dir\Api.err and port 5288."
