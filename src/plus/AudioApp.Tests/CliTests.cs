using MwbPlus.Audio.Windows;
using Xunit;

namespace MwbPlus.AudioApp.Tests;

public class CliTests
{
    const string K = "0123456789abcdef";
    static string[] A(params string[] a) => a;

    [Fact]
    public void ValidListenAndPeerAndRelay()
    {
        var l = Cli.Parse(A("--key", K, "--machine-id", "lap-1", "--listen", "5000")).Options!;
        Assert.Equal((TransportKind.Listen, 5000, Direction.Both), (l.Kind, l.ListenPort, l.Direction));
        var p = Cli.Parse(A("--key", K, "--machine-id", "lap-2", "--peer", "192.168.1.5:5000", "--direction", "send", "--capture", "CABLE")).Options!;
        Assert.Equal(("192.168.1.5", 5000, Direction.Send, "CABLE"), (p.PeerHost, p.PeerPort, p.Direction, p.Capture));
        var v6 = Cli.Parse(A("--key", K, "--machine-id", "a", "--peer", "[::1]:6000")).Options!;
        Assert.Equal("::1", v6.PeerHost);
        var r = Cli.Parse(A("--key", K, "--machine-id", "a", "--relay", "wss://relay.example/relay")).Options!;
        Assert.Equal("wss", r.RelayUri!.Scheme);
    }

    [Theory]
    [InlineData("--machine-id a --listen 5000", "--key is required")]
    [InlineData("--key short --machine-id a --listen 5000", "at least 16")]
    [InlineData("--key K --machine-id bad/id --listen 5000", "--machine-id must")]
    [InlineData("--key K --machine-id a", "exactly one of")]
    [InlineData("--key K --machine-id a --listen 5000 --peer h:1", "exactly one of")]
    [InlineData("--key K --machine-id a --listen 0", "--listen needs a port")]
    [InlineData("--key K --machine-id a --listen 70000", "--listen needs a port")]
    [InlineData("--key K --machine-id a --listen abc", "--listen needs a port")]
    [InlineData("--key K --machine-id a --peer host", "--peer needs host:port")]
    [InlineData("--key K --machine-id a --peer host:99999", "--peer needs host:port")]
    [InlineData("--key K --machine-id a --peer ::1:5000", "--peer needs host:port")]
    [InlineData("--key K --machine-id a --relay ws://h/relay", "must be wss://")]
    [InlineData("--key K --machine-id a --relay not-a-url", "absolute URL")]
    [InlineData("--key K --machine-id a --relay wss://h/relay?room=x", "query")]
    [InlineData("--key K --machine-id a --listen 5000 --allow-insecure-relay", "only applies to --relay")]
    [InlineData("--key K --machine-id a --listen 5000 --direction sideways", "--direction must")]
    [InlineData("--key K --machine-id a --listen 5000 --direction 1", "--direction must")]
    [InlineData("--key K --machine-id a --listen 5000 --direction receive --capture CABLE", "--capture has no effect")]
    [InlineData("--key K --machine-id a --listen 5000 --direction send --render X", "--render has no effect")]
    [InlineData("--key K --machine-id a --listen 5000 --bogus", "unknown argument")]
    [InlineData("--key K --machine-id a --listen", "needs a value")]
    [InlineData("--key K --machine-id a --listen 5000 --listen 5001", "more than once")]
    [InlineData("--list-devices --key K", "cannot be combined")]
    public void RejectsMisuse(string line, string expected)
    {
        var r = Cli.Parse(line.Replace("K", K, StringComparison.Ordinal).Split(' '));
        Assert.Null(r.Options);
        Assert.Contains(expected, r.Error);
    }

    [Fact]
    public void KeyFromEnvIsAcceptedAndKeyFlagWarns()
    {
        var env = (string n) => n == "MWBPLUS_KEY" ? K : null;
        var r = Cli.Parse(A("--machine-id", "a", "--listen", "5000"), env);
        Assert.Equal(K, r.Options!.Key); Assert.Null(r.Warning);
        var f = Cli.Parse(A("--key", K, "--machine-id", "a", "--listen", "5000"), _ => null);
        Assert.Contains("process list", f.Warning);
        Assert.Contains("--key is required", Cli.Parse(A("--listen", "5000"), _ => null).Error);
        Assert.Contains("at least 16", Cli.Parse(A("--listen", "5000"), _ => "short").Error);
    }

    [Fact]
    public void MachineIdDefaultsToSanitizedMachineName()
    {
        var o = Cli.Parse(A("--key", K, "--listen", "5000"), _ => null).Options!;
        Assert.Matches("^[A-Za-z0-9._-]{1,32}$", o.MachineId);
    }

    [Fact]
    public async Task GenKeyPrintsRandom24CharBase64UrlKeyAndExitsZero()
    {
        var o = new StringWriter(); var e = new StringWriter();
        Assert.Equal(App.ExitOk, await App.RunAsync(["--gen-key"], o, e, CancellationToken.None));
        var key = o.ToString().Trim();
        Assert.Matches("^[A-Za-z0-9_-]{24}$", key);
        Assert.True(key.Length >= Cli.MinKeyLength);
        Assert.NotEqual(Cli.GenerateKey(), Cli.GenerateKey());
        Assert.NotNull(Cli.Parse(A("--gen-key", "--listen", "5000")).Error);
    }

    [Fact]
    public void InsecureRelayOnlyWithFlag()
    {
        var args = A("--key", K, "--machine-id", "a", "--relay", "ws://127.0.0.1:5/relay", "--allow-insecure-relay");
        Assert.NotNull(Cli.Parse(args).Options);
    }

    [Fact]
    public void ListDevicesAndHelpNeedNoOtherArgs()
    {
        Assert.True(Cli.Parse(A("--list-devices")).Options!.ListDevices);
        Assert.True(Cli.Parse(A("--help")).Help);
    }

    [Fact]
    public async Task AppReturnsNonZeroOnMisuseAndZeroOnHelp()
    {
        var o = new StringWriter(); var e = new StringWriter();
        Assert.Equal(App.ExitUsage, await App.RunAsync(["--nope"], o, e, CancellationToken.None));
        Assert.Contains("unknown argument", e.ToString());
        Assert.Equal(App.ExitOk, await App.RunAsync(["--help"], o, e, CancellationToken.None));
    }

    static RenderEndpoint Ep(string id, string name, bool def = false) => new(id, name, def);

    [Fact]
    public void ResolverDefaultsAndErrors()
    {
        var eps = new[] { Ep("1", "Speakers (Realtek)", true), Ep("2", "CABLE Input (VB-Audio Virtual Cable)") };
        var r = DeviceResolver.Resolve(eps, null, null, Direction.Both);
        Assert.Equal(("2", "1"), (r.Capture!.Id, r.Render!.Id));
        Assert.Equal("1", DeviceResolver.Resolve(eps, null, "speak", Direction.Receive).Render!.Id);
        Assert.Null(DeviceResolver.Resolve(eps, null, null, Direction.Receive).Capture);

        Assert.Contains("no virtual cable", Assert.Throws<DeviceException>(() => DeviceResolver.Resolve([eps[0]], null, null, Direction.Send)).Message);
        Assert.Contains("matches no device", Assert.Throws<DeviceException>(() => DeviceResolver.Resolve(eps, "nothing", null, Direction.Both)).Message);
        var two = new[] { Ep("1", "Speakers A", true), Ep("2", "Speakers B"), Ep("3", "CABLE Input") };
        Assert.Contains("ambiguous", Assert.Throws<DeviceException>(() => DeviceResolver.Resolve(two, null, "Speakers", Direction.Both)).Message);
    }

    [Fact]
    public void ResolverEchoGuardRefusesSameEndpoint()
    {
        var eps = new[] { Ep("2", "CABLE Input", true) }; // user left the cable as the default output and did not pick --render
        Assert.Contains("echo guard", Assert.Throws<DeviceException>(() => DeviceResolver.Resolve(eps, null, null, Direction.Both)).Message);
        Assert.Null(DeviceResolver.Resolve(eps, null, null, Direction.Send).Render); // send-only renders nothing, so no loop
    }
}
