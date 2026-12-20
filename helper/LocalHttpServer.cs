using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SpatialBridge
{
    internal sealed class OnDemandServerOptions
    {
        public string Host { get; set; } = "127.0.0.1";
        public int Port { get; set; } = 47623;
        public int IdleTimeoutSec { get; set; } = 15;
        public int BitrateKbps { get; set; } = 640;
        public int TestDurationSec { get; set; } = 18;
        public bool IncludeTestVideo { get; set; } = true;
        public string LayoutMode { get; set; } = "auto-714";
        public string UpmixMode { get; set; } = "diffuse-height";
        public string Plain71Mode { get; set; } = "native-710-iamf";
        public string? StatusFilePath { get; set; }
        public string? LogFilePath { get; set; }
        public bool AllowOfflineSilenceStub { get; set; } = false;
        public bool AllowFfmpegCli { get; set; } = false;
        public bool EnableDtsXObjects { get; set; } = false;
        public bool SystemWideMode { get; set; } = false;
        public bool SystemWideAllSw { get; set; } = false;
        public string SystemWidePatchProfile { get; set; } = "phase2c";
    }

    /// <summary>
    /// Crash-loop circuit breaker for Phase 2b System-Wide muse-server patching.
    /// Trips and refuses further re-patching if muse-server restarts >= MaxRestartsInWindow
    /// times within WindowMs (default: 2 restarts within 120 seconds of patching).
    /// </summary>
    internal sealed class SystemWideCircuitBreaker
    {
        public const int DefaultMaxRestarts = 2;
        public const long DefaultWindowMs = 120_000L;

        private readonly int _maxRestarts;
        private readonly long _windowMs;
        private readonly List<long> _restartTimestampsMs = new List<long>();
        private int _lastPatchedPid;
        private long _lastPatchedAtMs;

        public bool Tripped { get; private set; }
        public string Reason { get; private set; } = "";
        public int RestartsInWindow => _restartTimestampsMs.Count;
        public int LastPatchedPid => _lastPatchedPid;

        public SystemWideCircuitBreaker(int maxRestarts = DefaultMaxRestarts, long windowMs = DefaultWindowMs)
        {
            _maxRestarts = Math.Max(1, maxRestarts);
            _windowMs = Math.Max(5_000L, windowMs);
        }

        public void RecordPatchSuccess(int pid, long nowMs)
        {
            if (pid > 0)
            {
                _lastPatchedPid = pid;
                _lastPatchedAtMs = nowMs;
            }
        }

        /// <summary>
        /// Observes current muse-server PID. Returns true if the circuit breaker just tripped
        /// (or is already tripped), meaning caller MUST NOT re-patch and MUST auto-disable.
        /// </summary>
        public bool ObservePid(int currentPid, long nowMs)
        {
            if (Tripped) return true;
            if (currentPid <= 0 || _lastPatchedPid <= 0 || currentPid == _lastPatchedPid)
                return false;

            _restartTimestampsMs.RemoveAll(ts => (nowMs - ts) > _windowMs);
            if (_lastPatchedAtMs > 0 && (nowMs - _lastPatchedAtMs) <= _windowMs)
            {
                _restartTimestampsMs.Add(nowMs);
            }
            else
            {
                _restartTimestampsMs.Clear();
                _restartTimestampsMs.Add(nowMs);
            }

            if (_restartTimestampsMs.Count >= _maxRestarts)
            {
                Tripped = true;
                Reason = $"muse-server-crash-loop({_restartTimestampsMs.Count} restarts within {_windowMs / 1000}s; pid {_lastPatchedPid}->{currentPid})";
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// On-demand, 100% RAM-only HTTP/1.1 streaming server for 5.1.2 IAMF_OPUS fMP4.
    /// Enforces LocalAddressGuard.IsLocal() on every connection and automatically exits
    /// once active streams drop to 0 for IdleTimeoutSec (0 MB RAM / 0% CPU at idle).
    /// </summary>
    internal sealed class LocalHttpServer : IDisposable
    {
        internal static readonly HttpClient UpstreamHttp = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(10),
            AutomaticDecompression = DecompressionMethods.None
        })
        {
            Timeout = Timeout.InfiniteTimeSpan // Per-request header timeout handled in HttpRangeSource; body streaming survives long pauses!
        };

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        };

        private readonly OnDemandServerOptions _opts;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly object _cacheLock = new object();
        private byte[]? _cachedTestClip;
        private string? _cachedTestKey;

        private int _activeRequests;
        private int _totalServed;
        private long _lastActivityTicks;
        private int _boundPort;
        private SpatialShmSidecar? _sidecar;
        private SystemWidePatchResult? _lastPatchResult;
        private int _lastPatchedMusePid;
        private readonly SystemWideCircuitBreaker _circuitBreaker = new SystemWideCircuitBreaker();
        private volatile string _lastSpatialMode = "idle";
        private volatile string? _lastSpatialDetail;
        private volatile string? _lastBedArch;

        public int BoundPort => _boundPort;

        public LocalHttpServer(OnDemandServerOptions opts)
        {
            _opts = opts;
            IPAddress bindAddr = string.Equals(opts.Host, "0.0.0.0", StringComparison.Ordinal)
                ? IPAddress.Any
                : IPAddress.Parse(opts.Host);
            _listener = new TcpListener(bindAddr, opts.Port);
            _lastActivityTicks = DateTime.UtcNow.Ticks;
        }

        public async Task RunAsync(CancellationToken externalCt = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, externalCt);
            _listener.Start();
            _boundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            TouchActivity();
            if (!string.IsNullOrWhiteSpace(_opts.LogFilePath))
                HelperLogger.Configure(_opts.LogFilePath);
            HelperLogger.Info($"server start pid={Compat.ProcessId} port={_boundPort} mode={(_opts.SystemWideMode ? "system-wide" : "on-demand")} profile={SystemWidePatcher.NormalizePatchProfile(_opts.SystemWidePatchProfile)} bitrate={_opts.BitrateKbps} layout={_opts.LayoutMode} upmix={_opts.UpmixMode} plain71={_opts.Plain71Mode} allSw={_opts.SystemWideAllSw}");

            Task? systemWideWatcher = null;
            if (_opts.SystemWideMode)
            {
                StartSystemWideSidecarAndPatch();
                systemWideWatcher = RunSystemWideWatcherAsync(linked.Token);
            }
            WriteStatusFile(_opts.SystemWideMode ? "system-wide" : "active");

            var idleTask = _opts.SystemWideMode ? Task.CompletedTask : RunIdleWatchdogAsync(linked.Token);
            try
            {
                while (!linked.Token.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        var acceptTask = _listener.AcceptTcpClientAsync();
                        var completed = await Task.WhenAny(acceptTask, Task.Delay(Timeout.Infinite, linked.Token));
                        if (completed != acceptTask) break;
                        client = await acceptTask;
                    }
                    catch (ObjectDisposedException) { break; }
                    catch (SocketException) when (linked.Token.IsCancellationRequested) { break; }

                    _ = Task.Run(() => HandleClientAsync(client, linked.Token));
                }
            }
            finally
            {
                try { _listener.Stop(); } catch { }
                _cts.Cancel();
                try { await idleTask; } catch { }
                if (systemWideWatcher != null)
                {
                    try { await systemWideWatcher; } catch { }
                }
                StopSystemWideAndRestore();
                WriteStatusFile(_circuitBreaker.Tripped ? "circuit-breaker-tripped" : "stopped");
                HelperLogger.Info($"server stopped pid={Compat.ProcessId} totalServed={Volatile.Read(ref _totalServed)} circuitBreakerTripped={_circuitBreaker.Tripped}");
            }
        }

        internal static byte[] SelectLiveIacb(SpatialShmSidecar sidecar, string? layoutMode) =>
            string.Equals(RemuxOptions.NormalizeLayoutMode(layoutMode), "auto-714", StringComparison.OrdinalIgnoreCase)
                ? sidecar.IacbBytes714
                : sidecar.IacbBytes;

        private void StartSystemWideSidecarAndPatch()
        {
            try
            {
                var enc = CreateEncoder(_opts.BitrateKbps);
                _sidecar = new SpatialShmSidecar(
                    enc,
                    _opts.BitrateKbps,
                    _opts.UpmixMode,
                    ownsEncoder: true,
                    plain71Mode: _opts.Plain71Mode,
                    enableDtsXObjects: _opts.EnableDtsXObjects,
                    allowFfmpegCli: _opts.AllowFfmpegCli,
                    watermarkManager: AlsaWatermarkManager.Default,
                    layoutMode: _opts.LayoutMode);
                if (Compat.IsLinux())
                {
                    // Pre-warm native decoder libraries (libavcodec / GStreamer ffdec_dca) BEFORE live patching
                    // so the first CODEC_DTS_ES packet never stalls >200 ms on cold dlopen/gst_init inside the SHM futex window.
                    try
                    {
                        var pre = AudioDecoderFactory.Preflight();
                        bool dtsOk = pre.Decoders.TryGetValue("dts", out bool d) && d;
                        HelperLogger.Info($"System-Wide decoder pre-warm: arch={pre.RecommendedDtsBedArch} dts={dtsOk} lavc={pre.LavcLibraryPath ?? "none"} gst={pre.GStreamerVersion ?? "none"}");
                    }
                    catch (Exception preEx)
                    {
                        HelperLogger.Warn("System-Wide decoder pre-warm warning: " + preEx.Message);
                    }

                    _sidecar.StartLinuxWorker(SpatialShmProtocol.DefaultShmPath);
                    string profile = SystemWidePatcher.NormalizePatchProfile(_opts.SystemWidePatchProfile);
                    byte[] liveIacb = SelectLiveIacb(_sidecar, _opts.LayoutMode);
                    _lastPatchResult = SystemWidePatcher.ApplyLive(liveIacb, _opts.SystemWideAllSw, profile);
                    if (_lastPatchResult.Ok)
                    {
                        _lastPatchedMusePid = _lastPatchResult.MusePid;
                        _circuitBreaker.RecordPatchSuccess(_lastPatchResult.MusePid, Compat.MonotonicMs());
                    }
                }
                else
                {
                    _lastPatchResult = new SystemWidePatchResult
                    {
                        Ok = false,
                        Message = "non-linux-host-sidecar-standby"
                    };
                }
            }
            catch (Exception ex)
            {
                _lastPatchResult = new SystemWidePatchResult
                {
                    Ok = false,
                    Message = "system-wide-init-error:" + ex.Message
                };
                HelperLogger.Error("StartSystemWideSidecarAndPatch failed: " + ex.Message);
            }
        }

        private async Task RunSystemWideWatcherAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(1500, ct); } catch (OperationCanceledException) { break; }
                if (!Compat.IsLinux() || _sidecar == null) continue;
                try
                {
                    int pid = SystemWidePatcher.FindMuseServerPid();
                    if (pid <= 0) continue;

                    long nowMs = Compat.MonotonicMs();
                    if (_lastPatchedMusePid > 0 && pid != _lastPatchedMusePid)
                    {
                        string profLog = SystemWidePatcher.NormalizePatchProfile(_opts.SystemWidePatchProfile);
                        HelperLogger.Warn($"muse-server PID changed {_lastPatchedMusePid} -> {pid} while System-Wide ({profLog}) active");
                        if (_circuitBreaker.ObservePid(pid, nowMs))
                        {
                            HelperLogger.Error($"CIRCUIT BREAKER TRIPPED: {_circuitBreaker.Reason} — auto-disabling System-Wide without re-patching!");
                            _lastPatchResult = new SystemWidePatchResult
                            {
                                Ok = false,
                                OtaBlocked = true,
                                MusePid = pid,
                                PatchProfile = profLog,
                                Message = "circuit-breaker-tripped:" + _circuitBreaker.Reason
                            };
                            WriteStatusFile("circuit-breaker-tripped");
                            RequestStop();
                            break;
                        }
                    }

                    // Re-apply idempotently on single muse-server restart OR when lazy-loaded libgstffmpeg.so appears
                    // Never spam retries on the same PID after an OTA/fail-closed block.
                    string profile = SystemWidePatcher.NormalizePatchProfile(_opts.SystemWidePatchProfile);
                    int expPatches = _lastPatchResult?.ExpectedPatches > 0
                        ? _lastPatchResult.ExpectedPatches
                        : (profile == "phase2c" ? 6 : 10);
                    bool otaBlockedSamePid = _lastPatchResult != null && _lastPatchResult.OtaBlocked && _lastPatchResult.MusePid == pid;
                    bool waitingForLazyFf = pid == _lastPatchedMusePid
                        && _lastPatchResult != null
                        && _lastPatchResult.Ok
                        && _lastPatchResult.AppliedPatches < expPatches
                        && profile != "mmf-only"
                        && !SystemWidePatcher.IsLibraryMapped(pid, SystemWidePatcher.LIB_FF);
                    if (!otaBlockedSamePid && !waitingForLazyFf && (pid != _lastPatchedMusePid || _lastPatchResult == null || !_lastPatchResult.Ok || _lastPatchResult.AppliedPatches < expPatches))
                    {
                        byte[] liveIacb = SelectLiveIacb(_sidecar, _opts.LayoutMode);
                        var r = SystemWidePatcher.ApplyLive(liveIacb, _opts.SystemWideAllSw, profile);
                        _lastPatchResult = r;
                        if (r.Ok)
                        {
                            _lastPatchedMusePid = r.MusePid;
                            _circuitBreaker.RecordPatchSuccess(r.MusePid, nowMs);
                        }
                    }
                    WriteStatusFile("system-wide");
                }
                catch { }
            }
        }

        private void StopSystemWideAndRestore()
        {
            try
            {
                if (_opts.SystemWideMode && Compat.IsLinux())
                {
                    try { SystemWidePatcher.RestoreLiveToStock(); } catch { }
                }
                if (_sidecar != null)
                {
                    try { _sidecar.Dispose(); } catch { }
                    _sidecar = null;
                }
            }
            finally
            {
                try { AlsaWatermarkManager.Default.RestoreOriginalIfModified(); } catch { }
            }
        }

        public void RequestStop()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
        }

        private void TouchActivity()
        {
            Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);
        }

        private async Task RunIdleWatchdogAsync(CancellationToken ct)
        {
            int timeoutSec = Math.Clamp(_opts.IdleTimeoutSec, 2, 300);
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(500, ct); } catch (OperationCanceledException) { break; }
                if (Volatile.Read(ref _activeRequests) > 0)
                {
                    TouchActivity();
                    continue;
                }
                long lastTicks = Interlocked.Read(ref _lastActivityTicks);
                double idleSec = (DateTime.UtcNow.Ticks - lastTicks) / (double)TimeSpan.TicksPerSecond;
                if (idleSec >= timeoutSec)
                {
                    RequestStop();
                    break;
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                client.NoDelay = true;
                client.SendBufferSize = 65536; // Bounded TCP send buffer gives natural socket backpressure when encoding ~3x realtime
                client.SendTimeout = 0;
                client.ReceiveTimeout = 0;
                try { client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); } catch { }
                var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                using var stream = client.GetStream();
                stream.WriteTimeout = Timeout.Infinite;
                stream.ReadTimeout = Timeout.Infinite;

                if (!LocalAddressGuard.IsLocal(remoteIp))
                {
                    await WriteJsonResponseAsync(stream, 403, "Forbidden", new { ok = false, error = "local-only" }, ct);
                    return;
                }

                var req = await ReadHttpRequestHeadAsync(stream, ct);
                if (req == null) return;

                if (req.Path == "/internal/health" || req.Path == "/health")
                {
                    TouchActivity();
                    await WriteJsonResponseAsync(stream, 200, "OK", new
                    {
                        ok = true,
                        pid = Compat.ProcessId,
                        port = _boundPort,
                        activeRequests = Volatile.Read(ref _activeRequests),
                        totalServed = Volatile.Read(ref _totalServed),
                        idleTimeoutSec = _opts.IdleTimeoutSec,
                        layoutMode = _opts.LayoutMode,
                        upmixMode = _opts.UpmixMode,
                        plain71Mode = _opts.Plain71Mode,
                        alsaWatermark = AlsaWatermarkManager.Default.GetStatus(),
                        spatialMode = _lastSpatialMode,
                        spatialDetail = _lastSpatialDetail,
                        bedDecoderArch = _lastBedArch,
                        enableDtsXObjects = _opts.EnableDtsXObjects,
                        systemWideMode = _opts.SystemWideMode,
                        systemWide = _opts.SystemWideMode ? new
                        {
                            patchProfile = SystemWidePatcher.NormalizePatchProfile(_opts.SystemWidePatchProfile),
                            patch = _lastPatchResult,
                            sidecar = _sidecar?.GetTelemetry(),
                            circuitBreaker = new
                            {
                                tripped = _circuitBreaker.Tripped,
                                reason = _circuitBreaker.Reason,
                                restartsInWindow = _circuitBreaker.RestartsInWindow
                            }
                        } : null
                    }, ct);
                    return;
                }

                if (req.Path == "/internal/system-wide-status")
                {
                    TouchActivity();
                    var sidecarTel = _sidecar?.GetTelemetry();
                    await WriteJsonResponseAsync(stream, 200, "OK", new
                    {
                        ok = true,
                        systemWideMode = _opts.SystemWideMode,
                        systemWideAllSw = _opts.SystemWideAllSw,
                        patchProfile = SystemWidePatcher.NormalizePatchProfile(_opts.SystemWidePatchProfile),
                        layoutMode = _opts.LayoutMode,
                        plain71Mode = _opts.Plain71Mode,
                        alsaWatermark = AlsaWatermarkManager.Default.GetStatus(),
                        patch = _lastPatchResult,
                        sidecar = sidecarTel,
                        oamdTelemetry = sidecarTel?.OamdTelemetry,
                        circuitBreaker = new
                        {
                            tripped = _circuitBreaker.Tripped,
                            reason = _circuitBreaker.Reason,
                            restartsInWindow = _circuitBreaker.RestartsInWindow
                        }
                    }, ct);
                    return;
                }

                Interlocked.Increment(ref _activeRequests);
                Interlocked.Increment(ref _totalServed);
                TouchActivity();
                WriteStatusFile("streaming");

                try
                {
                    if (req.Method != "GET" && req.Method != "HEAD")
                    {
                        await WriteJsonResponseAsync(stream, 405, "Method Not Allowed", new { ok = false, error = "method-not-allowed" }, ct);
                        return;
                    }

                    if (req.Path == "/test-512.mp4")
                    {
                        await HandleTestClipAsync(stream, req, ct);
                    }
                    else if (req.Path == "/live-512.mp4")
                    {
                        await HandleLiveStreamAsync(stream, req, ct);
                    }
                    else if (req.Path == "/probe")
                    {
                        await HandleProbeAsync(stream, req, ct);
                    }
                    else if (req.Path == "/stream.mp4")
                    {
                        await HandleSourceStreamAsync(stream, req, ct);
                    }
                    else
                    {
                        await WriteJsonResponseAsync(stream, 404, "Not Found", new { ok = false, error = "not-found" }, ct);
                    }
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                catch (Exception ex)
                {
                    try
                    {
                        await WriteJsonResponseAsync(stream, 500, "Internal Server Error", new { ok = false, error = ex.Message }, ct);
                    }
                    catch { }
                }
                finally
                {
                    Interlocked.Decrement(ref _activeRequests);
                    TouchActivity();
                    WriteStatusFile("active");
                }
            }
        }

        private IOpus512Encoder CreateEncoder(int bitrateKbps)
        {
            int bps = Math.Clamp(bitrateKbps, 192, 1024) * 1000;
            try
            {
                return new NativeOpus.NativeOpus512Encoder(bps);
            }
            catch (DllNotFoundException) when (_opts.AllowOfflineSilenceStub)
            {
                return new OfflineSilenceOpus512Encoder(bps);
            }
        }

        private async Task HandleTestClipAsync(NetworkStream stream, ParsedHttpRequest req, CancellationToken ct)
        {
            int durSec = ParseQueryInt(req.Query, "duration", _opts.TestDurationSec, 6, 60);
            int bitrateKbps = ParseQueryInt(req.Query, "bitrate", _opts.BitrateKbps, 192, 1024);
            bool includeVideo = ParseQueryBool(req.Query, "video", _opts.IncludeTestVideo);
            bool chunkedMode = ParseQueryBool(req.Query, "stream", false);
            string reqLayout = req.Query.TryGetValue("layout", out string? lq) && !string.IsNullOrWhiteSpace(lq)
                ? lq.Trim().ToLowerInvariant()
                : "5.1.2";
            var layout = (reqLayout == "7.1.4" || reqLayout == "714")
                ? Iamf512Builder.IamfLayoutKind.Layout714
                : ((reqLayout == "7.1.0" || reqLayout == "710")
                    ? Iamf512Builder.IamfLayoutKind.Layout710
                    : Iamf512Builder.IamfLayoutKind.Layout512);

            if (chunkedMode && layout == Iamf512Builder.IamfLayoutKind.Layout512)
            {
                await StreamGeneratedFragmentsAsync(stream, req.Method == "HEAD", durSec, bitrateKbps, includeVideo, loop: false, ct);
                return;
            }

            string layoutTag = Iamf512Builder.LayoutToString(layout);
            string cacheKey = $"{layoutTag}:{durSec}:{bitrateKbps}:{(includeVideo ? 1 : 0)}";
            byte[] clip;
            lock (_cacheLock)
            {
                if (_cachedTestClip != null && _cachedTestKey == cacheKey)
                {
                    clip = _cachedTestClip;
                }
                else
                {
                    using var enc = CreateEncoder(bitrateKbps);
                    clip = GenerateFiniteTest512Fmp4(enc, durSec, includeVideo, layout);
                    _cachedTestClip = clip;
                    _cachedTestKey = cacheKey;
                }
            }

            long totalLen = clip.Length;
            long start = 0, end = totalLen - 1;
            bool isPartial = false;

            if (req.Headers.TryGetValue("range", out string? rangeVal) && TryParseSingleByteRange(rangeVal, totalLen, out long rs, out long re))
            {
                start = rs;
                end = re;
                isPartial = true;
            }

            long sendLen = end - start + 1;
            string layoutHdr = layout == Iamf512Builder.IamfLayoutKind.Layout714
                ? "dual(stereo+5.1.2+7.1.4)"
                : (layout == Iamf512Builder.IamfLayoutKind.Layout710 ? "dual(stereo+7.1.0)" : "dual(stereo+5.1.2)");
            var sb = new StringBuilder(256);
            sb.Append(isPartial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
            sb.Append("Content-Type: video/mp4\r\n");
            sb.Append("Accept-Ranges: bytes\r\n");
            sb.Append("Cache-Control: no-store\r\n");
            sb.Append("X-Spatial-Codec: IAMF_OPUS\r\n");
            sb.Append($"X-Spatial-Layout: {layoutHdr}\r\n");
            if (isPartial)
                sb.Append($"Content-Range: bytes {start}-{end}/{totalLen}\r\n");
            sb.Append($"Content-Length: {sendLen}\r\n");
            sb.Append("Connection: close\r\n\r\n");

            byte[] hdr = Encoding.ASCII.GetBytes(sb.ToString());
            await stream.WriteAsync(hdr, 0, hdr.Length, ct);
            if (req.Method != "HEAD")
            {
                await stream.WriteAsync(clip, (int)start, (int)sendLen, ct);
            }
            await stream.FlushAsync(ct);
        }

        private async Task HandleLiveStreamAsync(NetworkStream stream, ParsedHttpRequest req, CancellationToken ct)
        {
            int durSec = ParseQueryInt(req.Query, "duration", _opts.TestDurationSec, 6, 60);
            int bitrateKbps = ParseQueryInt(req.Query, "bitrate", _opts.BitrateKbps, 192, 1024);
            bool includeVideo = ParseQueryBool(req.Query, "video", _opts.IncludeTestVideo);
            await StreamGeneratedFragmentsAsync(stream, req.Method == "HEAD", durSec, bitrateKbps, includeVideo, loop: true, ct);
        }

        private async Task StreamGeneratedFragmentsAsync(
            NetworkStream stream,
            bool headOnly,
            int cycleDurationSec,
            int bitrateKbps,
            bool includeVideo,
            bool loop,
            CancellationToken ct)
        {
            using var enc = CreateEncoder(bitrateKbps);
            var videoCfg = includeVideo ? Fmp4Muxer.CreateMinimalTestVideoConfig(1000) : null;
            var muxer = new Fmp4Muxer(videoCfg, (ushort)enc.PreSkipSamples, (uint)enc.BitrateBps);

            string hdr = "HTTP/1.1 200 OK\r\n" +
                "Content-Type: video/mp4\r\n" +
                "Transfer-Encoding: chunked\r\n" +
                "Cache-Control: no-store\r\n" +
                "X-Spatial-Codec: IAMF_OPUS\r\n" +
                "X-Spatial-Layout: dual(stereo+5.1.2)\r\n" +
                "Connection: close\r\n\r\n";
            byte[] hdrBytes = Encoding.ASCII.GetBytes(hdr);
            await stream.WriteAsync(hdrBytes, 0, hdrBytes.Length, ct);
            if (headOnly) { await stream.FlushAsync(ct); return; }

            byte[] init = muxer.BuildInitSegment("Main", "5.1.2_Channel_ID", loop ? 0.0 : cycleDurationSec);
            await WriteChunkAsync(stream, init, ct);

            short[] pcm = new short[ChannelId512Generator.FrameSamples * ChannelId512Generator.Channels];
            byte[]? idr = includeVideo ? Fmp4Muxer.GetMinimalTestVideoIdrSample() : null;
            var tus = new List<byte[]>(50);
            var vids = includeVideo ? new List<Fmp4VideoSample>(1) : null;

            long totalFrames = loop ? long.MaxValue : (long)cycleDurationSec * 50L;
            long frameIdx = 0;

            while (frameIdx < totalFrames && !ct.IsCancellationRequested)
            {
                tus.Clear();
                vids?.Clear();
                int batch = (int)Math.Min(50, totalFrames - frameIdx);
                for (int i = 0; i < batch; i++)
                {
                    ChannelId512Generator.FillFrame(pcm, (frameIdx + i) * ChannelId512Generator.FrameSamples, cycleDurationSec, loop);
                    byte[][] subs = enc.EncodeFrame512(pcm);
                    tus.Add(Iamf512Builder.PackTemporalUnitForIsobmff(subs));
                }
                if (includeVideo && idr != null && vids != null)
                {
                    vids.Add(new Fmp4VideoSample(idr, (uint)(batch * 20), 0, true));
                }

                byte[] frag = muxer.BuildFragment(tus, vids);
                await WriteChunkAsync(stream, frag, ct);
                TouchActivity();
                frameIdx += batch;

                if (loop)
                    await Task.Delay(500, ct);
            }

            await WriteFinalChunkAsync(stream, ct);
        }

        private async Task HandleProbeAsync(NetworkStream stream, ParsedHttpRequest req, CancellationToken ct)
        {
            if (!TryGetValidSourceUri(req.Query, out Uri? uri, out string? err))
            {
                await WriteJsonResponseAsync(stream, 400, "Bad Request", new { ok = false, error = err }, ct);
                return;
            }
            using var src = new HttpRangeSource(UpstreamHttp, uri!);
            var probe = SourceRemuxer.ProbeSource(src);
            await WriteJsonResponseAsync(stream, probe.Ok ? 200 : 422, probe.Ok ? "OK" : "Unprocessable Entity", probe, ct);
        }

        private async Task HandleSourceStreamAsync(NetworkStream stream, ParsedHttpRequest req, CancellationToken ct)
        {
            if (!TryGetValidSourceUri(req.Query, out Uri? uri, out string? err))
            {
                await WriteJsonResponseAsync(stream, 400, "Bad Request", new { ok = false, error = err }, ct);
                return;
            }

            int bitrateKbps = ParseQueryInt(req.Query, "bitrate", _opts.BitrateKbps, 192, 1024);
            string layoutMode = req.Query.TryGetValue("layoutMode", out string? lm) && !string.IsNullOrWhiteSpace(lm)
                ? lm
                : (req.Query.TryGetValue("layout", out string? lm2) && !string.IsNullOrWhiteSpace(lm2) ? lm2 : _opts.LayoutMode);
            string upmix = req.Query.TryGetValue("upmix", out string? um) && !string.IsNullOrWhiteSpace(um) ? um : _opts.UpmixMode;
            string plain71 = req.Query.TryGetValue("plain71", out string? p71) && !string.IsNullOrWhiteSpace(p71) ? p71 : _opts.Plain71Mode;
            double startSec = ParseQueryDouble(req.Query, "start", 0.0, 0.0, 86400.0);
            int? audioTrack = req.Query.TryGetValue("audioTrack", out string? at) && int.TryParse(at, out int atn) ? atn : (int?)null;
            bool enableDtsXObjects = ParseQueryBool(req.Query, "dtsxObjects", _opts.EnableDtsXObjects);

            // Detect bounded early-window Range probes (e.g. Samsung AVPlay / Nuvio "Range: bytes=0-65535"
            // AND mid-file header probes like "Range: bytes=1048576-2097151" within first 4 MiB)
            bool hasRange = req.Headers.TryGetValue("range", out string? rangeHdr) && !string.IsNullOrWhiteSpace(rangeHdr);
            bool isBoundedWindowProbe = false;
            long probeStart = 0;
            long probeEnd = 0;
            if (hasRange && TryParseUnboundedRangeHeader(rangeHdr!, out long reqStart, out long reqEnd)
                && reqStart >= 0 && reqEnd >= reqStart && reqEnd <= 4 * 1024 * 1024)
            {
                isBoundedWindowProbe = true;
                probeStart = reqStart;
                probeEnd = reqEnd;
            }

            // Skip redundant upstream HEAD when streaming MKV from t=0 (1 single HTTP connection -> fast movie cold start!)
            bool needHead = req.Method == "HEAD" || startSec > 0.0 || isBoundedWindowProbe;
            using var src = new HttpRangeSource(UpstreamHttp, uri!, probeHead: needHead);

            // Fast HEAD probe for Samsung AVPlay / browser pre-flight
            if (req.Method == "HEAD")
            {
                var probe = SourceRemuxer.ProbeSource(src);
                if (!probe.Ok)
                {
                    await WriteJsonResponseAsync(stream, 422, "Unprocessable Entity", probe, ct);
                    return;
                }
                bool headIs3d = probe.AtmosDetected || probe.DtsXDetected;
                bool headIs714 = headIs3d && RemuxOptions.NormalizeLayoutMode(layoutMode) == "auto-714";
                bool headIs710 = !headIs3d
                    && RemuxOptions.IsNative710Requested(plain71)
                    && probe.SelectedAudioChannels == 8
                    && AlsaWatermarkManager.Default.ProbeControlAvailable();
                string headLayoutHdr = headIs714 ? "dual(stereo+5.1.2+7.1.4)" : (headIs710 ? "dual(stereo+7.1.0)" : "dual(stereo+5.1.2)");
                string h = "HTTP/1.1 200 OK\r\n" +
                    "Content-Type: video/mp4\r\n" +
                    "Accept-Ranges: bytes\r\n" +
                    "Cache-Control: no-store\r\n" +
                    "X-Spatial-Codec: IAMF_OPUS\r\n" +
                    $"X-Spatial-Layout: {headLayoutHdr}\r\n" +
                    $"X-Spatial-Mode: {probe.ExpectedSpatialMode}\r\n" +
                    $"X-Spatial-Source-Audio: {probe.SelectedAudioCanonical ?? "unknown"}({probe.SelectedAudioChannels}ch)\r\n" +
                    "Connection: close\r\n\r\n";
                byte[] hb = Encoding.ASCII.GetBytes(h);
                await stream.WriteAsync(hb, 0, hb.Length, ct);
                await stream.FlushAsync(ct);
                return;
            }

            using var enc = CreateEncoder(bitrateKbps);

            // Answer bounded early-window Range probes (bytes=0-65535, bytes=1048576-2097151, etc. <= 4 MiB)
            // with genuine HTTP 206 Partial Content without streaming the whole movie!
            if (isBoundedWindowProbe)
            {
                long wantTotalBytes = probeEnd + 1;
                using var ms = new MemoryStream((int)Math.Min(wantTotalBytes + 65536, 5 * 1024 * 1024));
                var probeTelemetry = new SpatialTelemetryState();
                try
                {
                    SourceRemuxer.RemuxToIamf512Fmp4(src, ms, enc, new RemuxOptions
                    {
                        LayoutMode = layoutMode,
                        UpmixMode = upmix,
                        Plain71Mode = plain71,
                        StartSec = startSec,
                        AudioTrackNumber = audioTrack,
                        AllowFfmpegCli = _opts.AllowFfmpegCli,
                        EnableDtsXObjects = enableDtsXObjects,
                        MaxOutputBytes = wantTotalBytes,
                        Telemetry = probeTelemetry,
                        WatermarkManager = AlsaWatermarkManager.Default
                    });
                    _lastSpatialMode = probeTelemetry.ActiveMode;
                    _lastSpatialDetail = probeTelemetry.Detail;
                    _lastBedArch = probeTelemetry.BedDecoderArch;
                }
                catch (UnsupportedAudioCodecException uex)
                {
                    await WriteJsonResponseAsync(stream, 422, "Unprocessable Entity", new
                    {
                        ok = false,
                        error = "unsupported-audio-codec",
                        container = uex.Container,
                        detectedCodec = uex.DetectedCodec,
                        channels = uex.Channels,
                        detail = uex.Message
                    }, ct);
                    return;
                }
                catch (Exception ex)
                {
                    await WriteJsonResponseAsync(stream, 422, "Unprocessable Entity", new { ok = false, error = "remux-failed", detail = ex.Message }, ct);
                    return;
                }

                byte[] buf = ms.ToArray();
                if (probeStart >= buf.Length)
                {
                    string r416 = $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{buf.Length}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                    byte[] r416b = Encoding.ASCII.GetBytes(r416);
                    await stream.WriteAsync(r416b, 0, r416b.Length, ct);
                    await stream.FlushAsync(ct);
                    return;
                }
                long actualEnd = Math.Min(probeEnd, buf.Length - 1);
                int sendLen = (int)(actualEnd - probeStart + 1);
                long estTotal = src.Length > actualEnd + 1 ? src.Length : (buf.Length < wantTotalBytes ? buf.Length : 0);
                string totalStr = estTotal > 0 ? estTotal.ToString(CultureInfo.InvariantCulture) : "*";
                string probeLayoutHdr = probeTelemetry.ActiveLayout == "7.1.4"
                    ? "dual(stereo+5.1.2+7.1.4)"
                    : (probeTelemetry.ActiveLayout == "7.1.0" ? "dual(stereo+7.1.0)" : "dual(stereo+5.1.2)");
                string pHdr = "HTTP/1.1 206 Partial Content\r\n" +
                    "Content-Type: video/mp4\r\n" +
                    "Accept-Ranges: bytes\r\n" +
                    "Cache-Control: no-store\r\n" +
                    "X-Spatial-Codec: IAMF_OPUS\r\n" +
                    $"X-Spatial-Layout: {probeLayoutHdr}\r\n" +
                    $"X-Spatial-Mode: {probeTelemetry.ActiveMode}\r\n" +
                    $"Content-Range: bytes {probeStart}-{actualEnd}/{totalStr}\r\n" +
                    $"Content-Length: {sendLen}\r\n" +
                    "Connection: close\r\n\r\n";
                byte[] pHdrBytes = Encoding.ASCII.GetBytes(pHdr);
                await stream.WriteAsync(pHdrBytes, 0, pHdrBytes.Length, ct);
                await stream.WriteAsync(buf, (int)probeStart, sendLen, ct);
                await stream.FlushAsync(ct);
                return;
            }

            var streamTelemetry = new SpatialTelemetryState();
            using var chunkedOut = new ChunkedHttpBridgeStream(stream, ct, () =>
            {
                TouchActivity();
                if (_lastSpatialMode != streamTelemetry.ActiveMode)
                {
                    _lastSpatialMode = streamTelemetry.ActiveMode;
                    _lastSpatialDetail = streamTelemetry.Detail;
                    _lastBedArch = streamTelemetry.BedDecoderArch;
                    WriteStatusFile("streaming");
                }
            }, () => streamTelemetry.ActiveMode, () => streamTelemetry.ActiveLayout);
            try
            {
                var remuxOpts = new RemuxOptions
                {
                    LayoutMode = layoutMode,
                    UpmixMode = upmix,
                    Plain71Mode = plain71,
                    StartSec = startSec,
                    AudioTrackNumber = audioTrack,
                    AllowFfmpegCli = _opts.AllowFfmpegCli,
                    EnableDtsXObjects = enableDtsXObjects,
                    Telemetry = streamTelemetry,
                    WatermarkManager = AlsaWatermarkManager.Default
                };
                var summary = SourceRemuxer.RemuxToIamf512Fmp4(src, chunkedOut, enc, remuxOpts);
                _lastSpatialMode = summary.SpatialMode;
                _lastSpatialDetail = summary.SpatialDetail;
                _lastBedArch = streamTelemetry.BedDecoderArch;
                await chunkedOut.CompleteAsync();
            }
            catch (UnsupportedAudioCodecException uex) when (!chunkedOut.HeadersSent)
            {
                await WriteJsonResponseAsync(stream, 422, "Unprocessable Entity", new
                {
                    ok = false,
                    error = "unsupported-audio-codec",
                    container = uex.Container,
                    detectedCodec = uex.DetectedCodec,
                    channels = uex.Channels,
                    detail = uex.Message
                }, ct);
            }
            catch (Exception ex) when (!chunkedOut.HeadersSent)
            {
                await WriteJsonResponseAsync(stream, 422, "Unprocessable Entity", new
                {
                    ok = false,
                    error = "remux-failed",
                    detail = ex.Message
                }, ct);
            }
        }

        private static bool TryGetValidSourceUri(Dictionary<string, string> query, out Uri? uri, out string? error)
        {
            uri = null; error = null;
            if (!query.TryGetValue("url", out string? srcUrl) || string.IsNullOrWhiteSpace(srcUrl))
            {
                error = "missing-url"; return false;
            }
            if (!Uri.TryCreate(srcUrl, UriKind.Absolute, out Uri? parsed)
                || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
            {
                error = "only-http-https-supported"; return false;
            }
            uri = parsed;
            return true;
        }

        public static byte[] GenerateFiniteTest512Fmp4(
            IOpus512Encoder encoder,
            int durationSec = 18,
            bool includeVideo = true,
            Iamf512Builder.IamfLayoutKind layout = Iamf512Builder.IamfLayoutKind.Layout512)
        {
            durationSec = Math.Clamp(durationSec, 2, 60);
            var videoCfg = includeVideo ? Fmp4Muxer.CreateMinimalTestVideoConfig(1000) : null;
            var muxer = new Fmp4Muxer(videoCfg, (ushort)encoder.PreSkipSamples, (uint)encoder.BitrateBps, layout);
            byte[]? idr = includeVideo ? Fmp4Muxer.GetMinimalTestVideoIdrSample() : null;

            using var ms = new MemoryStream(durationSec * 128 * 1024);
            bool is714 = layout == Iamf512Builder.IamfLayoutKind.Layout714;
            string elemLabel = is714 ? "7.1.4" : (layout == Iamf512Builder.IamfLayoutKind.Layout710 ? "7.1.0_Channel_ID" : "5.1.2_Channel_ID");
            byte[] init = muxer.BuildInitSegment("Main", elemLabel, durationSec);
            ms.Write(init, 0, init.Length);

            int ch = is714 ? ChannelId512Generator.Channels714 : ChannelId512Generator.Channels;
            short[] pcm = new short[ChannelId512Generator.FrameSamples * ch];
            var tus = new List<byte[]>(50);
            var vids = includeVideo ? new List<Fmp4VideoSample>(1) : null;
            int totalFrames = durationSec * 50;

            for (int f = 0; f < totalFrames; f += 50)
            {
                tus.Clear();
                vids?.Clear();
                int batch = Math.Min(50, totalFrames - f);
                for (int i = 0; i < batch; i++)
                {
                    long off = (long)(f + i) * ChannelId512Generator.FrameSamples;
                    byte[][] subs;
                    if (is714)
                    {
                        ChannelId512Generator.FillFrame714(pcm, off, durationSec, loop: false);
                        subs = encoder.EncodeFrame714(pcm);
                    }
                    else
                    {
                        ChannelId512Generator.FillFrame(pcm, off, durationSec, loop: false);
                        subs = encoder.EncodeFrame512(pcm);
                    }
                    tus.Add(Iamf512Builder.PackTemporalUnitForIsobmff(subs));
                }
                if (includeVideo && idr != null && vids != null)
                {
                    vids.Add(new Fmp4VideoSample(idr, (uint)(batch * 20), 0, true));
                }
                byte[] frag = muxer.BuildFragment(tus, vids);
                ms.Write(frag, 0, frag.Length);
            }
            return ms.ToArray();
        }

        private void WriteStatusFile(string state)
        {
            if (string.IsNullOrWhiteSpace(_opts.StatusFilePath)) return;
            try
            {
                string? dir = Path.GetDirectoryName(_opts.StatusFilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string json = JsonSerializer.Serialize(new
                {
                    state,
                    pid = Compat.ProcessId,
                    port = _boundPort,
                    activeRequests = Volatile.Read(ref _activeRequests),
                    totalServed = Volatile.Read(ref _totalServed),
                    bitrateKbps = _opts.BitrateKbps,
                    idleTimeoutSec = _opts.IdleTimeoutSec,
                    layoutMode = _opts.LayoutMode,
                    upmixMode = _opts.UpmixMode,
                    plain71Mode = _opts.Plain71Mode,
                    alsaWatermark = AlsaWatermarkManager.Default.GetStatus(),
                    spatialMode = _lastSpatialMode,
                    spatialDetail = _lastSpatialDetail,
                    bedDecoderArch = _lastBedArch,
                    enableDtsXObjects = _opts.EnableDtsXObjects,
                    systemWideMode = _opts.SystemWideMode,
                    patchProfile = SystemWidePatcher.NormalizePatchProfile(_opts.SystemWidePatchProfile),
                    circuitBreakerTripped = _circuitBreaker.Tripped,
                    circuitBreakerReason = _circuitBreaker.Reason,
                    museRestartsInWindow = _circuitBreaker.RestartsInWindow,
                    breadcrumbs = _sidecar?.GetTelemetry()?.Breadcrumbs,
                    updatedUtc = DateTime.UtcNow.ToString("o")
                }, JsonOpts);
                string tmp = _opts.StatusFilePath + ".tmp";
                File.WriteAllText(tmp, json + "\n", Encoding.UTF8);
                File.Move(tmp, _opts.StatusFilePath, overwrite: true);
            }
            catch { }
        }

        private static async Task WriteChunkAsync(Stream s, byte[] data, CancellationToken ct)
        {
            if (data.Length == 0) return;
            byte[] lenHdr = Encoding.ASCII.GetBytes(data.Length.ToString("x") + "\r\n");
            await s.WriteAsync(lenHdr, 0, lenHdr.Length, ct);
            await s.WriteAsync(data, 0, data.Length, ct);
            await s.WriteAsync(new byte[] { (byte)'\r', (byte)'\n' }, 0, 2, ct);
            await s.FlushAsync(ct);
        }

        private static async Task WriteFinalChunkAsync(Stream s, CancellationToken ct)
        {
            byte[] fin = Encoding.ASCII.GetBytes("0\r\n\r\n");
            await s.WriteAsync(fin, 0, fin.Length, ct);
            await s.FlushAsync(ct);
        }

        private static async Task WriteJsonResponseAsync(Stream s, int code, string reason, object payload, CancellationToken ct)
        {
            byte[] body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOpts) + "\n");
            string hdr = $"HTTP/1.1 {code} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nCache-Control: no-store\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
            byte[] hdrBytes = Encoding.ASCII.GetBytes(hdr);
            await s.WriteAsync(hdrBytes, 0, hdrBytes.Length, ct);
            await s.WriteAsync(body, 0, body.Length, ct);
            await s.FlushAsync(ct);
        }

        private sealed class ChunkedHttpBridgeStream : Stream
        {
            private readonly NetworkStream _net;
            private readonly CancellationToken _ct;
            private readonly Action _onProgress;
            private readonly Func<string>? _getSpatialMode;
            private readonly Func<string>? _getSpatialLayout;
            private byte[]? _pendingInitChunk;
            public bool HeadersSent { get; private set; }

            public ChunkedHttpBridgeStream(NetworkStream net, CancellationToken ct, Action onProgress, Func<string>? getSpatialMode = null, Func<string>? getSpatialLayout = null)
            {
                _net = net;
                _ct = ct;
                _onProgress = onProgress;
                _getSpatialMode = getSpatialMode;
                _getSpatialLayout = getSpatialLayout;
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() => _net.Flush();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (count <= 0) return;
                _ct.ThrowIfCancellationRequested();

                // Defer sending HTTP 200 headers across the small initial ftyp+moov write so the first media
                // fragment populates X-Spatial-Mode with the real decoded mode (dtsx-xllx-714 / truehd-oamd / etc.).
                if (!HeadersSent && _pendingInitChunk == null && count <= 65536)
                {
                    _pendingInitChunk = new byte[count];
                    Buffer.BlockCopy(buffer, offset, _pendingInitChunk, 0, count);
                    return;
                }

                FlushHeadersAndPendingInit();
                WriteRawChunk(buffer, offset, count);
                _net.Flush();
                _onProgress();
            }

            private void WriteRawChunk(byte[] buffer, int offset, int count)
            {
                byte[] lenHdr = Encoding.ASCII.GetBytes(count.ToString("x") + "\r\n");
                _net.Write(lenHdr, 0, lenHdr.Length);
                _net.Write(buffer, offset, count);
                _net.WriteByte((byte)'\r');
                _net.WriteByte((byte)'\n');
            }

            private void FlushHeadersAndPendingInit()
            {
                if (!HeadersSent)
                {
                    HeadersSent = true;
                    string mode = _getSpatialMode?.Invoke() ?? SpatialModes.BedUpmix;
                    string activeLay = _getSpatialLayout?.Invoke() ?? "5.1.2";
                    string layout = activeLay == "7.1.4"
                        ? "dual(stereo+5.1.2+7.1.4)"
                        : (activeLay == "7.1.0" ? "dual(stereo+7.1.0)" : "dual(stereo+5.1.2)");
                    byte[] hdr = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: video/mp4\r\nTransfer-Encoding: chunked\r\nAccept-Ranges: none\r\nCache-Control: no-store\r\nX-Spatial-Codec: IAMF_OPUS\r\nX-Spatial-Layout: {layout}\r\nX-Spatial-Mode: {mode}\r\nConnection: close\r\n\r\n");
                    _net.Write(hdr, 0, hdr.Length);
                }
                if (_pendingInitChunk != null)
                {
                    WriteRawChunk(_pendingInitChunk, 0, _pendingInitChunk.Length);
                    _pendingInitChunk = null;
                }
            }

            public async Task CompleteAsync()
            {
                if (_pendingInitChunk != null)
                {
                    FlushHeadersAndPendingInit();
                    _net.Flush();
                }
                if (!HeadersSent) return;
                await WriteFinalChunkAsync(_net, _ct);
            }
        }

        private sealed record ParsedHttpRequest(string Method, string Path, Dictionary<string, string> Query, Dictionary<string, string> Headers);

        private static async Task<ParsedHttpRequest?> ReadHttpRequestHeadAsync(NetworkStream s, CancellationToken ct)
        {
            byte[] buf = new byte[8192];
            int total = 0;
            int headerEnd = -1;

            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(TimeSpan.FromSeconds(5));

            while (total < buf.Length)
            {
                int n = await s.ReadAsync(buf, total, buf.Length - total, readCts.Token);
                if (n <= 0) break;
                total += n;
                for (int i = Math.Max(0, total - n - 3); i <= total - 4; i++)
                {
                    if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                    {
                        headerEnd = i;
                        break;
                    }
                }
                if (headerEnd >= 0) break;
            }
            if (headerEnd < 0) return null;

            string text = Encoding.ASCII.GetString(buf, 0, headerEnd);
            string[] lines = text.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0) return null;
            string[] reqLine = lines[0].Split(' ');
            if (reqLine.Length < 2) return null;

            string method = reqLine[0].ToUpperInvariant();
            string rawTarget = reqLine[1];
            string pathOnly = rawTarget;
            var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int qIdx = rawTarget.IndexOf('?');
            if (qIdx >= 0)
            {
                pathOnly = rawTarget.Substring(0, qIdx);
                string qs = rawTarget.Substring(qIdx + 1);
                foreach (string pair in qs.Split('&'))
                {
                    if (string.IsNullOrEmpty(pair)) continue;
                    int eq = pair.IndexOf('=');
                    if (eq < 0) query[Uri.UnescapeDataString(pair)] = "";
                    else query[Uri.UnescapeDataString(pair.Substring(0, eq))] = Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' '));
                }
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int c = lines[i].IndexOf(':');
                if (c > 0) headers[lines[i].Substring(0, c).Trim()] = lines[i].Substring(c + 1).Trim();
            }

            return new ParsedHttpRequest(method, pathOnly, query, headers);
        }

        private static bool TryParseUnboundedRangeHeader(string header, out long start, out long end)
        {
            start = 0; end = -1;
            if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
            string spec = header.Substring(6).Trim();
            int comma = spec.IndexOf(',');
            if (comma >= 0) spec = spec.Substring(0, comma).Trim();
            int dash = spec.IndexOf('-');
            if (dash < 0) return false;
            string sPart = spec.Substring(0, dash).Trim();
            string ePart = spec.Substring(dash + 1).Trim();
            if (sPart.Length == 0 || !long.TryParse(sPart, out start) || start < 0) return false;
            if (ePart.Length == 0) { end = -1; return true; }
            if (!long.TryParse(ePart, out end) || end < start) return false;
            return true;
        }

        private static bool TryParseSingleByteRange(string header, long totalLen, out long start, out long end)
        {
            start = 0; end = totalLen - 1;
            if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
            string spec = header.Substring(6).Trim();
            int comma = spec.IndexOf(',');
            if (comma >= 0) spec = spec.Substring(0, comma).Trim();
            int dash = spec.IndexOf('-');
            if (dash < 0) return false;
            string sPart = spec.Substring(0, dash).Trim();
            string ePart = spec.Substring(dash + 1).Trim();

            if (sPart.Length == 0)
            {
                if (!long.TryParse(ePart, out long suffix) || suffix <= 0) return false;
                start = Math.Max(0, totalLen - suffix);
                end = totalLen - 1;
                return true;
            }
            if (!long.TryParse(sPart, out start) || start < 0 || start >= totalLen) return false;
            if (ePart.Length == 0) { end = totalLen - 1; return true; }
            if (!long.TryParse(ePart, out end) || end < start) return false;
            if (end >= totalLen) end = totalLen - 1;
            return true;
        }

        private static int ParseQueryInt(Dictionary<string, string> q, string key, int fallback, int min, int max)
        {
            if (q.TryGetValue(key, out string? v) && int.TryParse(v, out int parsed))
                return Math.Clamp(parsed, min, max);
            return fallback;
        }

        private static double ParseQueryDouble(Dictionary<string, string> q, string key, double fallback, double min, double max)
        {
            if (q.TryGetValue(key, out string? v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) && !double.IsNaN(parsed) && !double.IsInfinity(parsed))
                return Math.Clamp(parsed, min, max);
            return fallback;
        }

        private static bool ParseQueryBool(Dictionary<string, string> q, string key, bool fallback)
        {
            if (!q.TryGetValue(key, out string? v)) return fallback;
            if (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
            if (v == "0" || v.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
            return fallback;
        }

        public void Dispose()
        {
            RequestStop();
            _cts.Dispose();
        }
    }
}
