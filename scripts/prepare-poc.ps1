#Requires -Version 5.1
<#
.SYNOPSIS
  One elevated step before the PoC: remove SplitWire leftovers, then install the Windows Packet
  Filter driver from the already-fetched MSI after re-checking its SHA256 pin and Authenticode.
  Writes runtime\prepare.log and runtime\prepare.done (with the result) for unelevated tooling.
#>
param([Parameter(Mandatory)][string]$Root)

$runtime = Join-Path $Root 'runtime'
New-Item -ItemType Directory -Force $runtime | Out-Null
Remove-Item (Join-Path $runtime 'prepare.done') -ErrorAction SilentlyContinue
Start-Transcript -Path (Join-Path $runtime 'prepare.log') | Out-Null
$result = [ordered]@{ cleanup = 'not run'; driver = 'not run'; msiExit = $null; restartNeeded = $false }

try {
    & (Join-Path $Root 'scripts\remove-splitwire-leftovers.ps1') -Apply
    $result.cleanup = 'done'

    $lock = Get-Content (Join-Path $Root 'engines\engines.lock.json') -Raw | ConvertFrom-Json
    $wpf = $lock.artifacts | Where-Object name -eq 'windows-packet-filter'
    $msi = Join-Path $Root ('engines\downloads\' + [IO.Path]::GetFileName(([uri]$wpf.url).LocalPath))
    $hash = (Get-FileHash $msi -Algorithm SHA256).Hash
    $sig = Get-AuthenticodeSignature $msi
    if ($hash -ne $wpf.sha256) {
        $result.driver = "refused: SHA256 $hash does not match pin $($wpf.sha256)"
    } elseif ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notlike "*$($wpf.signerContains)*") {
        $result.driver = "refused: signature $($sig.Status) by $($sig.SignerCertificate.Subject)"
    } else {
        $p = Start-Process msiexec.exe -ArgumentList '/i', "`"$msi`"", '/qn', '/norestart', '/l*v', "`"$(Join-Path $runtime 'winpkfilter-install.log')`"" -Wait -PassThru
        $result.msiExit = $p.ExitCode
        $result.driver = if ($p.ExitCode -in 0, 3010) { 'installed' } else { "msiexec failed ($($p.ExitCode))" }
        if ($p.ExitCode -eq 3010) { $result.restartNeeded = $true }
    }

    $pending = (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending') -or
               ($null -ne (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager' -Name PendingFileRenameOperations -ErrorAction SilentlyContinue))
    if ($pending) { $result.restartNeeded = $true }
    $result.ndisrd = (Get-CimInstance Win32_SystemDriver -Filter "Name='ndisrd'" -ErrorAction SilentlyContinue | ForEach-Object { "$($_.State) $($_.StartMode)" })
}
catch { $result.error = $_.Exception.Message }
finally {
    Stop-Transcript | Out-Null
    $result | ConvertTo-Json | Set-Content (Join-Path $runtime 'prepare.done') -Encoding utf8
}
