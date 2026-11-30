param(
    [string]$Version = '',
    [switch]$UpdateManifest
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
if (-not $Version) { $Version = (Get-Content (Join-Path $root 'VERSION') -Raw).Trim() }

$dist = Join-Path $root 'dist'
$pkg = Join-Path $dist "ShotTool-$Version"
Remove-Item $dist -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $pkg | Out-Null

# Сборка через штатный компилятор .NET Framework (есть в любой Windows).
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "csc.exe not found: $csc" }
& $csc /nologo /target:winexe /out:"$pkg\ShotTool.exe" /r:System.Windows.Forms.dll /r:System.Drawing.dll (Join-Path $root 'ShotTool.cs')
if ($LASTEXITCODE -ne 0) { throw "compile failed: $LASTEXITCODE" }

Copy-Item (Join-Path $root 'install.ps1') $pkg
Copy-Item (Join-Path $root 'uninstall.ps1') $pkg

$zip = Join-Path $dist "ShotTool-$Version.zip"
Compress-Archive -Path (Join-Path $pkg '*') -DestinationPath $zip -Force
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()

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
