# Установка новой сборки ShotTool из staging в Program Files и перезапуск.
# Запускается задачей Планировщика DeployShotTool (наивысшие права), поэтому UAC не нужен.
$ErrorActionPreference = 'Stop'
$src = 'C:\Users\ak\AppData\Local\Temp\shottool\ShotTool.exe'
$dstDir = 'C:\Program Files\ShotTool'
$dst = Join-Path $dstDir 'ShotTool.exe'
$log = Join-Path $env:TEMP 'ShotTool-deploy.log'

function Log([string]$m) { "$(Get-Date -Format 'HH:mm:ss')  $m" | Out-File $log -Append -Encoding utf8 }
trap { Log ("ERROR: " + $_.Exception.Message); exit 1 }
Log "deploy start"

if (-not (Test-Path $src)) {
    Log "staging exe not found: $src"
    throw "staging exe not found: $src"
}

Get-Process ShotTool -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600
New-Item -ItemType Directory -Force $dstDir | Out-Null
Copy-Item $src $dst -Force
Get-ChildItem 'C:\Users\ak\AppData\Local\Temp\shottool' -Filter 'ShareX.ImageEditor-patched*.dll' -ErrorAction SilentlyContinue | ForEach-Object { Copy-Item $_.FullName $dstDir -Force }
# ffmpeg для записи экрана: повышенный процесс берёт его только из защищённой папки рядом с exe.
$ff = Join-Path $dstDir 'ffmpeg.exe'
if (-not (Test-Path $ff)) {
    $cand = 'C:\Program Files\InputHelper\ffmpeg.exe'
    if (Test-Path $cand) { Copy-Item $cand $ff -Force; Log "ffmpeg copied" }
}
Log "copied"

# Ярлык в общем меню «Пуск» — чтобы приложение находилось поиском Windows.
$startMenu = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs'
New-Item -ItemType Directory -Force $startMenu | Out-Null
$lnkPath = Join-Path $startMenu 'ShotTool.lnk'
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($lnkPath)
$shortcut.TargetPath = $dst
$shortcut.WorkingDirectory = $dstDir
$shortcut.IconLocation = "$dst,0"
$shortcut.Description = 'Снимки экрана, окна и страницы браузера'
$shortcut.Save()
Log "shortcut: $lnkPath"
$userLnk = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\ShotTool.lnk'
if (Test-Path $userLnk) { Remove-Item $userLnk -Force }

Start-ScheduledTask -TaskName 'ShotTool'
Log "started"
