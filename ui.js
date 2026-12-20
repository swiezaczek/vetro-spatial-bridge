'use strict';

function renderPage(version) {
    var safeVer = String(version || '0.5.0-beta.3').replace(/[^0-9A-Za-z._-]/g, '');
    return '<!DOCTYPE html>\n' +
        '<html lang="en">\n' +
        '<head>\n' +
        '<meta charset="utf-8">\n' +
        '<meta name="viewport" content="width=device-width,initial-scale=1">\n' +
        '<meta name="color-scheme" content="light dark">\n' +
        '<title>Spatial Audio Bridge (7.1.4 / 7.1.0 / 5.1.2 IAMF)</title>\n' +
        '<style>\n' +
        ':root{--bg:#0b1118;--card:#131c27;--border:#233245;--text:#e6edf5;--muted:#8fa2b8;--accent:#06b6d4;--ok:#22c55e;--warn:#f59e0b;--err:#ef4444}\n' +
        '@media (prefers-color-scheme:light){:root{--bg:#f4f6f9;--card:#ffffff;--border:#d8e0ea;--text:#131b24;--muted:#586b82;--accent:#0891b2;--ok:#15803d;--warn:#b45309;--err:#dc2626}}\n' +
        '*{box-sizing:border-box}body{margin:0;padding:18px;font:14px/1.45 system-ui,-apple-system,Segoe UI,Roboto,sans-serif;background:var(--bg);color:var(--text)}\n' +
        'h1{margin:0 0 4px;font-size:20px}p.sub{margin:0 0 16px;color:var(--muted)}\n' +
        '.grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(320px,1fr));gap:14px;margin-bottom:14px}\n' +
        '.card{background:var(--card);border:1px solid var(--border);border-radius:12px;padding:14px}\n' +
        '.card h2{margin:0 0 10px;font-size:15px}\n' +
        '.row{display:flex;align-items:center;justify-content:space-between;gap:12px;padding:7px 0;border-top:1px solid var(--border)}\n' +
        '.row:first-of-type{border-top:0}.lbl{font-weight:500}.hint{font-size:12px;color:var(--muted)}\n' +
        '.chip{display:inline-block;padding:2px 8px;border-radius:999px;font-size:12px;font-weight:600;border:1px solid var(--border)}\n' +
        '.chip.ok{color:var(--ok);border-color:var(--ok)}.chip.warn{color:var(--warn);border-color:var(--warn)}.chip.err{color:var(--err);border-color:var(--err)}\n' +
        '.actions{display:flex;flex-wrap:wrap;gap:8px;margin-top:10px}\n' +
        'button{background:var(--bg);color:var(--text);border:1px solid var(--border);border-radius:8px;padding:8px 12px;font:inherit;font-size:13px;font-weight:600;cursor:pointer}\n' +
        'button.primary{background:var(--accent);border-color:var(--accent);color:#061318}\n' +
        'button:focus,button:focus-visible,input:focus,select:focus{outline:3px solid var(--accent);outline-offset:2px;box-shadow:0 0 0 4px rgba(6,182,212,0.28)}\n' +
        'button:disabled,input:disabled,select:disabled{opacity:.45;cursor:not-allowed}\n' +
        'select,input[type=number],input[type=text],input[type=url]{background:var(--bg);color:var(--text);border:1px solid var(--border);border-radius:8px;padding:6px 9px;font:inherit}\n' +
        'input[type=number]{width:92px;text-align:right}\n' +
        'input[type=url],input[type=text]{width:100%;max-width:460px}\n' +
        '.mono{font:12px/1.4 ui-monospace,Consolas,monospace;word-break:break-all}\n' +
        '.banner{display:none;margin-bottom:12px;padding:10px 12px;border-radius:10px;border:1px solid var(--err);background:rgba(239,68,68,0.12);color:var(--err);font-size:13px}\n' +
        '.banner.show{display:block}\n' +
        'pre{margin:8px 0 0;padding:10px;background:var(--bg);border:1px solid var(--border);border-radius:8px;max-height:260px;overflow:auto;font:12px/1.4 ui-monospace,Consolas,monospace;white-space:pre-wrap}\n' +
        '#msg{margin-top:8px;font-size:13px;min-height:18px;color:var(--muted)}\n' +
        '</style>\n' +
        '</head>\n' +
        '<body>\n' +
        '<h1>Spatial Audio Bridge <span class="hint">v' + safeVer + ' · Phase 1.5 + Phase 2c · 7.1.4 / 7.1.0 / 5.1.2 IAMF_OPUS</span></h1>\n' +
        '<p class="sub">100% RAM-only Eclipsa/IAMF bridge for Samsung Tizen 9+ eARC. Phase 1.5 on-demand fMP4 proxy (:47622, 0 MB idle) + Phase 2c System-Wide Arch C2 (3 MMF + 3 FFmpeg demuxer COW + /dev/shm .NET TrueHD Atmos OAMD &amp; DTS:X XLL-X 7.1.4 sidecar) + smart-auto discrete IAMF 7.1.0 (V1+V9) &amp; psychoacoustic V5b/V5a fallback.</p>\n' +
        '<div id="warnOpus" class="banner" role="alert">System /usr/lib/libopus.so.0 not detected during preflight. Live IAMF Opus encoding requires system libopus.so.0 (present on Samsung S95H / Tizen 9+ Eclipsa models).</div>\n' +
        '<div class="grid">\n' +
        '  <div class="card">\n' +
        '    <h2>On-Demand Status &amp; Coexistence</h2>\n' +
        '    <div class="row"><span class="lbl">Local Proxy Listener</span><span id="stProxy" class="chip">Loading...</span></div>\n' +
        '    <div class="row"><span class="lbl">.NET Helper (On-Demand)</span><span id="stHelper" class="chip">idle (0 MB RAM)</span></div>\n' +
        '    <div class="row"><span class="lbl">System libopus.so.0</span><span id="stOpus" class="chip">not checked</span></div>\n' +
        '    <div class="row"><span class="lbl">Phase 1.5 Movie Decoders</span><span id="stDecoders" class="chip">not checked</span></div>\n' +
        '    <div class="row"><span class="lbl">Active Spatial 3D Mode</span><span id="stSpatialMode" class="chip">idle</span></div>\n' +
        '    <div class="row"><span class="lbl">CPU Cores (/proc/cpuinfo)</span><span id="stCpu" class="mono">-</span></div>\n' +
        '    <div class="row"><span class="lbl">Audio Bridge Coexistence</span><span id="stAudio" class="chip">-</span></div>\n' +
        '    <div class="row"><span class="lbl">Active Streams / Served</span><span id="stStreams" class="mono">0 / 0</span></div>\n' +
        '    <div class="actions">\n' +
        '      <button type="button" tabindex="0" id="btnRefresh">Refresh</button>\n' +
        '      <button type="button" tabindex="0" id="btnPreflight" class="primary">Run Preflight</button>\n' +
        '      <button type="button" tabindex="0" id="btnSelfTest">Run 5.1.2 Self-Test</button>\n' +
        '      <button type="button" tabindex="0" id="btnStopHelper">Stop Helper Now</button>\n' +
        '    </div>\n' +
        '    <div id="msg" role="status" aria-live="polite"></div>\n' +
        '  </div>\n' +
        '  <div class="card">\n' +
        '    <h2>On-Demand fMP4 Proxy Settings</h2>\n' +
        '    <div class="row"><div><div class="lbl">Enable Local HTTP Proxy <span class="chip ok">On-Demand</span></div><div class="hint">Pre-stages helper in RAM tmpfs (0 processes / 0% CPU at idle) for fast cold start. Enforces TV-local address.isLocal (127.0.0.0/8, ::1, TV own IP).</div></div><input type="checkbox" tabindex="0" id="cfgEnabled"></div>\n' +
        '    <div class="row"><div><div class="lbl">Proxy Listen Port</div><div class="hint">TV-local endpoint port (default 47622; helper uses port+1 on loopback)</div></div><input type="number" tabindex="0" id="cfgPort" min="1024" max="65534" step="1"></div>\n' +
        '    <div class="row"><div><div class="lbl">Opus 5.1.2 Total Bitrate (kbps)</div><div class="hint">5 substreams (3 coupled + 2 mono, 48 kHz, 20 ms). Recommended: 640 kbps</div></div><input type="number" tabindex="0" id="cfgBitrate" min="192" max="1024" step="32"></div>\n' +
        '    <div class="row"><div><div class="lbl">Helper Idle Auto-Exit (sec)</div><div class="hint">Helper terminates completely after N idle seconds (0 MB RAM / 0% CPU)</div></div><input type="number" tabindex="0" id="cfgIdle" min="5" max="120" step="5"></div>\n' +
        '    <div class="row"><div><div class="lbl">Include Minimal H.264 Video in Test Stream</div><div class="hint">Recommended ON for Samsung AVPlay / PlusPlayer compatibility</div></div><input type="checkbox" tabindex="0" id="cfgVideo"></div>\n' +
        '    <div class="row"><div><div class="lbl">5.1.2 Test Clip Duration (sec)</div><div class="hint">Default 18 s (2 s intro chime + 8 x 2 s FL/FR/FC/LFE/SL/SR/TFL/TFR)</div></div><input type="number" tabindex="0" id="cfgDur" min="6" max="60" step="2"></div>\n' +
        '    <div class="row"><div><div class="lbl">IAMF Output Layout Mode</div><div class="hint">Auto 7.1.4 (Default, live-verified on S95H + HW-Q995GH): full discrete 7.1.4 Opus (TFL/TFR/TBL/TBR + 7.1 bed) for TrueHD Atmos OAMD &amp; DTS:X 3D; plain 7.1 follows Plain 7.1 Mode below. Legacy 5.1.2 preserved for compatibility.</div></div><select tabindex="0" id="cfgLayoutMode"><option value="auto-714">Auto 7.1.4 / 7.1.0 (Default: Full 4-Height 7.1.4 Opus for Atmos/DTS:X)</option><option value="dual-512-stereo">Legacy 5.1.2 + Stereo (dual-512-stereo compatibility)</option></select></div>\n' +
        '    <div class="row"><div><div class="lbl">Plain 7.1 Handling Mode (DTS-HD MA / TrueHD 7.1)</div><div class="hint">Default (Smart Auto): Native IAMF 7.1.0 + ALSA WM=0 activates only when bitstream metadata confirms plain 7.1 without 3D objects (Phase 2c / Phase 1.5), keeping Phase 2b 8ch PCM safely on 5.1.2 Eclipsa Audio so Atmos heights stay intact; always restored on EOS/idle/stop with V5b fallback if ALSA control is absent. Use Force 7.1.0 to apply 7.1.0 + WM=0 on Phase 2b 8ch PCM as well.</div></div><select tabindex="0" id="cfgPlain71"><option value="native-710-iamf">Native IAMF 7.1.0 + ALSA WM=0 (Default Smart Auto: Verified Plain 7.1 Only, Safe 5.1.2 on Phase 2b)</option><option value="force-710-iamf">Force IAMF 7.1.0 + ALSA WM=0 (Also on Phase 2b 8ch PCM &mdash; Disables Eclipsa Heights on Atmos in 2b)</option><option value="diffuse-height">Diffuse-Height V5b (0 ALSA writes: Active-Matrix + Velvet + Hilbert 90&deg;)</option><option value="purist-510">Purist 5.1.0 V5a (0 ALSA writes: Hilbert 90&deg; Fold + 0.0 Height Silence)</option></select></div>\n' +
        '    <div class="row"><div><div class="lbl">7.1 / 5.1 Bed Upmix DSP Mode</div><div class="hint">Default: Diffuse-Height (V5b). Legacy modes preserved for compatibility &mdash; Direct is NOT recommended for 7.1 tracks (maps BL/BR directly into TFL/TFR heights).</div></div><select tabindex="0" id="cfgUpmix"><option value="diffuse-height">Diffuse-Height V5b (Default: Active-Matrix + Velvet Decorrelator + Hilbert 90&deg;)</option><option value="purist-510">Purist 5.1.0 V5a (Hilbert 90&deg; BL/BR-&gt;SL/SR + 0.0 Ceiling Silence)</option><option value="elevate-surrounds">Elevate Surrounds (Legacy HPF Ambient -&gt; TFL/TFR)</option><option value="rear-to-height">Rear-to-Height 1:1 (Legacy: 7.1 BL/BR -&gt; TFL/TFR)</option><option value="direct">Direct (Compatibility Only &mdash; NOT recommended for 7.1: BL/BR -&gt; heights)</option></select></div>\n' +
        '    <div class="row"><div><div class="lbl">Experimental DTS:X D0-D4 Object Profiles <span class="chip warn">Opt-In</span></div><div class="hint">Standard DTS:X 7.1.4 (0x02000850) is always active. Enable opt-in D0/D1/D3/D4 dynamic 3D objects (0xF14000D0..D4, LGPL-2.1 VetroDcaXll.dll)</div></div><input type="checkbox" tabindex="0" id="cfgDtsXObjects"></div>\n' +
        '    <div class="actions"><button type="button" tabindex="0" id="btnSave" class="primary">Apply Settings</button></div>\n' +
        '  </div>\n' +
        '</div>\n' +
        '<div class="card" style="margin-bottom:14px">\n' +
        '  <h2>Phase 2c: System-Wide Eclipsa Audio (Arch C2 · S95H · Opt-In)</h2>\n' +
        '  <div class="row"><span class="lbl">System-Wide Status</span><span id="stSwMode" class="chip">off (on-demand proxy only)</span></div>\n' +
        '  <div class="row"><span class="lbl">muse-server COW Patch / OTA Guard</span><span id="stSwPatch" class="chip">not checked</span></div>\n' +
        '  <div class="row"><span class="lbl">ALSA Watermark Guard (V9 Opt-In)</span><span id="stAlsaWm" class="chip">untouched (0 writes)</span></div>\n' +
        '  <div class="row"><span class="lbl">PlusPlayer HTTP Whitelist (RAM Bind)</span><span id="stSwPp" class="chip">not checked</span></div>\n' +
        '  <div class="row"><span class="lbl">Crash-Loop Circuit Breaker</span><span id="stSwCb" class="chip">armed (auto-disable on 2 restarts / 120s)</span></div>\n' +
        '  <div class="row"><span class="lbl">/dev/shm Sidecar Telemetry &amp; Breadcrumbs</span><span id="stSwStats" class="mono">-</span></div>\n' +
        '  <div class="row"><div><div class="lbl">Patch Architecture / Profile</div><div class="hint">Phase 2c Arch C2 (default: 3 MMF + 3 FFmpeg demuxer = 6 patches) unlocks matroskademux TrueHD/DTS and delivers true 3D TrueHD Atmos OAMD &amp; DTS:X XLL-X in System-Wide. Select Phase 2b Full for verified SW-PCM fallback.</div></div><select tabindex="0" id="cfgSwProfile"><option value="phase2c">Phase 2c Arch C2 (Default: 3 MMF + 3 FFmpeg demuxer, True 3D Atmos &amp; DTS:X)</option><option value="full">Phase 2b Fallback: Full (7 MMF + 3 FFmpeg, SW PCM sidecar)</option><option value="mmf-only">Bisect (2b): MMF + Cave Only (0 FFmpeg patches)</option><option value="ff-only">Bisect (2b): FFmpeg Unlock Only (0 MMF patches)</option><option value="mmf-no-autoplug">Bisect (2b): Full Minus Autoplug Patch (9 sites)</option></select></div>\n' +
        '  <div class="row"><div><div class="lbl">Auto-Route HTTP Apps (Plex / Jellyfin / Nuvio)</div><div class="hint">Reversible RAM bind-mount on /etc/multimedia/models/plusplayer_whitelist_conf.ini (pp_allow_all_HTTP_apps=false)</div></div><input type="checkbox" tabindex="0" id="cfgSwPp"></div>\n' +
        '  <div class="row"><div><div class="lbl">Intercept All SW Decoders (FLAC / Vorbis / PCM)</div><div class="hint">OFF (Recommended): only TrueHD &amp; DTS/DTS-HD MA/DTS:X route to Eclipsa IAMF; AC-3/E-AC-3 Atmos/AAC stay 100% stock OMX</div></div><input type="checkbox" tabindex="0" id="cfgSwAll"></div>\n' +
        '  <div class="actions">\n' +
        '    <button type="button" tabindex="0" id="btnSwEnable" class="primary">Enable System-Wide Eclipsa</button>\n' +
        '    <button type="button" tabindex="0" id="btnSwDisable">Disable &amp; Restore Stock</button>\n' +
        '    <button type="button" tabindex="0" id="btnSwVerify">Verify Stock / OTA</button>\n' +
        '  </div>\n' +
        '  <div class="hint" style="margin-top:6px">Fail-closed S95H SHA-256 verification before any in-RAM COW write; full byte-for-byte restore on Disable or service stop. Stop vetro-audio-bridge before enabling to avoid dual muse-server patching.</div>\n' +
        '</div>\n' +
        '<div class="card" style="margin-bottom:14px">\n' +
        '  <h2>TV-Local Stream Endpoints &amp; Phase 1.5 Movie Tester</h2>\n' +
        '  <div class="row"><span class="lbl">5.1.2 Channel-ID fMP4 (Loopback)</span><span id="urlLoopTest" class="mono">-</span></div>\n' +
        '  <div class="row"><span class="lbl">5.1.2 Channel-ID fMP4 (Tizen 9 WRT TV IP)</span><span id="urlLanTest" class="mono">-</span></div>\n' +
        '  <div class="row"><span class="lbl">Live Continuous 5.1.2 Stream</span><span id="urlLoopLive" class="mono">-</span></div>\n' +
        '  <div class="row"><span class="lbl">Movie Remux / Transcode Endpoint</span><span id="urlRemux" class="mono">-</span></div>\n' +
        '  <div class="row"><div><div class="lbl">Test Movie URL (HTTP MKV / MP4 / WAV)</div><div class="hint">Paste a local LAN/Plex/Jellyfin HTTP URL (TrueHD / DTS-HD MA / DTS:X / E-AC-3) to probe tracks &amp; build a TV-local 5.1.2 stream URL</div></div><input type="url" tabindex="0" id="movieUrl" placeholder="http://192.0.2.10:8096/.../movie.mkv"></div>\n' +
        '  <div class="row"><div><div class="lbl">Seek Start Offset (sec)</div><div class="hint">Optional seek offset via MKV Cues / MP4 stss + upstream HTTP Range (0 = beginning)</div></div><input type="number" tabindex="0" id="movieStart" min="0" max="36000" step="10" value="0"></div>\n' +
        '  <div class="row"><span class="lbl">Generated TV-Local Movie Stream URL</span><span id="urlMovieBuilt" class="mono">-</span></div>\n' +
        '  <div class="actions"><button type="button" tabindex="0" id="btnProbeUrl">Probe Movie URL</button></div>\n' +
        '  <div class="hint" style="margin-top:6px">Note: Direct connections from other LAN devices to the proxy port are rejected with HTTP 403 (TV-local only). Set soundbar to STANDARD mode (AI/Adaptive/Surround OFF) to verify discrete TFL/TFR height separation.</div>\n' +
        '</div>\n' +
        '<div class="card">\n' +
        '  <h2>Preflight, Self-Test &amp; Read-Only Diagnostics</h2>\n' +
        '  <div class="actions"><button type="button" tabindex="0" id="btnDiag">Collect Read-Only Diagnostics</button></div>\n' +
        '  <pre id="diagOut">Click Run Preflight or Run 5.1.2 Self-Test to verify /usr/lib/libopus.so.0, Phase 1.5 decoders, and IAMF 5.1.2 muxing.</pre>\n' +
        '</div>\n' +
        '<script>\n' +
        '(function(){\n' +
        '  var base = location.pathname.replace(/\\/ui\\/?$/, "");\n' +
        '  var lastPort = 47622;\n' +
        '  var lastLanIp = null;\n' +
        '  function $(id){ return document.getElementById(id); }\n' +
        '  function setMsg(t){ $("msg").textContent = t || ""; }\n' +
        '  function api(method, sub, body){\n' +
        '    var opts = { method: method, headers: {} };\n' +
        '    if (body !== undefined){ opts.headers["Content-Type"] = "application/json"; opts.body = JSON.stringify(body); }\n' +
        '    return fetch(base + "/" + sub, opts).then(function(r){\n' +
        '      return r.json().then(function(j){ if (!r.ok) throw new Error(j && j.error || ("HTTP " + r.status)); return j; });\n' +
        '    });\n' +
        '  }\n' +
        '  function bindAction(btn, fn){\n' +
        '    if (!btn) return;\n' +
        '    var busy = false;\n' +
        '    var lastTs = 0;\n' +
        '    function invoke(ev){\n' +
        '      var now = Date.now();\n' +
        '      if (busy || (now - lastTs < 300)) return;\n' +
        '      lastTs = now;\n' +
        '      busy = true;\n' +
        '      btn.disabled = true;\n' +
        '      var p;\n' +
        '      try { p = fn(ev); } catch (err) { setMsg("Error: " + (err && err.message || err)); busy = false; btn.disabled = false; return; }\n' +
        '      Promise.resolve(p).then(function(){ busy = false; btn.disabled = false; }, function(){ busy = false; btn.disabled = false; });\n' +
        '    }\n' +
        '    btn.addEventListener("click", function(ev){ invoke(ev); });\n' +
        '    btn.addEventListener("keydown", function(ev){\n' +
        '      var k = ev.key || "";\n' +
        '      var kc = ev.keyCode || 0;\n' +
        '      if (k === "Enter" || k === " " || kc === 13 || kc === 32){\n' +
        '        ev.preventDefault();\n' +
        '        invoke(ev);\n' +
        '      }\n' +
        '    });\n' +
        '  }\n' +
        '  function updateBuiltMovieUrl(){\n' +
        '    var raw = String($("movieUrl").value || "").replace(/^\\s+|\\s+$/g, "");\n' +
        '    if (!raw){ $("urlMovieBuilt").textContent = "-"; return; }\n' +
        '    var host = lastLanIp || "127.0.0.1";\n' +
        '    var startSec = parseInt($("movieStart").value, 10) || 0;\n' +
        '    var layoutMode = ($("cfgLayoutMode") && $("cfgLayoutMode").value) || "auto-714";\n' +
        '    var upmix = $("cfgUpmix").value || "diffuse-height";\n' +
        '    var plain71 = ($("cfgPlain71") && $("cfgPlain71").value) || "native-710-iamf";\n' +
        '    var u = "http://" + host + ":" + lastPort + "/stream.mp4?url=" + encodeURIComponent(raw) + "&layoutMode=" + encodeURIComponent(layoutMode) + "&upmix=" + encodeURIComponent(upmix) + "&plain71=" + encodeURIComponent(plain71);\n' +
        '    if ($("cfgDtsXObjects") && $("cfgDtsXObjects").checked) u += "&dtsxObjects=1";\n' +
        '    if (startSec > 0) u += "&start=" + String(startSec);\n' +
        '    $("urlMovieBuilt").textContent = u;\n' +
        '  }\n' +
        '  function formatDecodersChip(pf){\n' +
        '    if (!pf || !pf.decoders) return { text: "not checked", cls: "chip" };\n' +
        '    var d = pf.decoders;\n' +
        '    var list = [];\n' +
        '    if (d.truehd) list.push("TrueHD");\n' +
        '    if (d.dts) list.push("DTS/XLL");\n' +
        '    if (d.eac3) list.push("E-AC-3");\n' +
        '    if (d.ac3) list.push("AC-3");\n' +
        '    if (d.flac) list.push("FLAC");\n' +
        '    if (d.aac) list.push("AAC");\n' +
        '    if (!list.length) return { text: "PCM/Opus only (" + (pf.decoderBackend || "none") + ")", cls: "chip warn" };\n' +
        '    return { text: list.join(", ") + " [" + (pf.decoderBackend || "native") + "]", cls: "chip ok" };\n' +
        '  }\n' +
        '  function renderStatus(st){\n' +
        '    lastPort = st.listenPort || 47622;\n' +
        '    lastLanIp = st.lanIp || null;\n' +
        '    var proxyChip = $("stProxy");\n' +
        '    proxyChip.textContent = st.proxyListening ? ("listening :" + st.listenPort + " (local-only)") : (st.enabled ? "starting" : "disabled");\n' +
        '    proxyChip.className = "chip " + (st.proxyListening ? "ok" : (st.enabled ? "warn" : ""));\n' +
        '    var hChip = $("stHelper");\n' +
        '    var hActive = st.helperUnitState === "active" || st.helperUnitState === "activating";\n' +
        '    hChip.textContent = hActive ? ("active (" + st.helperUnitState + ")") : ("idle (0 MB RAM" + (st.helperStaged ? " · staged" : "") + ")");\n' +
        '    hChip.className = "chip " + (hActive ? "ok" : "");\n' +
        '    var pf = st.lastPreflight || null;\n' +
        '    var oChip = $("stOpus");\n' +
        '    if (!pf){\n' +
        '      oChip.textContent = "not checked";\n' +
        '      oChip.className = "chip";\n' +
        '      $("warnOpus").className = "banner";\n' +
        '    } else if (pf.opusAvailable){\n' +
        '      oChip.textContent = (pf.opusVersion || "libopus.so.0") + " (OK)";\n' +
        '      oChip.className = "chip ok";\n' +
        '      $("warnOpus").className = "banner";\n' +
        '    } else {\n' +
        '      oChip.textContent = pf.opusError || "missing libopus.so.0";\n' +
        '      oChip.className = "chip err";\n' +
        '      $("warnOpus").className = "banner show";\n' +
        '    }\n' +
        '    var dc = formatDecodersChip(pf);\n' +
        '    $("stDecoders").textContent = dc.text;\n' +
        '    $("stDecoders").className = dc.cls;\n' +
        '    var smMode = st.spatialMode || "idle";\n' +
        '    var smChip = $("stSpatialMode");\n' +
        '    if (smChip){\n' +
        '      smChip.textContent = smMode + (st.spatialDetail ? (" (" + st.spatialDetail + ")") : "");\n' +
        '      var is3d = smMode === "dtsx-xllx-714" || smMode === "dtsx-mda-obj" || smMode === "truehd-oamd";\n' +
        '      smChip.className = "chip " + (is3d ? "ok" : (smMode === "bed-upmix" ? "warn" : ""));\n' +
        '    }\n' +
        '    $("stCpu").textContent = pf ? (String(pf.cpuCores || "?") + " cores · " + (pf.architecture || "?") + (pf.cpuModel ? " (" + pf.cpuModel + ")" : "")) : "-";\n' +
        '    var abState = st.audioBridgeState || "inactive";\n' +
        '    var abChip = $("stAudio");\n' +
        '    abChip.textContent = "audio-bridge: " + abState;\n' +
        '    abChip.className = "chip " + (abState === "active" ? "ok" : (abState === "failed" ? "warn" : ""));\n' +
        '    $("stStreams").textContent = String(st.activeStreams || 0) + " active / " + String(st.totalStreamsServed || 0) + " served";\n' +
        '    var urls = st.endpoints || {};\n' +
        '    $("urlLoopTest").textContent = urls.loopbackTest || "-";\n' +
        '    $("urlLanTest").textContent = urls.lanTest || "(no LAN IP detected)";\n' +
        '    $("urlLoopLive").textContent = urls.loopbackLive || "-";\n' +
        '    $("urlRemux").textContent = urls.remuxTemplate || "-";\n' +
        '    var cfg = st.config || {};\n' +
        '    $("cfgEnabled").checked = Boolean(cfg.enabled);\n' +
        '    $("cfgPort").value = cfg.listenPort != null ? cfg.listenPort : 47622;\n' +
        '    $("cfgBitrate").value = cfg.bitrateKbps != null ? cfg.bitrateKbps : 640;\n' +
        '    $("cfgIdle").value = cfg.idleTimeoutSec != null ? cfg.idleTimeoutSec : 15;\n' +
        '    $("cfgVideo").checked = cfg.includeTestVideo !== false;\n' +
        '    $("cfgDur").value = cfg.testDurationSec != null ? cfg.testDurationSec : 18;\n' +
        '    if ($("cfgLayoutMode")) $("cfgLayoutMode").value = cfg.layoutMode || "auto-714";\n' +
        '    $("cfgUpmix").value = cfg.upmixMode || "diffuse-height";\n' +
        '    if ($("cfgPlain71")) $("cfgPlain71").value = cfg.plain71Mode || "native-710-iamf";\n' +
        '    if ($("cfgDtsXObjects")) $("cfgDtsXObjects").checked = Boolean(cfg.enableDtsXObjects);\n' +
        '    $("cfgSwPp").checked = cfg.systemWidePpWhitelist !== false;\n' +
        '    $("cfgSwAll").checked = Boolean(cfg.systemWideAllSw);\n' +
        '    $("cfgSwProfile").value = cfg.systemWidePatchProfile || "phase2c";\n' +
        '    var swOn = Boolean(st.systemWideMode);\n' +
        '    var swModeChip = $("stSwMode");\n' +
        '    swModeChip.textContent = swOn ? "ACTIVE (muse-server + /dev/shm)" : "off (on-demand proxy only)";\n' +
        '    swModeChip.className = "chip " + (swOn ? "ok" : "");\n' +
        '    var swVer = st.systemWideVerify || null;\n' +
        '    var swSt = st.systemWideState || null;\n' +
        '    var swPatchChip = $("stSwPatch");\n' +
        '    if (swSt && swSt.patch){\n' +
        '      swPatchChip.textContent = swSt.patch.ok ? ("patched (" + (swSt.patch.firmwareId || "s95h") + " · " + swSt.patch.appliedPatches + " sites)") : (swSt.patch.message || "error");\n' +
        '      swPatchChip.className = "chip " + (swSt.patch.ok ? "ok" : "err");\n' +
        '    } else if (swVer){\n' +
        '      swPatchChip.textContent = swVer.otaSupported ? ((swVer.isPatched ? "patched" : "stock-clean") + " (" + (swVer.firmwareId || "s95h") + ")") : ("OTA blocked: " + (swVer.message || ""));\n' +
        '      swPatchChip.className = "chip " + (swVer.otaSupported ? "ok" : "err");\n' +
        '    } else {\n' +
        '      swPatchChip.textContent = "not checked";\n' +
        '      swPatchChip.className = "chip";\n' +
        '    }\n' +
        '    var pp = st.ppWhitelist || null;\n' +
        '    var ppChip = $("stSwPp");\n' +
        '    if (!pp){ ppChip.textContent = "not checked"; ppChip.className = "chip"; }\n' +
        '    else if (pp.mounted){ ppChip.textContent = "mounted (HTTP -> muse-server)"; ppChip.className = "chip ok"; }\n' +
        '    else if (pp.available){ ppChip.textContent = "stock (" + (pp.path || "") + ")"; ppChip.className = "chip"; }\n' +
        '    else { ppChip.textContent = pp.reason || "unavailable"; ppChip.className = "chip warn"; }\n' +
        '    var cb = st.circuitBreaker || (swSt && swSt.circuitBreaker) || null;\n' +
        '    var cbChip = $("stSwCb");\n' +
        '    if (cb && cb.tripped){ cbChip.textContent = "TRIPPED: " + (cb.reason || "crash-loop"); cbChip.className = "chip err"; }\n' +
        '    else { cbChip.textContent = "armed (restarts=" + String((cb && cb.restartsInWindow) || 0) + "/2 in 120s)"; cbChip.className = "chip"; }\n' +
        '    var wmChip = $("stAlsaWm");\n' +
        '    var wm = st.alsaWatermark || (swSt && swSt.alsaWatermark) || null;\n' +
        '    if (wmChip){\n' +
        '      if (!wm){ wmChip.textContent = "untouched (0 writes)"; wmChip.className = "chip"; }\n' +
        '      else { wmChip.textContent = String(wm.state || "untouched") + " (writes=" + String(wm.writeCount || 0) + ", restores=" + String(wm.restoreCount || 0) + ")"; wmChip.className = "chip " + (wm.modified ? "warn" : "ok"); }\n' +
        '    }\n' +
        '    var sc = swSt && swSt.sidecar;\n' +
        '    var bc = sc && sc.breadcrumbs;\n' +
        '    var bcTxt = bc ? (" · bc[stage=" + bc.lastStage + " enter=" + bc.hookEntered + " attach=" + bc.hookAttached + " rmRet=" + (bc.getResourceRet !== undefined ? bc.getResourceRet : -1) + " srcQ=" + (bc.srcQueries || 0) + " caps=" + bc.probeCaps + "(ret=" + (bc.capsPushRet !== undefined ? bc.capsPushRet : -1) + ") bufs=" + bc.probeBuffers + " pushes=" + bc.probePushes + "(flow=" + (bc.lastPushFlow !== undefined ? bc.lastPushFlow : "?") + ",err=" + (bc.pushErrors || 0) + ")]") : "";\n' +
        '    $("stSwStats").textContent = sc ? ("layout=" + (sc.activeIamfLayout || "5.1.2") + " · mode=" + (sc.spatialMode || "bed-upmix") + " · framesIn=" + sc.totalFramesIn + " · tusOut=" + sc.totalTusOut + " · " + sc.inChannels + "ch@" + sc.inSampleRate + "Hz · " + (sc.encoderBackend || "libopus") + bcTxt) : "-";\n' +
        '    updateBuiltMovieUrl();\n' +
        '  }\n' +
        '  function loadStatus(){ return api("GET", "status").then(renderStatus, function(e){ setMsg("Status error: " + e.message); }); }\n' +
        '  function readForm(){\n' +
        '    return {\n' +
        '      enabled: $("cfgEnabled").checked,\n' +
        '      listenPort: Number($("cfgPort").value || 47622),\n' +
        '      bitrateKbps: Number($("cfgBitrate").value || 640),\n' +
        '      idleTimeoutSec: Number($("cfgIdle").value || 15),\n' +
        '      includeTestVideo: $("cfgVideo").checked,\n' +
        '      testDurationSec: Number($("cfgDur").value || 18),\n' +
        '      layoutMode: ($("cfgLayoutMode") && $("cfgLayoutMode").value) || "auto-714",\n' +
        '      upmixMode: $("cfgUpmix").value,\n' +
        '      plain71Mode: ($("cfgPlain71") && $("cfgPlain71").value) || "native-710-iamf",\n' +
        '      enableDtsXObjects: Boolean($("cfgDtsXObjects") && $("cfgDtsXObjects").checked),\n' +
        '      systemWidePpWhitelist: $("cfgSwPp").checked,\n' +
        '      systemWideAllSw: $("cfgSwAll").checked,\n' +
        '      systemWidePatchProfile: $("cfgSwProfile").value || "phase2c"\n' +
        '    };\n' +
        '  }\n' +
        '  bindAction($("btnRefresh"), function(){ setMsg("Refreshing..."); return loadStatus().then(function(){ setMsg("Updated."); }); });\n' +
        '  bindAction($("btnSave"), function(){\n' +
        '    setMsg("Saving settings...");\n' +
        '    return api("POST", "config", readForm()).then(function(st){ renderStatus(st); setMsg("Settings applied."); }, function(e){ setMsg("Save failed: " + e.message); });\n' +
        '  });\n' +
        '  bindAction($("btnPreflight"), function(){\n' +
        '    setMsg("Running one-shot libopus + Phase 1.5 decoder preflight...");\n' +
        '    return api("POST", "preflight", {}).then(function(r){\n' +
        '      $("diagOut").textContent = JSON.stringify(r, null, 2);\n' +
        '      setMsg(r.opusAvailable ? ("Preflight OK: " + (r.opusVersion || "libopus.so.0") + " · decoders: " + (r.decoderBackend || "none")) : ("Preflight failed: " + (r.opusError || "unavailable")));\n' +
        '      return loadStatus();\n' +
        '    }, function(e){ setMsg("Preflight error: " + e.message); });\n' +
        '  });\n' +
        '  bindAction($("btnSelfTest"), function(){\n' +
        '    setMsg("Running in-RAM 5.1.2 IAMF_OPUS encode + fMP4 self-test...");\n' +
        '    return api("POST", "self-test", {}).then(function(r){\n' +
        '      $("diagOut").textContent = JSON.stringify(r, null, 2);\n' +
        '      setMsg(r.ok ? ("Self-test PASS (" + r.fmp4Bytes + " B fMP4, " + r.temporalUnits + " TUs)") : ("Self-test failed: " + (r.error || "error")));\n' +
        '      return loadStatus();\n' +
        '    }, function(e){ setMsg("Self-test error: " + e.message); });\n' +
        '  });\n' +
        '  bindAction($("btnStopHelper"), function(){\n' +
        '    setMsg("Stopping helper & cleaning tmpfs...");\n' +
        '    return api("POST", "stop-helper", {}).then(function(){ setMsg("Helper stopped (0 MB RAM)."); return loadStatus(); }, function(e){ setMsg("Stop error: " + e.message); });\n' +
        '  });\n' +
        '  bindAction($("btnProbeUrl"), function(){\n' +
        '    var u = String($("movieUrl").value || "").replace(/^\\s+|\\s+$/g, "");\n' +
        '    if (!u){ setMsg("Enter an http:// or https:// movie URL first."); return; }\n' +
        '    updateBuiltMovieUrl();\n' +
        '    setMsg("Probing movie container & audio tracks...");\n' +
        '    return api("POST", "probe-url", { url: u }).then(function(r){\n' +
        '      $("diagOut").textContent = JSON.stringify(r, null, 2);\n' +
        '      setMsg(r.ok ? ("Probe OK: " + (r.container || "?") + " · audio=" + (r.selectedAudioCodec || "?") + " (" + (r.selectedAudioChannels || "?") + "ch)") : ("Probe failed: " + (r.error || "error")));\n' +
        '    }, function(e){ setMsg("Probe error: " + e.message); });\n' +
        '  });\n' +
        '  bindAction($("btnDiag"), function(){\n' +
        '    setMsg("Collecting read-only diagnostics...");\n' +
        '    return api("POST", "diagnostics/report", {}).then(function(r){ $("diagOut").textContent = r.report || ""; setMsg("Diagnostics ready."); }, function(e){ setMsg("Diagnostics error: " + e.message); });\n' +
        '  });\n' +
        '  bindAction($("btnSwVerify"), function(){\n' +
        '    setMsg("Verifying S95H binaries & PlusPlayer whitelist...");\n' +
        '    return api("POST", "system-wide/verify", {}).then(function(r){\n' +
        '      $("diagOut").textContent = JSON.stringify(r, null, 2);\n' +
        '      setMsg(r.ok ? ("Verify OK: " + (r.verify && r.verify.firmwareId || "s95h") + " (" + (r.verify && r.verify.message || "") + ")") : ("Verify warning: " + (r.verify && r.verify.message || "unsupported")));\n' +
        '      return loadStatus();\n' +
        '    }, function(e){ setMsg("Verify error: " + e.message); });\n' +
        '  });\n' +
        '  bindAction($("btnSwEnable"), function(){\n' +
        '    setMsg("Enabling System-Wide Eclipsa Audio...");\n' +
        '    return api("POST", "system-wide/enable", { systemWidePpWhitelist: $("cfgSwPp").checked, systemWideAllSw: $("cfgSwAll").checked, systemWidePatchProfile: $("cfgSwProfile").value || "phase2c", layoutMode: ($("cfgLayoutMode") && $("cfgLayoutMode").value) || "auto-714", plain71Mode: ($("cfgPlain71") && $("cfgPlain71").value) || "native-710-iamf", upmixMode: ($("cfgUpmix") && $("cfgUpmix").value) || "diffuse-height", enableDtsXObjects: Boolean($("cfgDtsXObjects") && $("cfgDtsXObjects").checked) }).then(function(st){\n' +
        '      renderStatus(st);\n' +
        '      $("diagOut").textContent = JSON.stringify(st.systemWideState || st, null, 2);\n' +
        '      setMsg("System-Wide Eclipsa Audio ENABLED.");\n' +
        '    }, function(e){ setMsg("Enable blocked/failed: " + e.message); return loadStatus(); });\n' +
        '  });\n' +
        '  bindAction($("btnSwDisable"), function(){\n' +
        '    setMsg("Disabling System-Wide Eclipsa & restoring stock muse-server...");\n' +
        '    return api("POST", "system-wide/disable", {}).then(function(st){\n' +
        '      renderStatus(st);\n' +
        '      setMsg("Restored to 100% stock (0 MB idle).");\n' +
        '    }, function(e){ setMsg("Disable error: " + e.message); return loadStatus(); });\n' +
        '  });\n' +
        '  $("movieUrl").addEventListener("input", updateBuiltMovieUrl);\n' +
        '  $("movieStart").addEventListener("input", updateBuiltMovieUrl);\n' +
        '  $("cfgUpmix").addEventListener("change", updateBuiltMovieUrl);\n' +
        '  if ($("cfgLayoutMode")) $("cfgLayoutMode").addEventListener("change", updateBuiltMovieUrl);\n' +
        '  if ($("cfgPlain71")) $("cfgPlain71").addEventListener("change", updateBuiltMovieUrl);\n' +
        '  if ($("cfgDtsXObjects")) $("cfgDtsXObjects").addEventListener("change", updateBuiltMovieUrl);\n' +
        '  loadStatus();\n' +
        '})();\n' +
        '</script>\n' +
        '</body>\n' +
        '</html>\n';
}

module.exports = {
    renderPage: renderPage
};
