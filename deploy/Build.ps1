# 构建桌面发布包。只写入项目的 artifacts 和生成目录。
$ErrorActionPreference='Stop'
$root = Split-Path $PSScriptRoot -Parent
Push-Location $root
try {
    Push-Location web
    try {
        npm.cmd ci --no-audit --no-fund --registry=https://registry.npmjs.org
        if ($LASTEXITCODE -ne 0) { throw 'npm ci failed' }
        npm.cmd run build
        if ($LASTEXITCODE -ne 0) { throw 'Vue build failed' }
    } finally { Pop-Location }
    dotnet restore SignalLab.sln
    if ($LASTEXITCODE -ne 0) { throw 'NuGet restore failed' }
    dotnet test src/Tests -c Release --no-restore
    if ($LASTEXITCODE -ne 0) { throw 'Regression tests failed' }
    foreach ($name in 'Worker','Api','Tray') {
        dotnet publish "src/$name" -c Release --no-restore -o "artifacts/$name"
        if ($LASTEXITCODE -ne 0) { throw "Publish $name failed" }
    }
} finally { Pop-Location }
