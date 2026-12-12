using System.Net;

namespace MwbPlus.Relay;

/// <summary>Bound from the "Relay" configuration section (env: Relay__MaxFrameBytes, ...).</summary>
public sealed class RelayOptions
{
    public int MaxFrameBytes { get; set; } = 64 * 1024;
    public int MaxRooms { get; set; } = 1000;
    /// <summary>Concurrent connections per remote IP (behind a reverse proxy this is the proxy's IP unless TrustForwardedFor is on).</summary>
    public int MaxConnectionsPerIp { get; set; } = 20;
    public double RatePerSecond { get; set; } = 500;
    public double Burst { get; set; } = 1000;
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(2);
    public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>Opt-in: key the per-IP cap on the first X-Forwarded-For address, only when the TCP peer is in TrustedProxies.
    /// The proxy must overwrite the header (nginx: X-Forwarded-For $remote_addr), not append to a client-sent one.</summary>
    public bool TrustForwardedFor { get; set; }
    /// <summary>Comma-separated proxy IP addresses.</summary>
    public string TrustedProxies { get; set; } = "";

    IPAddress[]? _proxies;
    public IPAddress[] ProxyAddresses() => _proxies ??= TrustedProxies
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(s => IPAddress.TryParse(s, out var a) ? Canonical(a) : throw new InvalidOperationException($"Relay:TrustedProxies has an invalid address '{s}'."))
        .ToArray();

    public static IPAddress Canonical(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;

    public void Validate()
    {
        if (MaxFrameBytes < 16) throw new InvalidOperationException("Relay:MaxFrameBytes must be >= 16.");
        if (MaxRooms < 1) throw new InvalidOperationException("Relay:MaxRooms must be >= 1.");
        if (MaxConnectionsPerIp < 1) throw new InvalidOperationException("Relay:MaxConnectionsPerIp must be >= 1.");
        if (RatePerSecond <= 0 || Burst < 1) throw new InvalidOperationException("Relay:RatePerSecond must be > 0 and Relay:Burst >= 1.");
        if (IdleTimeout <= TimeSpan.Zero || SendTimeout <= TimeSpan.Zero) throw new InvalidOperationException("Relay:IdleTimeout and Relay:SendTimeout must be positive.");
        if (ProxyAddresses().Length == 0 && TrustForwardedFor) throw new InvalidOperationException("Relay:TrustForwardedFor needs Relay:TrustedProxies.");
    }
}
