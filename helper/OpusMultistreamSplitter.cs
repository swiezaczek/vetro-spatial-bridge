using System;
using System.Collections.Generic;
using System.IO;

namespace SpatialBridge
{
    /// <summary>
    /// RFC 6716 Section 3.2 + Appendix B (Self-Delimiting Framing) demuxer for libopus multistream packets.
    /// opus_multistream_encode() concatenates substreams 0..(N-2) in self-delimiting format followed by
    /// substream (N-1) in standard format. IAMF OBU_IA_AUDIO_FRAME_ID0..ID4 require standard (non-self-delimiting)
    /// RFC 6716 Opus packets, so this splitter strips the self-delimiting frame lengths cleanly for all TOC codes 0..3.
    /// </summary>
    internal static class OpusMultistreamSplitter
    {
        public static bool TryReadOpusFrameLength(ReadOnlySpan<byte> data, ref int offset, out int length)
        {
            length = 0;
            if (offset >= data.Length) return false;
            byte b0 = data[offset++];
            if (b0 < 252)
            {
                length = b0;
                return true;
            }
            if (offset >= data.Length) return false;
            byte b1 = data[offset++];
            length = b0 + (4 * b1);
            return true;
        }

        public static void WriteOpusFrameLength(List<byte> dst, int length)
        {
            if (length < 0 || length > 1275)
                throw new ArgumentOutOfRangeException(nameof(length), "RFC 6716 Opus frame length must be 0..1275.");
            if (length < 252)
            {
                dst.Add((byte)length);
            }
            else
            {
                int b1 = (length - 252) / 4;
                int b0 = length - 4 * b1; // 252..255
                dst.Add((byte)b0);
                dst.Add((byte)b1);
            }
        }

        /// <summary>
        /// Splits a libopus multistream packet into <paramref name="streamCount"/> standard RFC 6716 Opus packets.
        /// </summary>
        public static byte[][] Split(ReadOnlySpan<byte> multistreamPacket, int streamCount)
        {
            if (streamCount < 1 || streamCount > 255)
                throw new ArgumentOutOfRangeException(nameof(streamCount));
            if (multistreamPacket.Length < streamCount)
                throw new InvalidDataException($"Multistream Opus packet too short ({multistreamPacket.Length} B for {streamCount} streams).");

            var result = new byte[streamCount][];
            int pos = 0;

            for (int s = 0; s < streamCount - 1; s++)
            {
                result[s] = ReadSelfDelimitedSubpacket(multistreamPacket, ref pos);
            }

            if (pos >= multistreamPacket.Length)
                throw new InvalidDataException("Missing final substream in multistream Opus packet.");

            result[streamCount - 1] = multistreamPacket.Slice(pos).ToArray();
            return result;
        }

        private static byte[] ReadSelfDelimitedSubpacket(ReadOnlySpan<byte> data, ref int pos)
        {
            if (pos >= data.Length)
                throw new InvalidDataException("Truncated self-delimited Opus subpacket (missing TOC).");

            byte toc = data[pos++];
            int code = toc & 0x03;

            switch (code)
            {
                case 0:
                {
                    // Self-delimiting code 0: [TOC] [len0] [frame0]
                    // Standard code 0:        [TOC] [frame0]
                    if (!TryReadOpusFrameLength(data, ref pos, out int frameLen) || pos + frameLen > data.Length)
                        throw new InvalidDataException("Truncated self-delimited Opus code-0 packet.");

                    byte[] std = new byte[1 + frameLen];
                    std[0] = toc;
                    data.Slice(pos, frameLen).CopyTo(std.AsSpan(1));
                    pos += frameLen;
                    return std;
                }

                case 1:
                {
                    // Self-delimiting code 1: [TOC] [len] [frame0(len)] [frame1(len)]
                    // Standard code 1:        [TOC] [frame0(len)] [frame1(len)]
                    if (!TryReadOpusFrameLength(data, ref pos, out int frameLen))
                        throw new InvalidDataException("Truncated self-delimited Opus code-1 length.");
                    int payloadLen = frameLen * 2;
                    if (pos + payloadLen > data.Length)
                        throw new InvalidDataException("Truncated self-delimited Opus code-1 frames.");

                    byte[] std = new byte[1 + payloadLen];
                    std[0] = toc;
                    data.Slice(pos, payloadLen).CopyTo(std.AsSpan(1));
                    pos += payloadLen;
                    return std;
                }

                case 2:
                {
                    // Self-delimiting code 2: [TOC] [len0] [len1] [frame0(len0)] [frame1(len1)]
                    // Standard code 2:        [TOC] [len0] [frame0(len0)] [frame1(len1)]
                    int len0Start = pos;
                    if (!TryReadOpusFrameLength(data, ref pos, out int len0))
                        throw new InvalidDataException("Truncated self-delimited Opus code-2 len0.");
                    int len0Bytes = pos - len0Start;
                    if (!TryReadOpusFrameLength(data, ref pos, out int len1))
                        throw new InvalidDataException("Truncated self-delimited Opus code-2 len1.");
                    int payloadLen = len0 + len1;
                    if (pos + payloadLen > data.Length)
                        throw new InvalidDataException("Truncated self-delimited Opus code-2 frames.");

                    byte[] std = new byte[1 + len0Bytes + payloadLen];
                    std[0] = toc;
                    data.Slice(len0Start, len0Bytes).CopyTo(std.AsSpan(1));
                    data.Slice(pos, payloadLen).CopyTo(std.AsSpan(1 + len0Bytes));
                    pos += payloadLen;
                    return std;
                }

                case 3:
                {
                    // Code 3: [TOC] [fcByte: vbr(1) pad(1) M(6)] [padHdr?] [lengths...] [frames...] [padBytes?]
                    if (pos >= data.Length)
                        throw new InvalidDataException("Truncated self-delimited Opus code-3 frame count byte.");

                    byte fcByte = data[pos++];
                    bool vbr = (fcByte & 0x80) != 0;
                    bool hasPad = (fcByte & 0x40) != 0;
                    int frameCount = fcByte & 0x3F;
                    if (frameCount < 1 || frameCount > 48)
                        throw new InvalidDataException($"Invalid Opus code-3 frame count {frameCount}.");

                    int padHdrStart = pos;
                    int padBytes = 0;
                    if (hasPad)
                    {
                        while (true)
                        {
                            if (pos >= data.Length)
                                throw new InvalidDataException("Truncated Opus code-3 padding header.");
                            byte pb = data[pos++];
                            if (pb == 255)
                            {
                                padBytes += 254;
                            }
                            else
                            {
                                padBytes += pb;
                                break;
                            }
                        }
                    }
                    int padHdrLen = pos - padHdrStart;

                    if (!vbr)
                    {
                        // CBR self-delimiting: [frameLen] [M * frameLen] [padBytes]
                        // Standard CBR:        no [frameLen]
                        if (!TryReadOpusFrameLength(data, ref pos, out int frameLen))
                            throw new InvalidDataException("Truncated self-delimited Opus code-3 CBR length.");
                        int totalPayload = checked(frameCount * frameLen + padBytes);
                        if (pos + totalPayload > data.Length)
                            throw new InvalidDataException("Truncated self-delimited Opus code-3 CBR payload.");

                        byte[] std = new byte[2 + padHdrLen + totalPayload];
                        std[0] = toc;
                        std[1] = fcByte;
                        if (padHdrLen > 0)
                            data.Slice(padHdrStart, padHdrLen).CopyTo(std.AsSpan(2));
                        data.Slice(pos, totalPayload).CopyTo(std.AsSpan(2 + padHdrLen));
                        pos += totalPayload;
                        return std;
                    }
                    else
                    {
                        // VBR self-delimiting: [len_0 .. len_{M-1}] [frames] [padBytes]
                        // Standard VBR:        [len_0 .. len_{M-2}] [frames] [padBytes]
                        int lengthsStart = pos;
                        int stdLengthsEnd = pos;
                        int totalFramesLen = 0;
                        for (int i = 0; i < frameCount; i++)
                        {
                            if (!TryReadOpusFrameLength(data, ref pos, out int fl))
                                throw new InvalidDataException($"Truncated self-delimited Opus code-3 VBR length[{i}].");
                            totalFramesLen = checked(totalFramesLen + fl);
                            if (i == frameCount - 2)
                                stdLengthsEnd = pos;
                        }
                        if (frameCount == 1) stdLengthsEnd = lengthsStart;

                        int stdLengthsLen = stdLengthsEnd - lengthsStart;
                        int totalPayload = checked(totalFramesLen + padBytes);
                        if (pos + totalPayload > data.Length)
                            throw new InvalidDataException("Truncated self-delimited Opus code-3 VBR payload.");

                        byte[] std = new byte[2 + padHdrLen + stdLengthsLen + totalPayload];
                        std[0] = toc;
                        std[1] = fcByte;
                        int dstOff = 2;
                        if (padHdrLen > 0)
                        {
                            data.Slice(padHdrStart, padHdrLen).CopyTo(std.AsSpan(dstOff));
                            dstOff += padHdrLen;
                        }
                        if (stdLengthsLen > 0)
                        {
                            data.Slice(lengthsStart, stdLengthsLen).CopyTo(std.AsSpan(dstOff));
                            dstOff += stdLengthsLen;
                        }
                        data.Slice(pos, totalPayload).CopyTo(std.AsSpan(dstOff));
                        pos += totalPayload;
                        return std;
                    }
                }

                default:
                    throw new InvalidDataException("Unreachable Opus TOC code.");
            }
        }

        /// <summary>
        /// Converts standard RFC 6716 Opus packets into a self-delimiting multistream packet
        /// (inverse of Split, used for exhaustive round-trip verification).
        /// </summary>
        public static byte[] PackMultistream(IReadOnlyList<byte[]> standardSubpackets)
        {
            if (standardSubpackets == null || standardSubpackets.Count == 0)
                throw new ArgumentException("At least one subpacket required.", nameof(standardSubpackets));

            var outBytes = new List<byte>(256);
            for (int s = 0; s < standardSubpackets.Count - 1; s++)
            {
                WriteAsSelfDelimited(outBytes, standardSubpackets[s]);
            }
            outBytes.AddRange(standardSubpackets[standardSubpackets.Count - 1]);
            return outBytes.ToArray();
        }

        private static void WriteAsSelfDelimited(List<byte> dst, ReadOnlySpan<byte> std)
        {
            if (std.Length < 1) throw new ArgumentException("Empty Opus subpacket.");
            byte toc = std[0];
            int code = toc & 0x03;
            switch (code)
            {
                case 0:
                    dst.Add(toc);
                    WriteOpusFrameLength(dst, std.Length - 1);
                    for (int i = 1; i < std.Length; i++) dst.Add(std[i]);
                    break;

                case 1:
                {
                    int rem = std.Length - 1;
                    if ((rem & 1) != 0) throw new ArgumentException("Code-1 Opus packet must have even payload length.");
                    dst.Add(toc);
                    WriteOpusFrameLength(dst, rem / 2);
                    for (int i = 1; i < std.Length; i++) dst.Add(std[i]);
                    break;
                }

                case 2:
                {
                    int pos = 1;
                    if (!TryReadOpusFrameLength(std, ref pos, out int len0))
                        throw new ArgumentException("Invalid code-2 Opus packet.");
                    int len1 = std.Length - pos - len0;
                    if (len1 < 0) throw new ArgumentException("Invalid code-2 len1.");
                    dst.Add(toc);
                    WriteOpusFrameLength(dst, len0);
                    WriteOpusFrameLength(dst, len1);
                    for (int i = pos; i < std.Length; i++) dst.Add(std[i]);
                    break;
                }

                case 3:
                {
                    if (std.Length < 2) throw new ArgumentException("Truncated code-3 packet.");
                    byte fcByte = std[1];
                    bool vbr = (fcByte & 0x80) != 0;
                    bool hasPad = (fcByte & 0x40) != 0;
                    int m = fcByte & 0x3F;
                    int pos = 2;
                    int padBytes = 0;
                    int padHdrStart = pos;
                    if (hasPad)
                    {
                        while (true)
                        {
                            byte pb = std[pos++];
                            if (pb == 255) padBytes += 254;
                            else { padBytes += pb; break; }
                        }
                    }
                    int padHdrEnd = pos;
                    dst.Add(toc);
                    dst.Add(fcByte);
                    for (int i = padHdrStart; i < padHdrEnd; i++) dst.Add(std[i]);

                    if (!vbr)
                    {
                        int payloadNoPad = std.Length - pos - padBytes;
                        if (payloadNoPad < 0 || payloadNoPad % m != 0)
                            throw new ArgumentException("Invalid code-3 CBR payload size.");
                        WriteOpusFrameLength(dst, payloadNoPad / m);
                        for (int i = pos; i < std.Length; i++) dst.Add(std[i]);
                    }
                    else
                    {
                        int sumFirst = 0;
                        int lenStart = pos;
                        for (int i = 0; i < m - 1; i++)
                        {
                            if (!TryReadOpusFrameLength(std, ref pos, out int fl))
                                throw new ArgumentException("Invalid code-3 VBR lengths.");
                            sumFirst += fl;
                        }
                        int lastLen = std.Length - pos - padBytes - sumFirst;
                        if (lastLen < 0) throw new ArgumentException("Invalid code-3 VBR last length.");
                        for (int i = lenStart; i < pos; i++) dst.Add(std[i]);
                        WriteOpusFrameLength(dst, lastLen);
                        for (int i = pos; i < std.Length; i++) dst.Add(std[i]);
                    }
                    break;
                }
            }
        }
    }
}
