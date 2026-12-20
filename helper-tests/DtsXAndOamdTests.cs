using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using VetroDcaXll;
using VetroSpatialEngine.Core.TrueHd;

namespace SpatialBridge.Tests
{
    internal static unsafe class DtsXAndOamdTests
    {
        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception("Assertion failed: " + msg);
        }

        // BitWriter helper for exact synthetic XLL-X / D0-D4 / 16-bit / scalable_lsbs test payloads
        private sealed class BitWriter
        {
            private readonly List<byte> _bits = new List<byte>(2048);

            public void Push(uint value, int width)
            {
                for (int bit = width - 1; bit >= 0; bit--)
                    _bits.Add((byte)((value >> bit) & 1u));
            }

            public void PushSignedLinear(int v, int width)
            {
                uint enc = v >= 0 ? (uint)(v << 1) : (uint)(((-v) << 1) - 1);
                Push(enc, width);
            }

            public void Align8()
            {
                while ((_bits.Count & 7) != 0) _bits.Add(0);
            }

            public byte[] ToBytes()
            {
                int n = (_bits.Count + 7) / 8;
                byte[] res = new byte[n];
                for (int i = 0; i < _bits.Count; i++)
                    res[i >> 3] |= (byte)(_bits[i] << (7 - (i & 7)));
                return res;
            }
        }

        private static byte[] AppendCrc16(byte[] payload)
        {
            ushort crc;
            fixed (byte* p = payload) crc = BareXllChannelSetDecoder.Crc16Ccitt(p, payload.Length);
            byte[] res = new byte[payload.Length + 2];
            Buffer.BlockCopy(payload, 0, res, 0, payload.Length);
            res[payload.Length] = (byte)(crc >> 8);
            res[payload.Length + 1] = (byte)(crc & 0xFF);
            return res;
        }

        private static byte[] BuildStandardType2Wrapper(uint[] rowMasks, uint[] rowCodes)
        {
            var w = new BitWriter();
            w.Push(2, 8); w.Push(0, 8); w.Push(0, 1); w.Push(1, 4); w.Push(0, 4);
            w.Push(1, 1); w.Push(0, 1); w.Push(1, 1); w.Push(0, 2); w.Push(0, 3); w.Push(2, 3); w.Push(DtsXMetadataParser.ReferenceMask71, 12);
            w.Push(1, 1); w.Push(61, 6); w.Push(0, 1); w.Push(3, 3); w.Push(0x886Bu, 16);
            w.Push(2, 5); w.Push(0, 6); w.Push(1, 1); w.Push(0, 1); w.Push(1, 1); w.Push(61, 6); w.Push(0, 1);
            for (int r = 0; r < 4; r++)
            {
                w.Push(rowMasks[r], 8);
                for (int c = 0; c < 8; c++)
                    if ((rowMasks[r] & (1u << c)) != 0) w.Push(rowCodes[r], 6);
            }
            w.Align8();
            byte[] withCrc = AppendCrc16(w.ToBytes()); // 21 bytes
            byte[] wrap22 = new byte[22];
            Buffer.BlockCopy(withCrc, 0, wrap22, 0, withCrc.Length);
            return wrap22;
        }

        private static byte[] BuildSyntheticBareChSet(
            int nch,
            int pcmBitRes,
            int storageBitRes,
            int freqIdx,
            int nFrameSegs,
            int nSegSamples,
            int segSizeNBits,
            int geomNChSets,
            bool isAlternate,
            bool scalableLsbs,
            int fixedLsbWidth,
            int nScalableLsbPerCh,
            int bwAdjustPerCh,
            int[][] msbSamples,
            int[][]? lsbSamples)
        {
            int nabits = storageBitRes > 16 ? 5 : (storageBitRes > 8 ? 4 : 3);
            if (!isAlternate && geomNChSets > 1 && nabits < 5) nabits++;

            // 1. Build segment payloads (linear coding, fixed pred order 0, decor off)
            int linBits = pcmBitRes - (scalableLsbs ? (fixedLsbWidth != 0 ? fixedLsbWidth : ((nScalableLsbPerCh != 0 && bwAdjustPerCh != 0) ? nScalableLsbPerCh + bwAdjustPerCh - 1 : nScalableLsbPerCh + bwAdjustPerCh)) : 0);
            if (linBits < 2) linBits = 2;
            int baCode = linBits - 1; // because decoder does: if (!rice && b != 0) b++

            int lsbSecBytes = 0;
            if (scalableLsbs && nScalableLsbPerCh > 0)
                lsbSecBytes = ((nch * nSegSamples * nScalableLsbPerCh) + 7) / 8;

            var segBlobs = new List<byte[]>(nFrameSegs);
            for (int seg = 0; seg < nFrameSegs; seg++)
            {
                var sb = new BitWriter();
                if (seg != 0) sb.Push(0, 1); // repeat_params = false
                sb.Push(1, 1); // seg_common = true
                sb.Push(0, 1); // rice_flag = false (linear)
                if (seg == 0) sb.Push(0, nabits); // baA = 0 (adaptOrder=0)
                sb.Push((uint)baCode, nabits);    // baB
                int segBase = seg * nSegSamples;
                for (int c = 0; c < nch; c++)
                    for (int s = 0; s < nSegSamples; s++)
                        sb.PushSignedLinear(msbSamples[c][segBase + s], linBits);
                sb.Align8();
                byte[] msbPart = sb.ToBytes();

                if (lsbSecBytes > 0 && lsbSamples != null)
                {
                    var lb = new BitWriter();
                    for (int c = 0; c < nch; c++)
                        for (int s = 0; s < nSegSamples; s++)
                            lb.Push((uint)lsbSamples[c][segBase + s], nScalableLsbPerCh);
                    lb.Align8();
                    byte[] lsbPart = lb.ToBytes();
                    byte[] comb = new byte[msbPart.Length + lsbSecBytes];
                    Buffer.BlockCopy(msbPart, 0, comb, 0, msbPart.Length);
                    Buffer.BlockCopy(lsbPart, 0, comb, msbPart.Length, lsbPart.Length);
                    segBlobs.Add(comb);
                }
                else
                {
                    segBlobs.Add(msbPart);
                }
            }

            // 2. Build chset sub-header (first pass with placeholder size, then finalize with exact byte size + CRC-16)
            byte[] BuildSubHeader(int hdrSizeBytes)
            {
                var hb = new BitWriter();
                hb.Push((uint)(hdrSizeBytes - 1), 10);
                hb.Push((uint)(nch - 1), 4);
                hb.Push((1u << nch) - 1u, nch); // residual_encode = all independent
                hb.Push((uint)(pcmBitRes - 1), 5);
                hb.Push((uint)(storageBitRes - 1), 5);
                hb.Push((uint)freqIdx, 4);
                hb.Push(0, 2); // freq_mod
                hb.Push(0, 2); // repl_set
                if (isAlternate) hb.Push(0, 2); // AlternatePrefix(2)
                else hb.Push(0, 1); // mapping_coeffs_present = 0
                hb.Push(0, 1); // decor_enabled = false
                for (int c = 0; c < nch; c++) hb.Push(0, 4); // adapt_order = 0
                for (int c = 0; c < nch; c++) hb.Push(0, 2); // fixed_order = 0
                if (scalableLsbs)
                {
                    hb.Push((uint)lsbSecBytes, segSizeNBits);
                    for (int c = 0; c < nch; c++) hb.Push((uint)nScalableLsbPerCh, 4);
                    for (int c = 0; c < nch; c++) hb.Push((uint)bwAdjustPerCh, 4);
                }
                hb.Align8();
                return hb.ToBytes();
            }
            byte[] hDraft = BuildSubHeader(16);
            int exactHdrSize = hDraft.Length + 2;
            byte[] chsHdr = AppendCrc16(BuildSubHeader(exactHdrSize));

            // 3. Build NAVI table + CRC-16
            var nb = new BitWriter();
            for (int seg = 0; seg < nFrameSegs; seg++)
                nb.Push((uint)(segBlobs[seg].Length - 1), segSizeNBits);
            nb.Align8();
            byte[] navi = AppendCrc16(nb.ToBytes());

            // 4. Concatenate header + navi + segment data
            using var ms = new MemoryStream();
            ms.Write(chsHdr, 0, chsHdr.Length);
            ms.Write(navi, 0, navi.Length);
            foreach (var b in segBlobs) ms.Write(b, 0, b.Length);
            return ms.ToArray();
        }

        // ---------------------------------------------------------------------
        // Krok 1 Test #1: Bit-exact 0 LSB diff on ALL 13,004 real frames + 0 B/f GC ([0,0,0])
        // ---------------------------------------------------------------------
        public static void TestReal13004FramesBitExactAndZeroGc()
        {
            var cases = new[]
            {
                ("mov_dtsx_71_10s", @"E:\tmp\dtsx_spatial_rd\samples\mov_dtsx_71_10s.dts", @"E:\tmp\dtsx_spatial_rd\mov_dtsx_71_10s.ref.bin", 985),
                ("dtsx_object_emulator_714", @"E:\tmp\dtsx_spatial_rd\samples\dtsx_object_emulator.dts", @"E:\tmp\dtsx_spatial_rd\dtsx_object_emulator.ref.bin", 8902),
                ("dtsx_movement_2016_714", @"E:\tmp\dtsx_spatial_rd\samples\dtsx_movement_2016.dts", @"E:\tmp\dtsx_spatial_rd\dtsx_movement_2016.ref.bin", 3117),
            };

            var dec = new BareXllChannelSetDecoder();
            int grandTotalFrames = 0;
            long grandTotalSamples = 0;

            foreach (var (name, dtsPath, refPath, expectedFrames) in cases)
            {
                Assert(File.Exists(dtsPath) && File.Exists(refPath), $"Missing offline oracle sample/ref for {name}: {dtsPath}");
                byte[] dts = File.ReadAllBytes(dtsPath);
                byte[] refBytes = File.ReadAllBytes(refPath);

                dec.Reset();
                int off = 0, rpos = 4, frames = 0, mismatched = 0, maxDiff = 0;
                long totalSamples = 0;

                fixed (byte* dtsPtr = dts)
                fixed (byte* refPtr = refBytes)
                {
                    while (off + 18 < dts.Length)
                    {
                        int csz = DtsSyncFramer.TryParseCoreFrameSize(dts, off);
                        if (csz <= 0) break;
                        int exOff = off + csz;
                        if (exOff + 10 > dts.Length) break;
                        bool decoded = dec.FeedExssPacket(dtsPtr + exOff, dts.Length - exOff, out int exSz);
                        if (exSz <= 0) break;
                        if (decoded)
                        {
                            Assert(dec.ActiveProfile == DtsXProfile.Standard714, $"{name} frame {frames}: expected Standard714");
                            Assert(dec.ChannelCount == 4 && dec.FrameSamples == 512, $"{name}: unexpected geom");
                            Assert(dec.FoldPlan.SourceCount == 4 && !dec.FoldPlan.HasUnknown, $"{name}: FoldPlan must be known");

                            if (rpos + 64 <= refBytes.Length)
                            {
                                uint* hdr = (uint*)(refPtr + rpos);
                                int nsamp = (int)hdr[1];
                                int xch = (int)hdr[5];
                                int* xRef = (int*)(refPtr + rpos + 64 + 8 * nsamp * 4);
                                for (int c = 0; c < 4 && c < xch; c++)
                                {
                                    int[] mine = dec.GetChannel(c);
                                    int* rch = xRef + c * nsamp;
                                    for (int s = 0; s < nsamp; s++)
                                    {
                                        int d = Math.Abs(mine[s] - rch[s]);
                                        if (d != 0) { mismatched++; if (d > maxDiff) maxDiff = d; }
                                    }
                                    totalSamples += nsamp;
                                }
                                rpos += 64 + (8 + xch + 8) * nsamp * 4;
                            }
                            frames++;
                        }
                        off += csz + exSz;
                    }
                }

                Assert(frames == expectedFrames, $"{name}: expected {expectedFrames} frames, got {frames}");
                Assert(mismatched == 0 && maxDiff == 0, $"{name}: parity mismatch! mismatched={mismatched} maxDiff={maxDiff}");
                grandTotalFrames += frames;
                grandTotalSamples += totalSamples;
            }

            Assert(grandTotalFrames == 13004, $"Expected 13,004 total frames, got {grandTotalFrames}");

            // Zero-GC steady-state audit on real DTS:X Object Emulator (8,902 frames with PBR 0..18)
            byte[] emuDts = File.ReadAllBytes(@"E:\tmp\dtsx_spatial_rd\samples\dtsx_object_emulator.dts");
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            var sw = new Stopwatch();
            int gc0Before = GC.CollectionCount(0);
            int gc1Before = GC.CollectionCount(1);
            int gc2Before = GC.CollectionCount(2);
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            int warmFrames = 0;
            sw.Start();
            fixed (byte* dtsPtr = emuDts)
            {
                dec.Reset();
                int p = 0;
                while (p + 18 < emuDts.Length)
                {
                    int csz = DtsSyncFramer.TryParseCoreFrameSize(emuDts, p);
                    if (csz <= 0) break;
                    int exOff = p + csz;
                    if (exOff + 10 > emuDts.Length) break;
                    if (dec.FeedExssPacket(dtsPtr + exOff, emuDts.Length - exOff, out int exSz))
                        warmFrames++;
                    if (exSz <= 0) break;
                    p += csz + exSz;
                }
            }
            sw.Stop();
            long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            int dGc0 = GC.CollectionCount(0) - gc0Before;
            int dGc1 = GC.CollectionCount(1) - gc1Before;
            int dGc2 = GC.CollectionCount(2) - gc2Before;

            Assert(warmFrames == 8902, $"Warm pass expected 8902 frames, got {warmFrames}");
            Assert(allocDelta == 0, $"Steady-state decode MUST allocate 0 B/frame, allocated {allocDelta} B");
            Assert(dGc0 == 0 && dGc1 == 0 && dGc2 == 0, $"Steady-state GC must be [0,0,0], got [{dGc0},{dGc1},{dGc2}]");
            Console.WriteLine($"       -> Verified {grandTotalFrames} frames ({grandTotalSamples:N0} samples), 0 LSB diff, {sw.Elapsed.TotalMilliseconds * 1000.0 / warmFrames:F2} us/f, alloc={allocDelta} B, GC=[{dGc0},{dGc1},{dGc2}]");
        }

        // ---------------------------------------------------------------------
        // Krok 1 Test #2: Synthetic 16-bit (nabits=5) + scalable_lsbs > 0
        // ---------------------------------------------------------------------
        public static void TestSynthetic16BitNabits5AndScalableLsbs()
        {
            var dec = new BareXllChannelSetDecoder();
            uint[] stdMasks = { 1u << 1, 1u << 2, 1u << 4, 1u << 5 }; // L, R, Lsr, Rsr
            uint[] stdCodes = { 55u, 55u, 55u, 55u };
            byte[] wrap22 = BuildStandardType2Wrapper(stdMasks, stdCodes);

            // A) 16-bit Standard DTS:X with geom.NChSets = 2 -> nabits = 4 + 1 = 5!
            int[][] msb16 = new int[4][];
            for (int c = 0; c < 4; c++)
            {
                msb16[c] = new int[512];
                for (int s = 0; s < 512; s++)
                    msb16[c][s] = ((c + 1) * 1000 + s * 17 - 4000) % 16000;
            }
            var geom16 = new XllCommonGeom
            {
                FrameSize = 4096,
                NChSets = 2, // triggers nabits=5 for 16-bit!
                NFrameSegs = 2,
                NSegSamplesLog2 = 8,
                NSegSamples = 256,
                NFrameSamples = 512,
                SegSizeNBits = 12,
                BandCrcPresent = 0,
                ScalableLsbs = false,
                FixedLsbWidth = 0
            };
            byte[] chs16 = BuildSyntheticBareChSet(4, 16, 16, 12, 2, 256, 12, geomNChSets: 2, isAlternate: false, scalableLsbs: false, 0, 0, 0, msb16, null);
            byte[] full16 = new byte[22 + chs16.Length];
            Buffer.BlockCopy(wrap22, 0, full16, 0, 22);
            Buffer.BlockCopy(chs16, 0, full16, 22, chs16.Length);

            fixed (byte* p16 = full16)
            {
                Assert(dec.DecodeStandardPayload(p16, full16.Length, geom16), $"16-bit nabits=5 decode failed: {dec.LastError}");
                Assert(dec.PcmBitRes == 16 && dec.FrameSamples == 512, "Expected 16-bit 512 samples");
                for (int c = 0; c < 4; c++)
                {
                    int[] got = dec.GetChannel(c);
                    for (int s = 0; s < 512; s++)
                    {
                        int expected24 = msb16[c][s] << 8; // 24 - 16 = 8 upshift
                        Assert(got[s] == expected24, $"16-bit mismatch ch={c} s={s}: got {got[s]} vs {expected24}");
                    }
                }
            }

            // B) 24-bit Standard DTS:X with scalable_lsbs = true, nScalableLsbs = 4, bwAdjust = 2 -> shift = 4+2-1 = 5
            int[][] msbSc = new int[4][];
            int[][] lsbSc = new int[4][];
            for (int c = 0; c < 4; c++)
            {
                msbSc[c] = new int[512];
                lsbSc[c] = new int[512];
                for (int s = 0; s < 512; s++)
                {
                    msbSc[c][s] = ((s * 31 + c * 97) % 10000) - 5000;
                    lsbSc[c][s] = (s + c * 3) & 0x0F; // 4-bit unsigned LSB
                }
            }
            var geomSc = new XllCommonGeom
            {
                FrameSize = 8192,
                NChSets = 2,
                NFrameSegs = 2,
                NSegSamplesLog2 = 8,
                NSegSamples = 256,
                NFrameSamples = 512,
                SegSizeNBits = 12,
                BandCrcPresent = 0,
                ScalableLsbs = true,
                FixedLsbWidth = 0
            };
            byte[] chsSc = BuildSyntheticBareChSet(4, 24, 24, 12, 2, 256, 12, geomNChSets: 2, isAlternate: false, scalableLsbs: true, 0, 4, 2, msbSc, lsbSc);
            byte[] fullSc = new byte[22 + chsSc.Length];
            Buffer.BlockCopy(wrap22, 0, fullSc, 0, 22);
            Buffer.BlockCopy(chsSc, 0, fullSc, 22, chsSc.Length);

            fixed (byte* pSc = fullSc)
            {
                Assert(dec.DecodeStandardPayload(pSc, fullSc.Length, geomSc), $"scalable_lsbs decode failed: {dec.LastError}");
                for (int c = 0; c < 4; c++)
                {
                    int[] got = dec.GetChannel(c);
                    for (int s = 0; s < 512; s++)
                    {
                        int expected = (msbSc[c][s] << 5) + (lsbSc[c][s] << 2);
                        Assert(got[s] == expected, $"scalable_lsbs mismatch ch={c} s={s}: got {got[s]} vs {expected}");
                    }
                }
            }
        }

        // ---------------------------------------------------------------------
        // Krok 1 Test #3: D0-D4 Metadata Parser + XMode0FoldRenderer + Alternate 2-ChSet Decode
        // ---------------------------------------------------------------------
        public static void TestD0ToD4MetadataMode0RendererAndAltDecode()
        {
            // 1. Verify XMode0FoldRenderer against exact 4-digit corpus oracle from xrender.rs!
            var renderer = new XMode0FoldRenderer();
            byte[] spk71 = { 0, 1, 2, 5, 7, 8, 3, 4 };
            double[] cols = new double[8];
            Assert(renderer.TryPanReferenceLayout(spk71, -34.5, 12.0, false, cols), "7.1 pan failed");
            double[] expected = { 0.1305, 0.9152, 0.1305, 0.0, 0.1037, 0.0, 0.3430, 0.0 };
            for (int c = 0; c < 8; c++)
                Assert(Math.Abs(cols[c] - expected[c]) < 5e-5, $"VBAP col {c}: got {cols[c]:F5} vs {expected[c]:F4}");

            // Mirror symmetry & direct flag at (-30, 45)
            double[] mir = new double[8];
            Assert(renderer.TryPanReferenceLayout(spk71, 34.5, 12.0, false, mir), "mirrored pan failed");
            Assert(Math.Abs(cols[1] - mir[2]) < 1e-12 && Math.Abs(cols[6] - mir[7]) < 1e-12, "mirror symmetry failed");
            double[] directG = new double[8];
            Assert(renderer.TryPanReferenceLayout(spk71, -30.0, 45.0, true, directG), "direct pan failed");
            Assert(Math.Abs(directG[1] - 1.0) < 1e-9, $"direct (-30,45) must land on L=1.0, got {directG[1]}");

            // 5.1 open-back bed has no convex hull
            byte[] spk51 = { 0, 1, 2, 3, 4, 5 };
            Assert(!renderer.TryPanReferenceLayout(spk51, 0.0, 0.0, false, cols), "5.1 open-back must return false");

            // 2. Build synthetic D1 (0xF14000D1) payload: 2 objects (obj0 mode-0 VBAP at (-34.5,12), obj1 mode-1 explicit row)
            //    + Type-3 4 heights + outer control + Set 1 (2ch) + inner suffix + inner control + Set 2 (4ch)!
            var tw = new BitWriter();
            // Type-241 header for count=2 (syncword 0xF14000D1)
            tw.Push(0xF1, 8); tw.Push(0x40, 8); tw.Push(0, 4); tw.Push(0, 1); tw.Push(1, 4);
            tw.Push(1, 1); tw.Push(0, 1); tw.Push(1, 1); tw.Push(1, 4); // count - 1 = 1 -> 2 objects
            tw.Push(0, 1); tw.Push(0, 1); tw.Push(1, 1); tw.Push(1, 1); tw.Push(0, 2); tw.Push(0, 3);
            tw.Push(2, 3); tw.Push(DtsXMetadataParser.ReferenceMask71, 12); tw.Push(0, 8);
            // Decl 0: index=0, mode=0 (VBAP)
            tw.Push(1, 1); tw.Push(3, 2); tw.Push(0, 3); tw.Push(0, 2); tw.Push(0, 10);
            // Decl 1: index=1, mode=1 (explicit row)
            tw.Push(1, 1); tw.Push(3, 2); tw.Push(1, 3); tw.Push(1, 2); tw.Push(0, 10);
            // Record 0 (mode-0): az=97 -> 3*97-360 = -69 half-deg (-34.5 deg), el=68 -> 3*(68-60)=24 half-deg (+12 deg)
            tw.Push(1, 4); tw.Push(0x20, 7); tw.Push(1, 1); tw.Push(1, 1); tw.Push(0, 2); tw.Push(61, 6);
            tw.Push(63, 6); tw.Push(97, 8); tw.Push(68, 7); tw.Push(0, 1);
            // Record 1 (mode-1): az=143 (+34.5 deg), el=68 (+12 deg), row mask=bit2 (R) gain=55 (-3.01 dB)
            tw.Push(0, 3); tw.Push(0x20, 7); tw.Push(1, 1); tw.Push(1, 1); tw.Push(0, 2); tw.Push(61, 6);
            tw.Push(63, 6); tw.Push(143, 8); tw.Push(68, 7); tw.Push(0, 1);
            tw.Push(1, 1); tw.Push(0, 1); tw.Push(1u << 2, 8); tw.Push(55, 6);
            tw.Push(0, 1); // no auxiliary
            tw.Align8();
            byte[] t241Bytes = tw.ToBytes();

            // Type-3 heights (4 rows over 12 full columns: TFL/TFR at col 4/5, TBL/TBR at col 10/11)
            // Full layout 0x886B: bit0=C(0), bit1=L(1),R(2), bit3=LFE(3), bit5=TFL(4),TFR(5), bit6=Lsr(6),Rsr(7), bit11=Lss(8),Rss(9), bit15=TBL(10),TBR(11)
            var t3 = new BitWriter();
            t3.Push(3, 8); t3.Push(0, 8); t3.Push(0, 1); t3.Push(1, 4); t3.Push(1, 4);
            t3.Push(0, 1); t3.Push(0, 1); t3.Push(0, 4); // inherited ref mask
            t3.Push(1, 1); t3.Push(61, 6); t3.Push(0, 1); t3.Push(3, 3); t3.Push(0x886Bu, 16);
            t3.Push(2, 5); t3.Push(0, 6); t3.Push(1, 1); t3.Push(0, 1); t3.Push(0x3FAu, 12);
            (uint refCol, uint hCol)[] hRows = { (1u, 4u), (2u, 5u), (6u, 10u), (7u, 11u) };
            foreach (var (rc, hc) in hRows)
            {
                uint m = (1u << (int)rc) | (1u << (int)hc);
                t3.Push(m, 12);
                for (int col = 0; col < 12; col++)
                {
                    if ((m & (1u << col)) == 0) continue;
                    t3.Push(col == (int)hc ? 61u : 55u, 6);
                }
            }
            t3.Align8();
            byte[] t3Bytes = t3.ToBytes();

            byte[] prefixRaw = new byte[t241Bytes.Length + t3Bytes.Length];
            Buffer.BlockCopy(t241Bytes, 0, prefixRaw, 0, t241Bytes.Length);
            Buffer.BlockCopy(t3Bytes, 0, prefixRaw, t241Bytes.Length, t3Bytes.Length);
            byte[] prefixCrc = AppendCrc16(prefixRaw);

            // Build Set 1 (2 object channels) and Set 2 (4 height channels)
            int[][] objS = { new int[512], new int[512] };
            int[][] hgtS = { new int[512], new int[512], new int[512], new int[512] };
            for (int s = 0; s < 512; s++)
            {
                objS[0][s] = (s * 41 - 10000);
                objS[1][s] = (-s * 29 + 7000);
                for (int c = 0; c < 4; c++) hgtS[c][s] = ((c + 1) * 500 + s * 11);
            }
            byte[] set1 = BuildSyntheticBareChSet(2, 24, 24, 12, 2, 256, 12, 1, isAlternate: true, false, 0, 0, 0, objS, null);
            byte[] set2 = BuildSyntheticBareChSet(4, 24, 24, 12, 2, 256, 12, 1, isAlternate: true, false, 0, 0, 0, hgtS, null);

            // Assemble outer control (tag 0xC2, 8 bytes, common_bit=20 -> fieldWidth=6 at bit 9..14, geom at bit 20..32: segLog2=1, sampLog2=8, navBits-1=11)
            // controlStart = prefixCrc.Length + 6; offsetBias = controlStart + 12; firstHdrOff = controlStart + 8;
            // innerMarker (6 B) + innerCtrl (8 B) = 14 B between set1 and set2!
            // secondHdrOff = firstHdrOff + set1.Length + 14; deltaFromBias = secondHdrOff - offsetBias = (set1.Length + 10)
            // Ensure (set1.Length + 10) is even by padding 0 or 1 byte before innerMarker, and fits in 6 bits * 2 (or use common_bit=24 -> fieldWidth=10 -> up to 2046 B!)
            int padBeforeInner = ((set1.Length + 10) & 1) != 0 ? 1 : 0;
            int spanBytes = set1.Length + padBeforeInner + 10;
            int encodedSpan = spanBytes / 2;
            var oc = new BitWriter();
            oc.Push(0xC2, 8);
            oc.Push(0, 1); // bit 8
            oc.Push((uint)encodedSpan, 11); // bits 9..19 (fieldWidth = 25 - 14 = 11, supports up to 4094 B!)
            oc.Push(0, 5); // bits 20..24
            oc.Push(1, 4); // bit 25..28: segLog2 = 1 (2 segs)
            oc.Push(8, 4); // bit 29..32: sampLog2 = 8 (256 samp)
            oc.Push(11, 5); // bit 33..37: navBits - 1 = 11 (12 bits)
            oc.Push(0, 26); // pad to 8 bytes (64 bits)
            byte[] outerCtrl = oc.ToBytes();

            var ic = new BitWriter();
            ic.Push(0, 20); // bit 20..32 (unique in 19..26)
            ic.Push(1, 4);  // segLog2 = 1
            ic.Push(8, 4);  // sampLog2 = 8
            ic.Push(11, 5); // navBits - 1 = 11
            ic.Push(0, 31); // pad to 8 bytes
            byte[] innerCtrl = ic.ToBytes();

            using var altMs = new MemoryStream();
            altMs.Write(prefixCrc, 0, prefixCrc.Length);
            altMs.Write(new byte[] { 0x03, 0x34, 0x38, 0x8C, 0x4F, 0x00 }, 0, 6);
            altMs.Write(outerCtrl, 0, outerCtrl.Length);
            altMs.Write(set1, 0, set1.Length);
            if (padBeforeInner > 0) altMs.WriteByte(0);
            altMs.Write(new byte[] { 0x02, 0x34, 0x38, 0x8C, 0x4F, 0x00 }, 0, 6);
            altMs.Write(innerCtrl, 0, innerCtrl.Length);
            altMs.Write(set2, 0, set2.Length);
            byte[] altD1Payload = altMs.ToArray();

            var dec = new BareXllChannelSetDecoder { EnableAlternateProfiles = true };
            Assert(dec.DecodeExtensionPayload(altD1Payload, default), $"Alt D1 decode failed: {dec.LastError}");
            Assert(dec.ActiveProfile == DtsXProfile.AltD1 && dec.ChannelCount == 6 && dec.FrameSamples == 512,
                $"Expected AltD1 6ch 512samp, got {dec.ActiveProfile} {dec.ChannelCount}ch");
            Assert(!dec.FoldPlan.HasUnknown, "Mode-0 VBAP object 0 must be resolved by XMode0FoldRenderer!");
            Assert(Math.Abs(dec.FoldPlan.GetGain(1, 0) - 0.9152f) < 5e-4f, $"Mode-0 obj0 L gain mismatch: {dec.FoldPlan.GetGain(1, 0)}");
            Assert(Math.Abs(dec.FoldPlan.GetGain(2, 1) - (23170f / 32768f)) < 1e-4f, "Mode-1 obj1 R gain mismatch");
            for (int s = 0; s < 512; s++)
            {
                Assert(dec.GetChannel(0)[s] == objS[0][s] && dec.GetChannel(1)[s] == objS[1][s], $"Alt D1 obj sample mismatch at {s}");
                for (int h = 0; h < 4; h++)
                    Assert(dec.GetChannel(2 + h)[s] == hgtS[h][s], $"Alt D1 height {h} mismatch at {s}");
            }

            // Verify opt-in guard: when EnableAlternateProfiles == false, D1 is safely rejected (falls back to bed-upmix)
            var decOptOut = new BareXllChannelSetDecoder { EnableAlternateProfiles = false };
            Assert(!decOptOut.DecodeExtensionPayload(altD1Payload, default) && decOptOut.LastError == "alt-disabled",
                "D0-D4 must stay gated behind opt-in EnableAlternateProfiles");

            // 3. Verify D0 (5.1+1 object-only + 7.1.4+3 component form 0x04), D3 (7.1.4+4), and D4 (7.1.4+5) metadata parsing!
            byte[] BuildAltMetaOnly(int objCount, uint refMask, bool withHeights, bool mode0First)
            {
                var w = new BitWriter();
                w.Push(0xF1, 8); w.Push(0x40, 8); w.Push(0, 4); w.Push(0, 1); w.Push(1, 4);
                w.Push(1, 1); w.Push(0, 1); w.Push(1, 1); w.Push((uint)(objCount - 1), 4);
                w.Push(0, 1); w.Push(0, 1); w.Push(1, 1); w.Push(1, 1); w.Push(0, 2); w.Push(0, 3);
                w.Push(refMask == DtsXMetadataParser.ReferenceMask51 ? 0u : 2u, 3);
                w.Push(refMask, refMask == DtsXMetadataParser.ReferenceMask51 ? 4 : 12);
                w.Push(0, 8);
                int colsN = refMask == DtsXMetadataParser.ReferenceMask51 ? 6 : 8;
                uint dfVal = refMask == DtsXMetadataParser.ReferenceMask51 ? 1u : 3u;
                for (int i = 0; i < objCount; i++)
                {
                    uint m = (i == 0 && mode0First) ? 0u : 1u;
                    w.Push(1, 1); w.Push(dfVal, 2); w.Push((uint)i, 3); w.Push(m, 2); w.Push(0, 10);
                }
                for (int i = 0; i < objCount; i++)
                {
                    bool isM0 = (i == 0 && mode0First);
                    if (isM0) w.Push(1, 4); else w.Push(0, 3);
                    w.Push(0x20, 7); w.Push(1, 1); w.Push(1, 1); w.Push(0, 2); w.Push(61, 6);
                    w.Push(63, 6); w.Push((uint)(100 + i * 10), 8); w.Push(64, 7); w.Push(0, 1);
                    if (!isM0)
                    {
                        w.Push(1, 1); w.Push(0, 1); w.Push(1u << 1, colsN); w.Push(55, 6);
                    }
                }
                w.Push(0, 1);
                w.Align8();
                byte[] p1 = w.ToBytes();
                byte[] fullP = p1;
                if (withHeights)
                {
                    fullP = new byte[p1.Length + t3Bytes.Length];
                    Buffer.BlockCopy(p1, 0, fullP, 0, p1.Length);
                    Buffer.BlockCopy(t3Bytes, 0, fullP, p1.Length, t3Bytes.Length);
                }
                byte[] crcd = AppendCrc16(fullP);
                byte[] wrapped = new byte[crcd.Length + 6];
                Buffer.BlockCopy(crcd, 0, wrapped, 0, crcd.Length);
                wrapped[crcd.Length] = withHeights ? (byte)0x03 : (byte)0x01;
                Buffer.BlockCopy(new byte[] { 0x34, 0x38, 0x8C, 0x4F, 0x00 }, 0, wrapped, crcd.Length + 1, 5);
                return wrapped;
            }

            var xm = new XMetadata();
            // D0 5.1+1 object-only
            Assert(DtsXMetadataParser.TryParse(BuildAltMetaOnly(1, DtsXMetadataParser.ReferenceMask51, false, false), 1, xm, out var errD0) && xm.Profile == DtsXProfile.AltD0 && xm.SourceCount == 1, $"D0 5.1+1 failed: {errD0}");
            // D3 7.1.4+4
            Assert(DtsXMetadataParser.TryParse(BuildAltMetaOnly(4, DtsXMetadataParser.ReferenceMask71, true, false), 8, xm, out var errD3) && xm.Profile == DtsXProfile.AltD3 && xm.SourceCount == 8, $"D3 7.1.4+4 failed: {errD3}");
            // D4 7.1.4+5
            Assert(DtsXMetadataParser.TryParse(BuildAltMetaOnly(5, DtsXMetadataParser.ReferenceMask71, true, false), 9, xm, out var errD4) && xm.Profile == DtsXProfile.AltD4 && xm.SourceCount == 9, $"D4 7.1.4+5 failed: {errD4}");

            // D0 7.1.4+3 component form (0x04): C (az=120->0deg), L (az=100->-30deg), R (az=140->+30deg)
            var cw = new BitWriter();
            cw.Push(0xF1, 8); cw.Push(0x40, 8); cw.Push(0, 4); cw.Push(0, 1); cw.Push(1, 4);
            cw.Push(1, 1); cw.Push(0, 1); cw.Push(1, 1); cw.Push(0, 4); // count=1 -> 0xD0
            cw.Push(0, 1); cw.Push(0, 1); cw.Push(1, 1); cw.Push(1, 1); cw.Push(0, 2); cw.Push(0, 3);
            cw.Push(2, 3); cw.Push(DtsXMetadataParser.ReferenceMask71, 12); cw.Push(0x04, 8); // component form!
            cw.Push(1, 1); cw.Push(1, 2); cw.Push(0x81000u, 20); cw.Push(0x00940u, 20);
            cw.Push(3, 4); cw.Push(0x20, 7); cw.Push(1, 1); cw.Push(1, 1);
            uint[] compAz = { 120u, 100u, 140u };
            for (int ci = 0; ci < 3; ci++)
            {
                cw.Push(0, 2); cw.Push(61, 6); cw.Push(63, 6); cw.Push(compAz[ci], 8); cw.Push(60, 7); cw.Push(0, 1);
                cw.Push(ci < 2 ? 3u : 0u, 2);
            }
            cw.Align8();
            byte[] compP = cw.ToBytes();
            byte[] compFull = new byte[compP.Length + t3Bytes.Length];
            Buffer.BlockCopy(compP, 0, compFull, 0, compP.Length);
            Buffer.BlockCopy(t3Bytes, 0, compFull, compP.Length, t3Bytes.Length);
            byte[] compCrc = AppendCrc16(compFull);
            byte[] compWrap = new byte[compCrc.Length + 6];
            Buffer.BlockCopy(compCrc, 0, compWrap, 0, compCrc.Length);
            Buffer.BlockCopy(new byte[] { 0x03, 0x34, 0x38, 0x8C, 0x4F, 0x00 }, 0, compWrap, compCrc.Length, 6);
            Assert(DtsXMetadataParser.TryParse(compWrap, 7, xm, out var errComp) && xm.Profile == DtsXProfile.AltD0 && xm.SourceCount == 7, $"D0 7.1.4+3 component form failed: {errComp}");
            Assert(xm.Sources[0].FoldKnown && xm.Sources[1].FoldKnown && xm.Sources[2].FoldKnown, "D0 3-component folds (C,L,R) must be unity known");

            // 4. Verify FoldPlan.CleanChannel24InPlace exact Q15 integer unfold (0 LSB error!)
            var fp = new FoldPlan();
            fp.ResetAllUnknown(0);
            fp.SourceCount = 4;
            fp.SetStated(1, 0, 23170f / 32768f); // TFL -> L at -3.01 dB
            int[] cleanOrig = new int[512];
            int[] foldedBed = new int[512];
            int[][] srcH = { new int[512], new int[512], new int[512], new int[512] };
            for (int s = 0; s < 512; s++)
            {
                cleanOrig[s] = (s * 12345 - 3000000) % 4000000;
                srcH[0][s] = (s * 23456 - 2000000) % 3000000;
                foldedBed[s] = cleanOrig[s] + BareXllChannelSetDecoder.Rmul15(srcH[0][s], 23170);
            }
            fixed (int* bp = foldedBed) fp.CleanChannel24InPlace(1, bp, srcH, 512);
            for (int s = 0; s < 512; s++)
                Assert(foldedBed[s] == cleanOrig[s], $"Q15 unfold must be bit-exact 0 LSB at s={s}: {foldedBed[s]} vs {cleanOrig[s]}");
        }

        // ---------------------------------------------------------------------
        // Krok 1 Test #4: Corruption (CRC/truncation), nfreqbands>1, PBR 256KiB guard, lbrSz, DtsSyncFramer
        // ---------------------------------------------------------------------
        public static void TestHardeningCrcTruncationFreqPbrLbrAndFramer()
        {
            var dec = new BareXllChannelSetDecoder();

            // 1. FastBitReader OOB guard
            byte[] tiny = { 0xAB, 0xCD };
            fixed (byte* p = tiny)
            {
                var br = new FastBitReader(p, tiny.Length, 0);
                Assert(br.Rb(16) == 0xABCDu && !br.Overflowed, "Valid 16-bit read failed");
                uint oob = br.Rb(1);
                Assert(oob == 0u && br.Overflowed, "OOB Rb(1) must set Overflowed without crash");
                int rOob = br.GetRice(2);
                Assert(rOob == 0 && br.Overflowed, "OOB GetRice must set Overflowed");
            }

            // 2. Truncation fuzzing on real DTS:X frame (every prefix length 0..128 + corrupted CRC)
            byte[] realDts = File.ReadAllBytes(@"E:\tmp\dtsx_spatial_rd\samples\mov_dtsx_71_10s.dts");
            Assert(DtsSyncFramer.TryReadNextFrame(realDts, 0, out var fr0) && fr0.CoreLength > 0 && fr0.ExssLength > 0,
                "DtsSyncFramer must extract Core+EXSS frame 0");
            byte[] oneExss = realDts.AsSpan(fr0.ExssOffset, fr0.ExssLength).ToArray();

            for (int trunc = 0; trunc < Math.Min(128, oneExss.Length); trunc++)
            {
                dec.Reset();
                bool ok = dec.FeedExssPacket(oneExss.AsSpan(0, trunc), out _);
                Assert(!ok, $"Truncated EXSS ({trunc} B) must not decode");
            }

            // Flip 1 bit in Standard 0x02000850 wrapper -> must fail CRC cleanly!
            var info0 = ExssMiniParser.InspectPacket(realDts.AsSpan(fr0.StartOffset, fr0.TotalLength));
            Assert(info0.DtsXDetected && info0.SyncwordOffset > 4096,
                $"Real DTS:X syncword must be detected past 4096 B! got off={info0.SyncwordOffset}");
            byte[] corruptFrame = realDts.AsSpan(fr0.StartOffset, fr0.TotalLength).ToArray();
            corruptFrame[info0.SyncwordOffset + 10] ^= 0x01; // corrupt Type-2 metadata CRC
            dec.Reset();
            Assert(!dec.FeedAccessUnit(corruptFrame), "Corrupted wrapper CRC must fail closed");

            // 3. nfreqbands > 1 (freq = 192 kHz -> freqIdx = 14) must safely fail with xll-nfreqbands-gt-1
            uint[] stdMasks = { 1u << 1, 1u << 2, 1u << 4, 1u << 5 };
            uint[] stdCodes = { 55u, 55u, 55u, 55u };
            byte[] wrap22 = BuildStandardType2Wrapper(stdMasks, stdCodes);
            int[][] z4 = { new int[512], new int[512], new int[512], new int[512] };
            byte[] chs192 = BuildSyntheticBareChSet(4, 24, 24, freqIdx: 14, 2, 256, 12, 2, false, false, 0, 0, 0, z4, null);
            byte[] full192 = new byte[22 + chs192.Length];
            Buffer.BlockCopy(wrap22, 0, full192, 0, 22);
            Buffer.BlockCopy(chs192, 0, full192, 22, chs192.Length);
            var geom192 = new XllCommonGeom { FrameSize = 4096, NChSets = 2, NFrameSegs = 2, NSegSamplesLog2 = 8, NSegSamples = 256, NFrameSamples = 512, SegSizeNBits = 12 };
            fixed (byte* p192 = full192)
            {
                Assert(!dec.DecodeStandardPayload(p192, full192.Length, geom192), "192 kHz (nfreqbands>1) must reject");
                Assert(dec.LastError == "xll-nfreqbands-gt-1", $"Expected xll-nfreqbands-gt-1, got {dec.LastError}");
            }

            // 4. ExssMiniParser lbrSz offset calculation test (synthetic EXSS with ExssLbr + ExssXll)
            var ew = new BitWriter();
            ew.Push(ExssMiniParser.SyncExss, 32);
            ew.Push(0, 8); // user_defined
            ew.Push(0, 2); // exss_idx
            ew.Push(0, 1); // wide = 0
            ew.Push(31, 8); // hdrSize = 32 bytes
            ew.Push(255, 16); // exssSize = 256 bytes
            ew.Push(0, 1); // stat = false
            ew.Push(223, 16); // assetSize = 224 bytes
            ew.Push(15, 9); // descrSz = 16 bytes
            ew.Push(0, 3); // asset_index
            ew.Push(0, 1); // drc = false
            ew.Push(0, 1); // dialnorm = false
            ew.Push(0, 2); // cmode = 0
            ew.Push(0x300u, 12); // ExssLbr (0x100) | ExssXll (0x200)
            ew.Push(63, 14); // lbrSz = 64 bytes
            ew.Push(0, 1); // lbr_sync_present = 0
            ew.Push(99, 16); // xllSz = 100 bytes
            ew.Push(0, 1); // xllSync = 0
            ew.Push(0, 3); // hd_stream_id
            ew.Align8();
            byte[] exLbrHdr = ew.ToBytes();
            byte[] exLbrPkt = new byte[256];
            Buffer.BlockCopy(exLbrHdr, 0, exLbrPkt, 0, exLbrHdr.Length);
            fixed (byte* pEx = exLbrPkt)
            {
                Assert(ExssMiniParser.TryParseExss(pEx, exLbrPkt.Length, out var exRes), "Synthetic EXSS with LBR must parse");
                Assert(exRes.LbrSize == 64 && exRes.XllSize == 100 && exRes.XllOffset == 32 + 64,
                    $"Expected XllOffset=96 (hdr 32 + lbr 64), got {exRes.XllOffset} (lbr={exRes.LbrSize})");
            }

            // 5. PBR 256 KiB overflow guard: feed repeated packets with xllDelay=100 -> must cap & reset cleanly without exception
            byte[] bigExss = BuildSyntheticExssWithXllDelay(xllPayloadBytes: 32768, delayFrames: 100);
            dec.Reset();
            bool hitOverflow = false;
            for (int i = 0; i < 12; i++)
            {
                dec.FeedExssPacket(bigExss, out _);
                if (dec.LastError == "pbr-overflow") { hitOverflow = true; break; }
            }
            Assert(hitOverflow && dec.PbrBufferedBytes == 0, $"PBR overflow guard must trigger & reset cleanly (lastErr={dec.LastError}, buf={dec.PbrBufferedBytes})");
        }

        private static byte[] BuildSyntheticExssWithXllDelay(int xllPayloadBytes, int delayFrames)
        {
            int hdrSize = 32;
            int totalSize = hdrSize + xllPayloadBytes;
            var ew = new BitWriter();
            ew.Push(ExssMiniParser.SyncExss, 32);
            ew.Push(0, 8); ew.Push(0, 2); ew.Push(1, 1); // wide = 1 (12-bit hdr, 20-bit size)
            ew.Push((uint)(hdrSize - 1), 12);
            ew.Push((uint)(totalSize - 1), 20);
            ew.Push(0, 1); // stat = false
            ew.Push((uint)(xllPayloadBytes - 1), 20);
            ew.Push(15, 9); ew.Push(0, 3);
            ew.Push(0, 1); ew.Push(0, 1);
            ew.Push(1, 2); // cmode = 1 (XLL only)
            ew.Push((uint)(xllPayloadBytes - 1), 20);
            ew.Push(1, 1); // xllSync = true
            ew.Push(0, 4); // pbr buf size
            ew.Push(7, 5); // delay bits = 8
            ew.Push((uint)delayFrames, 8);
            ew.Push(0, 20); // sync offset = 0
            ew.Push(0, 3); // hd_stream_id
            ew.Align8();
            byte[] hdr = ew.ToBytes();
            byte[] pkt = new byte[totalSize];
            Buffer.BlockCopy(hdr, 0, pkt, 0, hdr.Length);
            return pkt;
        }

        // ---------------------------------------------------------------------
        // Krok 2 Test #5: AudioBitstreamInspector (>4096 B, 0x02000850 + D0-D4) + TrueHD OAMD 5.1.2 + Real DTS:X MKV Remux + F0 Gate
        // ---------------------------------------------------------------------
        public static void TestPhase15InspectorTrueHdOamdAndDtsXRemux()
        {
            // 1. AudioBitstreamInspector detects real DTS:X syncword past 4096 B AND D0..D4 past 8192 B
            byte[] realDts = File.ReadAllBytes(@"E:\tmp\dtsx_spatial_rd\samples\mov_dtsx_71_10s.dts");
            Assert(DtsSyncFramer.TryReadNextFrame(realDts, 0, out var fr0), "Sync frame 0");
            var metaReal = AudioBitstreamInspector.Inspect("dts", realDts.AsSpan(fr0.StartOffset, fr0.TotalLength));
            Assert(metaReal.DtsHdMaDetected && metaReal.DtsXDetected && metaReal.DtsXProfile == "standard-714",
                $"Inspector must detect real DTS:X past 4096 B: {metaReal}");

            // Synthetic D0..D4 past byte 8192 (with valid alt prefix CRC-16 + marker)
            byte[] d3Prefix = new byte[20];
            d3Prefix[0] = 0xF1; d3Prefix[1] = 0x40; d3Prefix[2] = 0x00; d3Prefix[3] = 0xD3;
            byte[] d3WithCrc = AppendCrc16(d3Prefix);
            byte[] bigD3 = new byte[9000];
            Buffer.BlockCopy(d3WithCrc, 0, bigD3, 8200, d3WithCrc.Length);
            Buffer.BlockCopy(new byte[] { 0x03, 0x34, 0x38, 0x8C, 0x4F, 0x00 }, 0, bigD3, 8200 + d3WithCrc.Length, 6);
            var metaD3 = AudioBitstreamInspector.Inspect("dts", bigD3);
            Assert(metaD3.DtsXDetected && metaD3.DtsXProfile == "alt-d3", $"Inspector must detect D3 past 8192 B: {metaD3}");

            // 2. Real TrueHD Atmos 4th-substream OAMD decoding into 5.1.2 IAMF (pure managed C#, 0 native deps!)
            string thdAtmosPath = @"E:\tmp\phase0_probe\truehd_atmos.thd";
            if (File.Exists(thdAtmosPath))
            {
                byte[] thdBytes = File.ReadAllBytes(thdAtmosPath);
                var thdTelemetry = new SpatialTelemetryState();
                using var thdPipe = new TrueHdOamd512Pipeline(thdTelemetry);
                var resampler = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 8, 0, "elevate-surrounds");
                int tus = 0;
                long bedEnergy = 0;
                // Push in 4 KiB chunks to exercise streaming TrueHdExtractor
                for (int o = 0; o < thdBytes.Length; o += 4096)
                {
                    int len = Math.Min(4096, thdBytes.Length - o);
                    thdPipe.PushPacket(thdBytes.AsSpan(o, len), resampler, f960 =>
                    {
                        tus++;
                        for (int s = 0; s < 960; s++)
                            bedEnergy += Math.Abs((int)f960[s * 8 + 0]) + Math.Abs((int)f960[s * 8 + 1]);
                    });
                }
                Assert(thdTelemetry.ActiveMode == SpatialModes.TrueHdOamd && thdTelemetry.TrueHdOamdFrames > 100,
                    $"Expected truehd-oamd on real Atmos bitstream, got {thdTelemetry.ActiveMode} ({thdTelemetry.TrueHdOamdFrames} frames)");
                // Note: truehd_atmos.thd's 4 elevated OAMD objects carry -114 dBFS dither (maxAbs=16 in 24-bit = 0 in 16-bit);
                // Fix #2's OAMD lock hold prevents pre-OAMD bed-upmix leakage into TFL/TFR, so assert 0 bed-upmix,
                // >150 OAMD TUs with full bed energy, and >=4 active elevated OAMD objects (z > 0.8).
                Assert(thdTelemetry.BedUpmixFrames == 0,
                    $"Expected 0 pre-OAMD bed-upmix frames on Atmos bitstream, got {thdTelemetry.BedUpmixFrames}");
                Assert(tus > 150 && bedEnergy > 0 && thdTelemetry.HeightObjCount >= 4 && thdTelemetry.HeightObjMaxZ > 0.8f,
                    $"Expected >150 OAMD IAMF frames, bedEnergy>0 & >=4 elevated OAMD objects, tus={tus} bedE={bedEnergy} hObjs={thdTelemetry.HeightObjCount} maxZ={thdTelemetry.HeightObjMaxZ:F2}");
                Console.WriteLine($"       -> Real TrueHD Atmos OAMD -> 5.1.2: mode={thdTelemetry.ActiveMode}, oamdAus={thdTelemetry.TrueHdOamdFrames}, bedUpmix=0, iamfTus={tus}, bedEnergy={bedEnergy:N0}, heightObjs={thdTelemetry.HeightObjCount} (maxZ={thdTelemetry.HeightObjMaxZ:F2})");
            }

            // 3. Real DTS:X 7.1.4 MKV (DTSX Emulator.mkv with PBR 0..18) -> Probe + RemuxToIamf512Fmp4 + F0 recovery gate!
            string dtsxMkv = @"E:\tmp\dtsx_spatial_rd\samples\DTSX Emulator.mkv";
            if (File.Exists(dtsxMkv))
            {
                using var fs = File.OpenRead(dtsxMkv);
                using var src = new StreamRangeSource(fs);
                var probe = SourceRemuxer.ProbeSource(src);
                Assert(probe.Ok && probe.DtsHdMaDetected && probe.DtsXDetected && probe.DtsXProfile == "standard-714" && probe.ExpectedSpatialMode == SpatialModes.DtsXXllX714,
                    $"DTSX Emulator.mkv probe must detect DTS:X Standard 7.1.4! got {probe}");

                using var enc = new OfflineSilenceOpus512Encoder(640_000);
                using var msOut = new MemoryStream();
                var dtsTel = new SpatialTelemetryState();
                // Remux bounded first ~2.5 MiB (several hundred DTS:X frames + F0 recovery + PBR!)
                var sum = SourceRemuxer.RemuxToIamf512Fmp4(src, msOut, enc, new RemuxOptions
                {
                    AllowFfmpegCli = true,
                    MaxOutputBytes = 2 * 1024 * 1024,
                    Telemetry = dtsTel
                });
                Assert(sum.Ok && sum.SpatialMode == SpatialModes.DtsXXllX714, $"Expected dtsx-xllx-714, got {sum}");
                Assert(dtsTel.F0RecoveryGatedFrames >= 1, $"F0 recovery gate must have engaged at least once, got {dtsTel.F0RecoveryGatedFrames}");
                Assert(dtsTel.DtsX714Frames >= 50, $"Expected >=50 unfolded DTS:X 7.1.4 frames, got {dtsTel.DtsX714Frames}");
                var val = Fmp4Muxer.ValidateFmp4(msOut.ToArray());
                Assert(val.Ok && val.HasIamfTrack, $"DTS:X remuxed fMP4 must validate: {val.Error}");
                Console.WriteLine($"       -> Real DTSX Emulator.mkv Phase 1.5 remux: mode={sum.SpatialMode}, xllxFrames={dtsTel.DtsX714Frames}, f0Gated={dtsTel.F0RecoveryGatedFrames}, tus={sum.AudioTemporalUnitsMuxed}");
            }
        }

        // ---------------------------------------------------------------------
        // Review Hardening Tests: Real D0/D1/D3 corpus vectors, PBR mid-stream seek
        // (including frame 8082 sync=false F0 gate), corrupt-packet lock, phase-desync
        // fail-closed guard, D0 5.1+1 6ch bed, DtsSyncFramer split-EXSS, & Pipeline 0 B GC!
        // ---------------------------------------------------------------------
        private sealed class RefBedMockDecoder24 : IAudioFrameDecoder24
        {
            private readonly int[][] _frames; // each frame: 512 * ch interleaved 24-bit
            private readonly bool _sync;
            private readonly int _dropAtPacket;
            private int _idx;
            private int _pktCalls;

            public RefBedMockDecoder24(int[][] frames, int channels, bool isSynchronous, int dropAtPacket = -1)
            {
                _frames = frames;
                Channels = channels;
                _sync = isSynchronous;
                _dropAtPacket = dropAtPacket;
            }

            public string BackendName => _sync ? "mock-lavc-s24" : "mock-gst-s24";
            public string CodecName => "dts";
            public int Channels { get; }
            public int SampleRate => 48000;
            public bool IsSynchronous => _sync;

            public void DecodePacket(ReadOnlySpan<byte> compressedPacket, List<short> interleavedS16Out, out int outChannels, out int outSampleRate)
            {
                outChannels = Channels; outSampleRate = 48000;
                int call = _pktCalls++;
                if (call == _dropAtPacket || _idx >= _frames.Length) return;
                int[] fr = _frames[_idx++];
                for (int i = 0; i < fr.Length; i++) interleavedS16Out.Add((short)(fr[i] >> 8));
            }

            public void DecodePacket24(ReadOnlySpan<byte> compressedPacket, List<int> interleavedS24Out, out int outChannels, out int outSampleRate)
            {
                outChannels = Channels; outSampleRate = 48000;
                int call = _pktCalls++;
                if (call == _dropAtPacket || _idx >= _frames.Length) return;
                int[] fr = _frames[_idx++];
                for (int i = 0; i < fr.Length; i++) interleavedS24Out.Add(fr[i]);
            }

            public void Flush(List<short> interleavedS16Out, out int outChannels, out int outSampleRate) { outChannels = Channels; outSampleRate = 48000; }
            public void Flush24(List<int> interleavedS24Out, out int outChannels, out int outSampleRate) { outChannels = Channels; outSampleRate = 48000; }
            public void Dispose() { }
        }

        public static void TestRealCorpusD0D1D3AndEdgeGuards()
        {
            // 1. Real Blu-ray/IMAX D0 corpus payloads captured in harletty-bridge/dca xmeta.rs
            byte[] d0Wide = {
                0xf1, 0x40, 0x00, 0xd0, 0x30, 0x28, 0x4b, 0x00, 0xe1, 0x00, 0x25, 0x20, 0xcf, 0x7f, 0x78,
                0x78, 0x80, 0x7d, 0x00, 0x03, 0x00, 0x08, 0x81, 0xf4, 0xe2, 0x1a, 0xc4, 0x04, 0x7f, 0x40,
                0x25, 0xbf, 0xa0, 0x49, 0xbf, 0xa8, 0x81, 0xbf, 0xb1, 0x01, 0xbf, 0xa0, 0x6c, 0x30, 0x03,
                0x34, 0x38, 0x8c, 0x4f, 0x00, 0xb2, 0x6c, 0x06, 0x08, 0x00, 0x49, 0x44, 0x01, 0xc3, 0x7b,
                0xe0, 0x00, 0x00, 0x6a, 0x81, 0x08, 0x00, 0x94, 0xa6, 0x00, 0x00, 0x00, 0x00, 0x02, 0x34,
                0x38, 0x8c, 0x4f, 0x00, 0xc2, 0xc6, 0x03, 0x05, 0x38, 0x00, 0xc6, 0x93, 0x03, 0xcf, 0xef,
                0x7c, 0x02, 0x9c, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xcf, 0xc4, 0x04, 0x00,
                0xd1, 0xcb, 0x80, 0x00, 0x40, 0x00, 0x00,
            };
            byte[] d0Mode0 = {
                0xf1, 0x40, 0x00, 0xd0, 0x30, 0x28, 0x4b, 0x00, 0xe0, 0x00, 0x15, 0x26, 0x7b, 0xfb, 0xc3,
                0xc0, 0x03, 0x00, 0x08, 0x81, 0xf4, 0xe2, 0x1a, 0xc4, 0x04, 0x7f, 0x40, 0xa5, 0xe7, 0xb3,
                0x05, 0x27, 0x9e, 0xcc, 0x88, 0x53, 0x79, 0xec, 0x42, 0x4d, 0xe7, 0xa0, 0xd8, 0x71, 0x03,
                0x34, 0x38, 0x8c, 0x4f, 0x00, 0xb2, 0x6c, 0x06, 0x08, 0x00, 0x49, 0x44, 0x01, 0xc3, 0x7b,
                0xe0, 0x00, 0x00, 0x6a, 0x81, 0x08, 0x00, 0x94, 0xa6, 0x00, 0x00, 0x00, 0x00, 0x02, 0x34,
                0x38, 0x8c, 0x4f, 0x00, 0xc2, 0xc6, 0x03, 0x05, 0x38, 0x00, 0xc6, 0x93, 0x03, 0xcf, 0xef,
                0x7c, 0x02, 0x9c, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xcf, 0xc4, 0x04, 0x00,
                0xd1, 0xcb, 0x80, 0x00, 0x40, 0x00, 0x00,
            };
            byte[] d0ThreeComp = {
                0xf1, 0x40, 0x00, 0xd0, 0x30, 0x28, 0x4b, 0x04, 0xb0, 0x20, 0x00, 0x01, 0x28, 0x06, 0x83,
                0x3d, 0xfd, 0xe1, 0xe3, 0x3d, 0xfd, 0x91, 0xe3, 0x3d, 0xfe, 0x31, 0xe0, 0x03, 0x00, 0x08,
                0x81, 0xf4, 0xe2, 0x1a, 0xc4, 0x04, 0x7f, 0x40, 0x25, 0xbf, 0xa0, 0x49, 0xbf, 0xa8, 0x81,
                0xbf, 0xb1, 0x01, 0xbf, 0xa0, 0x28, 0x3f, 0x03, 0x34, 0x38, 0x8c, 0x4f, 0x00, 0xb2, 0x7c,
                0x06, 0x08, 0x04, 0x12, 0x67, 0x02, 0x4b, 0xde, 0xf8, 0x05, 0x20, 0x00, 0x00, 0x0b, 0xb4,
                0x08, 0x00, 0x94, 0xa6, 0x80, 0x00, 0x40, 0x00, 0x00, 0x00, 0x02, 0x34, 0x38, 0x8c, 0x4f,
                0x00, 0xc2, 0xc6, 0x03, 0x04, 0x38, 0x00, 0xf1, 0xa3, 0x03, 0xcf, 0xef, 0x7c, 0x02, 0x9c,
                0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xcf, 0xc4, 0x08, 0x00, 0x94, 0xa6, 0x80,
                0x00, 0x40, 0x00, 0x00,
            };

            var dec = new BareXllChannelSetDecoder { EnableAlternateProfiles = true };
            Assert(dec.DecodeExtensionPayload(d0Wide, default) && dec.ActiveProfile == DtsXProfile.AltD0 && dec.ChannelCount == 5 && !dec.FoldPlan.HasUnknown,
                $"Real corpus D0_WIDE_OPTIONS_PAYLOAD failed: {dec.LastError}");
            Assert(dec.DecodeExtensionPayload(d0Mode0, default) && dec.ActiveProfile == DtsXProfile.AltD0 && dec.ChannelCount == 5 && !dec.FoldPlan.HasUnknown,
                $"Real corpus D0_MODE_ZERO_PAYLOAD failed: {dec.LastError}");
            Assert(dec.DecodeExtensionPayload(d0ThreeComp, default) && dec.ActiveProfile == DtsXProfile.AltD0 && dec.ChannelCount == 7 && !dec.FoldPlan.HasUnknown,
                $"Real corpus D0_THREE_COMPONENT_PAYLOAD failed: {dec.LastError}");

            // Real D1 (2 forms) & D3 corpus metadata prefixes from harletty-bridge/dca xll.rs
            byte[][] realPrefixes = {
                new byte[] {
                    0xf1, 0x40, 0x00, 0xd1, 0x30, 0x28, 0x4b, 0x00, 0xe0, 0x00, 0x39, 0x00, 0x01, 0x41,
                    0x9e, 0xfe, 0xc3, 0x10, 0x28, 0x33, 0xdf, 0xe3, 0xe2, 0x00, 0x03, 0x00, 0x08, 0x81,
                    0xf4, 0xe2, 0x1a, 0xc4, 0x04, 0x7f, 0x40, 0x25, 0xbf, 0xa0, 0x49, 0xbf, 0xa8, 0x81,
                    0xbf, 0xb1, 0x01, 0xbf, 0xa0, 0xd6, 0xe3, 0x03, 0x34, 0x38, 0x8c, 0x4f, 0x00
                },
                new byte[] {
                    0xf1, 0x40, 0x00, 0xd1, 0x30, 0x28, 0x4b, 0x00, 0xe1, 0x00, 0x39, 0x40, 0x00, 0x83,
                    0x3d, 0xfc, 0x5e, 0x7a, 0x30, 0xf5, 0x50, 0x83, 0x3d, 0xff, 0x66, 0x72, 0x30, 0x53,
                    0xd0, 0x03, 0x00, 0x08, 0x81, 0xf4, 0xe2, 0x1a, 0xc4, 0x04, 0x7f, 0x40, 0x25, 0xbf,
                    0xa0, 0x49, 0xbf, 0xa8, 0x81, 0xbf, 0xb1, 0x01, 0xbf, 0xa0, 0x09, 0x98, 0x03, 0x34,
                    0x38, 0x8c, 0x4f, 0x00
                },
                new byte[] {
                    0xf1, 0x40, 0x00, 0xd3, 0x30, 0x28, 0x4b, 0x00, 0xe1, 0x00, 0x39, 0x40, 0x0e, 0x90,
                    0x03, 0xb4, 0x00, 0x08, 0x33, 0xdf, 0xc5, 0xe7, 0xa3, 0x0f, 0x55, 0x08, 0x33, 0xdf,
                    0xf6, 0x67, 0x23, 0x05, 0x3d, 0x08, 0x33, 0xdf, 0xc5, 0x1e, 0x21, 0x0f, 0x42, 0x0c,
                    0xf7, 0xfd, 0xc7, 0x88, 0x83, 0xd0, 0x03, 0x00, 0x08, 0x81, 0xf4, 0xe2, 0x1a, 0xc4,
                    0x04, 0x7f, 0x40, 0x25, 0xbf, 0xa0, 0x49, 0xbf, 0xa8, 0x81, 0xbf, 0xb1, 0x01, 0xbf,
                    0xa0, 0xd8, 0x72, 0x03, 0x34, 0x38, 0x8c, 0x4f, 0x00
                }
            };
            int[] expectedSrcCnt = { 6, 6, 8 };
            var xm = new XMetadata();
            for (int i = 0; i < realPrefixes.Length; i++)
            {
                Assert(DtsXMetadataParser.TryParse(realPrefixes[i], expectedSrcCnt[i], xm, out string err),
                    $"Real corpus prefix #{i} failed: {err}");
            }

            // 2. FastBitReader null & overflow guards
            var nullBr = new FastBitReader(null, 16, 0);
            Assert(nullBr.Overflowed && nullBr.Rb(8) == 0u, "FastBitReader(null) must immediately mark Overflowed");

            // 3. DtsSyncFramer must NOT split Core from an incomplete EXSS in a streaming buffer
            byte[] realDts = File.ReadAllBytes(@"E:\tmp\dtsx_spatial_rd\samples\mov_dtsx_71_10s.dts");
            Assert(DtsSyncFramer.TryReadNextFrame(realDts, 0, out var fullFr) && fullFr.ExssLength > 20, "Need full Core+EXSS frame");
            Assert(!DtsSyncFramer.TryReadNextFrame(realDts.AsSpan(0, fullFr.CoreLength + 8), 0, out _),
                "DtsSyncFramer must return false when EXSS header after Core is incomplete");
            Assert(!DtsSyncFramer.TryReadNextFrame(realDts.AsSpan(0, fullFr.CoreLength + fullFr.ExssLength - 1), 0, out _),
                "DtsSyncFramer must return false when EXSS payload after Core is truncated by 1 byte");

            // 4. BareXllChannelSetDecoder honors xll_delay_nframes > 0 even when xll_sync_offset == 0
            byte[] exss0 = realDts.AsSpan(fullFr.ExssOffset, fullFr.ExssLength).ToArray();
            ExssParseResult ex0;
            fixed (byte* p = exss0) Assert(ExssMiniParser.TryParseExss(p, exss0.Length, out ex0) && ex0.HasXll, "Parse exss0");
            byte[] delayedExss = BuildSyntheticExssWithXllDelay(ex0.XllSize, delayFrames: 2);
            Buffer.BlockCopy(exss0, ex0.XllOffset, delayedExss, 32, ex0.XllSize);
            dec.Reset();
            Assert(!dec.FeedExssPacket(delayedExss, out _) && dec.LastError == "pbr-buffering",
                "xll_delay=2 with sync_offset=0 must buffer instead of decoding early!");
        }

        public static void TestPbrMidStreamSeekF0GateCorruptPacketAndPipelineZeroGc()
        {
            string dtsPath = @"E:\tmp\dtsx_spatial_rd\samples\dtsx_object_emulator.dts";
            string refPath = @"E:\tmp\dtsx_spatial_rd\dtsx_object_emulator.ref.bin";
            string mkvPath = @"E:\tmp\dtsx_spatial_rd\samples\DTSX Emulator.mkv";
            string thdPath = @"E:\tmp\phase0_probe\truehd_atmos.thd";

            // 1. Mid-stream seek to PBR-active cluster on real DTSX Emulator.mkv (StartSec = 30.0 & 86.1)
            if (File.Exists(mkvPath))
            {
                using var fs = File.OpenRead(mkvPath);
                using var src = new StreamRangeSource(fs);
                using var enc = new OfflineSilenceOpus512Encoder(640_000);
                foreach (double seekSec in new[] { 30.0, 86.1 })
                {
                    using var msOut = new MemoryStream();
                    var tel = new SpatialTelemetryState();
                    var sum = SourceRemuxer.RemuxToIamf512Fmp4(src, msOut, enc, new RemuxOptions
                    {
                        AllowFfmpegCli = true,
                        StartSec = seekSec,
                        MaxOutputBytes = 1024 * 1024,
                        Telemetry = tel
                    });
                    Assert(sum.Ok && sum.SpatialMode == SpatialModes.DtsXXllX714, $"Seek {seekSec}s expected dtsx-xllx-714, got {sum}");
                    Assert(tel.F0RecoveryGatedFrames >= 1 && tel.DtsX714Frames >= 20,
                        $"Seek {seekSec}s expected F0 gate & >=20 unfolded frames, got f0={tel.F0RecoveryGatedFrames} xllx={tel.DtsX714Frames}");
                }
            }

            // 2. Exact frame-8082 seek (xll_sync_present==false, followed by frame 8083 delay==17!) + corrupt packet + phase-desync guard + 0 B GC
            if (File.Exists(dtsPath) && File.Exists(refPath))
            {
                byte[] dts = File.ReadAllBytes(dtsPath);
                byte[] refBytes = File.ReadAllBytes(refPath);

                // Extract frame slices [startOff, len] for all 8,902 packets
                var pktSlices = new List<(int Off, int Len)>(8902);
                int off = 0;
                while (off + 18 < dts.Length)
                {
                    int csz = DtsSyncFramer.TryParseCoreFrameSize(dts, off);
                    if (csz <= 0) break;
                    int exOff = off + csz;
                    int exSz = DtsSyncFramer.TryParseExssFrameSize(dts, exOff);
                    if (exSz <= 0 || exOff + exSz > dts.Length) break;
                    pktSlices.Add((off, csz + exSz));
                    off = exOff + exSz;
                }
                Assert(pktSlices.Count == 8902, $"Expected 8902 emulator packets, got {pktSlices.Count}");

                // Parse reference 8-ch 24-bit beds for frames 8082..8140 from dtsx_object_emulator.ref.bin
                // ref.bin layout per frame: 64B header + 8*512*4 bed(DCA order: C,L,R,LFE,Lsr,Rsr,Lss,Rss? Wait: let's read header & convert!)
                // Actually build exact synthetic folded beds from decoded XLL-X heights so we test 100% deterministic cancellation!
                int startFrame = 8082;
                int runCount = 50;
                var xllOracle = new BareXllChannelSetDecoder();
                // Pre-decode frames 0..8131 to get exact XLL-X heights for 8082..8131
                var oracleHeights = new int[runCount][][];
                for (int i = 0; i < startFrame + runCount; i++)
                {
                    var sl = pktSlices[i];
                    bool ok = xllOracle.FeedAccessUnit(dts.AsSpan(sl.Off, sl.Len));
                    if (i >= startFrame)
                    {
                        int rel = i - startFrame;
                        oracleHeights[rel] = new int[4][];
                        for (int c = 0; c < 4; c++)
                        {
                            oracleHeights[rel][c] = new int[512];
                            if (ok) Array.Copy(xllOracle.GetChannel(c), oracleHeights[rel][c], 512);
                        }
                    }
                }

                // Construct exact 7.1 folded beds (SMPTE: FL=0,FR=1,FC=2,LFE=3,BL=4,BR=5,SL=6,SR=7) with ONLY height leakage folded in!
                // If unfold is aligned to the EXACT frame, FL/FR/BL/BR cancel to 0!
                int[][] foldedBeds = new int[runCount][];
                for (int f = 0; f < runCount; f++)
                {
                    foldedBeds[f] = new int[512 * 8];
                    for (int s = 0; s < 512; s++)
                    {
                        foldedBeds[f][s * 8 + 0] = BareXllChannelSetDecoder.Rmul15(oracleHeights[f][0][s], 23170); // FL <- TFL
                        foldedBeds[f][s * 8 + 1] = BareXllChannelSetDecoder.Rmul15(oracleHeights[f][1][s], 23170); // FR <- TFR
                        foldedBeds[f][s * 8 + 4] = BareXllChannelSetDecoder.Rmul15(oracleHeights[f][2][s], 23170); // BL <- TBL
                        foldedBeds[f][s * 8 + 5] = BareXllChannelSetDecoder.Rmul15(oracleHeights[f][3][s], 23170); // BR <- TBR
                    }
                }

                // 2a) Frame 8082 (sync=false -> frame 8083 delay=17): verify F0 gate triggers on packet 18 (1st XLL frame!)
                //     AND frames 19..49 unfold with ~0 residual leakage on FL/FR/SL/SR while TFL/TFR carry the signal!
                var telSeek = new SpatialTelemetryState();
                using (var mockBed = new RefBedMockDecoder24(foldedBeds, 8, isSynchronous: true))
                using (var pipe = new DtsX512Pipeline(mockBed, enableDtsXObjects: false, telSeek))
                {
                    var resampler = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 8, 0, "direct");
                    long bedLeakAfterLock = 0;
                    long heightOutAfterLock = 0;
                    int framesAfterLock = 0;
                    for (int f = 0; f < runCount; f++)
                    {
                        var sl = pktSlices[startFrame + f];
                        // Inject corrupt garbage bytes mid-stream at f==25 to verify zero drift!
                        if (f == 25)
                            pipe.PushPacket(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77 }, resampler, _ => { });

                        pipe.PushPacket(dts.AsSpan(sl.Off, sl.Len), resampler, f960 =>
                        {
                            if (telSeek.DtsX714Frames >= 4)
                            {
                                framesAfterLock++;
                                for (int s = 0; s < 960; s++)
                                {
                                    bedLeakAfterLock += Math.Abs((int)f960[s * 8 + 0]) + Math.Abs((int)f960[s * 8 + 1]) + Math.Abs((int)f960[s * 8 + 2]) + Math.Abs((int)f960[s * 8 + 3]);
                                    heightOutAfterLock += Math.Abs((int)f960[s * 8 + 4]) + Math.Abs((int)f960[s * 8 + 5]);
                                }
                            }
                        });
                    }
                    Assert(telSeek.F0RecoveryGatedFrames == 1, $"Frame-8082 seek (sync=false + delay=17) MUST gate exactly 1 F0 frame, got {telSeek.F0RecoveryGatedFrames}");
                    Assert(telSeek.DtsX714Frames == runCount - 19, $"Expected {runCount - 19} unfolded frames after delay=17+F0, got {telSeek.DtsX714Frames}");
                    Assert(!pipe.PhaseDesyncTripped, "Aligned seek must NOT trip phase-desync guard");
                    Assert(framesAfterLock > 0 && bedLeakAfterLock == 0 && heightOutAfterLock > 10000,
                        $"Unfolded bed must cancel to 0 leakage (got leak={bedLeakAfterLock}, height={heightOutAfterLock})");
                }

                // 2b) Deliberate 1-frame bed-vs-XLL offset -> phase-desync guard MUST trip and fail closed to bed-upmix!
                int[][] shiftedBeds = new int[runCount][];
                for (int f = 0; f < runCount; f++)
                    shiftedBeds[f] = foldedBeds[Math.Min(runCount - 1, f + 1)];
                var telDesync = new SpatialTelemetryState();
                using (var mockShifted = new RefBedMockDecoder24(shiftedBeds, 8, isSynchronous: false))
                using (var pipeDesync = new DtsX512Pipeline(mockShifted, enableDtsXObjects: false, telDesync))
                {
                    var resampler = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 8, 0, "direct");
                    for (int f = 0; f < runCount; f++)
                    {
                        var sl = pktSlices[startFrame + f];
                        pipeDesync.PushPacket(dts.AsSpan(sl.Off, sl.Len), resampler, _ => { });
                    }
                    Assert(pipeDesync.PhaseDesyncTripped && telDesync.ActiveMode == SpatialModes.BedUpmix,
                        $"1-frame desync MUST trip phase-desync fail-closed guard! tripped={pipeDesync.PhaseDesyncTripped}, mode={telDesync.ActiveMode}");
                }

                // 2c) Steady-state 0 B GC audit for DtsX512Pipeline (after warmup)
                var telGc = new SpatialTelemetryState();
                int[][] steadyBeds = new int[300][];
                for (int i = 0; i < 300; i++) steadyBeds[i] = new int[512 * 8];
                using (var mockSteady = new RefBedMockDecoder24(steadyBeds, 8, isSynchronous: true))
                using (var pipeGc = new DtsX512Pipeline(mockSteady, enableDtsXObjects: false, telGc))
                {
                    var resampler = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 8, 0, "direct");
                    SourceRemuxer.Frame960Callback noop = _ => { };
                    // Warm up first 50 frames (allocates lazy ring slots & cached telemetry string)
                    for (int i = 0; i < 50; i++)
                    {
                        var sl = pktSlices[i];
                        pipeGc.PushPacket(dts.AsSpan(sl.Off, sl.Len), resampler, noop);
                    }
                    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                    long alloc0 = GC.GetAllocatedBytesForCurrentThread();
                    for (int i = 50; i < 250; i++)
                    {
                        var sl = pktSlices[i];
                        pipeGc.PushPacket(dts.AsSpan(sl.Off, sl.Len), resampler, noop);
                    }
                    long allocDelta = GC.GetAllocatedBytesForCurrentThread() - alloc0;
                    Assert(allocDelta == 0, $"DtsX512Pipeline steady state must allocate 0 B/frame, got {allocDelta} B over 200 frames");
                }
            }

            // 3. Steady-state 0 B GC audit for TrueHdOamd512Pipeline on real truehd_atmos.thd!
            if (File.Exists(thdPath))
            {
                byte[] thdBytes = File.ReadAllBytes(thdPath);
                var telThd = new SpatialTelemetryState();
                using var thdPipe = new TrueHdOamd512Pipeline(telThd);
                var resampler = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 8, 0, "elevate-surrounds");
                SourceRemuxer.Frame960Callback noopThd = _ => { };
                int warmLimit = Math.Min(thdBytes.Length / 4, 65536);
                for (int o = 0; o < warmLimit; o += 4096)
                    thdPipe.PushPacket(thdBytes.AsSpan(o, Math.Min(4096, warmLimit - o)), resampler, noopThd);

                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                int endLimit = Math.Min(thdBytes.Length, warmLimit + 262144);
                for (int o = warmLimit; o < endLimit; o += 4096)
                    thdPipe.PushPacket(thdBytes.AsSpan(o, Math.Min(4096, endLimit - o)), resampler, noopThd);
                long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                Assert(telThd.TrueHdOamdFrames > 100, "Expected >100 OAMD frames during GC test");
                Assert(allocDelta == 0, $"TrueHdOamd512Pipeline steady state must allocate 0 B/AU, got {allocDelta} B!");
            }
        }
    }
}
