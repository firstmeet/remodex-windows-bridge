# Remodex Windows Companion Plan

This plan tracks the Windows work needed to reach Mac-like parity without
weakening Remodex's local-first model.

## Target Experience

- A native Windows companion app provides the full control surface, not only a
  tray menu.
- The Windows companion owns a native bridge runtime in-process, including
  pairing, secure transport, relay connection, Codex forwarding, and local
  state management. Node.js and `phodex-bridge` are not part of the Windows
  companion production path.
- Shared protocol behavior should still stay behind service/runtime contracts
  so UI pages do not duplicate bridge logic.
- Source checkouts keep relay configuration explicit. No hosted relay URL is
  baked into the public repo.

## Windows Feature Parity

- Background bridge lifecycle owned by the native Windows companion, with tray
  control and foreground diagnostics available from the full app shell.
- Native local-run and build/test workflows from PowerShell.
- Pairing QR and short code display.
- Trusted device summary and pairing reset.
- Relay configuration and reachability checks.
- Codex CLI status and desktop deep-link handoff.
- Thread/session overview from local Codex session files.
- Logs and diagnostics with relay session identifiers redacted or hashed.
- Settings for startup, keep-awake, refresh behavior, and local state paths.

## App Shape

Use a WinUI 3 Windows App SDK companion with a standard `NavigationView` shell:

- Dashboard
- Pairing
- Connection
- Codex Runtime
- Threads
- Diagnostics
- Settings

The shell should adapt to narrow widths by collapsing navigation, reducing page
padding, and stacking dense content into a single-column flow.

## Bridge Control Contract

The GUI should talk to the native bridge controller through local service
contracts:

- `bridge/status`
- `bridge/start`
- `bridge/restart`
- `bridge/stop`
- `bridge/pairingSession`
- `bridge/preferences/read`
- `bridge/preferences/update`
- `bridge/logs/read`
- `desktop/continueOnDesktop`

Every response returned to the GUI must be safe to display or copy into a
diagnostic bundle. Live relay `sessionId` values and bearer-like pairing
identifiers must be represented as booleans, redacted labels, or short hashes.

## Test Strategy

- Native bridge tests cover pairing, secure transport, relay configuration,
  Codex forwarding seams, local state, reset behavior, and diagnostics
  redaction.
- Windows structure tests guard against reintroducing compiled Node bridge
  control services into the companion.
- GUI service tests cover state mapping, command enablement, validation, and
  diagnostics redaction.
- UI-level verification should cover navigation, adaptive layout breakpoints,
  theme behavior, and startup.
- End-to-end verification on a real Windows desktop should cover app
  start/stop, tray hide/show, QR pairing, trusted reconnect, deep-link handoff,
  and keep-awake behavior.
