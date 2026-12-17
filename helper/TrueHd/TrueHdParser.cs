using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace VetroSpatialEngine.Core.TrueHd;

public struct FilterCoeffsData
{
    public bool Present;
    public byte Order;
    public byte CoeffQ;
    public byte CoeffBits;
    public byte CoeffShift;
    public unsafe fixed int Coeff[8];
    public bool NewStates;
    public byte StateBits;
    public byte StateShift;
    public unsafe fixed int State[8];
}

public struct ChannelParamsData
{
    public bool Present;
    public FilterCoeffsData CoeffsA;
    public FilterCoeffsData CoeffsB;
    public bool HasHuffOffset;
    public int HuffOffset;
    public byte HuffType;
    public uint HuffLsbs;
}

public struct MatrixPrimitiveData
{
    public byte MatrixCh;
    public byte FracBits;
    public bool LsbBypassUsed;
    public sbyte CfShiftCode;
    public byte LsbBypassBitCount;
    public byte DitherScale;
    public ushort CfMask;
    public byte DeltaBits;
    public byte DeltaPrecision;
    public unsafe fixed int DeltaCf[16];
    public unsafe fixed int MCoeff[16];
}

public sealed class MatrixingData
{
    public bool Present;
    public int PrimitiveMatrices;
    public bool NewMatrix;
    public bool NewMatrixConfig;
    public bool InterpolationUsed;
    public bool NewDelta;
    public bool NewDeltaConfig;
    public readonly MatrixPrimitiveData[] Matrices = new MatrixPrimitiveData[16];

    public void Clear()
    {
        Present = false;
        PrimitiveMatrices = 0;
        NewMatrix = false;
        NewMatrixConfig = false;
        InterpolationUsed = false;
        NewDelta = false;
        NewDeltaConfig = false;
    }
}

public struct RestartHeaderData
{
    public bool Present;
    public ushort RestartSyncWord;
    public ushort OutputTiming;
    public byte MinChan;
    public byte MaxChan;
    public byte MaxMatrixChan;
    public byte DitherShift;
    public uint DitherSeed;
    public byte MaxShift;
    public byte MaxLsbs;
    public byte MaxBits;
    public byte MaxBitsRepeat;
    public bool ErrorProtect;
    public byte LosslessCheck;
    public bool HiresOutputTiming;
    public bool HeavyDrcPresent;
    public short HeavyDrcGainUpdate;
    public byte HeavyDrcTimeUpdate;
    public unsafe fixed byte ChAssign[16];
    public byte RestartHeaderCrc;
}

public sealed class BlockHeaderData
{
    public bool Present;
    public bool HasBlockSize;
    public int BlockSize;
    public readonly MatrixingData Matrixing = new();
    public readonly bool[] HasOutputShift = new bool[16];
    public readonly sbyte[] OutputShift = new sbyte[16];
    public readonly bool[] HasQuantiserStepSize = new bool[16];
    public readonly uint[] QuantiserStepSize = new uint[16];
    public readonly ChannelParamsData[] ChannelParams = new ChannelParamsData[16];

    public void Clear()
    {
        Present = false;
        HasBlockSize = false;
        BlockSize = 0;
        Matrixing.Clear();
        Array.Clear(HasOutputShift, 0, 16);
        Array.Clear(HasQuantiserStepSize, 0, 16);
        for (int i = 0; i < 16; i++)
            ChannelParams[i].Present = false;
    }
}

/// <summary>
/// Pre-allocated reusable block container (zero heap allocations across stream).
/// </summary>
public sealed class TrueHdBlock
{
    public RestartHeaderData RestartHeader;
    public readonly BlockHeaderData BlockHeader = new();
    public bool HasBlockDataBits;
    public ushort BlockDataBits;
    public int RowCount;
    // Flat [row * 16 + col] layout for cache locality & zero bounds checks
    public readonly byte[] BypassedLsb = new byte[TrueHdConstants.MaxSamplesPerAu * TrueHdConstants.MaxChannels];
    public readonly int[] BlockData = new int[TrueHdConstants.MaxSamplesPerAu * TrueHdConstants.MaxChannels];
    public byte BlockHeaderCrc;

    public void Reset()
    {
        RestartHeader.Present = false;
        BlockHeader.Clear();
        HasBlockDataBits = false;
        BlockDataBits = 0;
        RowCount = 0;
        BlockHeaderCrc = 0;
    }
}

public sealed class TrueHdSubstreamSegment
{
    public readonly TrueHdBlock[] Blocks;
    public int BlockCount;
    public byte SubstreamParity;
    public byte SubstreamCrc;
    public SubstreamTerminator Terminator;

    public TrueHdSubstreamSegment()
    {
        Blocks = new TrueHdBlock[TrueHdConstants.MaxBlocksPerSubstream];
        for (int i = 0; i < Blocks.Length; i++)
            Blocks[i] = new TrueHdBlock();
    }

    public void Clear()
    {
        BlockCount = 0;
        SubstreamParity = 0;
        SubstreamCrc = 0;
        Terminator = default;
    }
}

public sealed class RawOamdBuffer
{
    public byte[] Data = new byte[4096];
    public int Length;
    public uint SampleOffset;
}

/// <summary>
/// Pre-allocated reusable Access Unit container parsed by TrueHdParser.ParseInto (zero GC in steady state).
/// </summary>
public sealed class TrueHdAccessUnit
{
    public byte CheckNibble;
    public ushort AccessUnitLength;
    public ushort InputTiming;
    public MajorSyncInfo MajorSyncInfo;
    public readonly SubstreamDirectory[] SubstreamDirectories = new SubstreamDirectory[TrueHdConstants.MaxPresentations];
    public readonly TrueHdSubstreamSegment[] SubstreamSegments;

    public bool HasEvoFrame;
    public int OamdRawCount;
    public readonly RawOamdBuffer[] OamdRawBuffers;

    public bool HasValidBranch;
    public bool HasInvalidBranch;

    public TrueHdAccessUnit()
    {
        SubstreamSegments = new TrueHdSubstreamSegment[TrueHdConstants.MaxPresentations];
        for (int i = 0; i < SubstreamSegments.Length; i++)
            SubstreamSegments[i] = new TrueHdSubstreamSegment();

        OamdRawBuffers = new RawOamdBuffer[8];
        for (int i = 0; i < OamdRawBuffers.Length; i++)
            OamdRawBuffers[i] = new RawOamdBuffer();
    }

    public void Reset()
    {
        CheckNibble = 0;
        AccessUnitLength = 0;
        InputTiming = 0;
        MajorSyncInfo = default;
        Array.Clear(SubstreamDirectories, 0, SubstreamDirectories.Length);
        HasEvoFrame = false;
        OamdRawCount = 0;
        HasValidBranch = false;
        HasInvalidBranch = false;
    }

    public int FillChannelLabels(int presentationIndex, Span<ChannelLabel> dst)
    {
        if (!MajorSyncInfo.Present) return 0;

        if (MajorSyncInfo.FormatSync == TrueHdConstants.MajorSyncFbb)
        {
            int ch = GetPresentationChannelCount(presentationIndex);
            if (MajorSyncInfo.FormatInfo.FbbChannelAssignment == 20 && ch == 6)
            {
                dst[0] = ChannelLabel.L; dst[1] = ChannelLabel.R;
                dst[2] = ChannelLabel.Ls; dst[3] = ChannelLabel.Rs;
                dst[4] = ChannelLabel.C; dst[5] = ChannelLabel.LFE;
                return 6;
            }
            if (presentationIndex == 0 && ch == 1) { dst[0] = ChannelLabel.C; return 1; }
            if (presentationIndex == 0 && ch == 2) { dst[0] = ChannelLabel.L; dst[1] = ChannelLabel.R; return 2; }
            return 0;
        }

        switch (presentationIndex)
        {
            case 0:
                if (GetPresentationChannelCount(0) == 1)
                {
                    dst[0] = ChannelLabel.C;
                    return 1;
                }
                dst[0] = ChannelLabel.L;
                dst[1] = ChannelLabel.R;
                return 2;
            case 1:
                return ChannelLabelHelper.FillSixCh(MajorSyncInfo.FormatInfo.SixchDecoderChannelAssignment, dst);
            case 2:
                return ChannelLabelHelper.FillEightCh(
                    MajorSyncInfo.FormatInfo.EightchDecoderChannelAssignment,
                    MajorSyncInfo.Flags,
                    dst);
            case 3:
                if (!MajorSyncInfo.ExtraChannelMeaning.Present) return 0;
                ref var ecm = ref MajorSyncInfo.ExtraChannelMeaning;
                if ((ecm.DynObjectOnly && ecm.LfePresent) || ecm.LfeOnly)
                {
                    dst[0] = ChannelLabel.LFE;
                    return 1;
                }
                return ChannelLabelHelper.FillSixteenCh(ecm.SixteenchChannelAssignment, dst);
            default:
                return 0;
        }
    }

    private int GetPresentationChannelCount(int presentationIndex)
    {
        if ((uint)presentationIndex >= TrueHdConstants.MaxPresentations) return 0;
        var seg = SubstreamSegments[presentationIndex];
        if (seg.BlockCount == 0 || !seg.Blocks[0].RestartHeader.Present) return 0;
        return seg.Blocks[0].RestartHeader.MaxMatrixChan + 1;
    }
}

internal struct ParserRestartState
{
    public int BlockIndex;
    public ushort RestartSyncWord;
    public int MinChan;
    public int MaxChan;
    public int MaxMatrixChan;
    public sbyte MaxShift;
    public uint MaxLsbs;
    public bool ErrorProtect;

    public byte Guards;
    public int BlockSize;

    public int PrimitiveMatrices;
    public unsafe fixed byte MatrixCh[16];
    public unsafe fixed byte FracBits[16];
    public unsafe fixed byte LsbBypassUsed[16];
    public unsafe fixed ushort CfMask[16];
    public unsafe fixed byte DeltaBits[16];
    public unsafe fixed byte LsbBypassBitCount[16];

    public unsafe fixed int HuffOffset[16];
    public unsafe fixed byte HuffType[16];
    public unsafe fixed uint HuffLsbs[16];

    public unsafe fixed sbyte OutputShift[16];
    public unsafe fixed uint QuantiserStepSize[16];

    public unsafe void ResetToDefault()
    {
        this = default;
        Guards = 0xFF;
        BlockSize = 8;
        for (int i = 0; i < 16; i++)
            HuffLsbs[i] = 24;
    }
}

internal struct ParserSubstreamState
{
    public bool CrcPresent;
    public ushort SubstreamEndPtr;
    public ParserRestartState Restart;
    public bool HeavyDrcPresent;
}

internal unsafe struct SampleReadInfo
{
    public bool Plain;
    public int HuffType;
    public uint LsbsBits;
    public int Bias;
    public uint QuantiserStepSize;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SampleReadInfo Create(int huffType, uint huffLsbs, int huffOffset, uint quantiserStepSize)
    {
        if (quantiserStepSize > huffLsbs || huffLsbs - quantiserStepSize > 22 || huffType > 3)
            return default;

        uint lsbsBits = huffLsbs - quantiserStepSize;
        int centre;
        if (huffType != 0)
        {
            int shift = (int)lsbsBits + (2 - huffType);
            centre = shift < 0 ? 0 : (1 << shift);
        }
        else
        {
            centre = lsbsBits > 0 ? (1 << (int)(lsbsBits - 1)) : 0;
        }

        return new SampleReadInfo
        {
            Plain = true,
            HuffType = huffType,
            LsbsBits = lsbsBits,
            Bias = unchecked(huffOffset - centre),
            QuantiserStepSize = quantiserStepSize,
        };
    }
}

/// <summary>
/// Zero-allocation TrueHD Access Unit parser matching truehd/src/process/parse.rs.
/// Skips substreams outside RequiredPresentationsMask while keeping full OAMD Evolution parsing.
/// </summary>
public sealed class TrueHdParser
{
    private byte _requiredPresentationsMask = 0x08; // default: presentation 3 (16ch Atmos)
    private bool _hasParsedAu;
    private bool _hasSubstreamInfoChanged;
    private bool _hasTimingBranch;
    private bool _hasOutputTiming;
    private ushort _expectedNextOutputTiming;

    private uint _formatSync;
    private uint _samplingFrequency;
    private int _samplesPerAu;
    private ushort _flags;
    private int _substreams;
    private byte _substreamInfo;
    private byte _extendedSubstreamInfo;
    private bool _hasPresentationMap;
    private PresentationMap _presentationMap;
    private byte _substreamMask;

    private int _accessUnitLength;
    private ulong _substreamSegmentStartPos;

    private readonly ParserSubstreamState[] _ssState = new ParserSubstreamState[TrueHdConstants.MaxPresentations];

    public TrueHdParser(byte requiredPresentationsMask = 0x08)
    {
        _requiredPresentationsMask = requiredPresentationsMask;
        Reset();
    }

    public byte RequiredPresentationsMask
    {
        get => _requiredPresentationsMask;
        set
        {
            _requiredPresentationsMask = value;
            if (_hasPresentationMap)
                _substreamMask = _presentationMap.SubstreamMaskForRequired(value);
        }
    }

    public void SetRequiredPresentation(int presentationIndex)
    {
        if ((uint)presentationIndex >= TrueHdConstants.MaxPresentations)
            throw new ArgumentOutOfRangeException(nameof(presentationIndex));
        RequiredPresentationsMask = (byte)(1 << presentationIndex);
    }

    public void Reset()
    {
        _hasParsedAu = false;
        _hasSubstreamInfoChanged = false;
        _hasTimingBranch = false;
        _hasOutputTiming = false;
        _expectedNextOutputTiming = 0;
        _formatSync = 0;
        _samplingFrequency = 0;
        _samplesPerAu = 0;
        _flags = 0;
        _substreams = 0;
        _substreamInfo = 0;
        _extendedSubstreamInfo = 0;
        _hasPresentationMap = false;
        _presentationMap = default;
        _substreamMask = 0;
        _accessUnitLength = 0;
        _substreamSegmentStartPos = 0;
        for (int i = 0; i < _ssState.Length; i++)
        {
            _ssState[i] = default;
            _ssState[i].Restart.ResetToDefault();
        }
    }

    public unsafe void ParseInto(ReadOnlySpan<byte> frameBytes, TrueHdAccessUnit au)
    {
        if (frameBytes.Length < 4)
            throw new InvalidDataException("Access unit shorter than 4 bytes");

        bool isMajorSyncFrame = frameBytes.Length >= 6 && frameBytes[4] == 0xF8 && frameBytes[5] == 0x72;
        if (!_hasParsedAu && !isMajorSyncFrame)
        {
            au.Reset();
            throw new InvalidDataException("Missing initial major sync");
        }

        fixed (byte* ptr = frameBytes)
        {
            var reader = new BitSliceReader(ptr, frameBytes.Length);
            ParseInternal(ref reader, au);
        }
    }

    private unsafe void ParseInternal(ref BitSliceReader reader, TrueHdAccessUnit au)
    {
        _hasSubstreamInfoChanged = false;
        _hasTimingBranch = false;

        au.Reset();
        au.CheckNibble = reader.GetByte(4);
        au.AccessUnitLength = reader.GetUInt16(12);
        au.InputTiming = reader.GetUInt16(16);

        byte parity = reader.ParityCheckNibbleLastNBits(32);
        _accessUnitLength = au.AccessUnitLength;
        ulong expectedAuEndPos = (ulong)_accessUnitLength << 4;

        uint testBytes = reader.GetUInt32(32);
        reader.Seek(-32);

        if (testBytes == TrueHdConstants.MajorSyncFba || testBytes == TrueHdConstants.MajorSyncFbb)
        {
            ReadMajorSyncInfo(ref reader, ref au.MajorSyncInfo);
        }
        else if (!_hasParsedAu)
        {
            throw new InvalidDataException("Missing initial major sync");
        }

        ulong minorStartPos = reader.Position;
        if (_substreams <= 0)
            throw new InvalidDataException("No substreams declared");

        for (int i = 0; i < _substreams; i++)
        {
            ReadSubstreamDirectory(ref reader, i, ref au.SubstreamDirectories[i]);
        }

        if ((reader.Position & 7UL) != 0)
            throw new InvalidDataException("Misaligned sync after substream directories");

        ulong minorEndPos = reader.Position;
        parity ^= reader.ParityCheckNibbleLastNBits(minorEndPos - minorStartPos);
        if (parity != 0x0F)
            throw new InvalidDataException($"Access unit header nibble parity failed: 0x{parity:X}");

        _substreamSegmentStartPos = reader.Position;
        bool sawAuRestartTiming = false;

        for (int i = 0; i < _substreams; i++)
        {
            var seg = au.SubstreamSegments[i];
            if (((_substreamMask >> i) & 1) == 0)
            {
                ulong expectedEndPos = _substreamSegmentStartPos + ((ulong)_ssState[i].SubstreamEndPtr << 4);
                ulong curPos = reader.Position;
                if (expectedEndPos < curPos)
                    throw new InvalidDataException($"Substream {i} size underflow: end={expectedEndPos}, cur={curPos}");
                reader.Skip(expectedEndPos - curPos);
                seg.Clear();
                continue;
            }

            ReadSubstreamSegment(ref reader, i, seg);
            if (!sawAuRestartTiming && seg.BlockCount > 0 && seg.Blocks[0].RestartHeader.Present)
            {
                ushort ot = seg.Blocks[0].RestartHeader.OutputTiming;
                if (_hasOutputTiming && ot != _expectedNextOutputTiming)
                    _hasTimingBranch = true;
                _expectedNextOutputTiming = unchecked((ushort)(ot + (ushort)_samplesPerAu));
                _hasOutputTiming = true;
                sawAuRestartTiming = true;
            }
        }
        if (!sawAuRestartTiming && _hasOutputTiming)
        {
            _expectedNextOutputTiming = unchecked((ushort)(_expectedNextOutputTiming + (ushort)_samplesPerAu));
        }

        for (int i = _substreams; i < TrueHdConstants.MaxPresentations; i++)
            au.SubstreamSegments[i].Clear();

        if (expectedAuEndPos >= reader.Position + 16UL)
        {
            ReadExtraData(ref reader, expectedAuEndPos, au);
        }

        _hasParsedAu = true;
        au.HasValidBranch = _hasSubstreamInfoChanged || _hasTimingBranch;
        au.HasInvalidBranch = _hasTimingBranch;
    }

    private void ReadMajorSyncInfo(ref BitSliceReader reader, ref MajorSyncInfo ms)
    {
        ulong startPos = reader.Position;
        ms = default;
        ms.Present = true;
        ms.FormatSync = reader.GetUInt32(32);
        _formatSync = ms.FormatSync;

        // FormatInfo
        if (_formatSync == TrueHdConstants.MajorSyncFba)
        {
            ms.FormatInfo.AudioSamplingFrequency1 = reader.GetByte(4);
            ms.FormatInfo.SixchMultiChannelType = reader.GetBit();
            ms.FormatInfo.EightchMultiChannelType = reader.GetBit();
            reader.Skip(2);
            ms.FormatInfo.TwochDecoderChannelModifier = reader.GetByte(2);
            ms.FormatInfo.SixchDecoderChannelModifier = reader.GetByte(2);
            ms.FormatInfo.SixchDecoderChannelAssignment = reader.GetByte(5);
            ms.FormatInfo.EightchDecoderChannelModifier = reader.GetByte(2);
            ms.FormatInfo.EightchDecoderChannelAssignment = reader.GetUInt16(13);
        }
        else if (_formatSync == TrueHdConstants.MajorSyncFbb)
        {
            _ = reader.GetByte(4); // qwl1
            _ = reader.GetByte(4); // qwl2
            ms.FormatInfo.AudioSamplingFrequency1 = reader.GetByte(4);
            _ = reader.GetByte(4); // asf2
            reader.Skip(4);
            ms.FormatInfo.MultiChannelType = reader.GetByte(4);
            reader.Skip(3);
            ms.FormatInfo.FbbChannelAssignment = reader.GetByte(5);
        }
        else
        {
            throw new InvalidDataException($"Invalid format_sync 0x{_formatSync:X8}");
        }

        _samplingFrequency = ms.FormatInfo.SamplingFrequency1;
        _samplesPerAu = ms.FormatInfo.SamplesPerAu;

        ms.Signature = reader.GetUInt16(16);
        ms.Flags = reader.GetUInt16(16);
        bool isFbb = _formatSync == TrueHdConstants.MajorSyncFbb;
        if (((ms.Flags & 0x4000) != 0) != isFbb)
            throw new InvalidDataException($"Invalid flags syntax marker 0x{ms.Flags:X4}");
        _flags = ms.Flags;

        ms.Reserved = reader.GetUInt16(16);
        ms.VariableRate = reader.GetBit();
        ms.PeakDataRate = reader.GetUInt16(15);
        ms.Substreams = reader.GetByte(4);
        if (ms.Substreams < 1 || ms.Substreams > TrueHdConstants.MaxPresentations)
            throw new InvalidDataException($"Invalid substream count {ms.Substreams}");
        _substreams = ms.Substreams;

        ms.ExtendedSubstreamInfo = reader.GetByte(4);
        ms.SubstreamInfo = reader.GetByte(8);

        if (_hasParsedAu)
        {
            bool changed = isFbb
                ? ((ms.SubstreamInfo & 0xF) != (_substreamInfo & 0xF) || ms.ExtendedSubstreamInfo != _extendedSubstreamInfo)
                : (ms.SubstreamInfo != _substreamInfo || ms.ExtendedSubstreamInfo != _extendedSubstreamInfo);
            if (changed)
            {
                _hasParsedAu = false;
                _hasSubstreamInfoChanged = true;
            }
        }

        _presentationMap = PresentationMap.ForFormatSync(_formatSync, ms.SubstreamInfo, ms.ExtendedSubstreamInfo);
        _hasPresentationMap = true;
        _substreamMask = _presentationMap.SubstreamMaskForRequired(_requiredPresentationsMask);
        _substreamInfo = ms.SubstreamInfo;
        _extendedSubstreamInfo = ms.ExtendedSubstreamInfo;

        // ChannelMeaning (64 bits fixed + optional FBA ExtraChannelMeaning)
        if (isFbb)
        {
            reader.Skip(64);
        }
        else
        {
            reader.Skip(63);
            bool extraChannelMeaningPresent = reader.GetBit();
            if (extraChannelMeaningPresent)
            {
                ReadExtraChannelMeaning(ref reader, ref ms.ExtraChannelMeaning);
                reader.Align16Bit();
            }
        }

        ulong len = reader.Position - startPos;
        ms.MajorSyncInfoCrc = reader.GetUInt16(16);
        ushort calcCrc = reader.Crc16Check(TrueHdCrc.MajorSyncInfo, startPos, len);
        if (calcCrc != ms.MajorSyncInfoCrc)
            throw new InvalidDataException($"Major sync CRC mismatch: calc=0x{calcCrc:X4}, read=0x{ms.MajorSyncInfoCrc:X4}");
    }

    private void ReadExtraChannelMeaning(ref BitSliceReader reader, ref ExtraChannelMeaning ecm)
    {
        ulong startPos = reader.Position;
        byte lengthWords = reader.GetByte(4);
        ulong endPos = startPos + ((ulong)(lengthWords + 1) << 4);

        ecm = default;
        ecm.Present = true;
        ecm.ExtraChannelMeaningLength = lengthWords;

        if ((_substreamInfo >> 7) != 0)
        {
            ecm.SixteenchDialogueNorm = reader.GetByte(5);
            ecm.SixteenchMixLevel = reader.GetByte(6);
            ecm.SixteenchChannelCount = reader.GetByte(5);
            ecm.DynObjectOnly = reader.GetBit();

            if (ecm.DynObjectOnly)
            {
                ecm.LfePresent = reader.GetBit();
            }
            else
            {
                ecm.SixteenchContentDescription = reader.GetByte(4);
                if ((ecm.SixteenchContentDescription & 1) != 0)
                {
                    ecm.ChanDistribute = reader.GetBit();
                    reader.Skip(1);
                    ecm.LfeOnly = reader.GetBit();
                    if (!ecm.LfeOnly)
                    {
                        reader.Skip(1);
                        ecm.SixteenchChannelAssignment = reader.GetUInt16(10);
                    }
                }
                if ((ecm.SixteenchContentDescription & 2) != 0)
                    ecm.SixteenchIsf = reader.GetByte(3);
                if ((ecm.SixteenchContentDescription & 4) != 0)
                    ecm.SixteenchDynamicObjectCount = reader.GetByte(5);
            }
        }

        long delta = (long)endPos - (long)reader.Position;
        reader.Seek(delta);
    }

    private void ReadSubstreamDirectory(ref BitSliceReader reader, int ssIdx, ref SubstreamDirectory sd)
    {
        sd = default;
        sd.ExtraSubstreamWord = reader.GetBit();
        sd.RestartNonexistent = reader.GetBit();
        sd.CrcPresent = reader.GetBit();
        sd.Reserved = reader.GetBit();
        sd.SubstreamEndPtr = reader.GetUInt16(12);

        if (sd.ExtraSubstreamWord)
        {
            if (_formatSync == TrueHdConstants.MajorSyncFbb)
                throw new InvalidDataException("Invalid extra_substream_word in FBB stream");
            sd.DrcGainUpdate = reader.GetInt16(9);
            sd.DrcTimeUpdate = reader.GetByte(3);
            reader.Skip(4);
        }

        _ssState[ssIdx].CrcPresent = sd.CrcPresent;
        _ssState[ssIdx].SubstreamEndPtr = sd.SubstreamEndPtr;
    }

    private void ReadSubstreamSegment(ref BitSliceReader reader, int ssIdx, TrueHdSubstreamSegment seg)
    {
        ulong startPos = reader.Position;
        seg.SubstreamParity = 0;
        seg.SubstreamCrc = 0;
        seg.Terminator = default;

        int blockCount = 0;
        bool lastBlock = false;
        int decoded = 0;
        _ssState[ssIdx].Restart.BlockIndex = 0;

        while (!lastBlock)
        {
            if (blockCount >= seg.Blocks.Length)
                throw new InvalidDataException($"Too many blocks ({blockCount}) in substream {ssIdx}");

            var block = seg.Blocks[blockCount];
            block.Reset();
            ReadBlock(ref reader, ssIdx, block);
            blockCount++;
            decoded += _ssState[ssIdx].Restart.BlockSize;

            if (decoded > _samplesPerAu)
                throw new InvalidDataException($"Substream {ssIdx} sample count overflow: {decoded} > {_samplesPerAu}");

            lastBlock = reader.GetBit();
            _ssState[ssIdx].Restart.BlockIndex++;
        }

        seg.BlockCount = blockCount;
        reader.Align16Bit();

        bool crcPresent = _ssState[ssIdx].CrcPresent;
        ulong expectedEndPos = _substreamSegmentStartPos + ((ulong)_ssState[ssIdx].SubstreamEndPtr << 4);
        ulong testSize = crcPresent ? 48UL : 32UL;
        ulong curPos = reader.Position;
        if (expectedEndPos < curPos)
            throw new InvalidDataException($"Substream {ssIdx} underflow: end={expectedEndPos}, cur={curPos}");

        ulong remainingBits = expectedEndPos - curPos;
        if (remainingBits >= testSize)
        {
            uint termA = reader.GetUInt32(18);
            if (termA == 0x348D3u)
            {
                seg.Terminator.Present = true;
                seg.Terminator.TerminatorA = termA;
                seg.Terminator.ZeroSamplesIndicated = reader.GetBit();
                if (seg.Terminator.ZeroSamplesIndicated)
                    seg.Terminator.ZeroSamples = reader.GetUInt16(13);
                else
                    seg.Terminator.TerminatorB = reader.GetUInt16(13);
            }
            else
            {
                reader.Seek(-18);
            }
        }

        ulong len = reader.Position - startPos;
        if (crcPresent)
        {
            byte calcParity = (byte)(reader.ParityCheckLastNBits(len) ^ 0xA9);
            seg.SubstreamParity = reader.GetByte(8);
            seg.SubstreamCrc = reader.GetByte(8);
            if (calcParity != seg.SubstreamParity)
                throw new InvalidDataException($"Substream {ssIdx} parity mismatch: calc=0x{calcParity:X2}, read=0x{seg.SubstreamParity:X2}");

            byte calcCrc = reader.Crc8Check(TrueHdCrc.Substream, startPos, len);
            if (calcCrc != seg.SubstreamCrc)
                throw new InvalidDataException($"Substream {ssIdx} CRC mismatch: calc=0x{calcCrc:X2}, read=0x{seg.SubstreamCrc:X2}");
        }

        ulong endPos = reader.Position;
        if ((endPos & 0xFUL) != 0 || endPos != expectedEndPos)
            throw new InvalidDataException($"Substream {ssIdx} end mismatch: read={endPos}, expected={expectedEndPos}");
    }

    private unsafe void ReadBlock(ref BitSliceReader reader, int ssIdx, TrueHdBlock block)
    {
        if (reader.GetBit()) // block_header_exists
        {
            if (reader.GetBit()) // restart_header_exists
            {
                ReadRestartHeader(ref reader, ssIdx, ref block.RestartHeader);
            }
            ReadBlockHeader(ref reader, ssIdx, block.BlockHeader);
        }

        ref var restart = ref _ssState[ssIdx].Restart;
        if (restart.ErrorProtect)
        {
            ushort bdb = reader.GetUInt16(16);
            if (bdb > 16000)
                throw new InvalidDataException($"block_data_bits {bdb} > 16000");
            block.HasBlockDataBits = true;
            block.BlockDataBits = bdb;
        }

        ulong blockDataStartPos = reader.Position;
        int minChan = restart.MinChan;
        int maxChan = restart.MaxChan;
        int blockSize = restart.BlockSize;
        ushort syncWord = restart.RestartSyncWord;
        uint maxLsbs = restart.MaxLsbs;

        for (int chi = minChan; chi <= maxChan; chi++)
        {
            if (restart.HuffLsbs[chi] > maxLsbs)
                throw new InvalidDataException($"huff_lsbs[{chi}]={restart.HuffLsbs[chi]} > max_lsbs={maxLsbs}");
        }

        block.RowCount = blockSize;

        // Precompute per-channel sample read parameters
        SampleReadInfo* sampleReads = stackalloc SampleReadInfo[16];
        for (int chi = minChan; chi <= maxChan; chi++)
        {
            sampleReads[chi & 15] = SampleReadInfo.Create(
                restart.HuffType[chi],
                restart.HuffLsbs[chi],
                restart.HuffOffset[chi],
                restart.QuantiserStepSize[chi]);
        }

        // Precompute active bypassed LSB matrices
        int* bypassPmi = stackalloc int[16];
        uint* bypassBits = stackalloc uint[16];
        int bypassCount = 0;
        int pmLim = Math.Min(restart.PrimitiveMatrices, 16);
        for (int pmi = 0; pmi < pmLim; pmi++)
        {
            uint bits = syncWord == TrueHdConstants.RestartSyncC
                ? restart.LsbBypassBitCount[pmi]
                : restart.LsbBypassUsed[pmi];
            if (bits != 0)
            {
                bypassPmi[bypassCount] = pmi;
                bypassBits[bypassCount] = bits;
                bypassCount++;
            }
        }

        bool is31Ec = syncWord == TrueHdConstants.RestartSyncC;
        bool checkedBounds = !is31Ec;

        fixed (byte* pBypassBase = block.BypassedLsb)
        fixed (int* pDataBase = block.BlockData)
        fixed (HuffmanEntry* t1 = TrueHdHuffman.Table1)
        fixed (HuffmanEntry* t2 = TrueHdHuffman.Table2)
        fixed (HuffmanEntry* t3 = TrueHdHuffman.Table3)
        {
            // Zero bypassed_lsb rows for this reused block (only 16 * blockSize bytes)
            Unsafe.InitBlockUnaligned(pBypassBase, 0, (uint)(blockSize * 16));

            BitWindow window = reader.CreateWindow();

            for (int blki = 0; blki < blockSize; blki++)
            {
                byte* bypassRow = pBypassBase + (blki << 4);
                ulong bypassedLsbBits = 0;

                if (bypassCount > 0)
                {
                    if (is31Ec)
                    {
                        for (int bi = 0; bi < bypassCount; bi++)
                        {
                            int pmi = bypassPmi[bi];
                            uint cnt = bypassBits[bi];
                            if (cnt <= 8 && window.TryTake(cnt, out ulong bval))
                            {
                                bypassRow[pmi] = (byte)bval;
                            }
                            else
                            {
                                reader.Resume(in window);
                                bypassRow[pmi] = reader.GetByte((int)cnt);
                                window = reader.CreateWindow();
                            }
                            bypassedLsbBits += cnt;
                        }
                    }
                    else
                    {
                        if (window.TryTake((uint)bypassCount, out ulong bval))
                        {
                            for (int bi = 0; bi < bypassCount; bi++)
                            {
                                bypassRow[bypassPmi[bi]] = (byte)((bval >> (bypassCount - 1 - bi)) & 1UL);
                            }
                        }
                        else
                        {
                            reader.Resume(in window);
                            for (int bi = 0; bi < bypassCount; bi++)
                                bypassRow[bypassPmi[bi]] = reader.GetByte(1);
                            window = reader.CreateWindow();
                        }
                        bypassedLsbBits += (ulong)bypassCount;
                    }
                }

                int* dataRow = pDataBase + (blki << 4);

                for (int chi = minChan; chi <= maxChan; chi++)
                {
                    ref SampleReadInfo sr = ref sampleReads[chi & 15];

                    if (sr.Plain && window.TryLoad(out ulong loaded))
                    {
                        ulong word = window.Bits;
                        int code;
                        uint codeLen;
                        if (sr.HuffType == 0)
                        {
                            code = 0;
                            codeLen = 0;
                        }
                        else
                        {
                            HuffmanEntry* tbl = sr.HuffType == 1 ? t1 : (sr.HuffType == 2 ? t2 : t3);
                            HuffmanEntry e = tbl[(int)(word >> 55)];
                            code = e.Symbol;
                            codeLen = e.Length;
                        }

                        uint size = codeLen + sr.LsbsBits;
                        int lsbs = (int)(((word << (int)codeLen) >> 32) >> (int)(32 - sr.LsbsBits));
                        int audioData = (lsbs + (code << (int)sr.LsbsBits) + sr.Bias) << (int)sr.QuantiserStepSize;

                        if (code != TrueHdHuffman.DeepestCode
                            && (!checkedBounds
                                || (audioData >= -(1 << 23) && audioData < (1 << 23)
                                    && size <= 29
                                    && (chi != minChan || size + bypassedLsbBits <= 32))))
                        {
                            window.Consume(loaded, size);
                            dataRow[chi] = audioData;
                            continue;
                        }
                    }

                    // Slow / boundary / deepest-code path
                    reader.Resume(in window);

                    int huffOffset = restart.HuffOffset[chi];
                    int huffType = restart.HuffType[chi];
                    uint huffLsbs = restart.HuffLsbs[chi];
                    uint qStep = restart.QuantiserStepSize[chi];
                    if (qStep > huffLsbs)
                        throw new InvalidDataException("quantiser_step_size > huff_lsbs");

                    uint lsbsBits = huffLsbs - qStep;
                    ulong huffStartPos = reader.Position;
                    int slowAudio;

                    if (huffType != 0)
                    {
                        int huffCode = reader.GetHuffman(huffType);
                        if (huffCode == TrueHdHuffman.DeepestCode)
                        {
                            reader.Seek(-1);
                            _ = reader.GetBit();
                        }
                        int lsbs = lsbsBits > 0 ? (int)reader.GetUInt32((int)lsbsBits) : 0;
                        int shift = (int)lsbsBits + (2 - huffType);
                        slowAudio = lsbs + (huffCode << (int)lsbsBits) - (shift < 0 ? 0 : (1 << shift));
                    }
                    else
                    {
                        int lsbs = lsbsBits > 0 ? (int)reader.GetUInt32((int)lsbsBits) : 0;
                        slowAudio = lsbs - (lsbsBits > 0 ? (1 << (int)(lsbsBits - 1)) : 0);
                    }

                    slowAudio += huffOffset;
                    slowAudio <<= (int)qStep;

                    if (checkedBounds)
                    {
                        ulong huffSize = reader.Position - huffStartPos;
                        if (slowAudio >= (1 << 23) || slowAudio < -(1 << 23))
                            throw new InvalidDataException($"Huffman sample saturation: {slowAudio}");
                        if (huffSize > 29)
                            throw new InvalidDataException($"Huffman sample too long: {huffSize}");
                    }

                    dataRow[chi] = slowAudio;
                    window = reader.CreateWindow();
                }
            }

            reader.Resume(in window);
        }

        if (block.HasBlockDataBits)
        {
            ulong actualBits = reader.Position - blockDataStartPos;
            if (actualBits != block.BlockDataBits)
                throw new InvalidDataException($"block_data_bits mismatch: expected={block.BlockDataBits}, actual={actualBits}");
        }

        if (restart.ErrorProtect)
        {
            block.BlockHeaderCrc = reader.GetByte(8);
        }
    }

    private unsafe void ReadRestartHeader(ref BitSliceReader reader, int ssIdx, ref RestartHeaderData rh)
    {
        ulong startPos = reader.Position;
        rh = default;
        rh.Present = true;
        rh.RestartSyncWord = reader.GetUInt16(14);
        if (rh.RestartSyncWord != TrueHdConstants.RestartSyncA
            && rh.RestartSyncWord != TrueHdConstants.RestartSyncB
            && rh.RestartSyncWord != TrueHdConstants.RestartSyncC)
            throw new InvalidDataException($"Invalid restart_sync_word 0x{rh.RestartSyncWord:X4}");

        rh.OutputTiming = reader.GetUInt16(16);
        rh.MinChan = reader.GetByte(4);
        rh.MaxChan = reader.GetByte(4);
        rh.MaxMatrixChan = reader.GetByte(4);
        rh.DitherShift = reader.GetByte(4);
        rh.DitherSeed = reader.GetUInt32(23);
        rh.MaxShift = reader.GetByte(4);
        rh.MaxLsbs = reader.GetByte(5);
        rh.MaxBits = reader.GetByte(5);
        rh.MaxBitsRepeat = reader.GetByte(5);
        rh.ErrorProtect = reader.GetBit();
        rh.LosslessCheck = reader.GetByte(8);

        if (rh.MinChan > rh.MaxChan + 1)
            throw new InvalidDataException($"Channel range reversed: {rh.MinChan} > {rh.MaxChan + 1}");
        if (rh.RestartSyncWord == TrueHdConstants.RestartSyncA && rh.MaxMatrixChan > 13)
            throw new InvalidDataException($"0x31EA max_matrix_chan {rh.MaxMatrixChan} > 13");
        if (rh.MaxBits != rh.MaxBitsRepeat)
            throw new InvalidDataException($"max_bits mismatch: {rh.MaxBits} != {rh.MaxBitsRepeat}");

        rh.HiresOutputTiming = reader.GetBit();
        reader.Skip(2);

        if ((_flags & 0x2000) != 0)
            rh.HeavyDrcPresent = reader.GetBit();
        else
            reader.Skip(1);

        if (rh.HeavyDrcPresent)
        {
            if (_formatSync != TrueHdConstants.MajorSyncFbb)
            {
                rh.HeavyDrcGainUpdate = reader.GetInt16(9);
                rh.HeavyDrcTimeUpdate = reader.GetByte(3);
            }
        }
        else
        {
            reader.Skip(12);
        }

        ushort perm = 0;
        for (int i = 0; i <= rh.MaxMatrixChan; i++)
        {
            byte ca = reader.GetByte(6);
            if (ca > rh.MaxMatrixChan)
                throw new InvalidDataException($"ch_assign[{i}]={ca} > max_matrix_chan={rh.MaxMatrixChan}");
            ushort bit = (ushort)(1 << ca);
            if ((perm & bit) != 0)
                throw new InvalidDataException($"Duplicate ch_assign {ca}");
            perm |= bit;
            rh.ChAssign[i] = ca;
        }

        ulong len = reader.Position - startPos;
        rh.RestartHeaderCrc = reader.GetByte(8);
        byte calcCrc = reader.Crc8Check(TrueHdCrc.RestartBlockHeader, startPos, len);
        if (calcCrc != rh.RestartHeaderCrc)
            throw new InvalidDataException($"Restart header CRC mismatch: calc=0x{calcCrc:X2}, read=0x{rh.RestartHeaderCrc:X2}");

        ref var ss = ref _ssState[ssIdx];
        ss.Restart.ResetToDefault();
        ss.Restart.RestartSyncWord = rh.RestartSyncWord;
        ss.Restart.MinChan = rh.MinChan;
        ss.Restart.MaxChan = rh.MaxChan;
        ss.Restart.MaxMatrixChan = rh.MaxMatrixChan;
        ss.Restart.MaxShift = (sbyte)rh.MaxShift;
        ss.Restart.MaxLsbs = rh.MaxLsbs;
        ss.Restart.ErrorProtect = rh.ErrorProtect;
        ss.HeavyDrcPresent = rh.HeavyDrcPresent;
    }

    private unsafe void ReadBlockHeader(ref BitSliceReader reader, int ssIdx, BlockHeaderData bh)
    {
        bh.Present = true;
        ref var restart = ref _ssState[ssIdx].Restart;
        sbyte maxShift = restart.MaxShift;

        // Bit 0: Guards
        if ((restart.Guards & (1 << 0)) != 0 && reader.GetBit())
            restart.Guards = reader.GetByte(8);

        byte guards = restart.Guards;

        // Bit 7: BlockSize
        if ((guards & (1 << 7)) != 0 && reader.GetBit())
        {
            int bs = reader.GetUInt16(9);
            if (bs < 8 || bs > 160 || bs > _samplesPerAu)
                throw new InvalidDataException($"Invalid block_size {bs} (samples_per_au={_samplesPerAu})");
            bh.HasBlockSize = true;
            bh.BlockSize = bs;
            restart.BlockSize = bs;
        }

        // Bit 6: Matrixing
        if ((guards & (1 << 6)) != 0 && reader.GetBit())
        {
            ReadMatrixing(ref reader, ssIdx, bh.Matrixing);
        }

        // Bit 5: OutputShift
        if ((guards & (1 << 5)) != 0 && reader.GetBit())
        {
            for (int i = 0; i <= restart.MaxMatrixChan; i++)
            {
                sbyte os = reader.GetSByte(4);
                if (os > maxShift)
                    throw new InvalidDataException($"output_shift[{i}]={os} > max_shift={maxShift}");
                bh.HasOutputShift[i] = true;
                bh.OutputShift[i] = os;
                restart.OutputShift[i] = os;
            }
        }

        // Bit 4: QuantiserStepSize
        if ((guards & (1 << 4)) != 0 && reader.GetBit())
        {
            for (int i = 0; i <= restart.MaxChan; i++)
            {
                uint qs = reader.GetByte(4);
                bh.HasQuantiserStepSize[i] = true;
                bh.QuantiserStepSize[i] = qs;
                restart.QuantiserStepSize[i] = qs;
            }
        }

        // Per-channel params
        for (int chi = restart.MinChan; chi <= restart.MaxChan; chi++)
        {
            if (reader.GetBit())
            {
                ReadChannelParams(ref reader, ssIdx, chi, ref bh.ChannelParams[chi]);
            }
        }
    }

    private unsafe void ReadMatrixing(ref BitSliceReader reader, int ssIdx, MatrixingData m)
    {
        m.Clear();
        m.Present = true;
        ref var restart = ref _ssState[ssIdx].Restart;
        ushort syncWord = restart.RestartSyncWord;
        int maxMatrixChan = restart.MaxMatrixChan;

        if (syncWord == TrueHdConstants.RestartSyncC)
        {
            m.NewMatrix = reader.GetBit();
            if (m.NewMatrix)
            {
                m.NewMatrixConfig = reader.GetBit();
                if (m.NewMatrixConfig)
                {
                    m.PrimitiveMatrices = reader.GetByte(4) + 1;
                    restart.PrimitiveMatrices = m.PrimitiveMatrices;

                    for (int pmi = 0; pmi < restart.PrimitiveMatrices; pmi++)
                    {
                        ref var mat = ref m.Matrices[pmi];
                        mat = default;
                        mat.MatrixCh = reader.GetByte(4);
                        mat.FracBits = reader.GetByte(4);
                        mat.CfShiftCode = (sbyte)(reader.GetByte(3) - 1);
                        mat.LsbBypassBitCount = reader.GetByte(2);
                        mat.DitherScale = reader.GetByte(4);
                        mat.CfMask = reader.GetUInt16(maxMatrixChan + 1);

                        restart.MatrixCh[pmi] = mat.MatrixCh;
                        restart.FracBits[pmi] = mat.FracBits;
                        restart.LsbBypassBitCount[pmi] = mat.LsbBypassBitCount;
                        restart.CfMask[pmi] = mat.CfMask;
                    }
                }

                int pmCount = restart.PrimitiveMatrices;
                for (int pmi = 0; pmi < pmCount; pmi++)
                {
                    ref var mat = ref m.Matrices[pmi];
                    int fracBits = restart.FracBits[pmi];
                    ushort cfMask = restart.CfMask[pmi];

                    for (int chi = 0; chi <= maxMatrixChan; chi++)
                    {
                        mat.MCoeff[chi] = ((cfMask >> chi) & 1) == 0
                            ? 0
                            : reader.GetInt32(fracBits + 2);
                    }
                }
            }

            int pmc = restart.PrimitiveMatrices;
            m.InterpolationUsed = reader.GetBit();
            if (m.InterpolationUsed)
            {
                m.NewDelta = reader.GetBit();
                if (m.NewDelta)
                {
                    m.NewDeltaConfig = reader.GetBit();
                    if (m.NewDeltaConfig)
                    {
                        for (int pmi = 0; pmi < pmc; pmi++)
                        {
                            ref var mat = ref m.Matrices[pmi];
                            mat.DeltaBits = reader.GetByte(4);
                            mat.DeltaPrecision = reader.GetByte(2);
                            restart.DeltaBits[pmi] = mat.DeltaBits;
                        }
                    }

                    for (int pmi = 0; pmi < pmc; pmi++)
                    {
                        ref var mat = ref m.Matrices[pmi];
                        ushort cfMask = restart.CfMask[pmi];
                        int deltaBits = restart.DeltaBits[pmi];
                        for (int chi = 0; chi <= maxMatrixChan; chi++)
                        {
                            mat.DeltaCf[chi] = (deltaBits == 0 || ((cfMask >> chi) & 1) == 0)
                                ? 0
                                : reader.GetInt32(deltaBits + 1);
                        }
                    }
                }
            }
            else
            {
                for (int pmi = 0; pmi < pmc; pmi++)
                {
                    ref var mat = ref m.Matrices[pmi];
                    for (int chi = 0; chi <= maxMatrixChan; chi++)
                        mat.DeltaCf[chi] = 0;
                }
            }
        }
        else
        {
            m.PrimitiveMatrices = reader.GetByte(4);
            restart.PrimitiveMatrices = m.PrimitiveMatrices;
            int lastChan = maxMatrixChan + (syncWord == TrueHdConstants.RestartSyncA ? 2 : 0);

            for (int pmi = 0; pmi < restart.PrimitiveMatrices; pmi++)
            {
                ref var mat = ref m.Matrices[pmi];
                mat = default;
                mat.MatrixCh = reader.GetByte(4);
                mat.FracBits = reader.GetByte(4);
                mat.LsbBypassUsed = reader.GetBit();

                restart.MatrixCh[pmi] = mat.MatrixCh;
                restart.FracBits[pmi] = mat.FracBits;
                restart.LsbBypassUsed[pmi] = mat.LsbBypassUsed ? (byte)1 : (byte)0;

                int coeffBits = mat.FracBits + 2;
                for (int chi = 0; chi <= lastChan; chi++)
                {
                    mat.MCoeff[chi] = reader.GetBit() ? reader.GetInt32(coeffBits) : 0;
                }

                if (syncWord == TrueHdConstants.RestartSyncB)
                    mat.DitherScale = reader.GetByte(4);
            }
        }
    }

    private unsafe void ReadChannelParams(ref BitSliceReader reader, int ssIdx, int chi, ref ChannelParamsData cp)
    {
        cp = default;
        cp.Present = true;
        ref var restart = ref _ssState[ssIdx].Restart;
        byte guards = restart.Guards;

        // Bit 3: CoeffsA
        if ((guards & (1 << 3)) != 0 && reader.GetBit())
            ReadFilterCoeffs(ref reader, isFilterB: false, ref cp.CoeffsA);

        // Bit 2: CoeffsB
        if ((guards & (1 << 2)) != 0 && reader.GetBit())
            ReadFilterCoeffs(ref reader, isFilterB: true, ref cp.CoeffsB);

        if (cp.CoeffsA.Present && cp.CoeffsB.Present)
        {
            if (cp.CoeffsA.Order + cp.CoeffsB.Order > 8)
                throw new InvalidDataException($"Filter order too high: A={cp.CoeffsA.Order} + B={cp.CoeffsB.Order}");
            if (cp.CoeffsA.Order != 0 && cp.CoeffsB.Order != 0 && cp.CoeffsA.CoeffQ != cp.CoeffsB.CoeffQ)
                throw new InvalidDataException($"Filter CoeffQ mismatch on ch {chi}");
        }

        // Bit 1: HuffOffset
        if ((guards & (1 << 1)) != 0 && reader.GetBit())
        {
            int ho = reader.GetInt32(15);
            restart.HuffOffset[chi] = ho;
            cp.HasHuffOffset = true;
            cp.HuffOffset = ho;
        }

        cp.HuffType = reader.GetByte(2);
        cp.HuffLsbs = reader.GetByte(5);

        uint maxHuffLsbs = restart.RestartSyncWord == TrueHdConstants.RestartSyncC ? 31u : 24u;
        restart.HuffType[chi] = cp.HuffType;
        restart.HuffLsbs[chi] = cp.HuffLsbs;
        if (cp.HuffLsbs > maxHuffLsbs)
            throw new InvalidDataException($"huff_lsbs {cp.HuffLsbs} > max {maxHuffLsbs} on ch {chi}");
    }

    private static unsafe void ReadFilterCoeffs(ref BitSliceReader reader, bool isFilterB, ref FilterCoeffsData fc)
    {
        fc = default;
        fc.Present = true;
        fc.Order = reader.GetByte(4);
        if (!isFilterB && fc.Order > 8)
            throw new InvalidDataException($"Filter A order {fc.Order} > 8");
        if (isFilterB && fc.Order > 4)
            throw new InvalidDataException($"Filter B order {fc.Order} > 4");

        if (fc.Order == 0) return;

        fc.CoeffQ = reader.GetByte(4);
        if (fc.CoeffQ < 8) throw new InvalidDataException($"Invalid coeff_q {fc.CoeffQ}");

        fc.CoeffBits = reader.GetByte(5);
        if (fc.CoeffBits == 0 || fc.CoeffBits > 16)
            throw new InvalidDataException($"Invalid coeff_bits {fc.CoeffBits}");

        fc.CoeffShift = reader.GetByte(3);
        if (fc.CoeffShift > 7 || fc.CoeffBits + fc.CoeffShift > 16)
            throw new InvalidDataException($"Invalid coeff_shift {fc.CoeffShift}");

        for (int i = 0; i < fc.Order; i++)
        {
            int c = reader.GetInt32(fc.CoeffBits) << fc.CoeffShift;
            if (c == -32768)
                throw new InvalidDataException("Invalid filter coeff -32768");
            fc.Coeff[i] = c;
        }

        fc.NewStates = reader.GetBit();
        if (fc.NewStates)
        {
            if (!isFilterB)
                throw new InvalidDataException("Filter A new_states not allowed");
            fc.StateBits = reader.GetByte(4);
            fc.StateShift = reader.GetByte(4);
            for (int i = 0; i < fc.Order; i++)
            {
                if (fc.StateBits == 0)
                {
                    fc.State[i] = 0;
                    continue;
                }
                int st = reader.GetInt32(fc.StateBits) << fc.StateShift;
                if (st < -(1 << 23) || st >= (1 << 23))
                    throw new InvalidDataException($"Filter B state out of range: {st}");
                fc.State[i] = st;
            }
        }
    }

    private void ReadExtraData(ref BitSliceReader reader, ulong expectedAuEndPos, TrueHdAccessUnit au)
    {
        byte headerCheckNibble = reader.GetByte(4);
        ushort extraDataLength = reader.GetUInt16(12);

        if (headerCheckNibble == 0 && extraDataLength == 0)
            return; // padding only

        ulong extraDataBits = (ulong)extraDataLength << 4;
        ulong startPos = reader.Position;
        if (startPos > expectedAuEndPos || extraDataBits > expectedAuEndPos - startPos)
            return;

        if ((_flags & 0x1000) == 0)
        {
            // Opaque payload
            reader.Skip(extraDataBits);
            return;
        }

        if (extraDataBits < 16UL)
            return;

        _ = reader.GetByte(4); // evo_frame_reserved
        ushort evoFrameByteLen = reader.GetUInt16(12);
        if (((ulong)evoFrameByteLen << 3) + 24UL > extraDataBits)
            return;

        if (evoFrameByteLen > 0)
        {
            ulong evoStart = reader.Position;
            ulong declaredBits = (ulong)evoFrameByteLen << 3;
            try
            {
                ReadEvoFrame(ref reader, au);
                ulong consumed = reader.Position - evoStart;
                if (consumed > declaredBits)
                {
                    au.HasEvoFrame = false;
                    au.OamdRawCount = 0;
                    return;
                }
                au.HasEvoFrame = true;
            }
            catch (EndOfStreamException)
            {
                au.HasEvoFrame = false;
                au.OamdRawCount = 0;
                return;
            }
        }
    }

    private static void ReadEvoFrame(ref BitSliceReader reader, TrueHdAccessUnit au)
    {
        uint evoVersion = reader.GetUInt32(2);
        if (evoVersion == 3)
            evoVersion += reader.GetVariableBitsMax(2, 16);

        uint keyId = reader.GetUInt32(3);
        if (keyId == 7)
            keyId += reader.GetVariableBitsMax(3, 10);

        while (reader.Available >= 5)
        {
            uint payloadId = reader.GetUInt32(5);
            if (payloadId == 0)
                break;

            // EvoPayloadConfig
            bool hasSmploffst = reader.GetBit();
            uint smploffst = hasSmploffst ? reader.GetVariableBitsMax(11, 2) : 0;

            if (reader.GetBit()) _ = reader.GetVariableBitsMax(11, 2); // duration
            if (reader.GetBit()) _ = reader.GetVariableBitsMax(2, 16); // groupid
            if (reader.GetBit()) _ = reader.GetByte(8);                // codedcdata

            if (!reader.GetBit()) // !discard_unknown_payload
            {
                bool frameAligned = !hasSmploffst && reader.GetBit();
                if (frameAligned)
                {
                    _ = reader.GetBit(); // create_duplicate
                    _ = reader.GetBit(); // remove_duplicate
                }
                if (hasSmploffst || frameAligned)
                {
                    reader.Skip(5); // priority
                    reader.Skip(2); // proc_allowed
                }
            }

            uint payloadBytes = reader.GetVariableBitsMax(8, 4);
            if (payloadId == 11 && au.OamdRawCount < au.OamdRawBuffers.Length)
            {
                var slot = au.OamdRawBuffers[au.OamdRawCount++];
                if (slot.Data.Length < (int)payloadBytes)
                    slot.Data = new byte[payloadBytes];
                slot.Length = (int)payloadBytes;
                slot.SampleOffset = smploffst;
                for (int i = 0; i < (int)payloadBytes; i++)
                    slot.Data[i] = reader.GetByte(8);
            }
            else
            {
                reader.Skip((ulong)payloadBytes << 3);
            }
        }

        // EvoProtection
        byte lenPri = reader.GetByte(2);
        byte lenSec = reader.GetByte(2);
        int priBytes = lenPri == 0 ? 0 : (lenPri == 1 ? 1 : (lenPri == 2 ? 4 : 16));
        int secBytes = lenSec == 0 ? 0 : (lenSec == 1 ? 1 : (lenSec == 2 ? 4 : 16));
        reader.Skip((priBytes + secBytes) << 3);
    }
}
