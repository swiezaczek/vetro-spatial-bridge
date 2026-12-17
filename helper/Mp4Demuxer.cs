using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SpatialBridge
{
    /// <summary>
    /// 100% RAM-only MP4/M4V/MOV demuxer for Phase 1.5 movie streaming &amp; seeking:
    /// supports moov at start or tail (via IRangeReadableSource), zero-reencode video passthrough
    /// (avc1/hvc1/hev1/av01 with ctts B-frame offsets), audio tracks (mlpa TrueHD, dtsc/dtsh/dtsl/dtse/dtsx DTS,
    /// ec-3 E-AC-3, ac-3, Opus, fLaC, mp4a, lpcm/sowt/twos/in24), and stss keyframe seeking (?start=sec).
    /// </summary>
    internal static class Mp4Demuxer
    {
        internal sealed class Mp4Track
        {
            public uint TrackId;
            public string HandlerType = ""; // "vide" or "soun"
            public uint Timescale = 1000;
            public ulong Duration;
            public string SampleFourCc = "";
            public string ConfigBoxFourCc = "";
            public byte[] ConfigPayload = Array.Empty<byte>();
            public ushort Width;
            public ushort Height;
            public int Channels = 2;
            public int SampleRate = 48000;
            public int SampleSizeBits = 16;

            public List<(uint Count, uint Delta)> Stts = new List<(uint, uint)>();
            public List<(uint Count, int Offset)> Ctts = new List<(uint, int)>();
            public List<(uint FirstChunk, uint SamplesPerChunk)> Stsc = new List<(uint, uint)>();
            public uint FixedSampleSize;
            public uint[] SampleSizes = Array.Empty<uint>();
            public ulong[] ChunkOffsets = Array.Empty<ulong>();
            public HashSet<int>? SyncSamples; // 0-based sample indices (null = all sync)
        }

        internal sealed class Mp4SampleEntry
        {
            public long FileOffset;
            public uint Size;
            public uint Duration;
            public int CtsOffset;
            public bool IsKey;
            public double TimeSec;
        }

        public static SourceProbeResult Probe(IRangeReadableSource source)
        {
            byte[] moov = LocateAndReadMoov(source);
            var tracks = ParseMoovTracks(moov);
            Mp4Track? vid = SelectVideoTrack(tracks);
            Mp4Track? aud = SelectAudioTrack(tracks, null);

            double durSec = 0;
            if (vid != null && vid.Timescale > 0) durSec = (double)vid.Duration / vid.Timescale;
            else if (aud != null && aud.Timescale > 0) durSec = (double)aud.Duration / aud.Timescale;

            BitstreamMetadata bsMeta = new BitstreamMetadata(false, false, false, false);
            string? canonicalAudio = aud != null ? AudioDecoderFactory.NormalizeCodecName(aud.SampleFourCc) : null;
            if (aud != null && canonicalAudio != null && aud.ChunkOffsets.Length > 0)
            {
                var samples = BuildSampleTable(aud);
                if (samples.Count > 0)
                {
                    int peekLen = (int)Math.Min(65536, samples[0].Size);
                    byte[] peek = new byte[peekLen];
                    if (source.ReadAt(samples[0].FileOffset, peek, peekLen) >= 4)
                        bsMeta = AudioBitstreamInspector.Inspect(canonicalAudio, peek);
                }
            }

            var audioList = new List<SourceTrackSummary>();
            foreach (var t in tracks)
            {
                if (t.HandlerType != "soun") continue;
                audioList.Add(new SourceTrackSummary(
                    (int)t.TrackId,
                    t.SampleFourCc,
                    AudioDecoderFactory.NormalizeCodecName(t.SampleFourCc) ?? t.SampleFourCc,
                    t.Channels,
                    t.SampleRate));
            }

            string expectedSpatialMode = bsMeta.AtmosDetected
                ? SpatialModes.TrueHdOamd
                : (bsMeta.DtsXDetected
                    ? (bsMeta.DtsXProfile == "standard-714" ? SpatialModes.DtsXXllX714 : SpatialModes.DtsXMdaObj)
                    : SpatialModes.BedUpmix);

            return new SourceProbeResult(
                Ok: true,
                Container: "mp4",
                DurationSec: Math.Round(durSec, 2),
                SupportsSeek: source.SupportsRange,
                VideoCodec: vid?.SampleFourCc,
                VideoWidth: vid?.Width ?? 0,
                VideoHeight: vid?.Height ?? 0,
                SelectedAudioTrack: (int)(aud?.TrackId ?? 0),
                SelectedAudioCodec: aud?.SampleFourCc,
                SelectedAudioCanonical: canonicalAudio,
                SelectedAudioChannels: aud?.Channels ?? 0,
                SelectedAudioSampleRate: aud?.SampleRate ?? 0,
                AtmosDetected: bsMeta.AtmosDetected,
                DtsHdMaDetected: bsMeta.DtsHdMaDetected,
                DtsXDetected: bsMeta.DtsXDetected,
                AudioTracks: audioList.ToArray(),
                Error: null,
                DtsXProfile: bsMeta.DtsXProfile,
                ExpectedSpatialMode: expectedSpatialMode);
        }

        public static SourceRemuxSummary RemuxToIamf512Fmp4(
            IRangeReadableSource source,
            Stream output,
            IOpus512Encoder encoder,
            RemuxOptions opts)
        {
            byte[] moov = LocateAndReadMoov(source);
            var tracks = ParseMoovTracks(moov);
            Mp4Track? vid = SelectVideoTrack(tracks);
            Mp4Track? aud = SelectAudioTrack(tracks, opts.AudioTrackNumber);

            if (aud == null)
                throw new InvalidDataException("No audio track found in MP4 source.");

            string? canonicalAudio = AudioDecoderFactory.NormalizeCodecName(aud.SampleFourCc);
            if (canonicalAudio == null)
                throw new UnsupportedAudioCodecException("mp4", aud.SampleFourCc, aud.Channels, $"Unsupported MP4 audio FourCC '{aud.SampleFourCc}'.");

            Fmp4VideoTrackConfig? vidCfg = null;
            if (vid != null && vid.ConfigPayload.Length >= 4)
            {
                string outFourCc = vid.SampleFourCc == "hev1" ? "hvc1" : vid.SampleFourCc;
                vidCfg = new Fmp4VideoTrackConfig(outFourCc, vid.ConfigBoxFourCc, vid.ConfigPayload,
                    vid.Width > 0 ? vid.Width : (ushort)1920,
                    vid.Height > 0 ? vid.Height : (ushort)1080,
                    vid.Timescale > 0 ? vid.Timescale : 1000u);
            }

            var vidSamples = vid != null ? BuildSampleTable(vid) : new List<Mp4SampleEntry>();
            var audSamples = BuildSampleTable(aud);
            if (audSamples.Count == 0)
                throw new InvalidDataException("MP4 audio track contains 0 samples.");

            // Determine start sample indices using stss keyframe seek when StartSec > 0
            int vIdx = 0;
            int aIdx = 0;
            double actualStartSec = 0.0;
            if (opts.StartSec > 0.0)
            {
                if (vidSamples.Count > 0)
                {
                    int targetV = 0;
                    for (int i = 0; i < vidSamples.Count; i++)
                    {
                        if (vidSamples[i].TimeSec > opts.StartSec) break;
                        if (vidSamples[i].IsKey) targetV = i;
                    }
                    vIdx = targetV;
                    actualStartSec = vidSamples[vIdx].TimeSec;
                }
                else
                {
                    actualStartSec = opts.StartSec;
                }

                for (int i = 0; i < audSamples.Count; i++)
                {
                    if (audSamples[i].TimeSec >= actualStartSec) { aIdx = i; break; }
                }
            }

            double totalDurSec = 0.0;
            if (vid != null && vid.Timescale > 0 && vid.Duration > 0) totalDurSec = (double)vid.Duration / vid.Timescale;
            else if (aud.Timescale > 0 && aud.Duration > 0) totalDurSec = (double)aud.Duration / aud.Timescale;
            double remDurSec = totalDurSec > 0.0 ? Math.Max(0.0, totalDurSec - actualStartSec) : 0.0;

            bool optInNative710 = RemuxOptions.NormalizePlain71Mode(opts.Plain71Mode) == "native-710-iamf";
            bool isTrue3dTrack = false;
            if (optInNative710 && aud.Channels == 8 && (canonicalAudio == "truehd" || canonicalAudio == "dts") && audSamples.Count > 0)
            {
                try
                {
                    int maxPeekSamples = Math.Min(audSamples.Count, 8);
                    for (int p = 0; p < maxPeekSamples && !isTrue3dTrack; p++)
                    {
                        int peekLen = (int)Math.Min(audSamples[p].Size, 65536u);
                        if (peekLen < 4) continue;
                        byte[] peek = new byte[peekLen];
                        if (source.ReadAt(audSamples[p].FileOffset, peek, peekLen) >= 4)
                        {
                            var bs = AudioBitstreamInspector.Inspect(canonicalAudio, peek);
                            if (bs.AtmosDetected || bs.DtsXDetected)
                                isTrue3dTrack = true;
                        }
                    }
                }
                catch { }
            }
            bool useNative710 = optInNative710 && aud.Channels == 8 && !isTrue3dTrack;
            var iamfLayout = useNative710 ? Iamf512Builder.IamfLayoutKind.Layout710 : Iamf512Builder.IamfLayoutKind.Layout512;
            string effUpmix = opts.ResolveEffectiveBedUpmix(useNative710);

            var muxer = new Fmp4Muxer(vidCfg, (ushort)encoder.PreSkipSamples, (uint)encoder.BitrateBps, iamfLayout);
            if (opts.PreserveSeekTimestamps && actualStartSec > 0.0)
            {
                ulong vInit = vidCfg != null ? (ulong)Math.Round(actualStartSec * vidCfg.Timescale) : 0UL;
                ulong aInit = (ulong)Math.Round(actualStartSec * Fmp4Muxer.AudioTimescale);
                muxer.SetInitialDecodeTimes(vInit, aInit);
            }
            bool isRawPcm = canonicalAudio == "pcm";
            var telemetry = opts.Telemetry ?? new SpatialTelemetryState();
            telemetry.SetLayout(useNative710 ? "7.1.0" : "5.1.2");
            TrueHdOamd512Pipeline? thdPipeline = null;
            DtsX512Pipeline? dtsPipeline = null;
            IAudioFrameDecoder? decoder = null;

            if (!isRawPcm)
            {
                if (canonicalAudio == "truehd" || canonicalAudio == "mlp")
                {
                    thdPipeline = new TrueHdOamd512Pipeline(telemetry);
                }
                else if (canonicalAudio == "dts")
                {
                    var bedDec = AudioDecoderFactory.CreateForDtsBed(aud.Channels, aud.SampleRate, aud.ConfigPayload, opts.AllowFfmpegCli);
                    dtsPipeline = new DtsX512Pipeline(bedDec, opts.EnableDtsXObjects, telemetry);
                }
                else
                {
                    decoder = AudioDecoderFactory.Create(canonicalAudio, aud.Channels, aud.SampleRate, aud.ConfigPayload, opts.AllowFfmpegCli);
                }
            }

            var resampler = new SourceRemuxer.PcmTo512FrameAccumulator(
                aud.SampleRate > 0 ? aud.SampleRate : 48000,
                Math.Clamp(aud.Channels, 1, 8),
                0,
                effUpmix);

            IDisposable? wmLease = null;

            var pcmScratch = new List<short>(16384);
            var fragVideo = new List<Fmp4VideoSample>(64);
            var fragAudio = new List<byte[]>(128);
            long outBytes = 0;
            int totalVideo = 0, totalAudioTus = 0;
            string decoderBackend = isRawPcm
                ? "pcm-direct"
                : (thdPipeline?.BackendName ?? dtsPipeline?.BackendName ?? decoder?.BackendName ?? "unknown");
            bool hitMaxBytes = false;

            try
            {
                if (optInNative710)
                    wmLease = (opts.WatermarkManager ?? AlsaWatermarkManager.Default).AcquireLease(useNative710 ? 0 : 1);
                byte[] init = muxer.BuildInitSegment("Main", useNative710 ? "7.1_Bed" : "5.1.2_MP4_Bridge", opts.PreserveSeekTimestamps ? totalDurSec : remDurSec);
                output.Write(init, 0, init.Length);
                outBytes += init.Length;
                if (opts.MaxOutputBytes > 0 && outBytes >= opts.MaxOutputBytes)
                    return new SourceRemuxSummary(true, "mp4", vid?.SampleFourCc, aud.SampleFourCc, aud.Channels, aud.SampleRate, 0, 0, outBytes, null, decoderBackend);

                void FlushFragment()
                {
                    if (fragVideo.Count == 0 && fragAudio.Count == 0) return;
                    byte[] frag = muxer.BuildFragment(fragAudio, fragVideo);
                    output.Write(frag, 0, frag.Length);
                    outBytes += frag.Length;
                    fragVideo.Clear();
                    fragAudio.Clear();
                    if (opts.MaxOutputBytes > 0 && outBytes >= opts.MaxOutputBytes)
                        hitMaxBytes = true;
                }

                // Interleave video & audio by presentation time
                while (!hitMaxBytes && (vIdx < vidSamples.Count || aIdx < audSamples.Count))
                {
                    bool pickVideo = vIdx < vidSamples.Count &&
                        (aIdx >= audSamples.Count || vidSamples[vIdx].TimeSec <= audSamples[aIdx].TimeSec);

                    if (pickVideo)
                    {
                        var vs = vidSamples[vIdx++];
                        if ((vs.IsKey && (fragVideo.Count > 0 || fragAudio.Count >= 25)) || (fragVideo.Count >= 48 && fragAudio.Count >= 95))
                            FlushFragment();
                        if (hitMaxBytes) break;

                        byte[] buf = new byte[vs.Size];
                        if (source.ReadAt(vs.FileOffset, buf, buf.Length) < buf.Length) break;
                        fragVideo.Add(new Fmp4VideoSample(buf, Math.Max(1u, vs.Duration), vs.CtsOffset, vs.IsKey));
                        totalVideo++;
                    }
                    else
                    {
                        var aSample = audSamples[aIdx++];
                        byte[] buf = new byte[aSample.Size];
                        if (source.ReadAt(aSample.FileOffset, buf, buf.Length) < buf.Length) break;

                        if (isRawPcm)
                        {
                            bool isBigEndian = aud.SampleFourCc == "twos";
                            bool isFloat = aud.SampleFourCc == "fl32";
                            int bits = aud.SampleFourCc == "in24" ? 24 : (isFloat ? 32 : Math.Max(16, aud.SampleSizeBits));
                            if (isBigEndian && bits == 16)
                            {
                                for (int k = 0; k + 1 < buf.Length; k += 2) { byte t = buf[k]; buf[k] = buf[k + 1]; buf[k + 1] = t; }
                            }
                            int fb = Math.Max(1, aud.Channels * (bits / 8));
                            int frames = buf.Length / fb;
                            resampler.PushInterleavedBytes(buf.AsSpan(0, frames * fb), frames, bits, isFloat, frame960 =>
                            {
                                if (hitMaxBytes) return;
                                byte[][] subs = encoder.EncodeFrame512(frame960);
                                fragAudio.Add(Iamf512Builder.PackTemporalUnitForIsobmff(subs));
                                totalAudioTus++;
                                if (fragAudio.Count >= 50 && vidCfg == null) FlushFragment();
                            });
                        }
                        else if (thdPipeline != null)
                        {
                            thdPipeline.PushPacket(buf, resampler, frame960 =>
                            {
                                if (hitMaxBytes) return;
                                byte[][] subs = encoder.EncodeFrame512(frame960);
                                fragAudio.Add(Iamf512Builder.PackTemporalUnitForIsobmff(subs));
                                totalAudioTus++;
                                if (fragAudio.Count >= 50 && vidCfg == null) FlushFragment();
                            });
                        }
                        else if (dtsPipeline != null)
                        {
                            dtsPipeline.PushPacket(buf, resampler, frame960 =>
                            {
                                if (hitMaxBytes) return;
                                byte[][] subs = encoder.EncodeFrame512(frame960);
                                fragAudio.Add(Iamf512Builder.PackTemporalUnitForIsobmff(subs));
                                totalAudioTus++;
                                if (fragAudio.Count >= 50 && vidCfg == null) FlushFragment();
                            });
                        }
                        else if (decoder != null)
                        {
                            pcmScratch.Clear();
                            decoder.DecodePacket(buf, pcmScratch, out int decCh, out int decSr);
                            if (pcmScratch.Count > 0)
                            {
                                telemetry.RecordFrame(SpatialModes.BedUpmix);
                                resampler.ReconfigureIfChanged(decSr, decCh);
                                int frames = pcmScratch.Count / Math.Max(1, decCh);
                                resampler.PushInterleavedShorts(System.Runtime.InteropServices.CollectionsMarshalShim.AsSpan(pcmScratch), frames, frame960 =>
                                {
                                    if (hitMaxBytes) return;
                                    byte[][] subs = encoder.EncodeFrame512(frame960);
                                    fragAudio.Add(Iamf512Builder.PackTemporalUnitForIsobmff(subs));
                                    totalAudioTus++;
                                    if (fragAudio.Count >= 50 && vidCfg == null) FlushFragment();
                                });
                            }
                        }
                    }
                }

                if (!hitMaxBytes)
                {
                    if (dtsPipeline != null)
                    {
                        dtsPipeline.Flush(resampler, frame960 =>
                        {
                            byte[][] subs = encoder.EncodeFrame512(frame960);
                            fragAudio.Add(Iamf512Builder.PackTemporalUnitForIsobmff(subs));
                            totalAudioTus++;
                        });
                    }
                    else if (decoder != null)
                    {
                        pcmScratch.Clear();
                        decoder.Flush(pcmScratch, out int decCh, out int decSr);
                        if (pcmScratch.Count > 0)
                        {
                            resampler.ReconfigureIfChanged(decSr, decCh);
                            int frames = pcmScratch.Count / Math.Max(1, decCh);
                            resampler.PushInterleavedShorts(System.Runtime.InteropServices.CollectionsMarshalShim.AsSpan(pcmScratch), frames, frame960 =>
                            {
                                byte[][] subs = encoder.EncodeFrame512(frame960);
                                fragAudio.Add(Iamf512Builder.PackTemporalUnitForIsobmff(subs));
                                totalAudioTus++;
                            });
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
            }
            finally
            {
                wmLease?.Dispose();
                thdPipeline?.Dispose();
                dtsPipeline?.Dispose();
                decoder?.Dispose();
            }

            return new SourceRemuxSummary(
                true, "mp4", vid?.SampleFourCc, aud.SampleFourCc,
                aud.Channels, aud.SampleRate,
                totalVideo, totalAudioTus, outBytes, null, decoderBackend,
                telemetry.ActiveMode, telemetry.Detail);
        }

        private static byte[] LocateAndReadMoov(IRangeReadableSource source)
        {
            long pos = 0;
            byte[] hdr = new byte[16];
            long limit = source.Length > 0 ? source.Length : long.MaxValue;

            while (pos + 8 <= limit)
            {
                int n = source.ReadAt(pos, hdr, 16);
                if (n < 8) break;
                uint sz32 = ReadU32BE(hdr, 0);
                string fourCc = Encoding.ASCII.GetString(hdr, 4, 4);
                long boxSize;
                int hdrLen = 8;
                if (sz32 == 1 && n >= 16)
                {
                    boxSize = (long)ReadU64BE(hdr, 8);
                    hdrLen = 16;
                }
                else if (sz32 == 0)
                {
                    boxSize = limit - pos;
                }
                else
                {
                    boxSize = sz32;
                }

                if (boxSize < hdrLen) break;
                if (fourCc == "moov")
                {
                    long payloadLen = boxSize - hdrLen;
                    if (payloadLen > 32 * 1024 * 1024) throw new InvalidDataException("MP4 moov box exceeds 32 MB RAM limit.");
                    byte[] moov = new byte[(int)payloadLen];
                    if (source.ReadAt(pos + hdrLen, moov, moov.Length) < moov.Length)
                        throw new InvalidDataException("Truncated MP4 moov box.");
                    return moov;
                }
                pos += boxSize;
            }
            throw new InvalidDataException("MP4 moov box not found.");
        }

        private static List<Mp4Track> ParseMoovTracks(ReadOnlySpan<byte> moov)
        {
            var list = new List<Mp4Track>();
            int pos = 0;
            while (pos + 8 <= moov.Length)
            {
                if (!ReadBoxHeader(moov, pos, out string fourCc, out int hdr, out int end)) break;
                if (fourCc == "trak")
                {
                    var t = new Mp4Track();
                    ParseTrak(moov.Slice(pos + hdr, end - pos - hdr), t);
                    list.Add(t);
                }
                pos = end;
            }
            return list;
        }

        private static void ParseTrak(ReadOnlySpan<byte> data, Mp4Track t)
        {
            int pos = 0;
            while (pos + 8 <= data.Length)
            {
                if (!ReadBoxHeader(data, pos, out string fc, out int hdr, out int end)) break;
                var body = data.Slice(pos + hdr, end - pos - hdr);
                switch (fc)
                {
                    case "tkhd":
                        if (body.Length >= 20)
                        {
                            byte v = body[0];
                            t.TrackId = v == 1 ? ReadU32BE(body, 20) : ReadU32BE(body, 12);
                        }
                        break;
                    case "mdia":
                    case "minf":
                    case "stbl":
                        ParseTrak(body, t);
                        break;
                    case "mdhd":
                        if (body.Length >= 20)
                        {
                            byte v = body[0];
                            if (v == 1 && body.Length >= 32) { t.Timescale = ReadU32BE(body, 20); t.Duration = ReadU64BE(body, 24); }
                            else { t.Timescale = ReadU32BE(body, 12); t.Duration = ReadU32BE(body, 16); }
                        }
                        break;
                    case "hdlr":
                        if (body.Length >= 12) t.HandlerType = Encoding.ASCII.GetString(body.Slice(8, 4));
                        break;
                    case "stsd":
                        if (body.Length >= 8) ParseStsd(body.Slice(8), t);
                        break;
                    case "stts":
                        if (body.Length >= 8)
                        {
                            uint cnt = ReadU32BE(body, 4);
                            for (uint i = 0; i < cnt && 8 + (int)(i + 1) * 8 <= body.Length; i++)
                                t.Stts.Add((ReadU32BE(body, 8 + (int)i * 8), ReadU32BE(body, 12 + (int)i * 8)));
                        }
                        break;
                    case "ctts":
                        if (body.Length >= 8)
                        {
                            uint cnt = ReadU32BE(body, 4);
                            for (uint i = 0; i < cnt && 8 + (int)(i + 1) * 8 <= body.Length; i++)
                                t.Ctts.Add((ReadU32BE(body, 8 + (int)i * 8), unchecked((int)ReadU32BE(body, 12 + (int)i * 8))));
                        }
                        break;
                    case "stsc":
                        if (body.Length >= 8)
                        {
                            uint cnt = ReadU32BE(body, 4);
                            for (uint i = 0; i < cnt && 8 + (int)(i + 1) * 12 <= body.Length; i++)
                                t.Stsc.Add((ReadU32BE(body, 8 + (int)i * 12), ReadU32BE(body, 12 + (int)i * 12)));
                        }
                        break;
                    case "stsz":
                        if (body.Length >= 12)
                        {
                            t.FixedSampleSize = ReadU32BE(body, 4);
                            uint cnt = ReadU32BE(body, 8);
                            if (t.FixedSampleSize == 0)
                            {
                                t.SampleSizes = new uint[cnt];
                                for (uint i = 0; i < cnt && 12 + (int)(i + 1) * 4 <= body.Length; i++)
                                    t.SampleSizes[i] = ReadU32BE(body, 12 + (int)i * 4);
                            }
                            else
                            {
                                t.SampleSizes = new uint[cnt];
                                for (uint i = 0; i < cnt; i++) t.SampleSizes[i] = t.FixedSampleSize;
                            }
                        }
                        break;
                    case "stco":
                        if (body.Length >= 8)
                        {
                            uint cnt = ReadU32BE(body, 4);
                            t.ChunkOffsets = new ulong[cnt];
                            for (uint i = 0; i < cnt && 8 + (int)(i + 1) * 4 <= body.Length; i++)
                                t.ChunkOffsets[i] = ReadU32BE(body, 8 + (int)i * 4);
                        }
                        break;
                    case "co64":
                        if (body.Length >= 8)
                        {
                            uint cnt = ReadU32BE(body, 4);
                            t.ChunkOffsets = new ulong[cnt];
                            for (uint i = 0; i < cnt && 8 + (int)(i + 1) * 8 <= body.Length; i++)
                                t.ChunkOffsets[i] = ReadU64BE(body, 8 + (int)i * 8);
                        }
                        break;
                    case "stss":
                        if (body.Length >= 8)
                        {
                            uint cnt = ReadU32BE(body, 4);
                            t.SyncSamples = new HashSet<int>();
                            for (uint i = 0; i < cnt && 8 + (int)(i + 1) * 4 <= body.Length; i++)
                                t.SyncSamples.Add((int)ReadU32BE(body, 8 + (int)i * 4) - 1);
                        }
                        break;
                }
                pos = end;
            }
        }

        private static void ParseStsd(ReadOnlySpan<byte> entries, Mp4Track t)
        {
            if (!ReadBoxHeader(entries, 0, out string fc, out int hdr, out int end)) return;
            t.SampleFourCc = fc;
            var body = entries.Slice(hdr, end - hdr);

            if ((fc == "avc1" || fc == "hvc1" || fc == "hev1" || fc == "av01") && body.Length >= 78)
            {
                t.Width = (ushort)((body[24] << 8) | body[25]);
                t.Height = (ushort)((body[26] << 8) | body[27]);
                int p = 78;
                while (p + 8 <= body.Length)
                {
                    if (!ReadBoxHeader(body, p, out string subFc, out int shdr, out int send)) break;
                    if (subFc == "avcC" || subFc == "hvcC" || subFc == "av1C")
                    {
                        t.ConfigBoxFourCc = subFc;
                        t.ConfigPayload = body.Slice(p + shdr, send - p - shdr).ToArray();
                        break;
                    }
                    p = send;
                }
            }
            else if (body.Length >= 28)
            {
                int ch = (body[16] << 8) | body[17];
                int ss = (body[18] << 8) | body[19];
                int sr = (body[24] << 8) | body[25];
                if (ch > 0 && ch <= 8) t.Channels = ch;
                if (ss > 0) t.SampleSizeBits = ss;
                if (sr >= 8000) t.SampleRate = sr;

                // TrueHD / DTS / E-AC-3 often store actual channel count in dmlp/ddts/dec3/dOps subboxes
                int p = 28;
                while (p + 8 <= body.Length)
                {
                    if (!ReadBoxHeader(body, p, out string subFc, out int shdr, out int send)) break;
                    var sb = body.Slice(p + shdr, send - p - shdr);
                    if (subFc == "dOps" || subFc == "esds" || subFc == "dfLa")
                    {
                        t.ConfigBoxFourCc = subFc;
                        t.ConfigPayload = sb.ToArray();
                    }
                    else if (subFc == "dmlp" && sb.Length >= 4)
                    {
                        // TrueHD format_info: 8ch if extended layout present
                        if (t.Channels <= 2) t.Channels = 8;
                    }
                    else if (subFc == "ddts" && sb.Length >= 12)
                    {
                        uint srVal = ReadU32BE(sb, 0);
                        if (srVal >= 8000 && srVal <= 192000) t.SampleRate = (int)srVal;
                        if (t.Channels <= 2) t.Channels = 6;
                    }
                    p = send;
                }
            }
        }

        private static List<Mp4SampleEntry> BuildSampleTable(Mp4Track t)
        {
            int n = t.SampleSizes.Length;
            var list = new List<Mp4SampleEntry>(n);
            if (n == 0 || t.ChunkOffsets.Length == 0 || t.Stsc.Count == 0) return list;

            uint[] durations = new uint[n];
            int di = 0;
            foreach (var (cnt, delta) in t.Stts)
                for (uint i = 0; i < cnt && di < n; i++) durations[di++] = delta;

            int[] cts = new int[n];
            int ci = 0;
            foreach (var (cnt, off) in t.Ctts)
                for (uint i = 0; i < cnt && ci < n; i++) cts[ci++] = off;

            double scale = t.Timescale > 0 ? t.Timescale : 1000.0;
            ulong dts = 0;
            int sIdx = 0;
            int numChunks = t.ChunkOffsets.Length;

            for (int c = 0; c < numChunks && sIdx < n; c++)
            {
                uint chunk1 = (uint)(c + 1);
                uint spc = t.Stsc[0].SamplesPerChunk;
                for (int r = 0; r < t.Stsc.Count; r++)
                {
                    if (t.Stsc[r].FirstChunk <= chunk1) spc = t.Stsc[r].SamplesPerChunk;
                    else break;
                }

                long off = (long)t.ChunkOffsets[c];
                for (uint k = 0; k < spc && sIdx < n; k++)
                {
                    uint sz = t.SampleSizes[sIdx];
                    uint dur = durations[sIdx];
                    list.Add(new Mp4SampleEntry
                    {
                        FileOffset = off,
                        Size = sz,
                        Duration = dur,
                        CtsOffset = cts[sIdx],
                        IsKey = t.SyncSamples == null || t.SyncSamples.Contains(sIdx),
                        TimeSec = dts / scale
                    });
                    off += sz;
                    dts += dur;
                    sIdx++;
                }
            }
            return list;
        }

        private static Mp4Track? SelectVideoTrack(List<Mp4Track> tracks)
        {
            foreach (var t in tracks)
                if (t.HandlerType == "vide" && (t.SampleFourCc == "avc1" || t.SampleFourCc == "hvc1" || t.SampleFourCc == "hev1" || t.SampleFourCc == "av01"))
                    return t;
            return null;
        }

        private static Mp4Track? SelectAudioTrack(List<Mp4Track> tracks, int? explicitTrackNum)
        {
            Mp4Track? best = null;
            int bestScore = -1;
            foreach (var t in tracks)
            {
                if (t.HandlerType != "soun") continue;
                if (explicitTrackNum.HasValue && (int)t.TrackId == explicitTrackNum.Value) return t;
                int score = SourceRemuxer.ScoreAudioCodecPriority(t.SampleFourCc, t.Channels);
                if (score > bestScore) { bestScore = score; best = t; }
            }
            return best;
        }

        private static bool ReadBoxHeader(ReadOnlySpan<byte> data, int pos, out string fourCc, out int hdrLen, out int end)
        {
            fourCc = ""; hdrLen = 8; end = pos;
            if (pos + 8 > data.Length) return false;
            uint sz = ReadU32BE(data, pos);
            fourCc = Encoding.ASCII.GetString(data.Slice(pos + 4, 4));
            long size = sz;
            if (sz == 1 && pos + 16 <= data.Length) { size = (long)ReadU64BE(data, pos + 8); hdrLen = 16; }
            else if (sz == 0) { size = data.Length - pos; }
            if (size < hdrLen || pos + size > data.Length) return false;
            end = pos + (int)size;
            return true;
        }

        private static uint ReadU32BE(ReadOnlySpan<byte> b, int off) =>
            ((uint)b[off] << 24) | ((uint)b[off + 1] << 16) | ((uint)b[off + 2] << 8) | b[off + 3];

        private static ulong ReadU64BE(ReadOnlySpan<byte> b, int off) =>
            ((ulong)ReadU32BE(b, off) << 32) | ReadU32BE(b, off + 4);
    }
}

namespace System.Runtime.InteropServices
{
    internal static class CollectionsMarshalShim
    {
        public static ReadOnlySpan<short> AsSpan(System.Collections.Generic.List<short> list) =>
            list.ToArray();
    }
}
