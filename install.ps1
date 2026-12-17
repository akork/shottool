# Установка ShotTool: копирует exe в C:\Program Files\ShotTool и создаёт задачи Планировщика.
# Запускается от администратора (при установке через Scoop — автоматически с UAC).
[CmdletBinding()]
param(
    [string]$Source = (Join-Path $PSScriptRoot 'ShotTool.exe')
)

$ErrorActionPreference = 'Stop'
$log = Join-Path $env:TEMP 'ShotTool-install.log'
function Write-Log([string]$m) { "$(Get-Date -Format 'HH:mm:ss')  $m" | Out-File $log -Append -Encoding utf8 }
Write-Log "install start; source=$Source"

if (-not (Test-Path $Source)) { throw "ShotTool.exe not found: $Source" }

$dstDir = 'C:\Program Files\ShotTool'
$dst = Join-Path $dstDir 'ShotTool.exe'

Get-Process ShotTool -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600
New-Item -ItemType Directory -Force $dstDir | Out-Null
Copy-Item $Source $dst -Force
# ffmpeg для записи экрана (рядом с exe; из комплекта или из прежней установки InputHelper).
$ff = Join-Path $dstDir 'ffmpeg.exe'
if (-not (Test-Path $ff)) {
    foreach ($cand in @((Join-Path (Split-Path $Source) 'ffmpeg.exe'), 'C:\Program Files\InputHelper\ffmpeg.exe')) {
        if (Test-Path $cand) { Copy-Item $cand $ff -Force; Write-Log "ffmpeg copied from $cand"; break }
    }
}
# CHANGELOG рядом с exe: его открывает пункт меню «Версия …».
$changelog = Join-Path $PSScriptRoot 'CHANGELOG.md'
if (Test-Path $changelog) { Copy-Item $changelog (Join-Path $dstDir 'CHANGELOG.md') -Force }
Write-Log "copied to $dst"

# Патченный редактор ShareX: кладём все варианты рядом с exe и накладываем подходящий.
# Если ShareX запущен, файл занят — закрываем его и пробуем снова; установку не валим.
$dstPatches = Get-ChildItem $PSScriptRoot -Filter 'ShareX.ImageEditor-patched*.dll'
foreach ($p in $dstPatches) { Copy-Item $p.FullName (Join-Path $dstDir $p.Name) -Force }

try {
    $sharexExe = Join-Path $env:USERPROFILE 'scoop\apps\sharex\current\ShareX.exe'
    if (-not (Test-Path $sharexExe)) { $sharexExe = 'C:\Program Files\ShareX\ShareX.exe' }

    if (Test-Path $sharexExe) {
        $ver = (Get-Item $sharexExe).VersionInfo.ProductVersion
        $parts = $ver -split '[.+]'
        $mm = "$($parts[0]).$($parts[1])"

        $patched = Join-Path $PSScriptRoot "ShareX.ImageEditor-patched-$mm.dll"
        if (-not (Test-Path $patched)) { $patched = Join-Path $PSScriptRoot 'ShareX.ImageEditor-patched.dll' }

        if (Test-Path $patched) {
            $target = Join-Path (Split-Path $sharexExe) 'ShareX.ImageEditor.dll'
            if (Test-Path $target) {
                if (-not (Test-Path "$target.orig")) { Copy-Item $target "$target.orig" -Force }

                $done = $false
                for ($attempt = 0; $attempt -lt 2 -and -not $done; $attempt++) {
                    try {
                        Copy-Item $patched $target -Force
                        $done = $true
                    } catch {
                        Get-Process ShareX -ErrorAction SilentlyContinue | Stop-Process -Force
                        Start-Sleep -Milliseconds 800
                    }
                }

                if ($done) { Write-Log "sharex patched: $ver" }
                else { Write-Log "sharex patch deferred: $($ver) (will apply at ShotTool start)" }
            }
        } else {
            Write-Log "sharex $ver — no patch for this version"
        }
    } else {
        Write-Log 'sharex not found — patch skipped'
    }
} catch {
    Write-Log "sharex patch error: $($_.Exception.Message)"
}
# Скрипт для задачи перезапуска (без UAC).
$restart = @'
Get-Process ShotTool -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 800
Start-Process 'C:\Program Files\ShotTool\ShotTool.exe'
'@
[IO.File]::WriteAllText((Join-Path $dstDir 'restart-shottool.ps1'), $restart)

$user = "$env:USERDOMAIN\$env:USERNAME"
$ps = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Hours 0)

$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
try { $trigger.Delay = 'PT10S' } catch { }

Register-ScheduledTask -TaskName 'ShotTool' `
    -Action (New-ScheduledTaskAction -Execute $dst) `
    -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
Write-Log 'task ShotTool registered'

Register-ScheduledTask -TaskName 'RestartShotTool' `
    -Action (New-ScheduledTaskAction -Execute $ps -Argument '-NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\ShotTool\restart-shottool.ps1"') `
    -Principal $principal -Settings $settings -Force | Out-Null
Write-Log 'task RestartShotTool registered'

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
Write-Log "start menu shortcut: $lnkPath"

# Старый ярлык в профиле пользователя убираем, чтобы не было дубля.
$userLnk = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\ShotTool.lnk'
if (Test-Path $userLnk) { Remove-Item $userLnk -Force }

# Запускаем приложение через задачу Планировщика, а не дочерним процессом:
# иначе scoop-овский post_install с -Wait ждёт приложение и установка «зависает».
Start-ScheduledTask -TaskName 'ShotTool'
# Уведомления рисует отдельный NotifyHub (протокол notifyhub/1). Без него
# ShotTool работает, но ошибка отправки уведомлений попадёт в журнал.
if (-not (Test-Path -LiteralPath (Join-Path $env:LOCALAPPDATA 'NotifyHub\NotifyHub.exe'))) {
    Write-Log 'WARNING: NotifyHub is not installed; local notifications will be logged as errors'
}

Write-Log 'started via task'
'ShotTool installed to C:\Program Files\ShotTool'
