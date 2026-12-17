// SPDX-License-Identifier: LGPL-2.1-or-later
// Lightweight DTS Core (0x7FFE8001) + EXSS (0x64582025) sync-framer for raw ES/M2TS streams.

using System;
using System.Runtime.CompilerServices;

namespace VetroDcaXll
{
    public struct DtsFrameSpan
    {
        public int StartOffset;
        public int TotalLength;
        public int CoreLength;
        public int ExssOffset;
        public int ExssLength;
    }

    /// <summary>
    /// Compact zero-allocation DTS sync-framer for 0x7FFE8001 (Core) and 0x64582025 (EXSS) frames.
    /// </summary>
    public static unsafe class DtsSyncFramer
    {
        public const uint SyncCore = 0x7FFE8001u;
        public const uint SyncExss = 0x64582025u;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int TryParseCoreFrameSize(ReadOnlySpan<byte> data, int offset)
        {
            if (offset < 0 || offset + 10 > data.Length) return -1;
            if (DcaMath.ReadU32BE(data, offset) != SyncCore) return -1;
            uint w = DcaMath.ReadU32BE(data, offset + 4);
            int fsize = (int)((w >> 4) & 0x3FFFu) + 1;
            return fsize >= 96 ? fsize : -1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int TryParseExssFrameSize(ReadOnlySpan<byte> data, int offset)
        {
            if (offset < 0 || offset + 12 > data.Length) return -1;
            if (DcaMath.ReadU32BE(data, offset) != SyncExss) return -1;
            fixed (byte* ptr = data)
            {
                var br = new FastBitReader(ptr + offset, data.Length - offset, 32);
                br.Skip(8 + 2); // nuUserDefinedBits + nExtSSIndex
                int wide = br.Rb1();
                br.Skip(8 + 4 * wide); // nuExtSSHeaderSize
                int sz = (int)br.Rb(16 + 4 * wide) + 1;
                return (!br.Overflowed && sz >= 16) ? sz : -1;
            }
        }

        /// <summary>
        /// Locates the next DTS Core+EXSS (or standalone EXSS) access unit starting at or after <paramref name="offset"/>.
        /// Returns false if no complete frame fits in <paramref name="data"/>.
        /// </summary>
        public static bool TryReadNextFrame(ReadOnlySpan<byte> data, int offset, out DtsFrameSpan frame)
        {
            frame = default;
            if (offset < 0 || offset + 12 > data.Length) return false;
            int lim = data.Length - 12;
            for (int p = offset; p <= lim; p++)
            {
                uint sw = DcaMath.ReadU32BE(data, p);
                if (sw == SyncCore)
                {
                    int csz = TryParseCoreFrameSize(data, p);
                    if (csz < 96 || p + csz > data.Length) continue;
                    int exOff = p + csz;
                    int exSz = 0;
                    if (exOff + 4 <= data.Length && DcaMath.ReadU32BE(data, exOff) == SyncExss)
                    {
                        if (exOff + 12 > data.Length)
                            return false; // Incomplete EXSS header: wait for more bytes instead of splitting Core from EXSS
                        int parsedEx = TryParseExssFrameSize(data, exOff);
                        if (parsedEx > 0)
                        {
                            if (exOff + parsedEx > data.Length)
                                return false; // Incomplete EXSS payload: wait for full Core+EXSS access unit
                            exSz = parsedEx;
                        }
                    }
                    frame = new DtsFrameSpan
                    {
                        StartOffset = p,
                        TotalLength = csz + exSz,
                        CoreLength = csz,
                        ExssOffset = exSz > 0 ? exOff : -1,
                        ExssLength = exSz
                    };
                    return true;
                }
                if (sw == SyncExss)
                {
                    int exSz = TryParseExssFrameSize(data, p);
                    if (exSz < 16 || p + exSz > data.Length) continue;
                    frame = new DtsFrameSpan
                    {
                        StartOffset = p,
                        TotalLength = exSz,
                        CoreLength = 0,
                        ExssOffset = p,
                        ExssLength = exSz
                    };
                    return true;
                }
            }
            return false;
        }
    }
}
