param(
    [string]$Version = '',
    [switch]$UpdateManifest,
    [switch]$Deploy
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
if (-not $Version) { $Version = (Get-Content (Join-Path $root 'VERSION') -Raw).Trim() }
$build = (Get-Content (Join-Path $root 'BUILD') -Raw).Trim()
$display = if ($build -and $build -ne '0') { "$Version-dev.$build" } else { $Version }

$dist = Join-Path $root 'dist'
$pkg = Join-Path $dist "ShotTool-$Version"
Remove-Item $dist -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $pkg | Out-Null

# Версия для меню трея: атрибут сборки, чтобы не править исходник.
$asm = Join-Path $pkg 'AssemblyInfo.cs'
"[assembly: System.Reflection.AssemblyInformationalVersion(`"$display`")]" |
    Set-Content $asm -Encoding utf8

# Сборка через штатный компилятор .NET Framework (есть в любой Windows).
# UIAutomationClient/Types и WindowsBase нужны для снимка области страницы браузера.
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "csc.exe not found: $csc" }
$uiaRefs = @()
foreach ($dll in @('UIAutomationClient', 'UIAutomationTypes', 'WindowsBase')) {
    $path = Get-ChildItem "C:\Windows\Microsoft.NET\assembly\GAC_MSIL\$dll" -Recurse -Filter "$dll.dll" |
        Select-Object -First 1 -ExpandProperty FullName
    if (-not $path) { throw "$dll.dll not found in GAC" }
    $uiaRefs += "/r:$path"
}
$manifest = Join-Path $root 'ShotTool.manifest'
& $csc /nologo /target:winexe /out:"$pkg\ShotTool.exe" /r:System.Windows.Forms.dll /r:System.Drawing.dll `
    /win32manifest:$manifest /win32icon:"$root\ShotTool.ico" /resource:"$root\ShotTool.ico" @uiaRefs (Join-Path $root 'ShotTool.cs') (Join-Path $root 'DualList.cs') (Join-Path $root 'Touchpad.cs') (Join-Path $root 'Commands.cs') (Join-Path $root 'ShareXPatch.cs') $asm
if ($LASTEXITCODE -ne 0) { throw "compile failed: $LASTEXITCODE" }
Remove-Item $asm -Force

Copy-Item (Join-Path $root 'install.ps1') $pkg
# Патченный редактор ShareX едет вместе с ShotTool.
Get-ChildItem 'C:\Users\ak\harness\sharex-patch' -Filter 'ShareX.ImageEditor-patched*.dll' -ErrorAction SilentlyContinue |
    ForEach-Object { Copy-Item $_.FullName (Join-Path $pkg $_.Name) -Force }
Copy-Item (Join-Path $root 'uninstall.ps1') $pkg
Copy-Item (Join-Path $root 'CHANGELOG.md') $pkg

$zip = Join-Path $dist "ShotTool-$Version.zip"
Compress-Archive -Path (Join-Path $pkg '*') -DestinationPath $zip -Force
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()

"Version: $display"
"Built  : $zip"
"SHA256 : $hash"

if ($UpdateManifest) {
    $manifestPath = Join-Path $root 'bucket\shottool.json'
    $m = Get-Content $manifestPath -Raw | ConvertFrom-Json
    $m.version = $Version
    $m.url = "https://github.com/akork/shottool/releases/download/v$Version/ShotTool-$Version.zip"
    $m.hash = "sha256:$hash"
    $m | ConvertTo-Json -Depth 10 | Set-Content $manifestPath -Encoding UTF8
    "Manifest: $manifestPath"
}

if ($Deploy) {
    # Кладём exe в staging и запускаем задачу DeployShotTool — установка без UAC.
    $stage = Join-Path $env:TEMP 'shottool'
    New-Item -ItemType Directory -Force $stage | Out-Null
    Copy-Item (Join-Path $pkg 'ShotTool.exe') (Join-Path $stage 'ShotTool.exe') -Force
    Get-ChildItem $pkg -Filter 'ShareX.ImageEditor-patched*.dll' | ForEach-Object { Copy-Item $_.FullName (Join-Path $stage $_.Name) -Force }
    Start-Process 'schtasks.exe' -ArgumentList '/Run','/TN','DeployShotTool' -Wait
    "Deployed via DeployShotTool"
}