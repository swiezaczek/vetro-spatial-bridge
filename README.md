# vetro-spatial-bridge

Standalone, RAM-only **7.1.4 / 7.1.0 / 5.1.2 `IAMF_OPUS`** Eclipsa Audio Vetro Shard for **Samsung Tizen 9+ / 2025–2026 TVs** (live-verified on Samsung S95H `T-RSMFDEUC-0090` + HW-Q995GH soundbar over eARC — lights up **"Eclipsa Audio"** with real height-channel separation, clean seek/pause-resume, and 0 crashes).

## Highlights (`v0.5.0-beta.1` — Full 7.1.4 IAMF + Discrete 7.1.0 Default + Phase 2c System-Wide 3D)

- **Full 7.1.4 IAMF Opus (`layoutMode`: `auto-714` default / `dual-512-stereo`):**
  - Renders true 3D object tracks (**Dolby TrueHD Atmos OAMD** + opt-in **DTS:X XLL-X / D0–D4** via standalone LGPL-2.1 `VetroDcaXll.dll`) to **7.1.4 IAMF** (4 discrete heights: `TFL`, `TFR`, `TBL`, `TBR`; 12 channels / 7 Opus substreams with automatic bitrate scaling), or `dual-512-stereo` when preferred.
  - Encodes via P/Invoke to the TV's signed NEON `/usr/lib/libopus.so.0` + RFC 6716 Appendix B self-delimiting packet splitter (0 KB bundled native Opus).
- **Default Discrete 7.1.0 IAMF for Plain 7.1 Tracks (`plain71Mode`):**
  - Default **`native-710-iamf`**: outputs discrete 7.1.0 IAMF (`FL/FR/FC/LFE/SL/SR/BL/BR`, zero height bleed) using a strictly scoped, reversible ALSA `"iamf watermark enable"` lease (auto-restored on EOS, idle, or shutdown; automatically falls back with 0 ALSA writes to `diffuse-height` if the control is unavailable).
  - Opt-out choices via `plain71Mode` (to avoid touching the ALSA watermark control altogether): **`diffuse-height`** (5.1.2 ambient diffuse height DSP) or **`purist-510`** (5.1.2 with silent height channels).
- **Phase 2c System-Wide True 3D (`muse-server` in-RAM COW, 3 MMF patches, 0 Flash Writes):**
  - Intercepts raw `audio/x-true-hd` and `audio/x-dts` streams directly in `muse-server` (only 3 `libmmfplayer.so.0.0.0` patches + fail-closed OTA guard + crash-loop circuit breaker), feeding `/dev/shm` sidecar for **real 3D TrueHD Atmos OAMD + opt-in DTS:X** across Samsung USB Media Player, Nuvio, Plex, and Jellyfin — while keeping Phase 2b as a selectable fallback profile.
- **Phase 1.5 On-Demand Local Proxy (0 MB Helper RAM / 0.0% CPU at Idle, No Control Center Card):**
  - Pre-stages `spatial-bridge.dll` + `VetroDcaXll.dll` in `/tmp/vetro-spatial-bridge`, starts only on active stream/preflight/self-test requests, and auto-exits after `idleTimeoutSec`.
  - Zero-reencode video passthrough (**HEVC / H.264 / AV1**, preserving 4K HDR10/HDR10+ and `>512 KiB` 4K IDR MKV peek) for MKV & MP4 with accurate `mvhd`/`mehd` duration and HTTP `Range` seek.
- **Tizen 9+ WRT Local-Only Guard (`address.isLocal`) & Clean Coexistence:**
  - Enforces TV-local connections (`127.0.0.0/8`, `::1`, and the TV's own active LAN IP; external peers receive HTTP `403`), **0 persistent flash writes**, **0 `nproc` calls** (`/proc/cpuinfo`), TV remote D-pad accessible UI, and clean coexistence with `vetro-audio-bridge`.

## Endpoints (TV-Local Only, Default Port `47622`)

- `GET /health` — instant Node health response (0 helper spawns)
- `GET /test-512.mp4` — live-generated 5.1.2 Channel-ID fMP4 clip (`HEAD` + `Range` `206`)
- `GET /live-512.mp4` — continuous chunked 5.1.2 Channel-ID fMP4 stream
- `GET /probe?url=<http(s)://...>` — fast container, video, audio track, and Atmos / DTS-HD MA / DTS:X probe
- `GET /stream.mp4?url=<http(s)://...>&start=<sec>&layout=<mode>&plain71=<mode>&upmix=<mode>&bitrate=<kbps>&audioTrack=<n>` — live streaming MKV / MP4 / WAV remux + real-time 7.1.4 / 7.1.0 / 5.1.2 `IAMF_OPUS` fMP4 transcode with HTTP `Range` seek

## Build & Offline Verification

```powershell
# 1. Build Release helper + VetroDcaXll.dll & pack .vplugin (validated via Vetro plugin-host.js checkBundle())
node pack.cjs

# 2. Run C# offline unit, 7.1.4/7.1.0, Phase 2c, TrueHD OAMD & DTS:X tests
dotnet run --project helper-tests/SpatialBridge.Tests.csproj -c Release

# 3. Run Node.js ES5, CSP, address.isLocal, checkBundle, and FFmpeg 9.0.1 MKV & MP4 tests
node test.cjs
```
