# DiscordRoute architecture

Status: CLI proof of concept, Windows service and WPF app implemented (single executable).
Research behind every decision: [RESEARCH.md](RESEARCH.md).

## 1. Goals and non-goals

Goals:

- Only Discord's desktop processes are rerouted; every other process keeps its original path, byte for byte.
- TCP and UDP (gateway, API, CDN, voice, video, screen share).
- Two transports: **DPI mode** (direct, TLS record split, no third party) and **tunnel mode**
  (Cloudflare WARP or any WireGuard config).
- No system proxy, no route changes, no global DNS change. The only optional system changes are a
  Discord-only NRPT rule and Discord-only WFP filters, both tagged and removable.
- Automatic recovery, live health stats, optional fail-closed, clean removal.

Non-goals: Discord in a web browser, other apps, MASQUE, running without admin rights.

## 2. Components

```mermaid
flowchart LR
  subgraph User session
    D[Discord.exe and helpers<br/>Update.exe] -->|TCP/UDP| K
    G[Games, browsers, everything else] -->|unchanged| K
    T[DiscordRoute.exe UI<br/>WPF + tray] -. named pipe .-> S
  end
  subgraph Kernel
    K[Windows Packet Filter<br/>NDIS filter ndisrd.sys]
  end
  K -->|outbound packets| P[ProxiFyre<br/>process check]
  P -->|not Discord: re-injected as is| N[(Physical NIC)]
  P -->|Discord: SOCKS5 CONNECT / UDP ASSOCIATE| B[sing-box<br/>127.0.0.1 SOCKS, random creds]
  B -->|DPI mode: direct, TLS record split| N
  B -->|names that need it: SOCKS5| Y[Desync relay<br/>inside the service]
  Y -->|ClientHello cut, out of order, junk byte| N
  B -->|Tunnel mode: WireGuard userspace| N
  S[DiscordRoute.exe --service<br/>LocalSystem] -->|SCM: ProxiFyreService| P
  S -->|job object| B
  S -->|optional| F[WFP filters<br/>fail-closed]
  S -->|optional| R[NRPT rule<br/>Discord suffixes only]
```

| Component | Role | Notes |
|---|---|---|
| `DiscordRoute.Core` | Discord detection, config generation, engine supervision, health, ISP probe, binary fetch/verify | Library shared by CLI and service |
| `DiscordRoute.Cli` (`discordroute.exe`) | PoC commands: `detect`, `probe`, `fetch`, `run`, `verify` | Exists today |
| `DiscordRoute.Probe` (`drprobe.exe`) | Reports egress IP over TCP and UDP and Discord TLS reachability for its own process | Two copies: captured and control |
| `DiscordRoute.App` (`DiscordRoute.exe`) | One self-contained executable with three roles: WPF window + tray (default), Windows service (`--service`), elevated installer (`install` / `uninstall`) | WinForms `NotifyIcon` from the Windows Desktop runtime; only extra package: Microsoft's `System.ServiceProcess.ServiceController` |
| ProxiFyre 2.10.0 | Per-process capture into SOCKS5 | Official binary, separate process |
| sing-box 1.14.9 | SOCKS5 inbound, routing, TLS fragmentation, WireGuard | Official binary, separate process |
| Desync relay (`DiscordRoute.Core/Desync`) | DiscordRoute's own ClientHello cutting: extra TLS records, TCP segments, one segment sent with TTL 1 so it arrives out of order, a junk byte sent as urgent data that the server drops | Loopback SOCKS5 server in the service process (which ProxiFyre never captures); ordinary sockets, no driver; sing-box sends it only the names whose method is one of its strategies |
| Windows Packet Filter 3.6.2.1 | NDIS filter driver used by ProxiFyre | Official signed MSI, installed once |

## 3. Data path

1. Discord opens a connection. The NDIS filter hands the outbound packet to ProxiFyre.
2. ProxiFyre maps the packet to its process (cached IP Helper tables) and checks the image path
   against the rule. The rule lists each Discord install root as a plain path
   (`C:\Users\<u>\AppData\Local\Discord\`), which ProxiFyre matches as a substring of the full image
   path. This covers every `app-x.y.z` version, `Update.exe` and helper processes, survives
   updates, and cannot match an unrelated `Update.exe` or `discordroute.exe`.
3. Non-matching packets are re-injected unchanged. Inbound traffic is never intercepted.
4. Matching TCP flows are terminated by ProxiFyre's local redirector and sent as SOCKS5 CONNECT
   (destination IP) to sing-box; UDP goes through one SOCKS5 UDP ASSOCIATE per local port.
5. sing-box sniffs the TLS SNI, then:
   - **DPI mode:** each name Discord needs can have its own method (see the per-name plan below):
     an exact-name rule sends it unchanged, with a TLS record split (`tls_record_fragment`, optionally
     `tls_fragment`), after a forged hello (`tls_spoof`), to the desync relay (socks outbound, the
     login names the strategy, TCP only) or into the WireGuard endpoint. The rest of Discord's
     suffixes gets discord.com's method. Everything else from Discord goes direct unchanged.
   - **Tunnel mode:** sends everything through the WireGuard endpoint. There is no direct rule, so
     a dead tunnel means failed connections, never a leak.
6. LAN destinations stay direct (`bypassLan`), so Discord RPC, the overlay and LAN streaming are unaffected.

### Mode selection

`discordroute probe` (and the service at start) classifies the network:

| Probe result | Mode chosen | Capture |
|---|---|---|
| Plain TLS reset, TLS record split works, voice host reachable | DPI | TCP only (voice UDP stays native, zero added latency) |
| Record split also fails, or IP blocked | WARP / WireGuard | TCP + UDP |
| Nothing blocked | Off (offer to stop) | none |

The user can always force a mode. Kablonet today: **DPI, TCP only**.

Automatic mode in detail (each start of routing):

1. Pick a DNS-over-HTTPS server that answers: 1.1.1.1, then 1.0.0.1, then 8.8.8.8.
2. Quick probes from the service (no engine): plain TLS, TLS record split, record split sent as
   separate TCP segments. The first that completes a handshake with discord.com wins.
3. If none does and a WireGuard profile is set: tunnel mode.
4. Otherwise DPI mode, and the per-name plan below tries the heavier methods. The forged hellos are
   sing-box's `tls_spoof` (a fake ClientHello for `www.google.com` sent first) with `wrong-sequence`,
   `wrong-md5` or `wrong-checksum`; they need administrator rights, which the LocalSystem service has.
   (The macOS daemon still uses the earlier whole-engine ladder.)
5. **Per-name plan** (DPI mode). Names differ even on one network: on Superonline (report of
   2026-12-18) a record split got discord.com through and not updates.discord.com, which shares its
   Cloudflare addresses, and Discord then loops on "Update failed". So each critical name
   (`discord.com`, `gateway.discord.gg`, `cdn.discordapp.com`, `updates.discord.com`,
   `dl.discordapp.net`) gets its own method from this ladder, lightest first:
   unchanged (only when plain TLS passed), record split, record + TCP split, the relay's strategies
   (`DesyncStrategy.Catalog`), the three forged hellos, and the tunnel when a WireGuard profile is set.
   A trial sing-box (`TrialEngine`: one SOCKS inbound per method, no ProxiFyre, Discord untouched)
   fetches each name through each method until one answers; the next name starts with the previous
   name's winner, since every failed try is one more blocked hello the network may punish.
6. The real engine runs with those routes and every critical name is fetched through it once more.
   If some still fail, the status says some servers are still blocked and asks for a WireGuard profile.
7. **Voice check:** latency.discord.media/rtc lists Discord's voice region servers, which answer the
   voice IP discovery packet on UDP 19302 (the packet a voice-filtering DPI would match). If none of
   the first two regions answers and voice UDP is not captured, voice goes through the WireGuard
   profile when one is set (UDP captured, one `network: udp` rule to the endpoint); otherwise the
   status says voice may be blocked. The answer carries the sender's public address; it is not read.

The relay's strategies mirror what Turkish users run with other tools, re-done with ordinary
sockets: zapret2's per-ISP `multidisorder:pos=2:seqovl=1` (Türk Telekom, Superonline, Kablonet,
Turkcell and Vodafone mobile), zapret's `pos=1,midsld` Discord profiles and ByeDPI's
`--split 1 --disorder 3+s --tlsrec 1+s`. Out of order comes from sending one segment with TTL 1
(the first router drops it, TCP resends it about 300 ms later with the normal TTL); the junk byte
is urgent data, which the server's TCP takes out of the stream and a reassembling DPI keeps. What
needs raw packets (fake hellos with a low TTL, sequence overlap) is left to sing-box's forged hello
and to the tunnel. Kablonet (2026-12-19): record split at SNI+1 and the junk-byte strategies pass,
out of order alone is reset (that DPI reassembles reordered segments).

## 4. DNS

Discord resolves names through the Windows DNS Client service (svchost), not its own process, so
per-process capture cannot fix DNS. sing-box has no "dial the sniffed name" option in 1.14.

- Each time routing starts, the service compares what Windows resolves for `discord.com` with a
  DNS-over-HTTPS answer from 1.1.1.1. Disjoint answers mean the resolver lies (Turkish ISP
  resolvers answer `195.175.254.2`).
- Then (setting `DnsFix`: auto = only when poisoned, on, off) it adds one NRPT rule covering each
  Discord domain and its subdomains (36 namespaces), pointing at `127.0.0.53`. sing-box listens there
  (direct inbound + `hijack-dns`) and resolves over DoH, or through the tunnel in WireGuard mode, so
  a network that hijacks port 53 cannot interfere. If something else holds port 53 on that address,
  the rule points at 1.1.1.1 instead.
- The rule carries `Comment = "DiscordRoute"` and is removed when routing stops, at every service
  start (crash leftovers) and on uninstall. Adapter DNS is never touched. Verified by IT-13.

## 5. Process and install detection

- Install roots per user profile from `HKLM\...\ProfileList` (a LocalSystem service sees all users):
  `Discord`, `DiscordPTB`, `DiscordCanary`, `DiscordDevelopment` under `AppData\Local`.
  A root with Squirrel's `.dead` marker or no `app-*` folder counts as uninstalled.
- Updates create a new `app-x.y.z` folder under the same root: no config change needed.
- A `FileSystemWatcher` per `AppData\Local` detects new or removed flavors; the ProxiFyre config is
  regenerated and ProxiFyre restarted (about 1 s blip for Discord only).
- Excludes: `sing-box.exe` and DiscordRoute's own binaries, as a guard against capture loops.

## 6. Supervision, health and reconnection

- Engines run as child processes in a **kill-on-close job object**: if the supervisor dies, Windows
  kills them, so no orphan keeps capturing.
- Start order: sing-box (`sing-box check` first, wait for the SOCKS port), then ProxiFyre.
  Stop order: ProxiFyre, then sing-box. Every stop step runs even when an earlier one throws, and
  `engines.log` is opened shared. A Superonline user saw every start fail with "engines.log is being
  used by another process" (2026-12-18); a stop step that throws (ProxiFyreService refusing to stop)
  could leave the log open, and an "on" during a stop could start a second set of engines. Now a start
  that follows a stop waits until that stop has finished.
- Health sample every 5 s, through the same SOCKS path Discord uses:
  - **Ping (shown in the app):** one network round trip on Discord's route. DPI mode: median TCP
    handshake to Discord's edge (the DPI only reacts to the TLS hello, so the handshake is
    unfiltered and takes the same direct path). Tunnel mode: UDP round trip through the tunnel.
    Measured 24 to 29 ms on Kablonet. Discord's own voice ping is to the voice server, usually
    farther away (60 ms here), so it is expected to be higher.
  - **API check (health only, tooltip):** HTTPS GET `discord.com/api/v9/gateway` through the
    engine. About 3 round trips plus Discord's server time: 170 to 300 ms. An earlier version
    showed this as "latency", which looked like overhead but was not.
  - **Packet loss and UDP RTT:** DNS queries for `cloudflare.com` to 1.1.1.1 through SOCKS5 UDP
    ASSOCIATE. A neutral name: ISPs that intercept port 53 can stall queries for Discord's names,
    which showed up as 40 % loss that Discord's own traffic did not have.
  - **Unreachable:** after 3 failed API checks in a row the status turns from On to Degraded
    ("Connection problem") until a check succeeds again.
  - **Throughput and connections:** sing-box Clash API `/connections`.
  - **Resources:** CPU and private memory of each engine and of the service.
- Recovery:
  - engine exited: restart with exponential backoff (1 s to 30 s);
  - 3 failed probes in tunnel mode: restart sing-box for a fresh handshake;
  - repeated handshake failure: rotate WARP endpoint port 2408, 500, 1701, 4500;
  - network change: `NetworkWatcher` listens to `NetworkAddressChanged` and
    `NetworkAvailabilityChanged`, waits 5 s for the burst to settle, then compares a fingerprint of
    the interfaces that have a default gateway (gateway IP, gateway MAC from the ARP cache, IPv4
    subnet). Only a different network restarts routing, which runs the network check again and may
    pick another bypass. Losing the connection, or coming back to the same network, restarts nothing.
    Virtual adapters without a gateway (Hyper-V, WSL, Tailscale without an exit node) are ignored.

## 7. Fail-closed (optional, Discord only)

Built on WFP with two filter sets in DiscordRoute's own provider and sublayer:

1. **Persistent BLOCK** filters (`FWPM_FILTER_FLAG_PERSISTENT`) at ALE connect/recv-accept for each
   Discord executable path (app ID). They survive service crashes and reboots.
2. A higher-weight **PERMIT** for the same apps, added in a **dynamic WFP session** owned by the
   service and only while capture is healthy. BFE deletes dynamic-session filters when the owning
   process exits, so a crash removes the permit automatically.

Result: Discord can reach the network only while the service is alive and ProxiFyre plus sing-box
are healthy. ALE sees the original destination before the NDIS redirect, which is why the block must
be lifted (by the permit) during normal operation rather than scoped by destination.
Turning the option off deletes the provider, which removes every filter it owns.
In tunnel mode sing-box is already fail-closed for captured traffic; WFP covers the case where
capture itself is down.

## 8. Service and app

- Service `DiscordRoute` (LocalSystem, automatic start, SCM recovery: restart after 5 s, 5 s, 30 s).
  Owns all system changes. It drives ProxiFyre through ProxiFyre's own service (`ProxiFyreService`,
  manual start): ProxiFyre is a Topshelf program, and a Topshelf process started from session 0
  tries to run as a service and fails, so it cannot be a plain child of our service. If our service
  crashes, ProxiFyre keeps redirecting Discord to a SOCKS port that died with us, so Discord fails
  closed until SCM restarts the service (measured by IT-10).
- Firewall: ProxiFyre's local redirector receives redirected flows as inbound connections. On a
  Public network Windows auto-creates **block** rules named `proxifyre.exe` the first time it
  listens, and block beats allow. The installer deletes those and adds one allow rule
  (`DiscordRoute ProxiFyre`, program-scoped).
- UI: one big power button (on/off), live latency, packet loss and engine CPU/RAM; settings:
  open at sign-in (HKCU Run, `--tray`), turn on when Windows starts, close to tray, method
  (Automatic / DPI bypass / WireGuard + profile), route voice through the engine. First click on a
  machine without the service runs the elevated installer (one UAC prompt).
- Updates: the installed UI asks GitHub every 6 hours (switch in Settings, on by default) which
  release is latest, through the `/releases/latest` redirect rather than the REST API (whose 60
  requests an hour are per IP, often shared by an office or CGNAT). A newer release shows a banner,
  a tray item and one tray notification. **Update** downloads `DiscordRoute.exe` to
  `%LOCALAPPDATA%\DiscordRoute\updates` and accepts it only if its SHA256 matches the release's
  `SHA256SUMS.txt` and its file version matches the tag; once releases are signed, it must also be
  signed by the same publisher as the running copy. The verified file is held open without write
  sharing and started; its existing hand-off upgrades the installed copy after one UAC prompt and
  closes the old window. If the prompt is declined, the old version keeps running and says so.
  Accepted risk while releases are unsigned: the checksum file comes from the same release as the
  exe, so it catches a broken or swapped download, not a release published by someone who took over
  the repository; the same-publisher check closes that once SignPath signing is active.
- Languages: English and Turkish, switched live from a dropdown in Settings (default follows the
  Windows display language; stored per user). Status texts from the service are translated in the
  UI; established technical terms (DPI bypass, WireGuard, log, tray) stay in English.
- Tray icon: blurple when routing is on, grey when off, amber while retrying or when the service
  does not answer (icons generated by `scripts/make-icons.ps1`, original artwork). Left click opens
  the window; right click: Open, Turn on/off, Update to x.y.z (when one is out), Exit. Exiting the UI does not stop routing: the
  service owns it.
- Capture targets are static: every Discord flavor folder in every profile, `SquirrelTemp` and the
  `Discord*Setup.exe` installers, so installing or updating Discord needs no restart and a fresh
  install can download through the bypass. `ExtraAppPaths` adds folders or executables (Vesktop,
  a portable Discord).
- IPC: named pipe `\\.\pipe\DiscordRoute`, JSON messages. ACL: SYSTEM and Administrators full,
  interactive users may read status and request start, stop and mode change. One request line and
  one answer per connection (`PipeServer`): up to 16 instances, a client gets 10 s to send its line,
  status is answered from memory (the Discord process count is refreshed in the background, one
  count at a time, at most every 5 s), and a run of identical pipe errors is logged once. The UI
  polls every 1.5 s while visible and every 5 s from the tray, one request at a time.
- Secrets (WARP private key, generated configs) live in `%ProgramData%\DiscordRoute` with an ACL
  for SYSTEM and Administrators; the WARP key is additionally DPAPI-protected (machine scope).

## 9. State and clean restoration

Everything DiscordRoute changes, and how it is undone:

| Change | When | Normal stop | Crash | Uninstall |
|---|---|---|---|---|
| sing-box, ProxiFyre processes | running | killed in order | killed by job object | n/a |
| ProxiFyre capture mode in the driver | running | released with its handle | released with its handle (verified by IT-10) | n/a |
| NRPT rules (only if DNS poisoned) | running | removed | stay (harmless: correct answers); reconciled at next start | removed |
| WFP block (only if fail-closed) | always while enabled | stays by design | stays by design | provider deleted |
| WFP permit | while healthy | removed | removed by BFE | n/a |
| Windows Packet Filter driver | install | stays | stays | removed on request (`msiexec /x {4EC4289E-...}`) |
| Firewall allow rule `DiscordRoute ProxiFyre` | install | stays | stays | removed |
| `ProxiFyreService` (manual start) | install | stopped | keeps running until our service restarts (Discord fails closed) | removed |
| HKCU Run entry `DiscordRoute` (open at sign-in) | user setting | stays | stays | removed |
| Start Menu shortcut (all users) | install | stays | stays | removed |
| Service, files in Program Files / ProgramData | install | stay | stay | removed |

Not changed at any time: routes, adapter addresses, adapter DNS, WinINet/WinHTTP proxy, hosts file,
Discord's install folder.

Startup reconciliation: the service removes anything tagged DiscordRoute that does not match its
desired state before applying the new state.

## 10. Binary integrity and licensing

`engines/engines.lock.json` pins version, URL, SHA256 and, where signed, the Authenticode signer of
each third-party binary, per platform (`win-x64`, `osx-arm64`, `osx-x64`; each machine fetches only
its own). `fetch` refuses any mismatch and deletes the file. Nothing third-party is
committed or redistributed; see RESEARCH.md section 8.

## 11. Risks and open questions

| Risk | Mitigation / decision gate |
|---|---|
| ProxiFyre inspects every outbound packet in user mode (game latency) | IT-07 measures it. If the p99 overhead exceeds 1 ms, evaluate a capture engine that keeps non-Discord packets in the kernel (static filters by Discord IP ranges) |
| Kablonet DPI learns TLS record reassembly | Probe detects it; automatic fall back to WARP |
| WARP registration rate-limited or WireGuard deprecated for consumers | Custom WireGuard config path; MASQUE endpoint in sing-box 1.15 to evaluate |
| UDP leak for sockets closed within about 2 ms (ProxiFyre #193) | Irrelevant for voice (long-lived sockets); fail-closed covers strict needs |
| Windows Packet Filter license for non-personal use | Documented; driver is fetched, never redistributed |
| Coexistence with WireSock, other NDIS VPN filters, L2TP (BSOD #162) | Pre-flight check refuses to start with WireSock present; warns on L2TP |
