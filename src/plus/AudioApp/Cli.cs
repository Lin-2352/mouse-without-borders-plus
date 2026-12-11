using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace MwbPlus.AudioApp;

public enum Direction { Both, Send, Receive }
public enum TransportKind { Listen, Peer, Relay }

public sealed record AppOptions(
    string Key, string MachineId, TransportKind Kind, int ListenPort, string? PeerHost, int PeerPort, Uri? RelayUri,
    string? Capture, string? Render, Direction Direction, bool AllowInsecureRelay, bool ListDevices);

/// <summary>Exactly one of Options / Error / Help is meaningful.</summary>
public sealed record ParseResult(AppOptions? Options, string? Error, bool Help = false, string? Warning = null, bool GenKey = false);

public static partial class Cli
{
    public const int MinKeyLength = 16;

    public const string Usage = """
        usage: mwbplus-audio [--key <shared key, 16+ chars> | env MWBPLUS_KEY] [--machine-id <name>]
                             (--listen <port> | --peer <host:port> | --relay <wss://host/relay>)
                             [--capture <device name substring>] [--render <device name substring>]
                             [--direction both|send|receive] [--allow-insecure-relay]
               mwbplus-audio --list-devices
               mwbplus-audio --gen-key
        """;

    [GeneratedRegex("^[A-Za-z0-9._-]{1,32}$")]
    private static partial Regex MachineIdRegex();

    static readonly HashSet<string> ValueFlags = ["--key", "--machine-id", "--listen", "--peer", "--relay", "--capture", "--render", "--direction"];
    static readonly HashSet<string> BoolFlags = ["--list-devices", "--allow-insecure-relay", "--help", "-h", "--gen-key"];

    public static string GenerateKey() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(18)); // 24 chars

    static string DefaultMachineId()
    {
        var s = Regex.Replace(Environment.MachineName, "[^A-Za-z0-9._-]", "-");
        return s.Length == 0 ? "pc" : s[..Math.Min(32, s.Length)];
    }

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
        if (b.Contains("--help") || b.Contains("-h")) return new(null, null, true);

        bool allowInsecure = b.Contains("--allow-insecure-relay");
        if (b.Contains("--gen-key"))
        {
            if (v.Count > 0 || b.Count > 1) return Err("--gen-key cannot be combined with other arguments");
            return new(null, null, GenKey: true);
        }
        if (b.Contains("--list-devices"))
        {
            if (v.Count > 0 || allowInsecure) return Err("--list-devices cannot be combined with other arguments");
            return new(new AppOptions("", "", TransportKind.Listen, 0, null, 0, null, null, null, Direction.Both, false, true), null);
        }

        string? warning = null;
        if (v.TryGetValue("--key", out var key)) warning = "--key on the command line is visible in process lists; prefer the MWBPLUS_KEY environment variable.";
        else if ((key = getEnv("MWBPLUS_KEY")) is null or "") return Err("--key is required (or set MWBPLUS_KEY)");
        if (key.Length < MinKeyLength) return Err($"--key must be at least {MinKeyLength} characters");
        if (!v.TryGetValue("--machine-id", out var mid)) mid = DefaultMachineId();
        if (!MachineIdRegex().IsMatch(mid)) return Err("--machine-id must be 1-32 characters of A-Z a-z 0-9 . _ -");

        var modes = new[] { "--listen", "--peer", "--relay" }.Where(v.ContainsKey).ToArray();
        if (modes.Length != 1) return Err("exactly one of --listen, --peer, --relay is required");

        var dir = Direction.Both;
        if (v.TryGetValue("--direction", out var d))
        {
            if (!Enum.TryParse(d, ignoreCase: true, out dir) || !Enum.IsDefined(dir) || int.TryParse(d, out _))
                return Err("--direction must be both, send or receive");
        }
        v.TryGetValue("--capture", out var capture);
        v.TryGetValue("--render", out var render);
        if (capture is { Length: 0 } || render is { Length: 0 }) return Err("--capture/--render must not be empty");
        if (dir == Direction.Receive && capture != null) return Err("--capture has no effect with --direction receive");
        if (dir == Direction.Send && render != null) return Err("--render has no effect with --direction send");
        if (allowInsecure && modes[0] != "--relay") return Err("--allow-insecure-relay only applies to --relay");

        switch (modes[0])
        {
            case "--listen":
                if (!TryPort(v["--listen"], out var lp)) return Err("--listen needs a port from 1 to 65535");
                return Ok(TransportKind.Listen, lp, null, 0, null);
            case "--peer":
                if (!TryHostPort(v["--peer"], out var host, out var pp)) return Err("--peer needs host:port (port 1-65535; IPv6 as [addr]:port)");
                return Ok(TransportKind.Peer, 0, host, pp, null);
            default:
                if (!Uri.TryCreate(v["--relay"], UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
                    return Err("--relay needs an absolute URL such as wss://host/relay");
                if (uri.Scheme != "wss" && !(uri.Scheme == "ws" && allowInsecure))
                    return Err("--relay must be wss:// (ws:// only with --allow-insecure-relay)");
                if (uri.Query.Length > 0 || uri.Fragment.Length > 0) return Err("--relay URL must not contain a query or fragment");
                return Ok(TransportKind.Relay, 0, null, 0, uri);
        }

        ParseResult Ok(TransportKind k, int lp, string? h, int pp, Uri? u) =>
            new(new AppOptions(key, mid, k, lp, h, pp, u, capture, render, dir, allowInsecure, false), null, Warning: warning);
        static ParseResult Err(string m) => new(null, m);
    }

    static bool TryPort(string s, out int port) =>
        int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;

    static bool TryHostPort(string s, out string host, out int port)
    {
        host = ""; port = 0;
        int colon = s.LastIndexOf(':');
        if (colon <= 0) return false;
        host = s[..colon];
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        else if (host.Contains(':')) return false; // bare IPv6 is ambiguous
        return host.Length > 0 && !host.Any(char.IsWhiteSpace) && TryPort(s[(colon + 1)..], out port);
    }
}
