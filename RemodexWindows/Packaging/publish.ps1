param(
    [string]$Configuration = "Release",
    [string]$RuntimeIdentifier = "win-x64",
    [string]$OutputRoot
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = "Stop"

$packagingRoot = Split-Path -Parent $PSCommandPath
$projectRoot = Split-Path -Parent $packagingRoot
$repoRoot = Split-Path -Parent $projectRoot

if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $OutputRoot = Join-Path $repoRoot "artifacts\RemodexWindows"
}

$publishDir = Join-Path $OutputRoot $RuntimeIdentifier
$zipPath = Join-Path $OutputRoot "RemodexWindows-$RuntimeIdentifier.zip"
$projectPath = Join-Path $projectRoot "RemodexWindows.csproj"
$appServerPath = Join-Path $projectRoot "codex-app-server-x86_64-pc-windows-msvc.exe"

if (-not (Test-Path $appServerPath)) {
    throw "Bundled app-server binary is missing: $appServerPath. Copy it into RemodexWindows before building release packages."
}

New-Item -ItemType Directory -Force -Path $OutputRoot | Out-Null
if (Test-Path $publishDir) {
    Remove-Item -LiteralPath $publishDir -Recurse -Force
}

dotnet publish $projectPath `
    -c $Configuration `
    -p:Platform=x64 `
    -r $RuntimeIdentifier `
    --self-contained true `
    -p:WindowsAppSDKSelfContained=true `
    -p:PublishSingleFile=false `
    -p:PublishTrimmed=false `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $publishDir

$buildOutputDir = Join-Path $projectRoot "bin\x64\$Configuration\net9.0-windows10.0.19041.0\$RuntimeIdentifier"
$winuiResourcePaths = @(
    "App.xbf",
    "MainWindow.xbf",
    "RemodexWindows.pri",
    "Pages",
    "Styles"
)

foreach ($relativePath in $winuiResourcePaths) {
    $sourcePath = Join-Path $buildOutputDir $relativePath
    $destinationPath = Join-Path $publishDir $relativePath
    if (-not (Test-Path $sourcePath)) {
        throw "Expected WinUI publish resource is missing: $sourcePath"
    }

    if (Test-Path $destinationPath) {
        Remove-Item -LiteralPath $destinationPath -Recurse -Force
    }

    Copy-Item -LiteralPath $sourcePath -Destination $destinationPath -Recurse -Force
}

Copy-Item -LiteralPath (Join-Path $packagingRoot "install.ps1") -Destination $publishDir -Force
Copy-Item -LiteralPath (Join-Path $packagingRoot "uninstall.ps1") -Destination $publishDir -Force

$publishedAppServerPath = Join-Path $publishDir "runtimes\codex-app-server.exe"
if (-not (Test-Path $publishedAppServerPath)) {
    throw "Published app-server binary is missing: $publishedAppServerPath"
}

if (Test-Path $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}

Compress-Archive -Path (Join-Path $publishDir "*") -DestinationPath $zipPath -Force

Write-Host "Published Remodex Windows to $publishDir"
Write-Host "Created distributable archive $zipPath"
