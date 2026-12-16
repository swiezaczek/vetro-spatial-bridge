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
        'echo "=== DOTNET ==="; ' +
        'ls -la /usr/bin/dotnet 2>/dev/null || echo "(no /usr/bin/dotnet)"; ' +
        '/usr/bin/dotnet --list-runtimes 2>/dev/null || true; ' +
        'echo "=== SERVICES ==="; ' +
        'echo "spatial-bridge=$(systemctl is-active vetro-spatial-bridge.service 2>/dev/null || echo inactive)"; ' +
        'echo "audio-bridge=$(systemctl is-active vetro-audio-bridge.service 2>/dev/null || echo inactive)"; ' +
        'echo "=== TMP_STATUS ==="; ' +
        'cat /tmp/vetro-spatial-bridge/status.json 2>/dev/null || echo "(idle/none)"';
}

function formatReport(info) {
    info = info || {};
    var lines = [
        'vetro-spatial-bridge diagnostics report',
        'version: ' + String(info.version || 'unknown'),
        'timestamp: ' + String(info.timestamp || new Date().toISOString()),
        'enabled: ' + String(Boolean(info.enabled)),
        'proxyListening: ' + String(Boolean(info.proxyListening)),
        'listenPort: ' + String(info.listenPort || 0),
        'helperUnitState: ' + String(info.helperUnitState || 'inactive'),
        'audioBridgeState: ' + String(info.audioBridgeState || 'inactive'),
        'bitrateKbps: ' + String(info.bitrateKbps || 640),
        'idleTimeoutSec: ' + String(info.idleTimeoutSec || 15),
        'opusAvailable: ' + String(info.opusAvailable === true ? 'true' : (info.opusAvailable === false ? 'false' : 'unknown')),
        'opusVersion: ' + String(info.opusVersion || ''),
        'opusLibraryPath: ' + String(info.opusLibraryPath || ''),
        '',
        String(info.probeOutput || '')
    ];
    return lines.join('\n') + '\n';
}

module.exports = {
    buildDiagnosticsProbeCommand: buildDiagnosticsProbeCommand,
    formatReport: formatReport
};
