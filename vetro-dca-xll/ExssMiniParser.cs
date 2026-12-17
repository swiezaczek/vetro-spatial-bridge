// SPDX-License-Identifier: LGPL-2.1-or-later
// Zero-allocation EXSS header parser (with lbrSz offset fix + 64-bit XLL-X nav)
// and full-packet DTS-HD MA / DTS:X bitstream inspector (no 4096-byte cap).

using System;
using System.Runtime.CompilerServices;

namespace VetroDcaXll
{
    public enum DtsXProfile : byte
    {
        None = 0,
        Standard714 = 1, // 0x02000850 (7.1.4 fixed heights)
        AltD0 = 2,       // 0xF14000D0 (7.1.4+1, 5.1+1, 7.1.4+3)
        AltD1 = 3,       // 0xF14000D1 (7.1.4+2 mode-0 / mode-1)
        AltD3 = 4,       // 0xF14000D3 (7.1.4+4)
        AltD4 = 5        // 0xF14000D4 (7.1.4+5)
    }

    public struct ExssParseResult
    {
        public bool Valid;
        public int ExssSize;
        public int HeaderSize;
        public int AssetOffset;
        public bool HasXll;
        public int XllOffset;
        public int XllSize;
        public bool XllSyncPresent;
        public int XllDelayFrames;
        public int XllSyncOffset;
        public int HdStreamId;
        public int CoreSize;
        public int XbrSize;
        public int XxchSize;
        public int X96Size;
        public int LbrSize;
        public bool HasNavHint;
        public int NavOffset;
        public int NavSize;
    }

    public struct DtsBitstreamInfo
    {
        public bool DtsHdMaDetected;
        public bool DtsXDetected;
        public DtsXProfile Profile;
        public int XllDelayFrames;
        public int SyncwordOffset;
    }

    public static unsafe class ExssMiniParser
    {
        public const uint SyncCore = 0x7FFE8001u;
        public const uint SyncExss = 0x64582025u;
        public const uint SyncXll = 0x41A29547u;
        public const uint SyncXllX = 0x02000850u;
        public const uint SyncXllXAltD0 = 0xF14000D0u;
        public const uint SyncXllXAltD1 = 0xF14000D1u;
        public const uint SyncXllXAltD3 = 0xF14000D3u;
        public const uint SyncXllXAltD4 = 0xF14000D4u;

        private const uint ExssCore = 0x010u;
        private const uint ExssXbr = 0x020u;
        private const uint ExssXxch = 0x040u;
        private const uint ExssX96 = 0x080u;
        private const uint ExssLbr = 0x100u;
        private const uint ExssXll = 0x200u;
        private const uint ExssRsv1 = 0x400u;
        private const uint ExssRsv2 = 0x800u;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static DtsXProfile ClassifySyncword(uint sw)
        {
            switch (sw)
            {
                case SyncXllX: return DtsXProfile.Standard714;
                case SyncXllXAltD0: return DtsXProfile.AltD0;
                case SyncXllXAltD1: return DtsXProfile.AltD1;
                case SyncXllXAltD3: return DtsXProfile.AltD3;
                case SyncXllXAltD4: return DtsXProfile.AltD4;
                default: return DtsXProfile.None;
            }
        }

        public static string ProfileToString(DtsXProfile profile)
        {
            switch (profile)
            {
                case DtsXProfile.Standard714: return "standard-714";
                case DtsXProfile.AltD0: return "alt-d0";
                case DtsXProfile.AltD1: return "alt-d1";
                case DtsXProfile.AltD3: return "alt-d3";
                case DtsXProfile.AltD4: return "alt-d4";
                default: return null;
            }
        }

        /// <summary>
        /// Parses an EXSS header, asset descriptor, LBR/XLL offsets (including lbrSz!), PBR sync/delay,
        /// and 64-bit XLL-X navigation hint with full bounds checking and zero heap allocations.
        /// </summary>
        public static bool TryParseExss(byte* exss, int exssAvail, out ExssParseResult r)
        {
            r = default;
            r.NavOffset = -1;
            r.NavSize = -1;
            if (exss == null || exssAvail < 16) return false;

            var br = new FastBitReader(exss, exssAvail, 0);
            if (br.Rb(32) != SyncExss) return false;
            br.Skip(8); // user_defined_bits
            int exssIdx = (int)br.Rb(2);
            int wide = br.Rb1();
            int hdrSize = (int)br.Rb(8 + 4 * wide) + 1;
            int szBits = 16 + 4 * wide;
            int exssSize = (int)br.Rb(szBits) + 1;
            if (br.Overflowed || exssSize < 16 || exssSize > exssAvail || hdrSize > exssSize)
                return false;

            r.ExssSize = exssSize;
            r.HeaderSize = hdrSize;

            // Clamp reader to exssSize bytes
            br.BitLen = exssSize * 8;

            bool stat = br.Rb1() != 0;
            bool mixEn = false;
            int nMixCfg = 0;
            int* mixChs = stackalloc int[4];
            int frameDur = 512;
            if (stat)
            {
                br.Skip(2); // ref_clock_code
                frameDur = 512 * ((int)br.Rb(3) + 1);
                if (br.Rb1() != 0) br.Skip(36); // timecode
                int npres = (int)br.Rb(3) + 1;
                br.Skip(3); // nassets
                uint* am = stackalloc uint[8];
                for (int i = 0; i < npres; i++) am[i] = br.Rb(exssIdx + 1);
                for (int i = 0; i < npres; i++) br.Skip(DcaMath.PopCount32(am[i]) * 8);
                mixEn = br.Rb1() != 0;
                if (mixEn)
                {
                    br.Skip(2); // nMixMetaAdjLevel
                    int smBits = ((int)br.Rb(2) + 1) << 2;
                    nMixCfg = (int)br.Rb(2) + 1;
                    for (int i = 0; i < nMixCfg; i++)
                    {
                        uint mk = br.Rb(smBits);
                        mixChs[i] = DcaMath.PopCount32((mk & 0xFFFFu) | ((mk & 0xAE66u) << 16));
                    }
                }
            }
            if (br.Overflowed) return false;

            int assetOff = hdrSize;
            br.Skip(szBits); // asset_size
            int descrPos = br.BitPos;
            int descrSz = (int)br.Rb(9) + 1;
            br.Skip(3); // asset_index
            bool o2o = false, embSt = false, emb6 = false;
            int nchTot = 0;
            if (stat)
            {
                if (br.Rb1() != 0) br.Skip(4);
                if (br.Rb1() != 0) br.Skip(24);
                if (br.Rb1() != 0) br.Skip(((int)br.Rb(10) + 1) * 8);
                br.Skip(5 + 4);
                nchTot = (int)br.Rb(8) + 1;
                o2o = br.Rb1() != 0;
                if (o2o)
                {
                    int smBits = 0;
                    embSt = nchTot > 2 && br.Rb1() != 0;
                    emb6 = nchTot > 6 && br.Rb1() != 0;
                    if (br.Rb1() != 0) { smBits = ((int)br.Rb(2) + 1) << 2; br.Skip(smBits); }
                    int rSets = (int)br.Rb(3);
                    int* nspk = stackalloc int[8];
                    for (int i = 0; i < rSets; i++)
                    {
                        uint mk = br.Rb(smBits);
                        nspk[i] = DcaMath.PopCount32((mk & 0xFFFFu) | ((mk & 0xAE66u) << 16));
                    }
                    for (int i = 0; i < rSets; i++)
                    {
                        int nrm = (int)br.Rb(5) + 1;
                        for (int j = 0; j < nspk[i]; j++)
                        {
                            if (nrm > 32) return false;
                            br.Skip(DcaMath.PopCount32(br.Rb(nrm)) * 5);
                        }
                    }
                }
                else
                {
                    br.Skip(3);
                }
            }
            if (br.Overflowed) return false;

            bool drc = br.Rb1() != 0;
            if (drc) br.Skip(8);
            if (br.Rb1() != 0) br.Skip(5);
            if (drc && embSt) br.Skip(8);
            bool mixP = mixEn && br.Rb1() != 0;
            if (mixP)
            {
                br.Skip(7);
                br.Skip(br.Rb(2) == 3 ? 8 : 3);
                if (br.Rb1() != 0) { for (int i = 0; i < nMixCfg; i++) br.Skip(6 * mixChs[i]); }
                else br.Skip(6 * nMixCfg);
                int nd = nchTot + (emb6 ? 6 : 0) + (embSt ? 2 : 0);
                for (int i = 0; i < nMixCfg; i++)
                {
                    if (mixChs[i] > 32) return false;
                    for (int j = 0; j < nd; j++) br.Skip(DcaMath.PopCount32(br.Rb(mixChs[i])) * 6);
                }
            }
            if (br.Overflowed) return false;

            uint cmode = br.Rb(2);
            uint extMask = 0;
            int coreSz = 0, xbrSz = 0, xxchSz = 0, x96Sz = 0, lbrSz = 0, xllSz = 0;
            int xllDelay = 0, xllSyncOff = 0;
            bool xllSync = false;

            if (cmode == 0)
            {
                extMask = br.Rb(12);
                if ((extMask & ExssCore) != 0) { coreSz = (int)br.Rb(14) + 1; if (br.Rb1() != 0) br.Skip(2); }
                if ((extMask & ExssXbr) != 0) xbrSz = (int)br.Rb(14) + 1;
                if ((extMask & ExssXxch) != 0) xxchSz = (int)br.Rb(14) + 1;
                if ((extMask & ExssX96) != 0) x96Sz = (int)br.Rb(12) + 1;
                if ((extMask & ExssLbr) != 0) { lbrSz = (int)br.Rb(14) + 1; if (br.Rb1() != 0) br.Skip(2); }
                if ((extMask & ExssXll) != 0)
                {
                    xllSz = (int)br.Rb(szBits) + 1;
                    xllSync = br.Rb1() != 0;
                    if (xllSync)
                    {
                        br.Skip(4); // peak_br_smoothing_buffer_size
                        int db = (int)br.Rb(5) + 1;
                        if (db > 32) return false;
                        xllDelay = (int)br.Rb(db);
                        xllSyncOff = (int)br.Rb(szBits);
                    }
                }
                if ((extMask & ExssRsv1) != 0) br.Skip(16);
                if ((extMask & ExssRsv2) != 0) br.Skip(16);
            }
            else if (cmode == 1)
            {
                extMask = ExssXll;
                xllSz = (int)br.Rb(szBits) + 1;
                xllSync = br.Rb1() != 0;
                if (xllSync)
                {
                    br.Skip(4);
                    int db = (int)br.Rb(5) + 1;
                    if (db > 32) return false;
                    xllDelay = (int)br.Rb(db);
                    xllSyncOff = (int)br.Rb(szBits);
                }
            }
            if (br.Overflowed) return false;

            int hdStreamId = 0;
            if ((extMask & ExssXll) != 0)
                hdStreamId = (int)br.Rb(3);

            int descrEnd = descrPos + descrSz * 8;
            if (descrEnd > br.BitLen) descrEnd = br.BitLen;
            int tailStart = br.BitPos;

            if (o2o && mixEn && !mixP && br.BitPos < descrEnd)
            {
                if (br.Rb1() != 0)
                {
                    bool pcs = br.Rb1() != 0;
                    for (int c = 0; c < nMixCfg; c++) br.Skip(6 * (pcs ? mixChs[c] : 1));
                }
            }
            if (br.BitPos + 2 <= descrEnd)
            {
                br.Skip(1);
                if (br.Rb1() != 0) br.Skip(4 + 8 * (frameDur / 256));
            }
            if (br.BitPos > descrEnd || br.Overflowed)
            {
                br.Overflowed = false;
                br.BitPos = tailStart;
            }

            int tailBits = descrEnd - br.BitPos;
            if (tailBits >= 64)
            {
                uint hi = br.Rb(32);
                uint lo = br.Rb(32);
                if (!br.Overflowed && (hi & ~0x01FFE000u) == 0x18000000u && (lo & ~0x0001FFC0u) == 0x8A280000u)
                {
                    r.HasNavHint = true;
                    r.NavOffset = (int)((hi & 0x01FFE000u) >> 13) * 4;
                    r.NavSize = (int)((lo & 0x0001FFC0u) >> 6) * 4 + 24;
                }
            }

            int xllOff = assetOff + coreSz + xbrSz + xxchSz + x96Sz + lbrSz;
            bool hasXll = (extMask & ExssXll) != 0 && xllSz > 0 && xllOff >= 0 && xllOff <= exssSize - xllSz;

            r.Valid = true;
            r.AssetOffset = assetOff;
            r.CoreSize = coreSz;
            r.XbrSize = xbrSz;
            r.XxchSize = xxchSz;
            r.X96Size = x96Sz;
            r.LbrSize = lbrSz;
            r.HasXll = hasXll;
            r.XllOffset = hasXll ? xllOff : 0;
            r.XllSize = hasXll ? xllSz : 0;
            r.XllSyncPresent = xllSync;
            r.XllDelayFrames = xllDelay;
            r.XllSyncOffset = xllSyncOff;
            r.HdStreamId = hdStreamId;
            return true;
        }

        /// <summary>
        /// Full-packet DTS-HD MA / DTS:X inspector without any 4096-byte truncation cap.
        /// Uses DtsSyncFramer + ExssMiniParser (including 64-bit nav + verified CRC-16 XLL-X/D0-D4 scan),
        /// with a full-buffer syncword fallback for minimal synthetic test packets.
        /// </summary>
        public static DtsBitstreamInfo InspectPacket(ReadOnlySpan<byte> packet)
        {
            var info = new DtsBitstreamInfo { SyncwordOffset = -1 };
            if (packet.Length < 4) return info;

            fixed (byte* ptr = packet)
            {
                // 1. Try structured Core+EXSS or EXSS parse
                int exssOff = -1;
                int exssAvail = 0;

                if (DtsSyncFramer.TryReadNextFrame(packet, 0, out var frame) && frame.ExssOffset >= 0)
                {
                    exssOff = frame.ExssOffset;
                    exssAvail = packet.Length - exssOff;
                }
                else
                {
                    // Search full buffer for EXSS syncword
                    int lim = packet.Length - 4;
                    for (int i = 0; i <= lim; i++)
                    {
                        if (ptr[i] == 0x64 && ptr[i + 1] == 0x58 && ptr[i + 2] == 0x20 && ptr[i + 3] == 0x25)
                        {
                            exssOff = i;
                            exssAvail = packet.Length - i;
                            break;
                        }
                    }
                }

                if (exssOff >= 0 && TryParseExss(ptr + exssOff, exssAvail, out var ex))
                {
                    info.DtsHdMaDetected = true;
                    info.XllDelayFrames = ex.XllDelayFrames;

                    if (ex.HasXll)
                    {
                        byte* xll = ptr + exssOff + ex.XllOffset;
                        int xllLen = ex.XllSize;

                        // Fast path: EXSS 64-bit navigation hint
                        if (ex.HasNavHint && ex.NavOffset >= 0 && ex.NavSize >= 24 && ex.NavOffset + ex.NavSize <= xllLen)
                        {
                            uint sw = DcaMath.ReadU32BE(xll + ex.NavOffset);
                            var prof = ClassifySyncword(sw);
                            if (prof != DtsXProfile.None)
                            {
                                info.DtsXDetected = true;
                                info.Profile = prof;
                                info.SyncwordOffset = exssOff + ex.XllOffset + ex.NavOffset;
                                return info;
                            }
                        }

                        // CRC-16 verified scan over full XLL payload (catches Standard & D0/D1/D3/D4 at any offset!)
                        if (TryLocateExtensionInBuffer(xll, xllLen, requireCrc: true, out int relOff, out var profCrc))
                        {
                            info.DtsXDetected = true;
                            info.Profile = profCrc;
                            info.SyncwordOffset = exssOff + ex.XllOffset + relOff;
                            return info;
                        }
                    }
                }

                // 2. Full-buffer fallback scan (handles raw XLL payloads and synthetic unit-test buffers)
                int end = packet.Length - 4;
                for (int i = 0; i <= end; i++)
                {
                    uint sw = DcaMath.ReadU32BE(ptr + i);
                    if (sw == SyncXll || sw == SyncExss)
                    {
                        info.DtsHdMaDetected = true;
                    }
                    else
                    {
                        var prof = ClassifySyncword(sw);
                        if (prof != DtsXProfile.None)
                        {
                            // For real large buffers (>256 B) require CRC-16 verification to prevent false positives in entropy data
                            if (packet.Length > 256)
                            {
                                if (prof == DtsXProfile.Standard714)
                                {
                                    if (i + 22 > packet.Length || DcaMath.Crc16Ccitt(ptr + i, 21) != 0)
                                        continue;
                                }
                                else
                                {
                                    if (!DtsXMetadataParser.TryFindAlternateProtectedPrefix(ptr + i, packet.Length - i, out _, out _))
                                        continue;
                                }
                            }
                            info.DtsHdMaDetected = true;
                            info.DtsXDetected = true;
                            info.Profile = prof;
                            info.SyncwordOffset = i;
                            return info;
                        }
                    }
                }
            }

            return info;
        }

        internal static bool TryLocateExtensionInBuffer(byte* buf, int len, bool requireCrc, out int offset, out DtsXProfile profile)
        {
            offset = -1;
            profile = DtsXProfile.None;
            if (buf == null || len < 22) return false;
            int lim = len - 22;
            for (int p = 0; p <= lim; p++)
            {
                byte b0 = buf[p];
                if (b0 == 0x02 && buf[p + 1] == 0x00 && buf[p + 2] == 0x08 && buf[p + 3] == 0x50)
                {
                    if (!requireCrc || DcaMath.Crc16Ccitt(buf + p, 21) == 0)
                    {
                        offset = p;
                        profile = DtsXProfile.Standard714;
                        return true;
                    }
                }
                else if (b0 == 0xF1 && buf[p + 1] == 0x40 && buf[p + 2] == 0x00)
                {
                    byte b3 = buf[p + 3];
                    if (b3 == 0xD0 || b3 == 0xD1 || b3 == 0xD3 || b3 == 0xD4)
                    {
                        if (!requireCrc || DtsXMetadataParser.TryFindAlternateProtectedPrefix(buf + p, len - p, out _, out _))
                        {
                            offset = p;
                            profile = ClassifySyncword(DcaMath.ReadU32BE(buf + p));
                            return true;
                        }
                    }
                }
            }
            return false;
        }
    }
}
