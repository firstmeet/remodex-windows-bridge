# FILE: run-local-remodex.ps1
# Purpose: Starts a local relay plus the public bridge from native Windows PowerShell.
# Layer: developer utility
# Exports: none
# Depends on: node, npm, relay/server.js, phodex-bridge/bin/remodex.js

[CmdletBinding()]
param(
  [string]$Hostname = $env:RELAY_HOSTNAME,
  [string]$RelayUrl = $env:RELAY_URL,
  [string]$BindHost = $(if ($env:RELAY_BIND_HOST) { $env:RELAY_BIND_HOST } else { "0.0.0.0" }),
  [int]$Port = $(if ($env:RELAY_PORT) { [int]$env:RELAY_PORT } else { 9000 })
)

$ErrorActionPreference = "Stop"

$RootDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$BridgeDir = Join-Path $RootDir "phodex-bridge"
$RelayDir = Join-Path $RootDir "relay"
$RelayServerModule = Join-Path $RelayDir "server.js"
$RelayProcess = $null
$BridgeProcess = $null

function Write-LocalLog {
  param([string]$Message)
  Write-Host "[run-local-remodex] $Message"
}

function Stop-ChildProcess {
  param([System.Diagnostics.Process]$Process)
  if ($null -eq $Process -or $Process.HasExited) {
    return
  }

  try {
    Stop-Process -Id $Process.Id -Force -ErrorAction SilentlyContinue
    $Process.WaitForExit(5000) | Out-Null
  } catch {
    # Best-effort cleanup during Ctrl+C or terminal shutdown.
  }
}

function Require-Command {
  param([string]$Name)
  if (-not (Get-Command $Name -ErrorAction SilentlyContinue)) {
    throw "Missing required command: $Name"
  }
}

function Assert-NodeVersion {
  $nodeVersion = (& node -p "process.versions.node").Trim()
  if (-not $nodeVersion) {
    throw "Unable to determine the installed Node.js version."
  }

  $major = [int]($nodeVersion.Split(".")[0])
  if ($major -lt 18) {
    throw "Please use Node.js 18 or newer."
  }
}

function Get-DefaultHostname {
  param([string]$RequestedHostname)
  if ($RequestedHostname) {
    return $RequestedHostname
  }

  $activeAddresses = Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
    Where-Object {
      $_.IPAddress -and
      $_.IPAddress -notlike "169.254.*" -and
      $_.IPAddress -ne "127.0.0.1" -and
      $_.PrefixOrigin -ne "WellKnown"
    } |
    Select-Object -ExpandProperty IPAddress -First 1

  if ($activeAddresses) {
    return $activeAddresses
  }

  $machineName = [System.Net.Dns]::GetHostName()
  if ($machineName) {
    return $machineName
  }

  return "localhost"
}

function Get-HealthcheckHost {
  param([string]$RelayBindHost)
  if (-not $RelayBindHost -or $RelayBindHost -eq "0.0.0.0") {
    return "127.0.0.1"
  }
  if ($RelayBindHost -eq "::") {
    return "[::1]"
  }
  return $RelayBindHost
}

function Test-PackageDependenciesInstalled {
  param([string]$PackageDir)
  $script = @'
const { createRequire } = require("node:module");
const fs = require("node:fs");
const path = require("node:path");

const packageDir = process.argv[1];
const packageJsonPath = path.join(packageDir, "package.json");
if (!fs.existsSync(packageJsonPath)) {
  process.exit(1);
}

const pkg = JSON.parse(fs.readFileSync(packageJsonPath, "utf8"));
const dependencyNames = Object.keys(pkg.dependencies || {});
const requireFromPackage = createRequire(packageJsonPath);

for (const dependencyName of dependencyNames) {
  try {
    requireFromPackage.resolve(`${dependencyName}/package.json`);
  } catch {
    process.exit(1);
  }
}
'@

  $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($script))
  & node -e "eval(Buffer.from(process.argv[1], 'base64').toString('utf8'))" $encoded $PackageDir | Out-Null
  return $LASTEXITCODE -eq 0
}

function Ensure-PackageDependencies {
  param([string]$PackageDir)
  if (Test-PackageDependenciesInstalled $PackageDir) {
    return
  }

  Write-LocalLog "Installing dependencies in $PackageDir"
  Push-Location $PackageDir
  try {
    npm install
  } finally {
    Pop-Location
  }
}

function Normalize-RelayUrl {
  param([string]$RawUrl)
  $script = @'
const rawUrl = process.argv[1];
try {
  const url = new URL(rawUrl);
  if (url.username || url.password) {
    throw new Error("credentials are not supported in relay URLs");
  }
  if (url.search || url.hash) {
    throw new Error("query strings and fragments are not supported in relay URLs");
  }

  switch (url.protocol) {
    case "ws:":
    case "wss:":
      break;
    case "http:":
      url.protocol = "ws:";
      break;
    case "https:":
      url.protocol = "wss:";
      break;
    default:
      throw new Error("expected ws://, wss://, http://, or https://");
  }

  if (url.pathname === "" || url.pathname === "/") {
    url.pathname = "/relay";
  }

  console.log(url.toString());
} catch (error) {
  console.error((error && error.message) || "invalid URL");
  process.exit(1);
}
'@
  $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($script))
  $normalized = & node -e "eval(Buffer.from(process.argv[1], 'base64').toString('utf8'))" $encoded $RawUrl
  if ($LASTEXITCODE -ne 0) {
    throw "Invalid --relay-url '$RawUrl'. Pass ws(s)://.../relay, or paste an http(s) tunnel URL."
  }
  return $normalized.Trim()
}

function Assert-AdvertisedHostname {
  param([string]$AdvertisedHostname)
  if (-not $AdvertisedHostname) {
    throw "Hostname cannot be empty."
  }
  if ($AdvertisedHostname.Contains("://") -or $AdvertisedHostname.Contains("/")) {
    throw "Invalid hostname '$AdvertisedHostname'. Pass only a LAN hostname or IP address."
  }
}

function Test-PortAvailable {
  param([int]$RelayPort)
  $listener = Get-NetTCPConnection -LocalPort $RelayPort -State Listen -ErrorAction SilentlyContinue |
    Select-Object -First 1
  return $null -eq $listener
}

function Start-Relay {
  Write-LocalLog "Starting relay on ${BindHost}:$Port"
  $relayScript = @"
const { createRelayServer } = require(process.env.RELAY_SERVER_MODULE);
const host = process.env.RELAY_BIND_HOST || "0.0.0.0";
const port = Number.parseInt(process.env.RELAY_PORT || "9000", 10);
const { server } = createRelayServer();

server.listen(port, host, () => {
  console.log(`[relay] listening on http://`${host}:`${port}`);
});

function shutdown(signal) {
  console.log(`[relay] shutting down (`${signal})`);
  server.close(() => process.exit(0));
  setTimeout(() => process.exit(1), 5000).unref();
}

process.on("SIGINT", () => shutdown("SIGINT"));
process.on("SIGTERM", () => shutdown("SIGTERM"));
"@

  $tempScript = Join-Path ([System.IO.Path]::GetTempPath()) "remodex-relay-$([Guid]::NewGuid()).js"
  Set-Content -LiteralPath $tempScript -Value $relayScript -Encoding UTF8
  $env:RELAY_BIND_HOST = $BindHost
  $env:RELAY_PORT = [string]$Port
  $env:RELAY_SERVER_MODULE = $RelayServerModule
  return Start-Process -FilePath "node" -ArgumentList @($tempScript) -NoNewWindow -PassThru
}

function Wait-Relay {
  $probeHost = Get-HealthcheckHost $BindHost
  for ($attempt = 0; $attempt -lt 20; $attempt += 1) {
    if ($RelayProcess -and $RelayProcess.HasExited) {
      throw "Relay process exited before becoming healthy."
    }

    try {
      Invoke-WebRequest -UseBasicParsing -Uri "http://${probeHost}:$Port/health" -TimeoutSec 2 | Out-Null
      return
    } catch {
      Start-Sleep -Milliseconds 500
    }
  }

  throw "Relay did not become healthy on port $Port."
}

function Start-Bridge {
  Write-LocalLog "Starting bridge"
  $env:REMODEX_RELAY = $RelayUrl
  return Start-Process -FilePath "node" -ArgumentList @(".\bin\remodex.js", "run") -WorkingDirectory $BridgeDir -NoNewWindow -PassThru
}

try {
  Require-Command node
  Require-Command npm
  Assert-NodeVersion

  $Hostname = Get-DefaultHostname $Hostname
  if ($RelayUrl) {
    $RelayUrl = Normalize-RelayUrl $RelayUrl
  } else {
    Assert-AdvertisedHostname $Hostname
    $RelayUrl = "ws://${Hostname}:$Port/relay"
  }

  if (-not (Test-PortAvailable $Port)) {
    throw "Port $Port is already in use. Stop the existing listener or rerun with -Port."
  }

  Ensure-PackageDependencies $BridgeDir
  Ensure-PackageDependencies $RelayDir

  Write-Host "[run-local-remodex] Configuration"
  Write-Host "  Relay bind host : $BindHost"
  Write-Host "  Relay port      : $Port"
  Write-Host "  Relay hostname  : $Hostname"
  Write-Host "  Relay URL       : $RelayUrl"

  $RelayProcess = Start-Relay
  Wait-Relay
  $BridgeProcess = Start-Bridge

  Write-LocalLog "Local relay is ready. Keep this terminal open while testing."
  Write-LocalLog "Press Ctrl+C to stop both the local relay and the Remodex bridge service."
  while ($true) {
    if ($RelayProcess.HasExited) {
      exit $RelayProcess.ExitCode
    }
    if ($BridgeProcess.HasExited) {
      exit $BridgeProcess.ExitCode
    }
    Start-Sleep -Seconds 1
  }
} finally {
  Stop-ChildProcess $BridgeProcess
  Stop-ChildProcess $RelayProcess
}
