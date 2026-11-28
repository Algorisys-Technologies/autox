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

# Phase 1: flows run end to end against fresh fixture instances.
foreach ($run in @(
        @{ Name = 'flow: win32 fixture x86 (WM_SETTEXT, real click)'; Args = @('run', (Join-Path $Root 'samples\win32-fixture.flow.json'), '--var', 'arch=x86') },
        @{ Name = 'flow: win32 fixture x64'; Args = @('run', (Join-Path $Root 'samples\win32-fixture.flow.json'), '--var', 'arch=x64') },
        @{ Name = 'flow: msaa on win32 fixture x86 (accValue, accDoDefaultAction)'; Args = @('run', (Join-Path $Root 'samples\msaa-fixture.flow.json')) },
        @{ Name = 'flow: gdihook on win32 fixture x86 (labels, painted button, grid, memory DC, glyphs)'; Args = @('run', (Join-Path $Root 'samples\gdihook-fixture.flow.json'), '--var', 'arch=x86') },
        @{ Name = 'flow: gdihook on win32 fixture x64'; Args = @('run', (Join-Path $Root 'samples\gdihook-fixture.flow.json'), '--var', 'arch=x64') },
        @{ Name = 'flow: gdihook on WinForms painted panel (DrawText)'; Args = @('run', (Join-Path $Root 'samples\gdihook-winforms.flow.json')) },
        @{ Name = 'flow: winforms fixture (UIA Value + Invoke)'; Args = @('run', (Join-Path $Root 'samples\winforms-fixture.flow.json')) })) {
    $o = Rpa $run.Args
    Write-Host $o
    Check $run.Name { $o -match 'PASSED' }
}
Get-Process fixture-* -ErrorAction SilentlyContinue | Stop-Process -Force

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
