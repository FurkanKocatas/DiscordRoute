# DiscordRoute: research notes (2026-12-14)

Sources are official docs, release pages, source code at the pinned tags, OONI Explorer, and
measurements taken on the target machine (Türksat Kablonet, Istanbul colo, IPv4 only).

## 1. How Kablonet blocks Discord

### Measured on this machine

| Check | Result |
|---|---|
| DNS via the home router, 1.1.1.1, 8.8.8.8, DoH | Same, correct Cloudflare IPs (router upstream is not the ISP resolver) |
| TCP connect to Discord IPs (162.159.128.0/17) | OK |
| TLS, SNI `discord.com`, `gateway.discord.gg`, `cdn.discordapp.com`, `updates.discord.com` | **TCP RST** right after ClientHello |
| TLS, SNI `latency.discord.media` (voice region discovery) | OK, returns voice region IPs (104.29.0.0/16, Cloudflare) |
| Same Discord IP, SNI `example.com` | OK, so there is no IP block |
| ClientHello split into two TCP segments (with or without delay) | Still RST: the DPI reassembles TCP |
| ClientHello split into **two TLS records** (cut at byte 1 of the body or inside the SNI) | **OK, HTTP 200** |
| sing-box 1.14.9 `tls_record_fragment` via SOCKS, IP or domain destination | **OK** for discord.com, gateway, cdn |

### Published evidence

- OONI: Discord blocked since 8 Oct 2024 on most Turkish networks. On Türksat (AS47524) the ISP
  resolver answers `195.175.254.2` (a BTK block page), and with a third-party resolver every TLS
  handshake with a Discord SNI is reset. TurkNet blocks by DNS only.
- Reset list (suffix match, not substring): `discord.com`, `discordapp.com`, `discord.gg`, `discord.co`.
  Not reset: `discord.media` (voice), `discordapp.net` (media proxy), `discordcdn.com`, `dis.gd`.
- Plain DNS to 1.1.1.1 is not hijacked on Türksat.
- No primary evidence that WARP (162.159.192.0/24, UDP 2408/500/1701/4500) is blocked in Turkey.
- Voice UDP blocking was unconfirmed in published sources (OONI does not test it). The voice
  handshake (WSS to `*.discord.media`) is not SNI-filtered. **Confirmed on this line (2026-12-14):**
  with only Discord's TCP captured, joining a voice channel reaches "Voice Connected" over the
  native UDP path, so Kablonet does not block voice UDP.

### Other ISPs (published reports, Oct to Dec 2026; not tested by us)

| | Türk Telekom (AS9121) | Superonline (AS34984) | Turkcell mobile (AS16135) | Vodafone |
|---|---|---|---|---|
| ISP resolver | poisoned (195.175.254.2) | poisoned | poisoned | poisoned |
| Plain DNS to 8.8.8.8 / 1.0.0.1 etc. for Discord names | refused (OONI, small sample) | correct answers | correct answers | DoT blocked on mobile, DoH works |
| TLS to Discord | reset (145 of 145, OONI) | reset or silent drop | mostly silent drop | reset |
| TLS record split alone | works (SplitWire developer test, Dec 2026) | unconfirmed | unconfirmed | needs fake hello |
| Reported working | record split; zapret fake ttl or multidisorder | zapret fake + md5sig; multidisorder; ByeDPI tlsrec+disorder; GoodbyeDPI -5 + DoH | zapret multidisorder, fake ttl | fake hello with a google.com ClientHello + badseq |
| Voice | no separate block reported | reported dropping; fixed with UDP fake packets | unknown | voice stuck on "Connecting" reported |
| WARP | reachable (TT Fiber) | one user: never worked | WireGuard works | mobile blocks WireGuard handshake |

Sources: OONI Explorer raw measurements; SplitWire-Turkey code and issues #212, #219, #231, #232;
GoodbyeDPI-Turkey #82, #163; SplitCord-Turkey engines and #18; net4people #413; DonanımHaber.

Design consequences: DNS for Discord names must use DoH (port 53 to public resolvers is not
reliable on Türk Telekom); the automatic mode needs a forged-hello fallback for Superonline and
Vodafone style DPI (sing-box `tls_spoof` with `wrong-sequence`, `wrong-md5` or `wrong-checksum`,
verified through the engine before it is kept); voice on Superonline/Vodafone may need a tunnel.

### Consequences for the design

1. On Kablonet the bypass needs **no tunnel**: splitting the ClientHello into TLS records for
   Discord's TLS connections is enough. Voice UDP can stay on the native path.
2. The ISP resolver is poisoned, so DNS must be fixed **for Discord names only** when the system
   resolver is the ISP's (it is not on this machine today, but the router can be reset).
3. A tunnel (WARP or custom WireGuard) remains the fallback for ISPs with IP or UDP blocking.

## 2. Capture engines evaluated

| | ProxiFyre 2.10.0 | sing-box 1.14.9 (TUN) | WireSock Secure Connect | WinDivert / zapret |
|---|---|---|---|---|
| Per-process selection | Yes: name, path substring, path pattern | Yes, but only after **all** traffic enters the TUN | Yes (`AllowedApps`) | No (needs own flow tracking) |
| Other apps' packets | Outbound packets inspected in user mode and re-injected unchanged | Terminated and re-originated by a userspace stack | Kernel filter | Only filtered packets leave the kernel |
| TCP + UDP | Yes (SOCKS5 CONNECT + UDP ASSOCIATE) | Yes | Yes | Yes |
| System changes | NDIS filter driver; no routes, DNS or proxy | Adapter, routes, DNS hijack | Driver, adapter address, routes | WinDivert driver |
| License | AGPL-3.0, driver free for personal use | GPL-3.0-or-later | Proprietary, non-commercial | LGPL/GPL, MIT |
| Source | Open | Open | Closed | Open |

**Selected: ProxiFyre for capture, sing-box for transport.** They are complementary, not rivals:

- ProxiFyre is the only open-source option that selects by process **without** pulling other
  applications' connections through a userspace network stack. Its `appNames` path substring
  rule lets us match exactly the Discord install roots.
- sing-box provides everything after capture: authenticated SOCKS5 inbound with UDP ASSOCIATE,
  TLS record fragmentation per domain, WireGuard endpoint (WARP or custom) on a userspace stack
  (no adapter, no admin), DoH, and a stats API.
- sing-box TUN alone was rejected: every game and browser connection would be terminated and
  re-originated in sing-box, and it changes routes and DNS globally.
- WireSock was rejected: closed source, non-commercial license, and it is what SplitWire left
  half-installed on this machine.

Known ProxiFyre limitations that shape the tests (see INTEGRATION-TESTS.md):

- All outbound TCP/UDP packets of all processes go to user space for the process check
  (`MSTCP_FLAG_SENT_TUNNEL`; kernel static filters pass only ICMP, LAN and the SOCKS upstream).
  Inbound traffic is untouched. A ping-spike issue (#62) was fixed in 2.0.1; there are no published
  benchmarks, so IT-07 measures game-path overhead.
- If the SOCKS server is down, matched connections fail (no direct fallback). If ProxiFyre itself
  stops, matched apps go direct. UDP from a socket closed within about 2 ms can leak (#193).
- Must not run together with WireSock (#186).
- `includeChildren` must stay **off**: Discord opens links in the browser, which would then be tunneled.

## 3. Transport details (sing-box 1.14.9)

- `endpoints[].type = wireguard` (the old outbound was removed in 1.13). `system: false` uses the
  gVisor stack. WARP needs `mtu: 1280`; `reserved` must be exactly 3 bytes.
- Rule actions: `sniff` first, then `route` with `tls_record_fragment: true` for Discord suffixes.
- There is no replacement for `sniff_override_destination`: a poisoned IP is dialed as is. DNS must
  therefore be correct before Discord connects (NRPT rule, section 5).
- Clash API (`/connections`, `/proxies/{name}/delay`) is in the official build. V2Ray API is not.
- Graceful stop needs CTRL_BREAK to a shared console; killing is safe because the SOCKS-only
  config leaves no system state.

## 4. WARP

- Registration: `POST https://api.cloudflareclient.com/v0a5641/reg` with an Android-like TLS
  fingerprint (uTLS). Plain .NET `HttpClient` gets HTTP 429 since mid-2026, so the official `wgcf`
  binary (MIT) is used for registration only. Registration means accepting Cloudflare's WARP terms
  and creates a device identity: it is done only with the user's explicit consent.
- MASQUE is the consumer default since Dec 2024; WireGuard is still offered. No deprecation notice found.
- Endpoint ports 2408 (default), 500, 1701, 4500 are rotated on handshake failure.

## 5. Per-domain DNS without global changes

Windows NRPT (`Add-DnsClientNrptRule -Namespace .discord.com -NameServers 1.1.1.1`) sends only
matching names to the given server and leaves adapter DNS alone. A rule uses DoH only if its server
IP is in the global DoH table. Loopback name servers are undocumented and must be tested (IT-13).

## 6. Existing implementations assessed

| Project | Approach | Notes |
|---|---|---|
| SplitWire-Turkey 1.5.8 (MIT) | WireSock + WARP by name, ByeDPI + ProxiFyre, zapret, GoodbyeDPI, drover DLL, dnscrypt-proxy as system DNS | Many global changes. Its uninstaller resets DNS only on physical adapters and leaves the WARP IPv6 address; drivers may stay |
| SplitCord-Turkey (AGPL-3.0) | Discord web client wrapper + zapret/ByeDPI | Not the desktop client |
| discord-drover | DLL hijack next to Discord.exe forcing a proxy, first-UDP-packet trick | No license file; modifies Discord's folder; broken by updates |
| Flowseal/zapret-discord-youtube (MIT) | WinDivert desync incl. Discord UDP ports | System-wide packet mangling, tuned for Russia |
| ByeDPIManager (GPL-3.0) | ByeDPI + ProxiFyre per app | Closest to this design; TCP-only desync |

## 7. State of this machine before DiscordRoute (2026-12-14)

SplitWire was **not** fully removed:

- SplitWire-Turkey 1.5.8 still registered; WireSock Secure Connect 3.8.2.1 services running and
  tunneling **every process whose name contains "discord"** through WARP (verified: a renamed
  curl gets `warp=on`), plus all traffic to 1.1.1.1.
- dnscrypt-proxy service running, Ethernet DNS = 127.0.0.1 / ::1.
- WARP IPv6 `2606:4700:110:...` and a `::/0` route on the Ethernet adapter: IPv6 times out.
- Discord itself was uninstalled (Squirrel `.dead` marker).

`scripts/remove-splitwire-leftovers.ps1` removes these (dry run by default).

## 8. Licensing summary

DiscordRoute ships none of the third-party binaries. `discordroute fetch` downloads each from its
official release URL and verifies it against the SHA256 pinned in `engines/engines.lock.json`
(GitHub release digest), the publisher's checksum file where one exists, and Authenticode where the
upstream signs. Engines run as separate, unmodified processes.

| Component | License | Use here |
|---|---|---|
| sing-box | GPL-3.0-or-later; name may not be used for derivatives | Separate process |
| ProxiFyre | AGPL-3.0 | Separate process, config file only |
| Windows Packet Filter driver | Free for personal, educational and non-profit use; commercial redistribution licensed | Fetched from official release; never redistributed |
| wgcf | MIT | Optional, WARP registration only |
