using System;
using System.Runtime.CompilerServices;

namespace VetroSpatialEngine.Core.TrueHd;

public enum ExtractStatus : byte
{
    FrameReady = 0,
    NeedMoreData = 1,
    ParityError = 2,
    InvalidAccessUnitLength = 3,
    InvalidSubstreamCount = 4,
}

/// <summary>
/// Zero-allocation streaming Access Unit extractor matching truehd/src/process/extract.rs.
/// Emits complete Access Units into a pre-allocated scratch span (zero GC per frame).
/// </summary>
public sealed class TrueHdExtractor
{
    private byte[] _buffer;
    private int _cursor;
    private int _length;
    private readonly byte[] _frameScratch = new byte[8192]; // Max AU = 4095 * 2 = 8190 bytes

    private SmpteTimestamp _timestamp;
    private bool _inited;
    private bool _locked;
    private int _substreams;
    private ulong _consumed;
    private ulong _framesProcessed;
    private int _errorCount;

    public TrueHdExtractor(int initialCapacity = 131072)
    {
        _buffer = new byte[Math.Max(16384, initialCapacity)];
    }

    public ulong StreamPosition => _consumed;
    public ulong FramesProcessed => _framesProcessed;
    public int ErrorCount => _errorCount;
    public int BufferedLength => _length - _cursor;
    public bool IsLocked => _locked;

    public void ForceResync()
    {
        _locked = false;
    }

    public void Reset()
    {
        _cursor = 0;
        _length = 0;
        _timestamp = default;
        _inited = false;
        _locked = false;
        _substreams = 0;
        _consumed = 0;
        _framesProcessed = 0;
        _errorCount = 0;
    }

    public void PushBytes(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;

        int buffered = _length - _cursor;
        if (_length + data.Length > _buffer.Length)
        {
            if (buffered + data.Length <= _buffer.Length)
            {
                if (buffered > 0)
                    Buffer.BlockCopy(_buffer, _cursor, _buffer, 0, buffered);
                _cursor = 0;
                _length = buffered;
            }
            else
            {
                int newCap = _buffer.Length;
                while (newCap < buffered + data.Length)
                    newCap *= 2;
                var next = new byte[newCap];
                if (buffered > 0)
                    Buffer.BlockCopy(_buffer, _cursor, next, 0, buffered);
                _buffer = next;
                _cursor = 0;
                _length = buffered;
            }
        }

        data.CopyTo(_buffer.AsSpan(_length, data.Length));
        _length += data.Length;
    }

    public unsafe ExtractStatus TryExtractNext(
        out ReadOnlySpan<byte> frameData,
        out ulong frameIndex,
        out ulong frameOffset,
        out SmpteTimestamp timestamp)
    {
        frameData = ReadOnlySpan<byte>.Empty;
        frameIndex = 0;
        frameOffset = 0;
        timestamp = default;

        while (true)
        {
            if (!_locked)
            {
                var rs = Resync();
                if (rs != ExtractStatus.FrameReady)
                    return rs;
            }

            int avail = _length - _cursor;
            if (avail < 6)
                return ExtractStatus.NeedMoreData;

            fixed (byte* basePtr = _buffer)
            {
                byte* buf = basePtr + _cursor;
                int offset = 0;
                int pre = 4;
                int skip = 0;

                if (buf[4] == 0xF8 && buf[5] == 0x72)
                {
                    if (avail < 21)
                        return ExtractStatus.NeedMoreData;

                    int ss = buf[20] >> 4;
                    if (_substreams != ss)
                    {
                        _locked = false;
                        continue;
                    }

                    int msLen = GetMajorSyncInfoLen(buf, avail);
                    if (msLen < 0)
                        return ExtractStatus.NeedMoreData;
                    skip = msLen + 2;
                }

                int post = 0;
                int substreams = _substreams;
                byte parity = 0;
                bool enough = true;

                while (true)
                {
                    if (pre > 0)
                    {
                        pre--;
                        if (offset >= avail) { enough = false; break; }
                        parity ^= buf[offset++];
                        continue;
                    }
                    if (skip > 0)
                    {
                        skip--;
                        offset++;
                        continue;
                    }
                    if (post > 0)
                    {
                        post--;
                        if (offset >= avail) { enough = false; break; }
                        parity ^= buf[offset++];
                        continue;
                    }
                    if (substreams > 0)
                    {
                        substreams--;
                        if (offset >= avail) { enough = false; break; }
                        byte b = buf[offset];
                        post += 2 + ((b >> 7) != 0 ? 2 : 0);
                        continue;
                    }
                    break;
                }

                if (!enough)
                    return ExtractStatus.NeedMoreData;

                if ((((parity >> 4) ^ parity) & 0x0F) != 0x0F)
                {
                    _errorCount++;
                    _locked = false;
                    ConsumeFront(1);
                    return ExtractStatus.ParityError;
                }

                int auLen = (((buf[0] << 8) | buf[1]) & 0xFFF) << 1;
                if (auLen < offset)
                {
                    _errorCount++;
                    _locked = false;
                    ConsumeFront(1);
                    return ExtractStatus.InvalidAccessUnitLength;
                }

                if (avail < auLen)
                    return ExtractStatus.NeedMoreData;

                Buffer.BlockCopy(_buffer, _cursor, _frameScratch, 0, auLen);
                frameOffset = _consumed;
                frameIndex = _framesProcessed++;
                timestamp = _timestamp;
                _timestamp = default;
                ConsumeFront(auLen);

                frameData = new ReadOnlySpan<byte>(_frameScratch, 0, auLen);
                return ExtractStatus.FrameReady;
            }
        }
    }

    private unsafe ExtractStatus Resync()
    {
        _locked = false;

        while (true)
        {
            int avail = _length - _cursor;
            int keep = _inited ? 7 : 23;
            int syncOffset = -1;

            if (avail >= 8)
            {
                fixed (byte* basePtr = _buffer)
                {
                    byte* buf = basePtr + _cursor;
                    int limit = avail - 3;
                    for (int i = 4; i < limit; i++)
                    {
                        if (buf[i] == 0xF8 && buf[i + 1] == 0x72 && buf[i + 2] == 0x6F
                            && (buf[i + 3] == 0xBA || buf[i + 3] == 0xBB))
                        {
                            syncOffset = i - 4;
                            break;
                        }
                    }
                }
            }

            if (syncOffset < 0)
            {
                int discard = avail > keep ? avail - keep : 0;
                ConsumeFront(discard);
                return ExtractStatus.NeedMoreData;
            }

            if (!_inited && syncOffset >= 16)
            {
                ConsumeFront(syncOffset - 16);
                SmpteTimestamp.TryParse(new ReadOnlySpan<byte>(_buffer, _cursor, 16), out var ts);
                ConsumeFront(16);
                _timestamp = ts;
            }
            else
            {
                ConsumeFront(syncOffset);
            }

            _inited = true;
            avail = _length - _cursor;

            fixed (byte* basePtr = _buffer)
            {
                byte* buf = basePtr + _cursor;
                int msLen = GetMajorSyncInfoLen(buf, avail);
                if (msLen < 0)
                    return ExtractStatus.NeedMoreData;

                if (avail < 2)
                    return ExtractStatus.NeedMoreData;

                int auLen = (((buf[0] << 8) | buf[1]) & 0xFFF) << 1;
                int minimum = msLen + 8;
                if (auLen < minimum)
                {
                    _errorCount++;
                    ConsumeFront(1);
                    return ExtractStatus.InvalidAccessUnitLength;
                }

                if (avail < auLen)
                    return ExtractStatus.NeedMoreData;

                ushort storedCrc = (ushort)((buf[4 + msLen] << 8) | buf[4 + msLen + 1]);
                ushort calcCrc = TrueHdCrc.MajorSyncInfo.Update(TrueHdCrc.MajorSyncInfo.Init, buf + 4, msLen);
                if (storedCrc != calcCrc)
                {
                    _errorCount++;
                    ConsumeFront(auLen);
                    return ExtractStatus.ParityError;
                }

                int ss = buf[20] >> 4;
                if (ss < 1 || ss > TrueHdConstants.MaxPresentations)
                {
                    _errorCount++;
                    ConsumeFront(1);
                    return ExtractStatus.InvalidSubstreamCount;
                }

                _locked = true;
                _substreams = ss;
                return ExtractStatus.FrameReady;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe int GetMajorSyncInfoLen(byte* buf, int avail)
    {
        if (avail <= 7) return -1;
        // FBB major sync is always 26 bytes
        if (buf[7] == 0xBB) return 26;
        if (avail <= 29) return -1;
        if ((buf[29] & 0x01) == 0) return 26;
        if (avail <= 30) return -1;
        return 28 + ((buf[30] >> 3) & 0x1E);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ConsumeFront(int count)
    {
        if (count <= 0) return;
        _timestamp = default;
        _cursor += count;
        _consumed += (ulong)count;
        CompactIfNeeded();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CompactIfNeeded()
    {
        if (_cursor == 0) return;
        if (_cursor >= _length)
        {
            _cursor = 0;
            _length = 0;
            return;
        }
        int buffered = _length - _cursor;
        if (_cursor < buffered) return;
        Buffer.BlockCopy(_buffer, _cursor, _buffer, 0, buffered);
        _length = buffered;
        _cursor = 0;
    }
}
