using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace VetroSpatialEngine.Core.TrueHd;

/// <summary>
/// Speaker labels in OAMD index order (0..16) with DAMF room coordinates.
/// Matches oamd-0.1.3/src/payload.rs::SpeakerLabels.
/// DAMF axes: X [-1 left..+1 right], Y [+1 front..-1 back], Z [0 ear..+1 ceiling, -1 floor].
/// </summary>
public enum OamdSpeakerLabel : byte
{
    L = 0,
    R = 1,
    C = 2,
    LFE = 3,
    Lss = 4,
    Rss = 5,
    Lrs = 6,
    Rrs = 7,
    Lfh = 8,
    Rfh = 9,
    Lts = 10,
    Rts = 11,
    Lrh = 12,
    Rrh = 13,
    Lw = 14,
    Rw = 15,
    LFE2 = 16,
}

public static class OamdTables
{
    public const int MaxObjectCount = 159;
    public const int MaxObjInfoBlocks = 8;
    public const sbyte GainMinusInfinity = -128;

    public static readonly int[][] StdBedList =
    {
        new[] { 0, 1 },
        new[] { 2 },
        new[] { 3 },
        new[] { 4, 5 },
        new[] { 6, 7 },
        new[] { 8, 9 },
        new[] { 10, 11 },
        new[] { 12, 13 },
        new[] { 14, 15 },
        new[] { 16 },
    };

    public static readonly int[] IsfCountList = { 4, 8, 10, 14, 15, 30, 0, 0 };

    public static readonly ushort[] RampDurationList =
    {
        32, 64, 128, 256, 320, 480, 1000, 1001, 1024, 1600, 1601, 1602, 1920, 2000, 2002, 2048
    };

    public static readonly double[] DepthFactors = { 0.25, 0.5, 1.0, 2.0 };

    public static readonly double[] DistanceFactors =
    {
        1.1, 1.3, 1.6, 2.0, 2.5, 3.2, 4.0, 5.0, 6.3, 7.9, 10.0, 12.6, 15.8, 20.0, 25.1, 50.1
    };

    public static readonly double[] TrimLut =
    {
        6.0, 3.0, 1.5, 0.75, -0.75, -1.5, -3.0, -4.5, -6.0, -7.5, -9.0, -10.5, -12.0, -13.5, -15.0, -36.0
    };

    public static readonly double[] ObjectDivTable = { 0.500755, 0.608529, 0.704833, 1.0 };

    public static readonly double[] ObjectDivCodeTable =
    {
        0.0, 0.0, 0.004026, 0.00716, 0.012731, 0.020173, 0.028485, 0.04021,
        0.050582, 0.063601, 0.079914, 0.100299, 0.125666, 0.140532, 0.157027, 0.175282,
        0.195417, 0.217536, 0.241718, 0.268002, 0.296377, 0.326766, 0.359017, 0.392895,
        0.428081, 0.464184, 0.500755, 0.537316, 0.573389, 0.608529, 0.642346, 0.674524,
        0.704833, 0.733123, 0.75932, 0.783416, 0.805451, 0.825506, 0.843686, 0.860112,
        0.874914, 0.888222, 0.900168, 0.910875, 0.920461, 0.929035, 0.936698, 0.943544,
        0.949656, 0.955112, 0.95998, 0.964322, 0.968195, 0.974729, 0.979923, 0.98405,
        0.98733, 0.989935, 0.992874, 0.994955, 0.996817, 0.99821, 0.998993, 1.0
    };

    public static readonly double[] ExtPrecPos3dLut = { 1.0, 2.0, -1.0, -2.0 };

    public static readonly byte[] DialogMap = { 2, 1, 3, 0 };

    private const float WideY = 42.0f / 62.0f;

    // DAMF coordinates (X: -1..+1 L->R, Y: +1..-1 Front->Back, Z: -1..+1 Floor->Ceiling)
    public static readonly float[] SpeakerPosX =
    {
        -1f, 1f, 0f, -1f, -1f, 1f, -1f, 1f, -1f, 1f, -1f, 1f, -1f, 1f, -1f, 1f, 1f
    };

    public static readonly float[] SpeakerPosY =
    {
        1f, 1f, 1f, 1f, 0f, 0f, -1f, -1f, 1f, 1f, 0f, 0f, -1f, -1f, WideY, WideY, 1f
    };

    public static readonly float[] SpeakerPosZ =
    {
        0f, 0f, 0f, -1f, 0f, 0f, 0f, 0f, 1f, 1f, 1f, 1f, 1f, 1f, 0f, 0f, -1f
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void GetSpeakerDamfPosition(OamdSpeakerLabel label, out float x, out float y, out float z)
    {
        int i = (int)label;
        if ((uint)i >= 17u)
        {
            x = 0f; y = 1f; z = 0f;
            return;
        }
        x = SpeakerPosX[i];
        y = SpeakerPosY[i];
        z = SpeakerPosZ[i];
    }
}

public struct BedAssignmentMask
{
    // Bit i (0..16) corresponds to OamdSpeakerLabel i
    public uint Bits;

    public static BedAssignmentMask FromNonStd(uint value) => new() { Bits = value & 0x1FFFFu };

    public static BedAssignmentMask FromStd(ushort value)
    {
        uint mask = 0;
        for (int i = 0; i < 10; i++)
        {
            if (((value >> i) & 1) != 0)
            {
                int[] group = OamdTables.StdBedList[i];
                for (int k = 0; k < group.Length; k++)
                    mask |= 1u << group[k];
            }
        }
        return new BedAssignmentMask { Bits = mask };
    }

    public static BedAssignmentMask WithLfeOnly() => new() { Bits = 1u << (int)OamdSpeakerLabel.LFE };

    public int CountBeds() => System.Numerics.BitOperations.PopCount(Bits);

    public int FillSpeakerIndices(Span<byte> dst)
    {
        int n = 0;
        for (int i = 0; i < 17; i++)
        {
            if (((Bits >> i) & 1u) != 0)
                dst[n++] = (byte)i;
        }
        return n;
    }
}

public struct OamdBlockUpdateInfo
{
    public byte BlockOffsetFactorBits;
    public byte RampDurationCode;
    public ushort RampDuration;
}

public struct OamdObjectBlock
{
    public bool NotActive;
    public bool InBedOrIsf;

    // Basic info
    public sbyte GainDb; // GAIN_MINUS_INFINITY (-128) means -inf
    public double Priority;

    // Render info (raw OAMD pos3d in [0..1, 0..1, -1..1] before DAMF transform)
    public bool DifferentialPositionSpecified;
    public double RawPosX;
    public double RawPosY;
    public double RawPosZ;

    // Extended precision offsets (from OAElementType.ExtendObject)
    public double ExtPrecX;
    public double ExtPrecY;
    public double ExtPrecZ;

    // Divergence (from OAElementType.ExtendObject)
    public bool HasDivergence;
    public double Divergence;
    public byte DivergenceCode;

    public bool DistanceSpecified;
    public double DistanceFactor; // double.NaN when unspecified, double.PositiveInfinity when at infinity
    public byte ZoneConstraintsIdx;
    public bool EnableElevation;
    public double SizeX;
    public double SizeY;
    public double SizeZ;
    public bool UseScreenRef;
    public double ScreenFactor;
    public double DepthFactor;
    public bool ObjectSnap;

    // Final DAMF coordinates: X [-1..+1] L->R, Y [-1..+1] Back->Front, Z [-1..+1] Floor->Ceiling
    public double DamfX;
    public double DamfY;
    public double DamfZ;

    public static OamdObjectBlock DefaultRender => new()
    {
        GainDb = OamdTables.GainMinusInfinity,
        Priority = 0.0,
        RawPosX = 0.5,
        RawPosY = 0.5,
        RawPosZ = 0.0,
        DistanceFactor = double.NaN,
        EnableElevation = true,
        DepthFactor = 0.25,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ComputeDamfPos()
    {
        double rx = Math.Clamp(RawPosX + ExtPrecX, 0.0, 1.0);
        double ry = Math.Clamp(RawPosY + ExtPrecY, 0.0, 1.0);
        double rz = Math.Clamp(RawPosZ + ExtPrecZ, -1.0, 1.0);
        DamfX = (rx - 0.5) * 2.0;
        DamfY = (0.5 - ry) * 2.0;
        DamfZ = rz;
    }
}

public struct OamdTrimConfig
{
    public bool Present;
    public bool DefaultTrim;
    public bool DisableTrim;
    public bool HasCentre; public double TrimCentre;
    public bool HasSurround; public double TrimSurround;
    public bool HasHeight; public double TrimHeight;
    public bool HasBal3dYTb; public double Bal3dYTb;
    public bool HasBal3dYLis; public double Bal3dYLis;
}

public struct OamdHeadphoneBlock
{
    public byte RenderMode;
    public bool HeadTrackDisable;
}

public struct OamdDownmixRoute
{
    public bool Present;
    public byte Destination;
    public byte GainCode;
}

public struct OamdBedObjectElement
{
    public bool Present;
    public bool IsChannels;
    public byte PresenceMask; // bits 0..5: topFront, topBack, topPair, backPair, wides, lfe
    public bool HasLoRo; public byte LoRoCenter; public byte LoRoSurround;
    public bool HasLtRt; public byte LtRtCenter; public byte LtRtSurround;
    public bool HasPreferredDownmix; public byte PreferredDownmix;
    public bool HasLfeGain; public byte LfeGain;
    public bool CustomDownmix;
    public bool HasWideToFront; public byte WideToFront;
    public bool HasBack4ToBack2; public byte Back4ToBack2;
    public OamdDownmixRoute To71_0, To71_1, To71_2;
    public OamdDownmixRoute To51_0, To51_1, To51_2;
    public bool HasTop4ToTop2; public byte Top4ToTop2;
}

/// <summary>
/// Reusable zero-allocation container for one decoded OAMD payload (full oamd v0.1.3 parity).
/// </summary>
public sealed class OamdPayload
{
    public ulong EvoSampleOffset;
    public byte OamdVersion;
    public int ObjectCount;

    // ProgramAssignment
    public bool BedChanDistribute;
    public int BedInstanceCount;
    public readonly BedAssignmentMask[] BedAssignments = new BedAssignmentMask[10];
    public int NumBedObjects;
    public int NumIsfObjects;
    public int NumDynamicObjects;
    public readonly byte[] BedSpeakerIndices = new byte[170]; // flattened speaker indices across bed instances
    public int TotalBedSpeakerIndices;

    public bool AlternateObjectDataPresent;

    // ObjectElement
    public bool HasObjectElement;
    public int SampleOffset;
    public int NumObjInfoBlocks;
    public readonly OamdBlockUpdateInfo[] BlockUpdateInfo = new OamdBlockUpdateInfo[OamdTables.MaxObjInfoBlocks];
    public bool ReservedDataNotPresent;
    public byte ReservedData;

    // Flat [objectIndex * MaxObjInfoBlocks + blockIndex], sized to capacity (16 initially, grows only if >16 objects)
    public OamdObjectBlock[] Objects = new OamdObjectBlock[16 * OamdTables.MaxObjInfoBlocks];

    // ExtendedObjectElement
    public bool HasExtendedObjectElement;
    public bool HasObjDivBlock;
    public bool HasExtPrecPosBlock;

    // TrimElement
    public bool HasTrimElement;
    public byte WarpMode;
    public byte TrimReserved;
    public byte GlobalTrimMode;
    public readonly OamdTrimConfig[] Trims = new OamdTrimConfig[9];
    public bool DisableTrimPerObj;
    public bool[] DisableTrim = new bool[16];

    // HeadphoneElement
    public bool HasHeadphoneElement;
    public byte HpMode;
    public int HpBlockCount;
    public bool HasHeadphoneData;
    public OamdHeadphoneBlock[] HeadphoneData = new OamdHeadphoneBlock[16 * OamdTables.MaxObjInfoBlocks];

    // ObjectDescriptionElement
    public bool HasObjectDescriptionElement;
    public int DescBlockCount;
    public bool DescPresent;
    public byte DescSubMode;
    public byte[] ObjectDialogIndication = new byte[16 * OamdTables.MaxObjInfoBlocks];

    // BedObjectElement
    public OamdBedObjectElement BedObjectElement;

    public int BedsOrIsfCount => NumBedObjects + NumIsfObjects;

    public void EnsureCapacity(int objectCount)
    {
        int needed = objectCount * OamdTables.MaxObjInfoBlocks;
        if (Objects.Length < needed)
        {
            Objects = new OamdObjectBlock[needed];
            HeadphoneData = new OamdHeadphoneBlock[needed];
            ObjectDialogIndication = new byte[needed];
        }
        if (DisableTrim.Length < objectCount)
        {
            DisableTrim = new bool[objectCount];
        }
    }

    public void Clear()
    {
        EvoSampleOffset = 0;
        OamdVersion = 0;
        ObjectCount = 0;
        BedChanDistribute = false;
        BedInstanceCount = 0;
        NumBedObjects = 0;
        NumIsfObjects = 0;
        NumDynamicObjects = 0;
        TotalBedSpeakerIndices = 0;
        AlternateObjectDataPresent = false;
        HasObjectElement = false;
        SampleOffset = 0;
        NumObjInfoBlocks = 0;
        ReservedDataNotPresent = false;
        ReservedData = 32;
        HasExtendedObjectElement = false;
        HasObjDivBlock = false;
        HasExtPrecPosBlock = false;
        HasTrimElement = false;
        WarpMode = 0;
        TrimReserved = 0;
        GlobalTrimMode = 0;
        Array.Clear(Trims, 0, Trims.Length);
        DisableTrimPerObj = false;
        HasHeadphoneElement = false;
        HpMode = 0;
        HpBlockCount = 0;
        HasHeadphoneData = false;
        HasObjectDescriptionElement = false;
        DescBlockCount = 0;
        DescPresent = false;
        DescSubMode = 0;
        BedObjectElement = default;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref OamdObjectBlock GetObjectBlock(int objectIndex, int blockIndex) =>
        ref Objects[objectIndex * OamdTables.MaxObjInfoBlocks + blockIndex];
}

/// <summary>
/// Zero-allocation parser for Dolby Object Audio Metadata (OAMD) payloads (oamd v0.1.3 parity).
/// </summary>
public static class OamdParser
{
    public static bool TryParse(ReadOnlySpan<byte> bytes, OamdPayload dst)
    {
        if (bytes.IsEmpty)
        {
            dst.Clear();
            return false;
        }
        try
        {
            ParseInto(bytes, dst);
            return true;
        }
        catch (InvalidDataException)
        {
            dst.Clear();
            return false;
        }
        catch (EndOfStreamException)
        {
            dst.Clear();
            return false;
        }
    }

    public static unsafe void ParseInto(ReadOnlySpan<byte> bytes, OamdPayload dst)
    {
        fixed (byte* ptr = bytes)
        {
            ParseInto(ptr, bytes.Length, dst);
        }
    }

    public static unsafe void ParseInto(byte* ptr, int byteLen, OamdPayload dst)
    {
        dst.Clear();
        var reader = new BitSliceReader(ptr, byteLen);

        byte version = reader.GetByte(2);
        if (version == 3)
            version = (byte)(version + reader.GetByte(3));

        if (version != 0)
            throw new InvalidDataException($"Unsupported OAMD version {version}");

        dst.OamdVersion = version;

        int objCountBits = reader.GetByte(5);
        if (objCountBits == 31)
            objCountBits += reader.GetByte(7);

        int objectCount = objCountBits + 1;
        dst.ObjectCount = objectCount;
        dst.EnsureCapacity(objectCount);

        ReadProgramAssignment(ref reader, dst);

        dst.AlternateObjectDataPresent = reader.GetBit();

        int elemCount = reader.GetByte(4);
        if (elemCount == 15)
            elemCount += reader.GetByte(5);

        sbyte* prevObjectGain = stackalloc sbyte[OamdTables.MaxObjInfoBlocks];
        for (int b = 0; b < OamdTables.MaxObjInfoBlocks; b++)
            prevObjectGain[b] = 0;

        for (int e = 0; e < elemCount; e++)
        {
            ReadOaElement(ref reader, dst, prevObjectGain);
        }

        // Compute final DAMF positions (including extended precision offsets if present)
        if (dst.HasObjectElement)
        {
            int nBlocks = dst.NumObjInfoBlocks;
            for (int oi = 0; oi < objectCount; oi++)
            {
                int row = oi * OamdTables.MaxObjInfoBlocks;
                for (int bi = 0; bi < nBlocks; bi++)
                {
                    dst.Objects[row + bi].ComputeDamfPos();
                }
            }
        }
    }

    private static void ReadProgramAssignment(ref BitSliceReader reader, OamdPayload dst)
    {
        if (reader.GetBit()) // b_dyn_object_only_program
        {
            dst.NumDynamicObjects = dst.ObjectCount;
            bool lfePresent = reader.GetBit();
            if (lfePresent)
            {
                dst.BedAssignments[dst.BedInstanceCount++] = BedAssignmentMask.WithLfeOnly();
                dst.NumDynamicObjects -= 1;
            }
        }
        else
        {
            byte contentDesc = reader.GetByte(4);

            if ((contentDesc & 1) != 0)
            {
                dst.BedChanDistribute = reader.GetBit();
                int numBedInstances = reader.GetBit() ? reader.GetByte(3) + 2 : 1;

                for (int i = 0; i < numBedInstances; i++)
                {
                    BedAssignmentMask bed;
                    if (reader.GetBit()) // b_lfe_only
                    {
                        bed = BedAssignmentMask.WithLfeOnly();
                    }
                    else if (reader.GetBit()) // b_standard_chan_assign
                    {
                        bed = BedAssignmentMask.FromStd(reader.GetUInt16(10));
                    }
                    else
                    {
                        bed = BedAssignmentMask.FromNonStd(reader.GetUInt32(17));
                    }

                    if (dst.BedInstanceCount < dst.BedAssignments.Length)
                        dst.BedAssignments[dst.BedInstanceCount++] = bed;
                }
            }

            if ((contentDesc & 2) != 0)
            {
                byte isfIdx = reader.GetByte(3);
                dst.NumIsfObjects = OamdTables.IsfCountList[isfIdx];
            }

            if ((contentDesc & 4) != 0)
            {
                int numDyn = reader.GetByte(5);
                if (numDyn == 31)
                    numDyn += reader.GetByte(7);
                dst.NumDynamicObjects = numDyn + 1;
            }

            if ((contentDesc & 8) != 0)
            {
                uint reservedSizeBits = (reader.GetUInt32(4) + 1u) << 3;
                reader.Skip(reservedSizeBits);
            }
        }

        int totalBeds = 0;
        int flatIdx = 0;
        for (int i = 0; i < dst.BedInstanceCount; i++)
        {
            totalBeds += dst.BedAssignments[i].CountBeds();
            for (int spk = 0; spk < 17; spk++)
            {
                if (((dst.BedAssignments[i].Bits >> spk) & 1u) != 0 && flatIdx < dst.BedSpeakerIndices.Length)
                    dst.BedSpeakerIndices[flatIdx++] = (byte)spk;
            }
        }
        dst.NumBedObjects = totalBeds;
        dst.TotalBedSpeakerIndices = flatIdx;
    }

    private static unsafe void ReadOaElement(ref BitSliceReader reader, OamdPayload dst, sbyte* prevObjectGain)
    {
        byte elemId = reader.GetByte(4);
        ulong sizeBits = ((ulong)reader.GetVariableBitsMax(4, 4) + 1UL) << 3;

        ulong posStart = reader.Position;
        bool truncated = sizeBits > reader.Available;
        ulong posEnd = truncated ? posStart + reader.Available : posStart + sizeBits;
        ulong payloadEnd = reader.ReplaceLimit(posEnd);

        if (dst.AlternateObjectDataPresent)
        {
            _ = reader.GetByte(4); // alternate_object_data_id_idx
        }

        _ = reader.GetBit(); // b_discard_unknown_element

        switch (elemId)
        {
            case 1: // Object
                // Encoders are seen to declare a short size at a seamless branch
                reader.ReplaceLimit(payloadEnd);
                ReadObjectElement(ref reader, dst, prevObjectGain);
                break;

            case 2: // Trim
                ReadTrimElement(ref reader, dst);
                break;

            case 3: // Headphone
                ReadHeadphoneElement(ref reader, dst);
                break;

            case 4: // ObjectDescription
                ReadObjectDescriptionElement(ref reader, dst);
                break;

            case 5: // ExtendObject
                ReadExtendedObjectElement(ref reader, dst);
                break;

            case 6: // BedObject
                if (!truncated && !dst.BedObjectElement.Present)
                {
                    TryReadBedObjectElement(ref reader, dst, posEnd);
                }
                break;

            default:
                break;
        }

        ulong posCur = reader.Position;
        if (posEnd > posCur)
        {
            reader.Skip(posEnd - posCur);
        }
        reader.ReplaceLimit(payloadEnd);
    }

    private static unsafe void ReadObjectElement(ref BitSliceReader reader, OamdPayload dst, sbyte* prevObjectGain)
    {
        byte sampleOffsetCode = reader.GetByte(2);
        int sampleOffset = sampleOffsetCode switch
        {
            0 => 0,
            1 => reader.GetByte(2) switch
            {
                0 => 8,
                1 => 16,
                2 => 18,
                _ => 24,
            },
            2 => reader.GetByte(5),
            _ => throw new InvalidDataException($"Reserved sample_offset_code {sampleOffsetCode}"),
        };

        int numBlocks = reader.GetByte(3) + 1;
        dst.SampleOffset = sampleOffset;
        dst.NumObjInfoBlocks = numBlocks;

        for (int b = 0; b < numBlocks; b++)
        {
            byte bof = reader.GetByte(6);
            byte rdc = reader.GetByte(2);
            ushort ramp = rdc switch
            {
                0 => 0,
                1 => 512,
                2 => 1536,
                _ => reader.GetBit()
                    ? OamdTables.RampDurationList[reader.GetByte(4)]
                    : reader.GetUInt16(11),
            };
            dst.BlockUpdateInfo[b] = new OamdBlockUpdateInfo
            {
                BlockOffsetFactorBits = bof,
                RampDurationCode = rdc,
                RampDuration = ramp,
            };
        }

        dst.ReservedDataNotPresent = reader.GetBit();
        dst.ReservedData = dst.ReservedDataNotPresent ? (byte)32 : reader.GetByte(5);

        int objectCount = dst.ObjectCount;
        int bedsOrIsfCount = dst.BedsOrIsfCount;

        // Clear extended fields before populating object blocks
        OamdObjectBlock prevBasicState = OamdObjectBlock.DefaultRender;
        OamdObjectBlock prevRenderState = OamdObjectBlock.DefaultRender;

        for (int oi = 0; oi < objectCount; oi++)
        {
            int row = oi * OamdTables.MaxObjInfoBlocks;
            for (int bi = 0; bi < numBlocks; bi++)
            {
                bool notActive = reader.GetBit();
                byte basicStatus = notActive
                    ? (byte)0
                    : (bi == 0 ? (byte)1 : reader.GetByte(2));

                OamdObjectBlock cur = OamdObjectBlock.DefaultRender;
                cur.NotActive = notActive;

                if (basicStatus == 0)
                {
                    cur.GainDb = OamdTables.GainMinusInfinity;
                    cur.Priority = 0.0;
                }
                else
                {
                    // Seed from prev (default if bi == 0)
                    if (bi != 0)
                    {
                        cur.GainDb = prevBasicState.GainDb;
                        cur.Priority = prevBasicState.Priority;
                    }
                    if (basicStatus == 1 || basicStatus == 3)
                    {
                        byte bits = basicStatus == 1 ? (byte)3 : reader.GetByte(2);
                        if ((bits & 1) != 0)
                        {
                            sbyte prevGain = oi == 0 ? (sbyte)0 : prevObjectGain[bi];
                            byte gainCode = reader.GetByte(2);
                            cur.GainDb = gainCode switch
                            {
                                0 => 0,
                                1 => OamdTables.GainMinusInfinity,
                                2 => DecodeGainIdx(reader.GetByte(6)),
                                _ => prevGain,
                            };
                        }
                        if ((bits & 2) != 0)
                        {
                            cur.Priority = reader.GetBit() ? 1.0 : reader.GetByte(5) / 32.0;
                        }
                    }
                }

                prevBasicState.GainDb = cur.GainDb;
                prevBasicState.Priority = cur.Priority;
                prevObjectGain[bi] = cur.GainDb;

                bool inBedOrIsf = oi < bedsOrIsfCount;
                cur.InBedOrIsf = inBedOrIsf;

                byte renderStatus = notActive
                    ? (byte)0
                    : (!inBedOrIsf ? (bi == 0 ? (byte)1 : reader.GetByte(2)) : (byte)0);

                if (renderStatus == 0)
                {
                    // DefaultRender already set
                }
                else
                {
                    OamdObjectBlock prevR = bi == 0 ? OamdObjectBlock.DefaultRender : prevRenderState;
                    CopyRenderFields(in prevR, ref cur);

                    if (renderStatus == 1 || renderStatus == 3)
                    {
                        byte rBits = renderStatus == 1 ? (byte)15 : reader.GetByte(4);

                        if ((rBits & 1) != 0)
                        {
                            cur.DifferentialPositionSpecified = bi != 0 && reader.GetBit();
                            double x, y, z;
                            if (cur.DifferentialPositionSpecified)
                            {
                                x = prevR.RawPosX + reader.GetSByte(3) / 62.0;
                                y = prevR.RawPosY + reader.GetSByte(3) / 62.0;
                                z = prevR.RawPosZ + reader.GetSByte(3) / 15.0;
                            }
                            else
                            {
                                x = reader.GetUInt64(6) / 62.0;
                                y = reader.GetUInt64(6) / 62.0;
                                double signZ = reader.GetBit() ? 1.0 : -1.0;
                                z = (reader.GetUInt64(4) / 15.0) * signZ;
                            }
                            cur.RawPosX = Math.Clamp(x, 0.0, 1.0);
                            cur.RawPosY = Math.Clamp(y, 0.0, 1.0);
                            cur.RawPosZ = Math.Clamp(z, -1.0, 1.0);

                            cur.DistanceSpecified = reader.GetBit();
                            if (cur.DistanceSpecified)
                            {
                                cur.DistanceFactor = reader.GetBit()
                                    ? double.PositiveInfinity
                                    : OamdTables.DistanceFactors[reader.GetByte(4)];
                            }
                            else
                            {
                                cur.DistanceFactor = double.NaN;
                            }
                        }

                        if ((rBits & 2) != 0)
                        {
                            byte zc = reader.GetByte(3);
                            cur.ZoneConstraintsIdx = zc == 7 ? (byte)0 : zc;
                            cur.EnableElevation = reader.GetBit();
                        }

                        if ((rBits & 4) != 0)
                        {
                            byte sizeIdx = reader.GetByte(2);
                            if (sizeIdx == 1)
                            {
                                double sz = reader.GetByte(5) / 31.0;
                                cur.SizeX = sz; cur.SizeY = sz; cur.SizeZ = sz;
                            }
                            else if (sizeIdx == 2)
                            {
                                cur.SizeX = reader.GetByte(5) / 31.0;
                                cur.SizeY = reader.GetByte(5) / 31.0;
                                cur.SizeZ = reader.GetByte(5) / 31.0;
                            }
                            else
                            {
                                cur.SizeX = 0.0; cur.SizeY = 0.0; cur.SizeZ = 0.0;
                            }
                        }

                        if ((rBits & 8) != 0)
                        {
                            cur.UseScreenRef = reader.GetBit();
                            if (cur.UseScreenRef)
                            {
                                cur.ScreenFactor = (reader.GetByte(3) + 1) / 8.0;
                                cur.DepthFactor = OamdTables.DepthFactors[reader.GetByte(2)];
                            }
                            else
                            {
                                cur.ScreenFactor = 0.0;
                            }
                        }

                        cur.ObjectSnap = reader.GetBit();
                    }
                }

                prevRenderState = cur;

                if (reader.GetBit()) // b_additional_table_data_exists
                {
                    uint skipBits = (reader.GetUInt32(4) + 1u) << 3;
                    reader.Skip(skipBits);
                }

                dst.Objects[row + bi] = cur;
            }
        }

        dst.HasObjectElement = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static sbyte DecodeGainIdx(byte idx) => idx <= 14 ? (sbyte)(15 - idx) : (sbyte)(14 - idx);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyRenderFields(in OamdObjectBlock src, ref OamdObjectBlock dst)
    {
        dst.DifferentialPositionSpecified = src.DifferentialPositionSpecified;
        dst.RawPosX = src.RawPosX;
        dst.RawPosY = src.RawPosY;
        dst.RawPosZ = src.RawPosZ;
        dst.DistanceSpecified = src.DistanceSpecified;
        dst.DistanceFactor = src.DistanceFactor;
        dst.ZoneConstraintsIdx = src.ZoneConstraintsIdx;
        dst.EnableElevation = src.EnableElevation;
        dst.SizeX = src.SizeX;
        dst.SizeY = src.SizeY;
        dst.SizeZ = src.SizeZ;
        dst.UseScreenRef = src.UseScreenRef;
        dst.ScreenFactor = src.ScreenFactor;
        dst.DepthFactor = src.DepthFactor;
        dst.ObjectSnap = src.ObjectSnap;
    }

    private static void ReadTrimElement(ref BitSliceReader reader, OamdPayload dst)
    {
        dst.HasTrimElement = true;
        dst.WarpMode = reader.GetByte(2);
        dst.TrimReserved = reader.GetByte(2);
        dst.GlobalTrimMode = reader.GetByte(2);

        if (dst.GlobalTrimMode == 2)
        {
            for (int i = 0; i < 9; i++)
            {
                var t = new OamdTrimConfig { Present = true, DefaultTrim = reader.GetBit() };
                if (t.DefaultTrim)
                {
                    dst.Trims[i] = t;
                    continue;
                }
                t.DisableTrim = reader.GetBit();
                if (!t.DisableTrim)
                {
                    byte pres = reader.GetByte(5);
                    if ((pres & 0x01) != 0) { t.HasCentre = true; t.TrimCentre = OamdTables.TrimLut[reader.GetByte(4)]; }
                    if ((pres & 0x02) != 0) { t.HasSurround = true; t.TrimSurround = OamdTables.TrimLut[reader.GetByte(4)]; }
                    if ((pres & 0x04) != 0) { t.HasHeight = true; t.TrimHeight = OamdTables.TrimLut[reader.GetByte(4)]; }
                    if ((pres & 0x08) != 0)
                    {
                        double s = reader.GetBit() ? 1.0 : -1.0;
                        t.HasBal3dYTb = true;
                        t.Bal3dYTb = (reader.GetByte(4) + 1) / 16.0 * s;
                    }
                    if ((pres & 0x10) != 0)
                    {
                        double s = reader.GetBit() ? 1.0 : -1.0;
                        t.HasBal3dYLis = true;
                        t.Bal3dYLis = (reader.GetByte(4) + 1) / 16.0 * s;
                    }
                }
                dst.Trims[i] = t;
            }
        }

        dst.DisableTrimPerObj = reader.GetBit();
        if (dst.DisableTrimPerObj)
        {
            for (int i = 0; i < dst.ObjectCount; i++)
                dst.DisableTrim[i] = reader.GetBit();
        }
    }

    private static void ReadExtendedObjectElement(ref BitSliceReader reader, OamdPayload dst)
    {
        dst.HasExtendedObjectElement = true;
        dst.HasObjDivBlock = reader.GetBit();

        if (!dst.HasObjectElement)
            return;

        int objectCount = dst.ObjectCount;
        int blockCount = dst.NumObjInfoBlocks;

        if (dst.HasObjDivBlock)
        {
            for (int oi = 0; oi < objectCount; oi++)
            {
                int row = oi * OamdTables.MaxObjInfoBlocks;
                for (int bi = 0; bi < blockCount; bi++)
                {
                    ref var obj = ref dst.Objects[row + bi];
                    obj.HasDivergence = false;
                    obj.Divergence = 0.0;
                    obj.DivergenceCode = 0;

                    if (!obj.NotActive && !obj.InBedOrIsf)
                    {
                        obj.HasDivergence = reader.GetBit();
                        if (obj.HasDivergence)
                        {
                            byte mode = reader.GetByte(2);
                            if (mode == 0)
                            {
                                obj.Divergence = OamdTables.ObjectDivTable[reader.GetByte(2)];
                            }
                            else if (mode == 1)
                            {
                                if (bi > 0)
                                {
                                    ref var prev = ref dst.Objects[row + bi - 1];
                                    obj.HasDivergence = prev.HasDivergence;
                                    obj.Divergence = prev.Divergence;
                                    obj.DivergenceCode = prev.DivergenceCode;
                                }
                            }
                            else if (mode == 3)
                            {
                                reader.Skip(6);
                            }
                            else
                            {
                                byte code = reader.GetByte(6);
                                obj.DivergenceCode = code;
                                obj.Divergence = OamdTables.ObjectDivCodeTable[code];
                            }
                        }
                    }
                }
            }
        }

        dst.HasExtPrecPosBlock = reader.GetBit();
        if (dst.HasExtPrecPosBlock)
        {
            for (int oi = 0; oi < objectCount; oi++)
            {
                int row = oi * OamdTables.MaxObjInfoBlocks;
                for (int bi = 0; bi < blockCount; bi++)
                {
                    ref var obj = ref dst.Objects[row + bi];
                    obj.ExtPrecX = 0.0;
                    obj.ExtPrecY = 0.0;
                    obj.ExtPrecZ = 0.0;

                    if (!obj.NotActive && !obj.InBedOrIsf && reader.GetBit())
                    {
                        byte pres = reader.GetByte(3);
                        if ((pres & 1) != 0)
                            obj.ExtPrecX = OamdTables.ExtPrecPos3dLut[reader.GetByte(2)] / 310.0;
                        if ((pres & 2) != 0)
                            obj.ExtPrecY = OamdTables.ExtPrecPos3dLut[reader.GetByte(2)] / 310.0;
                        if ((pres & 4) != 0)
                            obj.ExtPrecZ = OamdTables.ExtPrecPos3dLut[reader.GetByte(2)] / 75.0;
                    }
                }
            }
        }
    }

    private static void ReadHeadphoneElement(ref BitSliceReader reader, OamdPayload dst)
    {
        dst.HasHeadphoneElement = true;
        byte hpMode = reader.GetByte(3);
        int blocks = reader.GetByte(3) + 1;
        dst.HpMode = hpMode;
        dst.HpBlockCount = blocks;

        if (hpMode > 3)
        {
            dst.HasHeadphoneData = false;
            return;
        }

        dst.HasHeadphoneData = true;
        int objects = dst.ObjectCount;

        if (hpMode == 3)
        {
            int isfStart = dst.NumBedObjects;
            int isfEnd = isfStart + dst.NumIsfObjects;
            for (int oi = 0; oi < objects; oi++)
            {
                int row = oi * OamdTables.MaxObjInfoBlocks;
                if (oi > isfStart && oi < isfEnd)
                {
                    int srcRow = isfStart * OamdTables.MaxObjInfoBlocks;
                    for (int bi = 0; bi < blocks; bi++)
                        dst.HeadphoneData[row + bi] = dst.HeadphoneData[srcRow + bi];
                    continue;
                }
                for (int bi = 0; bi < blocks; bi++)
                {
                    byte rm = reader.GetByte(2);
                    if (rm > 2) rm = 2;
                    bool htd = reader.GetBit();
                    dst.HeadphoneData[row + bi] = new OamdHeadphoneBlock { RenderMode = rm, HeadTrackDisable = htd };
                }
            }
            return;
        }

        bool htDisable = hpMode == 0 || reader.GetBit();
        var blk = new OamdHeadphoneBlock { RenderMode = hpMode, HeadTrackDisable = htDisable };
        for (int oi = 0; oi < objects; oi++)
        {
            int row = oi * OamdTables.MaxObjInfoBlocks;
            for (int bi = 0; bi < blocks; bi++)
                dst.HeadphoneData[row + bi] = blk;
        }
    }

    private static void ReadObjectDescriptionElement(ref BitSliceReader reader, OamdPayload dst)
    {
        dst.HasObjectDescriptionElement = true;
        int blocks = reader.GetByte(3) + 1;
        dst.DescBlockCount = blocks;
        dst.DescPresent = reader.GetBit();
        if (!dst.DescPresent) return;

        dst.DescSubMode = reader.GetByte(2);
        int objects = dst.ObjectCount;

        if (dst.DescSubMode == 0)
        {
            for (int oi = 0; oi < objects; oi++)
            {
                int row = oi * OamdTables.MaxObjInfoBlocks;
                for (int bi = 0; bi < blocks; bi++)
                    dst.ObjectDialogIndication[row + bi] = reader.GetBit() ? (byte)1 : (byte)2;
            }
        }
        else if (dst.DescSubMode == 1)
        {
            bool extra = reader.GetBit();
            for (int oi = 0; oi < objects; oi++)
            {
                int row = oi * OamdTables.MaxObjInfoBlocks;
                for (int bi = 0; bi < blocks; bi++)
                {
                    byte code = reader.GetByte(2);
                    if (code == 2 && extra)
                        reader.Skip(5);
                    dst.ObjectDialogIndication[row + bi] = OamdTables.DialogMap[code];
                }
            }
        }
        else
        {
            uint size = reader.GetUInt32(5) + 1u;
            if (reader.GetBit())
                size += reader.GetVariableBitsMax(2, 3);
            for (int oi = 0; oi < objects; oi++)
            {
                int row = oi * OamdTables.MaxObjInfoBlocks;
                for (int bi = 0; bi < blocks; bi++)
                    dst.ObjectDialogIndication[row + bi] = 0;
            }
            reader.Skip(size * 8u);
        }
    }

    private static void TryReadBedObjectElement(ref BitSliceReader reader, OamdPayload dst, ulong posEnd)
    {
        uint mask = 0;
        for (int i = 0; i < dst.BedInstanceCount; i++)
            mask |= dst.BedAssignments[i].Bits;

        byte presMask = 0;
        if ((mask & 0x00300u) != 0) presMask |= 1 << 0; // topFront
        if ((mask & 0x03000u) != 0) presMask |= 1 << 1; // topBack
        if ((mask & 0x00C00u) != 0) presMask |= 1 << 2; // topPair
        if ((mask & 0x000C0u) != 0) presMask |= 1 << 3; // backPair
        if ((mask & 0x0C000u) != 0) presMask |= 1 << 4; // wides
        if ((mask & 0x10008u) != 0) presMask |= 1 << 5; // lfe

        static bool TryRead(ref BitSliceReader r, ulong end, int bits, out byte val)
        {
            if (r.Position + (ulong)bits > end)
            {
                val = 0;
                return false;
            }
            val = r.GetByte(bits);
            return true;
        }

        var elem = new OamdBedObjectElement { Present = true, PresenceMask = presMask };
        if (!TryRead(ref reader, posEnd, 1, out byte b)) return;
        elem.IsChannels = b != 0;
        if (!elem.IsChannels) { dst.BedObjectElement = elem; return; }

        if (!TryRead(ref reader, posEnd, 1, out b)) return;
        if (b != 0)
        {
            if (!TryRead(ref reader, posEnd, 3, out byte c) || !TryRead(ref reader, posEnd, 3, out byte s)) return;
            elem.HasLoRo = true; elem.LoRoCenter = c; elem.LoRoSurround = s;
        }
        if (!TryRead(ref reader, posEnd, 1, out b)) return;
        if (b != 0)
        {
            if (!TryRead(ref reader, posEnd, 3, out byte c) || !TryRead(ref reader, posEnd, 3, out byte s)) return;
            elem.HasLtRt = true; elem.LtRtCenter = c; elem.LtRtSurround = s;
        }
        if (elem.HasLoRo || elem.HasLtRt)
        {
            if (!TryRead(ref reader, posEnd, 2, out byte pd)) return;
            elem.HasPreferredDownmix = true; elem.PreferredDownmix = pd;
        }
        if ((presMask & (1 << 5)) != 0)
        {
            if (!TryRead(ref reader, posEnd, 1, out b)) return;
            if (b != 0)
            {
                if (!TryRead(ref reader, posEnd, 5, out byte lg)) return;
                elem.HasLfeGain = true; elem.LfeGain = lg;
            }
        }
        if (!TryRead(ref reader, posEnd, 1, out b)) return;
        elem.CustomDownmix = b != 0;
        if (!elem.CustomDownmix) { dst.BedObjectElement = elem; return; }

        if ((presMask & (1 << 4)) != 0)
        {
            if (!TryRead(ref reader, posEnd, 1, out b)) return;
            if (b != 0)
            {
                if (!TryRead(ref reader, posEnd, 3, out byte wf)) return;
                elem.HasWideToFront = true; elem.WideToFront = wf;
            }
        }
        if ((presMask & (1 << 3)) != 0)
        {
            if (!TryRead(ref reader, posEnd, 1, out b)) return;
            if (b != 0)
            {
                if (!TryRead(ref reader, posEnd, 3, out byte b4)) return;
                elem.HasBack4ToBack2 = true; elem.Back4ToBack2 = b4;
            }
        }

        // p in [2, 1, 0] for indices i in [0, 1, 2]
        for (int i = 0; i < 3; i++)
        {
            int p = 2 - i;
            if ((presMask & (1 << p)) == 0) continue;

            if (!TryRead(ref reader, posEnd, 1, out b)) return;
            if (b != 0)
            {
                if (!TryRead(ref reader, posEnd, 1, out byte d0)) return;
                byte dest;
                if (d0 != 0) dest = 0;
                else
                {
                    if (!TryRead(ref reader, posEnd, 1, out byte d1)) return;
                    dest = d1 != 0 ? (byte)1 : (byte)2;
                }
                if (!TryRead(ref reader, posEnd, 3, out byte gc)) return;
                var route = new OamdDownmixRoute { Present = true, Destination = dest, GainCode = gc };
                if (i == 0) elem.To71_0 = route; else if (i == 1) elem.To71_1 = route; else elem.To71_2 = route;
            }

            if (!TryRead(ref reader, posEnd, 1, out b)) return;
            if (b != 0)
            {
                if (!TryRead(ref reader, posEnd, 1, out byte d0)) return;
                byte dest = d0 != 0 ? (byte)0 : (byte)1;
                if (!TryRead(ref reader, posEnd, 3, out byte gc)) return;
                var route = new OamdDownmixRoute { Present = true, Destination = dest, GainCode = gc };
                if (i == 0) elem.To51_0 = route; else if (i == 1) elem.To51_1 = route; else elem.To51_2 = route;
            }
        }

        if ((presMask & ((1 << 0) | (1 << 1))) != 0)
        {
            if (!TryRead(ref reader, posEnd, 1, out b)) return;
            if (b != 0)
            {
                if (!TryRead(ref reader, posEnd, 3, out byte t4)) return;
                elem.HasTop4ToTop2 = true; elem.Top4ToTop2 = t4;
            }
        }

        dst.BedObjectElement = elem;
    }
}
