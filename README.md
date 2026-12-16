# vetro-spatial-bridge

Standalone, on-demand, 100% RAM-only **5.1.2 `IAMF_OPUS` fMP4** Vetro Shard for **Samsung Tizen 9+ / 2025–2026 Eclipsa Audio TVs** (e.g. Samsung S95H + eARC soundbar).

## Highlights

- **Strict On-Demand Execution (0 MB Helper RAM / 0.0% CPU at Idle):**
  - No background `.NET` process while idle.
  - No Control Center card — clean Shard UI tab only.
  - The transient `.NET` helper (`spatial-bridge.dll`, staged in RAM tmpfs `/tmp/vetro-spatial-bridge`) starts only on active stream/preflight/self-test requests and exits automatically after `idleTimeoutSec` (default `15 s`).
- **System NEON `libopus.so.0` P/Invoke (0 KB Codec Overhead in `.vplugin`):**
  - Uses `SafeHandle` + `DllImportResolver` to call the TV's signed `/usr/lib/libopus.so.0` (`opus_multistream_encoder_*`, 5 substreams: 3 coupled stereo `FL+FR`, `SL+SR`, `TFL+TFR` + 2 mono `FC`, `LFE`, 48 kHz, 20 ms) with an RFC 6716 Appendix B self-delimiting packet splitter.
  - Clear, non-crashing preflight check if `/usr/lib/libopus.so.0` is absent.
- **S95H-Verified Dual-Layout `IAMF_OPUS` fMP4:**
  - Exact `ftyp` (`iso5`/`iso6`/`iamf`/`mp41`), `moov`/`stsd -> iamf -> iacb + btrt` with dual-layout Mix Presentation (`stereo` + `5.1.2`), and streaming `moof`/`mdat` (`default-base-is-moof`) fragments.
  - **0 ALSA writes**, **0 persistent flash writes**, **0 `nproc` calls** (reads `/proc/cpuinfo` with `Environment.ProcessorCount` fallback), and full coexistence with `vetro-audio-bridge`.
- **Tizen 9+ WRT Local-Only Guard (`address.isLocal`):**
  - Local HTTP proxy accepts connections strictly from loopback (`127.0.0.0/8`, `::1`, `::ffff:127.x.x.x`) and the TV's own active network interface IP (for Tizen 9+ WRT apps blocked from `127.0.0.1`), rejecting all external LAN peers with HTTP `403`.

## Endpoints (TV-Local Only, Default Port `47622`)

- `GET /health` — instant Node health response (0 helper spawns)
- `GET /test-512.mp4` — live-generated 5.1.2 Channel-ID fMP4 clip (`FL, FR, FC, LFE, SL, SR, TFL, TFR`) with `HEAD` and HTTP `Range` (`206 Partial Content`) support
- `GET /live-512.mp4` — continuous chunked 5.1.2 Channel-ID fMP4 stream
- `GET /stream.mp4?url=<http(s)://...>` — streaming WAV (16/24/32 PCM, IEEE float, `WAVE_FORMAT_EXTENSIBLE`) and Matroska/MKV (zero-reencode HEVC/H.264/AV1 video passthrough + PCM/Opus transcode to 5.1.2 `IAMF_OPUS` fMP4; structured codec detection for Phase 1.5 TrueHD Atmos / DTS:X decoders)

## Build & Offline Verification

```powershell
# 1. Build Release helper & pack .vplugin (validated via Vetro plugin-host.js checkBundle())
node pack.cjs

# 2. Run C# offline unit & integration tests
dotnet run --project helper-tests/SpatialBridge.Tests.csproj -c Release

# 3. Run Node.js ES5, CSP, address.isLocal, checkBundle, and FFmpeg 9.0.1 decode-back tests
node test.cjs
```
