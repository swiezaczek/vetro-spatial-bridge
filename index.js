'use strict';

var http = require('http');
var configLib = require('./config.js');
var addressLib = require('./address.js');
var helperLib = require('./helper-manager.js');
var diagnostics = require('./diagnostics.js');
var ui = require('./ui.js');

var VERSION = '0.5.0-beta.3';
var MAX_BODY = 16384;
var MAX_SOURCE_URL = 2048;

function readJsonBody(req, maxBytes) {
    return new Promise(function (resolve, reject) {
        var chunks = [];
        var total = 0;
        var done = false;
        req.on('data', function (chunk) {
            if (done) return;
            total += chunk.length;
            if (total > maxBytes) {
                done = true;
                reject(new Error('body too large'));
                return;
            }
            chunks.push(chunk);
        });
        req.on('end', function () {
            if (done) return;
            done = true;
            var raw = Buffer.concat(chunks).toString('utf8').replace(/^\s+|\s+$/g, '');
            if (!raw) { resolve({}); return; }
            try { resolve(JSON.parse(raw)); } catch (e) { reject(new Error('invalid JSON')); }
        });
        req.on('error', function (err) {
            if (done) return;
            done = true;
            reject(err);
        });
    });
}

function sendJson(res, code, obj) {
    if (res.writableEnded || res.finished) return;
    var body = JSON.stringify(obj);
    res.writeHead(code, {
        'Content-Type': 'application/json; charset=utf-8',
        'Cache-Control': 'no-store'
    });
    res.end(body);
}

function sendHtml(res, code, html) {
    if (res.writableEnded || res.finished) return;
    res.writeHead(code, {
        'Content-Type': 'text/html; charset=utf-8',
        'Cache-Control': 'no-store'
    });
    res.end(html);
}

function parseRequestTarget(rawTarget) {
    var s = String(rawTarget || '/');
    var qIdx = s.indexOf('?');
    var pathname = qIdx >= 0 ? s.slice(0, qIdx) : s;
    var search = qIdx >= 0 ? s.slice(qIdx) : '';
    var query = {};
    if (qIdx >= 0 && qIdx + 1 < s.length) {
        var pairs = s.slice(qIdx + 1).split('&');
        for (var i = 0; i < pairs.length; i++) {
            var p = pairs[i];
            if (!p) continue;
            var eq = p.indexOf('=');
            var k = eq >= 0 ? p.slice(0, eq) : p;
            var v = eq >= 0 ? p.slice(eq + 1) : '';
            try { k = decodeURIComponent(k.replace(/\+/g, ' ')); } catch (e) {}
            try { v = decodeURIComponent(v.replace(/\+/g, ' ')); } catch (e) {}
            query[k] = v;
        }
    }
    return { pathname: pathname || '/', search: search, query: query };
}

function validateSourceUrl(rawUrl) {
    var s = String(rawUrl || '').replace(/^\s+|\s+$/g, '');
    if (!s || s.length > MAX_SOURCE_URL) return { ok: false, error: 'missing-or-long-url' };
    if (/[\u0000-\u001f\u007f]/.test(s)) return { ok: false, error: 'invalid-url-chars' };
    if (!/^https?:\/\/[^/\s]+/i.test(s)) return { ok: false, error: 'only-http-https-supported' };
    return { ok: true, url: s };
}

module.exports = function (ctx) {
    ctx = ctx || {};
    var logs = [];
    var running = false;
    var lastError = null;
    var lastPreflight = null;
    var lastSelfTest = null;
    var lastSystemWideVerify = null;
    var lastSystemWideState = null;
    var lastCircuitBreaker = null;
    var lastPpWhitelist = null;
    var lastDiagnosticReport = '';
    var lastStatus = { unitState: 'inactive', audioBridgeState: 'inactive', staged: false, helper: null };
    var lastSpatialMode = 'idle';
    var lastSpatialDetail = null;
    var swMonitorTimer = null;
    var proxyServer = null;
    var proxyListening = false;
    var proxyPortBound = 0;
    var activeStreams = 0;
    var totalStreamsServed = 0;
    var queue = Promise.resolve();

    function noop() {}
    function serial(fn) {
        var p = queue.then(fn, fn);
        queue = p.then(noop, noop);
        return p;
    }

    function log(msg) {
        var line = new Date().toISOString().slice(11, 19) + ' ' + String(msg);
        logs.push(line);
        if (logs.length > 80) logs.shift();
    }

    function readRawConfig() {
        try {
            if (ctx.config && typeof ctx.config.get === 'function') {
                return ctx.config.get();
            }
        } catch (e) {}
        return {};
    }

    function getConfig() {
        return configLib.normalize(readRawConfig());
    }

    function saveConfig(patch) {
        patch = patch && typeof patch === 'object' ? patch : {};
        var cur = getConfig();
        var merged = {};
        var ck = Object.keys(cur);
        for (var i = 0; i < ck.length; i++) merged[ck[i]] = cur[ck[i]];
        var pk = Object.keys(patch);
        for (var j = 0; j < pk.length; j++) merged[pk[j]] = patch[pk[j]];
        var next = configLib.normalize(merged);
        if (ctx.config && typeof ctx.config.set === 'function') {
            try { ctx.config.set(next); } catch (e) { log('config save error: ' + (e && e.message || e)); }
        }
        return next;
    }

    var helper = helperLib.createHelperManager({
        pluginDir: ctx.dir || __dirname,
        version: VERSION,
        execute: ctx.execute,
        probeHealth: ctx.probeHealth,
        log: log
    });

    function proxyToHelper(req, res, cfg, helperPath) {
        activeStreams++;
        totalStreamsServed++;
        var settled = false;
        var clientClosed = false;
        var upReqRef = null;
        var upResRef = null;

        // Keep paused client sockets alive indefinitely (paused player = open socket, no reads / backpressure)
        try {
            if (req.socket) {
                req.socket.setTimeout(0);
                if (typeof req.socket.setKeepAlive === 'function') req.socket.setKeepAlive(true, 15000);
            }
            if (res.socket && res.socket !== req.socket) {
                res.socket.setTimeout(0);
                if (typeof res.socket.setKeepAlive === 'function') res.socket.setKeepAlive(true, 15000);
            }
        } catch (e) {}

        function finish() {
            if (settled) return;
            settled = true;
            if (activeStreams > 0) activeStreams--;
        }

        function abortUpstreamOnClientDrop() {
            if (clientClosed) return;
            if (res.writableEnded || res.finished) {
                finish();
                return;
            }
            clientClosed = true;
            if (upResRef) { try { upResRef.destroy(); } catch (e) {} }
            if (upReqRef) { try { upReqRef.abort(); } catch (e) {} }
            finish();
        }

        // Guard client req/res errors so an abrupt player disconnect never crashes the Vetro shard host
        req.on('error', abortUpstreamOnClientDrop);
        res.on('error', abortUpstreamOnClientDrop);
        req.on('aborted', abortUpstreamOnClientDrop);
        res.on('close', abortUpstreamOnClientDrop);

        helper.ensureServerRunning(cfg).then(function () {
            if (clientClosed) return;
            var fwdHeaders = {};
            if (req.headers && req.headers.range) fwdHeaders.range = req.headers.range;
            if (req.headers && req.headers['user-agent']) fwdHeaders['user-agent'] = req.headers['user-agent'];
            fwdHeaders['x-vetro-local'] = '1';

            var upReq = http.request({
                hostname: '127.0.0.1',
                port: cfg.helperPort,
                path: helperPath,
                method: req.method || 'GET',
                headers: fwdHeaders
            }, function (upRes) {
                upResRef = upRes;
                if (clientClosed) {
                    try { upRes.destroy(); } catch (e) {}
                    try { upReq.abort(); } catch (e) {}
                    finish();
                    return;
                }
                try {
                    if (upRes.socket) {
                        upRes.socket.setTimeout(0);
                        if (typeof upRes.socket.setKeepAlive === 'function') upRes.socket.setKeepAlive(true, 15000);
                    }
                } catch (e) {}

                var outHeaders = {};
                var copyKeys = [
                    'content-type', 'content-length', 'content-range', 'accept-ranges',
                    'cache-control', 'x-spatial-codec', 'x-spatial-layout', 'x-spatial-mode',
                    'x-spatial-source-audio', 'x-spatial-decoder'
                ];
                for (var i = 0; i < copyKeys.length; i++) {
                    var k = copyKeys[i];
                    if (upRes.headers && upRes.headers[k] !== undefined) {
                        outHeaders[k] = upRes.headers[k];
                    }
                }
                if (outHeaders['x-spatial-mode']) {
                    lastSpatialMode = String(outHeaders['x-spatial-mode']);
                }
                if (!outHeaders['cache-control']) outHeaders['cache-control'] = 'no-store';
                if (!res.headersSent) {
                    res.writeHead(upRes.statusCode || 200, outHeaders);
                }
                upRes.on('end', finish);
                upRes.on('error', function () {
                    finish();
                    if (!res.writableEnded && !res.finished) {
                        try { res.end(); } catch (e) {}
                    }
                });
                // Native stream pipe with automatic pause/drain backpressure while paused socket stays open
                upRes.pipe(res);
            });
            upReqRef = upReq;
            try { upReq.setTimeout(0); } catch (e) {}
            upReq.on('socket', function (sock) {
                try {
                    sock.setTimeout(0);
                    if (typeof sock.setKeepAlive === 'function') sock.setKeepAlive(true, 15000);
                } catch (e) {}
            });

            upReq.on('error', function (err) {
                finish();
                if (clientClosed) return;
                lastError = 'helper proxy error: ' + String(err && err.message || err);
                log(lastError);
                if (!res.headersSent) {
                    sendJson(res, 502, { ok: false, error: 'helper-upstream-error', detail: String(err && err.message || err) });
                } else if (!res.writableEnded && !res.finished) {
                    try { res.end(); } catch (e) {}
                }
            });

            upReq.end();
        }, function (err) {
            finish();
            if (clientClosed) return;
            lastError = String(err && err.message || err);
            log('on-demand wake failed: ' + lastError);
            if (!res.headersSent) {
                sendJson(res, 503, { ok: false, error: 'helper-start-failed', detail: lastError });
            }
        });
    }

    function handleLocalProxyRequest(req, res) {
        // Strict Tizen 9+ WRT local-only guard (127.0.0.0/8, ::1, or TV's own LAN IP)
        if (!addressLib.isLocalRequest(req)) {
            sendJson(res, 403, { ok: false, error: 'local-only', detail: 'Connections are accepted from this TV only.' });
            return;
        }
        var method = String(req && req.method || 'GET').toUpperCase();
        if (method !== 'GET' && method !== 'HEAD') {
            sendJson(res, 405, { ok: false, error: 'method-not-allowed' });
            return;
        }
        var parsed = parseRequestTarget(req.url || '/');
        var pathname = parsed.pathname || '/';
        var cfg = getConfig();

        if (pathname === '/health') {
            sendJson(res, 200, {
                ok: true,
                version: VERSION,
                mode: 'on-demand',
                listenPort: cfg.listenPort,
                helperPort: cfg.helperPort,
                helperStaged: helper.isStaged(),
                activeStreams: activeStreams,
                totalStreamsServed: totalStreamsServed
            });
            return;
        }
        if (pathname === '/test-512.mp4' || pathname === '/live-512.mp4') {
            var q = parsed.search || '';
            proxyToHelper(req, res, cfg, pathname + q);
            return;
        }
        if (pathname === '/probe' || pathname === '/stream.mp4') {
            var check = validateSourceUrl(parsed.query && parsed.query.url);
            if (!check.ok) {
                sendJson(res, 400, { ok: false, error: check.error });
                return;
            }
            var qs = '?url=' + encodeURIComponent(check.url);
            if (parsed.query && parsed.query.layoutMode) {
                qs += '&layoutMode=' + encodeURIComponent(String(parsed.query.layoutMode));
            } else if (parsed.query && parsed.query.layout) {
                qs += '&layoutMode=' + encodeURIComponent(String(parsed.query.layout));
            } else if (cfg.layoutMode) {
                qs += '&layoutMode=' + encodeURIComponent(String(cfg.layoutMode));
            }
            if (parsed.query && parsed.query.upmix) {
                qs += '&upmix=' + encodeURIComponent(String(parsed.query.upmix));
            } else if (cfg.upmixMode) {
                qs += '&upmix=' + encodeURIComponent(String(cfg.upmixMode));
            }
            if (parsed.query && parsed.query.plain71) {
                qs += '&plain71=' + encodeURIComponent(String(parsed.query.plain71));
            } else if (cfg.plain71Mode) {
                qs += '&plain71=' + encodeURIComponent(String(cfg.plain71Mode));
            }
            if (parsed.query && parsed.query.bitrate) {
                qs += '&bitrate=' + encodeURIComponent(String(parsed.query.bitrate));
            }
            if (parsed.query && parsed.query.start !== undefined) {
                qs += '&start=' + encodeURIComponent(String(parsed.query.start));
            }
            if (parsed.query && parsed.query.audioTrack !== undefined) {
                qs += '&audioTrack=' + encodeURIComponent(String(parsed.query.audioTrack));
            }
            if (parsed.query && parsed.query.dtsxObjects !== undefined) {
                qs += '&dtsxObjects=' + encodeURIComponent(String(parsed.query.dtsxObjects));
            } else if (cfg.enableDtsXObjects) {
                qs += '&dtsxObjects=1';
            }
            proxyToHelper(req, res, cfg, pathname + qs);
            return;
        }
        sendJson(res, 404, { ok: false, error: 'not-found' });
    }

    function stopLocalProxy() {
        return new Promise(function (resolve) {
            if (!proxyServer) {
                proxyListening = false;
                proxyPortBound = 0;
                resolve();
                return;
            }
            var srv = proxyServer;
            proxyServer = null;
            proxyListening = false;
            proxyPortBound = 0;
            try {
                srv.close(function () { resolve(); });
            } catch (e) {
                resolve();
            }
        });
    }

    function startLocalProxy(port) {
        if (proxyServer && proxyListening && proxyPortBound === port) {
            return Promise.resolve();
        }
        return stopLocalProxy().then(function () {
            return new Promise(function (resolve, reject) {
                var srv = http.createServer(handleLocalProxyRequest);
                // Disable Node HTTP inactivity timeouts so long player pauses (20s..30m+) never drop the stream
                try { srv.timeout = 0; } catch (e) {}
                try { if ('requestTimeout' in srv) srv.requestTimeout = 0; } catch (e) {}
                try { if ('keepAliveTimeout' in srv) srv.keepAliveTimeout = 0; } catch (e) {}
                var settled = false;
                srv.on('error', function (err) {
                    if (!settled) {
                        settled = true;
                        proxyServer = null;
                        proxyListening = false;
                        proxyPortBound = 0;
                        reject(err);
                    } else {
                        lastError = 'proxy error: ' + String(err && err.message || err);
                        log(lastError);
                    }
                });
                // Listen on 0.0.0.0 so Tizen 9+ WRT TV apps connecting via TV's own LAN IP work;
                // address.isLocalRequest() rejects all non-TV remote peers with HTTP 403.
                srv.listen(port, '0.0.0.0', function () {
                    if (settled) return;
                    settled = true;
                    proxyServer = srv;
                    proxyListening = true;
                    proxyPortBound = srv.address() ? srv.address().port : port;
                    log('local proxy listening on :' + proxyPortBound + ' (on-demand, 0 helper RAM)');
                    resolve();
                });
            });
        });
    }

    function enableSystemWide(cfg) {
        if (typeof ctx.execute !== 'function') {
            return Promise.reject(new Error('exec permission unavailable'));
        }
        return helper.readStatus().then(function (st) {
            lastStatus = st;
            if (st && st.helper && st.helper.spatialMode) {
                lastSpatialMode = String(st.helper.spatialMode);
                lastSpatialDetail = st.helper.spatialDetail ? String(st.helper.spatialDetail) : null;
            }
            if (st.audioBridgeState === 'active' || st.audioBridgeState === 'activating') {
                throw new Error('audio-bridge-active-conflict: stop vetro-audio-bridge before enabling System-Wide Eclipsa Audio');
            }
            return helper.runVerifySystemWide();
        }).then(function (ver) {
            lastSystemWideVerify = ver;
            if (!ver || !ver.otaSupported) {
                throw new Error('ota-unsupported: ' + String((ver && ver.message) || 'system binaries do not match S95H Phase 2b plan'));
            }
            var ppStep = cfg.systemWidePpWhitelist
                ? helper.installPpWhitelist().catch(function (err) { log('pp-whitelist skipped: ' + (err && err.message || err)); return { ok: false }; })
                : Promise.resolve({ skipped: true });
            return ppStep;
        }).then(function () {
            return helper.readPpWhitelistStatus().catch(function () { return null; });
        }).then(function (pp) {
            lastPpWhitelist = pp;
            return helper.startSystemWideHelper(cfg);
        }).then(function (health) {
            var sw = (health && health.body && health.body.systemWide) || null;
            var patch = sw && sw.patch;
            if (!patch || !patch.ok) {
                var reason = (patch && patch.message) ? String(patch.message) : 'muse-server-patch-not-applied';
                log('Phase 2b System-Wide patch refused (' + reason + ') — rolling back sidecar & whitelist');
                return disableSystemWide(true).then(function () {
                    lastSystemWideState = sw;
                    var err = new Error('system-wide-patch-refused: ' + reason);
                    err.patch = patch || null;
                    throw err;
                });
            }
            lastSystemWideState = sw;
            lastCircuitBreaker = (sw && sw.circuitBreaker) || null;
            startSystemWideMonitor();
            log('Phase 2b System-Wide Eclipsa Audio enabled (' + String(patch.message || 'ok') + ')');
            return refreshLiveStatus();
        });
    }

    function stopSystemWideMonitor() {
        if (swMonitorTimer) {
            try { clearInterval(swMonitorTimer); } catch (e) {}
            swMonitorTimer = null;
        }
    }

    function handleCircuitBreakerIfTripped(st, swBody) {
        var h = st && st.helper;
        var cb = (swBody && swBody.circuitBreaker) || null;
        var tripped = Boolean(
            (cb && cb.tripped) ||
            (h && (h.circuitBreakerTripped === true || h.state === 'circuit-breaker-tripped'))
        );
        if (!tripped) return Promise.resolve(false);
        var reason = (cb && cb.reason) || (h && h.circuitBreakerReason) || 'muse-server-crash-loop';
        lastCircuitBreaker = { tripped: true, reason: String(reason), atUtc: new Date().toISOString() };
        lastError = 'circuit-breaker-tripped: ' + String(reason);
        log('CIRCUIT BREAKER TRIPPED (' + reason + ') — persisting systemWideMode=false & restoring stock');
        saveConfig({ systemWideMode: false });
        return disableSystemWide(true).then(function () { return true; });
    }

    function startSystemWideMonitor() {
        stopSystemWideMonitor();
        if (typeof ctx.execute !== 'function') return;
        swMonitorTimer = setInterval(function () {
            var cfg = getConfig();
            if (!cfg.systemWideMode) {
                stopSystemWideMonitor();
                return;
            }
            helper.readStatus().then(function (st) {
                lastStatus = st;
                return handleCircuitBreakerIfTripped(st, null);
            }).catch(function () {});
        }, 10000);
        if (swMonitorTimer && typeof swMonitorTimer.unref === 'function') {
            swMonitorTimer.unref();
        }
    }

    function disableSystemWide(preserveState) {
        stopSystemWideMonitor();
        if (typeof ctx.execute !== 'function') {
            if (!preserveState) lastSystemWideState = null;
            return Promise.resolve(status());
        }
        return helper.runRestoreSystemWide().catch(function () { return null; }).then(function () {
            return helper.stopHelperPreserveLog().catch(function () { return null; });
        }).then(function () {
            return helper.uninstallPpWhitelist().catch(function () { return null; });
        }).then(function () {
            if (!preserveState) lastSystemWideState = null;
            lastStatus = { unitState: 'inactive', audioBridgeState: lastStatus.audioBridgeState || 'inactive', staged: helper.isStaged(), helper: null };
            log('Phase 2b System-Wide Eclipsa Audio disabled & stock muse-server/whitelist restored');
            return refreshLiveStatus();
        });
    }

    function syncRuntimeToConfig(cfg) {
        if (!cfg.enabled && !cfg.systemWideMode) {
            return stopLocalProxy().then(function () {
                if (typeof ctx.execute === 'function') {
                    return disableSystemWide().catch(function () { return null; });
                }
                return null;
            }).then(function () {
                lastStatus = { unitState: 'inactive', audioBridgeState: lastStatus.audioBridgeState || 'inactive', staged: false, helper: null };
                return status();
            });
        }
        var p = cfg.enabled ? startLocalProxy(cfg.listenPort) : stopLocalProxy();
        return p.then(function () {
            if (cfg.systemWideMode && typeof ctx.execute === 'function') {
                return enableSystemWide(cfg);
            }
            if (typeof ctx.execute === 'function' && ctx.prestageOnEnable !== false && cfg.enabled) {
                helper.stageBinaryInBackground();
            }
            return status();
        });
    }

    function refreshLiveStatus() {
        if (typeof ctx.execute !== 'function') {
            return Promise.resolve(status());
        }
        var cfg = getConfig();
        return helper.readStatus().then(function (st) {
            lastStatus = st;
            if (st && st.helper && st.helper.spatialMode) {
                lastSpatialMode = String(st.helper.spatialMode);
                lastSpatialDetail = st.helper.spatialDetail ? String(st.helper.spatialDetail) : null;
            }
            var ppP = helper.readPpWhitelistStatus().catch(function () { return null; });
            var swP = (st.unitState === 'active' && cfg.systemWideMode)
                ? helper.probeSystemWideHealth(cfg.helperPort).catch(function () { return null; })
                : Promise.resolve(null);
            return Promise.all([ppP, swP]).then(function (res) {
                if (res[0]) lastPpWhitelist = res[0];
                var swBody = (res[1] && res[1].ok && res[1].body) ? res[1].body : null;
                if (swBody) lastSystemWideState = swBody;
                if (cfg.systemWideMode) {
                    return handleCircuitBreakerIfTripped(st, swBody).then(function () {
                        return status();
                    });
                }
                return status();
            });
        }, function (err) {
            lastError = String(err && err.message || err);
            return status();
        });
    }

    function start() {
        running = true;
        var cfg = getConfig();
        if (!cfg.enabled && !cfg.systemWideMode) {
            log('started (disabled — 0 sockets, 0 processes, 0 MB RAM)');
            return Promise.resolve();
        }
        return serial(function () {
            return syncRuntimeToConfig(cfg);
        }).catch(function (err) {
            lastError = String(err && err.message || err);
            log('start error: ' + lastError);
        });
    }

    function stop() {
        running = false;
        stopSystemWideMonitor();
        return serial(function () {
            return stopLocalProxy().then(function () {
                if (typeof ctx.execute !== 'function') return null;
                var cfg = getConfig();
                if (cfg.systemWideMode || lastSystemWideState) {
                    return disableSystemWide().catch(function () { return null; });
                }
                return helper.stopHelper().catch(function () { return null; });
            }).then(function () {
                lastStatus = { unitState: 'inactive', audioBridgeState: lastStatus.audioBridgeState || 'inactive', staged: false, helper: null };
                log('stopped cleanly (0 processes, 0 MB RAM)');
            });
        });
    }

    function onAgent() {
        return Promise.resolve();
    }

    function buildEndpoints(cfg) {
        var port = proxyPortBound || cfg.listenPort;
        var lanIp = addressLib.primaryLanIpv4();
        return {
            loopbackTest: 'http://127.0.0.1:' + port + '/test-512.mp4',
            lanTest: lanIp ? ('http://' + lanIp + ':' + port + '/test-512.mp4') : null,
            loopbackLive: 'http://127.0.0.1:' + port + '/live-512.mp4',
            remuxTemplate: 'http://127.0.0.1:' + port + '/stream.mp4?url=<encoded-http-url>&start=0'
        };
    }

    function status() {
        var cfg = getConfig();
        return {
            version: VERSION,
            running: running,
            enabled: cfg.enabled,
            mode: cfg.systemWideMode ? 'system-wide+proxy' : 'on-demand',
            systemWideMode: cfg.systemWideMode,
            systemWidePatchProfile: cfg.systemWidePatchProfile,
            layoutMode: cfg.layoutMode,
            plain71Mode: cfg.plain71Mode,
            alsaWatermark: (lastSystemWideState && lastSystemWideState.alsaWatermark) || (lastStatus.helper && lastStatus.helper.alsaWatermark) || null,
            systemWideVerify: lastSystemWideVerify,
            systemWideState: lastSystemWideState,
            circuitBreaker: lastCircuitBreaker,
            ppWhitelist: lastPpWhitelist,
            proxyListening: proxyListening,
            listenPort: proxyPortBound || cfg.listenPort,
            helperPort: cfg.helperPort,
            helperUnitState: lastStatus.unitState || 'inactive',
            helperStaged: Boolean(helper.isStaged() || lastStatus.staged),
            spatialMode: (lastStatus.helper && lastStatus.helper.spatialMode) || lastSpatialMode || 'idle',
            spatialDetail: (lastStatus.helper && lastStatus.helper.spatialDetail) || lastSpatialDetail || null,
            audioBridgeState: lastStatus.audioBridgeState || 'inactive',
            lanIp: addressLib.primaryLanIpv4(),
            activeStreams: activeStreams,
            totalStreamsServed: totalStreamsServed,
            endpoints: buildEndpoints(cfg),
            lastPreflight: lastPreflight,
            lastSelfTest: lastSelfTest,
            config: cfg,
            logs: logs.slice(-20),
            lastError: lastError
        };
    }

    function route(req, res, sub) {
        var cleanSub = String(sub || '').replace(/^\/+/, '').split('?')[0];
        var method = String(req && req.method || 'GET').toUpperCase();

        if (method === 'GET' && cleanSub === 'ui') {
            sendHtml(res, 200, ui.renderPage(VERSION));
            return true;
        }
        if (method === 'GET' && cleanSub === 'status') {
            refreshLiveStatus().then(function (st) {
                sendJson(res, 200, st);
            }, function (err) {
                sendJson(res, 500, { error: String(err && err.message || err) });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'config') {
            readJsonBody(req, MAX_BODY).then(function (body) {
                return serial(function () {
                    lastError = null;
                    var next = saveConfig(body);
                    return syncRuntimeToConfig(next);
                });
            }).then(function (st) {
                sendJson(res, 200, st);
            }, function (err) {
                lastError = String(err && err.message || err);
                sendJson(res, 400, { error: lastError });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'preflight') {
            serial(function () {
                return helper.runPreflight().then(function (r) {
                    lastPreflight = r;
                    return r;
                });
            }).then(function (r) {
                sendJson(res, 200, r);
            }, function (err) {
                lastError = String(err && err.message || err);
                sendJson(res, 500, { ok: false, error: lastError });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'self-test') {
            serial(function () {
                return helper.runSelfTest(getConfig()).then(function (r) {
                    lastSelfTest = r;
                    return r;
                });
            }).then(function (r) {
                sendJson(res, 200, r);
            }, function (err) {
                lastError = String(err && err.message || err);
                sendJson(res, 500, { ok: false, error: lastError });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'probe-url') {
            readJsonBody(req, MAX_BODY).then(function (body) {
                var check = validateSourceUrl(body && body.url);
                if (!check.ok) throw new Error(check.error);
                return serial(function () {
                    return helper.runProbeUrl(check.url);
                });
            }).then(function (r) {
                sendJson(res, 200, r);
            }, function (err) {
                lastError = String(err && err.message || err);
                sendJson(res, 400, { ok: false, error: lastError });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'stop-helper') {
            serial(function () {
                var cfg = getConfig();
                if (cfg.systemWideMode) {
                    saveConfig({ systemWideMode: false });
                    return disableSystemWide();
                }
                return helper.stopHelper().then(function (r) {
                    lastStatus = { unitState: 'inactive', audioBridgeState: lastStatus.audioBridgeState || 'inactive', staged: false, helper: null };
                    return r;
                });
            }).then(function (r) {
                sendJson(res, 200, r);
            }, function (err) {
                lastError = String(err && err.message || err);
                sendJson(res, 500, { ok: false, error: lastError });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'system-wide/enable') {
            readJsonBody(req, MAX_BODY).then(function (body) {
                return serial(function () {
                    lastError = null;
                    lastCircuitBreaker = null;
                    var patch = { systemWideMode: true };
                    if (body && typeof body.systemWideAllSw === 'boolean') patch.systemWideAllSw = body.systemWideAllSw;
                    if (body && typeof body.systemWidePpWhitelist === 'boolean') patch.systemWidePpWhitelist = body.systemWidePpWhitelist;
                    if (body && typeof body.systemWidePatchProfile === 'string') patch.systemWidePatchProfile = body.systemWidePatchProfile;
                    if (body && typeof body.layoutMode === 'string') patch.layoutMode = body.layoutMode;
                    if (body && typeof body.plain71Mode === 'string') patch.plain71Mode = body.plain71Mode;
                    if (body && typeof body.upmixMode === 'string') patch.upmixMode = body.upmixMode;
                    if (body && typeof body.enableDtsXObjects === 'boolean') patch.enableDtsXObjects = body.enableDtsXObjects;
                    var next = saveConfig(patch);
                    return enableSystemWide(next).catch(function (err) {
                        saveConfig({ systemWideMode: false });
                        throw err;
                    });
                });
            }).then(function (st) {
                sendJson(res, 200, st);
            }, function (err) {
                lastError = String(err && err.message || err);
                sendJson(res, 400, { ok: false, error: lastError, patch: (err && err.patch) || null });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'system-wide/disable') {
            serial(function () {
                lastError = null;
                saveConfig({ systemWideMode: false });
                return disableSystemWide();
            }).then(function (st) {
                sendJson(res, 200, st);
            }, function (err) {
                lastError = String(err && err.message || err);
                sendJson(res, 500, { ok: false, error: lastError });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'system-wide/verify') {
            serial(function () {
                return Promise.all([
                    helper.runVerifySystemWide(),
                    helper.readPpWhitelistStatus().catch(function () { return null; })
                ]).then(function (res) {
                    lastSystemWideVerify = res[0];
                    lastPpWhitelist = res[1];
                    return { ok: Boolean(res[0] && res[0].ok), verify: res[0], ppWhitelist: res[1] };
                });
            }).then(function (r) {
                sendJson(res, 200, r);
            }, function (err) {
                lastError = String(err && err.message || err);
                sendJson(res, 500, { ok: false, error: lastError });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'diagnostics/report') {
            serial(function () {
                if (typeof ctx.execute !== 'function') {
                    throw new Error('exec permission unavailable');
                }
                return ctx.execute(diagnostics.buildDiagnosticsProbeCommand(), 10000).then(function (r) {
                    var st = status();
                    var pf = lastPreflight || {};
                    var decSummary = pf.decoders ? JSON.stringify(pf.decoders) : 'not checked';
                    var report = diagnostics.formatReport({
                        version: VERSION,
                        timestamp: new Date().toISOString(),
                        enabled: st.enabled,
                        systemWideMode: st.systemWideMode,
                        systemWidePatchProfile: st.systemWidePatchProfile,
                        circuitBreaker: st.circuitBreaker,
                        proxyListening: st.proxyListening,
                        listenPort: st.listenPort,
                        helperUnitState: st.helperUnitState,
                        helperStaged: st.helperStaged,
                        audioBridgeState: st.audioBridgeState,
                        bitrateKbps: st.config.bitrateKbps,
                        idleTimeoutSec: st.config.idleTimeoutSec,
                        layoutMode: st.config.layoutMode,
                        upmixMode: st.config.upmixMode,
                        plain71Mode: st.config.plain71Mode,
                        opusAvailable: pf.opusAvailable,
                        opusVersion: pf.opusVersion,
                        opusLibraryPath: pf.opusLibraryPath,
                        decoderBackend: pf.decoderBackend,
                        decodersSummary: decSummary,
                        lastError: st.lastError,
                        probeOutput: String(r && r.stdout || '')
                    });
                    lastDiagnosticReport = report;
                    return { ok: true, report: report, bytes: Buffer.byteLength(report, 'utf8'), filename: 'spatial-bridge-diagnostics.txt' };
                });
            }).then(function (r) {
                sendJson(res, 200, r);
            }, function (err) {
                sendJson(res, 500, { error: String(err && err.message || err) });
            });
            return true;
        }
        if (method === 'GET' && cleanSub === 'diagnostics/report.txt') {
            if (!lastDiagnosticReport) {
                sendJson(res, 404, { error: 'No diagnostic report generated yet' });
                return true;
            }
            if (!res.writableEnded && !res.finished) {
                res.writeHead(200, {
                    'Content-Type': 'text/plain; charset=utf-8',
                    'Content-Disposition': 'attachment; filename="spatial-bridge-diagnostics.txt"',
                    'Cache-Control': 'no-store'
                });
                res.end(lastDiagnosticReport);
            }
            return true;
        }
        return false;
    }

    // Note: Intentionally NO card() or cardSelect() — no Control Center card by design.
    return {
        start: start,
        stop: stop,
        onAgent: onAgent,
        status: status,
        route: route,
        _handleLocalProxyRequestForTest: handleLocalProxyRequest
    };
};
