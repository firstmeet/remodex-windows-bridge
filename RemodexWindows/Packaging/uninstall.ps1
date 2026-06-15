param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA "Programs\RemodexWindows")
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = "Stop"

$installDirFull = [System.IO.Path]::GetFullPath($InstallDir).TrimEnd("\")
$startMenuShortcut = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\Remodex\Remodex.lnk"
$startMenuDir = Split-Path -Parent $startMenuShortcut
$desktopShortcut = Join-Path ([Environment]::GetFolderPath("DesktopDirectory")) "Remodex.lnk"
$uninstallKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\RemodexWindows"

Get-Process RemodexWindows -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($installDirFull, [System.StringComparison]::OrdinalIgnoreCase) } |
    Stop-Process -Force

Remove-Item -LiteralPath $startMenuShortcut -Force -ErrorAction SilentlyContinue
if ((Test-Path $startMenuDir) -and -not (Get-ChildItem -LiteralPath $startMenuDir -Force -ErrorAction SilentlyContinue)) {
    Remove-Item -LiteralPath $startMenuDir -Force -ErrorAction SilentlyContinue
}

Remove-Item -LiteralPath $desktopShortcut -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $uninstallKey -Recurse -Force -ErrorAction SilentlyContinue

$currentScript = if ($PSCommandPath) { [System.IO.Path]::GetFullPath($PSCommandPath) } else { "" }
$scriptInInstallDir = $currentScript.StartsWith($installDirFull, [System.StringComparison]::OrdinalIgnoreCase)

if ($scriptInInstallDir) {
    $cleanupScript = Join-Path $env:TEMP ("RemodexWindows-uninstall-" + [Guid]::NewGuid().ToString("N") + ".ps1")
    @"
Start-Sleep -Seconds 2
Remove-Item -LiteralPath '$($installDirFull.Replace("'", "''"))' -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath '$($cleanupScript.Replace("'", "''"))' -Force -ErrorAction SilentlyContinue
"@ | Set-Content -LiteralPath $cleanupScript -Encoding UTF8
    Start-Process powershell.exe -ArgumentList "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", $cleanupScript -WindowStyle Hidden
} elseif (Test-Path $installDirFull) {
    Remove-Item -LiteralPath $installDirFull -Recurse -Force
}

Write-Host "Remodex Windows uninstalled."
