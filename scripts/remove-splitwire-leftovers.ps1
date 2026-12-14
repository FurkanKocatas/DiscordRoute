#Requires -Version 5.1
<#
.SYNOPSIS
  Removes what SplitWire-Turkey 1.5.8 left on this PC. Dry run unless -Apply is given.

.DESCRIPTION
  Found on 2026-12-14 (DiscordRoute inventory):
    * SplitWire-Turkey 1.5.8 still registered (Inno Setup, C:\Program Files\SplitWire-Turkey)
    * WireSock Secure Connect 3.8.2.1 running (services WireSockAppService, WireSockConnectService),
      tunneling every process whose name contains "discord" through WARP
    * WireSock Kernel Drivers 3.0.0.1 (ndiswgc.sys NDIS filter, WireSock.sys virtual adapter)
    * dnscrypt-proxy Windows service, with Ethernet DNS set to 127.0.0.1 / ::1
    * WARP IPv6 2606:4700:110:... /128 and a ::/0 route on the physical adapter (IPv6 times out)
  Each step re-checks state first, so the script is safe to run more than once.

.EXAMPLE
  .\remove-splitwire-leftovers.ps1            # show what would be done
  .\remove-splitwire-leftovers.ps1 -Apply     # do it (elevated PowerShell)
#>
param([switch]$Apply, [string]$LogPath = "$env:ProgramData\DiscordRoute\splitwire-cleanup.log")

$ErrorActionPreference = 'Continue'
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if ($Apply -and -not $isAdmin) { Write-Error 'Run from an elevated PowerShell to use -Apply.'; exit 1 }
if ($Apply) { New-Item -ItemType Directory -Force (Split-Path $LogPath) | Out-Null; Start-Transcript -Path $LogPath -Append | Out-Null }

function Step([string]$what, [scriptblock]$action) {
    if ($Apply) { Write-Host "[do]   $what" -ForegroundColor Cyan; & $action }
    else { Write-Host "[plan] $what" -ForegroundColor Yellow }
}
function Get-Uninstall([string]$pattern) {
    Get-ItemProperty HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*, HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\* -ErrorAction SilentlyContinue |
        Where-Object { $_.DisplayName -match $pattern }
}

# 1. SplitWire itself (its uninstaller may already remove some of the items below)
$sw = Get-Uninstall '^SplitWire-Turkey'
if ($sw) {
    Step "Uninstall $($sw.DisplayName) (Inno Setup, silent)" {
        Start-Process -FilePath 'C:\Program Files\SplitWire-Turkey\unins000.exe' -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -Wait
    }
}

# 2. dnscrypt-proxy service + loopback DNS on adapters
$dc = Get-CimInstance Win32_Service -Filter "Name='dnscrypt-proxy'" -ErrorAction SilentlyContinue
if ($dc -and $dc.PathName -match 'SplitWire') {
    Step 'Stop and delete the dnscrypt-proxy service installed by SplitWire' {
        Stop-Service dnscrypt-proxy -Force -ErrorAction SilentlyContinue
        sc.exe delete dnscrypt-proxy | Out-Null
    }
}
Get-DnsClientServerAddress | Where-Object { $_.ServerAddresses | Where-Object { $_ -in '127.0.0.1', '::1' } } |
    Select-Object -ExpandProperty InterfaceIndex -Unique | ForEach-Object {
        $alias = (Get-NetAdapter -InterfaceIndex $_ -ErrorAction SilentlyContinue).Name
        if ($alias) {
            Step "Reset DNS on '$alias' from 127.0.0.1/::1 back to automatic (DHCP)" {
                Set-DnsClientServerAddress -InterfaceIndex $_ -ResetServerAddresses
            }
        }
    }

# 3. WireSock Secure Connect (bundle uninstaller), then its kernel drivers MSI
$wsBundle = 'C:\ProgramData\Package Cache\{D9389B08-EB9B-4E18-B979-B09F5AB02500}\wiresock-secure-connect.exe'
if ((Get-Uninstall '^WireSock Secure Connect') -and (Test-Path $wsBundle)) {
    Step 'Uninstall WireSock Secure Connect 3.8.2.1 (quiet)' {
        Start-Process -FilePath $wsBundle -ArgumentList '/uninstall', '/quiet', '/norestart' -Wait
    }
}
if (Get-Uninstall '^WireSock Kernel Drivers') {
    Step 'Uninstall WireSock Kernel Drivers 3.0.0.1 (msiexec, quiet, no restart)' {
        Start-Process msiexec.exe -ArgumentList '/x', '{456B7F85-4FA5-4055-8C79-7B60FC16462E}', '/qn', '/norestart' -Wait
    }
}

# 4. WARP IPv6 address and default route left on physical adapters
Get-NetIPAddress -AddressFamily IPv6 -ErrorAction SilentlyContinue |
    Where-Object { $_.IPAddress -like '2606:4700:110:*' -and $_.PrefixOrigin -eq 'Manual' } | ForEach-Object {
        $a = $_
        Step "Remove leftover WARP address $($a.IPAddress) from '$($a.InterfaceAlias)'" {
            Remove-NetIPAddress -InterfaceIndex $a.InterfaceIndex -IPAddress $a.IPAddress -Confirm:$false
        }
    }
Get-NetRoute -DestinationPrefix '::/0' -ErrorAction SilentlyContinue | Where-Object { $_.NextHop -like '2606:4700:110:*' } | ForEach-Object {
    $r = $_
    Step "Remove leftover IPv6 default route via $($r.NextHop) on '$($r.InterfaceAlias)'" {
        Remove-NetRoute -InterfaceIndex $r.InterfaceIndex -DestinationPrefix '::/0' -NextHop $r.NextHop -Confirm:$false
    }
}

# 5. Data folder (WinDivert/zapret copies, dnscrypt files). Only once nothing runs from it.
if (Test-Path 'C:\ProgramData\SplitWire-Turkey') {
    Step 'Delete C:\ProgramData\SplitWire-Turkey (zapret, WinDivert, dnscrypt-proxy copies)' {
        $busy = Get-Process | Where-Object { $_.Path -like 'C:\ProgramData\SplitWire-Turkey\*' }
        if ($busy) { Write-Warning "Still running from it: $($busy.ProcessName -join ', '); skipped." }
        else { Remove-Item 'C:\ProgramData\SplitWire-Turkey' -Recurse -Force }
    }
}

if ($Apply) {
    Clear-DnsClientCache
    $pending = (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending') -or
               ((Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager' -Name PendingFileRenameOperations -ErrorAction SilentlyContinue) -ne $null)
    Write-Host ''
    Write-Host ("Restart needed: {0}" -f $(if ($pending) { 'YES (driver removal finishes after a restart)' } else { 'no' })) -ForegroundColor Green
    Stop-Transcript | Out-Null
} else {
    Write-Host "`nDry run only. Re-run elevated with -Apply to make these changes."
}
