# Plan

## Goal
A generic Windows desktop automation robot that works with any executable, including legacy apps
whose controls have no window handle (VB6 Label/Image/Shape, Delphi TGraphicControl, MFC owner-drawn
grids). No app-specific source code is needed.

## Driver ladder
Each driver implements `IAutomationDriver` (`Probe`, `GetRoot`) and `IUiElement`
(`Children`, `Click`, `SetText`, `GetText`, `Focus`). A selector holds several paths, often one for
each driver, and the robot tries them in order.

| Driver | Priority | Covers | Status |
|---|---|---|---|
| `uia` (FlaUI UIA3) | 10 | WPF, WinForms, UWP/WinUI, Qt, Chromium/Electron | tree read + actions (Invoke, Value, real input): done |
| `uia2` (FlaUI UIA2) | 15 | Same, and sometimes sees more in legacy Win32/WinForms apps | tree read: done |
| `msaa` (IAccessible) | 20 | MFC, ActiveX, Delphi | tree read + actions (accDoDefaultAction, accValue, accSelect): done |
| `win32` (HWND) | 30 | Any windowed control: ThunderRT6*, TEdit, MFC | tree read + actions (WM_SETTEXT, real click, typing): done |
| `gdihook` (injected DLL) | 40 | Windowless and owner-drawn text in any GDI app | done: hooks, text map, injector, pipe, driver, flows (VM verification pending) |
| `vision` (Windows OCR) | 50 | Anything else, e.g. Citrix, canvases, DirectWrite text | OCR text elements done (VM verification pending); image templates later |
| `java` (Java Access Bridge) | 25 | Java Swing/AWT | done, unverified (needs Windows + Java) |
| SAP GUI scripting | n/a | SAP GUI | Not started |

## Stack
- .NET 10 LTS (C# 14), x64 robot. Self-contained publish is optional. No NativeAOT or trimming, because COM interop needs reflection.
- FlaUI 5 (UIA2 + UIA3), LibraryImport P/Invoke, System.CommandLine 2, xunit v3 on Microsoft.Testing.Platform.
- C++20 hook DLL, x86 + x64, MinHook 1.3.4, statically linked, cross-compiled with mingw-w64.
- Flows: a JSON DSL (`Rpa.Core.Flows`) with a C# interpreter in Phase 1. No WF4.
- Studio (Phase 3): React + CodeMirror, served locally by `rpa studio` (browser, token-protected); visual steps editor.
- Orchestrator (Phase 5): ASP.NET Core minimal API + SQLite (no DB server), robots pull jobs by long poll (no inbound ports),
  AES-256-GCM vault, vanilla-JS console. Platform-neutral; integration-tested on Linux.
- Step plugins: data (ClosedXML/CSV), browser (Chrome DevTools Protocol, no drivers), images (own NCC matcher).

## Phases
| Phase | Scope | Exit criteria |
|---|---|---|
| **0. Setup** (code done; VM run pending) | Repo, solution, driver interface, selectors and flow model with tests, win32/uia tree read, CLI, hook DLL toolchain, fixtures, VM scripts, CI | `scripts/build.sh` green on Ubuntu; `vm/run.sh smoke` green in the VM |
| **1. Driver core** (code done; VM verification left) | Actions (SendInput, Invoke/Value patterns, BM_CLICK, WM_SETTEXT), MSAA driver, window matching, waits and retries, flow interpreter, `${var}` expressions | `rpa run` fills and saves the customer form in the WinForms and Win32 fixtures |
| **2. GDI hook driver** (code done; VM verification left) | Injector (SetWindowsHookEx / CreateRemoteThread, matched to target arch), more APIs (A/W variants, DrawTextEx; PolyTextOut and DrawState not hooked yet), DC-to-window coordinates, memory DCs, named-pipe text map, text-run elements | Read and click the painted Save, grid cells and status in the Win32 fixture (x86 + x64) and a Lazarus fixture |
| **3. Studio + recorder** (done: Studio, visual steps editor, pick, inspect, recorder; VM verification left) | Element picker with highlight overlay, selector generation across drivers, React Flow editor, step debugger | Record and replay on every fixture |
| **4. Vision + plugins** (done: OCR, image templates, browser (CDP), Excel/CSV, Java Access Bridge) | OCR and template matching, Java Access Bridge, browser, Office | |
| **5. Orchestrator** (done: server, console, agent, schedules, vault; integration-tested on Linux) | Robot registry, queues, schedules, credential vault, run history | |

## Windows verification status (2026-11-28)
None of the Windows code has run on Windows yet: drivers, input, recorder, GDI hook, OCR, image capture, Java bridge
and the VM smoke test. Everything platform-neutral is verified on Ubuntu (`scripts/build.sh` green: core, orchestrator
and native tests; Studio and orchestrator UIs checked in a browser; browser steps run against headless Chromium).
Do not add Windows features until `vm/run.sh smoke` passes.

Blockers on the dev machine, both need the user:

| Item | State | What to do |
|---|---|---|
| Windows 11 ISO | Missing. Microsoft blocks the scripted download. `~/vms/windows-11/` has only `virtio-win.iso` and `unattended.iso`. | Download it in a browser from https://www.microsoft.com/software-download/windows11 into `~/vms/windows-11/`, then rerun `vm/create-vm.sh`. |
| mingw-w64 cross-compiler | Not installed system-wide (needs sudo). A temporary copy in a session scratchpad was used for earlier builds; it does not persist. | `sudo apt install mingw-w64` (or `scripts/bootstrap-ubuntu.sh`). Without it `scripts/build.sh` cannot build the native hook DLL, injector and Win32 fixture. |
| Disk space | 37 GB free of 468 GB. The ISO is about 6 GB and the VM disk grows to about 40 GB. | Free space first. Candidates: lama-os builds (about 30 GB), video `build/` folders (about 25 GB). |

Then, in order:
```bash
vm/create-vm.sh && scripts/build.sh && vm/deploy.sh && vm/run.sh smoke
```
Fix what fails. After the smoke test passes: test the GDI hook and OCR against a real VB6 app with windowless controls,
then packaging (installer, code signing, agent as a Windows service), then SAP GUI if needed, then orchestrator
hardening (HTTPS, users and roles, audit log).

## Known risks
- **Antivirus/EDR flags DLL injection.** Code-sign the hook DLL; document allow-listing.
- **Text drawn via memory DCs or glyph indices** (ETO_GLYPH_INDEX) needs coordinate translation or a glyph-to-character mapping.
- **GDI+/DirectWrite text** isn't seen by GDI hooks. Apps that draw text that way usually expose UIA instead; otherwise use vision.
- **UI automation needs an unlocked interactive session.** Unattended robots need auto-logon or RDP session handling (Phase 5).
- **Disk:** the Windows VM needs about 64 GB.
