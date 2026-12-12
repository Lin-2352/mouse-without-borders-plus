using System.Net;
using MwbPlus.Audio;
using Xunit;

namespace MwbPlus.Tunnel.Tests;

public class MuxTests
{
    [Fact]
    public void MaxDataFitsOneSealedFrame()
    {
        Assert.Equal(AudioFrame.MaxPayload - 16 - Mux.HeaderSize, Mux.MaxData);
        using var s = new FrameSealer(new byte[32], 0);
        var wire = s.Seal(FrameType.Control, 0, Mux.Data(7, new byte[Mux.MaxData]));
        Assert.Equal(AudioFrame.HeaderSize + AudioFrame.MaxPayload, wire.Length);
        Assert.Throws<ArgumentException>(() => Mux.Data(7, new byte[Mux.MaxData + 1]));
    }

    [Fact]
    public void RoundTripsEveryOp()
    {
        Assert.True(Mux.TryDecode(Mux.Open(4, 15101), out var o));
        Assert.Equal((MuxOp.Open, 4u, 15101), (o.Op, o.StreamId, (int)o.Value));
        Assert.True(Mux.TryDecode(Mux.Data(5, [1, 2, 3]), out var d));
        Assert.Equal((MuxOp.Data, 5u), (d.Op, d.StreamId));
        Assert.Equal(new byte[] { 1, 2, 3 }, d.Body.ToArray());
        Assert.True(Mux.TryDecode(Mux.Credit(6, 4096), out var c));
        Assert.Equal((MuxOp.Credit, 4096u), (c.Op, c.Value));
        Assert.True(Mux.TryDecode(Mux.Close(8), out var cl) && cl.Op == MuxOp.Close);
        Assert.True(Mux.TryDecode(Mux.Reset(9), out var rs) && rs.Op == MuxOp.Reset);
        Assert.True(Mux.TryDecode(Mux.Ready(true), out var r) && r.Op == MuxOp.Ready && r.Value == 1);
    }

    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 2, 0, 0, 0 })]                 // short header
    [InlineData(new byte[] { 0, 0, 0, 0, 1 })]              // op 0
    [InlineData(new byte[] { 99, 0, 0, 0, 1 })]             // unknown op
    [InlineData(new byte[] { 2, 0, 0, 0, 1 })]              // empty Data
    [InlineData(new byte[] { 1, 0, 0, 0, 1, 0x3A })]        // Open with a 1-byte port
    [InlineData(new byte[] { 1, 0, 0, 0, 1, 0, 0 })]        // Open port 0
    [InlineData(new byte[] { 3, 0, 0, 0, 1, 7 })]           // Close with a body
    [InlineData(new byte[] { 5, 0, 0, 0, 1, 0, 0, 0, 0 })]  // Credit 0
    [InlineData(new byte[] { 6, 0, 0, 0, 0, 2 })]           // Ready flag 2
    public void RejectsMalformed(byte[] bad) => Assert.False(Mux.TryDecode(bad, out _));
}

public class CliTests
{
    const string K = "0123456789abcdef";
    static readonly Func<string, string?> NoEnv = _ => null;

    [Fact]
    public void DefaultsMatchMwbPorts()
    {
        var r = Cli.Parse(["--key", K, "--relay", "wss://relay.example/relay"], NoEnv);
        var o = r.Options!;
        Assert.Equal(new[] { 15100, 15101 }, o.Tunnel.Ports);
        Assert.Equal(IPAddress.Parse("127.0.0.2"), o.Tunnel.ListenAddress);
        Assert.Equal(IPAddress.Loopback, o.Tunnel.DialAddress);
        Assert.Equal(64, o.Tunnel.MaxStreams);
        Assert.Contains("process lists", r.Warning);
    }

    [Fact]
    public void KeyFromEnvironmentGivesNoWarning()
    {
        var r = Cli.Parse(["--relay", "wss://h/relay"], n => n == "MWBPLUS_KEY" ? K : null);
        Assert.Equal(K, r.Options!.Tunnel.Key);
        Assert.Null(r.Warning);
    }

    [Fact]
    public void CustomPortsAddressesAndLimit()
    {
        var o = Cli.Parse(["--key", K, "--relay", "ws://127.0.0.1:5000/relay", "--allow-insecure-relay", "--ports", "2000,2001",
            "--listen-address", "127.0.0.3", "--max-streams", "8"], NoEnv).Options!;
        Assert.Equal(new[] { 2000, 2001 }, o.Tunnel.Ports);
        Assert.Equal(IPAddress.Parse("127.0.0.3"), o.Tunnel.ListenAddress);
        Assert.Equal(8, o.Tunnel.MaxStreams);
        Assert.True(o.AllowInsecureRelay);
    }

    [Fact]
    public void GenKeyAndHelp()
    {
        Assert.True(Cli.Parse(["--gen-key"], NoEnv).GenKey);
        Assert.True(Cli.Parse(["--help"], NoEnv).Help);
    }

    [Theory]
    [InlineData("--relay wss://h/relay", "--key is required")]
    [InlineData("--key short --relay wss://h/relay", "at least 16")]
    [InlineData("--key K", "--relay is required")]
    [InlineData("--key K --relay ws://h/relay", "wss://")]
    [InlineData("--key K --relay wss://h/relay --listen-address 192.168.1.5", "loopback")]
    [InlineData("--key K --relay wss://h/relay --dial-address 10.0.0.1", "loopback")]
    [InlineData("--key K --relay wss://h/relay --ports 0", "--ports")]
    [InlineData("--key K --relay wss://h/relay --ports 1,1", "--ports")]
    [InlineData("--key K --relay wss://h/relay --max-streams 0", "--max-streams")]
    [InlineData("--key K --relay wss://h/relay --bogus", "unknown argument")]
    [InlineData("--gen-key --key K", "--gen-key cannot")]
    public void Errors(string args, string expected)
    {
        var r = Cli.Parse(args.Replace("K", K).Split(' '), NoEnv);
        Assert.Null(r.Options);
        Assert.Contains(expected, r.Error);
    }
}
