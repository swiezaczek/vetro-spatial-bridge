using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace SpatialBridge
{
    internal sealed record Fmp4VideoTrackConfig(
        string CodecFourCc,     // "avc1", "hvc1", or "av01"
        string ConfigBoxFourCc, // "avcC", "hvcC", or "av1C"
        byte[] ConfigPayload,
        ushort Width,
        ushort Height,
        uint Timescale);

    internal sealed record Fmp4VideoSample(
        byte[] Data,
        uint Duration,
        int CompositionTimeOffset,
        bool IsKeyFrame);

    internal sealed record Fmp4ValidationResult(
        bool Ok,
        string? Error,
        string[] Brands,
        bool HasVideoTrack,
        string? VideoFourCc,
        bool HasIamfTrack,
        Iamf512Builder.IacbValidationResult? Iacb,
        int MoofCount,
        int MdatCount,
        int AudioTemporalUnits,
        int VideoSamples);

    /// <summary>
    /// 100% RAM-only streaming ISO-BMFF fragmented MP4 (fMP4) muxer producing
    /// frag_keyframe + empty_moov + default_base_moof streams with dual-layout (stereo + 5.1.2)
    /// IAMF_OPUS ('stsd -> iamf -> iacb + btrt') and optional zero-reencode video passthrough.
    /// </summary>
    internal sealed class Fmp4Muxer
    {
        public const uint AudioTimescale = 48000;
        public const uint AudioSampleDuration = 960; // 20 ms @ 48 kHz

        // Minimal valid 640x360 H.264 Baseline 3.0 dark-blue still frame (generated via FFmpeg 9.0.1, info=0)
        private static readonly byte[] MinimalAvcC =
        {
            0x01, 0x42, 0xC0, 0x1E, 0xFF, 0xE1, 0x00, 0x1A,
            0x67, 0x42, 0xC0, 0x1E, 0xD8, 0x90, 0x28, 0x0B,
            0xFE, 0x5C, 0x04, 0x40, 0x00, 0x00, 0x03, 0x00,
            0x40, 0x00, 0x00, 0x03, 0x00, 0x83, 0xC5, 0x8B,
            0x89, 0x80, 0x01, 0x00, 0x06, 0x68, 0xC8, 0x88,
            0x0E, 0x44, 0xC8, 0xFC, 0xFA, 0xF8, 0x00
        };

        private const string MinimalIdrGzipBase64 =
            "H4sIAAAAAAAC/2NgYDqU2tHCZjzHxUSDgcPtOE/Zw93v9/3Gidbtej2KRtGgQgcAkEGjJcYCAAA=";

        private static readonly Lazy<byte[]> MinimalIdrNalLazy = new Lazy<byte[]>(() =>
        {
            byte[] gz = Convert.FromBase64String(MinimalIdrGzipBase64);
            using var msIn = new MemoryStream(gz);
            using var gzip = new GZipStream(msIn, CompressionMode.Decompress);
            using var msOut = new MemoryStream(768);
            gzip.CopyTo(msOut);
            return msOut.ToArray();
        });

        public static Fmp4VideoTrackConfig CreateMinimalTestVideoConfig(uint timescale = 1000) =>
            new Fmp4VideoTrackConfig("avc1", "avcC", MinimalAvcC, 640, 360, timescale);

        public static byte[] GetMinimalTestVideoIdrSample() => MinimalIdrNalLazy.Value;

        private readonly Fmp4VideoTrackConfig? _video;
        private readonly ushort _preSkipSamples;
        private readonly uint _audioBitrateBps;
        private readonly uint _videoTrackId;
        private readonly uint _audioTrackId;
        private uint _seqNum;
        private ulong _videoDecodeTime;
        private ulong _audioDecodeTime;

        public Fmp4Muxer(
            Fmp4VideoTrackConfig? videoConfig = null,
            ushort preSkipSamples = 312,
            uint audioBitrateBps = 640000)
        {
            _video = videoConfig;
            _preSkipSamples = preSkipSamples;
            _audioBitrateBps = audioBitrateBps;
            _videoTrackId = videoConfig != null ? 1u : 0u;
            _audioTrackId = videoConfig != null ? 2u : 1u;
            _seqNum = 0;
        }

        public byte[] BuildInitSegment(string mixLabel = "Main", string elementLabel = "5.1.2_Spatial_Bridge")
        {
            using var ms = new MemoryStream(1536);

            // 1. ftyp: iso5 (minor 512), compatible: iso5, iso6, iamf, mp41
            WriteBox(ms, "ftyp", w =>
            {
                WriteAscii(w, "iso5");
                WriteU32(w, 512);
                WriteAscii(w, "iso5");
                WriteAscii(w, "iso6");
                WriteAscii(w, "iamf");
                WriteAscii(w, "mp41");
            });

            // 2. moov (empty_moov with mvex/trex)
            WriteBox(ms, "moov", moov =>
            {
                WriteMvhd(moov, nextTrackId: _audioTrackId + 1);
                if (_video != null)
                {
                    WriteVideoTrak(moov, _videoTrackId, _video);
                }
                WriteIamfAudioTrak(moov, _audioTrackId, _preSkipSamples, _audioBitrateBps, mixLabel, elementLabel);
                WriteBox(moov, "mvex", mvex =>
                {
                    if (_video != null) WriteTrex(mvex, _videoTrackId);
                    WriteTrex(mvex, _audioTrackId);
                });
            });

            return ms.ToArray();
        }

        /// <summary>
        /// Builds one moof + mdat fragment pair for the supplied audio temporal units
        /// (already packed via Iamf512Builder.PackTemporalUnitForIsobmff) and optional video samples.
        /// </summary>
        public byte[] BuildFragment(
            IReadOnlyList<byte[]> audioTemporalUnits,
            IReadOnlyList<Fmp4VideoSample>? videoSamples = null)
        {
            bool hasAudio = audioTemporalUnits != null && audioTemporalUnits.Count > 0;
            bool hasVideo = _video != null && videoSamples != null && videoSamples.Count > 0;
            if (!hasAudio && !hasVideo) return Array.Empty<byte>();

            _seqNum++;

            int videoBytesTotal = 0;
            if (hasVideo)
            {
                for (int i = 0; i < videoSamples!.Count; i++) videoBytesTotal += videoSamples[i].Data.Length;
            }
            int audioBytesTotal = 0;
            if (hasAudio)
            {
                for (int i = 0; i < audioTemporalUnits!.Count; i++) audioBytesTotal += audioTemporalUnits[i].Length;
            }

            // Two-pass moof build so trun data_offset is exact (= moofSize + 8 + subOffset)
            byte[] moofPlaceholder = BuildMoof(_seqNum, hasVideo ? videoSamples : null, hasAudio ? audioTemporalUnits : null, 0, 0);
            int moofSize = moofPlaceholder.Length;
            int videoDataOffset = moofSize + 8;
            int audioDataOffset = moofSize + 8 + videoBytesTotal;

            byte[] moof = BuildMoof(_seqNum, hasVideo ? videoSamples : null, hasAudio ? audioTemporalUnits : null, videoDataOffset, audioDataOffset);
            if (moof.Length != moofSize)
                throw new InvalidOperationException("moof size changed between passes.");

            // Advance media decode timestamps
            if (hasVideo)
            {
                for (int i = 0; i < videoSamples!.Count; i++) _videoDecodeTime += videoSamples[i].Duration;
            }
            if (hasAudio)
            {
                _audioDecodeTime += (ulong)audioTemporalUnits!.Count * AudioSampleDuration;
            }

            // Combine moof + mdat into single fragment buffer
            int mdatSize = 8 + videoBytesTotal + audioBytesTotal;
            byte[] fragment = new byte[moof.Length + mdatSize];
            Buffer.BlockCopy(moof, 0, fragment, 0, moof.Length);

            int pos = moof.Length;
            WriteU32At(fragment, pos, (uint)mdatSize);
            fragment[pos + 4] = (byte)'m';
            fragment[pos + 5] = (byte)'d';
            fragment[pos + 6] = (byte)'a';
            fragment[pos + 7] = (byte)'t';
            pos += 8;

            if (hasVideo)
            {
                for (int i = 0; i < videoSamples!.Count; i++)
                {
                    byte[] d = videoSamples[i].Data;
                    Buffer.BlockCopy(d, 0, fragment, pos, d.Length);
                    pos += d.Length;
                }
            }
            if (hasAudio)
            {
                for (int i = 0; i < audioTemporalUnits!.Count; i++)
                {
                    byte[] d = audioTemporalUnits[i];
                    Buffer.BlockCopy(d, 0, fragment, pos, d.Length);
                    pos += d.Length;
                }
            }

            return fragment;
        }

        private byte[] BuildMoof(
            uint seqNum,
            IReadOnlyList<Fmp4VideoSample>? videoSamples,
            IReadOnlyList<byte[]>? audioSamples,
            int videoDataOffset,
            int audioDataOffset)
        {
            using var ms = new MemoryStream(1024);
            WriteBox(ms, "moof", moof =>
            {
                WriteFullBox(moof, "mfhd", 0, 0, w => WriteU32(w, seqNum));

                if (videoSamples != null && videoSamples.Count > 0)
                {
                    bool needCts = false;
                    for (int i = 0; i < videoSamples.Count; i++)
                    {
                        if (videoSamples[i].CompositionTimeOffset != 0) { needCts = true; break; }
                    }

                    WriteBox(moof, "traf", traf =>
                    {
                        // tfhd: flags = 0x020000 (default-base-is-moof)
                        WriteFullBox(traf, "tfhd", 0, 0x020000, w => WriteU32(w, _videoTrackId));
                        // tfdt: version 1 (64-bit baseMediaDecodeTime)
                        WriteFullBox(traf, "tfdt", 1, 0, w => WriteU64(w, _videoDecodeTime));
                        // trun: data_offset(0x01) + duration(0x100) + size(0x200) + flags(0x400) [+ cts(0x800)]
                        uint trunFlags = 0x000701u | (needCts ? 0x000800u : 0u);
                        byte trunVer = needCts ? (byte)1 : (byte)0;
                        WriteFullBox(traf, "trun", trunVer, trunFlags, w =>
                        {
                            WriteU32(w, (uint)videoSamples.Count);
                            WriteI32(w, videoDataOffset);
                            for (int i = 0; i < videoSamples.Count; i++)
                            {
                                var s = videoSamples[i];
                                WriteU32(w, s.Duration);
                                WriteU32(w, (uint)s.Data.Length);
                                WriteU32(w, s.IsKeyFrame ? 0x02000000u : 0x01010000u);
                                if (needCts) WriteI32(w, s.CompositionTimeOffset);
                            }
                        });
                    });
                }

                if (audioSamples != null && audioSamples.Count > 0)
                {
                    WriteBox(moof, "traf", traf =>
                    {
                        // tfhd: flags = 0x020020 (default-base-is-moof | default-sample-flags-present)
                        WriteFullBox(traf, "tfhd", 0, 0x020020, w =>
                        {
                            WriteU32(w, _audioTrackId);
                            WriteU32(w, 0x02000000u); // sample_depends_on=2 (independent sync sample)
                        });
                        // tfdt: version 1 (64-bit baseMediaDecodeTime)
                        WriteFullBox(traf, "tfdt", 1, 0, w => WriteU64(w, _audioDecodeTime));
                        // trun: flags = 0x000301 (data-offset + duration + size)
                        WriteFullBox(traf, "trun", 0, 0x000301, w =>
                        {
                            WriteU32(w, (uint)audioSamples.Count);
                            WriteI32(w, audioDataOffset);
                            for (int i = 0; i < audioSamples.Count; i++)
                            {
                                WriteU32(w, AudioSampleDuration);
                                WriteU32(w, (uint)audioSamples[i].Length);
                            }
                        });
                    });
                }
            });
            return ms.ToArray();
        }

        private static void WriteMvhd(Stream s, uint nextTrackId)
        {
            WriteFullBox(s, "mvhd", 0, 0, w =>
            {
                WriteU32(w, 0); // creation_time
                WriteU32(w, 0); // modification_time
                WriteU32(w, 1000); // timescale
                WriteU32(w, 0); // duration = 0 (empty_moov)
                WriteU32(w, 0x00010000); // rate 1.0
                WriteU16(w, 0x0100); // volume 1.0
                WriteZeros(w, 10);
                WriteUnityMatrix(w);
                WriteZeros(w, 24);
                WriteU32(w, nextTrackId);
            });
        }

        private static void WriteTkhd(Stream s, uint trackId, ushort width, ushort height, bool isAudio)
        {
            WriteFullBox(s, "tkhd", 0, 0x000003, w => // enabled | in_movie
            {
                WriteU32(w, 0);
                WriteU32(w, 0);
                WriteU32(w, trackId);
                WriteU32(w, 0);
                WriteU32(w, 0); // duration = 0
                WriteZeros(w, 8);
                WriteU16(w, 0); // layer
                WriteU16(w, isAudio ? (ushort)1 : (ushort)0); // alternate_group
                WriteU16(w, isAudio ? (ushort)0x0100 : (ushort)0); // volume
                WriteU16(w, 0);
                WriteUnityMatrix(w);
                WriteU32(w, (uint)width << 16);
                WriteU32(w, (uint)height << 16);
            });
        }

        private static void WriteVideoTrak(Stream s, uint trackId, Fmp4VideoTrackConfig cfg)
        {
            WriteBox(s, "trak", trak =>
            {
                WriteTkhd(trak, trackId, cfg.Width, cfg.Height, isAudio: false);
                WriteBox(trak, "mdia", mdia =>
                {
                    WriteFullBox(mdia, "mdhd", 0, 0, w =>
                    {
                        WriteU32(w, 0);
                        WriteU32(w, 0);
                        WriteU32(w, cfg.Timescale);
                        WriteU32(w, 0);
                        WriteU16(w, 0x55C4); // "und"
                        WriteU16(w, 0);
                    });
                    WriteFullBox(mdia, "hdlr", 0, 0, w =>
                    {
                        WriteU32(w, 0);
                        WriteAscii(w, "vide");
                        WriteZeros(w, 12);
                        WriteAscii(w, "VideoHandler");
                        w.WriteByte(0);
                    });
                    WriteBox(mdia, "minf", minf =>
                    {
                        WriteFullBox(minf, "vmhd", 0, 1, w => WriteZeros(w, 8));
                        WriteDinf(minf);
                        WriteBox(minf, "stbl", stbl =>
                        {
                            WriteFullBox(stbl, "stsd", 0, 0, stsd =>
                            {
                                WriteU32(stsd, 1);
                                WriteBox(stsd, cfg.CodecFourCc, vse =>
                                {
                                    WriteZeros(vse, 6);
                                    WriteU16(vse, 1); // data_reference_index
                                    WriteZeros(vse, 16);
                                    WriteU16(vse, cfg.Width);
                                    WriteU16(vse, cfg.Height);
                                    WriteU32(vse, 0x00480000); // horizresolution 72 dpi
                                    WriteU32(vse, 0x00480000); // vertresolution 72 dpi
                                    WriteU32(vse, 0);
                                    WriteU16(vse, 1); // frame_count
                                    WriteZeros(vse, 32); // compressorname
                                    WriteU16(vse, 0x0018); // depth 24
                                    WriteU16(vse, 0xFFFF); // pre_defined -1
                                    WriteBox(vse, cfg.ConfigBoxFourCc, c => c.Write(cfg.ConfigPayload, 0, cfg.ConfigPayload.Length));
                                });
                            });
                            WriteEmptySampleTables(stbl);
                        });
                    });
                });
            });
        }

        private static void WriteIamfAudioTrak(
            Stream s,
            uint trackId,
            ushort preSkipSamples,
            uint audioBitrateBps,
            string mixLabel,
            string elementLabel)
        {
            byte[] iacbPayload = Iamf512Builder.BuildIacbPayload(preSkipSamples, mixLabel, elementLabel);

            WriteBox(s, "trak", trak =>
            {
                WriteTkhd(trak, trackId, 0, 0, isAudio: true);
                WriteBox(trak, "mdia", mdia =>
                {
                    WriteFullBox(mdia, "mdhd", 0, 0, w =>
                    {
                        WriteU32(w, 0);
                        WriteU32(w, 0);
                        WriteU32(w, AudioTimescale);
                        WriteU32(w, 0);
                        WriteU16(w, 0x55C4); // "und"
                        WriteU16(w, 0);
                    });
                    WriteFullBox(mdia, "hdlr", 0, 0, w =>
                    {
                        WriteU32(w, 0);
                        WriteAscii(w, "soun");
                        WriteZeros(w, 12);
                        WriteAscii(w, "SoundHandler");
                        w.WriteByte(0);
                    });
                    WriteBox(mdia, "minf", minf =>
                    {
                        WriteFullBox(minf, "smhd", 0, 0, w => WriteZeros(w, 4));
                        WriteDinf(minf);
                        WriteBox(minf, "stbl", stbl =>
                        {
                            WriteFullBox(stbl, "stsd", 0, 0, stsd =>
                            {
                                WriteU32(stsd, 1);
                                // Exact IAMF AudioSampleEntry matching S95H-verified clip:
                                // 6B res + 2B data_ref(1) + 8B res + 2B ch(0) + 2B ss(16) + 4B res + 4B sr(0) = 28B
                                WriteBox(stsd, "iamf", iamf =>
                                {
                                    WriteZeros(iamf, 6);
                                    WriteU16(iamf, 1);    // data_reference_index = 1
                                    WriteZeros(iamf, 8);
                                    WriteU16(iamf, 0);    // channelcount = 0 (per IAMF-in-ISOBMFF spec & FFmpeg 9.0.1)
                                    WriteU16(iamf, 16);   // samplesize = 16
                                    WriteU32(iamf, 0);    // pre_defined + reserved
                                    WriteU32(iamf, 0);    // samplerate = 0 (defined in iacb CodecConfig OBU)
                                    WriteBox(iamf, "iacb", b => b.Write(iacbPayload, 0, iacbPayload.Length));
                                    WriteBox(iamf, "btrt", b =>
                                    {
                                        WriteU32(b, 0);
                                        WriteU32(b, audioBitrateBps);
                                        WriteU32(b, audioBitrateBps);
                                    });
                                });
                            });
                            WriteEmptySampleTables(stbl);
                        });
                    });
                });
            });
        }

        private static void WriteDinf(Stream s)
        {
            WriteBox(s, "dinf", dinf =>
            {
                WriteFullBox(dinf, "dref", 0, 0, dref =>
                {
                    WriteU32(dref, 1);
                    WriteFullBox(dref, "url ", 0, 1, _ => { });
                });
            });
        }

        private static void WriteEmptySampleTables(Stream stbl)
        {
            WriteFullBox(stbl, "stts", 0, 0, w => WriteU32(w, 0));
            WriteFullBox(stbl, "stsc", 0, 0, w => WriteU32(w, 0));
            WriteFullBox(stbl, "stsz", 0, 0, w => { WriteU32(w, 0); WriteU32(w, 0); });
            WriteFullBox(stbl, "stco", 0, 0, w => WriteU32(w, 0));
        }

        private static void WriteTrex(Stream mvex, uint trackId)
        {
            WriteFullBox(mvex, "trex", 0, 0, w =>
            {
                WriteU32(w, trackId);
                WriteU32(w, 1); // default_sample_description_index
                WriteU32(w, 0);
                WriteU32(w, 0);
                WriteU32(w, 0);
            });
        }

        private static void WriteUnityMatrix(Stream w)
        {
            WriteU32(w, 0x00010000); WriteU32(w, 0); WriteU32(w, 0);
            WriteU32(w, 0); WriteU32(w, 0x00010000); WriteU32(w, 0);
            WriteU32(w, 0); WriteU32(w, 0); WriteU32(w, 0x40000000);
        }

        private static void WriteBox(Stream dst, string fourCc, Action<Stream> writePayload)
        {
            long start = dst.Position;
            WriteU32(dst, 0);
            WriteAscii(dst, fourCc);
            writePayload(dst);
            long end = dst.Position;
            dst.Position = start;
            WriteU32(dst, checked((uint)(end - start)));
            dst.Position = end;
        }

        private static void WriteFullBox(Stream dst, string fourCc, byte version, uint flags, Action<Stream> writePayload)
        {
            WriteBox(dst, fourCc, w =>
            {
                WriteU32(w, ((uint)version << 24) | (flags & 0x00FFFFFFu));
                writePayload(w);
            });
        }

        private static void WriteAscii(Stream s, string text)
        {
            byte[] b = Encoding.ASCII.GetBytes(text);
            s.Write(b, 0, b.Length);
        }

        private static void WriteU16(Stream s, ushort v)
        {
            s.WriteByte((byte)(v >> 8));
            s.WriteByte((byte)(v & 0xFF));
        }

        private static void WriteU32(Stream s, uint v)
        {
            s.WriteByte((byte)((v >> 24) & 0xFF));
            s.WriteByte((byte)((v >> 16) & 0xFF));
            s.WriteByte((byte)((v >> 8) & 0xFF));
            s.WriteByte((byte)(v & 0xFF));
        }

        private static void WriteI32(Stream s, int v) => WriteU32(s, unchecked((uint)v));

        private static void WriteU64(Stream s, ulong v)
        {
            WriteU32(s, (uint)(v >> 32));
            WriteU32(s, (uint)(v & 0xFFFFFFFFu));
        }

        private static void WriteZeros(Stream s, int count)
        {
            for (int i = 0; i < count; i++) s.WriteByte(0);
        }

        private static void WriteU32At(byte[] buf, int off, uint v)
        {
            buf[off] = (byte)((v >> 24) & 0xFF);
            buf[off + 1] = (byte)((v >> 16) & 0xFF);
            buf[off + 2] = (byte)((v >> 8) & 0xFF);
            buf[off + 3] = (byte)(v & 0xFF);
        }

        private static uint ReadU32BE(ReadOnlySpan<byte> data, int off) =>
            ((uint)data[off] << 24) | ((uint)data[off + 1] << 16) | ((uint)data[off + 2] << 8) | data[off + 3];

        private static int ReadI32BE(ReadOnlySpan<byte> data, int off) => unchecked((int)ReadU32BE(data, off));

        /// <summary>
        /// Full binary validator for IAMF 5.1.2 fMP4 streams:
        /// checks ftyp ('iamf' brand), moov/stsd/iamf/iacb dual-layout OBUs, moof/trun offsets,
        /// and every audio temporal unit's 5 IAMF Audio Frame OBUs inside mdat.
        /// </summary>
        public static Fmp4ValidationResult ValidateFmp4(ReadOnlySpan<byte> data)
        {
            var brands = new List<string>();
            bool hasVideo = false;
            string? videoFourCc = null;
            bool hasIamf = false;
            uint iamfTrackId = 0;
            uint videoTrackId = 0;
            Iamf512Builder.IacbValidationResult? iacbRes = null;
            int moofCount = 0, mdatCount = 0, audioTus = 0, videoSamples = 0;

            int pos = 0;
            int lastMoofStart = -1;
            var pendingAudioRanges = new List<(int Offset, int Size)>();

            while (pos + 8 <= data.Length)
            {
                uint sz = ReadU32BE(data, pos);
                string fourCc = Encoding.ASCII.GetString(data.Slice(pos + 4, 4));
                int hdr = 8;
                long boxEnd = sz == 0 ? data.Length : pos + (long)sz;
                if (sz == 1 && pos + 16 <= data.Length)
                {
                    ulong sz64 = ((ulong)ReadU32BE(data, pos + 8) << 32) | ReadU32BE(data, pos + 12);
                    hdr = 16;
                    boxEnd = pos + (long)sz64;
                }
                if (boxEnd < pos + hdr || boxEnd > data.Length)
                    return new Fmp4ValidationResult(false, $"truncated-box-{fourCc}", brands.ToArray(), hasVideo, videoFourCc, hasIamf, iacbRes, moofCount, mdatCount, audioTus, videoSamples);

                var payload = data.Slice(pos + hdr, (int)(boxEnd - pos - hdr));

                if (fourCc == "ftyp")
                {
                    if (payload.Length >= 8)
                    {
                        brands.Add(Encoding.ASCII.GetString(payload.Slice(0, 4)));
                        for (int k = 8; k + 4 <= payload.Length; k += 4)
                            brands.Add(Encoding.ASCII.GetString(payload.Slice(k, 4)));
                    }
                }
                else if (fourCc == "moov")
                {
                    ScanMoov(payload, ref hasVideo, ref videoFourCc, ref videoTrackId, ref hasIamf, ref iamfTrackId, ref iacbRes);
                }
                else if (fourCc == "moof")
                {
                    moofCount++;
                    lastMoofStart = pos;
                    pendingAudioRanges.Clear();
                    if (!ParseMoofSamples(payload, lastMoofStart, iamfTrackId, videoTrackId, pendingAudioRanges, ref videoSamples, out string? moofErr))
                        return new Fmp4ValidationResult(false, moofErr, brands.ToArray(), hasVideo, videoFourCc, hasIamf, iacbRes, moofCount, mdatCount, audioTus, videoSamples);
                }
                else if (fourCc == "mdat")
                {
                    mdatCount++;
                    int mdatPayloadStart = pos + hdr;
                    int mdatEnd = (int)boxEnd;
                    foreach (var (sOff, sLen) in pendingAudioRanges)
                    {
                        if (sOff < mdatPayloadStart || sOff + sLen > mdatEnd)
                            return new Fmp4ValidationResult(false, "audio-sample-outside-mdat", brands.ToArray(), hasVideo, videoFourCc, hasIamf, iacbRes, moofCount, mdatCount, audioTus, videoSamples);

                        if (!ValidateIsobmffTemporalUnit(data.Slice(sOff, sLen)))
                            return new Fmp4ValidationResult(false, "invalid-iamf-temporal-unit-in-mdat", brands.ToArray(), hasVideo, videoFourCc, hasIamf, iacbRes, moofCount, mdatCount, audioTus, videoSamples);

                        audioTus++;
                    }
                    pendingAudioRanges.Clear();
                }

                pos = (int)boxEnd;
            }

            bool hasIamfBrand = brands.Contains("iamf");
            bool ok = hasIamfBrand
                && hasIamf
                && iacbRes != null && iacbRes.Ok
                && moofCount > 0
                && mdatCount == moofCount
                && audioTus > 0;

            string? err = ok ? null
                : !hasIamfBrand ? "missing-iamf-brand"
                : !hasIamf ? "missing-iamf-track"
                : iacbRes == null || !iacbRes.Ok ? ("bad-iacb:" + (iacbRes?.Error ?? "missing"))
                : moofCount == 0 ? "no-moof-fragments"
                : mdatCount != moofCount ? "moof-mdat-mismatch"
                : "no-audio-temporal-units";

            return new Fmp4ValidationResult(ok, err, brands.ToArray(), hasVideo, videoFourCc, hasIamf, iacbRes, moofCount, mdatCount, audioTus, videoSamples);
        }

        private static void ScanMoov(
            ReadOnlySpan<byte> moov,
            ref bool hasVideo,
            ref string? videoFourCc,
            ref uint videoTrackId,
            ref bool hasIamf,
            ref uint iamfTrackId,
            ref Iamf512Builder.IacbValidationResult? iacbRes)
        {
            int pos = 0;
            while (pos + 8 <= moov.Length)
            {
                uint sz = ReadU32BE(moov, pos);
                string t = Encoding.ASCII.GetString(moov.Slice(pos + 4, 4));
                if (sz < 8 || pos + sz > moov.Length) break;
                if (t == "trak")
                {
                    uint tid = 0;
                    bool isIamf = false;
                    string? vcc = null;
                    ScanTrak(moov.Slice(pos + 8, (int)sz - 8), ref tid, ref isIamf, ref vcc, ref iacbRes);
                    if (isIamf) { hasIamf = true; iamfTrackId = tid; }
                    else if (vcc != null) { hasVideo = true; videoFourCc = vcc; videoTrackId = tid; }
                }
                pos += (int)sz;
            }
        }

        private static void ScanTrak(
            ReadOnlySpan<byte> data,
            ref uint trackId,
            ref bool isIamf,
            ref string? videoFourCc,
            ref Iamf512Builder.IacbValidationResult? iacbRes)
        {
            int pos = 0;
            while (pos + 8 <= data.Length)
            {
                uint sz = ReadU32BE(data, pos);
                string t = Encoding.ASCII.GetString(data.Slice(pos + 4, 4));
                if (sz < 8 || pos + sz > data.Length) break;
                var body = data.Slice(pos + 8, (int)sz - 8);
                if (t == "tkhd" && body.Length >= 20)
                {
                    byte ver = body[0];
                    trackId = ver == 1 ? ReadU32BE(body, 20) : ReadU32BE(body, 12);
                }
                else if (t == "mdia" || t == "minf" || t == "stbl")
                {
                    ScanTrak(body, ref trackId, ref isIamf, ref videoFourCc, ref iacbRes);
                }
                else if (t == "stsd" && body.Length >= 8)
                {
                    ScanStsdEntries(body.Slice(8), ref isIamf, ref videoFourCc, ref iacbRes);
                }
                pos += (int)sz;
            }
        }

        private static void ScanStsdEntries(
            ReadOnlySpan<byte> entries,
            ref bool isIamf,
            ref string? videoFourCc,
            ref Iamf512Builder.IacbValidationResult? iacbRes)
        {
            int pos = 0;
            while (pos + 8 <= entries.Length)
            {
                uint sz = ReadU32BE(entries, pos);
                string t = Encoding.ASCII.GetString(entries.Slice(pos + 4, 4));
                if (sz < 8 || pos + sz > entries.Length) break;
                var body = entries.Slice(pos + 8, (int)sz - 8);
                if (t == "iamf" && body.Length >= 28)
                {
                    isIamf = true;
                    int subPos = 28;
                    while (subPos + 8 <= body.Length)
                    {
                        uint ssz = ReadU32BE(body, subPos);
                        string st = Encoding.ASCII.GetString(body.Slice(subPos + 4, 4));
                        if (ssz < 8 || subPos + ssz > body.Length) break;
                        if (st == "iacb")
                            iacbRes = Iamf512Builder.ValidateIacbPayload(body.Slice(subPos + 8, (int)ssz - 8));
                        subPos += (int)ssz;
                    }
                }
                else if (t == "avc1" || t == "hvc1" || t == "hev1" || t == "av01")
                {
                    videoFourCc = t;
                }
                pos += (int)sz;
            }
        }

        private static bool ParseMoofSamples(
            ReadOnlySpan<byte> moofPayload,
            int moofStart,
            uint iamfTrackId,
            uint videoTrackId,
            List<(int Offset, int Size)> audioRanges,
            ref int videoSamples,
            out string? error)
        {
            error = null;
            int pos = 0;
            while (pos + 8 <= moofPayload.Length)
            {
                uint sz = ReadU32BE(moofPayload, pos);
                string t = Encoding.ASCII.GetString(moofPayload.Slice(pos + 4, 4));
                if (sz < 8 || pos + sz > moofPayload.Length) { error = "bad-moof-child"; return false; }
                if (t == "traf")
                {
                    var traf = moofPayload.Slice(pos + 8, (int)sz - 8);
                    uint tid = 0;
                    int tp = 0;
                    while (tp + 8 <= traf.Length)
                    {
                        uint csz = ReadU32BE(traf, tp);
                        string ct = Encoding.ASCII.GetString(traf.Slice(tp + 4, 4));
                        if (csz < 8 || tp + csz > traf.Length) { error = "bad-traf-child"; return false; }
                        var cb = traf.Slice(tp + 8, (int)csz - 8);
                        if (ct == "tfhd" && cb.Length >= 8)
                        {
                            uint flags = ReadU32BE(cb, 0) & 0x00FFFFFFu;
                            if ((flags & 0x020000u) == 0) { error = "tfhd-missing-default-base-is-moof"; return false; }
                            tid = ReadU32BE(cb, 4);
                        }
                        else if (ct == "trun" && cb.Length >= 8)
                        {
                            uint flags = ReadU32BE(cb, 0) & 0x00FFFFFFu;
                            uint count = ReadU32BE(cb, 4);
                            int off = 8;
                            int dataOffset = 0;
                            if ((flags & 0x000001u) != 0) { dataOffset = ReadI32BE(cb, off); off += 4; }
                            if ((flags & 0x000004u) != 0) off += 4;
                            int curFileOff = moofStart + dataOffset;
                            for (uint i = 0; i < count; i++)
                            {
                                if ((flags & 0x000100u) != 0) off += 4; // duration
                                uint ssz = 0;
                                if ((flags & 0x000200u) != 0) { ssz = ReadU32BE(cb, off); off += 4; }
                                if ((flags & 0x000400u) != 0) off += 4; // sample_flags
                                if ((flags & 0x000800u) != 0) off += 4; // cts
                                if (tid == iamfTrackId)
                                    audioRanges.Add((curFileOff, (int)ssz));
                                else if (tid == videoTrackId)
                                    videoSamples++;
                                curFileOff += (int)ssz;
                            }
                        }
                        tp += (int)csz;
                    }
                }
                pos += (int)sz;
            }
            return true;
        }

        private static bool ValidateIsobmffTemporalUnit(ReadOnlySpan<byte> tu)
        {
            int pos = 0;
            for (int expectedSub = 0; expectedSub < Iamf512Builder.SubstreamCount; expectedSub++)
            {
                if (pos >= tu.Length) return false;
                byte hdr = tu[pos++];
                byte obuType = (byte)((hdr >> 3) & 0x1F);
                if (obuType != Iamf512Builder.ObuAudioFrameBase + expectedSub) return false;
                if (!Iamf512Builder.TryDecodeLeb128(tu, ref pos, out uint pktLen)) return false;
                if (pktLen == 0 || pos + pktLen > (uint)tu.Length) return false;
                pos += (int)pktLen;
            }
            return pos == tu.Length;
        }
    }
}
