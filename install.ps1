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
# CHANGELOG рядом с exe: его открывает пункт меню «Версия …».
$changelog = Join-Path $PSScriptRoot 'CHANGELOG.md'
if (Test-Path $changelog) { Copy-Item $changelog (Join-Path $dstDir 'CHANGELOG.md') -Force }
Write-Log "copied to $dst"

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

# Запускаем приложение через задачу Планировщика, а не дочерним процессом:
# иначе scoop-овский post_install с -Wait ждёт приложение и установка «зависает».
Start-ScheduledTask -TaskName 'ShotTool'
Write-Log 'started via task'
'ShotTool installed to C:\Program Files\ShotTool'
