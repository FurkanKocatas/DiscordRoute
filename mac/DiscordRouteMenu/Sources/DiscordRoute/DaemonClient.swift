import Darwin
import Foundation

/// UI side of the daemon's Unix socket. Every call is a fresh connection (as on Windows): simple and
/// robust across daemon restarts. Blocking: call it off the main thread.
enum DaemonClient {
    static let socketPath = "/var/run/discordroute.sock"
    static let label = "io.github.furkankocatas.discordroute"
    static let plistPath = "/Library/LaunchDaemons/\(label).plist"
    static let installedDaemon = "/Library/Application Support/DiscordRoute/bin/discordrouted"
    static let logsFolder = "/Library/Logs/DiscordRoute"

    static var isInstalled: Bool { FileManager.default.fileExists(atPath: plistPath) }

    static func send(_ request: PipeRequest, timeout: TimeInterval = 5) -> PipeResponse? {
        guard var body = try? JSONEncoder().encode(request) else { return nil }
        body.append(0x0A)

        let fd = socket(AF_UNIX, SOCK_STREAM, 0)
        guard fd >= 0 else { return nil }
        defer { close(fd) }

        var tv = timeval(tv_sec: Int(timeout), tv_usec: 0)
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
        var noSigPipe: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size))

        var addr = sockaddr_un()
        addr.sun_family = sa_family_t(AF_UNIX)
        addr.sun_len = UInt8(MemoryLayout<sockaddr_un>.size)
        let path = Array(socketPath.utf8)
        withUnsafeMutableBytes(of: &addr.sun_path) { raw in
            raw.copyBytes(from: path.prefix(raw.count - 1))
        }
        let connected = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                connect(fd, $0, socklen_t(MemoryLayout<sockaddr_un>.size))
            }
        }
        guard connected == 0 else { return nil }

        let sent = body.withUnsafeBytes { write(fd, $0.baseAddress, $0.count) }
        guard sent == body.count else { return nil }

        var reply = Data()
        var buffer = [UInt8](repeating: 0, count: 65536)
        while reply.count < 4 * 1024 * 1024 {
            let n = read(fd, &buffer, buffer.count)
            if n <= 0 { break }
            reply.append(contentsOf: buffer[0..<n])
            if buffer[0..<n].contains(0x0A) { break }
        }
        guard let newline = reply.firstIndex(of: 0x0A) else { return nil }
        return try? JSONDecoder().decode(PipeResponse.self, from: reply[reply.startIndex..<newline])
    }

    /// Same call on a background thread.
    static func request(_ cmd: String, settings: RouteSettings? = nil, timeout: TimeInterval = 5) async -> PipeResponse? {
        await Task.detached(priority: .userInitiated) {
            send(PipeRequest(cmd: cmd, settings: settings), timeout: timeout)
        }.value
    }
}
