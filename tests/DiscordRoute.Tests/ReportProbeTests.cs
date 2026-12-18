using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using DiscordRoute.Core.Diagnostics;

namespace DiscordRoute.Tests;

/// <summary>Network report: address choice, the control verdict and how failures are described (Superonline report, 2026-12-18).</summary>
public class ReportProbeTests
{
    static readonly string[] Shared = ["162.159.128.233", "162.159.135.232", "162.159.136.232"];

    [Fact]
    public void Names_that_share_addresses_are_tested_on_different_ones()
    {
        var ips = NetworkReport.PickAddresses(
        [
            ("discord.com", Shared),
            ("gateway.discord.gg", ["162.159.130.234"]),
            ("updates.discord.com", Shared),
        ]);
        Assert.Equal(IPAddress.Parse("162.159.128.233"), ips["discord.com"]);
        Assert.Equal(IPAddress.Parse("162.159.135.232"), ips["updates.discord.com"]);
        Assert.Equal(IPAddress.Parse("162.159.130.234"), ips["gateway.discord.gg"]);
    }

    [Fact]
    public void When_addresses_run_out_a_used_one_is_reused_and_unresolved_names_are_left_out()
    {
        var ips = NetworkReport.PickAddresses(
        [
            ("a.example", ["192.0.2.1"]),
            ("b.example", ["192.0.2.1"]),
            ("c.example", []),
        ]);
        Assert.Equal(IPAddress.Parse("192.0.2.1"), ips["b.example"]);
        Assert.False(ips.ContainsKey("c.example"));
    }

    [Fact]
    public void Control_failing_only_after_the_blocked_attempts_reads_as_a_cut_off()
    {
        Assert.Contains("cut off the Discord address", NetworkReport.ControlVerdict(true, false));
        Assert.Contains("did not answer even for an unrelated name", NetworkReport.ControlVerdict(false, false));
        Assert.Null(NetworkReport.ControlVerdict(true, true));
        Assert.Null(NetworkReport.ControlVerdict(null, null));
    }

    [Fact]
    public void Failures_start_with_an_English_cause_whatever_the_OS_language()
    {
        var none = CancellationToken.None;
        var reset = new IOException("Unable to read data from the transport connection.", new SocketException((int)SocketError.ConnectionReset));
        Assert.StartsWith("reset: ", BlockingProbe.Describe(reset, none));
        Assert.StartsWith("timeout", BlockingProbe.Describe(new OperationCanceledException(), none));
        Assert.StartsWith("refused: ", BlockingProbe.Describe(new SocketException((int)SocketError.ConnectionRefused), none));
        Assert.StartsWith("TLS: ", BlockingProbe.Describe(new AuthenticationException("bad certificate"), none));
        Assert.Equal("something else", BlockingProbe.Describe(new InvalidOperationException("something else"), none));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.DoesNotContain("timeout", BlockingProbe.Describe(new OperationCanceledException(), cancelled.Token));
    }
}
