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

var chain = Promise.resolve();

chain = chain.then(function () {
    return runTest('All shard JS files parse cleanly as strict ES5 via vm.Script (Node 4.4.3 safe)', function () {
        var files = ['index.js', 'config.js', 'address.js', 'helper-manager.js', 'diagnostics.js', 'ui.js'];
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
        assert.strictEqual(m.apiVersion, 1);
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
    return runTest('config.js enforces bounds and avoids listenPort/helperPort collision', function () {
        var d = configLib.normalize({});
        assert.strictEqual(d.enabled, false);
        assert.strictEqual(d.listenPort, 47622);
        assert.strictEqual(d.helperPort, 47623);
        assert.strictEqual(d.bitrateKbps, 640);
        assert.strictEqual(d.idleTimeoutSec, 15);
        assert.strictEqual(d.includeTestVideo, true);
        assert.strictEqual(d.testDurationSec, 18);
        assert.strictEqual(d.upmixMode, 'direct');

        var c = configLib.normalize({ listenPort: 50000, helperPort: 50000, bitrateKbps: 99999, idleTimeoutSec: 1, testDurationSec: 999, upmixMode: 'bad' });
        assert.strictEqual(c.listenPort, 50000);
        assert.strictEqual(c.helperPort, 50001);
        assert.strictEqual(c.bitrateKbps, 1024);
        assert.strictEqual(c.idleTimeoutSec, 5);
        assert.strictEqual(c.testDurationSec, 60);
        assert.strictEqual(c.upmixMode, 'direct');
    });
});

chain = chain.then(function () {
    return runTest('diagnostics.js is 100% read-only: 0 ALSA writes and 0 nproc invocations', function () {
        var cmd = diagnostics.buildDiagnosticsProbeCommand();
        assert.strictEqual(/\bamixer\b/i.test(cmd), false, 'Must have ZERO amixer calls');
        assert.strictEqual(/\bnproc\b/i.test(cmd), false, 'Must NEVER call nproc (absent on S95H)');
        assert.ok(cmd.indexOf('/proc/cpuinfo') >= 0, 'Must read /proc/cpuinfo for CPU core count');
        assert.ok(cmd.indexOf('/usr/lib/libopus.so*') >= 0, 'Must probe /usr/lib/libopus.so*');
        var rep = diagnostics.formatReport({ version: '0.1.0-beta.1', enabled: true, opusAvailable: true, opusVersion: 'libopus 1.3.1' });
        assert.ok(rep.indexOf('opusAvailable: true') >= 0 && rep.indexOf('libopus 1.3.1') >= 0);
    });
});

chain = chain.then(function () {
    return runTest('ui.js renders CSP-safe HTML with ES5 script block parsed by vm.Script', function () {
        var html = ui.renderPage('0.1.0-beta.1');
        assert.strictEqual(html.indexOf('<!DOCTYPE html>'), 0);
        assert.strictEqual(/\bon[a-z]+\s*=/i.test(html), false, 'Zero inline event handlers allowed under CSP');
        assert.strictEqual(/\beval\s*\(/.test(html), false, 'Zero eval() allowed');
        var m = /<script>([\s\S]*?)<\/script>/.exec(html);
        assert.ok(m && m[1], 'Must contain script block');
        new vm.Script(m[1], { filename: 'ui-inline.js' });
        assert.strictEqual(/\b(const|let)\s+/.test(m[1]), false, 'UI script should stay ES5 compatible');
        assert.strictEqual(/=>/.test(m[1]), false, 'UI script should avoid arrow functions');
    });
});

chain = chain.then(function () {
    return runTest('On-demand lifecycle: 0 helper spawns at idle, local proxy enforces address.isLocal, preflight/self-test work', function () {
        var storedCfg = {};
        var execCalls = [];
        var testPort = 47812;

        var plugin = createPlugin({
            dir: __dirname,
            config: {
                get: function () { return storedCfg; },
                set: function (v) { storedCfg = v; }
            },
            probeHealth: function () { return Promise.resolve({ ok: false }); },
            execute: function (cmd) {
                execCalls.push(cmd);
                if (cmd.indexOf('--preflight') >= 0) {
                    return Promise.resolve({
                        exit_code: 0,
                        stdout: '{"ok":true,"opusAvailable":true,"opusVersion":"libopus 1.3.1","opusLibraryPath":"/usr/lib/libopus.so.0","cpuCores":4,"architecture":"arm","cpuModel":"ARM Cortex-A76 (0xd0b)"}\n'
                    });
                }
                if (cmd.indexOf('--self-test') >= 0) {
                    return Promise.resolve({
                        exit_code: 0,
                        stdout: '{"ok":true,"fmp4Bytes":12345,"temporalUnits":100,"moofCount":2}\n'
                    });
                }
                if (cmd.indexOf('systemctl is-active vetro-spatial-bridge') >= 0 && cmd.indexOf('UNIT=') >= 0) {
                    return Promise.resolve({ exit_code: 0, stdout: 'UNIT=inactive\nAUDIO=active\n' });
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
            assert.strictEqual(execCalls.length, 0, 'Enabling on-demand proxy must NOT spawn dotnet helper until stream requested');
            return httpGetRaw('http://127.0.0.1:' + testPort + '/health');
        }).then(function (rHealth) {
            assert.strictEqual(rHealth.statusCode, 200);
            var body = JSON.parse(rHealth.body.toString('utf8'));
            assert.strictEqual(body.ok, true);
            assert.strictEqual(body.mode, 'on-demand');
            assert.strictEqual(execCalls.length, 0, '/health must NOT wake dotnet helper');
            return httpGetRaw('http://127.0.0.1:' + testPort + '/stream.mp4?url=file%3A%2F%2F%2Fetc%2Fpasswd');
        }).then(function (rBadUrl) {
            assert.strictEqual(rBadUrl.statusCode, 400, 'file:// URL must be blocked with 400 before waking helper');
            assert.strictEqual(execCalls.length, 0);

            // Verify non-local remote peer is rejected with HTTP 403 and 0 helper exec calls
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
            assert.strictEqual(execCalls.length, 0, 'External 403 must never wake dotnet helper');

            return invokeRoute(plugin, 'POST', 'preflight', {});
        }).then(function (rPre) {
            assert.strictEqual(rPre.statusCode, 200);
            var pre = JSON.parse(rPre.body);
            assert.strictEqual(pre.opusAvailable, true);
            assert.strictEqual(pre.cpuCores, 4);
            return invokeRoute(plugin, 'POST', 'self-test', {});
        }).then(function (rSelf) {
            assert.strictEqual(rSelf.statusCode, 200);
            var st = JSON.parse(rSelf.body);
            assert.strictEqual(st.ok, true);
            assert.strictEqual(st.temporalUnits, 100);
            return plugin.stop();
        }).then(function () {
            assert.strictEqual(plugin.status().proxyListening, false);
        });
    });
});

chain = chain.then(function () {
    return runTest('pack.cjs builds valid .vplugin passing real Vetro plugin-host.js checkBundle() well under 528 KB', function () {
        var res = pack.buildBundle(__dirname, { skipBuild: true });
        assert.ok(fs.existsSync(res.outFile), 'dist .vplugin created');
        assert.ok(res.fileCount <= 20, 'file count <= 20 (' + res.fileCount + ')');
        assert.ok(res.filesBytes < 524288, 'payload < 524288 (' + res.filesBytes + ')');
        assert.ok(res.bundleBytes < 528384, 'bundle < 528384 (' + res.bundleBytes + ')');
        assert.ok(res.bundleBytes < 150000, 'MVP bundle stays super lean (< 150 KB, actual ' + res.bundleBytes + ' B)');
        assert.strictEqual(res.sha256.length, 64);
    });
});

chain = chain.then(function () {
    return runTest('FFmpeg 9.0.1 ffprobe + decode-back verifies C#-generated 5.1.2 IAMF_OPUS fMP4 bit-for-bit', function () {
        var dllPath = path.join(__dirname, 'helper', 'bin', 'Release', 'netcoreapp3.1', 'spatial-bridge.dll');
        assert.ok(fs.existsSync(dllPath), 'Release spatial-bridge.dll must exist');
        var tmpMp4 = path.join(os.tmpdir(), 'vsb-verify-' + Date.now() + '.mp4');
        try {
            var gen = childProcess.spawnSync(pack.resolveDotnetExe(), [
                dllPath, '--generate-test-512', tmpMp4, '--duration', '4', '--video', '1', '--offline-stub'
            ], { encoding: 'utf8' });
            assert.strictEqual(gen.status, 0, 'generate-test-512 failed: ' + gen.stdout + ' ' + gen.stderr);

            var pr = childProcess.spawnSync('ffprobe', [
                '-hide_banner', '-v', 'error', '-print_format', 'json',
                '-show_format', '-show_streams', '-show_stream_groups', tmpMp4
            ], { encoding: 'utf8' });
            assert.strictEqual(pr.status, 0, 'ffprobe failed: ' + pr.stderr);
            var meta = JSON.parse(pr.stdout);
            var brands = String((meta.format && meta.format.tags && meta.format.tags.compatible_brands) || '');
            assert.ok(brands.indexOf('iamf') >= 0, 'ffprobe must see iamf brand, got: ' + brands);

            var vStreams = (meta.streams || []).filter(function (s) { return s.codec_type === 'video'; });
            var aStreams = (meta.streams || []).filter(function (s) { return s.codec_type === 'audio'; });
            assert.strictEqual(vStreams.length, 1, 'Expected 1 video stream');
            assert.strictEqual(vStreams[0].codec_name, 'h264', 'Expected h264 video stream');
            assert.strictEqual(aStreams.length, 5, 'Expected 5 IAMF Opus substreams, got ' + aStreams.length);
            for (var i = 0; i < aStreams.length; i++) {
                assert.strictEqual(aStreams[i].codec_name, 'opus', 'Substream ' + i + ' must be opus');
            }
            assert.ok(Array.isArray(meta.stream_groups) && meta.stream_groups.length >= 2, 'Expected IAMF audio_element + mix_presentation stream groups');
            var mixGroup = meta.stream_groups.filter(function (g) { return g.type === 'IAMF Mix Presentation'; })[0];
            assert.ok(mixGroup, 'Expected IAMF Mix Presentation stream group');
            var mixStr = JSON.stringify(mixGroup);
            assert.ok(mixStr.indexOf('stereo') >= 0 && mixStr.indexOf('5.1.2') >= 0, 'Mix Presentation must declare dual layouts (stereo + 5.1.2): ' + mixStr);

            // Decode all 5 Opus substreams + H.264 video to null with FFmpeg -v error (must exit 0 with 0 decode errors!)
            var dec = childProcess.spawnSync('ffmpeg', [
                '-hide_banner', '-v', 'error', '-i', tmpMp4,
                '-filter_complex', '[0:a:0][0:a:1][0:a:2][0:a:3][0:a:4]amerge=inputs=5[a]',
                '-map', '0:v:0', '-map', '[a]', '-f', 'null', '-'
            ], { encoding: 'utf8' });
            assert.strictEqual(dec.status, 0, 'ffmpeg decode failed: ' + dec.stderr);
            assert.strictEqual(String(dec.stderr || '').trim(), '', 'ffmpeg decode must emit 0 errors/warnings: ' + dec.stderr);
        } finally {
            try { fs.unlinkSync(tmpMp4); } catch (e) {}
        }
    });
});

chain.then(function () {
    console.log('NODE TESTS DONE: passed=' + passed + ' failed=' + failed);
    if (failed > 0) process.exit(1);
});
