'use strict';

var crypto = require('crypto');

var STOCK_WHITELIST_PATH = '/etc/multimedia/models/plusplayer_whitelist_conf.ini';
var WHITELIST_CANDIDATE_PATHS = [
    '/etc/multimedia/models/plusplayer_whitelist_conf.ini',
    '/opt/usr/apps/multimedia/models/plusplayer_whitelist_conf.ini',
    '/etc/multimedia/plusplayer_whitelist_conf.ini',
    '/hal/etc/multimedia/plusplayer_whitelist_conf.ini',
    '/etc/plusplayer_whitelist_conf.ini',
    '/usr/etc/plusplayer_whitelist_conf.ini'
];
var WHITELIST_CANDIDATE_DIRS = [
    '/etc/multimedia/models',
    '/opt/usr/apps/multimedia/models',
    '/etc/multimedia',
    '/hal/etc/multimedia',
    '/etc',
    '/usr/etc'
];
var STAGE_WHITELIST_PATH = '/tmp/vetro-spatial-bridge-pp-whitelist.ini';

function sanitizeCandidatePath(p) {
    var s = String(p || '').replace(/^\s+|\s+$/g, '');
    for (var i = 0; i < WHITELIST_CANDIDATE_PATHS.length; i++) {
        if (WHITELIST_CANDIDATE_PATHS[i] === s) return s;
    }
    return '';
}

function shellQuote(s) {
    return "'" + String(s || '').replace(/'/g, "'\"'\"'") + "'";
}

function sha256Text(text) {
    return crypto.createHash('sha256').update(String(text || ''), 'utf8').digest('hex');
}

function buildFindTargetExpr(targetPath) {
    var safe = sanitizeCandidatePath(targetPath);
    var list = safe ? [safe] : WHITELIST_CANDIDATE_PATHS;
    return 'P=$(nsenter -t 1 -m -- sh -c \'for c in ' + list.join(' ') + '; do [ -f "$c" ] && { echo "$c"; break; }; done\' 2>/dev/null || true)';
}

function extractMarkedJson(stdout) {
    var text = String(stdout || '');
    var beginTag = 'PP_JSON_BEGIN';
    var endTag = 'PP_JSON_END';
    var bIdx = text.indexOf(beginTag);
    if (bIdx < 0) return '';
    var start = bIdx + beginTag.length;
    var eIdx = text.indexOf(endTag, start);
    if (eIdx < 0) return '';
    return text.slice(start, eIdx).replace(/^\s+|\s+$/g, '');
}

function transformWhitelistJson(stockText) {
    var clean = String(stockText || '').replace(/^\uFEFF/, '').replace(/^\s+|\s+$/g, '');
    if (!clean) throw new Error('plusplayer_whitelist_conf.ini is empty');
    var parsed;
    try {
        parsed = JSON.parse(clean);
    } catch (e) {
        throw new Error('plusplayer_whitelist_conf.ini malformed JSON: ' + (e && e.message || e));
    }
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
        throw new Error('plusplayer_whitelist_conf.ini root must be a JSON object');
    }
    if (typeof parsed.pp_allow_all_HTTP_apps !== 'boolean') {
        throw new Error('plusplayer_whitelist_conf.ini missing boolean pp_allow_all_HTTP_apps');
    }

    var out = {};
    var keys = Object.keys(parsed);
    for (var i = 0; i < keys.length; i++) {
        out[keys[i]] = parsed[keys[i]];
    }
    var originalAllowHttp = parsed.pp_allow_all_HTTP_apps;
    out.pp_allow_all_HTTP_apps = false;

    var serialized = JSON.stringify(out, null, 2) + '\n';
    return {
        source: serialized,
        originalAllowHttp: originalAllowHttp,
        stockSha256: sha256Text(clean),
        patchedSha256: sha256Text(serialized),
        bytes: Buffer.byteLength(serialized, 'utf8')
    };
}

function buildStatusCommand(targetPath) {
    return buildFindTargetExpr(targetPath) + '; ' +
        'if [ -n "$P" ]; then ' +
        'MOUNTED=$(grep -c " $P " /proc/1/mountinfo 2>/dev/null || true); ' +
        'echo "PP_PATH=$P"; ' +
        'echo "PP_MOUNTED=${MOUNTED:-0}"; ' +
        'echo "PP_JSON_BEGIN"; ' +
        'nsenter -t 1 -m -- cat "$P" 2>/dev/null || true; ' +
        'echo ""; echo "PP_JSON_END"; ' +
        'else echo "PP_PATH="; echo "PP_MOUNTED=0"; echo "PP_JSON_BEGIN"; echo "PP_JSON_END"; fi';
}

function parseStatusOutput(stdout) {
    var text = String(stdout || '');
    var mPath = /PP_PATH=([^\r\n]*)/.exec(text);
    var pathVal = mPath ? sanitizeCandidatePath(mPath[1]) : '';
    var mMounted = /PP_MOUNTED=(\d+)/.exec(text);
    var mounted = mMounted ? parseInt(mMounted[1], 10) > 0 : false;
    var jsonStr = extractMarkedJson(text);
    var allowHttp = null;
    var schemaUnsupported = false;
    if (jsonStr) {
        try {
            var parsed = JSON.parse(jsonStr);
            if (parsed && typeof parsed === 'object' && !Array.isArray(parsed) && typeof parsed.pp_allow_all_HTTP_apps === 'boolean') {
                allowHttp = parsed.pp_allow_all_HTTP_apps;
            } else {
                schemaUnsupported = true;
            }
        } catch (e) {
            schemaUnsupported = true;
        }
    }
    var available = Boolean(pathVal && !schemaUnsupported && allowHttp !== null);
    return {
        available: available,
        path: pathVal || '',
        mounted: mounted,
        isStock: available && !mounted,
        ppAllowAllHttpApps: allowHttp,
        reason: available ? '' : (schemaUnsupported ? 'unsupported-schema' : 'not-found')
    };
}

function buildInstallFromBase64Command(b64Content, targetPath) {
    var safe = sanitizeCandidatePath(targetPath);
    var resolvePart = safe
        ? ('P=' + safe + '; ')
        : (buildFindTargetExpr('') + '; [ -n "$P" ] || { echo "ERR=not-found"; exit 1; }; ');
    return 'set -e; ' + resolvePart +
        'i=0; while [ $i -lt 5 ] && grep -q " $P " /proc/1/mountinfo 2>/dev/null; do ' +
        'nsenter -t 1 -m -- umount "$P" >/dev/null 2>&1 || break; i=$((i+1)); done; ' +
        'i=0; while [ $i -lt 5 ] && grep -q " $P " /proc/self/mountinfo 2>/dev/null; do ' +
        'umount "$P" >/dev/null 2>&1 || umount -l "$P" >/dev/null 2>&1 || break; i=$((i+1)); done; ' +
        'printf %s ' + shellQuote(b64Content) + ' | base64 -d | nsenter -t 1 -m -- sh -c "cat > ' + STAGE_WHITELIST_PATH + '.tmp && chmod 0644 ' + STAGE_WHITELIST_PATH + '.tmp && (chsmack -a _ ' + STAGE_WHITELIST_PATH + '.tmp >/dev/null 2>&1 || true) && mv -f ' + STAGE_WHITELIST_PATH + '.tmp ' + STAGE_WHITELIST_PATH + '"; ' +
        'nsenter -t 1 -m -- mount --bind ' + STAGE_WHITELIST_PATH + ' "$P"; ' +
        'grep -q " $P " /proc/1/mountinfo 2>/dev/null || exit 1; ' +
        'echo "PP_PATH=$P"; echo "PP_MOUNTED_OK=1"';
}

function buildUninstallCommand(targetPath) {
    var safe = sanitizeCandidatePath(targetPath);
    var list = safe ? [safe] : WHITELIST_CANDIDATE_PATHS;
    return 'for P in ' + list.join(' ') + '; do ' +
        'i=0; while [ $i -lt 5 ] && grep -q " $P " /proc/1/mountinfo 2>/dev/null; do ' +
        'nsenter -t 1 -m -- umount "$P" >/dev/null 2>&1 || break; i=$((i+1)); done; ' +
        'i=0; while [ $i -lt 5 ] && grep -q " $P " /proc/self/mountinfo 2>/dev/null; do ' +
        'umount "$P" >/dev/null 2>&1 || umount -l "$P" >/dev/null 2>&1 || break; i=$((i+1)); done; done; ' +
        'rm -f ' + STAGE_WHITELIST_PATH + ' ' + STAGE_WHITELIST_PATH + '.tmp; ' +
        buildStatusCommand(safe);
}

// Quote-free & backslash-free POSIX snippet safe inside systemd ExecStopPost=/bin/sh -c "..."
function buildExecStopPostSnippet(targetPath) {
    var safe = sanitizeCandidatePath(targetPath);
    if (safe) {
        var re = '$s' + safe.replace(/\.ini$/, '[.]ini') + '$s';
        return 's=[[:space:]];for i in 1 2 3 4 5;do grep -q ' + re + ' /proc/1/mountinfo&&' +
            'nsenter -t 1 -m -- umount ' + safe + '||break;done;' +
            'for i in 1 2 3 4 5;do grep -q ' + re + ' /proc/self/mountinfo&&' +
            '(umount ' + safe + '||umount -l ' + safe + ')||break;done;' +
            'rm -f ' + STAGE_WHITELIST_PATH + '*';
    }
    return 's=[[:space:]];f=plusplayer_whitelist_conf;for d in ' + WHITELIST_CANDIDATE_DIRS.join(' ') + ';do ' +
        'for i in 1 2 3 4 5;do grep -q $s$d/$f[.]ini$s /proc/1/mountinfo&&' +
        'nsenter -t 1 -m -- umount $d/$f.ini||break;done;' +
        'for i in 1 2 3 4 5;do grep -q $s$d/$f[.]ini$s /proc/self/mountinfo&&' +
        '(umount $d/$f.ini||umount -l $d/$f.ini)||break;done;done;' +
        'rm -f ' + STAGE_WHITELIST_PATH + '*';
}

module.exports = {
    STOCK_WHITELIST_PATH: STOCK_WHITELIST_PATH,
    WHITELIST_CANDIDATE_PATHS: WHITELIST_CANDIDATE_PATHS,
    STAGE_WHITELIST_PATH: STAGE_WHITELIST_PATH,
    sanitizeCandidatePath: sanitizeCandidatePath,
    transformWhitelistJson: transformWhitelistJson,
    buildStatusCommand: buildStatusCommand,
    parseStatusOutput: parseStatusOutput,
    buildInstallFromBase64Command: buildInstallFromBase64Command,
    buildUninstallCommand: buildUninstallCommand,
    buildExecStopPostSnippet: buildExecStopPostSnippet
};
