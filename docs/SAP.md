# SAP GUI

The `sap*` steps drive SAP GUI for Windows through the **SAP GUI Scripting API**, the same interface SAP's
own script recorder uses. They address screen elements by scripting id, for example
`wnd[0]/usr/txtRSYST-BNAME`, so they do not depend on screen positions, OCR or the window layout.

**Status:** the step logic and the `.vbs` importer are tested on Linux against a fake SAP GUI. The COM
connection to a real SAP GUI has not run yet; it needs Windows, SAP GUI and an SAP system.

## Requirements

- SAP GUI for Windows, with SAP Logon.
- Scripting enabled on the client: SAP GUI Options > Accessibility & Scripting > Scripting > *Enable scripting*.
  Turn off the two *Notify when a script…* options for unattended robots.
- Scripting allowed on the server: profile parameter `sapgui/user_scripting = TRUE` (ask the SAP Basis team;
  transaction RZ11).

If SAP Logon is not running, `sapConnect` starts it (`saplogon.exe` in the standard SAP GUI folder).

## Getting element ids

Record the task once with SAP's recorder: in SAP GUI, *Customize Local Layout* (Alt+F12) >
*Script Recording and Playback*, record, then save the `.vbs` file. Convert it:

```
rpa sap-import order.vbs --out order.flow.json
```

Each `session.findById("…").text = "…"` becomes `sapSet`, `.press` and `.select` become `sapPress`,
`.sendVKey n` becomes `sapSendKey`, and other method calls become `sapCall`. Recorder noise
(caret position, focus, window size) is dropped. Lines that are not literal values (VBScript variables or
expressions) are listed as skipped. Then replace the recorded values with variables (`${row.Customer}`)
and add a `sapConnect` step with your logon details at the top.

You can also read ids from a live SAP GUI with *Scripting Tracker*, a free community tool.

## Steps

| Step | Fields | What it does |
|---|---|---|
| `sapConnect` | `connection`, `session` (0), `client`, `user`, `password`, `language` | Uses the open connection whose SAP Logon entry is `connection`, or opens it. Without `connection`, the first open connection. With `user`, logs on when the logon screen is shown and fails with the status bar text if the logon is refused. Use a vault secret for the password: `"${secrets.sapPassword}"`. |
| `sapTransaction` | `code` | Starts a transaction, like typing `/nVA01`. |
| `sapSet` | `id`, `value`, `property` (`text`) | Sets a field. `property: "key"` picks a combo box entry by key; `"selected"` with `true`/`false` sets a check box or radio button. |
| `sapPress` | `id` | Presses a button. Selects a tab, radio button or menu item. Toggles a check box. |
| `sapSendKey` | `keys` (`Enter`), `window` (`wnd[0]`) | `Enter`, `F1`–`F12` with `Shift`/`Ctrl`, `Back` (F3), `Exit` (Shift+F3), `Cancel` (F12), `Save` (F11), or a VKey number. |
| `sapGetText` | `id`, `into`, `property` (`text`) | Reads a property. |
| `sapWait` | `id`, `gone`, `required` (true), `into` | Waits for an element, e.g. a popup `wnd[1]`, or for it to go. With `required: false`, `into` gets true/false instead of failing. |
| `sapStatus` | `into` (`status`), `failOnError` | Reads the status bar: `${status.text}`, `${status.type}` (S, W, E, A, I, or empty). `failOnError` fails on E and A. |
| `sapReadGrid` | `id`, `into`, `columns`, `maxRows` | Reads an ALV grid into a list of rows keyed by technical column name (`${rows.0.MATNR}`). Pages through the grid so every row loads. |
| `sapCall` | `id`, `method`, `args`, `into` | Calls any scripting method: `setCurrentCell`, `doubleClickCurrentCell`, `selectContextMenuItem`, `pressToolbarButton`… |

Every step waits up to its `timeout` for the element to exist. When an element is missing, the error names the
id, the current transaction and the status bar text.

```json
{ "type": "sapConnect", "connection": "PRD - Production", "client": "100",
  "user": "RPA_BOT", "password": "${secrets.sapPassword}", "language": "EN" },
{ "type": "loop", "over": "orders", "as": "o", "body": [
  { "type": "sapTransaction", "code": "VA01" },
  { "type": "sapSet", "id": "wnd[0]/usr/ctxtVBAK-AUART", "value": "OR" },
  { "type": "sapSendKey", "keys": "Enter" },
  { "type": "sapSet", "id": "wnd[0]/usr/subSUBSCREEN_HEADER:SAPMV45A:4021/subPART-SUB:SAPMV45A:4701/ctxtKUAGV-KUNNR", "value": "${o.Customer}" },
  { "type": "sapPress", "id": "wnd[0]/tbar[0]/btn[11]" },
  { "type": "sapStatus", "into": "st", "failOnError": true },
  { "type": "appendRow", "file": "results.csv", "values": { "Customer": "${o.Customer}", "Result": "${st.text}" } } ] }
```

## Limits

- Scripting must be allowed by the SAP system. Some companies disable it in production.
- Table controls (`GuiTableControl`, the older non-ALV tables) have no `sapReadGrid`: read cells with
  `sapGetText` on ids such as `wnd[0]/usr/tblSAPMV45ATCTRL_U_ERF_AUFTRAG/txtVBAP-POSNR[0,0]`.
- SAP GUI for Java and SAP GUI for HTML (Fiori in a browser) are not covered; use the browser steps for the latter.
