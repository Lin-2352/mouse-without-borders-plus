using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MwbPlus.Audio;

/// <summary>A native mwbplus_native call failed; <see cref="Code"/> is the negative status it returned.</summary>
public sealed class NativeOpusException(string op, int code) : Exception($"native opus {op} failed with status {code}")
{
    public int Code { get; } = code;
}

/// <summary>P/Invoke layer for the Rust cdylib (src/rust/mwbplus-native). Opt-in only; see <see cref="OpusBackend"/>.</summary>
internal static unsafe partial class NativeOpus
{
    const string Lib = "mwbplus_native";

    static NativeOpus() =>
        NativeLibrary.SetDllImportResolver(typeof(NativeOpus).Assembly,
            (name, _, _) => name == Lib ? NativeLibrary.Load(Locate()) : IntPtr.Zero);

    /// <summary>Full path of the DLL: explicit path, else MWBPLUS_NATIVE_DLL, else next to the app. Throws, never falls back.</summary>
    internal static string Locate(string? path = null)
    {
        path ??= Environment.GetEnvironmentVariable("MWBPLUS_NATIVE_DLL");
        path = string.IsNullOrEmpty(path)
            ? Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "mwbplus_native.dll" : OperatingSystem.IsMacOS() ? "libmwbplus_native.dylib" : "libmwbplus_native.so")
            : path;
        if (!File.Exists(path))
            throw new DllNotFoundException($"MWBPLUS_OPUS=native (or OpusBackend.Native) was selected but '{path}' does not exist. Build it: cd src/rust && cargo build --release -p mwbplus-native (set CMAKE_GENERATOR=Ninja), or set MWBPLUS_NATIVE_DLL.");
        return path;
    }

    [LibraryImport(Lib)] internal static partial int mwb_noop();
    [LibraryImport(Lib)] internal static partial int mwb_opus_enc_new(int bitrate, int lossPct, out IntPtr h);
    [LibraryImport(Lib)] internal static partial int mwb_opus_encode(IntPtr h, short* pcm, nuint n, byte* o, nuint cap, out nuint written);
    [LibraryImport(Lib)] internal static partial int mwb_opus_enc_free(IntPtr h);
    [LibraryImport(Lib)] internal static partial int mwb_opus_dec_new(out IntPtr h);
    [LibraryImport(Lib)] internal static partial int mwb_opus_decode(IntPtr h, byte* pkt, nuint len, int fec, short* pcm, nuint cap);
    [LibraryImport(Lib)] internal static partial int mwb_opus_dec_free(IntPtr h);

    static void Check(string op, int rc) { if (rc < 0) throw new NativeOpusException(op, rc); }

    internal sealed class Encoder : SafeHandleZeroOrMinusOneIsInvalid
    {
        Encoder() : base(true) { }

        internal static Encoder Create(int bitrate, int lossPct)
        {
            Locate();
            Check("enc_new", mwb_opus_enc_new(bitrate, lossPct, out var h));
            var e = new Encoder(); e.SetHandle(h); return e;
        }

        protected override bool ReleaseHandle() => mwb_opus_enc_free(handle) == 0;

        internal byte[] Encode(ReadOnlySpan<short> pcm)
        {
            Span<byte> buf = stackalloc byte[AudioFormat.MaxPacket];
            nuint written;
            bool added = false;
            DangerousAddRef(ref added); // throws ObjectDisposedException once disposed
            try
            {
                fixed (short* p = pcm) fixed (byte* o = buf)
                    Check("encode", mwb_opus_encode(handle, p, (nuint)pcm.Length, o, (nuint)buf.Length, out written));
            }
            finally { DangerousRelease(); }
            return buf[..(int)written].ToArray();
        }
    }

    internal sealed class Decoder : SafeHandleZeroOrMinusOneIsInvalid
    {
        Decoder() : base(true) { }

        internal static Decoder Create()
        {
            Locate();
            Check("dec_new", mwb_opus_dec_new(out var h));
            var d = new Decoder(); d.SetHandle(h); return d;
        }

        protected override bool ReleaseHandle() => mwb_opus_dec_free(handle) == 0;

        /// <summary>Empty packet = loss concealment. Returns samples per channel.</summary>
        internal int Decode(ReadOnlySpan<byte> packet, bool fec, Span<short> pcm)
        {
            int n;
            bool added = false;
            DangerousAddRef(ref added);
            try
            {
                fixed (byte* k = packet) fixed (short* p = pcm)
                    n = mwb_opus_decode(handle, k, (nuint)packet.Length, fec ? 1 : 0, p, (nuint)pcm.Length);
            }
            finally { DangerousRelease(); }
            // Same exception type the managed decoder uses for bad packets.
            if (n < 0) throw new InvalidDataException($"native opus decode failed with status {n}", new NativeOpusException("decode", n));
            return n;
        }
    }
}
