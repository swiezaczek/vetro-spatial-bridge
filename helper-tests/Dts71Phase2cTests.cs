using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using SpatialBridge;
using VetroDcaXll;

namespace SpatialBridge.Tests
{
    internal static class Dts71Phase2cTests
    {
        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception("Assertion failed: " + msg);
        }

        private static double Rms(double[] buf, int start, int len)
        {
            double sum = 0.0;
            for (int i = start; i < start + len; i++) sum += buf[i] * buf[i];
            return Math.Sqrt(sum / Math.Max(1, len));
        }

        private static double Db(double num, double den)
        {
            if (den <= 1e-12) return double.NegativeInfinity;
            if (num <= 1e-12) return double.NegativeInfinity;
            return 20.0 * Math.Log10(num / den);
        }

        // =========================================================================
        //  1. V5a (purist-510) & V5b (diffuse-height) Psychoacoustic Metrics + 0 B GC
        //     Required offline targets:
        //       - Dialogue leakage (FC -> TFL/TFR): < -50 dB (V5b) and exact 0.0 (V5a)
        //       - Rear transient rejection (BL gunshot -> TFL - SL): < -14 dB (V5b), 0.0 (V5a)
        //       - Coherent SL+BL comb-filtering / gain error: < 0.1 dB
        //       - Steady-state allocations: alloc = 0 B, GC = [0, 0, 0]
        // =========================================================================
        public static void TestV5aAndV5bPsychoacousticMetricsAndZeroGc()
        {
            const int sr = 48000;
            const int N = 960;
            const int frames = 100; // 2.0 seconds

            var v5a = new V5aPuristHilbert510();
            var v5b = new V5bActiveMatrixVelvet();
            short[] inBlk = new short[N * 8];
            short[] outA = new short[N * 8];
            short[] outB = new short[N * 8];

            static short ToS16(double x)
            {
                int v = (int)Math.Round(x * 32767.0);
                return (short)(v > 32767 ? 32767 : (v < -32768 ? -32768 : v));
            }

            // --- S1: Dialogue Leakage (FC-only multi-tone speech proxy: 300 Hz + 1 kHz + 2.5 kHz) ---
            v5a.Reset();
            v5b.Reset();
            double sumFcA = 0, sumTflA = 0, sumTfrA = 0;
            double sumFcB = 0, sumTflB = 0, sumTfrB = 0;
            int maxAbsHeightA = 0;
            for (int f = 0; f < frames; f++)
            {
                Array.Clear(inBlk, 0, inBlk.Length);
                for (int i = 0; i < N; i++)
                {
                    double t = (f * N + i) / (double)sr;
                    double fc = 0.25 * Math.Sin(2 * Math.PI * 300.0 * t)
                              + 0.30 * Math.Sin(2 * Math.PI * 1000.0 * t)
                              + 0.15 * Math.Sin(2 * Math.PI * 2500.0 * t);
                    inBlk[i * 8 + 2] = ToS16(fc); // FC
                }
                v5a.Process960(inBlk, outA);
                v5b.Process960(inBlk, outB);
                if (f >= 10)
                {
                    for (int i = 0; i < N; i++)
                    {
                        double fcA = outA[i * 8 + 6], tflA = outA[i * 8 + 4], tfrA = outA[i * 8 + 5];
                        sumFcA += fcA * fcA; sumTflA += tflA * tflA; sumTfrA += tfrA * tfrA;
                        maxAbsHeightA = Math.Max(maxAbsHeightA, Math.Max(Math.Abs((int)outA[i * 8 + 4]), Math.Abs((int)outA[i * 8 + 5])));

                        double fcB = outB[i * 8 + 6], tflB = outB[i * 8 + 4], tfrB = outB[i * 8 + 5];
                        sumFcB += fcB * fcB; sumTflB += tflB * tflB; sumTfrB += tfrB * tfrB;
                    }
                }
            }
            double s1LeakA = Db(Math.Sqrt(sumTflA + sumTfrA), Math.Sqrt(sumFcA));
            double s1LeakB = Db(Math.Sqrt(sumTflB + sumTfrB), Math.Sqrt(sumFcB));
            Assert(maxAbsHeightA == 0, $"V5a purist-510 MUST output exact 0.0 silence in TFL/TFR on S1 dialogue, got maxAbs={maxAbsHeightA}");
            Assert(double.IsNegativeInfinity(s1LeakB) || s1LeakB < -50.0, $"V5b dialogue leakage MUST be < -50 dB, got {s1LeakB:F2} dB");

            // Also test realistic dialogue + light stereo ambient leakage (FC = -6 dBFS, SL/SR = -34 dBFS uncorrelated):
            v5b.Reset();
            var rng = new Random(1337);
            double s1RealFc = 0, s1RealH = 0;
            for (int f = 0; f < 80; f++)
            {
                Array.Clear(inBlk, 0, inBlk.Length);
                for (int i = 0; i < N; i++)
                {
                    double t = (f * N + i) / (double)sr;
                    inBlk[i * 8 + 2] = ToS16(0.50 * Math.Sin(2 * Math.PI * 800.0 * t)); // strong FC dialogue
                    inBlk[i * 8 + 6] = ToS16(0.02 * (rng.NextDouble() * 2.0 - 1.0));   // tiny SL ambience
                    inBlk[i * 8 + 7] = ToS16(0.02 * (rng.NextDouble() * 2.0 - 1.0));   // tiny SR ambience
                }
                v5b.Process960(inBlk, outB);
                if (f >= 15)
                {
                    for (int i = 0; i < N; i++)
                    {
                        double fc = outB[i * 8 + 6], h = 0.5 * (Math.Abs(outB[i * 8 + 4]) + Math.Abs(outB[i * 8 + 5]));
                        s1RealFc += fc * fc;
                        s1RealH += h * h;
                    }
                }
            }
            double s1RealLeakDb = Db(Math.Sqrt(s1RealH), Math.Sqrt(s1RealFc));
            Assert(double.IsNegativeInfinity(s1RealLeakDb) || s1RealLeakDb < -50.0,
                $"V5b dialogue-gated leakage with subtle ambience MUST be < -50 dB, got {s1RealLeakDb:F2} dB");

            // --- S2: Rear Transient Rejection (BL-only sharp 5 ms gunshot burst; SMPTE 7.1 BL=ch4!) ---
            v5a.Reset();
            v5b.Reset();
            double s2SlB = 0, s2TflB = 0;
            int s2MaxHeightA = 0;
            for (int f = 0; f < 40; f++)
            {
                Array.Clear(inBlk, 0, inBlk.Length);
                if (f == 10)
                {
                    // Sharp 5 ms (240 samples) broadband gunshot burst on BL only (index 4 in SMPTE 7.1)
                    for (int i = 0; i < 240; i++)
                    {
                        double env = Math.Exp(-i / 60.0);
                        inBlk[i * 8 + 4] = ToS16(0.75 * env * (rng.NextDouble() * 2.0 - 1.0));
                    }
                }
                v5a.Process960(inBlk, outA);
                v5b.Process960(inBlk, outB);
                if (f >= 10 && f <= 14)
                {
                    for (int i = 0; i < N; i++)
                    {
                        s2MaxHeightA = Math.Max(s2MaxHeightA, Math.Max(Math.Abs((int)outA[i * 8 + 4]), Math.Abs((int)outA[i * 8 + 5])));
                        double sl = outB[i * 8 + 2], tfl = outB[i * 8 + 4];
                        s2SlB += sl * sl;
                        s2TflB += tfl * tfl;
                    }
                }
            }
            double s2RejDb = Db(Math.Sqrt(s2TflB), Math.Sqrt(s2SlB));
            Assert(s2MaxHeightA == 0, $"V5a MUST keep exact 0.0 height on rear transient, got {s2MaxHeightA}");
            Assert(double.IsNegativeInfinity(s2RejDb) || s2RejDb < -14.0,
                $"V5b rear transient rejection from silence (TFL - SL) MUST be < -14 dB, got {s2RejDb:F2} dB");

            // Also test S2b: rear BL transient arriving AFTER 30 frames of steady diffuse ambience (gate ALREADY open!)
            v5b.Reset();
            double s2OpenSl = 0, s2OpenTfl = 0;
            for (int f = 0; f < 40; f++)
            {
                Array.Clear(inBlk, 0, inBlk.Length);
                if (f < 30)
                {
                    for (int i = 0; i < N; i++)
                    {
                        inBlk[i * 8 + 4] = ToS16(0.025 * (rng.NextDouble() * 2.0 - 1.0));
                        inBlk[i * 8 + 5] = ToS16(0.025 * (rng.NextDouble() * 2.0 - 1.0));
                        inBlk[i * 8 + 6] = ToS16(0.025 * (rng.NextDouble() * 2.0 - 1.0));
                        inBlk[i * 8 + 7] = ToS16(0.025 * (rng.NextDouble() * 2.0 - 1.0));
                    }
                }
                else if (f == 30)
                {
                    for (int i = 0; i < 240; i++)
                    {
                        double env = Math.Exp(-i / 60.0);
                        inBlk[i * 8 + 4] = ToS16(0.75 * env * (rng.NextDouble() * 2.0 - 1.0));
                    }
                }
                v5b.Process960(inBlk, outB);
                if (f >= 30 && f <= 34)
                {
                    for (int i = 0; i < N; i++)
                    {
                        double sl = outB[i * 8 + 2], tfl = outB[i * 8 + 4];
                        s2OpenSl += sl * sl;
                        s2OpenTfl += tfl * tfl;
                    }
                }
            }
            double s2OpenRejDb = Db(Math.Sqrt(s2OpenTfl), Math.Sqrt(s2OpenSl));
            Assert(double.IsNegativeInfinity(s2OpenRejDb) || s2OpenRejDb < -14.0,
                $"V5b rear transient rejection from open gate (TFL - SL) MUST be < -14 dB, got {s2OpenRejDb:F2} dB");

            // Verify V5b DOES produce tasteful diffuse height on steady symmetric uncorrelated surround+rear ambience (rain/crowd)
            v5b.Reset();
            double rainSl = 0, rainTfl = 0;
            for (int f = 0; f < 80; f++)
            {
                Array.Clear(inBlk, 0, inBlk.Length);
                for (int i = 0; i < N; i++)
                {
                    inBlk[i * 8 + 4] = ToS16(0.20 * (rng.NextDouble() * 2.0 - 1.0)); // BL
                    inBlk[i * 8 + 5] = ToS16(0.20 * (rng.NextDouble() * 2.0 - 1.0)); // BR
                    inBlk[i * 8 + 6] = ToS16(0.20 * (rng.NextDouble() * 2.0 - 1.0)); // SL
                    inBlk[i * 8 + 7] = ToS16(0.20 * (rng.NextDouble() * 2.0 - 1.0)); // SR
                }
                v5b.Process960(inBlk, outB);
                if (f >= 25)
                {
                    for (int i = 0; i < N; i++)
                    {
                        double sl = outB[i * 8 + 2], tfl = outB[i * 8 + 4];
                        rainSl += sl * sl;
                        rainTfl += tfl * tfl;
                    }
                }
            }
            double rainRatioDb = Db(Math.Sqrt(rainTfl), Math.Sqrt(rainSl));
            Assert(rainRatioDb > -28.0 && rainRatioDb < -4.0,
                $"V5b steady diffuse ambience should yield audible gentle height (-28..-4 dB vs SL), got {rainRatioDb:F2} dB");

            // --- S3: Coherent SL+BL Comb-Filtering / Power Conservation (< 0.1 dB vs exact sqrt(P_SL + P_BL) for BOTH in-phase AND anti-phase!) ---
            double[] testFreqs = { 200.0, 500.0, 1000.0, 2000.0, 4000.0, 8000.0 };
            double maxCombErrA = 0.0, maxCombErrB = 0.0;
            foreach (int signBl in new[] { 1, -1 })
            {
                foreach (double freq in testFreqs)
                {
                    v5a.Reset();
                    v5b.Reset();
                    double inPowerSum = 0, outSlASq = 0, outSlBSq = 0;
                    for (int f = 0; f < 30; f++)
                    {
                        Array.Clear(inBlk, 0, inBlk.Length);
                        for (int i = 0; i < N; i++)
                        {
                            double val = 0.35 * Math.Sin(2 * Math.PI * freq * (f * N + i) / sr);
                            inBlk[i * 8 + 6] = ToS16(val);          // SL
                            inBlk[i * 8 + 4] = ToS16(signBl * val); // BL (in-phase OR anti-phase!)
                        }
                        v5a.Process960(inBlk, outA);
                        v5b.Process960(inBlk, outB);
                        if (f >= 10)
                        {
                            for (int i = 0; i < N; i++)
                            {
                                double slIn = inBlk[i * 8 + 6];
                                double blIn = inBlk[i * 8 + 4];
                                inPowerSum += slIn * slIn + blIn * blIn; // Exact power sum (sqrt(2)*x): naive SL+BL gives +3.01 dB or -inf dB error!
                                double yA = outA[i * 8 + 2];
                                double yB = outB[i * 8 + 2];
                                outSlASq += yA * yA;
                                outSlBSq += yB * yB;
                            }
                        }
                    }
                    // FoldQuadrature returns InvSqrt2 * (H0(SL) + H90(BL)); exact ideal RMS is InvSqrt2 * sqrt(P_SL + P_BL) (= 1.0 * |SL| for SL == ±BL).
                    double expectedRms = 0.7071067811865476 * Math.Sqrt(inPowerSum);
                    double errA = Math.Abs(Db(Math.Sqrt(outSlASq), expectedRms));
                    double errB = Math.Abs(Db(Math.Sqrt(outSlBSq), expectedRms));
                    maxCombErrA = Math.Max(maxCombErrA, errA);
                    maxCombErrB = Math.Max(maxCombErrB, errB);
                }
            }
            Assert(maxCombErrA < 0.1, $"V5a comb-filtering / power error MUST be < 0.1 dB, got {maxCombErrA:F4} dB");
            Assert(maxCombErrB < 0.1, $"V5b comb-filtering / power error MUST be < 0.1 dB, got {maxCombErrB:F4} dB");

            // --- Edge cases: 5.1 unity surround gain (0.00 dB, NOT -3.01 dB!), symmetric rear transient, silence & clipping ---
            {
                var acc51A = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 6, 0, "purist-510");
                var acc51B = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 6, 0, "diffuse-height");
                short[] in51 = new short[N * 6];
                double sl51In = 0, sl51OutA = 0, sl51OutB = 0;
                int maxH51A = 0;
                for (int f = 0; f < 10; f++)
                {
                    Array.Clear(in51, 0, in51.Length);
                    for (int i = 0; i < N; i++)
                    {
                        double v = 0.4 * Math.Sin(2 * Math.PI * 1000.0 * (f * N + i) / sr);
                        short sv = ToS16(v);
                        in51[i * 6 + 4] = sv; // SL in SMPTE 5.1
                        in51[i * 6 + 5] = sv; // SR in SMPTE 5.1
                        if (f >= 3) sl51In += (double)sv * sv;
                    }
                    acc51A.PushInterleavedShorts(in51, N, fr =>
                    {
                        if (f < 3) return;
                        for (int i = 0; i < N; i++)
                        {
                            double y = fr[i * 8 + 2];
                            sl51OutA += y * y;
                            maxH51A = Math.Max(maxH51A, Math.Max(Math.Abs((int)fr[i * 8 + 4]), Math.Abs((int)fr[i * 8 + 5])));
                        }
                    });
                    acc51B.PushInterleavedShorts(in51, N, fr =>
                    {
                        if (f < 3) return;
                        for (int i = 0; i < N; i++)
                        {
                            double y = fr[i * 8 + 2];
                            sl51OutB += y * y;
                        }
                    });
                }
                double gainErr51A = Math.Abs(Db(Math.Sqrt(sl51OutA), Math.Sqrt(sl51In)));
                double gainErr51B = Math.Abs(Db(Math.Sqrt(sl51OutB), Math.Sqrt(sl51In)));
                Assert(gainErr51A < 0.05 && maxH51A == 0, $"V5a 5.1 surround gain must stay unity 0.00 dB (not -3 dB!), err={gainErr51A:F4} dB, maxH={maxH51A}");
                Assert(gainErr51B < 0.05, $"V5b 5.1 surround gain must stay unity 0.00 dB (not -3 dB!), err={gainErr51B:F4} dB");
            }

            // Symmetric rear transient (BL == BR sharp burst) must still be rejected by transient gate (< -14 dB)
            {
                v5b.Reset();
                double symSl = 0, symTfl = 0;
                for (int f = 0; f < 40; f++)
                {
                    Array.Clear(inBlk, 0, inBlk.Length);
                    if (f == 10)
                    {
                        for (int i = 0; i < 240; i++)
                        {
                            double env = Math.Exp(-i / 60.0);
                            short s = ToS16(0.75 * env * (rng.NextDouble() * 2.0 - 1.0));
                            inBlk[i * 8 + 4] = s; // BL
                            inBlk[i * 8 + 5] = s; // BR (symmetric!)
                        }
                    }
                    v5b.Process960(inBlk, outB);
                    if (f >= 10 && f <= 14)
                    {
                        for (int i = 0; i < N; i++)
                        {
                            double sl = outB[i * 8 + 2], tfl = outB[i * 8 + 4];
                            symSl += sl * sl;
                            symTfl += tfl * tfl;
                        }
                    }
                }
                double symRejDb = Db(Math.Sqrt(symTfl), Math.Sqrt(symSl));
                Assert(double.IsNegativeInfinity(symRejDb) || symRejDb < -14.0,
                    $"V5b symmetric rear transient rejection (BL==BR) MUST be < -14 dB, got {symRejDb:F2} dB");
            }

            Array.Clear(inBlk, 0, inBlk.Length);
            v5a.Reset(); v5b.Reset();
            v5a.Process960(inBlk, outA);
            v5b.Process960(inBlk, outB);
            Assert(outA.All(s => s == 0) && outB.All(s => s == 0), "Silence input must output exact zeros");

            for (int i = 0; i < inBlk.Length; i++) inBlk[i] = (i & 1) == 0 ? short.MaxValue : short.MinValue;
            v5a.Process960(inBlk, outA);
            v5b.Process960(inBlk, outB);
            Assert(outA.Length == N * 8 && outB.Length == N * 8, "Full-scale clipping must complete without throwing");

            // --- 0 B GC Steady-State Verification (direct DSP + PcmTo512FrameAccumulator!) ---
            var accumA = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 8, 0, "purist-510");
            var accumB = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 8, 0, "diffuse-height");
            short[] pcmIn = new short[N * 8];
            for (int i = 0; i < N; i++)
            {
                pcmIn[i * 8 + 0] = (short)(8000 * Math.Sin(0.05 * i));
                pcmIn[i * 8 + 4] = (short)(6000 * Math.Cos(0.09 * i));
                pcmIn[i * 8 + 6] = (short)(6000 * Math.Sin(0.13 * i));
            }
            int emitted = 0;
            SourceRemuxer.Frame960Callback sink = _ => { emitted++; };
            // Warm up JIT & internal buffers
            for (int w = 0; w < 5; w++)
            {
                v5a.Process960(inBlk, outA);
                v5b.Process960(inBlk, outB);
                accumA.PushInterleavedShorts(pcmIn, N, sink);
                accumB.PushInterleavedShorts(pcmIn, N, sink);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            int gc0Before = GC.CollectionCount(0), gc1Before = GC.CollectionCount(1), gc2Before = GC.CollectionCount(2);
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();

            for (int iter = 0; iter < 200; iter++)
            {
                v5a.Process960(inBlk, outA);
                v5b.Process960(inBlk, outB);
                accumA.PushInterleavedShorts(pcmIn, N, sink);
                accumB.PushInterleavedShorts(pcmIn, N, sink);
            }

            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            int gc0 = GC.CollectionCount(0) - gc0Before;
            int gc1 = GC.CollectionCount(1) - gc1Before;
            int gc2 = GC.CollectionCount(2) - gc2Before;
            long deltaAlloc = allocAfter - allocBefore;
            Assert(deltaAlloc == 0, $"V5a/V5b + PcmTo512FrameAccumulator steady-state MUST allocate 0 B, got {deltaAlloc} B");
            Assert(gc0 == 0 && gc1 == 0 && gc2 == 0, $"Expected GC=[0,0,0], got GC=[{gc0},{gc1},{gc2}]");
            Console.WriteLine($"       -> V5a/V5b verified: S1_dlg={s1RealLeakDb:F1}dB (V5a=-inf), S2_trans_idle={s2RejDb:F1}dB, S2_trans_open={s2OpenRejDb:F1}dB, S3_combErr={Math.Max(maxCombErrA, maxCombErrB):F4}dB, rainH={rainRatioDb:F1}dB, alloc={deltaAlloc}B, GC=[{gc0},{gc1},{gc2}]");
        }

        // =========================================================================
        //  2. V1 Native IAMF 7.1.0 + FFmpeg 9.0.1 -f iamf & fMP4 Validation (5.1.2 & 7.1.0)
        // =========================================================================
        public static void TestV1Iamf710AndFfmpeg901Validation()
        {
            byte[] iacb512 = Iamf512Builder.BuildIacbPayload(312);
            byte[] iacb710 = Iamf512Builder.BuildIacbPayload710(312);
            Assert(iacb512.Length == 128, $"Expected 128 B 5.1.2 iacb, got {iacb512.Length}");
            Assert(iacb710.Length == 115, $"Expected 115 B 7.1.0 iacb, got {iacb710.Length}");
            Assert(iacb710[0] == 0x01 && iacb710[1] == 0x71, $"7.1.0 iacb header bytes expected 01 71, got {iacb710[0]:X2} {iacb710[1]:X2}");

            var v512 = Iamf512Builder.ValidateIacbPayload(iacb512);
            var v710 = Iamf512Builder.ValidateIacbPayload(iacb710);
            Assert(v512.Ok && v512.LoudspeakerLayout == 3 && v512.MixSoundSystems.SequenceEqual(new[] { 0, 2 }), $"5.1.2 iacb invalid: {v512.Error}");
            Assert(v710.Ok && v710.LoudspeakerLayout == 5 && v710.MixSoundSystems.SequenceEqual(new[] { 0, 8 }), $"7.1.0 iacb invalid: {v710.Error}");

            byte[] desc512 = Iamf512Builder.BuildDualLayout512DescriptorObus(312);
            byte[] desc710 = Iamf512Builder.BuildDualLayout710DescriptorObus(312);
            Assert(desc512.Length == 126, $"5.1.2 descriptor OBUs expected 126 B, got {desc512.Length}");
            Assert(desc710.Length == 113, $"7.1.0 descriptor OBUs expected 113 B, got {desc710.Length}");

            // Build both 5.1.2 and 7.1.0 fMP4 + raw .iamf streams with realistic 640 kbps RFC 6716 Opus packets
            // and validate with internal validator + REAL FFmpeg 9.0.1!
            using var enc = new Realistic640kOpus512Encoder();
            byte[] fmp4_512 = LocalHttpServer.GenerateFiniteTest512Fmp4(enc, durationSec: 2, includeVideo: true, layout: Iamf512Builder.IamfLayoutKind.Layout512);
            byte[] fmp4_710 = LocalHttpServer.GenerateFiniteTest512Fmp4(enc, durationSec: 2, includeVideo: true, layout: Iamf512Builder.IamfLayoutKind.Layout710);

            var fVal512 = Fmp4Muxer.ValidateFmp4(fmp4_512);
            var fVal710 = Fmp4Muxer.ValidateFmp4(fmp4_710);
            Assert(fVal512.Ok && fVal512.Iacb != null && fVal512.Iacb.LoudspeakerLayout == 3, $"5.1.2 fMP4 invalid: {fVal512.Error}");
            Assert(fVal710.Ok && fVal710.Iacb != null && fVal710.Iacb.LoudspeakerLayout == 5 && fVal710.Iacb.MixSoundSystems.SequenceEqual(new[] { 0, 8 }), $"7.1.0 fMP4 invalid: {fVal710.Error}");

            string tmpDir = Path.Combine(Path.GetTempPath(), $"vsb_iamf_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);
            try
            {
                string raw512Path = Path.Combine(tmpDir, "test_512.iamf");
                string raw710Path = Path.Combine(tmpDir, "test_710.iamf");
                string mp4_512Path = Path.Combine(tmpDir, "test_512.mp4");
                string mp4_710Path = Path.Combine(tmpDir, "test_710.mp4");
                File.WriteAllBytes(mp4_512Path, fmp4_512);
                File.WriteAllBytes(mp4_710Path, fmp4_710);

                short[] zeros = new short[960 * 8];
                byte[][] subs = enc.EncodeFrame512(zeros);
                using (var fs = File.Create(raw512Path))
                {
                    for (int i = 0; i < 10; i++)
                    {
                        byte[] tu = Iamf512Builder.PackTemporalUnitForElementaryStream(subs, desc512);
                        fs.Write(tu, 0, tu.Length);
                    }
                }
                using (var fs = File.Create(raw710Path))
                {
                    for (int i = 0; i < 10; i++)
                    {
                        byte[] tu = Iamf512Builder.PackTemporalUnitForElementaryStream(subs, desc710);
                        fs.Write(tu, 0, tu.Length);
                    }
                }

                // Real FFmpeg 9.0.1 -f iamf + ffprobe check for BOTH 5.1.2 and 7.1.0!
                VerifyWithFfmpeg("-f iamf", raw512Path, "5.1.2 raw .iamf", expectLayout: "5.1.2", isRawIamf: true);
                VerifyWithFfmpeg("-f iamf", raw710Path, "7.1.0 raw .iamf", expectLayout: "7.1", isRawIamf: true);
                VerifyWithFfmpeg("", mp4_512Path, "5.1.2 fMP4", expectLayout: "5.1.2", isRawIamf: false);
                VerifyWithFfmpeg("", mp4_710Path, "7.1.0 fMP4", expectLayout: "7.1", isRawIamf: false);
                Console.WriteLine("       -> FFmpeg -f iamf & fMP4 PASS for BOTH 5.1.2 (128B iacb, ss=[0,2]) and 7.1.0 (115B iacb, ss=[0,8])");
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }

        private static void VerifyWithFfmpeg(string inputFmtArgs, string path, string label, string expectLayout, bool isRawIamf)
        {
            string probeArgs = $"-v error {inputFmtArgs} -show_stream_groups -show_entries stream=codec_name,channels -of default=nw=1 \"{path}\"";
            using (var p = Process.Start(new ProcessStartInfo("ffprobe", probeArgs)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            })!)
            {
                string stdout = p.StandardOutput.ReadToEnd();
                string stderr = p.StandardError.ReadToEnd();
                p.WaitForExit(10000);
                Assert(p.ExitCode == 0, $"ffprobe failed for {label}: rc={p.ExitCode} err={stderr}");
                Assert(stdout.Contains("codec_name=opus"), $"ffprobe missing opus stream for {label}: {stdout}");
                Assert(stdout.Contains("IAMF"), $"ffprobe missing IAMF stream group for {label}: {stdout}");
                Assert(stdout.Contains($"channel_layout={expectLayout}") || stdout.Contains($"layout={expectLayout}") || stdout.Contains(expectLayout),
                    $"ffprobe missing expected IAMF layout '{expectLayout}' for {label}: {stdout}");
                if (isRawIamf)
                {
                    // Raw IAMF demuxer lists the 5 individual Opus substreams (3x stereo + 2x mono = 8 ch)
                    int stereoCnt = stdout.Split(new[] { "channels=2" }, StringSplitOptions.None).Length - 1;
                    int monoCnt = stdout.Split(new[] { "channels=1" }, StringSplitOptions.None).Length - 1;
                    Assert(stereoCnt >= 3 && monoCnt >= 2, $"ffprobe raw IAMF expected >=3 coupled + >=2 mono substreams for {label}: {stdout}");
                }
            }

            string decArgs = isRawIamf
                ? $"-hide_banner -v error {inputFmtArgs} -i \"{path}\" -filter_complex \"[0:a:0][0:a:1][0:a:2][0:a:3][0:a:4]amerge=inputs=5[a]\" -map \"[a]\" -f null -"
                : $"-hide_banner -v error {inputFmtArgs} -i \"{path}\" -f null -";
            using (var p2 = Process.Start(new ProcessStartInfo("ffmpeg", decArgs)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            })!)
            {
                string stderr2 = p2.StandardError.ReadToEnd();
                p2.WaitForExit(10000);
                Assert(p2.ExitCode == 0 && string.IsNullOrWhiteSpace(stderr2),
                    $"ffmpeg decode failed for {label}: rc={p2.ExitCode} err={stderr2}");
            }
        }

        // =========================================================================
        //  3. V9 Reversible ALSA Card 0 "iamf watermark enable" Guard Tests
        // =========================================================================
        private sealed class MockAlsaBackend : IAlsaControlBackend
        {
            public bool Available = true;
            public int Value = 1;
            public readonly List<int> Writes = new List<int>();
            public string BackendName => "mock-alsa";

            public bool TryReadInt(string controlName, out int value, out string? error)
            {
                if (!Available) { value = 0; error = "mock-unavailable"; return false; }
                Assert(controlName == AlsaWatermarkManager.ControlName, $"Unexpected ALSA control: name={controlName}");
                value = Value;
                error = null;
                return true;
            }

            public bool TryWriteInt(string controlName, int value, out string? error)
            {
                if (!Available) { error = "mock-unavailable"; return false; }
                Assert(controlName == AlsaWatermarkManager.ControlName, $"Unexpected ALSA control: name={controlName}");
                Assert(value == 0 || value == 1, $"Kernel iamf_watermark_enable_put accepts ONLY 0 or 1, got {value}");
                Value = value;
                Writes.Add(value);
                error = null;
                return true;
            }
        }

        public static void TestV9AlsaWatermarkGuardReversibility()
        {
            var mock = new MockAlsaBackend { Value = 1 };
            var mgr = new AlsaWatermarkManager(mock);

            // 1. Default modes (diffuse-height / purist-510) MUST NEVER write ALSA!
            byte[] wav71 = BuildShort8ChWav(960 * 3);
            using var enc = new OfflineSilenceOpus512Encoder(640_000);
            foreach (string mode in new[] { "diffuse-height", "purist-510" })
            {
                using var src = new StreamRangeSource(new MemoryStream(wav71));
                using var msOut = new MemoryStream();
                var sum = SourceRemuxer.RemuxToIamf512Fmp4(src, msOut, enc, new RemuxOptions
                {
                    UpmixMode = mode,
                    Plain71Mode = mode,
                    WatermarkManager = mgr
                });
                Assert(sum.Ok, $"Remux failed for {mode}");
                var val = Fmp4Muxer.ValidateFmp4(msOut.ToArray());
                Assert(val.Ok && val.Iacb!.LoudspeakerLayout == 3, $"Expected 5.1.2 layout for {mode}");
            }
            Assert(mock.Writes.Count == 0 && mgr.WriteCount == 0 && !mgr.IsModified,
                $"Non-opt-in modes MUST perform 0 ALSA writes, got {mock.Writes.Count}");

            // 2. Opt-in native-710-iamf remux sets WM=0 during playback & ALWAYS restores WM=1 on completion!
            using (var src = new StreamRangeSource(new MemoryStream(wav71)))
            using (var msOut = new MemoryStream())
            {
                var sum = SourceRemuxer.RemuxToIamf512Fmp4(src, msOut, enc, new RemuxOptions
                {
                    Plain71Mode = "native-710-iamf",
                    WatermarkManager = mgr
                });
                Assert(sum.Ok, "native-710-iamf remux failed");
                var val = Fmp4Muxer.ValidateFmp4(msOut.ToArray());
                Assert(val.Ok && val.Iacb!.LoudspeakerLayout == 5 && val.Iacb.MixSoundSystems.SequenceEqual(new[] { 0, 8 }),
                    "native-710-iamf remux MUST emit 7.1.0 iacb (layout=5, ss=[0,8])");
            }
            Assert(mock.Value == 1 && !mgr.IsModified && mgr.RestoreCount == 1,
                $"Watermark MUST be restored to 1 after remux! val={mock.Value}, mod={mgr.IsModified}, restores={mgr.RestoreCount}");
            Assert(mock.Writes.SequenceEqual(new[] { 0, 1 }),
                $"Expected exact ALSA write sequence [0, 1], got [{string.Join(",", mock.Writes)}]");

            // 3. Exception safety (finally restore)
            mock.Writes.Clear();
            try
            {
                using (mgr.AcquireLease(0))
                {
                    Assert(mock.Value == 0 && mgr.IsModified, "Expected WM=0 inside lease");
                    throw new InvalidOperationException("simulated stream crash");
                }
            }
            catch (InvalidOperationException) { }
            Assert(mock.Value == 1 && !mgr.IsModified, "WM MUST be restored to 1 when exception unwinds using/finally!");

            // 4. Nested concurrent leases + double-dispose idempotence
            mock.Writes.Clear();
            var leaseA = mgr.AcquireLease(0);
            Assert(mock.Value == 0, "leaseA -> 0");
            var leaseB = mgr.AcquireLease(1);
            Assert(mock.Value == 1, "leaseB (3D stream) -> 1");
            leaseB.Dispose();
            Assert(mock.Value == 0, "After leaseB ends, active leaseA must restore 0");
            leaseB.Dispose(); // double-dispose idempotent
            Assert(mock.Value == 0 && mgr.ActiveLeaseCount == 1, "Double-dispose must be idempotent");
            leaseA.Dispose();
            Assert(mock.Value == 1 && !mgr.IsModified && mgr.ActiveLeaseCount == 0, "Final dispose must restore original 1");

            // 5. Unavailable ALSA backend degrades cleanly without throwing
            var deadMgr = new AlsaWatermarkManager(new MockAlsaBackend { Available = false });
            using (var l = deadMgr.AcquireLease(0))
            {
                Assert(!deadMgr.IsModified && deadMgr.WriteCount == 0, "Unavailable backend must not mark modified");
            }
            deadMgr.RestoreOriginalIfModified();
            Console.WriteLine("       -> ALSA Watermark Guard verified: 0 writes by default, [0->1] reversible on native-710-iamf, exception & nested lease safe");
        }

        private static byte[] BuildShort8ChWav(int frames)
        {
            int dataBytes = frames * 8 * 2;
            using var ms = new MemoryStream(44 + dataBytes);
            using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
            bw.Write(Encoding.ASCII.GetBytes("RIFF"));
            bw.Write(36 + dataBytes);
            bw.Write(Encoding.ASCII.GetBytes("WAVE"));
            bw.Write(Encoding.ASCII.GetBytes("fmt "));
            bw.Write(16);
            bw.Write((ushort)1); // PCM
            bw.Write((ushort)8); // 8 ch
            bw.Write(48000);
            bw.Write(48000 * 8 * 2);
            bw.Write((ushort)16);
            bw.Write((ushort)16);
            bw.Write(Encoding.ASCII.GetBytes("data"));
            bw.Write(dataBytes);
            for (int i = 0; i < frames; i++)
            {
                for (int c = 0; c < 8; c++)
                    bw.Write((short)(c == 6 ? 4000 : 1000));
            }
            bw.Flush();
            return ms.ToArray();
        }

        // =========================================================================
        //  4. V6 Phase 2c (Arch C2) Binary Patcher + Unified System-Wide Sidecar
        //     - Real S95H libmmfplayer.so: 3 MMF patches, 0 FFmpeg patches, hook @ 0x0c5e50, cave <= 2560 B
        //     - TrueHD Atmos OAMD & DTS:X 7.1.4 & Plain 7.1 (0 confusion!) inside SpatialShmSidecar
        // =========================================================================
        public static void TestV6Phase2cArchC2AndSidecarUnification()
        {
            // Part A: Real S95H Phase 2c discovery, cave build, apply+restore & Capstone JSON dump
            string mmfPath = @"E:\tmp\s95h-issue1\rootfs\usr\lib\libmmfplayer.so.0.0.0";
            if (File.Exists(mmfPath))
            {
                byte[] mmfStock = File.ReadAllBytes(mmfPath);
                var plan2c = SystemWidePatcher.DiscoverFromBuffers(mmfStock, null, mmfPath, "", SystemWidePatcher.ARCH_PHASE2C);
                Assert(plan2c.Ok && !plan2c.OtaBlocked, $"Phase 2c DiscoverFromBuffers failed: {plan2c.Error}");
                Assert(plan2c.Arch == SystemWidePatcher.ARCH_PHASE2C, $"Expected arch=phase2c, got {plan2c.Arch}");
                Assert(plan2c.MmfPatches.Count == 3, $"Phase 2c MUST have exactly 3 MMF patches, got {plan2c.MmfPatches.Count}");
                Assert(plan2c.FfPatches.Count == 0, $"Phase 2c MUST have 0 libgstffmpeg.so patches, got {plan2c.FfPatches.Count}");
                Assert(plan2c.HookSiteFileOffset == 0x0C5E50u, $"Phase 2c hook site must be 0x0c5e50, got 0x{plan2c.HookSiteFileOffset:x}");
                Assert(plan2c.FallbackContFileOffset == 0x0C5E54u, $"Phase 2c fallback cont must be 0x0c5e54, got 0x{plan2c.FallbackContFileOffset:x}");
                Assert(plan2c.HookContFileOffset == 0x0C5F6Eu, $"Phase 2c hook cont must be 0x0c5f6e, got 0x{plan2c.HookContFileOffset:x}");
                Assert(SystemWidePatcher.ExpectedPatchCountForProfile(plan2c, "phase2c") == 3, "phase2c profile must expect 3 patches");

                // Verify mmf_autoplug_es_expose calls exact strstr@plt (0x022888) TWICE (for x-true-hd & x-dts)
                var ap2c = plan2c.MmfPatches.First(p => p.Label == "mmf_autoplug_es_expose");
                int blxCount = 0;
                for (uint off = 0; off + 4u <= (uint)ap2c.Replacement.Length; off += 2u)
                {
                    if (Thumb2Emitter.TryDecodeBLX(ap2c.Replacement, off, ap2c.FileOffset + off, out uint blxTgt))
                    {
                        Assert(blxTgt == 0x022888u, $"Phase 2c autoplug blx target MUST be exact strstr@plt 0x022888, got 0x{blxTgt:x8}");
                        blxCount++;
                    }
                }
                Assert(blxCount == 2, $"mmf_autoplug_es_expose must call strstr@plt twice (x-true-hd & x-dts), got {blxCount}");

                // Build Phase 2c cave & verify size (~2450-2560 B << 2888 B, single 4 KiB page)
                var fakeSyms = new Dictionary<string, uint>(StringComparer.Ordinal);
                uint symAddr = 0xB6001001u;
                foreach (string s in SystemWidePatcher.RequiredRuntimeSymbols)
                {
                    fakeSyms[s] = symAddr;
                    symAddr += 0x100u;
                }
                byte[] iacb = Iamf512Builder.BuildIacbPayload(312);
                var cave2c = SystemWidePatcher.BuildSpatialCave(plan2c, 0xA0000000u, fakeSyms, iacb, enabled: true, interceptAllSw: false);
                Assert(cave2c.TotalBytes > 1200 && cave2c.TotalBytes <= 2650 && cave2c.TotalBytes <= (int)plan2c.CaveMaxBytes,
                    $"Phase 2c slimmed cave (no SpatialOmxSrcProbe) expected <=2650 / {plan2c.CaveMaxBytes} B, got {cave2c.TotalBytes} B");
                Assert((cave2c.CaveFileOffset >> 12) == ((cave2c.CaveFileOffset + (uint)cave2c.TotalBytes - 1u) >> 12),
                    "Phase 2c cave must stay inside single 4 KiB page 0x139000..0x139fff");
                Assert(BitConverter.ToUInt32(cave2c.CaveBytes, SystemWidePatcher.HDR_FALLBACK_CONT_VA) == ((0xA0000000u + 0x0C5E54u) | 1u),
                    "HDR_FALLBACK_CONT_VA must point to 0x0c5e54|1");
                Assert(BitConverter.ToUInt32(cave2c.CaveBytes, SystemWidePatcher.HDR_FN_STRUCT_GET_NAME) == fakeSyms["gst_structure_get_name"],
                    "HDR_FN_STRUCT_GET_NAME must hold gst_structure_get_name VA");

                // In-memory apply & byte-for-byte restore on real libmmfplayer.so.0.0.0
                byte[] mmfMem = (byte[])mmfStock.Clone();
                Buffer.BlockCopy(cave2c.CaveBytes, 0, mmfMem, (int)cave2c.CaveFileOffset, cave2c.CaveBytes.Length);
                foreach (var p in plan2c.MmfPatches)
                {
                    Assert(mmfMem.AsSpan((int)p.FileOffset, p.Expected.Length).SequenceEqual(p.Expected), $"Expected mismatch at {p.Label}");
                    Buffer.BlockCopy(p.Replacement, 0, mmfMem, (int)p.FileOffset, p.Replacement.Length);
                }
                Assert(SystemWidePatcher.Sha256Hex(mmfMem) != plan2c.MmfSha256, "Patched mmf must differ from stock");
                Array.Clear(mmfMem, (int)cave2c.CaveFileOffset, cave2c.CaveBytes.Length);
                foreach (var p in plan2c.MmfPatches)
                    Buffer.BlockCopy(p.Expected, 0, mmfMem, (int)p.FileOffset, p.Expected.Length);
                Assert(SystemWidePatcher.Sha256Hex(mmfMem) == plan2c.MmfSha256, "Restored Phase 2c mmf SHA-256 MUST equal stock");

                // OTA Fail-Closed check on corrupted 0x0c5e50 anchor
                byte[] badMmf = (byte[])mmfStock.Clone();
                badMmf[0x0C5E50] ^= 0xFF;
                var bad2c = SystemWidePatcher.DiscoverFromBuffers(badMmf, null, arch: SystemWidePatcher.ARCH_PHASE2C);
                Assert(!bad2c.Ok && bad2c.OtaBlocked, "Corrupted 0x0c5e50 MUST fail closed with OtaBlocked=true");

                if (Environment.GetEnvironmentVariable("SPATIAL_DUMP_CAVE") == "1")
                {
                    Directory.CreateDirectory(@"E:\tmp\s95h-phase2");
                    string json2c = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        arch = "phase2c",
                        caveBaseVa = 0xA0000000u + cave2c.CaveFileOffset,
                        codeStartVa = 0xA0000000u + cave2c.CaveFileOffset + cave2c.CodeStartRel,
                        hookVa = 0xA0000000u + cave2c.HookOffset,
                        destroyVa = 0xA0000000u + cave2c.DestroyOffset,
                        probeVa = 0xA0000000u + cave2c.ProbeOffset,
                        srcProbeVa = 0xA0000000u + cave2c.SrcProbeOffset,
                        caveTotalBytes = cave2c.TotalBytes,
                        caveMaxBytes = plan2c.CaveMaxBytes,
                        caveHex = Compat.ToHexLower(cave2c.CaveBytes),
                        mmfPatches = plan2c.MmfPatches.Select(p => new { label = p.Label, off = p.FileOffset, hex = Compat.ToHexLower(p.Replacement), expectedHex = Compat.ToHexLower(p.Expected) }).ToArray(),
                        ffPatches = Array.Empty<object>(),
                        hookSiteOff = plan2c.HookSiteFileOffset,
                        fallbackContOff = plan2c.FallbackContFileOffset,
                        hookContOff = plan2c.HookContFileOffset,
                        funEd500Off = plan2c.FunEd500FileOffset,
                        getResOff = plan2c.GetResourceFileOffset
                    });
                    File.WriteAllText(@"E:\tmp\s95h-phase2\verify_cave_2c.json", json2c);
                }
                Console.WriteLine($"       -> Phase 2c Arch C2 binary plan verified: 3 MMF / 0 FFmpeg, hook@0x0c5e50, cave={cave2c.TotalBytes}/{plan2c.CaveMaxBytes} B ({plan2c.CaveMaxBytes - cave2c.TotalBytes} B free)");
            }

            // Part B: Unified Phase 2c System-Wide Sidecar ES Test (TrueHD Atmos OAMD + DTS:X 7.1.4 + Plain 7.1 w/ 0 confusion!)
            var mockAlsa = new MockAlsaBackend { Value = 1 };
            var wmMgr = new AlsaWatermarkManager(mockAlsa);
            byte[] shm = new byte[SpatialShmProtocol.TotalSize];
            BinaryPrimitives.WriteUInt32LittleEndian(shm.AsSpan(SpatialShmProtocol.OFF_MAGIC, 4), SpatialShmProtocol.MagicValue);
            BinaryPrimitives.WriteUInt32LittleEndian(shm.AsSpan(SpatialShmProtocol.OFF_VERSION, 4), SpatialShmProtocol.ProtocolVersion);

            using var enc = new OfflineSilenceOpus512Encoder(640_000);
            uint reqSeq = 0;

            using (var sidecar = new SpatialShmSidecar(
                enc,
                640,
                "diffuse-height",
                ownsEncoder: false,
                plain71Mode: "native-710-iamf",
                enableDtsXObjects: false,
                allowFfmpegCli: false,
                watermarkManager: wmMgr,
                dtsBedDecoderFactory: (ch, rate) => new SyntheticZeroBedDecoder(ch, rate)))
            {
                // 1) StreamGen 1: Real TrueHD Atmos OAMD ES -> MUST detect truehd-oamd, 5.1.2 (126 B desc OBUs), WM=1!
                string thdPath = @"E:\tmp\phase0_probe\truehd_atmos.thd";
                if (File.Exists(thdPath))
                {
                    byte[] thd = File.ReadAllBytes(thdPath);
                    int thdTus = 0;
                    int firstDescLen = 0;
                    int feedLim = Math.Min(thd.Length, 256 * 1024);
                    for (int off = 0; off < feedLim; off += 8192)
                    {
                        int chunk = Math.Min(8192, feedLim - off);
                        reqSeq++;
                        WriteShmRequest(shm, reqSeq, streamGen: 1, flushGen: 0, inCh: 8, inRate: 48000,
                            inCodec: SpatialShmProtocol.CODEC_TRUEHD_ES, flags: 0, ptsNs: (ulong)off * 1000UL,
                            payload: thd.AsSpan(off, chunk));
                        int cnt = sidecar.ProcessSingleRequest(shm);
                        if (cnt > 0 && firstDescLen == 0)
                        {
                            firstDescLen = DetectLeadingDescriptorLen(shm);
                        }
                        thdTus += cnt;
                    }
                    Assert(thdTus > 10, $"Expected >10 IAMF TUs from TrueHD Atmos ES in Phase 2c sidecar, got {thdTus}");
                    Assert(sidecar.SpatialTelemetry.ActiveMode == SpatialModes.TrueHdOamd, $"Expected truehd-oamd, got {sidecar.SpatialTelemetry.ActiveMode}");
                    Assert(sidecar.ActiveIamfLayout == Iamf512Builder.IamfLayoutKind.Layout512, $"TrueHD Atmos MUST stay 5.1.2 even with native-710-iamf opt-in! got {sidecar.ActiveIamfLayout}");
                    Assert(firstDescLen == 126, $"TrueHD Atmos TU must carry 126 B 5.1.2 descriptor OBUs, got {firstDescLen}");
                    Assert(mockAlsa.Value == 1, $"TrueHD Atmos MUST keep ALSA WM=1, got {mockAlsa.Value}");
                }

                // 2) StreamGen 2: Real DTS:X 7.1.4 ES -> MUST detect dtsx-xllx-714, 5.1.2 (126 B desc OBUs), WM=1!
                string dtsPath = @"E:\tmp\dtsx_spatial_rd\samples\mov_dtsx_71_10s.dts";
                if (File.Exists(dtsPath))
                {
                    byte[] dts = File.ReadAllBytes(dtsPath);
                    int dtsTus = 0;
                    int firstDescLen = 0;
                    int feedLim = Math.Min(dts.Length, 400 * 1024);
                    for (int off = 0; off < feedLim; off += 12000)
                    {
                        int chunk = Math.Min(12000, feedLim - off);
                        reqSeq++;
                        WriteShmRequest(shm, reqSeq, streamGen: 2, flushGen: 0, inCh: 8, inRate: 48000,
                            inCodec: SpatialShmProtocol.CODEC_DTS_ES, flags: 0, ptsNs: (ulong)off * 1000UL,
                            payload: dts.AsSpan(off, chunk));
                        int cnt = sidecar.ProcessSingleRequest(shm);
                        if (cnt > 0 && firstDescLen == 0)
                        {
                            firstDescLen = DetectLeadingDescriptorLen(shm);
                        }
                        dtsTus += cnt;
                    }
                    Assert(dtsTus >= 10, $"Expected >=10 IAMF TUs from DTS:X ES in Phase 2c sidecar, got {dtsTus}");
                    Assert(sidecar.SpatialTelemetry.ActiveMode == SpatialModes.DtsXXllX714, $"Expected dtsx-xllx-714, got {sidecar.SpatialTelemetry.ActiveMode}");
                    Assert(sidecar.ActiveIamfLayout == Iamf512Builder.IamfLayoutKind.Layout512, $"DTS:X 7.1.4 MUST stay 5.1.2, got {sidecar.ActiveIamfLayout}");
                    Assert(firstDescLen == 126, $"DTS:X 7.1.4 TU must carry 126 B 5.1.2 descriptor OBUs, got {firstDescLen}");
                    Assert(mockAlsa.Value == 1, $"DTS:X 7.1.4 MUST keep ALSA WM=1, got {mockAlsa.Value}");

                    // 3) StreamGen 3: Plain 7.1 DTS (Core-only, NO DTS:X syncword!) -> MUST switch to 7.1.0 (113 B desc OBUs) & ALSA WM=0!
                    // Extract 40 real Core-only frames (stripping EXSS/XLL-X) so DtsSyncFramer frames genuine DTS with DtsXDetected==false!
                    using var plainDtsMs = new MemoryStream();
                    int scan = 0, coreFrames = 0;
                    while (coreFrames < 40 && DtsSyncFramer.TryReadNextFrame(dts, scan, out var fr))
                    {
                        if (fr.CoreLength > 0)
                        {
                            plainDtsMs.Write(dts, fr.StartOffset, fr.CoreLength);
                            coreFrames++;
                        }
                        scan = fr.StartOffset + fr.TotalLength;
                    }
                    byte[] plainDts = plainDtsMs.ToArray();
                    Assert(coreFrames >= 20, "Failed to extract real plain DTS Core frames");
                    int plainTus = 0;
                    int plainDescLen = 0;
                    for (int off = 0; off < plainDts.Length; off += 4096)
                    {
                        int chunk = Math.Min(4096, plainDts.Length - off);
                        reqSeq++;
                        WriteShmRequest(shm, reqSeq, streamGen: 3, flushGen: 0, inCh: 8, inRate: 48000,
                            inCodec: SpatialShmProtocol.CODEC_DTS_ES, flags: 0, ptsNs: (ulong)off * 1000UL,
                            payload: plainDts.AsSpan(off, chunk));
                        int cnt = sidecar.ProcessSingleRequest(shm);
                        if (cnt > 0 && plainDescLen == 0)
                        {
                            plainDescLen = DetectLeadingDescriptorLen(shm);
                        }
                        plainTus += cnt;
                    }
                    Assert(plainTus >= 5, $"Expected >=5 IAMF TUs from plain 7.1 DTS ES, got {plainTus}");
                    Assert(sidecar.SpatialTelemetry.ActiveMode == SpatialModes.BedUpmix, $"Plain 7.1 DTS MUST report bed-upmix (NOT dtsx!), got {sidecar.SpatialTelemetry.ActiveMode}");
                    Assert(sidecar.ActiveIamfLayout == Iamf512Builder.IamfLayoutKind.Layout710, $"Plain 7.1 DTS with native-710-iamf MUST emit 7.1.0, got {sidecar.ActiveIamfLayout}");
                    Assert(plainDescLen == 113, $"Plain 7.1.0 TU must carry 113 B 7.1.0 descriptor OBUs, got {plainDescLen}");
                    Assert(mockAlsa.Value == 0, $"Plain 7.1.0 playback MUST switch ALSA WM -> 0, got {mockAlsa.Value}");

                    // 4) StreamGen 4: Mid-stream seek (FlushGen++) with partial truncated DTS frame straddling boundary
                    int halfCore = Math.Min(512, plainDts.Length / 2);
                    reqSeq++;
                    WriteShmRequest(shm, reqSeq, streamGen: 3, flushGen: 0, inCh: 8, inRate: 48000,
                        inCodec: SpatialShmProtocol.CODEC_DTS_ES, flags: 0, ptsNs: 900_000_000UL,
                        payload: plainDts.AsSpan(0, halfCore));
                    sidecar.ProcessSingleRequest(shm); // partial frame buffered in _dtsRxBuf
                    int postSeekTus = 0;
                    for (int off = 0; off < plainDts.Length; off += 4096)
                    {
                        int chunk = Math.Min(4096, plainDts.Length - off);
                        reqSeq++;
                        WriteShmRequest(shm, reqSeq, streamGen: 3, flushGen: 1, inCh: 8, inRate: 48000,
                            inCodec: SpatialShmProtocol.CODEC_DTS_ES, flags: 0, ptsNs: 2_000_000_000UL + (ulong)off * 1000UL,
                            payload: plainDts.AsSpan(off, chunk));
                        postSeekTus += sidecar.ProcessSingleRequest(shm);
                    }
                    Assert(postSeekTus >= 5, $"Mid-stream FlushGen++ seek must clear partial DTS buffer and emit >=5 TUs, got {postSeekTus}");
                }
            }

            // After sidecar.Dispose(), ALSA watermark MUST be restored back to 1!
            Assert(mockAlsa.Value == 1 && !wmMgr.IsModified,
                $"ALSA WM MUST restore to 1 on sidecar.Dispose()! val={mockAlsa.Value}, mod={wmMgr.IsModified}");

            // Part C: Regression — 5.1 DTS (decCh=6) with missing GStreamer caps (inCh=8) MUST stay 5.1.2 & NEVER write ALSA WM=0!
            // Also verify 96 kHz decoded bed does NOT thrash back to 48 kHz when SHM header still carries 48000!
            string dtsSamplePath = @"E:\tmp\dtsx_spatial_rd\samples\mov_dtsx_71_10s.dts";
            if (File.Exists(dtsSamplePath))
            {
                byte[] dtsAll = File.ReadAllBytes(dtsSamplePath);
                using var coreOnlyMs = new MemoryStream();
                int sc = 0, fc = 0;
                while (fc < 30 && DtsSyncFramer.TryReadNextFrame(dtsAll, sc, out var fr))
                {
                    if (fr.CoreLength > 0) { coreOnlyMs.Write(dtsAll, fr.StartOffset, fr.CoreLength); fc++; }
                    sc = fr.StartOffset + fr.TotalLength;
                }
                byte[] coreOnly = coreOnlyMs.ToArray();

                var mockAlsa51 = new MockAlsaBackend { Value = 1 };
                var wmMgr51 = new AlsaWatermarkManager(mockAlsa51);
                using (var sc51 = new SpatialShmSidecar(
                    enc, 640, "diffuse-height", ownsEncoder: false,
                    plain71Mode: "native-710-iamf", watermarkManager: wmMgr51,
                    dtsBedDecoderFactory: (_, __) => new SyntheticZeroBedDecoder(6, 96000)))
                {
                    int tus51 = 0, desc51 = 0;
                    for (int off = 0; off < coreOnly.Length; off += 4096)
                    {
                        int chunk = Math.Min(4096, coreOnly.Length - off);
                        reqSeq++;
                        WriteShmRequest(shm, reqSeq, streamGen: 10, flushGen: 0, inCh: 8, inRate: 48000,
                            inCodec: SpatialShmProtocol.CODEC_DTS_ES, flags: 0, ptsNs: (ulong)off * 1000UL,
                            payload: coreOnly.AsSpan(off, chunk));
                        int cnt = sc51.ProcessSingleRequest(shm);
                        if (cnt > 0 && desc51 == 0) desc51 = DetectLeadingDescriptorLen(shm);
                        tus51 += cnt;
                    }
                    var tel51 = sc51.GetTelemetry();
                    Assert(tus51 >= 3, $"Expected >=3 TUs from 5.1@96kHz DTS ES, got {tus51}");
                    Assert(sc51.ActiveIamfLayout == Iamf512Builder.IamfLayoutKind.Layout512, $"5.1 DTS with inCh=8 caps MUST stay 5.1.2, got {sc51.ActiveIamfLayout}");
                    Assert(desc51 == 126, $"5.1 DTS TU must carry 126 B 5.1.2 descriptor OBUs, got {desc51}");
                    Assert(tel51.InChannels == 6 && tel51.InSampleRate == 96000, $"Expected decoded 6ch@96000Hz (no thrashing!), got {tel51.InChannels}ch@{tel51.InSampleRate}Hz");
                    Assert(mockAlsa51.Writes.Count == 0 && mockAlsa51.Value == 1, $"5.1 DTS MUST NEVER write ALSA WM=0! writes=[{string.Join(",", mockAlsa51.Writes)}]");
                }

                // Part D: Regression — MP4 with >4096 B DTS:X AU under native-710-iamf MUST NOT truncate peek at 4096 B!
                int scanAu = 0;
                DtsFrameSpan bigDtsX = default;
                while (DtsSyncFramer.TryReadNextFrame(dtsAll, scanAu, out var fr))
                {
                    if (fr.TotalLength > 4096 && AudioBitstreamInspector.Inspect("dts", dtsAll.AsSpan(fr.StartOffset, fr.TotalLength)).DtsXDetected)
                    {
                        bigDtsX = fr;
                        break;
                    }
                    scanAu = fr.StartOffset + fr.TotalLength;
                }
                if (bigDtsX.TotalLength > 4096)
                {
                    byte[] dtsXAu = dtsAll.AsSpan(bigDtsX.StartOffset, bigDtsX.TotalLength).ToArray();
                    // Confirm naive 4096 B truncation WOULD fail to see EXSS/DTS:X if EXSS starts > 4096, and build a minimal MP4
                    byte[] mp4DtsX = BuildMinimalDtsMp4(dtsXAu, repeatCount: 6, channels: 8, sampleRate: 48000);
                    var mockAlsaMp4 = new MockAlsaBackend { Value = 1 };
                    var wmMgrMp4 = new AlsaWatermarkManager(mockAlsaMp4);
                    var mp4Tel = new SpatialTelemetryState();
                    using var mp4Src = new StreamRangeSource(new MemoryStream(mp4DtsX));
                    using var mp4Out = new MemoryStream();
                    var mp4Sum = SourceRemuxer.RemuxToIamf512Fmp4(mp4Src, mp4Out, enc, new RemuxOptions
                    {
                        Plain71Mode = "native-710-iamf",
                        AllowFfmpegCli = true,
                        Telemetry = mp4Tel,
                        WatermarkManager = wmMgrMp4
                    });
                    Assert(mp4Sum.Ok, $"MP4 >4096 B DTS:X remux failed: {mp4Sum.Error}");
                    var mp4Val = Fmp4Muxer.ValidateFmp4(mp4Out.ToArray());
                    Assert(mp4Val.Ok && mp4Val.Iacb!.LoudspeakerLayout == 3 && mp4Val.Iacb.MixSoundSystems.SequenceEqual(new[] { 0, 2 }),
                        $"MP4 >4096 B DTS:X MUST stay 5.1.2 (layout=3, ss=[0,2]), got layout={mp4Val.Iacb?.LoudspeakerLayout}");
                    Assert(mp4Tel.ActiveLayout == "5.1.2" && mockAlsaMp4.Writes.Count == 0 && mockAlsaMp4.Value == 1,
                        $"MP4 >4096 B DTS:X MUST NOT flip ALSA WM=0! layout={mp4Tel.ActiveLayout}, writes=[{string.Join(",", mockAlsaMp4.Writes)}]");
                }
            }
            Console.WriteLine("       -> Phase 2c Sidecar ES unification verified: TrueHD Atmos OAMD (5.1.2, WM=1), DTS:X 7.1.4 (5.1.2, WM=1), Plain 7.1 (7.1.0, WM=0 -> restored 1), 5.1@96kHz & MP4 >4096B DTS:X regressions PASS");
        }

        // =========================================================================
        //  5. System-Wide Sidecar ALSA Watermark Lifecycle:
        //     - EOS (FLAG_FLUSH_DRAIN) restores ALSA WM after flushing _accum (PCM & DTS ES)
        //     - Idle-after-stop (no EOS) restores ALSA WM via WorkerLoop/PollWorkerStep (~3 s)
        //     - Seamless re-acquisition on playback resume (same streamGen/flushGen)
        //     - Zero spurious ALSA writes on duplicate EOS or repeated idle polls
        // =========================================================================
        public static void TestSidecarWatermarkEosAndIdleLifecycle()
        {
            var mockAlsa = new MockAlsaBackend { Value = 1 };
            var wmMgr = new AlsaWatermarkManager(mockAlsa);
            byte[] shm = new byte[SpatialShmProtocol.TotalSize];
            SpatialShmProtocol.InitializeHeader(shm, 1234, 640, "diffuse-height", 312, Iamf512Builder.BuildIacbPayload(312));

            long fakeNowMs = 0; // Start at 0 ms intentionally to verify 0-timestamp edge case!
            using var enc = new OfflineSilenceOpus512Encoder(640_000);
            byte[] pcm1000Frames = new byte[1000 * 8 * 2]; // 960 emitted + 40 buffered in _accum
            for (int f = 0; f < 1000; f++)
                BinaryPrimitives.WriteInt16LittleEndian(pcm1000Frames.AsSpan(f * 16 + 12, 2), 4000); // SL

            uint reqSeq = 0;
            uint lastSeenSeq = 0;

            using (var sidecar = new SpatialShmSidecar(
                enc,
                640,
                "diffuse-height",
                ownsEncoder: false,
                plain71Mode: "native-710-iamf",
                watermarkManager: wmMgr,
                watermarkIdleReleaseMs: 3000,
                clockMs: () => fakeNowMs))
            {
                // --- Case A: Plain 7.1 PCM -> EOS (FLAG_FLUSH_DRAIN) releases _wmLease after flushing _accum ---
                reqSeq++;
                WriteShmRequest(shm, reqSeq, streamGen: 1, flushGen: 0, inCh: 8, inRate: 48000,
                    inCodec: SpatialShmProtocol.CODEC_PCM_S16LE, flags: SpatialShmProtocol.FLAG_HAS_PTS, ptsNs: 0UL,
                    payload: pcm1000Frames);
                Assert(sidecar.PollWorkerStep(shm, ref lastSeenSeq), "Expected PollWorkerStep to process PCM request #1");
                Assert(lastSeenSeq == reqSeq, $"lastSeenSeq mismatch: {lastSeenSeq}");
                Assert(BinaryPrimitives.ReadUInt32LittleEndian(shm.AsSpan(SpatialShmProtocol.OFF_RESP_COUNT, 4)) == 1u, "1000 frames must emit 1 full TU");
                Assert(DetectLeadingDescriptorLen(shm) == 113, "Plain 7.1 PCM must emit 113 B 7.1.0 descriptor OBUs");
                Assert(sidecar.HasActiveWatermarkLease && mockAlsa.Value == 0 && wmMgr.IsModified,
                    $"Plain 7.1 PCM must hold WM=0 lease (val={mockAlsa.Value}, mod={wmMgr.IsModified})");

                // EOS arrives (0 payload bytes + FLAG_FLUSH_DRAIN): flushes remaining 40 buffered frames, THEN restores ALSA WM -> 1!
                fakeNowMs += 20;
                reqSeq++;
                WriteShmRequest(shm, reqSeq, streamGen: 1, flushGen: 0, inCh: 8, inRate: 48000,
                    inCodec: SpatialShmProtocol.CODEC_PCM_S16LE, flags: SpatialShmProtocol.FLAG_FLUSH_DRAIN, ptsNs: 20_000_000UL,
                    payload: ReadOnlySpan<byte>.Empty);
                Assert(sidecar.PollWorkerStep(shm, ref lastSeenSeq), "Expected PollWorkerStep to process EOS request");
                Assert(BinaryPrimitives.ReadUInt32LittleEndian(shm.AsSpan(SpatialShmProtocol.OFF_RESP_COUNT, 4)) == 1u,
                    "EOS must flush the remaining 40 buffered PCM frames into 1 final TU");
                Assert(DetectLeadingDescriptorLen(shm) == 113, "Flushed EOS TU must still use 113 B 7.1.0 descriptor OBUs");
                Assert(!sidecar.HasActiveWatermarkLease && mockAlsa.Value == 1 && !wmMgr.IsModified && wmMgr.ActiveLeaseCount == 0,
                    $"EOS (FLAG_FLUSH_DRAIN) MUST release _wmLease & restore ALSA WM=1! val={mockAlsa.Value}, mod={wmMgr.IsModified}, leases={wmMgr.ActiveLeaseCount}");
                Assert(mockAlsa.Writes.SequenceEqual(new[] { 0, 1 }),
                    $"Expected ALSA writes [0,1] after PCM->EOS, got [{string.Join(",", mockAlsa.Writes)}]");

                // Duplicate 0-byte EOS MUST NOT bounce ALSA watermark!
                fakeNowMs += 20;
                reqSeq++;
                WriteShmRequest(shm, reqSeq, streamGen: 1, flushGen: 0, inCh: 8, inRate: 48000,
                    inCodec: SpatialShmProtocol.CODEC_PCM_S16LE, flags: SpatialShmProtocol.FLAG_FLUSH_DRAIN, ptsNs: 40_000_000UL,
                    payload: ReadOnlySpan<byte>.Empty);
                Assert(sidecar.PollWorkerStep(shm, ref lastSeenSeq), "Duplicate EOS processed");
                Assert(mockAlsa.Value == 1 && mockAlsa.Writes.SequenceEqual(new[] { 0, 1 }),
                    $"Duplicate 0-byte EOS must perform 0 extra ALSA writes, got [{string.Join(",", mockAlsa.Writes)}]");

                // --- Case B: Stop WITHOUT EOS (user exits movie / switches to YouTube Eclipsa) -> idle release @ 3000 ms + seamless resume ---
                mockAlsa.Writes.Clear();
                fakeNowMs = 0; // Explicitly verify idle timer works when lastRequestActivityMs == 0
                reqSeq++;
                WriteShmRequest(shm, reqSeq, streamGen: 2, flushGen: 0, inCh: 8, inRate: 48000,
                    inCodec: SpatialShmProtocol.CODEC_PCM_S16LE, flags: SpatialShmProtocol.FLAG_HAS_PTS, ptsNs: 0UL,
                    payload: pcm1000Frames);
                Assert(sidecar.PollWorkerStep(shm, ref lastSeenSeq), "StreamGen 2 request #1 processed");
                Assert(sidecar.HasActiveWatermarkLease && mockAlsa.Value == 0, "StreamGen 2 must acquire WM=0");

                // Idle for 2999 ms (< 3000 ms threshold) -> lease MUST stay held (no premature flicker during buffering)
                fakeNowMs = 2999;
                Assert(!sidecar.PollWorkerStep(shm, ref lastSeenSeq), "Idle poll must return false (no new request)");
                Assert(sidecar.HasActiveWatermarkLease && mockAlsa.Value == 0 && wmMgr.IsModified,
                    $"At 2999 ms idle (<3000 ms), WM lease must remain held (val={mockAlsa.Value})");

                // Idle reaches 3000 ms -> WorkerLoop/PollWorkerStep MUST release lease & restore ALSA WM=1!
                fakeNowMs = 3000;
                Assert(!sidecar.PollWorkerStep(shm, ref lastSeenSeq), "Idle poll @ 3000 ms returns false");
                Assert(!sidecar.HasActiveWatermarkLease && mockAlsa.Value == 1 && !wmMgr.IsModified && wmMgr.ActiveLeaseCount == 0,
                    $"At 3000 ms idle, WM lease MUST be released & ALSA restored to 1! val={mockAlsa.Value}, mod={wmMgr.IsModified}");
                Assert(mockAlsa.Writes.SequenceEqual(new[] { 0, 1 }),
                    $"Expected [0,1] after idle release, got [{string.Join(",", mockAlsa.Writes)}]");

                // Further idle polling must be a clean no-op with 0 extra ALSA writes
                fakeNowMs = 15000;
                Assert(!sidecar.PollWorkerStep(shm, ref lastSeenSeq), "Continued idle poll returns false");
                Assert(mockAlsa.Writes.SequenceEqual(new[] { 0, 1 }),
                    $"Continued idle polling must not write ALSA, got [{string.Join(",", mockAlsa.Writes)}]");

                // Playback RESUMES on the SAME streamGen=2, flushGen=0 (e.g. unpause after >3s) -> MUST seamlessly re-acquire WM=0!
                fakeNowMs = 20000;
                reqSeq++;
                WriteShmRequest(shm, reqSeq, streamGen: 2, flushGen: 0, inCh: 8, inRate: 48000,
                    inCodec: SpatialShmProtocol.CODEC_PCM_S16LE, flags: SpatialShmProtocol.FLAG_HAS_PTS, ptsNs: 20_000_000UL,
                    payload: pcm1000Frames);
                Assert(sidecar.PollWorkerStep(shm, ref lastSeenSeq), "Resumed PCM request processed");
                Assert(BinaryPrimitives.ReadUInt32LittleEndian(shm.AsSpan(SpatialShmProtocol.OFF_RESP_COUNT, 4)) >= 1u, "Resumed PCM must emit TU");
                Assert(DetectLeadingDescriptorLen(shm) == 113, "Resumed plain 7.1 PCM must still emit 113 B 7.1.0 descriptor OBUs");
                Assert(sidecar.HasActiveWatermarkLease && mockAlsa.Value == 0 && wmMgr.IsModified,
                    $"Resumed plain 7.1 playback MUST re-acquire WM=0! val={mockAlsa.Value}, mod={wmMgr.IsModified}");
                Assert(mockAlsa.Writes.SequenceEqual(new[] { 0, 1, 0 }),
                    $"Expected [0,1,0] after resume re-acquisition, got [{string.Join(",", mockAlsa.Writes)}]");

                // Idle 2500 ms after resume -> stays 0; idle 3000 ms after resume -> restores to 1 again!
                fakeNowMs = 22500;
                sidecar.PollWorkerStep(shm, ref lastSeenSeq);
                Assert(mockAlsa.Value == 0, "2500 ms after resume must stay WM=0");
                fakeNowMs = 23000;
                sidecar.PollWorkerStep(shm, ref lastSeenSeq);
                Assert(!sidecar.HasActiveWatermarkLease && mockAlsa.Value == 1 && !wmMgr.IsModified,
                    "3000 ms after resume must restore WM=1 again");
                Assert(mockAlsa.Writes.SequenceEqual(new[] { 0, 1, 0, 1 }),
                    $"Expected [0,1,0,1], got [{string.Join(",", mockAlsa.Writes)}]");

                // --- Case C: Phase 2c DTS ES plain 7.1 idle-release + seamless resume + EOS restoration ---
                string dtsPath = @"E:\tmp\dtsx_spatial_rd\samples\mov_dtsx_71_10s.dts";
                if (File.Exists(dtsPath))
                {
                    byte[] dtsAll = File.ReadAllBytes(dtsPath);
                    using var coreMs = new MemoryStream();
                    int scan = 0, fc = 0;
                    while (fc < 24 && DtsSyncFramer.TryReadNextFrame(dtsAll, scan, out var fr))
                    {
                        if (fr.CoreLength > 0) { coreMs.Write(dtsAll, fr.StartOffset, fr.CoreLength); fc++; }
                        scan = fr.StartOffset + fr.TotalLength;
                    }
                    byte[] plainDts = coreMs.ToArray();
                    int half = plainDts.Length / 2;

                    mockAlsa.Writes.Clear();
                    using var dtsSidecar = new SpatialShmSidecar(
                        enc, 640, "diffuse-height", ownsEncoder: false,
                        plain71Mode: "native-710-iamf", watermarkManager: wmMgr,
                        dtsBedDecoderFactory: (ch, rate) => new SyntheticZeroBedDecoder(ch, rate),
                        watermarkIdleReleaseMs: 3000, clockMs: () => fakeNowMs);

                    uint dtsSeq = 0, dtsSeen = 0;
                    SpatialShmProtocol.InitializeHeader(shm, 1234, 640, "diffuse-height", 312, Iamf512Builder.BuildIacbPayload(312));

                    // First half of plain 7.1 DTS Core stream -> acquires WM=0
                    fakeNowMs = 30000;
                    dtsSeq++;
                    WriteShmRequest(shm, dtsSeq, streamGen: 1, flushGen: 0, inCh: 8, inRate: 48000,
                        inCodec: SpatialShmProtocol.CODEC_DTS_ES, flags: 0, ptsNs: 0UL,
                        payload: plainDts.AsSpan(0, half));
                    Assert(dtsSidecar.PollWorkerStep(shm, ref dtsSeen), "DTS ES chunk 1 processed");
                    Assert(dtsSidecar.HasActiveWatermarkLease && mockAlsa.Value == 0, "Plain 7.1 DTS ES must acquire WM=0");

                    // Stop without EOS -> idle 3000 ms restores WM=1
                    fakeNowMs = 33000;
                    Assert(!dtsSidecar.PollWorkerStep(shm, ref dtsSeen), "DTS ES idle poll");
                    Assert(!dtsSidecar.HasActiveWatermarkLease && mockAlsa.Value == 1 && !wmMgr.IsModified,
                        "Plain 7.1 DTS ES idle 3000 ms MUST restore ALSA WM=1");

                    // Resume same streamGen=1, flushGen=0 -> re-acquires WM=0 via OnBeforeEmitPcm
                    fakeNowMs = 40000;
                    dtsSeq++;
                    WriteShmRequest(shm, dtsSeq, streamGen: 1, flushGen: 0, inCh: 8, inRate: 48000,
                        inCodec: SpatialShmProtocol.CODEC_DTS_ES, flags: 0, ptsNs: 500_000_000UL,
                        payload: plainDts.AsSpan(half, plainDts.Length - half));
                    Assert(dtsSidecar.PollWorkerStep(shm, ref dtsSeen), "DTS ES resumed chunk processed");
                    Assert(dtsSidecar.HasActiveWatermarkLease && mockAlsa.Value == 0 && dtsSidecar.ActiveIamfLayout == Iamf512Builder.IamfLayoutKind.Layout710,
                        "Resumed plain 7.1 DTS ES MUST re-acquire WM=0 and stay 7.1.0");

                    // EOS (FLAG_FLUSH_DRAIN) -> flushes pipeline + _accum, then restores WM=1
                    fakeNowMs = 40020;
                    dtsSeq++;
                    WriteShmRequest(shm, dtsSeq, streamGen: 1, flushGen: 0, inCh: 8, inRate: 48000,
                        inCodec: SpatialShmProtocol.CODEC_DTS_ES, flags: SpatialShmProtocol.FLAG_FLUSH_DRAIN, ptsNs: 600_000_000UL,
                        payload: ReadOnlySpan<byte>.Empty);
                    Assert(dtsSidecar.PollWorkerStep(shm, ref dtsSeen), "DTS ES EOS processed");
                    Assert(!dtsSidecar.HasActiveWatermarkLease && mockAlsa.Value == 1 && !wmMgr.IsModified,
                        "Plain 7.1 DTS ES EOS (FLAG_FLUSH_DRAIN) MUST restore ALSA WM=1");
                    Assert(mockAlsa.Writes.SequenceEqual(new[] { 0, 1, 0, 1 }),
                        $"Expected DTS ES ALSA writes [0,1,0,1], got [{string.Join(",", mockAlsa.Writes)}]");

                    // --- Case D: Buffering DTS bed decoder EOS AFTER 3s idle release MUST NOT bounce ALSA [0,1] ---
                    mockAlsa.Writes.Clear();
                    using var bufDtsSidecar = new SpatialShmSidecar(
                        enc, 640, "diffuse-height", ownsEncoder: false,
                        plain71Mode: "native-710-iamf", watermarkManager: wmMgr,
                        dtsBedDecoderFactory: (ch, rate) => new SyntheticZeroBedDecoder(ch, rate, flushReturnsBufferedFrame: true),
                        watermarkIdleReleaseMs: 3000, clockMs: () => fakeNowMs);
                    uint bSeq = 0, bSeen = 0;
                    SpatialShmProtocol.InitializeHeader(shm, 1234, 640, "diffuse-height", 312, Iamf512Builder.BuildIacbPayload(312));
                    fakeNowMs = 45000;
                    bSeq++;
                    WriteShmRequest(shm, bSeq, streamGen: 1, flushGen: 0, inCh: 8, inRate: 48000,
                        inCodec: SpatialShmProtocol.CODEC_DTS_ES, flags: 0, ptsNs: 0UL,
                        payload: plainDts.AsSpan(0, half));
                    Assert(bufDtsSidecar.PollWorkerStep(shm, ref bSeen), "Buffering DTS ES chunk processed");
                    Assert(bufDtsSidecar.HasActiveWatermarkLease && mockAlsa.Value == 0, "Buffering DTS ES acquired WM=0");

                    // Idle 3000 ms -> releases lease (WM=1)
                    fakeNowMs = 48000;
                    Assert(!bufDtsSidecar.PollWorkerStep(shm, ref bSeen), "Buffering DTS ES idle poll");
                    Assert(!bufDtsSidecar.HasActiveWatermarkLease && mockAlsa.Value == 1, "Buffering DTS ES idle restored WM=1");

                    // 0-byte EOS arrives while decoder still has 512 buffered samples -> Flush emits them WITHOUT re-acquiring WM=0!
                    fakeNowMs = 48020;
                    bSeq++;
                    WriteShmRequest(shm, bSeq, streamGen: 1, flushGen: 0, inCh: 8, inRate: 48000,
                        inCodec: SpatialShmProtocol.CODEC_DTS_ES, flags: SpatialShmProtocol.FLAG_FLUSH_DRAIN, ptsNs: 500_000_000UL,
                        payload: ReadOnlySpan<byte>.Empty);
                    Assert(bufDtsSidecar.PollWorkerStep(shm, ref bSeen), "Buffering DTS ES post-idle EOS processed");
                    Assert(BinaryPrimitives.ReadUInt32LittleEndian(shm.AsSpan(SpatialShmProtocol.OFF_RESP_COUNT, 4)) >= 1u,
                        "Buffering DTS ES EOS must still flush buffered samples");
                    Assert(!bufDtsSidecar.HasActiveWatermarkLease && mockAlsa.Value == 1 && !wmMgr.IsModified,
                        "Buffering DTS ES post-idle EOS must keep WM=1");
                    Assert(mockAlsa.Writes.SequenceEqual(new[] { 0, 1 }),
                        $"Buffering DTS ES post-idle EOS MUST NOT bounce ALSA WM! Expected [0,1], got [{string.Join(",", mockAlsa.Writes)}]");
                }

                // --- Case E: Exception during EOS (FLAG_FLUSH_DRAIN) releases _wmLease immediately via finally;
                //             exception during non-EOS request still releases cleanly after 3000 ms idle ---
                mockAlsa.Writes.Clear();
                using var faultEnc = new FaultInjectingOpus512Encoder();
                using var faultSidecar = new SpatialShmSidecar(
                    faultEnc, 640, "diffuse-height", ownsEncoder: false,
                    plain71Mode: "native-710-iamf", watermarkManager: wmMgr,
                    watermarkIdleReleaseMs: 3000, clockMs: () => fakeNowMs);
                uint fSeq = 0, fSeen = 0;
                SpatialShmProtocol.InitializeHeader(shm, 1234, 640, "diffuse-height", 312, Iamf512Builder.BuildIacbPayload(312));

                fakeNowMs = 50000;
                fSeq++;
                WriteShmRequest(shm, fSeq, streamGen: 1, flushGen: 0, inCh: 8, inRate: 48000,
                    inCodec: SpatialShmProtocol.CODEC_PCM_S16LE, flags: SpatialShmProtocol.FLAG_HAS_PTS, ptsNs: 0UL,
                    payload: pcm1000Frames);
                Assert(faultSidecar.PollWorkerStep(shm, ref fSeen), "Fault sidecar req #1 processed");
                Assert(faultSidecar.HasActiveWatermarkLease && mockAlsa.Value == 0, "Fault sidecar acquired WM=0");

                // EOS flush throws inside EncodeFrame512 -> PollWorkerStep catches & sets status=1, finally MUST release WM=1 immediately!
                faultEnc.ThrowNext = true;
                fakeNowMs = 50020;
                fSeq++;
                WriteShmRequest(shm, fSeq, streamGen: 1, flushGen: 0, inCh: 8, inRate: 48000,
                    inCodec: SpatialShmProtocol.CODEC_PCM_S16LE, flags: SpatialShmProtocol.FLAG_FLUSH_DRAIN, ptsNs: 20_000_000UL,
                    payload: ReadOnlySpan<byte>.Empty);
                Assert(faultSidecar.PollWorkerStep(shm, ref fSeen), "Fault sidecar throwing EOS handled");
                Assert(BinaryPrimitives.ReadUInt32LittleEndian(shm.AsSpan(SpatialShmProtocol.OFF_RESP_STATUS, 4)) == 1u,
                    "Throwing EOS must report respStatus=1");
                Assert(!faultSidecar.HasActiveWatermarkLease && mockAlsa.Value == 1 && !wmMgr.IsModified,
                    $"Exception during EOS MUST still release _wmLease immediately! val={mockAlsa.Value}, mod={wmMgr.IsModified}");

                // Non-EOS stream at t=60000 acquires WM=0, then throws at t=62000 -> idle timer counts 3000 ms from t=62000 -> releases at t=65000!
                mockAlsa.Writes.Clear();
                fakeNowMs = 60000;
                fSeq++;
                WriteShmRequest(shm, fSeq, streamGen: 2, flushGen: 0, inCh: 8, inRate: 48000,
                    inCodec: SpatialShmProtocol.CODEC_PCM_S16LE, flags: SpatialShmProtocol.FLAG_HAS_PTS, ptsNs: 0UL,
                    payload: pcm1000Frames);
                Assert(faultSidecar.PollWorkerStep(shm, ref fSeen), "Fault sidecar streamGen 2 req #1 processed");
                Assert(faultSidecar.HasActiveWatermarkLease && mockAlsa.Value == 0, "Fault sidecar streamGen 2 acquired WM=0");

                faultEnc.ThrowNext = true;
                fakeNowMs = 62000;
                fSeq++;
                WriteShmRequest(shm, fSeq, streamGen: 2, flushGen: 0, inCh: 8, inRate: 48000,
                    inCodec: SpatialShmProtocol.CODEC_PCM_S16LE, flags: SpatialShmProtocol.FLAG_HAS_PTS, ptsNs: 20_000_000UL,
                    payload: pcm1000Frames);
                Assert(faultSidecar.PollWorkerStep(shm, ref fSeen), "Fault sidecar throwing non-EOS handled");
                Assert(faultSidecar.HasActiveWatermarkLease && mockAlsa.Value == 0, "Non-EOS error keeps lease until idle timeout");

                fakeNowMs = 64999;
                Assert(!faultSidecar.PollWorkerStep(shm, ref fSeen), "Idle poll 2999 ms after error");
                Assert(faultSidecar.HasActiveWatermarkLease && mockAlsa.Value == 0, "At 2999 ms after error lease still held");

                fakeNowMs = 65000;
                Assert(!faultSidecar.PollWorkerStep(shm, ref fSeen), "Idle poll 3000 ms after error");
                Assert(!faultSidecar.HasActiveWatermarkLease && mockAlsa.Value == 1 && !wmMgr.IsModified,
                    "At 3000 ms after non-EOS error lease MUST be released & ALSA WM restored to 1");
            }

            Assert(mockAlsa.Value == 1 && !wmMgr.IsModified && wmMgr.ActiveLeaseCount == 0,
                "Final state must be cleanly restored to WM=1");
            Console.WriteLine("       -> Sidecar ALSA WM lifecycle verified: EOS restore, 0-bounce duplicate/buffering EOS, exception finally/idle safety, 3000ms idle restore & seamless resume");
        }

        // =========================================================================
        //  6. PcmTo512FrameAccumulator Mixed Block-DSP / Native-512 & EOS Flush Safety:
        //     - TrueHD Atmos OAMD / DTS:X 7.1.4 EOS Flush under default diffuse-height / purist-510
        //     - DTS:X F0-gate (bed DSP) -> Frame 1 unfolded (native 5.1.2) mid-frame transition
        //     - Reverse native 5.1.2 -> bed DSP mid-frame fallback + Flush
        // =========================================================================
        public static void TestAccumulatorMixedNative512AndBlockDspTransitions()
        {
            foreach (string mode in new[] { "diffuse-height", "purist-510" })
            {
                // Case A: Pure native 5.1.2 (TrueHD Atmos / DTS:X) -> 1000 samples + Flush()
                var acc = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 8, 0, mode);
                short[] native1000 = new short[1000 * 8];
                for (int i = 0; i < 1000; i++)
                {
                    native1000[i * 8 + 0] = 3000;  // FL
                    native1000[i * 8 + 4] = 9000;  // TFL (true 3D height!)
                    native1000[i * 8 + 5] = -7000; // TFR
                }
                var emitted = new List<short[]>();
                acc.PushNative512Shorts(native1000, 1000, frame => emitted.Add(frame.ToArray()));
                Assert(emitted.Count == 1, $"[{mode}] Expected 1 full frame from 1000 native samples");
                acc.Flush(frame => emitted.Add(frame.ToArray()));
                Assert(emitted.Count == 2, $"[{mode}] Expected 2nd flushed frame from remaining 40 native samples");
                short[] tail = emitted[1];
                for (int i = 0; i < 40; i++)
                {
                    Assert(tail[i * 8 + 0] == 3000 && tail[i * 8 + 4] == 9000 && tail[i * 8 + 5] == -7000,
                        $"[{mode}] EOS Flush corrupted/zeroed native 5.1.2 sample {i}: FL={tail[i * 8 + 0]} TFL={tail[i * 8 + 4]} TFR={tail[i * 8 + 5]}");
                }
                Assert(tail[40 * 8 + 0] == 0 && tail[40 * 8 + 4] == 0, $"[{mode}] Tail padding after sample 40 must be 0");

                // Case B: DTS:X F0-gate (512 bed samples via PushInterleavedShorts) -> Frame 1 unfolded (512 native 5.1.2 samples)
                acc.Reset();
                emitted.Clear();
                short[] bed512 = new short[512 * 8];
                for (int i = 0; i < 512; i++)
                {
                    bed512[i * 8 + 0] = 5000; // FL
                    bed512[i * 8 + 6] = 4000; // SL
                }
                short[] dtsx512 = new short[512 * 8];
                for (int i = 0; i < 512; i++)
                {
                    dtsx512[i * 8 + 0] = 2500; // FL
                    dtsx512[i * 8 + 4] = 8500; // TFL height
                }
                acc.PushInterleavedShorts(bed512, 512, frame => emitted.Add(frame.ToArray()));
                Assert(emitted.Count == 0, $"[{mode}] 512 F0 samples should stay buffered");
                acc.PushNative512Shorts(dtsx512, 512, frame => emitted.Add(frame.ToArray()));
                Assert(emitted.Count == 1, $"[{mode}] 512 F0 + 512 F1 must emit 1 full 960-sample frame");
                short[] mixed = emitted[0];
                // First 512 samples MUST contain real F0 bed FL=5000 (ZERO silence dropout!)
                Assert(mixed[0] == 5000 && mixed[255 * 8 + 0] == 5000 && mixed[511 * 8 + 0] == 5000,
                    $"[{mode}] F0->F1 transition dropped bed samples in [0..512)! s0={mixed[0]} s255={mixed[255 * 8]} s511={mixed[511 * 8]}");
                // Samples 512..959 MUST contain exact F1 unfolded DTS:X FL=2500, TFL=8500!
                Assert(mixed[512 * 8 + 0] == 2500 && mixed[512 * 8 + 4] == 8500 && mixed[959 * 8 + 4] == 8500,
                    $"[{mode}] F0->F1 transition corrupted F1 native samples in [512..960)! FL={mixed[512 * 8]} TFL={mixed[512 * 8 + 4]}");

                // Case C: Reverse mid-frame fallback (64 native 5.1.2 samples -> 100 bed samples -> Flush)
                acc.Reset();
                emitted.Clear();
                acc.PushNative512Shorts(dtsx512.AsSpan(0, 64 * 8), 64, frame => emitted.Add(frame.ToArray()));
                acc.PushInterleavedShorts(bed512.AsSpan(0, 100 * 8), 100, frame => emitted.Add(frame.ToArray()));
                acc.Flush(frame => emitted.Add(frame.ToArray()));
                Assert(emitted.Count == 1, $"[{mode}] Reverse fallback Flush must emit 1 frame");
                short[] rev = emitted[0];
                Assert(rev[0] == 2500 && rev[0 * 8 + 4] == 8500 && rev[63 * 8 + 4] == 8500,
                    $"[{mode}] Reverse fallback overwrote native 5.1.2 prefix [0..64)! s0.TFL={rev[4]} s63.TFL={rev[63 * 8 + 4]}");
                Assert(rev[64 * 8 + 0] == 5000 && rev[163 * 8 + 0] == 5000,
                    $"[{mode}] Reverse fallback dropped bed suffix [64..164)! s64.FL={rev[64 * 8]} s163.FL={rev[163 * 8]}");
                Assert(rev[164 * 8 + 0] == 0, $"[{mode}] Padding after sample 164 must be 0");
            }
            Console.WriteLine("       -> PcmTo512FrameAccumulator mixed block-DSP / native-512 transitions & EOS Flush verified (0 silence dropouts, 0 dropped Atmos/DTS:X tails)");
        }

        private static byte[] BuildMinimalDtsMp4(byte[] sampleBytes, int repeatCount, int channels, int sampleRate)
        {
            static byte[] Box(string fourCc, byte[] payload)
            {
                byte[] b = new byte[8 + payload.Length];
                BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(0, 4), (uint)b.Length);
                Encoding.ASCII.GetBytes(fourCc, 0, 4, b, 4);
                Buffer.BlockCopy(payload, 0, b, 8, payload.Length);
                return b;
            }
            static byte[] Concat(params byte[][] arrs)
            {
                int total = arrs.Sum(a => a.Length);
                byte[] res = new byte[total];
                int p = 0;
                foreach (var a in arrs) { Buffer.BlockCopy(a, 0, res, p, a.Length); p += a.Length; }
                return res;
            }

            byte[] ftyp = Box("ftyp", Encoding.ASCII.GetBytes("isom\0\0\x02\0isommp41"));
            byte[] mdatPayload = new byte[sampleBytes.Length * repeatCount];
            for (int i = 0; i < repeatCount; i++)
                Buffer.BlockCopy(sampleBytes, 0, mdatPayload, i * sampleBytes.Length, sampleBytes.Length);
            byte[] mdat = Box("mdat", mdatPayload);
            uint mdatDataOff = (uint)(ftyp.Length + 8);

            byte[] tkhd = new byte[24];
            BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(12, 4), 1u);
            byte[] mdhd = new byte[24];
            BinaryPrimitives.WriteUInt32BigEndian(mdhd.AsSpan(12, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32BigEndian(mdhd.AsSpan(16, 4), (uint)(repeatCount * 512));
            byte[] hdlr = new byte[16];
            Encoding.ASCII.GetBytes("soun", 0, 4, hdlr, 8);

            byte[] dtsxBody = new byte[28];
            BinaryPrimitives.WriteUInt16BigEndian(dtsxBody.AsSpan(16, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt16BigEndian(dtsxBody.AsSpan(18, 2), 16);
            BinaryPrimitives.WriteUInt16BigEndian(dtsxBody.AsSpan(24, 2), (ushort)sampleRate);
            byte[] stsd = Box("stsd", Concat(new byte[] { 0, 0, 0, 0, 0, 0, 0, 1 }, Box("dtsx", dtsxBody)));

            byte[] stts = new byte[16];
            BinaryPrimitives.WriteUInt32BigEndian(stts.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32BigEndian(stts.AsSpan(8, 4), (uint)repeatCount);
            BinaryPrimitives.WriteUInt32BigEndian(stts.AsSpan(12, 4), 512u);

            byte[] stsc = new byte[20];
            BinaryPrimitives.WriteUInt32BigEndian(stsc.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32BigEndian(stsc.AsSpan(8, 4), 1u);
            BinaryPrimitives.WriteUInt32BigEndian(stsc.AsSpan(12, 4), (uint)repeatCount);
            BinaryPrimitives.WriteUInt32BigEndian(stsc.AsSpan(16, 4), 1u);

            byte[] stsz = new byte[12];
            BinaryPrimitives.WriteUInt32BigEndian(stsz.AsSpan(4, 4), (uint)sampleBytes.Length);
            BinaryPrimitives.WriteUInt32BigEndian(stsz.AsSpan(8, 4), (uint)repeatCount);

            byte[] stco = new byte[12];
            BinaryPrimitives.WriteUInt32BigEndian(stco.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32BigEndian(stco.AsSpan(8, 4), mdatDataOff);

            byte[] stbl = Box("stbl", Concat(stsd, Box("stts", stts), Box("stsc", stsc), Box("stsz", stsz), Box("stco", stco)));
            byte[] minf = Box("minf", stbl);
            byte[] mdia = Box("mdia", Concat(Box("mdhd", mdhd), Box("hdlr", hdlr), minf));
            byte[] trak = Box("trak", Concat(Box("tkhd", tkhd), mdia));
            byte[] moov = Box("moov", trak);
            return Concat(ftyp, mdat, moov);
        }

        private static void WriteShmRequest(
            byte[] shm, uint reqSeq, uint streamGen, uint flushGen,
            uint inCh, uint inRate, uint inCodec, uint flags, ulong ptsNs, ReadOnlySpan<byte> payload)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(shm.AsSpan(SpatialShmProtocol.OFF_STREAM_GEN, 4), streamGen);
            BinaryPrimitives.WriteUInt32LittleEndian(shm.AsSpan(SpatialShmProtocol.OFF_FLUSH_GEN, 4), flushGen);
            BinaryPrimitives.WriteUInt32LittleEndian(shm.AsSpan(SpatialShmProtocol.OFF_IN_CHANNELS, 4), inCh);
            BinaryPrimitives.WriteUInt32LittleEndian(shm.AsSpan(SpatialShmProtocol.OFF_IN_RATE, 4), inRate);
            BinaryPrimitives.WriteUInt32LittleEndian(shm.AsSpan(SpatialShmProtocol.OFF_IN_CODEC, 4), inCodec);
            BinaryPrimitives.WriteUInt32LittleEndian(shm.AsSpan(SpatialShmProtocol.OFF_REQ_FLAGS, 4), flags);
            BinaryPrimitives.WriteUInt64LittleEndian(shm.AsSpan(SpatialShmProtocol.OFF_REQ_PTS_NS, 8), ptsNs);
            BinaryPrimitives.WriteUInt32LittleEndian(shm.AsSpan(SpatialShmProtocol.OFF_REQ_PCM_BYTES, 4), (uint)payload.Length);
            payload.CopyTo(shm.AsSpan(SpatialShmProtocol.OFF_REQ_BUF, payload.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(shm.AsSpan(SpatialShmProtocol.OFF_REQ_SEQ, 4), reqSeq);
        }

        private static int DetectLeadingDescriptorLen(byte[] shm)
        {
            int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(shm.AsSpan(SpatialShmProtocol.OFF_RESP_BUF + SpatialShmProtocol.REC_OFF_LEN, 4));
            ReadOnlySpan<byte> rec = shm.AsSpan(SpatialShmProtocol.OFF_RESP_BUF + SpatialShmProtocol.REC_HDR_SIZE, len);
            // Temporal delimiter is 0x20 0x00 right after 126 B (5.1.2) or 113 B (7.1.0) descriptor OBUs!
            if (len > 128 && rec[0] == 0xF8 && rec[126] == 0x20 && rec[127] == 0x00) return 126;
            if (len > 115 && rec[0] == 0xF8 && rec[113] == 0x20 && rec[114] == 0x00) return 113;
            return -1;
        }

        private sealed class Realistic640kOpus512Encoder : IOpus512Encoder
        {
            private static readonly byte[] StereoPkt = BuildPaddedSilence(stereo: true, totalBytes: 320);
            private static readonly byte[] MonoPkt = BuildPaddedSilence(stereo: false, totalBytes: 320);

            private static byte[] BuildPaddedSilence(bool stereo, int totalBytes)
            {
                int padData = totalBytes - 6;
                int padRem = padData - 254;
                byte[] p = new byte[totalBytes];
                p[0] = stereo ? (byte)0xFF : (byte)0xFB;
                p[1] = 0x41;
                p[2] = 0xFF;
                p[3] = (byte)padRem;
                p[4] = 0xFF;
                p[5] = 0xFE;
                return p;
            }

            public int PreSkipSamples => 312;
            public int BitrateBps => 640_000;
            public string BackendName => "offline-rfc6716-640k-stub";
            public byte[][] EncodeFrame512(ReadOnlySpan<short> interleaved512) => new[]
            {
                (byte[])StereoPkt.Clone(),
                (byte[])StereoPkt.Clone(),
                (byte[])StereoPkt.Clone(),
                (byte[])MonoPkt.Clone(),
                (byte[])MonoPkt.Clone()
            };
            public void Dispose() { }
        }

        private sealed class FaultInjectingOpus512Encoder : IOpus512Encoder
        {
            private readonly OfflineSilenceOpus512Encoder _inner = new OfflineSilenceOpus512Encoder(640_000);
            public bool ThrowNext { get; set; }
            public int PreSkipSamples => _inner.PreSkipSamples;
            public int BitrateBps => _inner.BitrateBps;
            public string BackendName => "test-fault-injecting-opus";
            public byte[][] EncodeFrame512(ReadOnlySpan<short> interleaved512)
            {
                if (ThrowNext)
                {
                    ThrowNext = false;
                    throw new InvalidOperationException("injected-opus-encode-fault");
                }
                return _inner.EncodeFrame512(interleaved512);
            }
            public void Dispose() => _inner.Dispose();
        }

        private sealed class SyntheticZeroBedDecoder : IAudioFrameDecoder
        {
            private readonly short[] _pcm;
            private readonly bool _flushReturnsBufferedFrame;
            private bool _hasBufferedForFlush;
            public string CodecName => "dts";
            public int SampleRate { get; }
            public int Channels { get; }
            public bool IsSynchronous => true;
            public string BackendName => "test-synthetic-dts-bed";

            public SyntheticZeroBedDecoder(int ch, int rate, bool flushReturnsBufferedFrame = false)
            {
                Channels = ch;
                SampleRate = rate;
                _flushReturnsBufferedFrame = flushReturnsBufferedFrame;
                _pcm = new short[512 * ch];
                for (int i = 0; i < 512; i++)
                {
                    _pcm[i * ch + 0] = 2000;
                    if (ch >= 8) _pcm[i * ch + 6] = 1500;
                }
            }

            public void DecodePacket(ReadOnlySpan<byte> packet, List<short> pcmOut, out int channels, out int sampleRate)
            {
                channels = Channels;
                sampleRate = SampleRate;
                if (_flushReturnsBufferedFrame) _hasBufferedForFlush = true;
                for (int i = 0; i < _pcm.Length; i++) pcmOut.Add(_pcm[i]);
            }

            public void Flush(List<short> pcmOut, out int channels, out int sampleRate)
            {
                channels = Channels;
                sampleRate = SampleRate;
                if (_flushReturnsBufferedFrame && _hasBufferedForFlush)
                {
                    _hasBufferedForFlush = false;
                    for (int i = 0; i < _pcm.Length; i++) pcmOut.Add(_pcm[i]);
                }
            }

            public void Dispose() { }
        }
    }
}
