// SPDX-License-Identifier: LGPL-2.1-or-later
// Production zero-allocation netcoreapp3.1 unsafe C# BareXllChannelSetDecoder + PBR Framer
// for DTS:X Standard (0x02000850) and Alternate Object Profiles (0xF14000D0/D1/D3/D4).

using System;
using System.Runtime.CompilerServices;

namespace VetroDcaXll
{
    public struct XllCommonGeom
    {
        public int FrameSize;
        public int NChSets;
        public int NFrameSegs;
        public int NSegSamples;
        public int NSegSamplesLog2;
        public int NFrameSamples;
        public int SegSizeNBits;
        public int BandCrcPresent;
        public bool ScalableLsbs;
        public int FixedLsbWidth;
    }

    public sealed unsafe class BareXllChannelSetDecoder
    {
        public const int MaxPbrBytes = 256 * 1024;
        public const int MaxChannels = XMetadata.MaxSources; // 9 (up to 5 objects + 4 fixed heights)
        public const int MaxFrameSamples = 4096;
        public const int MaxSegments = 64;
        private const int AltFrameSamples = 512;
        private const int AltMaxSegments = 8;
        private const int AltMaxInterstitial = 20;

        private static readonly uint[] SamplingFreqs =
        {
            8000, 16000, 32000, 64000, 128000,
            22050, 44100, 88200, 176400, 352800,
            12000, 24000, 48000, 96000, 192000, 384000
        };

        private static readonly ushort[] XllReflCoeff =
        {
            0, 3070, 5110, 7140, 9156, 11154, 13132, 15085,
            17010, 18904, 20764, 22588, 24373, 26117, 27818, 29474,
            31085, 32648, 34164, 35631, 37049, 38418, 39738, 41008,
            42230, 43404, 44530, 45609, 46642, 47630, 48575, 49477,
            50337, 51157, 51937, 52681, 53387, 54059, 54697, 55302,
            55876, 56421, 56937, 57426, 57888, 58326, 58741, 59132,
            59502, 59852, 60182, 60494, 60789, 61066, 61328, 61576,
            61809, 62029, 62236, 62431, 62615, 62788, 62951, 63105,
            63250, 63386, 63514, 63635, 63749, 63855, 63956, 64051,
            64140, 64224, 64302, 64376, 64446, 64512, 64573, 64631,
            64686, 64737, 64785, 64830, 64873, 64913, 64950, 64986,
            65019, 65050, 65079, 65107, 65133, 65157, 65180, 65202,
            65222, 65241, 65259, 65275, 65291, 65306, 65320, 65333,
            65345, 65357, 65368, 65378, 65387, 65396, 65405, 65413,
            65420, 65427, 65434, 65440, 65446, 65451, 65456, 65461,
            65466, 65470, 65474, 65478, 65481, 65485, 65488, 65491
        };

        // Pre-allocated steady-state scratch buffers (0 B/frame GC allocations!)
        private readonly int[][] _msb = new int[MaxChannels][];
        private readonly int[][] _lsb = new int[MaxChannels][];
        private readonly int[][] _reordered = new int[MaxChannels][];
        private readonly int[] _navi = new int[MaxSegments];
        private readonly byte[] _pbrBuf = new byte[MaxPbrBytes];
        private readonly byte[] _isoMask = new byte[MaxFrameSamples];
        private readonly XMetadata _metadata = new XMetadata();
        private readonly FoldPlan _foldPlan = new FoldPlan();
        private readonly XMode0FoldRenderer _mode0Renderer = new XMode0FoldRenderer();

        private int _pbrLen;
        private int _pbrDelay;
        private int _lastObservedPbrDelay;
        private int _hdStreamId = -1;
        private int _pbrResetCount;

        public bool EnableAlternateProfiles { get; set; } = false;
        public DtsXProfile ActiveProfile { get; private set; }
        public int ChannelCount { get; private set; }
        public int FrameSamples { get; private set; }
        public int SampleRate { get; private set; }
        public int PcmBitRes { get; private set; }
        public int PbrDelayFrames => _lastObservedPbrDelay;
        public int PbrBufferedBytes => _pbrLen;
        public int PbrResetCount => _pbrResetCount;
        public string LastError { get; private set; }

        public int[] Channel0 => _msb[0];
        public int[] Channel1 => _msb[1];
        public int[] Channel2 => _msb[2];
        public int[] Channel3 => _msb[3];
        public int[][] AllChannels => _msb;
        public XMetadata Metadata => _metadata;
        public FoldPlan FoldPlan => _foldPlan;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int[] GetChannel(int idx) => _msb[idx];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort Crc16Ccitt(byte* ptr, int len) => DcaMath.Crc16Ccitt(ptr, len);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Rmul15(int a, int b) => DcaMath.Rmul15(a, b);

        public BareXllChannelSetDecoder()
        {
            for (int c = 0; c < MaxChannels; c++)
            {
                _msb[c] = new int[MaxFrameSamples];
                _lsb[c] = new int[MaxFrameSamples];
            }
        }

        public void Reset()
        {
            _pbrLen = 0;
            _pbrDelay = 0;
            _lastObservedPbrDelay = 0;
            _hdStreamId = -1;
            ActiveProfile = DtsXProfile.None;
            ChannelCount = 0;
            FrameSamples = 0;
            SampleRate = 0;
            PcmBitRes = 0;
            LastError = null;
            _metadata.Clear();
            _foldPlan.ResetAllUnknown(0);
            _mode0Renderer.Reset();
        }

        public static bool TryParseCommonHeader(byte* xll, int len, out XllCommonGeom g)
        {
            g = default;
            if (xll == null || len < 16) return false;
            var br = new FastBitReader(xll, len, 0);
            if (br.Rb(32) != ExssMiniParser.SyncXll) return false;
            uint ver = br.Rb(4) + 1u;
            if (ver > 1u) return false;
            br.Skip(8); // header_size - 1
            int fszBits = (int)br.Rb(5) + 1;
            if (fszBits > 31) return false;
            g.FrameSize = (int)br.Rb(fszBits) + 1;
            g.NChSets = (int)br.Rb(4) + 1;
            int nsegsLog2 = (int)br.Rb(4);
            int nsegSampLog2 = (int)br.Rb(4);
            if (br.Overflowed || g.FrameSize < 16 || nsegsLog2 > 6 || nsegSampLog2 == 0 || nsegSampLog2 > 12 || (nsegsLog2 + nsegSampLog2) > 12)
                return false;
            g.NFrameSegs = 1 << nsegsLog2;
            g.NSegSamplesLog2 = nsegSampLog2;
            g.NSegSamples = 1 << nsegSampLog2;
            g.NFrameSamples = 1 << (nsegSampLog2 + nsegsLog2);
            g.SegSizeNBits = (int)br.Rb(5) + 1;
            if (g.SegSizeNBits > 24) return false;
            g.BandCrcPresent = (int)br.Rb(2);
            g.ScalableLsbs = br.Rb1() != 0;
            br.Skip(5); // ch_mask_nbits - 1
            g.FixedLsbWidth = g.ScalableLsbs ? (int)br.Rb(4) : 0;
            return !br.Overflowed && g.NFrameSegs <= MaxSegments && g.NFrameSamples <= MaxFrameSamples;
        }

        /// <summary>
        /// Decodes one Standard (0x02000850) 4-channel XLL-X payload directly (including 21-byte metadata CRC-16,
        /// Type-2 FoldPlan parsing, 16-bit nabits=5 inheritance, and scalable_lsbs join).
        /// </summary>
        public bool DecodeStandardPayload(byte* payload, int payloadLen, in XllCommonGeom geom)
        {
            const int XOff = 22;
            if (payload == null || payloadLen <= XOff + 4) { LastError = "xllx-short"; return false; }
            if (DcaMath.Crc16Ccitt(payload, 21) != 0) { LastError = "xllx-wrapper-crc"; return false; }

            if (!DecodeBareChSetCore(
                payload, payloadLen, XOff, payloadLen, geom,
                expectedChannels: 4, dstChannelOffset: 0, isAlternate: false,
                out int decodedCh, out int pcmBits, out int freq))
            {
                return false;
            }

            if (!DtsXMetadataParser.TryParse(payload, payloadLen, decodedCh, _metadata, out string metaErr))
            {
                LastError = metaErr;
                return false;
            }
            _foldPlan.BuildFromMetadata(_metadata);

            ActiveProfile = DtsXProfile.Standard714;
            ChannelCount = decodedCh;
            FrameSamples = geom.NFrameSamples;
            SampleRate = freq;
            PcmBitRes = pcmBits;
            LastError = null;
            return true;
        }

        private struct AltGeometry
        {
            public int Segments;
            public int SegSamplesLog2;
            public int NaviBits;
        }

        private struct AltHeader
        {
            public int Offset;
            public int Size;
            public int Channels;
        }

        private static bool TryReadAltGeometryAt(byte* control, int controlLen, int bitOff, out AltGeometry geom)
        {
            geom = default;
            var br = new FastBitReader(control, controlLen, bitOff);
            int segLog2 = (int)br.Rb(4);
            int sampLog2 = (int)br.Rb(4);
            int navBits = (int)br.Rb(5) + 1;
            if (br.Overflowed || segLog2 > 3 || sampLog2 == 0 || sampLog2 > 9) return false;
            int segs = 1 << segLog2;
            int segSamp = 1 << sampLog2;
            if (segs <= AltMaxSegments && segs * segSamp == AltFrameSamples && navBits >= 4 && navBits <= 20)
            {
                geom = new AltGeometry { Segments = segs, SegSamplesLog2 = sampLog2, NaviBits = navBits };
                return true;
            }
            return false;
        }

        private static bool TryFindUniqueAltGeometry(byte* control, int controlLen, int firstBit, int lastBit, out int commonBit, out AltGeometry geom)
        {
            commonBit = 0;
            geom = default;
            bool found = false;
            for (int bit = firstBit; bit <= lastBit; bit++)
            {
                if (TryReadAltGeometryAt(control, controlLen, bit, out var g))
                {
                    if (found) return false; // ambiguous
                    found = true;
                    commonBit = bit;
                    geom = g;
                }
            }
            return found;
        }

        private static bool TryReadAltHeaderAt(byte* payload, int payloadLen, int byteOff, out AltHeader hdr)
        {
            hdr = default;
            if (byteOff < 0 || byteOff + 6 > payloadLen) return false;
            var br = new FastBitReader(payload, payloadLen, byteOff * 8);
            int hdrSize = (int)br.Rb(10) + 1;
            int ch = (int)br.Rb(4) + 1;
            if (br.Overflowed || ch > 8) return false;
            br.Skip(ch);
            int pcmRes = (int)br.Rb(5) + 1;
            int storRes = (int)br.Rb(5) + 1;
            uint freqIdx = br.Rb(4);
            uint freqMod = br.Rb(2);
            uint replSet = br.Rb(2);
            if (br.Overflowed) return false;
            int hdrEnd = byteOff + hdrSize;
            if (hdrEnd > payloadLen || pcmRes > storRes ||
                (storRes != 16 && storRes != 20 && storRes != 24) ||
                freqIdx != 12u || freqMod != 0u || replSet != 0u)
                return false;
            if (DcaMath.Crc16Ccitt(payload + byteOff, hdrSize) != 0) return false;
            hdr = new AltHeader { Offset = byteOff, Size = hdrSize, Channels = ch };
            return true;
        }

        private static bool TryFindAltSecondHeader(byte* payload, int payloadLen, byte* control, int controlLen, int commonBit, int offsetBias, out AltHeader hdr)
        {
            hdr = default;
            int fieldWidth = commonBit - 14;
            if (fieldWidth <= 0 || fieldWidth > 24) return false;
            var br = new FastBitReader(control, controlLen, 9);
            int encodedSpan = (int)br.Rb(fieldWidth);
            if (br.Overflowed) return false;
            int nominal = encodedSpan * 2 + offsetBias;
            bool found = false;
            for (int delta = 0; delta <= 1; delta++)
            {
                int off = nominal - delta;
                if (off < 0) continue;
                if (TryReadAltHeaderAt(payload, payloadLen, off, out var cand) && cand.Channels == 4)
                {
                    if (found) return false; // ambiguous
                    found = true;
                    hdr = cand;
                }
            }
            return found;
        }

        private static bool TryFindAltInnerControl(byte* payload, int secondHdrOff, out byte* ctrlPtr, out int ctrlLen)
        {
            ctrlPtr = null;
            ctrlLen = 0;
            int searchStart = secondHdrOff > 24 ? secondHdrOff - 24 : 0;
            int winLen = secondHdrOff - searchStart;
            if (winLen < 14) return false;
            // Search backwards for inner suffix: [0x02, 0x34, 0x38, 0x8C, 0x4F, 0x00]
            for (int p = secondHdrOff - 6; p >= searchStart; p--)
            {
                if (payload[p] == 0x02 && payload[p + 1] == 0x34 && payload[p + 2] == 0x38 &&
                    payload[p + 3] == 0x8C && payload[p + 4] == 0x4F && payload[p + 5] == 0x00)
                {
                    int cStart = p + 6;
                    int cLen = secondHdrOff - cStart;
                    if (cLen >= 8 && cLen <= 9)
                    {
                        ctrlPtr = payload + cStart;
                        ctrlLen = cLen;
                        return true;
                    }
                    return false;
                }
            }
            return false;
        }

        /// <summary>
        /// Decodes an Alternate Object Profile (0xF14000D0/D1/D3/D4) payload:
        /// Set 1 (1..5 objects) + optional Set 2 (4 fixed heights), plus DtsXMetadataParser & XMode0FoldRenderer.
        /// </summary>
        public bool DecodeAlternatePayload(byte* payload, int payloadLen)
        {
            if (payload == null || payloadLen < 24) { LastError = "alt-short"; return false; }
            var profile = ExssMiniParser.ClassifySyncword(DcaMath.ReadU32BE(payload));
            if (profile < DtsXProfile.AltD0 || profile > DtsXProfile.AltD4)
            {
                LastError = "alt-profile"; return false;
            }
            if (!DtsXMetadataParser.TryFindAlternateProtectedPrefix(payload, payloadLen, out int prefixEnd, out byte setMask))
            {
                LastError = "alt-prefix-crc"; return false;
            }
            int controlStart = prefixEnd + 6;
            if (controlStart >= payloadLen) { LastError = "alt-ctrl-oob"; return false; }
            byte tag = payload[controlStart];
            int controlSize = tag == 0xB2 ? 7 : ((tag >= 0xC2 && tag <= 0xC6) ? 8 : 0);
            if (controlSize == 0 || controlStart + controlSize > payloadLen)
            {
                LastError = "alt-ctrl-tag"; return false;
            }
            int firstHdrOff = controlStart + controlSize;
            int offsetBias = controlStart + 12;
            int firstGeomEnd = profile == DtsXProfile.AltD3 ? 31 : (profile == DtsXProfile.AltD4 ? 26 : 25);

            if (!TryFindUniqueAltGeometry(payload + controlStart, controlSize, 18, firstGeomEnd, out int commonBit, out var firstGeom))
            {
                LastError = "alt-geom1"; return false;
            }
            if (!TryReadAltHeaderAt(payload, payloadLen, firstHdrOff, out var firstHdr))
            {
                LastError = "alt-hdr1"; return false;
            }

            bool chOk = profile == DtsXProfile.AltD0 ? (firstHdr.Channels == 1 || firstHdr.Channels == 3)
                : profile == DtsXProfile.AltD1 ? firstHdr.Channels == 2
                : profile == DtsXProfile.AltD3 ? firstHdr.Channels == 4
                : firstHdr.Channels == 5;
            if (!chOk) { LastError = "alt-ch1-count"; return false; }

            bool hasSecond = (setMask & 0x02) != 0;
            AltHeader secondHdr = default;
            AltGeometry secondGeom = default;
            if (hasSecond)
            {
                if (!TryFindAltSecondHeader(payload, payloadLen, payload + controlStart, controlSize, commonBit, offsetBias, out secondHdr))
                {
                    LastError = "alt-hdr2"; return false;
                }
                if (!TryFindAltInnerControl(payload, secondHdr.Offset, out byte* innerCtrl, out int innerLen))
                {
                    LastError = "alt-inner-ctrl"; return false;
                }
                int secStart = profile == DtsXProfile.AltD0 ? 18 : 19;
                if (!TryFindUniqueAltGeometry(innerCtrl, innerLen, secStart, 26, out _, out secondGeom))
                {
                    LastError = "alt-geom2"; return false;
                }
            }

            int firstBoundary = hasSecond ? secondHdr.Offset : payloadLen;
            var geom1 = new XllCommonGeom
            {
                FrameSize = payloadLen,
                NChSets = 1,
                NFrameSegs = firstGeom.Segments,
                NSegSamplesLog2 = firstGeom.SegSamplesLog2,
                NSegSamples = 1 << firstGeom.SegSamplesLog2,
                NFrameSamples = AltFrameSamples,
                SegSizeNBits = firstGeom.NaviBits,
                BandCrcPresent = 0,
                ScalableLsbs = false,
                FixedLsbWidth = 0
            };

            if (!DecodeBareChSetCore(
                payload, payloadLen, firstHdr.Offset, firstBoundary, geom1,
                expectedChannels: firstHdr.Channels, dstChannelOffset: 0, isAlternate: true,
                out int ch1, out int pcm1, out int freq1))
            {
                return false;
            }

            int totalCh = ch1;
            if (hasSecond)
            {
                var geom2 = new XllCommonGeom
                {
                    FrameSize = payloadLen,
                    NChSets = 1,
                    NFrameSegs = secondGeom.Segments,
                    NSegSamplesLog2 = secondGeom.SegSamplesLog2,
                    NSegSamples = 1 << secondGeom.SegSamplesLog2,
                    NFrameSamples = AltFrameSamples,
                    SegSizeNBits = secondGeom.NaviBits,
                    BandCrcPresent = 0,
                    ScalableLsbs = false,
                    FixedLsbWidth = 0
                };

                if (!DecodeBareChSetCore(
                    payload, payloadLen, secondHdr.Offset, payloadLen, geom2,
                    expectedChannels: secondHdr.Channels, dstChannelOffset: ch1, isAlternate: true,
                    out int ch2, out int pcm2, out _))
                {
                    return false;
                }
                if (pcm2 != pcm1) { LastError = "alt-mixed-pcmres"; return false; }
                totalCh += ch2;
            }

            if (!DtsXMetadataParser.TryParse(payload, payloadLen, totalCh, _metadata, out string metaErr))
            {
                LastError = metaErr;
                return false;
            }
            _foldPlan.BuildFromMetadata(_metadata);
            if (_foldPlan.HasUnknown)
                _mode0Renderer.Apply(_foldPlan, _metadata, AltFrameSamples);

            ActiveProfile = profile;
            ChannelCount = totalCh;
            FrameSamples = AltFrameSamples;
            SampleRate = freq1;
            PcmBitRes = pcm1;
            LastError = null;
            return true;
        }

        /// <summary>
        /// Decodes a standalone XLL-X / D0-D4 payload span (dispatches Standard vs Alternate automatically).
        /// </summary>
        public bool DecodeExtensionPayload(ReadOnlySpan<byte> payload, in XllCommonGeom geom)
        {
            if (payload.Length < 4) { LastError = "xllx-short"; return false; }
            fixed (byte* ptr = payload)
            {
                var prof = ExssMiniParser.ClassifySyncword(DcaMath.ReadU32BE(ptr));
                if (prof == DtsXProfile.Standard714)
                    return DecodeStandardPayload(ptr, payload.Length, geom);
                if (prof >= DtsXProfile.AltD0 && prof <= DtsXProfile.AltD4)
                {
                    if (!EnableAlternateProfiles) { LastError = "alt-disabled"; return false; }
                    return DecodeAlternatePayload(ptr, payload.Length);
                }
                LastError = "xllx-unknown-sync";
                return false;
            }
        }

        private bool DecodeBareChSetCore(
            byte* payload,
            int payloadLen,
            int chsetOffset,
            int boundary,
            in XllCommonGeom geom,
            int expectedChannels,
            int dstChannelOffset,
            bool isAlternate,
            out int outChannels,
            out int outPcmBitRes,
            out int outFreq)
        {
            outChannels = 0; outPcmBitRes = 0; outFreq = 0;

            if (chsetOffset < 0 || boundary > payloadLen || chsetOffset + 4 > boundary)
            {
                LastError = "chs-bounds"; return false;
            }
            if (geom.NFrameSamples <= 0 || geom.NFrameSamples > MaxFrameSamples ||
                geom.NFrameSegs <= 0 || geom.NFrameSegs > MaxSegments ||
                geom.NSegSamples <= 0 || geom.NSegSamples * geom.NFrameSegs != geom.NFrameSamples)
            {
                LastError = "chs-geom"; return false;
            }

            var br = new FastBitReader(payload, boundary, chsetOffset * 8);
            int headerPos = br.BitPos;
            int headerSize = (int)br.Rb(10) + 1;
            if (br.Overflowed || chsetOffset + headerSize > boundary)
            {
                LastError = "chs-hdr-bounds"; return false;
            }
            if (DcaMath.Crc16Ccitt(payload + chsetOffset, headerSize) != 0)
            {
                LastError = "chs-hdr-crc"; return false;
            }

            int nch = (int)br.Rb(4) + 1;
            if (nch != expectedChannels || nch <= 0 || dstChannelOffset + nch > MaxChannels)
            {
                LastError = "chs-nch"; return false;
            }
            uint resEnc = br.Rb(nch);
            uint fullMask = (1u << nch) - 1u;
            if (resEnc != fullMask) { LastError = "chs-core-ref"; return false; }

            int pcmBitRes = (int)br.Rb(5) + 1;
            int storageBitRes = (int)br.Rb(5) + 1;
            if ((storageBitRes != 16 && storageBitRes != 20 && storageBitRes != 24) || pcmBitRes > storageBitRes || pcmBitRes > 24)
            {
                LastError = "chs-bitres"; return false;
            }

            int freqIdx = (int)br.Rb(4);
            int freq = (int)SamplingFreqs[freqIdx];
            int freqMod = (int)br.Rb(2);
            int replSet = (int)br.Rb(2);
            if (br.Overflowed || freqMod != 0 || replSet != 0) { LastError = "chs-freqmod"; return false; }
            if (freq > 96000)
            {
                // nfreqbands > 1 (>96 kHz): fail closed so caller safely falls back to bed-upmix!
                LastError = "xll-nfreqbands-gt-1";
                return false;
            }

            if (isAlternate)
            {
                // ChsMappingSyntax::AlternatePrefix(2)
                br.Skip(2);
            }
            else
            {
                if (br.Rb1() != 0) { LastError = "chs-custom-map"; return false; }
            }
            if (br.Overflowed) { LastError = "chs-hdr-ovf"; return false; }

            int nabits = storageBitRes > 16 ? 5 : (storageBitRes > 8 ? 4 : 3);
            if (!isAlternate && geom.NChSets > 1 && nabits < 5) nabits++;

            bool decorEnabled = br.Rb1() != 0;
            int* origOrder = stackalloc int[8];
            int* decorCoeff = stackalloc int[4];
            for (int i = 0; i < 4; i++) decorCoeff[i] = 0;
            if (decorEnabled && nch > 1)
            {
                int chNbits = DcaMath.CeilLog2(nch);
                uint orderMask = 0;
                for (int i = 0; i < nch; i++)
                {
                    int o = (int)br.Rb(chNbits);
                    if (o >= nch || (orderMask & (1u << o)) != 0)
                    {
                        LastError = "chs-orig-order"; return false;
                    }
                    orderMask |= 1u << o;
                    origOrder[i] = o;
                }
                for (int i = 0; i < nch / 2; i++)
                    decorCoeff[i] = br.Rb1() != 0 ? br.GetLinear(7) : 0;
            }
            else
            {
                decorEnabled = false;
                for (int i = 0; i < nch; i++) origOrder[i] = i;
            }

            int* adaptOrder = stackalloc int[8];
            int* fixedOrder = stackalloc int[8];
            int highestPred = 0;
            for (int i = 0; i < nch; i++)
            {
                int o = (int)br.Rb(4);
                adaptOrder[i] = o;
                if (o > highestPred) highestPred = o;
            }
            if (highestPred > geom.NSegSamples) { LastError = "chs-pred-order"; return false; }
            for (int i = 0; i < nch; i++)
                fixedOrder[i] = adaptOrder[i] != 0 ? 0 : (int)br.Rb(2);

            int* refl = stackalloc int[8 * 16];
            for (int i = 0; i < nch; i++)
            {
                int ord = adaptOrder[i];
                for (int j = 0; j < ord; j++)
                {
                    int k = br.GetLinear(8);
                    if (k <= -128 || k >= 128) { LastError = "chs-refl"; return false; }
                    refl[i * 16 + j] = k < 0 ? -XllReflCoeff[-k] : XllReflCoeff[k];
                }
            }

            int lsbSecSize = 0;
            int* nScalableLsbs = stackalloc int[8];
            int* bwAdjust = stackalloc int[8];
            if (geom.ScalableLsbs)
            {
                lsbSecSize = (int)br.Rb(geom.SegSizeNBits);
                if (lsbSecSize != 0 && geom.BandCrcPresent > 1) lsbSecSize += 2;
                for (int i = 0; i < nch; i++) nScalableLsbs[i] = (int)br.Rb(4);
                for (int i = 0; i < nch; i++) bwAdjust[i] = (int)br.Rb(4);
            }
            else
            {
                for (int i = 0; i < nch; i++) { nScalableLsbs[i] = 0; bwAdjust[i] = 0; }
            }
            if (br.Overflowed) { LastError = "chs-hdr-trunc"; return false; }

            int headerEnd = headerPos + headerSize * 8;
            if (br.BitPos > headerEnd) { LastError = "chs-hdr-overrun"; return false; }

            int naviStart = headerEnd >> 3;
            int naviSize = ((geom.NFrameSegs * geom.SegSizeNBits) + 7) / 8 + 2;
            if (naviStart + naviSize > boundary) { LastError = "chs-navi-bounds"; return false; }
            if (DcaMath.Crc16Ccitt(payload + naviStart, naviSize) != 0) { LastError = "chs-navi-crc"; return false; }

            var nbr = new FastBitReader(payload, boundary, naviStart * 8);
            int totalBandBytes = 0;
            for (int s = 0; s < geom.NFrameSegs; s++)
            {
                int segB = (int)nbr.Rb(geom.SegSizeNBits) + 1;
                _navi[s] = segB;
                totalBandBytes += segB;
            }
            int dataStart = naviStart + naviSize;
            int audioEnd = dataStart + totalBandBytes;
            if (nbr.Overflowed || audioEnd > boundary) { LastError = "chs-band-bounds"; return false; }
            if (isAlternate && (boundary - audioEnd) > AltMaxInterstitial)
            {
                LastError = "alt-interstitial"; return false;
            }

            if (!br.Seek(dataStart * 8)) { LastError = "chs-seek"; return false; }

            int nFrameSamples = geom.NFrameSamples;
            int nSegSamples = geom.NSegSamples;
            int nSegLog2 = geom.NSegSamplesLog2;

            bool segCommon = false;
            bool* riceFlag = stackalloc bool[8];
            int* hybridBits = stackalloc int[8];
            int* baA = stackalloc int[8];
            int* baB = stackalloc int[8];
            int* nsA = stackalloc int[8];

            int bandEnd = br.BitPos;
            for (int seg = 0; seg < geom.NFrameSegs; seg++)
            {
                int segBytes = _navi[seg];
                bandEnd += segBytes * 8;
                if (bandEnd > boundary * 8) { LastError = "chs-seg-oob"; return false; }

                if (!(seg != 0 && br.Rb1() != 0))
                {
                    segCommon = br.Rb1() != 0;
                    int kCnt = segCommon ? 1 : nch;
                    for (int i = 0; i < kCnt; i++)
                    {
                        riceFlag[i] = br.Rb1() != 0;
                        if (!segCommon && riceFlag[i] && br.Rb1() != 0)
                            hybridBits[i] = (int)br.Rb(nabits) + 1;
                        else
                            hybridBits[i] = 0;
                    }
                    for (int i = 0; i < kCnt; i++)
                    {
                        if (seg == 0)
                        {
                            int a = (int)br.Rb(nabits);
                            if (!riceFlag[i] && a != 0) a++;
                            baA[i] = a;
                            nsA[i] = segCommon ? highestPred : adaptOrder[i];
                        }
                        else { baA[i] = 0; nsA[i] = 0; }
                        int b = (int)br.Rb(nabits);
                        if (!riceFlag[i] && b != 0) b++;
                        baB[i] = b;
                    }
                }
                if (br.Overflowed) { LastError = "chs-seg-hdr"; return false; }

                int segBase = seg * nSegSamples;
                for (int i = 0; i < nch; i++)
                {
                    int k = segCommon ? 0 : i;
                    int na = nsA[k];
                    int nb = nSegSamples - na;
                    if (na < 0 || nb < 0) { LastError = "chs-na-oob"; return false; }
                    int[] buf = _msb[dstChannelOffset + i];
                    if (!riceFlag[k])
                    {
                        int a = baA[k], b = baB[k];
                        if ((uint)a > 32u || (uint)b > 32u) { LastError = "chs-lin-bits"; return false; }
                        for (int s = 0; s < na; s++) buf[segBase + s] = br.GetLinear(a);
                        for (int s = 0; s < nb; s++) buf[segBase + na + s] = br.GetLinear(b);
                    }
                    else
                    {
                        int a = baA[k], b = baB[k], hb = hybridBits[k];
                        if ((uint)a > 31u || (uint)b > 31u || (uint)hb > 32u) { LastError = "chs-rice-bits"; return false; }
                        for (int s = 0; s < na; s++) buf[segBase + s] = br.GetRice(a);
                        if (hb != 0)
                        {
                            int niso = (int)br.Rb(nSegLog2);
                            if (br.Overflowed || niso > nb) { LastError = "chs-niso"; return false; }
                            Array.Clear(_isoMask, 0, nb);
                            for (int t = 0; t < niso; t++)
                            {
                                int idx = (int)br.Rb(nSegLog2);
                                if ((uint)idx >= (uint)nb) { LastError = "chs-iso-idx"; return false; }
                                _isoMask[idx] = 1;
                            }
                            for (int s = 0; s < nb; s++)
                                buf[segBase + na + s] = _isoMask[s] != 0 ? br.GetLinear(hb) : br.GetRice(b);
                        }
                        else
                        {
                            for (int s = 0; s < nb; s++) buf[segBase + na + s] = br.GetRice(b);
                        }
                    }
                    if (br.Overflowed) { LastError = "chs-entropy-ovf"; return false; }
                }

                if (br.BitPos > bandEnd) { LastError = "chs-band-overrun"; return false; }
                if (isAlternate && (bandEnd - br.BitPos) > 32) { LastError = "alt-trailing-bits"; return false; }

                if (lsbSecSize != 0)
                {
                    if (lsbSecSize > segBytes) { LastError = "chs-lsb-size"; return false; }
                    int lsbStart = bandEnd - lsbSecSize * 8;
                    if (lsbStart < br.BitPos || !br.Seek(lsbStart)) { LastError = "chs-lsb-seek"; return false; }
                    for (int i = 0; i < nch; i++)
                    {
                        int w = nScalableLsbs[i];
                        if (w != 0)
                        {
                            int[] lbuf = _lsb[dstChannelOffset + i];
                            for (int s = 0; s < nSegSamples; s++) lbuf[segBase + s] = (int)br.Rb(w);
                        }
                    }
                    if (br.Overflowed || br.BitPos > bandEnd) { LastError = "chs-lsb-ovf"; return false; }
                }
                if (!br.Seek(bandEnd)) { LastError = "chs-seg-seek"; return false; }
            }

            // 1. Inverse adaptive / fixed prediction
            int* coeff = stackalloc int[16];
            long* taps = stackalloc long[16];
            for (int ch = 0; ch < nch; ch++)
            {
                int ord = adaptOrder[ch];
                fixed (int* buf = _msb[dstChannelOffset + ch])
                {
                    if (ord > 0)
                    {
                        for (int j = 0; j < ord; j++)
                        {
                            int rc = refl[ch * 16 + j];
                            for (int k = 0; k < (j + 1) / 2; k++)
                            {
                                int t1 = coeff[k];
                                int t2 = coeff[j - k - 1];
                                coeff[k] = t1 + DcaMath.Mul16(rc, t2);
                                coeff[j - k - 1] = t2 + DcaMath.Mul16(rc, t1);
                            }
                            coeff[j] = rc;
                        }
                        for (int k = 0; k < ord; k++) taps[k] = coeff[ord - 1 - k];
                        int end = nFrameSamples - ord;
                        for (int j = 0; j < end; j++)
                        {
                            long err = 0;
                            for (int k = 0; k < ord; k++) err += (long)buf[j + k] * taps[k];
                            buf[j + ord] -= DcaMath.Clip23(DcaMath.Norm16(err));
                        }
                    }
                    else
                    {
                        int fo = fixedOrder[ch];
                        for (int p = 0; p < fo; p++)
                            for (int k = 1; k < nFrameSamples; k++)
                                buf[k] += buf[k - 1];
                    }
                }
            }

            // 2. Inverse pairwise decorrelation + reorder
            if (decorEnabled)
            {
                int pairs = nch / 2;
                for (int i = 0; i < pairs; i++)
                {
                    int c = decorCoeff[i];
                    if (c != 0)
                    {
                        fixed (int* src = _msb[dstChannelOffset + i * 2])
                        fixed (int* dst = _msb[dstChannelOffset + i * 2 + 1])
                        {
                            for (int s = 0; s < nFrameSamples; s++)
                                dst[s] += (src[s] * c + 4) >> 3;
                        }
                    }
                }
                for (int i = 0; i < nch; i++) _reordered[origOrder[i]] = _msb[dstChannelOffset + i];
                for (int i = 0; i < nch; i++) _msb[dstChannelOffset + i] = _reordered[i];
            }

            // 3. Scalable LSB join
            if (geom.ScalableLsbs)
            {
                for (int ch = 0; ch < nch; ch++)
                {
                    int adj = bwAdjust[ch], nsc = nScalableLsbs[ch];
                    int shift = geom.FixedLsbWidth != 0
                        ? geom.FixedLsbWidth
                        : ((nsc != 0 && adj != 0) ? nsc + adj - 1 : nsc + adj);
                    if (shift != 0)
                    {
                        fixed (int* m = _msb[dstChannelOffset + ch])
                        fixed (int* l = _lsb[dstChannelOffset + ch])
                        {
                            if (nsc != 0)
                                for (int s = 0; s < nFrameSamples; s++) m[s] = (m[s] << shift) + (l[s] << adj);
                            else
                                for (int s = 0; s < nFrameSamples; s++) m[s] <<= shift;
                        }
                    }
                }
            }

            // 4. Upshift to 24-bit + clip23
            int up = 24 - pcmBitRes;
            for (int ch = 0; ch < nch; ch++)
            {
                fixed (int* m = _msb[dstChannelOffset + ch])
                {
                    if (up > 0)
                        for (int s = 0; s < nFrameSamples; s++) m[s] = DcaMath.Clip23(m[s] << up);
                    else
                        for (int s = 0; s < nFrameSamples; s++) m[s] = DcaMath.Clip23(m[s]);
                }
            }

            outChannels = nch;
            outPcmBitRes = pcmBitRes;
            outFreq = freq;
            return true;
        }

        /// <summary>
        /// Feeds one DTS access unit (Core + EXSS or standalone EXSS) and decodes XLL-X / D0-D4 if ready.
        /// Zero heap allocations per frame.
        /// </summary>
        public bool FeedAccessUnit(ReadOnlySpan<byte> dtsPacket)
        {
            if (dtsPacket.Length < 16) return false;
            int exssOff = 0;
            uint sw0 = DcaMath.ReadU32BE(dtsPacket, 0);
            if (sw0 == DtsSyncFramer.SyncCore)
            {
                int csz = DtsSyncFramer.TryParseCoreFrameSize(dtsPacket, 0);
                if (csz <= 0 || csz >= dtsPacket.Length) return false;
                exssOff = csz;
            }
            else if (sw0 != DtsSyncFramer.SyncExss)
            {
                if (!DtsSyncFramer.TryReadNextFrame(dtsPacket, 0, out var fr) || fr.ExssOffset < 0)
                    return false;
                exssOff = fr.ExssOffset;
            }
            fixed (byte* ptr = dtsPacket)
            {
                return FeedExssPacket(ptr + exssOff, dtsPacket.Length - exssOff, out _);
            }
        }

        public bool FeedExssPacket(ReadOnlySpan<byte> exss, out int exssSize)
        {
            fixed (byte* ptr = exss)
            {
                return FeedExssPacket(ptr, exss.Length, out exssSize);
            }
        }

        /// <summary>
        /// Parses EXSS header (with lbrSz fix + 64-bit nav), updates bounded 256 KiB PBR buffer,
        /// and decodes Standard 0x02000850 or Alternate D0-D4 XLL-X frame when ready.
        /// </summary>
        public bool FeedExssPacket(byte* exss, int exssAvail, out int exssSize)
        {
            exssSize = 0;
            if (!ExssMiniParser.TryParseExss(exss, exssAvail, out var ex))
            {
                LastError = "exss-invalid";
                return false;
            }
            exssSize = ex.ExssSize;
            if (!ex.HasXll) { LastError = "exss-no-xll"; return false; }

            if (_hdStreamId >= 0 && _hdStreamId != ex.HdStreamId)
            {
                _pbrLen = 0;
                _pbrDelay = 0;
                _pbrResetCount++;
            }
            _hdStreamId = ex.HdStreamId;
            if (ex.XllSyncPresent && ex.XllDelayFrames > _lastObservedPbrDelay)
                _lastObservedPbrDelay = ex.XllDelayFrames;

            byte* pktXll = exss + ex.XllOffset;
            int xllSz = ex.XllSize;
            byte* framePtr = null;
            int frameLen = 0;
            bool fromPbr = false;

            if (_pbrLen == 0)
            {
                // Honor nonzero xll_delay_nframes even when xll_sync_offset == 0 so smoothed frames are never presented early
                if (ex.XllSyncPresent && ex.XllDelayFrames > 0 && ex.XllSyncOffset >= 0 && ex.XllSyncOffset < xllSz)
                {
                    byte* d = pktXll + ex.XllSyncOffset;
                    int dlen = xllSz - ex.XllSyncOffset;
                    if (dlen > _pbrBuf.Length)
                    {
                        _pbrLen = 0; _pbrDelay = 0; _pbrResetCount++; LastError = "pbr-overflow"; return false;
                    }
                    fixed (byte* pb = _pbrBuf) Buffer.MemoryCopy(d, pb, _pbrBuf.Length, dlen);
                    _pbrLen = dlen;
                    _pbrDelay = ex.XllDelayFrames;
                    LastError = "pbr-buffering";
                    return false;
                }
                if (TryParseCommonHeader(pktXll, xllSz, out XllCommonGeom g0) && g0.FrameSize <= xllSz)
                {
                    framePtr = pktXll;
                    frameLen = g0.FrameSize;
                    if (g0.FrameSize < xllSz)
                    {
                        int rem = xllSz - g0.FrameSize;
                        if (rem > _pbrBuf.Length)
                        {
                            _pbrLen = 0; _pbrDelay = 0; _pbrResetCount++; LastError = "pbr-overflow"; return false;
                        }
                        fixed (byte* pb = _pbrBuf) Buffer.MemoryCopy(pktXll + g0.FrameSize, pb, _pbrBuf.Length, rem);
                        _pbrLen = rem;
                    }
                }
                else if (ex.XllSyncPresent && ex.XllSyncOffset >= 0 && ex.XllSyncOffset < xllSz)
                {
                    byte* d = pktXll + ex.XllSyncOffset;
                    int dlen = xllSz - ex.XllSyncOffset;
                    if (dlen > _pbrBuf.Length)
                    {
                        _pbrLen = 0; _pbrDelay = 0; _pbrResetCount++; LastError = "pbr-overflow"; return false;
                    }
                    if (TryParseCommonHeader(d, dlen, out XllCommonGeom g1) && g1.FrameSize <= dlen)
                    {
                        framePtr = d;
                        frameLen = g1.FrameSize;
                        if (g1.FrameSize < dlen)
                        {
                            int rem = dlen - g1.FrameSize;
                            if (rem > _pbrBuf.Length)
                            {
                                _pbrLen = 0; _pbrDelay = 0; _pbrResetCount++; LastError = "pbr-overflow"; return false;
                            }
                            fixed (byte* pb = _pbrBuf) Buffer.MemoryCopy(d + g1.FrameSize, pb, _pbrBuf.Length, rem);
                            _pbrLen = rem;
                        }
                    }
                    else if (TryParseCommonHeader(d, dlen, out XllCommonGeom gPart) && gPart.FrameSize <= _pbrBuf.Length)
                    {
                        // Partial frame starting at xll_sync_offset with delay=0: accumulate until complete
                        fixed (byte* pb = _pbrBuf) Buffer.MemoryCopy(d, pb, _pbrBuf.Length, dlen);
                        _pbrLen = dlen;
                        _pbrDelay = 0;
                        LastError = "pbr-buffering";
                        return false;
                    }
                }
            }
            else
            {
                if (xllSz > _pbrBuf.Length - _pbrLen)
                {
                    // Guard against 256 KiB PBR buffer overflow on corrupt/runaway streams!
                    _pbrLen = 0;
                    _pbrDelay = 0;
                    _pbrResetCount++;
                    LastError = "pbr-overflow";
                    return false;
                }
                fixed (byte* pb = _pbrBuf)
                {
                    Buffer.MemoryCopy(pktXll, pb + _pbrLen, _pbrBuf.Length - _pbrLen, xllSz);
                    _pbrLen += xllSz;
                    if (_pbrDelay > 0)
                    {
                        _pbrDelay--;
                        if (_pbrDelay > 0) { LastError = "pbr-buffering"; return false; }
                    }
                    if (TryParseCommonHeader(pb, _pbrLen, out XllCommonGeom gp))
                    {
                        if (gp.FrameSize > _pbrBuf.Length)
                        {
                            _pbrLen = 0;
                            _pbrDelay = 0;
                            _pbrResetCount++;
                            LastError = "pbr-frame-too-large";
                            return false;
                        }
                        if (gp.FrameSize <= _pbrLen)
                        {
                            fromPbr = true;
                            frameLen = gp.FrameSize;
                        }
                        else
                        {
                            // Valid XLL common header, waiting for remaining bytes in next EXSS packet
                            LastError = "pbr-buffering";
                            return false;
                        }
                    }
                    else
                    {
                        // Corrupt PBR sync -> reset cleanly so next sync recovers
                        _pbrLen = 0;
                        _pbrDelay = 0;
                        _pbrResetCount++;
                        LastError = "pbr-desync";
                        return false;
                    }
                }
            }

            if (fromPbr)
            {
                fixed (byte* pb = _pbrBuf)
                {
                    TryParseCommonHeader(pb, frameLen, out XllCommonGeom geom);
                    bool ok = LocateAndDecode(pb, frameLen, geom, ex.HasNavHint ? ex.NavOffset : -1, ex.HasNavHint ? ex.NavSize : -1);
                    int rem = _pbrLen - frameLen;
                    if (rem > 0) Buffer.MemoryCopy(pb + frameLen, pb, _pbrBuf.Length, rem);
                    _pbrLen = rem;
                    return ok;
                }
            }
            if (framePtr != null)
            {
                TryParseCommonHeader(framePtr, frameLen, out XllCommonGeom geom);
                return LocateAndDecode(framePtr, frameLen, geom, ex.HasNavHint ? ex.NavOffset : -1, ex.HasNavHint ? ex.NavSize : -1);
            }
            return false;
        }

        private bool LocateAndDecode(byte* xll, int frameLen, in XllCommonGeom geom, int navOff, int navSz)
        {
            // 1. EXSS 64-bit navigation hint fast path (falls back to CRC-16 scan if hint disagrees with PBR frame)
            if (navOff >= 0 && navSz >= 24 && navOff + navSz <= frameLen)
            {
                uint sw = DcaMath.ReadU32BE(xll + navOff);
                if (sw == ExssMiniParser.SyncXllX && DecodeStandardPayload(xll + navOff, navSz, geom))
                    return true;
            }

            // 2. CRC-16 verified scan over XLL frame for Standard 0x02000850 and Alternate 0xF14000D0..D4
            if (frameLen > 24 && ExssMiniParser.TryLocateExtensionInBuffer(xll + 24, frameLen - 24, requireCrc: true, out int relOff, out var prof))
            {
                int pos = 24 + relOff;
                if (prof == DtsXProfile.Standard714)
                    return DecodeStandardPayload(xll + pos, frameLen - pos, geom);
                if (prof >= DtsXProfile.AltD0 && prof <= DtsXProfile.AltD4)
                {
                    if (!EnableAlternateProfiles) { LastError = "alt-disabled"; return false; }
                    return DecodeAlternatePayload(xll + pos, frameLen - pos);
                }
            }

            LastError = "xllx-not-found";
            return false;
        }
    }
}
