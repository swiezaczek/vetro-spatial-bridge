'use strict';

var fs = require('fs');
var path = require('path');
var http = require('http');
var configLib = require('./config.js');
var ppWhitelist = require('./pp-whitelist.js');

var WORK_DIR = '/tmp/vetro-spatial-bridge';
var DLL_PATH = WORK_DIR + '/spatial-bridge.dll';
var XLL_DLL_PATH = WORK_DIR + '/VetroDcaXll.dll';
var RUNTIME_CFG_PATH = WORK_DIR + '/spatial-bridge.runtimeconfig.json';
var VERSION_PATH = WORK_DIR + '/version.txt';
var STATUS_PATH = WORK_DIR + '/status.json';
var LOG_PATH = WORK_DIR + '/helper.log';
var SHM_PATH = '/dev/shm/vetro_spatial_shm';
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

function buildStopUnitOnlyCommand() {
    var unit = UNIT_NAME + '.service';
    return 'u=' + unit + '; ' +
        'st=$(systemctl is-active $u 2>/dev/null); [ -n "$st" ] || st=inactive; ' +
        'case "$st" in active*|activating*|reloading*) systemctl stop --no-block $u >/dev/null 2>&1 || true ;; esac; ' +
        'i=0; while [ $i -lt 15 ]; do ' +
        'st=$(systemctl is-active $u 2>/dev/null); [ -n "$st" ] || st=inactive; ' +
        'case "$st" in inactive*|failed*|unknown*|"") break ;; esac; ' +
        '(sleep 0.1 2>/dev/null || sleep 1); i=$((i+1)); done; ' +
        'systemctl reset-failed $u >/dev/null 2>&1 || true; ' +
        'echo "UNIT_STOPPED=$st"';
}

function buildStopUnitCommand() {
    return buildStopUnitOnlyCommand() + '; rm -rf ' + WORK_DIR;
}

// Normalizes stale systemd "failed" state for vetro-audio-bridge when 0 MainPID & 0 mounts exist
function normalizeCoexistenceState(rawState, mainPid, mountCount) {
    var st = String(rawState || 'inactive').replace(/^\s+|\s+$/g, '') || 'inactive';
    var pid = parseInt(mainPid, 10) || 0;
    var mnt = parseInt(mountCount, 10) || 0;
    if (st === 'failed' && pid <= 0 && mnt <= 0) {
        return 'inactive';
    }
    return st;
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
        req.setTimeout(timeoutMs || 300, function () {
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
    var expectedVersion = String(opts.version || '0.4.0-beta.1');
    var execFn = opts.execute;
    var healthFn = typeof opts.probeHealth === 'function' ? opts.probeHealth : probeHelperHealth;
    var log = typeof opts.log === 'function' ? opts.log : function () {};
    var startInFlight = null;
    var stagingInFlight = null;
    var stagedReady = false;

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

    function extractBinary(force) {
        if (!force && stagedReady) {
            return Promise.resolve(true);
        }
        if (stagingInFlight) {
            return stagingInFlight;
        }
        stagingInFlight = ensureExec().then(function () {
            var b64Path = path.join(pluginDir, 'spatial-bridge.dll.gz.b64');
            if (!fs.existsSync(b64Path)) {
                throw new Error('Missing helper asset: ' + b64Path);
            }
            var xllB64Path = path.join(pluginDir, 'VetroDcaXll.dll.gz.b64');
            if (!fs.existsSync(xllB64Path)) {
                throw new Error('Missing LGPL-2.1 DTS:X asset: ' + xllB64Path);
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
                'base64 -d < ' + shellQuote(xllB64Path) + ' | gzip -dc > ' + XLL_DLL_PATH + '.tmp; ' +
                'chmod 0644 ' + XLL_DLL_PATH + '.tmp; ' +
                'chsmack -a "_" ' + XLL_DLL_PATH + '.tmp >/dev/null 2>&1 || true; ' +
                'mv -f ' + XLL_DLL_PATH + '.tmp ' + XLL_DLL_PATH + '; ' +
                'printf %s ' + shellQuote(expectedVersion) + ' > ' + VERSION_PATH + '; ' +
                'echo "EXTRACTED_BYTES=$(wc -c < ' + DLL_PATH + ') XLL_BYTES=$(wc -c < ' + XLL_DLL_PATH + ')"';
            return execChecked(cmd, 15000, 'extractBinary').then(function (r) {
                stagedReady = true;
                stagingInFlight = null;
                log('helper staged in RAM tmpfs: ' + String((r && r.stdout) || '').replace(/\s+/g, ' ').trim());
                return true;
            });
        }).catch(function (err) {
            stagingInFlight = null;
            stagedReady = false;
            throw err;
        });
        return stagingInFlight;
    }

    // Pre-stages the DLL in RAM tmpfs (0 processes, 0% CPU, 0 .NET RAM at idle) so first stream starts fast
    function stageBinaryInBackground() {
        if (typeof execFn !== 'function') return Promise.resolve(false);
        return extractBinary(false).catch(function (err) {
            log('background pre-stage skipped: ' + String(err && err.message || err));
            return false;
        });
    }

    function runOneShot(cliArgs, timeoutMs, label) {
        return ensureExec().then(function () {
            var argList = [];
            for (var i = 0; i < cliArgs.length; i++) {
                var a = String(cliArgs[i]);
                argList.push(/^[A-Za-z0-9_./:=+-]+$/.test(a) ? a : shellQuote(a));
            }
            var runCmd = 'DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 DOTNET_TieredCompilation=0 COMPlus_TieredCompilation=0 ' +
                DOTNET_BIN + ' ' + DLL_PATH + ' ' + argList.join(' ');
            var checkCmd = 'if [ -f ' + DLL_PATH + ' ] && [ -f ' + XLL_DLL_PATH + ' ] && [ -f ' + RUNTIME_CFG_PATH + ' ]; then ' +
                runCmd + '; else echo \'{"ok":false,"error":"helper-not-staged"}\'; fi';
            return execFn(checkCmd, timeoutMs || 15000).then(function (r) {
                var parsed = parseJsonLine(r && r.stdout);
                if (parsed && parsed.error === 'helper-not-staged') {
                    stagedReady = false;
                    return extractBinary(true).then(function () {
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
                stagedReady = true;
                return parsed;
            });
        });
    }

    function runPreflight() {
        return runOneShot(['--preflight'], 15000, 'preflight');
    }

    function runSelfTest(cfg) {
        var norm = configLib.normalize(cfg);
        return runOneShot([
            '--self-test',
            '--bitrate', String(norm.bitrateKbps),
            '--video', norm.includeTestVideo ? '1' : '0'
        ], 15000, 'selfTest');
    }

    function runProbeUrl(sourceUrl) {
        return runOneShot(['--probe-url', String(sourceUrl || '')], 15000, 'probeUrl');
    }

    function runVerifySystemWide() {
        return runOneShot(['--verify-system-wide'], 15000, 'verifySystemWide');
    }

    function runRestoreSystemWide() {
        return runOneShot(['--restore-system-wide', '--log-file', LOG_PATH], 12000, 'restoreSystemWide');
    }

    function readPpWhitelistStatus() {
        return ensureExec().then(function () {
            return execFn(ppWhitelist.buildStatusCommand(''), 5000).then(function (r) {
                return ppWhitelist.parseStatusOutput(r && r.stdout);
            });
        });
    }

    function installPpWhitelist() {
        return ensureExec().then(function () {
            return execFn(ppWhitelist.buildStatusCommand(''), 5000).then(function (r) {
                var st = ppWhitelist.parseStatusOutput(r && r.stdout);
                if (!st.available) {
                    return { ok: false, skipped: true, reason: st.reason || 'not-found', status: st };
                }
                if (st.mounted && st.ppAllowAllHttpApps === false) {
                    return { ok: true, alreadyMounted: true, path: st.path, status: st };
                }
                var rawJson = ppWhitelist.buildStatusCommand(st.path);
                return execFn(rawJson, 5000).then(function (r2) {
                    var out2 = String((r2 && r2.stdout) || '');
                    var bIdx = out2.indexOf('PP_JSON_BEGIN');
                    var eIdx = out2.indexOf('PP_JSON_END', bIdx >= 0 ? bIdx : 0);
                    var jsonStr = (bIdx >= 0 && eIdx > bIdx) ? out2.slice(bIdx + 13, eIdx).replace(/^\s+|\s+$/g, '') : '';
                    var xform = ppWhitelist.transformWhitelistJson(jsonStr);
                    var b64 = toBuf(xform.source, 'utf8').toString('base64');
                    return execChecked(ppWhitelist.buildInstallFromBase64Command(b64, st.path), 6000, 'installPpWhitelist').then(function () {
                        return { ok: true, mounted: true, path: st.path, stockSha256: xform.stockSha256 };
                    });
                });
            });
        });
    }

    function uninstallPpWhitelist() {
        return ensureExec().then(function () {
            return execFn(ppWhitelist.buildUninstallCommand(''), 6000).then(function (r) {
                return { ok: true, status: ppWhitelist.parseStatusOutput(r && r.stdout) };
            });
        });
    }

    function probeSystemWideHealth(port) {
        return new Promise(function (resolve) {
            var done = false;
            var req = http.request({
                hostname: '127.0.0.1',
                port: port,
                path: '/internal/system-wide-status',
                method: 'GET'
            }, function (res) {
                var chunks = [];
                res.on('data', function (c) { chunks.push(c); });
                res.on('end', function () {
                    if (done) return;
                    done = true;
                    var parsed = null;
                    try { parsed = JSON.parse(Buffer.concat(chunks).toString('utf8')); } catch (e) {}
                    resolve({ ok: res.statusCode === 200, body: parsed });
                });
            });
            req.on('error', function () { if (!done) { done = true; resolve({ ok: false }); } });
            req.setTimeout(500, function () { if (!done) { done = true; try { req.abort(); } catch (e) {} resolve({ ok: false }); } });
            req.end();
        });
    }

    function readStatus() {
        return ensureExec().then(function () {
            var cmd = 'u=$(systemctl is-active ' + UNIT_NAME + '.service 2>/dev/null); [ -n "$u" ] || u=inactive; echo "UNIT=$u"; ' +
                'a=$(systemctl is-active vetro-audio-bridge.service 2>/dev/null); [ -n "$a" ] || a=inactive; ' +
                'apid=$(systemctl show -p MainPID --value vetro-audio-bridge.service 2>/dev/null); [ -n "$apid" ] || apid=0; ' +
                'amnt=$(grep -E "plusplayer_whitelist|mmfw_player" /proc/1/mountinfo 2>/dev/null | grep -cv "vetro-spatial-bridge" 2>/dev/null); [ -n "$amnt" ] || amnt=0; ' +
                'echo "AUDIO=$a AUDIO_PID=$apid AUDIO_MNT=$amnt"; ' +
                'sver=$(cat ' + VERSION_PATH + ' 2>/dev/null || true); ' +
                'if [ -f ' + DLL_PATH + ' ] && [ -f ' + XLL_DLL_PATH + ' ] && [ -f ' + RUNTIME_CFG_PATH + ' ] && [ "$sver" = ' + shellQuote(expectedVersion) + ' ]; then echo "STAGED=1"; else echo "STAGED=0"; fi; ' +
                'if [ -f ' + STATUS_PATH + ' ]; then cat ' + STATUS_PATH + '; fi';
            return execFn(cmd, 4000).then(function (r) {
                var out = String((r && r.stdout) || '');
                var mUnit = /UNIT=([^\r\n]+)/.exec(out);
                var mAudio = /AUDIO=([^\s\r\n]+)/.exec(out);
                var mAudioPid = /AUDIO_PID=(\d+)/.exec(out);
                var mAudioMnt = /AUDIO_MNT=(\d+)/.exec(out);
                var mStaged = /STAGED=([01])/.exec(out);
                var rawAudio = mAudio ? mAudio[1] : 'inactive';
                var audioPid = mAudioPid ? parseInt(mAudioPid[1], 10) : 0;
                var audioMnt = mAudioMnt ? parseInt(mAudioMnt[1], 10) : 0;
                if (mStaged) stagedReady = mStaged[1] === '1';
                return {
                    unitState: mUnit ? mUnit[1].replace(/^\s+|\s+$/g, '') : 'inactive',
                    audioBridgeState: normalizeCoexistenceState(rawAudio, audioPid, audioMnt),
                    audioBridgeRawState: rawAudio,
                    audioBridgeMainPid: audioPid,
                    audioBridgeMounts: audioMnt,
                    staged: stagedReady,
                    helper: parseJsonLine(out)
                };
            });
        });
    }

    function stopHelper() {
        return ensureExec().then(function () {
            return execChecked(buildStopUnitCommand() + '; rm -f ' + SHM_PATH, 8000, 'stopHelper').then(function (r) {
                stagedReady = false;
                log('helper stopped & tmpfs cleaned');
                return { ok: true, output: String((r && r.stdout) || '').trim() };
            });
        });
    }

    // Stops the systemd unit & removes SHM + status.json while preserving /tmp/vetro-spatial-bridge/helper.log
    // (<= 64 KiB) so post-disable diagnostics still capture the full run trace on Tizen 9+ without journald.
    function stopHelperPreserveLog() {
        return ensureExec().then(function () {
            return execChecked(buildStopUnitOnlyCommand() + '; rm -f ' + STATUS_PATH + ' ' + SHM_PATH, 8000, 'stopHelperPreserveLog').then(function (r) {
                log('helper unit stopped (helper.log preserved for diagnostics)');
                return { ok: true, output: String((r && r.stdout) || '').trim() };
            });
        });
    }

    function startSystemWideHelper(cfg) {
        var norm = configLib.normalize(cfg);
        return extractBinary(true).then(function () {
            return execChecked(buildStopUnitOnlyCommand(), 5000, 'stopBeforeSystemWide');
        }).then(function () {
            var stopPost = 'rm -f ' + SHM_PATH + ';' + ppWhitelist.buildExecStopPostSnippet('');
            var args = [
                'systemd-run',
                '--unit=' + UNIT_NAME,
                '--collect',
                '--no-block',
                '-p', 'TimeoutStopSec=8s',
                '-p', 'ExecStopPost=/bin/sh -c ' + shellQuote(stopPost),
                '-p', 'Environment=DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 DOTNET_ReadyToRun=1 DOTNET_TieredCompilation=0 COMPlus_TieredCompilation=0',
                '-p', 'StandardOutput=null',
                '-p', 'StandardError=null',
                DOTNET_BIN, DLL_PATH,
                '--serve',
                '--system-wide',
                '--host', '127.0.0.1',
                '--port', String(norm.helperPort),
                '--idle-timeout-sec', String(norm.idleTimeoutSec),
                '--bitrate', String(norm.bitrateKbps),
                '--test-duration', String(norm.testDurationSec),
                '--video', norm.includeTestVideo ? '1' : '0',
                '--layout-mode', norm.layoutMode,
                '--upmix', norm.upmixMode,
                '--plain71-mode', norm.plain71Mode,
                '--system-wide-profile', norm.systemWidePatchProfile,
                '--status-file', STATUS_PATH,
                '--log-file', LOG_PATH
            ];
            if (norm.enableDtsXObjects) {
                args.push('--dtsx-objects');
            }
            if (norm.systemWideAllSw) {
                args.push('--system-wide-all-sw');
            }
            var parts = [];
            for (var i = 0; i < args.length; i++) {
                var a = String(args[i]);
                parts.push(/^[A-Za-z0-9_./:=+-]+$/.test(a) ? a : shellQuote(a));
            }
            var runCmd = 'systemctl reset-failed ' + UNIT_NAME + '.service >/dev/null 2>&1 || true; ' + parts.join(' ');
            return execChecked(runCmd, 12000, 'startSystemWideHelper');
        }).then(function () {
            return waitForHealthy(norm.helperPort, 12000);
        });
    }

    function waitForHealthy(port, deadlineMs) {
        var start = Date.now();
        function attempt() {
            return healthFn(port, 300).then(function (h) {
                if (h && h.ok) return h;
                if (Date.now() - start >= deadlineMs) {
                    throw new Error('on-demand helper did not become ready on 127.0.0.1:' + port + ' within ' + deadlineMs + 'ms');
                }
                return delayMs(75).then(attempt);
            });
        }
        return attempt();
    }

    function ensureServerRunning(cfg) {
        var norm = configLib.normalize(cfg);
        return healthFn(norm.helperPort, 250).then(function (h) {
            if (h && h.ok) return h;
            if (startInFlight) return startInFlight;

            var t0 = Date.now();
            startInFlight = extractBinary(false).then(function () {
                var args = [
                    'systemd-run',
                    '--unit=' + UNIT_NAME,
                    '--collect',
                    '--no-block',
                    '-p', 'TimeoutStopSec=6s',
                    '-p', 'Environment=DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 DOTNET_ReadyToRun=1 DOTNET_TieredCompilation=0 COMPlus_TieredCompilation=0',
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
                    '--layout-mode', norm.layoutMode,
                    '--upmix', norm.upmixMode,
                    '--plain71-mode', norm.plain71Mode,
                    '--status-file', STATUS_PATH
                ];
                if (norm.enableDtsXObjects) {
                    args.push('--dtsx-objects');
                }
                var parts = [];
                for (var i = 0; i < args.length; i++) {
                    var a = String(args[i]);
                    parts.push(/^[A-Za-z0-9_./:=+-]+$/.test(a) ? a : shellQuote(a));
                }
                var runCmd = 'systemctl reset-failed ' + UNIT_NAME + '.service >/dev/null 2>&1 || true; ' + parts.join(' ');
                var guardedCmd = 'if [ ! -f ' + DLL_PATH + ' ] || [ ! -f ' + XLL_DLL_PATH + ' ] || [ ! -f ' + RUNTIME_CFG_PATH + ' ]; then echo "NEED_RESTAGE"; exit 42; fi; ' + runCmd;
                return execChecked(guardedCmd, 12000, 'startOnDemandHelper').catch(function (err) {
                    var msg = String(err && err.message || err);
                    if (/rc=42|NEED_RESTAGE/i.test(msg)) {
                        stagedReady = false;
                        return extractBinary(true).then(function () {
                            return execChecked(runCmd, 12000, 'startOnDemandHelperRestaged');
                        });
                    }
                    if (!/already exists|unitexists|file exists/i.test(msg)) throw err;
                    // Unit still unloading — check health or stop unit WITHOUT wiping pre-staged tmpfs DLL!
                    return healthFn(norm.helperPort, 300).then(function (h2) {
                        if (h2 && h2.ok) return { alreadyRunning: true };
                        return execChecked(buildStopUnitOnlyCommand(), 5000, 'stopUnitOnly').then(function () {
                            return execChecked(runCmd, 12000, 'startOnDemandHelperRetry');
                        });
                    });
                });
            }).then(function () {
                return waitForHealthy(norm.helperPort, 12000);
            }).then(function (hReady) {
                log('on-demand helper ready on 127.0.0.1:' + norm.helperPort + ' in ' + (Date.now() - t0) + ' ms (idle exit ' + norm.idleTimeoutSec + 's)');
                startInFlight = null;
                return hReady;
            }, function (err) {
                startInFlight = null;
                throw err;
            });

            return startInFlight;
        });
    }

    function isStaged() {
        return stagedReady;
    }

    return {
        WORK_DIR: WORK_DIR,
        DLL_PATH: DLL_PATH,
        XLL_DLL_PATH: XLL_DLL_PATH,
        STATUS_PATH: STATUS_PATH,
        UNIT_NAME: UNIT_NAME,
        extractBinary: extractBinary,
        stageBinaryInBackground: stageBinaryInBackground,
        isStaged: isStaged,
        runPreflight: runPreflight,
        runSelfTest: runSelfTest,
        runProbeUrl: runProbeUrl,
        runVerifySystemWide: runVerifySystemWide,
        runRestoreSystemWide: runRestoreSystemWide,
        readPpWhitelistStatus: readPpWhitelistStatus,
        installPpWhitelist: installPpWhitelist,
        uninstallPpWhitelist: uninstallPpWhitelist,
        probeSystemWideHealth: probeSystemWideHealth,
        startSystemWideHelper: startSystemWideHelper,
        readStatus: readStatus,
        stopHelper: stopHelper,
        stopHelperPreserveLog: stopHelperPreserveLog,
        ensureServerRunning: ensureServerRunning
    };
}

module.exports = {
    WORK_DIR: WORK_DIR,
    DLL_PATH: DLL_PATH,
    XLL_DLL_PATH: XLL_DLL_PATH,
    STATUS_PATH: STATUS_PATH,
    LOG_PATH: LOG_PATH,
    UNIT_NAME: UNIT_NAME,
    RUNTIME_CONFIG_JSON: RUNTIME_CONFIG_JSON,
    shellQuote: shellQuote,
    parseJsonLine: parseJsonLine,
    buildStopUnitCommand: buildStopUnitCommand,
    normalizeCoexistenceState: normalizeCoexistenceState,
    probeHelperHealth: probeHelperHealth,
    createHelperManager: createHelperManager
};
