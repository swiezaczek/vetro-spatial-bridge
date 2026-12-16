'use strict';

var fs = require('fs');
var path = require('path');
var http = require('http');
var configLib = require('./config.js');

var WORK_DIR = '/tmp/vetro-spatial-bridge';
var DLL_PATH = WORK_DIR + '/spatial-bridge.dll';
var RUNTIME_CFG_PATH = WORK_DIR + '/spatial-bridge.runtimeconfig.json';
var STATUS_PATH = WORK_DIR + '/status.json';
var UNIT_NAME = 'vetro-spatial-bridge';
var DOTNET_BIN = '/usr/bin/dotnet';

function toBuf(str, enc) {
    if (typeof Buffer.from === 'function') {
        try { return Buffer.from(str, enc); } catch (e) {}
    }
    return new Buffer(str, enc);
}

var RUNTIME_CONFIG_JSON = '{\n' +
    '  "runtimeOptions": {\n' +
    '    "tfm": "netcoreapp3.1",\n' +
    '    "rollForward": "Major",\n' +
    '    "framework": {\n' +
    '      "name": "Microsoft.NETCore.App",\n' +
    '      "version": "3.1.0"\n' +
    '    },\n' +
    '    "configProperties": {\n' +
    '      "System.Globalization.Invariant": true,\n' +
    '      "System.GC.Concurrent": false,\n' +
    '      "System.GC.ConserveMemory": 9,\n' +
    '      "System.Runtime.TieredCompilation": false,\n' +
    '      "System.Reflection.Metadata.MetadataUpdater.IsSupported": false,\n' +
    '      "System.Resources.UseSystemResourceKeys": true\n' +
    '    }\n' +
    '  }\n' +
    '}\n';

// Backslash-free POSIX single-quoting (safe under SamsungTvRootAgent which doubles backslashes)
function shellQuote(s) {
    return "'" + String(s || '').replace(/'/g, "'\"'\"'") + "'";
}

function parseJsonLine(stdout) {
    var lines = String(stdout || '').split(/\r?\n/);
    for (var i = lines.length - 1; i >= 0; i--) {
        var line = lines[i].replace(/^\s+|\s+$/g, '');
        if (line.charAt(0) === '{' && line.charAt(line.length - 1) === '}') {
            try { return JSON.parse(line); } catch (e) {}
        }
    }
    return null;
}

function buildStopUnitCommand() {
    var unit = UNIT_NAME + '.service';
    return 'u=' + unit + '; ' +
        'st=$(systemctl is-active $u 2>/dev/null || echo inactive); ' +
        'case "$st" in active*|activating*|reloading*) systemctl stop --no-block $u >/dev/null 2>&1 || true ;; esac; ' +
        'i=0; while [ $i -lt 25 ]; do ' +
        'st=$(systemctl is-active $u 2>/dev/null || echo inactive); ' +
        'case "$st" in inactive*|failed*|unknown*|"") break ;; esac; ' +
        '(sleep 0.2 2>/dev/null || sleep 1); i=$((i+1)); done; ' +
        'systemctl reset-failed $u >/dev/null 2>&1 || true; ' +
        'rm -rf ' + WORK_DIR + '; ' +
        'echo "UNIT_STOPPED=$st"';
}

function probeHelperHealth(port, timeoutMs) {
    return new Promise(function (resolve) {
        var done = false;
        var req = http.request({
            hostname: '127.0.0.1',
            port: port,
            path: '/internal/health',
            method: 'GET'
        }, function (res) {
            var chunks = [];
            res.on('data', function (c) { chunks.push(c); });
            res.on('end', function () {
                if (done) return;
                done = true;
                var raw = Buffer.concat(chunks).toString('utf8');
                var parsed = null;
                try { parsed = JSON.parse(raw); } catch (e) {}
                resolve({ ok: res.statusCode === 200, statusCode: res.statusCode, body: parsed });
            });
        });
        req.on('error', function () {
            if (done) return;
            done = true;
            resolve({ ok: false });
        });
        req.setTimeout(timeoutMs || 800, function () {
            if (done) return;
            done = true;
            try { req.abort(); } catch (e) {}
            resolve({ ok: false, timedOut: true });
        });
        req.end();
    });
}

function delayMs(ms) {
    return new Promise(function (resolve) { setTimeout(resolve, ms); });
}

function createHelperManager(opts) {
    opts = opts || {};
    var pluginDir = opts.pluginDir || __dirname;
    var execFn = opts.execute;
    var healthFn = typeof opts.probeHealth === 'function' ? opts.probeHealth : probeHelperHealth;
    var log = typeof opts.log === 'function' ? opts.log : function () {};
    var startInFlight = null;

    function ensureExec() {
        if (typeof execFn !== 'function') {
            return Promise.reject(new Error('exec permission unavailable'));
        }
        return Promise.resolve();
    }

    function execChecked(cmd, timeoutMs, label) {
        return ensureExec().then(function () {
            return execFn(cmd, timeoutMs);
        }).then(function (r) {
            if (r && r.timed_out) {
                throw new Error((label || 'exec') + ' timed out');
            }
            if (r && typeof r.exit_code === 'number' && r.exit_code !== 0) {
                var detail = String(r.stderr || r.stdout || '').replace(/\s+/g, ' ').trim();
                throw new Error((label || 'exec') + ' failed (rc=' + r.exit_code + ')' + (detail ? ': ' + detail.slice(0, 180) : ''));
            }
            return r;
        });
    }

    function extractBinary() {
        return ensureExec().then(function () {
            var b64Path = path.join(pluginDir, 'spatial-bridge.dll.gz.b64');
            if (!fs.existsSync(b64Path)) {
                throw new Error('Missing helper asset: ' + b64Path);
            }
            var rtB64 = toBuf(RUNTIME_CONFIG_JSON, 'utf8').toString('base64');
            var cmd = 'set -e; mkdir -p ' + WORK_DIR + '; chmod 0755 ' + WORK_DIR + '; ' +
                'chsmack -a "_" ' + WORK_DIR + ' >/dev/null 2>&1 || true; ' +
                'printf %s ' + shellQuote(rtB64) + ' | base64 -d > ' + RUNTIME_CFG_PATH + '.tmp; ' +
                'chsmack -a "_" ' + RUNTIME_CFG_PATH + '.tmp >/dev/null 2>&1 || true; ' +
                'mv -f ' + RUNTIME_CFG_PATH + '.tmp ' + RUNTIME_CFG_PATH + '; ' +
                'base64 -d < ' + shellQuote(b64Path) + ' | gzip -dc > ' + DLL_PATH + '.tmp; ' +
                'chmod 0644 ' + DLL_PATH + '.tmp; ' +
                'chsmack -a "_" ' + DLL_PATH + '.tmp >/dev/null 2>&1 || true; ' +
                'mv -f ' + DLL_PATH + '.tmp ' + DLL_PATH + '; ' +
                'echo "EXTRACTED_BYTES=$(wc -c < ' + DLL_PATH + ')"';
            return execChecked(cmd, 15000, 'extractBinary').then(function (r) {
                log('helper staged in RAM tmpfs: ' + String((r && r.stdout) || '').replace(/\s+/g, ' ').trim());
                return true;
            });
        });
    }

    function runOneShot(cliArgs, timeoutMs, label) {
        return ensureExec().then(function () {
            var argList = [];
            for (var i = 0; i < cliArgs.length; i++) {
                var a = String(cliArgs[i]);
                argList.push(/^[A-Za-z0-9_./:=+-]+$/.test(a) ? a : shellQuote(a));
            }
            var runCmd = 'DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 ' +
                DOTNET_BIN + ' ' + DLL_PATH + ' ' + argList.join(' ');
            var checkCmd = 'if [ -f ' + DLL_PATH + ' ] && [ -f ' + RUNTIME_CFG_PATH + ' ]; then ' +
                runCmd + '; else echo \'{"ok":false,"error":"helper-not-staged"}\'; fi';
            return execFn(checkCmd, timeoutMs || 15000).then(function (r) {
                var parsed = parseJsonLine(r && r.stdout);
                if (parsed && parsed.error === 'helper-not-staged') {
                    return extractBinary().then(function () {
                        return execFn(runCmd, timeoutMs || 15000);
                    }).then(function (r2) {
                        var parsed2 = parseJsonLine(r2 && r2.stdout);
                        if (!parsed2) {
                            throw new Error((label || 'oneShot') + ': unparseable reply: ' + String((r2 && (r2.stderr || r2.stdout)) || '').slice(0, 160));
                        }
                        return parsed2;
                    });
                }
                if (!parsed) {
                    throw new Error((label || 'oneShot') + ': unparseable reply: ' + String((r && (r.stderr || r.stdout)) || '').slice(0, 160));
                }
                return parsed;
            });
        });
    }

    function runPreflight() {
        return runOneShot(['--preflight'], 12000, 'preflight');
    }

    function runSelfTest(cfg) {
        var norm = configLib.normalize(cfg);
        return runOneShot([
            '--self-test',
            '--bitrate', String(norm.bitrateKbps),
            '--video', norm.includeTestVideo ? '1' : '0'
        ], 15000, 'selfTest');
    }

    function readStatus() {
        return ensureExec().then(function () {
            var cmd = 'u=$(systemctl is-active ' + UNIT_NAME + '.service 2>/dev/null || echo inactive); echo "UNIT=${u:-inactive}"; ' +
                'a=$(systemctl is-active vetro-audio-bridge.service 2>/dev/null || echo inactive); echo "AUDIO=${a:-inactive}"; ' +
                'if [ -f ' + STATUS_PATH + ' ]; then cat ' + STATUS_PATH + '; fi';
            return execFn(cmd, 4000).then(function (r) {
                var out = String((r && r.stdout) || '');
                var mUnit = /UNIT=([^\r\n]+)/.exec(out);
                var mAudio = /AUDIO=([^\r\n]+)/.exec(out);
                return {
                    unitState: mUnit ? mUnit[1].replace(/^\s+|\s+$/g, '') : 'inactive',
                    audioBridgeState: mAudio ? mAudio[1].replace(/^\s+|\s+$/g, '') : 'inactive',
                    helper: parseJsonLine(out)
                };
            });
        });
    }

    function stopHelper() {
        return ensureExec().then(function () {
            return execChecked(buildStopUnitCommand(), 8000, 'stopHelper').then(function (r) {
                log('helper stopped & tmpfs cleaned');
                return { ok: true, output: String((r && r.stdout) || '').trim() };
            });
        });
    }

    function waitForHealthy(port, deadlineMs) {
        var start = Date.now();
        function attempt() {
            return healthFn(port, 600).then(function (h) {
                if (h && h.ok) return h;
                if (Date.now() - start >= deadlineMs) {
                    throw new Error('on-demand helper did not become ready on 127.0.0.1:' + port + ' within ' + deadlineMs + 'ms');
                }
                return delayMs(150).then(attempt);
            });
        }
        return attempt();
    }

    function ensureServerRunning(cfg) {
        var norm = configLib.normalize(cfg);
        return healthFn(norm.helperPort, 500).then(function (h) {
            if (h && h.ok) return h;
            if (startInFlight) return startInFlight;

            startInFlight = extractBinary().then(function () {
                var args = [
                    'systemd-run',
                    '--unit=' + UNIT_NAME,
                    '-p', 'TimeoutStopSec=6s',
                    '-p', 'Environment=DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0',
                    '-p', 'StandardOutput=null',
                    '-p', 'StandardError=null',
                    DOTNET_BIN, DLL_PATH,
                    '--serve',
                    '--host', '127.0.0.1',
                    '--port', String(norm.helperPort),
                    '--idle-timeout-sec', String(norm.idleTimeoutSec),
                    '--bitrate', String(norm.bitrateKbps),
                    '--test-duration', String(norm.testDurationSec),
                    '--video', norm.includeTestVideo ? '1' : '0',
                    '--upmix', norm.upmixMode,
                    '--status-file', STATUS_PATH
                ];
                var parts = [];
                for (var i = 0; i < args.length; i++) {
                    var a = String(args[i]);
                    parts.push(/^[A-Za-z0-9_./:=+-]+$/.test(a) ? a : shellQuote(a));
                }
                var cmd = 'systemctl reset-failed ' + UNIT_NAME + '.service >/dev/null 2>&1 || true; ' + parts.join(' ');
                return execChecked(cmd, 12000, 'startOnDemandHelper').catch(function (err) {
                    var msg = String(err && err.message || err);
                    if (!/already exists|unitexists|file exists/i.test(msg)) throw err;
                    // Unit may already be starting or lingering; re-check health or stop and retry once
                    return healthFn(norm.helperPort, 500).then(function (h2) {
                        if (h2 && h2.ok) return { alreadyRunning: true };
                        return stopHelper().then(function () {
                            return extractBinary();
                        }).then(function () {
                            return execChecked(cmd, 12000, 'startOnDemandHelperRetry');
                        });
                    });
                });
            }).then(function () {
                log('on-demand helper started on 127.0.0.1:' + norm.helperPort + ' (idle exit ' + norm.idleTimeoutSec + 's)');
                return waitForHealthy(norm.helperPort, 6000);
            }).then(function (hReady) {
                startInFlight = null;
                return hReady;
            }, function (err) {
                startInFlight = null;
                throw err;
            });

            return startInFlight;
        });
    }

    return {
        WORK_DIR: WORK_DIR,
        DLL_PATH: DLL_PATH,
        STATUS_PATH: STATUS_PATH,
        UNIT_NAME: UNIT_NAME,
        extractBinary: extractBinary,
        runPreflight: runPreflight,
        runSelfTest: runSelfTest,
        readStatus: readStatus,
        stopHelper: stopHelper,
        ensureServerRunning: ensureServerRunning
    };
}

module.exports = {
    WORK_DIR: WORK_DIR,
    DLL_PATH: DLL_PATH,
    STATUS_PATH: STATUS_PATH,
    UNIT_NAME: UNIT_NAME,
    RUNTIME_CONFIG_JSON: RUNTIME_CONFIG_JSON,
    shellQuote: shellQuote,
    parseJsonLine: parseJsonLine,
    buildStopUnitCommand: buildStopUnitCommand,
    probeHelperHealth: probeHelperHealth,
    createHelperManager: createHelperManager
};
