using System;
using System.Runtime.CompilerServices;

namespace VetroSpatialEngine.Core.TrueHd;

/// <summary>
/// Format-specific CRC-8 and CRC-16 calculators matching upstream truehd/src/utils/crc.rs.
/// Zero-allocation slice-by-8 CRC-8 and table CRC-16.
/// </summary>
public static class TrueHdCrc
{
    public const byte RestartBlockHeaderPoly = 0x1D;
    public const byte RestartBlockHeaderInit = 0x00;

    public const byte SubstreamPoly = 0x63;
    public const byte SubstreamInit = 0xA2;

    public const ushort MajorSyncInfoPoly = 0x002D;
    public const ushort MajorSyncInfoInit = 0x0000;

    public static readonly Crc8Table RestartBlockHeader = new(RestartBlockHeaderPoly, RestartBlockHeaderInit);
    public static readonly Crc8Table Substream = new(SubstreamPoly, SubstreamInit);
    public static readonly Crc16Table MajorSyncInfo = new(MajorSyncInfoPoly, MajorSyncInfoInit);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte Crc8Bits(byte poly, byte value, int len)
    {
        for (int i = 0; i < len; i++)
        {
            value = (byte)((value << 1) ^ (((value >> 7) & 1) * poly));
        }
        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort Crc16Bits(ushort poly, ushort value, int len)
    {
        value = (ushort)(value << 8);
        for (int i = 0; i < len; i++)
        {
            value = (ushort)((value << 1) ^ (((value >> 15) & 1) * poly));
        }
        return value;
    }

    /// <summary>
    /// Advances a full 16-bit CRC register by `len` zero bits without discarding its upper byte.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort Crc16AdvanceBits(ushort poly, ushort value, int len)
    {
        for (int i = 0; i < len; i++)
        {
            value = (ushort)((value << 1) ^ (((value >> 15) & 1) * poly));
        }
        return value;
    }
}

public sealed class Crc8Table
{
    public readonly byte Poly;
    public readonly byte Init;
    // Flat 8 x 256 table for slice-by-8 lookup without jagged indirection
    internal readonly byte[] Tables;

    public Crc8Table(byte poly, byte init)
    {
        Poly = poly;
        Init = init;
        Tables = new byte[8 * 256];

        for (int i = 0; i < 256; i++)
        {
            Tables[i] = TrueHdCrc.Crc8Bits(poly, (byte)i, 8);
        }

        for (int k = 1; k < 8; k++)
        {
            int prevOff = (k - 1) * 256;
            int curOff = k * 256;
            for (int i = 0; i < 256; i++)
            {
                Tables[curOff + i] = Tables[Tables[prevOff + i]];
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe byte Update(byte crc, byte* bytes, int length)
    {
        fixed (byte* t = Tables)
        {
            byte* t0 = t;
            byte* t1 = t + 256;
            byte* t2 = t + 512;
            byte* t3 = t + 768;
            byte* t4 = t + 1024;
            byte* t5 = t + 1280;
            byte* t6 = t + 1536;
            byte* t7 = t + 1792;

            int i = 0;
            while (i + 8 <= length)
            {
                byte stepped = (byte)(
                    t6[bytes[i]]
                    ^ t5[bytes[i + 1]]
                    ^ t4[bytes[i + 2]]
                    ^ t3[bytes[i + 3]]
                    ^ t2[bytes[i + 4]]
                    ^ t1[bytes[i + 5]]
                    ^ t0[bytes[i + 6]]
                    ^ bytes[i + 7]);
                crc = (byte)(stepped ^ t7[crc]);
                i += 8;
            }

            while (i < length)
            {
                crc = (byte)(t0[crc] ^ bytes[i]);
                i++;
            }
        }
        return crc;
    }

    public unsafe byte Update(byte crc, ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return crc;
        fixed (byte* ptr = bytes)
        {
            return Update(crc, ptr, bytes.Length);
        }
    }
}

public sealed class Crc16Table
{
    public readonly ushort Poly;
    public readonly ushort Init;
    internal readonly ushort[] Table;

    public Crc16Table(ushort poly, ushort init)
    {
        Poly = poly;
        Init = init;
        Table = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            Table[i] = TrueHdCrc.Crc16Bits(poly, (ushort)i, 8);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe ushort Update(ushort crc, byte* bytes, int length)
    {
        fixed (ushort* t = Table)
        {
            for (int i = 0; i < length; i++)
            {
                crc = (ushort)(t[(crc >> 8) & 0xFF] ^ (crc << 8) ^ bytes[i]);
            }
        }
        return crc;
    }

    public unsafe ushort Update(ushort crc, ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return crc;
        fixed (byte* ptr = bytes)
        {
            return Update(crc, ptr, bytes.Length);
        }
    }
}
