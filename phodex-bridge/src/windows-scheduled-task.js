// FILE: windows-scheduled-task.js
// Purpose: Owns Windows-only Scheduled Task helpers for the background Remodex bridge.
// Layer: CLI helper
// Exports: start/stop/status helpers plus the service runner used by `remodex up` on Windows.
// Depends on: child_process, crypto, fs, os, path, ./bridge, ./codex-desktop-refresher, ./daemon-state, ./qr, ./secure-device-state

const { execFileSync } = require("child_process");
const { createHash } = require("crypto");
const fs = require("fs");
const os = require("os");
const path = require("path");
const { TextDecoder } = require("util");
const { startBridge } = require("./bridge");
const { readBridgeConfig } = require("./codex-desktop-refresher");
const { printQR } = require("./qr");
const { readBridgeDeviceState, resetBridgeTrustState } = require("./secure-device-state");
const {
  clearBridgeStatus,
  clearPairingSession,
  ensureRemodexLogsDir,
  ensureRemodexStateDir,
  readBridgeStatus,
  readDaemonConfig,
  readPairingSession,
  resolveBridgeStderrLogPath,
  resolveBridgeStdoutLogPath,
  resolveRemodexStateDir,
  writeBridgeStatus,
  writeDaemonConfig,
  writePairingSession,
} = require("./daemon-state");
const { mergeBridgeStatusForDaemon } = require("./macos-launch-agent");

const TASK_NAME = "\\Remodex\\Bridge";
const DEFAULT_PAIRING_WAIT_TIMEOUT_MS = 10_000;
const DEFAULT_PAIRING_WAIT_INTERVAL_MS = 200;

function runWindowsBridgeService({ env = process.env, platform = process.platform } = {}) {
  assertWin32Platform(platform);
  const config = readDaemonConfig({ env });
  if (!config?.relayUrl) {
    const message = "No relay URL configured for the Windows bridge service.";
    clearPairingSession({ env });
    writeBridgeStatus({
      state: "error",
      connectionStatus: "error",
      pid: process.pid,
      lastError: message,
    }, { env });
    console.error(`[remodex] ${message}`);
    return;
  }

  startBridge({
    config,
    printPairingQr: false,
    onPairingSession(pairingSession) {
      writePairingSession(pairingSession, { env });
    },
    onBridgeStatus(status) {
      writeBridgeStatus(
        mergeBridgeStatusForDaemon(status, readBridgeStatus({ env })),
        { env }
      );
    },
  });
}

async function startWindowsBridgeService({
  env = process.env,
  platform = process.platform,
  fsImpl = fs,
  execFileSyncImpl = execFileSync,
  osImpl = os,
  nodePath = process.execPath,
  cliPath = path.resolve(__dirname, "..", "bin", "remodex.js"),
  powershellPath = "powershell.exe",
  waitForPairing = false,
  pairingTimeoutMs = DEFAULT_PAIRING_WAIT_TIMEOUT_MS,
  pairingPollIntervalMs = DEFAULT_PAIRING_WAIT_INTERVAL_MS,
} = {}) {
  assertWin32Platform(platform);
  const config = readBridgeConfig({ env });
  assertRelayConfigured(config);
  const startedAt = Date.now();

  writeDaemonConfig(config, { env, fsImpl });
  clearPairingSession({ env, fsImpl });
  clearBridgeStatus({ env, fsImpl });
  ensureRemodexStateDir({ env, fsImpl, osImpl });
  ensureRemodexLogsDir({ env, fsImpl, osImpl });

  const taskCommand = buildScheduledTaskCommand({
    env,
    osImpl,
    nodePath,
    cliPath,
    powershellPath,
  });
  installScheduledTask({
    execFileSyncImpl,
    taskCommand,
  });
  runScheduledTask({ execFileSyncImpl });

  if (!waitForPairing) {
    return {
      taskName: TASK_NAME,
      pairingSession: null,
    };
  }

  const pairingSession = await waitForFreshPairingSession({
    env,
    fsImpl,
    startedAt,
    timeoutMs: pairingTimeoutMs,
    intervalMs: pairingPollIntervalMs,
  });
  return {
    taskName: TASK_NAME,
    pairingSession,
  };
}

async function restartWindowsBridgeService({
  env = process.env,
  platform = process.platform,
  fsImpl = fs,
  execFileSyncImpl = execFileSync,
  osImpl = os,
  waitForPairing = false,
  pairingTimeoutMs = DEFAULT_PAIRING_WAIT_TIMEOUT_MS,
  pairingPollIntervalMs = DEFAULT_PAIRING_WAIT_INTERVAL_MS,
  ...startOptions
} = {}) {
  assertWin32Platform(platform);
  const scheduledTask = readScheduledTaskState({ execFileSyncImpl });
  if (!scheduledTask.installed) {
    return startWindowsBridgeService({
      env,
      platform,
      fsImpl,
      execFileSyncImpl,
      osImpl,
      waitForPairing,
      pairingTimeoutMs,
      pairingPollIntervalMs,
      ...startOptions,
    });
  }

  const startedAt = Date.now();
  if (waitForPairing) {
    clearPairingSession({ env, fsImpl });
  }

  endScheduledTask({
    execFileSyncImpl,
    ignoreNotRunning: true,
  });
  runScheduledTask({ execFileSyncImpl });

  if (!waitForPairing) {
    return {
      taskName: TASK_NAME,
      pairingSession: null,
    };
  }

  const pairingSession = await waitForFreshPairingSession({
    env,
    fsImpl,
    startedAt,
    timeoutMs: pairingTimeoutMs,
    intervalMs: pairingPollIntervalMs,
  });
  return {
    taskName: TASK_NAME,
    pairingSession,
  };
}

function stopWindowsBridgeService({
  env = process.env,
  platform = process.platform,
  execFileSyncImpl = execFileSync,
  fsImpl = fs,
} = {}) {
  assertWin32Platform(platform);
  endScheduledTask({
    execFileSyncImpl,
    ignoreMissing: true,
    ignoreNotRunning: true,
  });
  clearPairingSession({ env, fsImpl });
  clearBridgeStatus({ env, fsImpl });
}

function resetWindowsBridgePairing({
  env = process.env,
  platform = process.platform,
  execFileSyncImpl = execFileSync,
  fsImpl = fs,
  resetBridgePairingImpl = resetBridgeTrustState,
} = {}) {
  assertWin32Platform(platform);
  stopWindowsBridgeService({
    env,
    platform,
    execFileSyncImpl,
    fsImpl,
  });
  return resetBridgePairingImpl();
}

function getWindowsBridgeServiceStatus({
  env = process.env,
  platform = process.platform,
  execFileSyncImpl = execFileSync,
  fsImpl = fs,
} = {}) {
  assertWin32Platform(platform);
  const scheduledTask = readScheduledTaskState({ execFileSyncImpl });
  return {
    label: TASK_NAME,
    platform: "win32",
    installed: scheduledTask.installed,
    scheduledTaskStatus: scheduledTask.status,
    scheduledTaskLastRunTime: scheduledTask.lastRunTime,
    scheduledTaskLastResult: scheduledTask.lastResult,
    daemonConfig: readDaemonConfig({ env, fsImpl }),
    bridgeStatus: readBridgeStatus({ env, fsImpl }),
    pairingSession: readPairingSession({ env, fsImpl }),
    trustedDevice: buildTrustedDeviceSummary(readBridgeDeviceState()),
    stdoutLogPath: resolveBridgeStdoutLogPath({ env }),
    stderrLogPath: resolveBridgeStderrLogPath({ env }),
  };
}

function printWindowsBridgeServiceStatus(options = {}) {
  const status = getWindowsBridgeServiceStatus(options);
  const bridgeState = status.bridgeStatus?.state || "unknown";
  const connectionStatus = status.bridgeStatus?.connectionStatus || "unknown";
  const pairingCreatedAt = status.pairingSession?.createdAt || "none";
  const activeDevice = status.bridgeStatus?.activeDevice || status.bridgeStatus?.activePhone;
  const trustedPhoneCount = status.trustedDevice?.trustedPhoneCount || 0;
  const activeDeviceName = formatDeviceKind(activeDevice?.deviceKind) || "device";
  const trustedDeviceName = formatDeviceKind(status.trustedDevice?.lastSeenDeviceKind) || "device";
  console.log(`[remodex] Service label: ${status.label}`);
  console.log(`[remodex] Installed: ${status.installed ? "yes" : "no"}`);
  console.log(`[remodex] Scheduled task: ${status.scheduledTaskStatus || "unknown"}`);
  console.log(`[remodex] PID: ${status.bridgeStatus?.pid || "unknown"}`);
  console.log(`[remodex] Bridge state: ${bridgeState}`);
  console.log(`[remodex] Connection: ${connectionStatus}`);
  console.log(`[remodex] Active ${activeDeviceName}: ${activeDevice?.connected ? activeDevice.phoneFingerprint || "yes" : "no"}`);
  console.log(`[remodex] Trusted ${trustedDeviceName}: ${trustedPhoneCount > 0 ? "yes" : "no"}`);
  console.log(`[remodex] Pairing payload: ${pairingCreatedAt}`);
  console.log(`[remodex] Stdout log: ${status.stdoutLogPath}`);
  console.log(`[remodex] Stderr log: ${status.stderrLogPath}`);
}

function printWindowsBridgePairingQr({ pairingSession = null, env = process.env, fsImpl = fs } = {}) {
  const nextPairingSession = pairingSession || readPairingSession({ env, fsImpl });
  if (!nextPairingSession?.pairingPayload) {
    throw new Error("The Windows bridge service did not publish a pairing payload yet.");
  }

  printQR(nextPairingSession);
}

function buildScheduledTaskCommand({
  env = process.env,
  osImpl = os,
  nodePath = process.execPath,
  cliPath = path.resolve(__dirname, "..", "bin", "remodex.js"),
  powershellPath = "powershell.exe",
} = {}) {
  const stateDir = resolveRemodexStateDir({ env, osImpl });
  const stdoutLogPath = resolveBridgeStdoutLogPath({ env, osImpl });
  const stderrLogPath = resolveBridgeStderrLogPath({ env, osImpl });
  const script = [
    `$env:REMODEX_DEVICE_STATE_DIR='${escapePowerShellSingleQuoted(stateDir)}'`,
    "$OutputEncoding=[System.Text.UTF8Encoding]::new($false)",
    "[Console]::OutputEncoding=$OutputEncoding",
    `& '${escapePowerShellSingleQuoted(nodePath)}' '${escapePowerShellSingleQuoted(cliPath)}' 'run-service' 1>> '${escapePowerShellSingleQuoted(stdoutLogPath)}' 2>> '${escapePowerShellSingleQuoted(stderrLogPath)}'`,
  ].join("; ");

  return `${powershellPath} -NoProfile -ExecutionPolicy Bypass -Command "${script}"`;
}

function installScheduledTask({
  execFileSyncImpl = execFileSync,
  taskCommand,
} = {}) {
  execFileSyncImpl("schtasks.exe", [
    "/Create",
    "/TN",
    TASK_NAME,
    "/SC",
    "ONLOGON",
    "/TR",
    taskCommand,
    "/RL",
    "LIMITED",
    "/F",
  ], { stdio: ["ignore", "ignore", "pipe"] });
}

function runScheduledTask({ execFileSyncImpl = execFileSync } = {}) {
  execFileSyncImpl("schtasks.exe", [
    "/Run",
    "/TN",
    TASK_NAME,
  ], { stdio: ["ignore", "ignore", "pipe"] });
}

function endScheduledTask({
  execFileSyncImpl = execFileSync,
  ignoreMissing = false,
  ignoreNotRunning = false,
} = {}) {
  try {
    execFileSyncImpl("schtasks.exe", [
      "/End",
      "/TN",
      TASK_NAME,
    ], { stdio: ["ignore", "ignore", "pipe"] });
  } catch (error) {
    if (ignoreMissing && isMissingScheduledTaskError(error)) {
      return;
    }
    if (ignoreNotRunning && isScheduledTaskNotRunningError(error)) {
      return;
    }
    throw error;
  }
}

function readScheduledTaskState({
  execFileSyncImpl = execFileSync,
} = {}) {
  try {
    const rawOutput = execFileSyncImpl("schtasks.exe", [
      "/Query",
      "/TN",
      TASK_NAME,
      "/FO",
      "LIST",
      "/V",
    ], { stdio: ["ignore", "pipe", "pipe"] });
    const output = decodeWindowsCliOutput(rawOutput);
    return {
      installed: true,
      status: parseScheduledTaskListField(output, "Status"),
      lastRunTime: parseScheduledTaskListField(output, "Last Run Time"),
      lastResult: parseScheduledTaskListField(output, "Last Result"),
      raw: output,
    };
  } catch (error) {
    if (isMissingScheduledTaskError(error)) {
      return {
        installed: false,
        status: null,
        lastRunTime: null,
        lastResult: null,
        raw: "",
      };
    }
    throw error;
  }
}

async function waitForFreshPairingSession({
  env = process.env,
  fsImpl = fs,
  startedAt = Date.now(),
  timeoutMs = DEFAULT_PAIRING_WAIT_TIMEOUT_MS,
  intervalMs = DEFAULT_PAIRING_WAIT_INTERVAL_MS,
} = {}) {
  const deadline = Date.now() + timeoutMs;

  while (Date.now() <= deadline) {
    const pairingSession = readPairingSession({ env, fsImpl });
    const createdAt = Date.parse(pairingSession?.createdAt || "");
    if (
      pairingSession?.pairingPayload
      && Number.isFinite(createdAt)
      && createdAt >= startedAt
    ) {
      return pairingSession;
    }
    await sleep(intervalMs);
  }

  throw new Error(
    `Timed out waiting for the Windows bridge service to publish a pairing QR. `
    + `Check ${resolveBridgeStderrLogPath({ env })}.`
  );
}

function parseScheduledTaskListField(output, fieldName) {
  if (typeof output !== "string" || !output) {
    return null;
  }

  const pattern = new RegExp(`^\\s*${escapeRegExp(fieldName)}\\s*:\\s*(.*?)\\s*$`, "mi");
  const match = output.match(pattern);
  return match ? match[1] : null;
}

function assertWin32Platform(platform = process.platform) {
  if (platform !== "win32") {
    throw new Error("Windows bridge service management is only available on Windows.");
  }
}

function assertRelayConfigured(config) {
  if (typeof config?.relayUrl === "string" && config.relayUrl.trim()) {
    return;
  }
  throw new Error("No relay URL configured. Start a local relay or set REMODEX_RELAY before enabling the Windows bridge service.");
}

function isMissingScheduledTaskError(error) {
  const combined = combineErrorOutput(error);
  return combined.includes("the system cannot find the file specified")
    || combined.includes("cannot find")
    || combined.includes("does not exist")
    || combined.includes("the specified task name");
}

function isScheduledTaskNotRunningError(error) {
  const combined = combineErrorOutput(error);
  return combined.includes("not currently running")
    || combined.includes("cannot stop")
    || combined.includes("is not running");
}

function combineErrorOutput(error) {
  return [
    error?.message,
    decodeWindowsCliOutput(error?.stderr),
    decodeWindowsCliOutput(error?.stdout),
  ].filter(Boolean).join("\n").toLowerCase();
}

function decodeWindowsCliOutput(value) {
  if (!value) {
    return "";
  }
  if (typeof value === "string") {
    return value;
  }

  const bytes = value instanceof Uint8Array ? value : Buffer.from(value);
  const utf8 = new TextDecoder("utf-8", { fatal: false }).decode(bytes);
  if (!utf8.includes("\uFFFD")) {
    return utf8;
  }

  try {
    return new TextDecoder("gbk", { fatal: false }).decode(bytes);
  } catch {
    return utf8;
  }
}

function escapePowerShellSingleQuoted(value) {
  return String(value).replaceAll("'", "''");
}

function escapeRegExp(value) {
  return String(value).replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

function sleep(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

function buildTrustedDeviceSummary(deviceState) {
  const trustedPhoneEntries = Object.entries(deviceState?.trustedPhones || {})
    .filter(([phoneDeviceId, publicKey]) => normalizeNonEmptyString(phoneDeviceId) && normalizeNonEmptyString(publicKey));
  const firstTrustedPhoneId = trustedPhoneEntries[0]?.[0] || "";
  const lastSeenPhoneAppVersion = normalizeNonEmptyString(deviceState?.lastSeenPhoneAppVersion) || null;
  return {
    macDeviceFingerprint: shortFingerprint(deviceState?.macDeviceId),
    trustedPhoneCount: trustedPhoneEntries.length,
    trustedPhoneFingerprint: shortFingerprint(firstTrustedPhoneId),
    lastSeenDeviceKind: normalizeNonEmptyString(deviceState?.lastSeenDeviceKind) || (lastSeenPhoneAppVersion ? "iphone" : null),
    lastSeenPhoneAppVersion,
  };
}

function formatDeviceKind(deviceKind) {
  const normalized = normalizeNonEmptyString(deviceKind).toLowerCase();
  if (normalized === "iphone") {
    return "iPhone";
  }
  if (normalized === "android") {
    return "Android";
  }
  if (normalized === "mac") {
    return "Mac";
  }
  return "";
}

function shortFingerprint(value) {
  const normalized = normalizeNonEmptyString(value);
  if (!normalized) {
    return null;
  }
  return createHash("sha256").update(normalized).digest("hex").slice(0, 8);
}

function normalizeNonEmptyString(value) {
  return typeof value === "string" && value.trim() ? value.trim() : "";
}

module.exports = {
  TASK_NAME,
  buildScheduledTaskCommand,
  decodeWindowsCliOutput,
  getWindowsBridgeServiceStatus,
  printWindowsBridgePairingQr,
  printWindowsBridgeServiceStatus,
  readScheduledTaskState,
  resetWindowsBridgePairing,
  restartWindowsBridgeService,
  runWindowsBridgeService,
  startWindowsBridgeService,
  stopWindowsBridgeService,
};
