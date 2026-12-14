// swift-tools-version:5.9
// DiscordRoute menu bar app for macOS (SwiftUI MenuBarExtra). Built by scripts/build-mac.sh, which
// assembles the .app bundle around this executable and the .NET daemon (discordrouted).
import PackageDescription

let package = Package(
    name: "DiscordRouteMenu",
    platforms: [.macOS(.v13)],
    targets: [
        .executableTarget(
            name: "DiscordRoute",
            path: "Sources/DiscordRoute"
        ),
    ]
)
