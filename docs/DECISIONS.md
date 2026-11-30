# Decisions

Design decisions and their trade-offs. Add the newest entry at the top.

## Studio is a web UI served to a browser, not a desktop app (recorded 2026-11-30)

**What changed.** The Phase 0 plan (commit `5534467`) was "React + React Flow + Monaco in WebView2": a desktop
window that hosts a web UI. As built (commit `4c16a00`), Studio is React + CodeMirror, served by `rpa studio` to a
normal browser on 127.0.0.1 with a per-session token. The UI was always web technology. The change dropped the
desktop shell.

**Why.** No reason was written down when the change was made. These reasons are reconstructed afterwards:

1. **Windows code cannot run on the dev machine.** Development is on Ubuntu and the Windows VM is not set up yet.
   A WebView2 or WPF shell runs only on Windows, so it would stay unverified, like the drivers. A browser UI can be
   built and checked on Linux with `scripts/studio-preview.mjs` (canned data). This is why Studio is verified
   and the drivers are not.
2. **One UI stack.** The orchestrator console is also a web UI.
3. **Simpler packaging.** No WebView2 runtime dependency or installer. `rpa.exe studio` opens a browser tab.
4. **Remote use later.** Studio could be used from another machine than the robot (for example, a laptop and a
   VM). This needs auth hardening first.

The parts that must touch the desktop (picker highlight, recorder hooks, element inspection) are native code in
`rpa.exe` in either design. So the web choice costs less than it seems.

**Costs.**

- **The browser is a window on the desktop that is being automated.** During record and pick it can take focus or
  cover the target app. A desktop shell can hide or minimize itself reliably. A browser tab cannot.
- **Attack surface.** A local HTTP server must be defended, even with the loopback binding and the token.
- **Less native feel** than a WPF designer such as OpenRPA's: no tray icon, global hotkeys or docked panes.

**How to reverse it.** Wrap the same React UI in WebView2 (the original plan). Little of the UI code changes.
Do this if focus or overlap problems appear when the recorder and picker are tested in the Windows VM.
