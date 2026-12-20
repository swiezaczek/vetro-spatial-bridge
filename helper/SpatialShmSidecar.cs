using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading;
using VetroDcaXll;

namespace SpatialBridge
{
    public sealed class SpatialSidecarBreadcrumbs
    {
        public uint LastStageCode { get; set; }
        public string LastStage { get; set; } = "none";
        public uint HookEntered { get; set; }
        public uint HookAttached { get; set; }
        public uint SrcQueries { get; set; }
        public uint ProbeCaps { get; set; }
        public uint ProbeBuffers { get; set; }
        public uint ProbePushes { get; set; }
        public int GetResourceRet { get; set; } = -1;
        public int CapsPushRet { get; set; } = -1;
        public int LastPushFlow { get; set; } = int.MaxValue;
        public uint PushErrors { get; set; }
        public uint OmxSrcCaps { get; set; }
        public uint OmxSrcBuffers { get; set; }
        public uint OmxSrcLastEvent { get; set; }
    }

    public sealed class SpatialOamdTelemetry
    {
        public int Beds { get; set; }
        public int Dyn { get; set; }
        public string BedMaskHex { get; set; } = "0x0";
        public int HeightObjs { get; set; }
        public float HeightMinY { get; set; }
        public float HeightMaxY { get; set; }
        public float HeightMaxZ { get; set; }
        public string Out12MaskHex { get; set; } = "0x000";
        public int[] Out12Peaks { get; set; } = new int[12];
    }

    public sealed class SpatialSidecarTelemetry
    {
        public bool Running { get; set; }
        public string ShmPath { get; set; } = SpatialShmProtocol.DefaultShmPath;
        public string EncoderBackend { get; set; } = "";
        public int BitrateKbps { get; set; }
        public string LayoutMode { get; set; } = "auto-714";
        public string UpmixMode { get; set; } = "diffuse-height";
        public string Plain71Mode { get; set; } = "native-710-iamf";
        public string InCodec { get; set; } = "pcm-s16le";
        public string SpatialMode { get; set; } = SpatialModes.BedUpmix;
        public string? SpatialDetail { get; set; }
        public string ActiveIamfLayout { get; set; } = "5.1.2";
        public string AlsaWatermarkState { get; set; } = "untouched";
        public int PreSkipSamples { get; set; }
        public uint StreamGen { get; set; }
        public uint FlushGen { get; set; }
        public uint InSampleRate { get; set; }
        public uint InChannels { get; set; }
        public ulong TotalFramesIn { get; set; }
        public ulong TotalTusOut { get; set; }
        public ulong TotalRequests { get; set; }
        public SpatialOamdTelemetry OamdTelemetry { get; set; } = new SpatialOamdTelemetry();
        public SpatialSidecarBreadcrumbs Breadcrumbs { get; set; } = new SpatialSidecarBreadcrumbs();
        public string LastError { get; set; } = "";
    }

    /// <summary>
    /// Unified Phase 2b + Phase 2c (Arch C2) /dev/shm real-time IAMF_OPUS sidecar engine.
    ///   - Phase 2b (CODEC_PCM_S16LE): S16LE PCM slices -> V5b/V5a/native-710-iamf -> IAMF Opus.
    ///   - Phase 2c (CODEC_TRUEHD_ES): Raw TrueHD ES -> TrueHdOamd512Pipeline (true 3D Atmos OAMD 5.1.2
    ///     or plain 7.1 V5b/V5a/V1+V9 7.1.0 with automatic bitstream inspection).
    ///   - Phase 2c (CODEC_DTS_ES): Raw DTS ES -> DtsSyncFramer + VetroDcaXll.dll + DtsX512Pipeline
    ///     (true 3D DTS:X 7.1.4/D0-D4 5.1.2 or plain 7.1 DTS-HD MA V5b/V5a/V1+V9 7.1.0 with 0 confusion).
    /// Always restores ALSA "iamf watermark enable" on stop/dispose/finally when opt-in V1+V9 is used.
    /// </summary>
    internal sealed unsafe class SpatialShmSidecar : IDisposable
    {
        public const long DefaultWatermarkIdleReleaseMs = 3000;

        private readonly IOpus512Encoder _encoder;
        private readonly bool _ownsEncoder;
        private readonly string _layoutMode;
        private readonly bool _auto714;
        private readonly string _upmixMode;
        private readonly string _plain71Mode;
        private readonly string _effective512Upmix;
        private readonly bool _wantNative710;
        private readonly bool _forceNative710OnAmbiguousPcm;
        private readonly bool _enableDtsXObjects;
        private readonly bool _allowFfmpegCli;
        private readonly Func<int, int, IAudioFrameDecoder>? _dtsBedDecoderFactory;
        private readonly AlsaWatermarkManager _watermarkManager;
        private readonly long _watermarkIdleReleaseMs;
        private readonly Func<long> _clockMs;
        private readonly int _bitrateKbps;
        private readonly byte[] _iacbBytes;
        private readonly byte[] _iacbBytes710;
        private readonly byte[] _iacbBytes714;
        private readonly byte[] _descriptorObus512;
        private readonly byte[] _descriptorObus710;
        private readonly byte[] _descriptorObus714;
        private readonly SourceRemuxer.PcmTo512FrameAccumulator _accum;
        private readonly SpatialTelemetryState _spatialTelemetry = new SpatialTelemetryState();
        private readonly byte[] _dtsRxBuf = new byte[128 * 1024];
        private readonly Action<bool, int, int> _onEsFormatReady;
        private readonly Action<int, int> _onDroppedPreOamdSamples;

        private TrueHdOamd512Pipeline? _trueHdPipeline;
        private DtsX512Pipeline? _dtsPipeline;
        private IDisposable? _wmLease;
        private bool _suppressNewWatermarkLease;
        private bool _loggedOamdTelemetry;
        private long _lastRequestActivityMs = long.MinValue;
        private int _dtsRxLen;
        private uint _lastStreamGen;
        private uint _lastFlushGen;
        private uint _curCodec = SpatialShmProtocol.CODEC_PCM_S16LE;
        private uint _curRate = 48000;
        private uint _curChannels = 8;
        private bool _esDetectedTrue3d;
        private Iamf512Builder.IamfLayoutKind _activeLayout = Iamf512Builder.IamfLayoutKind.Layout512;
        private bool _hasBasePts;
        private bool _logFirstTu = true;
        private ulong _nextOutPtsNs;
        private long _totalFramesIn;
        private long _totalTusOut;
        private long _totalRequests;

        private SpatialShmProtocol.MappedShmRegion? _shmRegion;
        private Thread? _workerThread;
        private volatile bool _stopRequested;
        private volatile bool _running;
        private string _lastError = "";
        private bool _disposed;

        public SpatialShmSidecar(
            IOpus512Encoder encoder,
            int bitrateKbps,
            string upmixMode,
            bool ownsEncoder = false,
            string plain71Mode = "native-710-iamf",
            bool enableDtsXObjects = false,
            bool allowFfmpegCli = false,
            Func<int, int, IAudioFrameDecoder>? dtsBedDecoderFactory = null,
            AlsaWatermarkManager? watermarkManager = null,
            long watermarkIdleReleaseMs = DefaultWatermarkIdleReleaseMs,
            Func<long>? clockMs = null,
            string layoutMode = "auto-714")
        {
            _encoder = encoder ?? throw new ArgumentNullException(nameof(encoder));
            _ownsEncoder = ownsEncoder;
            _bitrateKbps = Math.Clamp(bitrateKbps, 192, 1024);
            _layoutMode = RemuxOptions.NormalizeLayoutMode(layoutMode);
            _auto714 = _layoutMode == "auto-714";
            _upmixMode = RemuxOptions.NormalizeUpmixMode(upmixMode);
            _plain71Mode = RemuxOptions.NormalizePlain71Mode(plain71Mode);
            _wantNative710 = RemuxOptions.IsNative710Requested(_plain71Mode);
            _forceNative710OnAmbiguousPcm = _plain71Mode == "force-710-iamf";
            _effective512Upmix = (_plain71Mode == "purist-510" && (_upmixMode == "diffuse-height" || _upmixMode == "purist-510"))
                ? "purist-510"
                : (_upmixMode == "native-710-iamf" ? "diffuse-height" : _upmixMode);
            _enableDtsXObjects = enableDtsXObjects;
            _allowFfmpegCli = allowFfmpegCli;
            _dtsBedDecoderFactory = dtsBedDecoderFactory;
            _watermarkManager = watermarkManager ?? AlsaWatermarkManager.Default;
            _watermarkIdleReleaseMs = Math.Max(0L, watermarkIdleReleaseMs);
            _clockMs = clockMs ?? Compat.MonotonicMs;

            ushort preSkip = (ushort)Math.Max(0, encoder.PreSkipSamples);
            _iacbBytes = Iamf512Builder.BuildIacbPayload(preSkip);
            _iacbBytes710 = Iamf512Builder.BuildIacbPayload710(preSkip);
            _iacbBytes714 = Iamf512Builder.BuildIacbPayload714(preSkip);
            _descriptorObus512 = Iamf512Builder.BuildDualLayout512DescriptorObus(preSkip);
            _descriptorObus710 = Iamf512Builder.BuildDualLayout710DescriptorObus(preSkip);
            _descriptorObus714 = Iamf512Builder.BuildDualLayout714DescriptorObus(preSkip);
            _accum = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 8, 0, _effective512Upmix);
            _onEsFormatReady = HandleEsFormatReady;
            _onDroppedPreOamdSamples = HandleDroppedPreOamdSamples;
        }

        public byte[] IacbBytes => (byte[])_iacbBytes.Clone();
        public byte[] IacbBytes710 => (byte[])_iacbBytes710.Clone();
        public byte[] IacbBytes714 => (byte[])_iacbBytes714.Clone();
        public byte[] LiveIacbBytes => _auto714 ? IacbBytes714 : IacbBytes;
        public byte[] DescriptorObusBytes => (byte[])_descriptorObus512.Clone();
        public byte[] DescriptorObus710Bytes => (byte[])_descriptorObus710.Clone();
        public byte[] DescriptorObus714Bytes => (byte[])_descriptorObus714.Clone();
        public bool IsRunning => _running;
        public SpatialTelemetryState SpatialTelemetry => _spatialTelemetry;
        public Iamf512Builder.IamfLayoutKind ActiveIamfLayout => _activeLayout;

        public SpatialSidecarTelemetry GetTelemetry()
        {
            var bc = new SpatialSidecarBreadcrumbs();
            var reg = _shmRegion;
            if (reg != null)
            {
                try
                {
                    byte* p = reg.Pointer;
                    bc.LastStageCode = Volatile.Read(ref *(uint*)(p + SpatialShmProtocol.OFF_BC_LAST_STAGE));
                    bc.LastStage = SpatialShmProtocol.BreadcrumbStageName(bc.LastStageCode);
                    bc.HookEntered = Volatile.Read(ref *(uint*)(p + SpatialShmProtocol.OFF_BC_HOOK_ENTER));
                    bc.HookAttached = Volatile.Read(ref *(uint*)(p + SpatialShmProtocol.OFF_BC_HOOK_ATTACH));
                    bc.SrcQueries = Volatile.Read(ref *(uint*)(p + SpatialShmProtocol.OFF_BC_SRC_QUERIES));
                    bc.ProbeCaps = Volatile.Read(ref *(uint*)(p + SpatialShmProtocol.OFF_BC_PROBE_CAPS));
                    bc.ProbeBuffers = Volatile.Read(ref *(uint*)(p + SpatialShmProtocol.OFF_BC_PROBE_BUFFERS));
                    bc.ProbePushes = Volatile.Read(ref *(uint*)(p + SpatialShmProtocol.OFF_BC_PROBE_PUSHES));
                    bc.GetResourceRet = Volatile.Read(ref *(int*)(p + SpatialShmProtocol.OFF_BC_GET_RES_RET));
                    bc.CapsPushRet = Volatile.Read(ref *(int*)(p + SpatialShmProtocol.OFF_BC_CAPS_PUSH_RET));
                    bc.LastPushFlow = Volatile.Read(ref *(int*)(p + SpatialShmProtocol.OFF_BC_LAST_PUSH_FLOW));
                    bc.PushErrors = Volatile.Read(ref *(uint*)(p + SpatialShmProtocol.OFF_BC_PUSH_ERRORS));
                    bc.OmxSrcCaps = Volatile.Read(ref *(uint*)(p + SpatialShmProtocol.OFF_BC_OMX_SRC_CAPS));
                    bc.OmxSrcBuffers = Volatile.Read(ref *(uint*)(p + SpatialShmProtocol.OFF_BC_OMX_SRC_BUFS));
                    bc.OmxSrcLastEvent = Volatile.Read(ref *(uint*)(p + SpatialShmProtocol.OFF_BC_OMX_SRC_LAST_EV));
                }
                catch { }
            }
            var peaksCopy = new int[12];
            _spatialTelemetry.Out12Peaks.CopyTo(peaksCopy);
            var oamdTel = new SpatialOamdTelemetry
            {
                Beds = _spatialTelemetry.OamdBedCount,
                Dyn = _spatialTelemetry.OamdDynCount,
                BedMaskHex = $"0x{_spatialTelemetry.OamdBedMask:X}",
                HeightObjs = _spatialTelemetry.HeightObjCount,
                HeightMinY = _spatialTelemetry.HeightObjMinY,
                HeightMaxY = _spatialTelemetry.HeightObjMaxY,
                HeightMaxZ = _spatialTelemetry.HeightObjMaxZ,
                Out12MaskHex = $"0x{_spatialTelemetry.Out12ActiveMask:X3}",
                Out12Peaks = peaksCopy
            };
            return new SpatialSidecarTelemetry
            {
                Running = _running,
                ShmPath = reg?.Path ?? SpatialShmProtocol.DefaultShmPath,
                EncoderBackend = _encoder.BackendName,
                BitrateKbps = _bitrateKbps,
                LayoutMode = _layoutMode,
                UpmixMode = _upmixMode,
                Plain71Mode = _plain71Mode,
                InCodec = SpatialShmProtocol.CodecCodeToName(_curCodec),
                SpatialMode = _spatialTelemetry.ActiveMode,
                SpatialDetail = _spatialTelemetry.Detail,
                ActiveIamfLayout = Iamf512Builder.LayoutToString(_activeLayout),
                AlsaWatermarkState = _watermarkManager.StateLabel,
                PreSkipSamples = _encoder.PreSkipSamples,
                StreamGen = _lastStreamGen,
                FlushGen = _lastFlushGen,
                InSampleRate = _curRate,
                InChannels = _curChannels,
                TotalFramesIn = (ulong)Volatile.Read(ref _totalFramesIn),
                TotalTusOut = (ulong)Volatile.Read(ref _totalTusOut),
                TotalRequests = (ulong)Volatile.Read(ref _totalRequests),
                OamdTelemetry = oamdTel,
                Breadcrumbs = bc,
                LastError = _lastError
            };
        }

        private void ResetEsPipelines()
        {
            _trueHdPipeline?.Dispose();
            _trueHdPipeline = null;
            _dtsPipeline?.Dispose();
            _dtsPipeline = null;
            _dtsRxLen = 0;
            _esDetectedTrue3d = false;
            _loggedOamdTelemetry = false;
            _activeLayout = Iamf512Builder.IamfLayoutKind.Layout512;
            _spatialTelemetry.Reset();
        }

        private void HandleDroppedPreOamdSamples(int nsamp, int sr)
        {
            if (_hasBasePts && nsamp > 0 && sr > 0)
                _nextOutPtsNs += (ulong)nsamp * 1_000_000_000UL / (ulong)sr;
        }

        private void ReleaseWatermarkLease()
        {
            var lease = Interlocked.Exchange(ref _wmLease, null);
            if (lease != null)
            {
                try { lease.Dispose(); } catch { }
            }
        }

        internal bool HasActiveWatermarkLease => Volatile.Read(ref _wmLease) != null;

        internal bool CheckWatermarkIdleRelease() => CheckWatermarkIdleRelease(_clockMs());

        internal bool CheckWatermarkIdleRelease(long nowMs)
        {
            if (Volatile.Read(ref _wmLease) == null || _watermarkIdleReleaseMs <= 0)
                return false;

            long lastMs = Volatile.Read(ref _lastRequestActivityMs);
            if (lastMs == long.MinValue)
                return false;

            long idleMs = unchecked(nowMs - lastMs);
            if (idleMs < _watermarkIdleReleaseMs)
                return false;

            HelperLogger.Info($"sidecar idle {idleMs}ms >= {_watermarkIdleReleaseMs}ms without SHM requests — releasing ALSA watermark lease");
            ReleaseWatermarkLease();
            return true;
        }

        private void SyncLayoutAndWatermark(Iamf512Builder.IamfLayoutKind targetLayout)
        {
            _activeLayout = targetLayout;
            _spatialTelemetry.SetLayout(Iamf512Builder.LayoutToString(targetLayout));
            bool is714 = targetLayout == Iamf512Builder.IamfLayoutKind.Layout714;
            bool is710 = targetLayout == Iamf512Builder.IamfLayoutKind.Layout710;
            if (!is714)
                _accum.SetUpmixMode(is710 ? "native-710-iamf" : _effective512Upmix);
            _accum.SetOutput714(is714);

            if (is710)
            {
                var lease = Volatile.Read(ref _wmLease);
                if (lease == null)
                {
                    if (!_suppressNewWatermarkLease)
                    {
                        Volatile.Write(ref _lastRequestActivityMs, _clockMs());
                        Volatile.Write(ref _wmLease, _watermarkManager.AcquireLease(0));
                    }
                }
                else
                {
                    _watermarkManager.UpdateLeaseValue(lease, 0);
                }
            }
            else
            {
                var lease = Volatile.Read(ref _wmLease);
                if (lease != null)
                {
                    _watermarkManager.UpdateLeaseValue(lease, 1);
                }
            }
        }

        private void HandleEsFormatReady(bool isTrue3d, int decodedChannels, int decodedSampleRate)
        {
            if (isTrue3d) _esDetectedTrue3d = true;
            int ch = Math.Clamp(decodedChannels, 1, 8);
            int sr = Math.Max(8000, decodedSampleRate);
            _curChannels = (uint)ch;
            _curRate = (uint)sr;
            bool eff3d = _esDetectedTrue3d
                || isTrue3d
                || _spatialTelemetry.ActiveMode == SpatialModes.TrueHdOamd
                || _spatialTelemetry.ActiveMode == SpatialModes.DtsXXllX714
                || _spatialTelemetry.ActiveMode == SpatialModes.DtsXMdaObj;

            Iamf512Builder.IamfLayoutKind target;
            if (eff3d)
                target = _auto714 ? Iamf512Builder.IamfLayoutKind.Layout714 : Iamf512Builder.IamfLayoutKind.Layout512;
            else if (_wantNative710 && ch == 8 && _watermarkManager.ProbeControlAvailable())
                target = Iamf512Builder.IamfLayoutKind.Layout710;
            else
                target = Iamf512Builder.IamfLayoutKind.Layout512;

            SyncLayoutAndWatermark(target);
        }

        /// <summary>
        /// Processes a single RPC request already written into the 256 KiB shm buffer.
        /// Used both by the live Linux futex worker loop and deterministic offline Windows tests.
        /// </summary>
        public int ProcessSingleRequest(Span<byte> shm)
        {
            if (shm.Length < SpatialShmProtocol.TotalSize)
                throw new ArgumentException("SHM span too small");

            uint streamGen = BinaryPrimitives.ReadUInt32LittleEndian(shm.Slice(SpatialShmProtocol.OFF_STREAM_GEN, 4));
            uint flushGen = BinaryPrimitives.ReadUInt32LittleEndian(shm.Slice(SpatialShmProtocol.OFF_FLUSH_GEN, 4));
            uint inRate = BinaryPrimitives.ReadUInt32LittleEndian(shm.Slice(SpatialShmProtocol.OFF_IN_RATE, 4));
            uint inCh = BinaryPrimitives.ReadUInt32LittleEndian(shm.Slice(SpatialShmProtocol.OFF_IN_CHANNELS, 4));
            uint reqBytes = BinaryPrimitives.ReadUInt32LittleEndian(shm.Slice(SpatialShmProtocol.OFF_REQ_PCM_BYTES, 4));
            uint reqFlags = BinaryPrimitives.ReadUInt32LittleEndian(shm.Slice(SpatialShmProtocol.OFF_REQ_FLAGS, 4));
            ulong reqPtsNs = BinaryPrimitives.ReadUInt64LittleEndian(shm.Slice(SpatialShmProtocol.OFF_REQ_PTS_NS, 8));
            uint inCodec = BinaryPrimitives.ReadUInt32LittleEndian(shm.Slice(SpatialShmProtocol.OFF_IN_CODEC, 4));

            if (inRate < 8000 || inRate > 384000) inRate = 48000;
            if (inCh < 1 || inCh > 8) inCh = 8;

            bool isNewStream = streamGen != _lastStreamGen || inCodec != _curCodec;
            bool isSameStreamSeek = !isNewStream && flushGen != _lastFlushGen;
            if (isNewStream || isSameStreamSeek)
            {
                _accum.Reset();
                bool reusedTrueHd = false;
                if (isNewStream)
                {
                    ResetEsPipelines();
                    ReleaseWatermarkLease();
                }
                else if (inCodec == SpatialShmProtocol.CODEC_TRUEHD_ES && _trueHdPipeline != null)
                {
                    _trueHdPipeline.ResetForSeek();
                    _accum.SetOutput714(_activeLayout == Iamf512Builder.IamfLayoutKind.Layout714);
                    if (!_esDetectedTrue3d)
                        _spatialTelemetry.Reset();
                    reusedTrueHd = true;
                }
                else
                {
                    ResetEsPipelines();
                }
                _hasBasePts = false;
                _logFirstTu = true;
                _nextOutPtsNs = 0;
                _lastStreamGen = streamGen;
                _lastFlushGen = flushGen;
                _curCodec = inCodec;
                HelperLogger.Info($"sidecar stream/flush transition streamGen={streamGen} flushGen={flushGen} codec={SpatialShmProtocol.CodecCodeToName(inCodec)} in={inCh}ch@{inRate}Hz seekReuse={reusedTrueHd}");
            }

            if (inCodec == SpatialShmProtocol.CODEC_PCM_S16LE && (inRate != _curRate || inCh != _curChannels))
            {
                _curRate = inRate;
                _curChannels = inCh;
                _accum.ReconfigureIfChanged((int)inRate, (int)inCh);
            }

            bool hasValidPts = (reqFlags & SpatialShmProtocol.FLAG_HAS_PTS) != 0 && reqPtsNs != SpatialShmProtocol.GST_CLOCK_TIME_NONE;
            if (!_hasBasePts && hasValidPts)
            {
                _nextOutPtsNs = reqPtsNs;
                _hasBasePts = true;
            }
            else if (_hasBasePts && hasValidPts)
            {
                // Resync PTS gently if upstream had a discontinuity > 100 ms (e.g. non-flushing segment jump)
                long diff = unchecked((long)reqPtsNs - (long)_nextOutPtsNs);
                if (Math.Abs(diff) > 100_000_000L)
                    _nextOutPtsNs = reqPtsNs;
            }

            int safeBytes = (int)Math.Min(reqBytes, (uint)SpatialShmProtocol.MAX_REQ_PCM_BYTES);
            bool isFlushDrain = (reqFlags & SpatialShmProtocol.FLAG_FLUSH_DRAIN) != 0;
            int respOffset = SpatialShmProtocol.OFF_RESP_BUF;
            int respCount = 0;
            int framesInThisReq = 0;

            fixed (byte* shmBase = shm)
            {
                byte* shmPtr = shmBase;

                void EmitEncodedFrame(ReadOnlySpan<short> pcm)
                {
                    if (respCount >= SpatialShmProtocol.MAX_RESP_RECORDS) return;
                    bool is714 = _activeLayout == Iamf512Builder.IamfLayoutKind.Layout714
                        && pcm.Length >= ChannelId512Generator.FrameSamples * Iamf512Builder.Channels714;
                    byte[][] subs = is714 ? _encoder.EncodeFrame714(pcm) : _encoder.EncodeFrame512(pcm);
                    byte[] descObus = is714
                        ? _descriptorObus714
                        : (_activeLayout == Iamf512Builder.IamfLayoutKind.Layout710
                            ? _descriptorObus710
                            : _descriptorObus512);
                    // S95H AE DSP wraps each sdp_compress_feed write() in its own PES packet and requires
                    // raw IAMF Descriptor OBUs at the head of EVERY Temporal Unit (119 B for 7.1.4, 126 B for 5.1.2, 113 B for 7.1.0).
                    byte[] tu = Iamf512Builder.PackTemporalUnitForElementaryStream(
                        subs,
                        descObus,
                        includeTemporalDelimiter: true);
                    int alignedPayload = SpatialShmProtocol.Align4(tu.Length);
                    if (respOffset + SpatialShmProtocol.REC_HDR_SIZE + alignedPayload > SpatialShmProtocol.TotalSize)
                        return;

                    Span<byte> recHdr = new Span<byte>(shmPtr + respOffset, SpatialShmProtocol.REC_HDR_SIZE);
                    BinaryPrimitives.WriteUInt64LittleEndian(recHdr.Slice(SpatialShmProtocol.REC_OFF_PTS_NS, 8), _nextOutPtsNs);
                    BinaryPrimitives.WriteUInt64LittleEndian(recHdr.Slice(SpatialShmProtocol.REC_OFF_DUR_NS, 8), SpatialShmProtocol.IAMF_FRAME_DUR_NS);
                    BinaryPrimitives.WriteUInt32LittleEndian(recHdr.Slice(SpatialShmProtocol.REC_OFF_LEN, 4), (uint)tu.Length);
                    BinaryPrimitives.WriteUInt32LittleEndian(recHdr.Slice(SpatialShmProtocol.REC_OFF_RESERVED, 4), 0u);

                    tu.AsSpan().CopyTo(new Span<byte>(shmPtr + respOffset + SpatialShmProtocol.REC_HDR_SIZE, tu.Length));
                    int pad = alignedPayload - tu.Length;
                    if (pad > 0)
                        new Span<byte>(shmPtr + respOffset + SpatialShmProtocol.REC_HDR_SIZE + tu.Length, pad).Clear();

                    if (_logFirstTu)
                    {
                        _logFirstTu = false;
                        HelperLogger.Info($"sidecar first IAMF ES TU streamGen={_lastStreamGen} flushGen={_lastFlushGen} codec={SpatialShmProtocol.CodecCodeToName(_curCodec)} layout={Iamf512Builder.LayoutToString(_activeLayout)} spatialMode={_spatialTelemetry.ActiveMode} desc={descObus.Length}B tuBytes={tu.Length} ptsNs={_nextOutPtsNs}");
                    }

                    respOffset += SpatialShmProtocol.REC_HDR_SIZE + alignedPayload;
                    respCount++;
                    _nextOutPtsNs += SpatialShmProtocol.IAMF_FRAME_DUR_NS;
                    Interlocked.Add(ref _totalTusOut, 1L);
                }

                try
                {
                    if (inCodec == SpatialShmProtocol.CODEC_TRUEHD_ES)
                    {
                        // Phase 2c (Arch C2): Raw TrueHD / TrueHD Atmos OAMD elementary stream
                        if (safeBytes > 0)
                        {
                            ReadOnlySpan<byte> es = new ReadOnlySpan<byte>(shmPtr + SpatialShmProtocol.OFF_REQ_BUF, safeBytes);
                            if (!_esDetectedTrue3d)
                            {
                                var bs = AudioBitstreamInspector.Inspect("truehd", es);
                                if (bs.AtmosDetected) _esDetectedTrue3d = true;
                            }
                            if (_trueHdPipeline == null)
                            {
                                _trueHdPipeline = new TrueHdOamd512Pipeline(_spatialTelemetry, render714: _auto714)
                                {
                                    OnBeforeEmitPcm = _onEsFormatReady,
                                    OnDroppedPreOamdSamples = _onDroppedPreOamdSamples
                                };
                            }

                            if (!_trueHdPipeline.HasDecodedHeader && hasValidPts)
                            {
                                // Anchor PTS to the first packet that locks onto a Major Sync (prevents stale pre-Major-Sync PTS drift after mid-GOP seeks)
                                _nextOutPtsNs = reqPtsNs;
                                _hasBasePts = true;
                            }

                            _trueHdPipeline.PushPacket(es, _accum, EmitEncodedFrame);
                            if (!_loggedOamdTelemetry && _spatialTelemetry.ActiveMode == SpatialModes.TrueHdOamd)
                            {
                                _loggedOamdTelemetry = true;
                                var t = _spatialTelemetry;
                                HelperLogger.Info(FormattableString.Invariant($"sidecar OAMD lock streamGen={_lastStreamGen} beds={t.OamdBedCount} dyn={t.OamdDynCount} bedMask=0x{t.OamdBedMask:X} heightObjs={t.HeightObjCount} hY=[{t.HeightObjMinY:F2},{t.HeightObjMaxY:F2}] hZ={t.HeightObjMaxZ:F2} out12Mask=0x{t.Out12ActiveMask:X3}"));
                            }
                            if (_trueHdPipeline.HasDecodedHeader)
                            {
                                _curRate = (uint)_trueHdPipeline.SampleRate;
                                _curChannels = (uint)Math.Clamp(_trueHdPipeline.Channels, 1, 8);
                            }
                            framesInThisReq = safeBytes;
                            Interlocked.Add(ref _totalFramesIn, framesInThisReq);
                        }
                        if (isFlushDrain)
                            _accum.Flush(EmitEncodedFrame);
                    }
                    else if (inCodec == SpatialShmProtocol.CODEC_DTS_ES)
                    {
                        // Phase 2c (Arch C2): Raw DTS / DTS-HD MA / DTS:X XLL-X & D0-D4 elementary stream
                        if (safeBytes > 0)
                        {
                            ReadOnlySpan<byte> es = new ReadOnlySpan<byte>(shmPtr + SpatialShmProtocol.OFF_REQ_BUF, safeBytes);
                            if (_dtsRxLen + safeBytes > _dtsRxBuf.Length)
                            {
                                // Keep trailing half of buffer on extreme overflow so sync recovery never stalls
                                int drop = Math.Min(_dtsRxLen, (_dtsRxLen + safeBytes) - _dtsRxBuf.Length);
                                int keep = _dtsRxLen - drop;
                                if (keep > 0) Buffer.BlockCopy(_dtsRxBuf, drop, _dtsRxBuf, 0, keep);
                                _dtsRxLen = keep;
                            }
                            es.CopyTo(_dtsRxBuf.AsSpan(_dtsRxLen, safeBytes));
                            _dtsRxLen += safeBytes;

                            int scanPos = 0;
                            int lastConsumedEnd = 0;
                            while (DtsSyncFramer.TryReadNextFrame(_dtsRxBuf.AsSpan(0, _dtsRxLen), scanPos, out DtsFrameSpan slice))
                            {
                                ReadOnlySpan<byte> au = _dtsRxBuf.AsSpan(slice.StartOffset, slice.TotalLength);
                                if (!_esDetectedTrue3d)
                                {
                                    var bs = AudioBitstreamInspector.Inspect("dts", au);
                                    if (bs.DtsXDetected) _esDetectedTrue3d = true;
                                }
                                if (_dtsPipeline == null)
                                {
                                    IAudioFrameDecoder bedDec = _dtsBedDecoderFactory != null
                                        ? _dtsBedDecoderFactory((int)inCh, (int)inRate)
                                        : AudioDecoderFactory.CreateForDtsBed((int)inCh, (int)inRate, null, _allowFfmpegCli);
                                    _dtsPipeline = new DtsX512Pipeline(bedDec, _enableDtsXObjects, _spatialTelemetry, render714: _auto714)
                                    {
                                        OnBeforeEmitPcm = _onEsFormatReady
                                    };
                                }

                                _dtsPipeline.PushPacket(au, _accum, EmitEncodedFrame);
                                if (_dtsPipeline.HasDecodedBed)
                                {
                                    _curRate = (uint)_dtsPipeline.BedSampleRate;
                                    _curChannels = (uint)Math.Clamp(_dtsPipeline.BedChannels, 1, 8);
                                }

                                int nextOff = slice.StartOffset + slice.TotalLength;
                                scanPos = nextOff;
                                lastConsumedEnd = nextOff;
                            }

                            if (lastConsumedEnd > 0)
                            {
                                int rem = _dtsRxLen - lastConsumedEnd;
                                if (rem > 0) Buffer.BlockCopy(_dtsRxBuf, lastConsumedEnd, _dtsRxBuf, 0, rem);
                                _dtsRxLen = rem;
                            }

                            framesInThisReq = safeBytes;
                            Interlocked.Add(ref _totalFramesIn, framesInThisReq);
                        }
                        if (isFlushDrain)
                        {
                            // Prevent buffering bed decoders (e.g. lavc dca) from acquiring a new ALSA WM lease
                            // during a pure EOS drain after idle (avoiding a spurious 1 -> 0 -> 1 ALSA bounce).
                            if (safeBytes == 0) _suppressNewWatermarkLease = true;
                            _dtsPipeline?.Flush(_accum, EmitEncodedFrame);
                            _accum.Flush(EmitEncodedFrame);
                            _dtsRxLen = 0;
                        }
                    }
                    else
                    {
                        // Phase 2b fallback: S16LE interleaved PCM slices (no OAMD/XLL-X object metadata available).
                        // Smart-Auto native-710-iamf keeps 5.1.2 (WM=1 untouched, preserving "Eclipsa Audio" & heights on Atmos);
                        // only explicit force-710-iamf forces 7.1.0 + ALSA WM=0 on ambiguous Phase 2b 8ch PCM.
                        int frameStride = (int)inCh * 2;
                        int frames = frameStride > 0 ? safeBytes / frameStride : 0;
                        bool canNative710 = _forceNative710OnAmbiguousPcm && inCh == 8 && _watermarkManager.ProbeControlAvailable();

                        if (frames > 0)
                        {
                            SyncLayoutAndWatermark(canNative710 ? Iamf512Builder.IamfLayoutKind.Layout710 : Iamf512Builder.IamfLayoutKind.Layout512);
                            ReadOnlySpan<byte> pcmBytes = new ReadOnlySpan<byte>(shmPtr + SpatialShmProtocol.OFF_REQ_BUF, frames * frameStride);
                            _accum.PushInterleavedBytes(pcmBytes, frames, 16, false, EmitEncodedFrame);
                            framesInThisReq = frames;
                            Interlocked.Add(ref _totalFramesIn, frames);
                        }

                        if (isFlushDrain)
                            _accum.Flush(EmitEncodedFrame);
                    }
                }
                finally
                {
                    _suppressNewWatermarkLease = false;
                    if (isFlushDrain)
                        ReleaseWatermarkLease();
                    else
                        Volatile.Write(ref _lastRequestActivityMs, _clockMs());
                }
            }

            Interlocked.Add(ref _totalRequests, 1L);
            if (Volatile.Read(ref _totalRequests) == 1L)
                HelperLogger.Info($"sidecar first request processed: codec={SpatialShmProtocol.CodecCodeToName(inCodec)} {inCh}ch@{inRate}Hz units={framesInThisReq} tusOut={respCount}");
            BinaryPrimitives.WriteUInt32LittleEndian(shm.Slice(SpatialShmProtocol.OFF_RESP_COUNT, 4), (uint)respCount);
            BinaryPrimitives.WriteUInt32LittleEndian(shm.Slice(SpatialShmProtocol.OFF_RESP_STATUS, 4), 0u);
            BinaryPrimitives.WriteUInt64LittleEndian(shm.Slice(SpatialShmProtocol.OFF_TOTAL_FRAMES_IN, 8), (ulong)Volatile.Read(ref _totalFramesIn));
            BinaryPrimitives.WriteUInt64LittleEndian(shm.Slice(SpatialShmProtocol.OFF_TOTAL_TUS_OUT, 8), (ulong)Volatile.Read(ref _totalTusOut));
            long nowMs = _clockMs();
            Volatile.Write(ref _lastRequestActivityMs, nowMs);
            BinaryPrimitives.WriteUInt64LittleEndian(shm.Slice(SpatialShmProtocol.OFF_HEARTBEAT_MS, 8), (ulong)Math.Max(0L, nowMs));
            return respCount;
        }

        public void StartLinuxWorker(string shmPath = SpatialShmProtocol.DefaultShmPath)
        {
            if (_running) return;
            _stopRequested = false;
            _lastError = "";
            _shmRegion = SpatialShmProtocol.MappedShmRegion.CreateOrOpenLinux(shmPath, SpatialShmProtocol.TotalSize, unlinkOnDispose: true);
            byte[] liveIacb = _auto714 ? _iacbBytes714 : _iacbBytes;
            SpatialShmProtocol.InitializeHeader(
                _shmRegion.AsSpan(),
                Process.GetCurrentProcess().Id,
                _bitrateKbps,
                _upmixMode,
                _encoder.PreSkipSamples,
                liveIacb);
            Thread.MemoryBarrier();

            _running = true;
            _workerThread = new Thread(WorkerLoop)
            {
                Name = "SpatialShmSidecar",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            _workerThread.Start();
            HelperLogger.Info($"sidecar worker started shm={shmPath} backend={_encoder.BackendName} bitrate={_bitrateKbps}kbps layout={_layoutMode} upmix={_upmixMode} plain71={_plain71Mode} liveIacb={liveIacb.Length}B iacb512={_iacbBytes.Length}B iacb710={_iacbBytes710.Length}B iacb714={_iacbBytes714.Length}B");
        }

        internal bool PollWorkerStep(Span<byte> shm, ref uint lastSeenSeq)
        {
            if (shm.Length < SpatialShmProtocol.TotalSize)
                throw new ArgumentException("SHM span too small");
            fixed (byte* basePtr = shm)
            {
                return PollWorkerStep(basePtr, shm.Length, ref lastSeenSeq);
            }
        }

        private bool PollWorkerStep(byte* basePtr, int length, ref uint lastSeenSeq)
        {
            uint* pReqSeq = (uint*)(basePtr + SpatialShmProtocol.OFF_REQ_SEQ);
            uint* pRespSeq = (uint*)(basePtr + SpatialShmProtocol.OFF_RESP_SEQ);
            ulong* pHeartbeat = (ulong*)(basePtr + SpatialShmProtocol.OFF_HEARTBEAT_MS);

            uint curReq = Volatile.Read(ref *pReqSeq);
            if (curReq == lastSeenSeq)
            {
                long nowMs = _clockMs();
                Volatile.Write(ref *pHeartbeat, (ulong)Math.Max(0L, nowMs));
                CheckWatermarkIdleRelease(nowMs);
                return false;
            }

            Thread.MemoryBarrier();
            var span = new Span<byte>(basePtr, length);
            try
            {
                ProcessSingleRequest(span);
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                HelperLogger.Error("sidecar request error: " + ex.Message);
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(SpatialShmProtocol.OFF_RESP_COUNT, 4), 0u);
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(SpatialShmProtocol.OFF_RESP_STATUS, 4), 1u);
            }
            Thread.MemoryBarrier();
            Volatile.Write(ref *pRespSeq, curReq);
            lastSeenSeq = curReq;
            return true;
        }

        private void WorkerLoop()
        {
            try
            {
                var region = _shmRegion;
                if (region == null) return;
                byte* basePtr = region.Pointer;
                uint* pReqSeq = (uint*)(basePtr + SpatialShmProtocol.OFF_REQ_SEQ);
                uint* pRespSeq = (uint*)(basePtr + SpatialShmProtocol.OFF_RESP_SEQ);
                uint lastSeenSeq = Volatile.Read(ref *pRespSeq);

                while (!_stopRequested)
                {
                    if (!PollWorkerStep(basePtr, region.Size, ref lastSeenSeq))
                    {
                        SpatialShmProtocol.FutexWait(pReqSeq, lastSeenSeq, timeoutMs: 50);
                        continue;
                    }
                    SpatialShmProtocol.FutexWake(pRespSeq, 1u);
                }
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
            }
            finally
            {
                ReleaseWatermarkLease();
                _running = false;
            }
        }

        public void Stop()
        {
            _stopRequested = true;
            var region = _shmRegion;
            if (region != null)
            {
                try
                {
                    uint* pReady = (uint*)(region.Pointer + SpatialShmProtocol.OFF_SIDECAR_READY);
                    Volatile.Write(ref *pReady, 0u);
                    SpatialShmProtocol.FutexWake((uint*)(region.Pointer + SpatialShmProtocol.OFF_REQ_SEQ), 2u);
                    SpatialShmProtocol.FutexWake((uint*)(region.Pointer + SpatialShmProtocol.OFF_RESP_SEQ), 2u);
                }
                catch { }
            }
            var t = _workerThread;
            if (t != null && t.IsAlive)
            {
                try { t.Join(1000); } catch { }
            }
            _workerThread = null;
            _running = false;
            ResetEsPipelines();
            ReleaseWatermarkLease();
            if (_shmRegion != null)
            {
                var tel = GetTelemetry();
                var b = tel.Breadcrumbs;
                HelperLogger.Info($"sidecar stopped reqs={tel.TotalRequests} framesIn={tel.TotalFramesIn} tusOut={tel.TotalTusOut} codec={tel.InCodec} spatial={tel.SpatialMode} layout={tel.ActiveIamfLayout} wm={tel.AlsaWatermarkState} bc=[stage={b.LastStage} enter={b.HookEntered} attach={b.HookAttached} rmRet={b.GetResourceRet} srcQ={b.SrcQueries} caps={b.ProbeCaps}(ret={b.CapsPushRet}) bufs={b.ProbeBuffers} pushes={b.ProbePushes}(flow={b.LastPushFlow},err={b.PushErrors})]");
                _shmRegion.Dispose();
                _shmRegion = null;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                Stop();
            }
            finally
            {
                ReleaseWatermarkLease();
                if (_ownsEncoder)
                {
                    try { _encoder.Dispose(); } catch { }
                }
            }
        }
    }
}
