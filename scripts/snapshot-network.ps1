#Requires -Version 5.1
<#
.SYNOPSIS
  Captures (or compares) the machine's network configuration, for IT-06 and IT-14:
  "other applications keep their routing" and "nothing is left behind".

.EXAMPLE
  .\snapshot-network.ps1 -Out before.json
  .\snapshot-network.ps1 -Out during.json
  .\snapshot-network.ps1 -Compare before.json -With during.json
#>
param([string]$Out, [string]$Compare, [string]$With)

function Get-Snapshot {
    $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    $inet = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
    $wfp = $null
    if ($isAdmin) {
        $tmp = Join-Path $env:TEMP "dr-wfp-$PID.xml"
        netsh wfp show filters file="$tmp" | Out-Null
        [xml]$x = Get-Content $tmp; Remove-Item $tmp
        $wfp = @($x.wfpdiag.filters.item | ForEach-Object { "$($_.displayData.name) | $($_.providerKey)" } | Where-Object { $_ -match 'DiscordRoute' } | Sort-Object)
    }
    [ordered]@{
        takenAt     = (Get-Date).ToString('s')
        routes      = @(Get-NetRoute -ErrorAction SilentlyContinue | Where-Object { $_.DestinationPrefix -notmatch '^(ff00|fe80|224\.|255\.)' } |
                        ForEach-Object { "$($_.InterfaceAlias) $($_.DestinationPrefix) via $($_.NextHop) metric $($_.RouteMetric)" } | Sort-Object)
        addresses   = @(Get-NetIPAddress -ErrorAction SilentlyContinue | Where-Object { $_.IPAddress -notmatch '^fe80' } |
                        ForEach-Object { "$($_.InterfaceAlias) $($_.IPAddress)/$($_.PrefixLength) $($_.PrefixOrigin)" } | Sort-Object)
        dnsServers  = @(Get-DnsClientServerAddress | Where-Object ServerAddresses | ForEach-Object { "$($_.InterfaceAlias) v$($_.AddressFamily): $($_.ServerAddresses -join ',')" } | Sort-Object)
        nrpt        = @(Get-DnsClientNrptRule -ErrorAction SilentlyContinue | ForEach-Object { "$($_.Namespace -join ',') -> $($_.NameServers -join ',') [$($_.Comment)]" } | Sort-Object)
        wininetProxy = "enable=$($inet.ProxyEnable) server=$($inet.ProxyServer) pac=$($inet.AutoConfigURL)"
        winhttpProxy = ((netsh winhttp show proxy) -join ' ').Trim() -replace '\s+', ' '
        hostsSha256 = (Get-FileHash C:\Windows\System32\drivers\etc\hosts -Algorithm SHA256).Hash
        adapters    = @(Get-NetAdapter -IncludeHidden | ForEach-Object { "$($_.Name) | $($_.InterfaceDescription) | $($_.Status)" } | Sort-Object)
        services    = @(Get-Service | Where-Object { $_.Name -match 'DiscordRoute|ProxiFyre|ndisrd|sing' } | ForEach-Object { "$($_.Name) $($_.Status)" })
        engines     = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -in 'sing-box', 'ProxiFyre', 'discordroute' } | ForEach-Object { "$($_.ProcessName) $($_.Id)" })
        wfpDiscordRoute = $wfp
        firewallRules = @(Get-NetFirewallApplicationFilter -ErrorAction SilentlyContinue | Where-Object { $_.Program -match 'proxifyre|sing-box|discordroute' } |
                        ForEach-Object { $r = $_ | Get-NetFirewallRule; "$($r.DisplayName) $($r.Direction) $($r.Action) [$($r.Group)] $($_.Program)" } | Sort-Object)
    }
}

if ($Compare) {
    if (-not $With -or -not (Test-Path $Compare) -or -not (Test-Path $With)) { Write-Error 'Use -Compare <a.json> -With <b.json> (both must exist).'; exit 100 }
    $a = Get-Content $Compare -Raw | ConvertFrom-Json
    $b = Get-Content $With -Raw | ConvertFrom-Json
    $diffs = 0
    foreach ($k in $a.PSObject.Properties.Name | Where-Object { $_ -ne 'takenAt' }) {
        $x = @($a.$k | Where-Object { $null -ne $_ } | ForEach-Object { "$_" })
        $y = @($b.$k | Where-Object { $null -ne $_ } | ForEach-Object { "$_" })
        if ($x.Count -eq 0 -and $y.Count -eq 0) { continue }
        $d = if ($x.Count -eq 0) { $y | ForEach-Object { [pscustomobject]@{ InputObject = $_; SideIndicator = '=>' } } }
             elseif ($y.Count -eq 0) { $x | ForEach-Object { [pscustomobject]@{ InputObject = $_; SideIndicator = '<=' } } }
             else { Compare-Object -ReferenceObject $x -DifferenceObject $y }
        if ($d) {
            $diffs++
            Write-Host "== $k" -ForegroundColor Yellow
            $d | ForEach-Object { Write-Host ("  {0} {1}" -f $(if ($_.SideIndicator -eq '<=') { '-' } else { '+' }), $_.InputObject) }
        }
    }
    if ($diffs -eq 0) { Write-Host 'No differences.' -ForegroundColor Green }
    exit $diffs
}

$snap = Get-Snapshot
if ($Out) { $snap | ConvertTo-Json -Depth 4 | Set-Content $Out -Encoding utf8; Write-Host "Saved $Out" }
else { $snap | ConvertTo-Json -Depth 4 }
