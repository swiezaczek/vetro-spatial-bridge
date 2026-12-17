using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SpatialBridge
{
    internal interface IOpus512Encoder : IDisposable
    {
        int PreSkipSamples { get; }
        int BitrateBps { get; }
        string BackendName { get; }
        byte[][] EncodeFrame512(ReadOnlySpan<short> pcmInterleavedIamf8Ch);
        byte[][] EncodeFrame714(ReadOnlySpan<short> pcmInterleavedIamf12Ch);
    }

    internal sealed record OpusPreflightResult(
        bool OpusAvailable,
        string? OpusLibraryPath,
        string? OpusVersion,
        int LookaheadSamples,
        int TrialSubstreams,
        int TrialEncodedBytes,
        string? OpusError);

    /// <summary>
    /// SafeHandle + DllImport P/Invoke wrapper for Samsung Tizen 9+ system /usr/lib/libopus.so.0
    /// (opus_multistream_encoder_* and opus_multistream_decoder_* for 5.1.2: 5 substreams = 3 coupled + 2 mono).
    /// Zero bundled native binaries: 0 KB added to .vplugin.
    /// </summary>
    internal static unsafe class NativeOpus
    {
        public const int SampleRate = 48000;
        public const int FrameSamples = 960; // 20 ms @ 48 kHz
        public const int Channels512 = 8;
        public const int Streams512 = 5;
        public const int CoupledStreams512 = 3; // FL+FR, SL+SR, TFL+TFR (or BL+BR); mono: FC, LFE
        public const int Channels714 = 12;
        public const int Streams714 = 7;
        public const int CoupledStreams714 = 5; // FL+FR, SL+SR, BL+BR, TFL+TFR, TBL+TBR; mono: FC, LFE

        public const int OPUS_OK = 0;
        public const int OPUS_APPLICATION_AUDIO = 2049;
        public const int OPUS_SET_BITRATE_REQUEST = 4002;
        public const int OPUS_GET_BITRATE_REQUEST = 4003;
        public const int OPUS_SET_VBR_REQUEST = 4006;
        public const int OPUS_SET_COMPLEXITY_REQUEST = 4010;
        public const int OPUS_SET_SIGNAL_REQUEST = 4024;
        public const int OPUS_GET_LOOKAHEAD_REQUEST = 4027;
        public const int OPUS_SIGNAL_MUSIC = 3002;

        // IAMF 5.1.2 / 7.1.0 channel order (8 ch) and IAMF 7.1.4 channel order (12 ch)
        public static readonly byte[] IdentityMapping512 = { 0, 1, 2, 3, 4, 5, 6, 7 };
        public static readonly byte[] IdentityMapping714 = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 };

        private const string LogicalLibName = "opus";
        private static string? _resolvedPath;

        public static int ComputeBitrate714Bps(int bitrate512Bps) =>
            Math.Clamp((int)((long)bitrate512Bps * Streams714 / Streams512), 256_000, 1_280_000);

        internal sealed class OpusMSEncoderHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            private OpusMSEncoderHandle() : base(ownsHandle: true) { }

            protected override bool ReleaseHandle()
            {
                opus_multistream_encoder_destroy(handle);
                return true;
            }
        }

        internal sealed class OpusMSDecoderHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            private OpusMSDecoderHandle() : base(ownsHandle: true) { }

            protected override bool ReleaseHandle()
            {
                opus_multistream_decoder_destroy(handle);
                return true;
            }
        }

        [DllImport(LogicalLibName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern IntPtr opus_get_version_string();

        [DllImport(LogicalLibName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern OpusMSEncoderHandle opus_multistream_encoder_create(
            int fs,
            int channels,
            int streams,
            int coupledStreams,
            [In] byte[] mapping,
            int application,
            out int error);

        [DllImport(LogicalLibName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int opus_multistream_encode(
            OpusMSEncoderHandle st,
            short* pcm,
            int frameSize,
            byte* data,
            int maxDataBytes);

        // Variadic C CTL overloads with integer / int* arguments (ABI-compatible on ARMv7 AAPCS, aarch64 AAPCS64, x86_64 SysV & Win64)
        [DllImport(LogicalLibName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, EntryPoint = "opus_multistream_encoder_ctl")]
        private static extern int opus_multistream_encoder_ctl_set_int(
            OpusMSEncoderHandle st,
            int request,
            int value);

        [DllImport(LogicalLibName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, EntryPoint = "opus_multistream_encoder_ctl")]
        private static extern int opus_multistream_encoder_ctl_get_int(
            OpusMSEncoderHandle st,
            int request,
            out int value);

        [DllImport(LogicalLibName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void opus_multistream_encoder_destroy(IntPtr st);

        [DllImport(LogicalLibName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern OpusMSDecoderHandle opus_multistream_decoder_create(
            int fs,
            int channels,
            int streams,
            int coupledStreams,
            [In] byte[] mapping,
            out int error);

        [DllImport(LogicalLibName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int opus_multistream_decode(
            OpusMSDecoderHandle st,
            byte* data,
            int len,
            short* pcm,
            int frameSize,
            int decodeFec);

        [DllImport(LogicalLibName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void opus_multistream_decoder_destroy(IntPtr st);

        public static void EnsureResolver()
        {
            NativeGstAudioDecoder.EnsureSharedResolverRegistered();
        }

        internal static void RecordResolvedPath(string path) => _resolvedPath = path;

        private static string[] GetCandidatePaths()
        {
            string? envPath = Environment.GetEnvironmentVariable("VETRO_OPUS_LIB");
            if (Compat.IsLinux())
            {
                return string.IsNullOrWhiteSpace(envPath)
                    ? new[] { "/usr/lib/libopus.so.0", "libopus.so.0", "/usr/lib/libopus.so", "libopus.so" }
                    : new[] { envPath!, "/usr/lib/libopus.so.0", "libopus.so.0", "/usr/lib/libopus.so" };
            }
            if (Compat.IsWindows())
            {
                return string.IsNullOrWhiteSpace(envPath)
                    ? new[] { "opus.dll", "libopus-0.dll", "libopus.dll" }
                    : new[] { envPath!, "opus.dll", "libopus-0.dll" };
            }
            return string.IsNullOrWhiteSpace(envPath)
                ? new[] { "libopus.0.dylib", "libopus.dylib" }
                : new[] { envPath!, "libopus.0.dylib" };
        }

        private static IntPtr ResolveOpusLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        {
            if (!string.Equals(libraryName, LogicalLibName, StringComparison.Ordinal))
                return IntPtr.Zero;

            foreach (string candidate in GetCandidatePaths())
            {
                if (NativeLibrary.TryLoad(candidate, assembly, searchPath, out IntPtr handle))
                {
                    _resolvedPath = candidate;
                    return handle;
                }
            }
            return IntPtr.Zero;
        }

        public static string? ResolvedLibraryPath => _resolvedPath;

        public static OpusPreflightResult Preflight(int bitrateKbps = 640)
        {
            EnsureResolver();
            bool linuxDefaultExists = Compat.IsLinux() && File.Exists("/usr/lib/libopus.so.0");
            try
            {
                IntPtr verPtr = opus_get_version_string();
                string version = verPtr != IntPtr.Zero
                    ? (Marshal.PtrToStringUTF8(verPtr) ?? "libopus")
                    : "libopus";

                using var enc = new NativeOpus512Encoder(bitrateKbps * 1000);
                short[] silence = new short[FrameSamples * Channels512];
                byte[][] subs = enc.EncodeFrame512(silence);
                int totalBytes = 0;
                for (int i = 0; i < subs.Length; i++) totalBytes += subs[i].Length;

                return new OpusPreflightResult(
                    OpusAvailable: true,
                    OpusLibraryPath: _resolvedPath ?? (linuxDefaultExists ? "/usr/lib/libopus.so.0" : LogicalLibName),
                    OpusVersion: version,
                    LookaheadSamples: enc.PreSkipSamples,
                    TrialSubstreams: subs.Length,
                    TrialEncodedBytes: totalBytes,
                    OpusError: null);
            }
            catch (DllNotFoundException ex)
            {
                string hint = Compat.IsLinux() && !linuxDefaultExists
                    ? "/usr/lib/libopus.so.0 not found on this TV (requires Tizen 9+ / S95H system libopus.so.0)."
                    : ex.Message;
                return new OpusPreflightResult(false, null, null, 0, 0, 0, hint);
            }
            catch (Exception ex)
            {
                return new OpusPreflightResult(false, _resolvedPath, null, 0, 0, 0, ex.Message);
            }
        }

        internal sealed class NativeOpus512Encoder : IOpus512Encoder
        {
            private readonly OpusMSEncoderHandle _handle;
            private OpusMSEncoderHandle? _handle714;
            private readonly int _complexity;
            private readonly byte[] _scratch = new byte[24576];
            private bool _disposed;

            public int PreSkipSamples { get; }
            public int BitrateBps { get; }
            public string BackendName => "native-libopus-multistream";

            public NativeOpus512Encoder(int bitrateBps = 640_000, int complexity = 3)
            {
                EnsureResolver();
                BitrateBps = Math.Clamp(bitrateBps, 192_000, 1_024_000);
                _complexity = Math.Clamp(complexity, 0, 10);

                _handle = opus_multistream_encoder_create(
                    SampleRate,
                    Channels512,
                    Streams512,
                    CoupledStreams512,
                    IdentityMapping512,
                    OPUS_APPLICATION_AUDIO,
                    out int err);

                if (err != OPUS_OK || _handle.IsInvalid)
                {
                    _handle.Dispose();
                    throw new InvalidOperationException($"opus_multistream_encoder_create(5.1.2) failed with error {err}");
                }

                ConfigureEncoder(_handle, BitrateBps, _complexity);

                int lookahead = 312;
                if (opus_multistream_encoder_ctl_get_int(_handle, OPUS_GET_LOOKAHEAD_REQUEST, out int queried) == OPUS_OK && queried > 0 && queried < 4800)
                {
                    lookahead = queried;
                }
                PreSkipSamples = lookahead;
            }

            private static void ConfigureEncoder(OpusMSEncoderHandle h, int bitrateBps, int complexity)
            {
                int rc = opus_multistream_encoder_ctl_set_int(h, OPUS_SET_BITRATE_REQUEST, bitrateBps);
                if (rc != OPUS_OK)
                    throw new InvalidOperationException($"OPUS_SET_BITRATE({bitrateBps}) failed with error {rc}");

                opus_multistream_encoder_ctl_set_int(h, OPUS_SET_VBR_REQUEST, 1);
                opus_multistream_encoder_ctl_set_int(h, OPUS_SET_COMPLEXITY_REQUEST, complexity);
                opus_multistream_encoder_ctl_set_int(h, OPUS_SET_SIGNAL_REQUEST, OPUS_SIGNAL_MUSIC);
            }

            private OpusMSEncoderHandle EnsureHandle714()
            {
                if (_handle714 != null) return _handle714;
                var h = opus_multistream_encoder_create(
                    SampleRate,
                    Channels714,
                    Streams714,
                    CoupledStreams714,
                    IdentityMapping714,
                    OPUS_APPLICATION_AUDIO,
                    out int err);
                if (err != OPUS_OK || h.IsInvalid)
                {
                    h.Dispose();
                    throw new InvalidOperationException($"opus_multistream_encoder_create(7.1.4) failed with error {err}");
                }
                ConfigureEncoder(h, ComputeBitrate714Bps(BitrateBps), _complexity);
                _handle714 = h;
                return h;
            }

            public byte[][] EncodeFrame512(ReadOnlySpan<short> pcmInterleavedIamf8Ch)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(NativeOpus512Encoder));
                if (pcmInterleavedIamf8Ch.Length < FrameSamples * Channels512)
                    throw new ArgumentException("Expected at least 960 * 8 interleaved PCM samples.", nameof(pcmInterleavedIamf8Ch));

                int encoded;
                fixed (short* pPcm = pcmInterleavedIamf8Ch)
                fixed (byte* pOut = _scratch)
                {
                    encoded = opus_multistream_encode(_handle, pPcm, FrameSamples, pOut, _scratch.Length);
                }

                if (encoded < 0)
                    throw new InvalidOperationException($"opus_multistream_encode failed with error {encoded}");

                return OpusMultistreamSplitter.Split(_scratch.AsSpan(0, encoded), Streams512);
            }

            public byte[][] EncodeFrame714(ReadOnlySpan<short> pcmInterleavedIamf12Ch)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(NativeOpus512Encoder));
                if (pcmInterleavedIamf12Ch.Length < FrameSamples * Channels714)
                    throw new ArgumentException("Expected at least 960 * 12 interleaved PCM samples.", nameof(pcmInterleavedIamf12Ch));

                var h714 = EnsureHandle714();
                int encoded;
                fixed (short* pPcm = pcmInterleavedIamf12Ch)
                fixed (byte* pOut = _scratch)
                {
                    encoded = opus_multistream_encode(h714, pPcm, FrameSamples, pOut, _scratch.Length);
                }

                if (encoded < 0)
                    throw new InvalidOperationException($"opus_multistream_encode(7.1.4) failed with error {encoded}");

                return OpusMultistreamSplitter.Split(_scratch.AsSpan(0, encoded), Streams714);
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _handle714?.Dispose();
                _handle714 = null;
                _handle.Dispose();
            }
        }

        internal sealed class NativeOpusDecoder : IDisposable
        {
            private readonly OpusMSDecoderHandle _handle;
            private bool _disposed;

            public int Channels { get; }

            public NativeOpusDecoder(int channels, int streams, int coupledStreams, byte[] mapping)
            {
                EnsureResolver();
                Channels = channels;
                _handle = opus_multistream_decoder_create(SampleRate, channels, streams, coupledStreams, mapping, out int err);
                if (err != OPUS_OK || _handle.IsInvalid)
                {
                    _handle.Dispose();
                    throw new InvalidOperationException($"opus_multistream_decoder_create failed with error {err}");
                }
            }

            public int Decode(ReadOnlySpan<byte> packet, Span<short> pcmOut, int maxFrameSamples = 5760)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(NativeOpusDecoder));
                if (pcmOut.Length < maxFrameSamples * Channels)
                    throw new ArgumentException("PCM output span too small.", nameof(pcmOut));

                fixed (byte* pData = packet)
                fixed (short* pPcm = pcmOut)
                {
                    int decoded = opus_multistream_decode(_handle, pData, packet.Length, pPcm, maxFrameSamples, 0);
                    if (decoded < 0)
                        throw new InvalidOperationException($"opus_multistream_decode failed with error {decoded}");
                    return decoded;
                }
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _handle.Dispose();
            }
        }
    }

    /// <summary>
    /// Deterministic RFC 6716 20 ms CELT silence encoder used ONLY for explicit offline unit tests
    /// on development hosts without /usr/lib/libopus.so.0. Never used silently for live TV streams.
    /// </summary>
    internal sealed class OfflineSilenceOpus512Encoder : IOpus512Encoder
    {
        private static readonly byte[] StereoSilence = { 0xFC, 0xFF, 0xFE };
        private static readonly byte[] MonoSilence = { 0xF8, 0xFF, 0xFE };

        public int PreSkipSamples => 312;
        public int BitrateBps { get; }
        public string BackendName => "offline-rfc6716-silence-stub";

        public OfflineSilenceOpus512Encoder(int bitrateBps = 640_000)
        {
            BitrateBps = bitrateBps;
        }

        public byte[][] EncodeFrame512(ReadOnlySpan<short> pcmInterleavedIamf8Ch)
        {
            return new[]
            {
                (byte[])StereoSilence.Clone(),
                (byte[])StereoSilence.Clone(),
                (byte[])StereoSilence.Clone(),
                (byte[])MonoSilence.Clone(),
                (byte[])MonoSilence.Clone()
            };
        }

        public byte[][] EncodeFrame714(ReadOnlySpan<short> pcmInterleavedIamf12Ch)
        {
            return new[]
            {
                (byte[])StereoSilence.Clone(),
                (byte[])StereoSilence.Clone(),
                (byte[])StereoSilence.Clone(),
                (byte[])StereoSilence.Clone(),
                (byte[])StereoSilence.Clone(),
                (byte[])MonoSilence.Clone(),
                (byte[])MonoSilence.Clone()
            };
        }

        public void Dispose() { }
    }
}
