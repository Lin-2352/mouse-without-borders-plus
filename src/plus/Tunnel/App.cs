using System.Net.Sockets;
using MwbPlus.Relay;

namespace MwbPlus.Tunnel;

public static class App
{
    public const int ExitOk = 0, ExitRuntime = 1, ExitUsage = 2;
    public static readonly TimeSpan StatusInterval = TimeSpan.FromSeconds(10);

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken ct)
    {
        var parsed = Cli.Parse(args);
        if (parsed.Help) { output.WriteLine(Cli.Usage); return ExitOk; }
        if (parsed.GenKey) { output.WriteLine(Cli.GenerateKey()); return ExitOk; }
        if (parsed.Warning is not null) error.WriteLine($"warning: {parsed.Warning}");
        if (parsed.Options is not { } o) { error.WriteLine($"error: {parsed.Error}"); error.WriteLine(Cli.Usage); return ExitUsage; }

        void Log(string m) => output.WriteLine($"{DateTime.Now:HH:mm:ss} {m}");
        await using var relay = new RelayClient(o.Relay, TunnelHost.RoomFor(o.Tunnel.Key), o.AllowInsecureRelay);
        var host = new TunnelHost(o.Tunnel, relay, Log);
        relay.Start();
        var run = host.RunAsync(ct);
        Log($"In Mouse Without Borders on this PC, map the other PC's name to {o.Tunnel.ListenAddress}. Ctrl+C to stop.");
        try
        {
            using var timer = new PeriodicTimer(StatusInterval);
            while (true)
            {
                var tick = timer.WaitForNextTickAsync(ct).AsTask();
                if (await Task.WhenAny(run, tick).ConfigureAwait(false) == run) break;
                if (!await tick.ConfigureAwait(false)) break;
                Log(host.Status());
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        try { await run.ConfigureAwait(false); }
        catch (SocketException e)
        {
            error.WriteLine($"error: cannot listen on {o.Tunnel.ListenAddress} ports {string.Join(",", o.Tunnel.Ports)}: {e.Message} (another mwbplus-tunnel running?)");
            return ExitRuntime;
        }
        Log("stopped.");
        return ExitOk;
    }
}
