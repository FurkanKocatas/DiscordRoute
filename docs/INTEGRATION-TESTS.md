# DiscordRoute integration tests

Each test has an ID, preconditions, steps, and an objective pass rule. "Auto" means a command
decides PASS/FAIL; "Manual" needs a person in Discord. Results are recorded in the table at the end.

Common preconditions (unless a test says otherwise):

- P1: No other split tunnel or DPI tool active (no WireSock, zapret, GoodbyeDPI, ByeDPI, drover).
  A name-based tunnel would capture `discordroute.exe` and the probes and invalidate every result.
- P2: Engines fetched and verified: `discordroute fetch` exits 0.
- P3: Probe published: `dotnet publish src/DiscordRoute.Probe -c Release -o artifacts/probe`.
- P4: For tests that start ProxiFyre: Windows Packet Filter 3.6.2.1 installed, elevated terminal.
- P5: Discord desktop installed and signed in (tests marked Discord).

Tools: `discordroute probe | run | verify | bench`, `scripts/snapshot-network.ps1`.

## Engine and configuration

### IT-01 Engine self-test, no driver (Auto)
- Steps: `discordroute run --engine-only --duration 25`; in parallel, `curl -x socks5://user:pass@127.0.0.1:<port>` (credentials from `runtime/state.json`) to `https://discord.com/api/v9/gateway`, `https://gateway.discord.gg/`, `https://cdn.discordapp.com/`; then the same URLs without the proxy.
- Pass: through the engine, all three complete TLS (HTTP 200/404/403); without it, plain TLS is reset on a DPI ISP; health lines show TCP OK and UDP loss 0%; after exit no `sing-box` process remains.

### IT-02 Generated configs are accepted by the pinned engines (Auto)
- Steps: `dotnet test` (runs `sing-box check` on DPI and WireGuard configs; unit tests for ProxiFyre config).
- Pass: all tests green.

### IT-03 Binary integrity (Auto)
- Steps: `discordroute fetch`; then corrupt one byte of a downloaded file in `engines/downloads` and run again.
- Pass: first run all `ok` with pin match (and publisher checksum / Authenticode where available); second run reports a mismatch, deletes the file, exits non-zero.

## Selective routing

### IT-04 TCP capture is per process (Auto, P1 to P4)
- Steps: elevated `discordroute run --with-probe` (DPI mode); in another terminal `discordroute verify`.
- Pass: `drprobe-in` completes TLS to discord.com; `drprobe-out` is reset (on a DPI ISP); both report the same ISP egress IP; engine HTTPS check OK.

### IT-05 Discord voice, video and screen share (Manual, P1 to P5)
- Steps: run the engine (DPI mode TCP-only on Kablonet; repeat in WireGuard mode with UDP); start Discord; join a voice channel with a second account on another network; talk 2 minutes; turn on camera; share a screen at 1080p30 for 2 minutes. Open Discord's voice debug panel (click "Voice Connected", then "Debug").
- Pass: "Voice Connected" within 10 s; no "RTC Connecting" loop; outbound packet loss under 1%; audio and video clear both ways; `runtime/sing-box.log` shows Discord's gateway and `*.discord.media` connections; in WireGuard mode `verify` shows UDP leaving through the tunnel.

### IT-06 Other applications keep their original routing (Auto + Manual)
- Steps: `snapshot-network.ps1 -Out before.json`; start the engine; `snapshot-network.ps1 -Out during.json`; run `drprobe-out` and a browser speed test; compare.
- Pass: snapshot diff shows only DiscordRoute processes (and NRPT Discord rules if DNS fix is on); no route, address, adapter DNS, proxy or hosts change; control probe egress IP equals the pre-test ISP IP; browser and a game reach their servers with unchanged egress IP.

### IT-07 Overhead on non-Discord traffic (Auto)
- Rationale: ProxiFyre inspects every outbound packet in user mode.
- Steps: `bench --tcp --count 1000` (TCP handshake to the router's web port, LAN) with the engine stopped; again while it runs; interleave 3 rounds each; optionally `bench --udp` to a public resolver for a WAN view.
- Pass: median overhead under 0.2 ms and p99 overhead under 1 ms; no added loss. Above that, open the capture-engine decision gate (ARCHITECTURE.md section 11).
- Baseline recorded 2026-12-14 (engine stopped, WireSock leftover still present): median 1.618 ms, p95 2.139 ms, p99 2.256 ms, 0/500 lost.

### IT-08 Discord update and new install detection (Auto + Manual)
- Steps: with the engine running, create `<root>\app-9.9.9\` with a copy of `drprobe.exe` named `Discord.exe` and run it; install Discord PTB.
- Pass: the copy is captured without restarting anything (path prefix match); PTB is captured after the watcher regenerates the ProxiFyre config (service phase).

## Resilience and recovery

### IT-09 Engine crash recovery (Auto)
- Steps: during `run`, kill `sing-box.exe`; later kill `ProxiFyre.exe`.
- Pass: each is restarted within 2 s (first backoff); health returns to TCP OK within 10 s; Discord reconnects without user action.

### IT-10 Supervisor crash leaves nothing behind (Auto)
- Steps: `snapshot before`; start `run`; kill `discordroute.exe` with `taskkill /F`; `snapshot after`; run `drprobe-out` and `drprobe-in`.
- Pass: no engine process left (job object); snapshot diff empty; both probes now take the normal path (the driver released ProxiFyre's capture mode when its handle closed).

### IT-11 Fail-closed (Auto, service phase)
- Steps: enable fail-closed; kill ProxiFyre; run `drprobe-in` (a path listed as Discord); kill the service; reboot.
- Pass: with capture down, Discord-path connections fail (no direct leak, no TLS ClientHello leaves for Discord SNIs: verified with pktmon); after the service is killed, Discord stays blocked; after reboot, blocked until the service is healthy, then allowed; disabling fail-closed removes all DiscordRoute WFP filters (`snapshot` shows none).

### IT-12 Network change and reconnection (Manual)
- Steps: during a voice call, unplug Ethernet 5 s and plug back; switch Wi-Fi/Ethernet if available; move a laptop from home Wi-Fi to a phone hotspot.
- Pass: tunnel or DPI path recovers within 15 s; Discord voice resumes without restarting Discord. Unplug and replug on the same network: no restart (service log shows none). Another network (gateway, gateway MAC or subnet differ): service log shows "Network changed from [...] to [...]: checking again", the network check runs again and the plan in the log matches the new network.
- Unit part (Auto): `NetworkWatcherTests` cover same network, offline, back on the same network, a new network, starting offline, one check per burst of events, and a failing read.

### IT-13 DNS poisoning handling (Auto, admin)
- Steps: point the adapter's DNS at the ISP resolver (or add `195.175.254.2 discord.com` to a test VM's hosts file); run `probe`; enable the DNS fix; resolve Discord names; repeat with an NRPT target on 127.0.0.x served by sing-box.
- Pass: `probe` reports the mismatch; with the fix, `Resolve-DnsName discord.com` returns Cloudflare IPs while `Resolve-DnsName example.com` still uses the adapter's server; NRPT rules carry the DiscordRoute comment and disappear on stop.

### IT-14 Clean stop and uninstall (Auto)
- Steps: `snapshot before` (before first install); install, run 10 minutes, stop, uninstall (keep and remove the driver variants); `snapshot after`.
- Pass: diff empty except the driver when kept; no DiscordRoute files, services, NRPT rules or WFP filters remain.

## Statistics and budget

### IT-15 Live statistics are correct (Auto)
- Steps: during `run`, block UDP to 1.1.1.1 for 20 s with a temporary firewall rule, then remove it.
- Pass: reported UDP loss reaches 100% during the block and returns to 0%; latency values are within 20% of an independent `curl` timing through the same SOCKS port.

### IT-16 Resource budget (Auto)
- Steps: 30 minutes with Discord idle in a server, then 10 minutes in a voice call.
- Pass: engines together under 1% CPU idle and under 5% in a call (one core = 100%); under 150 MB private memory.

### IT-17 WARP endpoint fallback (Auto, WireGuard mode)
- Steps: block UDP 2408 outbound with a temporary firewall rule; run in WARP mode.
- Pass: service rotates to 500, 1701 or 4500 and connects within 30 s.

## Updates

### IT-18 Update notifier (Auto + Manual)
- Auto: `UpdateCheckerTests` against a local server that answers like GitHub: tag parsing, the `/releases/latest` redirect (absolute and relative), a 200 or a non-release redirect is an error, a download matching `SHA256SUMS.txt` is kept, a mismatch or an unlisted or missing asset leaves no file. `discordroute update-check --as-version 0.1.9 --download <dir>` does the same against the real releases.
- Manual: install a build stamped older than the latest release; within a minute of opening (or with **Check now**) the banner, the tray item and one tray notification appear; **Update** downloads, the UAC prompt appears; approving it upgrades the installed copy and reopens the new version; declining it keeps the old version running with "did not finish".
- Pass: as described; nothing is downloaded before the click; no request when the switch is off.

## macOS

Destination capture (see [MACOS.md](MACOS.md)), so the tests differ from the Windows ones. Scripts:
`scripts/mac-poc.sh` (sudo, engine with the Discord-only TUN), `scripts/mac-daemon-tests.sh` (root,
installed daemon; run it from a copy in /private/tmp, a root shell from the password dialog cannot
read ~/Documents), `scripts/mac-tls-probe.py` (TLS handshake, optionally bound to an interface).

| ID | Test | Pass rule | How |
|---|---|---|---|
| M-01 | Engine self-test with SOCKS inbound (no root) | discord.com 200 via `tls_record_fragment`; direct request reset | sing-box with the Windows DPI config, `curl -x socks5://...` |
| M-02 | Routing selectivity | only Discord prefixes on the utun; other destinations' routes and egress unchanged | `mac-poc.sh` |
| M-03 | Control | the same handshake bound to the physical interface is reset while the routed one succeeds | `mac-poc.sh` (IP_BOUND_IF) |
| M-04 | DNS fix | Discord names via the resolver files, others untouched, files removed on stop | `mac-daemon-tests.sh` (forces `DnsFix=on`) |
| M-05 | Discord voice, video, screen share | Voice Connected, packet loss under 1 % | manual, second account |
| M-06 | Overhead on non-Discord traffic | none (their routes never point at the utun) | `mac-poc.sh` route checks |
| M-07 | Crash recovery | daemon or sing-box killed: back within 10 s, no leftovers while down | `mac-daemon-tests.sh` |
| M-08 | Clean uninstall | routes, `scutil --dns`, `/etc/resolver`, launchd and files as without DiscordRoute | `mac-daemon-tests.sh --uninstall` |
| M-09 | Network change | Wi-Fi off/on: routing recovers within 15 s | manual |
| M-10 | Sleep and wake | after wake, Discord reconnects without user action | manual |
| M-11 | Update notifier | a build stamped older than the latest release (`scripts/build-mac.sh arm64 0.2.9`, moved to Applications) shows the banner within a minute of launch or after **Check now**; **Update** replaces the app with the release's, which reopens by itself and shows "Update needed"; one password updates the daemon; routing works. Run from a translocated copy: the release page opens instead. Switch off: no request | manual |

## Results log

| Date | Test | Result | Notes |
|---|---|---|---|
| 2026-12-14 | IT-01 | PASS | DPI mode via SOCKS: discord.com 200, gateway 404, cdn 403 over TLS (IP destination, sniffed SNI). Direct: TLS reset. 0% UDP loss, ~0.05% CPU, 59 MB. No orphan after kill |
| 2026-12-14 | IT-02 | PASS | 12/12 tests, `sing-box check` 1.14.9 accepts both configs |
| 2026-12-14 | IT-03 | PASS (first half) | sing-box, ProxiFyre (pin + publisher .sha256), Windows Packet Filter (pin + Authenticode) all verified |
| 2026-12-14 | IT-07 | baseline only | see IT-07 |
| 2026-12-14 | cleanup | done | SplitWire 1.5.8, WireSock, dnscrypt-proxy, WARP IPv6 leftovers removed; driver 3.6.2.1 installed; restart pending (WireSock.sys unload) |
| 2026-12-14 | IT-04 (unelevated console) | FAIL, cause found | ProxiFyre `--allow-not-admin` starts, but Windows auto-created inbound BLOCK rules for proxifyre.exe (Public network), so redirected flows never reach its local proxy. Fixed in the installer (delete auto rules, add allow rule). Control probe correctly stayed direct |
| 2026-12-14 | IT-10 (unelevated) | PASS | supervisor killed: both engines gone (job object), captured probe immediately back on the normal path (driver released capture), snapshot diff empty |
| 2026-12-14 | probe UDP | changed | DNS port 53 is always direct in ProxiFyre, so the probe now uses STUN (stun.cloudflare.com:3478) to see the UDP egress IP |
| 2026-12-14 | test harness | fixed | Claude desktop is a packaged app: its AppData writes are virtualized, so a fake install under %LOCALAPPDATA% was invisible to the service. The harness now registers the fake Discord via the new `ExtraAppPaths` setting |
| 2026-12-14 | IT-04 (service) | PASS | captured fake Discord: TLS 1.3 to discord.com through Kablonet DPI; control copy still reset; same ISP egress IP; ProxiFyre connections visible in sing-box |
| 2026-12-14 | IT-06 (service) | PASS | while on, snapshot diff shows only engine processes and services: no route, address, DNS, NRPT, proxy or hosts change |
| 2026-12-14 | UDP capture | PASS | with "route voice" on, STUN from the captured app goes through sing-box |
| 2026-12-14 | IT-07 (service) | PASS | engines running vs stopped, LAN TCP handshake, 2 x 600 samples each: median +0.003 ms, p99 +0.011 ms |
| 2026-12-14 | IT-09 | PASS | sing-box killed: back in 1.1 s; ProxiFyre killed: back in 6.2 s; Discord path works after both |
| 2026-12-14 | IT-10 (service) | PASS | service process killed: Discord path fails closed (no direct connection), sing-box dies with it, SCM restart brings routing back |
| 2026-12-14 | turn off | PASS | both engines stop; Discord path returns to normal; diff vs before install: only the service and its firewall rule remain |
| 2026-12-14 | fresh install | fixed | Discord's installer ("update failed") was not routed before Discord existed. Capture now always covers every flavor folder, SquirrelTemp and DiscordSetup*.exe |
| 2026-12-14 | real Discord 1.0.9268 | PASS | Discord running under the service holds an established TLS connection to 162.159.128.233:443 |
| 2026-12-14 | ping metric | fixed | app showed a full HTTPS API request (173 ms) as "latency". Breakdown through the engine: TCP round trip 25 ms, TLS handshake 89 ms, API answer 100 ms. The app now shows Ping = one round trip (28.8 ms live); the API check moved to a tooltip |
| 2026-12-14 | updater | PASS | installed 0.1.0 with its tray app running; started a 0.1.2 exe from elsewhere: one UAC prompt, old tray app closed, files replaced, service restarted with routing on, single tray app reopened from Program Files. Found before release: the running tray app locked the exe (installer now closes it) |
| 2026-12-14 | forged-hello ladder | PASS (Kablonet) | forced via `ForceBypassLadder`: first variant (record split + forged www.google.com hello, wrong-sequence) reached discord.com in 336 ms; Discord connected, ping 24 ms. Effectiveness on Superonline/Vodafone untested. Variants that fail to start are now skipped |
| 2026-12-14 | release v0.1.1 | PASS | GitHub Actions build (first run failed: `.gitignore` pattern `runtime/` hid `src/DiscordRoute.Core/Runtime/` on Windows; fixed and verified from a fresh clone). Downloaded asset: SHA256 matches `SHA256SUMS.txt`, version 0.1.1, unsigned |
| 2026-12-14 | IT-13 DNS fix | PASS | forced on (DnsFix=on): NRPT rule with 36 Discord namespaces to 127.0.0.53, sing-box DoH resolver listening there; Discord names resolve to Cloudflare, example.com untouched; Discord stays connected, ping 26 ms. Auto mode on clean DNS applies nothing; turning off removes the rule. Found: changing DnsFix did not restart routing (fixed) |
| 2026-12-14 | network report | PASS | `discordroute report` / app Diagnostics on Kablonet: DNS ok, plain and TCP split reset, record split and record+TCP split OK, no IP block, verdict "DPI bypass works" |
| 2026-12-14 | language dropdown crash | fixed | opening the dropdown killed the UI: `InvalidOperationException: Cannot find non-neutral culture related to 'en-us'` from WPF two-way binding under `InvariantGlobalization`. App now builds with culture data; UI exceptions go to %LOCALAPPDATA%\DiscordRoute\ui.log instead of closing the app. `render-preview` clicks the dropdown through UI Automation: crashes with the old setting, passes with the fix (Debug and Release) |
| 2026-12-14 | Turkish UI | done | English/Turkish dropdown in Settings, live switch, rendered and checked in both languages |
| 2026-12-14 | tray + UI | PASS | installed app launched outside the sandbox; user confirmed the tray icon; Start Menu shortcut created |
| 2026-12-14 | IT-05 voice | PASS (join) | user joined a voice channel, "Voice Connected" (green). DPI mode, TCP-only capture: voice UDP went over the native path, so Kablonet does not block Discord voice UDP. Video, screen share and a 2-minute call with a second account still to do |
| 2026-12-14 | macOS M1: unit tests | PASS | Core retargeted to net10.0 (Windows-only types marked, behaviour unchanged). On macOS 26 arm64: 25 passed, 2 Windows-only skipped; `sing-box check` 1.14.9 darwin-arm64 accepts the DPI, WireGuard, DNS fix and all three forged-hello configs. Whole solution (WPF app included) builds on macOS with warnings as errors |
| 2026-12-14 | macOS M1: engine fetch | PASS | lock file now has a platform per entry; `EngineFetcher` on macOS fetched only the osx-arm64 sing-box, pin matched, tar.gz extracted with the exec bit; binary is ad-hoc signed by the Go linker and has no quarantine attribute. Windows still gets exactly sing-box, ProxiFyre, the driver and wgcf (unit test) |
| 2026-12-14 | M-01 (macOS) | PASS | sing-box 1.14.9 darwin-arm64, SOCKS only, no root, the Windows DPI config: discord.com 200, gateway 404, cdn 403 through the engine; direct: all reset. example.com 200 through it. 48 MB, no process left after kill |
| 2026-12-14 | M-02 (macOS) | PASS | `scripts/mac-poc.sh` (root): TUN with `route_address` = 5 Discord ranges from DoH (162.159.128.0/20 plus four /24 for dl.discordapp.net and discord.co). Added routes: only those 5 plus the TUN's own /30, all on the utun; none removed. 8.8.8.8, 1.1.1.1, WARP 162.159.192.1 and other sites stay on Wi-Fi. `scutil --dns` unchanged. Through the utun: discord.com 200, gateway 404, cdn 403, updates 404; example.com 200. 0.3 % CPU, 49 MB |
| 2026-12-14 | M-03 (macOS) | PASS | same moment, same IP: TLS handshake with SNI discord.com through the routing table completes; bound to Wi-Fi with IP_BOUND_IF (how sing-box itself leaves) it is reset. `curl --interface` on Wi-Fi: reset too |
| 2026-12-14 | M-07 engine half (macOS) | PASS | SIGKILL to sing-box: utun gone, routing table identical to before (0 lines differ), Discord address back on Wi-Fi, Discord blocked again. Daemon half waits for milestone 4 |
| 2026-12-14 | real Discord (macOS) | PASS (install, sign-in, voice join) | tunnel off: Discord Setup "Installation paused". Tunnel on (sing-box TUN, Discord ranges only): Setup completed (Discord 0.0.427: 17 MB launcher in /Applications, 754 MB app in Application Support), sign-in by QR, "Voice Connected". Through the tunnel (Clash API, 375 samples): updates.discord.com, gateway.discord.gg and a regional gateway, remote-auth-gateway, latency.discord.media over TCP; discord.com, images-ext-1, status and cloudflare-ech.com over QUIC (passed unchanged and worked). 26 MB down in total: most of the install came from hosts that are not blocked, on the normal path. Voice server weu.discord.media resolves outside the routed ranges and goes over Wi-Fi (native, as designed). sing-box 31 MB, 0 % CPU idle. Video, screen share and packet loss with a second account still to do (M-05) |
| 2026-12-14 | root launch (macOS) | finding | a root shell started with `do shell script ... with administrator privileges` silently did not run a script under ~/Documents (no trace at all), while sudo in a terminal did. Most likely privacy protection (TCC) for ~/Documents. Staging the script, engine and config in /private/tmp fixed it. The installer must therefore copy everything to /Library/Application Support/DiscordRoute before running anything as root |
| 2026-12-14 | macOS daemon install | PASS | menu bar app, power button, one password dialog: discordrouted copied to /Library/Application Support/DiscordRoute/bin (SHA256 checked as root), sing-box fetched and verified, launchd job started; routing on 2 s after the click. Only Discord's ranges on the utun, Discord's gateway connection through it, everything else on Wi-Fi. Ping 21 ms (bound to Wi-Fi, so it is the real round trip, not the local TUN stack) |
| 2026-12-14 | macOS memory | fixed | daemon 114 MB + sing-box 53 MB = 167 MB. A compressed single file unpacks its assemblies into memory; uncompressed: daemon 75 MB, total 125.5 MB (budget 150 MB). Zip 29 MB -> 30 MB. A smaller GC gen0 budget made no difference |
| 2026-12-14 | macOS update path | PASS | 0.1.3 app with the 0.1.2 daemon installed: panel shows "Update needed", one password: old daemon stopped on SIGTERM (engine stopped, resolver files removed), new one routing 2 s later |
| 2026-12-14 | M-07 (macOS) | PASS | `scripts/mac-daemon-tests.sh` as root: SIGKILL sing-box: the daemon restarts it, routing back in 2.2 s. SIGKILL the daemon: sing-box dies with it (launchd kills the job's process group), no Discord route left while it is down, launchd restarts the daemon, routing back in 1.1 s |
| 2026-12-14 | M-04 (macOS, forced on) | PASS (system resolver) | DnsFix=on: 18 resolver files, `scutil --dns` sends discord.com to 127.0.0.1 port 5354, a lookup through the system resolver reached sing-box's DNS inbound (log lines 8 -> 12), example.com never reached sing-box. DnsFix=auto on this clean network: all files removed, `scutil --dns` back to before; the pre-existing empty /etc/resolver folder is kept. The test script reported this example.com check as FAIL because of a counting bug in the script (grep -c printed "0" twice); the measured value was 0 queries, fixed in the script. Whether Discord's Chromium resolver honours the files is still to be checked |
| 2026-12-14 | M-08 (macOS) | PASS | `discordrouted uninstall`: launchd job, plist, socket, Application Support and Logs folders gone; no sing-box, no resolver files; routing table equals the table while on minus the Discord routes (0 lines differ); `scutil --dns` unchanged; discord.com blocked again |
| 2026-12-15 | release workflow (manual run, macos-port) | PASS | Windows job: exe built (PE32+ x86-64, 75.7 MB, version 0.0.0 without a tag), no release created. macOS job: first cancelled by GitHub ("not acquired by Runner", macOS arm64 capacity), passed on re-run in 2 min: both zips (arm64 30.6 MB, x64 32.9 MB), valid ad-hoc signatures, one architecture each, LSUIElement, macOS 13 minimum; both daemons run (x64 under Rosetta). Warning: actions/upload-artifact@v5 targets Node 20 |
| 2026-12-15 | CI build as a browser download (macOS) | PASS | arm64 zip marked like a Safari download (quarantine), app moved to Applications from Terminal: `spctl` rejects it; the user followed the release notes (Done, System Settings → Privacy & Security → Open Anyway), the app ran translocated (randomised read-only path) and the install still worked through the staging copy. Daemon 0.0.0 on in 2 s, discord.com 200 through the utun, ping 30 ms, 110 MB in total |
| 2026-12-15 | WireGuard import (macOS) | fixed | review finding: the daemon checked the temp file by path and then opened it again, so a local user could swap in a symbolic link to a root-only file in between, and a parse error could echo part of it. Now the file is opened once (O_NOFOLLOW, O_NONBLOCK) and every check uses that descriptor (fstat: regular file, one link, owner = the uid on the other end of the socket from LOCAL_PEERCRED, at most 64 KB). Checked without root: symlink refused by open (ELOOP), hard link has 2 links, FIFO opens without blocking and is not a regular file, peer uid read correctly; `fstat$INODE64` exists for x86_64. `mac-daemon-tests.sh` now covers these cases through the socket |
| 2026-12-15 | IT-18 auto | PASS | 60/60 unit tests (25 new). Real GitHub: as 0.2.0 "up to date"; as 0.1.9 "update available", DiscordRoute.exe of v0.2.0 downloaded (75.7 MB, 4.4 s), SHA256 ccab9373... matches `SHA256SUMS.txt` and GitHub's digest, file version 0.2.0 matches the tag, unsigned. An asset not in `SHA256SUMS.txt` is refused. Banner, settings row and tray text rendered in English and Turkish (`render-preview`) |
| 2026-12-15 | IT-12 unit + fingerprint | PASS | watcher logic covered by unit tests; on this PC the fingerprint reads the Ethernet gateway with its MAC (SendARP, no admin) and the /22 subnet; the Tailscale adapter has no default gateway and is ignored. Live switch to another network not run yet (needs the new service installed and a second network) |
| 2026-12-15 | IT-18 manual | PASS | build stamped 0.1.9 started over the installed 0.1.2: one UAC, upgraded, service logged its network at start ("Network: Ethernet: gateway ... subnet ...") and routed again within 5 s. 20 s after the UI opened it found v0.2.0 on its own (LatestSeen, one tray notification, banner "DiscordRoute 0.2.0 is available."). Update clicked (UI Automation): download, second UAC approved by the user, installed copy upgraded to the real v0.2.0 at 20 s after the click, SHA256 ccab9373... identical to the release, old window closed, exactly one new UI, service routing again 2 s after its restart, no UI errors. v0.2.0 itself does not delete the downloaded copy (builds with the notifier do, on their next start); removed by hand. Finding: the Claude app's sandbox hides the UI's real HKCU and %LOCALAPPDATA% from its shell, so state was read through a script started via Explorer |
| 2026-12-15 | CI Swift build | PASS | branch mac-update-notifier: `swift build -c release` of the menu bar app on macos-latest (new CI step), .NET build and tests on both systems |
| 2026-12-15 | M-11 (macOS, MacBook Pro M5) | PASS (app update) | CI artifact of mac-update-notifier, version 0.0.0, moved to ~/Applications: codesign valid; update state reset; launched 12:02:58, automatic check 22 s later stored latestSeen 0.3.0; banner and the Settings line confirmed by the user. Update clicked: SHA256SUMS.txt then the 30.6 MB zip (both HTTP 200), codesign check, old app exited and the new one started at 12:04:37, about 5 s in all; reopened app is 0.3.0 with a valid signature. Not covered: the daemon update after it (a work Mac: no password, routing not turned on), the Gatekeeper path for browser downloads (the CLI download had no quarantine), the translocated-copy fallback, and the staging folder's removal (TemporaryItems is closed to the terminal). Finding: the app logged nothing about updates; one unified-log line per step added |
| 2026-12-15 | network report from a friend (Windows, v0.3.0, ISP not yet known, Cloudflare IST) | working, report fixed | service on (DPI bypass, ping 25 ms, 8 Discord processes) with "Discord DNS fixed": at start the service found the ISP's DNS wrong for Discord and applied the fix by itself. TLS: plain and TCP split reset, record split and record+TCP split OK, no IP block, latency.discord.media free; same picture as Kablonet. Finding: the report's DNS section said "ok" and "DNS answers are correct", because with the fix on the Windows resolver already answered through DiscordRoute. The report now also asks the network's DNS server directly (UDP 53, outside NRPT and /etc/resolver), shows both columns and whether the fix is active, and its verdict names the case "the network's DNS is wrong, the fix corrects it". Live on Kablonet: network server and resolver both ok, fix not active; 8 new unit tests (packet building, compressed names and CNAME, REFUSED, a local UDP server, timeout, verdicts) |
| 2026-12-19 | Superonline report | finding | a friend's report: DNS poisoned (195.175.254.2), record split gets discord.com, gateway and cdn through but not updates.discord.com, which shares discord.com's addresses; the control (example.com on discord.com's address) timed out after the blocked attempts. Discord looped on "Update failed"; the app showed "On" with ping and API check failing, then "Retrying" with "engines.log is being used by another process". Changes: every DPI variant must get both discord.com and updates.discord.com through the engine, else the forged-hello ladder runs; stop steps all run even when one throws, engines.log is opened shared, a start waits for a stop still running; "Connection problem" state after 3 failed API checks; UDP loss probe asks for cloudflare.com; the report tests each name on its own address, splits before plain, prints every failure with an English cause, and runs the control before and after. Superonline itself still untested |
| 2026-12-19 | report + engine check (Kablonet) | PASS | 72/72 unit tests (4 new). New report live: each name on its own address, plain and TCP split "reset", record splits OK, control before OK and after OK. Two `run --engine-only` sessions at once (the second used to fail on the engines.log lock): both started; startup check through sing-box: discord.com OK (305 ms), updates.discord.com OK (185 ms); UDP loss 0 %. Service path (variant escalation, Connection problem state) not run live yet: needs this build installed as the service |
| 2026-12-19 | service install (Kablonet) | PASS | 0.3.2-local test build over the installed 0.3.0 through Explorer, one UAC prompt: service restarted, "Bypass check, standard: discord.com OK (267 ms), updates.discord.com OK (180 ms)", so the standard record split is kept as before. Pipe status: On, ping 23 ms, UDP 0/5 lost, Discord running. "Connection problem" screen checked with `render-preview` (new main-degraded.png step); the live switch to it was not forced (needs breaking the engine's path as admin). The escalation to forged hello only runs where record split fails: Superonline |
| 2026-12-19 | Connection problem state (live) | PASS | temporary outbound firewall block for sing-box to 162.159.0.0/16 (elevated, 60 s, removed afterwards, none left): API checks failed from 01:01:25, state Degraded ("Connection problem") at 01:01:37 after the third, direct ping kept answering (22 to 27 ms); rule removed 01:02:24, state On on the next check. Service log: "Discord unreachable through the engine (3 checks in a row)" and "Discord reachable again" |
| 2026-12-19 | own desync strategies (Kablonet, direct) | PASS / finding | `discordroute desync`: rec-sni1, rec-sni1-split-disorder and split2-oob complete the handshake for discord.com, updates.discord.com and gateway.discord.gg (the junk urgent byte is taken out by Cloudflare's TCP, the DPI keeps it); split2-disorder and split1-sld-disorder are reset after the resend (about 380 ms), so this DPI reassembles reordered segments |
| 2026-12-19 | per-name plan (Kablonet, `discordroute plan`) | PASS | trial sing-box with one inbound per method: every critical name on record split, no extra routes; engine without ProxiFyre: all 5 names OK. With `--only desync`: every name through sing-box, its socks outbound and the desync relay (rec-sni1): all 5 OK, 14 relay connections. 82/82 unit tests (ClientHello parsing, cuts, planner order, per-name and trial configs accepted by `sing-box check`, relay end to end on loopback, voice packet). Service with the trial not installed yet; forged hellos in the trial and the tunnel route not run live (no WireGuard profile here) |
| 2026-12-19 | voice check | PASS | latency.discord.media/rtc lists region servers (bucharest, warsaw, milan, frankfurt, marseille); each answers the voice IP discovery packet on UDP 19302 (not on 50000 to 50010): bucharest 64 ms, warsaw 76 ms. In the report and the service log only the region, server and time are kept, never the address in the answer |
| 2026-12-19 | per-name plan in the service (Kablonet) | PASS | 0.3.2-perhost builds installed through the elevated installer (two UAC prompts). Normal start: voice check bucharest 72 ms and warsaw 83 ms, every critical name on record split, engine check 5/5, routing on 8 s after the service started; Discord's connections through the engine, ping 25 ms, UDP 0/5 lost. Hidden `ForceMethod` setting sent over the pipe: `desync`: every name on rec-sni1 through the relay, engine check 5/5, Discord's gateway connection (162.159.130.234) held through the relay; `spoof`: every name on the wrong-sequence forged hello (admin, inside the trial and the engine), engine check 5/5. Setting cleared: back to record split, On. Not run live: mixed per-name routes in the service (only arise where names need different methods), the tunnel route (no WireGuard profile here), Superonline |
| 2026-12-20 | pipe "All pipe instances are busy" | fixed | a friend's v0.3.4 service.log: the error twice about every 15 s, 1420 lines on 2026-12-15 and 187 on 2026-12-20 exactly during a League of Legends game (00:25:04 to 00:47:27). Cause: each "status" request counted Discord's processes inline (a walk over every process with `MainModule`, slow while a game runs and with anti-cheat protected processes), several requests ran that count at once, and the UI started a new request every 1.5 s even while the previous one still waited (up to 5 s), also from the tray. Requests piled up on the server's 4 instances, and a client that connected but had not sent its line held an instance with no time limit. Fix: `PipeServer` in Core (16 instances, 10 s to send the request, one log line per error burst plus a line when it accepts again); status answered from memory with one background count at most every 5 s; process paths read with QueryFullProcessImageName first; the UI refreshes one request at a time, every 5 s when hidden, and its pipe client no longer waits for the UI thread between connect and send. 4 new tests (round trip; three stalled clients dropped after the timeout with one error line and one recovery line; 12 overlapping requests without errors; the burst log), 86/86. Not yet run on the friend's PC |
| 2026-12-20 | update installed an older release | fixed | on this PC the app's last check had seen v0.3.4; v0.3.5 came out after that, and clicking **Update** installed 0.3.4 (install.log: `DiscordRoute-0.3.4.exe` at 14:17). The next check after the restart found 0.3.5, so the banner came back. Windows and macOS now ask GitHub for the latest release once more when **Update** is clicked and take the newest; if that request fails, the release already known is installed. 86/86; the Swift change compiles on CI only |
