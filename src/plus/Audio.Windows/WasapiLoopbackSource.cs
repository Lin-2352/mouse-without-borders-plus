using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MwbPlus.Audio.Windows;

/// <summary>Captures what a render endpoint is playing (WASAPI loopback) as 48 kHz stereo 10 ms frames.
/// Loopback delivers nothing while the endpoint is silent; a SilenceFiller then emits silent frames every 10 ms.
/// If the device disappears, DeviceLost is raised and capture is retried every ResumeInterval until it returns.</summary>
public sealed class WasapiLoopbackSource : IAudioCaptureSource
{
    public static readonly TimeSpan ResumeInterval = TimeSpan.FromSeconds(2);
    readonly object _lock = new();
    readonly string? _requestedId;
    WasapiLoopbackCapture? _cap;
    BufferedWaveProvider? _buffer;
    ISampleProvider? _pipe;
    Timer? _retry, _silenceTimer;
    readonly SilenceFiller _silence;
    bool _wantRunning, _disposed;

    /// <param name="endpointId">Render endpoint to loop back, or null for the default render device.</param>
    public WasapiLoopbackSource(string? endpointId)
    {
        _requestedId = endpointId;
        _silence = new SilenceFiller(new SystemClock(), f => FrameAvailable?.Invoke(f));
        using var d = AudioDevices.Open(endpointId);
        EndpointId = d.ID;
    }

    public string EndpointId { get; }
    public event Action<short[]>? FrameAvailable;
    public event Action<Exception?>? DeviceLost;
    public event Action? Resumed;

    public void Start()
    {
        lock (_lock)
        {
            _wantRunning = true; StartCapture();
            _silence.NoteRealFrame();   // restart the idle clock
            _silenceTimer ??= new Timer(_ => { lock (_lock) { if (_wantRunning && !_disposed) _silence.Tick(); } }, null, 10, 10);
        }
    }

    public void Stop()
    {
        lock (_lock) { _wantRunning = false; _retry?.Dispose(); _retry = null; _silenceTimer?.Dispose(); _silenceTimer = null; StopCapture(); }
    }

    void StartCapture()
    {
        using var dev = AudioDevices.Open(_requestedId);
        var cap = new WasapiLoopbackCapture(dev);
        var buffer = new BufferedWaveProvider(cap.WaveFormat) { ReadFully = false, DiscardOnBufferOverflow = true };
        ISampleProvider s = buffer.ToSampleProvider();
        if (s.WaveFormat.Channels == 1) s = new MonoToStereoSampleProvider(s);
        else if (s.WaveFormat.Channels > 2)
        {
            var mux = new MultiplexingSampleProvider([s], 2);
            mux.ConnectInputToOutput(0, 0); mux.ConnectInputToOutput(1, 1);
            s = mux;
        }
        if (s.WaveFormat.SampleRate != AudioFormat.SampleRate) s = new WdlResamplingSampleProvider(s, AudioFormat.SampleRate);
        cap.DataAvailable += OnData;
        cap.RecordingStopped += OnStopped;
        (_cap, _buffer, _pipe) = (cap, buffer, s);
        cap.StartRecording();
    }

    void StopCapture()
    {
        var cap = _cap; _cap = null;
        if (cap == null) return;
        cap.DataAvailable -= OnData;
        cap.RecordingStopped -= OnStopped;
        try { cap.StopRecording(); } catch (System.Runtime.InteropServices.COMException) { /* device already gone */ }
        cap.Dispose();
    }

    readonly float[] _floats = new float[AudioFormat.FrameSamples];

    void OnData(object? sender, WaveInEventArgs e)
    {
        lock (_lock)
        {
            if (_buffer == null || _pipe == null || sender != _cap) return;
            _buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
            while (_pipe.Read(_floats, 0, _floats.Length) == _floats.Length)
            {
                var frame = new short[_floats.Length];
                for (int i = 0; i < frame.Length; i++) frame[i] = (short)Math.Clamp(_floats[i] * 32767f, short.MinValue, short.MaxValue);
                _silence.NoteRealFrame();
                FrameAvailable?.Invoke(frame);
            }
        }
    }

    void OnStopped(object? sender, StoppedEventArgs e)
    {
        lock (_lock)
        {
            if (_disposed || sender != _cap) return;   // ignore stops we caused
            StopCapture();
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
            try { StartCapture(); }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or ArgumentException or InvalidOperationException)
            {
                StopCapture();
                return; // device still absent; the timer retries
            }
            _retry?.Dispose(); _retry = null;
            Resumed?.Invoke();
        }
    }

    public void Dispose()
    {
        lock (_lock) { _disposed = true; }
        Stop();
    }
}
