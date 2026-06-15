# Remodex Windows Companion

WinUI 3 companion shell for the local Remodex bridge.

This folder is intentionally local-first. The Windows bridge runtime runs inside Remodex Windows and does not require Node.js or the `phodex-bridge` scripts for the Windows companion experience.

The distributable build bundles the Codex app-server runtime as
`runtimes\codex-app-server.exe`. Leave the Codex endpoint setting empty to use
that bundled runtime; set an endpoint only when you want to connect to an
already-running `ws://` or `wss://` app-server.

## Local run

```powershell
dotnet build .\RemodexWindows\RemodexWindows.csproj -p:Platform=x64
.\RemodexWindows\bin\x64\Debug\net9.0-windows10.0.19041.0\win-x64\RemodexWindows.exe
```

## Publish for distribution

The release build is published as a self-contained unpackaged WinUI app. The
published folder includes the Windows App SDK runtime files needed by the app,
plus `runtimes\codex-app-server.exe`, so recipients do not need to install
Windows App Runtime or a separate Codex app-server binary.

```powershell
.\RemodexWindows\Packaging\publish.ps1
```

The script creates:

- `artifacts\RemodexWindows\win-x64\` - installable published folder
- `artifacts\RemodexWindows\RemodexWindows-win-x64.zip` - distributable archive

## Publish MSIX

The MSIX script reuses the self-contained publish output, creates a full-trust
desktop MSIX manifest, packages it with the Windows SDK `MakeAppx.exe`, and
signs it with either a supplied PFX or a generated current-user test
certificate.

```powershell
.\RemodexWindows\Packaging\publish-msix.ps1
```

The script creates:

- `artifacts\RemodexWindows\msix\RemodexWindows-win-x64.msix`
- `artifacts\RemodexWindows\msix\RemodexWindows-TestCertificate.cer` when a test certificate is used

For production signing:

```powershell
.\RemodexWindows\Packaging\publish-msix.ps1 -PfxPath .\certs\remodex-windows.pfx -PfxPassword "<password>"
```

For local test installs, import the generated `.cer` into a trusted certificate
store for the target user or machine before installing the `.msix`.

## Publish MSI

The MSI script reuses the self-contained publish output and builds a per-user
Windows Installer package with WiX Toolset. It installs to
`%LOCALAPPDATA%\Programs\RemodexWindows`, creates Start menu and desktop
shortcuts, and supports normal Apps & features uninstall.

Restore the local WiX tool once per checkout:

```powershell
dotnet tool restore
```

Build the MSI:

```powershell
.\RemodexWindows\Packaging\publish-msi.ps1
```

The script creates:

- `artifacts\RemodexWindows\msi\RemodexWindows-win-x64.msi`

## Install

After extracting the zip on the target machine:

```powershell
powershell.exe -ExecutionPolicy Bypass -File .\install.ps1
```

By default the installer copies the app to
`%LOCALAPPDATA%\Programs\RemodexWindows`, creates a Start menu shortcut, creates
a desktop shortcut, and registers Remodex Windows in the current user's Apps &
features uninstall list.

Useful options:

```powershell
powershell.exe -ExecutionPolicy Bypass -File .\install.ps1 -Launch
powershell.exe -ExecutionPolicy Bypass -File .\install.ps1 -NoDesktopShortcut
powershell.exe -ExecutionPolicy Bypass -File .\install.ps1 -InstallDir "$env:LOCALAPPDATA\Programs\RemodexWindows"
```

Uninstall:

```powershell
powershell.exe -ExecutionPolicy Bypass -File "$env:LOCALAPPDATA\Programs\RemodexWindows\uninstall.ps1"
```

## Verification

```powershell
dotnet test .\RemodexWindows.Tests\RemodexWindows.Tests.csproj
dotnet test .\RemodexWindows.UiTests\RemodexWindows.UiTests.csproj --filter "FullyQualifiedName~ShellStartsWithDashboardAndPrimaryNavigation|FullyQualifiedName~DarkThemeNavigationPaneIsNotWhite"
```
