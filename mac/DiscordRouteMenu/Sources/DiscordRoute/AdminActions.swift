import AppKit
import CryptoKit
import Foundation

/// Install and uninstall through the standard macOS administrator password dialog.
///
/// Install: the bundled daemon is first copied to a private folder in /private/tmp (a root process
/// started from the dialog cannot read ~/Downloads or ~/Documents, where the app may sit). As root, the
/// copy is moved into /Library/Application Support/DiscordRoute/bin, its SHA256 is checked there
/// against the app's own copy (so nothing swapped in /tmp can run as root), and that root-owned copy
/// runs "discordrouted install" in the background; the app follows its log instead of blocking.
enum AdminActions {
    static let base = "/Library/Application Support/DiscordRoute"

    @MainActor
    static func install(prompt: String) async -> (ok: Bool, message: String) {
        guard let daemon = Bundle.main.url(forAuxiliaryExecutable: "discordrouted") else {
            return (false, "discordrouted is missing from the app bundle")
        }
        guard let data = try? Data(contentsOf: daemon) else { return (false, "cannot read \(daemon.path)") }
        let hash = SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()

        var template = Array("/private/tmp/discordroute-install-XXXXXX".utf8CString)
        guard let dirPtr = mkdtemp(&template) else { return (false, "cannot create a staging folder") }
        let stage = String(cString: dirPtr)
        defer { try? FileManager.default.removeItem(atPath: stage) }
        do { try FileManager.default.copyItem(atPath: daemon.path, toPath: stage + "/discordrouted") }
        catch { return (false, error.localizedDescription) }
        let log = stage + "/install.log"

        let script = [
            "/bin/mkdir -p '\(base)/bin'",
            "/bin/cp '\(stage)/discordrouted' '\(base)/bin/discordrouted.new'",
            "/usr/sbin/chown root:wheel '\(base)/bin/discordrouted.new'",
            "/bin/chmod 755 '\(base)/bin/discordrouted.new'",
            "[ \"$(/usr/bin/shasum -a 256 '\(base)/bin/discordrouted.new' | /usr/bin/cut -c1-64)\" = '\(hash)' ]",
            "/bin/mv -f '\(base)/bin/discordrouted.new' '\(base)/bin/discordrouted'",
            "( '\(base)/bin/discordrouted' install; echo \"exit $?\" ) > '\(log)' 2>&1 &",
        ].joined(separator: " && ")

        let (ok, output) = runAsAdmin(script, prompt: prompt)
        if !ok { return (false, output.isEmpty ? "checksum or copy failed" : output) }

        // Follow the background install (download and check of sing-box, launchd job) for up to 5 minutes.
        for _ in 0..<600 {
            try? await Task.sleep(nanoseconds: 500_000_000)
            guard let text = try? String(contentsOfFile: log, encoding: .utf8),
                  let line = text.split(separator: "\n").last(where: { $0.hasPrefix("exit ") }) else { continue }
            return line == "exit 0" ? (true, text) : (false, text.trimmingCharacters(in: .whitespacesAndNewlines))
        }
        return (false, "the installer did not finish within 5 minutes")
    }

    @MainActor
    static func uninstall(prompt: String) -> (ok: Bool, message: String) {
        let r = runAsAdmin("'\(base)/bin/discordrouted' uninstall", prompt: prompt)
        return (r.ok, r.output)
    }

    /// do shell script ... with administrator privileges, from this app so the dialog shows its name.
    @MainActor
    static func runAsAdmin(_ shell: String, prompt: String) -> (ok: Bool, output: String) {
        func quote(_ s: String) -> String {
            "\"" + s.replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "\"", with: "\\\"") + "\""
        }
        let source = "do shell script \(quote(shell)) with prompt \(quote(prompt)) with administrator privileges"
        NSApp.activate(ignoringOtherApps: true)
        var error: NSDictionary?
        let result = NSAppleScript(source: source)?.executeAndReturnError(&error)
        if let error {
            let code = error[NSAppleScript.errorNumber] as? Int ?? 0
            let message = error[NSAppleScript.errorMessage] as? String ?? "error \(code)"
            return (false, code == -128 ? "cancelled" : message)
        }
        return (true, result?.stringValue ?? "")
    }
}
