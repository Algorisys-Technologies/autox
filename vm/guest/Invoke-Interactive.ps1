<#
  Runs a command on the logged-in user's interactive desktop and prints its output.

  Why: an SSH session on Windows runs in a separate, non-interactive window station. From there
  UI Automation and EnumWindows cannot see the user's desktop apps. This script starts the command
  through a one-off scheduled task with LogonType Interactive, so it runs in the console session.

  Usage (in the VM, or from the host via vm/run.sh):
    Invoke-Interactive.ps1 -Command 'C:\rpa\rpa\rpa.exe windows'
#>
param(
    [Parameter(Mandatory)] [string] $Command,
    [int] $TimeoutSec = 600,
    [string] $WorkingDirectory = $(if (Test-Path C:\rpa) { 'C:\rpa' } else { $env:USERPROFILE })
)
$ErrorActionPreference = 'Stop'
$id = [guid]::NewGuid().ToString('N').Substring(0, 8)
$out = Join-Path $env:TEMP "rpa-$id.out"
$done = Join-Path $env:TEMP "rpa-$id.done"
$task = "rpa-interactive-$id"

# /V:ON + !ERRORLEVEL!: delayed expansion, so the exit code is read after the command ran
# (%ERRORLEVEL% would be expanded when the line is parsed, before the command runs).
$cmdLine = "/V:ON /c $Command > `"$out`" 2>&1 & echo !ERRORLEVEL! > `"$done`""
$action = New-ScheduledTaskAction -Execute 'cmd.exe' -Argument $cmdLine -WorkingDirectory $WorkingDirectory
$principal = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Limited
Register-ScheduledTask -TaskName $task -Action $action -Principal $principal | Out-Null
try {
    Start-ScheduledTask -TaskName $task
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while (-not (Test-Path $done)) {
        if ((Get-Date) -gt $deadline) { throw "Timed out after $TimeoutSec s: $Command" }
        Start-Sleep -Milliseconds 300
    }
    Start-Sleep -Milliseconds 200
    if (Test-Path $out) { Get-Content $out -Encoding UTF8 }
    $code = [int](Get-Content $done | Select-Object -First 1).Trim()
    exit $code
}
finally {
    Unregister-ScheduledTask -TaskName $task -Confirm:$false -ErrorAction SilentlyContinue
    Remove-Item $out, $done -ErrorAction SilentlyContinue
}
