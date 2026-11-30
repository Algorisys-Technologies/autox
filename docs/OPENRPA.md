# autox compared with OpenRPA (2026-11-30)

OpenRPA (OpenIAP) was a reference when autox started. This page records where autox stands against it.

**Caveat.** The OpenRPA column is from general knowledge of the project. It was not checked against OpenRPA's
current release. The autox column marks Windows features as built, but no Windows code has run on Windows yet
(see [Windows verification status](PLAN.md#windows-verification-status-2026-11-28)).

| Area | autox | OpenRPA |
|---|---|---|
| Windowless and owner-drawn controls (VB6, Delphi, MFC) | Yes. A GDI hook records painted text and makes it clickable. MSAA, Win32 HWND, OCR and image matching are fallbacks. | Partly. UIA (FlaUI), with image and OCR as fallbacks. No painted-text hook, so painted grids and labels need image or OCR. |
| VB6 program analysis | Yes. `rpa vbinfo` reads the compiled exe and says which driver each control needs. | No |
| UIA, Java, SAP, browser | Yes, all four. Browser is Edge and Chrome over the DevTools protocol. | Yes, all four. Browser is an extension for Chrome, Edge and Firefox. |
| Terminal emulators (3270/5250) | No | Yes |
| Office, email, PDF | Excel and CSV only | Excel, Outlook mail and other Office activities |
| Inline code (C#, VB, Python, PowerShell) | No (`browserEval` only) | Yes |
| Flow model | JSON DSL, about 30 steps (`if`, `loop`, `try`, `retry`, data, browser, SAP). CLI-first, easy to diff and to generate. | Windows Workflow Foundation (XAML). Hundreds of activities, but heavy and Windows-only. |
| Designer | Web Studio: visual and JSON editor, recorder, picker, debugger with breakpoints. See [DECISIONS.md](DECISIONS.md). | WPF desktop designer and recorder, mature. |
| Orchestrator | Built in. One SQLite binary for Linux, macOS or Windows. Queue, schedules, encrypted vault, run history. Robots connect out, so they need no open ports. | OpenFlow: Node.js, MongoDB and Node-RED. More capable (workflows, forms, multi-tenant) but heavier. Some features are in the paid edition. |
| Orchestrator security | Not yet: HTTPS, users and roles, audit log are planned. | Yes |
| Unattended running (auto-logon, agent as a Windows service) | Not yet (Phase 5). | Yes |
| Packaging | Self-contained zips, not code-signed. Antivirus may flag the DLL injection. | MSI installer, established. |
| Maturity | 37 commits. Windows side untested. | Since about 2019, with a community and production users. |

## Summary

**Where autox is ahead.** Legacy apps with windowless controls, which is the reason autox exists. If the GDI hook
works on the target VB6 app, that alone sets it apart. Also a simpler setup: a CLI that runs in CI, JSON flows that
are easy to diff and to generate, and a single orchestrator binary.

**Where autox is behind.** It has not run on Windows. It has no terminal emulation, Office and email steps, or
inline code. The orchestrator has no security hardening, unattended running is not done, and installers are not
signed.

**Next.** Clear the blockers in [PLAN.md](PLAN.md#windows-verification-status-2026-11-28), pass `vm/run.sh smoke`,
and prove the GDI hook on the real VB6 app before adding features. Until then, every Windows "Yes" in the autox
column is unproven.
