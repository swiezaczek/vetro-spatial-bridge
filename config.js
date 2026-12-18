'use strict';

var DEFAULTS = {
    enabled: false,
    listenPort: 47622,
    helperPort: 47623,
    bitrateKbps: 640,
    idleTimeoutSec: 15,
    includeTestVideo: true,
    testDurationSec: 18,
    layoutMode: 'auto-714',
    upmixMode: 'diffuse-height',
    plain71Mode: 'native-710-iamf',
    enableDtsXObjects: false,
    systemWideMode: false,
    systemWideAllSw: false,
    systemWidePpWhitelist: true,
    systemWidePatchProfile: 'phase2c'
};

var VALID_LAYOUT_MODES = ['auto-714', 'dual-512-stereo'];
var VALID_UPMIX_MODES = ['diffuse-height', 'purist-510', 'elevate-surrounds', 'rear-to-height', 'direct'];
var VALID_PLAIN71_MODES = ['native-710-iamf', 'force-710-iamf', 'diffuse-height', 'purist-510'];
var VALID_PATCH_PROFILES = ['phase2c', 'full', 'mmf-only', 'ff-only', 'mmf-no-autoplug'];

function clampInt(val, min, max, fallback) {
    var n = typeof val === 'number' ? val : parseInt(val, 10);
    if (isNaN(n) || !isFinite(n)) return fallback;
    n = Math.round(n);
    if (n < min) return min;
    if (n > max) return max;
    return n;
}

function normalize(raw) {
    raw = raw && typeof raw === 'object' ? raw : {};

    var listenPort = clampInt(
        raw.listenPort !== undefined ? raw.listenPort : DEFAULTS.listenPort,
        1024, 65534, DEFAULTS.listenPort
    );
    var helperPort = clampInt(
        raw.helperPort !== undefined ? raw.helperPort : (listenPort === 65534 ? 65533 : listenPort + 1),
        1024, 65535, DEFAULTS.helperPort
    );
    if (helperPort === listenPort) {
        helperPort = listenPort < 65535 ? listenPort + 1 : listenPort - 1;
    }

    var bitrateKbps = clampInt(
        raw.bitrateKbps !== undefined ? raw.bitrateKbps : DEFAULTS.bitrateKbps,
        192, 1024, DEFAULTS.bitrateKbps
    );
    var idleTimeoutSec = clampInt(
        raw.idleTimeoutSec !== undefined ? raw.idleTimeoutSec : DEFAULTS.idleTimeoutSec,
        5, 120, DEFAULTS.idleTimeoutSec
    );
    var testDurationSec = clampInt(
        raw.testDurationSec !== undefined ? raw.testDurationSec : DEFAULTS.testDurationSec,
        6, 60, DEFAULTS.testDurationSec
    );

    var layoutMode = String(raw.layoutMode || DEFAULTS.layoutMode).toLowerCase();
    if (VALID_LAYOUT_MODES.indexOf(layoutMode) < 0) layoutMode = DEFAULTS.layoutMode;

    var upmixMode = String(raw.upmixMode || DEFAULTS.upmixMode).toLowerCase();
    if (VALID_UPMIX_MODES.indexOf(upmixMode) < 0) upmixMode = DEFAULTS.upmixMode;

    var plain71Mode = String(raw.plain71Mode || DEFAULTS.plain71Mode).toLowerCase();
    if (VALID_PLAIN71_MODES.indexOf(plain71Mode) < 0) plain71Mode = DEFAULTS.plain71Mode;

    var patchProfile = String(raw.systemWidePatchProfile || DEFAULTS.systemWidePatchProfile).toLowerCase();
    if (patchProfile === 'phase2b') patchProfile = 'full';
    if (VALID_PATCH_PROFILES.indexOf(patchProfile) < 0) patchProfile = DEFAULTS.systemWidePatchProfile;

    return {
        enabled: raw.enabled === true,
        listenPort: listenPort,
        helperPort: helperPort,
        bitrateKbps: bitrateKbps,
        idleTimeoutSec: idleTimeoutSec,
        includeTestVideo: raw.includeTestVideo !== false,
        testDurationSec: testDurationSec,
        layoutMode: layoutMode,
        upmixMode: upmixMode,
        plain71Mode: plain71Mode,
        enableDtsXObjects: raw.enableDtsXObjects === true,
        systemWideMode: raw.systemWideMode === true,
        systemWideAllSw: raw.systemWideAllSw === true,
        systemWidePpWhitelist: raw.systemWidePpWhitelist !== false,
        systemWidePatchProfile: patchProfile
    };
}

module.exports = {
    DEFAULTS: DEFAULTS,
    VALID_LAYOUT_MODES: VALID_LAYOUT_MODES,
    VALID_UPMIX_MODES: VALID_UPMIX_MODES,
    VALID_PLAIN71_MODES: VALID_PLAIN71_MODES,
    VALID_PATCH_PROFILES: VALID_PATCH_PROFILES,
    normalize: normalize
};
