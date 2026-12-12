using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using MwbPlus.Relay;

namespace MwbPlus.Benchmarks;

/// <summary>
/// Console harness (not BenchmarkDotNet): the relay runs as a separate OS process (so RSS and cold start are its own) and clients
/// run in this process over loopback. Run: dotnet run -c Release --project bench/MwbPlus.Benchmarks -- relay [--smoke]
/// </summary>
public static class RelayHarness
{
    static readonly byte[] Frame = new byte[1024];
    static bool _rust, _fastPoll;

    sealed class Server(Process proc, int port) : IDisposable
    {
        public Process Proc { get; } = proc;
        public Uri Url { get; } = new($"ws://127.0.0.1:{port}/relay");
        public int Port { get; } = port;
        public void Dispose() { try { Proc.Kill(true); } catch (InvalidOperationException) { /* already exited */ } Proc.Dispose(); }
    }

    static string FindRelayDll()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            foreach (var cfg in new[] { "Release", "Debug" })
            {
                var p = Path.Combine(d.FullName, "src", "plus", "Relay", "bin", cfg, "net10.0", "MwbPlus.Relay.dll");
                if (File.Exists(p)) return p;
            }
        throw new FileNotFoundException("MwbPlus.Relay.dll not found; build src/plus/Relay first.");
    }

    static string FindRelayExe()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, "src", "rust", "target", "release", "mwbplus-relay.exe");
            if (File.Exists(p)) return p;
        }
        throw new FileNotFoundException("mwbplus-relay.exe not found; build it: cd src/rust && CMAKE_GENERATOR=Ninja cargo build --release");
    }

    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; } finally { l.Stop(); }
    }

    static Server StartServer(out Stopwatch sw)
    {
        var port = FreePort();
        var urls = $"--urls http://127.0.0.1:{port}";
        var psi = _rust ? new ProcessStartInfo(FindRelayExe(), urls) : new ProcessStartInfo("dotnet", $"\"{FindRelayDll()}\" {urls}");
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        // Lift the abuse limits so the harness measures the relay path, not the limiters.
        psi.Environment["Relay__MaxConnectionsPerIp"] = "100000";
        psi.Environment["Relay__RatePerSecond"] = "100000000";
        psi.Environment["Relay__Burst"] = "100000000";
        psi.Environment["Relay__MaxRooms"] = "10000";
        psi.Environment["Logging__LogLevel__Default"] = "Warning";
        sw = Stopwatch.StartNew();
        var p = Process.Start(psi)!;
        p.OutputDataReceived += (_, _) => { };
        p.BeginOutputReadLine();
        p.ErrorDataReceived += (_, _) => { };
        p.BeginErrorReadLine();
        return new Server(p, port);
    }

    static async Task WaitHealthyAsync(Server s)
    {
        // Windows retries a refused loopback connect after ~500 ms, which quantises cold start; --fast-poll caps each attempt at 15 ms.
        using var http = _fastPoll ? new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromMilliseconds(15) }) : new HttpClient();
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(30))
        {
            try { if ((await http.GetAsync($"http://127.0.0.1:{s.Port}/healthz")).IsSuccessStatusCode) return; }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { /* not listening yet */ }
            await Task.Delay(2);
        }
        throw new TimeoutException("relay did not become healthy in 30 s");
    }

    static string NewRoom() => RoomId.Derive(Guid.NewGuid().ToByteArray());

    static RelayClient NewClient(Server s, string room) => new(s.Url, room, allowInsecure: true);

    static async Task WaitPeerAsync(RelayClient c)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        c.StateChanged += st => { if (st == RelayState.PeerPresent) tcs.TrySetResult(); };
        if (c.State != RelayState.PeerPresent) await tcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    static async Task<(RelayClient a, RelayClient b)> PairAsync(Server s)
    {
        var room = NewRoom();
        var a = NewClient(s, room);
        var b = NewClient(s, room);
        a.Start();
        b.Start();
        await Task.WhenAll(WaitPeerAsync(a), WaitPeerAsync(b));
        return (a, b);
    }

    static double Pct(double[] sorted, double p) => sorted[Math.Min(sorted.Length - 1, (int)(p * sorted.Length))];

    public static async Task RunAsync(bool smoke, bool rust = false, bool fastPoll = false)
    {
        _rust = rust;
        _fastPoll = fastPoll;
        int coldRuns = smoke ? 1 : 5, rtts = smoke ? 50 : 20000, pairs = smoke ? 3 : 100;
        var throughput = TimeSpan.FromSeconds(smoke ? 1 : 10);
        Console.WriteLine($"### Relay {(rust ? "RUST" : "C#")} (loopback, 1 KB frames, relay in a separate process)");
        Console.WriteLine($"relay: {(rust ? FindRelayExe() : FindRelayDll())}");

        // Cold start: process launch until /healthz answers (first accepted HTTP connection).
        var cold = new List<double>();
        for (int i = 0; i < coldRuns; i++)
        {
            using var s = StartServer(out var sw);
            await WaitHealthyAsync(s);
            cold.Add(sw.Elapsed.TotalMilliseconds);
        }
        cold.Sort();
        Console.WriteLine($"cold start to first accept: median {cold[cold.Count / 2]:F0} ms, min {cold[0]:F0} ms, max {cold[^1]:F0} ms (n={cold.Count})");

        using var server = StartServer(out _);
        await WaitHealthyAsync(server);
        await Task.Delay(1000);
        server.Proc.Refresh();
        Console.WriteLine($"idle RSS (0 rooms): working set {server.Proc.WorkingSet64 / 1048576.0:F1} MiB, private {server.Proc.PrivateMemorySize64 / 1048576.0:F1} MiB");

        // Latency: A -> relay -> B -> relay -> A with B echoing.
        var (a, b) = await PairAsync(server);
        await using (a) await using (b)
        {
            using var cts = new CancellationTokenSource();
            var echo = Task.Run(async () => { await foreach (var f in b.ReceiveAsync(cts.Token)) await b.SendAsync(f, cts.Token); });
            var ea = a.ReceiveAsync().GetAsyncEnumerator();
            var samples = new double[rtts];
            for (int i = -200; i < rtts; i++) // first 200 are warm-up
            {
                long t0 = Stopwatch.GetTimestamp();
                await a.SendAsync(Frame);
                if (!await ea.MoveNextAsync()) throw new InvalidOperationException("relay closed");
                if (i >= 0) samples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            }
            Array.Sort(samples);
            Console.WriteLine($"round-trip latency (n={rtts}): p50 {Pct(samples, .5):F3} ms, p95 {Pct(samples, .95):F3} ms, p99 {Pct(samples, .99):F3} ms, max {samples[^1]:F3} ms (one-way is about half)");
            cts.Cancel();
            try { await echo; } catch (OperationCanceledException) { /* expected */ }
        }

        // Throughput: A sends flat out for the window, B counts.
        var (c, d) = await PairAsync(server);
        await using (c) await using (d)
        {
            long received = 0, sent = 0;
            using var stop = new CancellationTokenSource();
            var rx = Task.Run(async () => { try { await foreach (var f in d.ReceiveAsync(stop.Token)) Interlocked.Increment(ref received); } catch (OperationCanceledException) { } });
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < throughput) { await c.SendAsync(Frame); sent++; }
            var sendSecs = sw.Elapsed.TotalSeconds;
            await Task.Delay(500);
            long got = Interlocked.Read(ref received);
            stop.Cancel();
            await rx;
            Console.WriteLine($"throughput over {sendSecs:F1} s: sent {sent / sendSecs:F0} frames/s, delivered {got / sendSecs:F0} frames/s ({got * Frame.Length / sendSecs / 1048576.0:F1} MiB/s), delivered {100.0 * got / sent:F1}% of sent");
        }

        // RSS with idle room pairs.
        using var rssServer = StartServer(out _);
        await WaitHealthyAsync(rssServer);
        var socks = new List<ClientWebSocket>();
        for (int i = 0; i < pairs; i++)
        {
            var room = NewRoom();
            for (int k = 0; k < 2; k++)
            {
                var ws = new ClientWebSocket();
                await ws.ConnectAsync(new Uri($"{rssServer.Url}?room={room}"), CancellationToken.None);
                socks.Add(ws);
            }
        }
        await Task.Delay(3000);
        rssServer.Proc.Refresh();
        Console.WriteLine($"RSS after {pairs} idle room pairs ({socks.Count} sockets): working set {rssServer.Proc.WorkingSet64 / 1048576.0:F1} MiB, private {rssServer.Proc.PrivateMemorySize64 / 1048576.0:F1} MiB");
        foreach (var ws in socks) ws.Dispose();
    }
}
