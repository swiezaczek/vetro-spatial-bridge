using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace SpatialBridge
{
    internal sealed class RemuxOptions
    {
        public string LayoutMode { get; set; } = "auto-714"; // "auto-714" (default: 7.1.4 for Atmos/DTS:X 3D) | "dual-512-stereo" (5.1.2 compat)
        public string UpmixMode { get; set; } = "diffuse-height";
        public string Plain71Mode { get; set; } = "native-710-iamf"; // "native-710-iamf" (smart auto w/ V5b fallback) | "force-710-iamf" | "diffuse-height" | "purist-510"
        public double StartSec { get; set; } = 0.0;
        public int? AudioTrackNumber { get; set; }
        public bool AllowFfmpegCli { get; set; } = false;
        public bool EnableDtsXObjects { get; set; } = false;
        public long MaxOutputBytes { get; set; } = 0; // >0 stops cleanly once bounded Range prefix is produced
        public bool PreserveSeekTimestamps { get; set; } = false;
        public SpatialTelemetryState? Telemetry { get; set; }
        internal AlsaWatermarkManager? WatermarkManager { get; set; }

        public string ResolveEffectiveBedUpmix(bool useNative710)
        {
            if (useNative710) return "native-710-iamf";
            string p71 = NormalizePlain71Mode(Plain71Mode);
            string um = NormalizeUpmixMode(UpmixMode);
            if (p71 == "purist-510" && (um == "diffuse-height" || um == "purist-510"))
                return "purist-510";
            return um == "native-710-iamf" ? "diffuse-height" : um;
        }

        public Iamf512Builder.IamfLayoutKind ResolveIamfLayout(
            bool isTrue3d,
            int channels,
            uint channelMask,
            out bool useNative710,
            out bool acquireWmLease)
        {
            bool wantAuto714 = NormalizeLayoutMode(LayoutMode) == "auto-714";
            bool wantNative710 = IsNative710Requested(Plain71Mode);
            var wmMgr = WatermarkManager ?? AlsaWatermarkManager.Default;

            if (isTrue3d)
            {
                useNative710 = false;
                acquireWmLease = wantNative710 && wmMgr.ActiveLeaseCount > 0;
                return wantAuto714 ? Iamf512Builder.IamfLayoutKind.Layout714 : Iamf512Builder.IamfLayoutKind.Layout512;
            }

            if (wantNative710 && channels == 8 && channelMask != 0x0000503Fu)
            {
                if (wmMgr.ProbeControlAvailable())
                {
                    useNative710 = true;
                    acquireWmLease = true;
                    return Iamf512Builder.IamfLayoutKind.Layout710;
                }
                HelperLogger.Info($"ALSA '{AlsaWatermarkManager.ControlName}' unavailable ({wmMgr.LastError ?? "not-found"}) — falling back from native-710-iamf to diffuse-height (V5b)");
            }

            useNative710 = false;
            acquireWmLease = false;
            return Iamf512Builder.IamfLayoutKind.Layout512;
        }

        public static string NormalizeLayoutMode(string? mode)
        {
            string m = (mode ?? "auto-714").Trim().ToLowerInvariant();
            if (m == "dual-512-stereo" || m == "5.1.2" || m == "512") return "dual-512-stereo";
            return "auto-714";
        }

        public static string NormalizePlain71Mode(string? mode)
        {
            string m = (mode ?? "native-710-iamf").Trim().ToLowerInvariant();
            if (m == "diffuse-height" || m == "purist-510" || m == "native-710-iamf" || m == "force-710-iamf") return m;
            return "native-710-iamf";
        }

        public static bool IsNative710Requested(string? mode)
        {
            string m = NormalizePlain71Mode(mode);
            return m == "native-710-iamf" || m == "force-710-iamf";
        }

        public static string NormalizeUpmixMode(string? mode)
        {
            string m = (mode ?? "diffuse-height").Trim().ToLowerInvariant();
            if (m == "diffuse-height" || m == "purist-510" || m == "elevate-surrounds" || m == "rear-to-height" || m == "direct" || m == "native-710-iamf")
                return m;
            return "diffuse-height";
        }
    }

    internal sealed record SourceTrackSummary(
        int TrackNumber,
        string RawCodecId,
        string CanonicalCodec,
        int Channels,
        int SampleRate);

    internal sealed record SourceProbeResult(
        bool Ok,
        string Container,
        double DurationSec,
        bool SupportsSeek,
        string? VideoCodec,
        int VideoWidth,
        int VideoHeight,
        int SelectedAudioTrack,
        string? SelectedAudioCodec,
        string? SelectedAudioCanonical,
        int SelectedAudioChannels,
        int SelectedAudioSampleRate,
        bool AtmosDetected,
        bool DtsHdMaDetected,
        bool DtsXDetected,
        SourceTrackSummary[] AudioTracks,
        string? Error,
        string? DtsXProfile = null,
        string ExpectedSpatialMode = SpatialModes.BedUpmix);

    internal sealed record SourceRemuxSummary(
        bool Ok,
        string Container,
        string? VideoCodec,
        string? AudioCodec,
        int AudioChannels,
        int AudioSampleRate,
        int VideoFramesMuxed,
        int AudioTemporalUnitsMuxed,
        long OutputBytes,
        string? Error,
        string? DecoderBackend = null,
        string SpatialMode = SpatialModes.BedUpmix,
        string? SpatialDetail = null);

    internal sealed class UnsupportedAudioCodecException : Exception
    {
        public string DetectedCodec { get; }
        public string Container { get; }
        public int Channels { get; }

        public UnsupportedAudioCodecException(string container, string detectedCodec, int channels, string message)
            : base(message)
        {
            Container = container;
            DetectedCodec = detectedCodec;
            Channels = channels;
        }
    }

    /// <summary>
    /// Abstraction for seekable/range-readable sources (local files, in-memory streams, or HTTP Range endpoints).
    /// </summary>
    internal interface IRangeReadableSource : IDisposable
    {
        long Length { get; }
        bool SupportsRange { get; }
        int ReadAt(long offset, byte[] buffer, int count);
        Stream OpenStreamAt(long offset);
    }

    internal sealed class StreamRangeSource : IRangeReadableSource
    {
        private readonly Stream _stream;
        private readonly bool _leaveOpen;

        public StreamRangeSource(Stream stream, bool leaveOpen = true)
        {
            _stream = stream;
            _leaveOpen = leaveOpen;
            Length = stream.CanSeek ? stream.Length : -1;
            SupportsRange = stream.CanSeek;
        }

        public long Length { get; }
        public bool SupportsRange { get; }

        public int ReadAt(long offset, byte[] buffer, int count)
        {
            if (!_stream.CanSeek) throw new NotSupportedException("Underlying stream is not seekable.");
            long prevPos = _stream.Position;
            try
            {
                _stream.Position = offset;
                int total = 0;
                while (total < count)
                {
                    int n = _stream.Read(buffer, total, count - total);
                    if (n <= 0) break;
                    total += n;
                }
                return total;
            }
            finally
            {
                _stream.Position = prevPos;
            }
        }

        public Stream OpenStreamAt(long offset)
        {
            if (_stream.CanSeek) _stream.Position = offset;
            return new NonClosingStreamView(_stream);
        }

        public void Dispose()
        {
            if (!_leaveOpen) _stream.Dispose();
        }

        private sealed class NonClosingStreamView : Stream
        {
            private readonly Stream _inner;
            public NonClosingStreamView(Stream inner) => _inner = inner;
            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => _inner.CanSeek;
            public override bool CanWrite => false;
            public override long Length => _inner.Length;
            public override long Position { get => _inner.Position; set => _inner.Position = value; }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    internal sealed class HttpRangeSource : IRangeReadableSource
    {
        private readonly HttpClient _http;
        private readonly Uri _uri;

        public long Length { get; private set; }
        public bool SupportsRange { get; private set; }

        public HttpRangeSource(HttpClient http, Uri uri, bool probeHead = true)
        {
            _http = http;
            _uri = uri;
            long len = -1;
            bool range = false;
            if (probeHead)
            {
                try
                {
                    using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(20));
                    using var req = new HttpRequestMessage(HttpMethod.Head, uri);
                    using var res = http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).GetAwaiter().GetResult();
                    if (res.IsSuccessStatusCode)
                    {
                        len = res.Content.Headers.ContentLength ?? -1;
                        range = res.Headers.AcceptRanges.Contains("bytes") || len > 0;
                    }
                }
                catch
                {
                    // Fall back to GET stream / Range probe
                }
            }
            Length = len;
            SupportsRange = range;
        }

        public int ReadAt(long offset, byte[] buffer, int count)
        {
            if (count <= 0) return 0;
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(25));
            using var req = new HttpRequestMessage(HttpMethod.Get, _uri);
            req.Headers.Range = new RangeHeaderValue(offset, offset + count - 1);
            using var res = _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).GetAwaiter().GetResult();
            if (!res.IsSuccessStatusCode) return 0;
            using var s = res.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
            int total = 0;
            while (total < count)
            {
                int n = s.Read(buffer, total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        public Stream OpenStreamAt(long offset)
        {
            var s = new ResumableHttpStream(this, offset);
            s.OpenInitial();
            return s;
        }

        internal (HttpRequestMessage Req, HttpResponseMessage Res, Stream Body, long TotalLength) OpenRawStreamAt(long offset)
        {
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
            var req = new HttpRequestMessage(HttpMethod.Get, _uri);
            if (offset > 0) req.Headers.Range = new RangeHeaderValue(offset, null);
            var res = _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).GetAwaiter().GetResult();
            if (!res.IsSuccessStatusCode)
            {
                res.Dispose();
                req.Dispose();
                throw new IOException($"Upstream HTTP {(int)res.StatusCode}");
            }

            long totalLen = -1;
            if (res.Content.Headers.ContentRange != null && res.Content.Headers.ContentRange.Length.HasValue)
            {
                totalLen = res.Content.Headers.ContentRange.Length.Value;
                SupportsRange = true;
            }
            else if (offset == 0 && res.Content.Headers.ContentLength.HasValue)
            {
                totalLen = res.Content.Headers.ContentLength.Value;
            }
            if (res.Headers.AcceptRanges.Contains("bytes") || res.StatusCode == System.Net.HttpStatusCode.PartialContent)
            {
                SupportsRange = true;
            }
            if (totalLen > 0 && Length <= 0) Length = totalLen;

            var inner = res.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
            // If we asked for offset > 0 and server ignored Range (200 OK), advance or fail safely
            if (offset > 0 && res.StatusCode != System.Net.HttpStatusCode.PartialContent)
            {
                if (offset > 32 * 1024 * 1024)
                {
                    inner.Dispose(); res.Dispose(); req.Dispose();
                    throw new IOException("Upstream ignored Range header on reconnect.");
                }
                byte[] skip = ArrayPool<byte>.Shared.Rent(16384);
                try
                {
                    long rem = offset;
                    while (rem > 0)
                    {
                        int n = inner.Read(skip, 0, (int)Math.Min(skip.Length, rem));
                        if (n <= 0) break;
                        rem -= n;
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(skip); }
            }
            return (req, res, inner, totalLen > 0 ? totalLen : Length);
        }

        public void Dispose() { }

        /// <summary>
        /// Resilient upstream HTTP stream that tracks exact byte position and transparently reconnects
        /// via HTTP Range: bytes=&lt;pos&gt;- if the origin/CDN drops an idle connection while the TV player is paused.
        /// </summary>
        private sealed class ResumableHttpStream : Stream
        {
            private readonly HttpRangeSource _owner;
            private HttpRequestMessage? _req;
            private HttpResponseMessage? _res;
            private Stream? _inner;
            private long _pos;
            private long _totalLen = -1;
            private bool _disposed;

            public ResumableHttpStream(HttpRangeSource owner, long startOffset)
            {
                _owner = owner;
                _pos = Math.Max(0, startOffset);
                _totalLen = owner.Length;
            }

            public void OpenInitial()
            {
                var opened = _owner.OpenRawStreamAt(_pos);
                _req = opened.Req;
                _res = opened.Res;
                _inner = opened.Body;
                if (opened.TotalLength > 0) _totalLen = opened.TotalLength;
            }

            private void CloseInner()
            {
                try { _inner?.Dispose(); } catch { }
                try { _res?.Dispose(); } catch { }
                try { _req?.Dispose(); } catch { }
                _inner = null; _res = null; _req = null;
            }

            private bool TryReconnect()
            {
                if (_disposed) return false;
                if (_totalLen > 0 && _pos >= _totalLen) return false;
                for (int attempt = 0; attempt < 5 && !_disposed; attempt++)
                {
                    CloseInner();
                    if (attempt > 0) System.Threading.Thread.Sleep(Math.Min(1500, 150 * attempt));
                    try
                    {
                        var opened = _owner.OpenRawStreamAt(_pos);
                        _req = opened.Req;
                        _res = opened.Res;
                        _inner = opened.Body;
                        if (opened.TotalLength > 0) _totalLen = opened.TotalLength;
                        return true;
                    }
                    catch { }
                }
                return false;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _totalLen >= 0 ? _totalLen : throw new NotSupportedException();
            public override long Position { get => _pos; set => throw new NotSupportedException(); }
            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(ResumableHttpStream));
                if (count <= 0) return 0;

                for (int retry = 0; retry < 2; retry++)
                {
                    try
                    {
                        if (_inner == null && !TryReconnect()) return 0;
                        int n = _inner!.Read(buffer, offset, count);
                        if (n > 0)
                        {
                            _pos += n;
                            return n;
                        }
                        // Premature EOF from origin/CDN closing an idle TCP connection during player pause?
                        if (_totalLen > 0 && _pos < _totalLen && retry == 0 && TryReconnect())
                        {
                            continue;
                        }
                        return 0;
                    }
                    catch (Exception ex) when (ex is IOException || ex is HttpRequestException)
                    {
                        if (retry == 0 && TryReconnect()) continue;
                        throw;
                    }
                }
                return 0;
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing && !_disposed)
                {
                    _disposed = true;
                    CloseInner();
                }
                base.Dispose(disposing);
            }
        }
    }

    /// <summary>
    /// 100% RAM-only Phase 1.5 streaming remux/transcode engine for WAV, Matroska/MKV (with lacing,
    /// header-stripping restoration, SeekHead/Cues seek, zero-reencode HEVC/H.264/AV1 video passthrough,
    /// and real-time TrueHD/DTS-HD MA/DTS:X/E-AC-3/AC-3/FLAC/AAC/Opus/PCM -> 5.1.2 IAMF_OPUS),
    /// and MP4/M4V/MOV (delegated to Mp4Demuxer).
    /// </summary>
    internal static class SourceRemuxer
    {
        public static int ScoreAudioCodecPriority(string rawCodec, int channels)
        {
            string? c = AudioDecoderFactory.NormalizeCodecName(rawCodec);
            int baseScore = c switch
            {
                "truehd" => 100,
                "dts" => 95,
                "mlp" => 90,
                "eac3" => 80,
                "pcm" => 75,
                "flac" => 70,
                "opus" => 65,
                "ac3" => 60,
                "aac" => 50,
                _ => 10
            };
            return baseScore + Math.Clamp(channels, 0, 8);
        }

        public static SourceProbeResult ProbeSource(IRangeReadableSource source)
        {
            byte[] sniff = new byte[12];
            int n = source.ReadAt(0, sniff, 12);
            if (n < 8)
                return new SourceProbeResult(false, "unknown", 0, false, null, 0, 0, 0, null, null, 0, 0, false, false, false, Array.Empty<SourceTrackSummary>(), "source-too-short");

            if (n >= 12 && sniff[0] == (byte)'R' && sniff[1] == (byte)'I' && sniff[2] == (byte)'F' && sniff[3] == (byte)'F'
                && sniff[8] == (byte)'W' && sniff[9] == (byte)'A' && sniff[10] == (byte)'V' && sniff[11] == (byte)'E')
            {
                using var s = source.OpenStreamAt(0);
                return ProbeWav(s);
            }
            if (sniff[0] == 0x1A && sniff[1] == 0x45 && sniff[2] == 0xDF && sniff[3] == 0xA3)
            {
                return ProbeMkv(source);
            }
            if (IsIsoBmffHeader(sniff, n))
            {
                return Mp4Demuxer.Probe(source);
            }

            return new SourceProbeResult(false, "unknown", 0, false, null, 0, 0, 0, null, null, 0, 0, false, false, false, Array.Empty<SourceTrackSummary>(),
                $"unsupported-container:{Compat.ToHexLower(sniff.AsSpan(0, Math.Min(8, n)))}");
        }

        public static SourceRemuxSummary RemuxToIamf512Fmp4(
            IRangeReadableSource source,
            Stream output,
            IOpus512Encoder encoder,
            RemuxOptions? opts = null)
        {
            opts ??= new RemuxOptions();
            byte[] sniff = new byte[12];
            int n = source.ReadAt(0, sniff, 12);
            if (n < 8)
                throw new InvalidDataException("Source stream too short to detect container.");

            if (n >= 12 && sniff[0] == (byte)'R' && sniff[1] == (byte)'I' && sniff[2] == (byte)'F' && sniff[3] == (byte)'F'
                && sniff[8] == (byte)'W' && sniff[9] == (byte)'A' && sniff[10] == (byte)'V' && sniff[11] == (byte)'E')
            {
                using var s = source.OpenStreamAt(0);
                return RemuxWav(s, output, encoder, opts);
            }
            if (sniff[0] == 0x1A && sniff[1] == 0x45 && sniff[2] == 0xDF && sniff[3] == 0xA3)
            {
                return RemuxMkv(source, output, encoder, opts);
            }
            if (IsIsoBmffHeader(sniff, n))
            {
                return Mp4Demuxer.RemuxToIamf512Fmp4(source, output, encoder, opts);
            }

            throw new NotSupportedException($"Unsupported source container header: {Compat.ToHexLower(sniff.AsSpan(0, Math.Min(8, n)))}. Supports WAV, Matroska/MKV, and MP4/M4V.");
        }

        // Backwards-compatible overload for Stream-only callers/tests
        public static SourceRemuxSummary RemuxToIamf512Fmp4(
            Stream input,
            Stream output,
            IOpus512Encoder encoder,
            string upmixMode = "diffuse-height",
            bool allowFfmpegCli = false)
        {
            using var src = new StreamRangeSource(input, leaveOpen: true);
            return RemuxToIamf512Fmp4(src, output, encoder, new RemuxOptions { UpmixMode = upmixMode, AllowFfmpegCli = allowFfmpegCli });
        }

        private static bool IsIsoBmffHeader(byte[] sniff, int len)
        {
            if (len < 8) return false;
            string fc = Encoding.ASCII.GetString(sniff, 4, 4);
            return fc == "ftyp" || fc == "moov" || fc == "mdat" || fc == "free" || fc == "wide";
        }

        // ---------------------------------------------------------------------
        // WAV Probe & Streaming Demuxer
        // ---------------------------------------------------------------------
        private static SourceProbeResult ProbeWav(Stream input)
        {
            if (!TryReadWavHeader(input, out int ch, out int sr, out int bits, out uint _, out bool isFloat, out long dataLen))
                return new SourceProbeResult(false, "wav", 0, false, null, 0, 0, 0, null, null, 0, 0, false, false, false, Array.Empty<SourceTrackSummary>(), "invalid-wav");
            string codec = isFloat ? "pcm_f32le" : $"pcm_s{bits}le";
            double dur = (ch > 0 && sr > 0 && bits > 0) ? (double)dataLen / (ch * sr * (bits / 8.0)) : 0;
            return new SourceProbeResult(true, "wav", Math.Round(dur, 2), true, null, 0, 0, 1, codec, "pcm", ch, sr, false, false, false,
                new[] { new SourceTrackSummary(1, codec, "pcm", ch, sr) }, null);
        }

        private static bool TryReadWavHeader(Stream input, out int channels, out int sampleRate, out int bitsPerSample, out uint channelMask, out bool isFloat, out long dataLen)
        {
            channels = 0; sampleRate = 0; bitsPerSample = 0; channelMask = 0; isFloat = false; dataLen = 0;
            byte[] riff = new byte[12];
            if (ReadExact(input, riff, 0, 12) < 12) return false;
            bool foundFmt = false, foundData = false;
            byte[] chHdr = new byte[8];
            while (ReadExact(input, chHdr, 0, 8) == 8)
            {
                string id = Encoding.ASCII.GetString(chHdr, 0, 4);
                uint cSize = BitConverter.ToUInt32(chHdr, 4);
                if (id == "fmt ")
                {
                    if (cSize < 16 || cSize > 4096) return false;
                    byte[] fmt = new byte[cSize];
                    if (ReadExact(input, fmt, 0, (int)cSize) < cSize) return false;
                    ushort formatTag = BitConverter.ToUInt16(fmt, 0);
                    channels = BitConverter.ToUInt16(fmt, 2);
                    sampleRate = (int)BitConverter.ToUInt32(fmt, 4);
                    bitsPerSample = BitConverter.ToUInt16(fmt, 14);
                    isFloat = formatTag == 3;
                    if (formatTag == 0xFFFE && cSize >= 40)
                    {
                        channelMask = BitConverter.ToUInt32(fmt, 20);
                        ushort subFmt = BitConverter.ToUInt16(fmt, 24);
                        isFloat = subFmt == 3;
                        if (subFmt != 1 && subFmt != 3) return false;
                    }
                    else if (formatTag != 1 && formatTag != 3) return false;
                    foundFmt = true;
                    if ((cSize & 1) != 0) SkipBytes(input, 1);
                }
                else if (id == "data")
                {
                    dataLen = cSize;
                    foundData = true;
                    break;
                }
                else
                {
                    SkipBytes(input, cSize + (cSize & 1));
                }
            }
            return foundFmt && foundData && channels >= 1 && channels <= 8 && sampleRate >= 8000 && sampleRate <= 192000;
        }

        private static SourceRemuxSummary RemuxWav(Stream input, Stream output, IOpus512Encoder encoder, RemuxOptions opts)
        {
            if (!TryReadWavHeader(input, out int channels, out int sampleRate, out int bitsPerSample, out uint channelMask, out bool isFloat, out long dataLen))
                throw new InvalidDataException("Invalid or incomplete WAV stream.");

            int bytesPerSample = bitsPerSample / 8;
            if (bytesPerSample < 2 || bytesPerSample > 4)
                throw new NotSupportedException($"Unsupported WAV bit depth {bitsPerSample}.");

            int frameBytes = channels * bytesPerSample;
            if (opts.StartSec > 0.0)
            {
                long skipFrames = (long)Math.Round(opts.StartSec * sampleRate);
                long skipBytes = Math.Min(dataLen, skipFrames * frameBytes);
                SkipBytes(input, skipBytes);
                dataLen -= skipBytes;
            }

            double remDurationSec = (channels > 0 && sampleRate > 0 && bytesPerSample > 0)
                ? (double)dataLen / (channels * sampleRate * bytesPerSample)
                : 0.0;
            var iamfLayout = opts.ResolveIamfLayout(isTrue3d: false, channels, channelMask, out bool useNative710, out bool acquireWmLease);
            string effUpmix = opts.ResolveEffectiveBedUpmix(useNative710);
            opts.Telemetry?.SetLayout(Iamf512Builder.LayoutToString(iamfLayout));

            IDisposable? wmLease = null;
            long outBytes = 0;
            int totalTus = 0;
            byte[] readBuf = ArrayPool<byte>.Shared.Rent(16384);
            try
            {
                if (acquireWmLease)
                    wmLease = (opts.WatermarkManager ?? AlsaWatermarkManager.Default).AcquireLease(useNative710 ? 0 : 1);
                var muxer = new Fmp4Muxer(videoConfig: null, preSkipSamples: (ushort)encoder.PreSkipSamples, audioBitrateBps: (uint)encoder.BitrateBps, iamfLayout: iamfLayout);
                byte[] init = muxer.BuildInitSegment("Main", useNative710 ? "7.1_Bed" : "5.1.2_WAV_Bridge", remDurationSec);
                output.Write(init, 0, init.Length);
                outBytes += init.Length;

                var resampler = new PcmTo512FrameAccumulator(sampleRate, channels, channelMask, effUpmix);
                var fragTus = new List<byte[]>(50);

                long remaining = dataLen;
                int carry = 0;
                while (remaining > 0)
                {
                    int want = (int)Math.Min(readBuf.Length - carry, remaining);
                    int got = input.Read(readBuf, carry, want);
                    if (got <= 0) break;
                    remaining -= got;
                    int avail = carry + got;
                    int usable = avail - (avail % frameBytes);
                    int frames = usable / frameBytes;

                    resampler.PushInterleavedBytes(readBuf.AsSpan(0, usable), frames, bitsPerSample, isFloat, frame960 =>
                    {
                        byte[][] subs = encoder.EncodeFrame512(frame960);
                        fragTus.Add(Iamf512Builder.PackTemporalUnitForIsobmff(subs));
                        totalTus++;
                        if (fragTus.Count >= 50)
                        {
                            byte[] frag = muxer.BuildFragment(fragTus);
                            output.Write(frag, 0, frag.Length);
                            outBytes += frag.Length;
                            fragTus.Clear();
                        }
                    });
                    if (opts.MaxOutputBytes > 0 && outBytes >= opts.MaxOutputBytes) break;

                    carry = avail - usable;
                    if (carry > 0) Buffer.BlockCopy(readBuf, usable, readBuf, 0, carry);
                }

                resampler.Flush(frame960 =>
                {
                    byte[][] subs = encoder.EncodeFrame512(frame960);
                    fragTus.Add(Iamf512Builder.PackTemporalUnitForIsobmff(subs));
                    totalTus++;
                });

                if (fragTus.Count > 0)
                {
                    byte[] frag = muxer.BuildFragment(fragTus);
                    output.Write(frag, 0, frag.Length);
                    outBytes += frag.Length;
                    fragTus.Clear();
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(readBuf);
                wmLease?.Dispose();
            }

            return new SourceRemuxSummary(true, "wav", null, isFloat ? "pcm_f32le" : $"pcm_s{bitsPerSample}le", channels, sampleRate, 0, totalTus, outBytes, null, "pcm-direct");
        }

        // ---------------------------------------------------------------------
        // Matroska / MKV Streaming EBML Demuxer (Phase 1.5 Full Movie Support)
        // ---------------------------------------------------------------------
        private sealed class MkvTrackInfo
        {
            public ulong TrackNumber;
            public ulong TrackType; // 1=video, 2=audio
            public string CodecId = "";
            public byte[] CodecPrivate = Array.Empty<byte>();
            public byte[] HeaderStripPrefix = Array.Empty<byte>();
            public ulong DefaultDurationNs;
            public ushort PixelWidth;
            public ushort PixelHeight;
            public double SamplingFrequency = 48000;
            public int Channels = 2;
            public int BitDepth = 16;
        }

        private sealed class MkvHeaderScan
        {
            public ulong TimestampScaleNs = 1_000_000;
            public double DurationTicks;
            public long SegmentDataStart;
            public long FirstClusterFileOffset = -1;
            public ulong FirstClusterSize;
            public long CuesRelOffset = -1;
            public List<MkvTrackInfo> Tracks = new List<MkvTrackInfo>();
        }

        private static MkvHeaderScan ScanMkvHeaders(Stream s)
        {
            var scan = new MkvHeaderScan();
            long pos = 0;

            if (!TryReadElementHeaderCounted(s, out uint rootId, out ulong rootSize, out int rHdr) || rootId != 0x1A45DFA3)
                throw new InvalidDataException("Missing EBML header.");
            pos += rHdr;
            SkipBytes(s, (long)rootSize);
            pos += (long)rootSize;

            if (!TryReadElementHeaderCounted(s, out uint segId, out _, out int segHdr) || segId != 0x18538067)
                throw new InvalidDataException("Missing Matroska Segment.");
            pos += segHdr;
            scan.SegmentDataStart = pos;

            while (TryReadElementHeaderCounted(s, out uint elemId, out ulong elemSize, out int eh))
            {
                long elemStart = pos;
                pos += eh;
                if (elemId == 0x114D9B74) // SeekHead
                {
                    byte[] sh = ReadElementPayload(s, elemSize, 512 * 1024);
                    pos += sh.Length;
                    ParseMkvSeekHead(sh, ref scan.CuesRelOffset);
                }
                else if (elemId == 0x1549A966) // Info
                {
                    byte[] infoBytes = ReadElementPayload(s, elemSize, 1024 * 1024);
                    pos += infoBytes.Length;
                    ParseMkvInfo(infoBytes, ref scan.TimestampScaleNs, ref scan.DurationTicks);
                }
                else if (elemId == 0x1654AE6B) // Tracks
                {
                    byte[] tracksBytes = ReadElementPayload(s, elemSize, 2 * 1024 * 1024);
                    pos += tracksBytes.Length;
                    ParseMkvTracks(tracksBytes, scan.Tracks);
                }
                else if (elemId == 0x1F43B675) // First Cluster
                {
                    scan.FirstClusterFileOffset = elemStart;
                    scan.FirstClusterSize = elemSize;
                    break;
                }
                else
                {
                    if (elemSize == ulong.MaxValue) break;
                    SkipBytes(s, (long)elemSize);
                    pos += (long)elemSize;
                }
            }
            return scan;
        }

        private static SourceProbeResult ProbeMkv(IRangeReadableSource source)
        {
            using var s = source.OpenStreamAt(0);
            var scan = ScanMkvHeaders(s);
            SelectMkvTracks(scan.Tracks, null, out var videoTrack, out var audioTrack);

            double durSec = scan.DurationTicks > 0 ? (scan.DurationTicks * scan.TimestampScaleNs) / 1_000_000_000.0 : 0.0;
            string? canonicalAudio = audioTrack != null ? AudioDecoderFactory.NormalizeCodecName(audioTrack.CodecId) : null;

            // Peek up to 8 audio frames in first cluster (SimpleBlock 0xA3 & BlockGroup 0xA0)
            // without allocating multi-MB video IDR keyframes, detecting TrueHD Atmos / DTS-HD MA / DTS:X.
            BitstreamMetadata bsMeta = new BitstreamMetadata(false, false, false, false);
            if (audioTrack != null && canonicalAudio != null && scan.FirstClusterFileOffset >= 0)
            {
                try
                {
                    int elemRead = 0;
                    int audioChecked = 0;
                    while (elemRead < 256 && audioChecked < 8 && TryReadElementHeader(s, out uint cid, out ulong csz))
                    {
                        elemRead++;
                        if (cid == 0x1F43B675) break;
                        if (cid == 0xA3 && csz < 16 * 1024 * 1024)
                        {
                            if (TryPeekSimpleBlockForTrack(s, csz, audioTrack, out byte[]? frame) && frame != null)
                            {
                                audioChecked++;
                                var cand = AudioBitstreamInspector.Inspect(canonicalAudio, frame);
                                bsMeta = MergeBitstreamMetadata(bsMeta, cand);
                                if (bsMeta.AtmosDetected || bsMeta.DtsXDetected) break;
                            }
                        }
                        else if (cid == 0xA0 && csz < 4 * 1024 * 1024)
                        {
                            byte[] grp = ReadElementPayload(s, csz, 4 * 1024 * 1024);
                            int gp = 0;
                            while (gp < grp.Length && audioChecked < 8 && !(bsMeta.AtmosDetected || bsMeta.DtsXDetected))
                            {
                                if (!TryReadElementHeaderSpan(grp, ref gp, out uint gid, out ulong gsz)) break;
                                if (gid == 0xA1 && gp + (int)gsz <= grp.Length &&
                                    TryUnpackFirstFrameForTrack(grp.AsSpan(gp, (int)gsz), audioTrack, out byte[]? frame) && frame != null)
                                {
                                    audioChecked++;
                                    var cand = AudioBitstreamInspector.Inspect(canonicalAudio, frame);
                                    bsMeta = MergeBitstreamMetadata(bsMeta, cand);
                                }
                                gp += (int)gsz;
                            }
                            if (bsMeta.AtmosDetected || bsMeta.DtsXDetected) break;
                        }
                        else if (csz == ulong.MaxValue) break;
                        else SkipBytes(s, (long)csz);
                    }
                }
                catch { }
            }

            var audioList = new List<SourceTrackSummary>();
            foreach (var t in scan.Tracks)
            {
                if (t.TrackType != 2) continue;
                audioList.Add(new SourceTrackSummary(
                    (int)t.TrackNumber,
                    t.CodecId,
                    AudioDecoderFactory.NormalizeCodecName(t.CodecId) ?? t.CodecId,
                    t.Channels,
                    (int)Math.Round(t.SamplingFrequency)));
            }

            string expectedSpatialMode = bsMeta.AtmosDetected
                ? SpatialModes.TrueHdOamd
                : (bsMeta.DtsXDetected
                    ? (bsMeta.DtsXProfile == "standard-714" ? SpatialModes.DtsXXllX714 : SpatialModes.DtsXMdaObj)
                    : SpatialModes.BedUpmix);

            return new SourceProbeResult(
                Ok: true,
                Container: "mkv",
                DurationSec: Math.Round(durSec, 2),
                SupportsSeek: source.SupportsRange && scan.CuesRelOffset >= 0,
                VideoCodec: videoTrack?.CodecId,
                VideoWidth: videoTrack?.PixelWidth ?? 0,
                VideoHeight: videoTrack?.PixelHeight ?? 0,
                SelectedAudioTrack: (int)(audioTrack?.TrackNumber ?? 0),
                SelectedAudioCodec: audioTrack?.CodecId,
                SelectedAudioCanonical: canonicalAudio,
                SelectedAudioChannels: audioTrack?.Channels ?? 0,
                SelectedAudioSampleRate: (int)Math.Round(audioTrack?.SamplingFrequency ?? 0),
                AtmosDetected: bsMeta.AtmosDetected,
                DtsHdMaDetected: bsMeta.DtsHdMaDetected,
                DtsXDetected: bsMeta.DtsXDetected,
                AudioTracks: audioList.ToArray(),
                Error: null,
                DtsXProfile: bsMeta.DtsXProfile,
                ExpectedSpatialMode: expectedSpatialMode);
        }

        /// <summary>
        /// High-precision 120,000 Hz video timescale: EVERY standard cinema/broadcast frame rate
        /// (23.976=5005, 24=5000, 25=4800, 29.97=4004, 30=4000, 50=2400, 59.94=2002, 60=2000)
        /// is an EXACT INTEGER with 0.000 ms drift over multi-hour movies!
        /// </summary>
        internal const uint MkvVideoTimescale = 120000u;

        internal static double ResolveExactVideoTicksPerFrame(ulong defaultDurationNs)
        {
            if (defaultDurationNs == 0) return 5005.0; // default 23.976 fps (24000/1001)
            // Snap standard cinema/broadcast MKV nanosecond durations (which truncate fractional ns)
            if (defaultDurationNs >= 41_680_000UL && defaultDurationNs <= 41_740_000UL) return 5005.0; // 23.976 (24000/1001)
            if (defaultDurationNs >= 41_630_000UL && defaultDurationNs <= 41_679_999UL) return 5000.0; // 24.000
            if (defaultDurationNs >= 39_950_000UL && defaultDurationNs <= 40_050_000UL) return 4800.0; // 25.000
            if (defaultDurationNs >= 33_345_000UL && defaultDurationNs <= 33_400_000UL) return 4004.0; // 29.970 (30000/1001)
            if (defaultDurationNs >= 33_300_000UL && defaultDurationNs <= 33_344_999UL) return 4000.0; // 30.000
            if (defaultDurationNs >= 19_950_000UL && defaultDurationNs <= 20_050_000UL) return 2400.0; // 50.000
            if (defaultDurationNs >= 16_672_000UL && defaultDurationNs <= 16_705_000UL) return 2002.0; // 59.940 (60000/1001)
            if (defaultDurationNs >= 16_640_000UL && defaultDurationNs <= 16_671_999UL) return 2000.0; // 60.000
            return Math.Max(1.0, (double)defaultDurationNs * MkvVideoTimescale / 1_000_000_000.0);
        }

        private static SourceRemuxSummary RemuxMkv(
            IRangeReadableSource source,
            Stream output,
            IOpus512Encoder encoder,
            RemuxOptions opts)
        {
            long startTargetMs = opts.StartSec > 0.0 ? (long)Math.Round(opts.StartSec * 1000.0) : 0L;
            MkvHeaderScan scan;
            long seekClusterFileOffset = -1;
            Stream? singlePassStream = null;

            // Single-connection fast path when starting at 0s (avoids redundant HTTP reconnect on movie cold start!)
            if (startTargetMs <= 0)
            {
                singlePassStream = source.OpenStreamAt(0);
                scan = ScanMkvHeaders(singlePassStream);
            }
            else
            {
                using (var headerStream = source.OpenStreamAt(0))
                {
                    scan = ScanMkvHeaders(headerStream);
                }
                if (source.SupportsRange && scan.CuesRelOffset >= 0)
                {
                    seekClusterFileOffset = LookupMkvCueClusterOffset(source, scan.SegmentDataStart, scan.CuesRelOffset, scan.TimestampScaleNs, startTargetMs);
                }
            }

            try
            {
                SelectMkvTracks(scan.Tracks, opts.AudioTrackNumber, out var videoTrack, out var audioTrack);
                if (audioTrack == null)
                    throw new InvalidDataException("No audio track found in MKV source.");

                string? canonicalAudio = AudioDecoderFactory.NormalizeCodecName(audioTrack.CodecId);
                if (canonicalAudio == null)
                    throw new UnsupportedAudioCodecException("mkv", audioTrack.CodecId, audioTrack.Channels, $"Unsupported MKV audio codec '{audioTrack.CodecId}'.");

                double totalDurSec = scan.DurationTicks > 0 ? (scan.DurationTicks * scan.TimestampScaleNs) / 1_000_000_000.0 : 0.0;
                double remainingDurSec = totalDurSec > 0.0 ? Math.Max(0.0, totalDurSec - opts.StartSec) : 0.0;

                Fmp4VideoTrackConfig? videoCfg = videoTrack != null
                    ? MapMkvVideoCodec(videoTrack.CodecId, videoTrack.CodecPrivate, videoTrack.PixelWidth, videoTrack.PixelHeight)
                    : null;

                bool isAudioPcmInt = audioTrack.CodecId == "A_PCM/INT/LIT";
                bool isAudioPcmFloat = audioTrack.CodecId == "A_PCM/FLOAT/IEEE";
                bool isRawPcm = isAudioPcmInt || isAudioPcmFloat;

                var telemetry = opts.Telemetry ?? new SpatialTelemetryState();
                bool wantAuto714 = RemuxOptions.NormalizeLayoutMode(opts.LayoutMode) == "auto-714";
                bool wantNative710 = RemuxOptions.IsNative710Requested(opts.Plain71Mode);
                bool isTrue3dTrack = false;
                if ((wantAuto714 || (wantNative710 && audioTrack.Channels == 8)) && (canonicalAudio == "truehd" || canonicalAudio == "mlp" || canonicalAudio == "dts") && scan.FirstClusterFileOffset >= 0 && source.SupportsRange)
                {
                    long savedSinglePassPos = (singlePassStream != null && singlePassStream.CanSeek) ? singlePassStream.Position : -1;
                    try
                    {
                        byte[] peekBuf = new byte[512 * 1024];
                        int peekRead = source.ReadAt(scan.FirstClusterFileOffset, peekBuf, peekBuf.Length);
                        int audioFramesChecked = 0;
                        void ScanClusterPeek(Stream ps)
                        {
                            if (!TryReadElementHeader(ps, out uint pcid, out _) || pcid != 0x1F43B675) return;
                            int elemRead = 0;
                            while (elemRead < 256 && audioFramesChecked < 8 && !isTrue3dTrack && TryReadElementHeader(ps, out uint cid, out ulong csz))
                            {
                                elemRead++;
                                if (cid == 0x1F43B675) break;
                                if (cid == 0xA3 && csz < 16 * 1024 * 1024)
                                {
                                    if (TryPeekSimpleBlockForTrack(ps, csz, audioTrack, out byte[]? frame) && frame != null)
                                    {
                                        audioFramesChecked++;
                                        var bs = AudioBitstreamInspector.Inspect(canonicalAudio, frame);
                                        if (bs.AtmosDetected || bs.DtsXDetected) isTrue3dTrack = true;
                                    }
                                }
                                else if (cid == 0xA0 && csz < 4 * 1024 * 1024)
                                {
                                    byte[] grp = ReadElementPayload(ps, csz, 4 * 1024 * 1024);
                                    int gp = 0;
                                    while (gp < grp.Length && !isTrue3dTrack && audioFramesChecked < 8)
                                    {
                                        if (!TryReadElementHeaderSpan(grp, ref gp, out uint gid, out ulong gsz)) break;
                                        if (gid == 0xA1 && gp + (int)gsz <= grp.Length &&
                                            TryUnpackFirstFrameForTrack(grp.AsSpan(gp, (int)gsz), audioTrack, out byte[]? frame) && frame != null)
                                        {
                                            audioFramesChecked++;
                                            var bs = AudioBitstreamInspector.Inspect(canonicalAudio, frame);
                                            if (bs.AtmosDetected || bs.DtsXDetected) isTrue3dTrack = true;
                                        }
                                        gp += (int)gsz;
                                    }
                                }
                                else if (csz == ulong.MaxValue) break;
                                else SkipBytes(ps, (long)csz);
                            }
                        }

                        if (peekRead > 0)
                        {
                            try
                            {
                                using var peekMs = new MemoryStream(peekBuf, 0, peekRead, writable: false);
                                ScanClusterPeek(peekMs);
                            }
                            catch (InvalidDataException)
                            {
                                // 512 KiB peek buffer truncated mid-block (e.g. >512 KiB 4K HEVC IDR keyframe); fall through to streaming peek
                            }
                        }
                        if (audioFramesChecked == 0 && peekRead == peekBuf.Length)
                        {
                            // Fallback when first 4K video keyframe exceeded 512 KiB before first audio block
                            using var peekStream = source.OpenStreamAt(scan.FirstClusterFileOffset);
                            ScanClusterPeek(peekStream);
                        }
                    }
                    catch { }
                    finally
                    {
                        if (savedSinglePassPos >= 0 && singlePassStream != null)
                            singlePassStream.Position = savedSinglePassPos;
                    }
                }
                var iamfLayout = opts.ResolveIamfLayout(isTrue3dTrack, audioTrack.Channels, 0, out bool useNative710, out bool acquireWmLease);
                bool use714 = iamfLayout == Iamf512Builder.IamfLayoutKind.Layout714;
                string effUpmix = opts.ResolveEffectiveBedUpmix(useNative710);
                telemetry.SetLayout(Iamf512Builder.LayoutToString(iamfLayout));

                TrueHdOamd512Pipeline? thdPipeline = null;
                DtsX512Pipeline? dtsPipeline = null;
                IAudioFrameDecoder? decoder = null;

                if (!isRawPcm)
                {
                    if (canonicalAudio == "truehd" || canonicalAudio == "mlp")
                    {
                        thdPipeline = new TrueHdOamd512Pipeline(telemetry, render714: use714, forceBedOnly: useNative710);
                    }
                    else if (canonicalAudio == "dts")
                    {
                        var bedDec = AudioDecoderFactory.CreateForDtsBed(
                            audioTrack.Channels,
                            (int)Math.Round(audioTrack.SamplingFrequency),
                            audioTrack.CodecPrivate,
                            opts.AllowFfmpegCli);
                        dtsPipeline = new DtsX512Pipeline(bedDec, opts.EnableDtsXObjects, telemetry, render714: use714, forceBedOnly: useNative710);
                    }
                    else
                    {
                        decoder = AudioDecoderFactory.Create(canonicalAudio, audioTrack.Channels, (int)Math.Round(audioTrack.SamplingFrequency), audioTrack.CodecPrivate, opts.AllowFfmpegCli);
                    }
                }

                var muxer = new Fmp4Muxer(videoCfg, (ushort)encoder.PreSkipSamples, (uint)encoder.BitrateBps, iamfLayout);
                if (opts.PreserveSeekTimestamps && opts.StartSec > 0.0)
                {
                    ulong vInit = videoCfg != null ? (ulong)Math.Round(opts.StartSec * videoCfg.Timescale) : 0UL;
                    ulong aInit = (ulong)Math.Round(opts.StartSec * Fmp4Muxer.AudioTimescale);
                    muxer.SetInitialDecodeTimes(vInit, aInit);
                }

                var resampler = new PcmTo512FrameAccumulator(
                    canonicalAudio == "opus" ? 48000 : (int)Math.Round(audioTrack.SamplingFrequency),
                    Math.Clamp(audioTrack.Channels, 1, 8),
                    0,
                    effUpmix);
                resampler.SetOutput714(use714);

                IDisposable? wmLease = null;

                var pcmScratch = new List<short>(16384);
                var fragVideo = new List<Fmp4VideoSample>(64);
                var fragAudio = new List<byte[]>(128);
                long outBytes = 0;
                int totalVideo = 0, totalAudioTus = 0;
                double exactTicksPerVideoFrame = videoTrack != null
                    ? ResolveExactVideoTicksPerFrame(videoTrack.DefaultDurationNs)
                    : 5005.0;
                bool hasKnownVideoDuration = videoTrack != null && videoTrack.DefaultDurationNs > 0;
                long cumulativeVideoTicksEmitted = 0;
                long videoFrameSeq = 0;
                string decoderBackend = isRawPcm
                    ? "pcm-direct"
                    : (thdPipeline?.BackendName ?? dtsPipeline?.BackendName ?? decoder?.BackendName ?? "unknown");
                bool startedOutput = startTargetMs <= 0 || seekClusterFileOffset >= 0;
                bool hitMaxBytes = false;

                try
                {
                    if (acquireWmLease)
                        wmLease = (opts.WatermarkManager ?? AlsaWatermarkManager.Default).AcquireLease(useNative710 ? 0 : 1);
                    string elemLabel = use714 ? "7.1.4" : (useNative710 ? "7.1_Bed" : "5.1.2_MKV_Bridge");
                    byte[] init = muxer.BuildInitSegment("Main", elemLabel, opts.PreserveSeekTimestamps ? totalDurSec : remainingDurSec);
                    output.Write(init, 0, init.Length);
                    outBytes += init.Length;
                    if (opts.MaxOutputBytes > 0 && outBytes >= opts.MaxOutputBytes)
                        return new SourceRemuxSummary(true, "mkv", videoTrack?.CodecId, audioTrack.CodecId, audioTrack.Channels, (int)Math.Round(audioTrack.SamplingFrequency), 0, 0, outBytes, null, decoderBackend);

                    void FlushFragment()
                    {
                        if (fragVideo.Count == 0 && fragAudio.Count == 0) return;
                        byte[] frag = muxer.BuildFragment(fragAudio, fragVideo, syncVideoToAudioClock: !hasKnownVideoDuration);
                        output.Write(frag, 0, frag.Length);
                        outBytes += frag.Length;
                        fragVideo.Clear();
                        fragAudio.Clear();
                        if (opts.MaxOutputBytes > 0 && outBytes >= opts.MaxOutputBytes)
                            hitMaxBytes = true;
                    }

                    void EmitMkvFrame(ReadOnlySpan<short> frame960)
                    {
                        if (hitMaxBytes) return;
                        byte[][] subs = use714 ? encoder.EncodeFrame714(frame960) : encoder.EncodeFrame512(frame960);
                        fragAudio.Add(Iamf512Builder.PackTemporalUnitForIsobmff(subs));
                        totalAudioTus++;
                        if (fragAudio.Count >= 50 && videoTrack == null) FlushFragment();
                    }

                    void HandleSingleFrame(MkvTrackInfo track, ReadOnlySpan<byte> rawFrame, bool isKey, long ptsMs)
                    {
                        if (hitMaxBytes) return;
                        if (!startedOutput)
                        {
                            if (ptsMs < startTargetMs) return;
                            if (videoTrack != null && (track.TrackNumber != videoTrack.TrackNumber || !isKey)) return;
                            startedOutput = true;
                        }

                        byte[] frameBytes;
                        if (track.HeaderStripPrefix.Length > 0)
                        {
                            frameBytes = new byte[track.HeaderStripPrefix.Length + rawFrame.Length];
                            Buffer.BlockCopy(track.HeaderStripPrefix, 0, frameBytes, 0, track.HeaderStripPrefix.Length);
                            rawFrame.CopyTo(frameBytes.AsSpan(track.HeaderStripPrefix.Length));
                        }
                        else
                        {
                            frameBytes = rawFrame.ToArray();
                        }

                        if (videoTrack != null && track.TrackNumber == videoTrack.TrackNumber)
                        {
                            // Flush at keyframe boundaries OR every ~2s (100 Opus frames) for fast startup & low latency!
                            if ((isKey && (fragVideo.Count > 0 || fragAudio.Count >= 25)) || (fragVideo.Count >= 48 && fragAudio.Count >= 95))
                                FlushFragment();
                            if (hitMaxBytes) return;

                            videoFrameSeq++;
                            long nextCumTicks = (long)Math.Round(videoFrameSeq * exactTicksPerVideoFrame);
                            uint durTicks = (uint)Math.Max(1L, nextCumTicks - cumulativeVideoTicksEmitted);
                            cumulativeVideoTicksEmitted = nextCumTicks;
                            fragVideo.Add(new Fmp4VideoSample(frameBytes, durTicks, 0, isKey));
                            totalVideo++;
                        }
                        else if (track.TrackNumber == audioTrack.TrackNumber)
                        {
                            if (isRawPcm)
                            {
                                int bps = Math.Max(16, audioTrack.BitDepth);
                                int fb = Math.Max(1, audioTrack.Channels * (bps / 8));
                                int frames = frameBytes.Length / fb;
                                resampler.PushInterleavedBytes(frameBytes.AsSpan(0, frames * fb), frames, bps, isAudioPcmFloat, EmitMkvFrame);
                            }
                            else if (thdPipeline != null)
                            {
                                thdPipeline.PushPacket(frameBytes, resampler, EmitMkvFrame);
                            }
                            else if (dtsPipeline != null)
                            {
                                dtsPipeline.PushPacket(frameBytes, resampler, EmitMkvFrame);
                            }
                            else if (decoder != null)
                            {
                                pcmScratch.Clear();
                                decoder.DecodePacket(frameBytes, pcmScratch, out int decCh, out int decSr);
                                if (pcmScratch.Count > 0)
                                {
                                    telemetry.RecordFrame(SpatialModes.BedUpmix);
                                    resampler.ReconfigureIfChanged(decSr, decCh);
                                    int frames = pcmScratch.Count / Math.Max(1, decCh);
                                    resampler.PushInterleavedShorts(System.Runtime.InteropServices.CollectionsMarshalShim.AsSpan(pcmScratch), frames, EmitMkvFrame);
                                }
                            }
                        }
                    }

                    void HandleBlock(ReadOnlySpan<byte> blockData, ulong clusterTsTicks)
                    {
                        if (hitMaxBytes) return;
                        int bp = 0;
                        if (!TryReadVintSpan(blockData, ref bp, out ulong trackNum) || bp + 3 > blockData.Length) return;
                        short relTs = unchecked((short)((blockData[bp] << 8) | blockData[bp + 1]));
                        byte flags = blockData[bp + 2];
                        bp += 3;
                        int lacing = (flags >> 1) & 0x03;
                        bool isKey = (flags & 0x80) != 0;

                        MkvTrackInfo? target = (videoTrack != null && trackNum == videoTrack.TrackNumber)
                            ? videoTrack
                            : (trackNum == audioTrack.TrackNumber ? audioTrack : null);
                        if (target == null) return;

                        long ptsTicks = (long)clusterTsTicks + relTs;
                        long ptsMs = (long)Math.Round(ptsTicks * (scan.TimestampScaleNs / 1_000_000.0));
                        var payload = blockData.Slice(bp);

                        foreach (var slice in UnpackMkvLacing(payload, lacing))
                        {
                            HandleSingleFrame(target, payload.Slice(slice.Offset, slice.Length), isKey, ptsMs);
                            if (hitMaxBytes) return;
                        }
                    }

                    void ProcessCluster(Stream s, ulong clusterSize)
                    {
                        ulong clusterTs = 0;
                        long readInCluster = 0;
                        while (!hitMaxBytes && (clusterSize == ulong.MaxValue || (ulong)readInCluster < clusterSize))
                        {
                            if (!TryReadElementHeaderCounted(s, out uint cid, out ulong csz, out int hdrBytes)) break;
                            readInCluster += hdrBytes;
                            if (cid == 0x1F43B675)
                            {
                                ProcessCluster(s, csz);
                                return;
                            }
                            if (cid == 0xE7)
                            {
                                byte[] tsBytes = ReadElementPayload(s, csz, 16);
                                readInCluster += tsBytes.Length;
                                clusterTs = ReadBigEndianUint(tsBytes);
                            }
                            else if (cid == 0xA3)
                            {
                                byte[] blk = ReadElementPayload(s, csz, 8 * 1024 * 1024);
                                readInCluster += blk.Length;
                                HandleBlock(blk, clusterTs);
                            }
                            else if (cid == 0xA0)
                            {
                                byte[] grp = ReadElementPayload(s, csz, 8 * 1024 * 1024);
                                readInCluster += grp.Length;
                                int gp = 0;
                                while (!hitMaxBytes && gp < grp.Length)
                                {
                                    if (!TryReadElementHeaderSpan(grp, ref gp, out uint gid, out ulong gsz)) break;
                                    if (gid == 0xA1 && gp + (int)gsz <= grp.Length)
                                        HandleBlock(grp.AsSpan(gp, (int)gsz), clusterTs);
                                    gp += (int)gsz;
                                }
                            }
                            else
                            {
                                if (csz == ulong.MaxValue) break;
                                SkipBytes(s, (long)csz);
                                readInCluster += (long)csz;
                            }
                        }
                    }

                    if (singlePassStream != null && scan.FirstClusterFileOffset >= 0)
                    {
                        // Continue reading directly on the SAME already-open stream (0 reconnect latency!)
                        ProcessCluster(singlePassStream, scan.FirstClusterSize);
                        while (!hitMaxBytes && TryReadElementHeader(singlePassStream, out uint nid, out ulong nsz))
                        {
                            if (nid == 0x1F43B675) ProcessCluster(singlePassStream, nsz);
                            else if (nsz == ulong.MaxValue) break;
                            else SkipBytes(singlePassStream, (long)nsz);
                        }
                    }
                    else
                    {
                        long streamStartOffset = seekClusterFileOffset >= 0
                            ? seekClusterFileOffset
                            : (scan.FirstClusterFileOffset >= 0 ? scan.FirstClusterFileOffset : 0);

                        if (streamStartOffset >= 0)
                        {
                            using var mediaStream = source.OpenStreamAt(streamStartOffset);
                            while (!hitMaxBytes && TryReadElementHeader(mediaStream, out uint nid, out ulong nsz))
                            {
                                if (nid == 0x1F43B675) ProcessCluster(mediaStream, nsz);
                                else if (nsz == ulong.MaxValue) break;
                                else SkipBytes(mediaStream, (long)nsz);
                            }
                        }
                    }

                    if (!hitMaxBytes)
                    {
                        void EmitFlushFrame(ReadOnlySpan<short> frame960)
                        {
                            byte[][] subs = use714 ? encoder.EncodeFrame714(frame960) : encoder.EncodeFrame512(frame960);
                            fragAudio.Add(Iamf512Builder.PackTemporalUnitForIsobmff(subs));
                            totalAudioTus++;
                        }

                        if (dtsPipeline != null)
                        {
                            dtsPipeline.Flush(resampler, EmitFlushFrame);
                        }
                        else if (decoder != null)
                        {
                            pcmScratch.Clear();
                            decoder.Flush(pcmScratch, out int decCh, out int decSr);
                            if (pcmScratch.Count > 0)
                            {
                                resampler.ReconfigureIfChanged(decSr, decCh);
                                int frames = pcmScratch.Count / Math.Max(1, decCh);
                                resampler.PushInterleavedShorts(System.Runtime.InteropServices.CollectionsMarshalShim.AsSpan(pcmScratch), frames, EmitFlushFrame);
                            }
                        }

                        resampler.Flush(EmitFlushFrame);
                        FlushFragment();
                    }
                }
                finally
                {
                    wmLease?.Dispose();
                    thdPipeline?.Dispose();
                    dtsPipeline?.Dispose();
                    decoder?.Dispose();
                }

                return new SourceRemuxSummary(
                    true, "mkv", videoTrack?.CodecId, audioTrack.CodecId,
                    audioTrack.Channels, (int)Math.Round(audioTrack.SamplingFrequency),
                    totalVideo, totalAudioTus, outBytes, null, decoderBackend,
                    telemetry.ActiveMode, telemetry.Detail);
            }
            finally
            {
                singlePassStream?.Dispose();
            }
        }

        private static BitstreamMetadata MergeBitstreamMetadata(BitstreamMetadata a, BitstreamMetadata b) =>
            new BitstreamMetadata(
                AtmosDetected: a.AtmosDetected || b.AtmosDetected,
                DtsHdMaDetected: a.DtsHdMaDetected || b.DtsHdMaDetected,
                DtsXDetected: a.DtsXDetected || b.DtsXDetected,
                Eac3Detected: a.Eac3Detected || b.Eac3Detected,
                DtsXProfile: b.DtsXProfile ?? a.DtsXProfile);

        /// <summary>
        /// Reads only the TrackNumber VINT of an MKV SimpleBlock (0xA3) before deciding whether to skip
        /// (avoiding multi-MB RAM allocations for 4K video IDR keyframes during audio bitstream peeking).
        /// </summary>
        private static bool TryPeekSimpleBlockForTrack(Stream s, ulong blockSize, MkvTrackInfo track, out byte[]? frame)
        {
            frame = null;
            if (blockSize < 4 || blockSize > 16 * 1024 * 1024)
            {
                if (blockSize > 0 && blockSize != ulong.MaxValue) SkipBytes(s, (long)blockSize);
                return false;
            }
            int b0 = s.ReadByte();
            if (b0 < 0) throw new InvalidDataException("Truncated EBML SimpleBlock.");
            int vlen = VintLength((byte)b0);
            if (vlen < 1 || vlen > 8 || (ulong)vlen + 3 > blockSize)
            {
                SkipBytes(s, (long)blockSize - 1);
                return false;
            }
            Span<byte> hdr = stackalloc byte[8];
            hdr[0] = (byte)b0;
            if (vlen > 1)
            {
                int got = 0;
                while (got < vlen - 1)
                {
                    int r = s.ReadByte();
                    if (r < 0) throw new InvalidDataException("Truncated EBML SimpleBlock track VINT.");
                    hdr[1 + got] = (byte)r;
                    got++;
                }
            }
            int bp = 0;
            if (!TryReadVintSpan(hdr.Slice(0, vlen), ref bp, out ulong trackNum))
            {
                SkipBytes(s, (long)blockSize - vlen);
                return false;
            }
            if (trackNum != track.TrackNumber)
            {
                SkipBytes(s, (long)blockSize - vlen);
                return false;
            }
            if (blockSize > 4 * 1024 * 1024)
            {
                SkipBytes(s, (long)blockSize - vlen);
                return false;
            }
            byte[] blk = new byte[(int)blockSize];
            hdr.Slice(0, vlen).CopyTo(blk);
            int rem = blk.Length - vlen;
            if (rem > 0 && ReadExact(s, blk, vlen, rem) < rem)
                throw new InvalidDataException("Truncated EBML SimpleBlock payload.");
            return TryUnpackFirstFrameForTrack(blk, track, out frame);
        }

        private static bool TryUnpackFirstFrameForTrack(ReadOnlySpan<byte> blockData, MkvTrackInfo track, out byte[]? frame)
        {
            frame = null;
            int bp = 0;
            if (!TryReadVintSpan(blockData, ref bp, out ulong trackNum) || bp + 3 > blockData.Length) return false;
            if (trackNum != track.TrackNumber) return false;
            int lacing = (blockData[bp + 2] >> 1) & 0x03;
            bp += 3;
            var payload = blockData.Slice(bp);
            var slices = UnpackMkvLacing(payload, lacing);
            if (slices.Count == 0) return false;
            var s0 = slices[0];
            frame = new byte[track.HeaderStripPrefix.Length + s0.Length];
            if (track.HeaderStripPrefix.Length > 0)
                Buffer.BlockCopy(track.HeaderStripPrefix, 0, frame, 0, track.HeaderStripPrefix.Length);
            payload.Slice(s0.Offset, s0.Length).CopyTo(frame.AsSpan(track.HeaderStripPrefix.Length));
            return true;
        }

        /// <summary>
        /// Unpacks MKV SimpleBlock/Block lacing modes: 0=None, 1=Xiph, 2=Fixed-size, 3=EBML.
        /// </summary>
        internal static List<(int Offset, int Length)> UnpackMkvLacing(ReadOnlySpan<byte> payload, int lacingMode)
        {
            var res = new List<(int, int)>(4);
            if (payload.Length == 0) return res;
            if (lacingMode == 0)
            {
                res.Add((0, payload.Length));
                return res;
            }
            if (payload.Length < 2) return res;

            int numFrames = payload[0] + 1;
            int pos = 1;

            if (lacingMode == 2) // Fixed-size lacing
            {
                int rem = payload.Length - pos;
                if (rem <= 0 || rem % numFrames != 0) return res;
                int sz = rem / numFrames;
                for (int i = 0; i < numFrames; i++) res.Add((pos + i * sz, sz));
                return res;
            }

            int[] sizes = new int[numFrames];
            int sum = 0;
            if (lacingMode == 1) // Xiph lacing
            {
                for (int i = 0; i < numFrames - 1; i++)
                {
                    int sz = 0;
                    while (pos < payload.Length)
                    {
                        byte b = payload[pos++];
                        sz += b;
                        if (b < 255) break;
                    }
                    sizes[i] = sz;
                    sum += sz;
                }
            }
            else if (lacingMode == 3) // EBML lacing
            {
                if (!TryReadVintSpan(payload, ref pos, out ulong firstSz)) return res;
                sizes[0] = (int)firstSz;
                sum = sizes[0];
                long prev = sizes[0];
                for (int i = 1; i < numFrames - 1; i++)
                {
                    if (!TryReadSignedVintSpan(payload, ref pos, out long delta)) return res;
                    prev += delta;
                    if (prev < 0) return res;
                    sizes[i] = (int)prev;
                    sum += sizes[i];
                }
            }

            int lastSz = payload.Length - pos - sum;
            if (lastSz < 0) return res;
            sizes[numFrames - 1] = lastSz;

            int off = pos;
            for (int i = 0; i < numFrames; i++)
            {
                if (off + sizes[i] > payload.Length) break;
                res.Add((off, sizes[i]));
                off += sizes[i];
            }
            return res;
        }

        private static long LookupMkvCueClusterOffset(IRangeReadableSource source, long segDataStart, long cuesRelOff, ulong tsScaleNs, long targetMs)
        {
            try
            {
                long absCues = segDataStart + cuesRelOff;
                byte[] hdr = new byte[12];
                if (source.ReadAt(absCues, hdr, 12) < 4) return -1;
                int p = 0;
                if (!TryReadElementHeaderSpan(hdr, ref p, out uint id, out ulong sz) || id != 0x1C53BB6B || sz > 4 * 1024 * 1024)
                    return -1;
                byte[] cues = new byte[(int)sz];
                if (source.ReadAt(absCues + p, cues, cues.Length) < cues.Length) return -1;

                long bestClusterRel = -1;
                int cp = 0;
                while (cp < cues.Length)
                {
                    if (!TryReadElementHeaderSpan(cues, ref cp, out uint cid, out ulong csz)) break;
                    if (cid == 0xBB && cp + (int)csz <= cues.Length) // CuePoint
                    {
                        var pt = cues.AsSpan(cp, (int)csz);
                        ulong cueTime = 0;
                        long clusterPos = -1;
                        int pp = 0;
                        while (pp < pt.Length)
                        {
                            if (!TryReadElementHeaderSpan(pt, ref pp, out uint pid, out ulong psz)) break;
                            if (pp + (int)psz > pt.Length) break;
                            if (pid == 0xB3) cueTime = ReadBigEndianUint(pt.Slice(pp, (int)psz));
                            else if (pid == 0xB7) // CueTrackPositions
                            {
                                var tp = pt.Slice(pp, (int)psz);
                                int tpp = 0;
                                while (tpp < tp.Length)
                                {
                                    if (!TryReadElementHeaderSpan(tp, ref tpp, out uint tid, out ulong tsz)) break;
                                    if (tpp + (int)tsz > tp.Length) break;
                                    if (tid == 0xF1 && clusterPos < 0) clusterPos = (long)ReadBigEndianUint(tp.Slice(tpp, (int)tsz));
                                    tpp += (int)tsz;
                                }
                            }
                            pp += (int)psz;
                        }
                        long cueMs = (long)Math.Round(cueTime * (tsScaleNs / 1_000_000.0));
                        if (cueMs <= targetMs && clusterPos >= 0) bestClusterRel = clusterPos;
                        else if (cueMs > targetMs) break;
                    }
                    cp += (int)csz;
                }
                return bestClusterRel >= 0 ? segDataStart + bestClusterRel : -1;
            }
            catch
            {
                return -1;
            }
        }

        private static void SelectMkvTracks(List<MkvTrackInfo> tracks, int? explicitAudioTrack, out MkvTrackInfo? videoTrack, out MkvTrackInfo? audioTrack)
        {
            videoTrack = null;
            audioTrack = null;
            int bestScore = -1;
            foreach (var t in tracks)
            {
                if (t.TrackType == 1 && videoTrack == null && MapMkvVideoCodec(t.CodecId, t.CodecPrivate, t.PixelWidth, t.PixelHeight) != null)
                    videoTrack = t;
                else if (t.TrackType == 2)
                {
                    if (explicitAudioTrack.HasValue && (int)t.TrackNumber == explicitAudioTrack.Value)
                    {
                        audioTrack = t;
                        bestScore = int.MaxValue;
                    }
                    else
                    {
                        int sc = ScoreAudioCodecPriority(t.CodecId, t.Channels);
                        if (sc > bestScore) { bestScore = sc; audioTrack = t; }
                    }
                }
            }
        }

        private static Fmp4VideoTrackConfig? MapMkvVideoCodec(string codecId, byte[] codecPrivate, ushort width, ushort height)
        {
            if (codecPrivate == null || codecPrivate.Length < 4) return null;
            ushort w = width > 0 ? width : (ushort)1920;
            ushort h = height > 0 ? height : (ushort)1080;
            if (codecId == "V_MPEG4/ISO/AVC")
                return new Fmp4VideoTrackConfig("avc1", "avcC", codecPrivate, w, h, MkvVideoTimescale);
            if (codecId == "V_MPEGH/ISO/HEVC")
                return new Fmp4VideoTrackConfig("hvc1", "hvcC", codecPrivate, w, h, MkvVideoTimescale);
            if (codecId == "V_AV1")
                return new Fmp4VideoTrackConfig("av01", "av1C", codecPrivate, w, h, MkvVideoTimescale);
            return null;
        }

        // ---------------------------------------------------------------------
        // Channel Mapper + 250 Hz Ambient HPF Height Extractor + 48 kHz Resampler
        // IAMF 5.1.2 order: [0]=FL, [1]=FR, [2]=SL, [3]=SR, [4]=TFL, [5]=TFR, [6]=FC, [7]=LFE
        // ---------------------------------------------------------------------
        internal delegate void Frame960Callback(ReadOnlySpan<short> frame);

        internal sealed class PcmTo512FrameAccumulator
        {
            private int _srcRate;
            private int _srcChannels;
            private readonly uint _channelMask;
            private string _upmixMode;
            private readonly short[] _outFrame = new short[ChannelId512Generator.FrameSamples * 8];
            private readonly short[] _outFrame714 = new short[ChannelId512Generator.FrameSamples * 12];
            private readonly short[] _dspIn71 = new short[ChannelId512Generator.FrameSamples * 8];
            private readonly V5aPuristHilbert510 _v5a = new V5aPuristHilbert510();
            private readonly V5bActiveMatrixVelvet _v5b = new V5bActiveMatrixVelvet();
            private bool _output714;
            private bool _useBlockDsp;
            private bool _pendingInBlockDsp;
            private int _dspStartPos;
            private int _outPos;
            private double _srcPhase;
            private double _step;

            // Legacy 1-pole high-pass filter (~250 Hz @ 48 kHz, alpha=0.968) retained for compatibility modes
            private const double HpfAlpha = 0.968;
            private double _hpfPrevInL, _hpfPrevOutL;
            private double _hpfPrevInR, _hpfPrevOutR;

            public PcmTo512FrameAccumulator(int srcRate, int srcChannels, uint channelMask, string upmixMode)
            {
                _srcRate = Math.Max(8000, srcRate);
                _srcChannels = Math.Clamp(srcChannels, 1, 12);
                _channelMask = channelMask;
                _upmixMode = RemuxOptions.NormalizeUpmixMode(upmixMode);
                _step = (double)_srcRate / 48000.0;
                UpdateBlockDspFlag();
            }

            public string UpmixMode => _upmixMode;
            public bool Output714 => _output714;

            public void SetOutput714(bool enable714)
            {
                if (enable714 == _output714) return;
                if (_pendingInBlockDsp) FlushPendingBlockDspToOutFrame();
                if (_outPos > 0)
                {
                    if (enable714)
                    {
                        bool srcWas710 = _upmixMode == "native-710-iamf";
                        for (int i = 0; i < _outPos; i++)
                        {
                            int s = i * 8, d = i * 12;
                            _outFrame714[d + 0] = _outFrame[s + 0]; // FL
                            _outFrame714[d + 1] = _outFrame[s + 1]; // FR
                            _outFrame714[d + 2] = _outFrame[s + 2]; // SL
                            _outFrame714[d + 3] = _outFrame[s + 3]; // SR
                            _outFrame714[d + 4] = srcWas710 ? _outFrame[s + 4] : (short)0; // BL
                            _outFrame714[d + 5] = srcWas710 ? _outFrame[s + 5] : (short)0; // BR
                            _outFrame714[d + 6] = srcWas710 ? (short)0 : _outFrame[s + 4]; // TFL
                            _outFrame714[d + 7] = srcWas710 ? (short)0 : _outFrame[s + 5]; // TFR
                            _outFrame714[d + 8] = 0; // TBL
                            _outFrame714[d + 9] = 0; // TBR
                            _outFrame714[d + 10] = _outFrame[s + 6]; // FC
                            _outFrame714[d + 11] = _outFrame[s + 7]; // LFE
                        }
                    }
                    else
                    {
                        bool dstIs710 = _upmixMode == "native-710-iamf";
                        for (int i = 0; i < _outPos; i++)
                        {
                            int s = i * 12, d = i * 8;
                            _outFrame[d + 0] = _outFrame714[s + 0];
                            _outFrame[d + 1] = _outFrame714[s + 1];
                            _outFrame[d + 2] = _outFrame714[s + 2];
                            _outFrame[d + 3] = _outFrame714[s + 3];
                            _outFrame[d + 4] = dstIs710 ? _outFrame714[s + 4] : _outFrame714[s + 6];
                            _outFrame[d + 5] = dstIs710 ? _outFrame714[s + 5] : _outFrame714[s + 7];
                            _outFrame[d + 6] = _outFrame714[s + 10];
                            _outFrame[d + 7] = _outFrame714[s + 11];
                        }
                    }
                }
                _output714 = enable714;
                UpdateBlockDspFlag();
            }

            public void SetUpmixMode(string upmixMode)
            {
                string next = RemuxOptions.NormalizeUpmixMode(upmixMode);
                if (next != _upmixMode)
                {
                    if (_pendingInBlockDsp) FlushPendingBlockDspToOutFrame();
                    _upmixMode = next;
                    UpdateBlockDspFlag();
                }
            }

            private void UpdateBlockDspFlag()
            {
                _useBlockDsp = !_output714
                    && _channelMask != 0x0000503Fu
                    && (_srcChannels == 8 || _srcChannels == 6)
                    && (_upmixMode == "diffuse-height" || _upmixMode == "purist-510");
            }

            public void ReconfigureIfChanged(int srcRate, int srcChannels)
            {
                int r = Math.Max(8000, srcRate);
                int c = Math.Clamp(srcChannels, 1, 12);
                if (r != _srcRate || c != _srcChannels)
                {
                    if (_pendingInBlockDsp) FlushPendingBlockDspToOutFrame();
                    _srcRate = r;
                    _srcChannels = c;
                    _step = (double)_srcRate / 48000.0;
                    UpdateBlockDspFlag();
                }
            }

            public void PushInterleavedBytes(ReadOnlySpan<byte> bytes, int frames, int bitsPerSample, bool isFloat, Frame960Callback onFrame960)
            {
                Span<short> srcSample = stackalloc short[12];
                int bps = bitsPerSample / 8;
                int stride = _srcChannels * bps;
                if (_srcRate == 48000)
                {
                    for (int f = 0; f < frames; f++)
                    {
                        int off = f * stride;
                        for (int c = 0; c < _srcChannels; c++)
                            srcSample[c] = DecodeSampleToShort(bytes.Slice(off + c * bps, bps), bitsPerSample, isFloat);
                        EmitMappedSample(srcSample, onFrame960);
                    }
                }
                else
                {
                    while (_srcPhase < frames)
                    {
                        int idx = Math.Min(frames - 1, (int)_srcPhase);
                        int off = idx * stride;
                        for (int c = 0; c < _srcChannels; c++)
                            srcSample[c] = DecodeSampleToShort(bytes.Slice(off + c * bps, bps), bitsPerSample, isFloat);
                        EmitMappedSample(srcSample, onFrame960);
                        _srcPhase += _step;
                    }
                    _srcPhase -= frames;
                }
            }

            public void PushInterleavedShorts(ReadOnlySpan<short> pcm, int frames, Frame960Callback onFrame960)
            {
                Span<short> srcSample = stackalloc short[12];
                if (_srcRate == 48000)
                {
                    for (int f = 0; f < frames; f++)
                    {
                        int off = f * _srcChannels;
                        for (int c = 0; c < _srcChannels; c++) srcSample[c] = pcm[off + c];
                        EmitMappedSample(srcSample, onFrame960);
                    }
                }
                else
                {
                    while (_srcPhase < frames)
                    {
                        int idx = Math.Min(frames - 1, (int)_srcPhase);
                        int off = idx * _srcChannels;
                        for (int c = 0; c < _srcChannels; c++) srcSample[c] = pcm[off + c];
                        EmitMappedSample(srcSample, onFrame960);
                        _srcPhase += _step;
                    }
                    _srcPhase -= frames;
                }
            }

            /// <summary>
            /// Direct bypass for already-rendered 8-channel IAMF 5.1.2 samples
            /// ([0]=FL,[1]=FR,[2]=SL,[3]=SR,[4]=TFL,[5]=TFR,[6]=FC,[7]=LFE) from TrueHD OAMD or DTS:X XLL-X.
            /// Still resamples cleanly to 48 kHz when source is 96 kHz.
            /// </summary>
            public void PushNative512Shorts(ReadOnlySpan<short> pcm512, int frames, Frame960Callback onFrame960)
            {
                if (frames <= 0) return;
                if (_pendingInBlockDsp) FlushPendingBlockDspToOutFrame();
                if (_srcRate == 48000)
                {
                    for (int f = 0; f < frames; f++)
                    {
                        int srcOff = f * 8;
                        int dst = _outPos * 8;
                        for (int c = 0; c < 8; c++) _outFrame[dst + c] = pcm512[srcOff + c];
                        _outPos++;
                        if (_outPos == ChannelId512Generator.FrameSamples)
                        {
                            onFrame960(_outFrame);
                            _outPos = 0;
                        }
                    }
                }
                else
                {
                    while (_srcPhase < frames)
                    {
                        int idx = Math.Min(frames - 1, (int)_srcPhase);
                        int srcOff = idx * 8;
                        int dst = _outPos * 8;
                        for (int c = 0; c < 8; c++) _outFrame[dst + c] = pcm512[srcOff + c];
                        _outPos++;
                        if (_outPos == ChannelId512Generator.FrameSamples)
                        {
                            onFrame960(_outFrame);
                            _outPos = 0;
                        }
                        _srcPhase += _step;
                    }
                    _srcPhase -= frames;
                }
            }

            /// <summary>
            /// Direct bypass for already-rendered 12-channel IAMF 7.1.4 samples
            /// ([0]=FL,[1]=FR,[2]=SL,[3]=SR,[4]=BL,[5]=BR,[6]=TFL,[7]=TFR,[8]=TBL,[9]=TBR,[10]=FC,[11]=LFE)
            /// from TrueHD OAMD or DTS:X XLL-X / D0-D4. Resamples cleanly to 48 kHz when source is 96 kHz.
            /// </summary>
            public void PushNative714Shorts(ReadOnlySpan<short> pcm714, int frames, Frame960Callback onFrame960)
            {
                if (frames <= 0) return;
                if (!_output714) SetOutput714(true);
                if (_srcRate == 48000)
                {
                    for (int f = 0; f < frames; f++)
                    {
                        int srcOff = f * 12;
                        int dst = _outPos * 12;
                        for (int c = 0; c < 12; c++) _outFrame714[dst + c] = pcm714[srcOff + c];
                        _outPos++;
                        if (_outPos == ChannelId512Generator.FrameSamples)
                        {
                            onFrame960(_outFrame714);
                            _outPos = 0;
                        }
                    }
                }
                else
                {
                    while (_srcPhase < frames)
                    {
                        int idx = Math.Min(frames - 1, (int)_srcPhase);
                        int srcOff = idx * 12;
                        int dst = _outPos * 12;
                        for (int c = 0; c < 12; c++) _outFrame714[dst + c] = pcm714[srcOff + c];
                        _outPos++;
                        if (_outPos == ChannelId512Generator.FrameSamples)
                        {
                            onFrame960(_outFrame714);
                            _outPos = 0;
                        }
                        _srcPhase += _step;
                    }
                    _srcPhase -= frames;
                }
            }

            public void Flush(Frame960Callback onFrame960)
            {
                if (_outPos == 0) return;
                if (_output714)
                {
                    _outFrame714.AsSpan(_outPos * 12).Clear();
                    onFrame960(_outFrame714);
                }
                else if (_pendingInBlockDsp)
                {
                    _dspIn71.AsSpan(_outPos * 8).Clear();
                    _outPos = ChannelId512Generator.FrameSamples;
                    FlushPendingBlockDspToOutFrame();
                    onFrame960(_outFrame);
                }
                else
                {
                    _outFrame.AsSpan(_outPos * 8).Clear();
                    onFrame960(_outFrame);
                }
                _outPos = 0;
                _pendingInBlockDsp = false;
                _dspStartPos = 0;
            }

            public void Reset()
            {
                _outPos = 0;
                _output714 = false;
                _pendingInBlockDsp = false;
                _dspStartPos = 0;
                _srcPhase = 0.0;
                _hpfPrevInL = 0;
                _hpfPrevOutL = 0;
                _hpfPrevInR = 0;
                _hpfPrevOutR = 0;
                _v5a.Reset();
                _v5b.Reset();
                _dspIn71.AsSpan().Clear();
                _outFrame.AsSpan().Clear();
                _outFrame714.AsSpan().Clear();
                UpdateBlockDspFlag();
            }

            private unsafe void FlushPendingBlockDspToOutFrame()
            {
                if (!_pendingInBlockDsp) return;
                int count = _outPos - _dspStartPos;
                if (count > 0)
                {
                    bool foldRears = _srcChannels == 8;
                    fixed (short* pSrc = _dspIn71)
                    fixed (short* pDst = _outFrame)
                    {
                        short* srcPtr = pSrc + (_dspStartPos * 8);
                        short* dstPtr = pDst + (_dspStartPos * 8);
                        if (_upmixMode == "purist-510")
                            _v5a.ProcessSamples(srcPtr, dstPtr, count, foldRears);
                        else
                            _v5b.ProcessSamples(srcPtr, dstPtr, count, foldRears);
                    }
                }
                _pendingInBlockDsp = false;
                _dspStartPos = 0;
            }

            private void EmitMappedSample(ReadOnlySpan<short> src, Frame960Callback onFrame960)
            {
                if (_output714)
                {
                    // Bed-fallback / DTS:X F0-gate frame inside an active 7.1.4 stream:
                    // keep discrete 7.1 bed with silent 4 heights [FL,FR,SL,SR,BL,BR,0,0,0,0,FC,LFE].
                    int d12 = _outPos * 12;
                    _outFrame714[d12 + 0] = _srcChannels >= 2 ? src[0] : (short)0;
                    _outFrame714[d12 + 1] = _srcChannels >= 2 ? src[1] : (short)0;
                    _outFrame714[d12 + 2] = _srcChannels >= 8 ? src[6] : (_srcChannels >= 6 ? src[4] : (short)0);
                    _outFrame714[d12 + 3] = _srcChannels >= 8 ? src[7] : (_srcChannels >= 6 ? src[5] : (short)0);
                    _outFrame714[d12 + 4] = _srcChannels >= 8 ? src[4] : (short)0;
                    _outFrame714[d12 + 5] = _srcChannels >= 8 ? src[5] : (short)0;
                    _outFrame714[d12 + 6] = _srcChannels >= 12 ? src[8] : (short)0;
                    _outFrame714[d12 + 7] = _srcChannels >= 12 ? src[9] : (short)0;
                    _outFrame714[d12 + 8] = _srcChannels >= 12 ? src[10] : (short)0;
                    _outFrame714[d12 + 9] = _srcChannels >= 12 ? src[11] : (short)0;
                    _outFrame714[d12 + 10] = _srcChannels == 1 ? src[0] : (_srcChannels >= 6 ? src[2] : (short)0);
                    _outFrame714[d12 + 11] = _srcChannels >= 6 ? src[3] : (short)0;
                    _outPos++;
                    if (_outPos == ChannelId512Generator.FrameSamples)
                    {
                        onFrame960(_outFrame714);
                        _outPos = 0;
                    }
                    return;
                }

                int dst = _outPos * 8;
                if (_useBlockDsp)
                {
                    if (!_pendingInBlockDsp)
                    {
                        _pendingInBlockDsp = true;
                        _dspStartPos = _outPos;
                    }
                    // Stage canonical SMPTE 7.1 [FL, FR, FC, LFE, BL, BR, SL, SR] into zero-GC 960-sample frame buffer
                    _dspIn71[dst + 0] = src[0];
                    _dspIn71[dst + 1] = src[1];
                    _dspIn71[dst + 2] = src[2];
                    _dspIn71[dst + 3] = src[3];
                    if (_srcChannels == 8)
                    {
                        _dspIn71[dst + 4] = src[4]; // BL
                        _dspIn71[dst + 5] = src[5]; // BR
                        _dspIn71[dst + 6] = src[6]; // SL
                        _dspIn71[dst + 7] = src[7]; // SR
                    }
                    else // 6-ch SMPTE 5.1: BL/BR=0, SL/SR=src[4..5]
                    {
                        _dspIn71[dst + 4] = 0;
                        _dspIn71[dst + 5] = 0;
                        _dspIn71[dst + 6] = src[4];
                        _dspIn71[dst + 7] = src[5];
                    }
                    _outPos++;
                    if (_outPos == ChannelId512Generator.FrameSamples)
                    {
                        FlushPendingBlockDspToOutFrame();
                        onFrame960(_outFrame);
                        _outPos = 0;
                    }
                    return;
                }

                if (_pendingInBlockDsp) FlushPendingBlockDspToOutFrame();

                short fl = 0, fr = 0, sl = 0, sr = 0, tfl = 0, tfr = 0, fc = 0, lfe = 0;

                switch (_srcChannels)
                {
                    case 1:
                        fc = src[0];
                        break;
                    case 2:
                        fl = src[0]; fr = src[1];
                        break;
                    case 6: // SMPTE 5.1: FL, FR, FC, LFE, SL, SR
                        fl = src[0]; fr = src[1]; fc = src[2]; lfe = src[3]; sl = src[4]; sr = src[5];
                        if (_upmixMode == "elevate-surrounds")
                        {
                            tfl = ClampShort(0.55 * ApplyHpfL(sl));
                            tfr = ClampShort(0.55 * ApplyHpfR(sr));
                        }
                        break;
                    case 8:
                        // Default 8-ch SMPTE 7.1 (TrueHD / DTS-HD MA / E-AC-3 / WAV 0x63F): FL, FR, FC, LFE, BL, BR, SL, SR
                        // Explicit 5.1.2 WAV mask (0x503F): FL, FR, FC, LFE, SL, SR, TFL, TFR
                        fl = src[0]; fr = src[1]; fc = src[2]; lfe = src[3];
                        if (_channelMask == 0x0000503Fu)
                        {
                            sl = src[4]; sr = src[5]; tfl = src[6]; tfr = src[7];
                        }
                        else if (_upmixMode == "native-710-iamf")
                        {
                            // Native discrete IAMF 7.1.0 (loudspeaker_layout=5): [FL, FR, SL, SR, BL, BR, FC, LFE]
                            // Slots [4]/[5] carry discrete BL/BR (coupled pair #3) instead of TFL/TFR!
                            sl = src[6]; sr = src[7]; tfl = src[4]; tfr = src[5];
                        }
                        else if (_upmixMode == "rear-to-height")
                        {
                            // Legacy compatibility mode: 1:1 BL/BR -> TFL/TFR (not recommended for plain 7.1)
                            sl = src[6]; sr = src[7]; tfl = src[4]; tfr = src[5];
                        }
                        else if (_upmixMode == "elevate-surrounds")
                        {
                            // Legacy compatibility mode: Side surrounds + blended rear bed on SL/SR,
                            // 250 Hz high-passed rear+side cues on TFL/TFR
                            sl = ClampShort(src[6] + 0.35 * src[4]);
                            sr = ClampShort(src[7] + 0.35 * src[5]);
                            tfl = ClampShort(ApplyHpfL(0.75 * src[4] + 0.25 * src[6]));
                            tfr = ClampShort(ApplyHpfR(0.75 * src[5] + 0.25 * src[7]));
                        }
                        else // "direct" (legacy compatibility, not recommended for 7.1)
                        {
                            if (_channelMask == 0x0000063Fu)
                            {
                                sl = ClampShort(src[6] + 0.5 * src[4]);
                                sr = ClampShort(src[7] + 0.5 * src[5]);
                            }
                            else
                            {
                                sl = src[4]; sr = src[5]; tfl = src[6]; tfr = src[7];
                            }
                        }
                        break;
                    default:
                        fl = src[0];
                        if (_srcChannels > 1) fr = src[1];
                        if (_srcChannels > 2) fc = src[2];
                        if (_srcChannels > 3) lfe = src[3];
                        if (_srcChannels > 4) sl = src[4];
                        if (_srcChannels > 5) sr = src[5];
                        if (_srcChannels > 6) tfl = src[6];
                        if (_srcChannels > 7) tfr = src[7];
                        break;
                }

                _outFrame[dst + 0] = fl;
                _outFrame[dst + 1] = fr;
                _outFrame[dst + 2] = sl;
                _outFrame[dst + 3] = sr;
                _outFrame[dst + 4] = tfl;
                _outFrame[dst + 5] = tfr;
                _outFrame[dst + 6] = fc;
                _outFrame[dst + 7] = lfe;

                _outPos++;
                if (_outPos == ChannelId512Generator.FrameSamples)
                {
                    onFrame960(_outFrame);
                    _outPos = 0;
                }
            }

            private double ApplyHpfL(double x)
            {
                double y = HpfAlpha * (_hpfPrevOutL + x - _hpfPrevInL);
                _hpfPrevInL = x; _hpfPrevOutL = y;
                return y;
            }

            private double ApplyHpfR(double x)
            {
                double y = HpfAlpha * (_hpfPrevOutR + x - _hpfPrevInR);
                _hpfPrevInR = x; _hpfPrevOutR = y;
                return y;
            }

            private static short ClampShort(double v)
            {
                int iv = (int)Math.Round(v);
                if (iv > short.MaxValue) return short.MaxValue;
                if (iv < short.MinValue) return short.MinValue;
                return (short)iv;
            }

            private static short DecodeSampleToShort(ReadOnlySpan<byte> b, int bits, bool isFloat)
            {
                if (isFloat && bits == 32)
                {
                    float fv = BitConverter.ToSingle(b);
                    int iv = (int)Math.Round(Math.Clamp(fv, -1.0f, 1.0f) * 32767.0f);
                    return (short)Math.Clamp(iv, short.MinValue, short.MaxValue);
                }
                if (bits == 16) return (short)(b[0] | (b[1] << 8));
                if (bits == 24) return (short)(b[1] | (b[2] << 8));
                if (bits == 32) return (short)(b[2] | (b[3] << 8));
                return 0;
            }
        }

        // ---------------------------------------------------------------------
        // EBML Primitives
        // ---------------------------------------------------------------------
        private static void ParseMkvSeekHead(byte[] data, ref long cuesRelOffset)
        {
            int pos = 0;
            while (pos < data.Length)
            {
                if (!TryReadElementHeaderSpan(data, ref pos, out uint id, out ulong sz)) break;
                if (id == 0x4DBB && pos + (int)sz <= data.Length) // Seek
                {
                    var entry = data.AsSpan(pos, (int)sz);
                    uint seekId = 0;
                    long seekPos = -1;
                    int ep = 0;
                    while (ep < entry.Length)
                    {
                        if (!TryReadElementHeaderSpan(entry, ref ep, out uint eid, out ulong esz)) break;
                        if (ep + (int)esz > entry.Length) break;
                        if (eid == 0x53AB) seekId = (uint)ReadBigEndianUint(entry.Slice(ep, (int)esz));
                        else if (eid == 0x53AC) seekPos = (long)ReadBigEndianUint(entry.Slice(ep, (int)esz));
                        ep += (int)esz;
                    }
                    if (seekId == 0x1C53BB6B && seekPos >= 0) cuesRelOffset = seekPos;
                }
                pos += (int)sz;
            }
        }

        private static void ParseMkvInfo(byte[] data, ref ulong timestampScaleNs, ref double durationTicks)
        {
            int pos = 0;
            while (pos < data.Length)
            {
                if (!TryReadElementHeaderSpan(data, ref pos, out uint id, out ulong sz)) break;
                if (pos + (int)sz > data.Length) break;
                if (id == 0x2AD7B1 && sz <= 8)
                    timestampScaleNs = ReadBigEndianUint(data.AsSpan(pos, (int)sz));
                else if (id == 0x4489 && (sz == 4 || sz == 8))
                    durationTicks = ReadBigEndianFloat(data.AsSpan(pos, (int)sz));
                pos += (int)sz;
            }
        }

        private static void ParseMkvTracks(byte[] data, List<MkvTrackInfo> tracks)
        {
            int pos = 0;
            while (pos < data.Length)
            {
                if (!TryReadElementHeaderSpan(data, ref pos, out uint id, out ulong sz)) break;
                if (id == 0xAE && pos + (int)sz <= data.Length)
                    tracks.Add(ParseMkvTrackEntry(data.AsSpan(pos, (int)sz)));
                pos += (int)sz;
            }
        }

        private static MkvTrackInfo ParseMkvTrackEntry(ReadOnlySpan<byte> entry)
        {
            var info = new MkvTrackInfo();
            int pos = 0;
            while (pos < entry.Length)
            {
                if (!TryReadElementHeaderSpan(entry, ref pos, out uint id, out ulong sz)) break;
                if (pos + (int)sz > entry.Length) break;
                var val = entry.Slice(pos, (int)sz);
                switch (id)
                {
                    case 0xD7: info.TrackNumber = ReadBigEndianUint(val); break;
                    case 0x83: info.TrackType = ReadBigEndianUint(val); break;
                    case 0x86: info.CodecId = Encoding.ASCII.GetString(val).TrimEnd('\0'); break;
                    case 0x63A2: info.CodecPrivate = val.ToArray(); break;
                    case 0x23E383: info.DefaultDurationNs = ReadBigEndianUint(val); break;
                    case 0x6D80: // ContentEncodings (header-stripping compression algo=3)
                        ParseContentEncodings(val, info);
                        break;
                    case 0xE0: // Video
                    {
                        int vp = 0;
                        while (vp < val.Length)
                        {
                            if (!TryReadElementHeaderSpan(val, ref vp, out uint vid, out ulong vsz)) break;
                            if (vp + (int)vsz > val.Length) break;
                            if (vid == 0xB0) info.PixelWidth = (ushort)ReadBigEndianUint(val.Slice(vp, (int)vsz));
                            else if (vid == 0xBA) info.PixelHeight = (ushort)ReadBigEndianUint(val.Slice(vp, (int)vsz));
                            vp += (int)vsz;
                        }
                        break;
                    }
                    case 0xE1: // Audio
                    {
                        int ap = 0;
                        while (ap < val.Length)
                        {
                            if (!TryReadElementHeaderSpan(val, ref ap, out uint aid, out ulong asz)) break;
                            if (ap + (int)asz > val.Length) break;
                            var av = val.Slice(ap, (int)asz);
                            if (aid == 0xB5) info.SamplingFrequency = ReadBigEndianFloat(av);
                            else if (aid == 0x9F) info.Channels = (int)ReadBigEndianUint(av);
                            else if (aid == 0x6264) info.BitDepth = (int)ReadBigEndianUint(av);
                            ap += (int)asz;
                        }
                        break;
                    }
                }
                pos += (int)sz;
            }
            return info;
        }

        private static void ParseContentEncodings(ReadOnlySpan<byte> encs, MkvTrackInfo info)
        {
            int pos = 0;
            while (pos < encs.Length)
            {
                if (!TryReadElementHeaderSpan(encs, ref pos, out uint id, out ulong sz)) break;
                if (id == 0x6240 && pos + (int)sz <= encs.Length) // ContentEncoding
                {
                    var ce = encs.Slice(pos, (int)sz);
                    int p = 0;
                    while (p < ce.Length)
                    {
                        if (!TryReadElementHeaderSpan(ce, ref p, out uint cid, out ulong csz)) break;
                        if (cid == 0x5034 && p + (int)csz <= ce.Length) // ContentCompression
                        {
                            var cc = ce.Slice(p, (int)csz);
                            ulong algo = 0;
                            byte[] settings = Array.Empty<byte>();
                            int cp = 0;
                            while (cp < cc.Length)
                            {
                                if (!TryReadElementHeaderSpan(cc, ref cp, out uint ccid, out ulong ccsz)) break;
                                if (cp + (int)ccsz > cc.Length) break;
                                if (ccid == 0x4254) algo = ReadBigEndianUint(cc.Slice(cp, (int)ccsz));
                                else if (ccid == 0x4255) settings = cc.Slice(cp, (int)ccsz).ToArray();
                                cp += (int)ccsz;
                            }
                            if (algo == 3 && settings.Length > 0) info.HeaderStripPrefix = settings;
                        }
                        p += (int)csz;
                    }
                }
                pos += (int)sz;
            }
        }

        private static bool TryReadElementHeader(Stream s, out uint id, out ulong size) =>
            TryReadElementHeaderCounted(s, out id, out size, out _);

        private static bool TryReadElementHeaderCounted(Stream s, out uint id, out ulong size, out int bytesRead)
        {
            id = 0; size = 0; bytesRead = 0;
            int b0 = s.ReadByte();
            if (b0 < 0) return false;
            int idLen = VintLength((byte)b0);
            if (idLen < 1 || idLen > 4) return false;
            uint rawId = (uint)b0;
            for (int i = 1; i < idLen; i++)
            {
                int nb = s.ReadByte();
                if (nb < 0) return false;
                rawId = (rawId << 8) | (uint)nb;
            }
            int s0 = s.ReadByte();
            if (s0 < 0) return false;
            int szLen = VintLength((byte)s0);
            if (szLen < 1 || szLen > 8) return false;
            byte mask = (byte)(0xFF >> szLen);
            ulong val = (ulong)(s0 & mask);
            bool allOnes = (s0 & mask) == mask;
            for (int i = 1; i < szLen; i++)
            {
                int nb = s.ReadByte();
                if (nb < 0) return false;
                val = (val << 8) | (uint)nb;
                if (nb != 0xFF) allOnes = false;
            }
            id = rawId;
            size = allOnes ? ulong.MaxValue : val;
            bytesRead = idLen + szLen;
            return true;
        }

        private static bool TryReadElementHeaderSpan(ReadOnlySpan<byte> data, ref int pos, out uint id, out ulong size)
        {
            id = 0; size = 0;
            if (pos >= data.Length) return false;
            int idLen = VintLength(data[pos]);
            if (idLen < 1 || idLen > 4 || pos + idLen > data.Length) return false;
            uint rawId = 0;
            for (int i = 0; i < idLen; i++) rawId = (rawId << 8) | data[pos++];
            if (!TryReadVintSpan(data, ref pos, out size)) return false;
            id = rawId;
            return true;
        }

        private static bool TryReadVintSpan(ReadOnlySpan<byte> data, ref int pos, out ulong value)
        {
            value = 0;
            if (pos >= data.Length) return false;
            byte b0 = data[pos++];
            int len = VintLength(b0);
            if (len < 1 || len > 8 || pos + len - 1 > data.Length) return false;
            byte mask = (byte)(0xFF >> len);
            ulong v = (ulong)(b0 & mask);
            for (int i = 1; i < len; i++) v = (v << 8) | data[pos++];
            value = v;
            return true;
        }

        private static bool TryReadSignedVintSpan(ReadOnlySpan<byte> data, ref int pos, out long value)
        {
            value = 0;
            if (pos >= data.Length) return false;
            int len = VintLength(data[pos]);
            if (len < 1 || len > 8 || pos + len > data.Length) return false;
            if (!TryReadVintSpan(data, ref pos, out ulong raw)) return false;
            long bias = (1L << (7 * len - 1)) - 1;
            value = (long)raw - bias;
            return true;
        }

        private static int VintLength(byte first)
        {
            for (int i = 0; i < 8; i++)
                if ((first & (0x80 >> i)) != 0) return i + 1;
            return 0;
        }

        private static ulong ReadBigEndianUint(ReadOnlySpan<byte> b)
        {
            ulong v = 0;
            for (int i = 0; i < b.Length; i++) v = (v << 8) | b[i];
            return v;
        }

        private static double ReadBigEndianFloat(ReadOnlySpan<byte> b)
        {
            if (b.Length == 4)
            {
                byte[] rev = { b[3], b[2], b[1], b[0] };
                return BitConverter.ToSingle(rev, 0);
            }
            if (b.Length == 8)
            {
                byte[] rev = { b[7], b[6], b[5], b[4], b[3], b[2], b[1], b[0] };
                return BitConverter.ToDouble(rev, 0);
            }
            return 48000.0;
        }

        private static byte[] ReadElementPayload(Stream s, ulong size, int maxBytes)
        {
            if (size > (ulong)maxBytes)
                throw new InvalidDataException($"EBML element too large ({size} B > {maxBytes} B).");
            byte[] buf = new byte[(int)size];
            if (ReadExact(s, buf, 0, buf.Length) < buf.Length)
                throw new InvalidDataException("Truncated EBML element payload.");
            return buf;
        }

        private static int ReadExact(Stream s, byte[] buf, int off, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = s.Read(buf, off + total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        private static void SkipBytes(Stream s, long count)
        {
            if (count <= 0) return;
            if (s.CanSeek) { s.Seek(count, SeekOrigin.Current); return; }
            byte[] tmp = ArrayPool<byte>.Shared.Rent(4096);
            try
            {
                long rem = count;
                while (rem > 0)
                {
                    int n = s.Read(tmp, 0, (int)Math.Min(tmp.Length, rem));
                    if (n <= 0) break;
                    rem -= n;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(tmp);
            }
        }
    }
}
