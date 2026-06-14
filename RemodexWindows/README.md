# Remodex Windows Companion

WinUI 3 companion shell for the local Remodex bridge.

This folder is intentionally local-first. The Windows bridge runtime runs inside Remodex Windows and does not require Node.js or the `phodex-bridge` scripts for the Windows companion experience.

## Local run

```powershell
dotnet build .\RemodexWindows\RemodexWindows.csproj -p:Platform=x64
.\RemodexWindows\bin\x64\Debug\net9.0-windows10.0.19041.0\win-x64\RemodexWindows.exe
```

The app is currently unpackaged so local development can build and launch the executable directly.

## Verification

```powershell
dotnet test .\RemodexWindows.Tests\RemodexWindows.Tests.csproj
dotnet test .\RemodexWindows.UiTests\RemodexWindows.UiTests.csproj --filter "FullyQualifiedName~ShellStartsWithDashboardAndPrimaryNavigation|FullyQualifiedName~DarkThemeNavigationPaneIsNotWhite"
```
