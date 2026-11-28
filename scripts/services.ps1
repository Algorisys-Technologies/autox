<#
.SYNOPSIS
  Start, stop and check the rpa servers on Windows.

.DESCRIPTION
  orchestrator  The orchestrator server and web console (orchestrator\rpa-orchestrator.dll).
                Needs the .NET 10 ASP.NET Core runtime.
  studio        Studio (rpa.exe studio): the local web UI to edit, record, inspect and run flows.
                Needs the .NET 10 Desktop and ASP.NET Core runtimes. Run it in your logged-in desktop session:
                it drives the desktop.

  Works from the repo (uses out\ after scripts/build.sh) and from a deployed drop such as C:\rpa,
  where build.sh puts this script next to the rpa, orchestrator and studio folders.

.EXAMPLE
  .\services.ps1 start
  .\services.ps1 stop orchestrator
  .\services.ps1 status

.NOTES
  Environment:
    RPA_HOME         folder holding rpa\, orchestrator\, studio\ and samples\   (default: found from this script)
    RPA_STATE_DIR    pid files, logs and orchestrator data                     (default: %LOCALAPPDATA%\rpa)
    RPA_ORCH_URLS    orchestrator listen address                               (default: http://127.0.0.1:5180)
    RPA_ADMIN_TOKEN  orchestrator admin token. If unset, the orchestrator creates one on first start
                     and this script prints it from the log.
    RPA_STUDIO_PORT  Studio port                                               (default: 5170)
    RPA_WORKSPACE    Studio flow folder                                        (default: samples\)
#>
param(
    [Parameter(Position = 0)][ValidateSet('start', 'stop', 'restart', 'status')][string]$Action = 'status',
    [Parameter(Position = 1)][ValidateSet('orchestrator', 'studio', 'all')][string]$Server = 'all',
    [switch]$NoBrowser
)
$ErrorActionPreference = 'Stop'

function Find-Home {
    if ($env:RPA_HOME) { return $env:RPA_HOME }
    foreach ($c in @((Join-Path $PSScriptRoot '..\out'), $PSScriptRoot, (Join-Path $PSScriptRoot '..'))) {
        if ((Test-Path (Join-Path $c 'orchestrator')) -or (Test-Path (Join-Path $c 'rpa\rpa.exe'))) { return (Resolve-Path $c).Path }
    }
    throw "Cannot find the rpa files. Run scripts/build.sh, or set RPA_HOME to the folder holding rpa\ and orchestrator\."
}

$RpaHome = Find-Home
$State = if ($env:RPA_STATE_DIR) { $env:RPA_STATE_DIR } else { Join-Path $env:LOCALAPPDATA 'rpa' }
$OrchUrls = if ($env:RPA_ORCH_URLS) { $env:RPA_ORCH_URLS } else { 'http://127.0.0.1:5180' }
$StudioPort = if ($env:RPA_STUDIO_PORT) { $env:RPA_STUDIO_PORT } else { '5170' }
$Workspace = if ($env:RPA_WORKSPACE) { $env:RPA_WORKSPACE } else { Join-Path $RpaHome 'samples' }
New-Item -ItemType Directory -Force $State | Out-Null

function PidFile($name) { Join-Path $State "$name.pid" }
function LogFile($name) { Join-Path $State "$name.log" }

function Get-Running($name) {
    $f = PidFile $name
    if (-not (Test-Path $f)) { return $null }
    $p = Get-Process -Id ([int](Get-Content $f -Raw)) -ErrorAction SilentlyContinue
    if ($p -and -not $p.HasExited) { return $p }
    Remove-Item $f -ErrorAction SilentlyContinue
    return $null
}

function Wait-Http($url, $seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        try { Invoke-WebRequest $url -UseBasicParsing -TimeoutSec 2 | Out-Null; return $true }
        catch { if ($_.Exception.Response) { return $true } }   # any HTTP answer means it is listening
        Start-Sleep -Milliseconds 250
    }
    return $false
}

function Start-Logged($name, $file, $arguments, $workDir) {
    $log = LogFile $name
    $p = Start-Process -FilePath $file -ArgumentList $arguments -WorkingDirectory $workDir -WindowStyle Hidden `
        -RedirectStandardOutput $log -RedirectStandardError "$log.err" -PassThru
    Set-Content (PidFile $name) $p.Id
    return $p
}

function Show-Failure($name) {
    Write-Host "${name}: did not start. Last lines of $(LogFile $name):" -ForegroundColor Red
    foreach ($f in @((LogFile $name), "$(LogFile $name).err")) { if (Test-Path $f) { Get-Content $f -Tail 20 } }
    Stop-One $name | Out-Null
}

function Start-Orchestrator {
    if ($p = Get-Running 'orchestrator') { Write-Host "orchestrator: already running (pid $($p.Id))"; return }
    $dir = Join-Path $RpaHome 'orchestrator'
    if (-not (Test-Path (Join-Path $dir 'rpa-orchestrator.dll'))) { throw "orchestrator: $dir not found. Run scripts/build.sh first." }
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'orchestrator: dotnet not found. Install the .NET 10 ASP.NET Core runtime.' }
    if ($env:RPA_ADMIN_TOKEN) { $env:Orchestrator__AdminToken = $env:RPA_ADMIN_TOKEN }
    $data = Join-Path $State 'orchestrator-data'
    # --contentRoot lets it find wwwroot (the web console).
    $p = Start-Logged 'orchestrator' 'dotnet' @('rpa-orchestrator.dll', '--contentRoot', "`"$dir`"", '--urls', $OrchUrls, "--Orchestrator:DataDir=`"$data`"") $dir
    $url = ($OrchUrls -split ';')[0] -replace '0\.0\.0\.0|\*|\+', '127.0.0.1'
    if (-not (Wait-Http "$url/" 20)) { Show-Failure 'orchestrator'; return }
    Write-Host "orchestrator: running at $url/ (pid $($p.Id), log $(LogFile 'orchestrator'))"
    $line = Select-String -Path (LogFile 'orchestrator') -Pattern 'Admin token.*?(adm_\S+)' | Select-Object -First 1
    if ($line) { Write-Host "orchestrator: first start. Admin token (shown once, save it): $($line.Matches[0].Groups[1].Value)" -ForegroundColor Yellow }
    elseif ($env:RPA_ADMIN_TOKEN) { Write-Host 'orchestrator: sign in with $env:RPA_ADMIN_TOKEN' }
    else { Write-Host 'orchestrator: sign in with the admin token printed on its first start' }
}

function Start-Studio {
    if ($p = Get-Running 'studio') { Write-Host "studio: already running (pid $($p.Id))"; Show-StudioUrl; return }
    $exe = Join-Path $RpaHome 'rpa\rpa.exe'
    if (-not (Test-Path $exe)) { throw "studio: $exe not found. Run scripts/build.sh first." }
    $p = Start-Logged 'studio' $exe @('studio', '--workspace', "`"$Workspace`"", '--port', $StudioPort, '--no-browser') (Split-Path $exe)
    if (-not (Wait-Http "http://127.0.0.1:$StudioPort/" 20)) { Show-Failure 'studio'; return }
    Write-Host "studio: running (pid $($p.Id), workspace $Workspace)"
    Show-StudioUrl -Open:(-not $NoBrowser)
}

function Show-StudioUrl([switch]$Open) {
    # Studio makes a new access token on every start and prints the URL with it.
    $line = Select-String -Path (LogFile 'studio') -Pattern 'Studio:\s*(\S+)' | Select-Object -First 1
    if (-not $line) { return }
    $url = $line.Matches[0].Groups[1].Value
    Write-Host "studio: $url"
    if ($Open) { Start-Process $url }
}

function Stop-One($name) {
    $p = Get-Running $name
    if (-not $p) { Write-Host "${name}: not running"; return }
    # Studio and the orchestrator hold no state that needs a graceful shutdown: SQLite commits each write.
    Stop-Process -Id $p.Id -Force
    $p.WaitForExit(10000) | Out-Null
    Remove-Item (PidFile $name) -ErrorAction SilentlyContinue
    Write-Host "${name}: stopped"
}

function Show-Status($name) {
    if ($p = Get-Running $name) { Write-Host "${name}: running (pid $($p.Id), log $(LogFile $name))"; if ($name -eq 'studio') { Show-StudioUrl } }
    else { Write-Host "${name}: stopped" }
}

$names = if ($Server -eq 'all') { @('orchestrator', 'studio') } else { @($Server) }
foreach ($n in $names) {
    $start = if ($n -eq 'orchestrator') { { Start-Orchestrator } } else { { Start-Studio } }
    switch ($Action) {
        'start'   { & $start }
        'stop'    { Stop-One $n }
        'restart' { Stop-One $n; & $start }
        'status'  { Show-Status $n }
    }
}
