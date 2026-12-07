# Builds the release installer: dist\LMonitor-<version>-win-x64.exe (self-contained, single file) + .sha256.
#   powershell -ExecutionPolicy Bypass -File build-release.ps1
param([string]$Out = (Join-Path $PSScriptRoot 'dist'))
$ErrorActionPreference = 'Stop'

$csproj = Join-Path $PSScriptRoot 'src\LMonitor.csproj'
[xml]$proj = Get-Content $csproj -Raw -Encoding UTF8
$version = @($proj.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })[0]
if (-not $version) { throw "No <Version> in $csproj" }

$publish = Join-Path ([IO.Path]::GetTempPath()) "lmonitor-publish-$version"
Remove-Item $publish -Recurse -Force -ErrorAction SilentlyContinue

dotnet publish $csproj -c Release -o $publish -nologo `
    -p:SelfContained=true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

New-Item -ItemType Directory -Force $Out | Out-Null
$name = "LMonitor-$version-win-x64.exe"
$exe = Join-Path $Out $name
Copy-Item (Join-Path $publish 'LMonitor.exe') $exe -Force
$hash = (Get-FileHash $exe -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path "$exe.sha256" -Value "$hash  $name" -Encoding ascii -NoNewline

$mb = [math]::Round((Get-Item $exe).Length / 1MB, 1)
Write-Host "Built $exe ($mb MB)"
Write-Host "SHA256 $hash"
