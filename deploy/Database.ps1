# 使用本机 MySQL 8 程序启动隔离实例。仅管理 SignalLab 自己的数据目录。
param([switch]$Validation)
$ErrorActionPreference = 'Stop'
$homeDir = Join-Path $env:LOCALAPPDATA 'SignalLab'
$bin = Join-Path $env:ProgramFiles 'MySQL\MySQL Server 8.0\bin'
$mysql = Join-Path $bin 'mysqld.exe'
$port = 33876
if ($Validation) {
    # 自动化联调使用另一个独立实例，不占用正式管理员账号。
    $homeDir = Join-Path $env:LOCALAPPDATA 'SignalLab.Validation'
    $port = 33877
}
$dataDir = Join-Path $homeDir 'mysql'
$secret = Join-Path $homeDir 'connection.bin'
if ($env:SIGNALLAB_DB) { return }
if (!(Test-Path $mysql)) { throw 'MySQL 8.0 not found. Set SIGNALLAB_DB to your dedicated database.' }
Add-Type -AssemblyName System.Security

# 生成独立随机口令，不读取或修改原有 MySQL80 服务的登录信息。
function New-LabPassword {
    $bytes = New-Object byte[] 36
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    return [Convert]::ToBase64String($bytes) + 'aA1!'
}

# 只检查绑定在本机专用端口的实例。
function Test-LabListener {
    $tcp = New-Object Net.Sockets.TcpClient
    try { $tcp.Connect('127.0.0.1',$port); return $true } catch { return $false } finally { $tcp.Dispose() }
}

# 将连接串绑定当前 Windows 用户，以便后台、托盘和 API 共享。
function Save-LabSecret([string]$path,[string]$value) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($value)
    $cipher = [Security.Cryptography.ProtectedData]::Protect($bytes,$null,[Security.Cryptography.DataProtectionScope]::CurrentUser)
    [IO.File]::WriteAllBytes($path,$cipher)
}

if (!(Test-Path $homeDir)) { New-Item -Path $homeDir -ItemType Directory | Out-Null }
if (Test-LabListener) {
    if (!(Test-Path $secret)) { throw 'Local port 33876 is occupied.' }
    return
}
$baseArgs = @('--no-defaults',('--datadir="' + $dataDir + '"'),'--mysqlx=OFF','--bind-address=127.0.0.1',"--port=$port",'--innodb-buffer-pool-size=96M','--skip-log-bin','--character-set-server=utf8mb4',('--log-error="' + $homeDir + '\mysql.log"'))
$init = Join-Path $homeDir 'bootstrap.sql'
if (!(Test-Path $dataDir)) {
    if (Test-Path $secret) { throw 'Data directory missing. Restore your backup before continuing.' }
    $rootPwd = New-LabPassword
    $appPwd = New-LabPassword
    Save-LabSecret (Join-Path $homeDir 'root.bin') $rootPwd
    Save-LabSecret $secret "Server=127.0.0.1;Port=$port;Database=signal_lab;User ID=signal_app;Password=$appPwd;SslMode=Required;Connection Timeout=4;Maximum Pool Size=24"
}
if (!(Test-Path (Join-Path $homeDir 'initialized'))) {
    # 首次初始化若被打断，使用本项目已保存的随机凭据安全重试。
    function Read-LabSecret([string]$path) {
        return [Text.Encoding]::UTF8.GetString([Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($path),$null,[Security.Cryptography.DataProtectionScope]::CurrentUser))
    }
    $rootPwd = Read-LabSecret (Join-Path $homeDir 'root.bin')
    $appPwd = ((Read-LabSecret $secret) -split 'Password=')[1].Split(';')[0]
    @"
ALTER USER 'root'@'localhost' IDENTIFIED BY '$rootPwd';
CREATE DATABASE IF NOT EXISTS signal_lab CHARACTER SET utf8mb4;
CREATE USER IF NOT EXISTS 'signal_app'@'127.0.0.1' IDENTIFIED BY '$appPwd';
GRANT ALL PRIVILEGES ON signal_lab.* TO 'signal_app'@'127.0.0.1';
"@ | Set-Content -LiteralPath $init -Encoding Ascii
}
if (!(Test-Path $dataDir)) {
    $proc = Start-Process -FilePath $mysql -ArgumentList ($baseArgs + '--initialize-insecure') -PassThru -Wait -WindowStyle Hidden
    if ($proc.ExitCode -ne 0) { throw "Initialization failed. See $homeDir\mysql.log" }
}
if (Test-Path $init) { $baseArgs += ('--init-file="' + $init + '"') }
$before = @(Get-Content -LiteralPath (Join-Path $homeDir 'mysql.log') -ErrorAction SilentlyContinue).Count
$proc = Start-Process -FilePath $mysql -ArgumentList $baseArgs -WindowStyle Hidden -PassThru
for ($i=0; $i -lt 120; $i++) {
    if ((Test-LabListener) -and ((Get-Content -LiteralPath (Join-Path $homeDir 'mysql.log') | Select-Object -Skip $before) -match 'ready for connections')) {
        Set-Content -LiteralPath (Join-Path $homeDir 'initialized') -Value 'OK'
        if (Test-Path $init) { Remove-Item -LiteralPath $init }
        Write-Host "SignalLab MySQL is listening on 127.0.0.1:$port"
        return
    }
    if ($proc.HasExited) { break }
    Start-Sleep -Milliseconds 300
}
throw "MySQL did not start. See $homeDir\mysql.log"
