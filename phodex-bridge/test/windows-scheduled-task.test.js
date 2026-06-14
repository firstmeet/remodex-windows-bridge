// FILE: windows-scheduled-task.test.js
// Purpose: Verifies Windows Scheduled Task command construction and state parsing without touching real schtasks.
// Layer: Unit test
// Exports: node:test suite
// Depends on: node:test, node:assert/strict, fs, os, path, ../src/windows-scheduled-task, ../src/daemon-state

const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("fs");
const os = require("os");
const path = require("path");
const {
  TASK_NAME,
  buildScheduledTaskCommand,
  getWindowsBridgeServiceStatus,
  readScheduledTaskState,
  resetWindowsBridgePairing,
  restartWindowsBridgeService,
  runWindowsBridgeService,
  startWindowsBridgeService,
  stopWindowsBridgeService,
} = require("../src/windows-scheduled-task");
const {
  readBridgeStatus,
  readDaemonConfig,
  readPairingSession,
  writeBridgeStatus,
  writeDaemonConfig,
  writePairingSession,
} = require("../src/daemon-state");

test("buildScheduledTaskCommand runs remodex run-service with local state and logs", () => {
  const command = buildScheduledTaskCommand({
    env: { REMODEX_DEVICE_STATE_DIR: "C:\\Users\\tester\\.remodex" },
    osImpl: { homedir: () => "C:\\Users\\fallback" },
    nodePath: "C:\\Program Files\\nodejs\\node.exe",
    cliPath: "D:\\works\\remodex\\phodex-bridge\\bin\\remodex.js",
  });

  assert.match(command, /^powershell\.exe -NoProfile -ExecutionPolicy Bypass -Command "/);
  assert.match(command, /\$env:REMODEX_DEVICE_STATE_DIR='C:\\Users\\tester\\.remodex'/);
  assert.match(command, /'C:\\Program Files\\nodejs\\node.exe'/);
  assert.match(command, /'D:\\works\\remodex\\phodex-bridge\\bin\\remodex.js' 'run-service'/);
  assert.match(command, /bridge\.stdout\.log/);
  assert.match(command, /bridge\.stderr\.log/);
});

test("startWindowsBridgeService creates and runs the scheduled task", async () => {
  await withTempDaemonEnv(async ({ rootDir }) => {
    const calls = [];
    const env = {
      ...process.env,
      REMODEX_DEVICE_STATE_DIR: rootDir,
      REMODEX_RELAY: "ws://127.0.0.1:9000/relay",
    };

    const result = await startWindowsBridgeService({
      env,
      platform: "win32",
      waitForPairing: false,
      nodePath: "C:\\node\\node.exe",
      cliPath: "D:\\remodex\\bin\\remodex.js",
      execFileSyncImpl(command, args) {
        calls.push([command, args]);
      },
    });

    assert.equal(result.taskName, TASK_NAME);
    assert.equal(result.pairingSession, null);
    assert.equal(readDaemonConfig({ env })?.relayUrl, "ws://127.0.0.1:9000/relay");
    assert.equal(readDaemonConfig({ env })?.extraRelaySessions, undefined);
    assert.equal(readPairingSession({ env }), null);
    assert.equal(readBridgeStatus({ env }), null);
    assert.deepEqual(calls.map(([command, args]) => [command, args[0], args[1], args[2]]), [
      ["schtasks.exe", "/Create", "/TN", TASK_NAME],
      ["schtasks.exe", "/Run", "/TN", TASK_NAME],
    ]);

    const createArgs = calls[0][1];
    const taskRunIndex = createArgs.indexOf("/TR");
    assert.notEqual(taskRunIndex, -1);
    assert.match(createArgs[taskRunIndex + 1], /run-service/);
    assert.match(createArgs[taskRunIndex + 1], /REMODEX_DEVICE_STATE_DIR/);
    assert.equal(createArgs.includes("/F"), true);
  });
});

test("restartWindowsBridgeService starts an existing scheduled task without rewriting relay config", async () => {
  await withTempDaemonEnv(async ({ rootDir }) => {
    const calls = [];
    const env = {
      ...process.env,
      REMODEX_DEVICE_STATE_DIR: rootDir,
    };

    const result = await restartWindowsBridgeService({
      env,
      platform: "win32",
      execFileSyncImpl(command, args) {
        calls.push([command, args]);
        if (args[0] === "/Query") {
          return [
            "",
            "TaskName:                             \\Remodex\\Bridge",
            "Status:                               Ready",
            "Last Run Time:                        6/14/2026 11:55:00 AM",
            "Last Result:                          0",
          ].join("\r\n");
        }
      },
    });

    assert.equal(result.taskName, TASK_NAME);
    assert.equal(result.pairingSession, null);
    assert.equal(readDaemonConfig({ env }), null);
    assert.deepEqual(calls.map(([command, args]) => [command, args[0], args[1], args[2]]), [
      ["schtasks.exe", "/Query", "/TN", TASK_NAME],
      ["schtasks.exe", "/End", "/TN", TASK_NAME],
      ["schtasks.exe", "/Run", "/TN", TASK_NAME],
    ]);
  });
});

test("restartWindowsBridgeService falls back to start when the scheduled task is missing", async () => {
  await withTempDaemonEnv(async ({ rootDir }) => {
    const calls = [];
    const env = {
      ...process.env,
      REMODEX_DEVICE_STATE_DIR: rootDir,
      REMODEX_RELAY: "ws://127.0.0.1:9000/relay",
    };

    const result = await restartWindowsBridgeService({
      env,
      platform: "win32",
      execFileSyncImpl(command, args) {
        calls.push([command, args]);
        if (args[0] === "/Query") {
          const error = new Error("ERROR: The system cannot find the file specified.");
          error.stderr = Buffer.from("ERROR: The system cannot find the file specified.");
          throw error;
        }
      },
    });

    assert.equal(result.taskName, TASK_NAME);
    assert.deepEqual(calls.map(([command, args]) => [command, args[0], args[1], args[2]]), [
      ["schtasks.exe", "/Query", "/TN", TASK_NAME],
      ["schtasks.exe", "/Create", "/TN", TASK_NAME],
      ["schtasks.exe", "/Run", "/TN", TASK_NAME],
    ]);
  });
});

test("stopWindowsBridgeService ends task and clears stale pairing and status files", () => {
  withTempDaemonEnv(() => {
    writePairingSession({ sessionId: "session-stop" });
    writeBridgeStatus({ state: "running", connectionStatus: "connected" });

    const calls = [];
    stopWindowsBridgeService({
      platform: "win32",
      execFileSyncImpl(command, args) {
        calls.push([command, args]);
      },
    });

    assert.deepEqual(calls, [
      ["schtasks.exe", ["/End", "/TN", TASK_NAME]],
    ]);
    assert.equal(readPairingSession(), null);
    assert.equal(readBridgeStatus(), null);
  });
});

test("stopWindowsBridgeService ignores missing or idle scheduled task", () => {
  withTempDaemonEnv(() => {
    assert.doesNotThrow(() => {
      stopWindowsBridgeService({
        platform: "win32",
        execFileSyncImpl() {
          const error = new Error("ERROR: The system cannot find the file specified.");
          error.stderr = Buffer.from("ERROR: The system cannot find the file specified.");
          throw error;
        },
      });
    });

    assert.doesNotThrow(() => {
      stopWindowsBridgeService({
        platform: "win32",
        execFileSyncImpl() {
          const error = new Error("ERROR: The specified task is not currently running.");
          error.stderr = Buffer.from("ERROR: The specified task is not currently running.");
          throw error;
        },
      });
    });
  });
});

test("resetWindowsBridgePairing stops the scheduled task before revoking persisted trust", () => {
  withTempDaemonEnv(() => {
    writePairingSession({ sessionId: "session-reset" });
    writeBridgeStatus({ state: "running", connectionStatus: "connected" });

    let stopCalls = 0;
    let resetCalls = 0;
    const result = resetWindowsBridgePairing({
      platform: "win32",
      execFileSyncImpl() {
        stopCalls += 1;
      },
      resetBridgePairingImpl() {
        resetCalls += 1;
        return { hadState: true };
      },
    });

    assert.equal(stopCalls, 1);
    assert.equal(resetCalls, 1);
    assert.equal(result.hadState, true);
    assert.equal(readPairingSession(), null);
    assert.equal(readBridgeStatus(), null);
  });
});

test("readScheduledTaskState parses schtasks list output", () => {
  const state = readScheduledTaskState({
    execFileSyncImpl(command, args) {
      assert.equal(command, "schtasks.exe");
      assert.deepEqual(args, ["/Query", "/TN", TASK_NAME, "/FO", "LIST", "/V"]);
      return [
        "Folder: \\Remodex",
        "TaskName:                             \\Remodex\\Bridge",
        "Status:                               Running",
        "Last Run Time:                        6/14/2026 12:00:00 PM",
        "Last Result:                          0",
      ].join("\r\n");
    },
  });

  assert.equal(state.installed, true);
  assert.equal(state.status, "Running");
  assert.equal(state.lastRunTime, "6/14/2026 12:00:00 PM");
  assert.equal(state.lastResult, "0");
});

test("getWindowsBridgeServiceStatus reports scheduled task and runtime metadata", () => {
  withTempDaemonEnv(({ rootDir }) => {
    const env = {
      ...process.env,
      REMODEX_DEVICE_STATE_DIR: rootDir,
    };
    writeDaemonConfig({ relayUrl: "ws://127.0.0.1:9000/relay" }, { env });
    writePairingSession({ pairingPayload: { sessionId: "session-status" } }, { env });
    writeBridgeStatus({ state: "running", connectionStatus: "connected", pid: 55 }, { env });

    const status = getWindowsBridgeServiceStatus({
      platform: "win32",
      env,
      execFileSyncImpl() {
        return [
          "TaskName:                             \\Remodex\\Bridge",
          "Status:                               Running",
          "Last Result:                          0",
        ].join("\r\n");
      },
    });

    assert.equal(status.installed, true);
    assert.equal(status.scheduledTaskStatus, "Running");
    assert.equal(status.scheduledTaskLastResult, "0");
    assert.equal(status.daemonConfig?.relayUrl, "ws://127.0.0.1:9000/relay");
    assert.equal(status.bridgeStatus?.connectionStatus, "connected");
    assert.equal(status.pairingSession?.pairingPayload?.sessionId, "session-status");
  });
});

test("runWindowsBridgeService records a clean error state instead of throwing when daemon config is missing", () => {
  withTempDaemonEnv(() => {
    writePairingSession({ sessionId: "stale-session" });

    assert.doesNotThrow(() => {
      runWindowsBridgeService({ env: process.env, platform: "win32" });
    });

    assert.equal(readPairingSession(), null);
    const status = readBridgeStatus();
    assert.equal(status?.state, "error");
    assert.equal(status?.connectionStatus, "error");
    assert.equal(status?.pid, process.pid);
    assert.equal(status?.lastError, "No relay URL configured for the Windows bridge service.");
    assert.equal(typeof status?.updatedAt, "string");
  });
});

function withTempDaemonEnv(run) {
  const previousDir = process.env.REMODEX_DEVICE_STATE_DIR;
  const previousHome = process.env.HOME;
  const rootDir = fs.mkdtempSync(path.join(os.tmpdir(), "remodex-windows-task-"));
  process.env.REMODEX_DEVICE_STATE_DIR = rootDir;
  process.env.HOME = rootDir;

  const cleanup = () => {
    if (previousDir === undefined) {
      delete process.env.REMODEX_DEVICE_STATE_DIR;
    } else {
      process.env.REMODEX_DEVICE_STATE_DIR = previousDir;
    }
    if (previousHome === undefined) {
      delete process.env.HOME;
    } else {
      process.env.HOME = previousHome;
    }
    fs.rmSync(rootDir, { recursive: true, force: true });
  };

  try {
    const result = run({ rootDir });
    if (result && typeof result.then === "function") {
      return result.finally(cleanup);
    }
    cleanup();
    return result;
  } catch (error) {
    cleanup();
    throw error;
  }
}
