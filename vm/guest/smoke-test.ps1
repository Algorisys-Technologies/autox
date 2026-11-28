<#
  Phase 0/1 smoke test. Run on an interactive desktop (in the VM through Invoke-Interactive.ps1, or on a CI runner).
  Starts the fixtures and checks that rpa.exe can see them through the expected drivers.
    smoke-test.ps1 [-Root C:\rpa]
#>
param([string] $Root = (Split-Path $PSScriptRoot -Parent))
$ErrorActionPreference = 'Stop'
Set-Location $Root   # flows write run artifacts to .\runs
$rpa = Join-Path $Root 'rpa\rpa.exe'
$fx = Join-Path $Root 'fixtures'
$failures = 0

function Check([string] $name, [scriptblock] $test) {
    try {
        if (& $test) { Write-Host "PASS  $name" } else { Write-Host "FAIL  $name"; $script:failures++ }
    } catch { Write-Host "FAIL  $name : $_"; $script:failures++ }
}

function Rpa([string[]] $argv) { (& $rpa @argv 2>&1 | Out-String) }
function RpaJson([string[]] $argv) { (& $rpa @argv 2>$null | Out-String) }   # stdout only: inspect writes notes to stderr

$procs = @()
try {
    $procs += Start-Process (Join-Path $fx 'fixture-win32-x86.exe') -PassThru
    $procs += Start-Process (Join-Path $fx 'fixture-win32-x64.exe') -PassThru
    $procs += Start-Process (Join-Path $fx 'fixture-winforms.exe') -PassThru
    Start-Sleep -Seconds 4

    Check 'rpa drivers lists uia and win32' { $o = Rpa @('drivers'); $o -match 'uia' -and $o -match 'win32' }

    $windows = Rpa @('windows')
    Write-Host $windows
    Check 'x86 fixture detected as x86 process' { $windows -match 'x86\s+fixture-win32-x86\.exe' }
    Check 'x64 fixture detected as x64 process' { $windows -match 'x64\s+fixture-win32-x64\.exe' }

    $w32 = Rpa @('inspect', '--title', 'RPA Fixture - Win32 (x86)', '--driver', 'win32')
    Write-Host $w32
    Check 'win32 driver sees EDIT controls in the x86 fixture' { ([regex]::Matches($w32, 'edit .*class=Edit')).Count -ge 2 }
    Check 'win32 driver sees the Clear button' { $w32 -match 'button "Clear"' }
    Check 'win32 driver cannot see the painted Save (expected; gdihook covers it)' { $w32 -notmatch '"\s*Save"' }

    $msaa = Rpa @('inspect', '--title', 'RPA Fixture - Win32 (x86)', '--driver', 'msaa')
    Write-Host $msaa
    Check 'msaa driver sees the Clear push button with default action Press' { $msaa -match 'button "Clear".*defaultAction=Press' }
    Check 'msaa driver sees both edits' { ([regex]::Matches($msaa, '(?m)^\s+edit ')).Count -ge 2 }

    $uia = Rpa @('inspect', '--title', 'RPA Fixture - WinForms', '--driver', 'uia', '--depth', '4')
    Write-Host $uia
    Check 'uia driver sees WinForms btnSave by AutomationId' { $uia -match '#btnSave' }
    Check 'uia driver sees the DataGridView' { $uia -match '#gridOrders' }

    $hook = Rpa @('hook', '--title', 'RPA Fixture - Win32 (x86)')
    Write-Host $hook
    Check 'gdihook injects into the x86 fixture' { $hook -match 'STATS surfaces=\d+ runs=[1-9]' }
    $gdi = Rpa @('inspect', '--title', 'RPA Fixture - Win32 (x86)', '--driver', 'gdihook')
    Write-Host $gdi
    Check 'gdihook sees the windowless label and painted Save' { $gdi -match 'text "First name:"' -and $gdi -match 'text "Save"' }

    $pickEdit = Rpa @('pick', '--title', 'RPA Fixture - Win32 (x86)', '--client', '150,59')
    Write-Host $pickEdit
    Check 'pick builds a verified win32 selector for the last-name edit' { $pickEdit -match '"ctrlId": "102"' }
    $pickSave = Rpa @('pick', '--title', 'RPA Fixture - Win32 (x86)', '--client', '40,100')
    Write-Host $pickSave
    Check 'pick falls back to gdihook for the painted Save' { $pickSave -match '"driver": "gdihook"' -and $pickSave -match '"(name|text)": "Save"' }

    $flow = Rpa @('validate', (Join-Path $Root 'samples\fill-customer.flow.json'))
    Check 'sample flow parses' { $flow -match 'steps parsed' }
}
finally {
    $procs | Where-Object { -not $_.HasExited } | ForEach-Object { $_.Kill() }
}

# Reference image for the findImage flow, cut from a live fixture (the painted Save is at client 16,90 90x26).
$snipProc = Start-Process (Join-Path $fx 'fixture-win32-x86.exe') -PassThru
Start-Sleep -Seconds 2
$snip = Rpa @('snip', '--title', 'RPA Fixture - Win32 (x86)', '--client', '16,90,90,26', '--out', (Join-Path $Root 'runs\save-button.png'))
Check 'snip saves a reference image' { Test-Path (Join-Path $Root 'runs\save-button.png') }
if (-not $snipProc.HasExited) { $snipProc.Kill() }

# Phase 1: flows run end to end against fresh fixture instances.
foreach ($run in @(
        @{ Name = 'flow: win32 fixture x86 (WM_SETTEXT, real click)'; Args = @('run', (Join-Path $Root 'samples\win32-fixture.flow.json'), '--var', 'arch=x86') },
        @{ Name = 'flow: win32 fixture x64'; Args = @('run', (Join-Path $Root 'samples\win32-fixture.flow.json'), '--var', 'arch=x64') },
        @{ Name = 'flow: msaa on win32 fixture x86 (accValue, accDoDefaultAction)'; Args = @('run', (Join-Path $Root 'samples\msaa-fixture.flow.json')) },
        @{ Name = 'flow: gdihook on win32 fixture x86 (labels, painted button, grid, memory DC, glyphs)'; Args = @('run', (Join-Path $Root 'samples\gdihook-fixture.flow.json'), '--var', 'arch=x86') },
        @{ Name = 'flow: gdihook on win32 fixture x64'; Args = @('run', (Join-Path $Root 'samples\gdihook-fixture.flow.json'), '--var', 'arch=x64') },
        @{ Name = 'flow: gdihook on WinForms painted panel (DrawText)'; Args = @('run', (Join-Path $Root 'samples\gdihook-winforms.flow.json')) },
        @{ Name = 'flow: data-driven (CSV in, Excel out, gdihook save per row)'; Args = @('run', (Join-Path $Root 'samples\data-driven.flow.json')) },
        @{ Name = 'flow: findImage clicks the painted Save by its picture'; Args = @('run', (Join-Path $Root 'samples\image-fixture.flow.json')) },
        @{ Name = 'flow: browser (Edge over DevTools) fills and saves a web form'; Args = @('run', (Join-Path $Root 'samples\browser.flow.json')) },
        @{ Name = 'flow: vision (OCR) on the WinForms painted panel'; Args = @('run', (Join-Path $Root 'samples\vision-winforms.flow.json')) },
        @{ Name = 'flow: winforms fixture (UIA Value + Invoke)'; Args = @('run', (Join-Path $Root 'samples\winforms-fixture.flow.json')) })) {
    $o = Rpa $run.Args
    Write-Host $o
    Check $run.Name { $o -match 'PASSED' }
}
Get-Process fixture-* -ErrorAction SilentlyContinue | Stop-Process -Force

# Recorder end to end: input from this script is "user" input (the recorder ignores only the robot's own,
# tagged input). Record a session, check the steps, then replay the recorded flow on a fresh fixture.
Add-Type -Namespace Smoke -Name User -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
[DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, uint data, System.UIntPtr extra);
[DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, System.UIntPtr extra);
public static void Click(int x, int y) { SetCursorPos(x, y); System.Threading.Thread.Sleep(80); mouse_event(2, 0, 0, 0, System.UIntPtr.Zero); mouse_event(4, 0, 0, 0, System.UIntPtr.Zero); }
public static void Key(byte vk) { keybd_event(vk, 0, 0, System.UIntPtr.Zero); keybd_event(vk, 0, 2, System.UIntPtr.Zero); }
'@
Add-Type -AssemblyName System.Windows.Forms

function Bounds([string] $json, [scriptblock] $where) {
    # Center of the first element in an `rpa inspect --json` tree that matches $where.
    $stack = [System.Collections.Stack]::new(); $stack.Push(($json | ConvertFrom-Json))
    while ($stack.Count) {
        $n = $stack.Pop()
        if (& $where $n) {
            $m = [regex]::Match($n.Bounds, '\[(-?\d+),(-?\d+) (\d+)x(\d+)\]')
            # Parenthesize each item: in PowerShell the comma binds tighter than + and /.
            return @(([int]$m.Groups[1].Value + [int]([int]$m.Groups[3].Value / 2)), ([int]$m.Groups[2].Value + [int]([int]$m.Groups[4].Value / 2)))
        }
        foreach ($c in $n.Children) { $stack.Push($c) }
    }
    throw 'element not found in inspect output'
}

$recFlow = Join-Path $Root 'runs\recorded-smoke.flow.json'
New-Item -ItemType Directory -Force (Split-Path $recFlow) | Out-Null
Remove-Item $recFlow -ErrorAction SilentlyContinue
$recOut = Join-Path $env:TEMP 'rpa-record-smoke.out'
$rec = Start-Process $rpa -ArgumentList @('record', '--name', 'recorded-smoke', '--out', $recFlow, '--launch', (Join-Path $fx 'fixture-win32-x64.exe')) `
    -RedirectStandardOutput $recOut -PassThru -WindowStyle Minimized
try {
    Start-Sleep -Seconds 3
    $title = 'RPA Fixture - Win32 (x64)'
    $w32json = RpaJson @('inspect', '--title', $title, '--driver', 'win32', '--json')
    $first = Bounds $w32json { param($n) $n.Extra.ctrlId -eq '101' }
    $gdijson = RpaJson @('inspect', '--title', $title, '--driver', 'gdihook', '--json')
    $save = Bounds $gdijson { param($n) $n.Name -eq 'Save' }

    [Smoke.User]::Click($first[0], $first[1]); Start-Sleep -Milliseconds 1500
    [System.Windows.Forms.SendKeys]::SendWait('Grace'); Start-Sleep -Milliseconds 500
    [Smoke.User]::Key(0x09); Start-Sleep -Milliseconds 500          # Tab to the last-name edit
    [System.Windows.Forms.SendKeys]::SendWait('Hopper'); Start-Sleep -Milliseconds 500
    [Smoke.User]::Click($save[0], $save[1]); Start-Sleep -Milliseconds 2500
    [Smoke.User]::Key(0x13)                                          # Pause stops recording
    if (-not $rec.WaitForExit(20000)) { $rec.Kill() }
    Write-Host (Get-Content $recOut -Raw)

    Check 'record writes a flow' { Test-Path $recFlow }
    $recorded = Get-Content $recFlow -Raw | ConvertFrom-Json
    $types = ($recorded.steps | ForEach-Object { $_.type }) -join ','
    Check "recorded steps are launch,typeText,press,typeText,click (got $types)" { $types -eq 'launch,typeText,press,typeText,click' }
    Check 'recorded typing is merged per field' { $recorded.steps[1].text -eq 'Grace' -and $recorded.steps[3].text -eq 'Hopper' }
    Check 'recorded click on the painted Save uses gdihook' { ($recorded.steps[4].target.paths | ForEach-Object { $_.driver }) -contains 'gdihook' }
}
finally {
    if (-not $rec.HasExited) { $rec.Kill() }
    Get-Process fixture-* -ErrorAction SilentlyContinue | Stop-Process -Force
}
if (Test-Path $recFlow) {
    $o = Rpa @('run', $recFlow)
    Write-Host $o
    Check 'recorded flow replays' { $o -match 'PASSED' }
    $after = Rpa @('inspect', '--title', 'RPA Fixture - Win32 (x64)', '--driver', 'gdihook')
    Check 'replay saved the recorded names' { $after -match 'Status: saved Grace Hopper' }
    Get-Process fixture-* -ErrorAction SilentlyContinue | Stop-Process -Force
}

# Studio server: token required, API answers, UI served.
$studioOut = Join-Path $env:TEMP 'rpa-studio-smoke.out'
$studio = Start-Process $rpa -ArgumentList @('studio', '--no-browser', '--port', '5171', '--workspace', (Join-Path $Root 'samples')) `
    -RedirectStandardOutput $studioOut -PassThru -WindowStyle Hidden
try {
    $url = $null
    foreach ($i in 1..50) {
        Start-Sleep -Milliseconds 200
        if (Test-Path $studioOut) { $url = (Get-Content $studioOut | Select-String -Pattern 'http://\S+' | Select-Object -First 1).Matches.Value }
        if ($url) { break }
    }
    Check 'studio prints its URL with a token' { $url -match 'token=[0-9a-f]{32}' }
    $token = ([uri]$url).Query -replace '^\?token=', ''
    Check 'studio API refuses calls without the token' {
        try { Invoke-WebRequest 'http://127.0.0.1:5171/api/info' -UseBasicParsing | Out-Null; $false } catch { $_.Exception.Response.StatusCode.value__ -eq 401 }
    }
    Check 'studio API lists the sample flows with the token' {
        $flows = Invoke-RestMethod 'http://127.0.0.1:5171/api/flows' -Headers @{ 'X-Rpa-Token' = $token }
        ($flows | Where-Object { $_.file -eq 'win32-fixture.flow.json' -and -not $_.error }).Count -eq 1
    }
    Check 'studio serves the UI' { (Invoke-WebRequest 'http://127.0.0.1:5171/' -UseBasicParsing).Content -match 'rpa studio' }
}
finally {
    if (-not $studio.HasExited) { $studio.Kill() }
}

if ($failures -gt 0) { Write-Host "$failures check(s) failed"; exit 1 }
Write-Host 'All smoke checks passed'
