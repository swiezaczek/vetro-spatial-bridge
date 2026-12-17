// SPDX-License-Identifier: LGPL-2.1-or-later
// Bounds-checked zero-allocation big-endian bit reader + CRC-16/CCITT for VetroDcaXll.

using System.Runtime.CompilerServices;

namespace VetroDcaXll
{
    /// <summary>
    /// Fast, bounds-guarded big-endian bit reader over a pinned byte pointer.
    /// Never reads past [Data, Data + BitLen/8); sets Overflowed on any out-of-bounds access.
    /// </summary>
    public unsafe struct FastBitReader
    {
        public byte* Data;
        public int BitPos;
        public int BitLen;
        public bool Overflowed;

        private const uint MaxRiceUnary = 1u << 20;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public FastBitReader(byte* data, int byteLen, int startBit = 0)
        {
            Data = data;
            if (data == null || byteLen <= 0 || byteLen > (int.MaxValue >> 3))
            {
                BitLen = 0;
                BitPos = 0;
                Overflowed = data == null || byteLen < 0 || byteLen > (int.MaxValue >> 3) || startBit != 0;
                return;
            }
            BitLen = byteLen * 8;
            if (startBit < 0 || startBit > BitLen)
            {
                BitPos = BitLen;
                Overflowed = true;
            }
            else
            {
                BitPos = startBit;
                Overflowed = false;
            }
        }

        public int BitsRemaining
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Overflowed || BitPos >= BitLen ? 0 : BitLen - BitPos;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint Rb(int n)
        {
            if (n == 0) return 0u;
            int pos = BitPos;
            if ((uint)n > 32u || Overflowed || pos < 0 || pos > BitLen - n)
            {
                Overflowed = true;
                BitPos = BitLen;
                return 0u;
            }
            BitPos = pos + n;
            int byteIdx = pos >> 3;
            int bitOff = pos & 7;
            ulong acc = 0;
            int nBytes = (bitOff + n + 7) >> 3;
            for (int i = 0; i < nBytes; i++)
                acc = (acc << 8) | Data[byteIdx + i];
            int shift = (nBytes << 3) - bitOff - n;
            ulong mask = n == 32 ? 0xFFFFFFFFUL : ((1UL << n) - 1UL);
            return (uint)((acc >> shift) & mask);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Rb1()
        {
            int pos = BitPos;
            if (Overflowed || pos < 0 || pos >= BitLen)
            {
                Overflowed = true;
                BitPos = BitLen;
                return 0;
            }
            BitPos = pos + 1;
            return (Data[pos >> 3] >> (7 - (pos & 7))) & 1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Skip(int n)
        {
            if (n < 0 || Overflowed || BitPos > BitLen - n)
            {
                Overflowed = true;
                BitPos = BitLen;
                return;
            }
            BitPos += n;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Seek(int bitPos)
        {
            if (bitPos < 0 || bitPos > BitLen)
            {
                Overflowed = true;
                BitPos = BitLen;
                return false;
            }
            BitPos = bitPos;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Align8Zero()
        {
            int rem = (8 - (BitPos & 7)) & 7;
            if (rem == 0) return !Overflowed;
            uint pad = Rb(rem);
            return !Overflowed && pad == 0u;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Expect(int n, uint expected)
        {
            uint v = Rb(n);
            return !Overflowed && v == expected;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int GetLinear(int n)
        {
            if (n == 0) return 0;
            uint v = Rb(n);
            return (int)((v >> 1) ^ (0u - (v & 1u)));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int GetRice(int k)
        {
            if (Overflowed || (uint)k > 31u)
            {
                Overflowed = true;
                return 0;
            }
            int pos = BitPos;
            int bitLen = BitLen;
            uint q = 0;
            bool foundOne = false;
            while (pos < bitLen)
            {
                int bo = pos & 7;
                uint b = (uint)((Data[pos >> 3] << bo) & 0xFF);
                if (b == 0)
                {
                    int step = 8 - bo;
                    if (pos + step > bitLen)
                    {
                        pos = bitLen;
                        break;
                    }
                    q += (uint)step;
                    pos += step;
                    if (q > MaxRiceUnary)
                    {
                        Overflowed = true;
                        BitPos = bitLen;
                        return 0;
                    }
                }
                else
                {
                    uint lz = 0;
                    while ((b & 0x80u) == 0) { b <<= 1; lz++; }
                    if (pos + (int)lz >= bitLen)
                    {
                        pos = bitLen;
                        break;
                    }
                    q += lz;
                    pos += (int)lz + 1;
                    foundOne = true;
                    break;
                }
            }
            if (!foundOne)
            {
                Overflowed = true;
                BitPos = bitLen;
                return 0;
            }
            BitPos = pos;
            uint rem = k > 0 ? Rb(k) : 0u;
            if (Overflowed) return 0;
            uint v = (q << k) | rem;
            return (int)((v >> 1) ^ (0u - (v & 1u)));
        }
    }

    internal static unsafe class DcaMath
    {
        private static readonly ushort[] Crc16Table = BuildCrc16Table();

        private static ushort[] BuildCrc16Table()
        {
            var t = new ushort[256];
            for (int b = 0; b < 256; b++)
            {
                int c = b << 8;
                for (int i = 0; i < 8; i++)
                    c = ((c & 0x8000) != 0) ? (((c << 1) ^ 0x1021) & 0xFFFF) : ((c << 1) & 0xFFFF);
                t[b] = (ushort)c;
            }
            return t;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort Crc16Ccitt(byte* ptr, int len)
        {
            uint crc = 0xFFFFu;
            for (int i = 0; i < len; i++)
                crc = ((crc << 8) & 0xFFFFu) ^ Crc16Table[((crc >> 8) ^ ptr[i]) & 0xFF];
            return (ushort)crc;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort Crc16Ccitt(System.ReadOnlySpan<byte> data)
        {
            uint crc = 0xFFFFu;
            for (int i = 0; i < data.Length; i++)
                crc = ((crc << 8) & 0xFFFFu) ^ Crc16Table[((crc >> 8) ^ data[i]) & 0xFF];
            return (ushort)crc;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int PopCount32(uint v)
        {
            v = v - ((v >> 1) & 0x55555555u);
            v = (v & 0x33333333u) + ((v >> 2) & 0x33333333u);
            return (int)((((v + (v >> 4)) & 0x0F0F0F0Fu) * 0x01010101u) >> 24);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int CeilLog2(int n)
        {
            int v = n - 1, r = 0;
            while (v > 0) { v >>= 1; r++; }
            return r;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Mul16(int a, int b) => (int)((((long)a * b) + 32768L) >> 16);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Norm16(long a) => (int)((a + 32768L) >> 16);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Clip23(int a) => a < -8388608 ? -8388608 : (a > 8388607 ? 8388607 : a);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Rmul15(int a, int b) => (int)((((long)a * b) + 16384L) >> 15);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint ReadU32BE(byte* p) =>
            ((uint)p[0] << 24) | ((uint)p[1] << 16) | ((uint)p[2] << 8) | p[3];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint ReadU32BE(System.ReadOnlySpan<byte> p, int off) =>
            ((uint)p[off] << 24) | ((uint)p[off + 1] << 16) | ((uint)p[off + 2] << 8) | p[off + 3];
    }
}
