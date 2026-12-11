using System.Net;
using System.Net.Sockets;
using System.Text;
using MwbPlus.Audio;
using MwbPlus.Audio.Windows;
using MwbPlus.Relay;

namespace MwbPlus.AudioApp;

public static class App
{
    public const int ExitOk = 0, ExitRuntime = 1, ExitUsage = 2;
    public static readonly TimeSpan HandshakeRetry = TimeSpan.FromMilliseconds(500), HandshakeTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan StatusInterval = TimeSpan.FromSeconds(2);

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken ct)
    {
        var parsed = Cli.Parse(args);
        if (parsed.Help) { output.WriteLine(Cli.Usage); return ExitOk; }
        if (parsed.GenKey) { output.WriteLine(Cli.GenerateKey()); return ExitOk; }
        if (parsed.Warning is not null) error.WriteLine($"warning: {parsed.Warning}");
        if (parsed.Options is not { } o) { error.WriteLine($"error: {parsed.Error}"); error.WriteLine(Cli.Usage); return ExitUsage; }
        try
        {
            if (o.ListDevices)
            {
                output.WriteLine("Render endpoints (capture loops one of these back):" + DeviceResolver.Listing(AudioDevices.ListRenderEndpoints()));
                return ExitOk;
            }
            return await RunSessionAsync(o, output, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { output.WriteLine("stopped."); return ExitOk; }
        catch (Exception e) when (e is DeviceException or HandshakeException or AudioSessionException or SocketException or ArgumentException)
        {
            error.WriteLine($"error: {e.Message}");
            return ExitRuntime;
        }
    }

    static async Task<int> RunSessionAsync(AppOptions o, TextWriter output, CancellationToken ct)
    {
        var dev = DeviceResolver.Resolve(AudioDevices.ListRenderEndpoints(), o.Capture, o.Render, o.Direction);
        output.WriteLine($"machine {o.MachineId}: capture={dev.Capture?.Name ?? "(none)"} render={dev.Render?.Name ?? "(none)"} direction={o.Direction}");

        await using IFrameTransport transport = await CreateTransportAsync(o, output, ct).ConfigureAwait(false);
        string name = o.Kind == TransportKind.Relay ? "Relay" : "Direct";
        Func<bool> present = transport switch
        {
            UdpTransport u => () => u.PeerActive(TimeSpan.FromSeconds(5)),
            _ => () => transport.State == RelayState.PeerPresent,
        };

        using var capture = dev.Capture != null ? new WasapiLoopbackSource(dev.Capture.Id) : null;
        using var sink = dev.Render != null ? new WasapiRenderSink(dev.Render.Id) : null;
        if (capture != null)
        {
            capture.DeviceLost += e => output.WriteLine($"capture device lost ({e?.Message ?? "removed"}); retrying every {WasapiLoopbackSource.ResumeInterval.TotalSeconds:0} s");
            capture.Resumed += () => output.WriteLine("capture device back; resumed");
        }
        if (sink != null)
        {
            sink.DeviceLost += e => output.WriteLine($"render device lost ({e?.Message ?? "removed"}); retrying every {WasapiRenderSink.ResumeInterval.TotalSeconds:0} s");
            sink.Resumed += () => output.WriteLine("render device back; resumed");
        }

        output.WriteLine("waiting for peer (handshake)...");
        await using var pipe = await AudioPipeline.StartAsync(o.Key, transport, name, present, capture, sink, dev.Render?.Id,
            HandshakeRetry, HandshakeTimeout, ct).ConfigureAwait(false);
        pipe.Session.Diagnostic += m => output.WriteLine($"warn: {m}");
        pipe.Link.Diagnostic += m => output.WriteLine($"warn: {m}");
        output.WriteLine($"handshake complete ({(pipe.IsInitiator ? "initiator" : "responder")}); Ctrl+C to stop");

        using var timer = new PeriodicTimer(StatusInterval);
        try { while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) output.WriteLine(StatusFormatter.Format(pipe.Snapshot())); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        output.WriteLine("stopped.");
        return ExitOk;
    }

    static async Task<IFrameTransport> CreateTransportAsync(AppOptions o, TextWriter output, CancellationToken ct)
    {
        switch (o.Kind)
        {
            case TransportKind.Listen:
                var l = UdpTransport.Listen(o.ListenPort);
                output.WriteLine($"listening on UDP {o.ListenPort}");
                return l;
            case TransportKind.Peer:
                return await UdpTransport.ConnectAsync(o.PeerHost!, o.PeerPort, ct).ConfigureAwait(false);
            default:
                var room = RoomId.Derive(Encoding.UTF8.GetBytes(o.Key));
                var rc = new RelayClient(o.RelayUri!, room, o.AllowInsecureRelay);
                rc.StateChanged += s => output.WriteLine($"relay: {s}");
                rc.Start();
                return rc;
        }
    }
}
