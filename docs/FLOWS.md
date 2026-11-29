# Writing flows

A flow is a JSON file with variables and a list of steps. `rpa run my.flow.json` runs it.
Add `"$schema": "../schema/flow.schema.json"` (adjust the path) to get completion and validation in your editor.

```json
{
  "$schema": "../schema/flow.schema.json",
  "name": "fill-customer",
  "variables": { "first": "Ada", "last": "Lovelace" },
  "steps": [
    { "type": "launch", "path": "C:\\Apps\\Legacy\\legacy.exe" },
    { "type": "wait", "for": { "window": { "title": "Customer*" }, "paths": [{ "driver": "win32" }] } },
    { "type": "typeText", "text": "${first}", "target": { "...": "a selector, see below" } },
    { "type": "click", "target": { "...": "a selector" } }
  ]
}
```

## Steps

**Keyboard-driven apps.** Many old apps are fastest to drive like their users do, with the keyboard:

```json
{ "type": "press", "keys": "Alt+N", "window": { "title": "Billing*" } },
{ "type": "typeText", "text": "${row.Name}", "window": { "title": "Billing*" } },
{ "type": "press", "keys": "Tab" },
{ "type": "typeText", "text": "${row.Amount}" },
{ "type": "press", "keys": "Tab Tab Enter" }
```

This needs no selectors, but it depends on the tab order and on which field has the focus when the step
starts. Prefer selectors where a driver can see the field, and add a `wait` before typing into a form
that is still loading.

| Step | Fields | What it does |
|---|---|---|
| `launch` | `path`, `arguments`, `workingDirectory` | Starts a program. A relative path resolves against the flow file's folder. |
| `wait` | `for` (selector), `timeout` | Waits until the element exists. Without `for`, sleeps for `timeout`. |
| `click` | `target`, `button` (`left`/`right`/`middle`), `double` | Clicks the element. |
| `click` (point) | `window`, `at` (`"x,y"`), `button`, `double` | Clicks a point in the window with the real mouse: physical pixels from the top-left of its client area, as reported by `rpa pick --client` and used by `rpa snip`. The last resort for screens no driver can read; it breaks when the layout moves. |
| `typeText` | `target`, `text`, `clearFirst` (default true) | Sets the element's text. |
| `typeText` (focused) | `text`, `window`, `clearFirst` (default false) | No `target`: types real keystrokes into the control that has the keyboard focus, after bringing `window` to the front. For keyboard-driven apps: `press` Tab to reach a field, then type. `clearFirst` sends Home, Shift+End, Delete first, which clears a single-line field. In `text`, a new line is Enter and a tab character is Tab. |
| `getText` | `target`, `into` | Reads the element's text into a variable. |
| `if` | `condition`, `then`, `else` | Runs one of two step lists. |
| `loop` | `over`, `as` (default `item`), `body` | Runs `body` for each item of a list variable (or a comma-separated string). |
| `set` | `name`, `value` | Sets a variable. |
| `log` | `message` | Writes a line to the run log. |
| `assert` | `condition`, `message` | Fails the flow when the condition is false. |
| `close` | `window` | Sends WM_CLOSE to every matching window. |
| `press` | `keys`, `window` | Presses keys in the foreground window: `"Enter"`, `"Ctrl+S"`, `"Tab Tab Enter"`. With `window`, activates it first. Modifiers: `Ctrl`, `Shift`, `Alt`, `Win`. |

**Error handling:**

| Step | Fields | What it does |
|---|---|---|
| `try` | `try`, `catch`, `finally`, `errorInto` (default `error`) | Runs the `try` steps. If one fails, runs `catch` with `${error.message}`, `${error.step}` (step id) and `${error.type}`. `finally` runs in every case. Without a `catch` list the error is passed on after `finally`; an empty `catch` list swallows it. |
| `retry` | `times` (default 3), `delay` (default 1 s), `body` | Runs `body` again when a step in it fails, up to `times` attempts in total. `${attempt}` is the attempt number. The last failure is passed on. |
| `fail` | `message` | Stops with an error: rethrow from a catch list, or stop when a business rule is broken. |

```json
{ "type": "try",
  "try": [
    { "type": "retry", "times": 3, "delay": "00:00:05", "body": [
      { "type": "click", "target": { "...": "the Save button" } },
      { "type": "wait", "for": { "...": "the 'Saved' message" } } ] } ],
  "catch": [
    { "type": "appendRow", "file": "errors.csv", "values": { "Customer": "${row.Name}", "Error": "${error.message}" } } ] }
```

In run results, a failure that a `try` or `retry` handled has the status `failedHandled`, not `failed`.
`continueOnError: true` on a single step still works: the step's failure is logged and the flow goes on.

**SAP GUI steps:** `sapConnect`, `sapTransaction`, `sapSet`, `sapPress`, `sapSendKey`, `sapGetText`, `sapWait`,
`sapStatus`, `sapReadGrid`, `sapCall`. See [SAP.md](SAP.md).

**Data steps** (no Office needed):

| Step | Fields | What it does |
|---|---|---|
| `readTable` | `file` (.xlsx, .xlsm, .csv, .tsv), `sheet`, `into`, `hasHeader` | Reads rows into a list. Each row is an object keyed by the header. |
| `writeTable` | `file`, `sheet`, `from` | Writes a list of rows, replacing the sheet or file. |
| `appendRow` | `file`, `sheet`, `values` | Appends one row, creating the file and header if needed. New columns are added. |

**Image step:**

| Step | Fields | What it does |
|---|---|---|
| `findImage` | `window`, `image` (PNG), `threshold` (0.9), `click`, `button`, `double`, `into`, `required` | Finds a reference picture in the window. Optionally clicks its center. `into` gets `{x, y, width, height, score}`. Cut references with `rpa snip` at the same display scale the robot runs at. |

**Browser steps** (Edge or Chrome through the DevTools protocol; no drivers to install):

| Step | Fields | What it does |
|---|---|---|
| `browserOpen` | `browser` (`edge`, `chrome` or a path), `url`, `profile`, `headless` | Starts the browser with a dedicated profile (not your everyday one) and opens the page. A relative `url` is a file next to the flow. |
| `browserGoto` | `url` | Navigates and waits for the page to load. |
| `browserClick` | `css` | Waits for the element to be visible and clicks it (browser input events: works headless and in the background). |
| `browserType` | `css`, `text`, `clearFirst` | Types into an input, textarea or editable element. |
| `browserGetText` | `css`, `into`, `attribute` | Reads the text, a form value, or an attribute/property such as `href`. |
| `browserWait` | `css`, `state` (`visible`, `present`, `gone`) | Waits for an element state. |
| `browserEval` | `script`, `into` | Runs JavaScript; the JSON result goes into a variable. |
| `browserClose` | | Closes the browser. |

Every step also takes `label` (shown in logs and results), `timeout` (`"00:00:10"`, the default for
element lookups) and `continueOnError`.

## Variables and conditions

- `${name}` inside any text, selector value or path is replaced with the variable's value. `$${` writes a literal `${`.
- `--var name=value` on the command line overrides a variable.
- Dotted names reach into rows and objects: `${row.Name}`, `${row.First Name}`, `${rows.0.Name}`, `${rows.count}`.
  Variables may be JSON objects and arrays in the flow's `variables`.
- Conditions: `operand [op operand]`, joined with `&&` / `||`, negated with `!`.
  Operands are `${var}`, `'text'`, `"text"`, numbers, `true` and `false`.
  Operators: `== != > >= < <= contains startsWith matches` (`matches` takes a regex).
  Numbers compare numerically when both sides parse, and `1,200.00` counts as a number.
  A bare operand is true when it is non-empty, non-zero and not `false`.

## Selectors

A selector names the window, then gives one or more **paths**. Each path belongs to one driver, and
the robot tries the paths in order until one finds the element:

```json
{
  "window": { "process": "legacy.exe", "class": "ThunderRT6FormDC", "title": "Customer*" },
  "paths": [
    { "driver": "uia",     "steps": [{ "scope": "descendants", "match": { "id": "txtFirst" } }] },
    { "driver": "win32",   "steps": [{ "match": { "class": "ThunderRT6TextBox", "ctrlId": "3" } }] },
    { "driver": "gdihook", "steps": [{ "match": { "text": "First name:" } }] }
  ]
}
```

- **Match values** are exact and case-insensitive. `*` and `?` are wildcards, and `re:` starts a regular expression (`"re:^INV\\d+$"`).
- **Properties:** `role`, `name`, `id` (automation id), `class`, `text`, plus driver extras:
  `ctrlId` (win32, msaa), `defaultAction`, `state` (msaa), `framework` (uia), `raw` (gdihook).
  `vision` elements have `role` `text` and `text`/`name` from OCR.
- **Step options:** `scope` is `children` (default) or `descendants`. `index` picks the n-th match (0-based).

**Record instead of writing.** Run `rpa record --launch C:\path\app.exe`, or use the Record tab in
Studio, then work in the app. Press **Pause** to stop. Each click is replayed after a short delay while
the robot captures the element. Typing into a field becomes one `typeText`, and Enter, Tab and shortcuts
become `press` steps. Typing into a field records the characters you typed, not the field's final value.
A later run of typing into the same field continues it (`clearFirst: false`).

Recorder limitations:
- Drags are replayed but not recorded.
- Ctrl+click and Shift+click are replayed with the modifier but recorded as plain clicks.
- Accented characters typed with dead keys are not recorded.
- If Windows removes the low-level hooks (for example after a long system stall), recording stops silently.
  Check the event count in Studio, or the log in the terminal.

**Do not write selectors by hand.** Hover over an element and run `rpa pick`. It prints a selector
with a verified path for every driver that can see the element. To see everything a driver sees in
a window, run `rpa inspect --title "Customer*" --driver msaa`.

## Debugging

**In Studio.** Click the dot (●) at the left of a step to set a breakpoint (kept per flow in this browser),
then click **Debug** or press F5. The run pauses before each step with a breakpoint, highlights it, and
shows the variables. While paused:

| Key | Button | What it does |
|---|---|---|
| F5 | Continue | Run to the next breakpoint. When nothing runs, F5 starts debugging. |
| F10 | Step over | Run this step, including any steps inside it, and pause at the next one. |
| F11 | Step into | Pause at the very next step, also inside an `if`, `loop`, `try` or `retry`. |
| Shift+F11 | Step out | Run to the end of the current step list. |
| Shift+F5 | Stop | Cancel the run. |

When nothing runs, F10 or F11 starts debugging paused at the first step. Click a variable's value to
change it before the run continues. Type a name (`row.Name`) or a text with `${...}` in the watch box to
evaluate it. Breakpoints set or cleared during a run apply at once. Breakpoints in a loop pause on every
iteration.

**In the terminal.** `rpa run flow.json --debug` pauses before the first step. `--break <path>` (repeatable)
sets breakpoints without pausing at the start. Paths are a step's place in the JSON: `0` is the first step,
`2.then.1` the second step in the `then` list of the third step, `3.body.0`, `4.catch.0`.
`rpa validate flow.json --outline` lists every step with its path. When paused, type `h` for the commands:
`c` continue, `n` (or Enter) step over, `s` step into, `o` step out, `v` variables, `p <expr>` print,
`set name=value`, `b <path>` toggle a breakpoint, `l` outline, `q` stop.

Step results (`result.json`, Studio's run log) include each step's `path` too.

## Choosing drivers

| Driver | Use for | Notes |
|---|---|---|
| `uia` / `uia2` | Modern apps: WPF, WinForms, UWP, Qt, Electron | Uses Invoke and Value patterns, so it works even when the control is covered. `uia2` sometimes sees more in older WinForms/Win32 apps. |
| `msaa` | MFC, ActiveX/OCX controls (VB6), Delphi | Default actions ("Press", "Check"), `accValue`. |
| `win32` | Any control with its own window (`ThunderRT6TextBox`, `Edit`, `Button`) | Text through WM_SETTEXT, no focus needed. Stable `ctrlId`. |
| `gdihook` | Text with **no window**: VB6 labels, painted buttons, owner-drawn grids | Injects a DLL into the app on first use. Actions are real mouse clicks and keystrokes. |
| `java` | Java Swing/AWT apps | Java Access Bridge: enable it once with `jabswitch -enable`, then restart the app. Uses Java's own actions and `setTextContents`, with real input as the fallback. **Not yet verified on Windows.** |
| `vision` | Text no other driver can see: DirectWrite/GDI+ text, Citrix/RDP, canvases | OCR built into Windows (installed OCR languages). Slow, and characters can be misread, so match with patterns (`re:`, `*`). |

Put the most precise driver first and keep a second path as a fallback. For a VB6 form, a good order
is usually `msaa`, then `win32`, then `gdihook` for labels and painted controls.

## Results

Each run writes `runs/<flow>-<time>/result.json` (every step with status, duration and error) and a
screenshot of the screen at the failing step. `--artifacts <dir>` changes the folder; `--no-artifacts`
turns this off. The exit code is 0 when the flow passed and 1 when it failed.

## Requirements at run time

- **Unlocked, interactive desktop.** Real input and screenshots need a logged-in, unlocked session.
  Over SSH, use `vm/guest/Invoke-Interactive.ps1` (see `vm/run.sh`).
- **Same privilege level as the app.** Windows blocks input and injection from a normal process into
  an elevated one (UIPI). Run the robot elevated to automate elevated apps.
- **gdihook binaries.** `rpa-gdihook-{x86,x64}.dll` and `rpa-inject-{x86,x64}.exe` must be in
  `..\native` next to `rpa.exe`, or in the folder that `RPA_NATIVE_DIR` names.
