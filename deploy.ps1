# Установка новой сборки ShotTool из staging в Program Files и перезапуск.
# Запускается задачей Планировщика DeployShotTool (наивысшие права), поэтому UAC не нужен.
$ErrorActionPreference = 'Stop'
$src = 'C:\Users\ak\AppData\Local\Temp\shottool\ShotTool.exe'
$dstDir = 'C:\Program Files\ShotTool'
$dst = Join-Path $dstDir 'ShotTool.exe'
$log = Join-Path $env:TEMP 'ShotTool-deploy.log'

function Log([string]$m) { "$(Get-Date -Format 'HH:mm:ss')  $m" | Out-File $log -Append -Encoding utf8 }

if (-not (Test-Path $src)) {
    Log "staging exe not found: $src"
    throw "staging exe not found: $src"
}

Get-Process ShotTool -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600
New-Item -ItemType Directory -Force $dstDir | Out-Null
Copy-Item $src $dst -Force
Get-ChildItem 'C:\Users\ak\AppData\Local\Temp\shottool' -Filter 'ShareX.ImageEditor-patched*.dll' -ErrorAction SilentlyContinue | ForEach-Object { Copy-Item $_.FullName $dstDir -Force }
Log "copied"

Start-ScheduledTask -TaskName 'ShotTool'
Log "started"
