using System;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace VetroSpatialEngine.Core.TrueHd;

/// <summary>
/// Packed Huffman table entry (symbol in [-7..10], length in [1..9]).
/// </summary>
public readonly struct HuffmanEntry
{
    public readonly sbyte Symbol;
    public readonly byte Length;

    public HuffmanEntry(sbyte symbol, byte length)
    {
        Symbol = symbol;
        Length = length;
    }
}

public static class TrueHdHuffman
{
    public const int DeepestCode = -7;

    public static readonly HuffmanEntry[] Table1 = BuildTable(4, 2);
    public static readonly HuffmanEntry[] Table2 = BuildTable(2, 1);
    public static readonly HuffmanEntry[] Table3 = BuildTable(1, 0);

    private static HuffmanEntry[] BuildTable(sbyte positiveBase, int smallBits)
    {
        var table = new HuffmanEntry[512];
        for (int code = 0; code < 512; code++)
        {
            uint bits = (uint)code;
            if ((bits & 0x100u) != 0)
            {
                uint symbol = (bits >> (8 - smallBits)) & ((1u << smallBits) - 1u);
                table[code] = new HuffmanEntry((sbyte)symbol, (byte)(1 + smallBits));
            }
            else
            {
                uint rest = bits & 0x7Fu;
                int zeros = rest == 0 ? 7 : BitOperations.LeadingZeroCount(rest) - 25;
                if (zeros > 6) zeros = 6;
                byte length = zeros == 6 ? (byte)9 : (byte)(3 + zeros);
                sbyte symbol = (bits & 0x80u) != 0
                    ? (sbyte)(positiveBase + zeros)
                    : (sbyte)(-1 - zeros);
                table[code] = new HuffmanEntry(symbol, length);
            }
        }
        return table;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static HuffmanEntry[]? TableOf(int huffType) => huffType switch
    {
        1 => Table1,
        2 => Table2,
        3 => Table3,
        _ => null,
    };
}

/// <summary>
/// High-speed 64-bit sliding bit window matching truehd/src/utils/bitstream_io.rs::BitWindow.
/// Carries the refill word across short Huffman/LSB reads with zero bounds checks.
/// </summary>
public unsafe ref struct BitWindow
{
    private readonly byte* _ptr;
    private readonly int _byteLen;
    public ulong Bits;
    public uint Count;
    public int BytePos;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public BitWindow(byte* ptr, int byteLen, ulong bitPos)
    {
        _ptr = ptr;
        _byteLen = byteLen;
        Bits = 0;
        Count = 0;
        BytePos = (int)(bitPos >> 3);

        if (TryLoad(out ulong loaded))
        {
            Consume(loaded, (uint)(bitPos & 7));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryLoad(out ulong loaded)
    {
        if (BytePos + 8 <= _byteLen)
        {
            ulong raw = Unsafe.ReadUnaligned<ulong>(_ptr + BytePos);
            loaded = BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(raw) : raw;
            return true;
        }
        loaded = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Consume(ulong loaded, uint n)
    {
        ulong refilled = Bits | (loaded >> (int)Count);
        BytePos += (int)((63 - Count) >> 3);
        Bits = refilled << (int)n;
        Count = (Count | 56u) - n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryTake(uint n, out ulong value)
    {
        if (n == 0)
        {
            value = 0;
            return true;
        }
        if (!TryLoad(out ulong loaded))
        {
            value = 0;
            return false;
        }
        value = Bits >> (int)(64 - n);
        Consume(loaded, n);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetPosition(out ulong pos)
    {
        if (Count != 0)
        {
            pos = ((ulong)BytePos << 3) - Count;
            return true;
        }
        pos = 0;
        return false;
    }
}

/// <summary>
/// Zero-allocation unsafe big-endian bit slice reader matching truehd's SliceBitReader and oamd's SliceReader.
/// </summary>
public unsafe ref struct BitSliceReader
{
    private readonly byte* _ptr;
    private readonly int _byteLen;
    private ulong _pos;
    private ulong _len;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public BitSliceReader(byte* ptr, int byteLen)
    {
        _ptr = ptr;
        _byteLen = byteLen;
        _pos = 0;
        _len = (ulong)byteLen << 3;
    }

    public ulong Position => _pos;
    public ulong Length => _len;
    public ulong Available => _len >= _pos ? _len - _pos : 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong ReplaceLimit(ulong newEnd)
    {
        ulong old = _len;
        _len = newEnd;
        return old;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong PeekAt(ulong pos)
    {
        int byteIdx = (int)(pos >> 3);
        ulong word;
        if (byteIdx + 8 <= _byteLen)
        {
            ulong raw = Unsafe.ReadUnaligned<ulong>(_ptr + byteIdx);
            word = BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(raw) : raw;
        }
        else
        {
            word = 0;
            int rem = _byteLen - byteIdx;
            if (rem > 0)
            {
                if (rem > 8) rem = 8;
                for (int i = 0; i < rem; i++)
                {
                    word |= (ulong)_ptr[byteIdx + i] << (56 - (i << 3));
                }
            }
        }
        return word << (int)(pos & 7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public BitWindow CreateWindow() => new BitWindow(_ptr, (int)(_len >> 3), _pos);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Resume(in BitWindow window)
    {
        if (window.TryGetPosition(out ulong pos))
        {
            _pos = pos;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong ReadBits(int n)
    {
        if ((uint)n > 64u || _pos + (ulong)n > _len)
            ThrowEof("ReadBits", n);

        ulong bits;
        if (n == 0)
        {
            bits = 0;
        }
        else if (n <= 57)
        {
            bits = PeekAt(_pos) >> (64 - n);
        }
        else
        {
            ulong high = PeekAt(_pos) >> 32;
            ulong low = PeekAt(_pos + 32) >> (96 - n);
            bits = (high << (n - 32)) | low;
        }
        _pos += (ulong)n;
        return bits;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool GetBit() => ReadBits(1) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte GetByte(int n) => (byte)ReadBits(n);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort GetUInt16(int n) => (ushort)ReadBits(n);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint GetUInt32(int n) => (uint)ReadBits(n);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong GetUInt64(int n) => ReadBits(n);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetInt32(int n)
    {
        if (n <= 0 || n > 32) ThrowInvalid("GetInt32", n);
        ulong bits = ReadBits(n);
        int shift = 64 - n;
        return (int)(((long)(bits << shift)) >> shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public sbyte GetSByte(int n) => (sbyte)GetInt32(n);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public short GetInt16(int n) => (short)GetInt32(n);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetHuffman(int huffType)
    {
        HuffmanEntry[]? table = TrueHdHuffman.TableOf(huffType);
        if (table == null)
            throw new InvalidDataException($"Unsupported huff_type {huffType}");

        HuffmanEntry entry = table[(int)(PeekAt(_pos) >> 55)];
        if (_pos + entry.Length > _len)
            ThrowEof("GetHuffman", entry.Length);

        _pos += entry.Length;
        return entry.Symbol;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint GetVariableBitsMax(int n, int maxNumGroups)
    {
        uint value = 0;
        int numGroup = 0;
        bool readMore = true;
        while (readMore && numGroup < maxNumGroups)
        {
            value += GetUInt32(n);
            readMore = GetBit();
            if (readMore)
            {
                value = (value + 1u) << n;
                numGroup++;
            }
        }
        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Skip(int n)
    {
        if (n < 0 || _pos + (ulong)n > _len)
            ThrowEof("Skip", n);
        _pos += (ulong)n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Skip(ulong n)
    {
        if (_pos + n > _len)
            ThrowEof("Skip", (int)n);
        _pos += n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Seek(long offset)
    {
        long target = (long)_pos + offset;
        if (target < 0 || (ulong)target > _len)
            ThrowEof("Seek", (int)offset);
        _pos = (ulong)target;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Align16Bit()
    {
        _pos = (_pos + 7UL) & ~7UL;
        if ((_pos & 15UL) != 0)
            Skip(8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte ParityCheckLastNBits(ulong len)
    {
        if (len > _pos)
            ThrowEof("ParityCheckLastNBits", (int)len);

        ulong start = _pos - len;
        int bytesLen = (int)(len >> 3);
        byte parity = 0;

        if ((start & 7UL) == 0)
        {
            byte* p = _ptr + (int)(start >> 3);
            for (int i = 0; i < bytesLen; i++)
                parity ^= p[i];
        }
        else
        {
            for (int i = 0; i < bytesLen; i++)
                parity ^= (byte)(PeekAt(start + ((ulong)i << 3)) >> 56);
        }
        return parity;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte ParityCheckNibbleLastNBits(ulong len)
    {
        byte p = ParityCheckLastNBits(len);
        p ^= (byte)(p >> 4);
        return (byte)(p & 0x0F);
    }

    public byte Crc8Check(Crc8Table crc, ulong start, ulong len)
    {
        if (start + len > _len)
            ThrowEof("Crc8Check", (int)len);

        byte checksum = crc.Init;
        if (len == 0) return checksum;

        ulong prefixLen = (8UL - (start & 7UL)) & 7UL;
        if (prefixLen > len) prefixLen = len;
        ulong rem = len - prefixLen;
        ulong suffixLen = rem & 7UL;
        ulong middleLen = rem - suffixLen;

        if (prefixLen != 0)
        {
            byte prefix = (byte)(PeekAt(start) >> (int)(64 - prefixLen));
            checksum = (byte)(TrueHdCrc.Crc8Bits(crc.Poly, checksum, (int)prefixLen) ^ prefix);
        }

        ulong middleStart = start + prefixLen;
        int middleBytes = (int)(middleLen >> 3);
        if (middleBytes > 0)
        {
            checksum = crc.Update(checksum, _ptr + (int)(middleStart >> 3), middleBytes);
        }

        if (suffixLen != 0)
        {
            byte suffix = (byte)(PeekAt(middleStart + middleLen) >> (int)(64 - suffixLen));
            checksum = (byte)(TrueHdCrc.Crc8Bits(crc.Poly, checksum, (int)suffixLen) ^ suffix);
        }

        return checksum;
    }

    public ushort Crc16Check(Crc16Table crc, ulong start, ulong len)
    {
        if (start + len > _len)
            ThrowEof("Crc16Check", (int)len);

        ushort checksum = crc.Init;
        if (len == 0) return checksum;

        ulong prefixLen = (8UL - (start & 7UL)) & 7UL;
        if (prefixLen > len) prefixLen = len;
        ulong rem = len - prefixLen;
        ulong suffixLen = rem & 7UL;
        ulong middleLen = rem - suffixLen;

        if (prefixLen != 0)
        {
            ushort prefix = (ushort)(PeekAt(start) >> (int)(64 - prefixLen));
            checksum = (ushort)(TrueHdCrc.Crc16AdvanceBits(crc.Poly, checksum, (int)prefixLen) ^ prefix);
        }

        ulong middleStart = start + prefixLen;
        int middleBytes = (int)(middleLen >> 3);
        if (middleBytes > 0)
        {
            checksum = crc.Update(checksum, _ptr + (int)(middleStart >> 3), middleBytes);
        }

        if (suffixLen != 0)
        {
            ushort suffix = (ushort)(PeekAt(middleStart + middleLen) >> (int)(64 - suffixLen));
            checksum = (ushort)(TrueHdCrc.Crc16AdvanceBits(crc.Poly, checksum, (int)suffixLen) ^ suffix);
        }

        return checksum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowEof(string op, int n) =>
        throw new EndOfStreamException($"{op}({n}): out of bounds bits at pos={_pos}, len={_len}");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowInvalid(string op, int n) =>
        throw new InvalidDataException($"{op}({n}): invalid bit width");
}
