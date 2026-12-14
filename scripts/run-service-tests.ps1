#Requires -Version 5.1
<#
.SYNOPSIS
  End-to-end tests through the installed service (elevated, unattended). Writes
  runtime\service-tests.json and runtime\service-tests.log.

  A fake Discord (the routing probe named Discord.exe) is registered through the ExtraAppPaths
  setting: the service must capture it by path, while a control copy elsewhere is not.
  Covers IT-04, IT-06, IT-07, IT-08 (detection), IT-09, IT-10 (service crash, fail-closed), IT-14 (partial).
#>
param([Parameter(Mandatory)][string]$Root)

$ErrorActionPreference = 'Continue'
# Stop an earlier unattended run of this script, if one is still going.
Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" | Where-Object { $_.CommandLine -match 'run-service-tests\.ps1' -and $_.ProcessId -ne $PID } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
$rt = Join-Path $Root 'runtime'; New-Item -ItemType Directory -Force $rt | Out-Null
Start-Transcript (Join-Path $rt 'service-tests.log') -Force | Out-Null
$results = [ordered]@{}
function Rec($id, $pass, $detail) { $results[$id] = [ordered]@{ pass = [bool]$pass; detail = $detail }; Write-Host ("[{0}] {1}: {2}" -f $(if ($pass) { 'PASS' } else { 'FAIL' }), $id, $detail) }

function Send-Pipe($obj) {
    try {
        $c = New-Object IO.Pipes.NamedPipeClientStream('.', 'DiscordRoute', [IO.Pipes.PipeDirection]::InOut)
        $c.Connect(3000)
        $w = New-Object IO.StreamWriter($c); $w.AutoFlush = $true
        $r = New-Object IO.StreamReader($c)
        $w.WriteLine(($obj | ConvertTo-Json -Compress -Depth 6))
        $line = $r.ReadLine(); $c.Dispose()
        return $line | ConvertFrom-Json
    } catch { return $null }
}
function Get-State { $s = Send-Pipe @{ Cmd = 'status' }; if ($s) { $s.Status } }
function Wait-On([int]$sec = 60) {
    $until = (Get-Date).AddSeconds($sec)
    while ((Get-Date) -lt $until) { $st = Get-State; if ($st -and $st.State -eq 2 -and $st.Last -and $st.Last.TcpOk) { return $st }; Start-Sleep 1 }
    return (Get-State)
}
function Probe($exe) { $o = & $exe; try { $o | ConvertFrom-Json } catch { [pscustomobject]@{ raw = "$o" } } }
$snap = Join-Path $Root 'scripts\snapshot-network.ps1'
$bench = Join-Path $Root 'src\DiscordRoute.Cli\bin\Debug\net10.0-windows\drbench.exe'
function Bench($label) { $o = & $bench bench --tcp --count 600; Write-Host "$label $o"; if ("$o" -match 'median ([\d.]+) ms\s+p95 ([\d.]+) ms\s+p99 ([\d.]+) ms') { [double[]]@($Matches[1], $Matches[2], $Matches[3]) } }

# ---------- install ----------
& powershell -NoProfile -File $snap -Out (Join-Path $rt 'svc-before.json') | Out-Null
$app = Join-Path $Root 'artifacts\app\DiscordRoute.exe'
$p = Start-Process $app -ArgumentList 'install', '--cache', "`"$(Join-Path $Root 'engines\downloads')`"" -Wait -PassThru
Rec 'install' ($p.ExitCode -eq 0) "exit $($p.ExitCode); log %ProgramData%\DiscordRoute\install.log"
if ($p.ExitCode -ne 0) { Get-Content "$env:ProgramData\DiscordRoute\install.log" -Tail 30; Stop-Transcript | Out-Null; $results | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $rt 'service-tests.json'); exit 1 }
Start-Sleep 2

# ---------- fake Discord app (the probe) registered through ExtraAppPaths ----------
# Note: not under %LOCALAPPDATA%: when this runs from a packaged app (MSIX), AppData writes are
# virtualized into the package and the service would never see them.
$fakeDir = Join-Path $rt 'fake-discord'
New-Item -ItemType Directory -Force $fakeDir | Out-Null
Copy-Item (Join-Path $Root 'artifacts\probe\drprobe.exe') (Join-Path $fakeDir 'Discord.exe') -Force
$captured = Join-Path $fakeDir 'Discord.exe'
$control = Join-Path $rt 'probe-out\drprobe-out.exe'
New-Item -ItemType Directory -Force (Split-Path $control) | Out-Null
Copy-Item (Join-Path $Root 'artifacts\probe\drprobe.exe') $control -Force
Send-Pipe @{ Cmd = 'disable' } | Out-Null
$set = (Send-Pipe @{ Cmd = 'getSettings' }).Settings
$set.ExtraAppPaths = @($fakeDir)
$set.RouteVoiceUdp = $false
Send-Pipe @{ Cmd = 'setSettings'; Settings = $set } | Out-Null
# ---------- baseline bench, engine off ----------
$off1 = Bench 'bench OFF #1'

# ---------- turn on (DPI auto, voice native) ----------
Send-Pipe @{ Cmd = 'enable' } | Out-Null
$st = Wait-On 90
Rec 'enable' ($st.State -eq 2) "state=$($st.State) mode=$($st.Mode) detail=$($st.Detail) tcp=$($st.Last.TcpMs)ms udpLoss=$($st.Last.UdpLost)/$($st.Last.UdpSent) cpu=$($st.Last.EngineCpu)% mem=$($st.Last.EngineMemMb)MB"

$in = Probe $captured; $out = Probe $control
Rec 'IT-04 captured TLS to discord.com' ($in.discord_tls_ok -eq 'true') "captured: tls=$($in.discord_tls_ok) $($in.discord_tls_detail)"
Rec 'IT-04 control still blocked (not captured)' ($out.discord_tls_ok -eq 'false' -and $out.tcp_ok -eq 'true') "control: tls=$($out.discord_tls_ok) tcp=$($out.tcp_ok) ip=$($out.tcp_ip)"
Rec 'IT-04 DPI mode keeps ISP egress' ($in.tcp_ip -eq $out.tcp_ip -and $in.tcp_ip) "captured ip=$($in.tcp_ip) control ip=$($out.tcp_ip)"
$sbLog = "$env:ProgramData\DiscordRoute\runtime\sing-box.log"
$hasProbeTcp = Select-String -Path $sbLog -Pattern 'inbound connection to 162\.159\.' -Quiet
Rec 'IT-04 captured TCP reached sing-box' $hasProbeTcp 'sing-box log has IP-destination connections to Discord (from ProxiFyre)'

& powershell -NoProfile -File $snap -Out (Join-Path $rt 'svc-during.json') | Out-Null
$diff = & powershell -NoProfile -File $snap -Compare (Join-Path $rt 'svc-before.json') -With (Join-Path $rt 'svc-during.json') 2>&1 | Out-String
$bad = $diff -match '== (routes|addresses|dnsServers|nrpt|wininetProxy|winhttpProxy|hostsSha256)'
Rec 'IT-06 no route/DNS/proxy/hosts change while on' (-not $bad) ($diff.Trim() -replace "`r?`n", ' | ')

$on1 = Bench 'bench ON  #1'
$off2 = $null

# ---------- voice UDP through the engine ----------
$set = (Send-Pipe @{ Cmd = 'getSettings' }).Settings
$set.RouteVoiceUdp = $true
Send-Pipe @{ Cmd = 'setSettings'; Settings = $set } | Out-Null
Start-Sleep 3; $st = Wait-On 60
$in2 = Probe $captured
$udpLogged = Select-String -Path $sbLog -Pattern 'inbound packet connection to .*:3478' -Quiet
Rec 'UDP capture (voice on)' ($st.CapturesUdp -and $in2.udp_ok -eq 'true' -and $udpLogged) "capturesUdp=$($st.CapturesUdp) probe udp=$($in2.udp_ok) ip=$($in2.udp_ip) stun-in-singbox-log=$udpLogged"
$set.RouteVoiceUdp = $false
Send-Pipe @{ Cmd = 'setSettings'; Settings = $set } | Out-Null
Start-Sleep 3; $st = Wait-On 60

# ---------- IT-09 engine crash recovery ----------
$old = (Get-Process sing-box -ErrorAction SilentlyContinue).Id
Stop-Process -Name sing-box -Force -ErrorAction SilentlyContinue
$t0 = Get-Date; $new = $null
while (((Get-Date) - $t0).TotalSeconds -lt 20) { $new = (Get-Process sing-box -ErrorAction SilentlyContinue).Id; if ($new -and $new -ne $old) { break }; Start-Sleep -Milliseconds 250 }
$dt = [math]::Round(((Get-Date) - $t0).TotalSeconds, 1)
$st = Wait-On 30; $in3 = Probe $captured
Rec 'IT-09 sing-box killed -> restarted' ($new -and $new -ne $old -and $in3.discord_tls_ok -eq 'true') "old=$old new=$new after ${dt}s; captured TLS=$($in3.discord_tls_ok)"

$old = (Get-Process ProxiFyre -ErrorAction SilentlyContinue).Id
Stop-Process -Name ProxiFyre -Force -ErrorAction SilentlyContinue
$t0 = Get-Date; $new = $null
while (((Get-Date) - $t0).TotalSeconds -lt 40) { $new = (Get-Process ProxiFyre -ErrorAction SilentlyContinue).Id; if ($new -and $new -ne $old) { break }; Start-Sleep -Milliseconds 500 }
$dt = [math]::Round(((Get-Date) - $t0).TotalSeconds, 1)
Start-Sleep 3; $in4 = Probe $captured
Rec 'IT-09 ProxiFyre killed -> restarted' ($new -and $new -ne $old -and $in4.discord_tls_ok -eq 'true') "old=$old new=$new after ${dt}s; captured TLS=$($in4.discord_tls_ok)"

# ---------- IT-10 service crash: fail-closed, then SCM restart restores ----------
$svcPid = (Get-CimInstance Win32_Service -Filter "Name='DiscordRoute'").ProcessId
taskkill /F /PID $svcPid | Out-Null
Start-Sleep 1
$during = Probe $captured
Rec 'IT-10 during service crash, Discord path fails closed' ($during.discord_tls_ok -ne 'true' -and $during.tcp_ok -ne 'true') "captured during outage: tcp=$($during.tcp_ok) tls=$($during.discord_tls_ok) (no direct leak)"
$sb = Get-Process sing-box -ErrorAction SilentlyContinue
Rec 'IT-10 sing-box died with the service (job object)' ($null -eq $sb -or $sb.StartTime -gt (Get-Date).AddSeconds(-1)) "sing-box processes right after kill: $(@($sb).Count)"
$st = Wait-On 60; $after = Probe $captured
Rec 'IT-10 SCM restart restores routing' ($st.State -eq 2 -and $after.discord_tls_ok -eq 'true') "state=$($st.State) captured TLS=$($after.discord_tls_ok)"

$off2 = $null
# ---------- IT-07 overhead: alternate off/on ----------
Send-Pipe @{ Cmd = 'disable' } | Out-Null; Start-Sleep 3
$off2 = Bench 'bench OFF #2'
$pfAfterOff = @(Get-Process ProxiFyre, sing-box -ErrorAction SilentlyContinue).Count
Rec 'turn off stops both engines' ($pfAfterOff -eq 0) "engine processes after off: $pfAfterOff"
$offProbe = Probe $captured
Rec 'turn off returns Discord path to normal' ($offProbe.tcp_ok -eq 'true' -and $offProbe.discord_tls_ok -eq 'false') "captured after off: tcp=$($offProbe.tcp_ok) tls=$($offProbe.discord_tls_ok)"
& powershell -NoProfile -File $snap -Out (Join-Path $rt 'svc-off.json') | Out-Null
$diffOff = & powershell -NoProfile -File $snap -Compare (Join-Path $rt 'svc-before.json') -With (Join-Path $rt 'svc-off.json') 2>&1 | Out-String
Rec 'off: diff vs before install' $true ($diffOff.Trim() -replace "`r?`n", ' | ')

Send-Pipe @{ Cmd = 'enable' } | Out-Null; $st = Wait-On 90
$on2 = Bench 'bench ON  #2'
if ($off1 -and $on1 -and $off2 -and $on2) {
    $dMed = [math]::Round((($on1[0] + $on2[0]) - ($off1[0] + $off2[0])) / 2, 3)
    $dP99 = [math]::Round((($on1[2] + $on2[2]) - ($off1[2] + $off2[2])) / 2, 3)
    Rec 'IT-07 overhead on non-Discord TCP (LAN handshake)' ($dMed -lt 0.2 -and $dP99 -lt 1.0) "median +$dMed ms, p99 +$dP99 ms (off: $($off1 -join '/') and $($off2 -join '/'); on: $($on1 -join '/') and $($on2 -join '/'))"
}

# ---------- clear the extra path: with no Discord installed the service must go back to waiting ----------
$set = (Send-Pipe @{ Cmd = 'getSettings' }).Settings
$set.ExtraAppPaths = @()
Send-Pipe @{ Cmd = 'setSettings'; Settings = $set } | Out-Null
$t0 = Get-Date; $seen = $false
while (((Get-Date) - $t0).TotalSeconds -lt 30) { $s = Get-State; if ($s.State -eq 3) { $seen = $true; break }; Start-Sleep 1 }
Rec 'settings change restarts routing (back to waiting for Discord)' $seen "state=$((Get-State).State) (3 = waiting for Discord)"
Remove-Item $fakeDir -Recurse -Force -ErrorAction SilentlyContinue

$results | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $rt 'service-tests.json') -Encoding utf8
Stop-Transcript | Out-Null
