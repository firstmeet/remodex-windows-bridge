param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA "Programs\RemodexWindows"),
    [switch]$NoDesktopShortcut,
    [switch]$Launch
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = "Stop"

$sourceDir = Split-Path -Parent $PSCommandPath
$sourceExe = Join-Path $sourceDir "RemodexWindows.exe"
if (-not (Test-Path $sourceExe)) {
    throw "Run install.ps1 from a published Remodex Windows folder that contains RemodexWindows.exe."
}

$installDirFull = [System.IO.Path]::GetFullPath($InstallDir).TrimEnd("\")
$sourceDirFull = [System.IO.Path]::GetFullPath($sourceDir).TrimEnd("\")

Get-Process RemodexWindows -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($installDirFull, [System.StringComparison]::OrdinalIgnoreCase) } |
    Stop-Process -Force

if (-not [string]::Equals($sourceDirFull, $installDirFull, [System.StringComparison]::OrdinalIgnoreCase)) {
    New-Item -ItemType Directory -Force -Path $installDirFull | Out-Null
    Copy-Item -Path (Join-Path $sourceDir "*") -Destination $installDirFull -Recurse -Force
}

$targetExe = Join-Path $installDirFull "RemodexWindows.exe"
$targetUninstall = Join-Path $installDirFull "uninstall.ps1"
$startMenuDir = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\Remodex"
$startMenuShortcut = Join-Path $startMenuDir "Remodex.lnk"
$desktopShortcut = Join-Path ([Environment]::GetFolderPath("DesktopDirectory")) "Remodex.lnk"

function New-RemodexShortcut {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$TargetPath,
        [string]$WorkingDirectory
    )

    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($Path)
    $shortcut.TargetPath = $TargetPath
    $shortcut.WorkingDirectory = $WorkingDirectory
    $shortcut.IconLocation = "$TargetPath,0"
    $shortcut.Description = "Remodex Windows"
    $shortcut.Save()
}

New-Item -ItemType Directory -Force -Path $startMenuDir | Out-Null
New-RemodexShortcut -Path $startMenuShortcut -TargetPath $targetExe -WorkingDirectory $installDirFull

if (-not $NoDesktopShortcut) {
    New-RemodexShortcut -Path $desktopShortcut -TargetPath $targetExe -WorkingDirectory $installDirFull
}

$version = (Get-Item $targetExe).VersionInfo.ProductVersion
if ([string]::IsNullOrWhiteSpace($version)) {
    $version = "dev"
}

$uninstallKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\RemodexWindows"
$uninstallCommand = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$targetUninstall`" -InstallDir `"$installDirFull`""
New-Item -Path $uninstallKey -Force | Out-Null
New-ItemProperty -Path $uninstallKey -Name "DisplayName" -Value "Remodex Windows" -PropertyType String -Force | Out-Null
New-ItemProperty -Path $uninstallKey -Name "DisplayVersion" -Value $version -PropertyType String -Force | Out-Null
New-ItemProperty -Path $uninstallKey -Name "Publisher" -Value "Remodex" -PropertyType String -Force | Out-Null
New-ItemProperty -Path $uninstallKey -Name "InstallLocation" -Value $installDirFull -PropertyType String -Force | Out-Null
New-ItemProperty -Path $uninstallKey -Name "DisplayIcon" -Value $targetExe -PropertyType String -Force | Out-Null
New-ItemProperty -Path $uninstallKey -Name "UninstallString" -Value $uninstallCommand -PropertyType String -Force | Out-Null
New-ItemProperty -Path $uninstallKey -Name "NoModify" -Value 1 -PropertyType DWord -Force | Out-Null
New-ItemProperty -Path $uninstallKey -Name "NoRepair" -Value 1 -PropertyType DWord -Force | Out-Null

if ($Launch) {
    Start-Process -FilePath $targetExe -WorkingDirectory $installDirFull
}

Write-Host "Remodex Windows installed to $installDirFull"
Write-Host "Start menu shortcut created at $startMenuShortcut"
