using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using VetroDcaXll;
using VetroSpatialEngine.Core.TrueHd;

namespace SpatialBridge
{
    internal static class SpatialModes
    {
        public const string DtsXXllX714 = "dtsx-xllx-714";
        public const string DtsXMdaObj = "dtsx-mda-obj";
        public const string TrueHdOamd = "truehd-oamd";
        public const string BedUpmix = "bed-upmix";
    }

    internal sealed class SpatialTelemetryState
    {
        public string ActiveMode { get; private set; } = SpatialModes.BedUpmix;
        public string ActiveLayout { get; private set; } = "5.1.2";
        public string? Detail { get; private set; }
        public long DtsX714Frames { get; private set; }
        public long DtsXObjFrames { get; private set; }
        public long TrueHdOamdFrames { get; private set; }
        public long BedUpmixFrames { get; private set; }
        public long F0RecoveryGatedFrames { get; private set; }
        public string? BedDecoderArch { get; set; }

        // Zero-GC OAMD + 12ch output peak diagnostic telemetry (reset on new streamGen)
        public int OamdBedCount { get; private set; }
        public int OamdDynCount { get; private set; }
        public uint OamdBedMask { get; private set; }
        public int HeightObjCount { get; private set; }
        public float HeightObjMinY { get; private set; }
        public float HeightObjMaxY { get; private set; }
        public float HeightObjMaxZ { get; private set; }
        public bool HasHeightObjSample { get; private set; }
        public uint Out12ActiveMask { get; private set; }
        private readonly int[] _out12Peaks = new int[12];
        public ReadOnlySpan<int> Out12Peaks => _out12Peaks;

        public void RecordFrame(string mode, string? detail = null)
        {
            ActiveMode = mode;
            if (detail != null) Detail = detail;
            if (mode == SpatialModes.DtsXXllX714) DtsX714Frames++;
            else if (mode == SpatialModes.DtsXMdaObj) DtsXObjFrames++;
            else if (mode == SpatialModes.TrueHdOamd) TrueHdOamdFrames++;
            else BedUpmixFrames++;
        }

        public void RecordF0Gate() => F0RecoveryGatedFrames++;

        public void RecordOamdSnapshot(int beds, int dyn, uint bedMask, int heightObjs, float hMinY, float hMaxY, float hMaxZ)
        {
            OamdBedCount = beds;
            OamdDynCount = dyn;
            OamdBedMask |= bedMask;
            if (heightObjs > 0)
            {
                if (heightObjs > HeightObjCount) HeightObjCount = heightObjs;
                if (!HasHeightObjSample)
                {
                    HasHeightObjSample = true;
                    HeightObjMinY = hMinY;
                    HeightObjMaxY = hMaxY;
                    HeightObjMaxZ = hMaxZ;
                }
                else
                {
                    if (hMinY < HeightObjMinY) HeightObjMinY = hMinY;
                    if (hMaxY > HeightObjMaxY) HeightObjMaxY = hMaxY;
                    if (hMaxZ > HeightObjMaxZ) HeightObjMaxZ = hMaxZ;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void UpdatePeakSlot(int idx, int peak)
        {
            if (peak > 32767) peak = 32767;
            if (peak > _out12Peaks[idx])
            {
                _out12Peaks[idx] = peak;
                if (peak > 64) Out12ActiveMask |= (1u << idx);
            }
        }

        public void UpdateOut12Peaks(int p0, int p1, int p2, int p3, int p4, int p5, int p6, int p7, int p8, int p9, int p10, int p11)
        {
            UpdatePeakSlot(0, p0);
            UpdatePeakSlot(1, p1);
            UpdatePeakSlot(2, p2);
            UpdatePeakSlot(3, p3);
            UpdatePeakSlot(4, p4);
            UpdatePeakSlot(5, p5);
            UpdatePeakSlot(6, p6);
            UpdatePeakSlot(7, p7);
            UpdatePeakSlot(8, p8);
            UpdatePeakSlot(9, p9);
            UpdatePeakSlot(10, p10);
            UpdatePeakSlot(11, p11);
        }

        public void SetLayout(string layout)
        {
            if (layout == "7.1.4") ActiveLayout = "7.1.4";
            else if (layout == "7.1.0") ActiveLayout = "7.1.0";
            else ActiveLayout = "5.1.2";
        }

        public void ResetOamdTelemetry()
        {
            OamdBedCount = 0;
            OamdDynCount = 0;
            OamdBedMask = 0u;
            HeightObjCount = 0;
            HeightObjMinY = 0f;
            HeightObjMaxY = 0f;
            HeightObjMaxZ = 0f;
            HasHeightObjSample = false;
            Out12ActiveMask = 0u;
            Array.Clear(_out12Peaks, 0, _out12Peaks.Length);
        }

        public void Reset()
        {
            ActiveMode = SpatialModes.BedUpmix;
            ActiveLayout = "5.1.2";
            Detail = null;
            ResetOamdTelemetry();
        }
    }

    internal static class Spatial512PanMath
    {
        private const float InvSqrt2 = 0.70710678f;

        /// <summary>
        /// Constant-power 3D pan weights for IAMF 5.1.2 order:
        /// [0]=FL, [1]=FR, [2]=SL, [3]=SR, [4]=TFL, [5]=TFR, [6]=FC, [7]=LFE.
        /// Inputs: DAMF coordinates X [-1..+1 L->R], Y [-1..+1 Back->Front], Z [-1..+1 Floor->Ceiling].
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ComputeDamfTo512Gains(float x, float y, float z, bool enableElevation, Span<float> g)
        {
            g.Clear();
            float xc = Math.Clamp(x, -1f, 1f);
            float yc = Math.Clamp(y, -1f, 1f);
            float zc = enableElevation ? Math.Clamp(z, 0f, 1f) : 0f;

            // Elevation split (constant power sin/cos)
            float elevRad = zc * (MathF.PI * 0.5f);
            float wTop = MathF.Sin(elevRad);
            float wBed = MathF.Cos(elevRad);

            // Left/Right constant power pan
            float panR = (xc + 1f) * 0.5f;
            float lrRad = panR * (MathF.PI * 0.5f);
            float gL = MathF.Cos(lrRad);
            float gR = MathF.Sin(lrRad);

            // Front/Surround constant power pan
            float panF = (yc + 1f) * 0.5f;
            float fbRad = panF * (MathF.PI * 0.5f);
            float gF = MathF.Sin(fbRad);
            float gS = MathF.Cos(fbRad);

            // Center focus near X=0, Y>0
            float cWeight = (1f - MathF.Abs(xc)) * panF;
            float cRad = Math.Clamp(cWeight, 0f, 1f) * (MathF.PI * 0.5f);
            float gC = MathF.Sin(cRad);
            float gLRFront = MathF.Cos(cRad);

            g[0] = wBed * gF * gLRFront * gL; // FL
            g[1] = wBed * gF * gLRFront * gR; // FR
            g[6] = wBed * gF * gC;            // FC
            g[2] = wBed * gS * gL;            // SL
            g[3] = wBed * gS * gR;            // SR
            g[4] = wTop * gL;                 // TFL
            g[5] = wTop * gR;                 // TFR
        }

        /// <summary>
        /// Constant-power 3D pan weights from DTS:X spherical coordinates (azimuth deg, elevation deg)
        /// onto S95H 5.1.2 IAMF speaker layout. Elevation > 15 deg crossfades smoothly into TFL/TFR.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ComputeSphericalTo512Gains(double azimuthDeg, double elevationDeg, Span<float> g)
        {
            g.Clear();
            double azRad = azimuthDeg * (Math.PI / 180.0);
            float x = (float)Math.Sin(azRad); // -1 left, +1 right
            float y = (float)Math.Cos(azRad); // +1 front, -1 back
            float z = (float)Math.Clamp((elevationDeg - 15.0) / 30.0, 0.0, 1.0);
            ComputeDamfTo512Gains(x, y, z, enableElevation: z > 0f, g);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ComputeOamdBedSpeakerTo512Gains(OamdSpeakerLabel spk, Span<float> g)
        {
            g.Clear();
            switch (spk)
            {
                case OamdSpeakerLabel.L: g[0] = 1f; break;
                case OamdSpeakerLabel.R: g[1] = 1f; break;
                case OamdSpeakerLabel.C: g[6] = 1f; break;
                case OamdSpeakerLabel.LFE:
                case OamdSpeakerLabel.LFE2: g[7] = 1f; break;
                case OamdSpeakerLabel.Lss: g[2] = 1f; break;
                case OamdSpeakerLabel.Rss: g[3] = 1f; break;
                case OamdSpeakerLabel.Lrs: g[2] = InvSqrt2; break;
                case OamdSpeakerLabel.Rrs: g[3] = InvSqrt2; break;
                case OamdSpeakerLabel.Lfh:
                case OamdSpeakerLabel.Lts: g[4] = 1f; break;
                case OamdSpeakerLabel.Rfh:
                case OamdSpeakerLabel.Rts: g[5] = 1f; break;
                case OamdSpeakerLabel.Lrh: g[4] = InvSqrt2; break;
                case OamdSpeakerLabel.Rrh: g[5] = InvSqrt2; break;
                case OamdSpeakerLabel.Lw: g[0] = InvSqrt2; g[2] = InvSqrt2; break;
                case OamdSpeakerLabel.Rw: g[1] = InvSqrt2; g[3] = InvSqrt2; break;
                default: g[6] = 1f; break;
            }
        }

        /// <summary>
        /// Constant-power 3D pan weights for full IAMF 7.1.4 order (12 channels, 4 discrete heights):
        /// [0]=FL, [1]=FR, [2]=SL, [3]=SR, [4]=BL, [5]=BR, [6]=TFL, [7]=TFR, [8]=TBL, [9]=TBR, [10]=FC, [11]=LFE.
        /// Inputs: DAMF coordinates X [-1..+1 L->R], Y [-1..+1 Back->Front], Z [0..+1 Floor->Ceiling].
        /// Preserves exact unit power (sum of squared gains == 1.0) across all 12 channels.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ComputeDamfTo714Gains(float x, float y, float z, bool enableElevation, Span<float> g)
        {
            g.Clear();
            float xc = Math.Clamp(x, -1f, 1f);
            float yc = Math.Clamp(y, -1f, 1f);
            float zc = enableElevation ? Math.Clamp(z, 0f, 1f) : 0f;

            // Elevation split (constant power sin/cos)
            float elevRad = zc * (MathF.PI * 0.5f);
            float wTop = MathF.Sin(elevRad);
            float wBed = MathF.Cos(elevRad);

            // Left/Right constant power pan
            float panR = (xc + 1f) * 0.5f;
            float lrRad = panR * (MathF.PI * 0.5f);
            float gL = MathF.Cos(lrRad);
            float gR = MathF.Sin(lrRad);

            // Bed 7.1 split: Y >= 0 pans Side(0) <-> Front(+1); Y < 0 pans Side(0) <-> Back(-1)
            if (yc >= 0f)
            {
                float fbRad = yc * (MathF.PI * 0.5f);
                float gF = MathF.Sin(fbRad);
                float gS = MathF.Cos(fbRad);

                float cWeight = Math.Clamp((1f - MathF.Abs(xc)) * yc, 0f, 1f);
                float cRad = cWeight * (MathF.PI * 0.5f);
                float gC = MathF.Sin(cRad);
                float gLRFront = MathF.Cos(cRad);

                g[0] = wBed * gF * gLRFront * gL;  // FL
                g[1] = wBed * gF * gLRFront * gR;  // FR
                g[10] = wBed * gF * gC;            // FC
                g[2] = wBed * gS * gL;             // SL
                g[3] = wBed * gS * gR;             // SR
            }
            else
            {
                float sbRad = (-yc) * (MathF.PI * 0.5f);
                float gB = MathF.Sin(sbRad);
                float gS = MathF.Cos(sbRad);

                g[2] = wBed * gS * gL;             // SL
                g[3] = wBed * gS * gR;             // SR
                g[4] = wBed * gB * gL;             // BL
                g[5] = wBed * gB * gR;             // BR
            }

            // Discrete 4-height ceiling split (TFL/TFR front vs TBL/TBR rear)
            // Dolby Atmos 7.1.4 Top-Front sits at RawPosY=0.25 (DamfY=+0.50) and Top-Rear at RawPosY=0.75 (DamfY=-0.50).
            float topPanF = Math.Clamp(yc + 0.5f, 0f, 1f);
            float topFbRad = topPanF * (MathF.PI * 0.5f);
            float gTopF = MathF.Sin(topFbRad);
            float gTopB = MathF.Cos(topFbRad);

            g[6] = wTop * gTopF * gL;              // TFL
            g[7] = wTop * gTopF * gR;              // TFR
            g[8] = wTop * gTopB * gL;              // TBL
            g[9] = wTop * gTopB * gR;              // TBR
        }

        /// <summary>
        /// Constant-power 3D pan weights from DTS:X spherical coordinates (azimuth deg, elevation deg)
        /// onto full S95H 7.1.4 IAMF speaker layout (4 discrete ceiling speakers TFL/TFR/TBL/TBR + 7.1 bed).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ComputeSphericalTo714Gains(double azimuthDeg, double elevationDeg, Span<float> g)
        {
            g.Clear();
            double azRad = azimuthDeg * (Math.PI / 180.0);
            double sx = Math.Sin(azRad); // -1 left, +1 right
            double cy = Math.Cos(azRad); // +1 front, -1 back
            // Project unit-circle azimuth onto DAMF unit-square perimeter so diagonal speaker positions
            // (±45° FL/FR/TFL/TFR, ±135° BL/BR/TBL/TBR) map cleanly to exact room corners (±1, ±1)
            // without front/back ceiling leakage (max(|sin|,|cos|) >= 0.7071 always).
            double lInf = Math.Max(Math.Abs(sx), Math.Abs(cy));
            float x = (float)(sx / lInf);
            float y = (float)(cy / lInf);
            float z = (float)Math.Clamp((elevationDeg - 15.0) / 30.0, 0.0, 1.0);
            ComputeDamfTo714Gains(x, y, z, enableElevation: z > 0f, g);
        }

        /// <summary>
        /// Exact 1:1 OAMD bed speaker mapping onto IAMF 7.1.4 (no collapsing BL/BR into SL/SR or Lrh/Rrh into TFL/TFR).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ComputeOamdBedSpeakerTo714Gains(OamdSpeakerLabel spk, Span<float> g)
        {
            g.Clear();
            switch (spk)
            {
                case OamdSpeakerLabel.L: g[0] = 1f; break;
                case OamdSpeakerLabel.R: g[1] = 1f; break;
                case OamdSpeakerLabel.C: g[10] = 1f; break;
                case OamdSpeakerLabel.LFE:
                case OamdSpeakerLabel.LFE2: g[11] = 1f; break;
                case OamdSpeakerLabel.Lss: g[2] = 1f; break;
                case OamdSpeakerLabel.Rss: g[3] = 1f; break;
                case OamdSpeakerLabel.Lrs: g[4] = 1f; break;
                case OamdSpeakerLabel.Rrs: g[5] = 1f; break;
                case OamdSpeakerLabel.Lfh: g[6] = 1f; break;
                case OamdSpeakerLabel.Rfh: g[7] = 1f; break;
                case OamdSpeakerLabel.Lts: g[6] = InvSqrt2; g[8] = InvSqrt2; break;
                case OamdSpeakerLabel.Rts: g[7] = InvSqrt2; g[9] = InvSqrt2; break;
                case OamdSpeakerLabel.Lrh: g[8] = 1f; break;
                case OamdSpeakerLabel.Rrh: g[9] = 1f; break;
                case OamdSpeakerLabel.Lw: g[0] = InvSqrt2; g[2] = InvSqrt2; break;
                case OamdSpeakerLabel.Rw: g[1] = InvSqrt2; g[3] = InvSqrt2; break;
                default: g[10] = 1f; break;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static short Clamp24ToShort(float v24)
        {
            int iv = (int)MathF.Round(v24 * (1f / 256f));
            if (iv > short.MaxValue) return short.MaxValue;
            if (iv < short.MinValue) return short.MinValue;
            return (short)iv;
        }
    }

    /// <summary>
    /// Pure managed C# TrueHD + 4th-substream OAMD Atmos decoder & 5.1.2 renderer.
    /// Zero native dependencies, zero steady-state GC allocations.
    /// Produces "truehd-oamd" when 4th-substream OAMD is active, and cleanly falls back to
    /// "bed-upmix" (through PcmTo512FrameAccumulator) for channel-based TrueHD / MLP tracks.
    /// </summary>
    internal sealed class TrueHdOamd512Pipeline : IDisposable
    {
        private const int MaxCh = TrueHdConstants.MaxChannels; // 16

        private struct ChannelRenderState
        {
            public bool Active;
            public bool IsBed;
            public bool EnableElevation;
            public OamdSpeakerLabel BedLabel;
            public float Gain;
            public float TargetGain;
            public float X, Y, Z;
            public float TargetX, TargetY, TargetZ;
            public int RampRemaining;
        }

        private struct PendingTarget
        {
            public bool Active;
            public bool IsBed;
            public bool EnableElevation;
            public OamdSpeakerLabel BedLabel;
            public float TargetGain;
            public float TargetX, TargetY, TargetZ;
        }

        private sealed class PendingSubBlock
        {
            public int TriggerSampleOffset;
            public int RampSamples;
            public int ChannelCount;
            public readonly PendingTarget[] Targets = new PendingTarget[MaxCh];
        }

        private readonly TrueHdExtractor _extractor = new TrueHdExtractor();
        private readonly TrueHdParser _parser = new TrueHdParser();
        private readonly TrueHdAccessUnit _au = new TrueHdAccessUnit();
        private readonly TrueHdDecoder _decoder = new TrueHdDecoder();
        private readonly DecodedAccessUnit _decoded = new DecodedAccessUnit();
        private readonly ChannelRenderState[] _chState = new ChannelRenderState[MaxCh];
        private readonly PendingSubBlock[] _pendingSubBlocks = new PendingSubBlock[OamdTables.MaxObjInfoBlocks];
        private readonly float[] _gainsMatrix = new float[MaxCh * 12];
        private readonly short[] _out512Scratch = new short[TrueHdConstants.MaxSamplesPerAu * 8];
        private readonly short[] _out714Scratch = new short[TrueHdConstants.MaxSamplesPerAu * 12];
        private readonly short[] _bedScratch = new short[TrueHdConstants.MaxSamplesPerAu * 8];
        private readonly SpatialTelemetryState _telemetry;

        private const int MaxOamdLockWaitAus = 64;

        private bool _hasOamd;
        private bool _majorSyncCarriesObjects;
        private int _ausWaitingForOamd;
        private int _lastChCount;
        private int _pendingReadIdx;
        private int _pendingWriteIdx;
        private int _pendingSampleCursor;
        private string? _cachedDetail;
        private bool _cachedDetailOamd;
        private int _cachedDetailCh;
        private int _cachedDetailSr;

        public string BackendName => "managed-truehd-oamd";
        public int SampleRate { get; private set; } = 48000;
        public int Channels { get; private set; } = 8;
        public bool HasDecodedHeader => _lastChCount > 0;
        public bool Render714 { get; set; }
        public bool ForceBedOnly { get; set; }
        public Action<bool, int, int>? OnBeforeEmitPcm { get; set; }
        public Action<int, int>? OnDroppedPreOamdSamples { get; set; }

        public TrueHdOamd512Pipeline(SpatialTelemetryState telemetry, bool render714 = false, bool forceBedOnly = false)
        {
            _telemetry = telemetry;
            Render714 = render714;
            ForceBedOnly = forceBedOnly;
            _telemetry.BedDecoderArch = "managed-truehd";
            for (int i = 0; i < _pendingSubBlocks.Length; i++)
                _pendingSubBlocks[i] = new PendingSubBlock();
        }

        /// <summary>
        /// Zero-allocation reset for same-streamGen seeks (flushGen change).
        /// Preserves _majorSyncCarriesObjects so pre-OAMD post-seek AUs wait cleanly for OAMD lock.
        /// </summary>
        public void ResetForSeek()
        {
            _extractor.Reset();
            _parser.Reset();
            _decoder.Reset();
            _lastChCount = 0;
            _hasOamd = false;
            _ausWaitingForOamd = 0;
            _pendingReadIdx = 0;
            _pendingWriteIdx = 0;
            _pendingSampleCursor = 0;
            Array.Clear(_chState, 0, _chState.Length);
            Array.Clear(_gainsMatrix, 0, _gainsMatrix.Length);
        }

        public void PushPacket(
            ReadOnlySpan<byte> packet,
            SourceRemuxer.PcmTo512FrameAccumulator resampler,
            SourceRemuxer.Frame960Callback onFrame960)
        {
            if (packet.IsEmpty) return;
            _extractor.PushBytes(packet);

            while (true)
            {
                var st = _extractor.TryExtractNext(out ReadOnlySpan<byte> frame, out _, out _, out _);
                if (st == ExtractStatus.NeedMoreData) break;
                if (st != ExtractStatus.FrameReady)
                {
                    _extractor.ForceResync();
                    continue;
                }

                try
                {
                    _parser.ParseInto(frame, _au);
                    if (!_au.MajorSyncInfo.Present && _lastChCount == 0)
                        continue; // wait for first Major Sync

                    _decoder.DecodePresentationInto(_au, requestedPresentation: 3, _decoded);
                }
                catch
                {
                    // Corrupt AU or pre-sync frame: skip gracefully without killing the stream
                    continue;
                }

                ProcessDecodedAccessUnit(_decoded, resampler, onFrame960);
            }
        }

        internal void ProcessDecodedAccessUnit(
            DecodedAccessUnit decoded,
            SourceRemuxer.PcmTo512FrameAccumulator resampler,
            SourceRemuxer.Frame960Callback onFrame960)
        {
            int nsamp = decoded.SampleLength;
            int chCnt = Math.Min(decoded.ChannelCount, MaxCh);
            if (nsamp <= 0 || chCnt <= 0) return;

            int sr = decoded.SamplingFrequency > 0 ? (int)decoded.SamplingFrequency : 48000;
            SampleRate = sr;
            Channels = chCnt;

            if (decoded.MajorSyncPresent)
                _majorSyncCarriesObjects = decoded.MajorSyncCarriesObjects;

            if (decoded.OamdCount > 0)
            {
                _majorSyncCarriesObjects = true;
                for (int k = 0; k < decoded.OamdCount; k++)
                    ApplyOamd(decoded.OamdPayloads[k], chCnt);
                if (_hasOamd)
                    _ausWaitingForOamd = 0;
                _lastChCount = chCnt;
            }
            else if (_hasOamd && (decoded.SubstreamInfoChanged || (decoded.MajorSyncPresent && !decoded.MajorSyncCarriesObjects) || chCnt != _lastChCount))
            {
                _hasOamd = false;
                _pendingReadIdx = 0;
                _pendingWriteIdx = 0;
                _pendingSampleCursor = 0;
            }
            _lastChCount = chCnt;

            // Hold pre-OAMD AUs on Atmos streams (up to MaxOamdLockWaitAus ~53 ms) so seeks never emit bed-upmix TUs!
            if (!_hasOamd && !ForceBedOnly && _majorSyncCarriesObjects && _ausWaitingForOamd < MaxOamdLockWaitAus)
            {
                _ausWaitingForOamd++;
                OnDroppedPreOamdSamples?.Invoke(nsamp, sr);
                return;
            }

            if (_cachedDetail == null || _cachedDetailOamd != _hasOamd || _cachedDetailCh != chCnt || _cachedDetailSr != sr)
            {
                _cachedDetailOamd = _hasOamd;
                _cachedDetailCh = chCnt;
                _cachedDetailSr = sr;
                _cachedDetail = _hasOamd
                    ? $"TrueHD 4th substream OAMD ({chCnt}ch @ {sr}Hz)"
                    : $"TrueHD channel bed ({chCnt}ch @ {sr}Hz)";
            }

            if (_hasOamd && !ForceBedOnly)
            {
                OnBeforeEmitPcm?.Invoke(true, chCnt, sr);
                _telemetry.RecordFrame(SpatialModes.TrueHdOamd, _cachedDetail);
                RenderOamdFrame(decoded, nsamp, chCnt, sr, resampler, onFrame960);
            }
            else
            {
                OnBeforeEmitPcm?.Invoke(false, chCnt, sr);
                _telemetry.RecordFrame(SpatialModes.BedUpmix, _cachedDetail);
                EmitBedFallbackFrame(decoded, nsamp, chCnt, sr, resampler, onFrame960);
            }
        }

        private static void FillPendingTarget(OamdPayload oamd, int i, int blockIdx, ref PendingTarget dst)
        {
            ref var ob = ref oamd.GetObjectBlock(i, blockIdx);
            bool active = !ob.NotActive && ob.GainDb != OamdTables.GainMinusInfinity;
            dst.Active = active;
            dst.TargetGain = active ? MathF.Pow(10f, ob.GainDb / 20f) : 0f;

            if (ob.InBedOrIsf)
            {
                if (i < oamd.TotalBedSpeakerIndices)
                {
                    dst.IsBed = true;
                    dst.BedLabel = (OamdSpeakerLabel)oamd.BedSpeakerIndices[i];
                    dst.EnableElevation = true;
                    OamdTables.GetSpeakerDamfPosition(dst.BedLabel, out dst.TargetX, out dst.TargetY, out dst.TargetZ);
                }
                else if (oamd.NumIsfObjects > 0 && i >= oamd.NumBedObjects && i < oamd.NumBedObjects + oamd.NumIsfObjects)
                {
                    dst.IsBed = false;
                    dst.EnableElevation = true;
                    GetIsfDamfPosition(i - oamd.NumBedObjects, oamd.NumIsfObjects, out dst.TargetX, out dst.TargetY, out dst.TargetZ);
                }
                else
                {
                    dst.IsBed = true;
                    dst.BedLabel = OamdSpeakerLabel.C;
                    dst.EnableElevation = true;
                    OamdTables.GetSpeakerDamfPosition(OamdSpeakerLabel.C, out dst.TargetX, out dst.TargetY, out dst.TargetZ);
                }
            }
            else
            {
                dst.IsBed = false;
                dst.EnableElevation = ob.EnableElevation;
                dst.TargetX = (float)ob.DamfX;
                dst.TargetY = (float)ob.DamfY;
                dst.TargetZ = ob.EnableElevation ? (float)ob.DamfZ : 0f;
            }
        }

        private static void GetIsfDamfPosition(int isfIndex, int isfCount, out float x, out float y, out float z)
        {
            if (isfCount <= 4)
            {
                float az = (isfIndex * 90.0f - 45.0f) * (MathF.PI / 180.0f);
                x = MathF.Sin(az);
                y = MathF.Cos(az);
                z = 0f;
                return;
            }
            int lowerCount = isfCount / 2;
            if (isfIndex < lowerCount)
            {
                float az = (isfIndex * (360.0f / lowerCount) - 30.0f) * (MathF.PI / 180.0f);
                x = MathF.Sin(az);
                y = MathF.Cos(az);
                z = 0f;
            }
            else
            {
                int upperCount = Math.Max(1, isfCount - lowerCount);
                int ui = isfIndex - lowerCount;
                float az = (ui * (360.0f / upperCount) - 45.0f) * (MathF.PI / 180.0f);
                x = MathF.Sin(az) * 0.7071f;
                y = MathF.Cos(az) * 0.7071f;
                z = 1.0f;
            }
        }

        private void ApplyTargetToChannel(int i, in PendingTarget t, int ramp, bool snapImmediate)
        {
            ref var st = ref _chState[i];
            st.Active = t.Active;
            st.IsBed = t.IsBed;
            st.BedLabel = t.BedLabel;
            st.EnableElevation = t.EnableElevation;
            st.TargetGain = t.TargetGain;
            st.TargetX = t.TargetX;
            st.TargetY = t.TargetY;
            st.TargetZ = t.TargetZ;

            if (snapImmediate || ramp <= 0)
            {
                st.Gain = t.TargetGain;
                st.X = t.TargetX; st.Y = t.TargetY; st.Z = t.TargetZ;
                st.RampRemaining = 0;
            }
            else
            {
                if (t.IsBed)
                {
                    st.X = t.TargetX; st.Y = t.TargetY; st.Z = t.TargetZ;
                }
                st.RampRemaining = ramp;
            }
            UpdateChannelGainsRow(i);
        }

        private void ApplyOamd(OamdPayload oamd, int decodedChannels)
        {
            if (!oamd.HasObjectElement || oamd.NumObjInfoBlocks <= 0) return;
            bool first = !_hasOamd;
            _hasOamd = true;
            int count = Math.Min(Math.Max(oamd.ObjectCount, decodedChannels), MaxCh);

            _pendingReadIdx = 0;
            _pendingWriteIdx = 0;
            _pendingSampleCursor = 0;

            int ramp0 = first ? 0 : oamd.BlockUpdateInfo[0].RampDuration;
            PendingTarget t = default;
            int bedCnt = 0;
            int dynCnt = 0;
            uint bedMask = 0u;
            int heightCnt = 0;
            float hMinY = float.PositiveInfinity;
            float hMaxY = float.NegativeInfinity;
            float hMaxZ = 0f;
            for (int i = 0; i < count; i++)
            {
                FillPendingTarget(oamd, i, 0, ref t);
                ApplyTargetToChannel(i, in t, ramp0, first);
                if (t.Active)
                {
                    if (t.IsBed)
                    {
                        bedCnt++;
                        int lblIdx = (int)t.BedLabel;
                        if ((uint)lblIdx < 32u) bedMask |= (1u << lblIdx);
                    }
                    else
                    {
                        dynCnt++;
                        if (t.EnableElevation && t.TargetZ > 0.25f)
                        {
                            heightCnt++;
                            if (t.TargetY < hMinY) hMinY = t.TargetY;
                            if (t.TargetY > hMaxY) hMaxY = t.TargetY;
                            if (t.TargetZ > hMaxZ) hMaxZ = t.TargetZ;
                        }
                    }
                }
            }
            _telemetry.RecordOamdSnapshot(bedCnt, dynCnt, bedMask, heightCnt, hMinY, hMaxY, hMaxZ);
            for (int i = count; i < MaxCh; i++)
            {
                _chState[i].Active = false;
                _chState[i].Gain = 0f;
                _chState[i].TargetGain = 0f;
                _chState[i].RampRemaining = 0;
            }

            // Queue any additional OAMD sub-blocks (1 .. NumObjInfoBlocks - 1) for scheduled activation
            if (oamd.NumObjInfoBlocks > 1)
            {
                int triggerOffset = Math.Max(oamd.SampleOffset, 0);
                for (int b = 1; b < oamd.NumObjInfoBlocks && _pendingWriteIdx < _pendingSubBlocks.Length; b++)
                {
                    int prevRamp = oamd.BlockUpdateInfo[b - 1].RampDuration;
                    int bofSamples = oamd.BlockUpdateInfo[b].BlockOffsetFactorBits * 32;
                    int step = prevRamp > 0 ? prevRamp : (bofSamples > 0 ? bofSamples : 512);
                    triggerOffset += step;

                    var slot = _pendingSubBlocks[_pendingWriteIdx++];
                    slot.TriggerSampleOffset = triggerOffset;
                    slot.RampSamples = oamd.BlockUpdateInfo[b].RampDuration;
                    slot.ChannelCount = count;
                    for (int i = 0; i < count; i++)
                        FillPendingTarget(oamd, i, b, ref slot.Targets[i]);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void UpdateChannelGainsRow(int ch)
        {
            ref var st = ref _chState[ch];
            var rowFull = _gainsMatrix.AsSpan(ch * 12, 12);
            if ((!st.Active && st.Gain <= 0f) || st.Gain <= 0f)
            {
                rowFull.Clear();
                return;
            }
            if (Render714)
            {
                if (st.IsBed)
                    Spatial512PanMath.ComputeOamdBedSpeakerTo714Gains(st.BedLabel, rowFull);
                else
                    Spatial512PanMath.ComputeDamfTo714Gains(st.X, st.Y, st.Z, st.EnableElevation, rowFull);

                float gain = st.Gain;
                for (int k = 0; k < 12; k++) rowFull[k] *= gain;
            }
            else
            {
                var row8 = rowFull.Slice(0, 8);
                if (st.IsBed)
                    Spatial512PanMath.ComputeOamdBedSpeakerTo512Gains(st.BedLabel, row8);
                else
                    Spatial512PanMath.ComputeDamfTo512Gains(st.X, st.Y, st.Z, st.EnableElevation, row8);

                float gain = st.Gain;
                for (int k = 0; k < 8; k++) row8[k] *= gain;
                rowFull.Slice(8, 4).Clear();
            }
        }

        private void AdvanceOamdRamp(int stepSamples, int chCnt)
        {
            int remaining = stepSamples;
            while (remaining > 0)
            {
                int chunk = remaining;
                if (_pendingReadIdx < _pendingWriteIdx)
                {
                    int dist = _pendingSubBlocks[_pendingReadIdx].TriggerSampleOffset - _pendingSampleCursor;
                    if (dist <= 0)
                    {
                        var blk = _pendingSubBlocks[_pendingReadIdx++];
                        for (int i = 0; i < blk.ChannelCount; i++)
                            ApplyTargetToChannel(i, in blk.Targets[i], blk.RampSamples, snapImmediate: false);
                        continue;
                    }
                    if (dist < chunk) chunk = dist;
                }

                for (int c = 0; c < chCnt; c++)
                {
                    ref var st = ref _chState[c];
                    if (st.RampRemaining > 0)
                    {
                        float frac = chunk >= st.RampRemaining ? 1f : (float)chunk / st.RampRemaining;
                        st.Gain += (st.TargetGain - st.Gain) * frac;
                        st.X += (st.TargetX - st.X) * frac;
                        st.Y += (st.TargetY - st.Y) * frac;
                        st.Z += (st.TargetZ - st.Z) * frac;
                        st.RampRemaining = Math.Max(0, st.RampRemaining - chunk);
                        UpdateChannelGainsRow(c);
                    }
                }
                _pendingSampleCursor += chunk;
                remaining -= chunk;

                while (_pendingReadIdx < _pendingWriteIdx && _pendingSampleCursor >= _pendingSubBlocks[_pendingReadIdx].TriggerSampleOffset)
                {
                    var blk = _pendingSubBlocks[_pendingReadIdx++];
                    for (int i = 0; i < blk.ChannelCount; i++)
                        ApplyTargetToChannel(i, in blk.Targets[i], blk.RampSamples, snapImmediate: false);
                }
            }
        }

        private void RenderOamdFrame(
            DecodedAccessUnit decoded,
            int nsamp,
            int chCnt,
            int sr,
            SourceRemuxer.PcmTo512FrameAccumulator resampler,
            SourceRemuxer.Frame960Callback onFrame960)
        {
            // Advance per-AU ramp & any scheduled multi-block OAMD sub-blocks cleanly (zero GC!)
            AdvanceOamdRamp(nsamp, chCnt);

            int[] pcm = decoded.PcmData;
            if (Render714)
            {
                int p0 = 0, p1 = 0, p2 = 0, p3 = 0, p4 = 0, p5 = 0;
                int p6 = 0, p7 = 0, p8 = 0, p9 = 0, p10 = 0, p11 = 0;
                for (int s = 0; s < nsamp; s++)
                {
                    float o0 = 0f, o1 = 0f, o2 = 0f, o3 = 0f, o4 = 0f, o5 = 0f;
                    float o6 = 0f, o7 = 0f, o8 = 0f, o9 = 0f, o10 = 0f, o11 = 0f;
                    int sBase = s << 4;
                    for (int c = 0; c < chCnt; c++)
                    {
                        if (_chState[c].Gain <= 0f) continue;
                        float v = pcm[sBase + c];
                        if (v == 0f) continue;
                        int gBase = c * 12;
                        o0 += v * _gainsMatrix[gBase + 0];
                        o1 += v * _gainsMatrix[gBase + 1];
                        o2 += v * _gainsMatrix[gBase + 2];
                        o3 += v * _gainsMatrix[gBase + 3];
                        o4 += v * _gainsMatrix[gBase + 4];
                        o5 += v * _gainsMatrix[gBase + 5];
                        o6 += v * _gainsMatrix[gBase + 6];
                        o7 += v * _gainsMatrix[gBase + 7];
                        o8 += v * _gainsMatrix[gBase + 8];
                        o9 += v * _gainsMatrix[gBase + 9];
                        o10 += v * _gainsMatrix[gBase + 10];
                        o11 += v * _gainsMatrix[gBase + 11];
                    }
                    int dst = s * 12;
                    short s0 = Spatial512PanMath.Clamp24ToShort(o0);
                    short s1 = Spatial512PanMath.Clamp24ToShort(o1);
                    short s2 = Spatial512PanMath.Clamp24ToShort(o2);
                    short s3 = Spatial512PanMath.Clamp24ToShort(o3);
                    short s4 = Spatial512PanMath.Clamp24ToShort(o4);
                    short s5 = Spatial512PanMath.Clamp24ToShort(o5);
                    short s6 = Spatial512PanMath.Clamp24ToShort(o6);
                    short s7 = Spatial512PanMath.Clamp24ToShort(o7);
                    short s8 = Spatial512PanMath.Clamp24ToShort(o8);
                    short s9 = Spatial512PanMath.Clamp24ToShort(o9);
                    short s10 = Spatial512PanMath.Clamp24ToShort(o10);
                    short s11 = Spatial512PanMath.Clamp24ToShort(o11);
                    _out714Scratch[dst + 0] = s0;
                    _out714Scratch[dst + 1] = s1;
                    _out714Scratch[dst + 2] = s2;
                    _out714Scratch[dst + 3] = s3;
                    _out714Scratch[dst + 4] = s4;
                    _out714Scratch[dst + 5] = s5;
                    _out714Scratch[dst + 6] = s6;
                    _out714Scratch[dst + 7] = s7;
                    _out714Scratch[dst + 8] = s8;
                    _out714Scratch[dst + 9] = s9;
                    _out714Scratch[dst + 10] = s10;
                    _out714Scratch[dst + 11] = s11;
                    int a;
                    a = s0 < 0 ? -(int)s0 : (int)s0; if (a > p0) p0 = a;
                    a = s1 < 0 ? -(int)s1 : (int)s1; if (a > p1) p1 = a;
                    a = s2 < 0 ? -(int)s2 : (int)s2; if (a > p2) p2 = a;
                    a = s3 < 0 ? -(int)s3 : (int)s3; if (a > p3) p3 = a;
                    a = s4 < 0 ? -(int)s4 : (int)s4; if (a > p4) p4 = a;
                    a = s5 < 0 ? -(int)s5 : (int)s5; if (a > p5) p5 = a;
                    a = s6 < 0 ? -(int)s6 : (int)s6; if (a > p6) p6 = a;
                    a = s7 < 0 ? -(int)s7 : (int)s7; if (a > p7) p7 = a;
                    a = s8 < 0 ? -(int)s8 : (int)s8; if (a > p8) p8 = a;
                    a = s9 < 0 ? -(int)s9 : (int)s9; if (a > p9) p9 = a;
                    a = s10 < 0 ? -(int)s10 : (int)s10; if (a > p10) p10 = a;
                    a = s11 < 0 ? -(int)s11 : (int)s11; if (a > p11) p11 = a;
                }
                _telemetry.UpdateOut12Peaks(p0, p1, p2, p3, p4, p5, p6, p7, p8, p9, p10, p11);

                resampler.ReconfigureIfChanged(sr, 12);
                resampler.PushNative714Shorts(_out714Scratch.AsSpan(0, nsamp * 12), nsamp, onFrame960);
                return;
            }

            int q0 = 0, q1 = 0, q2 = 0, q3 = 0, q6 = 0, q7 = 0, q10 = 0, q11 = 0;
            for (int s = 0; s < nsamp; s++)
            {
                float o0 = 0f, o1 = 0f, o2 = 0f, o3 = 0f, o4 = 0f, o5 = 0f, o6 = 0f, o7 = 0f;
                int sBase = s << 4;
                for (int c = 0; c < chCnt; c++)
                {
                    if (_chState[c].Gain <= 0f) continue;
                    float v = pcm[sBase + c];
                    if (v == 0f) continue;
                    int gBase = c * 12;
                    o0 += v * _gainsMatrix[gBase + 0];
                    o1 += v * _gainsMatrix[gBase + 1];
                    o2 += v * _gainsMatrix[gBase + 2];
                    o3 += v * _gainsMatrix[gBase + 3];
                    o4 += v * _gainsMatrix[gBase + 4];
                    o5 += v * _gainsMatrix[gBase + 5];
                    o6 += v * _gainsMatrix[gBase + 6];
                    o7 += v * _gainsMatrix[gBase + 7];
                }
                int dst = s * 8;
                short s0 = Spatial512PanMath.Clamp24ToShort(o0);
                short s1 = Spatial512PanMath.Clamp24ToShort(o1);
                short s2 = Spatial512PanMath.Clamp24ToShort(o2);
                short s3 = Spatial512PanMath.Clamp24ToShort(o3);
                short s4 = Spatial512PanMath.Clamp24ToShort(o4);
                short s5 = Spatial512PanMath.Clamp24ToShort(o5);
                short s6 = Spatial512PanMath.Clamp24ToShort(o6);
                short s7 = Spatial512PanMath.Clamp24ToShort(o7);
                _out512Scratch[dst + 0] = s0;
                _out512Scratch[dst + 1] = s1;
                _out512Scratch[dst + 2] = s2;
                _out512Scratch[dst + 3] = s3;
                _out512Scratch[dst + 4] = s4;
                _out512Scratch[dst + 5] = s5;
                _out512Scratch[dst + 6] = s6;
                _out512Scratch[dst + 7] = s7;
                int a;
                a = s0 < 0 ? -(int)s0 : (int)s0; if (a > q0) q0 = a;
                a = s1 < 0 ? -(int)s1 : (int)s1; if (a > q1) q1 = a;
                a = s2 < 0 ? -(int)s2 : (int)s2; if (a > q2) q2 = a;
                a = s3 < 0 ? -(int)s3 : (int)s3; if (a > q3) q3 = a;
                a = s4 < 0 ? -(int)s4 : (int)s4; if (a > q6) q6 = a;
                a = s5 < 0 ? -(int)s5 : (int)s5; if (a > q7) q7 = a;
                a = s6 < 0 ? -(int)s6 : (int)s6; if (a > q10) q10 = a;
                a = s7 < 0 ? -(int)s7 : (int)s7; if (a > q11) q11 = a;
            }
            _telemetry.UpdateOut12Peaks(q0, q1, q2, q3, 0, 0, q6, q7, 0, 0, q10, q11);

            resampler.ReconfigureIfChanged(sr, 8);
            resampler.PushNative512Shorts(_out512Scratch.AsSpan(0, nsamp * 8), nsamp, onFrame960);
        }

        private void EmitBedFallbackFrame(
            DecodedAccessUnit decoded,
            int nsamp,
            int chCnt,
            int sr,
            SourceRemuxer.PcmTo512FrameAccumulator resampler,
            SourceRemuxer.Frame960Callback onFrame960)
        {
            int outCh = chCnt >= 8 ? 8 : (chCnt >= 6 ? 6 : (chCnt >= 2 ? 2 : 1));
            int[] pcm = decoded.PcmData;
            int lblCnt = decoded.ChannelLabelCount;

            // Map decoded TrueHD channel indices into SMPTE bed order (FL, FR, FC, LFE, BL, BR, SL, SR)
            Span<int> smpteMap = stackalloc int[8];
            for (int i = 0; i < 8; i++) smpteMap[i] = -1;
            if (lblCnt > 0)
            {
                for (int c = 0; c < chCnt && c < lblCnt; c++)
                {
                    int slot = MapTrueHdLabelToSmpte(decoded.ChannelLabels[c], outCh);
                    if (slot >= 0 && slot < outCh && smpteMap[slot] < 0)
                        smpteMap[slot] = c;
                }
            }
            for (int i = 0; i < outCh; i++)
            {
                if (smpteMap[i] < 0 && i < chCnt) smpteMap[i] = i;
            }

            for (int s = 0; s < nsamp; s++)
            {
                int sBase = s << 4;
                int dBase = s * outCh;
                for (int c = 0; c < outCh; c++)
                {
                    int srcIdx = smpteMap[c];
                    int v24 = srcIdx >= 0 ? pcm[sBase + srcIdx] : 0;
                    int v16 = (v24 + 128) >> 8;
                    _bedScratch[dBase + c] = (short)Math.Clamp(v16, short.MinValue, short.MaxValue);
                }
            }

            resampler.ReconfigureIfChanged(sr, outCh);
            resampler.PushInterleavedShorts(_bedScratch.AsSpan(0, nsamp * outCh), nsamp, onFrame960);
        }

        private static int MapTrueHdLabelToSmpte(ChannelLabel lbl, int outCh)
        {
            return lbl switch
            {
                ChannelLabel.L => 0,
                ChannelLabel.R => 1,
                ChannelLabel.C => 2,
                ChannelLabel.LFE => 3,
                ChannelLabel.Lb => outCh >= 8 ? 4 : 4,
                ChannelLabel.Rb => outCh >= 8 ? 5 : 5,
                ChannelLabel.Ls => outCh >= 8 ? 6 : 4,
                ChannelLabel.Rs => outCh >= 8 ? 7 : 5,
                ChannelLabel.Lsd => outCh >= 8 ? 6 : 4,
                ChannelLabel.Rsd => outCh >= 8 ? 7 : 5,
                _ => -1
            };
        }

        public void Dispose() { }
    }

    /// <summary>
    /// Hybrid DTS:X XLL-X / D0-D4 + 7.1 Bed pipeline for Phase 1.5 (/stream.mp4):
    /// Pairs a synchronous 24-bit libavcodec (Arch A1) or PTS/frame-index-aligned GStreamer ffdec_dca (Arch A2)
    /// bed decoder with VetroDcaXll.BareXllChannelSetDecoder, enforcing the F0 recovery gate and exact Q15 unfold.
    /// </summary>
    internal sealed unsafe class DtsX512Pipeline : IDisposable
    {
        private const int RingSize = 512;
        private const float InvSqrt2 = 0.70710678f;

        // SMPTE 7.1 [FL, FR, FC, LFE, BL, BR, SL, SR] -> DCA speaker index [1, 2, 0, 5, 7, 8, 3, 4]
        private static readonly int[] Smpte71ToDcaSpeaker = { 1, 2, 0, 5, 7, 8, 3, 4 };
        // SMPTE 5.1 [FL, FR, FC, LFE, SL, SR] -> DCA speaker index [1, 2, 0, 5, 3, 4]
        private static readonly int[] Smpte51ToDcaSpeaker = { 1, 2, 0, 5, 3, 4 };

        private sealed class XllRingSlot
        {
            public bool Valid;
            public bool IsF0Recovery;
            public long TargetBedFrameIdx;
            public DtsXProfile Profile;
            public int ChannelCount;
            public int FrameSamples;
            public int SampleRate;
            public readonly int[][] Channels24 = new int[BareXllChannelSetDecoder.MaxChannels][];
            public readonly XMetadata Metadata = new XMetadata();
            public readonly FoldPlan FoldPlan = new FoldPlan();

            public XllRingSlot()
            {
                for (int c = 0; c < Channels24.Length; c++)
                    Channels24[c] = new int[1024];
            }
        }

        private readonly IAudioFrameDecoder _bedDecoder;
        private readonly IAudioFrameDecoder24? _bedDecoder24;
        private readonly BareXllChannelSetDecoder _xll;
        private readonly XllRingSlot?[] _ring;
        private readonly SpatialTelemetryState _telemetry;
        private readonly List<int> _bedS24Scratch = new List<int>(16384);
        private readonly List<short> _bedS16Scratch = new List<short>(16384);
        private readonly int[] _bedFifo24 = new int[8 * 16384];
        private readonly int[][] _bedPlanar = new int[8][];
        private readonly short[] _out512Scratch = new short[4096 * 8];
        private readonly short[] _out714Scratch = new short[4096 * 12];
        private readonly short[] _fallbackS16Scratch = new short[4096 * 8];

        private int _bedFifoFrames;
        private int _bedChannels = 8;
        private int _bedSampleRate = 48000;
        private int _ringHead;
        private int _ringCount;
        private long _pktIndex;
        private long _bedFrameIndex;
        private int _xllLockedFrames;
        private int _lastPbrResetCount;
        private int _consecutiveBadUnfoldFrames;
        private bool _phaseDesyncTripped;
        private int _frameSamples = 512;
        private string? _cachedDetail;
        private DtsXProfile _cachedDetailProfile;
        private int _cachedDetailCh;
        private int _cachedDetailSr;

        public string BackendName { get; }
        public int BedChannels => _bedChannels;
        public int BedSampleRate => _bedSampleRate;
        public bool HasDecodedBed => _bedFrameIndex > 0;
        public bool Render714 { get; set; }
        public bool ForceBedOnly { get; set; }
        public Action<bool, int, int>? OnBeforeEmitPcm { get; set; }
        internal bool PhaseDesyncTripped => _phaseDesyncTripped;

        public DtsX512Pipeline(
            IAudioFrameDecoder bedDecoder,
            bool enableDtsXObjects,
            SpatialTelemetryState telemetry,
            bool render714 = false,
            bool forceBedOnly = false)
        {
            _bedDecoder = bedDecoder;
            _bedDecoder24 = bedDecoder as IAudioFrameDecoder24;
            _telemetry = telemetry;
            Render714 = render714;
            ForceBedOnly = forceBedOnly;
            _xll = new BareXllChannelSetDecoder { EnableAlternateProfiles = enableDtsXObjects };
            _ring = new XllRingSlot?[RingSize];
            for (int c = 0; c < 8; c++) _bedPlanar[c] = new int[4096];

            string arch = _bedDecoder.IsSynchronous && _bedDecoder24 != null
                ? $"A1-{bedDecoder.BackendName}-s24"
                : $"A2-{bedDecoder.BackendName}";
            BackendName = $"{arch}+VetroDcaXll";
            _telemetry.BedDecoderArch = arch;
        }

        public void PushPacket(
            ReadOnlySpan<byte> dtsPacket,
            SourceRemuxer.PcmTo512FrameAccumulator resampler,
            SourceRemuxer.Frame960Callback onFrame960)
        {
            if (dtsPacket.IsEmpty) return;

            // Drop unframed/corrupt garbage packets before feeding EITHER decoder so bed & XLL frame indices never drift!
            if (!DtsSyncFramer.TryReadNextFrame(dtsPacket, 0, out _))
                return;

            // 1. Feed XLL-X / D0-D4 side decoder
            bool xllOk = _xll.FeedAccessUnit(dtsPacket);
            if (_xll.PbrResetCount != _lastPbrResetCount)
            {
                _lastPbrResetCount = _xll.PbrResetCount;
                _xllLockedFrames = 0;
            }
            bool isF0Recovery = false;
            if (xllOk && _xll.FrameSamples > 0 && _xll.ChannelCount > 0)
            {
                _frameSamples = _xll.FrameSamples;
                _xllLockedFrames++;
                // First decoded XLL frame after start/seek/PBR-reset is ALWAYS FFmpeg's F0 XLL recovery frame!
                isF0Recovery = _xllLockedFrames == 1;
            }
            else if (!xllOk && _xllLockedFrames > 0)
            {
                // Gap in XLL stream -> re-arm 1-frame F0 recovery gate on next XLL lock
                _xllLockedFrames = 0;
            }

            // 2. Feed 7.1 / 5.1 bed decoder
            if (_bedDecoder.IsSynchronous)
            {
                // Arch A1 synchronous 1:1 lock: decode bed FIRST; only advance _pktIndex & enqueue XLL if bed emitted PCM!
                if (_bedDecoder24 != null)
                {
                    _bedS24Scratch.Clear();
                    _bedDecoder24.DecodePacket24(dtsPacket, _bedS24Scratch, out int decCh, out int decSr);
                    if (_bedS24Scratch.Count > 0)
                    {
                        long thisPkt = _pktIndex++;
                        if (xllOk && _xll.FrameSamples > 0 && _xll.ChannelCount > 0)
                            EnqueueXllSnapshot(thisPkt, isF0Recovery);
                        AppendBed24Samples(_bedS24Scratch, decCh, decSr, resampler, onFrame960);
                    }
                    else if (xllOk)
                    {
                        _xllLockedFrames = 0;
                    }
                }
                else
                {
                    _bedS16Scratch.Clear();
                    _bedDecoder.DecodePacket(dtsPacket, _bedS16Scratch, out int decCh, out int decSr);
                    if (_bedS16Scratch.Count > 0)
                    {
                        long thisPkt = _pktIndex++;
                        if (xllOk && _xll.FrameSamples > 0 && _xll.ChannelCount > 0)
                            EnqueueXllSnapshot(thisPkt, isF0Recovery);
                        AppendBed16Samples(_bedS16Scratch, decCh, decSr, resampler, onFrame960);
                    }
                    else if (xllOk)
                    {
                        _xllLockedFrames = 0;
                    }
                }
            }
            else
            {
                // Arch A2 / FFmpeg CLI async pipe: enqueue XLL at monotonic packet index and feed bed decoder
                long thisPkt = _pktIndex++;
                if (xllOk && _xll.FrameSamples > 0 && _xll.ChannelCount > 0)
                    EnqueueXllSnapshot(thisPkt, isF0Recovery);

                if (_bedDecoder24 != null)
                {
                    _bedS24Scratch.Clear();
                    _bedDecoder24.DecodePacket24(dtsPacket, _bedS24Scratch, out int decCh, out int decSr);
                    if (_bedS24Scratch.Count > 0)
                        AppendBed24Samples(_bedS24Scratch, decCh, decSr, resampler, onFrame960);
                }
                else
                {
                    _bedS16Scratch.Clear();
                    _bedDecoder.DecodePacket(dtsPacket, _bedS16Scratch, out int decCh, out int decSr);
                    if (_bedS16Scratch.Count > 0)
                        AppendBed16Samples(_bedS16Scratch, decCh, decSr, resampler, onFrame960);
                }
            }
        }

        public void Flush(
            SourceRemuxer.PcmTo512FrameAccumulator resampler,
            SourceRemuxer.Frame960Callback onFrame960)
        {
            if (_bedDecoder24 != null)
            {
                _bedS24Scratch.Clear();
                _bedDecoder24.Flush24(_bedS24Scratch, out int decCh, out int decSr);
                if (_bedS24Scratch.Count > 0)
                    AppendBed24Samples(_bedS24Scratch, decCh, decSr, resampler, onFrame960);
            }
            else
            {
                _bedS16Scratch.Clear();
                _bedDecoder.Flush(_bedS16Scratch, out int decCh, out int decSr);
                if (_bedS16Scratch.Count > 0)
                    AppendBed16Samples(_bedS16Scratch, decCh, decSr, resampler, onFrame960);
            }

            // Flush any partial residual bed samples as bed-upmix
            if (_bedFifoFrames > 0)
            {
                EmitBedFifoChunkFallback(_bedFifoFrames, resampler, onFrame960);
                _bedFifoFrames = 0;
            }
        }

        private void EnqueueXllSnapshot(long targetBedFrameIdx, bool isF0Recovery)
        {
            if (_ringCount == 0) _ringHead = 0;
            if (_ringCount >= RingSize)
            {
                _ringHead = (_ringHead + 1) % RingSize;
                _ringCount--;
            }
            int tail = (_ringHead + _ringCount) % RingSize;
            var slot = _ring[tail] ?? (_ring[tail] = new XllRingSlot());
            slot.Valid = true;
            slot.IsF0Recovery = isF0Recovery;
            slot.TargetBedFrameIdx = targetBedFrameIdx;
            slot.Profile = _xll.ActiveProfile;
            slot.ChannelCount = _xll.ChannelCount;
            slot.FrameSamples = _xll.FrameSamples;
            slot.SampleRate = _xll.SampleRate > 0 ? _xll.SampleRate : 48000;

            int nsamp = _xll.FrameSamples;
            for (int c = 0; c < _xll.ChannelCount; c++)
            {
                if (slot.Channels24[c].Length < nsamp)
                    slot.Channels24[c] = new int[nsamp];
                Array.Copy(_xll.GetChannel(c), 0, slot.Channels24[c], 0, nsamp);
            }

            // Copy metadata & FoldPlan (value-copy into pre-allocated slot, 0 GC!)
            CopyMetadata(_xll.Metadata, slot.Metadata);
            CopyFoldPlan(_xll.FoldPlan, slot.FoldPlan);
            _ringCount++;
        }

        private static void CopyMetadata(XMetadata src, XMetadata dst)
        {
            dst.Profile = src.Profile;
            dst.SourceCount = src.SourceCount;
            dst.ReferenceCount = src.ReferenceCount;
            dst.RenderedMask = src.RenderedMask;
            dst.DirectMask = src.DirectMask;
            Array.Copy(src.ReferenceSpeakers, dst.ReferenceSpeakers, XMetadata.ReferenceChannels);
            Array.Copy(src.Sources, dst.Sources, XMetadata.MaxSources);
        }

        private static void CopyFoldPlan(FoldPlan src, FoldPlan dst)
        {
            dst.SourceCount = src.SourceCount;
            dst.UnknownMask = src.UnknownMask;
            Array.Copy(src.Gains, dst.Gains, src.Gains.Length);
            Array.Copy(src.Q15Steps, dst.Q15Steps, src.Q15Steps.Length);
            Array.Copy(src.Slope, dst.Slope, src.Slope.Length);
            Array.Copy(src.Used, dst.Used, src.Used.Length);
            Array.Copy(src.Q15Mask, dst.Q15Mask, src.Q15Mask.Length);
        }

        private void AppendBed24Samples(
            List<int> interleaved24,
            int ch,
            int sr,
            SourceRemuxer.PcmTo512FrameAccumulator resampler,
            SourceRemuxer.Frame960Callback onFrame960)
        {
            if (ch <= 0 || ch > 8) return;
            if (ch != _bedChannels || sr != _bedSampleRate)
            {
                if (_bedFifoFrames > 0)
                {
                    EmitBedFifoChunkFallback(_bedFifoFrames, resampler, onFrame960);
                    _bedFifoFrames = 0;
                }
                _bedChannels = ch;
                _bedSampleRate = sr > 0 ? sr : 48000;
            }

            int totalFrames = interleaved24.Count / ch;
            int offset = 0;
            int maxFifoFrames = _bedFifo24.Length / ch;

            while (offset < totalFrames)
            {
                int canCopy = Math.Min(totalFrames - offset, maxFifoFrames - _bedFifoFrames);
                int dstBase = _bedFifoFrames * ch;
                int srcBase = offset * ch;
                for (int i = 0; i < canCopy * ch; i++)
                    _bedFifo24[dstBase + i] = interleaved24[srcBase + i];
                _bedFifoFrames += canCopy;
                offset += canCopy;

                DrainPairedBedFrames(resampler, onFrame960);
            }
        }

        private void AppendBed16Samples(
            List<short> interleaved16,
            int ch,
            int sr,
            SourceRemuxer.PcmTo512FrameAccumulator resampler,
            SourceRemuxer.Frame960Callback onFrame960)
        {
            if (ch <= 0 || ch > 8) return;
            if (ch != _bedChannels || sr != _bedSampleRate)
            {
                if (_bedFifoFrames > 0)
                {
                    EmitBedFifoChunkFallback(_bedFifoFrames, resampler, onFrame960);
                    _bedFifoFrames = 0;
                }
                _bedChannels = ch;
                _bedSampleRate = sr > 0 ? sr : 48000;
            }

            int totalFrames = interleaved16.Count / ch;
            int offset = 0;
            int maxFifoFrames = _bedFifo24.Length / ch;

            while (offset < totalFrames)
            {
                int canCopy = Math.Min(totalFrames - offset, maxFifoFrames - _bedFifoFrames);
                int dstBase = _bedFifoFrames * ch;
                int srcBase = offset * ch;
                for (int i = 0; i < canCopy * ch; i++)
                    _bedFifo24[dstBase + i] = interleaved16[srcBase + i] << 8;
                _bedFifoFrames += canCopy;
                offset += canCopy;

                DrainPairedBedFrames(resampler, onFrame960);
            }
        }

        private void DrainPairedBedFrames(
            SourceRemuxer.PcmTo512FrameAccumulator resampler,
            SourceRemuxer.Frame960Callback onFrame960)
        {
            int frameLen = _frameSamples > 0 ? _frameSamples : 512;
            while (_bedFifoFrames >= frameLen)
            {
                long curIdx = _bedFrameIndex++;

                // Advance ring past any stale slots older than curIdx
                while (_ringCount > 0 && _ring[_ringHead] != null && _ring[_ringHead]!.TargetBedFrameIdx < curIdx)
                {
                    _ring[_ringHead]!.Valid = false;
                    _ringHead = (_ringHead + 1) % RingSize;
                    _ringCount--;
                }

                XllRingSlot? matched = null;
                if (_ringCount > 0 && _ring[_ringHead] != null && _ring[_ringHead]!.TargetBedFrameIdx == curIdx)
                {
                    matched = _ring[_ringHead];
                    _ringHead = (_ringHead + 1) % RingSize;
                    _ringCount--;
                }
                if (_ringCount == 0) _ringHead = 0;

                bool f0Blocked = matched != null && matched.IsF0Recovery;
                bool bedLayoutOk = matched != null &&
                    ((_bedChannels == 8 && matched.Metadata.ReferenceCount == 8) ||
                     (_bedChannels == 6 && matched.Metadata.ReferenceCount == 6));
                if (!ForceBedOnly && matched != null && matched.Valid && !f0Blocked && !_phaseDesyncTripped && bedLayoutOk &&
                    matched.FrameSamples == frameLen && !matched.FoldPlan.HasUnknown)
                {
                    OnBeforeEmitPcm?.Invoke(true, _bedChannels, _bedSampleRate);
                    RenderUnfoldedDtsXFrame(matched, frameLen, resampler, onFrame960);
                }
                else
                {
                    if (f0Blocked) _telemetry.RecordF0Gate();
                    OnBeforeEmitPcm?.Invoke(false, _bedChannels, _bedSampleRate);
                    EmitBedFifoChunkFallback(frameLen, resampler, onFrame960);
                    string detail = f0Blocked
                        ? "F0 XLL recovery gate (bed-upmix)"
                        : (_phaseDesyncTripped ? "xll-phase-desync-fallback" : (_xll.LastError ?? "DTS bed-upmix"));
                    _telemetry.RecordFrame(SpatialModes.BedUpmix, detail);
                }

                // Shift remaining FIFO frames down
                int rem = _bedFifoFrames - frameLen;
                if (rem > 0)
                    Buffer.BlockCopy(_bedFifo24, frameLen * _bedChannels * sizeof(int), _bedFifo24, 0, rem * _bedChannels * sizeof(int));
                _bedFifoFrames = rem;
            }
        }

        private void RenderUnfoldedDtsXFrame(
            XllRingSlot slot,
            int nSamples,
            SourceRemuxer.PcmTo512FrameAccumulator resampler,
            SourceRemuxer.Frame960Callback onFrame960)
        {
            int bedCh = _bedChannels;
            int[] dcaMap = bedCh == 6 ? Smpte51ToDcaSpeaker : Smpte71ToDcaSpeaker;

            // 1. De-interleave 8-ch (7.1) or 6-ch (5.1) SMPTE bed into planar 24-bit buffers
            for (int s = 0; s < nSamples; s++)
            {
                int b = s * bedCh;
                for (int c = 0; c < bedCh; c++)
                    _bedPlanar[c][s] = _bedFifo24[b + c];
            }

            // Measure pre-unfold bed energy on touched channels + height energy for phase-desync guard
            double rawTouchedEnergy = 0.0;
            double unfoldedTouchedEnergy = 0.0;
            double heightEnergy = 0.0;
            for (int f = 0; f < slot.Metadata.SourceCount && f < slot.ChannelCount; f++)
            {
                int[] chArr = slot.Channels24[f];
                for (int s = 0; s < nSamples; s++)
                {
                    double v = chArr[s] * (1.0 / 256.0);
                    heightEnergy += v * v;
                }
            }

            // 2. Exact Q15 (or mode-0 ramped) bed unfold
            for (int c = 0; c < bedCh; c++)
            {
                int dcaSpk = dcaMap[c];
                if (!slot.FoldPlan.Touches(dcaSpk)) continue;
                int[] bp = _bedPlanar[c];
                for (int s = 0; s < nSamples; s++)
                {
                    double v = bp[s] * (1.0 / 256.0);
                    rawTouchedEnergy += v * v;
                }
                fixed (int* bedPtr = bp)
                {
                    slot.FoldPlan.CleanChannel24InPlace(dcaSpk, bedPtr, slot.Channels24, nSamples);
                }
                for (int s = 0; s < nSamples; s++)
                {
                    double v = bp[s] * (1.0 / 256.0);
                    unfoldedTouchedEnergy += v * v;
                }
            }

            // Phase-desync fail-closed guard: subtracting an out-of-phase height increases bed energy by ~g^2*E(h)
            if (heightEnergy > 64.0 * 64.0 * nSamples && rawTouchedEnergy > 1.0)
            {
                if (unfoldedTouchedEnergy > rawTouchedEnergy + 0.25 * heightEnergy)
                {
                    _consecutiveBadUnfoldFrames++;
                    if (_consecutiveBadUnfoldFrames >= 8)
                    {
                        _phaseDesyncTripped = true;
                        EmitBedFifoChunkFallback(nSamples, resampler, onFrame960);
                        _telemetry.RecordFrame(SpatialModes.BedUpmix, "xll-phase-desync-fallback");
                        return;
                    }
                }
                else
                {
                    _consecutiveBadUnfoldFrames = 0;
                }
            }

            // 3 & 4. Mix unfolded bed + discrete heights/objects into IAMF 7.1.4 (12ch) or legacy 5.1.2 (8ch)
            int srcCount = slot.Metadata.SourceCount;
            bool hasObjects = false;
            int[] fl = _bedPlanar[0], fr = _bedPlanar[1], fc = _bedPlanar[2], lfe = _bedPlanar[3];
            int[] bl = _bedPlanar[4], br = _bedPlanar[5];
            int[] sl = bedCh == 8 ? _bedPlanar[6] : _bedPlanar[4];
            int[] sr = bedCh == 8 ? _bedPlanar[7] : _bedPlanar[5];
            bool hasBack = bedCh == 8;

            if (Render714)
            {
                // Full 12-channel discrete IAMF 7.1.4: [FL,FR,SL,SR,BL,BR,TFL,TFR,TBL,TBR,FC,LFE]
                Span<float> srcGains = stackalloc float[XMetadata.MaxSources * 12];
                srcGains.Clear();
                for (int f = 0; f < srcCount && f < slot.ChannelCount; f++)
                {
                    ref SourceMetadata sm = ref slot.Metadata.Sources[f];
                    if (!sm.Present) continue;
                    var row = srcGains.Slice(f * 12, 12);
                    if (!sm.IsObject)
                    {
                        switch (sm.HeightSpeaker)
                        {
                            case DtsXHeightSpeaker.TopFrontLeft: row[6] = 1f; break;
                            case DtsXHeightSpeaker.TopFrontRight: row[7] = 1f; break;
                            case DtsXHeightSpeaker.TopBackLeft: row[8] = 1f; break;
                            case DtsXHeightSpeaker.TopBackRight: row[9] = 1f; break;
                        }
                    }
                    else
                    {
                        hasObjects = true;
                        Spatial512PanMath.ComputeSphericalTo714Gains(sm.Position.AzimuthDegrees, sm.Position.ElevationDegrees, row);
                    }
                }

                for (int s = 0; s < nSamples; s++)
                {
                    float o0 = fl[s];
                    float o1 = fr[s];
                    float o2 = sl[s];
                    float o3 = sr[s];
                    float o4 = hasBack ? bl[s] : 0f;
                    float o5 = hasBack ? br[s] : 0f;
                    float o6 = 0f, o7 = 0f, o8 = 0f, o9 = 0f;
                    float o10 = fc[s];
                    float o11 = lfe[s];

                    for (int f = 0; f < srcCount && f < slot.ChannelCount; f++)
                    {
                        float hv = slot.Channels24[f][s];
                        if (hv == 0f) continue;
                        int gb = f * 12;
                        o0 += hv * srcGains[gb + 0];
                        o1 += hv * srcGains[gb + 1];
                        o2 += hv * srcGains[gb + 2];
                        o3 += hv * srcGains[gb + 3];
                        o4 += hv * srcGains[gb + 4];
                        o5 += hv * srcGains[gb + 5];
                        o6 += hv * srcGains[gb + 6];
                        o7 += hv * srcGains[gb + 7];
                        o8 += hv * srcGains[gb + 8];
                        o9 += hv * srcGains[gb + 9];
                        o10 += hv * srcGains[gb + 10];
                        o11 += hv * srcGains[gb + 11];
                    }

                    int d = s * 12;
                    _out714Scratch[d + 0] = Spatial512PanMath.Clamp24ToShort(o0);
                    _out714Scratch[d + 1] = Spatial512PanMath.Clamp24ToShort(o1);
                    _out714Scratch[d + 2] = Spatial512PanMath.Clamp24ToShort(o2);
                    _out714Scratch[d + 3] = Spatial512PanMath.Clamp24ToShort(o3);
                    _out714Scratch[d + 4] = Spatial512PanMath.Clamp24ToShort(o4);
                    _out714Scratch[d + 5] = Spatial512PanMath.Clamp24ToShort(o5);
                    _out714Scratch[d + 6] = Spatial512PanMath.Clamp24ToShort(o6);
                    _out714Scratch[d + 7] = Spatial512PanMath.Clamp24ToShort(o7);
                    _out714Scratch[d + 8] = Spatial512PanMath.Clamp24ToShort(o8);
                    _out714Scratch[d + 9] = Spatial512PanMath.Clamp24ToShort(o9);
                    _out714Scratch[d + 10] = Spatial512PanMath.Clamp24ToShort(o10);
                    _out714Scratch[d + 11] = Spatial512PanMath.Clamp24ToShort(o11);
                }

                resampler.ReconfigureIfChanged(_bedSampleRate, 12);
                resampler.PushNative714Shorts(_out714Scratch.AsSpan(0, nSamples * 12), nSamples, onFrame960);
            }
            else
            {
                // Legacy 5.1.2 [FL, FR, SL, SR, TFL, TFR, FC, LFE]
                Span<float> srcGains = stackalloc float[XMetadata.MaxSources * 8];
                srcGains.Clear();
                for (int f = 0; f < srcCount && f < slot.ChannelCount; f++)
                {
                    ref SourceMetadata sm = ref slot.Metadata.Sources[f];
                    if (!sm.Present) continue;
                    var row = srcGains.Slice(f * 8, 8);
                    if (!sm.IsObject)
                    {
                        switch (sm.HeightSpeaker)
                        {
                            case DtsXHeightSpeaker.TopFrontLeft: row[4] = 1f; break;
                            case DtsXHeightSpeaker.TopFrontRight: row[5] = 1f; break;
                            case DtsXHeightSpeaker.TopBackLeft: row[4] = InvSqrt2; break;
                            case DtsXHeightSpeaker.TopBackRight: row[5] = InvSqrt2; break;
                        }
                    }
                    else
                    {
                        hasObjects = true;
                        Spatial512PanMath.ComputeSphericalTo512Gains(sm.Position.AzimuthDegrees, sm.Position.ElevationDegrees, row);
                    }
                }

                for (int s = 0; s < nSamples; s++)
                {
                    float o0 = fl[s];
                    float o1 = fr[s];
                    float o2 = hasBack ? (sl[s] + InvSqrt2 * bl[s]) : sl[s];
                    float o3 = hasBack ? (sr[s] + InvSqrt2 * br[s]) : sr[s];
                    float o4 = 0f;
                    float o5 = 0f;
                    float o6 = fc[s];
                    float o7 = lfe[s];

                    for (int f = 0; f < srcCount && f < slot.ChannelCount; f++)
                    {
                        float hv = slot.Channels24[f][s];
                        if (hv == 0f) continue;
                        int gb = f * 8;
                        o0 += hv * srcGains[gb + 0];
                        o1 += hv * srcGains[gb + 1];
                        o2 += hv * srcGains[gb + 2];
                        o3 += hv * srcGains[gb + 3];
                        o4 += hv * srcGains[gb + 4];
                        o5 += hv * srcGains[gb + 5];
                        o6 += hv * srcGains[gb + 6];
                        o7 += hv * srcGains[gb + 7];
                    }

                    int d = s * 8;
                    _out512Scratch[d + 0] = Spatial512PanMath.Clamp24ToShort(o0);
                    _out512Scratch[d + 1] = Spatial512PanMath.Clamp24ToShort(o1);
                    _out512Scratch[d + 2] = Spatial512PanMath.Clamp24ToShort(o2);
                    _out512Scratch[d + 3] = Spatial512PanMath.Clamp24ToShort(o3);
                    _out512Scratch[d + 4] = Spatial512PanMath.Clamp24ToShort(o4);
                    _out512Scratch[d + 5] = Spatial512PanMath.Clamp24ToShort(o5);
                    _out512Scratch[d + 6] = Spatial512PanMath.Clamp24ToShort(o6);
                    _out512Scratch[d + 7] = Spatial512PanMath.Clamp24ToShort(o7);
                }

                resampler.ReconfigureIfChanged(_bedSampleRate, 8);
                resampler.PushNative512Shorts(_out512Scratch.AsSpan(0, nSamples * 8), nSamples, onFrame960);
            }

            string mode = (slot.Profile == DtsXProfile.Standard714 && !hasObjects)
                ? SpatialModes.DtsXXllX714
                : SpatialModes.DtsXMdaObj;
            if (_cachedDetail == null || _cachedDetailProfile != slot.Profile || _cachedDetailCh != slot.ChannelCount || _cachedDetailSr != _bedSampleRate)
            {
                _cachedDetailProfile = slot.Profile;
                _cachedDetailCh = slot.ChannelCount;
                _cachedDetailSr = _bedSampleRate;
                _cachedDetail = $"DTS:X {ExssMiniParser.ProfileToString(slot.Profile)} ({slot.ChannelCount}ch unfold @ {_bedSampleRate}Hz)";
            }
            _telemetry.RecordFrame(mode, _cachedDetail);
        }

        private void EmitBedFifoChunkFallback(
            int frameCount,
            SourceRemuxer.PcmTo512FrameAccumulator resampler,
            SourceRemuxer.Frame960Callback onFrame960)
        {
            int maxChunkFrames = _fallbackS16Scratch.Length / Math.Max(1, _bedChannels);
            int offsetFrames = 0;
            resampler.ReconfigureIfChanged(_bedSampleRate, _bedChannels);
            while (offsetFrames < frameCount)
            {
                int chunkFrames = Math.Min(frameCount - offsetFrames, maxChunkFrames);
                int srcBase = offsetFrames * _bedChannels;
                int total = chunkFrames * _bedChannels;
                for (int i = 0; i < total; i++)
                {
                    int v16 = (_bedFifo24[srcBase + i] + 128) >> 8;
                    _fallbackS16Scratch[i] = (short)Math.Clamp(v16, short.MinValue, short.MaxValue);
                }
                resampler.PushInterleavedShorts(_fallbackS16Scratch.AsSpan(0, total), chunkFrames, onFrame960);
                offsetFrames += chunkFrames;
            }
        }

        public void Dispose()
        {
            _bedDecoder.Dispose();
        }
    }
}
