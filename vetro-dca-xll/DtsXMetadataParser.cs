// SPDX-License-Identifier: LGPL-2.1-or-later
// Zero-allocation port of harletty-bridge/dca/src/dcadec/xmeta.rs:
// Parses Standard (0x02000850 Type-2) and Alternate (0xF14000D0/D1/D3/D4 Type-241 + Type-3)
// DTS:X extension metadata and builds per-frame Q15 / float-ramp FoldPlans.

using System;
using System.Runtime.CompilerServices;

namespace VetroDcaXll
{
    public enum DtsXHeightSpeaker : byte
    {
        TopFrontLeft = 0,
        TopFrontRight = 1,
        TopBackLeft = 2,
        TopBackRight = 3
    }

    public struct SphericalPosition
    {
        public short AzimuthHalfDegrees;
        public short ElevationHalfDegrees;
        public byte Distance64ths;

        public double AzimuthDegrees => AzimuthHalfDegrees * 0.5;
        public double ElevationDegrees => ElevationHalfDegrees * 0.5;
        public double Distance => Distance64ths / 64.0;

        public static SphericalPosition FromCodes(uint azimuth, uint elevation, uint distance)
        {
            short az;
            if (azimuth == 47u) az = -220;
            else if (azimuth == 193u) az = 220;
            else
            {
                int v = 3 * (int)azimuth - 360;
                az = (short)(v > 357 ? 357 : v);
            }
            int elv = 3 * ((int)elevation - 60);
            short el = (short)(elv > 180 ? 180 : elv);
            byte dist = distance == 0u ? (byte)0 : (byte)(distance + 1u);
            return new SphericalPosition
            {
                AzimuthHalfDegrees = az,
                ElevationHalfDegrees = el,
                Distance64ths = dist
            };
        }

        public void ToAdmCartesian(out double x, out double y, out double z)
        {
            double az = AzimuthDegrees * (Math.PI / 180.0);
            double el = ElevationDegrees * (Math.PI / 180.0);
            double d = Distance;
            double h = d * Math.Cos(el);
            x = h * Math.Sin(az);
            y = h * Math.Cos(az);
            z = d * Math.Sin(el);
        }
    }

    public unsafe struct SourceMetadata
    {
        public bool Present;
        public bool IsObject;
        public DtsXHeightSpeaker HeightSpeaker;
        public SphericalPosition Position;
        public bool CentreHeightAlternative;
        public bool FoldKnown;
        public fixed float FoldGains[8];
    }

    public sealed class XMetadata
    {
        public const int MaxSources = 9;
        public const int ReferenceChannels = 8;
        public const int FoldSpeakers = 16;

        public DtsXProfile Profile;
        public int SourceCount;
        public int ReferenceCount;
        public readonly byte[] ReferenceSpeakers = new byte[ReferenceChannels];
        public readonly SourceMetadata[] Sources = new SourceMetadata[MaxSources];
        public ushort RenderedMask;
        public ushort DirectMask;

        public void Clear()
        {
            Profile = DtsXProfile.None;
            SourceCount = 0;
            ReferenceCount = 0;
            RenderedMask = 0;
            DirectMask = 0;
            for (int i = 0; i < MaxSources; i++) Sources[i] = default;
            for (int i = 0; i < ReferenceChannels; i++) ReferenceSpeakers[i] = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool FoldIsRendered(int feed) => feed >= 0 && feed < SourceCount && (RenderedMask & (1 << feed)) != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool FoldIsDirect(int feed) => FoldIsRendered(feed) && (DirectMask & (1 << feed)) != 0;

        public void MarkRendered(int feed, bool direct)
        {
            if (feed < 0 || feed >= MaxSources) return;
            RenderedMask |= (ushort)(1 << feed);
            if (direct) DirectMask |= (ushort)(1 << feed);
            else DirectMask &= (ushort)~(1 << feed);
        }
    }

    /// <summary>
    /// Pre-allocated per-frame subtraction table (zero heap allocations per frame).
    /// Supports bit-exact Q15 integer unfold for stated folds and linear float ramping for mode-0 VBAP folds.
    /// </summary>
    public sealed unsafe class FoldPlan
    {
        public const int MaxSources = XMetadata.MaxSources;
        public const int FoldSpeakers = XMetadata.FoldSpeakers;
        private const float Q15One = 32768.0f;
        private const float MaxQ15Step = 65536.0f;

        // Flat [speaker * MaxSources + feed]
        public readonly float[] Gains = new float[FoldSpeakers * MaxSources];
        public readonly int[] Q15Steps = new int[FoldSpeakers * MaxSources];
        public readonly float[] Slope = new float[FoldSpeakers * MaxSources];
        public readonly ushort[] Used = new ushort[FoldSpeakers];
        public readonly ushort[] Q15Mask = new ushort[FoldSpeakers];
        public ushort UnknownMask;
        public int SourceCount;

        public void ResetAllUnknown(int sourceCount)
        {
            int count = sourceCount < 0 ? 0 : (sourceCount > MaxSources ? MaxSources : sourceCount);
            SourceCount = count;
            Array.Clear(Gains, 0, Gains.Length);
            Array.Clear(Q15Steps, 0, Q15Steps.Length);
            Array.Clear(Slope, 0, Slope.Length);
            Array.Clear(Used, 0, Used.Length);
            Array.Clear(Q15Mask, 0, Q15Mask.Length);
            UnknownMask = count == 0 ? (ushort)0 : (ushort)((1 << count) - 1);
        }

        public bool HasUnknown => UnknownMask != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool SourceIsKnown(int feed) => feed >= 0 && feed < SourceCount && (UnknownMask & (1 << feed)) == 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Touches(int speaker) => (uint)speaker < FoldSpeakers && Used[speaker] != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float GetGain(int speaker, int feed)
        {
            if ((uint)speaker >= FoldSpeakers || (uint)feed >= (uint)SourceCount) return 0f;
            return (Used[speaker] & (1 << feed)) != 0 ? Gains[speaker * MaxSources + feed] : 0f;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int GetQ15Step(int speaker, int feed)
        {
            if ((uint)speaker >= FoldSpeakers || (uint)feed >= (uint)SourceCount) return 0;
            return (Q15Mask[speaker] & (1 << feed)) != 0 ? Q15Steps[speaker * MaxSources + feed] : 0;
        }

        public void SetStated(int speaker, int feed, float gain)
        {
            if ((uint)speaker >= FoldSpeakers || (uint)feed >= (uint)SourceCount) return;
            int idx = speaker * MaxSources + feed;
            float step = MathF.Round(gain * Q15One);
            if (MathF.Abs(step) <= MaxQ15Step)
            {
                Q15Steps[idx] = (int)step;
                Gains[idx] = step / Q15One;
                Q15Mask[speaker] |= (ushort)(1 << feed);
            }
            else
            {
                Q15Steps[idx] = 0;
                Gains[idx] = gain;
                Q15Mask[speaker] &= (ushort)~(1 << feed);
            }
            Slope[idx] = 0f;
            Used[speaker] |= (ushort)(1 << feed);
        }

        public void SetRamp(int speaker, int feed, float start, float target, int length)
        {
            if ((uint)speaker >= FoldSpeakers || (uint)feed >= (uint)SourceCount || (start == 0f && target == 0f))
                return;
            int idx = speaker * MaxSources + feed;
            Gains[idx] = start;
            Slope[idx] = (target - start) / (length > 1 ? length : 1);
            Q15Steps[idx] = 0;
            Used[speaker] |= (ushort)(1 << feed);
            Q15Mask[speaker] &= (ushort)~(1 << feed);
        }

        public void MarkKnown(int feed)
        {
            if ((uint)feed < (uint)SourceCount)
                UnknownMask &= (ushort)~(1 << feed);
        }

        public void BuildFromMetadata(XMetadata meta)
        {
            ResetAllUnknown(0);
            SourceCount = meta.SourceCount;
            for (int feed = 0; feed < meta.SourceCount; feed++)
            {
                ref SourceMetadata src = ref meta.Sources[feed];
                if (!src.Present || !src.FoldKnown)
                {
                    UnknownMask |= (ushort)(1 << feed);
                    continue;
                }
                for (int col = 0; col < meta.ReferenceCount; col++)
                {
                    float g = src.FoldGains[col];
                    if (g != 0f)
                        SetStated(meta.ReferenceSpeakers[col], feed, g);
                }
            }
        }

        /// <summary>
        /// Cleans one 24-bit integer bed channel (signed 24-bit in int32) in-place using exact Q15 integer
        /// unfold for stated folds (0 LSB error!) and linear-ramped float subtraction for rendered mode-0 folds.
        /// </summary>
        public void CleanChannel24InPlace(int dcaSpeaker, int* bed24, int[][] sources24, int nSamples)
        {
            if ((uint)dcaSpeaker >= FoldSpeakers) return;
            ushort used = Used[dcaSpeaker];
            if (used == 0) return;
            ushort q15 = Q15Mask[dcaSpeaker];
            int rowBase = dcaSpeaker * MaxSources;

            for (int feed = 0; feed < SourceCount; feed++)
            {
                if ((used & (1 << feed)) == 0) continue;
                int[] srcArr = sources24[feed];
                if (srcArr == null) continue;
                int n = nSamples < srcArr.Length ? nSamples : srcArr.Length;
                fixed (int* src = srcArr)
                {
                    if ((q15 & (1 << feed)) != 0)
                    {
                        int qStep = Q15Steps[rowBase + feed];
                        for (int s = 0; s < n; s++)
                            bed24[s] -= DcaMath.Rmul15(src[s], qStep);
                    }
                    else
                    {
                        float g = Gains[rowBase + feed];
                        float sl = Slope[rowBase + feed];
                        for (int s = 0; s < n; s++)
                        {
                            float sub = (g + sl * s) * src[s];
                            bed24[s] -= (int)MathF.Round(sub);
                        }
                    }
                }
            }
        }
    }

    public static unsafe class DtsXMetadataParser
    {
        public const uint ReferenceMask71 = 0x084Bu;
        public const uint ReferenceMask51 = 0x000Fu;
        private const uint HeightMask = 0x8020u;
        private const int FixedHeightCount = 4;
        private const uint Type3Control = 0x3FAu;
        private const uint UnityCode = 61u;
        private const uint CentreHeightMask = 0x80u;
        private const uint Type241ComponentForm = 0x04u;
        private const uint ComponentContinues = 3u;
        private const int MaxComponents = XMetadata.MaxSources - FixedHeightCount;
        private const int AltMinPrefix = 16;
        private const int AltMaxPrefix = 96;

        internal static readonly byte[] ReferenceSpeakers71 = { 0, 1, 2, 5, 7, 8, 3, 4 };
        internal static readonly byte[] AltMarkerTail = { 0x34, 0x38, 0x8C, 0x4F, 0x00 };

        // Compact 124-byte table: DMIXTABLE[4 * code - 3] for code = 1..61 (code 0 unused).
        // Matches harletty-bridge/dca tables.rs::DMIXTABLE bit-for-bit (61->32768, 55->23170, 58->27571, 46->13818).
        public static readonly ushort[] DmixGainQ15 =
        {
            0, 33, 41, 52, 65, 82, 104, 130, 164, 207, 260, 328, 413, 519, 654, 823,
            1036, 1163, 1305, 1464, 1642, 1843, 2068, 2320, 2603, 2920, 3277, 3677, 4125, 4629, 5193, 5827,
            6172, 6538, 6925, 7336, 7771, 8231, 8719, 9235, 9783, 10362, 10976, 11627, 12315, 13045, 13818, 14637,
            15504, 16423, 17396, 18427, 19519, 20675, 21900, 23170, 24573, 26029, 27571, 29205, 30935, 32768
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryGainCodeLinear(uint code, out float gain)
        {
            if (code >= 1u && code <= UnityCode)
            {
                gain = DmixGainQ15[code] / 32768.0f;
                return true;
            }
            gain = 0f;
            return false;
        }

        public static bool TryFindAlternateProtectedPrefix(byte* payload, int payloadLen, out int prefixLen, out byte setMask)
        {
            prefixLen = 0;
            setMask = 0;
            if (payload == null || payloadLen < AltMinPrefix + 6) return false;
            int searchEnd = payloadLen < AltMaxPrefix ? payloadLen : AltMaxPrefix;
            bool found = false;
            for (int cand = AltMinPrefix; cand < searchEnd; cand++)
            {
                int tailEnd = cand + 6;
                if (tailEnd > payloadLen) break;
                byte sm = payload[cand];
                if ((sm & ~0x03) != 0 || (sm & 0x01) == 0) continue;
                if (payload[cand + 1] != 0x34 || payload[cand + 2] != 0x38 || payload[cand + 3] != 0x8C ||
                    payload[cand + 4] != 0x4F || payload[cand + 5] != 0x00)
                    continue;
                if (DcaMath.Crc16Ccitt(payload, cand) != 0) continue;
                if (found) return false; // ambiguous
                found = true;
                prefixLen = cand;
                setMask = sm;
            }
            return found;
        }

        public static bool TryParse(ReadOnlySpan<byte> payload, int sourceCount, XMetadata dst, out string error)
        {
            fixed (byte* ptr = payload)
            {
                return TryParse(ptr, payload.Length, sourceCount, dst, out error);
            }
        }

        public static bool TryParse(byte* payload, int payloadLen, int sourceCount, XMetadata dst, out string error)
        {
            dst.Clear();
            error = null;
            if (payload == null || payloadLen < 4)
            {
                error = "xmeta-truncated";
                return false;
            }
            uint sw = DcaMath.ReadU32BE(payload);
            var profile = ExssMiniParser.ClassifySyncword(sw);
            if (profile == DtsXProfile.Standard714)
                return TryParseStandard(payload, payloadLen, sourceCount, dst, out error);
            if (profile >= DtsXProfile.AltD0 && profile <= DtsXProfile.AltD4)
                return TryParseAlternate(payload, payloadLen, sourceCount, profile, dst, out error);
            error = "xmeta-unsupported-profile";
            return false;
        }

        private static bool TryResolveReferenceSpeakers(uint mask, byte[] dstSpeakers, out int count)
        {
            count = 0;
            if ((mask & (1u << 2)) != 0 && (mask & (1u << 11)) != 0) return false;
            for (int bit = 0; bit < 16; bit++)
            {
                if ((mask & (1u << bit)) == 0) continue;
                switch (bit)
                {
                    case 0: if (count >= 8) return false; dstSpeakers[count++] = 0; break;
                    case 1: if (count + 2 > 8) return false; dstSpeakers[count++] = 1; dstSpeakers[count++] = 2; break;
                    case 2:
                    case 11: if (count + 2 > 8) return false; dstSpeakers[count++] = 3; dstSpeakers[count++] = 4; break;
                    case 3: if (count >= 8) return false; dstSpeakers[count++] = 5; break;
                    case 4: if (count >= 8) return false; dstSpeakers[count++] = 6; break;
                    case 6: if (count + 2 > 8) return false; dstSpeakers[count++] = 7; dstSpeakers[count++] = 8; break;
                    default: return false;
                }
            }
            return count > 0;
        }

        private static bool TryBuildFullColumns(uint outputMask, int* colIsHeight, int* colValue, out int count)
        {
            count = 0;
            int refIdx = 0;
            for (int bit = 0; bit < 16; bit++)
            {
                if ((outputMask & (1u << bit)) == 0) continue;
                switch (bit)
                {
                    case 5:
                        if (count + 2 > 12) return false;
                        colIsHeight[count] = 1; colValue[count++] = (int)DtsXHeightSpeaker.TopFrontLeft;
                        colIsHeight[count] = 1; colValue[count++] = (int)DtsXHeightSpeaker.TopFrontRight;
                        break;
                    case 15:
                        if (count + 2 > 12) return false;
                        colIsHeight[count] = 1; colValue[count++] = (int)DtsXHeightSpeaker.TopBackLeft;
                        colIsHeight[count] = 1; colValue[count++] = (int)DtsXHeightSpeaker.TopBackRight;
                        break;
                    case 0:
                    case 3:
                    case 4:
                        if (count + 1 > 12) return false;
                        colIsHeight[count] = 0; colValue[count++] = refIdx++;
                        break;
                    case 1:
                    case 2:
                    case 6:
                    case 11:
                        if (count + 2 > 12) return false;
                        colIsHeight[count] = 0; colValue[count++] = refIdx++;
                        colIsHeight[count] = 0; colValue[count++] = refIdx++;
                        break;
                    default:
                        return false;
                }
            }
            return true;
        }

        private static bool TryReadLayoutHeader(ref FastBitReader b, uint kind, uint inherited, out uint refMask, out uint outMask)
        {
            refMask = 0;
            outMask = 0;
            if (!b.Expect(8, kind)) return false;
            if (!b.Expect(8, 0u)) return false;
            if (!b.Expect(1, 0u)) return false;
            if (!b.Expect(4, 1u)) return false;
            if (!b.Expect(4, kind == 3u ? 1u : 0u)) return false;

            if (b.Rb1() != 0)
            {
                if (!b.Expect(1, 0u) || !b.Expect(1, 1u) || !b.Expect(2, 0u) || !b.Expect(3, 0u))
                    return false;
                int width = 4 * ((int)b.Rb(3) + 1);
                refMask = b.Rb(width);
            }
            else
            {
                if (!b.Expect(1, 0u) || !b.Expect(4, 0u)) return false;
                refMask = inherited;
            }
            if (b.Rb1() != 0)
            {
                if (!b.Expect(6, UnityCode) || !b.Expect(1, 0u)) return false;
            }
            int outWidth = 4 * ((int)b.Rb(3) + 1);
            outMask = b.Rb(outWidth);
            if (b.Overflowed) return false;
            if ((outMask & refMask) != refMask) return false;
            return true;
        }

        private static bool TryReadSparseRow(ref FastBitReader b, uint mask, int columns, float* dstRow)
        {
            for (int c = 0; c < 8; c++) dstRow[c] = 0f;
            for (int c = 0; c < columns; c++)
            {
                if ((mask & (1u << c)) != 0)
                {
                    uint code = b.Rb(6);
                    if (b.Overflowed || !TryGainCodeLinear(code, out float g)) return false;
                    dstRow[c] = g;
                }
            }
            return !b.Overflowed;
        }

        private static bool TryParseStandard(byte* payload, int payloadLen, int sourceCount, XMetadata dst, out string error)
        {
            error = null;
            if (sourceCount != FixedHeightCount) { error = "xmeta-std-count"; return false; }
            var b = new FastBitReader(payload, payloadLen, 0);
            if (!TryReadLayoutHeader(ref b, 2u, ReferenceMask71, out uint refMask, out uint outMask))
            {
                error = "xmeta-std-layout"; return false;
            }
            if (refMask != ReferenceMask71 || (outMask & ~refMask) != HeightMask)
            {
                error = "xmeta-std-mask"; return false;
            }
            if (!b.Expect(5, 2u) || !b.Expect(6, 0u)) { error = "xmeta-std-hdr"; return false; }
            bool losslessForm = b.Rb1() != 0;
            if (!b.Expect(1, 0u) || !b.Expect(1, 1u) || !b.Expect(6, UnityCode) || !b.Expect(1, 0u))
            {
                error = "xmeta-std-flags"; return false;
            }
            if (!losslessForm && !b.Expect(2, 0u)) { error = "xmeta-std-lossy"; return false; }

            for (int feed = 0; feed < FixedHeightCount; feed++)
            {
                uint mask = b.Rb(XMetadata.ReferenceChannels);
                if (b.Overflowed || mask == 0u) { error = "xmeta-std-row"; return false; }
                ref SourceMetadata sm = ref dst.Sources[feed];
                sm.Present = true;
                sm.IsObject = false;
                sm.HeightSpeaker = (DtsXHeightSpeaker)feed;
                sm.FoldKnown = true;
                fixed (float* fg = sm.FoldGains)
                {
                    if (!TryReadSparseRow(ref b, mask, XMetadata.ReferenceChannels, fg))
                    {
                        error = "xmeta-std-gain"; return false;
                    }
                }
            }
            if (!b.Align8Zero()) { error = "xmeta-std-pad"; return false; }
            if (!losslessForm) { b.Rb(8); if (b.Overflowed) { error = "xmeta-std-trunc"; return false; } }

            int protectedLen = (b.BitPos >> 3) + 2;
            if (protectedLen > payloadLen || DcaMath.Crc16Ccitt(payload, protectedLen) != 0)
            {
                error = "xmeta-std-crc"; return false;
            }

            dst.Profile = DtsXProfile.Standard714;
            dst.SourceCount = FixedHeightCount;
            dst.ReferenceCount = XMetadata.ReferenceChannels;
            for (int i = 0; i < 8; i++) dst.ReferenceSpeakers[i] = ReferenceSpeakers71[i];
            return true;
        }

        private static bool TryParseAlternate(byte* payload, int payloadLen, int sourceCount, DtsXProfile profile, XMetadata dst, out string error)
        {
            error = null;
            if (!TryFindAlternateProtectedPrefix(payload, payloadLen, out int prefixLen, out _))
            {
                error = "xmeta-alt-crc"; return false;
            }
            if (!TryParseType241(payload, prefixLen, dst, out int type3Start, out int objCount, out uint refMask, out error))
                return false;

            if (!TryResolveReferenceSpeakers(refMask, dst.ReferenceSpeakers, out int refCount))
            {
                error = "xmeta-alt-ref"; return false;
            }
            bool heightsPresent = type3Start + 2 != prefixLen;
            int expected = heightsPresent ? objCount + FixedHeightCount : objCount;
            if (sourceCount != expected || sourceCount > XMetadata.MaxSources)
            {
                error = "xmeta-alt-count"; return false;
            }
            if (heightsPresent)
            {
                if (!TryParseType3(payload + type3Start, prefixLen - type3Start, refMask, dst.Sources, objCount, out error))
                    return false;
            }
            dst.Profile = profile;
            dst.SourceCount = sourceCount;
            dst.ReferenceCount = refCount;
            return true;
        }

        private static bool TryParseType3(byte* bytes, int len, uint refMask, SourceMetadata[] dstSources, int dstOffset, out string error)
        {
            error = null;
            var b = new FastBitReader(bytes, len, 0);
            if (!TryReadLayoutHeader(ref b, 3u, refMask, out uint declRef, out uint outMask))
            {
                error = "xmeta-t3-hdr"; return false;
            }
            if (declRef != refMask || outMask != (refMask | HeightMask))
            {
                error = "xmeta-t3-mask"; return false;
            }
            int* colIsHeight = stackalloc int[12];
            int* colValue = stackalloc int[12];
            if (!TryBuildFullColumns(outMask, colIsHeight, colValue, out int colCount))
            {
                error = "xmeta-t3-cols"; return false;
            }
            if (!b.Expect(5, 2u) || !b.Expect(6, 0u) || !b.Expect(1, 1u) || !b.Expect(1, 0u) || !b.Expect(12, Type3Control))
            {
                error = "xmeta-t3-ctrl"; return false;
            }
            for (int h = 0; h < FixedHeightCount; h++)
            {
                uint mask = b.Rb(colCount);
                if (b.Overflowed) { error = "xmeta-t3-trunc"; return false; }
                int heightId = -1;
                ref SourceMetadata sm = ref dstSources[dstOffset + h];
                sm = default;
                sm.Present = true;
                sm.IsObject = false;
                sm.FoldKnown = true;
                for (int c = 0; c < colCount; c++)
                {
                    if ((mask & (1u << c)) == 0) continue;
                    uint code = b.Rb(6);
                    if (b.Overflowed) { error = "xmeta-t3-code"; return false; }
                    if (colIsHeight[c] != 0)
                    {
                        if (heightId >= 0 || code != UnityCode) { error = "xmeta-t3-hcol"; return false; }
                        heightId = colValue[c];
                    }
                    else
                    {
                        if (!TryGainCodeLinear(code, out float g)) { error = "xmeta-t3-gain"; return false; }
                        sm.FoldGains[colValue[c]] = g;
                    }
                }
                if (heightId < 0) { error = "xmeta-t3-noheight"; return false; }
                sm.HeightSpeaker = (DtsXHeightSpeaker)heightId;
            }
            if (!b.Align8Zero() || (b.BitPos >> 3) + 2 != len)
            {
                error = "xmeta-t3-end"; return false;
            }
            return true;
        }

        private static bool TryParseType241(byte* bytes, int len, XMetadata dst, out int nextByteOff, out int objCount, out uint refMask, out string error)
        {
            nextByteOff = 0; objCount = 0; refMask = 0; error = null;
            var b = new FastBitReader(bytes, len, 0);
            if (!b.Expect(8, 241u) || !b.Expect(8, 0x40u) || !b.Expect(4, 0u) ||
                !b.Expect(1, 0u) || !b.Expect(4, 1u) || !b.Expect(1, 1u) ||
                !b.Expect(1, 0u) || !b.Expect(1, 1u))
            {
                error = "xmeta-t241-hdr"; return false;
            }
            int count = (int)b.Rb(4) + 1;
            if (b.Overflowed || count > XMetadata.MaxSources) { error = "xmeta-t241-cnt"; return false; }
            if (!b.Expect(1, 0u) || !b.Expect(1, 0u) || !b.Expect(1, 1u) ||
                !b.Expect(1, 1u) || !b.Expect(2, 0u) || !b.Expect(3, 0u))
            {
                error = "xmeta-t241-refhdr"; return false;
            }
            int width = 4 * ((int)b.Rb(3) + 1);
            refMask = b.Rb(width);
            if (b.Overflowed || !TryResolveReferenceSpeakers(refMask, dst.ReferenceSpeakers, out int columns))
            {
                error = "xmeta-t241-ref"; return false;
            }
            uint optByte = b.Rb(8);
            if (b.Overflowed) { error = "xmeta-t241-opt"; return false; }
            if (optByte == Type241ComponentForm)
            {
                return TryParseType241Components(ref b, count, dst.ReferenceSpeakers, columns, refMask, dst, out nextByteOff, out objCount, out error);
            }
            if (optByte != 0u) { error = "xmeta-t241-optval"; return false; }

            int* indices = stackalloc int[XMetadata.MaxSources];
            uint* modes = stackalloc uint[XMetadata.MaxSources];
            uint usedIdx = 0;
            for (int r = 0; r < count; r++)
            {
                if (!b.Expect(1, 1u)) { error = "xmeta-t241-decl"; return false; }
                uint df = b.Rb(2);
                if (df != 1u && df != 3u) { error = "xmeta-t241-df"; return false; }
                int idx = (int)b.Rb(3);
                if (idx >= count || (usedIdx & (1u << idx)) != 0) { error = "xmeta-t241-idx"; return false; }
                usedIdx |= 1u << idx;
                uint mode = b.Rb(2);
                if (mode > 1u) { error = "xmeta-t241-mode"; return false; }
                if (!b.Expect(10, 0u)) { error = "xmeta-t241-comp"; return false; }
                indices[r] = idx;
                modes[r] = mode;
            }

            for (int r = 0; r < count; r++)
            {
                if (modes[r] == 0u)
                {
                    uint m0 = b.Rb(4);
                    if (m0 != 1u && m0 != 5u) { error = "xmeta-t241-m0opt"; return false; }
                }
                else
                {
                    uint m1 = b.Rb(3);
                    if (m1 == 4u)
                    {
                        if (!b.Expect(4, 0b1010u)) { error = "xmeta-t241-wideopt"; return false; }
                    }
                    else if (m1 != 0u) { error = "xmeta-t241-m1opt"; return false; }
                }

                uint posOpts = b.Rb(7);
                if (posOpts != 0x20u && posOpts != 0x24u) { error = "xmeta-t241-posopt"; return false; }
                if (!b.Expect(1, 1u) || !b.Expect(1, 1u) || !b.Expect(2, 0u) || !b.Expect(6, UnityCode))
                {
                    error = "xmeta-t241-poshdr"; return false;
                }
                uint dist = b.Rb(6);
                uint az = b.Rb(8);
                uint el = b.Rb(7);
                if (!b.Expect(1, 0u)) { error = "xmeta-t241-extent"; return false; }

                int slotIdx = indices[r];
                ref SourceMetadata sm = ref dst.Sources[slotIdx];
                sm = default;
                sm.Present = true;
                sm.IsObject = true;
                sm.Position = SphericalPosition.FromCodes(az, el, dist);

                if (modes[r] == 1u)
                {
                    bool first = b.Rb1() != 0;
                    bool second = b.Rb1() != 0;
                    if (first)
                    {
                        uint mask = b.Rb(columns);
                        fixed (float* fg = sm.FoldGains)
                        {
                            if (!TryReadSparseRow(ref b, mask, columns, fg)) { error = "xmeta-t241-row"; return false; }
                        }
                    }
                    if (second) { error = "xmeta-t241-row2"; return false; }
                    sm.FoldKnown = true;
                }
                else
                {
                    sm.FoldKnown = false;
                    dst.MarkRendered(slotIdx, (posOpts & 0x04u) != 0);
                }
            }

            if (b.Rb1() != 0)
            {
                for (int r = 0; r < count; r++)
                {
                    if (b.Rb1() == 0) continue;
                    uint entries = b.Rb(2) + 1u;
                    int aw = (int)b.Rb(5);
                    if (aw > 32) { error = "xmeta-t241-auxw"; return false; }
                    for (uint e = 0; e < entries; e++)
                    {
                        if (b.Rb(aw) != CentreHeightMask || !b.Expect(1, 1u) || !b.Expect(1, 1u) || !b.Expect(6, UnityCode))
                        {
                            error = "xmeta-t241-aux"; return false;
                        }
                        dst.Sources[indices[r]].CentreHeightAlternative = true;
                    }
                }
            }
            if (b.Overflowed || !b.Align8Zero()) { error = "xmeta-t241-pad"; return false; }
            nextByteOff = b.BitPos >> 3;
            objCount = count;
            return true;
        }

        private static bool TryParseType241Components(
            ref FastBitReader b,
            int count,
            byte[] refSpeakers,
            int refCount,
            uint refMask,
            XMetadata dst,
            out int nextByteOff,
            out int compCount,
            out string error)
        {
            nextByteOff = 0; compCount = 0; error = null;
            if (count != 1) { error = "xmeta-comp-cnt"; return false; }
            if (!b.Expect(1, 1u) || !b.Expect(2, 1u) || !b.Expect(20, 0x81000u) || !b.Expect(20, 0x00940u) ||
                !b.Expect(4, 3u) || !b.Expect(7, 0x20u) || !b.Expect(1, 1u) || !b.Expect(1, 1u))
            {
                error = "xmeta-comp-hdr"; return false;
            }
            int comps = 0;
            while (true)
            {
                if (comps >= MaxComponents) { error = "xmeta-comp-max"; return false; }
                if (!b.Expect(2, 0u) || !b.Expect(6, UnityCode)) { error = "xmeta-comp-pos"; return false; }
                uint dist = b.Rb(6);
                uint az = b.Rb(8);
                uint el = b.Rb(7);
                if (!b.Expect(1, 0u)) { error = "xmeta-comp-ext"; return false; }
                var pos = SphericalPosition.FromCodes(az, el, dist);

                ref SourceMetadata sm = ref dst.Sources[comps];
                sm = default;
                sm.Present = true;
                sm.IsObject = true;
                sm.Position = pos;

                int spk = -1;
                if (pos.ElevationHalfDegrees == 0)
                {
                    if (pos.AzimuthHalfDegrees == 0) spk = 0;
                    else if (pos.AzimuthHalfDegrees == -60) spk = 1;
                    else if (pos.AzimuthHalfDegrees == 60) spk = 2;
                }
                if (spk >= 0)
                {
                    for (int c = 0; c < refCount; c++)
                    {
                        if (refSpeakers[c] == spk)
                        {
                            sm.FoldKnown = true;
                            sm.FoldGains[c] = 1.0f;
                            break;
                        }
                    }
                }
                comps++;
                uint cont = b.Rb(2);
                if (b.Overflowed) { error = "xmeta-comp-trunc"; return false; }
                if (cont == ComponentContinues) continue;
                if (cont == 0u) break;
                error = "xmeta-comp-cont"; return false;
            }
            if (!b.Align8Zero()) { error = "xmeta-comp-pad"; return false; }
            nextByteOff = b.BitPos >> 3;
            compCount = comps;
            return true;
        }
    }
}
