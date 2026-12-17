using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading;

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

    public sealed class SpatialSidecarTelemetry
    {
        public bool Running { get; set; }
        public string ShmPath { get; set; } = SpatialShmProtocol.DefaultShmPath;
        public string EncoderBackend { get; set; } = "";
        public int BitrateKbps { get; set; }
        public string UpmixMode { get; set; } = "elevate-surrounds";
        public int PreSkipSamples { get; set; }
        public uint StreamGen { get; set; }
        public uint FlushGen { get; set; }
        public uint InSampleRate { get; set; }
        public uint InChannels { get; set; }
        public ulong TotalFramesIn { get; set; }
        public ulong TotalTusOut { get; set; }
        public ulong TotalRequests { get; set; }
        public SpatialSidecarBreadcrumbs Breadcrumbs { get; set; } = new SpatialSidecarBreadcrumbs();
        public string LastError { get; set; } = "";
    }

    /// <summary>
    /// Phase 2b /dev/shm real-time PCM -> 5.1.2 IAMF_OPUS sidecar engine.
    /// Consumes S16LE PCM slices from SpatialPadProbe (muse-server), maps 1..8 ch -> 5.1.2,
    /// encodes 5 Opus substreams via /usr/lib/libopus.so.0, and returns packed IAMF Temporal Units
    /// (OBU_IA_AUDIO_FRAME_ID0..4) with exact monotonic 20 ms PTS alignment.
    /// </summary>
    internal sealed unsafe class SpatialShmSidecar : IDisposable
    {
        private readonly IOpus512Encoder _encoder;
        private readonly bool _ownsEncoder;
        private readonly string _upmixMode;
        private readonly int _bitrateKbps;
        private readonly byte[] _iacbBytes;
        private readonly byte[] _descriptorObus;
        private readonly SourceRemuxer.PcmTo512FrameAccumulator _accum;

        private uint _lastStreamGen;
        private uint _lastFlushGen;
        private uint _curRate = 48000;
        private uint _curChannels = 8;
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

        public SpatialShmSidecar(IOpus512Encoder encoder, int bitrateKbps, string upmixMode, bool ownsEncoder = false)
        {
            _encoder = encoder ?? throw new ArgumentNullException(nameof(encoder));
            _ownsEncoder = ownsEncoder;
            _bitrateKbps = Math.Clamp(bitrateKbps, 192, 1024);
            _upmixMode = string.IsNullOrWhiteSpace(upmixMode) ? "elevate-surrounds" : upmixMode.Trim().ToLowerInvariant();
            ushort preSkip = (ushort)Math.Max(0, encoder.PreSkipSamples);
            _iacbBytes = Iamf512Builder.BuildIacbPayload(preSkip);
            _descriptorObus = Iamf512Builder.BuildDualLayout512DescriptorObus(preSkip);
            _accum = new SourceRemuxer.PcmTo512FrameAccumulator(48000, 8, 0, _upmixMode);
        }

        public byte[] IacbBytes => (byte[])_iacbBytes.Clone();
        public byte[] DescriptorObusBytes => (byte[])_descriptorObus.Clone();
        public bool IsRunning => _running;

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
            return new SpatialSidecarTelemetry
            {
                Running = _running,
                ShmPath = reg?.Path ?? SpatialShmProtocol.DefaultShmPath,
                EncoderBackend = _encoder.BackendName,
                BitrateKbps = _bitrateKbps,
                UpmixMode = _upmixMode,
                PreSkipSamples = _encoder.PreSkipSamples,
                StreamGen = _lastStreamGen,
                FlushGen = _lastFlushGen,
                InSampleRate = _curRate,
                InChannels = _curChannels,
                TotalFramesIn = (ulong)Volatile.Read(ref _totalFramesIn),
                TotalTusOut = (ulong)Volatile.Read(ref _totalTusOut),
                TotalRequests = (ulong)Volatile.Read(ref _totalRequests),
                Breadcrumbs = bc,
                LastError = _lastError
            };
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

            if (inRate < 8000 || inRate > 384000) inRate = 48000;
            if (inCh < 1 || inCh > 8) inCh = 8;

            if (streamGen != _lastStreamGen || flushGen != _lastFlushGen)
            {
                _accum.Reset();
                _hasBasePts = false;
                _logFirstTu = true;
                _nextOutPtsNs = 0;
                _lastStreamGen = streamGen;
                _lastFlushGen = flushGen;
                HelperLogger.Info($"sidecar stream/flush transition streamGen={streamGen} flushGen={flushGen} in={inCh}ch@{inRate}Hz");
            }

            if (inRate != _curRate || inCh != _curChannels)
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
            int frameStride = (int)inCh * 2; // S16LE interleaved
            int frames = frameStride > 0 ? safeBytes / frameStride : 0;

            int respOffset = SpatialShmProtocol.OFF_RESP_BUF;
            int respCount = 0;

            fixed (byte* shmBase = shm)
            {
                byte* shmPtr = shmBase;

                void EmitEncodedFrame(ReadOnlySpan<short> pcm512)
                {
                    if (respCount >= SpatialShmProtocol.MAX_RESP_RECORDS) return;
                    byte[][] subs = _encoder.EncodeFrame512(pcm512);
                    // S95H AE DSP wraps each sdp_compress_feed write() in its own PES packet and requires
                    // the 126 B raw IAMF Descriptor OBUs at the head of EVERY Temporal Unit (Run 6 proved
                    // 4/4 TUs with descriptors decoded vs 0/1400 without -> OMX_NO_OUTPUT_FRAME_DONE > 600).
                    byte[] tu = Iamf512Builder.PackTemporalUnitForElementaryStream(
                        subs,
                        _descriptorObus,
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
                        HelperLogger.Info($"sidecar first IAMF ES TU streamGen={_lastStreamGen} flushGen={_lastFlushGen} inBandDescEveryTu={_descriptorObus.Length}B tuBytes={tu.Length} ptsNs={_nextOutPtsNs}");
                    }

                    respOffset += SpatialShmProtocol.REC_HDR_SIZE + alignedPayload;
                    respCount++;
                    _nextOutPtsNs += SpatialShmProtocol.IAMF_FRAME_DUR_NS;
                    Interlocked.Add(ref _totalTusOut, 1L);
                }

                if (frames > 0)
                {
                    ReadOnlySpan<byte> pcmBytes = new ReadOnlySpan<byte>(shmPtr + SpatialShmProtocol.OFF_REQ_BUF, frames * frameStride);
                    _accum.PushInterleavedBytes(pcmBytes, frames, 16, false, EmitEncodedFrame);
                    Interlocked.Add(ref _totalFramesIn, frames);
                }

                if ((reqFlags & SpatialShmProtocol.FLAG_FLUSH_DRAIN) != 0)
                {
                    _accum.Flush(EmitEncodedFrame);
                }
            }

            Interlocked.Add(ref _totalRequests, 1L);
            if (Volatile.Read(ref _totalRequests) == 1L)
                HelperLogger.Info($"sidecar first PCM slice processed: {inCh}ch@{inRate}Hz frames={frames} tusOut={respCount}");
            BinaryPrimitives.WriteUInt32LittleEndian(shm.Slice(SpatialShmProtocol.OFF_RESP_COUNT, 4), (uint)respCount);
            BinaryPrimitives.WriteUInt32LittleEndian(shm.Slice(SpatialShmProtocol.OFF_RESP_STATUS, 4), 0u);
            BinaryPrimitives.WriteUInt64LittleEndian(shm.Slice(SpatialShmProtocol.OFF_TOTAL_FRAMES_IN, 8), (ulong)Volatile.Read(ref _totalFramesIn));
            BinaryPrimitives.WriteUInt64LittleEndian(shm.Slice(SpatialShmProtocol.OFF_TOTAL_TUS_OUT, 8), (ulong)Volatile.Read(ref _totalTusOut));
            BinaryPrimitives.WriteUInt64LittleEndian(shm.Slice(SpatialShmProtocol.OFF_HEARTBEAT_MS, 8), (ulong)Compat.MonotonicMs());
            return respCount;
        }

        public void StartLinuxWorker(string shmPath = SpatialShmProtocol.DefaultShmPath)
        {
            if (_running) return;
            _stopRequested = false;
            _lastError = "";
            _shmRegion = SpatialShmProtocol.MappedShmRegion.CreateOrOpenLinux(shmPath, SpatialShmProtocol.TotalSize, unlinkOnDispose: true);
            SpatialShmProtocol.InitializeHeader(
                _shmRegion.AsSpan(),
                Process.GetCurrentProcess().Id,
                _bitrateKbps,
                _upmixMode,
                _encoder.PreSkipSamples,
                _iacbBytes);
            Thread.MemoryBarrier();

            _running = true;
            _workerThread = new Thread(WorkerLoop)
            {
                Name = "SpatialShmSidecar",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            _workerThread.Start();
            HelperLogger.Info($"sidecar worker started shm={shmPath} backend={_encoder.BackendName} bitrate={_bitrateKbps}kbps upmix={_upmixMode} iacb={_iacbBytes.Length}B descObus={_descriptorObus.Length}B");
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
                ulong* pHeartbeat = (ulong*)(basePtr + SpatialShmProtocol.OFF_HEARTBEAT_MS);
                uint lastSeenSeq = *pRespSeq;

                while (!_stopRequested)
                {
                    uint curReq = Volatile.Read(ref *pReqSeq);
                    if (curReq == lastSeenSeq)
                    {
                        Volatile.Write(ref *pHeartbeat, (ulong)Compat.MonotonicMs());
                        SpatialShmProtocol.FutexWait(pReqSeq, lastSeenSeq, timeoutMs: 50);
                        continue;
                    }

                    Thread.MemoryBarrier();
                    try
                    {
                        ProcessSingleRequest(region.AsSpan());
                    }
                    catch (Exception ex)
                    {
                        _lastError = ex.Message;
                        HelperLogger.Error("sidecar request error: " + ex.Message);
                        BinaryPrimitives.WriteUInt32LittleEndian(region.AsSpan().Slice(SpatialShmProtocol.OFF_RESP_COUNT, 4), 0u);
                        BinaryPrimitives.WriteUInt32LittleEndian(region.AsSpan().Slice(SpatialShmProtocol.OFF_RESP_STATUS, 4), 1u);
                    }
                    Thread.MemoryBarrier();
                    Volatile.Write(ref *pRespSeq, curReq);
                    lastSeenSeq = curReq;
                    SpatialShmProtocol.FutexWake(pRespSeq, 1u);
                }
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
            }
            finally
            {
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
            if (_shmRegion != null)
            {
                var tel = GetTelemetry();
                var b = tel.Breadcrumbs;
                HelperLogger.Info($"sidecar stopped reqs={tel.TotalRequests} framesIn={tel.TotalFramesIn} tusOut={tel.TotalTusOut} bc=[stage={b.LastStage} enter={b.HookEntered} attach={b.HookAttached} rmRet={b.GetResourceRet} srcQ={b.SrcQueries} caps={b.ProbeCaps}(ret={b.CapsPushRet}) bufs={b.ProbeBuffers} pushes={b.ProbePushes}(flow={b.LastPushFlow},err={b.PushErrors}) omxSrc(caps={b.OmxSrcCaps},bufs={b.OmxSrcBuffers},ev=0x{b.OmxSrcLastEvent:x})]");
                _shmRegion.Dispose();
                _shmRegion = null;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            if (_ownsEncoder)
            {
                try { _encoder.Dispose(); } catch { }
            }
        }
    }
}
