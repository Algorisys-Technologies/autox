# autox

Desktop automation (RPA) for Windows, built for legacy apps. autox drives any Windows program, including old
VB6, Delphi and MFC apps whose controls are windowless or owner-drawn and invisible to ordinary automation tools.
It is developed on Ubuntu and tested in a Windows VM. The command-line tool is `rpa`.

**How it finds controls.** It tries the methods below in order, cheapest and most reliable first:

1. UI Automation (UIA3, UIA2)
2. MSAA (IAccessible)
3. Java Access Bridge
4. Win32 window handles
5. A GDI hook that records the text an app paints, so windowless labels and painted grids become clickable elements
6. OCR and image matching

**What is included.**

- `rpa`: a command-line robot. It runs JSON flows and can inspect windows, pick elements and record clicks and typing.
- Studio: a local web UI for building flows, with a visual step editor, recorder, element picker and run log.
- Orchestrator: a central server with a web console. It holds the flow library, job queue, schedules, an encrypted
  password vault and run history. Robots connect out to it, so they need no open ports.
- Step plugins for Excel and CSV, browsers (Edge and Chrome over the DevTools protocol) and image matching.

**Status.** All of the code is written, and everything platform-neutral is tested on Linux. The Windows-side code
has not run on Windows yet. See
[Windows verification status](docs/PLAN.md#windows-verification-status-2026-11-28).

See [docs/PLAN.md](docs/PLAN.md) for the architecture, stack and phases, [docs/FLOWS.md](docs/FLOWS.md) for writing flows,
and [docs/ORCHESTRATOR.md](docs/ORCHESTRATOR.md) for running robots from a central server. [docs/DECISIONS.md](docs/DECISIONS.md) records design decisions, and
[docs/OPENRPA.md](docs/OPENRPA.md) compares autox with OpenRPA.

## Layout

```
src/Rpa.Core             driver interface, element model, selectors, flow DSL (net10.0, tests run on Linux)
src/Rpa.Drivers.Uia      UI Automation through FlaUI (uia = UIA3, uia2 = UIA2)
src/Rpa.Drivers.Win32    HWND tree, classes, WM_GETTEXT, process architecture
src/Rpa.Drivers.Msaa     IAccessible: default actions, accValue, focus
src/Rpa.Drivers.GdiHook  injects the hook, reads its text map over a named pipe, painted text as elements
src/Rpa.Drivers.Vision   OCR (Windows.Media.Ocr) over a window capture: last-resort text elements; findImage
src/Rpa.Drivers.Java     Java Swing/AWT through the Java Access Bridge
src/Rpa.Cli              rpa.exe: drivers | windows | inspect | hook | pick | record | validate | run | studio
src/Rpa.Studio           local API for Studio (127.0.0.1 + per-session token)
studio/                  Studio web UI: React + CodeMirror (flows, visual steps editor + JSON, run, record, pick, inspect)
src/Rpa.Data             data steps: Excel (ClosedXML) and CSV
src/Rpa.Browser          browser steps over the Chrome DevTools Protocol (Edge, Chrome)
src/Rpa.Orchestrator     central server: flows, robots, jobs, schedules, vault, web console (SQLite)
src/Rpa.Agent            robot side: rpa agent
src/Rpa.Sap              SAP GUI steps over the SAP GUI Scripting API, and the .vbs recorder importer
src/Rpa.Vb6              reads compiled VB5/VB6 programs: forms, controls, components, API declares (net10.0)
src/Rpa.VbInfo           rpa-vbinfo: the same analysis as a cross-platform tool
native/gdihook           C++ hook DLL, x86 + x64 (MinHook): ExtTextOut/TextOut/DrawText/BitBlt -> text map
native/inject            per-arch injector (CreateRemoteThread + LoadLibraryW)
fixtures/                test apps: Win32 (x86/x64) with windowless painted controls, WinForms
samples/                 sample flows
scripts/                 bootstrap-ubuntu.sh, build.sh, services.sh/.ps1, package.sh, release.sh
vm/                      create-vm.sh, deploy.sh, run.sh; guest/ holds the PowerShell scripts that run inside Windows
```

## Download

Release packages are on the [Releases](https://github.com/Algorisys-Technologies/autox/releases) page. All are
self-contained (no .NET install needed):

- `autox-robot-<version>-win-x64.zip`: the robot for Windows 10 1809+ / 11 (x64): `rpa.exe` with the recorder,
  Studio, debugger and agent, plus the GDI hook DLLs. Unzip and run `rpa\rpa.exe studio`.
- `autox-orchestrator-<version>-<platform>`: the central server for Linux, macOS or Windows (x64 and arm64).
- `autox-vbinfo-<version>-<platform>`: the VB6 program analyser, one file.

Binaries are not code-signed yet: Windows SmartScreen and antivirus may warn about them (the GDI hook injects a
DLL into the target app), and on macOS run `xattr -d com.apple.quarantine <file>` after extracting.

## Releasing

Releases are built by GitHub Actions (`.github/workflows/release.yml`) from a version tag. Use the script:

```bash
scripts/release.sh 0.1.0 --dry-run    # build every package on GitHub without publishing (artifacts on the run page)
scripts/release.sh 0.1.0              # check, run the tests, confirm, then tag v0.1.0 and push the tag
scripts/release.sh 0.2.0-rc.1         # a version with a hyphen is published as a prerelease
scripts/release.sh 0.1.0 --local      # build the packages on this machine into dist/ instead (no tag, no upload)
```

Before tagging, the script checks that the working tree is clean, that you are on `main` in sync with
`origin/main`, and that the tag is new. Pushing the tag starts the workflow, which:

1. runs the tests (core, orchestrator, native text map);
2. builds the Windows robot on Linux: `rpa.exe` for win-x64, the hook DLLs and injectors for x86 and x64 with
   mingw-w64, and the Studio UI;
3. builds the orchestrator and `rpa-vbinfo` for linux-x64, linux-arm64, win-x64 (on Linux) and osx-x64,
   osx-arm64 (on macOS, where the .NET SDK signs the executables);
4. starts the orchestrator and runs `rpa-vbinfo` from the packages on Linux x64 and Apple Silicon;
5. creates the GitHub release with the packages, `SHA256SUMS.txt` and notes generated from the commits.

The packaging commands are in `scripts/package.sh` (`scripts/package.sh <version> robot` or
`scripts/package.sh <version> portable <rid>...`), shared by the workflow and `--local`. Local builds need
mingw-w64, cmake, node and zip (`scripts/bootstrap-ubuntu.sh`); macOS packages can only be built on a Mac.
To redo a release, delete the GitHub release and the tag (`git push origin :refs/tags/v0.1.0`), then run the
script again.

## Quick start

The Windows side is not verified yet. See [Windows verification status](docs/PLAN.md#windows-verification-status-2026-11-28)
for what is missing on the dev machine (Windows 11 ISO, mingw-w64, disk space).

```bash
scripts/bootstrap-ubuntu.sh        # once: mingw-w64, cmake, quickemu (needs sudo)
scripts/build.sh                   # builds, tests, and stages out/ (about 2 MB)

vm/create-vm.sh                    # once: Windows 11 VM in ~/vms (no sudo needed; about 35 GB disk)
#   If Microsoft blocks the scripted ISO download, the script says what to fetch in a browser. Then rerun it.
#   Start the VM. Windows installs unattended and guest-setup.ps1 runs at first logon.
vm/deploy.sh                       # copy out/ to C:\rpa in the VM
vm/run.sh smoke                    # Phase 0 smoke test on the VM's desktop
vm/run.sh 'C:\rpa\rpa\rpa.exe windows'
```

Start and stop the servers:

```bash
scripts/services.sh start|stop|restart|status [orchestrator|studio|all]   # Linux: orchestrator + Studio preview (fake data)
```
```powershell
.\services.ps1 start|stop|restart|status [orchestrator|studio|all]       # Windows (in C:\rpa or scripts\): orchestrator + real Studio
```

On Linux, `studio` is a UI preview with canned data (`scripts/studio-preview.mjs`), because `rpa studio` drives the
Windows desktop. Logs, pid files and orchestrator data go to `~/.local/share/rpa` (Linux) or `%LOCALAPPDATA%\rpa` (Windows).

`vm/run.sh` runs commands through a scheduled task on the *interactive* desktop. A plain SSH
session can't see desktop windows.

## CLI

```
rpa drivers
rpa windows [--all]                                  # HWND, PID, x86/x64, process, class, title
rpa inspect --title "RPA Fixture*" [--driver uia|uia2|msaa|win32|gdihook] [--depth 6] [--json]
rpa hook --title "RPA Fixture*"                      # inject the GDI hook, show its stats
rpa pick [--delay 5] [--gdihook]                     # hover an element; prints a selector (verified path per driver)
rpa pick --title "RPA Fixture*" --client 150,59      # same, scripted: a point in the window's client area
rpa record [--launch app.exe] [--out f.flow.json]    # record clicks and typing; Pause stops
rpa snip --title "App*" --client x,y,w,h --out a.png # reference image for findImage
rpa studio [--workspace dir] [--port 5170]           # web UI: edit, run, record, pick, inspect
rpa agent --server URL --token T [--base dir]        # run as a robot for an orchestrator
rpa sap-import recorded.vbs [--out f.flow.json]      # SAP GUI recorder script -> flow
rpa vbinfo app.exe [--summary] [--json]              # VB6 program: forms, controls, components, which driver each needs
rpa validate flow.json [--outline]                   # parse only; --outline lists step paths
rpa run flow.json --debug | --break 2.then.0         # debug in the terminal (breakpoints, stepping, variables)
rpa run flow.json [--var name=value ...]             # execute; exit code 0 = passed
                  [--artifacts dir | --no-artifacts] # result.json + a screenshot of each failed step (default: runs/<flow>-<time>)
```

`rpa vbinfo` only reads the file, so it also runs on Linux: `dotnet out/vbinfo/rpa-vbinfo.dll app.exe`
(or `dotnet run --project src/Rpa.VbInfo -- app.exe`). It lists every form and control, marks the windowless ones
(Label, Image, Shape, Line) that only the GDI hook or OCR can reach, names the ActiveX files the app needs, and
flags subclassing and self-drawn text. Run it first on a new VB6 app to see which drivers it will need.

Flow steps: `launch`, `wait`, `click`, `typeText`, `getText`, `press`, `if`, `loop`, `set`, `log`, `assert`, `close`;
error handling: `try`/`catch`/`finally`, `retry`, `fail`;
SAP GUI: `sapConnect`, `sapTransaction`, `sapSet`, `sapPress`, `sapSendKey`, `sapGetText`, `sapWait`, `sapStatus`,
`sapReadGrid`, `sapCall` (see [docs/SAP.md](docs/SAP.md));
data: `readTable`, `writeTable`, `appendRow`; image: `findImage`; browser: `browserOpen`, `browserGoto`, `browserClick`,
`browserType`, `browserGetText`, `browserWait`, `browserEval`, `browserClose`.
Text supports `${var}`; conditions support `== != > >= < <= contains startsWith matches && || !`.
See `samples/` for working flows against the fixtures. Add `"$schema": "../schema/flow.schema.json"`
to a flow file for completion and validation in VS Code and other editors. The schema is generated from
the C# types; after changing them, regenerate it with `UPDATE_SCHEMA=1 dotnet test --project tests/Rpa.Core.Tests`.
