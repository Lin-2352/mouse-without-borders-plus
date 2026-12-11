namespace MwbPlus.Audio;

/// <summary>Source of 10 ms, 48 kHz, stereo, interleaved 16-bit frames (960 shorts).</summary>
public interface IAudioCaptureSource : IDisposable
{
    /// <summary>Render endpoint being looped back; used by the echo guard.</summary>
    string EndpointId { get; }
    event Action<short[]>? FrameAvailable;
    void Start();
    void Stop();
}

public interface IAudioRenderSink : IDisposable
{
    string EndpointId { get; }
    void Start();
    /// <summary>Plays one 960-short frame.</summary>
    void Write(short[] frame);
}

/// <summary>Datagram-like transport (the relay/MWB channel). Delivery may drop, reorder or duplicate.</summary>
public interface IAudioTransport
{
    void Send(byte[] packet);
    event Action<byte[]>? PacketReceived;
}

public sealed record AudioSessionOptions(
    string SecurityKey, uint LocalMachineId, uint PeerMachineId,
    bool IsInitiator, byte[] LocalSalt, byte[] PeerSalt, string? RenderEndpointId = null);

public sealed class AudioSessionException(string message) : InvalidOperationException(message);

/// <summary>Full-duplex session: capture -> opus -> seal -> transport, and transport -> open -> jitter -> opus -> render.</summary>
public sealed class AudioSession : IDisposable
{
    readonly IAudioCaptureSource? _capture;
    readonly IAudioRenderSink? _sink;
    readonly IAudioTransport _transport;
    readonly FrameSealer _sealer;
    readonly FrameOpener _opener;
    readonly OpusFrameEncoder _encoder = new();
    readonly OpusFrameDecoder _decoder = new();
    readonly object _encLock = new(), _decLock = new();
    uint _timestamp;
    bool _disposed;

    public JitterBuffer Jitter { get; }
    public int FramesSent, FramesPlayed, AuthFailures, ReplayDrops, MalformedDrops, DecodeErrors, ControlFrames;

    /// <summary>Raised for dropped/invalid input and codec failures; nothing is silently discarded.</summary>
    public event Action<string>? Diagnostic;
    public event Action<ReadOnlyMemory<byte>>? ControlReceived;

    public AudioSession(AudioSessionOptions o, IAudioTransport transport, IClock clock,
        IAudioCaptureSource? capture = null, IAudioRenderSink? sink = null)
    {
        // Echo guard: looping back the endpoint we render to would feed the peer its own audio.
        var renderId = o.RenderEndpointId ?? sink?.EndpointId;
        if (capture != null && renderId != null && string.Equals(capture.EndpointId, renderId, StringComparison.OrdinalIgnoreCase))
            throw new AudioSessionException($"echo guard: refusing to capture render endpoint '{renderId}'");

        byte sendDir = (byte)(o.IsInitiator ? 0 : 1), recvDir = (byte)(1 - sendDir);
        var (saltA, saltB) = o.IsInitiator ? (o.LocalSalt, o.PeerSalt) : (o.PeerSalt, o.LocalSalt);
        _sealer = new FrameSealer(SessionKeys.Derive(o.SecurityKey, o.LocalMachineId, o.PeerMachineId, sendDir, saltA, saltB), sendDir);
        _opener = new FrameOpener(SessionKeys.Derive(o.SecurityKey, o.PeerMachineId, o.LocalMachineId, recvDir, saltA, saltB), recvDir);
        _transport = transport; _capture = capture; _sink = sink;
        Jitter = new JitterBuffer(clock);
    }

    public void Start()
    {
        _transport.PacketReceived += OnPacket;
        if (_capture != null) { _capture.FrameAvailable += OnCapture; _capture.Start(); }
        _sink?.Start();
    }

    public void Stop()
    {
        _transport.PacketReceived -= OnPacket;
        if (_capture != null) { _capture.FrameAvailable -= OnCapture; _capture.Stop(); }
    }

    public void SendControl(ReadOnlySpan<byte> payload) => _transport.Send(_sealer.Seal(FrameType.Control, _timestamp, payload));

    void OnCapture(short[] pcm)
    {
        byte[] wire;
        lock (_encLock)
        {
            if (_disposed) return;
            wire = _sealer.Seal(FrameType.Audio, _timestamp, _encoder.Encode(pcm));
            _timestamp += AudioFormat.SamplesPerChannel;
        }
        _transport.Send(wire);
        Interlocked.Increment(ref FramesSent);
    }

    void OnPacket(byte[] wire)
    {
        switch (_opener.TryOpen(wire, out var f))
        {
            case OpenResult.Ok when f.Type == FrameType.Audio: Jitter.Push(f.Seq, f.Payload.ToArray()); break;
            case OpenResult.Ok: Interlocked.Increment(ref ControlFrames); ControlReceived?.Invoke(f.Payload); break;
            case OpenResult.Replay: Interlocked.Increment(ref ReplayDrops); break;
            case OpenResult.AuthFailed: Interlocked.Increment(ref AuthFailures); Diagnostic?.Invoke("dropped packet: authentication failed"); break;
            default: Interlocked.Increment(ref MalformedDrops); Diagnostic?.Invoke("dropped packet: malformed"); break;
        }
    }

    /// <summary>Call every 10 ms: pulls the next frame from the jitter buffer, decodes (PLC/FEC on loss) and renders it.</summary>
    public void Tick()
    {
        if (_sink == null) return;
        var r = Jitter.Pull();
        if (r.Kind == PullKind.Empty) return;
        short[] pcm;
        lock (_decLock)
        {
            if (_disposed) return;
            try
            {
                pcm = r.Kind == PullKind.Packet ? _decoder.Decode(r.Payload!) : _decoder.Conceal(r.NextPayload);
            }
            catch (Exception e) when (e is Concentus.OpusException or InvalidDataException or ArgumentException)
            {
                Interlocked.Increment(ref DecodeErrors);
                Diagnostic?.Invoke($"opus decode failed: {e.Message}");
                return;
            }
        }
        _sink.Write(pcm);
        Interlocked.Increment(ref FramesPlayed);
    }

    /// <summary>Drives Tick() on a 10 ms timer until cancelled.</summary>
    public async Task RunPlayoutAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(AudioFormat.FrameMs));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) Tick();
    }

    public void Dispose()
    {
        Stop();
        lock (_encLock) lock (_decLock) _disposed = true;
        _sealer.Dispose(); _opener.Dispose();
    }
}
