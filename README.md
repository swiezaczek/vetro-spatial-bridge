# vetro-spatial-bridge

Standalone, on-demand, 100% RAM-only **5.1.2 `IAMF_OPUS` fMP4** Vetro Shard for **Samsung Tizen 9+ / 2025–2026 Eclipsa Audio TVs** (verified live on Samsung S95H `T-RSMFDEUC-0090` + HW-Q995GH soundbar over eARC — lights up **"Eclipsa Audio"** / `PT Format[PS IAMF]` with true `TFL`/`TFR` up-firing height separation).

## Highlights (`v0.2.0-beta.1` — Phase 1.5)

- **Strict On-Demand Execution (0 MB Helper RAM / 0.0% CPU at Idle):**
  - No background `.NET` process while idle and **no Control Center card** (Shard UI tab only).
  - Pre-stages `spatial-bridge.dll` in RAM tmpfs (`/tmp/vetro-spatial-bridge`) when enabled for fast cold start while running **0 processes / 0% CPU** at idle; helper starts only on active stream/preflight/self-test requests and auto-exits after `idleTimeoutSec` (default `15 s`).
- **Phase 1.5 Real-Time Movie Transcoding (0 KB Bundled Native Codecs):**
  - Decodes **TrueHD / MLP**, **DTS / DTS-HD MA / DTS:X (XLL)**, **E-AC-3**, **AC-3**, **FLAC**, **AAC**, **Opus**, and **PCM** in-process via the TV's system ARM NEON decoders (Tier 1 zero-struct-offset GStreamer 1.0 `ffdec_truehd`/`ffdec_dca`/`ffdec_eac3`/`ffdec_ac3` + `audioconvert`; Tier 2 direct `libavcodec.so.60` / `libavutil.so.58` fallback).
  - Encodes 5-substream 5.1.2 Opus (`3 coupled + 2 mono`, 48 kHz, 20 ms) via P/Invoke to system `/usr/lib/libopus.so.0` + RFC 6716 Appendix B self-delimiting packet splitter.
  - Zero-reencode video passthrough (**HEVC / H.264 / AV1**, preserving 4K HDR10/HDR10+) for both **Matroska/MKV** (with lacing, header-stripping restoration, and `SeekHead`/`Cues` HTTP `Range` seek) and **MP4/M4V/MOV** (`moov` at start or tail, B-frame `ctts`, `stss` keyframe seek).
  - Three 7.1/5.1 → 5.1.2 spatial height mapping modes: `elevate-surrounds` (250 Hz HPF ambient height cues on `TFL`/`TFR`, default), `rear-to-height` (1:1 `BL`/`BR` → `TFL`/`TFR`), and `direct`.
- **Tizen 9+ WRT Local-Only Guard (`address.isLocal`) & Zero Side Effects:**
  - Enforces TV-local connections (`127.0.0.0/8`, `::1`, and the TV's own active LAN IP; external LAN peers receive HTTP `403`).
  - **0 ALSA writes**, **0 persistent flash writes**, **0 `nproc` calls** (reads `/proc/cpuinfo`), TV remote D-pad focus + Enter/OK accessible UI, and clean coexistence with `vetro-audio-bridge`.

## Endpoints (TV-Local Only, Default Port `47622`)

- `GET /health` — instant Node health response (0 helper spawns)
- `GET /test-512.mp4` — live-generated 5.1.2 Channel-ID fMP4 clip (`FL, FR, FC, LFE, SL, SR, TFL, TFR`) with `HEAD` and HTTP `Range` (`206 Partial Content`) support
- `GET /live-512.mp4` — continuous chunked 5.1.2 Channel-ID fMP4 stream
- `GET /probe?url=<http(s)://...>` — fast container, video, audio track, and Atmos / DTS-HD MA / DTS:X probe
- `GET /stream.mp4?url=<http(s)://...>&start=<sec>&upmix=<mode>&bitrate=<kbps>&audioTrack=<n>` — live streaming MKV / MP4 / WAV remux + real-time 5.1.2 `IAMF_OPUS` fMP4 transcode with HTTP `Range` seek

## Build & Offline Verification

```powershell
# 1. Build Release helper & pack .vplugin (validated via Vetro plugin-host.js checkBundle())
node pack.cjs

# 2. Run C# offline unit & integration tests
dotnet run --project helper-tests/SpatialBridge.Tests.csproj -c Release

# 3. Run Node.js ES5, CSP, address.isLocal, checkBundle, and FFmpeg 9.0.1 TrueHD/DTS/E-AC-3 MKV & MP4 tests
node test.cjs
```
