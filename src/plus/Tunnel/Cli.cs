using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;

namespace MwbPlus.Tunnel;

public sealed record CliOptions(TunnelOptions Tunnel, Uri Relay, bool AllowInsecureRelay);

/// <summary>Exactly one of Options / Error / Help / GenKey is meaningful.</summary>
public sealed record ParseResult(CliOptions? Options, string? Error, bool Help = false, string? Warning = null, bool GenKey = false);

public static class Cli
{
    public const int MinKeyLength = 16, MaxStreamsLimit = 1024;

    public const string Usage = """
        usage: mwbplus-tunnel [--key <shared key, 16+ chars> | env MWBPLUS_KEY] --relay <wss://host/relay>
                              [--ports 15100,15101] [--listen-address 127.0.0.2] [--dial-address 127.0.0.1]
                              [--max-streams 64] [--allow-insecure-relay]
               mwbplus-tunnel --gen-key
        Run one on each PC with the same key. In Mouse Without Borders, map the other PC's name to the listen address.
        """;

    static readonly HashSet<string> ValueFlags = ["--key", "--relay", "--ports", "--listen-address", "--dial-address", "--max-streams"];
    static readonly HashSet<string> BoolFlags = ["--allow-insecure-relay", "--gen-key", "--help", "-h"];

    public static string GenerateKey() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(18)); // 24 chars

    public static ParseResult Parse(string[] args, Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var v = new Dictionary<string, string>(StringComparer.Ordinal);
        var b = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (BoolFlags.Contains(a)) { b.Add(a); continue; }
            if (!ValueFlags.Contains(a)) return Err($"unknown argument '{a}'");
            if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)) return Err($"{a} needs a value");
            if (!v.TryAdd(a, args[++i])) return Err($"{a} given more than once");
        }
        if (b.Contains("--help") || b.Contains("-h")) return new(null, null, Help: true);
        if (b.Contains("--gen-key"))
        {
            if (v.Count > 0 || b.Count > 1) return Err("--gen-key cannot be combined with other arguments");
            return new(null, null, GenKey: true);
        }

        string? warning = null;
        if (v.TryGetValue("--key", out var key)) warning = "--key on the command line is visible in process lists; prefer the MWBPLUS_KEY environment variable.";
        else if ((key = getEnv("MWBPLUS_KEY")) is null or "") return Err("--key is required (or set MWBPLUS_KEY)");
        if (key.Length < MinKeyLength) return Err($"--key must be at least {MinKeyLength} characters");

        bool insecure = b.Contains("--allow-insecure-relay");
        if (!v.TryGetValue("--relay", out var relay)) return Err("--relay is required");
        if (!Uri.TryCreate(relay, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            return Err("--relay needs an absolute URL such as wss://host/relay");
        if (uri.Scheme != "wss" && !(uri.Scheme == "ws" && insecure)) return Err("--relay must be wss:// (ws:// only with --allow-insecure-relay)");
        if (uri.Query.Length > 0 || uri.Fragment.Length > 0) return Err("--relay URL must not contain a query or fragment");

        int[] ports = [15100, 15101];
        if (v.TryGetValue("--ports", out var ps))
        {
            var parts = ps.Split(',');
            ports = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++)
                if (!int.TryParse(parts[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ports[i]) || ports[i] is < 1 or > 65535)
                    return Err("--ports needs a comma-separated list of ports from 1 to 65535");
            if (ports.Distinct().Count() != ports.Length || ports.Length > 16) return Err("--ports must list 1 to 16 distinct ports");
        }

        // Loopback only: the listener must never be reachable from the network, and a peer must only reach local services.
        if (!TryLoopback(v, "--listen-address", "127.0.0.2", out var listen)) return Err("--listen-address must be a loopback address such as 127.0.0.2");
        if (!TryLoopback(v, "--dial-address", "127.0.0.1", out var dial)) return Err("--dial-address must be a loopback address such as 127.0.0.1");

        int max = 64;
        if (v.TryGetValue("--max-streams", out var ms) && (!int.TryParse(ms, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out max) || max is < 1 or > MaxStreamsLimit))
            return Err($"--max-streams must be 1 to {MaxStreamsLimit}");

        return new(new CliOptions(new TunnelOptions(key, listen, dial, ports, max), uri, insecure), null, Warning: warning);

        static ParseResult Err(string m) => new(null, m);
    }

    static bool TryLoopback(Dictionary<string, string> v, string flag, string fallback, out IPAddress address) =>
        IPAddress.TryParse(v.GetValueOrDefault(flag, fallback), out address!) && IPAddress.IsLoopback(address);
}
