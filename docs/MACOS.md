# DiscordRoute for macOS

Status: daemon and menu bar app implemented and tested on macOS 26 (Apple Silicon, Türksat Kablonet,
December 2026). Same goals as Windows ([ARCHITECTURE.md](ARCHITECTURE.md)): route only Discord around
Turkish ISP blocking, leave everything else on the original connection, no system proxy, no global
DNS change, survive reboots, recover by itself, remove everything on uninstall.
Measurements: [INTEGRATION-TESTS.md](INTEGRATION-TESTS.md), rows marked macOS.

## 1. Components

```mermaid
flowchart LR
  subgraph User
    UI[DiscordRoute.app<br/>SwiftUI menu bar] -. Unix socket, JSON .-> D
    DC[Discord and anything else<br/>talking to Discord's addresses] -->|routes for Discord ranges only| T
    O[Every other app] -->|unchanged routes| N[(Wi-Fi / Ethernet)]
  end
  subgraph root
    D[discordrouted daemon<br/>launchd, KeepAlive] -->|child, same process group| S[sing-box 1.14.9]
    D -->|optional| R[/etc/resolver files<br/>Discord domains only/]
  end
  T[utun: TUN of sing-box] --> S
  S -->|DPI mode: direct, TLS record split, bound to the physical interface| N
  S -->|WireGuard mode| N
```

| Part | What it is |
|---|---|
| `discordrouted` (`src/DiscordRoute.Mac.Daemon`) | .NET 10, one self-contained file. Roles: `daemon` (the launchd job, root), `install` / `uninstall` (root), `ctl` (talks to the socket), `routes` / `config` / `fetch` (tools) |
| `DiscordRoute.app` (`mac/DiscordRouteMenu`) | SwiftUI `MenuBarExtra`, macOS 13+, no Dock icon (`LSUIElement`). Contains `discordrouted` in `Contents/MacOS` |
| sing-box 1.14.9 | Official darwin build, downloaded at install time and checked against the SHA256 pinned in `engines/engines.lock.json` (platform `osx-arm64` / `osx-x64`) |
| `DiscordRoute.Core` | Shared with Windows: ISP probe, mode planner (`RoutePlanner`), sing-box config, health monitor, WireGuard parser, engine fetcher, protocol types |

## 2. Capture by destination

macOS has no per-process capture without an Apple Network Extension (paid developer account,
entitlements, system extension). Version 1 therefore routes **by destination**:

- sing-box runs a `tun` inbound with `auto_route: true`, `strict_route: false` and `route_address`
  set to Discord's ranges only. Only those routes point at the utun; every other destination keeps
  its route and never touches sing-box (measured: no other route added or removed, 8.8.8.8, 1.1.1.1
  and the WARP range stay on Wi-Fi).
- `route.auto_detect_interface: true`: sing-box's own connections leave through the physical
  interface (IP_BOUND_IF) instead of looping back into the TUN.
- Ranges (`DiscordRoutes`): `162.159.128.0/20` (every Discord answer seen in December 2026) plus the
  /24 of each IPv4 address that Discord's host names resolve to over DoH at each start (today four
  more /24 for `dl.discordapp.net` and `discord.co`). Private ranges and the WARP endpoints
  (`162.159.192.0/24`) are never routed.
- The same SNI rule as Windows: only Discord's names get `tls_record_fragment`; anything else that
  happens to use these addresses passes unchanged.
- The SOCKS inbound stays next to the TUN: the health monitor measures through it, as on Windows.

Side effect, accepted: anything that talks to Discord's addresses is routed too, for example Discord
in a browser. Discord's QUIC (HTTP/3) and Encrypted Client Hello traffic to these addresses passes
through unchanged and worked on Kablonet.

**Voice.** By default voice stays on the native path (Discord's voice servers are outside the
routed ranges: today `weu.discord.media`, on Google Cloud). "Route voice" adds Discord's Cloudflare
voice network (`104.29.0.0/16`) and the regions listed by `latency.discord.media/rtc`. Voice servers
elsewhere cannot be told apart by destination and keep the native path: a limit of version 1.

**Sockets that must see the raw ISP.** The ping to Discord's edge and the network check's probes go
to Discord's addresses, so on macOS they would enter the TUN (the ping would then measure the local
TUN stack, about 0 ms). `DirectSockets.Configure` binds them to the physical interface, which is the
same path sing-box's own connections take. Windows leaves the hook empty.

## 3. Discord-only DNS

When the system resolver gives wrong answers for Discord (Turkish ISP resolvers answer
`195.175.254.2`), or when forced in settings, the daemon writes one file per Discord domain in
`/etc/resolver` (`man 5 resolver`): `nameserver 127.0.0.1`, `port 5354`. sing-box listens there
(`direct` inbound, `hijack-dns`) and resolves over DoH (1.1.1.1, then 1.0.0.1, then 8.8.8.8).
Every other name keeps the system resolver.

- Each file starts with the marker `# DiscordRoute`; a file without it is never overwritten or removed.
- Files are removed when routing stops, at every daemon start (crash leftovers) and on uninstall,
  followed by `dscacheutil -flushcache` and `killall -HUP mDNSResponder`. If DiscordRoute created
  `/etc/resolver` itself, the empty folder is removed too; a folder that existed before stays.
- Measured (forced on): `scutil --dns` sends discord.com to 127.0.0.1 port 5354, a lookup through
  the system resolver reaches sing-box, `example.com` never does, and everything is gone afterwards.
- Open: whether Discord's Chromium network stack honours `/etc/resolver` (it may use its own DNS
  client). It only matters on networks whose resolver lies; the home network used for testing gives
  correct answers.

## 4. Daemon and launchd

- `/Library/LaunchDaemons/io.github.furkankocatas.discordroute.plist`: `RunAtLoad`, `KeepAlive`,
  `ThrottleInterval` 3 s.
- sing-box is a child in the daemon's process group. launchd kills a job's whole process group when
  the job dies, so a crashed daemon takes the TUN and its routes with it (measured with SIGKILL), and
  launchd restarts the daemon (routing back in 1.1 s). A sing-box crash alone is restarted by the
  daemon (back in 2.2 s). A pid file lets a restarted daemon stop a sing-box left by a daemon that
  was started by hand.
- On SIGTERM (`launchctl bootout`, shutdown, update) the daemon removes its resolver files and stops
  sing-box gracefully.
- Control: `/var/run/discordroute.sock`, `root:staff`, mode 0660, the Windows pipe protocol (one JSON
  line each way: `status`, `enable`, `disable`, `getSettings`, `setSettings`, `diag`) plus `report`
  (network check) and `version`, whose text comes back in `Error` like `diag`.
- A WireGuard profile is imported, not read in place: the app copies the chosen `.conf` to
  `/private/tmp/discordroute-wg-*.conf`. The daemon opens that file once, without following a
  symbolic link and without blocking on a FIFO, and checks the open descriptor: a regular file with
  one link, owned by the user on the other end of the socket (`LOCAL_PEERCRED`), at most 64 KB. Only
  then is it stored as `/Library/Application Support/DiscordRoute/wireguard.conf` (root, 0600) and the
  copy deleted. So the socket cannot be used to read other files as root, also not by swapping the
  file between a check and the read.
- Files: `/Library/Application Support/DiscordRoute/` (`bin/`, `engines/`, `runtime/` (0700),
  `settings.json`), logs in `/Library/Logs/DiscordRoute/`.

## 5. Install, update, uninstall

First click on the power button (or "Update needed" when the app is newer than the daemon):

1. The app computes the SHA256 of its bundled `discordrouted` and copies it to a private folder in
   `/private/tmp`.
2. One standard password dialog (`do shell script ... with administrator privileges`, from the app,
   so it names DiscordRoute). As root: copy into `/Library/Application Support/DiscordRoute/bin`,
   `chown root:wheel`, check the SHA256 there, then run that root-owned copy's `install` in the
   background (the app follows its log, so the menu bar never freezes).
3. `install` stops an older daemon (`launchctl bootout`), downloads and verifies sing-box, writes the
   plist and starts the job (`launchctl bootstrap system`).

Why the staging: a root process started from the password dialog could not read a script under
`~/Documents` (it silently did not run; `sudo` in a terminal could), most likely macOS privacy
protection, and the app may sit in `~/Downloads` or run translocated (Gatekeeper's randomised
read-only copy of a downloaded app that was not moved with Finder; measured with the CI build). Running only a root-owned, hash-checked copy also
means nothing in a user-writable place ever runs as root.

Updating the app itself (update notifier, `Updater.swift`, as on Windows):

1. Once a day (Settings switch, on by default; **Check now** any time) the app sends a HEAD request
   to `github.com/FurkanKocatas/DiscordRoute/releases/latest` and reads the version from the
   `/releases/tag/vX.Y.Z` it ends at (no REST API, so no per-IP rate limit). A newer release shows a
   banner above the power button.
2. **Update** downloads this Mac's zip and `SHA256SUMS.txt` of that release, accepts the zip only if
   its SHA256 matches, unpacks it with `ditto` on the app's own volume, and accepts the new bundle
   only if its identifier is this app's, its `CFBundleShortVersionString` equals the release version
   and `codesign --verify --deep --strict` passes. Downloads made by the app carry no quarantine
   attribute, so Gatekeeper does not ask again.
3. The app swaps itself in place (`FileManager.replaceItemAt`) and relaunches once its process has
   exited. The new app finds the daemon older than itself and shows "Update needed": one click and
   the password dialog above update the daemon.
4. A copy that cannot replace itself (running translocated, or from a folder the user cannot write,
   e.g. /Applications for a standard user) opens the release page instead and says why.

Nothing in this path runs as root; the daemon update keeps its own hash-checked root path. Each
step goes to the unified log: `log show --last 1h --predicate 'subsystem == "io.github.furkankocatas.discordroute"'`.

Accepted risk until releases are signed: `SHA256SUMS.txt` comes from the same GitHub release as the
zip, and an ad-hoc signature proves no publisher, so the checks catch a broken or swapped download
but not a release published by someone who took over the repository. Same on Windows. With a
Developer ID, the update should also require the running app's Team ID (designated requirement).

Uninstall (Settings, password dialog): `launchctl bootout`, then the plist, socket, resolver files,
`/Library/Application Support/DiscordRoute` and `/Library/Logs/DiscordRoute` are removed and the
login item is unregistered. Measured: routing table and `scutil --dns` back to the state without
DiscordRoute, no process, no file. The user then moves the app to the Trash.

## 6. State and clean restoration

| Change | When | Normal stop | Crash | Uninstall |
|---|---|---|---|---|
| sing-box, utun and its routes | while on | stopped (SIGTERM), routes go with the utun | killed with the daemon's process group | n/a |
| `/etc/resolver/<Discord domain>` files | while on, only if DNS is poisoned or forced | removed | removed at the next daemon start | removed |
| launchd job, plist, daemon, engines, settings, logs | install | stay | stay | removed |
| Login item ("Open at login") | user setting | stays | stays | removed |

Never changed: system proxy, network service DNS, the default route, any other app's routes, the
hosts file, Discord's own files.

## 7. Menu bar app

SwiftUI rather than Avalonia: the app is a few MB (the .NET daemon is the large part), the menu bar,
template icon, login item (`SMAppService`) and password dialog are native, and it builds with the
Xcode Command Line Tools alone. The texts are the Windows strings from `Loc.cs`, adapted (menu bar,
Mac, no driver), English and Turkish. The icon is the Windows route glyph drawn by the same
geometry: a template image when off (it follows the menu bar's colour), blurple when on, amber while
starting or retrying.

## 8. Distribution and trust

Release assets: `DiscordRoute-macOS-arm64.zip` and `DiscordRoute-macOS-x64.zip`, with their lines in
`SHA256SUMS.txt`, built by the `macos` job of `.github/workflows/release.yml`. The Windows job
creates the release as a draft; the `macos` job attaches the zips and the full checksum file and
then publishes it, so the update notifier never finds a "latest" release without the Mac zip (it
would fail with HTTP 404). If no macOS runner is free the release simply stays a draft until the
job is re-run. The bundle is ad-hoc
signed only, so Gatekeeper blocks the first launch of a downloaded copy: **System Settings →
Privacy & Security → Open Anyway** (steps in [RELEASE_NOTES.md](RELEASE_NOTES.md), English and
Turkish). The proper fix is the Apple Developer Program (99 USD a year): Developer ID signing and
notarization. SignPath does not sign for macOS.

sing-box itself needs no Developer ID: Go ad-hoc signs darwin binaries, and files downloaded by the
daemon carry no quarantine attribute (measured).

## 9. Build and test

```bash
scripts/build-mac.sh            # this Mac's architecture; or: scripts/build-mac.sh x64 0.2.0
```

Output: `artifacts/mac/<arch>/DiscordRoute.app` and `artifacts/mac/DiscordRoute-macOS-<arch>.zip`.
Needs the .NET 10 SDK and Swift (Command Line Tools are enough; an Intel build cross-compiles).
The daemon is published uncompressed: a compressed single file unpacks its assemblies into memory
(measured 84 MB peak instead of 61 MB; installed daemon 114 MB before, 75 MB after).

Tests (macOS IDs M-01 to M-11 in INTEGRATION-TESTS.md):

- `dotnet test tests/DiscordRoute.Tests` runs on macOS too (Windows-only tests are skipped).
- `scripts/mac-poc.sh` (sudo): engine with the Discord-only TUN, control case, SIGKILL cleanup.
- `scripts/mac-daemon-tests.sh [--uninstall]` (root, from a copy in /private/tmp): crash recovery,
  DNS fix, clean uninstall, against the installed daemon.
- `discordrouted ctl status|diag|report`, `discordrouted ctl set DnsFix=on` (any local user).

## 10. Open questions and next steps

| Question | Next step |
|---|---|
| Does Discord's Chromium honour `/etc/resolver`? | Test on a network with a poisoned resolver (or force the fix and watch sing-box's DNS inbound while Discord starts) |
| Video, screen share, packet loss with a second account (M-05); Wi-Fi off/on (M-09); sleep and wake (M-10) | Run on this Mac |
| Memory: daemon 75 MB plus sing-box about 50 MB | NativeAOT for the daemon (needs source-generated JSON in Core) |
| Voice servers outside Cloudflare cannot be routed by destination | Revisit with an ISP that blocks voice; a Network Extension would capture by process |
| A manually started test sing-box once exited cleanly with no log line (not seen under the daemon, which would restart it) | Watch the daemon log for "sing-box exited" |
| Gatekeeper step for every downloaded build | Apple Developer ID and notarization |
