'use strict';

var assert = require('assert');
var fs = require('fs');
var os = require('os');
var path = require('path');
var vm = require('vm');
var http = require('http');
var childProcess = require('child_process');
var EventEmitter = require('events');

var configLib = require('./config.js');
var addressLib = require('./address.js');
var helperLib = require('./helper-manager.js');
var diagnostics = require('./diagnostics.js');
var ui = require('./ui.js');
var createPlugin = require('./index.js');
var pack = require('./pack.cjs');

var passed = 0;
var failed = 0;

function runTest(name, fn) {
    try {
        var r = fn();
        if (r && typeof r.then === 'function') {
            return r.then(function () {
                passed++;
                console.log('[PASS] ' + name);
            }, function (err) {
                failed++;
                console.error('[FAIL] ' + name + ': ' + (err && err.stack || err));
            });
        }
        passed++;
        console.log('[PASS] ' + name);
        return Promise.resolve();
    } catch (err) {
        failed++;
        console.error('[FAIL] ' + name + ': ' + (err && err.stack || err));
        return Promise.resolve();
    }
}

function makeMockReq(method, bodyObj) {
    var req = new EventEmitter();
    req.method = method;
    process.nextTick(function () {
        if (bodyObj !== undefined) {
            req.emit('data', Buffer.from(JSON.stringify(bodyObj), 'utf8'));
        }
        req.emit('end');
    });
    return req;
}

function invokeRoute(plugin, method, sub, bodyObj) {
    return new Promise(function (resolve, reject) {
        var req = makeMockReq(method, bodyObj);
        var res = {
            statusCode: 0,
            headers: {},
            body: '',
            writableEnded: false,
            finished: false,
            writeHead: function (code, headers) {
                res.statusCode = code;
                res.headers = headers || {};
            },
            end: function (chunk) {
                if (chunk) res.body += String(chunk);
                res.writableEnded = true;
                res.finished = true;
                resolve(res);
            }
        };
        var handled = plugin.route(req, res, sub);
        if (!handled) reject(new Error('Route not handled: ' + method + ' ' + sub));
    });
}

function httpGetRaw(urlStr) {
    return new Promise(function (resolve, reject) {
        var req = http.get(urlStr, function (res) {
            var chunks = [];
            res.on('data', function (c) { chunks.push(c); });
            res.on('end', function () {
                resolve({ statusCode: res.statusCode, headers: res.headers, body: Buffer.concat(chunks) });
            });
        });
        req.on('error', reject);
    });
}

function verifyFmp4WithFfprobeAndDecode(mp4Path, expectVideo) {
    var pr = childProcess.spawnSync('ffprobe', [
        '-hide_banner', '-v', 'error', '-print_format', 'json',
        '-show_format', '-show_streams', '-show_stream_groups', mp4Path
    ], { encoding: 'utf8' });
    assert.strictEqual(pr.status, 0, 'ffprobe failed on ' + mp4Path + ': ' + pr.stderr);
    var meta = JSON.parse(pr.stdout);
    var brands = String((meta.format && meta.format.tags && meta.format.tags.compatible_brands) || '');
    assert.ok(brands.indexOf('iamf') >= 0, 'ffprobe must see iamf brand, got: ' + brands);

    var vStreams = (meta.streams || []).filter(function (s) { return s.codec_type === 'video'; });
    var aStreams = (meta.streams || []).filter(function (s) { return s.codec_type === 'audio'; });
    if (expectVideo) {
        assert.strictEqual(vStreams.length, 1, 'Expected 1 video stream');
        assert.ok(vStreams[0].codec_name === 'h264' || vStreams[0].codec_name === 'hevc' || vStreams[0].codec_name === 'av1', 'Unexpected video codec: ' + vStreams[0].codec_name);
    }
    assert.strictEqual(aStreams.length, 5, 'Expected 5 IAMF Opus substreams, got ' + aStreams.length);
    for (var i = 0; i < aStreams.length; i++) {
        assert.strictEqual(aStreams[i].codec_name, 'opus', 'Substream ' + i + ' must be opus');
    }
    var mixGroup = (meta.stream_groups || []).filter(function (g) { return g.type === 'IAMF Mix Presentation'; })[0];
    assert.ok(mixGroup, 'Expected IAMF Mix Presentation stream group');
    var mixStr = JSON.stringify(mixGroup);
    assert.ok(mixStr.indexOf('stereo') >= 0 && mixStr.indexOf('5.1.2') >= 0, 'Mix Presentation must declare dual layouts (stereo + 5.1.2)');

    var decArgs = ['-hide_banner', '-v', 'error', '-i', mp4Path, '-filter_complex', '[0:a:0][0:a:1][0:a:2][0:a:3][0:a:4]amerge=inputs=5[a]'];
    if (expectVideo) decArgs.push('-map', '0:v:0');
    decArgs.push('-map', '[a]', '-f', 'null', '-');
    var dec = childProcess.spawnSync('ffmpeg', decArgs, { encoding: 'utf8' });
    assert.strictEqual(dec.status, 0, 'ffmpeg decode failed on ' + mp4Path + ': ' + dec.stderr);
    assert.strictEqual(String(dec.stderr || '').trim(), '', 'ffmpeg decode must emit 0 errors/warnings: ' + dec.stderr);
    return meta;
}

var chain = Promise.resolve();

chain = chain.then(function () {
    return runTest('All shard JS files parse cleanly as strict ES5 via vm.Script (Node 4.4.3 safe)', function () {
        var files = ['index.js', 'config.js', 'address.js', 'pp-whitelist.js', 'helper-manager.js', 'diagnostics.js', 'ui.js'];
        for (var i = 0; i < files.length; i++) {
            var src = fs.readFileSync(path.join(__dirname, files[i]), 'utf8');
            new vm.Script(src, { filename: files[i] });
            assert.strictEqual(/\b(const|let)\s+/.test(src), false, files[i] + ' must stay strict ES5');
            assert.strictEqual(/=>/.test(src), false, files[i] + ' must not use arrow functions');
            assert.strictEqual(/`/.test(src), false, files[i] + ' must not use template literals');
        }
    });
});

chain = chain.then(function () {
    return runTest('manifest.json & index.js enforce NO Control Center card and valid API v1 contract', function () {
        var m = JSON.parse(fs.readFileSync(path.join(__dirname, 'manifest.json'), 'utf8'));
        assert.strictEqual(m.id, 'spatial-bridge');
        assert.strictEqual(m.version, '0.5.0-beta.3');
        assert.strictEqual(m.apiVersion, 1);
        assert.ok(m.description.length <= 160, 'manifest description must be <= 160 chars (' + m.description.length + ')');
        assert.strictEqual(m.controlCenter, undefined, 'Must NOT declare Control Center card');
        assert.ok(m.ui && m.ui.label, 'Must declare ui.label');
        assert.deepStrictEqual(m.permissions, ['exec']);

        var p = createPlugin({ dir: __dirname });
        assert.strictEqual(p.card, undefined, 'index.js must NOT export card()');
        assert.strictEqual(p.cardSelect, undefined, 'index.js must NOT export cardSelect()');
    });
});

chain = chain.then(function () {
    return runTest('address.isLocal enforces Tizen 9+ WRT local-only rules (loopback + TV own LAN IP, rejects external)', function () {
        addressLib._setInterfacesProviderForTest(function () {
            return {
                lo: [{ address: '127.0.0.1', family: 'IPv4', internal: true }],
                eth0: [{ address: '192.0.2.55', family: 'IPv4', internal: false }]
            };
        });
        try {
            assert.strictEqual(addressLib.isLocal('127.0.0.1'), true);
            assert.strictEqual(addressLib.isLocal('127.99.1.2'), true);
            assert.strictEqual(addressLib.isLocal('::1'), true);
            assert.strictEqual(addressLib.isLocal('::ffff:127.0.0.1'), true);
            assert.strictEqual(addressLib.isLocal('192.0.2.55'), true, 'TV own LAN IP must pass for Tizen 9+ WRT');
            assert.strictEqual(addressLib.isLocal('::ffff:192.0.2.55'), true);
            assert.strictEqual(addressLib.isLocal('192.0.2.88'), false, 'Other LAN device must be blocked');
            assert.strictEqual(addressLib.isLocal('198.51.100.1'), false, 'External IP must be blocked');
            assert.strictEqual(addressLib.isLocal(''), false);
            assert.strictEqual(addressLib.primaryLanIpv4(), '192.0.2.55');
        } finally {
            addressLib._setInterfacesProviderForTest(null);
        }
    });
});

chain = chain.then(function () {
    return runTest('config.js enforces bounds, Phase 1.5 upmix modes, and avoids listenPort/helperPort collision', function () {
        var d = configLib.normalize({});
        assert.strictEqual(d.enabled, false);
        assert.strictEqual(d.listenPort, 47622);
        assert.strictEqual(d.helperPort, 47623);
        assert.strictEqual(d.bitrateKbps, 640);
        assert.strictEqual(d.idleTimeoutSec, 15);
        assert.strictEqual(d.includeTestVideo, true);
        assert.strictEqual(d.testDurationSec, 18);
        assert.strictEqual(d.layoutMode, 'auto-714');
        assert.strictEqual(d.upmixMode, 'diffuse-height');
        assert.strictEqual(d.plain71Mode, 'native-710-iamf');
        assert.strictEqual(d.systemWidePatchProfile, 'phase2c');

        var c = configLib.normalize({ listenPort: 50000, helperPort: 50000, bitrateKbps: 99999, idleTimeoutSec: 1, testDurationSec: 999, layoutMode: 'dual-512-stereo', upmixMode: 'purist-510', plain71Mode: 'diffuse-height' });
        assert.strictEqual(c.listenPort, 50000);
        assert.strictEqual(c.helperPort, 50001);
        assert.strictEqual(c.bitrateKbps, 1024);
        assert.strictEqual(c.idleTimeoutSec, 5);
        assert.strictEqual(c.testDurationSec, 60);
        assert.strictEqual(c.layoutMode, 'dual-512-stereo');
        assert.strictEqual(c.upmixMode, 'purist-510');
        assert.strictEqual(c.plain71Mode, 'diffuse-height');

        var bad = configLib.normalize({ layoutMode: 'bogus', upmixMode: 'bogus', plain71Mode: 'bogus', systemWidePatchProfile: 'bogus' });
        assert.strictEqual(bad.layoutMode, 'auto-714');
        assert.strictEqual(bad.upmixMode, 'diffuse-height');
        assert.strictEqual(bad.plain71Mode, 'native-710-iamf');
        assert.strictEqual(bad.systemWidePatchProfile, 'phase2c');
        assert.strictEqual(configLib.normalize({ layoutMode: 'auto-714' }).layoutMode, 'auto-714');
        assert.strictEqual(configLib.normalize({ layoutMode: 'dual-512-stereo' }).layoutMode, 'dual-512-stereo');
        assert.strictEqual(configLib.normalize({ upmixMode: 'elevate-surrounds' }).upmixMode, 'elevate-surrounds');
        assert.strictEqual(configLib.normalize({ upmixMode: 'rear-to-height' }).upmixMode, 'rear-to-height');
        assert.strictEqual(configLib.normalize({ upmixMode: 'direct' }).upmixMode, 'direct');
        assert.strictEqual(configLib.normalize({ plain71Mode: 'native-710-iamf' }).plain71Mode, 'native-710-iamf');
        assert.strictEqual(configLib.normalize({ plain71Mode: 'force-710-iamf' }).plain71Mode, 'force-710-iamf');
        assert.strictEqual(configLib.normalize({ plain71Mode: 'diffuse-height' }).plain71Mode, 'diffuse-height');
        assert.strictEqual(configLib.normalize({ plain71Mode: 'purist-510' }).plain71Mode, 'purist-510');
        assert.strictEqual(configLib.normalize({ systemWidePatchProfile: 'phase2c' }).systemWidePatchProfile, 'phase2c');
        assert.strictEqual(configLib.normalize({ systemWidePatchProfile: 'phase2b' }).systemWidePatchProfile, 'full');
        assert.strictEqual(configLib.normalize({ systemWidePatchProfile: 'full' }).systemWidePatchProfile, 'full');
        assert.strictEqual(configLib.normalize({ systemWidePatchProfile: 'mmf-only' }).systemWidePatchProfile, 'mmf-only');
        assert.strictEqual(configLib.normalize({ systemWidePatchProfile: 'ff-only' }).systemWidePatchProfile, 'ff-only');
        assert.strictEqual(configLib.normalize({ systemWidePatchProfile: 'mmf-no-autoplug' }).systemWidePatchProfile, 'mmf-no-autoplug');
    });
});

chain = chain.then(function () {
    return runTest('Coexistence fix: stale audio-bridge "failed" with 0 MainPID & 0 mounts normalizes to "inactive"', function () {
        assert.strictEqual(helperLib.normalizeCoexistenceState('failed', 0, 0), 'inactive');
        assert.strictEqual(helperLib.normalizeCoexistenceState('failed', '0', '0'), 'inactive');
        assert.strictEqual(helperLib.normalizeCoexistenceState('failed', 4321, 0), 'failed');
        assert.strictEqual(helperLib.normalizeCoexistenceState('failed', 0, 1), 'failed');
        assert.strictEqual(helperLib.normalizeCoexistenceState('active', 4321, 1), 'active');
        assert.strictEqual(helperLib.normalizeCoexistenceState('inactive', 0, 0), 'inactive');
    });
});

chain = chain.then(function () {
    return runTest('diagnostics.js is 100% read-only: 0 ALSA writes and 0 nproc invocations', function () {
        var cmd = diagnostics.buildDiagnosticsProbeCommand();
        assert.strictEqual(/\bamixer\b/i.test(cmd), false, 'Must have ZERO amixer calls');
        assert.strictEqual(/\bnproc\b/i.test(cmd), false, 'Must NEVER call nproc (absent on S95H)');
        assert.ok(cmd.indexOf('/proc/cpuinfo') >= 0, 'Must read /proc/cpuinfo for CPU core count');
        assert.ok(cmd.indexOf('/usr/lib/libopus.so*') >= 0, 'Must probe /usr/lib/libopus.so*');
        assert.ok(cmd.indexOf('libgstreamer-1.0.so*') >= 0, 'Must probe Phase 1.5 GStreamer/libavcodec libs');
        assert.ok(cmd.indexOf('=== HELPER_LOG_TAIL ===') >= 0, 'Must include bounded helper.log tail');
        assert.ok(cmd.indexOf('grep -cv "vetro-spatial-bridge"') >= 0, 'Must exclude our own pp-whitelist mount from audio-bridge mount count');
        var rep = diagnostics.formatReport({ version: '0.3.1-beta.1', enabled: true, systemWideMode: false, opusAvailable: true, opusVersion: 'libopus 1.3.1', decoderBackend: 'gstreamer-ffdec' });
        assert.ok(rep.indexOf('opusAvailable: true') >= 0 && rep.indexOf('gstreamer-ffdec') >= 0);
    });
});

chain = chain.then(function () {
    return runTest('ui.js renders CSP-safe HTML with TV remote D-pad focus, Enter/Space + click bindAction, and ES5 script', function () {
        var html = ui.renderPage('0.2.0-beta.1');
        assert.strictEqual(html.indexOf('<!DOCTYPE html>'), 0);
        assert.strictEqual(/\bon[a-z]+\s*=/i.test(html), false, 'Zero inline event handlers allowed under CSP');
        assert.strictEqual(/\beval\s*\(/.test(html), false, 'Zero eval() allowed');
        assert.ok(html.indexOf('type="button" tabindex="0" id="btnSelfTest"') >= 0, 'Self-Test button must have type=button and tabindex=0 for TV remote');
        assert.ok(html.indexOf('button:focus,button:focus-visible') >= 0, 'Must include high-visibility TV focus ring');
        assert.ok(html.indexOf('id="btnProbeUrl"') >= 0 && html.indexOf('id="movieUrl"') >= 0, 'Must include Phase 1.5 movie URL probe controls');
        var m = /<script>([\s\S]*?)<\/script>/.exec(html);
        assert.ok(m && m[1], 'Must contain script block');
        new vm.Script(m[1], { filename: 'ui-inline.js' });
        assert.strictEqual(/\b(const|let)\s+/.test(m[1]), false, 'UI script must stay ES5 compatible');
        assert.strictEqual(/=>/.test(m[1]), false, 'UI script must avoid arrow functions');
        assert.ok(m[1].indexOf('keydown') >= 0 && m[1].indexOf('kc === 13') >= 0, 'Must handle TV remote Enter/OK keydown on buttons');
    });
});

chain = chain.then(function () {
    return runTest('On-demand lifecycle: pre-stages DLL (0 systemd-run spawns at idle), normalizes stale failed coexistence, enforces 403', function () {
        var storedCfg = {};
        var execCalls = [];
        var testPort = 47816;

        var plugin = createPlugin({
            dir: __dirname,
            config: {
                get: function () { return storedCfg; },
                set: function (v) { storedCfg = v; }
            },
            probeHealth: function () { return Promise.resolve({ ok: false }); },
            execute: function (cmd) {
                execCalls.push(cmd);
                if (cmd.indexOf('EXTRACTED_BYTES=') >= 0) {
                    return Promise.resolve({ exit_code: 0, stdout: 'EXTRACTED_BYTES=160000\n' });
                }
                if (cmd.indexOf('--preflight') >= 0) {
                    return Promise.resolve({
                        exit_code: 0,
                        stdout: '{"ok":true,"opusAvailable":true,"opusVersion":"libopus 1.3.1","phase15Available":true,"decoderBackend":"gstreamer-ffdec","decoders":{"truehd":true,"dts":true,"eac3":true,"ac3":true},"cpuCores":4,"architecture":"arm","cpuModel":"ARM Cortex-A76 (0xd0b)"}\n'
                    });
                }
                if (cmd.indexOf('--self-test') >= 0) {
                    return Promise.resolve({
                        exit_code: 0,
                        stdout: '{"ok":true,"fmp4Bytes":33695,"temporalUnits":100,"moofCount":2}\n'
                    });
                }
                if (cmd.indexOf('--probe-url') >= 0) {
                    return Promise.resolve({
                        exit_code: 0,
                        stdout: '{"ok":true,"container":"mkv","selectedAudioCodec":"A_TRUEHD","selectedAudioChannels":8,"atmosDetected":true}\n'
                    });
                }
                if (cmd.indexOf('AUDIO_PID=') >= 0) {
                    // Simulate stale audio-bridge 1.5.2 failed state with 0 PID and 0 mounts -> must normalize to "inactive"!
                    return Promise.resolve({ exit_code: 0, stdout: 'UNIT=inactive\nAUDIO=failed AUDIO_PID=0 AUDIO_MNT=0\nSTAGED=1\n' });
                }
                return Promise.resolve({ exit_code: 0, stdout: 'UNIT_STOPPED=inactive\n' });
            }
        });

        return plugin.start().then(function () {
            assert.strictEqual(execCalls.length, 0, 'start() with enabled=false must execute 0 shell commands (0 RAM)');
            return invokeRoute(plugin, 'POST', 'config', { enabled: true, listenPort: testPort, helperPort: testPort + 1 });
        }).then(function (rCfg) {
            assert.strictEqual(rCfg.statusCode, 200);
            var st = JSON.parse(rCfg.body);
            assert.strictEqual(st.proxyListening, true);
            // Verify ZERO systemd-run spawns happened (only optional RAM pre-stage extraction for fast cold start!)
            var spawnedHelper = execCalls.some(function (c) { return c.indexOf('systemd-run') >= 0; });
            assert.strictEqual(spawnedHelper, false, 'Enabling proxy must NEVER spawn dotnet helper at idle');
            return invokeRoute(plugin, 'GET', 'status');
        }).then(function (rStatus) {
            var st = JSON.parse(rStatus.body);
            assert.strictEqual(st.audioBridgeState, 'inactive', 'Stale failed audio-bridge with 0 PID & 0 mounts must report inactive');
            return httpGetRaw('http://127.0.0.1:' + testPort + '/health');
        }).then(function (rHealth) {
            assert.strictEqual(rHealth.statusCode, 200);
            var body = JSON.parse(rHealth.body.toString('utf8'));
            assert.strictEqual(body.ok, true);
            assert.strictEqual(body.mode, 'on-demand');
            return httpGetRaw('http://127.0.0.1:' + testPort + '/stream.mp4?url=file%3A%2F%2F%2Fetc%2Fpasswd');
        }).then(function (rBadUrl) {
            assert.strictEqual(rBadUrl.statusCode, 400, 'file:// URL must be blocked with 400');

            var deniedCode = 0;
            var deniedBody = '';
            plugin._handleLocalProxyRequestForTest(
                { method: 'GET', url: '/test-512.mp4', socket: { remoteAddress: '198.51.100.77' }, headers: {} },
                {
                    writableEnded: false,
                    finished: false,
                    writeHead: function (c) { deniedCode = c; },
                    end: function (b) { deniedBody = String(b || ''); }
                }
            );
            assert.strictEqual(deniedCode, 403, 'External peer must receive HTTP 403');
            assert.strictEqual(JSON.parse(deniedBody).error, 'local-only');

            return invokeRoute(plugin, 'POST', 'preflight', {});
        }).then(function (rPre) {
            assert.strictEqual(rPre.statusCode, 200);
            var pre = JSON.parse(rPre.body);
            assert.strictEqual(pre.phase15Available, true);
            assert.strictEqual(pre.decoderBackend, 'gstreamer-ffdec');
            return invokeRoute(plugin, 'POST', 'probe-url', { url: 'http://192.0.2.10:8096/movie.mkv' });
        }).then(function (rProbe) {
            assert.strictEqual(rProbe.statusCode, 200);
            var pr = JSON.parse(rProbe.body);
            assert.strictEqual(pr.ok, true);
            assert.strictEqual(pr.selectedAudioCodec, 'A_TRUEHD');
            return invokeRoute(plugin, 'POST', 'self-test', {});
        }).then(function (rSelf) {
            assert.strictEqual(rSelf.statusCode, 200);
            assert.strictEqual(JSON.parse(rSelf.body).ok, true);
            return plugin.stop();
        }).then(function () {
            assert.strictEqual(plugin.status().proxyListening, false);
        });
    });
});

chain = chain.then(function () {
    return runTest('v0.2.2 Pause/Resume through Node.js proxy: paused client (>2.5s) resumes cleanly with 0 socket hang up & 0 errors', function () {
        // Mock helper server streaming 128 KB in two halves with backpressure support
        var helperSrv = http.createServer(function (req, res) {
            if (req.url === '/internal/health') {
                res.writeHead(200, { 'Content-Type': 'application/json' });
                res.end('{"ok":true}');
                return;
            }
            res.writeHead(200, { 'Content-Type': 'video/mp4', 'Cache-Control': 'no-store' });
            var sent = 0;
            var chunk = Buffer.alloc(4096, 0x5A);
            var iv = setInterval(function () {
                if (res.writableEnded || res.finished) { clearInterval(iv); return; }
                sent++;
                res.write(chunk);
                if (sent >= 18) {
                    clearInterval(iv);
                    res.end();
                }
            }, 200);
            res.on('close', function () { clearInterval(iv); });
        });

        var plugin = null;
        return new Promise(function (resolve, reject) {
            helperSrv.listen(0, '127.0.0.1', function () {
                var hPort = helperSrv.address().port;
                var cfgStore = { enabled: true, listenPort: 0, helperPort: hPort, idleTimeoutSec: 2 };
                plugin = createPlugin({
                    dir: __dirname,
                    prestageOnEnable: false,
                    config: {
                        get: function () { return cfgStore; },
                        set: function (v) { cfgStore = v; }
                    },
                    probeHealth: function () { return Promise.resolve({ ok: true, statusCode: 200, body: { ok: true } }); },
                    execute: function () { return Promise.resolve({ exit_code: 0, stdout: 'UNIT=active\nAUDIO=inactive AUDIO_PID=0 AUDIO_MNT=0\nSTAGED=1\n', stderr: '' }); }
                });
                plugin.start().then(function () {
                    var lPort = plugin.status().listenPort;
                    assert.ok(lPort > 0, 'proxy bound ephemeral port');
                    var clientReq = http.get('http://127.0.0.1:' + lPort + '/test-512.mp4', function (clientRes) {
                        assert.strictEqual(clientRes.statusCode, 200);
                        var totalBytes = 0;
                        var pausedOnce = false;
                        clientRes.on('data', function (buf) {
                            totalBytes += buf.length;
                            if (!pausedOnce && totalBytes >= 4096) {
                                pausedOnce = true;
                                clientRes.pause();
                                // Hold paused open socket for 2.5 s (> idleTimeoutSec=2s), verify activeStreams stays 1 & 0 errors!
                                setTimeout(function () {
                                    try {
                                        var stPaused = plugin.status();
                                        assert.strictEqual(stPaused.activeStreams, 1, 'activeStreams must remain 1 during pause');
                                        assert.strictEqual(stPaused.lastError, null, 'Must have 0 errors during pause, got ' + stPaused.lastError);
                                        clientRes.resume();
                                    } catch (e) { reject(e); }
                                }, 2500);
                            }
                        });
                        clientRes.on('end', function () {
                            try {
                                assert.strictEqual(totalBytes, 18 * 4096, 'Must receive full 72 KB after resume, got ' + totalBytes);
                                setTimeout(function () {
                                    try {
                                        var stDone = plugin.status();
                                        assert.strictEqual(stDone.activeStreams, 0, 'activeStreams must return to 0 after stream end');
                                        assert.strictEqual(stDone.lastError, null, 'Must have 0 errors after resume, got ' + stDone.lastError);
                                        resolve();
                                    } catch (e) { reject(e); }
                                }, 50);
                            } catch (e) { reject(e); }
                        });
                        clientRes.on('error', reject);
                    });
                    clientReq.on('error', reject);
                }).catch(reject);
            });
        }).finally(function () {
            try { helperSrv.close(); } catch (e) {}
            return plugin ? plugin.stop() : Promise.resolve();
        });
    });
});

chain = chain.then(function () {
    return runTest('pack.cjs builds valid v0.5.0-beta.3 .vplugin (9/20 files incl. LGPL-2.1 VetroDcaXll.dll) passing plugin-host.js checkBundle() well under 528 KB', function () {
        var res = pack.buildBundle(__dirname, { skipBuild: true });
        assert.ok(fs.existsSync(res.outFile), 'dist .vplugin created');
        assert.strictEqual(res.fileCount, 9, 'expected 9 plugin files (incl. #9 VetroDcaXll.dll.gz.b64), got ' + res.fileCount);
        assert.ok(res.fileCount <= 20, 'file count <= 20 (' + res.fileCount + ')');
        assert.ok(res.filesBytes < 524288, 'payload < 524288 (' + res.filesBytes + ')');
        assert.ok(res.bundleBytes < 528384, 'bundle < 528384 (' + res.bundleBytes + ')');
        assert.ok(res.bundleBytes < 400000, 'Unified TrueHD OAMD + VetroDcaXll + Phase 1.5/2b bundle stays well below 528 KB (< 400 KB, actual ' + res.bundleBytes + ' B)');
        assert.strictEqual(res.sha256.length, 64);

        var bundleObj = JSON.parse(fs.readFileSync(res.outFile, 'utf8'));
        assert.ok(bundleObj.files && bundleObj.files['VetroDcaXll.dll.gz.b64'], 'Bundle must contain VetroDcaXll.dll.gz.b64 (#9/20)');
        var xllDll = require('zlib').gunzipSync(Buffer.from(bundleObj.files['VetroDcaXll.dll.gz.b64'], 'base64'));
        assert.strictEqual(xllDll[0], 0x4D, 'VetroDcaXll.dll must decompress to valid PE/DLL (M)');
        assert.strictEqual(xllDll[1], 0x5A, 'VetroDcaXll.dll must decompress to valid PE/DLL (Z)');
    });
});

chain = chain.then(function () {
    return runTest('FFmpeg 9.0.1 verifies C# generated 5.1.2 test fMP4 + real synthetic TrueHD MKV, DTS MKV & E-AC-3 MP4 transcodes (video passthrough + seek)', function () {
        var dllPath = path.join(__dirname, 'helper', 'bin', 'Release', 'netcoreapp3.1', 'spatial-bridge.dll');
        assert.ok(fs.existsSync(dllPath), 'Release spatial-bridge.dll must exist');
        var dotnetExe = pack.resolveDotnetExe();
        var tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'vsb-p15-'));

        try {
            // 1. Built-in 5.1.2 Channel-ID fMP4
            var testMp4 = path.join(tmpDir, 'test-512.mp4');
            var g0 = childProcess.spawnSync(dotnetExe, [dllPath, '--generate-test-512', testMp4, '--duration', '4', '--video', '1', '--offline-stub'], { encoding: 'utf8' });
            assert.strictEqual(g0.status, 0, 'generate-test-512 failed: ' + g0.stdout + g0.stderr);
            verifyFmp4WithFfprobeAndDecode(testMp4, true);

            // 2. Real synthetic 23.976 fps (24000/1001) TrueHD 5.1 MKV -> Phase 1.5 remux -> verify mvhd/mehd duration + <20ms A/V drift!
            var inThdMkv = path.join(tmpDir, 'movie_truehd_23976.mkv');
            var outThdFmp4 = path.join(tmpDir, 'movie_truehd_iamf.mp4');
            var mkThd = childProcess.spawnSync('ffmpeg', [
                '-y', '-hide_banner', '-loglevel', 'error',
                '-f', 'lavfi', '-i', 'testsrc2=s=640x360:r=24000/1001:d=6',
                '-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=48000:duration=6',
                '-filter_complex', '[1:a]pan=5.1(side)|FL=c0|FR=c0|FC=0.5*c0|LFE=0.2*c0|SL=0.7*c0|SR=0.7*c0[a]',
                '-map', '0:v:0', '-map', '[a]',
                '-c:v', 'libx264', '-profile:v', 'baseline', '-g', '48', '-pix_fmt', 'yuv420p',
                '-c:a', 'truehd', '-strict', '-2', inThdMkv
            ], { encoding: 'utf8' });
            assert.strictEqual(mkThd.status, 0, 'ffmpeg synth TrueHD MKV failed: ' + mkThd.stderr);

            var rThd = childProcess.spawnSync(dotnetExe, [
                dllPath, '--remux', inThdMkv, '--out', outThdFmp4, '--upmix', 'elevate-surrounds', '--offline-stub', '--allow-ffmpeg-cli'
            ], { encoding: 'utf8' });
            assert.strictEqual(rThd.status, 0, 'remux TrueHD MKV failed: ' + rThd.stdout + rThd.stderr);
            var sumThd = JSON.parse(rThd.stdout.trim().split(/\r?\n/).pop());
            assert.strictEqual(sumThd.ok, true);
            assert.strictEqual(sumThd.audioCodec, 'A_TRUEHD');
            assert.ok(sumThd.videoFramesMuxed >= 130 && sumThd.audioTemporalUnitsMuxed >= 280, 'Expected ~144 video frames & ~300 TUs, got ' + JSON.stringify(sumThd));
            var vThd = childProcess.spawnSync(dotnetExe, [dllPath, '--verify-fmp4', outThdFmp4], { encoding: 'utf8' });
            assert.strictEqual(vThd.status, 0, 'verify-fmp4 failed on TrueHD output: ' + vThd.stdout);
            var vThdObj = JSON.parse(vThd.stdout.trim().split(/\r?\n/).pop());
            assert.ok(vThdObj.mvhdDurationMs >= 5800 && vThdObj.mvhdDurationMs <= 6200, 'Expected real mvhd duration ~6000ms, got ' + vThdObj.mvhdDurationMs);
            assert.ok(vThdObj.mehdDurationMs >= 5800 && vThdObj.mehdDurationMs <= 6200, 'Expected real mvex/mehd duration ~6000ms, got ' + vThdObj.mehdDurationMs);
            assert.strictEqual(vThdObj.videoTimescale, 120000, 'Expected 120000 Hz video timescale');
            var endDriftMs = Math.abs(vThdObj.videoEndSec - vThdObj.audioEndSec) * 1000.0;
            assert.ok(endDriftMs < 20.0, '23.976 fps cumulative A/V timeline drift must be < 20 ms, got ' + endDriftMs.toFixed(2));
            assert.ok(vThdObj.maxAvDriftMs < 200.0, 'Per-fragment interleave skew must stay bounded (< 200 ms with async ffmpeg CLI pipe), got ' + vThdObj.maxAvDriftMs.toFixed(2));
            verifyFmp4WithFfprobeAndDecode(outThdFmp4, true);

            // 3. Real synthetic DTS 5.1 MKV -> Phase 1.5 remux + ?start=1 seek verification
            var inDtsMkv = path.join(tmpDir, 'movie_dts.mkv');
            var outDtsFmp4 = path.join(tmpDir, 'movie_dts_iamf.mp4');
            var outDtsSeek = path.join(tmpDir, 'movie_dts_seek1s.mp4');
            var mkDts = childProcess.spawnSync('ffmpeg', [
                '-y', '-hide_banner', '-loglevel', 'error',
                '-f', 'lavfi', '-i', 'testsrc2=s=640x360:r=24:d=3',
                '-f', 'lavfi', '-i', 'sine=frequency=523:sample_rate=48000:duration=3',
                '-filter_complex', '[1:a]pan=5.1(side)|FL=c0|FR=c0|FC=0.5*c0|LFE=0.2*c0|SL=0.7*c0|SR=0.7*c0[a]',
                '-map', '0:v:0', '-map', '[a]',
                '-c:v', 'libx264', '-profile:v', 'baseline', '-g', '24', '-pix_fmt', 'yuv420p',
                '-c:a', 'dca', '-strict', '-2', inDtsMkv
            ], { encoding: 'utf8' });
            assert.strictEqual(mkDts.status, 0, 'ffmpeg synth DTS MKV failed: ' + mkDts.stderr);

            var rDts = childProcess.spawnSync(dotnetExe, [
                dllPath, '--remux', inDtsMkv, '--out', outDtsFmp4, '--upmix', 'elevate-surrounds', '--offline-stub', '--allow-ffmpeg-cli'
            ], { encoding: 'utf8' });
            assert.strictEqual(rDts.status, 0, 'remux DTS MKV failed: ' + rDts.stdout + rDts.stderr);
            var sumDts = JSON.parse(rDts.stdout.trim().split(/\r?\n/).pop());
            assert.strictEqual(sumDts.ok, true);
            assert.strictEqual(sumDts.audioCodec, 'A_DTS');
            verifyFmp4WithFfprobeAndDecode(outDtsFmp4, true);

            // Seek to t=1.0s via MKV Cues -> fewer frames muxed, valid fMP4!
            var rDtsSeek = childProcess.spawnSync(dotnetExe, [
                dllPath, '--remux', inDtsMkv, '--out', outDtsSeek, '--start', '1', '--offline-stub', '--allow-ffmpeg-cli'
            ], { encoding: 'utf8' });
            assert.strictEqual(rDtsSeek.status, 0, 'remux DTS MKV seek failed: ' + rDtsSeek.stdout + rDtsSeek.stderr);
            var sumDtsSeek = JSON.parse(rDtsSeek.stdout.trim().split(/\r?\n/).pop());
            assert.ok(sumDtsSeek.ok && sumDtsSeek.videoFramesMuxed > 0 && sumDtsSeek.videoFramesMuxed < sumDts.videoFramesMuxed,
                'Seek start=1s must mux fewer video frames: full=' + sumDts.videoFramesMuxed + ' seek=' + sumDtsSeek.videoFramesMuxed);
            verifyFmp4WithFfprobeAndDecode(outDtsSeek, true);

            // 4. Real synthetic MP4 (H.264 + E-AC-3 5.1, moov at end!) -> Mp4Demuxer + Phase 1.5 remux + stss seek!
            var inMp4 = path.join(tmpDir, 'movie_eac3.mp4');
            var outMp4 = path.join(tmpDir, 'movie_eac3_iamf.mp4');
            var mkMp4 = childProcess.spawnSync('ffmpeg', [
                '-y', '-hide_banner', '-loglevel', 'error',
                '-f', 'lavfi', '-i', 'testsrc2=s=640x360:r=24:d=3',
                '-f', 'lavfi', '-i', 'sine=frequency=587:sample_rate=48000:duration=3',
                '-filter_complex', '[1:a]pan=5.1(side)|FL=c0|FR=c0|FC=0.5*c0|LFE=0.2*c0|SL=0.7*c0|SR=0.7*c0[a]',
                '-map', '0:v:0', '-map', '[a]',
                '-c:v', 'libx264', '-profile:v', 'baseline', '-g', '24', '-pix_fmt', 'yuv420p',
                '-c:a', 'eac3', '-b:a', '384k', inMp4
            ], { encoding: 'utf8' });
            assert.strictEqual(mkMp4.status, 0, 'ffmpeg synth E-AC-3 MP4 failed: ' + mkMp4.stderr);

            var rMp4 = childProcess.spawnSync(dotnetExe, [
                dllPath, '--remux', inMp4, '--out', outMp4, '--start', '1', '--offline-stub', '--allow-ffmpeg-cli'
            ], { encoding: 'utf8' });
            assert.strictEqual(rMp4.status, 0, 'remux E-AC-3 MP4 failed: ' + rMp4.stdout + rMp4.stderr);
            var sumMp4 = JSON.parse(rMp4.stdout.trim().split(/\r?\n/).pop());
            assert.strictEqual(sumMp4.ok, true);
            assert.strictEqual(sumMp4.container, 'mp4');
            assert.ok(sumMp4.videoFramesMuxed >= 40 && sumMp4.videoFramesMuxed <= 55, 'MP4 stss seek at 1s of 3s clip should yield ~48 frames, got ' + sumMp4.videoFramesMuxed);
            verifyFmp4WithFfprobeAndDecode(outMp4, true);
        } finally {
            try { fs.rmSync(tmpDir, { recursive: true, force: true }); } catch (e) {}
        }
    });
});

chain = chain.then(function () {
    return runTest('v0.3.0 Phase 2b pp-whitelist.js transforms S95H plusplayer_whitelist_conf.ini & builds safe ExecStopPost', function () {
        var pp = require('./pp-whitelist.js');
        var s95hStock = '{\n  "version": "local5.5.01",\n  "pp_allow_all_HLS_apps": true,\n  "pp_allow_all_DASH_apps": true,\n  "pp_allow_all_SS_apps": true,\n  "pp_allow_all_HTTP_apps": true,\n  "pp_allowed_app_list": "{GbQ1mLoJZJ.ipla,}",\n  "pp_blocked_app_list": "{}"\n}\n';
        var x = pp.transformWhitelistJson(s95hStock);
        assert.strictEqual(x.originalAllowHttp, true);
        var parsed = JSON.parse(x.source);
        assert.strictEqual(parsed.pp_allow_all_HTTP_apps, false);
        assert.strictEqual(parsed.pp_allow_all_HLS_apps, true);
        assert.notStrictEqual(x.stockSha256, x.patchedSha256);

        var st = pp.parseStatusOutput('PP_PATH=/etc/multimedia/models/plusplayer_whitelist_conf.ini\nPP_MOUNTED=0\nPP_JSON_BEGIN\n' + s95hStock + 'PP_JSON_END\n');
        assert.strictEqual(st.available, true);
        assert.strictEqual(st.path, '/etc/multimedia/models/plusplayer_whitelist_conf.ini');
        assert.strictEqual(st.mounted, false);
        assert.strictEqual(st.isStock, true);
        assert.strictEqual(st.ppAllowAllHttpApps, true);

        var stopPost = pp.buildExecStopPostSnippet('');
        assert.ok(stopPost.indexOf('"') < 0 && stopPost.indexOf("'") < 0 && stopPost.indexOf('\\') < 0,
            'ExecStopPost snippet must be quote-free & backslash-free: ' + stopPost);
        assert.ok(stopPost.indexOf('/etc/multimedia/models') >= 0, 'ExecStopPost must include S95H /etc/multimedia/models');
        assert.ok(stopPost.indexOf('/proc/self/mountinfo') >= 0, 'ExecStopPost must also unmount stale bind mounts in current mount namespace');
        var uninst = pp.buildUninstallCommand('');
        assert.ok(uninst.indexOf('/proc/self/mountinfo') >= 0 && uninst.indexOf('umount -l') >= 0, 'Uninstall must clean both PID 1 and /proc/self/mountinfo');
    });
});

chain = chain.then(function () {
    return runTest('v0.3.0 Phase 2b System-Wide API enforces audio-bridge coexistence guard and clean enable/disable lifecycle', function () {
        var cfgStore = { enabled: false, systemWideMode: false, listenPort: 47622, helperPort: 47623 };
        var audioState = 'active';
        var cmds = [];
        var mockExec = function (cmd) {
            cmds.push(cmd);
            if (cmd.indexOf('AUDIO=') >= 0) {
                return Promise.resolve({ exit_code: 0, stdout: 'UNIT=inactive\nAUDIO=' + audioState + ' AUDIO_PID=' + (audioState === 'active' ? 999 : 0) + ' AUDIO_MNT=0\nSTAGED=1\n' });
            }
            if (cmd.indexOf('--verify-system-wide') >= 0) {
                return Promise.resolve({ exit_code: 0, stdout: '{"ok":true,"isStock":true,"isPatched":false,"otaSupported":true,"musePid":512,"firmwareId":"s95h-tizen9-0090","message":"stock-clean"}\n' });
            }
            if (cmd.indexOf('--restore-system-wide') >= 0) {
                return Promise.resolve({ exit_code: 0, stdout: '{"ok":true,"appliedPatches":10,"message":"restored-stock"}\n' });
            }
            if (cmd.indexOf('PP_JSON_BEGIN') >= 0) {
                return Promise.resolve({ exit_code: 0, stdout: 'PP_PATH=/etc/multimedia/models/plusplayer_whitelist_conf.ini\nPP_MOUNTED=0\nPP_JSON_BEGIN\n{"pp_allow_all_HTTP_apps":true}\nPP_JSON_END\n' });
            }
            return Promise.resolve({ exit_code: 0, stdout: 'OK\n' });
        };
        var plugin = createPlugin({
            dir: __dirname,
            execute: mockExec,
            probeHealth: function () {
                return Promise.resolve({ ok: true, statusCode: 200, body: { ok: true, systemWide: { patch: { ok: true, appliedPatches: 10, firmwareId: 's95h-tizen9-0090' } } } });
            },
            config: {
                get: function () { return cfgStore; },
                set: function (v) { cfgStore = v; }
            }
        });

        function callRoute(method, sub, body) {
            return new Promise(function (resolve) {
                var req = new EventEmitter();
                req.method = method;
                req.url = '/' + sub;
                var out = { code: 0, body: '' };
                var res = {
                    writableEnded: false,
                    finished: false,
                    writeHead: function (c) { out.code = c; },
                    end: function (b) { out.body = String(b || ''); res.finished = true; resolve(out); }
                };
                plugin.route(req, res, sub);
                if (body !== undefined) req.emit('data', Buffer.from(JSON.stringify(body), 'utf8'));
                req.emit('end');
            });
        }

        return callRoute('POST', 'system-wide/enable', { systemWidePpWhitelist: true }).then(function (r1) {
            assert.strictEqual(r1.code, 400);
            assert.ok(r1.body.indexOf('audio-bridge-active-conflict') >= 0, 'Expected coexistence conflict, got: ' + r1.body);
            assert.strictEqual(cfgStore.systemWideMode, false);

            audioState = 'inactive';
            cmds = [];
            return callRoute('POST', 'system-wide/enable', { systemWidePpWhitelist: true, systemWideAllSw: false });
        }).then(function (r2) {
            assert.strictEqual(r2.code, 200, 'Enable failed: ' + r2.body);
            assert.strictEqual(cfgStore.systemWideMode, true);
            assert.ok(cmds.some(function (c) { return c.indexOf('--system-wide') >= 0 && c.indexOf('ExecStopPost=') >= 0 && c.indexOf('--log-file /tmp/vetro-spatial-bridge/helper.log') >= 0; }), 'Expected systemd-run --system-wide with ExecStopPost & --log-file');
            assert.ok(cmds.some(function (c) { return c.indexOf('mount --bind /tmp/vetro-spatial-bridge-pp-whitelist.ini') >= 0; }), 'Expected pp-whitelist RAM bind-mount');

            cmds = [];
            return callRoute('POST', 'system-wide/disable', {});
        }).then(function (r3) {
            assert.strictEqual(r3.code, 200, 'Disable failed: ' + r3.body);
            assert.strictEqual(cfgStore.systemWideMode, false);
            assert.ok(cmds.some(function (c) { return c.indexOf('--restore-system-wide') >= 0; }), 'Expected --restore-system-wide');
            assert.ok(cmds.some(function (c) { return c.indexOf('umount') >= 0; }), 'Expected pp-whitelist umount');
            assert.strictEqual(cmds.some(function (c) { return c.indexOf('rm -rf /tmp/vetro-spatial-bridge') >= 0; }), false, 'Disable must preserve helper.log for diagnostics');
        });
    });
});

chain = chain.then(function () {
    return runTest('v0.3.1 Phase 2b enable rolls back sidecar, pp-whitelist mount, and systemWideMode when muse-server patch is refused', function () {
        var cfgStore = { enabled: false, systemWideMode: false, listenPort: 47622, helperPort: 47623 };
        var cmds = [];
        var mockExec = function (cmd) {
            cmds.push(cmd);
            if (cmd.indexOf('AUDIO=') >= 0) {
                return Promise.resolve({ exit_code: 0, stdout: 'UNIT=inactive\nAUDIO=failed AUDIO_PID=0 AUDIO_MNT=0\nSTAGED=1\n' });
            }
            if (cmd.indexOf('--verify-system-wide') >= 0) {
                return Promise.resolve({ exit_code: 0, stdout: '{"ok":true,"isStock":true,"isPatched":false,"otaSupported":true,"musePid":26085,"firmwareId":"s95h-tizen9-0090","message":"stock-clean"}\n' });
            }
            if (cmd.indexOf('--restore-system-wide') >= 0) {
                return Promise.resolve({ exit_code: 0, stdout: '{"ok":true,"appliedPatches":0,"message":"restored-stock"}\n' });
            }
            if (cmd.indexOf('PP_JSON_BEGIN') >= 0) {
                return Promise.resolve({ exit_code: 0, stdout: 'PP_PATH=/etc/multimedia/models/plusplayer_whitelist_conf.ini\nPP_MOUNTED=0\nPP_JSON_BEGIN\n{"pp_allow_all_HTTP_apps":true}\nPP_JSON_END\n' });
            }
            return Promise.resolve({ exit_code: 0, stdout: 'OK\n' });
        };
        var plugin = createPlugin({
            dir: __dirname,
            execute: mockExec,
            probeHealth: function () {
                return Promise.resolve({
                    ok: true,
                    statusCode: 200,
                    body: {
                        ok: true,
                        systemWide: {
                            patch: { ok: false, otaBlocked: true, appliedPatches: 0, message: 'missing-runtime-symbols:open' }
                        }
                    }
                });
            },
            config: {
                get: function () { return cfgStore; },
                set: function (v) { cfgStore = v; }
            }
        });

        function callRoute(method, sub, body) {
            return new Promise(function (resolve) {
                var req = new EventEmitter();
                req.method = method;
                req.url = '/' + sub;
                var out = { code: 0, body: '' };
                var res = {
                    writableEnded: false,
                    finished: false,
                    writeHead: function (c) { out.code = c; },
                    end: function (b) { out.body = String(b || ''); res.finished = true; resolve(out); }
                };
                plugin.route(req, res, sub);
                if (body !== undefined) req.emit('data', Buffer.from(JSON.stringify(body), 'utf8'));
                req.emit('end');
            });
        }

        return callRoute('POST', 'system-wide/enable', { systemWidePpWhitelist: true }).then(function (r) {
            assert.strictEqual(r.code, 400, 'Patch refusal must return HTTP 400, got ' + r.code + ' ' + r.body);
            var parsed = JSON.parse(r.body);
            assert.strictEqual(parsed.ok, false);
            assert.ok(parsed.error.indexOf('missing-runtime-symbols:open') >= 0, 'Must surface exact patch refusal reason');
            assert.ok(parsed.patch && parsed.patch.otaBlocked === true, 'Must include patch detail');
            assert.strictEqual(cfgStore.systemWideMode, false, 'systemWideMode must roll back to false');
            assert.ok(cmds.some(function (c) { return c.indexOf('umount') >= 0; }), 'Must automatically unmount pp-whitelist on patch refusal');
            assert.ok(cmds.some(function (c) { return c.indexOf('rm -f /tmp/vetro-spatial-bridge/status.json /dev/shm/vetro_spatial_shm') >= 0; }), 'Must stop sidecar & clean /dev/shm while preserving helper.log');
        });
    });
});

chain = chain.then(function () {
    return runTest('v0.3.2 Phase 2b circuit breaker auto-disables, persists systemWideMode=false, and restores stock on crash loop', function () {
        var cfgStore = { enabled: true, systemWideMode: true, listenPort: 47622, helperPort: 47623, systemWidePatchProfile: 'mmf-only' };
        var cmds = [];
        var mockExec = function (cmd) {
            cmds.push(cmd);
            if (cmd.indexOf('AUDIO=') >= 0) {
                return Promise.resolve({
                    exit_code: 0,
                    stdout: 'UNIT=inactive\nAUDIO=inactive AUDIO_PID=0 AUDIO_MNT=0\nSTAGED=1\n{"state":"circuit-breaker-tripped","circuitBreakerTripped":true,"circuitBreakerReason":"muse-server-crash-loop(2 restarts within 120s)"}\n'
                });
            }
            if (cmd.indexOf('--restore-system-wide') >= 0) {
                return Promise.resolve({ exit_code: 0, stdout: '{"ok":true,"appliedPatches":7,"message":"restored-stock"}\n' });
            }
            if (cmd.indexOf('PP_JSON_BEGIN') >= 0) {
                return Promise.resolve({ exit_code: 0, stdout: 'PP_PATH=/etc/multimedia/models/plusplayer_whitelist_conf.ini\nPP_MOUNTED=0\nPP_JSON_BEGIN\n{"pp_allow_all_HTTP_apps":true}\nPP_JSON_END\n' });
            }
            return Promise.resolve({ exit_code: 0, stdout: 'OK\n' });
        };
        var plugin = createPlugin({
            dir: __dirname,
            execute: mockExec,
            config: {
                get: function () { return cfgStore; },
                set: function (v) { cfgStore = v; }
            }
        });

        return new Promise(function (resolve) {
            var req = new EventEmitter();
            req.method = 'GET';
            req.url = '/status';
            var out = { code: 0, body: '' };
            var res = {
                writableEnded: false,
                finished: false,
                writeHead: function (c) { out.code = c; },
                end: function (b) { out.body = String(b || ''); res.finished = true; resolve(out); }
            };
            plugin.route(req, res, 'status');
        }).then(function (r) {
            assert.strictEqual(r.code, 200);
            var st = JSON.parse(r.body);
            assert.strictEqual(cfgStore.systemWideMode, false, 'Circuit breaker MUST persist systemWideMode=false');
            assert.strictEqual(st.systemWideMode, false, 'Status must reflect auto-disabled systemWideMode=false');
            assert.ok(st.circuitBreaker && st.circuitBreaker.tripped === true, 'Status must expose circuitBreaker.tripped=true');
            assert.ok(cmds.some(function (c) { return c.indexOf('--restore-system-wide') >= 0; }), 'Must restore stock on circuit breaker trip');
            assert.ok(cmds.some(function (c) { return c.indexOf('umount') >= 0; }), 'Must unmount pp-whitelist on circuit breaker trip');
        });
    });
});

chain = chain.then(function () {
    return runTest('Krok 2 DTS:X + TrueHD OAMD: VetroDcaXll staging, enableDtsXObjects opt-in toggle, and spatialMode telemetry', function () {
        // 1. config.js defaults enableDtsXObjects=false (opt-in) and preserves true
        assert.strictEqual(configLib.normalize({}).enableDtsXObjects, false, 'enableDtsXObjects must default to false');
        assert.strictEqual(configLib.normalize({ enableDtsXObjects: true }).enableDtsXObjects, true, 'enableDtsXObjects=true must persist');

        // 2. ui.js renders spatialMode telemetry chip and D0-D4 opt-in checkbox
        var html = ui.renderPage('0.3.5-beta.1');
        assert.ok(html.indexOf('id="stSpatialMode"') >= 0, 'UI must render stSpatialMode telemetry chip');
        assert.ok(html.indexOf('id="cfgDtsXObjects"') >= 0, 'UI must render opt-in D0-D4 checkbox');
        assert.ok(html.indexOf('dtsx-xllx-714') >= 0 && html.indexOf('dtsx-mda-obj') >= 0 && html.indexOf('truehd-oamd') >= 0,
            'UI script must recognize dtsx-xllx-714, dtsx-mda-obj, and truehd-oamd modes');

        // 3. helper-manager.js stages BOTH spatial-bridge.dll & VetroDcaXll.dll and forwards --dtsx-objects only when opted in
        var cmds = [];
        var hm = helperLib.createHelperManager({
            pluginDir: __dirname,
            execute: function (cmd) {
                cmds.push(cmd);
                if (cmd.indexOf('EXTRACTED_BYTES=') >= 0) {
                    return Promise.resolve({ exit_code: 0, stdout: 'EXTRACTED_BYTES=400000 XLL_BYTES=46000\n' });
                }
                return Promise.resolve({ exit_code: 0, stdout: 'OK\n' });
            },
            probeHealth: (function () {
                var calls = 0;
                return function () {
                    calls++;
                    return Promise.resolve({ ok: calls > 1, statusCode: 200, body: { ok: true } });
                };
            })()
        });

        return hm.extractBinary(true).then(function () {
            assert.ok(cmds.some(function (c) { return c.indexOf('VetroDcaXll.dll.gz.b64') >= 0 && c.indexOf('/tmp/vetro-spatial-bridge/VetroDcaXll.dll') >= 0; }),
                'extractBinary must stage VetroDcaXll.dll alongside spatial-bridge.dll');
            cmds = [];
            return hm.ensureServerRunning({ helperPort: 47623, enableDtsXObjects: true });
        }).then(function () {
            assert.ok(cmds.some(function (c) { return c.indexOf('--dtsx-objects') >= 0 && c.indexOf('/tmp/vetro-spatial-bridge/VetroDcaXll.dll') >= 0; }),
                'ensureServerRunning must verify VetroDcaXll.dll & pass --dtsx-objects when enabled');
        });
    });
});

chain = chain.then(function () {
    return runTest('DTS 7.1 + Phase 2c (V5a/V5b/V1+V9/V6): plain71Mode UI/CLI forwarding, direct warning, Phase 2c/2b profiles & FFmpeg 9.0.1 7.1.0 fMP4 check', function () {
        // 1. UI exposes layoutMode (auto-714 / dual-512-stereo), plain71Mode (native-710-iamf Smart Auto / force-710-iamf / diffuse-height / purist-510), direct warning, ALSA WM chip, and Phase 2c (3 MMF + 3 FFmpeg demuxer) + Phase 2b fallback profiles
        var html = ui.renderPage('0.5.0-beta.3');
        assert.ok(html.indexOf('id="cfgLayoutMode"') >= 0, 'UI must render cfgLayoutMode selector');
        assert.ok(html.indexOf('value="auto-714"') >= 0 && html.indexOf('value="dual-512-stereo"') >= 0,
            'UI must expose auto-714 and dual-512-stereo layoutMode options');
        assert.ok(html.indexOf('id="cfgPlain71"') >= 0, 'UI must render cfgPlain71 selector');
        assert.ok(html.indexOf('value="diffuse-height"') >= 0 && html.indexOf('value="purist-510"') >= 0 && html.indexOf('value="native-710-iamf"') >= 0 && html.indexOf('value="force-710-iamf"') >= 0,
            'UI must expose diffuse-height, purist-510, native-710-iamf, and force-710-iamf options');
        assert.ok(html.indexOf('NOT recommended for 7.1') >= 0, 'UI must clearly warn that direct mode is NOT recommended for 7.1');
        assert.ok(html.indexOf('value="phase2c"') >= 0 && html.indexOf('value="full"') >= 0 && html.indexOf('3 MMF + 3 FFmpeg demuxer') >= 0,
            'UI must offer Phase 2c (3 MMF + 3 FFmpeg demuxer) default and Phase 2b full fallback');
        assert.ok(html.indexOf('id="stAlsaWm"') >= 0, 'UI must render ALSA Watermark Guard status chip');

        // 2. helper-manager.js forwards --layout-mode, --plain71-mode and --system-wide-profile phase2c / full cleanly
        var cmds = [];
        var hm = helperLib.createHelperManager({
            pluginDir: __dirname,
            execute: function (cmd) {
                cmds.push(cmd);
                if (cmd.indexOf('EXTRACTED_BYTES=') >= 0) {
                    return Promise.resolve({ exit_code: 0, stdout: 'EXTRACTED_BYTES=440000 XLL_BYTES=46000\n' });
                }
                return Promise.resolve({ exit_code: 0, stdout: 'UNIT_STOPPED=inactive\n' });
            },
            probeHealth: function () {
                return Promise.resolve({ ok: true, statusCode: 200, body: { ok: true } });
            }
        });

        return hm.startSystemWideHelper({ helperPort: 47623, layoutMode: 'auto-714', upmixMode: 'diffuse-height', plain71Mode: 'native-710-iamf', systemWidePatchProfile: 'phase2c' }).then(function () {
            assert.ok(cmds.some(function (c) {
                return c.indexOf('--layout-mode auto-714') >= 0 &&
                    c.indexOf('--upmix diffuse-height') >= 0 &&
                    c.indexOf('--plain71-mode native-710-iamf') >= 0 &&
                    c.indexOf('--system-wide-profile phase2c') >= 0;
            }), 'startSystemWideHelper must pass --layout-mode, --upmix, --plain71-mode, and --system-wide-profile phase2c');
            cmds = [];
            return hm.startSystemWideHelper({ helperPort: 47623, layoutMode: 'dual-512-stereo', systemWidePatchProfile: 'full', plain71Mode: 'force-710-iamf' });
        }).then(function () {
            assert.ok(cmds.some(function (c) {
                return c.indexOf('--layout-mode dual-512-stereo') >= 0 &&
                    c.indexOf('--plain71-mode force-710-iamf') >= 0 &&
                    c.indexOf('--system-wide-profile full') >= 0;
            }), 'startSystemWideHelper must support dual-512-stereo, Phase 2b full fallback profile & force-710-iamf');

            // 3. FFmpeg 9.0.1 verification of C# --generate-test-710 (7.1.0) AND --generate-test-714 (full 7.1.4!)
            var dotnetBin = process.env.DOTNET_BIN || (process.env.USERPROFILE ? path.join(process.env.USERPROFILE, '.dotnet', 'dotnet.exe') : 'dotnet');
            var dllPath = path.join(__dirname, 'helper', 'bin', 'Release', 'netcoreapp3.1', 'spatial-bridge.dll');
            if (fs.existsSync(dllPath)) {
                var tmp710 = path.join(os.tmpdir(), 'vsb_test_710_' + Date.now() + '.mp4');
                var tmp714 = path.join(os.tmpdir(), 'vsb_test_714_' + Date.now() + '.mp4');
                try {
                    var g = childProcess.spawnSync(dotnetBin, [dllPath, '--generate-test-710', tmp710, '--duration', '2', '--offline-stub'], { encoding: 'utf8' });
                    assert.strictEqual(g.status, 0, '--generate-test-710 failed: ' + (g.stderr || g.stdout));
                    var gj = JSON.parse(String(g.stdout || '').trim());
                    assert.strictEqual(gj.ok, true, '7.1.0 fMP4 validation must pass');
                    assert.strictEqual(gj.layout, '7.1.0', 'Must report layout 7.1.0');
                    assert.deepStrictEqual(gj.mixSoundSystems, [0, 8], '7.1.0 mixSoundSystems must be [0, 8]');

                    var g714 = childProcess.spawnSync(dotnetBin, [dllPath, '--generate-test-714', tmp714, '--duration', '2', '--offline-stub'], { encoding: 'utf8' });
                    assert.strictEqual(g714.status, 0, '--generate-test-714 failed: ' + (g714.stderr || g714.stdout));
                    var gj714 = JSON.parse(String(g714.stdout || '').trim());
                    assert.strictEqual(gj714.ok, true, '7.1.4 fMP4 validation must pass');
                    assert.strictEqual(gj714.layout, '7.1.4', 'Must report layout 7.1.4');
                    assert.deepStrictEqual(gj714.mixSoundSystems, [0, 2, 9], '7.1.4 mixSoundSystems must be [0, 2, 9]');

                    var fp = childProcess.spawnSync('ffprobe', ['-hide_banner', '-v', 'error', '-show_stream_groups', '-show_streams', tmp710], { encoding: 'utf8' });
                    if (!fp.error) {
                        assert.strictEqual(fp.status, 0, 'ffprobe 7.1.0 fMP4 failed: ' + fp.stderr);
                        assert.ok(fp.stdout.indexOf('7.1') >= 0 && fp.stdout.indexOf('IAMF') >= 0, 'ffprobe must recognize IAMF 7.1 stream group');
                        var fd = childProcess.spawnSync('ffmpeg', ['-hide_banner', '-v', 'error', '-i', tmp710, '-f', 'null', '-'], { encoding: 'utf8' });
                        assert.strictEqual(fd.status, 0, 'ffmpeg decode 7.1.0 fMP4 failed: ' + fd.stderr);
                        assert.strictEqual(String(fd.stderr || '').trim(), '', 'ffmpeg decode 7.1.0 must have 0 errors');

                        var fp714 = childProcess.spawnSync('ffprobe', ['-hide_banner', '-v', 'error', '-show_stream_groups', '-show_streams', tmp714], { encoding: 'utf8' });
                        assert.strictEqual(fp714.status, 0, 'ffprobe 7.1.4 fMP4 failed: ' + fp714.stderr);
                        assert.ok(fp714.stdout.indexOf('7.1.4') >= 0 && fp714.stdout.indexOf('TFL+TFR+TBL+TBR') >= 0, 'ffprobe must recognize IAMF 7.1.4 (TFL+TFR+TBL+TBR)');
                        var fd714 = childProcess.spawnSync('ffmpeg', ['-hide_banner', '-v', 'error', '-i', tmp714, '-f', 'null', '-'], { encoding: 'utf8' });
                        assert.strictEqual(fd714.status, 0, 'ffmpeg decode 7.1.4 fMP4 failed: ' + fd714.stderr);
                        assert.strictEqual(String(fd714.stderr || '').trim(), '', 'ffmpeg decode 7.1.4 must have 0 errors');
                    }
                } finally {
                    try { if (fs.existsSync(tmp710)) fs.unlinkSync(tmp710); } catch (e) {}
                    try { if (fs.existsSync(tmp714)) fs.unlinkSync(tmp714); } catch (e) {}
                }
            }
        });
    });
});

chain.then(function () {
    console.log('NODE TESTS DONE: passed=' + passed + ' failed=' + failed);
    if (failed > 0) process.exit(1);
});
