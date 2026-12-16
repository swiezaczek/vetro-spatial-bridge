'use strict';

function renderPage(version) {
    var safeVer = String(version || '0.1.0-beta.1').replace(/[^0-9A-Za-z._-]/g, '');
    return '<!DOCTYPE html>\n' +
        '<html lang="en">\n' +
        '<head>\n' +
        '<meta charset="utf-8">\n' +
        '<meta name="viewport" content="width=device-width,initial-scale=1">\n' +
        '<meta name="color-scheme" content="light dark">\n' +
        '<title>Spatial Audio Bridge (5.1.2 IAMF)</title>\n' +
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
        '.actions{display:flex;flex-wrap:wrap;gap:6px;margin-top:8px}\n' +
        'button{background:var(--bg);color:var(--text);border:1px solid var(--border);border-radius:8px;padding:7px 11px;font:inherit;font-size:13px;font-weight:600;cursor:pointer}\n' +
        'button.primary{background:var(--accent);border-color:var(--accent);color:#061318}\n' +
        'button:disabled,input:disabled,select:disabled{opacity:.45;cursor:not-allowed}\n' +
        'select,input[type=number]{background:var(--bg);color:var(--text);border:1px solid var(--border);border-radius:8px;padding:5px 8px;font:inherit}\n' +
        'input[type=number]{width:92px;text-align:right}\n' +
        '.mono{font:12px/1.4 ui-monospace,Consolas,monospace;word-break:break-all}\n' +
        '.banner{display:none;margin-bottom:12px;padding:10px 12px;border-radius:10px;border:1px solid var(--err);background:rgba(239,68,68,0.12);color:var(--err);font-size:13px}\n' +
        '.banner.show{display:block}\n' +
        'pre{margin:8px 0 0;padding:10px;background:var(--bg);border:1px solid var(--border);border-radius:8px;max-height:240px;overflow:auto;font:12px/1.4 ui-monospace,Consolas,monospace;white-space:pre-wrap}\n' +
        '#msg{margin-top:8px;font-size:13px;min-height:18px;color:var(--muted)}\n' +
        '</style>\n' +
        '</head>\n' +
        '<body>\n' +
        '<h1>Spatial Audio Bridge <span class="hint">v' + safeVer + ' · 5.1.2 IAMF_OPUS</span></h1>\n' +
        '<p class="sub">On-demand, 100% RAM-only 5.1.2 Eclipsa/IAMF fMP4 bridge for Samsung Tizen 9+ eARC. P/Invoke system /usr/lib/libopus.so.0, zero ALSA writes, 0 MB idle helper RAM.</p>\n' +
        '<div id="warnOpus" class="banner" role="alert">System /usr/lib/libopus.so.0 not detected during preflight. Live IAMF Opus encoding requires system libopus.so.0 (present on Samsung S95H / Tizen 9+ Eclipsa models).</div>\n' +
        '<div class="grid">\n' +
        '  <div class="card">\n' +
        '    <h2>On-Demand Status &amp; Coexistence</h2>\n' +
        '    <div class="row"><span class="lbl">Local Proxy Listener</span><span id="stProxy" class="chip">Loading...</span></div>\n' +
        '    <div class="row"><span class="lbl">.NET Helper (On-Demand)</span><span id="stHelper" class="chip">idle (0 MB RAM)</span></div>\n' +
        '    <div class="row"><span class="lbl">System libopus.so.0</span><span id="stOpus" class="chip">not checked</span></div>\n' +
        '    <div class="row"><span class="lbl">CPU Cores (/proc/cpuinfo)</span><span id="stCpu" class="mono">-</span></div>\n' +
        '    <div class="row"><span class="lbl">Audio Bridge Coexistence</span><span id="stAudio" class="chip">-</span></div>\n' +
        '    <div class="row"><span class="lbl">Active Streams / Served</span><span id="stStreams" class="mono">0 / 0</span></div>\n' +
        '    <div class="actions">\n' +
        '      <button id="btnRefresh">Refresh</button>\n' +
        '      <button id="btnPreflight" class="primary">Run Preflight</button>\n' +
        '      <button id="btnSelfTest">Run 5.1.2 Self-Test</button>\n' +
        '      <button id="btnStopHelper">Stop Helper Now</button>\n' +
        '    </div>\n' +
        '    <div id="msg"></div>\n' +
        '  </div>\n' +
        '  <div class="card">\n' +
        '    <h2>On-Demand fMP4 Proxy Settings</h2>\n' +
        '    <div class="row"><div><div class="lbl">Enable Local HTTP Proxy <span class="chip ok">On-Demand</span></div><div class="hint">Listens for TV-local requests only (address.isLocal: 127.0.0.0/8, ::1, TV own IP for Tizen 9+ WRT). Spawns helper only during active streams.</div></div><input type="checkbox" id="cfgEnabled"></div>\n' +
        '    <div class="row"><div><div class="lbl">Proxy Listen Port</div><div class="hint">TV-local endpoint port (default 47622; helper uses port+1 on loopback)</div></div><input type="number" id="cfgPort" min="1024" max="65534" step="1"></div>\n' +
        '    <div class="row"><div><div class="lbl">Opus 5.1.2 Total Bitrate (kbps)</div><div class="hint">5 substreams (3 coupled + 2 mono, 48 kHz, 20 ms). Recommended: 640 kbps</div></div><input type="number" id="cfgBitrate" min="192" max="1024" step="32"></div>\n' +
        '    <div class="row"><div><div class="lbl">Helper Idle Auto-Exit (sec)</div><div class="hint">Helper terminates completely after N idle seconds (0 MB RAM / 0% CPU)</div></div><input type="number" id="cfgIdle" min="5" max="120" step="5"></div>\n' +
        '    <div class="row"><div><div class="lbl">Include Minimal H.264 Video in Test Stream</div><div class="hint">Recommended ON for Samsung AVPlay / PlusPlayer compatibility</div></div><input type="checkbox" id="cfgVideo"></div>\n' +
        '    <div class="row"><div><div class="lbl">5.1.2 Test Clip Duration (sec)</div><div class="hint">Default 18 s (2 s intro chime + 8 x 2 s FL/FR/FC/LFE/SL/SR/TFL/TFR)</div></div><input type="number" id="cfgDur" min="6" max="60" step="2"></div>\n' +
        '    <div class="row"><div><div class="lbl">Source PCM Upmix Mapping</div><div class="hint">Direct maps 8-ch PCM 1:1; Elevate routes surround cues to TFL/TFR for 5.1 sources</div></div><select id="cfgUpmix"><option value="direct">Direct (5.1.2 / 7.1 bed)</option><option value="elevate-surrounds">Elevate Surrounds (5.1 -> 5.1.2)</option></select></div>\n' +
        '    <div class="actions"><button id="btnSave" class="primary">Apply Settings</button></div>\n' +
        '  </div>\n' +
        '</div>\n' +
        '<div class="card" style="margin-bottom:14px">\n' +
        '  <h2>TV-Local Stream Endpoints (address.isLocal Enforced)</h2>\n' +
        '  <div class="row"><span class="lbl">5.1.2 Channel-ID fMP4 (Loopback)</span><span id="urlLoopTest" class="mono">-</span></div>\n' +
        '  <div class="row"><span class="lbl">5.1.2 Channel-ID fMP4 (Tizen 9 WRT TV IP)</span><span id="urlLanTest" class="mono">-</span></div>\n' +
        '  <div class="row"><span class="lbl">Live Continuous 5.1.2 Stream</span><span id="urlLoopLive" class="mono">-</span></div>\n' +
        '  <div class="row"><span class="lbl">Source Remux / Transcode Endpoint</span><span id="urlRemux" class="mono">-</span></div>\n' +
        '  <div class="hint" style="margin-top:6px">Note: Direct connections from other LAN devices to the proxy port are rejected with HTTP 403 (TV-local only). Set soundbar to STANDARD mode (AI/Adaptive/Surround OFF) to verify discrete TFL/TFR height separation.</div>\n' +
        '</div>\n' +
        '<div class="card">\n' +
        '  <h2>Preflight, Self-Test &amp; Read-Only Diagnostics</h2>\n' +
        '  <div class="actions"><button id="btnDiag">Collect Read-Only Diagnostics</button></div>\n' +
        '  <pre id="diagOut">Click Run Preflight or Run 5.1.2 Self-Test to verify /usr/lib/libopus.so.0 and IAMF 5.1.2 muxing.</pre>\n' +
        '</div>\n' +
        '<script>\n' +
        '(function(){\n' +
        '  var base = location.pathname.replace(/\\/ui\\/?$/, "");\n' +
        '  function $(id){ return document.getElementById(id); }\n' +
        '  function setMsg(t){ $("msg").textContent = t || ""; }\n' +
        '  function api(method, sub, body){\n' +
        '    var opts = { method: method, headers: {} };\n' +
        '    if (body !== undefined){ opts.headers["Content-Type"] = "application/json"; opts.body = JSON.stringify(body); }\n' +
        '    return fetch(base + "/" + sub, opts).then(function(r){\n' +
        '      return r.json().then(function(j){ if (!r.ok) throw new Error(j && j.error || ("HTTP " + r.status)); return j; });\n' +
        '    });\n' +
        '  }\n' +
        '  function renderStatus(st){\n' +
        '    var proxyChip = $("stProxy");\n' +
        '    proxyChip.textContent = st.proxyListening ? ("listening :" + st.listenPort + " (local-only)") : (st.enabled ? "starting" : "disabled");\n' +
        '    proxyChip.className = "chip " + (st.proxyListening ? "ok" : (st.enabled ? "warn" : ""));\n' +
        '    var hChip = $("stHelper");\n' +
        '    var hActive = st.helperUnitState === "active" || st.helperUnitState === "activating";\n' +
        '    hChip.textContent = hActive ? ("active (" + st.helperUnitState + ")") : "idle (0 MB RAM / 0% CPU)";\n' +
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
        '    $("stCpu").textContent = pf ? (String(pf.cpuCores || "?") + " cores · " + (pf.architecture || "?") + (pf.cpuModel ? " (" + pf.cpuModel + ")" : "")) : "-";\n' +
        '    $("stAudio").textContent = "audio-bridge: " + (st.audioBridgeState || "inactive");\n' +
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
        '    $("cfgUpmix").value = cfg.upmixMode || "direct";\n' +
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
        '      upmixMode: $("cfgUpmix").value\n' +
        '    };\n' +
        '  }\n' +
        '  $("btnRefresh").addEventListener("click", function(){ setMsg("Refreshing..."); loadStatus().then(function(){ setMsg("Updated."); }); });\n' +
        '  $("btnSave").addEventListener("click", function(){\n' +
        '    setMsg("Saving settings...");\n' +
        '    api("POST", "config", readForm()).then(function(st){ renderStatus(st); setMsg("Settings applied."); }, function(e){ setMsg("Save failed: " + e.message); });\n' +
        '  });\n' +
        '  $("btnPreflight").addEventListener("click", function(){\n' +
        '    setMsg("Running one-shot libopus + CPU preflight...");\n' +
        '    api("POST", "preflight", {}).then(function(r){\n' +
        '      $("diagOut").textContent = JSON.stringify(r, null, 2);\n' +
        '      setMsg(r.opusAvailable ? ("Preflight OK: " + (r.opusVersion || "libopus.so.0")) : ("Preflight failed: " + (r.opusError || "unavailable")));\n' +
        '      return loadStatus();\n' +
        '    }, function(e){ setMsg("Preflight error: " + e.message); });\n' +
        '  });\n' +
        '  $("btnSelfTest").addEventListener("click", function(){\n' +
        '    setMsg("Running in-RAM 5.1.2 IAMF_OPUS encode + fMP4 self-test...");\n' +
        '    api("POST", "self-test", {}).then(function(r){\n' +
        '      $("diagOut").textContent = JSON.stringify(r, null, 2);\n' +
        '      setMsg(r.ok ? ("Self-test PASS (" + r.fmp4Bytes + " B fMP4, " + r.temporalUnits + " TUs)") : ("Self-test failed: " + (r.error || "error")));\n' +
        '      return loadStatus();\n' +
        '    }, function(e){ setMsg("Self-test error: " + e.message); });\n' +
        '  });\n' +
        '  $("btnStopHelper").addEventListener("click", function(){\n' +
        '    setMsg("Stopping helper & cleaning tmpfs...");\n' +
        '    api("POST", "stop-helper", {}).then(function(){ setMsg("Helper stopped (0 MB RAM)."); return loadStatus(); }, function(e){ setMsg("Stop error: " + e.message); });\n' +
        '  });\n' +
        '  $("btnDiag").addEventListener("click", function(){\n' +
        '    setMsg("Collecting read-only diagnostics...");\n' +
        '    api("POST", "diagnostics/report", {}).then(function(r){ $("diagOut").textContent = r.report || ""; setMsg("Diagnostics ready."); }, function(e){ setMsg("Diagnostics error: " + e.message); });\n' +
        '  });\n' +
        '  loadStatus();\n' +
        '})();\n' +
        '</script>\n' +
        '</body>\n' +
        '</html>\n';
}

module.exports = {
    renderPage: renderPage
};
