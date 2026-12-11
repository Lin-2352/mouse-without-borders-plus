namespace MwbPlus.Relay;

public enum RelayState { Disconnected, Connecting, Connected, PeerPresent }

public interface IFrameTransport : IAsyncDisposable
{
    RelayState State { get; }
    event Action<RelayState>? StateChanged;
    Task SendAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken = default);
    IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken = default);
}
