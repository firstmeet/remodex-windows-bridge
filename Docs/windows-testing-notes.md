# Windows Testing Notes

Remodex is local-first. Windows coverage should prove the native desktop experience without assuming hosted services, production domains, or a real Task Scheduler in unit tests.

## Existing Test Style

- Node bridge tests use `node:test`, `node:assert/strict`, dependency injection, temp state directories, and fake process/scheduler implementations.
- iOS tests use focused XCTest cases around reducers, service state, payload decoding, reconnect behavior, and UI-facing ViewModel decisions.
- Windows tests should follow the same split: deterministic unit/contract tests first, narrow integration tests second, and explicit desktop-only end-to-end checks last.

## Node Tests For Windows Bridge Helpers

These should live with the bridge once the Windows helper module exists. Keep them dependency-injected like `macos-launch-agent.test.js`; do not call real `schtasks.exe`.

- Build the Task Scheduler command or XML for a user-scoped Remodex bridge task that runs `remodex run-service`.
- Resolve Windows state, log, and task names from local user paths without hardcoded remote domains.
- Start config writes only local relay, push, preference, and state paths needed by the service.
- `start` creates or updates the task, then starts it, and optionally waits for a fresh pairing payload.
- `restart` starts an existing task without requiring a relay URL rewrite.
- `stop` stops/deletes or disables the task and clears transient pairing/status files while preserving durable config.
- stale recorded `run-service` pids are only terminated when command-line inspection proves they are Remodex service processes.
- missing-task errors from `schtasks` are benign during stop/reset flows.
- status combines scheduler state, pid/runtime status, daemon config, and pairing freshness.
- status JSON redacts relay URLs, push URLs, live `sessionId`, and bearer-like pairing identifiers.
- pairing QR printing reads the saved pairing payload but does not log raw identifiers through server logs.
- reset pairing stops the Windows service path before revoking persisted trust.
- Windows desktop/deep-link helpers keep rejecting unsafe thread ids before invoking `rundll32.exe`.
- CLI command routing exposes Windows service verbs without regressing current macOS behavior.

## .NET Tests For Windows GUI ViewModels And Services

Keep these free of WinUI runtime dependencies. ViewModels should be testable with plain .NET fakes for process launching, scheduler access, settings, file IO, and clock/timers.

- pairing state loads from saved local relay pairing and stays stable through reconnect attempts.
- manual QR scan is not raced or overwritten by onboarding/auto-reconnect.
- reconnect on relaunch prefers saved local connection state when the host session is still valid.
- start/stop buttons reflect running, starting, stopping, disconnected, and error states.
- Stop remains available when an active turn lacks a usable `turnId`, using per-thread fallback state.
- if active turn id is missing, interrupt resolves via `thread/read` before sending the interrupt.
- reconnect/background recovery rehydrates active turn state so Stop remains visible.
- benign disconnect noise is suppressed while real failures remain user-facing.
- late turn-less activity events are ignored after a turn becomes inactive.
- late reasoning deltas merge into existing rows instead of creating extra "Thinking..." rows.
- assistant rows stay item-scoped during history reconciliation.
- cross-repo open/create changes local context by thread/project metadata and `cwd`, without sidebar filtering by selected repo.
- service status presentation redacts live pairing identifiers and relay secrets.
- scheduler install/start/stop failures produce actionable local-only copy.
- settings persistence keeps durable config while stop/reset clears transient runtime state at the correct time.

## Added Contract Test Skeleton

`RemodexWindows.Tests` currently contains a standalone contract suite. It does not reference `RemodexWindows` because the Windows app project is not present in this worktree. The tests define the expected service boundary for future production code:

- `IWindowsBridgeServiceController` for configure/start/stop/reset/status.
- `IWindowsTaskSchedulerGateway` for a fakeable Task Scheduler boundary.
- `IBridgeRuntimeStateStore` for config/status/pairing persistence.
- in-memory contract implementations that prove the specification compiles and catches regressions in the contract itself.

Once the real app service exists, wire it to the same contract tests by replacing the in-memory factory with a production adapter plus fake scheduler/state dependencies.

## Desktop-Only End-To-End Tests

These should be opt-in and documented as requiring a real Windows desktop session.

- real Task Scheduler install/start/stop/status using `schtasks.exe` or the Task Scheduler COM API.
- actual `remodex run-service` process launch and cleanup.
- QR pairing flow from Windows GUI to saved pairing state to bridge connect.
- reconnect after app relaunch while the local bridge session remains valid.
- Stop/interrupt against a real Codex CLI turn, including the missing-`turnId` fallback.
- desktop deep-link/open-on-desktop paths that launch the installed Codex Desktop app.
- end-to-end thread open/create with repo context switching and local `cwd` isolation.
- Codex CLI unavailable, logged-out, slow-start, and mid-turn disconnect handling.
- Windows notification/toast and tray behavior, if those are part of the GUI.

Suggested opt-in command names:

```powershell
dotnet test RemodexWindows.Tests
npm test -- --test-name-pattern windows
```
