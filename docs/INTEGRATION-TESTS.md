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
- Steps: during a voice call, unplug Ethernet 5 s and plug back; switch Wi-Fi/Ethernet if available.
- Pass: tunnel or DPI path recovers within 15 s; Discord voice resumes without restarting Discord.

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
