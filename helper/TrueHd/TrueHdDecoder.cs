using System;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace VetroSpatialEngine.Core.TrueHd;

/// <summary>
/// Pre-allocated reusable decoded Access Unit (24-bit PCM samples + typed OAMD payloads).
/// Zero heap allocations in steady-state streaming.
/// </summary>
public sealed class DecodedAccessUnit
{
    public uint SamplingFrequency;
    public int SampleLength;
    public int ChannelCount;
    public int EffectivePresentation;

    // Flat [sample * 16 + channel] signed 24-bit integer PCM (exact match to truehd::DecodedAccessUnit::pcm_data)
    public readonly int[] PcmData = new int[TrueHdConstants.MaxSamplesPerAu * TrueHdConstants.MaxChannels];

    public readonly ChannelLabel[] ChannelLabels = new ChannelLabel[TrueHdConstants.MaxChannels];
    public int ChannelLabelCount;

    public readonly OamdPayload[] OamdPayloads;
    public int OamdCount;

    public bool IsDuplicate;
    public int GapBefore;
    public bool SubstreamInfoChanged;
    public bool MajorSyncPresent;
    public bool MajorSyncCarriesObjects;

    public DecodedAccessUnit()
    {
        OamdPayloads = new OamdPayload[8];
        for (int i = 0; i < OamdPayloads.Length; i++)
            OamdPayloads[i] = new OamdPayload();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetSample(int sampleIdx, int channelIdx) => PcmData[(sampleIdx << 4) + channelIdx];
}

internal sealed class DecoderSubstreamState
{
    public ushort RestartSyncWord;
    public ushort OutputTiming;
    public byte MaxBits;
    public uint OutputBits;
    public int MinChan;
    public int MaxChan;
    public int MaxMatrixChan;
    public uint DitherShift;
    public uint DitherSeed;
    public int LosslessCheckAccum;
    public readonly byte[] ChAssign = new byte[16];

    public int BlockSize = 8;

    public int PrimitiveMatrices;
    public readonly byte[] MatrixCh = new byte[16];
    public readonly byte[] FracBits = new byte[16];
    public readonly sbyte[] CfShiftCode = new sbyte[16];
    public readonly byte[] DitherScale = new byte[16];
    public readonly byte[] DeltaPrecision = new byte[16];
    // Flat [pmi * 16 + chi]
    public readonly int[] DeltaCf = new int[16 * 16];
    public readonly int[] MCoeff = new int[16 * 16];

    public readonly sbyte[] OutputShift = new sbyte[16];
    public readonly uint[] QuantiserStepSize = new uint[16];

    // Flat [filterType(0=A,1=B) * 16 + chi]
    public readonly int[] Order = new int[2 * 16];
    public readonly int[] CoeffQ = new int[2 * 16];
    // Flat [(filterType * 16 + chi) * 8 + tap]
    public readonly int[] Coeff = new int[2 * 16 * 8];
    public readonly int[] CoeffState = new int[2 * 16 * 8];

    public readonly int[] DitherTable = new int[256];
    public int DecodedSampleLen;

    // Flat [sample * 16 + chi]
    public readonly int[] RematrixBuffer = new int[TrueHdConstants.MaxSamplesPerAu * 16];
    public readonly int[] OutputBuffer = new int[TrueHdConstants.MaxSamplesPerAu * 16];
    public int ZeroSamples;

    public readonly ChannelLabel[] ChannelLabels = new ChannelLabel[16];
    public int ChannelLabelCount;

    public void ResetForRestartPreservingLabels()
    {
        RestartSyncWord = 0;
        OutputTiming = 0;
        MaxBits = 0;
        OutputBits = 0;
        MinChan = 0;
        MaxChan = 0;
        MaxMatrixChan = 0;
        DitherShift = 0;
        DitherSeed = 0;
        LosslessCheckAccum = 0;
        Array.Clear(ChAssign, 0, 16);

        BlockSize = 8;
        PrimitiveMatrices = 0;
        Array.Clear(MatrixCh, 0, 16);
        Array.Clear(FracBits, 0, 16);
        Array.Clear(CfShiftCode, 0, 16);
        Array.Clear(DitherScale, 0, 16);
        Array.Clear(DeltaPrecision, 0, 16);
        Array.Clear(DeltaCf, 0, DeltaCf.Length);
        Array.Clear(MCoeff, 0, MCoeff.Length);

        Array.Clear(OutputShift, 0, 16);
        Array.Clear(QuantiserStepSize, 0, 16);

        Array.Clear(Order, 0, Order.Length);
        Array.Clear(CoeffQ, 0, CoeffQ.Length);
        Array.Clear(Coeff, 0, Coeff.Length);
        Array.Clear(CoeffState, 0, CoeffState.Length);

        Array.Clear(DitherTable, 0, DitherTable.Length);
        DecodedSampleLen = 0;
        Array.Clear(RematrixBuffer, 0, RematrixBuffer.Length);
        Array.Clear(OutputBuffer, 0, OutputBuffer.Length);
        ZeroSamples = 0;
    }

    public void ResetAll()
    {
        ResetForRestartPreservingLabels();
        ChannelLabelCount = 0;
    }
}

internal unsafe struct SparseMatrixTerms
{
    public int Count;
    public bool HasDelta;
    public fixed byte Channel[16];
    public fixed int Coeff[16];
    public fixed int Delta[16];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SparseMatrixTerms Build(int* coeff, int* delta, int count, bool withDelta)
    {
        SparseMatrixTerms t = default;
        int n = 0;
        bool hasDelta = false;
        for (int chi = 0; chi < count; chi++)
        {
            int c = coeff[chi];
            int d = withDelta ? delta[chi] : 0;
            if (c != 0 || d != 0)
            {
                t.Channel[n] = (byte)chi;
                t.Coeff[n] = c;
                t.Delta[n] = d;
                if (d != 0) hasDelta = true;
                n++;
            }
        }
        t.Count = n;
        t.HasDelta = hasDelta;
        return t;
    }
}

/// <summary>
/// Zero-allocation unsafe fixed-pointer Dolby TrueHD + 4th substream OAMD decoder.
/// Bit-for-bit identical to upstream truehdd/truehd v0.9.0.
/// </summary>
public sealed class TrueHdDecoder
{
    private bool _valid;
    private ulong _counter;
    private bool _hasValidBranch;
    private bool _hasInvalidBranch;
    private bool _hasDuplicateTiming;
    private int _gapBefore;

    private uint _samplingFrequency;
    private int _samplesPerAu;

    private bool _hasPresentationMap;
    private PresentationMap _presentationMap;
    private int _highestPresentation;
    private byte _effectivePresentationsMask;

    private int _substreams;
    private byte _substreamMask;
    private byte _substreamInfo;
    private byte _extendedSubstreamInfo;
    private bool _substreamInfoChanged;

    private readonly DecoderSubstreamState[] _ssState;
    private readonly int[] _rematrixBuffer = new int[TrueHdConstants.MaxSamplesPerAu * 16];

    public long LosslessCheckMismatches { get; private set; }

    public TrueHdDecoder()
    {
        _ssState = new DecoderSubstreamState[TrueHdConstants.MaxPresentations];
        for (int i = 0; i < _ssState.Length; i++)
            _ssState[i] = new DecoderSubstreamState();
    }

    public void Reset()
    {
        _valid = false;
        _counter = 0;
        _hasValidBranch = false;
        _hasInvalidBranch = false;
        _hasDuplicateTiming = false;
        _gapBefore = 0;
        _samplingFrequency = 0;
        _samplesPerAu = 0;
        _hasPresentationMap = false;
        _presentationMap = default;
        _highestPresentation = 0;
        _effectivePresentationsMask = 0;
        _substreams = 0;
        _substreamMask = 0;
        _substreamInfo = 0;
        _extendedSubstreamInfo = 0;
        _substreamInfoChanged = false;
        LosslessCheckMismatches = 0;
        Array.Clear(_rematrixBuffer, 0, _rematrixBuffer.Length);
        for (int i = 0; i < _ssState.Length; i++)
            _ssState[i].ResetAll();
    }

    public unsafe void DecodePresentationInto(TrueHdAccessUnit au, int requestedPresentation, DecodedAccessUnit dst)
    {
        if ((uint)requestedPresentation >= TrueHdConstants.MaxPresentations)
            throw new ArgumentOutOfRangeException(nameof(requestedPresentation));

        byte reqMask = (byte)(1 << requestedPresentation);
        DecodeAccessUnit(au, reqMask, dst);

        bool ssChanged = _substreamInfoChanged;
        _substreamInfoChanged = false;

        int effIdx = -1;
        for (int i = 0; i < TrueHdConstants.MaxPresentations; i++)
        {
            if (((_effectivePresentationsMask >> i) & 1) != 0)
            {
                effIdx = i;
                break;
            }
        }
        if (effIdx < 0)
            throw new InvalidDataException($"Failed to resolve presentation {requestedPresentation}");

        FillDecodedResult(effIdx, ssChanged, dst);
    }

    private unsafe void DecodeAccessUnit(TrueHdAccessUnit au, byte requiredPresentationsMask, DecodedAccessUnit dst)
    {
        _hasValidBranch = au.HasValidBranch;
        _hasInvalidBranch = au.HasInvalidBranch;

        if (au.MajorSyncInfo.Present)
        {
            ref var ms = ref au.MajorSyncInfo;
            _samplingFrequency = ms.FormatInfo.SamplingFrequency1;
            _samplesPerAu = ms.FormatInfo.SamplesPerAu;

            if (_valid && (_substreams != ms.Substreams
                || _substreamInfo != ms.SubstreamInfo
                || _extendedSubstreamInfo != ms.ExtendedSubstreamInfo))
            {
                _valid = false;
                _substreamInfoChanged = true;
            }

            _substreams = ms.Substreams;
            _substreamInfo = ms.SubstreamInfo;
            _extendedSubstreamInfo = ms.ExtendedSubstreamInfo;
            _presentationMap = PresentationMap.ForFormatSync(ms.FormatSync, ms.SubstreamInfo, ms.ExtendedSubstreamInfo);
            _hasPresentationMap = true;
        }

        dst.MajorSyncPresent = au.MajorSyncInfo.Present;
        dst.MajorSyncCarriesObjects = au.MajorSyncInfo.Present
            && au.MajorSyncInfo.ExtraChannelMeaning.Present
            && au.MajorSyncInfo.ExtraChannelMeaning.CarriesObjects;

        if (!_valid)
        {
            if (!_hasPresentationMap)
                throw new InvalidDataException("Presentation map not initialized");

            _substreamMask = _presentationMap.SubstreamMaskForRequired(requiredPresentationsMask);
            _effectivePresentationsMask = _presentationMap.EffectivePresentationsMask(requiredPresentationsMask);

            _highestPresentation = 0;
            for (int i = TrueHdConstants.MaxPresentations - 1; i >= 0; i--)
            {
                if (((_effectivePresentationsMask >> i) & 1) != 0)
                {
                    _highestPresentation = i;
                    break;
                }
            }
        }

        if (au.MajorSyncInfo.Present)
        {
            for (int i = 0; i < TrueHdConstants.MaxPresentations; i++)
            {
                if (((_effectivePresentationsMask >> i) & 1) != 0)
                {
                    int pres = _presentationMap.PresentationToppedBy(i);
                    if (pres < 0) pres = i;
                    _ssState[i].ChannelLabelCount = au.FillChannelLabels(pres, _ssState[i].ChannelLabels);
                }
            }
        }

        _hasDuplicateTiming = false;
        _gapBefore = 0;
        dst.OamdCount = 0;

        // Parse OAMD payloads for presentation 3 (4th substream Atmos) into pre-allocated slots
        if (((_effectivePresentationsMask >> 3) & 1) != 0 && au.HasEvoFrame && au.OamdRawCount > 0)
        {
            for (int k = 0; k < au.OamdRawCount; k++)
            {
                var raw = au.OamdRawBuffers[k];
                if (dst.OamdCount >= dst.OamdPayloads.Length) break;
                var target = dst.OamdPayloads[dst.OamdCount];
                try
                {
                    OamdParser.ParseInto(new ReadOnlySpan<byte>(raw.Data, 0, raw.Length), target);
                    target.EvoSampleOffset = raw.SampleOffset;
                    dst.OamdCount++;
                }
                catch
                {
                    // Match upstream truehd: unreadable OAMD costs that payload alone, audio still decodes
                }
            }
        }

        for (int ssIdx = 0; ssIdx <= _highestPresentation; ssIdx++)
        {
            if (((_substreamMask >> ssIdx) & 1) == 0)
                continue;

            var seg = au.SubstreamSegments[ssIdx];
            var ss = _ssState[ssIdx];
            ss.DecodedSampleLen = 0;

            for (int bi = 0; bi < seg.BlockCount; bi++)
            {
                var block = seg.Blocks[bi];
                UpdateBlockDecoderState(ssIdx, block);
                DecodeMulti(ssIdx, block);
            }

            ss.ZeroSamples = (seg.Terminator.Present && seg.Terminator.ZeroSamplesIndicated)
                ? seg.Terminator.ZeroSamples
                : 0;
        }

        _valid = true;
        _counter++;
    }

    private unsafe void UpdateBlockDecoderState(int ssIdx, TrueHdBlock block)
    {
        var ss = _ssState[ssIdx];
        if (block.RestartHeader.Present)
        {
            ref var rh = ref block.RestartHeader;

            if (_valid && ((_effectivePresentationsMask >> ssIdx) & 1) != 0)
            {
                bool shouldCheck = ssIdx switch
                {
                    0 => true,
                    1 => (_substreamInfo & 8) != 0 || (_substreamInfo & 0x60) == 0x20,
                    2 => (_substreamInfo & 0x40) != 0,
                    3 => (_substreamInfo >> 7) != 0,
                    _ => false,
                };
                if (shouldCheck)
                {
                    int lc = ss.LosslessCheckAccum;
                    lc ^= lc >> 16;
                    lc ^= lc >> 8;
                    lc &= 0xFF;
                    if (lc != rh.LosslessCheck && !_hasValidBranch && !_hasInvalidBranch)
                        LosslessCheckMismatches++;
                }
            }

            bool opensAu = ss.DecodedSampleLen == 0;
            if (_valid && !_hasDuplicateTiming && opensAu && ss.OutputTiming == rh.OutputTiming)
                _hasDuplicateTiming = true;

            if (_valid && opensAu && !_substreamInfoChanged && _gapBefore == 0)
            {
                ushort ends = unchecked((ushort)(ss.OutputTiming + (ushort)_samplesPerAu));
                int gap = unchecked((ushort)(rh.OutputTiming - ends));
                if (gap != 0 && gap <= (int)TrueHdConstants.SamplesPer75Ms(_samplingFrequency))
                    _gapBefore = gap;
            }

            ss.ResetForRestartPreservingLabels();
            ss.RestartSyncWord = rh.RestartSyncWord;
            ss.OutputTiming = rh.OutputTiming;
            ss.MaxBits = rh.MaxBits;
            ss.MinChan = rh.MinChan;
            ss.MaxChan = rh.MaxChan;
            ss.MaxMatrixChan = rh.MaxMatrixChan;
            ss.DitherShift = rh.DitherShift;
            ss.DitherSeed = rh.DitherSeed;
            for (int c = 0; c < 16; c++)
                ss.ChAssign[c] = rh.ChAssign[c];
        }
        else if (ss.DecodedSampleLen == 0)
        {
            ss.OutputTiming = unchecked((ushort)(ss.OutputTiming + (ushort)_samplesPerAu));
        }

        if (block.BlockHeader.Present)
        {
            var bh = block.BlockHeader;
            if (bh.HasBlockSize)
                ss.BlockSize = bh.BlockSize;

            if (bh.Matrixing.Present)
                UpdateMatrixingState(ss, bh.Matrixing);

            for (int i = 0; i < 16; i++)
            {
                if (bh.HasOutputShift[i]) ss.OutputShift[i] = bh.OutputShift[i];
                if (bh.HasQuantiserStepSize[i]) ss.QuantiserStepSize[i] = bh.QuantiserStepSize[i];
                if (bh.ChannelParams[i].Present)
                {
                    ref var cp = ref bh.ChannelParams[i];
                    if (cp.CoeffsA.Present) ApplyFilterCoeffs(ss, 0, i, ref cp.CoeffsA);
                    if (cp.CoeffsB.Present) ApplyFilterCoeffs(ss, 1, i, ref cp.CoeffsB);
                    if (ss.Order[i] == 0 && ss.Order[16 + i] != 0)
                        ss.CoeffQ[i] = ss.CoeffQ[16 + i];
                }
            }
        }
    }

    private static unsafe void ApplyFilterCoeffs(DecoderSubstreamState ss, int filterIdx, int chi, ref FilterCoeffsData fc)
    {
        int fSlot = (filterIdx << 4) + chi;
        ss.Order[fSlot] = fc.Order;
        if (fc.Order != 0)
        {
            ss.CoeffQ[fSlot] = fc.CoeffQ;
            int tapBase = fSlot << 3;
            for (int t = 0; t < 8; t++)
                ss.Coeff[tapBase + t] = fc.Coeff[t];
            if (fc.NewStates)
            {
                for (int t = 0; t < 8; t++)
                    ss.CoeffState[tapBase + t] = fc.State[t];
            }
        }
    }

    private static unsafe void UpdateMatrixingState(DecoderSubstreamState ss, MatrixingData m)
    {
        ushort syncWord = ss.RestartSyncWord;
        int maxMatrixChan = ss.MaxMatrixChan;

        if (syncWord == TrueHdConstants.RestartSyncC)
        {
            if (m.NewMatrix)
            {
                if (m.NewMatrixConfig)
                {
                    ss.PrimitiveMatrices = m.PrimitiveMatrices;
                    for (int pmi = 0; pmi < ss.PrimitiveMatrices; pmi++)
                    {
                        ref var mat = ref m.Matrices[pmi];
                        ss.MatrixCh[pmi] = mat.MatrixCh;
                        ss.FracBits[pmi] = mat.FracBits;
                        ss.CfShiftCode[pmi] = mat.CfShiftCode;
                        ss.DitherScale[pmi] = mat.DitherScale;
                    }
                }

                int pmc = ss.PrimitiveMatrices;
                for (int pmi = 0; pmi < pmc; pmi++)
                {
                    ref var mat = ref m.Matrices[pmi];
                    int shift = 18 + ss.CfShiftCode[pmi] - ss.FracBits[pmi];
                    int rowBase = pmi << 4;
                    for (int chi = 0; chi <= maxMatrixChan; chi++)
                        ss.MCoeff[rowBase + chi] = mat.MCoeff[chi] << shift;
                }
            }

            int pm = ss.PrimitiveMatrices;
            if (m.InterpolationUsed)
            {
                if (m.NewDelta)
                {
                    if (m.NewDeltaConfig)
                    {
                        for (int pmi = 0; pmi < pm; pmi++)
                            ss.DeltaPrecision[pmi] = m.Matrices[pmi].DeltaPrecision;
                    }

                    for (int pmi = 0; pmi < pm; pmi++)
                    {
                        ref var mat = ref m.Matrices[pmi];
                        int shift = 18 + ss.CfShiftCode[pmi] - ss.FracBits[pmi] - ss.DeltaPrecision[pmi];
                        int rowBase = pmi << 4;
                        for (int chi = 0; chi <= maxMatrixChan; chi++)
                            ss.DeltaCf[rowBase + chi] = mat.DeltaCf[chi] << shift;
                    }
                }
            }
            else
            {
                for (int pmi = 0; pmi < pm; pmi++)
                {
                    int rowBase = pmi << 4;
                    for (int chi = 0; chi <= maxMatrixChan; chi++)
                        ss.DeltaCf[rowBase + chi] = 0;
                }
            }
        }
        else
        {
            ss.PrimitiveMatrices = m.PrimitiveMatrices;
            int lastChan = maxMatrixChan + (syncWord == TrueHdConstants.RestartSyncA ? 2 : 0);
            for (int pmi = 0; pmi < ss.PrimitiveMatrices; pmi++)
            {
                ref var mat = ref m.Matrices[pmi];
                ss.MatrixCh[pmi] = mat.MatrixCh;
                ss.FracBits[pmi] = mat.FracBits;
                int shift = 18 - mat.FracBits;
                int rowBase = pmi << 4;
                for (int chi = 0; chi <= lastChan; chi++)
                    ss.MCoeff[rowBase + chi] = mat.MCoeff[chi] << shift;
                if (syncWord == TrueHdConstants.RestartSyncB)
                    ss.DitherScale[pmi] = mat.DitherScale;
            }
        }
    }

    private unsafe void DecodeMulti(int ssIdx, TrueHdBlock block)
    {
        var ss = _ssState[ssIdx];
        ushort syncWord = ss.RestartSyncWord;
        int minChan = ss.MinChan;
        int maxChan = ss.MaxChan;
        int maxMatrixChan = ss.MaxMatrixChan;
        int blockSize = ss.BlockSize;
        int decodedLen = ss.DecodedSampleLen;
        bool wide = syncWord == TrueHdConstants.RestartSyncC;

        // If block had fewer rows than decoder blockSize, zero the tail rows in-place
        if (block.RowCount < blockSize)
        {
            int missing = blockSize - block.RowCount;
            Array.Clear(block.BlockData, block.RowCount << 4, missing << 4);
            Array.Clear(block.BypassedLsb, block.RowCount << 4, missing << 4);
        }

        // 1. Recorrelation (FIR + IIR prediction filters) — hot loop with fixed pointers & stack history
        fixed (int* pBlockData = block.BlockData)
        fixed (int* pSsRematrix = ss.RematrixBuffer)
        fixed (int* pCoeff = ss.Coeff)
        fixed (int* pCoeffState = ss.CoeffState)
        {
            int* rowsOut = pSsRematrix + (decodedLen << 4);
            for (int chi = minChan; chi <= maxChan; chi++)
            {
                int firOrder = ss.Order[chi];
                int iirOrder = ss.Order[16 + chi];
                int shift = ss.CoeffQ[chi];
                long mask = ~((1L << (int)ss.QuantiserStepSize[chi]) - 1L);

                int* firCoeff = pCoeff + (chi << 3);
                int* iirCoeff = pCoeff + ((16 + chi) << 3);
                int* firHist = pCoeffState + (chi << 3);
                int* iirHist = pCoeffState + ((16 + chi) << 3);

                Recorrelate(
                    firOrder, iirOrder, shift, mask, wide,
                    firCoeff, iirCoeff, firHist, iirHist,
                    pBlockData, rowsOut, blockSize, chi);
            }
        }

        // 2. Lossless Matrixing & Remap (only for effective presentations)
        if (((_effectivePresentationsMask >> ssIdx) & 1) != 0)
        {
            int presForSlot = _presentationMap.PresentationToppedBy(ssIdx);
            byte mergeMask = presForSlot >= 0 ? _presentationMap.GetMask(presForSlot) : (byte)0;

            fixed (int* pRematrixAll = _rematrixBuffer)
            fixed (byte* pBypassed = block.BypassedLsb)
            fixed (int* pMCoeff = ss.MCoeff)
            fixed (int* pDeltaCf = ss.DeltaCf)
            fixed (int* pDitherTable = ss.DitherTable)
            fixed (int* pOutBase = ss.OutputBuffer)
            {
                int* rows = pRematrixAll + (decodedLen << 4);

                // Merge channels from all contributing substreams into shared rematrix buffer
                for (int i = 0; i <= ssIdx; i++)
                {
                    if (((mergeMask >> i) & 1) == 0) continue;
                    var from = _ssState[i];
                    fixed (int* pFromBase = from.RematrixBuffer)
                    {
                        int* fromRows = pFromBase + (decodedLen << 4);
                        for (int chi = from.MinChan; chi <= from.MaxChan; chi++)
                        {
                            for (int b = 0; b < blockSize; b++)
                            {
                                int idx = (b << 4) + chi;
                                rows[idx] = fromRows[idx];
                            }
                        }
                    }
                }

                int pmCount = ss.PrimitiveMatrices;
                int matrixTermsCount = syncWord == TrueHdConstants.RestartSyncA
                    ? maxMatrixChan + 3
                    : maxMatrixChan + 1;

                if (syncWord == TrueHdConstants.RestartSyncA)
                {
                    uint dSeed = ss.DitherSeed;
                    uint dShift = ss.DitherShift;
                    int nCh0 = maxMatrixChan + 1;
                    int nCh1 = maxMatrixChan + 2;
                    for (int b = 0; b < blockSize; b++)
                    {
                        TrueHdDither.Noise31Ea(ref dSeed, dShift, out int n0, out int n1);
                        int* row = rows + (b << 4);
                        row[nCh0] = n0;
                        row[nCh1] = n1;
                    }
                    ss.DitherSeed = dSeed;

                    for (int pmi = 0; pmi < pmCount; pmi++)
                    {
                        int dest = ss.MatrixCh[pmi];
                        int qMask = ~((1 << (int)ss.QuantiserStepSize[dest]) - 1);
                        SparseMatrixTerms terms = SparseMatrixTerms.Build(pMCoeff + (pmi << 4), null, matrixTermsCount, withDelta: false);
                        ApplySteadyMatrix(in terms, rows, pBypassed, blockSize, pmi, dest, qMask, null, 0, 0, 0, 0);
                    }
                }
                else if (syncWord == TrueHdConstants.RestartSyncB)
                {
                    int ditherMask = (int)TrueHdCompat.RoundUpToPowerOf2((uint)_samplesPerAu) - 1;
                    if (decodedLen == 0)
                        TrueHdDither.FillDither31Eb(pDitherTable, ditherMask + 1, ref ss.DitherSeed);

                    for (int pmi = 0; pmi < pmCount; pmi++)
                    {
                        int dest = ss.MatrixCh[pmi];
                        int qMask = ~((1 << (int)ss.QuantiserStepSize[dest]) - 1);
                        SparseMatrixTerms terms = SparseMatrixTerms.Build(pMCoeff + (pmi << 4), null, matrixTermsCount, withDelta: false);
                        byte dScale = ss.DitherScale[pmi];
                        ApplySteadyMatrix(
                            in terms, rows, pBypassed, blockSize, pmi, dest, qMask,
                            dScale != 0 ? pDitherTable : null,
                            ditherMask, pmCount - pmi, decodedLen, dScale != 0 ? 11 + dScale : 0);
                    }
                }
                else if (syncWord == TrueHdConstants.RestartSyncC)
                {
                    int ditherMask = (int)TrueHdCompat.RoundUpToPowerOf2((uint)_samplesPerAu) - 1;
                    if (decodedLen == 0)
                        TrueHdDither.FillDither31Eb(pDitherTable, ditherMask + 1, ref ss.DitherSeed);

                    long samplesPerAuRecipShl2 = ((1L << 16) / _samplesPerAu) << 2;

                    for (int pmi = 0; pmi < pmCount; pmi++)
                    {
                        int dest = ss.MatrixCh[pmi];
                        int qMask = ~((1 << (int)ss.QuantiserStepSize[dest]) - 1);
                        SparseMatrixTerms terms = SparseMatrixTerms.Build(
                            pMCoeff + (pmi << 4), pDeltaCf + (pmi << 4), matrixTermsCount, withDelta: true);
                        byte dScale = ss.DitherScale[pmi];
                        int* dTbl = dScale != 0 ? pDitherTable : null;
                        int dShift = dScale != 0 ? 11 + dScale : 0;
                        int step = pmCount - pmi;

                        if (!terms.HasDelta)
                        {
                            ApplySteadyMatrix(in terms, rows, pBypassed, blockSize, pmi, dest, qMask, dTbl, ditherMask, step, decodedLen, dShift);
                        }
                        else
                        {
                            ApplyDeltaMatrix(in terms, rows, pBypassed, blockSize, pmi, dest, qMask, dTbl, ditherMask, step, decodedLen, dShift, samplesPerAuRecipShl2);
                        }
                    }

                    if (decodedLen + blockSize == _samplesPerAu)
                    {
                        for (int pmi = 0; pmi < pmCount; pmi++)
                        {
                            int rowOff = pmi << 4;
                            for (int chi = 0; chi <= maxMatrixChan; chi++)
                                pMCoeff[rowOff + chi] += pDeltaCf[rowOff + chi];
                        }
                    }
                }

                // 3. Channel remap, output shift & lossless check accumulation
                int* outRows = pOutBase + (decodedLen << 4);
                if (decodedLen == 0)
                    ss.OutputBits = 0;

                int losslessCheckData = 0;
                uint outputBits = 0;

                for (int chi = 0; chi <= maxMatrixChan; chi++)
                {
                    int dstCh = ss.ChAssign[chi];
                    int oShift = ss.OutputShift[chi];
                    int lcShift = chi & 7;

                    if (oShift == 0)
                    {
                        for (int b = 0; b < blockSize; b++)
                        {
                            int off = b << 4;
                            int v = rows[off + chi];
                            outRows[off + dstCh] = v;
                            losslessCheckData ^= (v & 0xFFFFFF) << lcShift;
                            outputBits |= (uint)(v ^ (v >> 31));
                        }
                    }
                    else if (oShift < 0)
                    {
                        int rs = -oShift;
                        for (int b = 0; b < blockSize; b++)
                        {
                            int off = b << 4;
                            int v = rows[off + chi] >> rs;
                            outRows[off + dstCh] = v;
                            losslessCheckData ^= (v & 0xFFFFFF) << lcShift;
                            outputBits |= (uint)(v ^ (v >> 31));
                        }
                    }
                    else
                    {
                        for (int b = 0; b < blockSize; b++)
                        {
                            int off = b << 4;
                            int v = rows[off + chi] << oShift;
                            outRows[off + dstCh] = v;
                            losslessCheckData ^= (v & 0xFFFFFF) << lcShift;
                            outputBits |= (uint)(v ^ (v >> 31));
                        }
                    }
                }

                ss.OutputBits |= outputBits;
                ss.LosslessCheckAccum ^= losslessCheckData;
            }
        }

        ss.DecodedSampleLen += blockSize;
    }

    /// <summary>
    /// Specialized zero-alloc recorrelator with unrolled FIR (0..8) and IIR (0..4) taps.
    /// ARMv7 RyuJIT scalar code benefits dramatically from avoiding inner tap loops and bounds checks.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Recorrelate(
        int firOrder, int iirOrder, int shift, long mask, bool wide,
        int* firCoeff, int* iirCoeff, int* firHist, int* iirHist,
        int* blockData, int* rowsOut, int blockSize, int chi)
    {
        const int StateBase = TrueHdConstants.MaxSamplesPerAu;
        long maxVal = wide ? (1L << 31) : (1L << 23);
        long minVal = -maxVal;

        int* firStates = stackalloc int[StateBase + 8];
        int* iirStates = stackalloc int[StateBase + 8];

        for (int t = 0; t < 8; t++)
        {
            firStates[StateBase + t] = firHist[t];
            iirStates[StateBase + t] = iirHist[t];
        }

        // Load active coefficients into locals so RyuJIT keeps them in registers
        int f0 = firOrder > 0 ? firCoeff[0] : 0;
        int f1 = firOrder > 1 ? firCoeff[1] : 0;
        int f2 = firOrder > 2 ? firCoeff[2] : 0;
        int f3 = firOrder > 3 ? firCoeff[3] : 0;
        int f4 = firOrder > 4 ? firCoeff[4] : 0;
        int f5 = firOrder > 5 ? firCoeff[5] : 0;
        int f6 = firOrder > 6 ? firCoeff[6] : 0;
        int f7 = firOrder > 7 ? firCoeff[7] : 0;

        int g0 = iirOrder > 0 ? iirCoeff[0] : 0;
        int g1 = iirOrder > 1 ? iirCoeff[1] : 0;
        int g2 = iirOrder > 2 ? iirCoeff[2] : 0;
        int g3 = iirOrder > 3 ? iirCoeff[3] : 0;

        if (iirOrder == 0)
        {
            // Fast path: pure FIR (overwhelming majority of TrueHD channels)
            for (int blki = 0; blki < blockSize; blki++)
            {
                int rowOff = (blki << 4) + chi;
                long audio = blockData[rowOff];
                int sb = StateBase - blki;
                int* fs = firStates + sb;

                long acc = firOrder switch
                {
                    0 => 0L,
                    1 => (long)f0 * fs[0],
                    2 => (long)f0 * fs[0] + (long)f1 * fs[1],
                    3 => (long)f0 * fs[0] + (long)f1 * fs[1] + (long)f2 * fs[2],
                    4 => (long)f0 * fs[0] + (long)f1 * fs[1] + (long)f2 * fs[2] + (long)f3 * fs[3],
                    5 => (long)f0 * fs[0] + (long)f1 * fs[1] + (long)f2 * fs[2] + (long)f3 * fs[3]
                       + (long)f4 * fs[4],
                    6 => (long)f0 * fs[0] + (long)f1 * fs[1] + (long)f2 * fs[2] + (long)f3 * fs[3]
                       + (long)f4 * fs[4] + (long)f5 * fs[5],
                    7 => (long)f0 * fs[0] + (long)f1 * fs[1] + (long)f2 * fs[2] + (long)f3 * fs[3]
                       + (long)f4 * fs[4] + (long)f5 * fs[5] + (long)f6 * fs[6],
                    _ => (long)f0 * fs[0] + (long)f1 * fs[1] + (long)f2 * fs[2] + (long)f3 * fs[3]
                       + (long)f4 * fs[4] + (long)f5 * fs[5] + (long)f6 * fs[6] + (long)f7 * fs[7],
                };

                long pred = acc >> shift;
                long firState = audio + (pred & mask);
                long iirState = firState - pred;

                if (firState >= maxVal || firState < minVal || iirState >= maxVal || iirState < minVal)
                    ThrowSaturation(firState, iirState, wide);

                firStates[sb - 1] = (int)firState;
                iirStates[sb - 1] = (int)iirState;
                rowsOut[rowOff] = (int)firState;
            }
        }
        else
        {
            for (int blki = 0; blki < blockSize; blki++)
            {
                int rowOff = (blki << 4) + chi;
                long audio = blockData[rowOff];
                int sb = StateBase - blki;
                int* fs = firStates + sb;
                int* gs = iirStates + sb;

                long acc = 0;
                for (int t = 0; t < firOrder; t++)
                    acc += (long)firCoeff[t] * fs[t];

                acc += iirOrder switch
                {
                    1 => (long)g0 * gs[0],
                    2 => (long)g0 * gs[0] + (long)g1 * gs[1],
                    3 => (long)g0 * gs[0] + (long)g1 * gs[1] + (long)g2 * gs[2],
                    _ => (long)g0 * gs[0] + (long)g1 * gs[1] + (long)g2 * gs[2] + (long)g3 * gs[3],
                };

                long pred = acc >> shift;
                long firState = audio + (pred & mask);
                long iirState = firState - pred;

                if (firState >= maxVal || firState < minVal || iirState >= maxVal || iirState < minVal)
                    ThrowSaturation(firState, iirState, wide);

                firStates[sb - 1] = (int)firState;
                iirStates[sb - 1] = (int)iirState;
                rowsOut[rowOff] = (int)firState;
            }
        }

        int finalBase = StateBase - blockSize;
        for (int t = 0; t < 8; t++)
        {
            firHist[t] = firStates[finalBase + t];
            iirHist[t] = iirStates[finalBase + t];
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowSaturation(long firState, long iirState, bool wide) =>
        throw new InvalidDataException($"Recorrelator saturation (wide={wide}): fir={firState}, iir={iirState}");

    private static unsafe void ApplySteadyMatrix(
        in SparseMatrixTerms terms,
        int* rows,
        byte* bypassedLsb,
        int blockSize,
        int pmi,
        int dest,
        int mask,
        int* ditherTable,
        int ditherMask,
        int ditherStep,
        int decodedLen,
        int ditherShift)
    {
        int n = terms.Count;
        fixed (byte* chPtr = terms.Channel)
        fixed (int* cfPtr = terms.Coeff)
        {
            if (ditherTable == null)
            {
                switch (n)
                {
                    case 0:
                        for (int b = 0; b < blockSize; b++)
                            rows[(b << 4) + dest] = bypassedLsb[(b << 4) + pmi];
                        return;
                    case 1:
                    {
                        int c0 = chPtr[0] & 15; long k0 = cfPtr[0];
                        for (int b = 0; b < blockSize; b++)
                        {
                            int off = b << 4;
                            long acc = k0 * rows[off + c0];
                            rows[off + dest] = (((int)(acc >> 18)) & mask) + bypassedLsb[off + pmi];
                        }
                        return;
                    }
                    case 2:
                    {
                        int c0 = chPtr[0] & 15, c1 = chPtr[1] & 15;
                        long k0 = cfPtr[0], k1 = cfPtr[1];
                        for (int b = 0; b < blockSize; b++)
                        {
                            int off = b << 4;
                            long acc = k0 * rows[off + c0] + k1 * rows[off + c1];
                            rows[off + dest] = (((int)(acc >> 18)) & mask) + bypassedLsb[off + pmi];
                        }
                        return;
                    }
                    case 3:
                    {
                        int c0 = chPtr[0] & 15, c1 = chPtr[1] & 15, c2 = chPtr[2] & 15;
                        long k0 = cfPtr[0], k1 = cfPtr[1], k2 = cfPtr[2];
                        for (int b = 0; b < blockSize; b++)
                        {
                            int off = b << 4;
                            long acc = k0 * rows[off + c0] + k1 * rows[off + c1] + k2 * rows[off + c2];
                            rows[off + dest] = (((int)(acc >> 18)) & mask) + bypassedLsb[off + pmi];
                        }
                        return;
                    }
                    case 4:
                    {
                        int c0 = chPtr[0] & 15, c1 = chPtr[1] & 15, c2 = chPtr[2] & 15, c3 = chPtr[3] & 15;
                        long k0 = cfPtr[0], k1 = cfPtr[1], k2 = cfPtr[2], k3 = cfPtr[3];
                        for (int b = 0; b < blockSize; b++)
                        {
                            int off = b << 4;
                            long acc = k0 * rows[off + c0] + k1 * rows[off + c1] + k2 * rows[off + c2] + k3 * rows[off + c3];
                            rows[off + dest] = (((int)(acc >> 18)) & mask) + bypassedLsb[off + pmi];
                        }
                        return;
                    }
                    default:
                        for (int b = 0; b < blockSize; b++)
                        {
                            int off = b << 4;
                            int* row = rows + off;
                            long acc = 0;
                            for (int i = 0; i < n; i++)
                                acc += (long)cfPtr[i] * row[chPtr[i] & 15];
                            row[dest] = (((int)(acc >> 18)) & mask) + bypassedLsb[off + pmi];
                        }
                        return;
                }
            }
            else
            {
                for (int b = 0; b < blockSize; b++)
                {
                    int off = b << 4;
                    int* row = rows + off;
                    long acc = 0;
                    for (int i = 0; i < n; i++)
                        acc += (long)cfPtr[i] * row[chPtr[i] & 15];

                    int blkiAbs = b + decodedLen;
                    int dIdx = ditherStep * (2 * blkiAbs + 1) + blkiAbs;
                    acc += ((long)ditherTable[dIdx & ditherMask]) << ditherShift;
                    row[dest] = (((int)(acc >> 18)) & mask) + bypassedLsb[off + pmi];
                }
            }
        }
    }

    private static unsafe void ApplyDeltaMatrix(
        in SparseMatrixTerms terms,
        int* rows,
        byte* bypassedLsb,
        int blockSize,
        int pmi,
        int dest,
        int mask,
        int* ditherTable,
        int ditherMask,
        int ditherStep,
        int decodedLen,
        int ditherShift,
        long samplesPerAuRecipShl2)
    {
        int n = terms.Count;
        fixed (byte* chPtr = terms.Channel)
        fixed (int* cfPtr = terms.Coeff)
        fixed (int* dlPtr = terms.Delta)
        {
            for (int b = 0; b < blockSize; b++)
            {
                int off = b << 4;
                int* row = rows + off;
                long acc = 0;
                long accDelta = 0;
                for (int i = 0; i < n; i++)
                {
                    long sample = row[chPtr[i] & 15];
                    acc += (long)cfPtr[i] * sample;
                    accDelta += (long)dlPtr[i] * sample;
                }

                long blkiAbs = b + decodedLen;
                if (ditherTable != null)
                {
                    int dIdx = ditherStep * (2 * (int)blkiAbs + 1) + (int)blkiAbs;
                    acc += ((long)ditherTable[dIdx & ditherMask]) << ditherShift;
                }

                acc += (accDelta >> 18) * blkiAbs * samplesPerAuRecipShl2;
                row[dest] = (((int)(acc >> 18)) & mask) + bypassedLsb[off + pmi];
            }
        }
    }

    private unsafe void FillDecodedResult(int effIdx, bool substreamInfoChanged, DecodedAccessUnit dst)
    {
        var ss = _ssState[effIdx];
        dst.EffectivePresentation = effIdx;
        dst.SamplingFrequency = _samplingFrequency;
        int validSamples = _samplesPerAu - ss.ZeroSamples;
        dst.SampleLength = validSamples > 0 ? validSamples : 0;
        dst.ChannelCount = ss.MaxMatrixChan + 1;

        dst.ChannelLabelCount = ss.ChannelLabelCount;
        for (int i = 0; i < ss.ChannelLabelCount; i++)
            dst.ChannelLabels[i] = ss.ChannelLabels[i];

        int rowsToCopy = Math.Min(_samplesPerAu, TrueHdConstants.MaxSamplesPerAu);
        Buffer.BlockCopy(ss.OutputBuffer, 0, dst.PcmData, 0, rowsToCopy * 16 * sizeof(int));

        if (effIdx != 3 || ((_effectivePresentationsMask >> 3) & 1) == 0)
            dst.OamdCount = 0;

        dst.IsDuplicate = _hasDuplicateTiming;
        dst.GapBefore = _gapBefore;
        dst.SubstreamInfoChanged = substreamInfoChanged;
    }
}
