param(
    [string]$Configuration = "Release",
    [string]$RuntimeIdentifier = "win-x64",
    [string]$OutputRoot,
    [string]$Version = "1.0.2",
    [string]$Manufacturer = "Remodex",
    [string]$UpgradeCode = "a8a0b296-fb26-4d2a-9d0f-43c6294a38c7",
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
$msiRoot = Join-Path $OutputRoot "msi"
$layoutDir = Join-Path $msiRoot "layout"
$sourceDir = Join-Path $msiRoot "wix"
$sourcePath = Join-Path $sourceDir "RemodexWindows.wxs"
$msiPath = Join-Path $msiRoot "RemodexWindows-$RuntimeIdentifier.msi"
$publishScript = Join-Path $packagingRoot "publish.ps1"

function ConvertTo-MsiVersion {
    param([Parameter(Mandatory = $true)][string]$Value)

    if ($Value -notmatch "^\d+\.\d+\.\d+$") {
        throw "MSI version must use three numeric components, for example 1.0.0."
    }

    return $Value
}

function New-ComponentId {
    param([Parameter(Mandatory = $true)][string]$RelativePath)

    $id = [System.IO.Path]::GetFileNameWithoutExtension($RelativePath)
    if ([string]::IsNullOrWhiteSpace($id)) {
        $id = "Component"
    }

    $id = [Regex]::Replace($id, "[^A-Za-z0-9_]", "_")
    if ($id.Length -gt 36) {
        $id = $id.Substring(0, 36).TrimEnd("_")
    }

    if ($id -notmatch "^[A-Za-z_]") {
        $id = "C_$id"
    }

    $sha1 = [System.Security.Cryptography.SHA1]::Create()
    try {
        $hash = [System.BitConverter]::ToString(
            $sha1.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($RelativePath))
        ).Replace("-", "").Substring(0, 12)
    } finally {
        $sha1.Dispose()
    }

    return "${id}_$hash"
}

function Escape-Xml {
    param([string]$Value)
    return [System.Security.SecurityElement]::Escape($Value)
}

function Get-RelativePath {
    param(
        [Parameter(Mandatory = $true)][string]$BasePath,
        [Parameter(Mandatory = $true)][string]$TargetPath
    )

    $baseUri = [Uri](([System.IO.Path]::GetFullPath($BasePath).TrimEnd("\") + "\"))
    $targetUri = [Uri]([System.IO.Path]::GetFullPath($TargetPath))
    return [Uri]::UnescapeDataString($baseUri.MakeRelativeUri($targetUri).ToString()).Replace("/", "\")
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

function Write-DirectoryTree {
    param(
        [Parameter(Mandatory = $true)][System.Xml.XmlWriter]$Writer,
        [Parameter(Mandatory = $true)][string]$RootPath,
        [Parameter(Mandatory = $true)][string]$DirectoryPath,
        [Parameter(Mandatory = $true)][string]$ComponentGroupId
    )

    foreach ($directory in Get-ChildItem -LiteralPath $DirectoryPath -Directory | Sort-Object Name) {
        $relativeDirectory = Get-RelativePath -BasePath $RootPath -TargetPath $directory.FullName
        $directoryId = "DIR_" + (New-ComponentId $relativeDirectory)
        $Writer.WriteStartElement("Directory")
        $Writer.WriteAttributeString("Id", $directoryId)
        $Writer.WriteAttributeString("Name", $directory.Name)
        Write-DirectoryTree -Writer $Writer -RootPath $RootPath -DirectoryPath $directory.FullName -ComponentGroupId $ComponentGroupId
        $Writer.WriteEndElement()
    }

    foreach ($file in Get-ChildItem -LiteralPath $DirectoryPath -File | Sort-Object Name) {
        if ($file.Name -in @("install.ps1", "uninstall.ps1")) {
            continue
        }

        $relativeFile = Get-RelativePath -BasePath $RootPath -TargetPath $file.FullName
        $componentId = New-ComponentId $relativeFile
        $fileId = "FILE_$componentId"
        $Writer.WriteStartElement("Component")
        $Writer.WriteAttributeString("Id", $componentId)
        $Writer.WriteAttributeString("Guid", "*")
        $Writer.WriteStartElement("File")
        $Writer.WriteAttributeString("Id", $fileId)
        $Writer.WriteAttributeString("Source", $file.FullName)
        $Writer.WriteAttributeString("KeyPath", "yes")
        $Writer.WriteEndElement()
        $Writer.WriteEndElement()
    }
}

function Write-ComponentRefs {
    param(
        [Parameter(Mandatory = $true)][System.Xml.XmlWriter]$Writer,
        [Parameter(Mandatory = $true)][string]$RootPath,
        [Parameter(Mandatory = $true)][string]$DirectoryPath
    )

    foreach ($directory in Get-ChildItem -LiteralPath $DirectoryPath -Directory | Sort-Object Name) {
        Write-ComponentRefs -Writer $Writer -RootPath $RootPath -DirectoryPath $directory.FullName
    }

    foreach ($file in Get-ChildItem -LiteralPath $DirectoryPath -File | Sort-Object Name) {
        if ($file.Name -in @("install.ps1", "uninstall.ps1")) {
            continue
        }

        $relativeFile = Get-RelativePath -BasePath $RootPath -TargetPath $file.FullName
        $Writer.WriteStartElement("ComponentRef")
        $Writer.WriteAttributeString("Id", (New-ComponentId $relativeFile))
        $Writer.WriteEndElement()
    }
}

$Version = ConvertTo-MsiVersion $Version

if (-not $SkipPublish) {
    & $publishScript -Configuration $Configuration -RuntimeIdentifier $RuntimeIdentifier -OutputRoot $OutputRoot
}

if (-not (Test-Path (Join-Path $publishDir "RemodexWindows.exe"))) {
    throw "Published app was not found at $publishDir. Run publish.ps1 first or omit -SkipPublish."
}

Get-Process RemodexWindows -ErrorAction SilentlyContinue | Stop-Process -Force

New-Item -ItemType Directory -Force -Path $msiRoot | Out-Null
New-Item -ItemType Directory -Force -Path $sourceDir | Out-Null
if (Test-Path $layoutDir) {
    Remove-Item -LiteralPath $layoutDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $layoutDir | Out-Null
Copy-PackageLayout -SourcePath $publishDir -DestinationPath $layoutDir

$settings = New-Object System.Xml.XmlWriterSettings
$settings.Indent = $true
$settings.Encoding = [System.Text.UTF8Encoding]::new($false)
$writer = [System.Xml.XmlWriter]::Create($sourcePath, $settings)
try {
    $writer.WriteStartDocument()
    $writer.WriteStartElement("Wix", "http://wixtoolset.org/schemas/v4/wxs")

    $writer.WriteStartElement("Package")
    $writer.WriteAttributeString("Name", "Remodex Windows")
    $writer.WriteAttributeString("Manufacturer", $Manufacturer)
    $writer.WriteAttributeString("Version", $Version)
    $writer.WriteAttributeString("UpgradeCode", $UpgradeCode)
    $writer.WriteAttributeString("Scope", "perUser")

    $writer.WriteStartElement("MajorUpgrade")
    $writer.WriteAttributeString("AllowSameVersionUpgrades", "yes")
    $writer.WriteAttributeString("DowngradeErrorMessage", "A newer version of Remodex Windows is already installed.")
    $writer.WriteEndElement()

    $writer.WriteStartElement("MediaTemplate")
    $writer.WriteAttributeString("EmbedCab", "yes")
    $writer.WriteAttributeString("CompressionLevel", "high")
    $writer.WriteEndElement()

    $writer.WriteStartElement("StandardDirectory")
    $writer.WriteAttributeString("Id", "LocalAppDataFolder")
    $writer.WriteStartElement("Directory")
    $writer.WriteAttributeString("Id", "ProgramsFolder")
    $writer.WriteAttributeString("Name", "Programs")
    $writer.WriteStartElement("Directory")
    $writer.WriteAttributeString("Id", "INSTALLFOLDER")
    $writer.WriteAttributeString("Name", "RemodexWindows")
    Write-DirectoryTree -Writer $writer -RootPath $layoutDir -DirectoryPath $layoutDir -ComponentGroupId "PublishedFiles"
    $writer.WriteEndElement()
    $writer.WriteEndElement()
    $writer.WriteEndElement()

    $writer.WriteStartElement("StandardDirectory")
    $writer.WriteAttributeString("Id", "ProgramMenuFolder")
    $writer.WriteStartElement("Directory")
    $writer.WriteAttributeString("Id", "ApplicationProgramsFolder")
    $writer.WriteAttributeString("Name", "Remodex")
    $writer.WriteEndElement()
    $writer.WriteEndElement()

    $writer.WriteStartElement("DirectoryRef")
    $writer.WriteAttributeString("Id", "ApplicationProgramsFolder")
    $writer.WriteStartElement("Component")
    $writer.WriteAttributeString("Id", "StartMenuShortcutComponent")
    $writer.WriteAttributeString("Guid", "*")
    $writer.WriteStartElement("Shortcut")
    $writer.WriteAttributeString("Id", "StartMenuShortcut")
    $writer.WriteAttributeString("Name", "Remodex")
    $writer.WriteAttributeString("Description", "Remodex Windows")
    $writer.WriteAttributeString("Target", "[INSTALLFOLDER]RemodexWindows.exe")
    $writer.WriteAttributeString("WorkingDirectory", "INSTALLFOLDER")
    $writer.WriteEndElement()
    $writer.WriteStartElement("RemoveFolder")
    $writer.WriteAttributeString("Id", "RemoveApplicationProgramsFolder")
    $writer.WriteAttributeString("On", "uninstall")
    $writer.WriteEndElement()
    $writer.WriteStartElement("RegistryValue")
    $writer.WriteAttributeString("Root", "HKCU")
    $writer.WriteAttributeString("Key", "Software\Remodex\RemodexWindows")
    $writer.WriteAttributeString("Name", "StartMenuShortcut")
    $writer.WriteAttributeString("Type", "integer")
    $writer.WriteAttributeString("Value", "1")
    $writer.WriteAttributeString("KeyPath", "yes")
    $writer.WriteEndElement()
    $writer.WriteEndElement()
    $writer.WriteEndElement()

    $writer.WriteStartElement("StandardDirectory")
    $writer.WriteAttributeString("Id", "DesktopFolder")
    $writer.WriteStartElement("Component")
    $writer.WriteAttributeString("Id", "DesktopShortcutComponent")
    $writer.WriteAttributeString("Guid", "*")
    $writer.WriteStartElement("Shortcut")
    $writer.WriteAttributeString("Id", "DesktopShortcut")
    $writer.WriteAttributeString("Name", "Remodex")
    $writer.WriteAttributeString("Description", "Remodex Windows")
    $writer.WriteAttributeString("Target", "[INSTALLFOLDER]RemodexWindows.exe")
    $writer.WriteAttributeString("WorkingDirectory", "INSTALLFOLDER")
    $writer.WriteEndElement()
    $writer.WriteStartElement("RegistryValue")
    $writer.WriteAttributeString("Root", "HKCU")
    $writer.WriteAttributeString("Key", "Software\Remodex\RemodexWindows")
    $writer.WriteAttributeString("Name", "DesktopShortcut")
    $writer.WriteAttributeString("Type", "integer")
    $writer.WriteAttributeString("Value", "1")
    $writer.WriteAttributeString("KeyPath", "yes")
    $writer.WriteEndElement()
    $writer.WriteEndElement()
    $writer.WriteEndElement()

    $writer.WriteStartElement("Feature")
    $writer.WriteAttributeString("Id", "MainFeature")
    $writer.WriteAttributeString("Title", "Remodex Windows")
    $writer.WriteAttributeString("Level", "1")
    $writer.WriteStartElement("ComponentGroupRef")
    $writer.WriteAttributeString("Id", "PublishedFiles")
    $writer.WriteEndElement()
    $writer.WriteStartElement("ComponentRef")
    $writer.WriteAttributeString("Id", "StartMenuShortcutComponent")
    $writer.WriteEndElement()
    $writer.WriteStartElement("ComponentRef")
    $writer.WriteAttributeString("Id", "DesktopShortcutComponent")
    $writer.WriteEndElement()
    $writer.WriteEndElement()

    $writer.WriteStartElement("ComponentGroup")
    $writer.WriteAttributeString("Id", "PublishedFiles")
    Write-ComponentRefs -Writer $writer -RootPath $layoutDir -DirectoryPath $layoutDir
    $writer.WriteEndElement()

    $writer.WriteEndElement()
    $writer.WriteEndElement()
    $writer.WriteEndDocument()
} finally {
    $writer.Dispose()
}

if (Test-Path $msiPath) {
    Remove-Item -LiteralPath $msiPath -Force
}

dotnet wix build $sourcePath -arch x64 -out $msiPath -pdbtype none

if (-not $KeepLayout) {
    Remove-Item -LiteralPath $layoutDir -Recurse -Force
}

Write-Host "Created MSI package $msiPath"
