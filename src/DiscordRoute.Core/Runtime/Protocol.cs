using System.Text.Json;
using DiscordRoute.Core.Health;

namespace DiscordRoute.Core.Runtime;

/// <summary>
/// Machine-wide settings, owned by the background part (Windows: %ProgramData%\DiscordRoute\settings.json).
/// Shared by every platform: the UI reads and writes them through the local pipe or socket.
/// </summary>
public sealed class RouteSettings
{
    /// <summary>Turn routing on when Windows starts (the service starts at boot either way).</summary>
    public bool TurnOnAtStartup { get; set; } = true;
    /// <summary>auto | dpi | wireguard</summary>
    public string Mode { get; set; } = "auto";
    public string? WireGuardConfPath { get; set; }
    /// <summary>DPI mode only: also send Discord's UDP (voice) through the engine. Off keeps voice on the native path.</summary>
    public bool RouteVoiceUdp { get; set; }
    /// <summary>Discord-only DNS fix (NRPT): auto = only when the system resolver gives wrong answers for Discord; on; off.</summary>
    public string DnsFix { get; set; } = "auto";
    /// <summary>Testing aid (not in the UI): skip the quick probes and run the forged-hello ladder.</summary>
    public bool ForceBypassLadder { get; set; }
    /// <summary>
    /// Testing aid (not in the UI): the per-name trial tries only this kind of method (fragment, desync,
    /// spoof, tunnel), or only one desync strategy by its name (e.g. split2-oob). Null: the whole ladder.
    /// </summary>
    public string? ForceMethod { get; set; }
    /// <summary>Extra folders or executables to route like Discord (e.g. Vesktop, a portable Discord).</summary>
    public List<string> ExtraAppPaths { get; set; } = [];
    /// <summary>Last state the user chose; with TurnOnAtStartup it is restored after a reboot.</summary>
    public bool Enabled { get; set; }

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public static RouteSettings Load(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<RouteSettings>(File.ReadAllText(path), Json) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }
}

/// <summary>Sent as a number: new states go at the end. Degraded: on, but Discord's API has not answered through the engine for several checks.</summary>
public enum RouteState { Off, Starting, On, WaitingForDiscord, Error, Degraded }

public sealed record RouteStatus(
    RouteState State,
    string? Mode,
    string Detail,
    HealthSample? Last,
    int DiscordProcesses,
    bool CapturesUdp);

/// <summary>Request/response for the local named pipe (Windows) or Unix socket (macOS): one JSON line each way.</summary>
public sealed record PipeRequest(string Cmd, RouteSettings? Settings = null);
public sealed record PipeResponse(bool Ok, string? Error = null, RouteStatus? Status = null, RouteSettings? Settings = null);
