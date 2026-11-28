<#
  One-time setup inside the Windows test VM. Run in an elevated PowerShell:
    powershell -ExecutionPolicy Bypass -File guest-setup.ps1 -Password '<password>'

  - installs and starts the OpenSSH server (the host deploys and runs tests over SSH)
  - makes PowerShell the default SSH shell
  - enables auto-logon. UI automation needs a logged-in, unlocked desktop session.
  - turns off the screen saver, lock screen and display sleep
  - installs the .NET 10 Desktop and ASP.NET Core runtimes (rpa.exe and the WinForms fixture are framework-dependent)
  - logs to C:\rpa-guest-setup.log

  vm/create-vm.sh adds this script to the unattended-install ISO, so it runs by itself at first logon.
  - creates C:\rpa
#>
param(
    [Parameter(Mandatory)] [string] $Password,
    [string] $User = $env:USERNAME
)
$ErrorActionPreference = 'Stop'
Start-Transcript -Path C:\rpa-guest-setup.log -Append | Out-Null

Write-Host '== OpenSSH server'
$cap = Get-WindowsCapability -Online -Name 'OpenSSH.Server*'
if ($cap.State -ne 'Installed') { Add-WindowsCapability -Online -Name $cap.Name | Out-Null }
Set-Service sshd -StartupType Automatic
Start-Service sshd
if (-not (Get-NetFirewallRule -Name 'OpenSSH-Server-In-TCP' -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -Name 'OpenSSH-Server-In-TCP' -DisplayName 'OpenSSH Server' -Enabled True -Direction Inbound -Protocol TCP -Action Allow -LocalPort 22 | Out-Null
}
New-ItemProperty -Path 'HKLM:\SOFTWARE\OpenSSH' -Name DefaultShell -Value "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe" -PropertyType String -Force | Out-Null

Write-Host '== Auto-logon'
$wl = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
Set-ItemProperty $wl AutoAdminLogon '1'
Set-ItemProperty $wl DefaultUserName $User
Set-ItemProperty $wl DefaultPassword $Password

Write-Host '== No lock screen / sleep'
powercfg /change monitor-timeout-ac 0
powercfg /change standby-timeout-ac 0
New-Item -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Personalization' -Force | Out-Null
Set-ItemProperty 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Personalization' NoLockScreen 1
Set-ItemProperty 'HKCU:\Control Panel\Desktop' ScreenSaveActive '0'

Write-Host '== .NET 10 Desktop Runtime'
# dotnet-install.ps1 instead of winget: winget is often not registered yet at first logon.
# Installing into Program Files\dotnet means framework-dependent apps find the runtime there.
if (-not (Test-Path "$env:ProgramFiles\dotnet\shared\Microsoft.WindowsDesktop.App\10.*")) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $installer = Join-Path $env:TEMP 'dotnet-install.ps1'
    Invoke-WebRequest https://dot.net/v1/dotnet-install.ps1 -OutFile $installer -UseBasicParsing
    & $installer -Runtime windowsdesktop -Channel 10.0 -InstallDir "$env:ProgramFiles\dotnet"
}
if (-not (Test-Path "$env:ProgramFiles\dotnet\shared\Microsoft.AspNetCore.App\10.*")) {   # rpa studio
    $installer = Join-Path $env:TEMP 'dotnet-install.ps1'
    if (-not (Test-Path $installer)) { Invoke-WebRequest https://dot.net/v1/dotnet-install.ps1 -OutFile $installer -UseBasicParsing }
    & $installer -Runtime aspnetcore -Channel 10.0 -InstallDir "$env:ProgramFiles\dotnet"
}

New-Item -ItemType Directory -Force C:\rpa | Out-Null
Stop-Transcript | Out-Null
Write-Host "Done. From the Ubuntu host:  ssh -p 22220 $User@localhost"
Write-Host 'Optional tools for exploring apps: winget install Microsoft.AccessibilityInsights  (and Spy++ from Visual Studio, or WinSpy)'
