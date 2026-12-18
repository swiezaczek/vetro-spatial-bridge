using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using VetroDcaXll;

namespace SpatialBridge
{
    internal interface IAudioFrameDecoder : IDisposable
    {
        string BackendName { get; }
        string CodecName { get; }
        int Channels { get; }
        int SampleRate { get; }
        bool IsSynchronous { get; }
        void DecodePacket(ReadOnlySpan<byte> compressedPacket, List<short> interleavedS16Out, out int outChannels, out int outSampleRate);
        void Flush(List<short> interleavedS16Out, out int outChannels, out int outSampleRate);
    }

    internal interface IAudioFrameDecoder24 : IAudioFrameDecoder
    {
        void DecodePacket24(ReadOnlySpan<byte> compressedPacket, List<int> interleavedS24Out, out int outChannels, out int outSampleRate);
        void Flush24(List<int> interleavedS24Out, out int outChannels, out int outSampleRate);
    }

    internal sealed record AudioDecoderPreflight(
        bool Phase15Available,
        string DecoderBackend,
        Dictionary<string, bool> Decoders,
        string? GStreamerVersion,
        string? LavcLibraryPath,
        string? Note,
        bool DtsXllXAvailable = true,
        bool TrueHdOamdAvailable = true,
        string RecommendedDtsBedArch = "none");

    internal sealed record BitstreamMetadata(
        bool AtmosDetected,
        bool DtsHdMaDetected,
        bool DtsXDetected,
        bool Eac3Detected,
        string? DtsXProfile = null);

    internal static class AudioBitstreamInspector
    {
        public static BitstreamMetadata Inspect(string canonicalCodec, ReadOnlySpan<byte> packet)
        {
            bool atmos = false, dtsHdMa = false, dtsX = false, eac3 = false;
            string? dtsXProfile = null;
            if (packet.Length < 4) return new BitstreamMetadata(false, false, false, false, null);

            if (canonicalCodec == "truehd" || canonicalCodec == "mlp")
            {
                // TrueHD major sync word: 0xF8 0x72 0x6F 0xBA (full packet scan, no 4096 B cap)
                // Byte +16 = (substreams:4 << 4) | (extended_substream_info:4); byte +17 = substream_info (non-zero on plain 5.1/7.1!).
                // Dolby Atmos carries a 4th substream (substreams >= 4) and/or non-zero extended_substream_info.
                int idx = Find4(packet, 0xF8, 0x72, 0x6F, 0xBA);
                if (idx >= 0 && idx + 16 < packet.Length)
                {
                    byte b16 = packet[idx + 16];
                    int substreams = (b16 >> 4) & 0x0F;
                    int extSubInfo = b16 & 0x0F;
                    if (substreams >= 4 || extSubInfo != 0)
                        atmos = true;
                }
            }
            else if (canonicalCodec == "dts")
            {
                // Full-packet ExssMiniParser + DtsSyncFramer + CRC-verified 0x02000850 / 0xF14000D0..D4 detection (NO 4096 B cap!)
                var dtsInfo = ExssMiniParser.InspectPacket(packet);
                dtsHdMa = dtsInfo.DtsHdMaDetected;
                dtsX = dtsInfo.DtsXDetected;
                dtsXProfile = ExssMiniParser.ProfileToString(dtsInfo.Profile);
            }
            else if (canonicalCodec == "eac3")
            {
                if (packet[0] == 0x0B && packet[1] == 0x77) eac3 = true;
            }

            return new BitstreamMetadata(atmos, dtsHdMa, dtsX, eac3, dtsXProfile);
        }

        private static int Find4(ReadOnlySpan<byte> buf, byte b0, byte b1, byte b2, byte b3)
        {
            int limit = buf.Length - 4;
            for (int i = 0; i <= limit; i++)
            {
                if (buf[i] == b0 && buf[i + 1] == b1 && buf[i + 2] == b2 && buf[i + 3] == b3)
                    return i;
            }
            return -1;
        }
    }

    internal static class AudioDecoderFactory
    {
        public static readonly string[] TrackedCodecs = { "truehd", "dts", "eac3", "ac3", "mlp", "flac", "aac", "opus" };

        public static string? NormalizeCodecName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = raw.Trim().ToUpperInvariant();
            if (s == "A_TRUEHD" || s == "MLPA" || s == "TRUEHD") return "truehd";
            if (s == "A_MLP" || s == "MLP") return "mlp";
            if (s == "A_DTS" || s == "DTSC" || s == "DTSH" || s == "DTSL" || s == "DTSE" || s == "DTSX" || s == "DTS" || s == "DCA") return "dts";
            if (s == "A_EAC3" || s == "EC-3" || s == "EAC3") return "eac3";
            if (s == "A_AC3" || s == "AC-3" || s == "AC3") return "ac3";
            if (s == "A_FLAC" || s == "FLAC") return "flac";
            if (s.StartsWith("A_AAC", StringComparison.Ordinal) || s == "MP4A" || s == "AAC") return "aac";
            if (s == "A_OPUS" || s == "OPUS") return "opus";
            if (s == "A_PCM/INT/LIT" || s == "A_PCM/FLOAT/IEEE" || s == "LPCM" || s == "SOWT" || s == "TWOS" || s == "IN24" || s == "FL32") return "pcm";
            return null;
        }

        public static AudioDecoderPreflight Preflight()
        {
            var decoders = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (string c in TrackedCodecs) decoders[c] = false;

            // Check native Opus first
            bool opusOk = NativeOpus.Preflight().OpusAvailable;
            decoders["opus"] = opusOk;

            // Tier 1: GStreamer 1.0 + libgstapp + libgstffmpeg (proven on Samsung S95H: ffdec_truehd, ffdec_dca, ffdec_eac3, ffdec_ac3)
            var gstProbe = NativeGstAudioDecoder.Probe();
            if (gstProbe.Available)
            {
                foreach (var kv in gstProbe.Codecs)
                {
                    if (kv.Value) decoders[kv.Key] = true;
                }
            }

            // Tier 2: Direct libavcodec.so.60 / libavcodec.so.55 (fills any missing codecs or acts as primary if libgstapp absent)
            var lavcProbe = NativeLavcAudioDecoder.Probe();
            if (lavcProbe.Available)
            {
                foreach (var kv in lavcProbe.Codecs)
                {
                    if (kv.Value) decoders[kv.Key] = true;
                }
            }

            // Managed zero-GC TrueHD + 4th-substream OAMD Atmos decoder (compiled in, always available!)
            decoders["truehd"] = true;
            decoders["mlp"] = true;

            bool phase15 = decoders["truehd"] || decoders["dts"] || decoders["eac3"] || decoders["ac3"];
            bool lavcHasDts = lavcProbe.Available && lavcProbe.Codecs.TryGetValue("dts", out bool ld2) && ld2;
            bool gstHasDts = gstProbe.Available && gstProbe.Codecs.TryGetValue("dts", out bool gd2) && gd2;
            string recommendedDtsBedArch = lavcHasDts
                ? "A1-lavc-s32p"
                : (gstHasDts ? "A2-gst-ffdec" : "none");

            string backend = gstProbe.Available && (gstProbe.Codecs.TryGetValue("truehd", out bool gt) && gt || gstHasDts)
                ? "gstreamer-ffdec+managed-oamd+xllx"
                : lavcProbe.Available && (lavcProbe.Codecs.TryGetValue("truehd", out bool lt) && lt || lavcHasDts)
                    ? lavcProbe.BackendLabel + "+managed-oamd+xllx"
                    : "managed-truehd-oamd+xllx";

            string? note = (gstHasDts || lavcHasDts)
                ? null
                : (Compat.IsLinux()
                    ? "Managed TrueHD+OAMD & VetroDcaXll ready; DTS 7.1 bed decoder (ffdec_dca/libavcodec) not detected."
                    : "Managed TrueHD+OAMD & VetroDcaXll ready on Windows host (use --allow-ffmpeg-cli for offline DTS/E-AC-3 dev tests).");

            return new AudioDecoderPreflight(phase15, backend, decoders, gstProbe.Version, lavcProbe.LibraryPath, note,
                DtsXllXAvailable: true, TrueHdOamdAvailable: true, RecommendedDtsBedArch: recommendedDtsBedArch);
        }

        public static IAudioFrameDecoder CreateForDtsBed(
            int hintedChannels,
            int hintedSampleRate,
            byte[]? codecPrivate,
            bool allowFfmpegCli = false)
        {
            string? forceArch = Environment.GetEnvironmentVariable("VETRO_DTS_BED_ARCH");
            bool preferA2 = string.Equals(forceArch, "A2", StringComparison.OrdinalIgnoreCase);

            // Arch A1 (Preferred when libavcodec exports dca + send_packet/receive_frame): synchronous 24-bit S32P!
            if (!preferA2 && NativeLavcAudioDecoder.CanDecode("dts"))
            {
                return new NativeLavcAudioDecoder("dts", hintedChannels, hintedSampleRate, codecPrivate);
            }

            // Arch A2 (Safe S95H fallback): proven GStreamer ffdec_dca (requests 24-bit S32LE with auto fallback to S16LE)
            if (NativeGstAudioDecoder.CanDecode("dts"))
            {
                return new NativeGstAudioDecoder("dts", hintedChannels, hintedSampleRate, codecPrivate, output24Bit: true);
            }

            // Offline dev/test harness: 24-bit S32LE FFmpeg CLI pipe for exact Q15 unfold verification
            if (allowFfmpegCli || string.Equals(Environment.GetEnvironmentVariable("VETRO_ALLOW_FFMPEG_CLI"), "1", StringComparison.Ordinal))
            {
                return new FfmpegCliAudioDecoder("dts", hintedChannels, hintedSampleRate, codecPrivate, output24Bit: true);
            }

            throw new UnsupportedAudioCodecException(
                "stream",
                "dts",
                hintedChannels,
                $"No DTS bed decoder available ({hintedChannels} ch). Checked libavcodec (Arch A1) and GStreamer ffdec_dca (Arch A2).");
        }

        public static IAudioFrameDecoder Create(
            string canonicalCodec,
            int hintedChannels,
            int hintedSampleRate,
            byte[]? codecPrivate,
            bool allowFfmpegCli = false)
        {
            if (canonicalCodec == "opus")
                return new OpusFrameDecoderAdapter(hintedChannels, codecPrivate);

            // Tier 1: GStreamer 1.0 zero-offset P/Invoke (primary on S95H Tizen 9)
            if (NativeGstAudioDecoder.CanDecode(canonicalCodec))
            {
                return new NativeGstAudioDecoder(canonicalCodec, hintedChannels, hintedSampleRate, codecPrivate);
            }

            // Tier 2: Direct libavcodec.so.60 / libavcodec.so.55 P/Invoke
            if (NativeLavcAudioDecoder.CanDecode(canonicalCodec))
            {
                return new NativeLavcAudioDecoder(canonicalCodec, hintedChannels, hintedSampleRate, codecPrivate);
            }

            // Tier 3: Optional ffmpeg CLI pipe (strictly for offline dev/test hosts where static ffmpeg exists)
            if (allowFfmpegCli || string.Equals(Environment.GetEnvironmentVariable("VETRO_ALLOW_FFMPEG_CLI"), "1", StringComparison.Ordinal))
            {
                return new FfmpegCliAudioDecoder(canonicalCodec, hintedChannels, hintedSampleRate, codecPrivate);
            }

            throw new UnsupportedAudioCodecException(
                "stream",
                canonicalCodec,
                hintedChannels,
                $"No native decoder available for '{canonicalCodec}' ({hintedChannels} ch). Checked GStreamer ffdec_* and system libavcodec.");
        }
    }

    /// <summary>
    /// Adapter wrapping NativeOpus.NativeOpusDecoder into IAudioFrameDecoder.
    /// </summary>
    internal sealed class OpusFrameDecoderAdapter : IAudioFrameDecoder
    {
        private readonly NativeOpus.NativeOpusDecoder _dec;
        private readonly short[] _buf;

        public string BackendName => "native-libopus";
        public string CodecName => "opus";
        public int Channels => _dec.Channels;
        public int SampleRate => 48000;
        public bool IsSynchronous => true;

        public OpusFrameDecoderAdapter(int channels, byte[]? codecPrivate)
        {
            int ch = Math.Clamp(channels, 1, 8);
            int streams = 1;
            int coupled = ch >= 2 ? 1 : 0;
            byte[] map = ch >= 2 ? new byte[] { 0, 1 } : new byte[] { 0 };
            if (codecPrivate != null && codecPrivate.Length >= 21 + ch
                && codecPrivate[0] == (byte)'O' && codecPrivate[1] == (byte)'p' && codecPrivate[2] == (byte)'u' && codecPrivate[3] == (byte)'s'
                && codecPrivate[18] != 0)
            {
                streams = codecPrivate[19];
                coupled = codecPrivate[20];
                map = new byte[ch];
                Buffer.BlockCopy(codecPrivate, 21, map, 0, ch);
            }
            _dec = new NativeOpus.NativeOpusDecoder(ch, streams, coupled, map);
            _buf = new short[5760 * ch];
        }

        public void DecodePacket(ReadOnlySpan<byte> compressedPacket, List<short> interleavedS16Out, out int outChannels, out int outSampleRate)
        {
            int samples = _dec.Decode(compressedPacket, _buf, 5760);
            int count = samples * _dec.Channels;
            for (int i = 0; i < count; i++) interleavedS16Out.Add(_buf[i]);
            outChannels = _dec.Channels;
            outSampleRate = 48000;
        }

        public void Flush(List<short> interleavedS16Out, out int outChannels, out int outSampleRate)
        {
            outChannels = _dec.Channels;
            outSampleRate = 48000;
        }

        public void Dispose() => _dec.Dispose();
    }

    /// <summary>
    /// Tier 1 Phase 1.5 Decoder: Zero-struct-offset P/Invoke to system GStreamer 1.0
    /// (/usr/lib/libgstreamer-1.0.so.0 + /usr/lib/libgstapp-1.0.so.0 + libgstffmpeg.so ffdec_*).
    /// Uses gst_buffer_fill / gst_buffer_extract + opaque pointers so 32-bit armv7l and 64-bit aarch64/x64
    /// require zero native struct field offsets.
    /// </summary>
    internal sealed unsafe class NativeGstAudioDecoder : IAudioFrameDecoder24
    {
        private const string GstLib = "gstreamer";
        private const string GstAppLib = "gstapp";
        private const string GlibLib = "glib";
        private const int GST_STATE_NULL = 1;
        private const int GST_STATE_PLAYING = 4;

        private static readonly object InitLock = new object();
        private static bool _resolverInstalled;
        private static bool _gstInitialized;
        private static bool _gstAvailable;
        private static string? _gstVersion;
        private static readonly Dictionary<string, bool> CachedFactories = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        private readonly IntPtr _pipeline;
        private readonly IntPtr _appsrc;
        private readonly IntPtr _appsink;
        private readonly bool _s32Mode;
        private bool _firstDrain = true;
        private byte[] _extractScratch = new byte[65536];
        private bool _disposed;

        public string BackendName => _s32Mode ? "gstreamer-ffdec-s32" : "gstreamer-ffdec";
        public string CodecName { get; }
        public int Channels { get; private set; }
        public int SampleRate { get; private set; }
        public bool IsSynchronous => false;

        [DllImport(GstLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int gst_init_check(IntPtr argc, IntPtr argv, IntPtr err);

        [DllImport(GstLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void gst_version(out uint major, out uint minor, out uint micro, out uint nano);

        [DllImport(GstLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern IntPtr gst_element_factory_find([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

        [DllImport(GstLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern IntPtr gst_parse_launch([MarshalAs(UnmanagedType.LPUTF8Str)] string pipelineDescription, out IntPtr error);

        [DllImport(GstLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern IntPtr gst_bin_get_by_name(IntPtr bin, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

        [DllImport(GstLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int gst_element_set_state(IntPtr element, int state);

        [DllImport(GstLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void gst_object_unref(IntPtr obj);

        [DllImport(GstLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void gst_mini_object_unref(IntPtr miniObj);

        [DllImport(GlibLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void g_error_free(IntPtr error);

        [DllImport(GstLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern IntPtr gst_buffer_new_allocate(IntPtr allocator, UIntPtr size, IntPtr allocParams);

        [DllImport(GstLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern UIntPtr gst_buffer_fill(IntPtr buffer, UIntPtr offset, void* src, UIntPtr size);

        [DllImport(GstLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern UIntPtr gst_buffer_get_size(IntPtr buffer);

        [DllImport(GstLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern UIntPtr gst_buffer_extract(IntPtr buffer, UIntPtr offset, void* dest, UIntPtr size);

        [DllImport(GstLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern IntPtr gst_sample_get_buffer(IntPtr sample);

        [DllImport(GstLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern IntPtr gst_sample_get_caps(IntPtr sample);

        [DllImport(GstLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern IntPtr gst_caps_get_structure(IntPtr caps, uint index);

        [DllImport(GstLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int gst_structure_get_int(IntPtr structure, [MarshalAs(UnmanagedType.LPUTF8Str)] string fieldname, out int value);

        [DllImport(GstAppLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int gst_app_src_push_buffer(IntPtr appsrc, IntPtr buffer);

        [DllImport(GstAppLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int gst_app_src_end_of_stream(IntPtr appsrc);

        [DllImport(GstAppLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern IntPtr gst_app_sink_try_pull_sample(IntPtr appsink, ulong timeoutNs);

        private static readonly Dictionary<string, (string Factory, string Caps)> CodecMap =
            new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase)
            {
                ["truehd"] = ("ffdec_truehd", "audio/x-true-hd"),
                ["mlp"] = ("ffdec_mlp", "audio/x-mlp"),
                ["dts"] = ("ffdec_dca", "audio/x-dts"),
                ["eac3"] = ("ffdec_eac3", "audio/x-eac3"),
                ["ac3"] = ("ffdec_ac3", "audio/x-ac3"),
                ["flac"] = ("ffdec_flac", "audio/x-flac"),
                ["aac"] = ("ffdec_aac", "audio/mpeg,mpegversion=4,stream-format=raw")
            };

        private static void EnsureInitialized()
        {
            lock (InitLock)
            {
                if (_gstInitialized) return;
                _gstInitialized = true;
                if (!_resolverInstalled)
                {
                    NativeLibrary.SetDllImportResolver(typeof(NativeGstAudioDecoder).Assembly, ResolveMultiNative);
                    _resolverInstalled = true;
                }

                try
                {
                    if (!Compat.IsLinux())
                    {
                        _gstAvailable = false;
                        return;
                    }
                    if (!NativeLibrary.TryLoad("/usr/lib/libgstreamer-1.0.so.0", out _) &&
                        !NativeLibrary.TryLoad("libgstreamer-1.0.so.0", out _))
                    {
                        _gstAvailable = false;
                        return;
                    }
                    if (!NativeLibrary.TryLoad("/usr/lib/libgstapp-1.0.so.0", out _) &&
                        !NativeLibrary.TryLoad("libgstapp-1.0.so.0", out _))
                    {
                        _gstAvailable = false;
                        return;
                    }
                    if (gst_init_check(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == 0)
                    {
                        _gstAvailable = false;
                        return;
                    }
                    gst_version(out uint maj, out uint min, out uint mic, out uint nano);
                    _gstVersion = $"{maj}.{min}.{mic}.{nano}";

                    bool hasCore = HasFactory("appsrc") && HasFactory("appsink") && HasFactory("audioconvert");
                    _gstAvailable = hasCore;
                    if (hasCore)
                    {
                        foreach (var kv in CodecMap)
                            CachedFactories[kv.Key] = HasFactory(kv.Value.Factory);
                    }
                }
                catch
                {
                    _gstAvailable = false;
                }
            }
        }

        private static bool HasFactory(string name)
        {
            IntPtr f = gst_element_factory_find(name);
            if (f == IntPtr.Zero) return false;
            gst_object_unref(f);
            return true;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint AvCodecVersionFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr AvCodecFindByNameFn([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

        internal static IntPtr ResolveMultiNative(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        {
            // Also handles "opus" & "lavc" & "lavu" because only ONE DllImportResolver can be registered per assembly!
            string[]? candidates = null;
            if (libraryName == "opus")
            {
                string? env = Environment.GetEnvironmentVariable("VETRO_OPUS_LIB");
                candidates = Compat.IsLinux()
                    ? (string.IsNullOrWhiteSpace(env) ? new[] { "/usr/lib/libopus.so.0", "libopus.so.0", "/usr/lib/libopus.so", "libopus.so" } : new[] { env!, "/usr/lib/libopus.so.0", "libopus.so.0" })
                    : (string.IsNullOrWhiteSpace(env) ? new[] { "opus.dll", "libopus-0.dll", "libopus.dll" } : new[] { env!, "opus.dll" });
            }
            else if (libraryName == GstLib)
            {
                candidates = new[] { "/usr/lib/libgstreamer-1.0.so.0", "libgstreamer-1.0.so.0", "/lib/libgstreamer-1.0.so.0" };
            }
            else if (libraryName == GstAppLib)
            {
                candidates = new[] { "/usr/lib/libgstapp-1.0.so.0", "libgstapp-1.0.so.0", "/lib/libgstapp-1.0.so.0" };
            }
            else if (libraryName == GlibLib)
            {
                candidates = new[] { "/usr/lib/libglib-2.0.so.0", "libglib-2.0.so.0", "/lib/libglib-2.0.so.0" };
            }
            else if (libraryName == NativeLavcAudioDecoder.LavcLib)
            {
                string? env = Environment.GetEnvironmentVariable("VETRO_LAVC_LIB");
                candidates = Compat.IsLinux()
                    ? (string.IsNullOrWhiteSpace(env)
                        ? new[] { "/usr/local/lib/libavcodec.so", "/usr/lib/libavcodec.so.60", "libavcodec.so.60", "/usr/lib/libavcodec.so.58", "libavcodec.so.58", "/usr/lib/libavcodec.so.55", "libavcodec.so.55" }
                        : new[] { env!, "/usr/local/lib/libavcodec.so", "/usr/lib/libavcodec.so.60" })
                    : (string.IsNullOrWhiteSpace(env) ? new[] { "avcodec-62.dll", "avcodec-61.dll", "avcodec-60.dll" } : new[] { env! });

                // Prefer a candidate that exports modern send_packet/receive_frame ABI (maj 57..62) AND dca decoder
                IntPtr fallbackValid = IntPtr.Zero;
                string? fallbackPath = null;
                uint fallbackMaj = 0;
                foreach (string c in candidates)
                {
                    if (!NativeLibrary.TryLoad(c, assembly, searchPath, out IntPtr h))
                        continue;
                    if (!NativeLibrary.TryGetExport(h, "avcodec_send_packet", out _) ||
                        !NativeLibrary.TryGetExport(h, "avcodec_receive_frame", out _) ||
                        !NativeLibrary.TryGetExport(h, "avcodec_version", out IntPtr pVer))
                    {
                        continue;
                    }
                    uint ver = Marshal.GetDelegateForFunctionPointer<AvCodecVersionFn>(pVer)();
                    uint maj = (ver >> 16) & 0xFF;
                    if (maj < 57 || maj > 62)
                        continue;

                    bool hasDca = false;
                    if (NativeLibrary.TryGetExport(h, "avcodec_find_decoder_by_name", out IntPtr pFind))
                    {
                        hasDca = Marshal.GetDelegateForFunctionPointer<AvCodecFindByNameFn>(pFind)("dca") != IntPtr.Zero;
                    }
                    if (hasDca)
                    {
                        NativeLavcAudioDecoder.RecordResolvedPath(c, maj);
                        return h;
                    }
                    if (fallbackValid == IntPtr.Zero)
                    {
                        fallbackValid = h;
                        fallbackPath = c;
                        fallbackMaj = maj;
                    }
                }
                if (fallbackValid != IntPtr.Zero && fallbackPath != null)
                {
                    NativeLavcAudioDecoder.RecordResolvedPath(fallbackPath, fallbackMaj);
                    return fallbackValid;
                }
                return IntPtr.Zero;
            }
            else if (libraryName == NativeLavcAudioDecoder.LavuLib)
            {
                string? env = Environment.GetEnvironmentVariable("VETRO_LAVU_LIB");
                string? lavcPath = NativeLavcAudioDecoder.ResolvedPath;
                var lavuList = new List<string>(8);
                if (!string.IsNullOrWhiteSpace(env)) lavuList.Add(env!);
                if (Compat.IsLinux())
                {
                    // Match libavutil to the SAME directory / FFmpeg major ABI as libavcodec to prevent AVFrame struct mismatch!
                    if (!string.IsNullOrEmpty(lavcPath) && lavcPath!.StartsWith("/usr/local/lib/", StringComparison.Ordinal))
                    {
                        lavuList.Add("/usr/local/lib/libavutil.so");
                        lavuList.Add("/usr/local/lib/libavutil.so.56");
                    }
                    else if (!string.IsNullOrEmpty(lavcPath) && lavcPath!.Contains(".so.60", StringComparison.Ordinal))
                    {
                        lavuList.Add("/usr/lib/libavutil.so.58");
                        lavuList.Add("libavutil.so.58");
                    }
                    else if (!string.IsNullOrEmpty(lavcPath) && lavcPath!.Contains(".so.58", StringComparison.Ordinal))
                    {
                        lavuList.Add("/usr/lib/libavutil.so.56");
                        lavuList.Add("libavutil.so.56");
                    }
                    lavuList.Add("/usr/lib/libavutil.so.58");
                    lavuList.Add("libavutil.so.58");
                    lavuList.Add("/usr/local/lib/libavutil.so");
                    lavuList.Add("/usr/lib/libavutil.so.56");
                    lavuList.Add("/usr/lib/libavutil.so.52");
                }
                else
                {
                    lavuList.Add("avutil-60.dll");
                    lavuList.Add("avutil-59.dll");
                    lavuList.Add("avutil-58.dll");
                }
                candidates = lavuList.ToArray();
            }

            if (candidates == null) return IntPtr.Zero;
            foreach (string c in candidates)
            {
                if (NativeLibrary.TryLoad(c, assembly, searchPath, out IntPtr h))
                {
                    if (libraryName == "opus") NativeOpus.RecordResolvedPath(c);
                    return h;
                }
            }
            return IntPtr.Zero;
        }

        public static void EnsureSharedResolverRegistered()
        {
            lock (InitLock)
            {
                if (_resolverInstalled) return;
                NativeLibrary.SetDllImportResolver(typeof(NativeGstAudioDecoder).Assembly, ResolveMultiNative);
                _resolverInstalled = true;
            }
        }

        public static (bool Available, string? Version, Dictionary<string, bool> Codecs) Probe()
        {
            EnsureInitialized();
            return (_gstAvailable, _gstVersion, new Dictionary<string, bool>(CachedFactories, StringComparer.OrdinalIgnoreCase));
        }

        public static bool CanDecode(string canonicalCodec)
        {
            EnsureInitialized();
            return _gstAvailable && CachedFactories.TryGetValue(canonicalCodec, out bool ok) && ok;
        }

        public NativeGstAudioDecoder(string canonicalCodec, int hintedChannels, int hintedSampleRate, byte[]? codecPrivate, bool output24Bit = false)
        {
            EnsureInitialized();
            if (!CodecMap.TryGetValue(canonicalCodec, out var entry) || !CanDecode(canonicalCodec))
                throw new NotSupportedException($"GStreamer decoder for '{canonicalCodec}' not available.");

            CodecName = canonicalCodec;
            Channels = Math.Clamp(hintedChannels, 1, 8);
            SampleRate = Math.Clamp(hintedSampleRate, 8000, 192000);

            string caps = entry.Caps;
            if (canonicalCodec == "aac" && codecPrivate != null && codecPrivate.Length > 0)
            {
                caps += $",codec_data=(buffer){Compat.ToHexLower(codecPrivate)}";
            }

            // S95H ffdec_dca sink pad template expects framed=(boolean)true,stream-format=(boolean)false;
            // fall back cleanly to plain audio/x-dts on non-S95H GStreamer builds.
            // An explicit capsfilter (! {c} !) between appsrc and {entry.Factory} is REQUIRED so gst_parse_launch
            // intersects {c} against the decoder's sink pad template immediately (appsrc's own pad template is ANY).
            string[] capsCandidates = GetCapsCandidates(canonicalCodec, caps);

            if (output24Bit)
            {
                foreach (string c in capsCandidates)
                {
                    string desc32 = BuildPipelineDescription(entry.Factory, c, s32: true);
                    _pipeline = gst_parse_launch(desc32, out IntPtr gErr32);
                    if (_pipeline != IntPtr.Zero && gErr32 == IntPtr.Zero)
                    {
                        _s32Mode = true;
                        break;
                    }
                    FreeGError(gErr32);
                    if (_pipeline != IntPtr.Zero) { gst_object_unref(_pipeline); _pipeline = IntPtr.Zero; }
                }
            }
            if (_pipeline == IntPtr.Zero)
            {
                foreach (string c in capsCandidates)
                {
                    string desc = BuildPipelineDescription(entry.Factory, c, s32: false);
                    _pipeline = gst_parse_launch(desc, out IntPtr gErr);
                    if (_pipeline != IntPtr.Zero && gErr == IntPtr.Zero)
                    {
                        break;
                    }
                    FreeGError(gErr);
                    if (_pipeline != IntPtr.Zero) { gst_object_unref(_pipeline); _pipeline = IntPtr.Zero; }
                }
                if (_pipeline == IntPtr.Zero)
                {
                    throw new InvalidOperationException($"gst_parse_launch failed for '{canonicalCodec}'.");
                }
            }

            _appsrc = gst_bin_get_by_name(_pipeline, "src");
            _appsink = gst_bin_get_by_name(_pipeline, "sink");
            if (_appsrc == IntPtr.Zero || _appsink == IntPtr.Zero)
            {
                Dispose();
                throw new InvalidOperationException("Failed to locate GStreamer appsrc/appsink elements.");
            }

            gst_element_set_state(_pipeline, GST_STATE_PLAYING);
        }

        internal static string[] GetCapsCandidates(string canonicalCodec, string baseCaps)
        {
            if (string.Equals(canonicalCodec, "dts", StringComparison.OrdinalIgnoreCase))
                return new[] { "audio/x-dts,framed=(boolean)true,stream-format=(boolean)false", baseCaps };
            return new[] { baseCaps };
        }

        internal static string BuildPipelineDescription(string factory, string caps, bool s32)
        {
            string outFmt = s32 ? "S32LE" : "S16LE";
            return $"appsrc name=src format=bytes is-live=false caps=\"{caps}\" ! {caps} ! {factory} ! audioconvert ! audio/x-raw,format={outFmt},layout=interleaved ! appsink name=sink sync=false emit-signals=false max-buffers=32 drop=false";
        }

        private static void FreeGError(IntPtr gErr)
        {
            if (gErr == IntPtr.Zero) return;
            try { g_error_free(gErr); } catch { }
        }

        private void PushCompressedToAppsrc(ReadOnlySpan<byte> compressedPacket)
        {
            if (compressedPacket.Length <= 0) return;
            IntPtr buf = gst_buffer_new_allocate(IntPtr.Zero, (UIntPtr)compressedPacket.Length, IntPtr.Zero);
            if (buf == IntPtr.Zero) throw new OutOfMemoryException("gst_buffer_new_allocate returned null.");
            fixed (byte* pSrc = compressedPacket)
            {
                gst_buffer_fill(buf, UIntPtr.Zero, pSrc, (UIntPtr)compressedPacket.Length);
            }
            int flow = gst_app_src_push_buffer(_appsrc, buf); // takes ownership of buf
            if (flow < 0)
                throw new InvalidOperationException($"gst_app_src_push_buffer failed with GstFlowReturn={flow}");
        }

        public void DecodePacket(ReadOnlySpan<byte> compressedPacket, List<short> interleavedS16Out, out int outChannels, out int outSampleRate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(NativeGstAudioDecoder));
            PushCompressedToAppsrc(compressedPacket);
            ulong waitNs = _firstDrain ? 40_000_000UL : 10_000_000UL;
            DrainSamples(interleavedS16Out, null, firstTimeoutNs: waitNs);
            _firstDrain = false;
            outChannels = Channels;
            outSampleRate = SampleRate;
        }

        public void Flush(List<short> interleavedS16Out, out int outChannels, out int outSampleRate)
        {
            if (!_disposed)
            {
                gst_app_src_end_of_stream(_appsrc);
                DrainSamples(interleavedS16Out, null, firstTimeoutNs: 100_000_000UL);
            }
            outChannels = Channels;
            outSampleRate = SampleRate;
        }

        public void DecodePacket24(ReadOnlySpan<byte> compressedPacket, List<int> interleavedS24Out, out int outChannels, out int outSampleRate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(NativeGstAudioDecoder));
            PushCompressedToAppsrc(compressedPacket);
            ulong waitNs = _firstDrain ? 40_000_000UL : 10_000_000UL;
            DrainSamples(null, interleavedS24Out, firstTimeoutNs: waitNs);
            _firstDrain = false;
            outChannels = Channels;
            outSampleRate = SampleRate;
        }

        public void Flush24(List<int> interleavedS24Out, out int outChannels, out int outSampleRate)
        {
            if (!_disposed)
            {
                gst_app_src_end_of_stream(_appsrc);
                DrainSamples(null, interleavedS24Out, firstTimeoutNs: 100_000_000UL);
            }
            outChannels = Channels;
            outSampleRate = SampleRate;
        }

        private void DrainSamples(List<short>? dst16, List<int>? dst24, ulong firstTimeoutNs)
        {
            ulong timeout = firstTimeoutNs;
            while (true)
            {
                IntPtr sample = gst_app_sink_try_pull_sample(_appsink, timeout);
                if (sample == IntPtr.Zero) break;
                timeout = 0; // drain all remaining queued buffers immediately
                try
                {
                    IntPtr caps = gst_sample_get_caps(sample);
                    if (caps != IntPtr.Zero)
                    {
                        IntPtr st = gst_caps_get_structure(caps, 0);
                        if (st != IntPtr.Zero)
                        {
                            if (gst_structure_get_int(st, "channels", out int ch) != 0 && ch > 0 && ch <= 8) Channels = ch;
                            if (gst_structure_get_int(st, "rate", out int sr) != 0 && sr >= 8000) SampleRate = sr;
                        }
                    }

                    IntPtr buf = gst_sample_get_buffer(sample);
                    if (buf != IntPtr.Zero)
                    {
                        int sz = checked((int)gst_buffer_get_size(buf));
                        int minBytes = _s32Mode ? 4 : 2;
                        if (sz >= minBytes)
                        {
                            if (_extractScratch.Length < sz) _extractScratch = new byte[Math.Max(sz, _extractScratch.Length * 2)];
                            fixed (byte* pDst = _extractScratch)
                            {
                                gst_buffer_extract(buf, UIntPtr.Zero, pDst, (UIntPtr)sz);
                            }
                            if (_s32Mode)
                            {
                                int ints = sz / 4;
                                if (dst24 != null)
                                {
                                    for (int i = 0; i < ints; i++)
                                    {
                                        int v32 = _extractScratch[i * 4] | (_extractScratch[i * 4 + 1] << 8) | (_extractScratch[i * 4 + 2] << 16) | (_extractScratch[i * 4 + 3] << 24);
                                        dst24.Add(v32 >> 8);
                                    }
                                }
                                else if (dst16 != null)
                                {
                                    for (int i = 0; i < ints; i++)
                                    {
                                        int v32 = _extractScratch[i * 4] | (_extractScratch[i * 4 + 1] << 8) | (_extractScratch[i * 4 + 2] << 16) | (_extractScratch[i * 4 + 3] << 24);
                                        dst16.Add((short)(v32 >> 16));
                                    }
                                }
                            }
                            else
                            {
                                int shorts = sz / 2;
                                if (dst24 != null)
                                {
                                    for (int i = 0; i < shorts; i++)
                                        dst24.Add(((short)(_extractScratch[i * 2] | (_extractScratch[i * 2 + 1] << 8))) << 8);
                                }
                                else if (dst16 != null)
                                {
                                    for (int i = 0; i < shorts; i++)
                                        dst16.Add((short)(_extractScratch[i * 2] | (_extractScratch[i * 2 + 1] << 8)));
                                }
                            }
                        }
                    }
                }
                finally
                {
                    gst_mini_object_unref(sample);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_pipeline != IntPtr.Zero)
            {
                try { gst_element_set_state(_pipeline, GST_STATE_NULL); } catch { }
            }
            if (_appsrc != IntPtr.Zero) gst_object_unref(_appsrc);
            if (_appsink != IntPtr.Zero) gst_object_unref(_appsink);
            if (_pipeline != IntPtr.Zero) gst_object_unref(_pipeline);
        }
    }

    /// <summary>
    /// Tier 2 Phase 1.5 Decoder: Direct P/Invoke to system libavcodec.so.60 + libavutil.so.58
    /// (FFmpeg 6.1.1 public ABI, verified present on S95H alongside libavformat.so.60.16.100).
    /// </summary>
    internal sealed unsafe class NativeLavcAudioDecoder : IAudioFrameDecoder24
    {
        internal const string LavcLib = "lavc";
        internal const string LavuLib = "lavu";
        private const int EAGAIN = 11;
        private const int AV_SAMPLE_FMT_S16 = 1;
        private const int AV_SAMPLE_FMT_S32 = 2;
        private const int AV_SAMPLE_FMT_FLT = 3;
        private const int AV_SAMPLE_FMT_S16P = 6;
        private const int AV_SAMPLE_FMT_S32P = 7;
        private const int AV_SAMPLE_FMT_FLTP = 8;

        private static readonly object ProbeLock = new object();
        private static bool _probed;
        private static bool _available;
        private static string? _resolvedPath;
        private static uint _resolvedMajor;
        private static string _backendLabel = "libavcodec";
        private static readonly Dictionary<string, bool> CachedCodecs = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        private IntPtr _ctx;
        private IntPtr _pkt;
        private IntPtr _frame;
        private bool _disposed;

        public string BackendName => _backendLabel;
        public string CodecName { get; }
        public int Channels { get; private set; }
        public int SampleRate { get; private set; }
        public bool IsSynchronous => true;
        internal static string? ResolvedPath => _resolvedPath;

        [DllImport(LavcLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern uint avcodec_version();

        [DllImport(LavcLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern IntPtr avcodec_find_decoder_by_name([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

        [DllImport(LavcLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern IntPtr avcodec_alloc_context3(IntPtr codec);

        [DllImport(LavcLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int avcodec_open2(IntPtr avctx, IntPtr codec, IntPtr options);

        [DllImport(LavcLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void avcodec_free_context(ref IntPtr avctx);

        [DllImport(LavcLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern IntPtr av_packet_alloc();

        [DllImport(LavcLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void av_packet_free(ref IntPtr pkt);

        [DllImport(LavcLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int av_new_packet(IntPtr pkt, int size);

        [DllImport(LavcLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void av_packet_unref(IntPtr pkt);

        [DllImport(LavcLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int avcodec_send_packet(IntPtr avctx, IntPtr pkt);

        [DllImport(LavcLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int avcodec_receive_frame(IntPtr avctx, IntPtr frame);

        [DllImport(LavuLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern IntPtr av_frame_alloc();

        [DllImport(LavuLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void av_frame_free(ref IntPtr frame);

        [DllImport(LavuLib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void av_frame_unref(IntPtr frame);

        internal static void RecordResolvedPath(string path, uint major = 0)
        {
            _resolvedPath = path;
            if (major > 0) _resolvedMajor = major;
        }

        private static string MapLavcName(string canonical) => canonical == "dts" ? "dca" : canonical;

        public static (bool Available, string BackendLabel, string? LibraryPath, Dictionary<string, bool> Codecs) Probe()
        {
            lock (ProbeLock)
            {
                if (_probed)
                    return (_available, _backendLabel, _resolvedPath, new Dictionary<string, bool>(CachedCodecs, StringComparer.OrdinalIgnoreCase));
                _probed = true;
                NativeGstAudioDecoder.EnsureSharedResolverRegistered();
                try
                {
                    uint ver = avcodec_version();
                    uint maj = (ver >> 16) & 0xFF;
                    if (maj < 57 || maj > 62)
                    {
                        _available = false;
                        return (_available, _backendLabel, _resolvedPath, new Dictionary<string, bool>(CachedCodecs, StringComparer.OrdinalIgnoreCase));
                    }
                    // Verify modern send_packet/receive_frame ABI and matching libavutil av_frame_alloc
                    IntPtr testFrame = av_frame_alloc();
                    if (testFrame == IntPtr.Zero)
                    {
                        _available = false;
                        return (_available, _backendLabel, _resolvedPath, new Dictionary<string, bool>(CachedCodecs, StringComparer.OrdinalIgnoreCase));
                    }
                    av_frame_free(ref testFrame);

                    _backendLabel = $"libavcodec-{maj}";
                    foreach (string c in AudioDecoderFactory.TrackedCodecs)
                    {
                        CachedCodecs[c] = avcodec_find_decoder_by_name(MapLavcName(c)) != IntPtr.Zero;
                    }
                    _available = true;
                }
                catch
                {
                    _available = false;
                }
                return (_available, _backendLabel, _resolvedPath, new Dictionary<string, bool>(CachedCodecs, StringComparer.OrdinalIgnoreCase));
            }
        }

        public static bool CanDecode(string canonicalCodec)
        {
            Probe();
            return _available && CachedCodecs.TryGetValue(canonicalCodec, out bool ok) && ok;
        }

        public NativeLavcAudioDecoder(string canonicalCodec, int hintedChannels, int hintedSampleRate, byte[]? codecPrivate)
        {
            Probe();
            string lavcName = MapLavcName(canonicalCodec);
            IntPtr codec = avcodec_find_decoder_by_name(lavcName);
            if (codec == IntPtr.Zero) throw new NotSupportedException($"libavcodec decoder '{lavcName}' not found.");

            CodecName = canonicalCodec;
            Channels = Math.Clamp(hintedChannels, 1, 8);
            SampleRate = Math.Clamp(hintedSampleRate, 8000, 192000);

            _ctx = avcodec_alloc_context3(codec);
            if (_ctx == IntPtr.Zero) throw new OutOfMemoryException("avcodec_alloc_context3 failed.");
            int rc = avcodec_open2(_ctx, codec, IntPtr.Zero);
            if (rc < 0)
            {
                avcodec_free_context(ref _ctx);
                throw new InvalidOperationException($"avcodec_open2('{lavcName}') failed with rc={rc}.");
            }

            _pkt = av_packet_alloc();
            _frame = av_frame_alloc();
            if (_pkt == IntPtr.Zero || _frame == IntPtr.Zero)
            {
                Dispose();
                throw new OutOfMemoryException("av_packet_alloc/av_frame_alloc failed.");
            }
        }

        public void DecodePacket(ReadOnlySpan<byte> compressedPacket, List<short> interleavedS16Out, out int outChannels, out int outSampleRate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(NativeLavcAudioDecoder));
            if (compressedPacket.Length > 0)
            {
                int rc = av_new_packet(_pkt, compressedPacket.Length);
                if (rc < 0) throw new InvalidOperationException($"av_new_packet failed ({rc}).");
                // AVPacket public ABI (FFmpeg 5/6/7): buf (ptr) + pts (8) + dts (8) + data (ptr) + size (4)
                int dataOff = IntPtr.Size == 8 ? 24 : 24; // 8-byte alignment for int64 pts/dts on 32-bit ARM EABI too!
                IntPtr dataPtr = Marshal.ReadIntPtr(_pkt, dataOff);
                fixed (byte* pSrc = compressedPacket)
                {
                    Buffer.MemoryCopy(pSrc, (void*)dataPtr, compressedPacket.Length, compressedPacket.Length);
                }
                rc = avcodec_send_packet(_ctx, _pkt);
                av_packet_unref(_pkt);
                if (rc < 0 && rc != -EAGAIN)
                    throw new InvalidOperationException($"avcodec_send_packet failed ({rc}).");
            }
            ReceiveAllFrames(interleavedS16Out);
            outChannels = Channels;
            outSampleRate = SampleRate;
        }

        public void Flush(List<short> interleavedS16Out, out int outChannels, out int outSampleRate)
        {
            if (!_disposed)
            {
                avcodec_send_packet(_ctx, IntPtr.Zero);
                ReceiveAllFrames(interleavedS16Out);
            }
            outChannels = Channels;
            outSampleRate = SampleRate;
        }

        public void DecodePacket24(ReadOnlySpan<byte> compressedPacket, List<int> interleavedS24Out, out int outChannels, out int outSampleRate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(NativeLavcAudioDecoder));
            if (compressedPacket.Length > 0)
            {
                int rc = av_new_packet(_pkt, compressedPacket.Length);
                if (rc < 0) throw new InvalidOperationException($"av_new_packet failed ({rc}).");
                int dataOff = 24;
                IntPtr dataPtr = Marshal.ReadIntPtr(_pkt, dataOff);
                fixed (byte* pSrc = compressedPacket)
                {
                    Buffer.MemoryCopy(pSrc, (void*)dataPtr, compressedPacket.Length, compressedPacket.Length);
                }
                rc = avcodec_send_packet(_ctx, _pkt);
                av_packet_unref(_pkt);
                if (rc < 0 && rc != -EAGAIN)
                    throw new InvalidOperationException($"avcodec_send_packet failed ({rc}).");
            }
            ReceiveAllFrames24(interleavedS24Out);
            outChannels = Channels;
            outSampleRate = SampleRate;
        }

        public void Flush24(List<int> interleavedS24Out, out int outChannels, out int outSampleRate)
        {
            if (!_disposed)
            {
                avcodec_send_packet(_ctx, IntPtr.Zero);
                ReceiveAllFrames24(interleavedS24Out);
            }
            outChannels = Channels;
            outSampleRate = SampleRate;
        }

        private int ReadNonNullPlanarPointers(int dataBase, int ptrSize, IntPtr* planesOut)
        {
            int n = 0;
            for (int c = 0; c < 8; c++)
            {
                IntPtr p = Marshal.ReadIntPtr(_frame, dataBase + c * ptrSize);
                if (p == IntPtr.Zero) break;
                planesOut[n++] = p;
            }
            if (n > 0) Channels = n;
            return n;
        }

        private int ClampPackedChannels(int linesize0, int nbSamples, int elemBytes)
        {
            int ch = Channels;
            if (linesize0 > 0 && nbSamples > 0 && elemBytes > 0)
            {
                int maxCh = linesize0 / (nbSamples * elemBytes);
                if (maxCh > 0 && maxCh < ch)
                {
                    ch = maxCh;
                    Channels = ch;
                }
            }
            return ch;
        }

        private void ReceiveAllFrames24(List<int> dst)
        {
            int ptrSize = IntPtr.Size;
            int dataBase = 0;
            int linesizeBase = 8 * ptrSize;
            int extendedDataOff = linesizeBase + 32;
            int nbSamplesOff = extendedDataOff + ptrSize + 8;
            int formatOff = nbSamplesOff + 4;
            IntPtr* planes = stackalloc IntPtr[8];

            while (true)
            {
                int rc = avcodec_receive_frame(_ctx, _frame);
                if (rc < 0) break;
                try
                {
                    int nbSamples = Marshal.ReadInt32(_frame, nbSamplesOff);
                    int fmt = Marshal.ReadInt32(_frame, formatOff);
                    if (nbSamples <= 0) continue;

                    int linesize0 = Marshal.ReadInt32(_frame, linesizeBase);
                    IntPtr data0 = Marshal.ReadIntPtr(_frame, dataBase);
                    if (data0 == IntPtr.Zero) continue;

                    switch (fmt)
                    {
                        case AV_SAMPLE_FMT_S16:
                        {
                            int ch = ClampPackedChannels(linesize0, nbSamples, 2);
                            short* p = (short*)data0;
                            int total = nbSamples * ch;
                            for (int i = 0; i < total; i++) dst.Add(p[i] << 8);
                            break;
                        }
                        case AV_SAMPLE_FMT_S32:
                        {
                            int ch = ClampPackedChannels(linesize0, nbSamples, 4);
                            int* p = (int*)data0;
                            int total = nbSamples * ch;
                            for (int i = 0; i < total; i++) dst.Add(p[i] >> 8);
                            break;
                        }
                        case AV_SAMPLE_FMT_FLT:
                        {
                            int ch = ClampPackedChannels(linesize0, nbSamples, 4);
                            float* p = (float*)data0;
                            int total = nbSamples * ch;
                            for (int i = 0; i < total; i++) dst.Add(FloatToS24(p[i]));
                            break;
                        }
                        case AV_SAMPLE_FMT_S16P:
                        {
                            int ch = ReadNonNullPlanarPointers(dataBase, ptrSize, planes);
                            for (int s = 0; s < nbSamples; s++)
                                for (int c = 0; c < ch; c++)
                                    dst.Add(((short*)planes[c])[s] << 8);
                            break;
                        }
                        case AV_SAMPLE_FMT_S32P:
                        {
                            int ch = ReadNonNullPlanarPointers(dataBase, ptrSize, planes);
                            for (int s = 0; s < nbSamples; s++)
                                for (int c = 0; c < ch; c++)
                                    dst.Add(((int*)planes[c])[s] >> 8);
                            break;
                        }
                        case AV_SAMPLE_FMT_FLTP:
                        {
                            int ch = ReadNonNullPlanarPointers(dataBase, ptrSize, planes);
                            for (int s = 0; s < nbSamples; s++)
                                for (int c = 0; c < ch; c++)
                                    dst.Add(FloatToS24(((float*)planes[c])[s]));
                            break;
                        }
                    }
                }
                finally
                {
                    av_frame_unref(_frame);
                }
            }
        }

        private static int FloatToS24(float v)
        {
            int iv = (int)MathF.Round(Math.Clamp(v, -1.0f, 1.0f) * 8388607.0f);
            return Math.Clamp(iv, -8388608, 8388607);
        }

        private void ReceiveAllFrames(List<short> dst)
        {
            int ptrSize = IntPtr.Size;
            int dataBase = 0;
            int linesizeBase = 8 * ptrSize;
            int extendedDataOff = linesizeBase + 32;
            int nbSamplesOff = extendedDataOff + ptrSize + 8; // width(4) + height(4) + nb_samples(4) + format(4)
            int formatOff = nbSamplesOff + 4;
            IntPtr* planes = stackalloc IntPtr[8];

            while (true)
            {
                int rc = avcodec_receive_frame(_ctx, _frame);
                if (rc < 0) break;
                try
                {
                    int nbSamples = Marshal.ReadInt32(_frame, nbSamplesOff);
                    int fmt = Marshal.ReadInt32(_frame, formatOff);
                    if (nbSamples <= 0) continue;

                    int linesize0 = Marshal.ReadInt32(_frame, linesizeBase);
                    IntPtr data0 = Marshal.ReadIntPtr(_frame, dataBase);
                    if (data0 == IntPtr.Zero) continue;

                    switch (fmt)
                    {
                        case AV_SAMPLE_FMT_S16:
                        {
                            int ch = ClampPackedChannels(linesize0, nbSamples, 2);
                            short* p = (short*)data0;
                            int total = nbSamples * ch;
                            for (int i = 0; i < total; i++) dst.Add(p[i]);
                            break;
                        }
                        case AV_SAMPLE_FMT_S32:
                        {
                            int ch = ClampPackedChannels(linesize0, nbSamples, 4);
                            int* p = (int*)data0;
                            int total = nbSamples * ch;
                            for (int i = 0; i < total; i++) dst.Add((short)(p[i] >> 16));
                            break;
                        }
                        case AV_SAMPLE_FMT_FLT:
                        {
                            int ch = ClampPackedChannels(linesize0, nbSamples, 4);
                            float* p = (float*)data0;
                            int total = nbSamples * ch;
                            for (int i = 0; i < total; i++) dst.Add(FloatToShort(p[i]));
                            break;
                        }
                        case AV_SAMPLE_FMT_S16P:
                        {
                            int ch = ReadNonNullPlanarPointers(dataBase, ptrSize, planes);
                            for (int s = 0; s < nbSamples; s++)
                                for (int c = 0; c < ch; c++)
                                    dst.Add(((short*)planes[c])[s]);
                            break;
                        }
                        case AV_SAMPLE_FMT_S32P:
                        {
                            int ch = ReadNonNullPlanarPointers(dataBase, ptrSize, planes);
                            for (int s = 0; s < nbSamples; s++)
                                for (int c = 0; c < ch; c++)
                                    dst.Add((short)(((int*)planes[c])[s] >> 16));
                            break;
                        }
                        case AV_SAMPLE_FMT_FLTP:
                        {
                            int ch = ReadNonNullPlanarPointers(dataBase, ptrSize, planes);
                            for (int s = 0; s < nbSamples; s++)
                                for (int c = 0; c < ch; c++)
                                    dst.Add(FloatToShort(((float*)planes[c])[s]));
                            break;
                        }
                    }
                }
                finally
                {
                    av_frame_unref(_frame);
                }
            }
        }

        private static short FloatToShort(float v)
        {
            int iv = (int)Math.Round(Math.Clamp(v, -1.0f, 1.0f) * 32767.0f);
            return (short)Math.Clamp(iv, short.MinValue, short.MaxValue);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_frame != IntPtr.Zero) av_frame_free(ref _frame);
            if (_pkt != IntPtr.Zero) av_packet_free(ref _pkt);
            if (_ctx != IntPtr.Zero) avcodec_free_context(ref _ctx);
        }
    }

    /// <summary>
    /// Tier 3 Decoder (opt-in offline dev/test harness only): pipes compressed TrueHD/DTS/E-AC-3/AC-3/FLAC
    /// packets through local FFmpeg CLI to S16LE PCM so Windows dev hosts without libgstreamer/libavcodec DLLs
    /// can run 100% real end-to-end movie transcode tests.
    /// </summary>
    internal sealed class FfmpegCliAudioDecoder : IAudioFrameDecoder24
    {
        private readonly Process _proc;
        private readonly ConcurrentQueue<byte[]> _pcmChunks = new ConcurrentQueue<byte[]>();
        private readonly Task _readerTask;
        private readonly bool _output24Bit;
        private bool _stdinClosed;
        private bool _disposed;

        public string BackendName => _output24Bit ? "ffmpeg-cli-dev-s24" : "ffmpeg-cli-dev";
        public string CodecName { get; }
        public int Channels { get; }
        public int SampleRate { get; }
        public bool IsSynchronous => false;

        public FfmpegCliAudioDecoder(string canonicalCodec, int hintedChannels, int hintedSampleRate, byte[]? codecPrivate, bool output24Bit = false)
        {
            _output24Bit = output24Bit;
            CodecName = canonicalCodec;
            Channels = Math.Clamp(hintedChannels, 1, 8);
            SampleRate = Math.Clamp(hintedSampleRate, 8000, 192000);

            string inFmt = canonicalCodec switch
            {
                "truehd" => "truehd",
                "mlp" => "mlp",
                "dts" => "dts",
                "eac3" => "eac3",
                "ac3" => "ac3",
                "flac" => "flac",
                "aac" => "aac",
                _ => throw new NotSupportedException($"ffmpeg CLI pipe format not mapped for '{canonicalCodec}'.")
            };

            string outFmt = output24Bit ? "-f s32le -acodec pcm_s32le" : "-f s16le -acodec pcm_s16le";
            int sampleAlignMask = output24Bit ? ~3 : ~1;

            var psi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = $"-hide_banner -loglevel error -f {inFmt} -i pipe:0 {outFmt} -ac {Channels} -ar {SampleRate} pipe:1",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            _proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch ffmpeg CLI decoder.");
            _readerTask = Task.Run(() =>
            {
                byte[] buf = new byte[16384];
                int carry = 0;
                try
                {
                    while (true)
                    {
                        int n = _proc.StandardOutput.BaseStream.Read(buf, carry, buf.Length - carry);
                        if (n <= 0) break;
                        int avail = carry + n;
                        int even = avail & sampleAlignMask;
                        if (even > 0)
                        {
                            byte[] copy = new byte[even];
                            Buffer.BlockCopy(buf, 0, copy, 0, even);
                            _pcmChunks.Enqueue(copy);
                        }
                        carry = avail - even;
                        if (carry > 0) Buffer.BlockCopy(buf, even, buf, 0, carry);
                    }
                }
                catch { }
            });
        }

        public void DecodePacket(ReadOnlySpan<byte> compressedPacket, List<short> interleavedS16Out, out int outChannels, out int outSampleRate)
        {
            if (_disposed || _stdinClosed) throw new ObjectDisposedException(nameof(FfmpegCliAudioDecoder));
            if (compressedPacket.Length > 0)
            {
                byte[] tmp = compressedPacket.ToArray();
                _proc.StandardInput.BaseStream.Write(tmp, 0, tmp.Length);
            }
            DrainAvailable(interleavedS16Out);
            outChannels = Channels;
            outSampleRate = SampleRate;
        }

        public void Flush(List<short> interleavedS16Out, out int outChannels, out int outSampleRate)
        {
            CloseStdinAndWait();
            DrainAvailable(interleavedS16Out);
            outChannels = Channels;
            outSampleRate = SampleRate;
        }

        public void DecodePacket24(ReadOnlySpan<byte> compressedPacket, List<int> interleavedS24Out, out int outChannels, out int outSampleRate)
        {
            if (_disposed || _stdinClosed) throw new ObjectDisposedException(nameof(FfmpegCliAudioDecoder));
            if (compressedPacket.Length > 0)
            {
                byte[] tmp = compressedPacket.ToArray();
                _proc.StandardInput.BaseStream.Write(tmp, 0, tmp.Length);
            }
            DrainAvailable24(interleavedS24Out);
            outChannels = Channels;
            outSampleRate = SampleRate;
        }

        public void Flush24(List<int> interleavedS24Out, out int outChannels, out int outSampleRate)
        {
            CloseStdinAndWait();
            DrainAvailable24(interleavedS24Out);
            outChannels = Channels;
            outSampleRate = SampleRate;
        }

        private void CloseStdinAndWait()
        {
            if (!_stdinClosed && !_disposed)
            {
                _stdinClosed = true;
                try { _proc.StandardInput.BaseStream.Flush(); _proc.StandardInput.Close(); } catch { }
                try { _readerTask.Wait(TimeSpan.FromSeconds(10)); } catch { }
                try { _proc.WaitForExit(3000); } catch { }
            }
        }

        private void DrainAvailable(List<short> dst)
        {
            while (_pcmChunks.TryDequeue(out byte[]? chunk))
            {
                if (_output24Bit)
                {
                    int ints = chunk.Length / 4;
                    for (int i = 0; i < ints; i++)
                    {
                        int v32 = chunk[i * 4] | (chunk[i * 4 + 1] << 8) | (chunk[i * 4 + 2] << 16) | (chunk[i * 4 + 3] << 24);
                        dst.Add((short)(v32 >> 16));
                    }
                }
                else
                {
                    int shorts = chunk.Length / 2;
                    for (int i = 0; i < shorts; i++)
                        dst.Add((short)(chunk[i * 2] | (chunk[i * 2 + 1] << 8)));
                }
            }
        }

        private void DrainAvailable24(List<int> dst)
        {
            while (_pcmChunks.TryDequeue(out byte[]? chunk))
            {
                if (_output24Bit)
                {
                    int ints = chunk.Length / 4;
                    for (int i = 0; i < ints; i++)
                    {
                        int v32 = chunk[i * 4] | (chunk[i * 4 + 1] << 8) | (chunk[i * 4 + 2] << 16) | (chunk[i * 4 + 3] << 24);
                        dst.Add(v32 >> 8);
                    }
                }
                else
                {
                    int shorts = chunk.Length / 2;
                    for (int i = 0; i < shorts; i++)
                        dst.Add(((short)(chunk[i * 2] | (chunk[i * 2 + 1] << 8))) << 8);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { if (!_stdinClosed) _proc.StandardInput.Close(); } catch { }
            try { if (!_proc.HasExited) _proc.Kill(); } catch { }
            _proc.Dispose();
        }
    }
}
