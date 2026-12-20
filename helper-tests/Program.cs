using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SpatialBridge;

namespace SpatialBridge.Tests
{
    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        public static async Task<int> Main()
        {
            Run("CpuInfo parses S95H /proc/cpuinfo (4x Cortex-A76, no nproc) and falls back cleanly", TestCpuInfo);
            Run("LocalAddressGuard allows loopback + TV own LAN IP (Tizen 9+ WRT) and blocks external peers", TestLocalAddressGuard);
            Run("NativeOpus.Preflight handles missing libopus gracefully without crash", TestOpusPreflightGraceful);
            Run("OpusMultistreamSplitter RFC 6716 Appendix B round-trip (codes 0/1/2/3, CBR/VBR, padding, 2-byte lengths)", TestOpusMultistreamSplitter);
            Run("Iamf512Builder produces S95H-verified dual-layout (stereo + 5.1.2) iacb descriptor OBUs", TestIamf512Iacb);
            Run("ChannelId512Generator produces exact 8-channel isolation (FL..TFR, 0 crosstalk)", TestChannelId512Isolation);
            Run("Fmp4Muxer builds valid video+IAMF and audio-only IAMF fMP4 passing ValidateFmp4", TestFmp4Muxer);
            Run("Fmp4Muxer.ValidateFmp4 accepts live S95H-verified reference fMP4 clip if present", TestValidateS95hReferenceClip);
            Run("SourceRemuxer remuxes 8-ch 5.1.2 WAV (and 44.1 kHz 24-bit WAV) into valid IAMF 5.1.2 fMP4", TestSourceRemuxWav);
            Run("SourceRemuxer remuxes MKV (H.264 passthrough + PCM -> IAMF 5.1.2) and detects TrueHD cleanly", TestSourceRemuxMkv);
            Run("Phase 1.5 AudioDecoderFactory preflight, bitstream inspector (Atmos/DTS-HD MA/DTS:X), and MKV lacing", TestPhase15PreflightLacingAndUpmix);
            Run("v0.2.1 Real movie duration (mvhd/mehd) & 2-hour 23.976/29.97/59.94 fps A/V drift < 1 Opus frame", TestRealDurationAndAvDrift);
            await RunAsync("LocalHttpServer serves health, HEAD/Range 206, finite fMP4, blocks file://, and auto-exits when idle", TestLocalHttpServerOnDemand);
            await RunAsync("LocalHttpServer answers Range: bytes=0-65535 & mid-file early-window Range on /stream.mp4 with HTTP 206", TestStreamPrefixRange206);
            await RunAsync("v0.2.2 Pause/Resume survives pause > idleTimeoutSec + mid-stream upstream origin drop via Range reconnect", TestPauseResumeOverIdleTimeoutAndUpstreamDrop);
            Run("v0.3.0 Phase 2b SpatialShmSidecar handles 40/512/1024-sample PCM chunks, monotonic 20ms PTS, and FlushGen/StreamGen seek reset", TestSpatialShmSidecarProtocol);
            Run("v0.3.6 Phase 2b IAMF Elementary Stream in-band Descriptor OBUs on EVERY TU (126B, no iacb hdr, TD 0x20 0x00, ID0..4) + FFmpeg -f iamf validation", TestIamfElementaryStreamInBandDescriptors);
            Run("v0.3.0 Phase 2b Thumb2Emitter branch/call encoders round-trip cleanly", TestThumb2EmitterRoundTrip);
            Run("v0.3.0 Phase 2b SystemWidePatcher verifies S95H real binaries, applies + restores byte-for-byte, and fails closed on OTA mismatch", TestS95hSystemWidePatchAndRestoreOffline);
            Run("v0.3.1 Phase 2b SystemWidePatcher resolves prelinked S95H libc-2.30.so (vaddr=0x42e10000) from real muse-server-maps.txt with exact VAs", TestS95hRealMuseMapsAndPrelinkedLibc230);
            Run("v0.3.2 Phase 2b SystemWideCircuitBreaker trips on 2 restarts in 120s and ignores restarts outside window", TestSystemWideCircuitBreaker);
            Run("v0.3.1 HelperLogger enforces 64 KiB bounded RAM rotation without throwing", TestHelperLoggerBoundedRotation);
            await RunAsync("v0.3.0 Phase 2b LocalHttpServer exposes /internal/system-wide-status and stays alive in SystemWideMode", TestSystemWideServerMode);
            Run("Krok 1 VetroDcaXll: 0 LSB diff on all 13,004 real DTS:X frames + 0 B/f GC (GC=[0,0,0])", DtsXAndOamdTests.TestReal13004FramesBitExactAndZeroGc);
            Run("Krok 1 VetroDcaXll: synthetic 16-bit (nabits=5) + scalable_lsbs > 0 bit-exact decode", DtsXAndOamdTests.TestSynthetic16BitNabits5AndScalableLsbs);
            Run("Krok 1 VetroDcaXll: D0-D4 metadata parser + XMode0FoldRenderer VBAP + 2-chset Alt decode & opt-in guard", DtsXAndOamdTests.TestD0ToD4MetadataMode0RendererAndAltDecode);
            Run("Krok 1 VetroDcaXll: CRC/truncation fuzz, nfreqbands>1 fallback, PBR 256 KiB guard, lbrSz offset & DtsSyncFramer", DtsXAndOamdTests.TestHardeningCrcTruncationFreqPbrLbrAndFramer);
            Run("Krok 2 Phase 1.5: AudioBitstreamInspector (>4096 B, 0x02000850/D0-D4), real TrueHD Atmos OAMD & real DTS:X MKV remux + F0 gate", DtsXAndOamdTests.TestPhase15InspectorTrueHdOamdAndDtsXRemux);
            Run("Hardening: Real Blu-ray/IMAX D0/D1/D3 corpus vectors, FastBitReader null guard, DtsSyncFramer split-EXSS & delay=2 sync_off=0", DtsXAndOamdTests.TestRealCorpusD0D1D3AndEdgeGuards);
            Run("Hardening: PBR mid-stream seek (frame 8082 sync=false F0 gate), 0-leak Q15 unfold, corrupt-pkt lock, desync guard & 0 B Pipeline GC", DtsXAndOamdTests.TestPbrMidStreamSeekF0GateCorruptPacketAndPipelineZeroGc);
            Run("V5a/V5b 7.1->5.1.2 DSP: dialogue <-50dB, rear transient <-14dB, comb <0.1dB, alloc=0 B & GC=[0,0,0]", Dts71Phase2cTests.TestV5aAndV5bPsychoacousticMetricsAndZeroGc);
            Run("V1 IAMF 7.1.0 (115B iacb, layout=5, ss=8) + FFmpeg 9.0.1 -f iamf & fMP4 validation for BOTH 5.1.2 and 7.1.0", Dts71Phase2cTests.TestV1Iamf710AndFfmpeg901Validation);
            Run("V9 ALSA Watermark Guard: 0 writes by default, reversible 1->0->1 on native-710-iamf, exception & nested lease safety", Dts71Phase2cTests.TestV9AlsaWatermarkGuardReversibility);
            Run("V6 Phase 2c (Arch C2): 3 MMF + 3 FFmpeg demuxer (6/6) @0x0c5e50, slimmed cave, TrueHD Atmos OAMD & DTS:X 7.1.4 & Plain 7.1 sidecar unification", Dts71Phase2cTests.TestV6Phase2cArchC2AndSidecarUnification);
            Run("V9 Sidecar WM Lifecycle: EOS (FLAG_FLUSH_DRAIN) restore, 3s idle-after-stop restore & seamless PCM/DTS resume re-acquisition", Dts71Phase2cTests.TestSidecarWatermarkEosAndIdleLifecycle);
            Run("V5a/V5b Accumulator Safety: mixed block-DSP / native-512 transitions (F0->F1, fallback) & Atmos/DTS:X EOS Flush", Dts71Phase2cTests.TestAccumulatorMixedNative512AndBlockDspTransitions);
            Run("Full 7.1.4 IAMF Opus: 03a verbatim OBUs, FFmpeg 9.0.1 -f iamf decode, discrete 4-height TFL/TFR/TBL/TBR & 0 B GC", Dts71Phase2cTests.TestFull714IamfAndDiscreteFourHeightsZeroGc);
            Run("Default plain71Mode=native-710-iamf ALSA-unavailable fallback -> V5b diffuse-height (0 ALSA writes) & layoutMode compat", Dts71Phase2cTests.TestAlsaUnavailableFallbackAndLayoutModeCompat);
            Run("7.1.4 Hardening: >512KiB 4K IDR MKV peek, BlockGroup probe, 12-ch accumulator safety, ForceBedOnly & 896kbps scaling", Dts71Phase2cTests.Test714HardeningRegressions);
            Run("v0.5.0-beta.2 Smart-Auto native-710-iamf vs explicit force-710-iamf on Phase 2b 8ch PCM (0 ALSA writes & 5.1.2 Eclipsa preserved)", Dts71Phase2cTests.TestSmartAutoNative710VsForce710OnPhase2bPcm);
            Run("v0.5.0-beta.3 Run 10 Fix #1B: 03a 7.1.4 iacb (121 B) parity, 7 substreams ID0..ID6, auto-714 LiveIacb & BuildSpatialCave HDR_IACB_LEN=121", Dts71Phase2cTests.TestRun10Fix1B_714ParityAndLiveIacb);
            Run("v0.5.0-beta.3 Run 10 Fix #1A/#3: Atmos ceiling TBL/TBR isolation (0 bleed TFL/TFR), unit power & zero-GC OAMD + 12ch peak telemetry", Dts71Phase2cTests.TestRun10Fix1AAnd3_CeilingIsolationAndZeroGcTelemetry);
            Run("v0.5.0-beta.3 Run 10 Fix #2: Post-seek truehd-oamd stability (0 bed-upmix, 30-45 AU OAMD lag, 0-drift PTS) & plain TrueHD fallback", Dts71Phase2cTests.TestRun10Fix2_PostSeekTrueHdOamdStabilityAndZeroDriftPts);

            Console.WriteLine($"CSHARP TESTS DONE: passed={_passed} failed={_failed}");
            return _failed == 0 ? 0 : 1;
        }

        private static void Run(string name, Action fn)
        {
            try
            {
                fn();
                _passed++;
                Console.WriteLine($"[PASS] {name}");
            }
            catch (Exception ex)
            {
                _failed++;
                Console.Error.WriteLine($"[FAIL] {name}: {ex}");
            }
        }

        private static async Task RunAsync(string name, Func<Task> fn)
        {
            try
            {
                await fn();
                _passed++;
                Console.WriteLine($"[PASS] {name}");
            }
            catch (Exception ex)
            {
                _failed++;
                Console.Error.WriteLine($"[FAIL] {name}: {ex}");
            }
        }

        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception("Assertion failed: " + msg);
        }

        private static void TestCpuInfo()
        {
            string tmp = Path.Combine(Path.GetTempPath(), $"s95h_cpuinfo_{Guid.NewGuid():N}.txt");
            try
            {
                File.WriteAllText(tmp,
                    "processor\t: 0\nFeatures\t: fp asimd evtstrm aes pmull sha1 sha2 crc32 asimddp\nCPU part\t: 0xd0b\n\n" +
                    "processor\t: 1\nCPU part\t: 0xd0b\n\n" +
                    "processor\t: 2\nCPU part\t: 0xd0b\n\n" +
                    "processor\t: 3\nCPU part\t: 0xd0b\n");
                var info = CpuInfo.Read(tmp);
                Assert(info.Cores == 4, $"Expected 4 cores, got {info.Cores}");
                Assert(info.Source == "proc-cpuinfo", $"Expected proc-cpuinfo, got {info.Source}");
                Assert(info.Model != null && info.Model.Contains("Cortex-A76"), $"Expected Cortex-A76 model, got {info.Model}");
                Assert(info.Features != null && info.Features.Contains("asimddp"), "Expected asimddp feature");
            }
            finally
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }

            var fallback = CpuInfo.Read(Path.Combine(Path.GetTempPath(), "nonexistent_cpuinfo_xyz"));
            Assert(fallback.Cores >= 1, "Fallback core count must be >= 1");
            Assert(fallback.Source == "environment", $"Expected environment fallback, got {fallback.Source}");
        }

        private static void TestLocalAddressGuard()
        {
            var own = new[] { IPAddress.Parse("192.0.2.42"), IPAddress.Parse("fe80::1234") };
            Assert(LocalAddressGuard.IsLocal(IPAddress.Parse("127.0.0.1"), own), "127.0.0.1 must be local");
            Assert(LocalAddressGuard.IsLocal(IPAddress.Parse("127.42.0.9"), own), "127.0.0.0/8 must be local");
            Assert(LocalAddressGuard.IsLocal(IPAddress.IPv6Loopback, own), "::1 must be local");
            Assert(LocalAddressGuard.IsLocal(IPAddress.Parse("::ffff:127.0.0.1"), own), "::ffff:127.0.0.1 must be local");
            Assert(LocalAddressGuard.IsLocal(IPAddress.Parse("192.0.2.42"), own), "TV own LAN IP must be local (Tizen 9+ WRT)");
            Assert(LocalAddressGuard.IsLocal(IPAddress.Parse("::ffff:192.0.2.42"), own), "::ffff:TV LAN IP must be local");
            Assert(!LocalAddressGuard.IsLocal(IPAddress.Parse("192.0.2.99"), own), "Other LAN peer must be rejected");
            Assert(!LocalAddressGuard.IsLocal(IPAddress.Parse("198.51.100.10"), own), "External peer must be rejected");
            Assert(!LocalAddressGuard.IsLocal(null, own), "null IP must be rejected");
        }

        private static void TestOpusPreflightGraceful()
        {
            var res = NativeOpus.Preflight(640);
            if (res.OpusAvailable)
            {
                Assert(res.TrialSubstreams == 5, $"Expected 5 trial substreams, got {res.TrialSubstreams}");
                Assert(res.TrialEncodedBytes >= 15, "Expected non-empty trial encoded Opus bytes");
                Assert(res.LookaheadSamples > 0, "Expected positive lookahead");
            }
            else
            {
                Assert(!string.IsNullOrWhiteSpace(res.OpusError), "Missing libopus must report a clear error");
            }
        }

        private static void TestOpusMultistreamSplitter()
        {
            // Substream 0: code 0, short payload (2 bytes)
            byte[] s0 = { 0xFC, 0xFF, 0xFE };
            // Substream 1: code 0, 2-byte length (310 bytes payload)
            byte[] s1 = new byte[1 + 310];
            s1[0] = 0xFC;
            for (int i = 1; i < s1.Length; i++) s1[i] = (byte)(i & 0xFF);
            // Substream 2: code 2 (2 frames, different lengths: len0=12, len1=260)
            var s2List = new List<byte> { 0xFE }; // code 2
            OpusMultistreamSplitter.WriteOpusFrameLength(s2List, 12);
            for (int i = 0; i < 12; i++) s2List.Add((byte)(0xA0 + i));
            for (int i = 0; i < 260; i++) s2List.Add((byte)(0x30 + (i % 40)));
            byte[] s2 = s2List.ToArray();
            // Substream 3: code 3 VBR with multi-byte padding (3 frames: 5, 255, 9 + 260 padding bytes)
            var s3List = new List<byte> { 0xFB, 0xC3 }; // code 3, vbr=1, pad=1, M=3
            s3List.Add(255); s3List.Add(6); // pad = 254 + 6 = 260 bytes
            OpusMultistreamSplitter.WriteOpusFrameLength(s3List, 5);
            OpusMultistreamSplitter.WriteOpusFrameLength(s3List, 255);
            for (int i = 0; i < 5 + 255 + 9; i++) s3List.Add((byte)(0x11 + (i % 73)));
            for (int i = 0; i < 260; i++) s3List.Add(0);
            byte[] s3 = s3List.ToArray();
            // Substream 4 (final, standard framing): code 1 (2 equal 16-byte frames)
            byte[] s4 = new byte[1 + 32];
            s4[0] = 0xF9;
            for (int i = 1; i < s4.Length; i++) s4[i] = (byte)(0x55 ^ i);

            byte[] packed = OpusMultistreamSplitter.PackMultistream(new[] { s0, s1, s2, s3, s4 });
            byte[][] split = OpusMultistreamSplitter.Split(packed, 5);

            Assert(split.Length == 5, "Must split into 5 substreams");
            Assert(split[0].SequenceEqual(s0), "Substream 0 mismatch");
            Assert(split[1].SequenceEqual(s1), "Substream 1 (2-byte len) mismatch");
            Assert(split[2].SequenceEqual(s2), "Substream 2 (code 2) mismatch");
            Assert(split[3].SequenceEqual(s3), "Substream 3 (code 3 VBR+pad) mismatch");
            Assert(split[4].SequenceEqual(s4), "Substream 4 (final code 1) mismatch");

            // Also verify Code 3 CBR with padding
            var cbrList = new List<byte> { 0xFF, 0x42, 0x04 }; // code 3, vbr=0, pad=1, M=2, pad=4
            for (int i = 0; i < 2 * 10; i++) cbrList.Add((byte)(0x70 + i));
            cbrList.AddRange(new byte[4]);
            byte[] cbr = cbrList.ToArray();
            byte[] packed2 = OpusMultistreamSplitter.PackMultistream(new[] { cbr, s0 });
            byte[][] split2 = OpusMultistreamSplitter.Split(packed2, 2);
            Assert(split2[0].SequenceEqual(cbr), "Code 3 CBR+pad mismatch");
            Assert(split2[1].SequenceEqual(s0), "Trailing subpacket mismatch");

            // Verify truncated packet throws cleanly
            bool threw = false;
            try { OpusMultistreamSplitter.Split(packed.AsSpan(0, 5), 5); }
            catch (InvalidDataException) { threw = true; }
            Assert(threw, "Truncated multistream packet must throw InvalidDataException");
        }

        private static void TestIamf512Iacb()
        {
            byte[] iacb = Iamf512Builder.BuildIacbPayload(312, "Main", "5.1.2_Channel_ID");
            var val = Iamf512Builder.ValidateIacbPayload(iacb);
            Assert(val.Ok, $"Expected valid iacb, got error: {val.Error}");
            Assert(val.ConfigurationVersion == 1, "iacb version must be 1");
            Assert(val.IaCode == "iamf", "ia_code must be 'iamf'");
            Assert(val.CodecId == "Opus", "codec_id must be 'Opus'");
            Assert(val.SamplesPerFrame == 960, "samples_per_frame must be 960");
            Assert(val.SampleRateHz == 48000, "sample_rate must be 48000");
            Assert(val.PreSkipSamples == 312, "pre_skip must be 312");
            Assert(val.LoudspeakerLayout == 3, "loudspeaker_layout must be 3 (5.1.2)");
            Assert(val.Substreams == 5 && val.CoupledSubstreams == 3, "5 substreams / 3 coupled required");
            Assert(val.MixSoundSystems.SequenceEqual(new[] { 0, 2 }), "Dual layout [0 (stereo), 2 (5.1.2)] required");
        }

        private static void TestChannelId512Isolation()
        {
            short[] frame = new short[ChannelId512Generator.FrameSamples * ChannelId512Generator.Channels];

            // Check intro chime at 0.8s -> only FL (0) & FR (1) active
            ChannelId512Generator.FillFrame(frame, (long)(0.8 * 48000), 18.0, false);
            double[] introRms = ComputeChannelRms(frame);
            Assert(introRms[0] > 0.05 && introRms[1] > 0.05, "Intro chime must excite FL and FR");
            for (int c = 2; c < 8; c++)
                Assert(introRms[c] == 0.0, $"Intro chime channel {c} must be exact 0");

            // Check every single one of the 8 channel slots
            foreach (var slot in ChannelId512Generator.Slots)
            {
                double tCenter = 2.0 + slot.SlotIndex * 2.0 + 0.30; // inside first pulse
                ChannelId512Generator.FillFrame(frame, (long)(tCenter * 48000), 18.0, false);
                double[] rms = ComputeChannelRms(frame);
                double activeDb = 20.0 * Math.Log10(Math.Max(1e-12, rms[slot.IamfChannelIndex]));
                Assert(activeDb > -18.0, $"Slot {slot.Code} too quiet ({activeDb:F1} dBFS)");
                for (int c = 0; c < 8; c++)
                {
                    if (c == slot.IamfChannelIndex) continue;
                    Assert(rms[c] == 0.0, $"Slot {slot.Code} leaked into channel {c} (rms={rms[c]})");
                }
            }

            // Check looping wraps at 18.0s -> 18.8s matches 0.8s intro chime
            ChannelId512Generator.FillFrame(frame, (long)(18.8 * 48000), 18.0, loop: true);
            double[] loopRms = ComputeChannelRms(frame);
            Assert(loopRms[0] > 0.05 && loopRms[1] > 0.05 && loopRms[4] == 0.0, "Looped frame must wrap cleanly");
        }

        private static double[] ComputeChannelRms(short[] interleaved8Ch)
        {
            int frames = interleaved8Ch.Length / 8;
            double[] sq = new double[8];
            for (int f = 0; f < frames; f++)
            {
                int b = f * 8;
                for (int c = 0; c < 8; c++)
                {
                    double v = interleaved8Ch[b + c] / 32768.0;
                    sq[c] += v * v;
                }
            }
            for (int c = 0; c < 8; c++) sq[c] = Math.Sqrt(sq[c] / frames);
            return sq;
        }

        private static void TestFmp4Muxer()
        {
            using var enc = new OfflineSilenceOpus512Encoder(640_000);

            byte[] avClip = LocalHttpServer.GenerateFiniteTest512Fmp4(enc, durationSec: 4, includeVideo: true);
            var vAv = Fmp4Muxer.ValidateFmp4(avClip);
            Assert(vAv.Ok, $"Video+IAMF fMP4 invalid: {vAv.Error}");
            Assert(vAv.HasVideoTrack && vAv.VideoFourCc == "avc1", "Expected avc1 video track");
            Assert(vAv.HasIamfTrack && vAv.Iacb != null && vAv.Iacb.Ok, "Expected valid IAMF track");
            Assert(vAv.MoofCount == 4 && vAv.MdatCount == 4, $"Expected 4 fragments, got {vAv.MoofCount}/{vAv.MdatCount}");
            Assert(vAv.AudioTemporalUnits == 200, $"Expected 200 TUs (4s @ 50/s), got {vAv.AudioTemporalUnits}");
            Assert(vAv.VideoSamples == 4, $"Expected 4 video keyframes, got {vAv.VideoSamples}");

            byte[] audioOnly = LocalHttpServer.GenerateFiniteTest512Fmp4(enc, durationSec: 3, includeVideo: false);
            var vAo = Fmp4Muxer.ValidateFmp4(audioOnly);
            Assert(vAo.Ok, $"Audio-only IAMF fMP4 invalid: {vAo.Error}");
            Assert(!vAo.HasVideoTrack, "Audio-only clip must not have video track");
            Assert(vAo.AudioTemporalUnits == 150, $"Expected 150 TUs, got {vAo.AudioTemporalUnits}");
        }

        private static void TestValidateS95hReferenceClip()
        {
            string refPath = @"E:\tmp\vab-spatial-tester-kit\vab-512-iamf-channel-id-fmp4.mp4";
            if (!File.Exists(refPath))
            {
                Console.WriteLine("  (reference clip not present on disk, skipping optional check)");
                return;
            }
            byte[] bytes = File.ReadAllBytes(refPath);
            var val = Fmp4Muxer.ValidateFmp4(bytes);
            Assert(val.Ok, $"Validator must accept real S95H-verified fMP4 clip, got: {val.Error}");
            Assert(val.HasIamfTrack && val.Iacb != null && val.Iacb.MixSoundSystems.SequenceEqual(new[] { 0, 2 }), "Expected dual-layout [0,2]");
            Assert(val.AudioTemporalUnits >= 890, $"Expected ~900 TUs in 18s ref clip, got {val.AudioTemporalUnits}");
        }

        private static void TestSourceRemuxWav()
        {
            // Build an 8-ch 48 kHz 16-bit WAVE_FORMAT_EXTENSIBLE (5.1.2 mask 0x503F) WAV in RAM (1.0 second = 48000 frames)
            byte[] wav512 = BuildSyntheticWav(sampleRate: 48000, channels: 8, bitsPerSample: 16, durationFrames: 48000, channelMask: 0x0000503Fu);
            using var enc = new OfflineSilenceOpus512Encoder(640_000);
            using var msIn = new MemoryStream(wav512);
            using var msOut = new MemoryStream();
            var sum = SourceRemuxer.RemuxToIamf512Fmp4(msIn, msOut, enc, "direct");
            Assert(sum.Ok && sum.Container == "wav" && sum.AudioTemporalUnitsMuxed == 50, $"Unexpected WAV remux summary: {sum}");
            var val = Fmp4Muxer.ValidateFmp4(msOut.ToArray());
            Assert(val.Ok && val.AudioTemporalUnits == 50, $"Remuxed WAV fMP4 invalid: {val.Error}");

            // Also verify 44.1 kHz 24-bit 6-ch WAV resampling + elevate-surrounds upmix
            byte[] wav51 = BuildSyntheticWav(sampleRate: 44100, channels: 6, bitsPerSample: 24, durationFrames: 22050, channelMask: 0x0000003Fu);
            using var msIn2 = new MemoryStream(wav51);
            using var msOut2 = new MemoryStream();
            var sum2 = SourceRemuxer.RemuxToIamf512Fmp4(msIn2, msOut2, enc, "elevate-surrounds");
            Assert(sum2.Ok && sum2.AudioTemporalUnitsMuxed >= 24 && sum2.AudioTemporalUnitsMuxed <= 26, $"Expected ~25 TUs for 0.5s 44.1kHz WAV, got {sum2.AudioTemporalUnitsMuxed}");
            var val2 = Fmp4Muxer.ValidateFmp4(msOut2.ToArray());
            Assert(val2.Ok, $"Resampled WAV fMP4 invalid: {val2.Error}");
        }

        private static void TestSourceRemuxMkv()
        {
            // 1. Minimal MKV with H.264 video passthrough + 8-ch PCM audio -> IAMF 5.1.2 fMP4
            var vidCfg = Fmp4Muxer.CreateMinimalTestVideoConfig();
            byte[] idr = Fmp4Muxer.GetMinimalTestVideoIdrSample();
            byte[] mkvOk = BuildSyntheticMkv("V_MPEG4/ISO/AVC", vidCfg.ConfigPayload, idr, "A_PCM/INT/LIT", 8, 48000, 16);
            using var enc = new OfflineSilenceOpus512Encoder(640_000);
            using var msIn = new MemoryStream(mkvOk);
            using var msOut = new MemoryStream();
            var sum = SourceRemuxer.RemuxToIamf512Fmp4(msIn, msOut, enc, "direct");
            Assert(sum.Ok && sum.Container == "mkv" && sum.VideoCodec == "V_MPEG4/ISO/AVC", $"Unexpected MKV summary: {sum}");
            Assert(sum.VideoFramesMuxed == 2 && sum.AudioTemporalUnitsMuxed >= 2, $"Expected >=2 frames/TUs, got v={sum.VideoFramesMuxed} a={sum.AudioTemporalUnitsMuxed}");
            var val = Fmp4Muxer.ValidateFmp4(msOut.ToArray());
            Assert(val.Ok && val.HasVideoTrack && val.VideoFourCc == "avc1" && val.HasIamfTrack, $"Remuxed MKV fMP4 invalid: {val.Error}");

            // 2. MKV with A_TRUEHD -> without native decoder or ffmpeg-cli, throws structured UnsupportedAudioCodecException
            byte[] mkvThd = BuildSyntheticMkv("V_MPEG4/ISO/AVC", vidCfg.ConfigPayload, idr, "A_TRUEHD", 8, 48000, 24);
            using (var msProbe = new MemoryStream(mkvThd))
            using (var probeSrc = new StreamRangeSource(msProbe))
            {
                var pr = SourceRemuxer.ProbeSource(probeSrc);
                Assert(pr.Ok && pr.Container == "mkv" && pr.SelectedAudioCanonical == "truehd" && pr.SelectedAudioChannels == 8, $"Unexpected TrueHD MKV probe: {pr}");
            }
            bool caughtThd = false;
            try
            {
                using var msIn2 = new MemoryStream(mkvThd);
                using var msOut2 = new MemoryStream();
                SourceRemuxer.RemuxToIamf512Fmp4(msIn2, msOut2, enc, "direct", allowFfmpegCli: false);
            }
            catch (UnsupportedAudioCodecException uex)
            {
                caughtThd = uex.DetectedCodec == "truehd" && uex.Channels == 8;
            }
            Assert(caughtThd || AudioDecoderFactory.Preflight().Phase15Available, "Expected UnsupportedAudioCodecException when no native TrueHD decoder is installed");
        }

        private static void TestPhase15PreflightLacingAndUpmix()
        {
            // 1. Preflight never throws
            var pf = AudioDecoderFactory.Preflight();
            Assert(pf.Decoders.ContainsKey("truehd") && pf.Decoders.ContainsKey("dts") && pf.Decoders.ContainsKey("eac3"), "Preflight must track truehd/dts/eac3");

            // 2. Bitstream inspector detects Atmos, DTS-HD MA XLL, DTS:X XLL_X, E-AC-3
            byte[] thdPkt = new byte[32];
            thdPkt[4] = 0xF8; thdPkt[5] = 0x72; thdPkt[6] = 0x6F; thdPkt[7] = 0xBA; thdPkt[20] = 0x01;
            var thdMeta = AudioBitstreamInspector.Inspect("truehd", thdPkt);
            Assert(thdMeta.AtmosDetected, "Must detect TrueHD Atmos sync/ext indicator");

            byte[] dtsxPkt = new byte[32];
            dtsxPkt[0] = 0x7F; dtsxPkt[1] = 0xFE; dtsxPkt[2] = 0x80; dtsxPkt[3] = 0x01;
            dtsxPkt[8] = 0x41; dtsxPkt[9] = 0xA2; dtsxPkt[10] = 0x95; dtsxPkt[11] = 0x47;
            dtsxPkt[16] = 0x02; dtsxPkt[17] = 0x00; dtsxPkt[18] = 0x08; dtsxPkt[19] = 0x50;
            var dtsMeta = AudioBitstreamInspector.Inspect("dts", dtsxPkt);
            Assert(dtsMeta.DtsHdMaDetected && dtsMeta.DtsXDetected, "Must detect DTS-HD MA XLL + DTS:X XLL_X");

            // 3. MKV Lacing unpackers (Fixed-size, Xiph, EBML)
            byte[] fixedLace = { 2, 1, 2, 3, 4, 5, 6, 7, 8, 9 }; // 3 frames of 3 bytes
            var fSlices = SourceRemuxer.UnpackMkvLacing(fixedLace, 2);
            Assert(fSlices.Count == 3 && fSlices[0] == (1, 3) && fSlices[1] == (4, 3) && fSlices[2] == (7, 3), "Fixed-size lacing failed");

            byte[] xiphLace = { 2, 2, 4, 0xA1, 0xA2, 0xB1, 0xB2, 0xB3, 0xB4, 0xC1, 0xC2, 0xC3 }; // 3 frames: 2, 4, 3
            var xSlices = SourceRemuxer.UnpackMkvLacing(xiphLace, 1);
            Assert(xSlices.Count == 3 && xSlices[0] == (3, 2) && xSlices[1] == (5, 4) && xSlices[2] == (9, 3), "Xiph lacing failed");

            // 4. Spatial Height Upmix Modes (rear-to-height 1:1 & elevate-surrounds HPF)
            var r2h = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 8, 0x0000063Fu, "rear-to-height");
            short[] in71 = new short[960 * 8];
            for (int f = 0; f < 960; f++) { in71[f * 8 + 4] = 12000; in71[f * 8 + 5] = -12000; } // BL=12000, BR=-12000
            short[] captured = Array.Empty<short>();
            r2h.PushInterleavedShorts(in71, 960, frame => captured = frame.ToArray());
            Assert(captured.Length == 960 * 8 && captured[4] == 12000 && captured[5] == -12000 && captured[2] == 0, "rear-to-height must map BL/BR -> TFL/TFR 1:1");

            var elev = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 8, 0x0000063Fu, "elevate-surrounds");
            short[] in71Tone = new short[960 * 8];
            for (int f = 0; f < 960; f++)
            {
                short s = (short)(16000 * Math.Sin(2.0 * Math.PI * 1000.0 * f / 48000.0)); // 1 kHz above 250 Hz HPF
                in71Tone[f * 8 + 4] = s;
                in71Tone[f * 8 + 5] = s;
            }
            short[] capElev = Array.Empty<short>();
            elev.PushInterleavedShorts(in71Tone, 960, frame => capElev = frame.ToArray());
            double tflRms = ComputeChannelRms(capElev)[4];
            Assert(tflRms > 0.15, $"elevate-surrounds must pass 1 kHz rear energy to TFL (got rms={tflRms:F3})");
        }

        private static void TestRealDurationAndAvDrift()
        {
            // 1. Exact rational snapping at 120,000 Hz across ALL standard cinema/TV rates
            Assert(SourceRemuxer.ResolveExactVideoTicksPerFrame(41_708_333UL) == 5005.0, "23.976 fps must snap to exact 5005 ticks @ 120kHz");
            Assert(SourceRemuxer.ResolveExactVideoTicksPerFrame(41_666_666UL) == 5000.0, "24.000 fps must snap to exact 5000 ticks @ 120kHz");
            Assert(SourceRemuxer.ResolveExactVideoTicksPerFrame(40_000_000UL) == 4800.0, "25.000 fps must snap to exact 4800 ticks @ 120kHz");
            Assert(SourceRemuxer.ResolveExactVideoTicksPerFrame(33_366_666UL) == 4004.0, "29.970 fps must snap to exact 4004 ticks @ 120kHz");
            Assert(SourceRemuxer.ResolveExactVideoTicksPerFrame(16_683_333UL) == 2002.0, "59.940 fps must snap to exact 2002 ticks @ 120kHz");

            // 2. Verify 2+ hour (9326.61 s) movie math: 23.976 fps exact ticks vs 48 kHz Opus audio clock -> < 20 ms drift!
            double durSec = 9326.61;
            long frames23976 = (long)Math.Round(durSec * 24000.0 / 1001.0);
            double videoEndSec = frames23976 * 5005.0 / 120000.0;
            long opusFrames = (long)Math.Round(durSec * 50.0);
            double audioEndSec = opusFrames * 960.0 / 48000.0;
            double driftMs = Math.Abs(videoEndSec - audioEndSec) * 1000.0;
            Assert(driftMs < 20.0, $"2.6-hour 23.976 fps drift must stay < 20 ms (1 Opus frame), got {driftMs:F3} ms");

            // 3. Verify mvhd + tkhd + mdhd + mvex/mehd duration & VFR audio-clock-lock in Fmp4Muxer
            var baseCfg = Fmp4Muxer.CreateMinimalTestVideoConfig(SourceRemuxer.MkvVideoTimescale);
            byte[] idr = Fmp4Muxer.GetMinimalTestVideoIdrSample();
            var mux = new Fmp4Muxer(baseCfg, 312, 640000);
            using var enc = new OfflineSilenceOpus512Encoder(640000);
            short[] silent = new short[960 * 8];
            byte[] tu = Iamf512Builder.PackTemporalUnitForIsobmff(enc.EncodeFrame512(silent));

            using var ms = new MemoryStream();
            byte[] init = mux.BuildInitSegment("Main", "5.1.2_Movie", durSec);
            ms.Write(init, 0, init.Length);

            // Emit 10 fragments of 48 frames (23.976 fps = 5005 ticks/frame = 2.002s each) with matching 100/101 Opus TUs
            for (int frag = 0; frag < 10; frag++)
            {
                var vList = new List<Fmp4VideoSample>(48);
                for (int f = 0; f < 48; f++) vList.Add(new Fmp4VideoSample(idr, 5005, 0, f == 0));
                int aCount = (frag % 10 == 0) ? 101 : 100; // 1001 Opus frames / 10 frags = 20.020s exact!
                var aList = new List<byte[]>(aCount);
                for (int a = 0; a < aCount; a++) aList.Add(tu);
                byte[] chunk = mux.BuildFragment(aList, vList, syncVideoToAudioClock: false);
                ms.Write(chunk, 0, chunk.Length);
            }

            var val = Fmp4Muxer.ValidateFmp4(ms.ToArray());
            Assert(val.Ok, $"23.976 fps fMP4 invalid: {val.Error}");
            Assert(val.MvhdDurationMs == 9326610UL, $"Expected mvhd=9326610 ms, got {val.MvhdDurationMs}");
            Assert(val.MehdDurationMs == 9326610UL, $"Expected mvex/mehd=9326610 ms, got {val.MehdDurationMs}");
            Assert(val.VideoTimescale == 120000u, $"Expected video timescale 120000, got {val.VideoTimescale}");
            Assert(val.MaxAvDriftMs < 20.0, $"Expected MaxAvDriftMs < 20 ms, got {val.MaxAvDriftMs:F2} ms");

            // 4. Verify audio-clock-lock fallback rescues badly rounded 42 ms VFR frames (< 20 ms drift!)
            var muxVfr = new Fmp4Muxer(Fmp4Muxer.CreateMinimalTestVideoConfig(1000), 312, 640000);
            using var msVfr = new MemoryStream();
            byte[] initVfr = muxVfr.BuildInitSegment("Main", "5.1.2_VFR", 60.0);
            msVfr.Write(initVfr, 0, initVfr.Length);
            for (int frag = 0; frag < 6; frag++)
            {
                var vList = new List<Fmp4VideoSample>(240);
                for (int f = 0; f < 240; f++) vList.Add(new Fmp4VideoSample(idr, 42, 0, f == 0)); // intentionally drifted 42ms!
                var aList = new List<byte[]>(500);
                for (int a = 0; a < 500; a++) aList.Add(tu); // 10.000s exact
                byte[] chunk = muxVfr.BuildFragment(aList, vList, syncVideoToAudioClock: true);
                msVfr.Write(chunk, 0, chunk.Length);
            }
            var valVfr = Fmp4Muxer.ValidateFmp4(msVfr.ToArray());
            Assert(valVfr.Ok && valVfr.MaxAvDriftMs < 20.0, $"Audio-clock-lock must prevent VFR drift, got {valVfr.MaxAvDriftMs:F2} ms");
        }

        private static async Task TestStreamPrefixRange206()
        {
            // Spin up a tiny loopback origin serving a synthetic MKV with Range support
            var vidCfg = Fmp4Muxer.CreateMinimalTestVideoConfig();
            byte[] idr = Fmp4Muxer.GetMinimalTestVideoIdrSample();
            byte[] mkv = BuildSyntheticMkv("V_MPEG4/ISO/AVC", vidCfg.ConfigPayload, idr, "A_PCM/INT/LIT", 8, 48000, 16);

            var originListener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            originListener.Start();
            int originPort = ((IPEndPoint)originListener.LocalEndpoint).Port;
            using var originCts = new System.Threading.CancellationTokenSource();
            Task originTask = Task.Run(async () =>
            {
                while (!originCts.IsCancellationRequested)
                {
                    try
                    {
                        var accept = originListener.AcceptTcpClientAsync();
                        if (await Task.WhenAny(accept, Task.Delay(-1, originCts.Token)) != accept) break;
                        using var c = await accept;
                        using var ns = c.GetStream();
                        byte[] rbuf = new byte[2048];
                        int rn = await ns.ReadAsync(rbuf, 0, rbuf.Length, originCts.Token);
                        string reqTxt = Encoding.ASCII.GetString(rbuf, 0, Math.Max(0, rn));
                        bool isHead = reqTxt.StartsWith("HEAD ");
                        string resp = $"HTTP/1.1 200 OK\r\nContent-Type: video/x-matroska\r\nAccept-Ranges: bytes\r\nContent-Length: {mkv.Length}\r\nConnection: close\r\n\r\n";
                        byte[] rh = Encoding.ASCII.GetBytes(resp);
                        await ns.WriteAsync(rh, 0, rh.Length, originCts.Token);
                        if (!isHead) await ns.WriteAsync(mkv, 0, mkv.Length, originCts.Token);
                        await ns.FlushAsync(originCts.Token);
                    }
                    catch { break; }
                }
            });

            var opts = new OnDemandServerOptions
            {
                Host = "127.0.0.1",
                Port = 0,
                IdleTimeoutSec = 5,
                AllowOfflineSilenceStub = true
            };
            using var srv = new LocalHttpServer(opts);
            Task runTask = srv.RunAsync();
            for (int i = 0; i < 40 && srv.BoundPort == 0; i++) await Task.Delay(25);

            try
            {
                using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{srv.BoundPort}") };
                string encodedOrigin = Uri.EscapeDataString($"http://127.0.0.1:{originPort}/movie.mkv");
                using var req = new HttpRequestMessage(HttpMethod.Get, $"/stream.mp4?url={encodedOrigin}");
                req.Headers.Range = new RangeHeaderValue(0, 65535);
                var res = await client.SendAsync(req);
                Assert(res.StatusCode == HttpStatusCode.PartialContent, $"Range: bytes=0-65535 on /stream.mp4 must return 206, got {res.StatusCode}");
                byte[] prefix = await res.Content.ReadAsByteArrayAsync();
                Assert(prefix.Length > 200 && prefix.Length <= 65536, $"Expected valid prefix <= 65536 B, got {prefix.Length}");
                Assert(Encoding.ASCII.GetString(prefix, 4, 4) == "ftyp", "206 prefix must begin with ftyp box");

                // Also test bounded mid-file early-window probe (like Nuvio's Range: bytes=1048576-2097151, scaled to clip size)
                using var reqMid = new HttpRequestMessage(HttpMethod.Get, $"/stream.mp4?url={encodedOrigin}");
                reqMid.Headers.Range = new RangeHeaderValue(512, 2047);
                var resMid = await client.SendAsync(reqMid);
                Assert(resMid.StatusCode == HttpStatusCode.PartialContent, $"Mid-file early-window Range must return 206, got {resMid.StatusCode}");
                byte[] midSlice = await resMid.Content.ReadAsByteArrayAsync();
                Assert(midSlice.Length > 0 && midSlice.Length <= 1536, $"Unexpected mid-file slice len {midSlice.Length}");
                for (int i = 0; i < Math.Min(midSlice.Length, prefix.Length - 512); i++)
                    Assert(midSlice[i] == prefix[512 + i], $"Mid-file Range slice mismatch at byte {i}");
            }
            finally
            {
                srv.RequestStop();
                originCts.Cancel();
                originListener.Stop();
                await Task.WhenAny(runTask, Task.Delay(2000));
                await Task.WhenAny(originTask, Task.Delay(1000));
            }
        }

        private static async Task TestPauseResumeOverIdleTimeoutAndUpstreamDrop()
        {
            // Build a multi-fragment synthetic MKV (~250 KB) so TCP send buffers & upstream Range reconnect are exercised
            var vidCfg = Fmp4Muxer.CreateMinimalTestVideoConfig();
            byte[] idr = Fmp4Muxer.GetMinimalTestVideoIdrSample();
            byte[] mkv = BuildSyntheticMkv("V_MPEG4/ISO/AVC", vidCfg.ConfigPayload, idr, "A_PCM/INT/LIT", 8, 48000, 16, clusterCount: 25);
            int originHits = 0;
            var resumeGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var originListener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            originListener.Start();
            int originPort = ((IPEndPoint)originListener.LocalEndpoint).Port;
            using var originCts = new System.Threading.CancellationTokenSource();
            Task originTask = Task.Run(async () =>
            {
                while (!originCts.IsCancellationRequested)
                {
                    try
                    {
                        var accept = originListener.AcceptTcpClientAsync();
                        if (await Task.WhenAny(accept, Task.Delay(-1, originCts.Token)) != accept) break;
                        using var c = await accept;
                        using var ns = c.GetStream();
                        byte[] rbuf = new byte[2048];
                        int rn = await ns.ReadAsync(rbuf, 0, rbuf.Length, originCts.Token);
                        string reqTxt = Encoding.ASCII.GetString(rbuf, 0, Math.Max(0, rn));
                        int hit = System.Threading.Interlocked.Increment(ref originHits);
                        long rStart = 0;
                        bool hasRange = false;
                        foreach (string line in reqTxt.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                            {
                                int eq = line.IndexOf("bytes=", StringComparison.OrdinalIgnoreCase);
                                if (eq >= 0)
                                {
                                    string spec = line.Substring(eq + 6).Trim();
                                    int dash = spec.IndexOf('-');
                                    if (dash > 0 && long.TryParse(spec.Substring(0, dash), out long rs))
                                    {
                                        rStart = rs;
                                        hasRange = true;
                                    }
                                }
                            }
                        }

                        // Simulate an origin/CDN dropping the initial streaming GET (!hasRange) at 33% of the MKV,
                        // and holding the subsequent Range reconnect (rStart > 0) open until the paused TV resumes!
                        int avail = (int)Math.Max(0, mkv.Length - rStart);
                        bool isStreamingDrop = !hasRange;
                        bool isResumeReconnect = hasRange && rStart > 0;
                        int toSend = isStreamingDrop ? Math.Min(avail, mkv.Length / 3) : avail;
                        if (isResumeReconnect)
                            await Task.WhenAny(resumeGate.Task, Task.Delay(10000, originCts.Token));
                        string resp = hasRange
                            ? $"HTTP/1.1 206 Partial Content\r\nContent-Type: video/x-matroska\r\nAccept-Ranges: bytes\r\nContent-Range: bytes {rStart}-{mkv.Length - 1}/{mkv.Length}\r\nContent-Length: {avail}\r\nConnection: close\r\n\r\n"
                            : $"HTTP/1.1 200 OK\r\nContent-Type: video/x-matroska\r\nAccept-Ranges: bytes\r\nContent-Length: {mkv.Length}\r\nConnection: close\r\n\r\n";
                        byte[] rh = Encoding.ASCII.GetBytes(resp);
                        await ns.WriteAsync(rh, 0, rh.Length, originCts.Token);
                        if (toSend > 0) await ns.WriteAsync(mkv, (int)rStart, toSend, originCts.Token);
                        await ns.FlushAsync(originCts.Token);
                    }
                    catch { break; }
                }
            });

            // Short IdleTimeoutSec=2 so a 3.2s pause proves the helper stays alive while the paused client socket is open!
            var opts = new OnDemandServerOptions
            {
                Host = "127.0.0.1",
                Port = 0,
                IdleTimeoutSec = 2,
                AllowOfflineSilenceStub = true
            };
            using var srv = new LocalHttpServer(opts);
            Task runTask = srv.RunAsync();
            for (int i = 0; i < 40 && srv.BoundPort == 0; i++) await Task.Delay(25);

            try
            {
                using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{srv.BoundPort}"), Timeout = TimeSpan.FromSeconds(30) };
                string encodedOrigin = Uri.EscapeDataString($"http://127.0.0.1:{originPort}/paused_movie.mkv");
                using var res = await client.GetAsync($"/stream.mp4?url={encodedOrigin}", HttpCompletionOption.ResponseHeadersRead);
                Assert(res.StatusCode == HttpStatusCode.OK, $"Expected 200 OK, got {res.StatusCode}");
                using var bodyStream = await res.Content.ReadAsStreamAsync();

                using var fullOut = new MemoryStream();
                byte[] chunk = new byte[4096];
                // Read the initial init segment (>= 512 B from Hit 1), then PAUSE for 3.2 s (> IdleTimeoutSec=2!)
                // while Hit 2 (Range reconnect) is held open in-flight!
                while (fullOut.Length < 512)
                {
                    int n = await bodyStream.ReadAsync(chunk, 0, chunk.Length);
                    if (n <= 0) break;
                    fullOut.Write(chunk, 0, n);
                }
                Assert(fullOut.Length >= 256, "Expected initial init segment bytes before pause");

                // Simulate paused TV player: open socket, 0 reads for 3.2 s (> IdleTimeoutSec = 2 s)!
                await Task.Delay(3200);
                Assert(!runTask.IsCompleted, "Helper must NOT idle-exit while paused client socket is open");
                resumeGate.TrySetResult(true);

                // Resume reading all the way to EOF!
                while (true)
                {
                    int n = await bodyStream.ReadAsync(chunk, 0, chunk.Length);
                    if (n <= 0) break;
                    fullOut.Write(chunk, 0, n);
                }

                Assert(originHits >= 2, $"Expected ResumableHttpStream Range reconnect after origin drop, got {originHits} hit(s)");
                var val = Fmp4Muxer.ValidateFmp4(fullOut.ToArray());
                Assert(val.Ok && val.MoofCount >= 2 && val.AudioTemporalUnits >= 40,
                    $"Resumed fMP4 after pause+origin-drop must be valid, err={val.Error} moofs={val.MoofCount} tus={val.AudioTemporalUnits}");
            }
            finally
            {
                srv.RequestStop();
                originCts.Cancel();
                originListener.Stop();
                await Task.WhenAny(runTask, Task.Delay(2000));
                await Task.WhenAny(originTask, Task.Delay(1000));
            }
        }

        private static async Task TestLocalHttpServerOnDemand()
        {
            var opts = new OnDemandServerOptions
            {
                Host = "127.0.0.1",
                Port = 0, // ephemeral port
                IdleTimeoutSec = 2,
                BitrateKbps = 640,
                TestDurationSec = 6,
                IncludeTestVideo = true,
                AllowOfflineSilenceStub = true
            };

            using var srv = new LocalHttpServer(opts);
            Task runTask = srv.RunAsync();

            // Wait until bound
            for (int i = 0; i < 40 && srv.BoundPort == 0; i++) await Task.Delay(25);
            Assert(srv.BoundPort > 0, "Server must bind ephemeral port");

            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{srv.BoundPort}") };

            // 1. /internal/health
            var hRes = await client.GetAsync("/internal/health");
            Assert(hRes.StatusCode == HttpStatusCode.OK, "Health must return 200");
            string hText = await hRes.Content.ReadAsStringAsync();
            Assert(hText.Contains("\"ok\":true"), $"Unexpected health payload: {hText}");

            // 2. HEAD /test-512.mp4
            using var headReq = new HttpRequestMessage(HttpMethod.Head, "/test-512.mp4?duration=6");
            var headRes = await client.SendAsync(headReq);
            Assert(headRes.StatusCode == HttpStatusCode.OK, "HEAD must return 200");
            Assert(headRes.Content.Headers.ContentType?.MediaType == "video/mp4", "Content-Type must be video/mp4");
            Assert(headRes.Content.Headers.ContentLength > 1000, "Content-Length must be > 1000");

            // 3. Range 206 Partial Content
            using var rangeReq = new HttpRequestMessage(HttpMethod.Get, "/test-512.mp4?duration=6");
            rangeReq.Headers.Range = new RangeHeaderValue(0, 31);
            var rangeRes = await client.SendAsync(rangeReq);
            Assert(rangeRes.StatusCode == HttpStatusCode.PartialContent, $"Expected 206, got {rangeRes.StatusCode}");
            byte[] first32 = await rangeRes.Content.ReadAsByteArrayAsync();
            Assert(first32.Length == 32 && Encoding.ASCII.GetString(first32, 4, 4) == "ftyp", "Range 0-31 must be ftyp box");

            // 4. Full GET /test-512.mp4?duration=6
            byte[] fullClip = await client.GetByteArrayAsync("/test-512.mp4?duration=6");
            var val = Fmp4Muxer.ValidateFmp4(fullClip);
            Assert(val.Ok && val.AudioTemporalUnits == 300, $"HTTP /test-512.mp4 invalid: {val.Error}");

            // 5. Reject file:// URL on /stream.mp4
            var badRes = await client.GetAsync("/stream.mp4?url=file%3A%2F%2F%2Fetc%2Fpasswd");
            Assert(badRes.StatusCode == HttpStatusCode.BadRequest, $"file:// URL must return 400, got {badRes.StatusCode}");

            // 6. Idle auto-exit (on-demand 0 MB RAM guarantee!)
            Task completed = await Task.WhenAny(runTask, Task.Delay(5000));
            Assert(completed == runTask, "On-demand server MUST exit automatically after IdleTimeoutSec=2s with 0 active streams");
        }

        private static byte[] BuildSyntheticWav(int sampleRate, int channels, int bitsPerSample, int durationFrames, uint channelMask)
        {
            int bps = bitsPerSample / 8;
            uint dataBytes = (uint)(durationFrames * channels * bps);
            using var ms = new MemoryStream((int)(68 + dataBytes));
            using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
            bw.Write(Encoding.ASCII.GetBytes("RIFF"));
            bw.Write(60u + dataBytes);
            bw.Write(Encoding.ASCII.GetBytes("WAVE"));
            bw.Write(Encoding.ASCII.GetBytes("fmt "));
            bw.Write(40u);
            bw.Write((ushort)0xFFFE);
            bw.Write((ushort)channels);
            bw.Write((uint)sampleRate);
            bw.Write((uint)(sampleRate * channels * bps));
            bw.Write((ushort)(channels * bps));
            bw.Write((ushort)bitsPerSample);
            bw.Write((ushort)22);
            bw.Write((ushort)bitsPerSample);
            bw.Write(channelMask);
            bw.Write(new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 });
            bw.Write(Encoding.ASCII.GetBytes("data"));
            bw.Write(dataBytes);
            bw.Write(new byte[dataBytes]);
            return ms.ToArray();
        }

        private static byte[] BuildSyntheticMkv(
            string videoCodec, byte[] videoCodecPrivate, byte[] videoFrame,
            string audioCodec, int audioCh, int audioRate, int audioBitDepth,
            int clusterCount = 1)
        {
            byte[] EbmlElem(byte[] id, byte[] payload)
            {
                using var m = new MemoryStream();
                m.Write(id, 0, id.Length);
                int len = payload.Length;
                if (len < 127)
                {
                    m.WriteByte((byte)(0x80 | len));
                }
                else if (len < 16383)
                {
                    m.WriteByte((byte)(0x40 | (len >> 8)));
                    m.WriteByte((byte)(len & 0xFF));
                }
                else if (len < 2097151)
                {
                    m.WriteByte((byte)(0x20 | (len >> 16)));
                    m.WriteByte((byte)((len >> 8) & 0xFF));
                    m.WriteByte((byte)(len & 0xFF));
                }
                else
                {
                    m.WriteByte((byte)(0x10 | (len >> 24)));
                    m.WriteByte((byte)((len >> 16) & 0xFF));
                    m.WriteByte((byte)((len >> 8) & 0xFF));
                    m.WriteByte((byte)(len & 0xFF));
                }
                m.Write(payload, 0, payload.Length);
                return m.ToArray();
            }

            byte[] Concat(params byte[][] parts)
            {
                int total = parts.Sum(p => p.Length);
                byte[] res = new byte[total];
                int off = 0;
                foreach (var p in parts) { Buffer.BlockCopy(p, 0, res, off, p.Length); off += p.Length; }
                return res;
            }

            byte[] Float32BE(float v) { byte[] b = BitConverter.GetBytes(v); Array.Reverse(b); return b; }

            byte[] ebmlHdr = EbmlElem(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 },
                EbmlElem(new byte[] { 0x42, 0x82 }, Encoding.ASCII.GetBytes("matroska")));

            byte[] info = EbmlElem(new byte[] { 0x15, 0x49, 0xA9, 0x66 },
                EbmlElem(new byte[] { 0x2A, 0xD7, 0xB1 }, new byte[] { 0x0F, 0x42, 0x40 })); // 1_000_000 ns

            byte[] vTrack = EbmlElem(new byte[] { 0xAE }, Concat(
                EbmlElem(new byte[] { 0xD7 }, new byte[] { 1 }),
                EbmlElem(new byte[] { 0x83 }, new byte[] { 1 }),
                EbmlElem(new byte[] { 0x86 }, Encoding.ASCII.GetBytes(videoCodec)),
                EbmlElem(new byte[] { 0x63, 0xA2 }, videoCodecPrivate),
                EbmlElem(new byte[] { 0xE0 }, Concat(
                    EbmlElem(new byte[] { 0xB0 }, new byte[] { 0x02, 0x80 }), // 640
                    EbmlElem(new byte[] { 0xBA }, new byte[] { 0x01, 0x68 })  // 360
                ))
            ));

            byte[] aTrack = EbmlElem(new byte[] { 0xAE }, Concat(
                EbmlElem(new byte[] { 0xD7 }, new byte[] { 2 }),
                EbmlElem(new byte[] { 0x83 }, new byte[] { 2 }),
                EbmlElem(new byte[] { 0x86 }, Encoding.ASCII.GetBytes(audioCodec)),
                EbmlElem(new byte[] { 0xE1 }, Concat(
                    EbmlElem(new byte[] { 0xB5 }, Float32BE(audioRate)),
                    EbmlElem(new byte[] { 0x9F }, new byte[] { (byte)audioCh }),
                    EbmlElem(new byte[] { 0x62, 0x64 }, new byte[] { (byte)audioBitDepth })
                ))
            ));

            byte[] tracks = EbmlElem(new byte[] { 0x16, 0x54, 0xAE, 0x6B }, Concat(vTrack, aTrack));

            byte[] MakeSimpleBlock(byte trackNum, short relTs, bool keyframe, byte[] payload)
            {
                byte[] blk = new byte[4 + payload.Length];
                blk[0] = (byte)(0x80 | trackNum);
                blk[1] = (byte)(relTs >> 8);
                blk[2] = (byte)(relTs & 0xFF);
                blk[3] = keyframe ? (byte)0x80 : (byte)0x00;
                Buffer.BlockCopy(payload, 0, blk, 4, payload.Length);
                return EbmlElem(new byte[] { 0xA3 }, blk);
            }

            // 960 samples * 8 ch * 2 B = 15360 B per audio block
            byte[] pcmFrame = new byte[960 * audioCh * (audioBitDepth / 8)];
            var segParts = new List<byte[]> { info, tracks };
            for (int c = 0; c < Math.Max(1, clusterCount); c++)
            {
                ushort cTs = (ushort)(c * 80);
                segParts.Add(EbmlElem(new byte[] { 0x1F, 0x43, 0xB6, 0x75 }, Concat(
                    EbmlElem(new byte[] { 0xE7 }, new byte[] { (byte)(cTs >> 8), (byte)(cTs & 0xFF) }),
                    MakeSimpleBlock(1, 0, true, videoFrame),
                    MakeSimpleBlock(2, 0, true, pcmFrame),
                    MakeSimpleBlock(1, 40, true, videoFrame),
                    MakeSimpleBlock(2, 20, true, pcmFrame)
                )));
            }

            byte[] seg = EbmlElem(new byte[] { 0x18, 0x53, 0x80, 0x67 }, Concat(segParts.ToArray()));
            return Concat(ebmlHdr, seg);
        }

        private static void TestSpatialShmSidecarProtocol()
        {
            using var enc = new OfflineSilenceOpus512Encoder(640000);
            using var sidecar = new SpatialShmSidecar(enc, 640, "elevate-surrounds");
            byte[] shm = new byte[SpatialShmProtocol.TotalSize];
            SpatialShmProtocol.InitializeHeader(shm, 1234, 640, "elevate-surrounds", enc.PreSkipSamples, sidecar.IacbBytes);

            Assert(BitConverter.ToUInt32(shm, SpatialShmProtocol.OFF_MAGIC) == SpatialShmProtocol.MagicValue, "SHM magic");
            Assert(BitConverter.ToUInt32(shm, SpatialShmProtocol.OFF_SIDECAR_READY) == 1u, "Sidecar ready flag");
            Assert(BitConverter.ToInt32(shm, SpatialShmProtocol.OFF_BC_GET_RES_RET) == -1, "Initial getResourceRet must be -1");
            Assert(BitConverter.ToInt32(shm, SpatialShmProtocol.OFF_BC_CAPS_PUSH_RET) == -1, "Initial capsPushRet must be -1");
            Assert(BitConverter.ToInt32(shm, SpatialShmProtocol.OFF_BC_LAST_PUSH_FLOW) == int.MaxValue, "Initial lastPushFlow must be int.MaxValue");
            uint iacbLen = BitConverter.ToUInt32(shm, SpatialShmProtocol.OFF_IACB_LEN);
            Assert(iacbLen >= 40 && iacbLen <= SpatialShmProtocol.MAX_IACB_BYTES, $"iacbLen={iacbLen}");

            // Simulate TrueHD 40-sample (0.833 ms) 8ch S16LE chunks: 24 chunks = 960 samples = 1 IAMF Temporal Unit!
            int totalTus = 0;
            ulong lastPts = ulong.MaxValue;
            ulong basePts = 1_000_000_000UL; // 1.0 s
            for (int c = 0; c < 48; c++)
            {
                int pcmBytes = 40 * 8 * 2; // 640 B
                Array.Clear(shm, SpatialShmProtocol.OFF_REQ_BUF, pcmBytes);
                BitConverter.TryWriteBytes(shm.AsSpan(SpatialShmProtocol.OFF_IN_RATE, 4), 48000u);
                BitConverter.TryWriteBytes(shm.AsSpan(SpatialShmProtocol.OFF_IN_CHANNELS, 4), 8u);
                BitConverter.TryWriteBytes(shm.AsSpan(SpatialShmProtocol.OFF_REQ_PCM_BYTES, 4), (uint)pcmBytes);
                BitConverter.TryWriteBytes(shm.AsSpan(SpatialShmProtocol.OFF_REQ_FLAGS, 4), SpatialShmProtocol.FLAG_HAS_PTS);
                ulong pts = basePts + (ulong)c * 833_333UL;
                BitConverter.TryWriteBytes(shm.AsSpan(SpatialShmProtocol.OFF_REQ_PTS_NS, 8), pts);

                int n = sidecar.ProcessSingleRequest(shm);
                if (n > 0)
                {
                    int off = SpatialShmProtocol.OFF_RESP_BUF;
                    for (int i = 0; i < n; i++)
                    {
                        ulong rPts = BitConverter.ToUInt64(shm, off + SpatialShmProtocol.REC_OFF_PTS_NS);
                        ulong rDur = BitConverter.ToUInt64(shm, off + SpatialShmProtocol.REC_OFF_DUR_NS);
                        uint rLen = BitConverter.ToUInt32(shm, off + SpatialShmProtocol.REC_OFF_LEN);
                        Assert(rDur == SpatialShmProtocol.IAMF_FRAME_DUR_NS, $"Expected 20ms dur, got {rDur}");
                        Assert(rLen >= 10, $"TU too small: {rLen}");
                        ReadOnlySpan<byte> tuSpan = shm.AsSpan(off + SpatialShmProtocol.REC_HDR_SIZE, (int)rLen);
                        byte[] descObus = sidecar.DescriptorObusBytes;
                        Assert(descObus.Length == 126, $"Expected 126B raw Descriptor OBUs, got {descObus.Length}");
                        // EVERY TU (TU #0..N) MUST prepend the 4 raw Descriptor OBUs (starting with OBU_IA_SEQUENCE_HEADER 0xF8 0x06,
                        // NO 0x01 0x7E iacb prefix) followed by OBU_IA_TEMPORAL_DELIMITER (0x20 0x00) + OBU_IA_AUDIO_FRAME_ID0 (0x30).
                        Assert(tuSpan.Length > descObus.Length + 2, $"TU #{totalTus} too short for in-band descriptors: {tuSpan.Length}");
                        Assert(tuSpan[0] == 0xF8 && tuSpan[1] == 0x06, $"TU #{totalTus} must start with raw OBU_IA_SEQUENCE_HEADER (0xF8 0x06), got 0x{tuSpan[0]:x2} 0x{tuSpan[1]:x2}");
                        Assert(tuSpan.Slice(0, descObus.Length).SequenceEqual(descObus), $"TU #{totalTus} prefix must match raw Descriptor OBUs verbatim");
                        Assert(tuSpan[descObus.Length] == 0x20 && tuSpan[descObus.Length + 1] == 0x00, $"TU #{totalTus} must emit OBU_IA_TEMPORAL_DELIMITER (0x20 0x00) after descriptors");
                        Assert((tuSpan[descObus.Length + 2] & 0xF8) == 0x30, $"TU #{totalTus} must emit ID0 OBU 0x30 after TD, got 0x{tuSpan[descObus.Length + 2]:x2}");
                        if (lastPts != ulong.MaxValue)
                            Assert(rPts == lastPts + SpatialShmProtocol.IAMF_FRAME_DUR_NS, $"Monotonic 20ms PTS broken: {lastPts} -> {rPts}");
                        else
                            Assert(rPts == basePts, $"First TU PTS should match basePts: {rPts} vs {basePts}");
                        lastPts = rPts;
                        totalTus++;
                        off += SpatialShmProtocol.REC_HDR_SIZE + SpatialShmProtocol.Align4((int)rLen);
                    }
                }
            }
            Assert(totalTus == 2, $"48 x 40 = 1920 samples should produce exactly 2 TUs, got {totalTus}");

            // Simulate seek (FlushGen++ + new PTS = 120s + 1024-sample DTS 5.1 chunks)
            BitConverter.TryWriteBytes(shm.AsSpan(SpatialShmProtocol.OFF_FLUSH_GEN, 4), 1u);
            BitConverter.TryWriteBytes(shm.AsSpan(SpatialShmProtocol.OFF_IN_CHANNELS, 4), 6u);
            int dtsBytes = 1024 * 6 * 2;
            Array.Clear(shm, SpatialShmProtocol.OFF_REQ_BUF, dtsBytes);
            BitConverter.TryWriteBytes(shm.AsSpan(SpatialShmProtocol.OFF_REQ_PCM_BYTES, 4), (uint)dtsBytes);
            BitConverter.TryWriteBytes(shm.AsSpan(SpatialShmProtocol.OFF_REQ_PTS_NS, 8), 120_000_000_000UL);
            int afterSeek = sidecar.ProcessSingleRequest(shm);
            Assert(afterSeek == 1, $"1024-sample DTS frame after seek should emit 1 TU, got {afterSeek}");
            ulong seekPts = BitConverter.ToUInt64(shm, SpatialShmProtocol.OFF_RESP_BUF + SpatialShmProtocol.REC_OFF_PTS_NS);
            Assert(seekPts == 120_000_000_000UL, $"Post-seek PTS mismatch: {seekPts}");
            uint seekLen = BitConverter.ToUInt32(shm, SpatialShmProtocol.OFF_RESP_BUF + SpatialShmProtocol.REC_OFF_LEN);
            ReadOnlySpan<byte> seekTu = shm.AsSpan(SpatialShmProtocol.OFF_RESP_BUF + SpatialShmProtocol.REC_HDR_SIZE, (int)seekLen);
            Assert(seekTu.Slice(0, 126).SequenceEqual(sidecar.DescriptorObusBytes), "Post-FlushGen seek TU #0 MUST re-emit 126B raw Descriptor OBUs");
            Assert(seekTu[126] == 0x20 && seekTu[127] == 0x00 && (seekTu[128] & 0xF8) == 0x30, "Post-FlushGen seek TU #0 must follow descriptors with TD + ID0");

            // Next TU in same FlushGen=1 MUST ALSO prepend 126B raw Descriptor OBUs + TD + ID0
            BitConverter.TryWriteBytes(shm.AsSpan(SpatialShmProtocol.OFF_REQ_PTS_NS, 8), 120_021_333_333UL);
            int afterSeek2 = sidecar.ProcessSingleRequest(shm);
            Assert(afterSeek2 == 1, $"Second 1024-sample DTS frame should emit 1 TU, got {afterSeek2}");
            uint seekLen2 = BitConverter.ToUInt32(shm, SpatialShmProtocol.OFF_RESP_BUF + SpatialShmProtocol.REC_OFF_LEN);
            ReadOnlySpan<byte> seekTu2 = shm.AsSpan(SpatialShmProtocol.OFF_RESP_BUF + SpatialShmProtocol.REC_HDR_SIZE, (int)seekLen2);
            Assert(seekTu2.Slice(0, 126).SequenceEqual(sidecar.DescriptorObusBytes), "Post-FlushGen TU #1 MUST ALSO emit 126B raw Descriptor OBUs");
            Assert(seekTu2[126] == 0x20 && seekTu2[127] == 0x00 && (seekTu2[128] & 0xF8) == 0x30, "Post-FlushGen TU #1 must follow descriptors with TD + ID0");

            // Simulate new stream (StreamGen++ -> BOTH TU #0 and TU #1 MUST emit 126B raw Descriptor OBUs + TD + ID0)
            BitConverter.TryWriteBytes(shm.AsSpan(SpatialShmProtocol.OFF_STREAM_GEN, 4), 1u);
            BitConverter.TryWriteBytes(shm.AsSpan(SpatialShmProtocol.OFF_REQ_PTS_NS, 8), 0UL);
            int afterStream = sidecar.ProcessSingleRequest(shm);
            Assert(afterStream == 1, $"First frame after StreamGen++ should emit 1 TU, got {afterStream}");
            uint streamLen = BitConverter.ToUInt32(shm, SpatialShmProtocol.OFF_RESP_BUF + SpatialShmProtocol.REC_OFF_LEN);
            ReadOnlySpan<byte> streamTu = shm.AsSpan(SpatialShmProtocol.OFF_RESP_BUF + SpatialShmProtocol.REC_HDR_SIZE, (int)streamLen);
            Assert(streamTu.Slice(0, 126).SequenceEqual(sidecar.DescriptorObusBytes), "Post-StreamGen TU #0 MUST emit 126B raw Descriptor OBUs");
            Assert(streamTu[126] == 0x20 && streamTu[127] == 0x00 && (streamTu[128] & 0xF8) == 0x30, "Post-StreamGen TU #0 must follow descriptors with TD + ID0");

            BitConverter.TryWriteBytes(shm.AsSpan(SpatialShmProtocol.OFF_REQ_PTS_NS, 8), 21_333_333UL);
            int afterStream2 = sidecar.ProcessSingleRequest(shm);
            Assert(afterStream2 == 1, $"Second frame after StreamGen++ should emit 1 TU, got {afterStream2}");
            uint streamLen2 = BitConverter.ToUInt32(shm, SpatialShmProtocol.OFF_RESP_BUF + SpatialShmProtocol.REC_OFF_LEN);
            ReadOnlySpan<byte> streamTu2 = shm.AsSpan(SpatialShmProtocol.OFF_RESP_BUF + SpatialShmProtocol.REC_HDR_SIZE, (int)streamLen2);
            Assert(streamTu2.Slice(0, 126).SequenceEqual(sidecar.DescriptorObusBytes), "Post-StreamGen TU #1 MUST ALSO emit 126B raw Descriptor OBUs");
            Assert(streamTu2[126] == 0x20 && streamTu2[127] == 0x00 && (streamTu2[128] & 0xF8) == 0x30, "Post-StreamGen TU #1 must follow descriptors with TD + ID0");
        }

        private static void TestIamfElementaryStreamInBandDescriptors()
        {
            using var enc = new OfflineSilenceOpus512Encoder(640000);
            short[] pcm = new short[Iamf512Builder.SamplesPerFrame * 8];
            byte[][] subs = enc.EncodeFrame512(pcm);
            byte[] desc = Iamf512Builder.BuildDualLayout512DescriptorObus((ushort)enc.PreSkipSamples);
            byte[] iacb = Iamf512Builder.BuildIacbPayload((ushort)enc.PreSkipSamples);

            // 1. Verify raw Descriptor OBUs vs ISOBMFF iacb (exact 2-byte 0x01 0x7E difference)
            Assert(desc.Length == 126, $"Expected 126B Descriptor OBUs, got {desc.Length}");
            Assert(iacb.Length == 128 && iacb[0] == 0x01 && iacb[1] == 0x7E, $"Expected 128B iacb starting with 0x01 0x7E, got len={iacb.Length} [0]=0x{iacb[0]:x2} [1]=0x{iacb[1]:x2}");
            Assert(iacb.AsSpan(2).SequenceEqual(desc), "Raw Descriptor OBUs must equal iacb[2..]");

            // 2. Parse every OBU in PackTemporalUnitForElementaryStream(subs, desc, includeTemporalDelimiter: true)
            byte[] tuWithDesc = Iamf512Builder.PackTemporalUnitForElementaryStream(subs, desc, includeTemporalDelimiter: true);
            byte[] tuIso = Iamf512Builder.PackTemporalUnitForIsobmff(subs);
            Assert(tuWithDesc.Length == desc.Length + 2 + tuIso.Length, $"Expected exact length desc+2+iso ({desc.Length + 2 + tuIso.Length}), got {tuWithDesc.Length}");

            var obuTypes = new List<byte>();
            int pos = 0;
            while (pos < tuWithDesc.Length)
            {
                byte hdr = tuWithDesc[pos++];
                byte type = (byte)((hdr >> 3) & 0x1F);
                Assert((hdr & 0x07) == 0, $"Unexpected OBU flag bits in hdr 0x{hdr:x2}");
                Assert(Iamf512Builder.TryDecodeLeb128(tuWithDesc, ref pos, out uint sz), $"Bad LEB128 at pos {pos}");
                Assert(pos + (int)sz <= tuWithDesc.Length, $"Truncated OBU type={type} sz={sz}");
                obuTypes.Add(type);
                pos += (int)sz;
            }
            Assert(pos == tuWithDesc.Length, "Must consume exact TU length");
            byte[] expectedTypes = { 31, 0, 1, 2, 4, 6, 7, 8, 9, 10 };
            Assert(obuTypes.SequenceEqual(expectedTypes), $"Expected OBU sequence [31,0,1,2,4,6,7,8,9,10], got [{string.Join(",", obuTypes)}]");

            // 3. Edge cases: null prefix, empty prefix, includeTemporalDelimiter=false, invalid substreams
            byte[] tuNoDesc = Iamf512Builder.PackTemporalUnitForElementaryStream(subs, null, includeTemporalDelimiter: true);
            byte[] tuEmptyDesc = Iamf512Builder.PackTemporalUnitForElementaryStream(subs, Array.Empty<byte>(), includeTemporalDelimiter: true);
            Assert(tuNoDesc.SequenceEqual(tuEmptyDesc), "null and empty descriptor prefix must produce identical output");
            Assert(tuNoDesc.Length == 2 + tuIso.Length && tuNoDesc[0] == 0x20 && tuNoDesc[1] == 0x00, "No-descriptor TU must start with 0x20 0x00");
            Assert(tuNoDesc.AsSpan(2).SequenceEqual(tuIso), "No-descriptor TU audio frame OBUs must match PackTemporalUnitForIsobmff");

            byte[] tuNoTd = Iamf512Builder.PackTemporalUnitForElementaryStream(subs, null, includeTemporalDelimiter: false);
            Assert(tuNoTd.SequenceEqual(tuIso), "No-descriptor + no-TD must match PackTemporalUnitForIsobmff verbatim");

            bool threwBadCount = false;
            try { Iamf512Builder.PackTemporalUnitForElementaryStream(new byte[4][], desc); } catch (ArgumentException) { threwBadCount = true; }
            Assert(threwBadCount, "Wrong substream count must throw ArgumentException");

            bool threwEmptySub = false;
            try { Iamf512Builder.PackTemporalUnitForElementaryStream(new[] { subs[0], Array.Empty<byte>(), subs[2], subs[3], subs[4] }, desc); } catch (ArgumentException) { threwEmptySub = true; }
            Assert(threwEmptySub, "Empty substream must throw ArgumentException");

            // 4. End-to-end SpatialShmSidecar -> concatenated .iamf elementary stream validated by FFmpeg -f iamf (if ffmpeg/ffprobe present)
            // Use realistic 640 kbps (320 B/substream) RFC 6716 padded Opus packets matching S95H libopus TU sizes (~1747 B EVERY TU).
            using var realSizeEnc = new RealisticSizeOpus512StubEncoder();
            using var sidecar = new SpatialShmSidecar(realSizeEnc, 640, "direct");
            byte[] shm = new byte[SpatialShmProtocol.TotalSize];
            SpatialShmProtocol.InitializeHeader(shm, 4321, 640, "direct", realSizeEnc.PreSkipSamples, sidecar.IacbBytes);
            using var iamfMs = new MemoryStream();
            int emittedTus = 0;
            uint firstTuLen = 0, secondTuLen = 0;
            int oneFrameBytes = 960 * 8 * 2;
            Array.Clear(shm, SpatialShmProtocol.OFF_REQ_BUF, oneFrameBytes);
            BitConverter.TryWriteBytes(shm.AsSpan(SpatialShmProtocol.OFF_STREAM_GEN, 4), 1u);
            BitConverter.TryWriteBytes(shm.AsSpan(SpatialShmProtocol.OFF_IN_RATE, 4), 48000u);
            BitConverter.TryWriteBytes(shm.AsSpan(SpatialShmProtocol.OFF_IN_CHANNELS, 4), 8u);
            BitConverter.TryWriteBytes(shm.AsSpan(SpatialShmProtocol.OFF_REQ_PCM_BYTES, 4), (uint)oneFrameBytes);
            BitConverter.TryWriteBytes(shm.AsSpan(SpatialShmProtocol.OFF_REQ_FLAGS, 4), SpatialShmProtocol.FLAG_HAS_PTS);
            for (int f = 0; f < 10; f++)
            {
                BitConverter.TryWriteBytes(shm.AsSpan(SpatialShmProtocol.OFF_REQ_PTS_NS, 8), (ulong)f * SpatialShmProtocol.IAMF_FRAME_DUR_NS);
                int n = sidecar.ProcessSingleRequest(shm);
                Assert(n == 1, $"Expected 1 TU for frame {f}, got {n}");
                uint len = BitConverter.ToUInt32(shm, SpatialShmProtocol.OFF_RESP_BUF + SpatialShmProtocol.REC_OFF_LEN);
                ReadOnlySpan<byte> curTu = shm.AsSpan(SpatialShmProtocol.OFF_RESP_BUF + SpatialShmProtocol.REC_HDR_SIZE, (int)len);
                Assert(curTu.Length > desc.Length + 2, $"Frame {f} TU too short: {curTu.Length}");
                Assert(curTu.Slice(0, desc.Length).SequenceEqual(desc), $"Frame {f} TU must start with exact 126B raw Descriptor OBUs");
                Assert(curTu[desc.Length] == 0x20 && curTu[desc.Length + 1] == 0x00, $"Frame {f} TU must emit TD 0x20 0x00 after descriptors");
                Assert((curTu[desc.Length + 2] & 0xF8) == 0x30, $"Frame {f} TU must emit ID0 OBU 0x30 after TD");
                if (f == 0) firstTuLen = len;
                if (f == 1) secondTuLen = len;
                iamfMs.Write(shm, SpatialShmProtocol.OFF_RESP_BUF + SpatialShmProtocol.REC_HDR_SIZE, (int)len);
                emittedTus++;
            }
            Assert(emittedTus == 10, "Expected 10 TUs in IAMF ES");
            Assert(firstTuLen == secondTuLen, $"Every TU must carry identical 126B descriptors: TU #0={firstTuLen} vs TU #1={secondTuLen}");
            Assert(firstTuLen >= 1700 && firstTuLen <= 1800, $"Expected Run-7-like ~1743 B TU at 640kbps, got {firstTuLen}");

            string tmpIamf = Path.Combine(Path.GetTempPath(), $"vsb_es_{Guid.NewGuid():N}.iamf");
            try
            {
                File.WriteAllBytes(tmpIamf, iamfMs.ToArray());
                var probe = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "ffprobe",
                    Arguments = $"-hide_banner -v error -f iamf -print_format json -show_streams -show_stream_groups \"{tmpIamf}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                using var p1 = System.Diagnostics.Process.Start(probe);
                if (p1 != null)
                {
                    string stdout = p1.StandardOutput.ReadToEnd();
                    string stderr = p1.StandardError.ReadToEnd();
                    p1.WaitForExit(10000);
                    Assert(p1.ExitCode == 0, $"ffprobe -f iamf failed (rc={p1.ExitCode}): {stderr}");
                    Assert(stdout.Contains("\"codec_name\": \"opus\"") && stdout.Contains("IAMF Mix Presentation") && stdout.Contains("5.1.2") && stdout.Contains("stereo"),
                        $"ffprobe -f iamf did not detect dual-layout 5.1.2 Opus IAMF ES: {stdout}");
                }
                var dec = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "ffmpeg",
                    Arguments = $"-hide_banner -v error -f iamf -i \"{tmpIamf}\" -filter_complex \"[0:a:0][0:a:1][0:a:2][0:a:3][0:a:4]amerge=inputs=5[a]\" -map \"[a]\" -f null -",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                using var p2 = System.Diagnostics.Process.Start(dec);
                if (p2 != null)
                {
                    string stderr2 = p2.StandardError.ReadToEnd();
                    p2.WaitForExit(10000);
                    Assert(p2.ExitCode == 0 && string.IsNullOrWhiteSpace(stderr2), $"ffmpeg -f iamf decode failed (rc={p2.ExitCode}): {stderr2}");
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Console.WriteLine("  (ffmpeg/ffprobe not in PATH, skipped external -f iamf decode check)");
            }
            finally
            {
                if (File.Exists(tmpIamf)) File.Delete(tmpIamf);
            }
        }

        private static void TestThumb2EmitterRoundTrip()
        {
            byte[] b16 = Thumb2Emitter.EncodeB16(0x083d5cu, 0x083ceeu);
            Assert(Thumb2Emitter.TryDecodeB16(b16, 0, 0x083d5cu, out uint t16) && t16 == 0x083ceeu, "B16 round-trip");

            byte[] bccw = Thumb2Emitter.EncodeBccW(0x139480u, 0x139580u, Thumb2Emitter.COND_NE);
            Assert(Thumb2Emitter.TryDecodeBccW(bccw, 0, 0x139480u, out uint c, out uint tbcc) && c == Thumb2Emitter.COND_NE && tbcc == 0x139580u, "Bcc.W round-trip");

            byte[] bl = Thumb2Emitter.EncodeBL(0x0c5f7eu, 0x0dd500u);
            Assert(Thumb2Emitter.TryDecodeBL(bl, 0, 0x0c5f7eu, out uint tbl) && tbl == 0x0dd500u, "BL round-trip");

            byte[] blx = Thumb2Emitter.EncodeBLX(0x0b85a4u, 0x022888u);
            Assert(Thumb2Emitter.TryDecodeBLX(blx, 0, 0x0b85a4u, out uint tblx) && tblx == 0x022888u, "BLX round-trip");

            byte[] bcc16 = Thumb2Emitter.EncodeBcc16(0x0b8590u, 0x0b85c6u, Thumb2Emitter.COND_NE);
            Assert(Thumb2Emitter.TryDecodeBcc16(bcc16, 0, 0x0b8590u, out uint c16, out uint tb16) && c16 == Thumb2Emitter.COND_NE && tb16 == 0x0b85c6u, "Bcc16 round-trip");
        }

        private static void TestS95hSystemWidePatchAndRestoreOffline()
        {
            string mmfPath = @"E:\tmp\s95h-issue1\rootfs\usr\lib\libmmfplayer.so.0.0.0";
            string ffPath  = @"E:\tmp\s95h-issue1\rootfs\usr\lib\gstreamer-1.0\libgstffmpeg.so";
            if (!File.Exists(mmfPath) || !File.Exists(ffPath))
            {
                Console.WriteLine("  (skipped real S95H binary test: local dump not present)");
                return;
            }

            byte[] mmfStock = File.ReadAllBytes(mmfPath);
            byte[] ffStock  = File.ReadAllBytes(ffPath);
            var plan = SystemWidePatcher.DiscoverFromBuffers(mmfStock, ffStock, mmfPath, ffPath, SystemWidePatcher.ARCH_PHASE2B);
            Assert(plan.Ok && !plan.OtaBlocked, $"DiscoverFromBuffers failed: {plan.Error}");
            Assert(plan.FirmwareId == "s95h-tizen9-0090", $"FirmwareId={plan.FirmwareId}");
            Assert(plan.DiscoveryMode == "verified-baseline", $"DiscoveryMode={plan.DiscoveryMode}");
            Assert(plan.FfPatches.Count == 3, $"FfPatches={plan.FfPatches.Count}");
            Assert(plan.MmfPatches.Count == 7, $"MmfPatches={plan.MmfPatches.Count}");
            Assert(plan.CaveFileOffset == SystemWidePatcher.CAVE_DEFAULT_OFFSET, $"CaveOff=0x{plan.CaveFileOffset:x}");
            Assert(plan.CaveMaxBytes == 2888u, $"CaveMax={plan.CaveMaxBytes}");
            Assert(plan.GetResourceFileOffset == 0x08956Cu, $"GetResourceOff=0x{plan.GetResourceFileOffset:x} (expected 0x08956c)");
            Assert(SystemWidePatcher.ExpectedPatchCountForProfile(plan, "full") == 10, "full=10");
            Assert(SystemWidePatcher.ExpectedPatchCountForProfile(plan, "mmf-only") == 7, "mmf-only=7");
            Assert(SystemWidePatcher.ExpectedPatchCountForProfile(plan, "ff-only") == 3, "ff-only=3");
            Assert(SystemWidePatcher.ExpectedPatchCountForProfile(plan, "mmf-no-autoplug") == 9, "mmf-no-autoplug=9");

            // Regression guard for Run 2 crash: verify mmf_autoplug_truehd_noini calls EXACT strstr@plt (0x022888, NOT 0x022870!)
            var apSite = plan.MmfPatches.First(p => p.Label == "mmf_autoplug_truehd_noini");
            bool foundExactBlx = false;
            for (uint off = 0; off + 4u <= (uint)apSite.Replacement.Length; off += 2u)
            {
                if (Thumb2Emitter.TryDecodeBLX(apSite.Replacement, off, apSite.FileOffset + off, out uint blxTgt))
                {
                    Assert(blxTgt == 0x022888u, $"mmf_autoplug blx target MUST be exact strstr@plt 0x022888, got 0x{blxTgt:x8}");
                    foundExactBlx = true;
                }
            }
            Assert(foundExactBlx, "mmf_autoplug_truehd_noini must contain verified blx 0x022888");

            // Build SpatialCave with synthetic runtime base + symbol VAs
            var fakeSyms = new Dictionary<string, uint>(StringComparer.Ordinal);
            uint symAddr = 0xB6001001u;
            foreach (string s in SystemWidePatcher.RequiredRuntimeSymbols)
            {
                fakeSyms[s] = symAddr;
                symAddr += 0x100u;
            }
            byte[] iacb = Iamf512Builder.BuildIacbPayload(312);
            var cave = SystemWidePatcher.BuildSpatialCave(plan, 0xA0000000u, fakeSyms, iacb, enabled: true, interceptAllSw: false);
            Assert(cave.TotalBytes > 800 && cave.TotalBytes <= (int)plan.CaveMaxBytes, $"Cave size out of expected bounds: {cave.TotalBytes} / {plan.CaveMaxBytes}");
            // Verify entire cave stays strictly inside single 4 KiB page 0x139000..0x139fff!
            Assert((cave.CaveFileOffset >> 12) == ((cave.CaveFileOffset + (uint)cave.TotalBytes - 1u) >> 12), "Cave must fit inside a single 4 KiB r-xp page");
            // Verify HDR_FN_GET_RESOURCE & HDR_SRC_PROBE_FN_VA + zero-overlap tightly packed string table
            Assert(BitConverter.ToUInt32(cave.CaveBytes, SystemWidePatcher.HDR_FN_GET_RESOURCE) == ((0xA0000000u + 0x08956Cu) | 1u), "HDR_FN_GET_RESOURCE VA mismatch");
            Assert(BitConverter.ToUInt32(cave.CaveBytes, SystemWidePatcher.HDR_SRC_PROBE_FN_VA) == ((0xA0000000u + cave.SrcProbeOffset) | 1u), "HDR_SRC_PROBE_FN_VA mismatch");
            string ReadCaveStr(int off)
            {
                int end = Array.IndexOf(cave.CaveBytes, (byte)0, off);
                return end > off ? Encoding.ASCII.GetString(cave.CaveBytes, off, end - off) : "";
            }
            Assert(ReadCaveStr(SystemWidePatcher.STR_IDENTITY) == "identity", "STR_IDENTITY");
            Assert(ReadCaveStr(SystemWidePatcher.STR_TAP_NAME) == "spatial-bridge-tap", "STR_TAP_NAME");
            Assert(ReadCaveStr(SystemWidePatcher.STR_OMX_DEC) == "omx_audiodec", "STR_OMX_DEC");
            Assert(ReadCaveStr(SystemWidePatcher.STR_OMX_NAME) == "spatial-iamf-dec", "STR_OMX_NAME");
            Assert(ReadCaveStr(SystemWidePatcher.STR_SINK) == "sink", "STR_SINK");
            Assert(ReadCaveStr(SystemWidePatcher.STR_SRC) == "src", "STR_SRC");
            Assert(ReadCaveStr(SystemWidePatcher.STR_SHM_PATH) == SpatialShmProtocol.DefaultShmPath, "STR_SHM_PATH");
            Assert(ReadCaveStr(SystemWidePatcher.STR_IAMF_MIME) == "audio/x-iamf", "STR_IAMF_MIME");
            Assert(ReadCaveStr(SystemWidePatcher.STR_RATE) == "rate", "STR_RATE");
            Assert(ReadCaveStr(SystemWidePatcher.STR_CHANNELS) == "channels", "STR_CHANNELS");
            Assert(ReadCaveStr(SystemWidePatcher.STR_CODEC_DATA) == "codec_data", "STR_CODEC_DATA");
            Assert(ReadCaveStr(SystemWidePatcher.STR_FFDEC_TRUEHD) == "ffdec_truehd", "STR_FFDEC_TRUEHD");
            Assert(ReadCaveStr(SystemWidePatcher.STR_FFDEC_DCA) == "ffdec_dca", "STR_FFDEC_DCA");
            Assert(ReadCaveStr(SystemWidePatcher.STR_RAW_CAPS).StartsWith("audio/x-raw, format=(string)S16LE", StringComparison.Ordinal) && ReadCaveStr(SystemWidePatcher.STR_RAW_CAPS).EndsWith("channels=(int)[1,8]", StringComparison.Ordinal), "STR_RAW_CAPS");
            Assert(ReadCaveStr(SystemWidePatcher.STR_IAMF_CODEC_ID) == "iamf-codec-id", "STR_IAMF_CODEC_ID");
            Assert(ReadCaveStr(SystemWidePatcher.STR_OPUS) == "opus", "STR_OPUS");

            // Optional dump for Capstone instruction-by-instruction verification of cave + ALL 10 Phase 2b patch sites!
            if (Environment.GetEnvironmentVariable("SPATIAL_DUMP_CAVE") == "1")
            {
                Directory.CreateDirectory(@"E:\tmp\s95h-phase2");
                var apPatch = plan.MmfPatches.First(p => p.Label == "mmf_autoplug_truehd_noini");
                string json = System.Text.Json.JsonSerializer.Serialize(new
                {
                    arch = "phase2b",
                    caveBaseVa = 0xA0000000u + cave.CaveFileOffset,
                    codeStartVa = 0xA0000000u + cave.CaveFileOffset + cave.CodeStartRel,
                    hookVa = 0xA0000000u + cave.HookOffset,
                    destroyVa = 0xA0000000u + cave.DestroyOffset,
                    probeVa = 0xA0000000u + cave.ProbeOffset,
                    srcProbeVa = 0xA0000000u + cave.SrcProbeOffset,
                    caveTotalBytes = cave.TotalBytes,
                    caveMaxBytes = plan.CaveMaxBytes,
                    caveHex = Compat.ToHexLower(cave.CaveBytes),
                    apOff = apPatch.FileOffset,
                    apHex = Compat.ToHexLower(apPatch.Replacement),
                    mmfPatches = plan.MmfPatches.Select(p => new { label = p.Label, off = p.FileOffset, hex = Compat.ToHexLower(p.Replacement) }).ToArray(),
                    ffPatches = plan.FfPatches.Select(p => new { label = p.Label, off = p.FileOffset, hex = Compat.ToHexLower(p.Replacement) }).ToArray(),
                    hookSiteOff = plan.HookSiteFileOffset,
                    hookContOff = plan.HookContFileOffset,
                    funEd500Off = plan.FunEd500FileOffset,
                    getResOff = plan.GetResourceFileOffset
                });
                File.WriteAllText(@"E:\tmp\s95h-phase2\verify_cave.json", json);
            }

            // Simulate in-memory apply + byte-for-byte restore on copies of REAL S95H binaries
            byte[] mmfMem = (byte[])mmfStock.Clone();
            byte[] ffMem  = (byte[])ffStock.Clone();
            Buffer.BlockCopy(cave.CaveBytes, 0, mmfMem, (int)cave.CaveFileOffset, cave.CaveBytes.Length);
            foreach (var p in plan.MmfPatches)
            {
                Assert(mmfMem.AsSpan((int)p.FileOffset, p.Expected.Length).SequenceEqual(p.Expected), $"Expected mismatch at {p.Label}");
                Buffer.BlockCopy(p.Replacement, 0, mmfMem, (int)p.FileOffset, p.Replacement.Length);
            }
            foreach (var p in plan.FfPatches)
            {
                Assert(ffMem.AsSpan((int)p.FileOffset, p.Expected.Length).SequenceEqual(p.Expected), $"Expected mismatch at {p.Label}");
                Buffer.BlockCopy(p.Replacement, 0, ffMem, (int)p.FileOffset, p.Replacement.Length);
            }
            Assert(SystemWidePatcher.Sha256Hex(mmfMem) != plan.MmfSha256, "Patched mmf must differ from stock");
            Assert(SystemWidePatcher.Sha256Hex(ffMem) != plan.FfSha256, "Patched ff must differ from stock");

            // Restore byte-for-byte
            Array.Clear(mmfMem, (int)cave.CaveFileOffset, cave.CaveBytes.Length);
            foreach (var p in plan.MmfPatches)
                Buffer.BlockCopy(p.Expected, 0, mmfMem, (int)p.FileOffset, p.Expected.Length);
            foreach (var p in plan.FfPatches)
                Buffer.BlockCopy(p.Expected, 0, ffMem, (int)p.FileOffset, p.Expected.Length);
            Assert(SystemWidePatcher.Sha256Hex(mmfMem) == plan.MmfSha256, "Restored mmf SHA-256 must match stock");
            Assert(SystemWidePatcher.Sha256Hex(ffMem) == plan.FfSha256, "Restored ff SHA-256 must match stock");

            // OTA Fail-Closed Test: corrupt anchor -> MUST refuse to patch!
            byte[] badFf = (byte[])ffStock.Clone();
            badFf[plan.FfPatches[0].FileOffset - 2] ^= 0xFF;
            var badPlan = SystemWidePatcher.DiscoverFromBuffers(mmfStock, badFf, arch: SystemWidePatcher.ARCH_PHASE2B);
            Assert(!badPlan.Ok && badPlan.OtaBlocked, "Corrupted binary MUST fail closed with OtaBlocked=true");
        }

        private static void TestS95hRealMuseMapsAndPrelinkedLibc230()
        {
            // Unit-verify library family matching (must match libc-2.30.so/libc.so.6 and reject all libcap/libcrypt/libcapi/etc.)
            Assert(SystemWidePatcher.IsLibraryFamilyMatch("libc-2.30.so", "libc"), "libc-2.30.so must match libc");
            Assert(SystemWidePatcher.IsLibraryFamilyMatch("libc.so.6", "libc"), "libc.so.6 must match libc");
            Assert(SystemWidePatcher.IsLibraryFamilyMatch("libc.so", "libc"), "libc.so must match libc");
            Assert(SystemWidePatcher.IsLibraryFamilyMatch("libpthread-2.30.so", "libpthread"), "libpthread-2.30.so must match");
            Assert(SystemWidePatcher.IsLibraryFamilyMatch("libdl-2.30.so", "libdl"), "libdl-2.30.so must match");
            Assert(SystemWidePatcher.IsLibraryFamilyMatch("libgstreamer-1.0.so.0.2208.0", "libgstreamer-1.0"), "libgstreamer must match");
            Assert(SystemWidePatcher.IsLibraryFamilyMatch("libglib-2.0.so.0.8000.5", "libglib-2.0"), "libglib must match");
            string[] mustRejectLibc =
            {
                "libcap.so.2.69", "libcrypt-2.30.so", "libcapi-network-connection.so.1.0.139_20260106+tv",
                "libcairo.so.2.11400.2", "libcrypto.so.1.1", "libcynara-storage.so.0.19.7",
                "libcurl.so.4.8.0", "libcdmbase.so.0.1.0", "libclearkey.so.0.1.0", "libcomss-api.so",
                "libcontext-aware-common.so"
            };
            foreach (string fake in mustRejectLibc)
                Assert(!SystemWidePatcher.IsLibraryFamilyMatch(fake, "libc"), $"False positive libc match: {fake}");

            string run1Dir = @"E:\tmp\s95h-phase2b-run1\s95h-p2b";
            string mapsPath = Path.Combine(run1Dir, "muse-server-maps.txt");
            string libcPath = Path.Combine(run1Dir, "libc-2.30.so");
            string pthreadPath = Path.Combine(run1Dir, "libpthread-2.30.so");
            string dlPath = Path.Combine(run1Dir, "libdl-2.30.so");
            if (!File.Exists(mapsPath) || !File.Exists(libcPath))
            {
                Console.WriteLine("  (skipped real S95H run1 maps/libc test: local dump not present)");
                return;
            }

            var maps = SystemWidePatcher.ParseProcMapsRxpLines(File.ReadLines(mapsPath));
            Assert(maps.TryGetValue("libc-2.30.so", out var libcMap), "Real muse-server-maps must contain libc-2.30.so");
            Assert(libcMap.Start == 0xf7bdf000u && libcMap.End == 0xf7d0a000u, $"Unexpected libc range: 0x{libcMap.Start:x}..0x{libcMap.End:x}");
            Assert(maps.ContainsKey("libgstreamer-1.0.so.0.2208.0"), "Real maps must contain libgstreamer-1.0.so.0.2208.0");
            Assert(maps.ContainsKey("libglib-2.0.so.0.8000.5"), "Real maps must contain libglib-2.0.so.0.8000.5");
            Assert(maps.ContainsKey("libmmfplayer.so.0.0.0"), "Real maps must contain libmmfplayer.so.0.0.0");
            Assert(maps.ContainsKey("libgstffmpeg.so"), "Real maps must contain libgstffmpeg.so");

            // Ensure ONLY libc-2.30.so in real 194 KiB muse-server-maps.txt matches "libc"
            var libcMatches = maps.Keys.Where(k => SystemWidePatcher.IsLibraryFamilyMatch(k, "libc")).ToList();
            Assert(libcMatches.Count == 1 && libcMatches[0] == "libc-2.30.so", $"Expected exactly [libc-2.30.so], got [{string.Join(",", libcMatches)}]");

            byte[] libcBytes = File.ReadAllBytes(libcPath);
            byte[] pthreadBytes = File.Exists(pthreadPath) ? File.ReadAllBytes(pthreadPath) : Array.Empty<byte>();
            byte[] dlBytes = File.Exists(dlPath) ? File.ReadAllBytes(dlPath) : Array.Empty<byte>();

            string[] libcSyms = { "open", "close", "mmap", "munmap", "syscall", "memcpy", "strcmp", "strstr" };
            var resolved = SystemWidePatcher.ResolveRuntimeSymbols(
                maps,
                p =>
                {
                    string bn = Path.GetFileName(p);
                    if (bn == "libc-2.30.so") return libcBytes;
                    if (bn == "libpthread-2.30.so") return pthreadBytes;
                    if (bn == "libdl-2.30.so") return dlBytes;
                    return null;
                },
                out var missing,
                out var rejectedIfunc,
                out var diagNotes,
                out var expFirst4,
                libcSyms);

            Assert(missing.Count == 0, "Missing libc symbols on real S95H maps: " + string.Join(",", missing));
            Assert(rejectedIfunc.Count == 0, "Unexpected IFUNC symbols: " + string.Join(",", rejectedIfunc));
            Assert(resolved.Count == 8, $"Expected 8 resolved libc symbols, got {resolved.Count}");
            Assert(expFirst4.Count == 8, $"Expected 8 expectedFirstBytes entries, got {expFirst4.Count}");
            Assert(diagNotes.Any(n => n.Contains("libc-2.30.so") && n.Contains("rxp_vaddr=0x42e10000")), "Expected prelinked rxp_vaddr diag note: " + string.Join("; ", diagNotes));

            // Verify EXACT prelinked load-biased VAs inside [0xf7bdf000, 0xf7d0a000) (libc-2.30.so wins over libpthread!)
            var expectedVAs = new Dictionary<string, uint>
            {
                ["open"]    = 0xf7ca2ef0u,
                ["close"]   = 0xf7ca3f3cu,
                ["mmap"]    = 0xf7cafed0u,
                ["munmap"]  = 0xf7caffe0u,
                ["syscall"] = 0xf7cafd60u,
                ["memcpy"]  = 0xf7c5abe0u,
                ["strcmp"]  = 0xf7c58a98u,
                ["strstr"]  = 0xf7c59d4cu
            };
            foreach (var kv in expectedVAs)
            {
                uint got = resolved[kv.Key];
                Assert(got == kv.Value, $"Prelinked VA mismatch for {kv.Key}: expected 0x{kv.Value:x8}, got 0x{got:x8}");
                Assert(got >= libcMap.Start && got < libcMap.End, $"Resolved VA out of libc r-xp bounds for {kv.Key}: 0x{got:x8}");
                Assert(expFirst4.TryGetValue(kv.Key, out byte[]? b4) && b4.Length == 4, $"Missing first4 bytes for {kv.Key}");
            }

            // Full 30/30 resolution test across ALL 3 REAL prelinked S95H libraries from Run 1 + Run 2!
            string run2Dir = @"E:\tmp\s95h-phase2b-run2\s95h-p2b-run2";
            string gstPath = Path.Combine(run2Dir, "libgstreamer-1.0.so.0.2208.0");
            string glibPath = Path.Combine(run2Dir, "libglib-2.0.so.0.8000.5");
            string maps2Path = Path.Combine(run2Dir, "muse-server-maps-stock-after.txt");
            if (File.Exists(gstPath) && File.Exists(glibPath) && File.Exists(maps2Path))
            {
                var maps2 = SystemWidePatcher.ParseProcMapsRxpLines(File.ReadLines(maps2Path));
                byte[] gstBytes = File.ReadAllBytes(gstPath);
                byte[] glibBytes = File.ReadAllBytes(glibPath);
                var all30 = SystemWidePatcher.ResolveRuntimeSymbols(
                    maps2,
                    p =>
                    {
                        string bn = Path.GetFileName(p);
                        if (bn == "libgstreamer-1.0.so.0.2208.0") return gstBytes;
                        if (bn == "libglib-2.0.so.0.8000.5") return glibBytes;
                        if (bn == "libc-2.30.so") return libcBytes;
                        if (bn == "libpthread-2.30.so") return pthreadBytes;
                        if (bn == "libdl-2.30.so") return dlBytes;
                        return null;
                    },
                    out var miss30,
                    out var ifunc30,
                    out var diag30,
                    out var first4_30);
                Assert(miss30.Count == 0, "Missing symbols in full 31/31 S95H check: " + string.Join(",", miss30));
                Assert(ifunc30.Count == 0, "Unexpected IFUNCs in full 31/31 check: " + string.Join(",", ifunc30));
                Assert(all30.Count == 31 && first4_30.Count == 31, $"Expected 31/31 symbols + first4 bytes, got {all30.Count}/{first4_30.Count}");
                Assert(all30.ContainsKey("gst_structure_get_name"), "gst_structure_get_name must be resolved from S95H libgstreamer");
                Assert(diag30.Any(n => n.Contains("libgstreamer-1.0.so.0.2208.0") && n.Contains("rxp_vaddr=0x47450000")), "Missing prelinked libgstreamer diag");
                Assert(diag30.Any(n => n.Contains("libglib-2.0.so.0.8000.5") && n.Contains("rxp_vaddr=0x43480000")), "Missing prelinked libglib diag");
                Assert(diag30.Any(n => n.Contains("libc-2.30.so") && n.Contains("rxp_vaddr=0x42e10000")), "Missing prelinked libc diag");
            }
        }

        private static void TestSystemWideCircuitBreaker()
        {
            var cb = new SystemWideCircuitBreaker(maxRestarts: 2, windowMs: 120_000L);
            cb.RecordPatchSuccess(1000, 10_000L);
            Assert(!cb.ObservePid(1000, 15_000L), "Same PID must not trip");
            Assert(!cb.ObservePid(1001, 40_000L), "1st restart within 120s must not trip yet");
            Assert(cb.RestartsInWindow == 1 && !cb.Tripped, "Expected 1 restart recorded");
            cb.RecordPatchSuccess(1001, 40_000L);
            Assert(cb.ObservePid(1002, 70_000L), "2nd restart within 120s MUST trip circuit breaker");
            Assert(cb.Tripped && cb.Reason.Contains("muse-server-crash-loop"), $"Expected crash-loop reason, got: {cb.Reason}");

            // Restarts spaced > 120s apart should NOT trip
            var cbSlow = new SystemWideCircuitBreaker(maxRestarts: 2, windowMs: 120_000L);
            cbSlow.RecordPatchSuccess(2000, 10_000L);
            Assert(!cbSlow.ObservePid(2001, 50_000L), "1st restart");
            cbSlow.RecordPatchSuccess(2001, 50_000L);
            Assert(!cbSlow.ObservePid(2002, 250_000L), "Restart 200s later (>120s window) must reset window and NOT trip");
            Assert(!cbSlow.Tripped && cbSlow.RestartsInWindow == 1, "Fresh window should have count=1");
        }

        private static void TestHelperLoggerBoundedRotation()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), $"vsb_log_{Guid.NewGuid():N}");
            string logPath = Path.Combine(tmpDir, "helper.log");
            try
            {
                HelperLogger.Configure(logPath);
                string payload = new string('A', 500);
                for (int i = 0; i < 160; i++)
                    HelperLogger.Info($"line={i} {payload}");

                Assert(File.Exists(logPath), "helper.log must exist");
                Assert(File.Exists(logPath + ".1"), "helper.log.1 backup must exist after >64 KiB rotation");
                long curLen = new FileInfo(logPath).Length;
                long bakLen = new FileInfo(logPath + ".1").Length;
                Assert(curLen > 0 && curLen < HelperLogger.MaxLogBytes + 2048, $"Current log out of bounds: {curLen}");
                Assert(bakLen >= HelperLogger.MaxLogBytes && bakLen < HelperLogger.MaxLogBytes + 4096, $"Backup log out of bounds: {bakLen}");
                string tail = File.ReadAllText(logPath);
                Assert(tail.Contains("line=159"), "Latest log entry must be in active helper.log");
            }
            finally
            {
                HelperLogger.Configure(null);
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }

        private static async Task TestSystemWideServerMode()
        {
            using var srv = new LocalHttpServer(new OnDemandServerOptions
            {
                Host = "127.0.0.1",
                Port = 0,
                IdleTimeoutSec = 2,
                BitrateKbps = 640,
                SystemWideMode = true,
                SystemWideAllSw = false,
                AllowOfflineSilenceStub = true
            });
            using var cts = new CancellationTokenSource();
            var runTask = srv.RunAsync(cts.Token);
            for (int i = 0; i < 50 && srv.BoundPort == 0; i++) await Task.Delay(20);
            Assert(srv.BoundPort > 0, "SystemWide server did not bind");

            using var http = new HttpClient();
            string swJson = await http.GetStringAsync($"http://127.0.0.1:{srv.BoundPort}/internal/system-wide-status");
            Assert(swJson.Contains("\"systemWideMode\":true"), $"Missing systemWideMode: {swJson}");
            Assert(swJson.Contains("\"encoderBackend\":\"offline-rfc6716-silence-stub\""), $"Missing sidecar telemetry: {swJson}");
            Assert(swJson.Contains("\"oamdTelemetry\"") && swJson.Contains("\"bedMaskHex\"") && swJson.Contains("\"out12MaskHex\"") && swJson.Contains("\"out12Peaks\""),
                $"Missing oamdTelemetry JSON fields in /internal/system-wide-status: {swJson}");

            // Confirm it does NOT idle-exit after IdleTimeoutSec when SystemWideMode=true!
            await Task.Delay(2300);
            string health2 = await http.GetStringAsync($"http://127.0.0.1:{srv.BoundPort}/internal/health");
            Assert(health2.Contains("\"systemWideMode\":true"), "SystemWideMode server should stay resident");

            cts.Cancel();
            await runTask;
        }

        private sealed class RealisticSizeOpus512StubEncoder : IOpus512Encoder
        {
            private static readonly byte[] StereoPkt = BuildPaddedSilence(stereo: true, totalBytes: 320);
            private static readonly byte[] MonoPkt = BuildPaddedSilence(stereo: false, totalBytes: 320);

            private static byte[] BuildPaddedSilence(bool stereo, int totalBytes)
            {
                // RFC 6716 Code 3, CBR, 1 frame (M=1), padded to totalBytes (320 B = 640 kbps / 5 substreams @ 20 ms)
                // Layout: [TOC] [0x41 (p=1, M=1)] [255] [padRem] [0xFF 0xFE (2B silence frame)] [pad zeros]
                // Padding encoding: 255 -> +254 bytes, next byte -> +rem bytes, plus 2 overhead bytes for the pad-length fields.
                int padData = totalBytes - 6; // 1 TOC + 1 count + 2 padLen bytes + 2 frame bytes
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
    }
}
