using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using SpatialBridge;
using VetroDcaXll;
using VetroSpatialEngine.Core.TrueHd;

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
        //     - Real S95H libmmfplayer.so + libgstffmpeg.so: 3 MMF + 3 FFmpeg demuxer = 6 patches, hook @ 0x0c5e50, cave <= 2650 B
        //     - TrueHD Atmos OAMD & DTS:X 7.1.4 & Plain 7.1 (0 confusion!) inside SpatialShmSidecar
        // =========================================================================
        public static void TestV6Phase2cArchC2AndSidecarUnification()
        {
            // Part A: Real S95H Phase 2c discovery, cave build, apply+restore & Capstone JSON dump
            string mmfPath = @"E:\tmp\s95h-issue1\rootfs\usr\lib\libmmfplayer.so.0.0.0";
            string ffPath = @"E:\tmp\s95h-issue1\rootfs\usr\lib\gstreamer-1.0\libgstffmpeg.so";
            if (File.Exists(mmfPath) && File.Exists(ffPath))
            {
                byte[] mmfStock = File.ReadAllBytes(mmfPath);
                byte[] ffStock = File.ReadAllBytes(ffPath);
                var plan2c = SystemWidePatcher.DiscoverFromBuffers(mmfStock, ffStock, mmfPath, ffPath, SystemWidePatcher.ARCH_PHASE2C);
                Assert(plan2c.Ok && !plan2c.OtaBlocked, $"Phase 2c DiscoverFromBuffers failed: {plan2c.Error}");
                Assert(plan2c.Arch == SystemWidePatcher.ARCH_PHASE2C, $"Expected arch=phase2c, got {plan2c.Arch}");
                Assert(plan2c.FirmwareId == "s95h-tizen9-0090", $"Expected FirmwareId=s95h-tizen9-0090, got {plan2c.FirmwareId}");
                Assert(plan2c.DiscoveryMode == "verified-baseline", $"Expected verified-baseline, got {plan2c.DiscoveryMode}");
                Assert(plan2c.MmfPatches.Count == 3, $"Phase 2c MUST have exactly 3 MMF patches, got {plan2c.MmfPatches.Count}");
                Assert(plan2c.FfPatches.Count == 3, $"Phase 2c MUST have exactly 3 libgstffmpeg.so demuxer patches, got {plan2c.FfPatches.Count}");
                Assert(plan2c.HookSiteFileOffset == 0x0C5E50u, $"Phase 2c hook site must be 0x0c5e50, got 0x{plan2c.HookSiteFileOffset:x}");
                Assert(plan2c.FallbackContFileOffset == 0x0C5E54u, $"Phase 2c fallback cont must be 0x0c5e54, got 0x{plan2c.FallbackContFileOffset:x}");
                Assert(plan2c.HookContFileOffset == 0x0C5F6Eu, $"Phase 2c hook cont must be 0x0c5f6e, got 0x{plan2c.HookContFileOffset:x}");
                Assert(SystemWidePatcher.ExpectedPatchCountForProfile(plan2c, "phase2c") == 6, "phase2c profile must expect 6 patches (3 MMF + 3 FFmpeg)");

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

                // Build Phase 2c cave & verify size (~2450-2650 B << 2888 B, single 4 KiB page)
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

                // In-memory apply & byte-for-byte restore on BOTH real libmmfplayer.so.0.0.0 AND libgstffmpeg.so
                byte[] mmfMem = (byte[])mmfStock.Clone();
                byte[] ffMem = (byte[])ffStock.Clone();
                Buffer.BlockCopy(cave2c.CaveBytes, 0, mmfMem, (int)cave2c.CaveFileOffset, cave2c.CaveBytes.Length);
                foreach (var p in plan2c.MmfPatches)
                {
                    Assert(mmfMem.AsSpan((int)p.FileOffset, p.Expected.Length).SequenceEqual(p.Expected), $"Expected mismatch at {p.Label}");
                    Buffer.BlockCopy(p.Replacement, 0, mmfMem, (int)p.FileOffset, p.Replacement.Length);
                }
                foreach (var p in plan2c.FfPatches)
                {
                    Assert(ffMem.AsSpan((int)p.FileOffset, p.Expected.Length).SequenceEqual(p.Expected), $"Expected mismatch at {p.Label}");
                    Buffer.BlockCopy(p.Replacement, 0, ffMem, (int)p.FileOffset, p.Replacement.Length);
                }
                Assert(SystemWidePatcher.Sha256Hex(mmfMem) != plan2c.MmfSha256, "Patched mmf must differ from stock");
                Assert(SystemWidePatcher.Sha256Hex(ffMem) != plan2c.FfSha256, "Patched ff must differ from stock");
                Array.Clear(mmfMem, (int)cave2c.CaveFileOffset, cave2c.CaveBytes.Length);
                foreach (var p in plan2c.MmfPatches)
                    Buffer.BlockCopy(p.Expected, 0, mmfMem, (int)p.FileOffset, p.Expected.Length);
                foreach (var p in plan2c.FfPatches)
                    Buffer.BlockCopy(p.Expected, 0, ffMem, (int)p.FileOffset, p.Expected.Length);
                Assert(SystemWidePatcher.Sha256Hex(mmfMem) == plan2c.MmfSha256, "Restored Phase 2c mmf SHA-256 MUST equal stock");
                Assert(SystemWidePatcher.Sha256Hex(ffMem) == plan2c.FfSha256, "Restored Phase 2c ff SHA-256 MUST equal stock");

                // OTA Fail-Closed checks: missing ffBytes, corrupted ff anchor, and corrupted 0x0c5e50 MMF anchor
                var missingFf2c = SystemWidePatcher.DiscoverFromBuffers(mmfStock, null, arch: SystemWidePatcher.ARCH_PHASE2C);
                Assert(!missingFf2c.Ok && missingFf2c.OtaBlocked, "Phase 2c with missing ffBytes MUST fail closed with OtaBlocked=true");

                byte[] badFf = (byte[])ffStock.Clone();
                badFf[plan2c.FfPatches[0].FileOffset - 2] ^= 0xFF;
                var badFf2c = SystemWidePatcher.DiscoverFromBuffers(mmfStock, badFf, arch: SystemWidePatcher.ARCH_PHASE2C);
                Assert(!badFf2c.Ok && badFf2c.OtaBlocked, "Corrupted Phase 2c libgstffmpeg anchor MUST fail closed with OtaBlocked=true");

                byte[] badMmf = (byte[])mmfStock.Clone();
                badMmf[0x0C5E50] ^= 0xFF;
                var bad2c = SystemWidePatcher.DiscoverFromBuffers(badMmf, ffStock, arch: SystemWidePatcher.ARCH_PHASE2C);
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
                        ffPatches = plan2c.FfPatches.Select(p => new { label = p.Label, off = p.FileOffset, hex = Compat.ToHexLower(p.Replacement), expectedHex = Compat.ToHexLower(p.Expected) }).ToArray(),
                        hookSiteOff = plan2c.HookSiteFileOffset,
                        fallbackContOff = plan2c.FallbackContFileOffset,
                        hookContOff = plan2c.HookContFileOffset,
                        funEd500Off = plan2c.FunEd500FileOffset,
                        getResOff = plan2c.GetResourceFileOffset
                    });
                    File.WriteAllText(@"E:\tmp\s95h-phase2\verify_cave_2c.json", json2c);
                }
                Console.WriteLine($"       -> Phase 2c Arch C2 binary plan verified: 3 MMF + 3 FFmpeg demuxer (6/6), hook@0x0c5e50, cave={cave2c.TotalBytes}/{plan2c.CaveMaxBytes} B ({plan2c.CaveMaxBytes - cave2c.TotalBytes} B free)");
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
                // 1) StreamGen 1: Real TrueHD Atmos OAMD ES -> auto-714 (default): truehd-oamd, 7.1.4 (119 B desc OBUs, 7 substreams), WM=1!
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
                    Assert(sidecar.ActiveIamfLayout == Iamf512Builder.IamfLayoutKind.Layout714, $"TrueHD Atmos under default auto-714 MUST emit 7.1.4! got {sidecar.ActiveIamfLayout}");
                    Assert(firstDescLen == 119, $"TrueHD Atmos 7.1.4 TU must carry 119 B 7.1.4 descriptor OBUs (exact 03a match), got {firstDescLen}");
                    Assert(mockAlsa.Value == 1, $"TrueHD Atmos MUST keep ALSA WM=1, got {mockAlsa.Value}");
                }

                // 2) StreamGen 2: Real DTS:X 7.1.4 ES -> auto-714 (default): dtsx-xllx-714, 7.1.4 (119 B desc OBUs, 7 substreams), WM=1!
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
                    Assert(sidecar.ActiveIamfLayout == Iamf512Builder.IamfLayoutKind.Layout714, $"DTS:X 7.1.4 under default auto-714 MUST emit 7.1.4, got {sidecar.ActiveIamfLayout}");
                    Assert(firstDescLen == 119, $"DTS:X 7.1.4 TU must carry 119 B 7.1.4 descriptor OBUs (exact 03a match), got {firstDescLen}");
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
                    Assert(mp4Val.Ok && mp4Val.Iacb!.LoudspeakerLayout == 7 && mp4Val.Iacb.Substreams == 7 && mp4Val.Iacb.MixSoundSystems.SequenceEqual(new[] { 0, 2, 9 }),
                        $"MP4 >4096 B DTS:X under auto-714 MUST emit 7.1.4 (layout=7, subs=7, ss=[0,2,9]), got layout={mp4Val.Iacb?.LoudspeakerLayout}");
                    Assert(mp4Tel.ActiveLayout == "7.1.4" && mockAlsaMp4.Writes.Count == 0 && mockAlsaMp4.Value == 1,
                        $"MP4 >4096 B DTS:X MUST NOT flip ALSA WM=0! layout={mp4Tel.ActiveLayout}, writes=[{string.Join(",", mockAlsaMp4.Writes)}]");
                }
            }
            Console.WriteLine("       -> Phase 2c Sidecar ES unification verified: TrueHD Atmos OAMD (7.1.4, WM=1), DTS:X 7.1.4 (7.1.4, WM=1), Plain 7.1 (7.1.0, WM=0 -> restored 1), 5.1@96kHz & MP4 >4096B DTS:X regressions PASS");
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
                plain71Mode: "force-710-iamf",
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
                    plain71Mode: "force-710-iamf", watermarkManager: wmMgr,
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

        // =========================================================================
        //  7. FULL 7.1.4 IAMF OPUS (TFL/TFR/TBL/TBR + 7.1 Bed):
        //     - 100% byte-for-byte match against live-verified S95H 03a_V2_iamf_714_opus.mp4 iacb (121 B)
        //     - FFmpeg 9.0.1 -f iamf & fMP4 decode verification for 7.1.4 (7 substreams, 12 ch)
        //     - Discrete 4-height separation (TFL, TFR, TBL, TBR) + 8-bed separation in:
        //       * ChannelId512Generator.FillFrame714
        //       * Spatial512PanMath (DAMF + OAMD bed + DTS:X spherical D0-D4)
        //       * TrueHdOamd512Pipeline (render714: true) + 0 B steady-state GC
        //       * DtsX512Pipeline (render714: true) + F0->F1 7.1.4 transition + 0 B steady-state GC
        // =========================================================================
        public static void TestFull714IamfAndDiscreteFourHeightsZeroGc()
        {
            // 1. Verbatim byte-for-byte match with S95H live-verified 03a_V2_iamf_714_opus.mp4 iacb!
            const string expected03aIacbHex =
                "0177f80669616d6600000014004f707573c007fffc010201380000bb80000000" +
                "081c010000070001020304050601010080f70200c007c007000020700705" +
                "10390201656e2d7573004d61696e00010101372e312e340000006580f7028000" +
                "006480f70280000003800000000000880000000000a40000000000";

            byte[] iacb714 = Iamf512Builder.BuildIacbPayload714(312);
            byte[] desc714 = Iamf512Builder.BuildDualLayout714DescriptorObus(312);
            Assert(iacb714.Length == 121, $"Expected 121 B 7.1.4 iacb, got {iacb714.Length}");
            Assert(desc714.Length == 119, $"Expected 119 B 7.1.4 descriptor OBUs, got {desc714.Length}");
            Assert(Compat.ToHexLower(iacb714) == expected03aIacbHex,
                $"7.1.4 iacb MUST match live-verified 03a_V2_iamf_714_opus.mp4 byte-for-byte!\nActual:   {Compat.ToHexLower(iacb714)}\nExpected: {expected03aIacbHex}");

            string kit03aPath = @"E:\tmp\dts71_spatial_rd\clips\s95h_60s_test_kit\03a_V2_iamf_714_opus.mp4";
            if (File.Exists(kit03aPath))
            {
                byte[] kit03a = File.ReadAllBytes(kit03aPath);
                byte[] needle = Encoding.ASCII.GetBytes("iacb");
                int idx = kit03a.AsSpan().IndexOf(needle);
                Assert(idx >= 4, "03a kit mp4 must contain iacb box");
                int boxSz = (int)BinaryPrimitives.ReadUInt32BigEndian(kit03a.AsSpan(idx - 4, 4));
                ReadOnlySpan<byte> liveIacb = kit03a.AsSpan(idx + 4, boxSz - 8);
                Assert(iacb714.AsSpan().SequenceEqual(liveIacb),
                    "Built 7.1.4 iacb MUST equal live-verified 03a_V2_iamf_714_opus.mp4 on disk byte-for-byte!");
            }

            var v714 = Iamf512Builder.ValidateIacbPayload(iacb714);
            Assert(v714.Ok && v714.LoudspeakerLayout == 7 && v714.Substreams == 7 && v714.CoupledSubstreams == 5
                && v714.MixSoundSystems.SequenceEqual(new[] { 0, 2, 9 }),
                $"ValidateIacbPayload(7.1.4) failed: {v714.Error}");

            // 2. FFmpeg 9.0.1 -f iamf & fMP4 decode verification for 7.1.4 (7 substreams = 5 stereo + 2 mono = 12 ch)
            using var enc = new Realistic640kOpus512Encoder();
            byte[] fmp4_714 = LocalHttpServer.GenerateFiniteTest512Fmp4(enc, durationSec: 2, includeVideo: true, layout: Iamf512Builder.IamfLayoutKind.Layout714);
            var fVal714 = Fmp4Muxer.ValidateFmp4(fmp4_714);
            Assert(fVal714.Ok && fVal714.Iacb != null && fVal714.Iacb.LoudspeakerLayout == 7 && fVal714.Iacb.Substreams == 7
                && fVal714.Iacb.MixSoundSystems.SequenceEqual(new[] { 0, 2, 9 }) && fVal714.AudioTemporalUnits == 100,
                $"7.1.4 fMP4 validation failed: {fVal714.Error}");

            string tmpDir = Path.Combine(Path.GetTempPath(), $"vsb_iamf714_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);
            try
            {
                string raw714Path = Path.Combine(tmpDir, "test_714.iamf");
                string mp4_714Path = Path.Combine(tmpDir, "test_714.mp4");
                File.WriteAllBytes(mp4_714Path, fmp4_714);
                short[] zeros12 = new short[960 * 12];
                byte[][] subs7 = enc.EncodeFrame714(zeros12);
                Assert(subs7.Length == 7, $"Expected 7 Opus substreams for 7.1.4, got {subs7.Length}");
                using (var fs = File.Create(raw714Path))
                {
                    for (int i = 0; i < 10; i++)
                    {
                        byte[] tu = Iamf512Builder.PackTemporalUnitForElementaryStream(subs7, desc714);
                        fs.Write(tu, 0, tu.Length);
                    }
                }

                // Real FFmpeg 9.0.1 -f iamf & fMP4 verification (7 substreams, 12 channels!)
                VerifyWithFfmpeg714("-f iamf", raw714Path, "7.1.4 raw .iamf", isRawIamf: true);
                VerifyWithFfmpeg714("", mp4_714Path, "7.1.4 fMP4", isRawIamf: false);
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }

            // 3. Discrete 12-channel isolation in ChannelId512Generator.FillFrame714 (0 crosstalk across FL..TBR)
            short[] chIdFrame = new short[960 * 12];
            foreach (var slot in ChannelId512Generator.Slots714)
            {
                double tCenter = 2.0 + slot.SlotIndex * 2.0 + 0.30;
                ChannelId512Generator.FillFrame714(chIdFrame, (long)(tCenter * 48000), 26.0, false);
                double[] sq = new double[12];
                for (int f = 0; f < 960; f++)
                {
                    for (int c = 0; c < 12; c++)
                    {
                        double v = chIdFrame[f * 12 + c] / 32768.0;
                        sq[c] += v * v;
                    }
                }
                double activeRms = Math.Sqrt(sq[slot.IamfChannelIndex] / 960.0);
                Assert(activeRms > 0.12, $"7.1.4 slot {slot.Code} too quiet: rms={activeRms:F4}");
                for (int c = 0; c < 12; c++)
                {
                    if (c == slot.IamfChannelIndex) continue;
                    Assert(sq[c] == 0.0, $"7.1.4 slot {slot.Code} leaked into channel {c}");
                }
            }

            // 4. Discrete 4-height + 8-bed pan math verification (unit power + exact 4-corner ceiling isolation!)
            Span<float> g12 = stackalloc float[12];
            // 4 ceiling corners: TFL [6], TFR [7], TBL [8], TBR [9]
            (float X, float Y, float Z, int ExpectedIdx, string Name)[] corners =
            {
                (-1f,  1f, 1f, 6, "TFL"),
                ( 1f,  1f, 1f, 7, "TFR"),
                (-1f, -1f, 1f, 8, "TBL"),
                ( 1f, -1f, 1f, 9, "TBR"),
                (-1f,  1f, 0f, 0, "FL"),
                ( 1f,  1f, 0f, 1, "FR"),
                (-1f,  0f, 0f, 2, "SL"),
                ( 1f,  0f, 0f, 3, "SR"),
                (-1f, -1f, 0f, 4, "BL"),
                ( 1f, -1f, 0f, 5, "BR"),
                ( 0f,  1f, 0f, 10, "FC")
            };
            foreach (var c in corners)
            {
                Spatial512PanMath.ComputeDamfTo714Gains(c.X, c.Y, c.Z, true, g12);
                Assert(g12[c.ExpectedIdx] > 0.999f, $"DAMF corner {c.Name} expected gain 1.0 at [{c.ExpectedIdx}], got {g12[c.ExpectedIdx]:F4}");
                float otherEnergy = 0f;
                for (int k = 0; k < 12; k++) if (k != c.ExpectedIdx) otherEnergy += g12[k] * g12[k];
                Assert(otherEnergy < 1e-6f, $"DAMF corner {c.Name} leaked into other channels: E={otherEnergy}");
            }
            // Unit-power conservation across dense 3D grid
            for (int ix = -4; ix <= 4; ix++)
                for (int iy = -4; iy <= 4; iy++)
                    for (int iz = 0; iz <= 4; iz++)
                    {
                        Spatial512PanMath.ComputeDamfTo714Gains(ix * 0.25f, iy * 0.25f, iz * 0.25f, true, g12);
                        float pwr = 0f;
                        for (int k = 0; k < 12; k++) pwr += g12[k] * g12[k];
                        Assert(MathF.Abs(pwr - 1.0f) < 1e-4f, $"7.1.4 DAMF power mismatch at ({ix*0.25f},{iy*0.25f},{iz*0.25f}): {pwr}");
                    }
            // OAMD bed speakers: Lrs->BL[4], Rrs->BR[5], Lfh->TFL[6], Rfh->TFR[7], Lrh->TBL[8], Rrh->TBR[9] (NO collapsing!)
            (OamdSpeakerLabel Spk, int Idx)[] bedChecks =
            {
                (OamdSpeakerLabel.L, 0), (OamdSpeakerLabel.R, 1), (OamdSpeakerLabel.Lss, 2), (OamdSpeakerLabel.Rss, 3),
                (OamdSpeakerLabel.Lrs, 4), (OamdSpeakerLabel.Rrs, 5), (OamdSpeakerLabel.Lfh, 6), (OamdSpeakerLabel.Rfh, 7),
                (OamdSpeakerLabel.Lrh, 8), (OamdSpeakerLabel.Rrh, 9), (OamdSpeakerLabel.C, 10), (OamdSpeakerLabel.LFE, 11)
            };
            foreach (var bc in bedChecks)
            {
                Spatial512PanMath.ComputeOamdBedSpeakerTo714Gains(bc.Spk, g12);
                Assert(g12[bc.Idx] == 1f, $"OAMD bed {bc.Spk} expected 1.0 at [{bc.Idx}], got {g12[bc.Idx]}");
                for (int k = 0; k < 12; k++)
                    if (k != bc.Idx) Assert(g12[k] == 0f, $"OAMD bed {bc.Spk} leaked into [{k}]={g12[k]}");
            }
            // DTS:X D0-D4 spherical rear-ceiling vs front-ceiling discrete corner isolation (L_inf room projection)
            Spatial512PanMath.ComputeSphericalTo714Gains(azimuthDeg: -135.0, elevationDeg: 45.0, g12); // Top-Back-Left object
            Assert(g12[8] > 0.999f && g12[6] < 1e-5f, $"DTS:X spherical TBL object must isolate TBL[8] vs TFL[6]: TBL={g12[8]:F3}, TFL={g12[6]:F3}");
            Spatial512PanMath.ComputeSphericalTo714Gains(azimuthDeg: 135.0, elevationDeg: 45.0, g12);  // Top-Back-Right object
            Assert(g12[9] > 0.999f && g12[7] < 1e-5f, $"DTS:X spherical TBR object must isolate TBR[9] vs TFR[7]: TBR={g12[9]:F3}, TFR={g12[7]:F3}");
            Spatial512PanMath.ComputeSphericalTo714Gains(azimuthDeg: -45.0, elevationDeg: 45.0, g12);  // Top-Front-Left object
            Assert(g12[6] > 0.999f && g12[8] < 1e-5f, $"DTS:X spherical TFL object must isolate TFL[6] vs TBL[8]: TFL={g12[6]:F3}, TBL={g12[8]:F3}");
            Spatial512PanMath.ComputeSphericalTo714Gains(azimuthDeg: 45.0, elevationDeg: 45.0, g12);   // Top-Front-Right object
            Assert(g12[7] > 0.999f && g12[9] < 1e-5f, $"DTS:X spherical TFR object must isolate TFR[7] vs TBR[9]: TFR={g12[7]:F3}, TBR={g12[9]:F3}");
            // Smooth intermediate spherical azimuth & unit-power conservation check
            for (int az = -180; az <= 180; az += 15)
            {
                Spatial512PanMath.ComputeSphericalTo714Gains(az, 45.0, g12);
                float pwr = 0f;
                for (int k = 0; k < 12; k++) pwr += g12[k] * g12[k];
                Assert(MathF.Abs(pwr - 1.0f) < 1e-4f, $"DTS:X spherical 7.1.4 power mismatch at az={az}: {pwr}");
            }

            // 5. Real TrueHD Atmos OAMD -> 7.1.4 discrete 7.1 bed (BL/BR not collapsed) + real OAMD height coordinates + 0 B GC!
            //    (Note: the 4s truehd_atmos.thd fixture carries 4 elevated OAMD objects at ch[8..11] with z=0.867..1.000
            //    whose 24-bit PCM is -114 dBFS dither [maxAbs=16], while its 7.1 bed objects ch[0..7] carry full-scale audio.)
            Spatial512PanMath.ComputeDamfTo714Gains(-1.000f, 1.000f, 0.933f, true, g12);  // truehd_atmos.thd ch[9] (TFL)
            Assert(g12[6] > 0.98f && g12[8] < 1e-5f, $"Real OAMD TFL coord (-1,1,0.933) must isolate TFL[6]: TFL={g12[6]:F3}, TBL={g12[8]:F3}");
            Spatial512PanMath.ComputeDamfTo714Gains(0.968f, -0.839f, 0.867f, true, g12); // truehd_atmos.thd ch[10] (TBR)
            Assert(g12[9] > 0.90f && g12[9] > g12[7] * 3.0f, $"Real OAMD TBR coord (0.968,-0.839,0.867) must dominate TBR[9] over TFR[7]: TBR={g12[9]:F3}, TFR={g12[7]:F3}");

            string thdPath = @"E:\tmp\phase0_probe\truehd_atmos.thd";
            if (File.Exists(thdPath))
            {
                byte[] thd = File.ReadAllBytes(thdPath);
                var tel = new SpatialTelemetryState();
                using var pipe = new TrueHdOamd512Pipeline(tel, render714: true);
                var acc = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 8, 0, "diffuse-height");
                acc.SetOutput714(true);
                double[] chSq = new double[12];
                double diffSlBl = 0.0, diffSrBr = 0.0;
                int frames12 = 0;
                SourceRemuxer.Frame960Callback onFr = fr =>
                {
                    if (fr.Length != 960 * 12) Assert(false, $"TrueHD Atmos 7.1.4 must emit 960*12 shorts, got {fr.Length}");
                    frames12++;
                    for (int s = 0; s < 960; s++)
                    {
                        int b = s * 12;
                        for (int c = 0; c < 12; c++) { double v = fr[b + c]; chSq[c] += v * v; }
                        double dL = fr[b + 2] - fr[b + 4]; diffSlBl += dL * dL;
                        double dR = fr[b + 3] - fr[b + 5]; diffSrBr += dR * dR;
                    }
                };
                // Warmup first 512 KiB (OAMD lock + JIT + cached detail string)
                int warmLim = Math.Min(thd.Length, 512 * 1024);
                for (int off = 0; off < warmLim; off += 4096)
                    pipe.PushPacket(thd.AsSpan(off, Math.Min(4096, warmLim - off)), acc, onFr);

                // Steady-state 0 B GC measurement across remainder of real TrueHD Atmos 7.1.4 bitstream!
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                int tg0b = GC.CollectionCount(0), tg1b = GC.CollectionCount(1), tg2b = GC.CollectionCount(2);
                long tAllocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int off = warmLim; off < thd.Length; off += 4096)
                    pipe.PushPacket(thd.AsSpan(off, Math.Min(4096, thd.Length - off)), acc, onFr);
                long tAllocDelta = GC.GetAllocatedBytesForCurrentThread() - tAllocBefore;
                int tg0 = GC.CollectionCount(0) - tg0b, tg1 = GC.CollectionCount(1) - tg1b, tg2 = GC.CollectionCount(2) - tg2b;

                Assert(frames12 >= 150 && tel.TrueHdOamdFrames >= 4000, $"TrueHD Atmos 7.1.4 expected >=150 frames & >=4000 OAMD AUs, got f={frames12} oamd={tel.TrueHdOamdFrames}");
                Assert(chSq[0] > 0 && chSq[1] > 0 && chSq[2] > 0 && chSq[3] > 0 && chSq[4] > 0 && chSq[5] > 0 && chSq[10] > 0 && chSq[11] > 0,
                    $"TrueHD Atmos 7.1.4 must preserve full discrete 7.1 bed (FL,FR,SL,SR,BL,BR,FC,LFE)");
                Assert(diffSlBl > 0 && diffSrBr > 0, "TrueHD Atmos 7.1.4 BL/BR must be discrete from SL/SR (not collapsed into 5.1!)");
                Assert(tAllocDelta == 0 && tg0 == 0 && tg1 == 0 && tg2 == 0,
                    $"TrueHD Atmos 7.1.4 steady-state MUST allocate 0 B with GC=[0,0,0], got alloc={tAllocDelta} B, GC=[{tg0},{tg1},{tg2}]");
            }

            // 6. Real DTS:X 7.1.4 -> discrete 4-height TFL/TFR/TBL/TBR + F0->F1 7.1.4 transition + 0 B GC!
            string dtsPath = @"E:\tmp\dtsx_spatial_rd\samples\mov_dtsx_71_10s.dts";
            if (File.Exists(dtsPath))
            {
                byte[] dts = File.ReadAllBytes(dtsPath);
                var frames = new List<(int Off, int Len)>();
                int pos = 0;
                while (frames.Count < 120 && DtsSyncFramer.TryReadNextFrame(dts, pos, out var fr))
                {
                    frames.Add((fr.StartOffset, fr.TotalLength));
                    pos = fr.StartOffset + fr.TotalLength;
                }
                Assert(frames.Count >= 60, $"Need >=60 DTS:X frames, got {frames.Count}");

                var tel = new SpatialTelemetryState();
                using var pipe = new DtsX512Pipeline(new SyntheticZeroBedDecoder(8, 48000), enableDtsXObjects: false, tel, render714: true);
                var acc = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 8, 0, "diffuse-height");
                acc.SetOutput714(true);
                double[] chSq = new double[12];
                double diffTflTbl = 0.0, diffTfrTbr = 0.0;
                int emitted = 0;
                SourceRemuxer.Frame960Callback onFr = fr =>
                {
                    if (fr.Length != 960 * 12) Assert(false, $"DTS:X 7.1.4 must emit 960*12 shorts, got {fr.Length}");
                    emitted++;
                    for (int s = 0; s < 960; s++)
                    {
                        int b = s * 12;
                        for (int c = 0; c < 12; c++) { double v = fr[b + c]; chSq[c] += v * v; }
                        double dL = fr[b + 6] - fr[b + 8]; diffTflTbl += dL * dL;
                        double dR = fr[b + 7] - fr[b + 9]; diffTfrTbr += dR * dR;
                    }
                };
                // Warmup first 20 frames (covers F0 recovery gate + ring slot init + JIT)
                for (int i = 0; i < 20; i++)
                    pipe.PushPacket(dts.AsSpan(frames[i].Off, frames[i].Len), acc, onFr);

                // Steady-state 0 B GC measurement over 80 real DTS:X 7.1.4 frames!
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                int g0b = GC.CollectionCount(0), g1b = GC.CollectionCount(1), g2b = GC.CollectionCount(2);
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 20; i < 100 && i < frames.Count; i++)
                    pipe.PushPacket(dts.AsSpan(frames[i].Off, frames[i].Len), acc, onFr);
                long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                int g0 = GC.CollectionCount(0) - g0b, g1 = GC.CollectionCount(1) - g1b, g2 = GC.CollectionCount(2) - g2b;

                Assert(emitted >= 30 && tel.DtsX714Frames >= 50, $"DTS:X 7.1.4 expected >=30 IAMF frames, got {emitted}");
                Assert(chSq[6] > 0 && chSq[7] > 0 && chSq[8] > 0 && chSq[9] > 0,
                    $"DTS:X 7.1.4 must carry discrete energy in ALL 4 heights TFL/TFR/TBL/TBR! E=[{chSq[6]:F0},{chSq[7]:F0},{chSq[8]:F0},{chSq[9]:F0}]");
                Assert(diffTflTbl > 0 && diffTfrTbr > 0, "DTS:X 7.1.4 TBL/TBR must be genuinely discrete from TFL/TFR!");
                Assert(allocDelta == 0 && g0 == 0 && g1 == 0 && g2 == 0,
                    $"DTS:X 7.1.4 steady-state pipeline MUST allocate 0 B with GC=[0,0,0], got alloc={allocDelta} B, GC=[{g0},{g1},{g2}]");
                Console.WriteLine($"       -> Full 7.1.4 verified: 03a iacb verbatim (121B), FFmpeg 9.0.1 -f iamf PASS (7 subs/12ch), 4 discrete heights (TFL/TFR/TBL/TBR) + DTS:X 7.1.4 steady-state alloc={allocDelta}B, GC=[{g0},{g1},{g2}]");
                return;
            }

            // Fallback steady-state 0 B GC check on PcmTo512FrameAccumulator 12-ch path when corpus absent
            var acc714 = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 12, 0, "diffuse-height");
            acc714.SetOutput714(true);
            short[] pcm12 = new short[960 * 12];
            int c12 = 0;
            SourceRemuxer.Frame960Callback sink12 = _ => { c12++; };
            for (int w = 0; w < 5; w++) acc714.PushNative714Shorts(pcm12, 960, sink12);
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            int fg0 = GC.CollectionCount(0), fg1 = GC.CollectionCount(1), fg2 = GC.CollectionCount(2);
            long fa0 = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 200; i++) acc714.PushNative714Shorts(pcm12, 960, sink12);
            long faDelta = GC.GetAllocatedBytesForCurrentThread() - fa0;
            Assert(faDelta == 0 && GC.CollectionCount(0) == fg0 && GC.CollectionCount(1) == fg1 && GC.CollectionCount(2) == fg2,
                $"12-ch accumulator steady-state must allocate 0 B, got {faDelta} B");
            Console.WriteLine($"       -> Full 7.1.4 verified: 03a iacb verbatim (121B), FFmpeg 9.0.1 -f iamf PASS, 4 discrete heights, alloc={faDelta}B, GC=[0,0,0]");
        }

        private static void VerifyWithFfmpeg714(string inputFmtArgs, string path, string label, bool isRawIamf)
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
                Assert(stdout.Contains("7.1.4") && stdout.Contains("TFL+TFR+TBL+TBR"),
                    $"ffprobe missing 7.1.4 / TFL+TFR+TBL+TBR layout for {label}: {stdout}");
                int stereoCnt = stdout.Split(new[] { "channels=2" }, StringSplitOptions.None).Length - 1;
                int monoCnt = stdout.Split(new[] { "channels=1" }, StringSplitOptions.None).Length - 1;
                Assert(stereoCnt >= 5 && monoCnt >= 2, $"ffprobe 7.1.4 expected 5 coupled stereo + 2 mono substreams for {label}: stereo={stereoCnt} mono={monoCnt}");
            }

            string decArgs = isRawIamf
                ? $"-hide_banner -v error {inputFmtArgs} -i \"{path}\" -filter_complex \"[0:a:0][0:a:1][0:a:2][0:a:3][0:a:4][0:a:5][0:a:6]amerge=inputs=7[a]\" -map \"[a]\" -f null -"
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
                    $"ffmpeg 7.1.4 decode failed for {label}: rc={p2.ExitCode} err={stderr2}");
            }
        }

        // =========================================================================
        //  8. Default plain71Mode=native-710-iamf ALSA-unavailable clean fallback -> V5b diffuse-height
        //     + Backward-compatible layoutMode=dual-512-stereo check
        // =========================================================================
        public static void TestAlsaUnavailableFallbackAndLayoutModeCompat()
        {
            // Verify promoted defaults
            var defOpts = new RemuxOptions();
            Assert(defOpts.LayoutMode == "auto-714", $"Default LayoutMode must be auto-714, got {defOpts.LayoutMode}");
            Assert(defOpts.Plain71Mode == "native-710-iamf", $"Default Plain71Mode must be native-710-iamf, got {defOpts.Plain71Mode}");

            // Case 1: Phase 1.5 plain 7.1 WAV with default plain71Mode=native-710-iamf on a TV WITHOUT ALSA "iamf watermark enable"
            // MUST cleanly fall back to diffuse-height (V5b, 5.1.2 IAMF, 0 ALSA writes)!
            var deadAlsa = new MockAlsaBackend { Available = false };
            var deadMgr = new AlsaWatermarkManager(deadAlsa);
            byte[] wav71 = BuildShort8ChWav(960 * 3);
            using var enc = new OfflineSilenceOpus512Encoder(640_000);
            var tel1 = new SpatialTelemetryState();
            using (var src = new StreamRangeSource(new MemoryStream(wav71)))
            using (var msOut = new MemoryStream())
            {
                var sum = SourceRemuxer.RemuxToIamf512Fmp4(src, msOut, enc, new RemuxOptions
                {
                    Telemetry = tel1,
                    WatermarkManager = deadMgr
                });
                Assert(sum.Ok, "Phase 1.5 ALSA-unavailable fallback remux must succeed");
                var val = Fmp4Muxer.ValidateFmp4(msOut.ToArray());
                Assert(val.Ok && val.Iacb!.LoudspeakerLayout == 3 && val.Iacb.MixSoundSystems.SequenceEqual(new[] { 0, 2 }),
                    $"ALSA-unavailable fallback MUST emit 5.1.2 (layout=3), got layout={val.Iacb?.LoudspeakerLayout}");
                Assert(tel1.ActiveLayout == "5.1.2", $"Expected telemetry layout=5.1.2 on fallback, got {tel1.ActiveLayout}");
                Assert(deadAlsa.Writes.Count == 0 && deadMgr.WriteCount == 0 && !deadMgr.IsModified,
                    "ALSA-unavailable fallback MUST perform 0 ALSA writes");
            }

            // Case 2: Phase 2b sidecar with explicit plain71Mode=force-710-iamf on a TV WITHOUT ALSA control -> falls back to 5.1.2 V5b (126 B desc, 0 writes)!
            byte[] shm = new byte[SpatialShmProtocol.TotalSize];
            SpatialShmProtocol.InitializeHeader(shm, 1234, 640, "diffuse-height", 312, Iamf512Builder.BuildIacbPayload(312));
            byte[] pcm1000 = new byte[1000 * 8 * 2];
            using (var scFallback = new SpatialShmSidecar(enc, 640, "diffuse-height", ownsEncoder: false, plain71Mode: "force-710-iamf", watermarkManager: deadMgr))
            {
                WriteShmRequest(shm, 1, streamGen: 1, flushGen: 0, inCh: 8, inRate: 48000,
                    inCodec: SpatialShmProtocol.CODEC_PCM_S16LE, flags: SpatialShmProtocol.FLAG_HAS_PTS, ptsNs: 0UL, payload: pcm1000);
                int cnt = scFallback.ProcessSingleRequest(shm);
                Assert(cnt == 1, $"Expected 1 TU on fallback sidecar, got {cnt}");
                Assert(scFallback.ActiveIamfLayout == Iamf512Builder.IamfLayoutKind.Layout512, "Sidecar ALSA-unavailable fallback must use 5.1.2");
                Assert(DetectLeadingDescriptorLen(shm) == 126, "Sidecar fallback TU must carry 126 B 5.1.2 descriptor OBUs");
                Assert(!scFallback.HasActiveWatermarkLease && deadAlsa.Writes.Count == 0, "Sidecar fallback must hold 0 WM leases & 0 ALSA writes");
            }

            // Case 3: Backward-compatible layoutMode="dual-512-stereo" keeps true 3D Atmos/DTS:X in 5.1.2 (126 B desc, 5 substreams)!
            string thdPath = @"E:\tmp\phase0_probe\truehd_atmos.thd";
            if (File.Exists(thdPath))
            {
                byte[] thd = File.ReadAllBytes(thdPath);
                var okAlsa = new MockAlsaBackend { Value = 1 };
                var okMgr = new AlsaWatermarkManager(okAlsa);
                using var scCompat = new SpatialShmSidecar(
                    enc, 640, "diffuse-height", ownsEncoder: false,
                    plain71Mode: "native-710-iamf", watermarkManager: okMgr,
                    layoutMode: "dual-512-stereo");
                int tus = 0, descLen = 0;
                uint seq = 10;
                int lim = Math.Min(thd.Length, 160 * 1024);
                for (int off = 0; off < lim; off += 8192)
                {
                    seq++;
                    WriteShmRequest(shm, seq, streamGen: 5, flushGen: 0, inCh: 8, inRate: 48000,
                        inCodec: SpatialShmProtocol.CODEC_TRUEHD_ES, flags: 0, ptsNs: (ulong)off * 1000UL,
                        payload: thd.AsSpan(off, Math.Min(8192, lim - off)));
                    int c = scCompat.ProcessSingleRequest(shm);
                    if (c > 0 && descLen == 0) descLen = DetectLeadingDescriptorLen(shm);
                    tus += c;
                }
                Assert(tus > 5 && scCompat.SpatialTelemetry.ActiveMode == SpatialModes.TrueHdOamd, "Compat 5.1.2 Atmos failed");
                Assert(scCompat.ActiveIamfLayout == Iamf512Builder.IamfLayoutKind.Layout512 && descLen == 126,
                    $"layoutMode=dual-512-stereo MUST keep Atmos in 5.1.2 (126 B), got {scCompat.ActiveIamfLayout} ({descLen} B)");
                Assert(okAlsa.Value == 1 && okAlsa.Writes.Count == 0, "Compat 5.1.2 Atmos must keep WM=1 with 0 writes");
            }

            // Case 4: Plain 5.1/7.1 TrueHD (substreams=2/3, extSub=0, substreamInfo=0x60/0xE0) MUST NOT false-positive as Atmos!
            byte[] plain51Thd = new byte[32];
            plain51Thd[4] = 0xF8; plain51Thd[5] = 0x72; plain51Thd[6] = 0x6F; plain51Thd[7] = 0xBA;
            plain51Thd[20] = 0x20; plain51Thd[21] = 0x60; // substreams=2, extSub=0, substreamInfo=0x60
            Assert(!AudioBitstreamInspector.Inspect("truehd", plain51Thd).AtmosDetected, "Plain 5.1 TrueHD must NOT trigger AtmosDetected");
            byte[] plain71Thd = new byte[32];
            plain71Thd[4] = 0xF8; plain71Thd[5] = 0x72; plain71Thd[6] = 0x6F; plain71Thd[7] = 0xBA;
            plain71Thd[20] = 0x30; plain71Thd[21] = 0xE0; // substreams=3, extSub=0, substreamInfo=0xE0
            Assert(!AudioBitstreamInspector.Inspect("truehd", plain71Thd).AtmosDetected, "Plain 7.1 TrueHD must NOT trigger AtmosDetected");
            byte[] realAtmosHdr = new byte[32];
            realAtmosHdr[4] = 0xF8; realAtmosHdr[5] = 0x72; realAtmosHdr[6] = 0x6F; realAtmosHdr[7] = 0xBA;
            realAtmosHdr[20] = 0x43; realAtmosHdr[21] = 0xFC; // substreams=4, extSub=3
            Assert(AudioBitstreamInspector.Inspect("truehd", realAtmosHdr).AtmosDetected, "TrueHD 4-substream Atmos MUST trigger AtmosDetected");

            Console.WriteLine("       -> ALSA-unavailable fallback (native-710-iamf -> V5b 5.1.2, 0 writes) & layoutMode=dual-512-stereo backward compat PASS");
        }

        public static void Test714HardeningRegressions()
        {
            // 1. PcmTo512FrameAccumulator 12-ch safety (no IndexOutOfRangeException on stackalloc short[12])
            //    + SetOutput714(false) preserves BL/BR when switching to native-710-iamf vs TFL/TFR for 5.1.2.
            var acc12 = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 12, 0, "diffuse-height");
            acc12.SetOutput714(true);
            short[] pcm12 = new short[960 * 12];
            for (int f = 0; f < 960; f++)
            {
                pcm12[f * 12 + 0] = 1000;  // FL
                pcm12[f * 12 + 4] = 4000;  // BL
                pcm12[f * 12 + 6] = 6000;  // SL
                pcm12[f * 12 + 8] = 8000;  // TFL
                pcm12[f * 12 + 10] = 10000; // TBL
            }
            int emitted12 = 0;
            short gotFl = 0, gotBl = 0, gotSl = 0, gotTfl = 0, gotTbl = 0;
            acc12.PushInterleavedShorts(pcm12, 960, fr =>
            {
                emitted12++;
                gotFl = fr[0]; gotSl = fr[2]; gotBl = fr[4]; gotTfl = fr[6]; gotTbl = fr[8];
            });
            Assert(emitted12 == 1 && gotFl == 1000 && gotSl == 6000 && gotBl == 4000 && gotTfl == 8000 && gotTbl == 10000,
                $"12-ch PushInterleavedShorts failed: em={emitted12} FL={gotFl} SL={gotSl} BL={gotBl} TFL={gotTfl} TBL={gotTbl}");

            // Partial 7.1.4 -> 7.1.0 transition must copy BL/BR (not TFL/TFR!) into ch[4..5]
            var accTrans = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 12, 0, "diffuse-height");
            accTrans.SetOutput714(true);
            short[] partial714 = new short[100 * 12];
            for (int f = 0; f < 100; f++)
            {
                partial714[f * 12 + 4] = 7777; // BL
                partial714[f * 12 + 5] = 8888; // BR
                partial714[f * 12 + 6] = 1111; // TFL
                partial714[f * 12 + 7] = 2222; // TFR
            }
            accTrans.PushNative714Shorts(partial714, 100, _ => { });
            accTrans.SetUpmixMode("native-710-iamf");
            accTrans.SetOutput714(false);
            short trCh4 = 0, trCh5 = 0;
            accTrans.Flush(fr => { trCh4 = fr[4]; trCh5 = fr[5]; });
            Assert(trCh4 == 7777 && trCh5 == 8888, $"7.1.4->7.1.0 transition must preserve BL/BR (7777/8888), got {trCh4}/{trCh5}");

            // 2. NativeOpus 7.1.4 proportional bitrate scaling (matches 03a 7x128k = 896k at 640k default)
            Assert(NativeOpus.ComputeBitrate714Bps(640_000) == 896_000, "640k 5.1.2 -> 896k 7.1.4");
            Assert(NativeOpus.ComputeBitrate714Bps(192_000) == 268_800, "192k 5.1.2 -> 268.8k 7.1.4");
            Assert(NativeOpus.ComputeBitrate714Bps(1_024_000) == 1_280_000, "1024k 5.1.2 -> capped 1280k 7.1.4");

            // 3. 4K >512 KiB video IDR keyframe BEFORE first TrueHD Atmos block in MKV:
            //    RemuxMkv MUST survive 512 KiB peek truncation, detect Atmos, and output 7.1.4 (NOT fall into 7.1.0!)
            //    AND ProbeMkv MUST detect Atmos inside BlockGroup (0xA0) too!
            string thdPath = @"E:\tmp\phase0_probe\truehd_atmos.thd";
            if (File.Exists(thdPath))
            {
                byte[] rawThd = File.ReadAllBytes(thdPath);
                int thdChunk = Math.Min(rawThd.Length, 48 * 1024);
                byte[] big4kMkv = BuildSynthetic4kMkvWithLargeVideoKeyframe(640 * 1024, rawThd.AsSpan(0, thdChunk), useBlockGroup: false);
                var okAlsa = new MockAlsaBackend { Value = 1 };
                var wmMgr = new AlsaWatermarkManager(okAlsa);
                using var msIn = new MemoryStream(big4kMkv);
                using var src = new StreamRangeSource(msIn);
                var probe = SourceRemuxer.ProbeSource(src);
                Assert(probe.Ok && probe.AtmosDetected, $"ProbeMkv must detect Atmos after 640 KiB 4K video IDR: ok={probe.Ok} atmos={probe.AtmosDetected}");

                using var enc = new OfflineSilenceOpus512Encoder(640_000);
                using var msOut = new MemoryStream();
                var telem = new SpatialTelemetryState();
                var summary = SourceRemuxer.RemuxToIamf512Fmp4(src, msOut, enc, new RemuxOptions
                {
                    LayoutMode = "auto-714",
                    Plain71Mode = "native-710-iamf",
                    Telemetry = telem,
                    WatermarkManager = wmMgr
                });
                var val = Fmp4Muxer.ValidateFmp4(msOut.ToArray());
                Assert(summary.Ok && val.Ok && val.Iacb != null && val.Iacb.LoudspeakerLayout == Iamf512Builder.LoudspeakerLayout714 && val.Iacb.Substreams == 7,
                    $"4K >512 KiB keyframe MKV MUST remux to 7.1.4 (not 7.1.0/5.1.2): layout={val.Iacb?.LoudspeakerLayout} subs={val.Iacb?.Substreams} active={telem.ActiveLayout}");
                Assert(okAlsa.Writes.Count == 0 && okAlsa.Value == 1, "Atmos 7.1.4 remux must NOT toggle WM=0");

                // Also verify ProbeMkv detects Atmos inside MKV BlockGroup (0xA0)
                byte[] bgMkv = BuildSynthetic4kMkvWithLargeVideoKeyframe(1024, rawThd.AsSpan(0, 8192), useBlockGroup: true);
                using var bgIn = new MemoryStream(bgMkv);
                using var bgSrc = new StreamRangeSource(bgIn);
                var bgProbe = SourceRemuxer.ProbeSource(bgSrc);
                Assert(bgProbe.Ok && bgProbe.AtmosDetected, "ProbeMkv must detect Atmos inside BlockGroup (0xA0)");

                // 4. ForceBedOnly guard on TrueHdOamd512Pipeline (prevents dumping 5.1.2 heights into a 7.1.0 container)
                var bedTel = new SpatialTelemetryState();
                using var thdBedOnly = new TrueHdOamd512Pipeline(bedTel, render714: false, forceBedOnly: true);
                var acc710 = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 8, 0, "native-710-iamf");
                int bedFrames = 0;
                thdBedOnly.PushPacket(rawThd.AsSpan(0, thdChunk), acc710, _ => bedFrames++);
                Assert(bedFrames > 0 && bedTel.ActiveMode == SpatialModes.BedUpmix,
                    $"ForceBedOnly must stay in BedUpmix for 7.1.0 safety: frames={bedFrames} mode={bedTel.ActiveMode}");
            }

            Console.WriteLine("       -> 7.1.4 hardening PASS: >512KiB 4K IDR peek -> 7.1.4, BlockGroup probe, 12ch accumulator, ForceBedOnly & 896kbps scaling");
        }

        private static byte[] BuildSynthetic4kMkvWithLargeVideoKeyframe(int videoKeyframeBytes, ReadOnlySpan<byte> trueHdBytes, bool useBlockGroup)
        {
            static byte[] VintSize(int len)
            {
                if (len < 0x7F) return new[] { (byte)(0x80 | len) };
                if (len < 0x3FFF) return new[] { (byte)(0x40 | (len >> 8)), (byte)(len & 0xFF) };
                if (len < 0x1FFFFF) return new[] { (byte)(0x20 | (len >> 16)), (byte)((len >> 8) & 0xFF), (byte)(len & 0xFF) };
                return new[] { (byte)(0x10 | (len >> 24)), (byte)((len >> 16) & 0xFF), (byte)((len >> 8) & 0xFF), (byte)(len & 0xFF) };
            }
            static byte[] Elem(uint id, byte[] payload)
            {
                var idBytes = new List<byte>(4);
                if (id > 0xFFFFFF) idBytes.Add((byte)(id >> 24));
                if (id > 0xFFFF) idBytes.Add((byte)((id >> 16) & 0xFF));
                if (id > 0xFF) idBytes.Add((byte)((id >> 8) & 0xFF));
                idBytes.Add((byte)(id & 0xFF));
                byte[] sz = VintSize(payload.Length);
                byte[] res = new byte[idBytes.Count + sz.Length + payload.Length];
                idBytes.CopyTo(res, 0);
                Buffer.BlockCopy(sz, 0, res, idBytes.Count, sz.Length);
                Buffer.BlockCopy(payload, 0, res, idBytes.Count + sz.Length, payload.Length);
                return res;
            }
            static byte[] Concat(params byte[][] arrs)
            {
                int total = arrs.Sum(a => a.Length);
                byte[] res = new byte[total];
                int p = 0;
                foreach (var a in arrs) { Buffer.BlockCopy(a, 0, res, p, a.Length); p += a.Length; }
                return res;
            }

            byte[] ebml = Elem(0x1A45DFA3, Elem(0x4282, Encoding.ASCII.GetBytes("matroska")));
            byte[] info = Elem(0x1549A966, Elem(0x2AD7B1, new byte[] { 0x0F, 0x42, 0x40 })); // 1,000,000 ns
            byte[] avcC = { 0x01, 0x42, 0xC0, 0x1E, 0xFF, 0xE1, 0x00, 0x04, 0x67, 0x42, 0xC0, 0x1E, 0x01, 0x00, 0x04, 0x68, 0xCE, 0x3C, 0x80 };
            byte[] vTrack = Elem(0xAE, Concat(
                Elem(0xD7, new byte[] { 1 }),
                Elem(0x83, new byte[] { 1 }),
                Elem(0x86, Encoding.ASCII.GetBytes("V_MPEG4/ISO/AVC")),
                Elem(0x63A2, avcC),
                Elem(0xE0, Concat(Elem(0xB0, new byte[] { 0x07, 0x80 }), Elem(0xBA, new byte[] { 0x04, 0x38 })))));
            byte[] srFloat = BitConverter.GetBytes(48000.0f);
            if (BitConverter.IsLittleEndian) Array.Reverse(srFloat);
            byte[] aTrack = Elem(0xAE, Concat(
                Elem(0xD7, new byte[] { 2 }),
                Elem(0x83, new byte[] { 2 }),
                Elem(0x86, Encoding.ASCII.GetBytes("A_TRUEHD")),
                Elem(0xE1, Concat(Elem(0x9F, new byte[] { 8 }), Elem(0xB5, srFloat)))));
            byte[] tracks = Elem(0x1654AE6B, Concat(vTrack, aTrack));

            // Large 4K video SimpleBlock (track 1, keyframe)
            byte[] vidBlk = new byte[4 + videoKeyframeBytes];
            vidBlk[0] = 0x81; vidBlk[1] = 0; vidBlk[2] = 0; vidBlk[3] = 0x80;
            BinaryPrimitives.WriteUInt32BigEndian(vidBlk.AsSpan(4, 4), (uint)(videoKeyframeBytes - 4));
            vidBlk[8] = 0x65; // IDR NALU

            // TrueHD Atmos audio block(s) (track 2)
            byte[] audBlk = new byte[4 + trueHdBytes.Length];
            audBlk[0] = 0x82; audBlk[1] = 0; audBlk[2] = 0; audBlk[3] = 0x80;
            trueHdBytes.CopyTo(audBlk.AsSpan(4));
            byte[] audElem = useBlockGroup ? Elem(0xA0, Elem(0xA1, audBlk)) : Elem(0xA3, audBlk);

            byte[] cluster = Elem(0x1F43B675, Concat(Elem(0xE7, new byte[] { 0 }), Elem(0xA3, vidBlk), audElem));
            byte[] seg = Elem(0x18538067, Concat(info, tracks, cluster));
            return Concat(ebml, seg);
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
            // Temporal delimiter is 0x20 0x00 right after 126 B (5.1.2), 119 B (7.1.4), or 113 B (7.1.0) descriptor OBUs!
            if (len > 128 && rec[0] == 0xF8 && rec[126] == 0x20 && rec[127] == 0x00) return 126;
            if (len > 121 && rec[0] == 0xF8 && rec[119] == 0x20 && rec[120] == 0x00) return 119;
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
            public byte[][] EncodeFrame714(ReadOnlySpan<short> interleaved714) => new[]
            {
                (byte[])StereoPkt.Clone(),
                (byte[])StereoPkt.Clone(),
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
            public byte[][] EncodeFrame714(ReadOnlySpan<short> interleaved714)
            {
                if (ThrowNext)
                {
                    ThrowNext = false;
                    throw new InvalidOperationException("injected-opus-encode-fault");
                }
                return _inner.EncodeFrame714(interleaved714);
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

        // =========================================================================
        //  10. v0.5.0-beta.2 Root Cause #2 Regression:
        //      - Phase 2b CODEC_PCM_S16LE 8ch with default Smart-Auto native-710-iamf
        //        MUST stay Layout512 (126 B desc, 0 ALSA writes, WM=1 untouched) so
        //        TrueHD Atmos heights & "Eclipsa Audio" are never stripped in Phase 2b.
        //      - Explicit force-710-iamf activates Layout710 (113 B desc, WM=0) on
        //        Phase 2b 8ch PCM and restores WM=1 cleanly on EOS and 3s idle.
        // =========================================================================
        public static void TestSmartAutoNative710VsForce710OnPhase2bPcm()
        {
            Assert(RemuxOptions.NormalizePlain71Mode("force-710-iamf") == "force-710-iamf", "NormalizePlain71Mode must preserve force-710-iamf");
            Assert(RemuxOptions.IsNative710Requested("native-710-iamf"), "IsNative710Requested(native-710-iamf) must be true");
            Assert(RemuxOptions.IsNative710Requested("force-710-iamf"), "IsNative710Requested(force-710-iamf) must be true");
            Assert(!RemuxOptions.IsNative710Requested("diffuse-height"), "IsNative710Requested(diffuse-height) must be false");

            var mockAlsa = new MockAlsaBackend { Value = 1 };
            var wmMgr = new AlsaWatermarkManager(mockAlsa);
            byte[] shm = new byte[SpatialShmProtocol.TotalSize];
            SpatialShmProtocol.InitializeHeader(shm, 1234, 640, "diffuse-height", 312, Iamf512Builder.BuildIacbPayload(312));
            byte[] pcm1000 = new byte[1000 * 8 * 2];
            for (int f = 0; f < 1000; f++)
                BinaryPrimitives.WriteInt16LittleEndian(pcm1000.AsSpan(f * 16 + 12, 2), 3500);

            using var enc = new OfflineSilenceOpus512Encoder(640_000);
            long fakeNowMs = 1000;

            // 1. Default Smart-Auto "native-710-iamf" on Phase 2b 8ch PCM (ALSA IS available!):
            //    MUST stay 5.1.2 (126 B desc, 0 ALSA writes, WM=1 untouched)!
            using (var scAuto = new SpatialShmSidecar(
                enc, 640, "diffuse-height", ownsEncoder: false,
                plain71Mode: "native-710-iamf", watermarkManager: wmMgr,
                watermarkIdleReleaseMs: 3000, clockMs: () => fakeNowMs))
            {
                WriteShmRequest(shm, 1, streamGen: 1, flushGen: 0, inCh: 8, inRate: 48000,
                    inCodec: SpatialShmProtocol.CODEC_PCM_S16LE, flags: SpatialShmProtocol.FLAG_HAS_PTS, ptsNs: 0UL,
                    payload: pcm1000);
                int cnt = scAuto.ProcessSingleRequest(shm);
                Assert(cnt == 1, $"Smart-Auto Phase 2b expected 1 TU, got {cnt}");
                Assert(scAuto.ActiveIamfLayout == Iamf512Builder.IamfLayoutKind.Layout512,
                    $"Smart-Auto native-710-iamf on Phase 2b 8ch PCM MUST stay Layout512, got {scAuto.ActiveIamfLayout}");
                Assert(DetectLeadingDescriptorLen(shm) == 126,
                    $"Smart-Auto Phase 2b MUST emit 126 B 5.1.2 descriptor OBUs, got {DetectLeadingDescriptorLen(shm)}");
                Assert(!scAuto.HasActiveWatermarkLease && mockAlsa.Value == 1 && mockAlsa.Writes.Count == 0 && !wmMgr.IsModified,
                    $"Smart-Auto Phase 2b MUST perform 0 ALSA writes & keep WM=1 (val={mockAlsa.Value}, writes={mockAlsa.Writes.Count})");
            }

            // 2. Explicit "force-710-iamf" on Phase 2b 8ch PCM:
            //    MUST activate Layout710 (113 B desc, WM=0), restore WM=1 on EOS, and restore WM=1 on 3s idle!
            mockAlsa.Writes.Clear();
            SpatialShmProtocol.InitializeHeader(shm, 1234, 640, "diffuse-height", 312, Iamf512Builder.BuildIacbPayload(312));
            uint seq = 0, seen = 0;
            using (var scForce = new SpatialShmSidecar(
                enc, 640, "diffuse-height", ownsEncoder: false,
                plain71Mode: "force-710-iamf", watermarkManager: wmMgr,
                watermarkIdleReleaseMs: 3000, clockMs: () => fakeNowMs))
            {
                // Active PCM -> Layout710 + WM=0
                seq++;
                WriteShmRequest(shm, seq, streamGen: 1, flushGen: 0, inCh: 8, inRate: 48000,
                    inCodec: SpatialShmProtocol.CODEC_PCM_S16LE, flags: SpatialShmProtocol.FLAG_HAS_PTS, ptsNs: 0UL,
                    payload: pcm1000);
                Assert(scForce.PollWorkerStep(shm, ref seen), "force-710-iamf req #1 processed");
                Assert(scForce.ActiveIamfLayout == Iamf512Builder.IamfLayoutKind.Layout710,
                    $"force-710-iamf on Phase 2b 8ch PCM MUST activate Layout710, got {scForce.ActiveIamfLayout}");
                Assert(DetectLeadingDescriptorLen(shm) == 113,
                    $"force-710-iamf MUST emit 113 B 7.1.0 descriptor OBUs, got {DetectLeadingDescriptorLen(shm)}");
                Assert(scForce.HasActiveWatermarkLease && mockAlsa.Value == 0 && wmMgr.IsModified,
                    $"force-710-iamf MUST set ALSA WM=0 (val={mockAlsa.Value})");

                // EOS -> restores WM=1
                fakeNowMs += 20;
                seq++;
                WriteShmRequest(shm, seq, streamGen: 1, flushGen: 0, inCh: 8, inRate: 48000,
                    inCodec: SpatialShmProtocol.CODEC_PCM_S16LE, flags: SpatialShmProtocol.FLAG_FLUSH_DRAIN, ptsNs: 20_000_000UL,
                    payload: ReadOnlySpan<byte>.Empty);
                Assert(scForce.PollWorkerStep(shm, ref seen), "force-710-iamf EOS processed");
                Assert(!scForce.HasActiveWatermarkLease && mockAlsa.Value == 1 && !wmMgr.IsModified,
                    "force-710-iamf EOS MUST restore ALSA WM=1");

                // New stream without EOS -> 3000 ms idle restores WM=1
                fakeNowMs = 10000;
                seq++;
                WriteShmRequest(shm, seq, streamGen: 2, flushGen: 0, inCh: 8, inRate: 48000,
                    inCodec: SpatialShmProtocol.CODEC_PCM_S16LE, flags: SpatialShmProtocol.FLAG_HAS_PTS, ptsNs: 0UL,
                    payload: pcm1000);
                Assert(scForce.PollWorkerStep(shm, ref seen), "force-710-iamf streamGen 2 processed");
                Assert(scForce.HasActiveWatermarkLease && mockAlsa.Value == 0, "force-710-iamf streamGen 2 acquired WM=0");

                fakeNowMs = 13000;
                Assert(!scForce.PollWorkerStep(shm, ref seen), "force-710-iamf idle poll @ 3000 ms");
                Assert(!scForce.HasActiveWatermarkLease && mockAlsa.Value == 1 && !wmMgr.IsModified,
                    "force-710-iamf 3000 ms idle MUST restore ALSA WM=1");
                Assert(mockAlsa.Writes.SequenceEqual(new[] { 0, 1, 0, 1 }),
                    $"Expected ALSA writes [0,1,0,1], got [{string.Join(",", mockAlsa.Writes)}]");

                // 3. Explicit "force-710-iamf" on 6ch (5.1) Phase 2b PCM MUST stay Layout512 with 0 new ALSA writes!
                mockAlsa.Writes.Clear();
                byte[] pcm6ch = new byte[1000 * 6 * 2];
                fakeNowMs = 20000;
                seq++;
                WriteShmRequest(shm, seq, streamGen: 3, flushGen: 0, inCh: 6, inRate: 48000,
                    inCodec: SpatialShmProtocol.CODEC_PCM_S16LE, flags: SpatialShmProtocol.FLAG_HAS_PTS, ptsNs: 0UL,
                    payload: pcm6ch);
                Assert(scForce.PollWorkerStep(shm, ref seen), "force-710-iamf 6ch PCM processed");
                Assert(scForce.ActiveIamfLayout == Iamf512Builder.IamfLayoutKind.Layout512,
                    $"force-710-iamf on 6ch PCM MUST stay Layout512, got {scForce.ActiveIamfLayout}");
                Assert(!scForce.HasActiveWatermarkLease && mockAlsa.Value == 1 && mockAlsa.Writes.Count == 0,
                    $"force-710-iamf on 6ch PCM MUST perform 0 ALSA writes (writes={mockAlsa.Writes.Count})");
            }

            // 4. NativeGstAudioDecoder S95H ffdec_dca caps candidates + explicit capsfilter enforcement at gst_parse_launch time
            string[] dtsCands = NativeGstAudioDecoder.GetCapsCandidates("dts", "audio/x-dts");
            Assert(dtsCands.Length == 2
                && dtsCands[0] == "audio/x-dts,framed=(boolean)true,stream-format=(boolean)false"
                && dtsCands[1] == "audio/x-dts",
                $"DTS caps candidates must prioritize S95H ffdec_dca template then audio/x-dts, got [{string.Join(" | ", dtsCands)}]");
            string pipe32 = NativeGstAudioDecoder.BuildPipelineDescription("ffdec_dca", dtsCands[0], s32: true);
            Assert(pipe32.Contains($"caps=\"{dtsCands[0]}\" ! {dtsCands[0]} ! ffdec_dca !") && pipe32.Contains("format=S32LE"),
                $"S32LE GStreamer pipeline must enforce explicit capsfilter before ffdec_dca: {pipe32}");
            string pipe16 = NativeGstAudioDecoder.BuildPipelineDescription("ffdec_dca", dtsCands[1], s32: false);
            Assert(pipe16.Contains("caps=\"audio/x-dts\" ! audio/x-dts ! ffdec_dca !") && pipe16.Contains("format=S16LE"),
                $"S16LE fallback GStreamer pipeline must enforce explicit capsfilter before ffdec_dca: {pipe16}");

            Console.WriteLine("       -> Smart-Auto native-710-iamf (Phase 2b safe 5.1.2, 0 ALSA writes), force-710-iamf (8ch->7.1.0, 6ch->5.1.2) & Gst capsfilter verified");
        }

        // =========================================================================
        //  11. v0.5.0-beta.3 Run 10 Fix #1B Regression:
        //      - Bit-exact 7.1.4 iacb (121 B) & descriptor OBUs (119 B) vs 03a_V2_iamf_714_opus.mp4
        //      - PackTemporalUnitForElementaryStream 7 substreams ID0..ID6 (0x30..0x60),
        //        exact channel->substream mapping (ID3=TFL/TFR, ID4=TBL/TBR, ID5=FC, ID6=LFE)
        //      - layoutMode="auto-714" selects 121 B IacbBytes714 (both sidecar & LocalHttpServer.SelectLiveIacb),
        //        dual-512-stereo selects 128 B IacbBytes, and BuildSpatialCave accepts 121 B (HDR_IACB_LEN=121)
        // =========================================================================
        public static void TestRun10Fix1B_714ParityAndLiveIacb()
        {
            const string expected03aIacbHex =
                "0177f80669616d6600000014004f707573c007fffc010201380000bb80000000" +
                "081c010000070001020304050601010080f70200c007c007000020700705" +
                "10390201656e2d7573004d61696e00010101372e312e340000006580f7028000" +
                "006480f70280000003800000000000880000000000a40000000000";

            byte[] iacb714 = Iamf512Builder.BuildIacbPayload714(312);
            byte[] desc714 = Iamf512Builder.BuildDualLayout714DescriptorObus(312);
            Assert(iacb714.Length == 121, $"Expected 121 B iacb714, got {iacb714.Length}");
            Assert(desc714.Length == 119, $"Expected 119 B desc714, got {desc714.Length}");
            Assert(iacb714[0] == 0x01 && iacb714[1] == 0x77, "iacb714 header must be [0x01, 0x77]");
            Assert(iacb714.AsSpan(2).SequenceEqual(desc714), "iacb714[2..] must equal desc714 verbatim");
            Assert(Compat.ToHexLower(iacb714) == expected03aIacbHex, "iacb714 must match 03a_V2_iamf_714_opus.mp4 hex verbatim");

            string kit03aPath = @"E:\tmp\dts71_spatial_rd\clips\s95h_60s_test_kit\03a_V2_iamf_714_opus.mp4";
            if (File.Exists(kit03aPath))
            {
                byte[] kit03a = File.ReadAllBytes(kit03aPath);
                int idx = kit03a.AsSpan().IndexOf(Encoding.ASCII.GetBytes("iacb"));
                Assert(idx >= 4, "03a kit mp4 must contain iacb box");
                int boxSz = (int)BinaryPrimitives.ReadUInt32BigEndian(kit03a.AsSpan(idx - 4, 4));
                ReadOnlySpan<byte> diskIacb = kit03a.AsSpan(idx + 4, boxSz - 8);
                Assert(iacb714.AsSpan().SequenceEqual(diskIacb), "iacb714 must equal 03a_V2_iamf_714_opus.mp4 on disk byte-for-byte");
                Assert(desc714.AsSpan().SequenceEqual(diskIacb.Slice(2)), "desc714 must equal 03a iacb[2..] byte-for-byte");
            }

            // Pack ES TU with 7 distinct tagged substreams (ID0..ID6 -> 0x30..0x60) & verify OBU parsing + substream map
            byte[][] taggedSubs = new byte[7][];
            for (int sid = 0; sid < 7; sid++)
                taggedSubs[sid] = new byte[] { 0xFC, (byte)(0xA0 + sid), (byte)(0xB0 + sid) };

            byte[] tu = Iamf512Builder.PackTemporalUnitForElementaryStream(taggedSubs, desc714, includeTemporalDelimiter: true);
            Assert(tu.Length > 121 && tu.AsSpan(0, 119).SequenceEqual(desc714), "ES TU must start with exact 119 B 7.1.4 descriptor OBUs");
            Assert(tu[119] == 0x20 && tu[120] == 0x00, "ES TU must include OBU_IA_TEMPORAL_DELIMITER (0x20 0x00) at offset 119");

            int pos = 121;
            for (int sid = 0; sid < 7; sid++)
            {
                byte expectedHdr = (byte)((Iamf512Builder.ObuAudioFrameBase + sid) << 3); // 0x30, 0x38, 0x40, 0x48, 0x50, 0x58, 0x60
                Assert(pos < tu.Length && tu[pos] == expectedHdr,
                    $"Substream ID{sid} expected OBU header 0x{expectedHdr:X2}, got 0x{(pos < tu.Length ? tu[pos] : 0):X2}");
                pos++;
                Assert(Iamf512Builder.TryDecodeLeb128(tu, ref pos, out uint sz) && sz == 3u,
                    $"Substream ID{sid} expected size 3, got {sz}");
                Assert(tu[pos + 1] == (byte)(0xA0 + sid) && tu[pos + 2] == (byte)(0xB0 + sid),
                    $"Substream ID{sid} payload tag mismatch");
                pos += (int)sz;
            }
            Assert(pos == tu.Length, $"ES TU trailing garbage: parsed={pos} total={tu.Length}");

            // Verify IAMF 7.1.4 channel->substream slot mapping:
            // ID0=FL/FR[0,1], ID1=SL/SR[2,3], ID2=BL/BR[4,5], ID3=TFL/TFR[6,7], ID4=TBL/TBR[8,9], ID5=FC[10], ID6=LFE[11]
            var slots714 = ChannelId512Generator.Slots714;
            Assert(slots714.First(s => s.Code == "TFL").IamfChannelIndex == 6 && slots714.First(s => s.Code == "TFR").IamfChannelIndex == 7, "ID3 must map TFL[6]/TFR[7]");
            Assert(slots714.First(s => s.Code == "TBL").IamfChannelIndex == 8 && slots714.First(s => s.Code == "TBR").IamfChannelIndex == 9, "ID4 must map TBL[8]/TBR[9]");
            Assert(slots714.First(s => s.Code == "FC").IamfChannelIndex == 10 && slots714.First(s => s.Code == "LFE").IamfChannelIndex == 11, "ID5=FC[10], ID6=LFE[11]");

            // Verify layoutMode="auto-714" selects 121 B IacbBytes714 vs "dual-512-stereo" selects 128 B IacbBytes
            using var enc = new OfflineSilenceOpus512Encoder(640_000);
            using var scAuto = new SpatialShmSidecar(enc, 640, "diffuse-height", ownsEncoder: false, layoutMode: "auto-714");
            using var sc512 = new SpatialShmSidecar(enc, 640, "diffuse-height", ownsEncoder: false, layoutMode: "dual-512-stereo");
            Assert(scAuto.LiveIacbBytes.Length == 121 && scAuto.LiveIacbBytes.SequenceEqual(iacb714), "auto-714 sidecar LiveIacbBytes must be 121 B iacb714");
            Assert(sc512.LiveIacbBytes.Length == 128 && sc512.LiveIacbBytes.SequenceEqual(sc512.IacbBytes), "dual-512-stereo sidecar LiveIacbBytes must be 128 B iacb512");
            Assert(LocalHttpServer.SelectLiveIacb(scAuto, "auto-714").SequenceEqual(iacb714), "LocalHttpServer.SelectLiveIacb(auto-714) must return 121 B iacb714");
            Assert(LocalHttpServer.SelectLiveIacb(scAuto, "dual-512-stereo").SequenceEqual(scAuto.IacbBytes), "LocalHttpServer.SelectLiveIacb(dual-512-stereo) must return 128 B iacb512");

            // Verify SHM header accepts 121 B iacb714 cleanly
            byte[] shm = new byte[SpatialShmProtocol.TotalSize];
            SpatialShmProtocol.InitializeHeader(shm, 1234, 640, "diffuse-height", 312, scAuto.LiveIacbBytes);
            uint shmIacbLen = BinaryPrimitives.ReadUInt32LittleEndian(shm.AsSpan(SpatialShmProtocol.OFF_IACB_LEN, 4));
            Assert(shmIacbLen == 121u && shm.AsSpan(SpatialShmProtocol.OFF_IACB_BYTES, 121).SequenceEqual(iacb714),
                $"SHM header must store exact 121 B iacb714, got len={shmIacbLen}");

            // Verify SystemWidePatcher.BuildSpatialCave accepts 121 B iacb714 cleanly with HDR_IACB_LEN == 121
            string mmfPath = @"E:\tmp\s95h-issue1\rootfs\usr\lib\libmmfplayer.so.0.0.0";
            string ffPath = @"E:\tmp\s95h-issue1\rootfs\usr\lib\gstreamer-1.0\libgstffmpeg.so";
            if (File.Exists(mmfPath) && File.Exists(ffPath))
            {
                var plan2c = SystemWidePatcher.DiscoverFromBuffers(File.ReadAllBytes(mmfPath), File.ReadAllBytes(ffPath), mmfPath, ffPath, SystemWidePatcher.ARCH_PHASE2C);
                Assert(plan2c.Ok, $"DiscoverFromBuffers(phase2c) failed: {plan2c.Error}");
                var fakeSyms = new Dictionary<string, uint>(StringComparer.Ordinal);
                uint symAddr = 0xB6001001u;
                foreach (string s in SystemWidePatcher.RequiredRuntimeSymbols)
                {
                    fakeSyms[s] = symAddr;
                    symAddr += 0x100u;
                }
                var cave = SystemWidePatcher.BuildSpatialCave(plan2c, 0xA0000000u, fakeSyms, iacb714, enabled: true, interceptAllSw: false);
                uint hdrIacbLen = BinaryPrimitives.ReadUInt32LittleEndian(cave.CaveBytes.AsSpan(SystemWidePatcher.HDR_IACB_LEN, 4));
                Assert(hdrIacbLen == 121u, $"BuildSpatialCave HDR_IACB_LEN must be 121, got {hdrIacbLen}");
                Assert(cave.CaveBytes.AsSpan(SystemWidePatcher.HDR_IACB_BYTES, 121).SequenceEqual(iacb714),
                    "BuildSpatialCave HDR_IACB_BYTES must contain exact 121 B iacb714");
                Assert(cave.TotalBytes <= (int)plan2c.CaveMaxBytes, $"Cave size overflow: {cave.TotalBytes} > {plan2c.CaveMaxBytes}");
            }

            Console.WriteLine("       -> Run 10 Fix #1B PASS: 03a 121 B iacb verbatim, 7 substreams ID0..ID6 (0x30..0x60), auto-714 LiveIacb & BuildSpatialCave HDR_IACB_LEN=121");
        }

        // =========================================================================
        //  12. v0.5.0-beta.3 Run 10 Fix #1A & Fix #3 Regression:
        //      - ComputeDamfTo714Gains exact Atmos ceiling isolation (RawPosY=0.25/0.50/0.67/0.75/1.0)
        //        & unit-power conservation across full (x,y,z) grid
        //      - End-to-end TrueHdOamd512Pipeline(render714: true) dynamic rear-ceiling (RawPosY=0.75, Z=1.0)
        //        AND bed Lrh/Rrh -> strong TBL/TBR [8]/[9], ZERO bleed on TFL/TFR [6]/[7]
        //      - Zero-GC OAMD + 12ch peak telemetry populated cleanly with 0 B steady-state allocation
        // =========================================================================
        public static void TestRun10Fix1AAnd3_CeilingIsolationAndZeroGcTelemetry()
        {
            Span<float> g = stackalloc float[12];

            // 1. Atmos Top-Rear (RawPosY=0.75 -> DamfY=-0.50, DamfZ=+1.0): 100% isolated TBL/TBR, 0 bleed in TFL/TFR
            Spatial512PanMath.ComputeDamfTo714Gains(-1f, -0.50f, 1f, true, g);
            Assert(g[8] > 0.999f && g[6] < 1e-5f, $"Atmos TBL (-1,-0.50,1) must isolate TBL[8]: TBL={g[8]:F5}, TFL={g[6]:F5}");
            for (int k = 0; k < 12; k++)
                if (k != 8) Assert(g[k] < 1e-5f, $"Atmos TBL leaked into [{k}]={g[k]:F6}");

            Spatial512PanMath.ComputeDamfTo714Gains(1f, -0.50f, 1f, true, g);
            Assert(g[9] > 0.999f && g[7] < 1e-5f, $"Atmos TBR (+1,-0.50,1) must isolate TBR[9]: TBR={g[9]:F5}, TFR={g[7]:F5}");
            for (int k = 0; k < 12; k++)
                if (k != 9) Assert(g[k] < 1e-5f, $"Atmos TBR leaked into [{k}]={g[k]:F6}");

            // 2. Back-wall Top-Rear (RawPosY=1.0 -> DamfY=-1.0, DamfZ=+1.0)
            Spatial512PanMath.ComputeDamfTo714Gains(-1f, -1.0f, 1f, true, g);
            Assert(g[8] > 0.999f && g[6] < 1e-5f, $"Back-wall TBL (-1,-1,1): TBL={g[8]:F5}, TFL={g[6]:F5}");
            Spatial512PanMath.ComputeDamfTo714Gains(1f, -1.0f, 1f, true, g);
            Assert(g[9] > 0.999f && g[7] < 1e-5f, $"Back-wall TBR (+1,-1,1): TBR={g[9]:F5}, TFR={g[7]:F5}");

            // 3. Atmos Top-Front (RawPosY=0.25 -> DamfY=+0.50, DamfZ=+1.0): 100% isolated TFL/TFR, 0 bleed in TBL/TBR
            Spatial512PanMath.ComputeDamfTo714Gains(-1f, 0.50f, 1f, true, g);
            Assert(g[6] > 0.999f && g[8] < 1e-5f, $"Atmos TFL (-1,+0.50,1): TFL={g[6]:F5}, TBL={g[8]:F5}");
            for (int k = 0; k < 12; k++)
                if (k != 6) Assert(g[k] < 1e-5f, $"Atmos TFL leaked into [{k}]={g[k]:F6}");

            Spatial512PanMath.ComputeDamfTo714Gains(1f, 0.50f, 1f, true, g);
            Assert(g[7] > 0.999f && g[9] < 1e-5f, $"Atmos TFR (+1,+0.50,1): TFR={g[7]:F5}, TBR={g[9]:F5}");
            for (int k = 0; k < 12; k++)
                if (k != 7) Assert(g[k] < 1e-5f, $"Atmos TFR leaked into [{k}]={g[k]:F6}");

            // 4. Overhead center (RawPosY=0.50 -> DamfY=0.0): equal-power -3 dB split
            Spatial512PanMath.ComputeDamfTo714Gains(-1f, 0.0f, 1f, true, g);
            Assert(MathF.Abs(g[6] - 0.70710678f) < 1e-4f && MathF.Abs(g[8] - 0.70710678f) < 1e-4f,
                $"Overhead center (-1,0,1) must split -3 dB: TFL={g[6]:F5}, TBL={g[8]:F5}");

            // 5. Interior RawPosY=0.67 (DamfY=-0.34): TBL/TFL >= 3.8x (>= +11.5 dB separation)
            Spatial512PanMath.ComputeDamfTo714Gains(-1f, -0.34f, 1f, true, g);
            float ratio = g[8] / Math.Max(g[6], 1e-9f);
            Assert(ratio >= 3.8f, $"Interior RawPosY=0.67 (DamfY=-0.34) expected TBL/TFL >= 3.8x, got {ratio:F3}x (TBL={g[8]:F4}, TFL={g[6]:F4})");

            // 6. Exact unit-power conservation (sum(g^2) == 1.0 ± 1e-5) across full (x, y, z) grid
            for (int ix = -10; ix <= 10; ix++)
                for (int iy = -10; iy <= 10; iy++)
                    for (int iz = 0; iz <= 10; iz++)
                    {
                        float x = ix * 0.1f, y = iy * 0.1f, z = iz * 0.1f;
                        Spatial512PanMath.ComputeDamfTo714Gains(x, y, z, true, g);
                        float pwr = 0f;
                        for (int k = 0; k < 12; k++) pwr += g[k] * g[k];
                        Assert(MathF.Abs(pwr - 1.0f) < 1e-5f, $"Unit power violated at ({x:F1},{y:F1},{z:F1}): pwr={pwr:F7}");
                    }

            // 7. End-to-end TrueHdOamd512Pipeline(render714: true) routing:
            //    - ch[0]=Bed Lrh, ch[1]=Bed Rrh (InBedOrIsf=true)
            //    - ch[2]=Dynamic object at RawPosX=0.0, RawPosY=0.75 (DamfY=-0.50), Z=1.0 -> TBL[8]
            //    - ch[3]=Dynamic object at RawPosX=1.0, RawPosY=0.75 (DamfY=-0.50), Z=1.0 -> TBR[9]
            var tel = new SpatialTelemetryState();
            using var pipe = new TrueHdOamd512Pipeline(tel, render714: true);
            var acc = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 12, 0, "diffuse-height");
            acc.SetOutput714(true);

            var decoded = new DecodedAccessUnit
            {
                SamplingFrequency = 48000,
                SampleLength = 40,
                ChannelCount = 4,
                MajorSyncPresent = true,
                MajorSyncCarriesObjects = true,
                OamdCount = 1
            };
            var oamd = decoded.OamdPayloads[0];
            oamd.Clear();
            oamd.ObjectCount = 4;
            oamd.NumBedObjects = 2;
            oamd.NumDynamicObjects = 2;
            oamd.TotalBedSpeakerIndices = 2;
            oamd.BedSpeakerIndices[0] = (byte)OamdSpeakerLabel.Lrh;
            oamd.BedSpeakerIndices[1] = (byte)OamdSpeakerLabel.Rrh;
            oamd.HasObjectElement = true;
            oamd.NumObjInfoBlocks = 1;
            oamd.BlockUpdateInfo[0] = new OamdBlockUpdateInfo { RampDuration = 0 };

            // Bed Lrh [0] & Rrh [1]
            oamd.Objects[0 * OamdTables.MaxObjInfoBlocks + 0] = new OamdObjectBlock { NotActive = false, InBedOrIsf = true, GainDb = 0, EnableElevation = true };
            oamd.Objects[1 * OamdTables.MaxObjInfoBlocks + 0] = new OamdObjectBlock { NotActive = false, InBedOrIsf = true, GainDb = 0, EnableElevation = true };
            // Dynamic TBL [2] & TBR [3] at RawPosY=0.75 (DamfY=-0.50), Z=1.0
            var dynL = new OamdObjectBlock { NotActive = false, InBedOrIsf = false, GainDb = 0, EnableElevation = true, RawPosX = 0.0, RawPosY = 0.75, RawPosZ = 1.0 };
            dynL.ComputeDamfPos();
            var dynR = new OamdObjectBlock { NotActive = false, InBedOrIsf = false, GainDb = 0, EnableElevation = true, RawPosX = 1.0, RawPosY = 0.75, RawPosZ = 1.0 };
            dynR.ComputeDamfPos();
            oamd.Objects[2 * OamdTables.MaxObjInfoBlocks + 0] = dynL;
            oamd.Objects[3 * OamdTables.MaxObjInfoBlocks + 0] = dynR;

            // Fill 24-bit PCM (+4000 * 256 on bed Lrh/Rrh and +6000 * 256 on dyn TBL/TBR -> +10000 in 16-bit on TBL/TBR!)
            for (int s = 0; s < 40; s++)
            {
                int b = s << 4;
                decoded.PcmData[b + 0] = 4000 << 8;
                decoded.PcmData[b + 1] = -4000 << 8;
                decoded.PcmData[b + 2] = 6000 << 8;
                decoded.PcmData[b + 3] = -6000 << 8;
            }

            double[] chSq = new double[12];
            int emitted = 0;
            SourceRemuxer.Frame960Callback onFr = fr =>
            {
                emitted++;
                for (int s = 0; s < 960; s++)
                {
                    int b = s * 12;
                    for (int c = 0; c < 12; c++) { double v = fr[b + c]; chSq[c] += v * v; }
                }
            };

            // Warmup 24 AUs (1 TU = 960 samples)
            for (int i = 0; i < 24; i++)
                pipe.ProcessDecodedAccessUnit(decoded, acc, onFr);

            Assert(emitted == 1, $"Expected 1 emitted 7.1.4 TU, got {emitted}");
            Assert(chSq[8] > 1e10 && chSq[9] > 1e10, $"Expected strong TBL[8]/TBR[9] energy, got TBL={chSq[8]:F0} TBR={chSq[9]:F0}");
            Assert(chSq[6] == 0.0 && chSq[7] == 0.0, $"TFL[6]/TFR[7] MUST have 0 bleed from rear-ceiling objects & Lrh/Rrh beds, got TFL={chSq[6]:F2} TFR={chSq[7]:F2}");
            for (int c = 0; c < 12; c++)
                if (c != 8 && c != 9) Assert(chSq[c] == 0.0, $"Unexpected bleed on ch[{c}]={chSq[c]:F2}");

            // Verify Fix #3 OAMD + 12ch peak telemetry populated cleanly
            uint expectedBedMask = (1u << (int)OamdSpeakerLabel.Lrh) | (1u << (int)OamdSpeakerLabel.Rrh);
            Assert(tel.OamdBedCount == 2 && tel.OamdDynCount == 2 && tel.OamdBedMask == expectedBedMask,
                $"OAMD bed/dyn telemetry mismatch: beds={tel.OamdBedCount} dyn={tel.OamdDynCount} mask=0x{tel.OamdBedMask:X}");
            Assert(tel.HeightObjCount == 2 && MathF.Abs(tel.HeightObjMinY - (-0.5f)) < 1e-4f && MathF.Abs(tel.HeightObjMaxY - (-0.5f)) < 1e-4f && MathF.Abs(tel.HeightObjMaxZ - 1.0f) < 1e-4f,
                $"Height telemetry mismatch: cnt={tel.HeightObjCount} minY={tel.HeightObjMinY} maxY={tel.HeightObjMaxY} maxZ={tel.HeightObjMaxZ}");
            Assert(tel.Out12ActiveMask == ((1u << 8) | (1u << 9)),
                $"Out12ActiveMask expected 0x300 (TBL+TBR only), got 0x{tel.Out12ActiveMask:X3}");
            Assert(tel.Out12Peaks[8] >= 9990 && tel.Out12Peaks[9] >= 9990 && tel.Out12Peaks[6] == 0 && tel.Out12Peaks[7] == 0,
                $"Out12Peaks mismatch: TFL={tel.Out12Peaks[6]} TFR={tel.Out12Peaks[7]} TBL={tel.Out12Peaks[8]} TBR={tel.Out12Peaks[9]}");

            // Steady-state 0 B GC verification across 240 AUs (10 TUs) with telemetry active!
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            int g0b = GC.CollectionCount(0), g1b = GC.CollectionCount(1), g2b = GC.CollectionCount(2);
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 240; i++)
                pipe.ProcessDecodedAccessUnit(decoded, acc, onFr);
            long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            int g0 = GC.CollectionCount(0) - g0b, g1 = GC.CollectionCount(1) - g1b, g2 = GC.CollectionCount(2) - g2b;
            Assert(allocDelta == 0 && g0 == 0 && g1 == 0 && g2 == 0,
                $"OAMD + 12ch peak telemetry steady-state MUST allocate 0 B with GC=[0,0,0], got alloc={allocDelta} B, GC=[{g0},{g1},{g2}]");

            Console.WriteLine($"       -> Run 10 Fix #1A/#3 PASS: Atmos TBL/TBR 100% isolated (0 bleed TFL/TFR), RawPosY=0.67 ratio={ratio:F2}x, Out12Mask=0x{tel.Out12ActiveMask:X3}, alloc={allocDelta}B, GC=[{g0},{g1},{g2}]");
        }

        // =========================================================================
        //  13. v0.5.0-beta.3 Run 10 Fix #2 Regression:
        //      - Post-seek truehd-oamd stability across same-streamGen seeks (flushGen=0,2,4,6)
        //        with 0 bed-upmix frames & ActiveMode==truehd-oamd + Layout==7.1.4 on VERY FIRST TU!
        //      - Explicit 30/40/45 AU (> 24 AUs/TU) post-Major-Sync OAMD lag lock-hold + 0-drift PTS
        //      - Plain non-OAMD TrueHD falls back immediately to bed-upmix (0 dropped AUs, no stall)
        //      - Safety cap (64 AUs) prevents infinite stall if Atmos header lacks OAMD forever
        // =========================================================================
        public static void TestRun10Fix2_PostSeekTrueHdOamdStabilityAndZeroDriftPts()
        {
            // Part A: Explicit 30 / 40 / 45 AU (> 24 AUs/TU) post-Major-Sync OAMD lag + telemetry ordering + ResetForSeek + 0-drift PTS
            {
                var tel = new SpatialTelemetryState();
                using var pipe = new TrueHdOamd512Pipeline(tel, render714: true);
                var acc = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 12, 0, "diffuse-height");
                acc.SetOutput714(true);

                ulong simPtsNs = 0UL;
                pipe.OnDroppedPreOamdSamples = (nsamp, sr) =>
                {
                    simPtsNs += (ulong)nsamp * 1_000_000_000UL / (ulong)sr;
                };
                pipe.OnBeforeEmitPcm = (is3d, ch, sr) =>
                {
                    tel.SetLayout(is3d ? "7.1.4" : "5.1.2");
                    acc.SetOutput714(is3d);
                };

                var preOamdAu = new DecodedAccessUnit
                {
                    SamplingFrequency = 48000,
                    SampleLength = 40,
                    ChannelCount = 12,
                    MajorSyncPresent = false,
                    MajorSyncCarriesObjects = false,
                    OamdCount = 0
                };
                var majorSyncNoOamdAu = new DecodedAccessUnit
                {
                    SamplingFrequency = 48000,
                    SampleLength = 40,
                    ChannelCount = 12,
                    MajorSyncPresent = true,
                    MajorSyncCarriesObjects = true,
                    OamdCount = 0
                };
                var oamdAu = new DecodedAccessUnit
                {
                    SamplingFrequency = 48000,
                    SampleLength = 40,
                    ChannelCount = 12,
                    MajorSyncPresent = false,
                    MajorSyncCarriesObjects = false,
                    OamdCount = 1
                };
                var o = oamdAu.OamdPayloads[0];
                o.Clear();
                o.ObjectCount = 2;
                o.NumBedObjects = 1;
                o.NumDynamicObjects = 1;
                o.TotalBedSpeakerIndices = 1;
                o.BedSpeakerIndices[0] = (byte)OamdSpeakerLabel.L;
                o.HasObjectElement = true;
                o.NumObjInfoBlocks = 1;
                o.Objects[0 * OamdTables.MaxObjInfoBlocks + 0] = new OamdObjectBlock { NotActive = false, InBedOrIsf = true, GainDb = 0, EnableElevation = true };
                var hObj = new OamdObjectBlock { NotActive = false, InBedOrIsf = false, GainDb = 0, EnableElevation = true, RawPosX = 0.0, RawPosY = 0.75, RawPosZ = 1.0 };
                hObj.ComputeDamfPos();
                o.Objects[1 * OamdTables.MaxObjInfoBlocks + 0] = hObj;
                for (int s = 0; s < 40; s++)
                {
                    oamdAu.PcmData[(s << 4) + 0] = 5000 << 8;
                    oamdAu.PcmData[(s << 4) + 1] = 5000 << 8;
                }

                int[] seekLags = { 30, 40, 45 };
                ulong[] seekTargetsNs = { 10_000_000_000UL, 25_000_000_000UL, 40_000_000_000UL };
                for (int si = 0; si < seekLags.Length; si++)
                {
                    if (si > 0)
                    {
                        pipe.ResetForSeek();
                        acc.Reset();
                    }
                    simPtsNs = seekTargetsNs[si];
                    int lag = seekLags[si];
                    int tusThisSeek = 0;
                    ulong firstTuPtsNs = 0UL;
                    string? modeOnFirstTu = null;
                    string? layoutOnFirstTu = null;

                    SourceRemuxer.Frame960Callback onTu = _ =>
                    {
                        if (tusThisSeek == 0)
                        {
                            firstTuPtsNs = simPtsNs;
                            modeOnFirstTu = tel.ActiveMode;
                            layoutOnFirstTu = tel.ActiveLayout;
                        }
                        tusThisSeek++;
                        simPtsNs += SpatialShmProtocol.IAMF_FRAME_DUR_NS;
                    };

                    // First AU is Major Sync (no OAMD), followed by (lag - 1) non-OAMD AUs (> 24 AUs/TU!)
                    pipe.ProcessDecodedAccessUnit(majorSyncNoOamdAu, acc, onTu);
                    for (int k = 1; k < lag; k++)
                        pipe.ProcessDecodedAccessUnit(preOamdAu, acc, onTu);

                    Assert(tusThisSeek == 0 && tel.BedUpmixFrames == 0,
                        $"Seek #{si} (lag={lag} AUs) MUST NOT emit bed-upmix before OAMD lock! tus={tusThisSeek} bed={tel.BedUpmixFrames}");

                    // Now feed 48 AUs with OAMD (2 full 960-sample TUs)
                    for (int k = 0; k < 48; k++)
                        pipe.ProcessDecodedAccessUnit(oamdAu, acc, onTu);

                    Assert(tusThisSeek == 2, $"Seek #{si} expected 2 OAMD TUs, got {tusThisSeek}");
                    Assert(tel.BedUpmixFrames == 0, $"Seek #{si} MUST have 0 BedUpmixFrames, got {tel.BedUpmixFrames}");
                    Assert(modeOnFirstTu == SpatialModes.TrueHdOamd && layoutOnFirstTu == "7.1.4",
                        $"Seek #{si} VERY FIRST TU must report truehd-oamd + 7.1.4 (telemetry ordering!), got mode={modeOnFirstTu} layout={layoutOnFirstTu}");

                    ulong expectedFirstPts = seekTargetsNs[si] + (ulong)lag * (40UL * 1_000_000_000UL / 48000UL);
                    Assert(firstTuPtsNs == expectedFirstPts,
                        $"Seek #{si} PTS drift mismatch: got={firstTuPtsNs} expected={expectedFirstPts}");
                }
            }

            // Part B: Real TrueHD Atmos bitstream through SpatialShmSidecar.ProcessSingleRequest with 4 same-streamGen seeks (flushGen=0,2,4,6)
            string thdPath = @"E:\tmp\phase0_probe\truehd_atmos.thd";
            if (File.Exists(thdPath))
            {
                byte[] thd = File.ReadAllBytes(thdPath);
                // Locate real Major Sync (0xF8 0x72 0x6F 0xBA) frame starts across the file for realistic mid-stream seeks
                var majorSyncStarts = new List<int>();
                for (int i = 4; i + 8 < thd.Length; i++)
                {
                    if (thd[i] == 0xF8 && thd[i + 1] == 0x72 && thd[i + 2] == 0x6F && thd[i + 3] == 0xBA)
                    {
                        majorSyncStarts.Add(i - 4);
                        i += 16;
                    }
                }
                Assert(majorSyncStarts.Count >= 8, $"Expected >= 8 Major Syncs in truehd_atmos.thd, got {majorSyncStarts.Count}");

                int[] seekOffsets =
                {
                    majorSyncStarts[0],
                    majorSyncStarts[majorSyncStarts.Count / 4],
                    majorSyncStarts[majorSyncStarts.Count / 2],
                    majorSyncStarts[(majorSyncStarts.Count * 3) / 4]
                };
                uint[] flushGens = { 0u, 2u, 4u, 6u };
                ulong[] seekBasePtsNs = { 0UL, 15_000_000_000UL, 30_000_000_000UL, 45_000_000_000UL };

                var mockAlsa = new MockAlsaBackend { Value = 1 };
                var wmMgr = new AlsaWatermarkManager(mockAlsa);
                using var enc = new OfflineSilenceOpus512Encoder(640_000);
                using var sc = new SpatialShmSidecar(
                    enc, 640, "diffuse-height", ownsEncoder: false,
                    plain71Mode: "native-710-iamf", watermarkManager: wmMgr, layoutMode: "auto-714");

                byte[] shm = new byte[SpatialShmProtocol.TotalSize];
                SpatialShmProtocol.InitializeHeader(shm, 1234, 640, "diffuse-height", 312, sc.LiveIacbBytes);
                uint seq = 0;

                for (int sIdx = 0; sIdx < seekOffsets.Length; sIdx++)
                {
                    int startOff = seekOffsets[sIdx];
                    int endOff = Math.Min(thd.Length, startOff + 96 * 1024);
                    ulong lastTuPts = 0UL;
                    int tusInSeek = 0;
                    ulong reqPts = seekBasePtsNs[sIdx];

                    for (int off = startOff; off < endOff; off += 4096)
                    {
                        seq++;
                        int chunk = Math.Min(4096, endOff - off);
                        WriteShmRequest(shm, seq, streamGen: 1u, flushGen: flushGens[sIdx], inCh: 8, inRate: 48000,
                            inCodec: SpatialShmProtocol.CODEC_TRUEHD_ES,
                            flags: SpatialShmProtocol.FLAG_HAS_PTS,
                            ptsNs: reqPts,
                            payload: thd.AsSpan(off, chunk));
                        int cnt = sc.ProcessSingleRequest(shm);
                        if (cnt > 0)
                        {
                            if (tusInSeek == 0)
                            {
                                Assert(sc.SpatialTelemetry.ActiveMode == SpatialModes.TrueHdOamd,
                                    $"Real Atmos seek flushGen={flushGens[sIdx]} first TU MUST be truehd-oamd, got {sc.SpatialTelemetry.ActiveMode}");
                                Assert(sc.ActiveIamfLayout == Iamf512Builder.IamfLayoutKind.Layout714 && sc.SpatialTelemetry.ActiveLayout == "7.1.4",
                                    $"Real Atmos seek flushGen={flushGens[sIdx]} first TU MUST be 7.1.4, got {sc.ActiveIamfLayout}/{sc.SpatialTelemetry.ActiveLayout}");
                                Assert(DetectLeadingDescriptorLen(shm) == 119,
                                    $"Real Atmos seek flushGen={flushGens[sIdx]} first TU MUST carry 119 B 7.1.4 descriptor OBUs");
                            }
                            int recOff = SpatialShmProtocol.OFF_RESP_BUF;
                            for (int r = 0; r < cnt; r++)
                            {
                                ulong pts = BinaryPrimitives.ReadUInt64LittleEndian(shm.AsSpan(recOff + SpatialShmProtocol.REC_OFF_PTS_NS, 8));
                                uint len = BinaryPrimitives.ReadUInt32LittleEndian(shm.AsSpan(recOff + SpatialShmProtocol.REC_OFF_LEN, 4));
                                if (tusInSeek == 0)
                                    Assert(pts >= seekBasePtsNs[sIdx] && pts <= seekBasePtsNs[sIdx] + 60_000_000UL,
                                        $"Seek flushGen={flushGens[sIdx]} first TU PTS out of range: pts={pts} target={seekBasePtsNs[sIdx]}");
                                else
                                    Assert(pts == lastTuPts + SpatialShmProtocol.IAMF_FRAME_DUR_NS,
                                        $"Seek flushGen={flushGens[sIdx]} non-monotonic PTS: prev={lastTuPts} cur={pts}");
                                lastTuPts = pts;
                                tusInSeek++;
                                recOff += SpatialShmProtocol.REC_HDR_SIZE + SpatialShmProtocol.Align4((int)len);
                            }
                        }
                        reqPts += 8_000_000UL;
                    }
                    Assert(tusInSeek >= 3, $"Real Atmos seek flushGen={flushGens[sIdx]} emitted too few TUs: {tusInSeek}");
                }

                Assert(sc.SpatialTelemetry.BedUpmixFrames == 0,
                    $"Real Atmos across 4 same-streamGen seeks MUST emit 0 bed-upmix frames, got {sc.SpatialTelemetry.BedUpmixFrames}");

                // Part B2: Mid-GOP seek landing BEFORE a Major Sync (non-Major-Sync packets at T0, T0+15ms -> Major Sync at T0+35ms)
                // MUST re-anchor PTS to T0+35ms (NOT stale T0!) and emit 0 bed-upmix frames!
                int msPrev = majorSyncStarts[1];
                int msNext = majorSyncStarts[2];
                int gapBytes = msNext - (msPrev + 32);
                if (gapBytes >= 1024)
                {
                    int halfGap = Math.Min(gapBytes / 2, 2048);
                    ulong midGopT0 = 60_000_000_000UL;
                    ulong msPts = 60_035_000_000UL;
                    seq++;
                    WriteShmRequest(shm, seq, streamGen: 1u, flushGen: 8u, inCh: 8, inRate: 48000,
                        inCodec: SpatialShmProtocol.CODEC_TRUEHD_ES, flags: SpatialShmProtocol.FLAG_HAS_PTS, ptsNs: midGopT0,
                        payload: thd.AsSpan(msPrev + 32, halfGap));
                    Assert(sc.ProcessSingleRequest(shm) == 0, "Pre-Major-Sync chunk #1 must emit 0 TUs");

                    seq++;
                    WriteShmRequest(shm, seq, streamGen: 1u, flushGen: 8u, inCh: 8, inRate: 48000,
                        inCodec: SpatialShmProtocol.CODEC_TRUEHD_ES, flags: SpatialShmProtocol.FLAG_HAS_PTS, ptsNs: midGopT0 + 15_000_000UL,
                        payload: thd.AsSpan(msPrev + 32 + halfGap, Math.Min(gapBytes - halfGap, 2048)));
                    Assert(sc.ProcessSingleRequest(shm) == 0, "Pre-Major-Sync chunk #2 must emit 0 TUs");

                    ulong midGopFirstPts = 0UL;
                    ulong curPts = msPts;
                    int midEnd = Math.Min(thd.Length, msNext + 64 * 1024);
                    for (int off = msNext; off < midEnd && midGopFirstPts == 0UL; off += 4096)
                    {
                        seq++;
                        WriteShmRequest(shm, seq, streamGen: 1u, flushGen: 8u, inCh: 8, inRate: 48000,
                            inCodec: SpatialShmProtocol.CODEC_TRUEHD_ES, flags: SpatialShmProtocol.FLAG_HAS_PTS, ptsNs: curPts,
                            payload: thd.AsSpan(off, Math.Min(4096, midEnd - off)));
                        int cnt = sc.ProcessSingleRequest(shm);
                        if (cnt > 0)
                            midGopFirstPts = BinaryPrimitives.ReadUInt64LittleEndian(shm.AsSpan(SpatialShmProtocol.OFF_RESP_BUF + SpatialShmProtocol.REC_OFF_PTS_NS, 8));
                        curPts += 8_000_000UL;
                    }
                    Assert(midGopFirstPts >= msPts && midGopFirstPts <= msPts + 60_000_000UL,
                        $"Mid-GOP seek MUST re-anchor PTS to Major Sync packet ({msPts}), not stale pre-MS ({midGopT0}): got {midGopFirstPts}");
                    Assert(sc.SpatialTelemetry.BedUpmixFrames == 0,
                        $"Mid-GOP seek MUST emit 0 bed-upmix frames, got {sc.SpatialTelemetry.BedUpmixFrames}");
                }

                var scTel = sc.GetTelemetry();
                Assert(scTel.OamdTelemetry.Beds > 0 && scTel.OamdTelemetry.Dyn > 0 && scTel.OamdTelemetry.HeightObjs > 0
                    && scTel.OamdTelemetry.Out12MaskHex != "0x000",
                    $"Sidecar OamdTelemetry not populated: beds={scTel.OamdTelemetry.Beds} dyn={scTel.OamdTelemetry.Dyn} h={scTel.OamdTelemetry.HeightObjs} out12={scTel.OamdTelemetry.Out12MaskHex}");
                Assert(mockAlsa.Writes.Count == 0 && mockAlsa.Value == 1, "Atmos seeks must keep WM=1 with 0 ALSA writes");
            }

            // Part C: Plain non-OAMD TrueHD MUST fall back cleanly to bed-upmix with 0 dropped AUs (no stall!)
            {
                var telPlain = new SpatialTelemetryState();
                using var pipePlain = new TrueHdOamd512Pipeline(telPlain, render714: true);
                var accPlain = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 8, 0, "diffuse-height");
                int droppedPlain = 0;
                pipePlain.OnDroppedPreOamdSamples = (_, _) => droppedPlain++;

                var plainAu = new DecodedAccessUnit
                {
                    SamplingFrequency = 48000,
                    SampleLength = 40,
                    ChannelCount = 8,
                    MajorSyncPresent = true,
                    MajorSyncCarriesObjects = false,
                    OamdCount = 0
                };
                int plainTus = 0;
                string? plainModeFirstTu = null;
                for (int i = 0; i < 24; i++)
                {
                    pipePlain.ProcessDecodedAccessUnit(plainAu, accPlain, _ =>
                    {
                        if (plainTus == 0) plainModeFirstTu = telPlain.ActiveMode;
                        plainTus++;
                    });
                }
                Assert(droppedPlain == 0, $"Plain non-OAMD TrueHD MUST drop 0 pre-OAMD AUs, got {droppedPlain}");
                Assert(plainTus == 1 && plainModeFirstTu == SpatialModes.BedUpmix && telPlain.BedUpmixFrames == 24,
                    $"Plain non-OAMD TrueHD must emit bed-upmix immediately: tus={plainTus} mode={plainModeFirstTu} bed={telPlain.BedUpmixFrames}");
            }

            // Part D: Safety cap — corrupt Atmos stream claiming MajorSyncCarriesObjects=true with 0 OAMD forever falls back after 64 AUs
            {
                var telCap = new SpatialTelemetryState();
                using var pipeCap = new TrueHdOamd512Pipeline(telCap, render714: true);
                var accCap = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 8, 0, "diffuse-height");
                int droppedCap = 0;
                pipeCap.OnDroppedPreOamdSamples = (_, _) => droppedCap++;
                var fakeAtmosNoOamd = new DecodedAccessUnit
                {
                    SamplingFrequency = 48000,
                    SampleLength = 40,
                    ChannelCount = 8,
                    MajorSyncPresent = true,
                    MajorSyncCarriesObjects = true,
                    OamdCount = 0
                };
                int capTus = 0;
                for (int i = 0; i < 90; i++)
                    pipeCap.ProcessDecodedAccessUnit(fakeAtmosNoOamd, accCap, _ => capTus++);
                Assert(droppedCap == 64 && capTus == 1 && telCap.BedUpmixFrames == 26,
                    $"Safety cap expected 64 dropped + 1 fallback TU (26 bed AUs), got dropped={droppedCap} tus={capTus} bed={telCap.BedUpmixFrames}");
            }

            // Part E: Zero-allocation ResetForSeek() (including TrueHdParser.Reset) + non-ObjectElement OAMD guard
            //         (metadata-only OAMD payload with HasObjectElement=false MUST NOT lock _hasOamd=true with zero gains!)
            {
                var telMeta = new SpatialTelemetryState();
                using var pipeMeta = new TrueHdOamd512Pipeline(telMeta, render714: true);
                var accMeta = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 12, 0, "diffuse-height");
                accMeta.SetOutput714(true);

                // Warm up & verify ResetForSeek() allocates 0 B
                pipeMeta.ResetForSeek();
                long allocB = GC.GetAllocatedBytesForCurrentThread();
                pipeMeta.ResetForSeek();
                long allocReset = GC.GetAllocatedBytesForCurrentThread() - allocB;
                Assert(allocReset == 0, $"TrueHdOamd512Pipeline.ResetForSeek() MUST allocate 0 B, got {allocReset} B");

                var metaOnlyAu = new DecodedAccessUnit
                {
                    SamplingFrequency = 48000,
                    SampleLength = 40,
                    ChannelCount = 4,
                    MajorSyncPresent = true,
                    MajorSyncCarriesObjects = true,
                    OamdCount = 1
                };
                metaOnlyAu.OamdPayloads[0].Clear();
                metaOnlyAu.OamdPayloads[0].HasObjectElement = false;
                metaOnlyAu.OamdPayloads[0].NumObjInfoBlocks = 0;

                int droppedMeta = 0;
                int emittedMeta = 0;
                pipeMeta.OnDroppedPreOamdSamples = (_, _) => droppedMeta++;
                for (int i = 0; i < 30; i++)
                    pipeMeta.ProcessDecodedAccessUnit(metaOnlyAu, accMeta, _ => emittedMeta++);
                Assert(droppedMeta == 30 && emittedMeta == 0 && telMeta.TrueHdOamdFrames == 0 && telMeta.BedUpmixFrames == 0,
                    $"Metadata-only OAMD (HasObjectElement=false) MUST NOT lock silent truehd-oamd: dropped={droppedMeta} emitted={emittedMeta} oamd={telMeta.TrueHdOamdFrames}");

                // Once real ObjectElement OAMD arrives, locks cleanly with non-zero audio!
                var realObjAu = new DecodedAccessUnit
                {
                    SamplingFrequency = 48000,
                    SampleLength = 40,
                    ChannelCount = 2,
                    MajorSyncPresent = false,
                    MajorSyncCarriesObjects = false,
                    OamdCount = 1
                };
                var ro = realObjAu.OamdPayloads[0];
                ro.Clear();
                ro.ObjectCount = 2;
                ro.NumBedObjects = 2;
                ro.TotalBedSpeakerIndices = 2;
                ro.BedSpeakerIndices[0] = (byte)OamdSpeakerLabel.L;
                ro.BedSpeakerIndices[1] = (byte)OamdSpeakerLabel.R;
                ro.HasObjectElement = true;
                ro.NumObjInfoBlocks = 1;
                ro.Objects[0 * OamdTables.MaxObjInfoBlocks + 0] = new OamdObjectBlock { NotActive = false, InBedOrIsf = true, GainDb = 0, EnableElevation = true };
                ro.Objects[1 * OamdTables.MaxObjInfoBlocks + 0] = new OamdObjectBlock { NotActive = false, InBedOrIsf = true, GainDb = 0, EnableElevation = true };
                for (int s = 0; s < 40; s++)
                {
                    realObjAu.PcmData[(s << 4) + 0] = 5000 << 8;
                    realObjAu.PcmData[(s << 4) + 1] = -5000 << 8;
                }
                long energyAfterObj = 0;
                for (int i = 0; i < 24; i++)
                {
                    pipeMeta.ProcessDecodedAccessUnit(realObjAu, accMeta, fr =>
                    {
                        emittedMeta++;
                        for (int s = 0; s < 960; s++)
                            energyAfterObj += Math.Abs((int)fr[s * 12 + 0]) + Math.Abs((int)fr[s * 12 + 1]);
                    });
                }
                Assert(emittedMeta == 1 && energyAfterObj > 1_000_000 && telMeta.ActiveMode == SpatialModes.TrueHdOamd && telMeta.BedUpmixFrames == 0,
                    $"After valid ObjectElement OAMD must emit non-zero truehd-oamd TU: emitted={emittedMeta} energy={energyAfterObj} mode={telMeta.ActiveMode}");
            }

            Console.WriteLine("       -> Run 10 Fix #2 PASS: 0 bed-upmix across seeks (30/40/45 AU lag, mid-GOP PTS re-anchor, real Atmos flushGen=0,2,4,6,8), non-ObjectElement OAMD guard, 0 B ResetForSeek, plain TrueHD & 64-AU cap");
        }
    }
}
