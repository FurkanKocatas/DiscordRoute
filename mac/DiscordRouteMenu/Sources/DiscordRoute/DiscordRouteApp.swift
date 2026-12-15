import AppKit
import SwiftUI

/// DiscordRoute for macOS: a menu bar icon (no Dock icon, LSUIElement) with a panel like the Windows
/// window. The routing itself runs in the root daemon (discordrouted, launchd), not in this app.
@main
struct DiscordRouteApp: App {
    @StateObject private var model = AppModel()
    @StateObject private var updater = Updater(
        current: Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "dev")

    init() {
        // Build helper: scripts/build-mac.sh renders the app icon with the same drawing code.
        let args = CommandLine.arguments
        if args.count > 2, args[1] == "--write-icons" {
            RouteIcon.writeIconset(to: args[2])
            exit(0)
        }
    }

    var body: some Scene {
        MenuBarExtra {
            PanelView(model: model, updater: updater)
        } label: {
            Image(nsImage: RouteIcon.menuBar(model.tint))
                .renderingMode(model.tint == .off ? .template : .original)
        }
        .menuBarExtraStyle(.window)

        Window(Loc.t("Diag.Title"), id: "report") {
            ReportView(model: model)
        }
        .windowResizability(.contentMinSize)
    }
}
