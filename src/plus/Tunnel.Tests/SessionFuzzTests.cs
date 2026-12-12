using System.Security.Cryptography;
using System.Threading.Channels;
using MwbPlus.Audio;
using MwbPlus.AudioApp;
using Xunit;

namespace MwbPlus.Tunnel.Tests;

/// <summary>Drives one TunnelSession directly, with the test playing the authenticated peer.</summary>
public class SessionFuzzTests
{
    static readonly byte[] SaltA = RandomNumberGenerator.GetBytes(16), SaltB = RandomNumberGenerator.GetBytes(16);

    [Fact]
    public async Task MalformedAndHostileFramesNeverCrashAndTheSessionStillWorks()
    {
        using var e = new EchoServer();
        var outbox = Channel.CreateUnbounded<byte[]>();
        var log = new List<string>();
        await using var s = new TunnelSession(Rig.Options("127.0.0.2", [e.Port]), new HandshakeResult(SaltA, SaltB, true),
            (m, _) => { outbox.Writer.TryWrite(m.ToArray()); return Task.CompletedTask; }, m => { lock (log) log.Add(m); });
        var (peerSeal, peerOpen) = TunnelSession.CreateCrypto(Rig.Key, new HandshakeResult(SaltB, SaltA, false));
        using var _1 = peerSeal; using var _2 = peerOpen;

        s.Process(peerSeal.Seal(FrameType.Control, 0, Mux.Ready(false)));
        Assert.True(s.Verified);

        var rnd = new Random(42);
        int unlisted = e.Port == 1 ? 2 : e.Port - 1;
        for (int i = 0; i < 5000; i++)
        {
            byte[] wire = (i % 8) switch
            {
                0 => Bytes(rnd, rnd.Next(0, 1500)),                                                            // raw garbage
                1 => peerSeal.Seal(FrameType.Control, 0, Bytes(rnd, rnd.Next(0, Mux.MaxData + Mux.HeaderSize))), // authentic, random mux
                2 => peerSeal.Seal(FrameType.Audio, 0, Mux.Ready(true)),                                       // wrong frame type
                3 => peerSeal.Seal(FrameType.Control, 0, Mux.Open((uint)rnd.Next(0, 1 << 20) * 2, (ushort)e.Port)), // wrong parity (ours)
                4 => peerSeal.Seal(FrameType.Control, 0, Mux.Open((uint)rnd.Next(0, 1 << 20) * 2 + 1, (ushort)unlisted)), // port not offered
                5 => peerSeal.Seal(FrameType.Control, 0, Mux.Data((uint)rnd.Next(1 << 21, 1 << 28) | 1, Bytes(rnd, 100))), // never-opened stream
                6 => peerSeal.Seal(FrameType.Control, 0, Mux.Credit((uint)rnd.Next(), (uint)rnd.Next(1, int.MaxValue))),
                _ => Flip(rnd, peerSeal.Seal(FrameType.Control, 0, Mux.Reset((uint)rnd.Next()))),                // tampered
            };
            s.Process(wire);
        }
        Assert.False(s.Faulted);
        Assert.True(s.BadFrames > 1000, $"bad={s.BadFrames}");
        Assert.True(s.AuthFailures > 0);
        Assert.Equal(0, s.ActiveStreams);
        Assert.Equal(0, e.Accepted);

        const uint id = 0x7FFFFFF1;  // above every id the fuzz used, peer (odd) parity
        s.Process(peerSeal.Seal(FrameType.Control, 0, Mux.Open(id, (ushort)e.Port)));
        s.Process(peerSeal.Seal(FrameType.Control, 0, Mux.Data(id, Net.Ascii("ping"))));
        s.Process(peerSeal.Seal(FrameType.Control, 0, Mux.Close(id)));

        var echoed = new List<byte>();
        bool closed = false;
        using var cts = new CancellationTokenSource(10000);
        while (!closed)
        {
            var w = await outbox.Reader.ReadAsync(cts.Token);
            if (peerOpen.TryOpen(w, out var f) != OpenResult.Ok || !Mux.TryDecode(f.Payload.Span, out var m) || m.StreamId != id) continue;
            if (m.Op == MuxOp.Data) echoed.AddRange(m.Body.ToArray());
            closed = m.Op == MuxOp.Close;
        }
        Assert.Equal(Net.Ascii("ping"), echoed.ToArray());
    }

    [Fact]
    public async Task LowPriorityFrameGetsThroughContinuousHighPriorityTraffic()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outbox = Channel.CreateUnbounded<byte[]>();
        // The first send blocks until the queue holds far more high-priority frames than the writer can send at once
        // (a link slower than the input traffic); pacing is lifted so a failure reports the count instead of timing out.
        await using var s = new TunnelSession(Rig.Options("127.0.0.2", [1]) with { ReadyInterval = TimeSpan.Zero, SendRatePerSecond = 1e6, SendBurst = 1e6 }, new HandshakeResult(SaltA, SaltB, true),
            async (m, ct) => { outbox.Writer.TryWrite(m.ToArray()); await gate.Task.WaitAsync(ct); }, _ => { });
        var (peerSeal, peerOpen) = TunnelSession.CreateCrypto(Rig.Key, new HandshakeResult(SaltB, SaltA, false));
        using var _1 = peerSeal; using var _2 = peerOpen;

        for (int i = 0; i < 400; i++)
        {
            if (i == 200) s.Process(peerSeal.Seal(FrameType.Control, 0, Mux.Open(0x7FFFFFF1, 2))); // port not offered: Reset, low priority
            s.Process(peerSeal.Seal(FrameType.Control, 0, Mux.Ready(false)));                     // each answered by Ready(true), high priority
        }
        gate.SetResult();

        using var cts = new CancellationTokenSource(10000);
        for (int sentBefore = 0; ; sentBefore++)
        {
            var w = await outbox.Reader.ReadAsync(cts.Token);
            Assert.Equal(OpenResult.Ok, peerOpen.TryOpen(w, out var f));
            Assert.True(Mux.TryDecode(f.Payload.Span, out var m));
            if (m.Op != MuxOp.Reset) continue;
            Assert.True(sentBefore <= 8, $"Reset waited behind {sentBefore} high-priority frames");
            return;
        }
    }

    [Fact]
    public async Task WrongKeyFaultsAnUnverifiedSession()
    {
        await using var s = new TunnelSession(Rig.Options("127.0.0.2", [1]), new HandshakeResult(SaltA, SaltB, true),
            (_, _) => Task.CompletedTask, _ => { });
        var (wrongSeal, _) = TunnelSession.CreateCrypto("ZZZZZZZZZZZZZZZZ", new HandshakeResult(SaltB, SaltA, false));
        for (int i = 0; i < 3; i++) s.Process(wrongSeal.Seal(FrameType.Control, 0, Mux.Ready(false)));
        Assert.False(s.Verified);
        Assert.True(s.Faulted);
        Assert.Contains("AUTH-FAIL", s.FaultReason);
    }

    [Fact]
    public async Task AuthenticPeerFloodOfReadyZeroAndRefusedOpensCannotGrowTheSendQueue()
    {
        var o = Rig.Options("127.0.0.2", [1]) with { SendRatePerSecond = 1, SendBurst = 1 }; // writer far slower than the flood
        await using var s = new TunnelSession(o, new HandshakeResult(SaltA, SaltB, true), (_, _) => Task.CompletedTask, _ => { });
        var (peerSeal, peerOpen) = TunnelSession.CreateCrypto(Rig.Key, new HandshakeResult(SaltB, SaltA, false));
        using var _1 = peerSeal; using var _2 = peerOpen;
        s.Process(peerSeal.Seal(FrameType.Control, 0, Mux.Ready(false)));
        Assert.True(s.Verified);

        for (uint i = 0; i < 5000; i++)
        {
            s.Process(peerSeal.Seal(FrameType.Control, 0, Mux.Ready(false)));
            s.Process(peerSeal.Seal(FrameType.Control, 0, Mux.Open(2 * i + 1, 2))); // port 2 is not offered: refused with a Reset
        }
        Assert.False(s.Faulted);
        Assert.True(s.QueuedFrames < 400, $"queued={s.QueuedFrames}");
    }

    static byte[] Bytes(Random r, int n) { var b = new byte[n]; r.NextBytes(b); return b; }
    static byte[] Flip(Random r, byte[] b) { b[r.Next(b.Length)] ^= (byte)(1 << r.Next(8)); return b; }
}
