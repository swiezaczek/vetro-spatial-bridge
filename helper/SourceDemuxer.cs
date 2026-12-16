using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SpatialBridge
{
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
        string? Error);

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
    /// 100% RAM-only streaming source remux/transcode pipeline for WAV (PCM 16/24/32, IEEE float,
    /// WAVE_FORMAT_EXTENSIBLE) and Matroska/MKV (zero-reencode HEVC/H.264/AV1 video passthrough +
    /// PCM/Opus audio transcode into dual-layout 5.1.2 IAMF_OPUS fMP4).
    /// Cleanly detects TrueHD Atmos / DTS:X / E-AC-3 tracks with structured metadata for Phase 1.5 decoders.
    /// </summary>
    internal static class SourceRemuxer
    {
        public static SourceRemuxSummary RemuxToIamf512Fmp4(
            Stream input,
            Stream output,
            IOpus512Encoder encoder,
            string upmixMode = "direct")
        {
            byte[] sniff = new byte[12];
            int n = ReadAtMost(input, sniff, 0, sniff.Length);
            if (n < 4)
                throw new InvalidDataException("Source stream too short to detect container.");

            using var prefixed = new PrefixedReadStream(sniff, n, input);

            // RIFF....WAVE
            if (n >= 12 && sniff[0] == (byte)'R' && sniff[1] == (byte)'I' && sniff[2] == (byte)'F' && sniff[3] == (byte)'F'
                && sniff[8] == (byte)'W' && sniff[9] == (byte)'A' && sniff[10] == (byte)'V' && sniff[11] == (byte)'E')
            {
                return RemuxWav(prefixed, output, encoder, upmixMode);
            }

            // EBML header: 0x1A 0x45 0xDF 0xA3 (Matroska / WebM)
            if (sniff[0] == 0x1A && sniff[1] == 0x45 && sniff[2] == 0xDF && sniff[3] == 0xA3)
            {
                return RemuxMkv(prefixed, output, encoder, upmixMode);
            }

            throw new NotSupportedException($"Unsupported source container header: {Compat.ToHexLower(sniff.AsSpan(0, Math.Min(8, n)))}. MVP supports WAV (PCM/Float) and Matroska/MKV (HEVC/H.264/AV1 + PCM/Opus).");
        }

        // ---------------------------------------------------------------------
        // WAV (RIFF/WAVE) Streaming Demuxer -> 5.1.2 IAMF_OPUS fMP4
        // ---------------------------------------------------------------------
        private static SourceRemuxSummary RemuxWav(
            Stream input,
            Stream output,
            IOpus512Encoder encoder,
            string upmixMode)
        {
            byte[] riff = new byte[12];
            if (ReadExact(input, riff, 0, 12) < 12) throw new InvalidDataException("Truncated WAV RIFF header.");

            ushort formatTag = 0;
            int channels = 0;
            int sampleRate = 0;
            int bitsPerSample = 0;
            uint channelMask = 0;
            bool isFloat = false;
            bool foundFmt = false;
            long dataLen = 0;
            bool foundData = false;

            byte[] chHdr = new byte[8];
            while (ReadExact(input, chHdr, 0, 8) == 8)
            {
                string id = Encoding.ASCII.GetString(chHdr, 0, 4);
                uint cSize = BitConverter.ToUInt32(chHdr, 4);
                if (id == "fmt ")
                {
                    if (cSize < 16 || cSize > 4096) throw new InvalidDataException("Invalid WAV fmt chunk.");
                    byte[] fmt = new byte[cSize];
                    if (ReadExact(input, fmt, 0, (int)cSize) < cSize) throw new InvalidDataException("Truncated WAV fmt chunk.");
                    formatTag = BitConverter.ToUInt16(fmt, 0);
                    channels = BitConverter.ToUInt16(fmt, 2);
                    sampleRate = (int)BitConverter.ToUInt32(fmt, 4);
                    bitsPerSample = BitConverter.ToUInt16(fmt, 14);
                    isFloat = formatTag == 3;
                    if (formatTag == 0xFFFE && cSize >= 40)
                    {
                        channelMask = BitConverter.ToUInt32(fmt, 20);
                        ushort subFmt = BitConverter.ToUInt16(fmt, 24);
                        isFloat = subFmt == 3;
                        if (subFmt != 1 && subFmt != 3)
                            throw new NotSupportedException($"Unsupported WAVE_FORMAT_EXTENSIBLE subtype 0x{subFmt:X4}.");
                    }
                    else if (formatTag != 1 && formatTag != 3)
                    {
                        throw new NotSupportedException($"Unsupported WAV format tag 0x{formatTag:X4}.");
                    }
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

            if (!foundFmt || !foundData || channels < 1 || channels > 8 || sampleRate < 8000 || sampleRate > 192000)
                throw new InvalidDataException("Invalid or incomplete WAV stream.");

            int bytesPerSample = bitsPerSample / 8;
            if (bytesPerSample < 2 || bytesPerSample > 4)
                throw new NotSupportedException($"Unsupported WAV bit depth {bitsPerSample}.");

            var muxer = new Fmp4Muxer(videoConfig: null, preSkipSamples: (ushort)encoder.PreSkipSamples, audioBitrateBps: (uint)encoder.BitrateBps);
            long outBytes = 0;
            byte[] init = muxer.BuildInitSegment("Main", "5.1.2_WAV_Bridge");
            output.Write(init, 0, init.Length);
            outBytes += init.Length;

            int frameBytes = channels * bytesPerSample;
            var resampler = new PcmTo512FrameAccumulator(sampleRate, channels, channelMask, upmixMode);
            var fragTus = new List<byte[]>(50);
            int totalTus = 0;

            byte[] readBuf = ArrayPool<byte>.Shared.Rent(16384);
            try
            {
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

                    carry = avail - usable;
                    if (carry > 0) Buffer.BlockCopy(readBuf, usable, readBuf, 0, carry);
                }

                // Flush partial final frame padded with silence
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
            }

            return new SourceRemuxSummary(true, "wav", null, isFloat ? "pcm_f32le" : $"pcm_s{bitsPerSample}le", channels, sampleRate, 0, totalTus, outBytes, null);
        }

        // ---------------------------------------------------------------------
        // Matroska / MKV Streaming EBML Demuxer -> Zero-Reencode Video + 5.1.2 IAMF_OPUS fMP4
        // ---------------------------------------------------------------------
        private sealed class MkvTrackInfo
        {
            public ulong TrackNumber;
            public ulong TrackType; // 1=video, 2=audio
            public string CodecId = "";
            public byte[] CodecPrivate = Array.Empty<byte>();
            public ulong DefaultDurationNs;
            public ushort PixelWidth;
            public ushort PixelHeight;
            public double SamplingFrequency = 48000;
            public int Channels = 2;
            public int BitDepth = 16;
        }

        private static SourceRemuxSummary RemuxMkv(
            Stream input,
            Stream output,
            IOpus512Encoder encoder,
            string upmixMode)
        {
            ulong timestampScaleNs = 1_000_000; // default 1 ms
            var tracks = new List<MkvTrackInfo>();
            MkvTrackInfo? videoTrack = null;
            MkvTrackInfo? audioTrack = null;

            // Read EBML header + Segment header + Info + Tracks until first Cluster
            if (!TryReadElementHeader(input, out uint rootId, out ulong rootSize) || rootId != 0x1A45DFA3)
                throw new InvalidDataException("Missing EBML header.");
            SkipBytes(input, (long)rootSize);

            if (!TryReadElementHeader(input, out uint segId, out _) || segId != 0x18538067)
                throw new InvalidDataException("Missing Matroska Segment.");

            bool haveFirstCluster = false;
            ulong firstClusterSize = 0;

            while (TryReadElementHeader(input, out uint elemId, out ulong elemSize))
            {
                if (elemId == 0x1549A966) // Info
                {
                    byte[] infoBytes = ReadElementPayload(input, elemSize, 1024 * 1024);
                    ParseMkvInfo(infoBytes, ref timestampScaleNs);
                }
                else if (elemId == 0x1654AE6B) // Tracks
                {
                    byte[] tracksBytes = ReadElementPayload(input, elemSize, 2 * 1024 * 1024);
                    ParseMkvTracks(tracksBytes, tracks);
                }
                else if (elemId == 0x1F43B675) // Cluster
                {
                    haveFirstCluster = true;
                    firstClusterSize = elemSize;
                    break;
                }
                else
                {
                    if (elemSize == ulong.MaxValue) break;
                    SkipBytes(input, (long)elemSize);
                }
            }

            foreach (var t in tracks)
            {
                if (t.TrackType == 1 && videoTrack == null && MapMkvVideoCodec(t.CodecId, t.CodecPrivate, t.PixelWidth, t.PixelHeight) != null)
                    videoTrack = t;
                else if (t.TrackType == 2 && audioTrack == null)
                    audioTrack = t;
            }

            if (audioTrack == null)
                throw new InvalidDataException("No audio track found in MKV source.");

            bool isAudioPcmInt = audioTrack.CodecId == "A_PCM/INT/LIT";
            bool isAudioPcmFloat = audioTrack.CodecId == "A_PCM/FLOAT/IEEE";
            bool isAudioOpus = audioTrack.CodecId == "A_OPUS";

            if (!isAudioPcmInt && !isAudioPcmFloat && !isAudioOpus)
            {
                throw new UnsupportedAudioCodecException(
                    "mkv",
                    audioTrack.CodecId,
                    audioTrack.Channels,
                    $"Detected MKV audio codec '{audioTrack.CodecId}' ({audioTrack.Channels} ch). MVP supports live PCM/Opus -> 5.1.2 IAMF_OPUS transcode with HEVC/H.264/AV1 video passthrough; TrueHD Atmos (Cavern) & DTS:X (XLL_X) software decoders are scheduled for Phase 1.5.");
            }

            Fmp4VideoTrackConfig? videoCfg = videoTrack != null
                ? MapMkvVideoCodec(videoTrack.CodecId, videoTrack.CodecPrivate, videoTrack.PixelWidth, videoTrack.PixelHeight)
                : null;

            var muxer = new Fmp4Muxer(videoCfg, (ushort)encoder.PreSkipSamples, (uint)encoder.BitrateBps);
            long outBytes = 0;
            byte[] init = muxer.BuildInitSegment("Main", "5.1.2_MKV_Bridge");
            output.Write(init, 0, init.Length);
            outBytes += init.Length;

            NativeOpus.NativeOpusDecoder? opusDec = null;
            short[]? opusDecBuf = null;
            if (isAudioOpus)
            {
                int ch = Math.Clamp(audioTrack.Channels, 1, 8);
                ParseOpusHeadMapping(audioTrack.CodecPrivate, ch, out int streams, out int coupled, out byte[] map);
                opusDec = new NativeOpus.NativeOpusDecoder(ch, streams, coupled, map);
                opusDecBuf = new short[5760 * ch];
            }

            var resampler = new PcmTo512FrameAccumulator(
                isAudioOpus ? 48000 : (int)Math.Round(audioTrack.SamplingFrequency),
                Math.Clamp(audioTrack.Channels, 1, 8),
                0,
                upmixMode);

            var fragVideo = new List<Fmp4VideoSample>(32);
            var fragAudio = new List<byte[]>(50);
            int totalVideo = 0, totalAudioTus = 0;
            uint defaultVideoDurMs = videoTrack != null && videoTrack.DefaultDurationNs > 0
                ? (uint)Math.Max(1, Math.Round(videoTrack.DefaultDurationNs / 1_000_000.0))
                : 42u;

            try
            {
                void FlushFragment()
                {
                    if (fragVideo.Count == 0 && fragAudio.Count == 0) return;
                    byte[] frag = muxer.BuildFragment(fragAudio, fragVideo);
                    output.Write(frag, 0, frag.Length);
                    outBytes += frag.Length;
                    fragVideo.Clear();
                    fragAudio.Clear();
                }

                void HandleBlock(ReadOnlySpan<byte> blockData)
                {
                    int bp = 0;
                    if (!TryReadVintSpan(blockData, ref bp, out ulong trackNum) || bp + 3 > blockData.Length) return;
                    // short relTs = (short)((blockData[bp] << 8) | blockData[bp + 1]);
                    byte flags = blockData[bp + 2];
                    bp += 3;
                    int lacing = (flags >> 1) & 0x03;
                    bool isKey = (flags & 0x80) != 0;
                    if (lacing != 0) return; // MVP single-frame SimpleBlock/Block

                    var payload = blockData.Slice(bp);
                    if (videoTrack != null && trackNum == videoTrack.TrackNumber)
                    {
                        if (isKey && (fragVideo.Count > 0 || fragAudio.Count >= 25))
                            FlushFragment();

                        fragVideo.Add(new Fmp4VideoSample(payload.ToArray(), defaultVideoDurMs, 0, isKey));
                        totalVideo++;
                    }
                    else if (trackNum == audioTrack.TrackNumber)
                    {
                        if (isAudioPcmInt || isAudioPcmFloat)
                        {
                            int bps = Math.Max(16, audioTrack.BitDepth);
                            int fb = audioTrack.Channels * (bps / 8);
                            int frames = fb > 0 ? payload.Length / fb : 0;
                            resampler.PushInterleavedBytes(payload.Slice(0, frames * fb), frames, bps, isAudioPcmFloat, frame960 =>
                            {
                                byte[][] subs = encoder.EncodeFrame512(frame960);
                                fragAudio.Add(Iamf512Builder.PackTemporalUnitForIsobmff(subs));
                                totalAudioTus++;
                                if (fragAudio.Count >= 50 && videoTrack == null) FlushFragment();
                            });
                        }
                        else if (isAudioOpus && opusDec != null && opusDecBuf != null)
                        {
                            int decodedSamples = opusDec.Decode(payload, opusDecBuf, 5760);
                            resampler.PushInterleavedShorts(opusDecBuf.AsSpan(0, decodedSamples * opusDec.Channels), decodedSamples, frame960 =>
                            {
                                byte[][] subs = encoder.EncodeFrame512(frame960);
                                fragAudio.Add(Iamf512Builder.PackTemporalUnitForIsobmff(subs));
                                totalAudioTus++;
                                if (fragAudio.Count >= 50 && videoTrack == null) FlushFragment();
                            });
                        }
                    }
                }

                void ProcessCluster(Stream s, ulong clusterSize)
                {
                    long endPos = clusterSize == ulong.MaxValue ? long.MaxValue : -1;
                    long readInCluster = 0;
                    while (clusterSize == ulong.MaxValue || (ulong)readInCluster < clusterSize)
                    {
                        if (!TryReadElementHeaderCounted(s, out uint cid, out ulong csz, out int hdrBytes)) break;
                        readInCluster += hdrBytes;
                        if (cid == 0x1F43B675) // Next Cluster encountered inside unknown-size Cluster
                        {
                            ProcessCluster(s, csz);
                            return;
                        }
                        if (cid == 0xA3) // SimpleBlock
                        {
                            byte[] blk = ReadElementPayload(s, csz, 8 * 1024 * 1024);
                            readInCluster += (long)csz;
                            HandleBlock(blk);
                        }
                        else if (cid == 0xA0) // BlockGroup
                        {
                            byte[] grp = ReadElementPayload(s, csz, 8 * 1024 * 1024);
                            readInCluster += (long)csz;
                            int gp = 0;
                            while (gp < grp.Length)
                            {
                                if (!TryReadElementHeaderSpan(grp, ref gp, out uint gid, out ulong gsz)) break;
                                if (gid == 0xA1 && gp + (int)gsz <= grp.Length) // Block
                                    HandleBlock(grp.AsSpan(gp, (int)gsz));
                                gp += (int)gsz;
                            }
                        }
                        else if (cid == 0xE7) // Cluster Timestamp
                        {
                            SkipBytes(s, (long)csz);
                            readInCluster += (long)csz;
                        }
                        else
                        {
                            if (csz == ulong.MaxValue) break;
                            SkipBytes(s, (long)csz);
                            readInCluster += (long)csz;
                        }
                        _ = endPos;
                    }
                }

                if (haveFirstCluster)
                {
                    ProcessCluster(input, firstClusterSize);
                    while (TryReadElementHeader(input, out uint nid, out ulong nsz))
                    {
                        if (nid == 0x1F43B675) ProcessCluster(input, nsz);
                        else if (nsz == ulong.MaxValue) break;
                        else SkipBytes(input, (long)nsz);
                    }
                }

                resampler.Flush(frame960 =>
                {
                    byte[][] subs = encoder.EncodeFrame512(frame960);
                    fragAudio.Add(Iamf512Builder.PackTemporalUnitForIsobmff(subs));
                    totalAudioTus++;
                });
                FlushFragment();
            }
            finally
            {
                opusDec?.Dispose();
            }

            return new SourceRemuxSummary(
                true, "mkv", videoTrack?.CodecId, audioTrack.CodecId,
                audioTrack.Channels, (int)Math.Round(audioTrack.SamplingFrequency),
                totalVideo, totalAudioTus, outBytes, null);
        }

        private static Fmp4VideoTrackConfig? MapMkvVideoCodec(string codecId, byte[] codecPrivate, ushort width, ushort height)
        {
            if (codecPrivate == null || codecPrivate.Length < 4) return null;
            ushort w = width > 0 ? width : (ushort)1920;
            ushort h = height > 0 ? height : (ushort)1080;
            if (codecId == "V_MPEG4/ISO/AVC")
                return new Fmp4VideoTrackConfig("avc1", "avcC", codecPrivate, w, h, 1000);
            if (codecId == "V_MPEGH/ISO/HEVC")
                return new Fmp4VideoTrackConfig("hvc1", "hvcC", codecPrivate, w, h, 1000);
            if (codecId == "V_AV1")
                return new Fmp4VideoTrackConfig("av01", "av1C", codecPrivate, w, h, 1000);
            return null;
        }

        private static void ParseOpusHeadMapping(byte[] codecPrivate, int channels, out int streams, out int coupled, out byte[] mapping)
        {
            if (codecPrivate != null && codecPrivate.Length >= 21 + channels
                && codecPrivate[0] == (byte)'O' && codecPrivate[1] == (byte)'p' && codecPrivate[2] == (byte)'u' && codecPrivate[3] == (byte)'s'
                && codecPrivate[18] != 0)
            {
                streams = codecPrivate[19];
                coupled = codecPrivate[20];
                mapping = new byte[channels];
                Buffer.BlockCopy(codecPrivate, 21, mapping, 0, channels);
                return;
            }
            streams = 1;
            coupled = channels >= 2 ? 1 : 0;
            mapping = channels >= 2 ? new byte[] { 0, 1 } : new byte[] { 0 };
        }

        // ---------------------------------------------------------------------
        // Channel Mapper & 48 kHz Resampler -> 960-sample IAMF 5.1.2 Frames
        // IAMF 5.1.2 order: [0]=FL, [1]=FR, [2]=SL, [3]=SR, [4]=TFL, [5]=TFR, [6]=FC, [7]=LFE
        // ---------------------------------------------------------------------
        private delegate void Frame960Callback(ReadOnlySpan<short> frame);

        private sealed class PcmTo512FrameAccumulator
        {
            private readonly int _srcRate;
            private readonly int _srcChannels;
            private readonly uint _channelMask;
            private readonly bool _elevateSurrounds;
            private readonly short[] _outFrame = new short[ChannelId512Generator.FrameSamples * 8];
            private int _outPos;
            private double _srcPhase;
            private readonly double _step;

            public PcmTo512FrameAccumulator(int srcRate, int srcChannels, uint channelMask, string upmixMode)
            {
                _srcRate = Math.Max(8000, srcRate);
                _srcChannels = Math.Clamp(srcChannels, 1, 8);
                _channelMask = channelMask;
                _elevateSurrounds = string.Equals(upmixMode, "elevate-surrounds", StringComparison.OrdinalIgnoreCase);
                _step = (double)_srcRate / 48000.0;
            }

            public void PushInterleavedBytes(ReadOnlySpan<byte> bytes, int frames, int bitsPerSample, bool isFloat, Frame960Callback onFrame960)
            {
                Span<short> srcSample = stackalloc short[8];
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
                    // Nearest/linear streaming resample to 48 kHz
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
                Span<short> srcSample = stackalloc short[8];
                for (int f = 0; f < frames; f++)
                {
                    int off = f * _srcChannels;
                    for (int c = 0; c < _srcChannels; c++) srcSample[c] = pcm[off + c];
                    EmitMappedSample(srcSample, onFrame960);
                }
            }

            public void Flush(Frame960Callback onFrame960)
            {
                if (_outPos == 0) return;
                _outFrame.AsSpan(_outPos * 8).Clear();
                onFrame960(_outFrame);
                _outPos = 0;
            }

            private void EmitMappedSample(ReadOnlySpan<short> src, Frame960Callback onFrame960)
            {
                int dst = _outPos * 8;
                short fl = 0, fr = 0, sl = 0, sr = 0, tfl = 0, tfr = 0, fc = 0, lfe = 0;

                switch (_srcChannels)
                {
                    case 1:
                        fc = src[0];
                        break;
                    case 2:
                        fl = src[0]; fr = src[1];
                        break;
                    case 6: // Standard SMPTE 5.1: FL, FR, FC, LFE, SL, SR
                        fl = src[0]; fr = src[1]; fc = src[2]; lfe = src[3]; sl = src[4]; sr = src[5];
                        if (_elevateSurrounds)
                        {
                            tfl = (short)(sl / 2);
                            tfr = (short)(sr / 2);
                        }
                        break;
                    case 8:
                        // SMPTE / WAVE 5.1.2 (dwChannelMask 0x503F or 0x560F or default): FL, FR, FC, LFE, SL, SR, TFL, TFR
                        // SMPTE 7.1 (dwChannelMask 0x063F): FL, FR, FC, LFE, BL, BR, SL, SR
                        fl = src[0]; fr = src[1]; fc = src[2]; lfe = src[3];
                        if (_channelMask == 0x0000063Fu)
                        {
                            // 7.1 bed -> map side surrounds to SL/SR and rear/back cues to TFL/TFR only if elevate-surrounds, else fold BL/BR into SL/SR
                            if (_elevateSurrounds)
                            {
                                sl = src[6]; sr = src[7]; tfl = src[4]; tfr = src[5];
                            }
                            else
                            {
                                sl = ClampAdd(src[6], src[4] / 2);
                                sr = ClampAdd(src[7], src[5] / 2);
                            }
                        }
                        else
                        {
                            // Direct 5.1.2 SMPTE order: [FL, FR, FC, LFE, SL, SR, TFL, TFR] -> IAMF [FL, FR, SL, SR, TFL, TFR, FC, LFE]
                            sl = src[4]; sr = src[5]; tfl = src[6]; tfr = src[7];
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

            private static short ClampAdd(int a, int b)
            {
                int s = a + b;
                if (s > short.MaxValue) return short.MaxValue;
                if (s < short.MinValue) return short.MinValue;
                return (short)s;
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
        // Minimal EBML Parsing Primitives
        // ---------------------------------------------------------------------
        private static void ParseMkvInfo(byte[] data, ref ulong timestampScaleNs)
        {
            int pos = 0;
            while (pos < data.Length)
            {
                if (!TryReadElementHeaderSpan(data, ref pos, out uint id, out ulong sz)) break;
                if (id == 0x2AD7B1 && sz <= 8 && pos + (int)sz <= data.Length)
                    timestampScaleNs = ReadBigEndianUint(data.AsSpan(pos, (int)sz));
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

        private static int ReadAtMost(Stream s, byte[] buf, int off, int count)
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

        private static int ReadExact(Stream s, byte[] buf, int off, int count) => ReadAtMost(s, buf, off, count);

        private static void SkipBytes(Stream s, long count)
        {
            if (count <= 0) return;
            if (s.CanSeek)
            {
                s.Seek(count, SeekOrigin.Current);
                return;
            }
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

        private sealed class PrefixedReadStream : Stream
        {
            private readonly byte[] _prefix;
            private readonly int _prefixLen;
            private int _prefixPos;
            private readonly Stream _inner;

            public PrefixedReadStream(byte[] prefix, int prefixLen, Stream inner)
            {
                _prefix = prefix;
                _prefixLen = prefixLen;
                _inner = inner;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_prefixPos < _prefixLen)
                {
                    int take = Math.Min(count, _prefixLen - _prefixPos);
                    Buffer.BlockCopy(_prefix, _prefixPos, buffer, offset, take);
                    _prefixPos += take;
                    return take;
                }
                return _inner.Read(buffer, offset, count);
            }
        }
    }
}
