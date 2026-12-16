# Changelog

## 0.2.0-beta.1 (2026-12-16) — Phase 1.5 Real-Time Movie Decoders & Live Feedback Fixes

- **Phase 1.5 Real-Time Movie Transcoding (`MKV` & `MP4` → 5.1.2 `IAMF_OPUS` fMP4):**
  - Added 0-KB in-process P/Invoke decoder chain for **TrueHD / MLP**, **DTS / DTS-HD MA / DTS:X (XLL)**, **E-AC-3**, **AC-3**, **FLAC**, **AAC**, and **Opus**: Tier 1 zero-struct-offset GStreamer 1.0 (`libgstreamer-1.0.so.0` + `libgstapp-1.0.so.0` + `ffdec_truehd`/`ffdec_dca`/`ffdec_eac3`/`ffdec_ac3` + `audioconvert`), Tier 2 direct `libavcodec.so.60` / `libavutil.so.58` fallback.
  - Added full **MP4/M4V/MOV demuxer** (`moov` at start or tail via HTTP `Range`, `avc1`/`hvc1`/`hev1`/`av01` zero-reencode video passthrough with B-frame `ctts`, `stss` keyframe seek via `?start=<sec>`).
  - Upgraded **Matroska/MKV demuxer** with all 3 MKV lacing modes (Xiph, Fixed-size, EBML), `ContentEncodings` header-stripping restoration, `SeekHead`+`Cues` HTTP `Range` seek (`?start=<sec>`), automatic best-spatial-track selection, and Atmos / DTS-HD MA / DTS:X bitstream metadata inspection (`/probe` & UI `Probe Movie URL`).
  - Added 3 selectable 7.1/5.1 → 5.1.2 spatial height mapping modes: `elevate-surrounds` (250 Hz HPF atmospheric cues to `TFL`/`TFR`, default), `rear-to-height` (1:1 `BL`/`BR` → `TFL`/`TFR`), and `direct`.
- **Live S95H Feedback Fixes:**
  - **Faster cold start:** background RAM tmpfs pre-staging of `spatial-bridge.dll` on proxy enable (still 0 helper processes / 0% CPU / 0 .NET RAM at idle), hoisted `ChannelId512Generator` loop math, Opus `complexity=3`, `DOTNET_ReadyToRun=1`, and 75 ms readiness polling.
  - **TV remote / D-pad Web UI fix:** added `type="button"`, `tabindex="0"`, high-contrast `:focus`/`:focus-visible` rings, and unified `click` + `keydown` (`Enter` / `Space` / `keyCode 13`) debounced handler on all buttons including `Run 5.1.2 Self-Test`.
  - **Coexistence chip fix:** stale `vetro-audio-bridge.service` `failed` state with `MainPID=0` and `0` mounts is now normalized to `inactive`.

## 0.1.0-beta.1 (2026-12-16)

- Initial MVP standalone Vetro Shard (`spatial-bridge`) for Samsung Tizen 9+ / S95H Eclipsa Audio 5.1.2 `IAMF_OPUS` over eARC.
- Verified live on Samsung S95H (`T-RSMFDEUC-0090`) + HW-Q995GH ("Eclipsa Audio" indicator, discrete `TFL`/`TFR` up-firing height separation, `PT Format[PS IAMF]`, 0 ALSA writes, automatic idle exit).
