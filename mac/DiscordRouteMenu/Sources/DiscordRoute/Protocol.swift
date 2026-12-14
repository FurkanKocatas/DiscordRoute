import Foundation

// Mirrors DiscordRoute.Core.Runtime (Protocol.cs) and HealthSample: the daemon's JSON uses the .NET
// property names, and .NET matches them case-sensitively, so every key is spelled out.

enum RouteState: Int, Codable {
    case off = 0, starting = 1, on = 2, waitingForDiscord = 3, error = 4
}

struct HealthSample: Codable {
    var tcpOk: Bool
    var tcpMs: Double?
    var tcpError: String?
    var udpSent: Int
    var udpLost: Int
    var engineCpu: Double
    var engineMemMb: Double
    var pingMs: Double?

    var lossPercent: Double { udpSent == 0 ? 0 : 100.0 * Double(udpLost) / Double(udpSent) }

    enum CodingKeys: String, CodingKey {
        case tcpOk = "TcpOk", tcpMs = "TcpMs", tcpError = "TcpError", udpSent = "UdpSent", udpLost = "UdpLost"
        case engineCpu = "EngineCpu", engineMemMb = "EngineMemMb", pingMs = "PingMs"
    }
}

struct RouteStatus: Codable {
    var state: RouteState
    var mode: String?
    var detail: String
    var last: HealthSample?
    var discordProcesses: Int
    var capturesUdp: Bool

    enum CodingKeys: String, CodingKey {
        case state = "State", mode = "Mode", detail = "Detail", last = "Last"
        case discordProcesses = "DiscordProcesses", capturesUdp = "CapturesUdp"
    }
}

struct RouteSettings: Codable, Equatable {
    var turnOnAtStartup: Bool = true
    var mode: String = "auto"
    var wireGuardConfPath: String?
    var routeVoiceUdp: Bool = false
    var dnsFix: String = "auto"
    var forceBypassLadder: Bool = false
    var extraAppPaths: [String] = []
    var enabled: Bool = false

    enum CodingKeys: String, CodingKey {
        case turnOnAtStartup = "TurnOnAtStartup", mode = "Mode", wireGuardConfPath = "WireGuardConfPath"
        case routeVoiceUdp = "RouteVoiceUdp", dnsFix = "DnsFix", forceBypassLadder = "ForceBypassLadder"
        case extraAppPaths = "ExtraAppPaths", enabled = "Enabled"
    }
}

struct PipeRequest: Encodable {
    var cmd: String
    var settings: RouteSettings?

    enum CodingKeys: String, CodingKey { case cmd = "Cmd", settings = "Settings" }

    func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(cmd, forKey: .cmd)
        try c.encodeIfPresent(settings, forKey: .settings)
    }
}

/// "diag", "report" and "version" return their text in `error`, like the Windows pipe's "diag".
struct PipeResponse: Decodable {
    var ok: Bool
    var error: String?
    var status: RouteStatus?
    var settings: RouteSettings?

    enum CodingKeys: String, CodingKey { case ok = "Ok", error = "Error", status = "Status", settings = "Settings" }
}
