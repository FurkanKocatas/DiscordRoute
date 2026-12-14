import AppKit
import ServiceManagement
import SwiftUI
import UniformTypeIdentifiers

/// State of the menu bar app: polls the daemon every 2 s and turns its status into the icon, the power
/// button and the texts. Quitting the app does not stop routing: the daemon owns it, as on Windows.
@MainActor
final class AppModel: ObservableObject {
    enum Phase: Equatable { case notInstalled, installing, failed(String), unavailable, running, needsUpdate }

    @Published var phase: Phase = .notInstalled
    @Published var status: RouteStatus?
    @Published var settings: RouteSettings?
    @Published var busy = false
    @Published var openAtLogin = false
    @Published var settingsError: String?
    @Published var report = ""
    @Published var reportRunning = false
    @Published var language: String {
        didSet { Loc.lang = language; UserDefaults.standard.set(language, forKey: "language") }
    }

    let appVersion = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "dev"
    private var daemonVersion: String?
    private var timer: Timer?

    init() {
        let lang = UserDefaults.standard.string(forKey: "language") ?? Loc.defaultLanguage()
        language = lang
        Loc.lang = lang
        openAtLogin = SMAppService.mainApp.status == .enabled
        timer = Timer.scheduledTimer(withTimeInterval: 2, repeats: true) { [weak self] _ in
            Task { @MainActor in await self?.refresh() }
        }
        Task { await refresh() }
    }

    func refresh() async {
        if phase == .installing { return }
        guard DaemonClient.isInstalled else {
            if case .failed = phase {} else { phase = .notInstalled }
            status = nil; settings = nil; daemonVersion = nil
            return
        }
        guard let s = await DaemonClient.request("status")?.status else { phase = .unavailable; return }
        status = s
        if daemonVersion == nil { daemonVersion = await DaemonClient.request("version")?.error }
        phase = daemonVersion != nil && appVersion != "dev" && daemonVersion != appVersion ? .needsUpdate : .running
        if settings == nil { settings = await DaemonClient.request("getSettings")?.settings }
    }

    // MARK: actions

    func powerTapped() {
        guard !busy else { return }
        Task {
            switch phase {
            case .notInstalled, .failed, .needsUpdate:
                await install()
            case .running:
                busy = true
                _ = await DaemonClient.request(status?.state == .off ? "enable" : "disable", timeout: 30)
                settings = await DaemonClient.request("getSettings")?.settings
                await refresh()
                busy = false
            case .installing, .unavailable:
                break
            }
        }
    }

    /// First click: install the daemon (one password dialog), then turn routing on, as on Windows.
    func install() async {
        phase = .installing
        let result = await AdminActions.install(prompt: Loc.t("Admin.Install"))
        guard result.ok else { phase = .failed(result.message); return }
        daemonVersion = nil
        settings = nil
        phase = .running
        _ = await DaemonClient.request("enable", timeout: 30)
        await refresh()
    }

    func apply(_ change: (inout RouteSettings) -> Void) {
        guard var s = settings else { return }
        change(&s)
        settings = s
        settingsError = nil
        Task {
            let r = await DaemonClient.request("setSettings", settings: s, timeout: 60)
            if let r, r.ok, let saved = r.settings { settings = saved } else {
                settingsError = r?.error ?? Loc.t("Detail.NotAnswering")
                settings = await DaemonClient.request("getSettings")?.settings
            }
        }
    }

    func setOpenAtLogin(_ on: Bool) {
        do {
            if on { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
        } catch {
            settingsError = error.localizedDescription
        }
        openAtLogin = SMAppService.mainApp.status == .enabled
    }

    /// The daemon cannot read the user's folders: hand it a private copy in /private/tmp, which it imports and deletes.
    func chooseWireGuard() {
        NSApp.activate(ignoringOtherApps: true)
        let panel = NSOpenPanel()
        panel.title = Loc.t("Settings.ChooseWgTitle")
        panel.allowedContentTypes = [UTType(filenameExtension: "conf") ?? .plainText]
        panel.allowsMultipleSelection = false
        guard panel.runModal() == .OK, let url = panel.url, let text = try? String(contentsOf: url, encoding: .utf8) else { return }
        let path = "/private/tmp/discordroute-wg-\(UUID().uuidString).conf"
        guard FileManager.default.createFile(atPath: path, contents: Data(text.utf8), attributes: [.posixPermissions: 0o600]) else { return }
        apply { $0.wireGuardConfPath = path }
    }

    func runReport() async {
        reportRunning = true
        report = ""
        let r = await DaemonClient.request("report", timeout: 120)
        report = r?.error ?? Loc.t("Diag.Failed")
        reportRunning = false
    }

    func uninstall() {
        NSApp.activate(ignoringOtherApps: true)
        let ask = NSAlert()
        ask.messageText = Loc.t("Uninstall.Title")
        ask.informativeText = Loc.t("Uninstall.Body")
        ask.addButton(withTitle: Loc.t("Settings.Uninstall"))
        ask.addButton(withTitle: Loc.t("Common.Cancel"))
        guard ask.runModal() == .alertFirstButtonReturn else { return }
        let result = AdminActions.uninstall(prompt: Loc.t("Admin.Uninstall"))
        let done = NSAlert()
        if result.ok {
            try? SMAppService.mainApp.unregister()
            done.messageText = Loc.t("Uninstall.Done")
            done.runModal()
            NSApp.terminate(nil)
        } else {
            done.messageText = Loc.t("Uninstall.Failed", result.message)
            done.runModal()
        }
    }

    func openLogs() { NSWorkspace.shared.open(URL(fileURLWithPath: DaemonClient.logsFolder)) }

    // MARK: presentation

    var tint: RouteIcon.Tint {
        switch phase {
        case .notInstalled: return .off
        case .installing, .failed, .unavailable, .needsUpdate: return .retry
        case .running:
            switch status?.state {
            case .on: return .on
            case .off, .none: return .off
            default: return .retry
            }
        }
    }

    var stateText: String {
        switch phase {
        case .notInstalled: return Loc.t("State.Off")
        case .installing: return Loc.t("State.SettingUp")
        case .failed: return Loc.t("State.SetupFailed")
        case .unavailable: return Loc.t("State.Unavailable")
        case .needsUpdate: return Loc.t("State.Update")
        case .running:
            switch status?.state {
            case .on: return Loc.t("State.On")
            case .starting: return Loc.t("State.Starting")
            case .error: return Loc.t("State.Retrying")
            case .waitingForDiscord: return Loc.t("State.Waiting")
            case .off, .none: return Loc.t("State.Off")
            }
        }
    }

    var detailText: String {
        switch phase {
        case .notInstalled: return Loc.t("Detail.ClickToSetup")
        case .installing: return Loc.t("Detail.Installing")
        case .failed(let m): return Loc.t("Detail.SetupFailed", m)
        case .unavailable: return Loc.t("Detail.NotAnswering")
        case .needsUpdate: return Loc.t("Detail.ClickToUpdate")
        case .running:
            guard let s = status else { return "" }
            if s.state == .off { return Loc.t("Detail.ClickToRoute") }
            let d = Loc.detail(s.detail)
            return s.state == .on && s.discordProcesses == 0 ? d + "\n" + Loc.t("Detail.StartDiscord") : d
        }
    }

    var serviceText: String {
        switch phase {
        case .notInstalled, .installing, .failed: return Loc.t("Settings.ServiceInfo", Loc.t("Svc.NotInstalled"))
        case .unavailable: return Loc.t("Settings.ServiceInfo", Loc.t("Svc.Stopped"))
        case .running, .needsUpdate: return Loc.t("Settings.ServiceInfo", Loc.t("Svc.Running")) + "  (\(daemonVersion ?? "?"))"
        }
    }

    var showsStats: Bool { phase == .running && status?.state == .on }
}
