# DiscordRoute

Routes only Discord around ISP blocking on Windows and macOS, leaving every other application and
game on the original connection. Built for Turkish ISPs (tested on Türksat Kablonet).

**[Download the latest release](https://github.com/FurkanKocatas/DiscordRoute/releases/latest)**:
`DiscordRoute.exe` (Windows 10/11, x64), `DiscordRoute-macOS-arm64.zip` (Apple Silicon) or
`DiscordRoute-macOS-x64.zip` (Intel Mac), macOS 13 or later.

## Türkçe

DiscordRoute, Discord masaüstü uygulamasını engelin etrafından yönlendirir; diğer uygulamalar ve
oyunlar normal bağlantınızı kullanmaya devam eder. Sistem proxy'si, route veya ağ bağdaştırıcısı DNS
ayarı değiştirilmez.

1. [Son sürümden](https://github.com/FurkanKocatas/DiscordRoute/releases/latest) `DiscordRoute.exe`
   dosyasını indirip çalıştırın. "Windows protected your PC" uyarısında **More info → Run anyway**.
2. Ortadaki büyük düğmeye tıklayın; tek seferlik kurulum yönetici izni ister (UAC).
3. Düğme maviye dönünce Discord'u açın. Ayarlar (dişli simgesi) içinden dili Türkçe yapabilirsiniz.

macOS: zip dosyasını açıp `DiscordRoute.app` uygulamasını Applications klasörüne taşıyın. İlk açılışta
macOS uygulamayı engeller (henüz Apple onaylı değil): **System Settings → Privacy & Security → Open
Anyway**. Sonra menü çubuğundaki rota simgesine ve büyük düğmeye tıklayın; tek seferlik kurulum
yönetici parolanızı ister.

Çalışmazsa: **Ayarlar → TANILAMA → Ağ testi → Başlat**, sonra **Raporu kopyala** ile raporu gönderin.

## How it works (short)

ProxiFyre (Windows Packet Filter driver) captures packets from processes under Discord's install
folders and hands them to sing-box on a loopback SOCKS5 port. sing-box either sends them directly
with the TLS ClientHello split into TLS records (**DPI mode**), or through WireGuard (**tunnel mode**:
Cloudflare WARP or your own `.conf`). If the ISP's resolver poisons Discord's names, a Discord-only
DNS rule (Windows NRPT) sends just those names to sing-box's DNS-over-HTTPS resolver. No system proxy,
routes or adapter DNS are changed. When the PC moves to another network (another Wi-Fi, a phone
hotspot, another ISP), the check runs again and the bypass is chosen for the new network.

On Windows the method is chosen per Discord server: at each start a short trial picks, for each of
the names Discord needs, the lightest method that gets through (record split, record + TCP split,
DiscordRoute's own desync relay, a forged hello, or the WireGuard profile), because a network can
block one name harder than another. The desync relay is DiscordRoute's own code: it cuts the
ClientHello at other points, sends one piece out of order or adds a byte the server drops, with
ordinary sockets and no extra driver. A voice check sends Discord's voice discovery packet to its
region servers and moves voice to the WireGuard profile where UDP gets no answer.

macOS has no per-process capture without a paid Network Extension, so there DiscordRoute routes **by
destination**: sing-box's TUN carries only Discord's address ranges, every other route stays as it is,
and the Discord-only DNS fix uses `/etc/resolver` files. A root daemon (launchd) owns it; the menu bar
app is the UI. Details: [docs/MACOS.md](docs/MACOS.md).

- Architecture: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md), macOS: [docs/MACOS.md](docs/MACOS.md)
- Research, measurements, engine evaluation, licenses: [docs/RESEARCH.md](docs/RESEARCH.md)
- Test plan and results: [docs/INTEGRATION-TESTS.md](docs/INTEGRATION-TESTS.md)

## Use (Windows)

1. Run `DiscordRoute.exe`. After installation it is in the Start Menu.
2. Click the big power button. The first time, Windows asks for administrator rights once: the
   installer copies the app to `C:\Program Files\DiscordRoute`, downloads and verifies the engines,
   adds one firewall rule for ProxiFyre and registers the `DiscordRoute` service.
3. The tray icon shows the state: blurple on, grey off, amber retrying. Windows 11 puts new icons
   in the hidden-icons flyout; to pin it, use **Settings → Personalization → Taskbar → Other system tray icons**.
4. Settings (gear icon): language (English / Türkçe), check for updates, open at sign-in, turn on
   when Windows starts, close to tray, method (Automatic / DPI bypass / WireGuard profile), route voice
   through the engine, network check.
5. Updates: the installed app looks for a new release every 6 hours and shows a banner (and a tray
   notification) when there is one. **Update** downloads it, checks it against the release's
   `SHA256SUMS.txt` and installs it after one UAC prompt. Settings has **Check now** and an off switch.
6. Uninstall from Settings. The packet filter driver stays unless you run
   `"C:\Program Files\DiscordRoute\DiscordRoute.exe" uninstall --remove-driver` elevated.

## Use (macOS)

1. Move `DiscordRoute.app` to Applications and open it. The first time, macOS blocks the unsigned
   app: **System Settings → Privacy & Security → Open Anyway**.
2. Click the route icon in the menu bar, then the big button. One password dialog installs the
   background daemon and downloads and verifies sing-box. The icon is blurple when on, monochrome
   when off, amber while retrying. There is no Dock icon.
3. Settings (gear icon): language, check for updates, open at login, turn on when the Mac starts,
   method, WireGuard profile, route voice, network check, open logs, uninstall.
4. Updates: every 6 hours the app looks for a new release and shows a banner in its panel. **Update**
   downloads the zip for this Mac, checks it against `SHA256SUMS.txt`, replaces the app and reopens
   it; then one password updates the background daemon. This needs the app in a folder you can
   write (Applications); otherwise the release page opens.

## Build

Requires the .NET 10 SDK.

```powershell
dotnet build DiscordRoute.slnx
dotnet test DiscordRoute.slnx
dotnet publish src/DiscordRoute.App -c Release -o artifacts/app      # single self-contained DiscordRoute.exe
```

`DiscordRoute.Core` and the tests are cross-platform: `dotnet test tests/DiscordRoute.Tests` also runs on
macOS (Windows-only tests are skipped there). The Windows projects build on macOS but run only on
Windows. [.github/workflows/ci.yml](.github/workflows/ci.yml) builds and tests both on every push.

Releases are built by GitHub Actions ([.github/workflows/release.yml](.github/workflows/release.yml))
when a `v*` tag is pushed. The release is created as a draft and published only after the macOS
job has attached its zips, so the update notifiers never see a release without its Mac files; if
that job fails, re-run it and the draft is published then. Developer tools (CLI, probe, test scripts) are described in
[docs/INTEGRATION-TESTS.md](docs/INTEGRATION-TESTS.md).

macOS app (needs the .NET 10 SDK and Swift; the Xcode Command Line Tools are enough):

```bash
scripts/build-mac.sh              # artifacts/mac/<arch>/DiscordRoute.app and a zip; or: scripts/build-mac.sh x64
```

## Third-party components

Not bundled. The installer downloads them from their official releases and checks each against the
SHA256 (and, where signed, the Authenticode signer) pinned in `engines/engines.lock.json`.

| Component | Version | License |
|---|---|---|
| sing-box | 1.14.9 | GPL-3.0-or-later |
| ProxiFyre (Windows) | 2.10.0 | AGPL-3.0 |
| Windows Packet Filter driver (Windows) | 3.6.2.1 | Free for personal, educational, non-profit use |

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by
[SignPath Foundation](https://signpath.org) (once the project is approved; until then releases are unsigned).

- Committers and reviewers: [Furkan Kocataş](https://github.com/FurkanKocatas)
- Approvers: [Furkan Kocataş](https://github.com/FurkanKocatas)
- Every release is built from this repository by GitHub Actions; no locally built binary is signed.

## Privacy

DiscordRoute does not collect or send any data about you. The only network requests it makes itself:
downloading the engines from their official GitHub releases during installation; DNS-over-HTTPS
lookups of Discord's names at Cloudflare (1.1.1.1); periodic health checks to `discord.com` and a
UDP DNS query to 1.1.1.1 through the engine; on Windows, when routing starts, one HTTPS request to
each of Discord's five main names per method tried, and the voice check (Discord's region list from
`latency.discord.media`, then a voice discovery packet to two of its servers; the answer contains your
public address, which is not read or kept); and, only when you run the network check, a request to
`cloudflare.com/cdn-cgi/trace` (its report shows the Cloudflare location code, not your IP address).
On Windows and macOS, unless you turn it off in Settings, the app also asks `github.com` every 6 hours which
release is the latest (a plain page request, no identifiers) and downloads it only when you click
**Update**. On macOS, with "route voice" on, it also reads Discord's voice region list from
`latency.discord.media`.

## License

[MIT](LICENSE)
