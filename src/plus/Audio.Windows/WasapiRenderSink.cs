using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MwbPlus.Audio.Windows;

/// <summary>Plays frames on a render endpoint (for example a virtual cable) via WasapiOut.
/// On device loss raises DeviceLost and retries every ResumeInterval until the endpoint is back.</summary>
public sealed class WasapiRenderSink : IAudioRenderSink
{
    public static readonly TimeSpan ResumeInterval = TimeSpan.FromSeconds(2);
    readonly object _lock = new();
    readonly string? _requestedId;
    WasapiOut? _out;
    BufferedWaveProvider? _buffer;
    Timer? _retry;
    bool _wantRunning, _disposed;

    public WasapiRenderSink(string? endpointId)
    {
        _requestedId = endpointId;
        using var d = AudioDevices.Open(endpointId);
        EndpointId = d.ID;
    }

    public string EndpointId { get; }
    public event Action<Exception?>? DeviceLost;
    public event Action? Resumed;

    public void Start()
    {
        lock (_lock) { _wantRunning = true; StartOutput(); }
    }

    void StartOutput()
    {
        using var dev = AudioDevices.Open(_requestedId);
        var buffer = new BufferedWaveProvider(new WaveFormat(AudioFormat.SampleRate, 16, AudioFormat.Channels), TimeSpan.FromMilliseconds(200))
        { DiscardOnBufferOverflow = true };
        var o = new WasapiOut(dev, AudioClientShareMode.Shared, true, 40);
        o.PlaybackStopped += OnStopped;
        o.Init(buffer);
        (_out, _buffer) = (o, buffer);
        o.Play();
    }

    void StopOutput()
    {
        var o = _out; (_out, _buffer) = (null, null);
        if (o == null) return;
        o.PlaybackStopped -= OnStopped;
        try { o.Stop(); } catch (System.Runtime.InteropServices.COMException) { /* device already gone */ }
        o.Dispose();
    }

    public void Write(short[] frame)
    {
        var bytes = new byte[frame.Length * 2];
        Buffer.BlockCopy(frame, 0, bytes, 0, bytes.Length);
        lock (_lock) _buffer?.AddSamples(bytes, 0, bytes.Length); // dropped while the device is lost
    }

    void OnStopped(object? sender, StoppedEventArgs e)
    {
        lock (_lock)
        {
            if (_disposed || sender != _out) return;
            StopOutput();
            if (!_wantRunning) return;
            DeviceLost?.Invoke(e.Exception);
            _retry = new Timer(_ => TryResume(), null, ResumeInterval, ResumeInterval);
        }
    }

    void TryResume()
    {
        lock (_lock)
        {
            if (_disposed || !_wantRunning) return;
            try { StartOutput(); }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or ArgumentException or InvalidOperationException)
            {
                StopOutput();
                return;
            }
            _retry?.Dispose(); _retry = null;
            Resumed?.Invoke();
        }
    }

    public void Dispose()
    {
        lock (_lock) { _disposed = true; _wantRunning = false; _retry?.Dispose(); _retry = null; StopOutput(); }
    }
}
