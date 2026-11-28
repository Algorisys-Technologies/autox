# Test fixtures

Each fixture shows the same "customer form" built with a different UI technology, so
every driver is tested against a known screen.

| Fixture | Built on | What it exercises |
|---|---|---|
| `win32-form` (x86 + x64) | Ubuntu (mingw-w64) | win32 driver (EDIT/BUTTON), and windowless painted labels, a fake button and a grid via `ExtTextOutW`/`TextOutW` for the gdihook driver. The x86 build stands in for 32-bit legacy apps such as VB6. |
| `winforms-form` | Ubuntu (`dotnet build`) | uia driver (TextBox, Button, DataGridView), and a `TextRenderer`-painted panel (GDI) for gdihook |

Planned, built inside the Windows VM:

| Fixture | Why |
|---|---|
| Lazarus/Free Pascal form | `TLabel`, `TShape` and `TPaintBox` are windowless, like Delphi apps |
| twinBASIC form | VB6-compatible windowless labels and VB-style controls |
| Real VB6 freeware apps | The genuine msvbvm60 runtime (`ThunderRT6*` classes) |
| WPF app | UIA-only, no child HWNDs |
| Java Swing app | Java Access Bridge driver (later) |
