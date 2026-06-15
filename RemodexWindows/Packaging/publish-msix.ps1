param(
    [string]$Configuration = "Release",
    [string]$RuntimeIdentifier = "win-x64",
    [string]$OutputRoot,
    [string]$PackageName = "Remodex.Windows",
    [string]$Publisher = "CN=RemodexWindows",
    [string]$PublisherDisplayName = "Remodex",
    [string]$Version = "1.0.2.0",
    [string]$PfxPath = "",
    [string]$PfxPassword = "",
    [switch]$SkipPublish,
    [switch]$KeepLayout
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
$msixRoot = Join-Path $OutputRoot "msix"
$layoutDir = Join-Path $msixRoot "layout"
$msixPath = Join-Path $msixRoot "RemodexWindows-$RuntimeIdentifier.msix"
$certificatePath = Join-Path $msixRoot "RemodexWindows-TestCertificate.cer"
$publishScript = Join-Path $packagingRoot "publish.ps1"

function Find-WindowsSdkTool {
    param([Parameter(Mandatory = $true)][string]$ToolName)

    $sdkBinRoot = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\bin"
    $tool = Get-ChildItem $sdkBinRoot -Recurse -Filter $ToolName -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match "\\x64\\$([regex]::Escape($ToolName))$" } |
        Sort-Object FullName -Descending |
        Select-Object -First 1

    if ($tool) {
        return $tool.FullName
    }

    $command = Get-Command $ToolName -ErrorAction SilentlyContinue
    if ($command) {
        return $command.Source
    }

    throw "$ToolName was not found. Install the Windows SDK before building an MSIX package."
}

function ConvertTo-MsixVersion {
    param([Parameter(Mandatory = $true)][string]$Value)

    if ($Value -notmatch "^\d+\.\d+\.\d+\.\d+$") {
        throw "MSIX version must use four numeric components, for example 1.0.0.0."
    }

    return $Value
}

function Escape-Xml {
    param([string]$Value)
    return [System.Security.SecurityElement]::Escape($Value)
}

function New-LogoAsset {
    param(
        [Parameter(Mandatory = $true)][string]$SourcePath,
        [Parameter(Mandatory = $true)][string]$DestinationPath,
        [Parameter(Mandatory = $true)][int]$Size
    )

    Add-Type -AssemblyName System.Drawing
    $source = [System.Drawing.Image]::FromFile($SourcePath)
    try {
        $side = [Math]::Min($source.Width, $source.Height)
        $left = [int](($source.Width - $side) / 2)
        $top = [int](($source.Height - $side) / 2)
        $bitmap = New-Object System.Drawing.Bitmap $Size, $Size
        try {
            $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
            try {
                $graphics.Clear([System.Drawing.Color]::Transparent)
                $graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
                $graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
                $sourceRect = New-Object System.Drawing.Rectangle $left, $top, $side, $side
                $targetRect = New-Object System.Drawing.Rectangle 0, 0, $Size, $Size
                $graphics.DrawImage($source, $targetRect, $sourceRect, [System.Drawing.GraphicsUnit]::Pixel)
            } finally {
                $graphics.Dispose()
            }

            $bitmap.Save($DestinationPath, [System.Drawing.Imaging.ImageFormat]::Png)
        } finally {
            $bitmap.Dispose()
        }
    } finally {
        $source.Dispose()
    }
}

function Get-CodeSigningCertificate {
    param([Parameter(Mandatory = $true)][string]$Subject)

    $cert = Get-ChildItem Cert:\CurrentUser\My |
        Where-Object { $_.Subject -eq $Subject -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date) } |
        Sort-Object NotAfter -Descending |
        Select-Object -First 1

    if ($cert) {
        return $cert
    }

    return New-SelfSignedCertificate `
        -Type Custom `
        -Subject $Subject `
        -FriendlyName "Remodex Windows MSIX Test Certificate" `
        -KeyUsage DigitalSignature `
        -CertStoreLocation "Cert:\CurrentUser\My" `
        -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}")
}

function Copy-PackageLayout {
    param(
        [Parameter(Mandatory = $true)][string]$SourcePath,
        [Parameter(Mandatory = $true)][string]$DestinationPath
    )

    $attempt = 0
    while ($true) {
        try {
            Copy-Item -Path (Join-Path $SourcePath "*") -Destination $DestinationPath -Recurse -Force
            return
        } catch [System.IO.IOException] {
            $attempt++
            if ($attempt -ge 5) {
                throw
            }

            Start-Sleep -Seconds 2
        }
    }
}

$Version = ConvertTo-MsixVersion $Version
$makeAppx = Find-WindowsSdkTool "MakeAppx.exe"
$signTool = Find-WindowsSdkTool "SignTool.exe"

New-Item -ItemType Directory -Force -Path $msixRoot | Out-Null

if (-not $SkipPublish) {
    & $publishScript -Configuration $Configuration -RuntimeIdentifier $RuntimeIdentifier -OutputRoot $OutputRoot
}

if (-not (Test-Path (Join-Path $publishDir "RemodexWindows.exe"))) {
    throw "Published app was not found at $publishDir. Run publish.ps1 first or omit -SkipPublish."
}

if (Test-Path $layoutDir) {
    Remove-Item -LiteralPath $layoutDir -Recurse -Force
}

New-Item -ItemType Directory -Force -Path $layoutDir | Out-Null
Get-Process RemodexWindows -ErrorAction SilentlyContinue | Stop-Process -Force
Copy-PackageLayout -SourcePath $publishDir -DestinationPath $layoutDir
Remove-Item -LiteralPath (Join-Path $layoutDir "install.ps1") -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath (Join-Path $layoutDir "uninstall.ps1") -Force -ErrorAction SilentlyContinue

$assetsDir = Join-Path $layoutDir "Assets"
New-Item -ItemType Directory -Force -Path $assetsDir | Out-Null
$sourceLogo = Join-Path $repoRoot "assets\remodex-og.png"
if (-not (Test-Path $sourceLogo)) {
    throw "MSIX logo source is missing: $sourceLogo"
}

New-LogoAsset -SourcePath $sourceLogo -DestinationPath (Join-Path $assetsDir "Square44x44Logo.png") -Size 44
New-LogoAsset -SourcePath $sourceLogo -DestinationPath (Join-Path $assetsDir "Square150x150Logo.png") -Size 150
New-LogoAsset -SourcePath $sourceLogo -DestinationPath (Join-Path $assetsDir "StoreLogo.png") -Size 50

$manifestPath = Join-Path $layoutDir "AppxManifest.xml"
$manifest = @"
<?xml version="1.0" encoding="utf-8"?>
<Package
  xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
  xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10"
  xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities"
  IgnorableNamespaces="uap rescap">
  <Identity
    Name="$(Escape-Xml $PackageName)"
    Publisher="$(Escape-Xml $Publisher)"
    Version="$(Escape-Xml $Version)"
    ProcessorArchitecture="x64" />
  <Properties>
    <DisplayName>Remodex Windows</DisplayName>
    <PublisherDisplayName>$(Escape-Xml $PublisherDisplayName)</PublisherDisplayName>
    <Logo>Assets\StoreLogo.png</Logo>
  </Properties>
  <Dependencies>
    <TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.17763.0" MaxVersionTested="10.0.26200.0" />
  </Dependencies>
  <Resources>
    <Resource Language="en-us" />
  </Resources>
  <Applications>
    <Application Id="RemodexWindows" Executable="RemodexWindows.exe" EntryPoint="Windows.FullTrustApplication">
      <uap:VisualElements
        DisplayName="Remodex"
        Description="Remodex Windows companion"
        BackgroundColor="transparent"
        Square44x44Logo="Assets\Square44x44Logo.png"
        Square150x150Logo="Assets\Square150x150Logo.png" />
    </Application>
  </Applications>
  <Capabilities>
    <rescap:Capability Name="runFullTrust" />
  </Capabilities>
</Package>
"@

Set-Content -LiteralPath $manifestPath -Value $manifest -Encoding UTF8

if (Test-Path $msixPath) {
    Remove-Item -LiteralPath $msixPath -Force
}

& $makeAppx pack /d $layoutDir /p $msixPath /overwrite
if ($LASTEXITCODE -ne 0) {
    throw "MakeAppx failed with exit code $LASTEXITCODE."
}

if (-not [string]::IsNullOrWhiteSpace($PfxPath)) {
    $resolvedPfxPath = [System.IO.Path]::GetFullPath($PfxPath)
    if (-not (Test-Path $resolvedPfxPath)) {
        throw "PFX file was not found: $resolvedPfxPath"
    }

    if ([string]::IsNullOrEmpty($PfxPassword)) {
        & $signTool sign /fd SHA256 /f $resolvedPfxPath $msixPath
    } else {
        & $signTool sign /fd SHA256 /f $resolvedPfxPath /p $PfxPassword $msixPath
    }
} else {
    $certificate = Get-CodeSigningCertificate -Subject $Publisher
    Export-Certificate -Cert $certificate -FilePath $certificatePath -Force | Out-Null
    & $signTool sign /fd SHA256 /sha1 $certificate.Thumbprint $msixPath
}

if ($LASTEXITCODE -ne 0) {
    throw "SignTool failed with exit code $LASTEXITCODE."
}

& $signTool verify /pa $msixPath
if ($LASTEXITCODE -ne 0) {
    Write-Warning "SignTool verification reported exit code $LASTEXITCODE. A test certificate may need to be trusted before install."
}

if (-not $KeepLayout) {
    Remove-Item -LiteralPath $layoutDir -Recurse -Force
}

Write-Host "Created MSIX package $msixPath"
if (Test-Path $certificatePath) {
    Write-Host "Exported test certificate $certificatePath"
}
