# Code signing (blue UAC bar)

Windows shows the blue UAC banner with a publisher name only for executables signed with a
certificate from a CA it trusts. Unsigned builds get the yellow banner and a SmartScreen
"More info → Run anyway" step. A self-signed certificate does not help on other people's PCs.

DiscordRoute applies to **SignPath Foundation**, which signs open-source projects for free. The
publisher shown in UAC is then "SignPath Foundation".

## 1. Apply (project owner)

Apply on [signpath.org](https://signpath.org) with:

| Field | Value |
|---|---|
| Project | DiscordRoute |
| Repository | https://github.com/FurkanKocatas/DiscordRoute |
| License | MIT (OSI approved) |
| Build system | GitHub Actions, `.github/workflows/release.yml`, builds on `v*` tags |
| Artifact | `DiscordRoute.exe` (self-contained .NET 10 WPF app, single file) |
| Description | Routes only the Discord desktop app around ISP blocking (Turkey); other apps keep their normal connection |
| Code signing policy | README section "Code signing policy" |
| Privacy | README section "Privacy" |

Points the reviewers may ask about:

- Third-party engines (sing-box GPL-3.0, ProxiFyre AGPL-3.0, Windows Packet Filter driver) are
  **not** in the signed file: the installer downloads them from their official releases and checks
  pinned SHA256 values (and Authenticode for the driver).
- The app needs administrator rights once, to install its service, the packet filter driver and one
  firewall rule; everything is removed by Uninstall.

Approval is not guaranteed and can take days.

## 2. After approval

1. In SignPath, create (or confirm) the project with slug `DiscordRoute`, link GitHub as the
   trusted build system for this repository, and use a signing policy with slug `release-signing`.
2. In GitHub, **Settings → Secrets and variables → Actions**:
   - Variables: `SIGNPATH_ORGANIZATION_ID` = your SignPath organization ID
   - Secrets: `SIGNPATH_API_TOKEN` = a SignPath API token for a CI user
3. Push a new tag (`git tag -a v0.1.2 -m "..."`, `git push origin v0.1.2`). The workflow's
   "Sign (SignPath Foundation)" step runs only when the variable is set; the release then carries
   the signed `DiscordRoute.exe`.

## Paid alternative

A Certum "Open Source Code Signing" certificate (yearly fee, identity check) shows your own name as
publisher. Signing would then happen with your certificate instead of the SignPath step.
