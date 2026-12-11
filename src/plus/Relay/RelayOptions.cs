namespace MwbPlus.Relay;

/// <summary>Bound from the "Relay" configuration section (env: Relay__MaxFrameBytes, ...).</summary>
public sealed class RelayOptions
{
    public int MaxFrameBytes { get; set; } = 64 * 1024;
    public int MaxRooms { get; set; } = 1000;
    /// <summary>Concurrent connections per remote IP (behind a reverse proxy this is the proxy's IP).</summary>
    public int MaxConnectionsPerIp { get; set; } = 20;
    public double RatePerSecond { get; set; } = 500;
    public double Burst { get; set; } = 1000;
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(2);
    public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public void Validate()
    {
        if (MaxFrameBytes < 16) throw new InvalidOperationException("Relay:MaxFrameBytes must be >= 16.");
        if (MaxRooms < 1) throw new InvalidOperationException("Relay:MaxRooms must be >= 1.");
        if (MaxConnectionsPerIp < 1) throw new InvalidOperationException("Relay:MaxConnectionsPerIp must be >= 1.");
        if (RatePerSecond <= 0 || Burst < 1) throw new InvalidOperationException("Relay:RatePerSecond must be > 0 and Relay:Burst >= 1.");
        if (IdleTimeout <= TimeSpan.Zero || SendTimeout <= TimeSpan.Zero) throw new InvalidOperationException("Relay:IdleTimeout and Relay:SendTimeout must be positive.");
    }
}
