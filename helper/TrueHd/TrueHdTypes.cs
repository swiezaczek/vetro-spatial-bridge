using System;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace VetroSpatialEngine.Core.TrueHd;

public static class TrueHdConstants
{
    public const uint MajorSyncFba = 0xF8726FBAu;
    public const uint MajorSyncFbb = 0xF8726FBBu;
    public const ushort MajorSyncSignature = 0xB752;

    public const uint BaseSamplingRateCd = 44100;
    public const uint BaseSamplingRateDvd = 48000;
    public const int BaseSamplesPerAu = 40;

    public const int MaxPresentations = 4;
    public const int MaxChannels = 16;
    public const int MaxSamplesPerAu = 160;
    public const int MaxBlocksPerSubstream = 8; // FBA <= 3, FBB <= 5; 8 gives headroom

    public const ushort RestartSyncA = 0x31EA;
    public const ushort RestartSyncB = 0x31EB;
    public const ushort RestartSyncC = 0x31EC;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint SamplesPer75Ms(uint samplingFrequency) => (samplingFrequency * 3u + 39u) / 40u;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint MapSamplingFreq(byte code) => code switch
    {
        <= 2 => BaseSamplingRateDvd << code,
        >= 8 and <= 10 => BaseSamplingRateCd << (code - 8),
        _ => throw new InvalidDataException($"Invalid audio_sampling_frequency code 0x{code:X}")
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SamplesPerAuFromFreq(uint freq) => (int)(freq / BaseSamplingRateCd) * BaseSamplesPerAu;
}

public enum PresentationKind : byte
{
    Invalid = 0,
    Independent = 1,
    CopyOf = 2,
    DownmixOf = 3,
}

public struct PresentationMap
{
    public byte Mask0;
    public byte Mask1;
    public byte Mask2;
    public byte Mask3;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte GetMask(int index) => index switch
    {
        0 => Mask0,
        1 => Mask1,
        2 => Mask2,
        3 => Mask3,
        _ => 0
    };

    public static PresentationMap ForFormatSync(uint formatSync, byte substreamInfo, byte extendedSubstreamInfo)
    {
        if (formatSync == TrueHdConstants.MajorSyncFbb)
            return WithFbbSubstreamInfo(substreamInfo);
        return WithFbaSubstreamInfo(substreamInfo, extendedSubstreamInfo);
    }

    public static PresentationMap WithFbaSubstreamInfo(byte substreamInfo, byte extendedSubstreamInfo)
    {
        byte sixteench = (substreamInfo >> 7) != 0
            ? (byte)(8 | (7 ^ (7 >> (extendedSubstreamInfo & 3))))
            : (byte)0;

        return new PresentationMap
        {
            Mask0 = 1,
            Mask1 = (byte)((substreamInfo >> 2) & 3),
            Mask2 = (byte)((substreamInfo >> 4) & 7),
            Mask3 = sixteench,
        };
    }

    public static PresentationMap WithFbbSubstreamInfo(byte substreamInfo)
    {
        return new PresentationMap
        {
            Mask0 = 1,
            Mask1 = (substreamInfo & 8) != 0 ? (byte)3 : (byte)0,
            Mask2 = 0,
            Mask3 = 0,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int TopSubstream(int index)
    {
        byte mask = GetMask(index);
        if (mask == 0) return -1;
        return 31 - BitOperations.LeadingZeroCount(mask);
    }

    public int PresentationToppedBy(int substream)
    {
        for (int i = 0; i < TrueHdConstants.MaxPresentations; i++)
        {
            if ((GetMask(i) >> substream) == 1)
                return i;
        }
        return -1;
    }

    public int MaxIndependentPresentation()
    {
        for (int ss = TrueHdConstants.MaxPresentations - 1; ss >= 0; ss--)
        {
            if (PresentationToppedBy(ss) >= 0)
                return ss;
        }
        return -1;
    }

    public PresentationKind GetPresentationKind(int index, out int relatedIndex)
    {
        relatedIndex = -1;
        int top = TopSubstream(index);
        if (top < 0) return PresentationKind.Invalid;

        int first = PresentationToppedBy(top);
        if (first >= 0 && first < index)
        {
            relatedIndex = first;
            return PresentationKind.CopyOf;
        }

        for (int i = index + 1; i < TrueHdConstants.MaxPresentations; i++)
        {
            int shifted = GetMask(i) >> top;
            if (shifted > 1 && (shifted & 1) != 0)
            {
                relatedIndex = i;
                return PresentationKind.DownmixOf;
            }
        }
        return PresentationKind.Independent;
    }

    public byte SubstreamMaskForRequired(byte requiredPresentationsMask)
    {
        byte mask = 0;
        for (int i = 0; i < TrueHdConstants.MaxPresentations; i++)
        {
            if (((requiredPresentationsMask >> i) & 1) == 0) continue;
            int idx;
            if (GetPresentationKind(i, out _) == PresentationKind.Invalid)
            {
                int maxSs = MaxIndependentPresentation();
                idx = maxSs >= 0 ? PresentationToppedBy(maxSs) : -1;
            }
            else
            {
                idx = i;
            }
            if (idx >= 0)
                mask |= GetMask(idx);
        }
        return mask;
    }

    public byte EffectivePresentationsMask(byte requiredPresentationsMask)
    {
        byte effective = 0;
        for (int i = 0; i < TrueHdConstants.MaxPresentations; i++)
        {
            if (((requiredPresentationsMask >> i) & 1) == 0) continue;
            int slot = TopSubstream(i);
            if (slot < 0) slot = MaxIndependentPresentation();
            if (slot < 0)
                throw new InvalidDataException("No TrueHD presentation is available");
            effective |= (byte)(1 << slot);
        }
        return effective;
    }
}

public enum ChannelLabel : byte
{
    L = 0,
    R,
    C,
    LFE,
    Ls,
    Rs,
    Tfl,
    Tfr,
    Tsl,
    Tsr,
    Tbl,
    Tbr,
    Lsc,
    Rsc,
    Lb,
    Rb,
    Cb,
    Tc,
    Lsd,
    Rsd,
    Lw,
    Rw,
    Tfc,
    LFE2,
}

public static class ChannelLabelHelper
{
    public static int FillSixCh(byte assignment, Span<ChannelLabel> dst)
    {
        int n = 0;
        if ((assignment & (1 << 0)) != 0) { dst[n++] = ChannelLabel.L; dst[n++] = ChannelLabel.R; }
        if ((assignment & (1 << 1)) != 0) { dst[n++] = ChannelLabel.C; }
        if ((assignment & (1 << 2)) != 0) { dst[n++] = ChannelLabel.LFE; }
        if ((assignment & (1 << 3)) != 0) { dst[n++] = ChannelLabel.Ls; dst[n++] = ChannelLabel.Rs; }
        if ((assignment & (1 << 4)) != 0) { dst[n++] = ChannelLabel.Tfl; dst[n++] = ChannelLabel.Tfr; }
        return n;
    }

    public static int FillEightCh(ushort assignment, ushort flags, Span<ChannelLabel> dst)
    {
        int n = 0;
        if ((flags & 0x800) != 0)
        {
            if ((assignment & (1 << 0)) != 0) { dst[n++] = ChannelLabel.L; dst[n++] = ChannelLabel.R; }
            if ((assignment & (1 << 1)) != 0) { dst[n++] = ChannelLabel.C; }
            if ((assignment & (1 << 2)) != 0) { dst[n++] = ChannelLabel.LFE; }
            if ((assignment & (1 << 3)) != 0) { dst[n++] = ChannelLabel.Ls; dst[n++] = ChannelLabel.Rs; }
            if ((assignment & (1 << 4)) != 0) { dst[n++] = ChannelLabel.Tsl; dst[n++] = ChannelLabel.Tsr; }
            return n;
        }

        if ((assignment & (1 << 0)) != 0) { dst[n++] = ChannelLabel.L; dst[n++] = ChannelLabel.R; }
        if ((assignment & (1 << 1)) != 0) { dst[n++] = ChannelLabel.C; }
        if ((assignment & (1 << 2)) != 0) { dst[n++] = ChannelLabel.LFE; }
        if ((assignment & (1 << 3)) != 0) { dst[n++] = ChannelLabel.Ls; dst[n++] = ChannelLabel.Rs; }
        if ((assignment & (1 << 4)) != 0) { dst[n++] = ChannelLabel.Tfl; dst[n++] = ChannelLabel.Tfr; }
        if ((assignment & (1 << 5)) != 0) { dst[n++] = ChannelLabel.Lsc; dst[n++] = ChannelLabel.Rsc; }
        if ((assignment & (1 << 6)) != 0) { dst[n++] = ChannelLabel.Lb; dst[n++] = ChannelLabel.Rb; }
        if ((assignment & (1 << 7)) != 0) { dst[n++] = ChannelLabel.Cb; }
        if ((assignment & (1 << 8)) != 0) { dst[n++] = ChannelLabel.Tc; }
        if ((assignment & (1 << 9)) != 0) { dst[n++] = ChannelLabel.Lsd; dst[n++] = ChannelLabel.Rsd; }
        if ((assignment & (1 << 10)) != 0) { dst[n++] = ChannelLabel.Lw; dst[n++] = ChannelLabel.Rw; }
        if ((assignment & (1 << 11)) != 0) { dst[n++] = ChannelLabel.Tfc; }
        if ((assignment & (1 << 12)) != 0) { dst[n++] = ChannelLabel.LFE2; }
        return n;
    }

    public static int FillSixteenCh(ushort assignment, Span<ChannelLabel> dst)
    {
        int n = 0;
        if ((assignment & (1 << 0)) != 0) { dst[n++] = ChannelLabel.L; dst[n++] = ChannelLabel.R; }
        if ((assignment & (1 << 1)) != 0) { dst[n++] = ChannelLabel.C; }
        if ((assignment & (1 << 2)) != 0) { dst[n++] = ChannelLabel.LFE; }
        if ((assignment & (1 << 3)) != 0) { dst[n++] = ChannelLabel.Ls; dst[n++] = ChannelLabel.Rs; }
        if ((assignment & (1 << 4)) != 0) { dst[n++] = ChannelLabel.Lb; dst[n++] = ChannelLabel.Rb; }
        if ((assignment & (1 << 5)) != 0) { dst[n++] = ChannelLabel.Tfl; dst[n++] = ChannelLabel.Tfr; }
        if ((assignment & (1 << 6)) != 0) { dst[n++] = ChannelLabel.Tsl; dst[n++] = ChannelLabel.Tsr; }
        if ((assignment & (1 << 7)) != 0) { dst[n++] = ChannelLabel.Tbl; dst[n++] = ChannelLabel.Tbr; }
        if ((assignment & (1 << 8)) != 0) { dst[n++] = ChannelLabel.Lw; dst[n++] = ChannelLabel.Rw; }
        if ((assignment & (1 << 9)) != 0) { dst[n++] = ChannelLabel.LFE2; }
        return n;
    }
}

public struct SmpteTimestamp
{
    public bool Present;
    public ushort Hours;
    public ushort Minutes;
    public ushort Seconds;
    public ushort Frames;
    public ushort Samples;
    public byte FramerateCode;
    public bool Dropframe;

    public static bool TryParse(ReadOnlySpan<byte> buf, out SmpteTimestamp ts)
    {
        ts = default;
        if (buf.Length < 16) return false;
        if (buf[0] != 0x01 || buf[1] != 0x10 || buf[14] != 0x80 || buf[15] != 0x00)
            return false;

        if (!TryBcd16((ushort)((buf[2] << 8) | buf[3]), out ushort h)) return false;
        if (!TryBcd16((ushort)((buf[4] << 8) | buf[5]), out ushort m)) return false;
        if (!TryBcd16((ushort)((buf[6] << 8) | buf[7]), out ushort s)) return false;
        if (!TryBcd16((ushort)((buf[8] << 8) | buf[9]), out ushort f)) return false;

        ushort word7 = (ushort)((buf[12] << 8) | buf[13]);
        ts = new SmpteTimestamp
        {
            Present = true,
            Hours = h,
            Minutes = m,
            Seconds = s,
            Frames = f,
            Samples = (ushort)((buf[10] << 8) | buf[11]),
            FramerateCode = (byte)((word7 >> 2) & 0x0F),
            Dropframe = (word7 & 1) != 0,
        };
        return true;
    }

    private static bool TryBcd16(ushort v, out ushort result)
    {
        uint a = (uint)(v >> 12);
        uint b = (uint)((v >> 8) & 0xF);
        uint c = (uint)((v >> 4) & 0xF);
        uint d = (uint)(v & 0xF);
        if (a > 9 || b > 9 || c > 9 || d > 9)
        {
            result = 0;
            return false;
        }
        result = (ushort)(1000 * a + 100 * b + 10 * c + d);
        return true;
    }
}

public struct FormatInfo
{
    public byte AudioSamplingFrequency1;
    public byte MultiChannelType;
    public byte FbbChannelAssignment;

    public bool SixchMultiChannelType;
    public bool EightchMultiChannelType;
    public byte TwochDecoderChannelModifier;
    public byte SixchDecoderChannelModifier;
    public byte SixchDecoderChannelAssignment;
    public byte EightchDecoderChannelModifier;
    public ushort EightchDecoderChannelAssignment;

    public uint SamplingFrequency1 => TrueHdConstants.MapSamplingFreq(AudioSamplingFrequency1);
    public int SamplesPerAu => TrueHdConstants.SamplesPerAuFromFreq(SamplingFrequency1);
}

public struct ExtraChannelMeaning
{
    public bool Present;
    public byte ExtraChannelMeaningLength;
    public byte SixteenchDialogueNorm;
    public byte SixteenchMixLevel;
    public byte SixteenchChannelCount;
    public bool DynObjectOnly;
    public bool LfePresent;
    public byte SixteenchContentDescription;
    public bool ChanDistribute;
    public bool LfeOnly;
    public ushort SixteenchChannelAssignment;
    public byte SixteenchIsf;
    public byte SixteenchDynamicObjectCount;

    public bool CarriesObjects => DynObjectOnly || (SixteenchContentDescription & 4) != 0;
}

public struct MajorSyncInfo
{
    public bool Present;
    public uint FormatSync;
    public FormatInfo FormatInfo;
    public ushort Signature;
    public ushort Flags;
    public ushort Reserved;
    public bool VariableRate;
    public ushort PeakDataRate;
    public int Substreams;
    public byte ExtendedSubstreamInfo;
    public byte SubstreamInfo;
    public ExtraChannelMeaning ExtraChannelMeaning;
    public ushort MajorSyncInfoCrc;
}

public struct SubstreamDirectory
{
    public bool ExtraSubstreamWord;
    public bool RestartNonexistent;
    public bool CrcPresent;
    public bool Reserved;
    public ushort SubstreamEndPtr;
    public short DrcGainUpdate;
    public byte DrcTimeUpdate;
}

public struct SubstreamTerminator
{
    public bool Present;
    public uint TerminatorA;
    public bool ZeroSamplesIndicated;
    public ushort ZeroSamples;
    public ushort TerminatorB;
}
