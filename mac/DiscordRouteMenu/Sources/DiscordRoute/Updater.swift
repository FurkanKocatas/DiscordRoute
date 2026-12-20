import AppKit
import CryptoKit
import Foundation
import os

/// Update steps in the unified log (Console, or: log show --predicate 'subsystem == "io.github.furkankocatas.discordroute"').
private let updateLog = Logger(subsystem: "io.github.furkankocatas.discordroute", category: "update")

/// Update notifier, like the Windows app's (src/DiscordRoute.App/UpdateService.cs).
///
/// Check: every 6 hours (switch in Settings, on by default; "Check now" any time) the app asks GitHub
/// which release is the latest. /releases/latest redirects to /releases/tag/vX.Y.Z, so no REST API is
/// used (its 60 requests an hour are per IP address, often shared by a whole office or carrier NAT).
///
/// Update (one click): downloads this Mac's zip and the release's SHA256SUMS.txt, accepts the zip only
/// if its SHA256 matches, unpacks it with ditto on the app's own volume, and accepts the new bundle
/// only if its identifier is this app's, its version is the release's and its code signature is valid.
/// Then the app replaces itself in place and relaunches. The new app finds the daemon older than itself
/// and offers the usual one-password daemon update. A copy that cannot replace itself (run from the
/// read-only copy Gatekeeper makes for apps that were not moved, or from a folder it cannot write)
/// opens the release page instead. Nothing runs as root here.
@MainActor
final class Updater: ObservableObject {
    enum Phase: Equatable {
        case idle, checking, upToDate, available, downloading, installing
        case failed(String)
    }

    @Published private(set) var phase: Phase = .idle
    /// Newer version found ("0.4.0"), nil when none.
    @Published private(set) var latest: String?
    @Published var autoCheck: Bool {
        didSet { UserDefaults.standard.set(autoCheck, forKey: Keys.auto) }
    }

    let current: String
    private var timer: Timer?

    private enum Keys {
        static let auto = "checkForUpdates"
        static let last = "lastUpdateCheck"
        static let seen = "latestSeen"
    }

    init(current: String) {
        self.current = current
        autoCheck = UserDefaults.standard.object(forKey: Keys.auto) as? Bool ?? true
        if let seen = UserDefaults.standard.string(forKey: Keys.seen), ReleaseFeed.isNewer(seen, than: current) {
            latest = seen
            phase = .available
        }
        startAutomatic()
    }

    var busy: Bool { phase == .checking || phase == .downloading || phase == .installing }

    /// The banner in the panel: an update was found (or is being installed, or its install failed).
    var showsBanner: Bool {
        guard latest != nil else { return false }
        switch phase {
        case .available, .downloading, .installing, .failed, .checking: return true
        case .idle, .upToDate: return false
        }
    }

    /// Checks every 6 hours, the first one 20 s after launch. Development builds (version "dev") never check by themselves.
    private func startAutomatic() {
        guard ReleaseFeed.parse(current) != nil else { return }
        timer = Timer.scheduledTimer(withTimeInterval: 3600, repeats: true) { [weak self] _ in
            Task { @MainActor in await self?.automaticCheck() }
        }
        Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: 20_000_000_000)
            await self?.automaticCheck()
        }
    }

    /// How often the app asks GitHub. The timer wakes every hour, so the bar sits half an hour lower:
    /// the sixth wake after a check passes it, not the seventh.
    static let automaticInterval: TimeInterval = 6 * 3600

    private func automaticCheck() async {
        guard autoCheck else { return }
        if let last = UserDefaults.standard.object(forKey: Keys.last) as? Date,
           Date().timeIntervalSince(last) < Self.automaticInterval - 1800 { return }
        await check(manual: false)
    }

    func check(manual: Bool) async {
        guard !busy else { return }
        let before = phase
        phase = .checking
        do {
            let version = try await ReleaseFeed.latestVersion()
            let running = current
            updateLog.info("check (\(manual ? "manual" : "automatic", privacy: .public)): latest \(version, privacy: .public), running \(running, privacy: .public)")
            UserDefaults.standard.set(Date(), forKey: Keys.last)
            UserDefaults.standard.set(version, forKey: Keys.seen)
            if ReleaseFeed.isNewer(version, than: current) {
                latest = version
                phase = .available
            } else {
                latest = nil
                phase = .upToDate
            }
        } catch {
            updateLog.error("check failed: \(ReleaseFeed.describe(error), privacy: .public)")
            // An update found earlier stays offered (its banner must not turn into "update failed");
            // otherwise a manual check says why it failed and an automatic one fails quietly.
            if latest != nil { phase = .available }
            else if manual { phase = .failed(ReleaseFeed.describe(error)) }
            else { phase = before == .checking ? .idle : before }
        }
    }

    /// Downloads, verifies and installs the new version, then relaunches (see the type's summary).
    func install() async {
        guard var version = latest, !busy else { return }
        let target = Bundle.main.bundleURL
        guard ReleaseFeed.canReplace(target) else {
            updateLog.notice("cannot replace \(target.path, privacy: .public): opening the release page")
            NSWorkspace.shared.open(ReleaseFeed.page(version))
            phase = .failed(Loc.t("Update.CannotReplace"))
            return
        }
        phase = .downloading
        // The release the last check saw may have been followed by another one since: ask once more and
        // take the newest (if GitHub does not answer, the release already known is still a valid update).
        if let newest = try? await ReleaseFeed.latestVersion(), ReleaseFeed.isNewer(newest, than: version) {
            updateLog.info("newer release since the last check: \(newest, privacy: .public)")
            version = newest
            latest = newest
            UserDefaults.standard.set(newest, forKey: Keys.seen)
            UserDefaults.standard.set(Date(), forKey: Keys.last)
        }
        var stage: URL?
        do {
            let tag = "v" + version
            let sums = try await ReleaseFeed.sums(tag: tag)
            guard let expected = sums[ReleaseFeed.asset] else {
                throw UpdateError("\(ReleaseFeed.asset) is not listed in SHA256SUMS.txt")
            }
            // A folder on the app's own volume, so the swap below is a rename.
            let dir = try FileManager.default.url(for: .itemReplacementDirectory, in: .userDomainMask,
                                                  appropriateFor: target, create: true)
            stage = dir
            let zip = dir.appendingPathComponent(ReleaseFeed.asset)
            try await ReleaseFeed.download(tag: tag, asset: ReleaseFeed.asset, to: zip)
            guard try ReleaseFeed.sha256(of: zip) == expected else {
                throw UpdateError("the download does not match SHA256SUMS.txt")
            }
            updateLog.info("downloaded \(ReleaseFeed.asset, privacy: .public) of \(tag, privacy: .public), SHA256 matches")

            phase = .installing
            let unpacked = dir.appendingPathComponent("unpacked")
            try await ReleaseFeed.run("/usr/bin/ditto", ["-x", "-k", zip.path, unpacked.path])
            let app = unpacked.appendingPathComponent("DiscordRoute.app")
            try ReleaseFeed.checkBundle(app, version: version)
            try await ReleaseFeed.run("/usr/bin/codesign", ["--verify", "--deep", "--strict", app.path])
            _ = try FileManager.default.replaceItemAt(target, withItemAt: app)
            try? FileManager.default.removeItem(at: dir)
            stage = nil
            updateLog.notice("replaced \(target.path, privacy: .public) with \(version, privacy: .public); reopening")
            try relaunch(target)
        } catch {
            if let stage { try? FileManager.default.removeItem(at: stage) }
            updateLog.error("update failed: \(ReleaseFeed.describe(error), privacy: .public)")
            phase = .failed(ReleaseFeed.describe(error))
        }
    }

    /// Opens the new copy once this process has exited (open would otherwise just bring this one forward).
    /// If the helper cannot start, this copy keeps running (the new bundle is already in place and opens
    /// next time) instead of quitting with nothing to reopen it.
    private func relaunch(_ app: URL) throws {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/bin/sh")
        p.arguments = ["-c", "while /bin/kill -0 \"$1\" 2>/dev/null; do /bin/sleep 0.2; done; /usr/bin/open \"$0\"",
                       app.path, String(getpid())]
        do { try p.run() } catch { throw UpdateError("installed, but could not reopen the app: quit and open it again") }
        NSApp.terminate(nil)
    }
}

struct UpdateError: LocalizedError {
    let message: String
    init(_ message: String) { self.message = message }
    var errorDescription: String? { message }
}

/// GitHub releases of DiscordRoute: the latest version, its checksum file and this Mac's zip.
enum ReleaseFeed {
    static let releases = "https://github.com/FurkanKocatas/DiscordRoute/releases"
    #if arch(arm64)
    static let asset = "DiscordRoute-macOS-arm64.zip"
    #else
    static let asset = "DiscordRoute-macOS-x64.zip"
    #endif
    static let userAgent = "DiscordRoute-macOS/"
        + ((Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String) ?? "dev")
        + " (update check)"

    static func page(_ version: String) -> URL { URL(string: "\(releases)/tag/v\(version)")! }

    /// "0.4.0" from where /releases/latest leads: /releases/tag/v0.4.0 (GitHub never points "latest" at a
    /// draft or pre-release). A HEAD request: the redirect is followed but no page is downloaded.
    static func latestVersion() async throws -> String {
        var request = URLRequest(url: URL(string: releases + "/latest")!,
                                 cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 30)
        request.httpMethod = "HEAD"
        request.setValue(userAgent, forHTTPHeaderField: "User-Agent")
        let (_, response) = try await URLSession.shared.data(for: request)
        guard let path = response.url?.path,
              let range = path.range(of: #"/releases/tag/v[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}$"#, options: .regularExpression)
        else { throw UpdateError("no published release found") }
        return String(path[range].dropFirst("/releases/tag/v".count))
    }

    static func sums(tag: String) async throws -> [String: String] {
        var request = URLRequest(url: URL(string: "\(releases)/download/\(tag)/SHA256SUMS.txt")!, timeoutInterval: 60)
        request.setValue(userAgent, forHTTPHeaderField: "User-Agent")
        let (data, response) = try await URLSession.shared.data(for: request)
        guard (response as? HTTPURLResponse)?.statusCode == 200, data.count < 65_536,
              let text = String(data: data, encoding: .utf8)
        else { throw UpdateError("SHA256SUMS.txt not found") }
        return parseSums(text)
    }

    /// "hash  name" or "hash *name" lines (LF or CRLF) to name: lowercase hash.
    static func parseSums(_ text: String) -> [String: String] {
        var sums: [String: String] = [:]
        for line in text.split(whereSeparator: \.isNewline) {
            let parts = line.split(separator: " ", omittingEmptySubsequences: true)
            guard parts.count == 2, parts[0].count == 64, parts[0].allSatisfy(\.isHexDigit) else { continue }
            var name = String(parts[1])
            if name.hasPrefix("*") { name.removeFirst() }
            sums[name] = parts[0].lowercased()
        }
        return sums
    }

    static func download(tag: String, asset: String, to dest: URL) async throws {
        var request = URLRequest(url: URL(string: "\(releases)/download/\(tag)/\(asset)")!, timeoutInterval: 120)
        request.setValue(userAgent, forHTTPHeaderField: "User-Agent")
        let (tmp, response) = try await URLSession.shared.download(for: request)
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        guard status == 200 else {
            try? FileManager.default.removeItem(at: tmp)
            throw UpdateError("download failed (HTTP \(status))")
        }
        try? FileManager.default.removeItem(at: dest)
        try FileManager.default.moveItem(at: tmp, to: dest)
    }

    static func sha256(of file: URL) throws -> String {
        let data = try Data(contentsOf: file, options: .mappedIfSafe)
        return SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
    }

    /// The unpacked app must be DiscordRoute (same bundle identifier) at exactly the release's version.
    static func checkBundle(_ app: URL, version: String) throws {
        let plist = app.appendingPathComponent("Contents/Info.plist")
        guard let info = NSDictionary(contentsOf: plist) as? [String: Any],
              let id = info["CFBundleIdentifier"] as? String, id == Bundle.main.bundleIdentifier,
              let v = info["CFBundleShortVersionString"] as? String, v == version
        else { throw UpdateError("the downloaded app is not DiscordRoute \(version)") }
    }

    /// Runs a system tool and throws with its error output when it fails.
    static func run(_ tool: String, _ args: [String]) async throws {
        try await Task.detached {
            let p = Process()
            p.executableURL = URL(fileURLWithPath: tool)
            p.arguments = args
            p.standardOutput = FileHandle.nullDevice
            let err = Pipe()
            p.standardError = err
            try p.run()
            let output = err.fileHandleForReading.readDataToEndOfFile()
            p.waitUntilExit()
            guard p.terminationStatus == 0 else {
                let text = String(data: output, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
                throw UpdateError("\((tool as NSString).lastPathComponent) failed: \(text)")
            }
        }.value
    }

    /// The app can swap itself only where it may write, and not from Gatekeeper's read-only translocated copy.
    static func canReplace(_ app: URL) -> Bool {
        let path = app.path
        guard path.hasSuffix(".app"), !path.contains("/AppTranslocation/") else { return false }
        let fm = FileManager.default
        return fm.isWritableFile(atPath: app.deletingLastPathComponent().path) && fm.isWritableFile(atPath: path)
    }

    /// "1.2.3" to [1, 2, 3]; anything else (dev builds, pre-release suffixes) is not a version.
    static func parse(_ v: String) -> [Int]? {
        let parts = v.split(separator: ".").map { Int($0) }
        guard parts.count == 3, parts.allSatisfy({ $0 != nil }) else { return nil }
        return parts.compactMap { $0 }
    }

    static func isNewer(_ a: String, than b: String) -> Bool {
        guard let x = parse(a), let y = parse(b) else { return false }
        return y.lexicographicallyPrecedes(x)
    }

    static func describe(_ error: Error) -> String {
        if let e = error as? URLError {
            switch e.code {
            case .notConnectedToInternet, .cannotFindHost, .cannotConnectToHost, .dnsLookupFailed, .networkConnectionLost:
                return "no connection to GitHub"
            case .timedOut:
                return "timed out"
            default:
                break
            }
        }
        return error.localizedDescription
    }
}
