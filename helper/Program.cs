using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SpatialBridge
{
    internal static class Program
    {
        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        };

        public static async Task<int> Main(string[] args)
        {
            string? logFile = GetStringArg(args, "--log-file");
            if (!string.IsNullOrWhiteSpace(logFile))
                HelperLogger.Configure(logFile);

            if (args.Length == 0 || HasFlag(args, "--preflight"))
                return RunPreflight(GetIntArg(args, "--bitrate", 640));

            if (HasFlag(args, "--self-test"))
                return RunSelfTest(
                    GetIntArg(args, "--bitrate", 640),
                    GetIntArg(args, "--video", 1) != 0,
                    HasFlag(args, "--offline-stub"));

            if (HasFlag(args, "--probe-url"))
                return RunProbeUrl(args);

            if (HasFlag(args, "--serve"))
                return await RunServeAsync(args);

            if (HasFlag(args, "--generate-test-512") || HasFlag(args, "--generate-test-710") || HasFlag(args, "--generate-test-714"))
                return RunGenerateTest512(args);

            if (HasFlag(args, "--remux"))
                return RunRemux(args);

            if (HasFlag(args, "--verify-fmp4"))
                return RunVerifyFmp4(args);

            if (HasFlag(args, "--verify-system-wide"))
                return RunVerifySystemWide(args);

            if (HasFlag(args, "--restore-system-wide"))
                return RunRestoreSystemWide();

            PrintJson(new { ok = false, error = "unknown-command" });
            return 2;
        }

        private static int RunPreflight(int bitrateKbps)
        {
            var cpu = CpuInfo.Read();
            var opus = NativeOpus.Preflight(bitrateKbps);
            var dec = AudioDecoderFactory.Preflight();
            PrintJson(new
            {
                ok = opus.OpusAvailable,
                opusAvailable = opus.OpusAvailable,
                opusLibraryPath = opus.OpusLibraryPath,
                opusVersion = opus.OpusVersion,
                lookaheadSamples = opus.LookaheadSamples,
                trialSubstreams = opus.TrialSubstreams,
                trialEncodedBytes = opus.TrialEncodedBytes,
                opusError = opus.OpusError,
                phase15Available = dec.Phase15Available,
                decoderBackend = dec.DecoderBackend,
                decoders = dec.Decoders,
                gstreamerVersion = dec.GStreamerVersion,
                lavcLibraryPath = dec.LavcLibraryPath,
                dtsXllXAvailable = dec.DtsXllXAvailable,
                trueHdOamdAvailable = dec.TrueHdOamdAvailable,
                recommendedDtsBedArch = dec.RecommendedDtsBedArch,
                decoderNote = dec.Note,
                cpuCores = cpu.Cores,
                architecture = cpu.Architecture,
                cpuModel = cpu.Model,
                cpuFeatures = cpu.Features,
                cpuSource = cpu.Source,
                os = RuntimeInformation.OSDescription,
                alsaWrites = 0,
                ramOnly = true
            });
            return 0;
        }

        private static int RunProbeUrl(string[] args)
        {
            string? target = GetStringArg(args, "--probe-url");
            if (string.IsNullOrWhiteSpace(target))
            {
                PrintJson(new { ok = false, error = "missing-url" });
                return 2;
            }
            try
            {
                if (Uri.TryCreate(target, UriKind.Absolute, out Uri? uri)
                    && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    using var src = new HttpRangeSource(LocalHttpServer.UpstreamHttp, uri);
                    PrintJson(SourceRemuxer.ProbeSource(src));
                    return 0;
                }
                if (File.Exists(target))
                {
                    using var fs = File.OpenRead(target);
                    using var src = new StreamRangeSource(fs);
                    PrintJson(SourceRemuxer.ProbeSource(src));
                    return 0;
                }
                PrintJson(new { ok = false, error = "invalid-url-or-file" });
                return 1;
            }
            catch (Exception ex)
            {
                PrintJson(new { ok = false, error = ex.Message });
                return 1;
            }
        }

        private static int RunSelfTest(int bitrateKbps, bool includeVideo, bool allowOfflineStub)
        {
            IOpus512Encoder? enc = null;
            try
            {
                try
                {
                    enc = new NativeOpus.NativeOpus512Encoder(Math.Clamp(bitrateKbps, 192, 1024) * 1000);
                }
                catch (DllNotFoundException ex)
                {
                    if (!allowOfflineStub)
                    {
                        PrintJson(new
                        {
                            ok = false,
                            error = "libopus-unavailable",
                            detail = ex.Message
                        });
                        return 0;
                    }
                    enc = new OfflineSilenceOpus512Encoder(bitrateKbps * 1000);
                }

                byte[] fmp4 = LocalHttpServer.GenerateFiniteTest512Fmp4(enc, durationSec: 2, includeVideo: includeVideo);
                var val = Fmp4Muxer.ValidateFmp4(fmp4);
                PrintJson(new
                {
                    ok = val.Ok,
                    error = val.Error,
                    encoderBackend = enc.BackendName,
                    preSkipSamples = enc.PreSkipSamples,
                    bitrateBps = enc.BitrateBps,
                    fmp4Bytes = fmp4.Length,
                    brands = val.Brands,
                    hasVideoTrack = val.HasVideoTrack,
                    videoFourCc = val.VideoFourCc,
                    hasIamfTrack = val.HasIamfTrack,
                    moofCount = val.MoofCount,
                    mdatCount = val.MdatCount,
                    temporalUnits = val.AudioTemporalUnits,
                    videoSamples = val.VideoSamples,
                    mixSoundSystems = val.Iacb?.MixSoundSystems
                });
                return val.Ok ? 0 : 1;
            }
            finally
            {
                enc?.Dispose();
            }
        }

        private static async Task<int> RunServeAsync(string[] args)
        {
            var opts = new OnDemandServerOptions
            {
                Host = GetStringArg(args, "--host") ?? "127.0.0.1",
                Port = GetIntArg(args, "--port", 47623),
                IdleTimeoutSec = GetIntArg(args, "--idle-timeout-sec", 15),
                BitrateKbps = GetIntArg(args, "--bitrate", 640),
                TestDurationSec = GetIntArg(args, "--test-duration", 18),
                IncludeTestVideo = GetIntArg(args, "--video", 1) != 0,
                LayoutMode = GetStringArg(args, "--layout-mode") ?? "auto-714",
                UpmixMode = GetStringArg(args, "--upmix") ?? "diffuse-height",
                Plain71Mode = GetStringArg(args, "--plain71-mode") ?? "native-710-iamf",
                StatusFilePath = GetStringArg(args, "--status-file"),
                LogFilePath = GetStringArg(args, "--log-file"),
                AllowOfflineSilenceStub = HasFlag(args, "--offline-stub"),
                AllowFfmpegCli = HasFlag(args, "--allow-ffmpeg-cli"),
                EnableDtsXObjects = HasFlag(args, "--dtsx-objects"),
                SystemWideMode = HasFlag(args, "--system-wide"),
                SystemWideAllSw = HasFlag(args, "--system-wide-all-sw"),
                SystemWidePatchProfile = SystemWidePatcher.NormalizePatchProfile(GetStringArg(args, "--system-wide-profile") ?? "phase2c")
            };

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                try { AlsaWatermarkManager.Default.RestoreOriginalIfModified(); } catch { }
                cts.Cancel();
            };
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try { AlsaWatermarkManager.Default.RestoreOriginalIfModified(); } catch { }
                try { cts.Cancel(); } catch { }
            };

            using var server = new LocalHttpServer(opts);
            try
            {
                await server.RunAsync(cts.Token);
            }
            finally
            {
                try { AlsaWatermarkManager.Default.RestoreOriginalIfModified(); } catch { }
            }
            return 0;
        }

        private static int RunGenerateTest512(string[] args)
        {
            bool explicit710 = HasFlag(args, "--generate-test-710");
            bool explicit714 = HasFlag(args, "--generate-test-714");
            string? outPath = explicit714
                ? GetStringArg(args, "--generate-test-714")
                : (explicit710 ? GetStringArg(args, "--generate-test-710") : GetStringArg(args, "--generate-test-512"));
            if (string.IsNullOrWhiteSpace(outPath))
            {
                PrintJson(new { ok = false, error = "missing-output-path" });
                return 2;
            }
            int dur = GetIntArg(args, "--duration", 18);
            int bitrate = GetIntArg(args, "--bitrate", 640);
            bool includeVideo = GetIntArg(args, "--video", 1) != 0;
            bool allowStub = HasFlag(args, "--offline-stub");
            string layoutArg = (GetStringArg(args, "--layout") ?? (explicit714 ? "7.1.4" : (explicit710 ? "7.1.0" : "5.1.2"))).Trim();
            Iamf512Builder.IamfLayoutKind layout = (explicit714 || layoutArg == "7.1.4" || layoutArg == "714")
                ? Iamf512Builder.IamfLayoutKind.Layout714
                : ((explicit710 || layoutArg == "7.1.0" || layoutArg == "710")
                    ? Iamf512Builder.IamfLayoutKind.Layout710
                    : Iamf512Builder.IamfLayoutKind.Layout512);

            using IOpus512Encoder enc = CreateCliEncoder(bitrate, allowStub);
            byte[] fmp4 = LocalHttpServer.GenerateFiniteTest512Fmp4(enc, dur, includeVideo, layout);
            File.WriteAllBytes(outPath!, fmp4);
            var val = Fmp4Muxer.ValidateFmp4(fmp4);
            PrintJson(new
            {
                ok = val.Ok,
                outPath,
                layout = Iamf512Builder.LayoutToString(layout),
                bytes = fmp4.Length,
                backend = enc.BackendName,
                temporalUnits = val.AudioTemporalUnits,
                moofCount = val.MoofCount,
                mixSoundSystems = val.Iacb?.MixSoundSystems,
                error = val.Error
            });
            return val.Ok ? 0 : 1;
        }

        private static int RunRemux(string[] args)
        {
            string? inPath = GetStringArg(args, "--remux");
            string? outPath = GetStringArg(args, "--out");
            if (string.IsNullOrWhiteSpace(inPath) || string.IsNullOrWhiteSpace(outPath))
            {
                PrintJson(new { ok = false, error = "usage: --remux <in> --out <out.mp4>" });
                return 2;
            }
            int bitrate = GetIntArg(args, "--bitrate", 640);
            string layoutMode = GetStringArg(args, "--layout-mode") ?? "auto-714";
            string upmix = GetStringArg(args, "--upmix") ?? "diffuse-height";
            string plain71 = GetStringArg(args, "--plain71-mode") ?? "native-710-iamf";
            double startSec = GetDoubleArg(args, "--start", 0.0);
            int? audioTrack = int.TryParse(GetStringArg(args, "--audio-track"), out int at) ? at : (int?)null;
            bool allowStub = HasFlag(args, "--offline-stub");
            bool allowCli = HasFlag(args, "--allow-ffmpeg-cli");
            bool enableDtsXObj = HasFlag(args, "--dtsx-objects");

            try
            {
                using IOpus512Encoder enc = CreateCliEncoder(bitrate, allowStub);
                using var fsIn = File.OpenRead(inPath!);
                using var src = new StreamRangeSource(fsIn);
                using var fsOut = File.Create(outPath!);
                var summary = SourceRemuxer.RemuxToIamf512Fmp4(src, fsOut, enc, new RemuxOptions
                {
                    LayoutMode = layoutMode,
                    UpmixMode = upmix,
                    Plain71Mode = plain71,
                    StartSec = startSec,
                    AudioTrackNumber = audioTrack,
                    AllowFfmpegCli = allowCli,
                    EnableDtsXObjects = enableDtsXObj,
                    WatermarkManager = AlsaWatermarkManager.Default
                });
                PrintJson(summary);
                return summary.Ok ? 0 : 1;
            }
            finally
            {
                try { AlsaWatermarkManager.Default.RestoreOriginalIfModified(); } catch { }
            }
        }

        private static int RunVerifyFmp4(string[] args)
        {
            string? inPath = GetStringArg(args, "--verify-fmp4");
            if (string.IsNullOrWhiteSpace(inPath) || !File.Exists(inPath))
            {
                PrintJson(new { ok = false, error = "file-not-found" });
                return 2;
            }
            byte[] bytes = File.ReadAllBytes(inPath);
            var val = Fmp4Muxer.ValidateFmp4(bytes);
            PrintJson(val);
            return val.Ok ? 0 : 1;
        }

        private static int RunVerifySystemWide(string[] args)
        {
            string? mmfPath = GetStringArg(args, "--mmf");
            string? ffPath = GetStringArg(args, "--ff");
            string arch = SystemWidePatcher.NormalizeArch(GetStringArg(args, "--arch") ?? SystemWidePatcher.ARCH_PHASE2C);
            if (!string.IsNullOrWhiteSpace(mmfPath))
            {
                bool needFf = arch != SystemWidePatcher.ARCH_PHASE2C;
                if (!File.Exists(mmfPath) || (needFf && (string.IsNullOrWhiteSpace(ffPath) || !File.Exists(ffPath))))
                {
                    PrintJson(new { ok = false, error = "file-not-found" });
                    return 1;
                }
                byte[] mmf = File.ReadAllBytes(mmfPath);
                byte[] ff = (!string.IsNullOrWhiteSpace(ffPath) && File.Exists(ffPath)) ? File.ReadAllBytes(ffPath) : Array.Empty<byte>();
                var plan = SystemWidePatcher.DiscoverFromBuffers(mmf, ff, mmfPath, ffPath ?? SystemWidePatcher.LIB_FF, arch);
                PrintJson(new
                {
                    ok = plan.Ok,
                    otaBlocked = plan.OtaBlocked,
                    error = plan.Error,
                    arch = plan.Arch,
                    firmwareId = plan.FirmwareId,
                    discoveryMode = plan.DiscoveryMode,
                    mmfSha256 = plan.MmfSha256,
                    ffSha256 = plan.FfSha256,
                    caveFileOffset = $"0x{plan.CaveFileOffset:x}",
                    caveMaxBytes = plan.CaveMaxBytes,
                    ffPatchCount = plan.FfPatches.Count,
                    mmfPatchCount = plan.MmfPatches.Count
                });
                return plan.Ok ? 0 : 1;
            }
            var live = SystemWidePatcher.VerifyLiveStock();
            PrintJson(live);
            return live.Ok ? 0 : 1;
        }

        private static int RunRestoreSystemWide()
        {
            try
            {
                var r = SystemWidePatcher.RestoreLiveToStock();
                PrintJson(r);
                return r.Ok ? 0 : 1;
            }
            finally
            {
                try { AlsaWatermarkManager.Default.RestoreOriginalIfModified(); } catch { }
            }
        }

        private static IOpus512Encoder CreateCliEncoder(int bitrateKbps, bool allowStub)
        {
            try
            {
                return new NativeOpus.NativeOpus512Encoder(Math.Clamp(bitrateKbps, 192, 1024) * 1000);
            }
            catch (DllNotFoundException) when (allowStub)
            {
                return new OfflineSilenceOpus512Encoder(Math.Clamp(bitrateKbps, 192, 1024) * 1000);
            }
        }

        private static bool HasFlag(string[] args, string flag)
        {
            for (int i = 0; i < args.Length; i++)
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static string? GetStringArg(string[] args, string flag)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }

        private static int GetIntArg(string[] args, string flag, int fallback)
        {
            string? raw = GetStringArg(args, flag);
            return raw != null && int.TryParse(raw, out int v) ? v : fallback;
        }

        private static double GetDoubleArg(string[] args, string flag, double fallback)
        {
            string? raw = GetStringArg(args, flag);
            return raw != null && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;
        }

        private static void PrintJson(object obj)
        {
            Console.WriteLine(JsonSerializer.Serialize(obj, JsonOpts));
        }
    }
}
