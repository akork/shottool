# Удаление ShotTool: останавливает приложение, убирает задачи Планировщика и папку установки.
# Запускается от администратора (при удалении через Scoop — с UAC).
$ErrorActionPreference = 'SilentlyContinue'
$log = Join-Path $env:TEMP 'ShotTool-install.log'
function Write-Log([string]$m) { "$(Get-Date -Format 'HH:mm:ss')  $m" | Out-File $log -Append -Encoding utf8 }

Get-Process ShotTool | Stop-Process -Force
Start-Sleep -Milliseconds 600
Unregister-ScheduledTask -TaskName 'ShotTool' -Confirm:$false
Unregister-ScheduledTask -TaskName 'RestartShotTool' -Confirm:$false
Write-Log 'tasks removed'
Remove-Item (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\ShotTool.lnk') -Force
Remove-Item (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\ShotTool.lnk') -Force
Write-Log 'shortcuts removed'
Remove-Item 'C:\Program Files\ShotTool' -Recurse -Force
Write-Log 'files removed'
'ShotTool removed'
