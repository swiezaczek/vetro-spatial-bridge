'use strict';

// 100% read-only diagnostics probe for Samsung Tizen 9+ / S95H.
// Zero ALSA writes, zero nproc calls (reads /proc/cpuinfo), zero flash writes.
function buildDiagnosticsProbeCommand() {
    return 'echo "=== UNAME ==="; uname -a 2>/dev/null; ' +
        'echo "=== CPUINFO ==="; ' +
        'cores=$(grep -c "^processor" /proc/cpuinfo 2>/dev/null || echo 0); ' +
        'echo "cpu_cores=$cores"; ' +
        'grep -m 4 -E "^(model name|Hardware|CPU part|CPU architecture|Features)" /proc/cpuinfo 2>/dev/null || true; ' +
        'echo "=== LIBOPUS ==="; ' +
        'ls -laL /usr/lib/libopus.so* 2>/dev/null || echo "(no /usr/lib/libopus.so*)"; ' +
        'readlink -f /usr/lib/libopus.so.0 2>/dev/null || true; ' +
        'echo "=== PHASE15_DECODER_LIBS ==="; ' +
        'ls -laL /usr/lib/libgstreamer-1.0.so* /usr/lib/libgstapp-1.0.so* /usr/lib/gstreamer-1.0/libgstffmpeg.so 2>/dev/null || true; ' +
        'ls -laL /usr/lib/libavcodec.so* /usr/lib/libavutil.so* /usr/local/lib/libavcodec.so* /usr/local/lib/libavutil.so* 2>/dev/null || true; ' +
        'echo "=== DOTNET ==="; ' +
        'ls -la /usr/bin/dotnet 2>/dev/null || echo "(no /usr/bin/dotnet)"; ' +
        '/usr/bin/dotnet --list-runtimes 2>/dev/null || true; ' +
        'echo "=== SERVICES ==="; ' +
        'sb=$(systemctl is-active vetro-spatial-bridge.service 2>/dev/null); [ -n "$sb" ] || sb=inactive; ' +
        'echo "spatial-bridge=$sb"; ' +
        'ab=$(systemctl is-active vetro-audio-bridge.service 2>/dev/null); [ -n "$ab" ] || ab=inactive; ' +
        'abpid=$(systemctl show -p MainPID --value vetro-audio-bridge.service 2>/dev/null); [ -n "$abpid" ] || abpid=0; ' +
        'abmnt=$(grep -E "plusplayer_whitelist|mmfw_player" /proc/1/mountinfo 2>/dev/null | grep -cv "vetro-spatial-bridge" 2>/dev/null); [ -n "$abmnt" ] || abmnt=0; ' +
        'echo "audio-bridge-unit=$ab mainPid=$abpid otherMounts=$abmnt"; ' +
        'echo "=== PHASE2_SYSTEM_WIDE ==="; ' +
        'sha256sum /usr/lib/libmmfplayer.so.0.0.0 /usr/lib/gstreamer-1.0/libgstffmpeg.so 2>/dev/null || true; ' +
        'ls -la /dev/shm/vetro_spatial_shm /etc/multimedia/models/plusplayer_whitelist_conf.ini 2>/dev/null || true; ' +
        'grep -E "plusplayer_whitelist" /proc/1/mountinfo 2>/dev/null || echo "(no pp-whitelist mount)"; ' +
        'echo "=== TMP_STATUS ==="; ' +
        'ls -la /tmp/vetro-spatial-bridge 2>/dev/null || echo "(not staged)"; ' +
        'cat /tmp/vetro-spatial-bridge/status.json 2>/dev/null || echo "(idle/none)"; ' +
        'echo ""; echo "=== HELPER_LOG_TAIL ==="; ' +
        'if [ -f /tmp/vetro-spatial-bridge/helper.log ]; then tail -n 120 /tmp/vetro-spatial-bridge/helper.log 2>/dev/null || true; else echo "(no helper.log)"; fi';
}

function formatReport(info) {
    info = info || {};
    var lines = [
        'vetro-spatial-bridge diagnostics report',
        'version: ' + String(info.version || 'unknown'),
        'timestamp: ' + String(info.timestamp || new Date().toISOString()),
        'enabled: ' + String(Boolean(info.enabled)),
        'systemWideMode: ' + String(Boolean(info.systemWideMode)),
        'systemWidePatchProfile: ' + String(info.systemWidePatchProfile || 'phase2c'),
        'circuitBreaker: ' + (info.circuitBreaker && info.circuitBreaker.tripped ? ('TRIPPED (' + String(info.circuitBreaker.reason || '') + ')') : 'armed'),
        'proxyListening: ' + String(Boolean(info.proxyListening)),
        'listenPort: ' + String(info.listenPort || 0),
        'helperUnitState: ' + String(info.helperUnitState || 'inactive'),
        'helperStaged: ' + String(Boolean(info.helperStaged)),
        'audioBridgeState: ' + String(info.audioBridgeState || 'inactive'),
        'bitrateKbps: ' + String(info.bitrateKbps || 640),
        'idleTimeoutSec: ' + String(info.idleTimeoutSec || 15),
        'layoutMode: ' + String(info.layoutMode || 'auto-714'),
        'upmixMode: ' + String(info.upmixMode || 'diffuse-height'),
        'plain71Mode: ' + String(info.plain71Mode || 'native-710-iamf'),
        'opusAvailable: ' + String(info.opusAvailable === true ? 'true' : (info.opusAvailable === false ? 'false' : 'unknown')),
        'opusVersion: ' + String(info.opusVersion || ''),
        'opusLibraryPath: ' + String(info.opusLibraryPath || ''),
        'phase15DecoderBackend: ' + String(info.decoderBackend || 'unknown'),
        'phase15Decoders: ' + String(info.decodersSummary || 'unknown'),
        'lastError: ' + String(info.lastError || 'none'),
        '',
        String(info.probeOutput || '')
    ];
    return lines.join('\n') + '\n';
}

module.exports = {
    buildDiagnosticsProbeCommand: buildDiagnosticsProbeCommand,
    formatReport: formatReport
};
