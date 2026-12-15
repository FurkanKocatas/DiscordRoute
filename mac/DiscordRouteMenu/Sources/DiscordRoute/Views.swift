import AppKit
import SwiftUI

/// Colours of the Windows window (MainWindow.xaml), so both apps look alike.
enum Theme {
    static let bg = Color(red: 0x17 / 255, green: 0x1A / 255, blue: 0x21 / 255)
    static let card = Color(red: 0x23 / 255, green: 0x27 / 255, blue: 0x33 / 255)
    static let text = Color(red: 0xE8 / 255, green: 0xEA / 255, blue: 0xF0 / 255)
    static let faint = Color(red: 0x8C / 255, green: 0x92 / 255, blue: 0xA3 / 255)
    static let blurple = Color(nsColor: RouteIcon.blurple)
    static let amber = Color(nsColor: RouteIcon.amber)
    static let off = Color(red: 0x3A / 255, green: 0x3F / 255, blue: 0x4C / 255)

    static func power(_ tint: RouteIcon.Tint) -> Color { tint == .on ? blurple : tint == .retry ? amber : off }
}

struct PanelView: View {
    @ObservedObject var model: AppModel
    @ObservedObject var updater: Updater
    @Environment(\.openWindow) private var openWindow
    @State private var showSettings = false

    var body: some View {
        VStack(spacing: 0) {
            header
            if showSettings {
                SettingsView(model: model, updater: updater) {
                    openWindow(id: "report")
                    NSApp.activate(ignoringOtherApps: true)
                }
            } else {
                main
            }
        }
        .frame(width: 340)
        .background(Theme.bg)
        .foregroundStyle(Theme.text)
        .preferredColorScheme(.dark)
    }

    private var header: some View {
        HStack(spacing: 8) {
            Image(nsImage: RouteIcon.tile(22, model.tint))
            Text("DiscordRoute").font(.system(size: 14, weight: .semibold))
            Spacer()
            Button {
                showSettings.toggle()
            } label: {
                Image(systemName: showSettings ? "chevron.left" : "gearshape").font(.system(size: 14))
            }
            .buttonStyle(.plain)
            .foregroundStyle(Theme.faint)
            .help(Loc.t(showSettings ? "Header.Back" : "Header.Settings"))
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 12)
    }

    private var main: some View {
        VStack(spacing: 14) {
            if updater.showsBanner {
                UpdateBanner(updater: updater)
            }
            PowerButton(color: Theme.power(model.tint), working: model.busy || model.phase == .installing) {
                model.powerTapped()
            }
            .padding(.top, 8)
            Text(model.stateText).font(.system(size: 20, weight: .semibold))
            Text(model.detailText)
                .font(.system(size: 12))
                .foregroundStyle(Theme.faint)
                .multilineTextAlignment(.center)
                .fixedSize(horizontal: false, vertical: true)
                .padding(.horizontal, 20)
            if model.showsStats, let sample = model.status?.last {
                StatsRow(sample: sample)
            }
            Divider().overlay(Theme.card)
            HStack {
                Text(Loc.t("Menu.QuitHint")).font(.system(size: 11)).foregroundStyle(Theme.faint)
                Spacer()
                Button(Loc.t("Menu.Quit")) { NSApp.terminate(nil) }
                    .buttonStyle(.plain)
                    .font(.system(size: 12, weight: .medium))
                    .foregroundStyle(Theme.faint)
            }
            .padding(.horizontal, 16)
            .padding(.bottom, 12)
        }
    }
}

/// "DiscordRoute x.y.z is available. [Update]" above the power button, like the Windows banner.
struct UpdateBanner: View {
    @ObservedObject var updater: Updater

    var body: some View {
        HStack(spacing: 10) {
            Text(message)
                .font(.system(size: 12))
                .fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 4)
            switch updater.phase {
            case .downloading, .installing, .checking:
                ProgressView().controlSize(.small)
            case .failed:
                Button(Loc.t("Update.Retry")) { Task { await updater.install() } }.controlSize(.small)
            default:
                Button(Loc.t("Update.Install")) { Task { await updater.install() } }.controlSize(.small)
            }
        }
        .padding(10)
        .background(Theme.card, in: RoundedRectangle(cornerRadius: 10))
        .overlay { RoundedRectangle(cornerRadius: 10).stroke(Theme.blurple.opacity(0.6), lineWidth: 1) }
        .padding(.horizontal, 16)
    }

    private var message: String {
        let v = updater.latest ?? ""
        switch updater.phase {
        case .downloading: return Loc.t("Update.Downloading")
        case .installing: return Loc.t("Update.Installing")
        case .failed(let m): return Loc.t("Update.Failed", m)
        default: return Loc.t("Update.Available", v)
        }
    }
}

struct PowerButton: View {
    let color: Color
    let working: Bool
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            ZStack {
                Circle().fill(color).frame(width: 112, height: 112)
                    .shadow(color: color.opacity(0.45), radius: 14)
                if working {
                    ProgressView().controlSize(.large).tint(.white)
                } else {
                    Image(systemName: "power").font(.system(size: 40, weight: .semibold)).foregroundStyle(.white)
                }
            }
        }
        .buttonStyle(.plain)
        .animation(.easeInOut(duration: 0.2), value: color)
    }
}

struct StatsRow: View {
    let sample: HealthSample

    var body: some View {
        HStack(spacing: 0) {
            stat(sample.pingMs.map { "\(Int($0.rounded())) ms" } ?? Loc.t("Stats.Fail"), Loc.t("Stats.Ping"))
                .help(Loc.t("Stats.PingHint") + (sample.tcpMs.map { "\n" + Loc.t("Stats.ApiCheck", String(Int($0.rounded()))) } ?? ""))
            stat(String(format: "%.0f%%", sample.lossPercent), Loc.t("Stats.Loss"))
            stat(String(format: "%.1f%% / %.0f MB", sample.engineCpu, sample.engineMemMb), Loc.t("Stats.Usage"))
        }
        .padding(.vertical, 10)
        .background(Theme.card, in: RoundedRectangle(cornerRadius: 10))
        .padding(.horizontal, 16)
    }

    private func stat(_ value: String, _ label: String) -> some View {
        VStack(spacing: 3) {
            Text(value).font(.system(size: 13, weight: .semibold)).monospacedDigit()
            Text(label).font(.system(size: 10)).foregroundStyle(Theme.faint)
        }
        .frame(maxWidth: .infinity)
    }
}

struct SettingsView: View {
    @ObservedObject var model: AppModel
    @ObservedObject var updater: Updater
    let openReport: () -> Void

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 10) {
                section("Section.General")
                row(Loc.t("Settings.Language")) {
                    Picker("", selection: $model.language) {
                        Text("English").tag("en")
                        Text("Türkçe").tag("tr")
                    }
                    .labelsHidden().frame(width: 120)
                }
                toggleRow("Settings.AutoUpdate", "Settings.AutoUpdateHint", $updater.autoCheck)
                HStack(alignment: .top) {
                    Text(versionLine).font(.system(size: 11)).foregroundStyle(Theme.faint)
                        .fixedSize(horizontal: false, vertical: true)
                    Spacer()
                    Button(Loc.t("Settings.CheckNow")) { Task { await updater.check(manual: true) } }
                        .controlSize(.small)
                        .disabled(updater.busy)
                }

                section("Section.Startup")
                toggleRow("Settings.OpenAtSignIn", "Settings.OpenAtSignInHint",
                          Binding(get: { model.openAtLogin }, set: { model.setOpenAtLogin($0) }))
                if let s = model.settings {
                    toggleRow("Settings.TurnOnAtStartup", "Settings.TurnOnAtStartupHint",
                              Binding(get: { s.turnOnAtStartup }, set: { v in model.apply { $0.turnOnAtStartup = v } }))

                    section("Section.Connection")
                    row(Loc.t("Settings.Method")) {
                        Picker("", selection: Binding(get: { s.mode }, set: { v in model.apply { $0.mode = v } })) {
                            Text(Loc.t("Mode.Auto")).tag("auto")
                            Text(Loc.t("Mode.Dpi")).tag("dpi")
                            Text(Loc.t("Mode.Wg")).tag("wireguard")
                        }
                        .labelsHidden().frame(width: 140)
                    }
                    hint("Settings.ModeHint")
                    HStack {
                        Text(Loc.t(s.wireGuardConfPath == nil ? "Settings.NoWg" : "Settings.WgLoaded"))
                            .font(.system(size: 11)).foregroundStyle(Theme.faint)
                        Spacer()
                        Button(Loc.t("Settings.ChooseConf")) { model.chooseWireGuard() }.controlSize(.small)
                    }
                    toggleRow("Settings.RouteVoice", "Settings.RouteVoiceHint",
                              Binding(get: { s.routeVoiceUdp }, set: { v in model.apply { $0.routeVoiceUdp = v } }))
                }
                if let error = model.settingsError {
                    Text(error).font(.system(size: 11)).foregroundStyle(Theme.amber)
                }

                section("Section.Diagnostics")
                HStack(alignment: .top) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text(Loc.t("Diag.RunTitle")).font(.system(size: 13))
                        Text(Loc.t("Diag.RunHint")).font(.system(size: 11)).foregroundStyle(Theme.faint)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                    Spacer()
                    Button(Loc.t("Diag.Run")) {
                        openReport()
                        Task { await model.runReport() }
                    }
                    .controlSize(.small)
                    .disabled(model.phase != .running || model.reportRunning)
                }

                Text(model.serviceText).font(.system(size: 11)).foregroundStyle(Theme.faint).padding(.top, 6)
                HStack(spacing: 16) {
                    Button(Loc.t("Settings.OpenLogs")) { model.openLogs() }
                    Button(Loc.t("Settings.Uninstall")) { model.uninstall() }
                        .disabled(model.phase == .notInstalled || model.phase == .installing)
                }
                .buttonStyle(.link)
                .font(.system(size: 12))
            }
            .padding(.horizontal, 16)
            .padding(.bottom, 14)
        }
        .frame(height: 500)
    }

    /// "Version 0.3.0  ·  up to date" and the like.
    private var versionLine: String {
        let base = Loc.t("Settings.Version", updater.current)
        switch updater.phase {
        case .checking: return base + "  ·  " + Loc.t("Update.Checking")
        case .upToDate: return base + "  ·  " + Loc.t("Update.UpToDate")
        case .available, .downloading, .installing: return base + "  ·  " + Loc.t("Update.AvailableShort", updater.latest ?? "")
        case .failed(let m) where updater.latest == nil: return base + "\n" + Loc.t("Update.CheckFailed", m)
        default: return base
        }
    }

    private func section(_ key: String) -> some View {
        Text(Loc.t(key)).font(.system(size: 10, weight: .semibold)).foregroundStyle(Theme.faint).padding(.top, 8)
    }

    private func hint(_ key: String) -> some View {
        Text(Loc.t(key)).font(.system(size: 11)).foregroundStyle(Theme.faint).fixedSize(horizontal: false, vertical: true)
    }

    private func row<C: View>(_ title: String, @ViewBuilder control: () -> C) -> some View {
        HStack {
            Text(title).font(.system(size: 13))
            Spacer()
            control()
        }
    }

    private func toggleRow(_ title: String, _ hintKey: String, _ binding: Binding<Bool>) -> some View {
        HStack(alignment: .top) {
            VStack(alignment: .leading, spacing: 2) {
                Text(Loc.t(title)).font(.system(size: 13))
                Text(Loc.t(hintKey)).font(.system(size: 11)).foregroundStyle(Theme.faint).fixedSize(horizontal: false, vertical: true)
            }
            Spacer()
            Toggle("", isOn: binding).toggleStyle(.switch).labelsHidden().controlSize(.small)
        }
    }
}

struct ReportView: View {
    @ObservedObject var model: AppModel
    @State private var copied = false

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            if model.reportRunning {
                HStack { ProgressView().controlSize(.small); Text(Loc.t("Diag.Running")) }
            }
            ScrollView {
                Text(model.report)
                    .font(.system(size: 11, design: .monospaced))
                    .textSelection(.enabled)
                    .frame(maxWidth: .infinity, alignment: .leading)
            }
            .padding(8)
            .background(Theme.card, in: RoundedRectangle(cornerRadius: 8))
            HStack {
                Spacer()
                Button(Loc.t("Diag.Run")) { Task { await model.runReport() } }.disabled(model.reportRunning)
                Button(Loc.t(copied ? "Diag.Copied" : "Diag.Copy")) {
                    NSPasteboard.general.clearContents()
                    NSPasteboard.general.setString(model.report, forType: .string)
                    copied = true
                }
                .disabled(model.report.isEmpty)
            }
        }
        .padding(14)
        .frame(minWidth: 560, minHeight: 460)
        .background(Theme.bg)
        .foregroundStyle(Theme.text)
        .preferredColorScheme(.dark)
        .onChange(of: model.reportRunning) { _ in copied = false }
    }
}
