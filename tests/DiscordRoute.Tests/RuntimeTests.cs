using System.Text.Json;
using DiscordRoute.Core.Runtime;

namespace DiscordRoute.Tests;

public class RuntimeTests
{
    [Fact]
    public void Settings_default_to_safe_values_and_survive_a_round_trip()
    {
        var s = new RouteSettings();
        Assert.True(s.TurnOnAtStartup);
        Assert.Equal("auto", s.Mode);
        Assert.False(s.RouteVoiceUdp);   // voice stays on the native path unless asked
        Assert.False(s.Enabled);

        var file = Path.Combine(Path.GetTempPath(), $"dr-settings-{Guid.NewGuid():N}.json");
        try
        {
            s.Mode = "wireguard"; s.WireGuardConfPath = @"C:\x\warp.conf"; s.Enabled = true;
            s.Save(file);
            var back = RouteSettings.Load(file);
            Assert.Equal("wireguard", back.Mode);
            Assert.Equal(@"C:\x\warp.conf", back.WireGuardConfPath);
            Assert.True(back.Enabled);

            File.WriteAllText(file, "{ not json");
            Assert.Equal("auto", RouteSettings.Load(file).Mode); // corrupt file falls back to defaults
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Pipe_messages_use_the_names_clients_send()
    {
        // The PowerShell test harness and the UI both send {"Cmd":"..."}; State is numeric (On = 2).
        var req = JsonSerializer.Deserialize<PipeRequest>("""{"Cmd":"setSettings","Settings":{"Mode":"dpi","RouteVoiceUdp":true}}""")!;
        Assert.Equal("setSettings", req.Cmd);
        Assert.Equal("dpi", req.Settings!.Mode);
        Assert.True(req.Settings.RouteVoiceUdp);

        var json = JsonSerializer.Serialize(new PipeResponse(true, Status: new RouteStatus(RouteState.On, "Dpi", "x", null, 1, false)));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(2, doc.RootElement.GetProperty("Status").GetProperty("State").GetInt32());
    }
}
