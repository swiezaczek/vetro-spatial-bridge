# Changelog

## 0.2.2-beta.1 (2026-12-16) — Pause/Resume Hardening, Upstream Auto-Resume & Early-Window Range 206

- **Pause/Resume Survival (Zero `socket hang up` & Zero Proxy Restarts):**
  - Disabled Node HTTP server/client inactivity timeouts (`srv.timeout = 0`, `requestTimeout = 0`, `keepAliveTimeout = 0`, `socket.setTimeout(0)`, `socket.setKeepAlive(true, 15000)`) so a paused TV player (open socket, no reads / TCP backpressure) stays alive indefinitely past `idleTimeoutSec`.
  - Fixed premature upstream abort on `req.on('close')` and added full `req`/`res` `'error'` guards so abrupt client disconnects never crash/restart the Vetro shard host, while genuine client closes (`res.on('close')` before end / `req.on('aborted')`) still tear down upstream immediately and allow the helper to return cleanly to `inactive`.
  - Upgraded C# `LocalHttpServer.UpstreamHttp` to `SocketsHttpHandler` + `Timeout.InfiniteTimeSpan` (with per-request header timeout only) and TCP `KeepAlive`, plus a new **`ResumableHttpStream`** in `HttpRangeSource` that tracks exact byte offset and transparently reconnects via `Range: bytes=<pos>-` if the origin/CDN drops an idle connection while the player is paused.
- **Early-Window Mid-File `Range` Probes (`HTTP 206 Partial Content`):**
  - Extended `/stream.mp4` bounded `206 Partial Content` window from `0..2 MiB` to any bounded early-window probe `start..end <= 4 MiB` (covering Nuvio's `Range: bytes=0-65535` AND `Range: bytes=1048576-2097151` header probes cleanly with exact `Content-Range` and `416` past EOF).

## 0.2.1-beta.1 (2026-12-16) — Real Duration, Zero 23.976 fps A/V Drift, Range 206 & Fast Movie Cold Start

- **Real Movie Duration in Init Segment (`mvhd`, `tkhd`, `mdhd` + `mvex/mehd`):**
  - `Fmp4Muxer.BuildInitSegment()` now writes exact movie duration directly from MKV/MP4/WAV headers into `mvhd`, `tkhd`, `mdhd` (with automatic v1 64-bit promotion when needed) and adds `mvex/mehd` so Samsung `AVPlay` / `PlusPlayer` and Nuvio display the full runtime and play continuously past the first fragment.
- **Zero A/V Drift (`23.976` / `24` / `25` / `29.97` / `30` / `50` / `59.94` / `60` fps):**
  - Upgraded MKV video track timescale from `1000` Hz (rounded 42 ms) to exact rational **`120000` Hz** (`23.976` = `5005` ticks, `29.97` = `4004`, `59.94` = `2002`, `24` = `5000`, `25` = `4800` — `< 1` Opus frame / `< 5 ms` drift over 2.6+ hours) with automatic 48 kHz audio-clock-lock fallback for VFR sources.
- **Backpressure, `Range: bytes=0-65535` Header Probes & Faster Movie Cold Start:**
  - Bounded `64 KiB` TCP send buffer on helper socket + immediate upstream `upRes.destroy()` / `upReq.abort()` on client close in Node proxy for clean backpressure when encoding ~3× realtime.
  - Bounded prefix probes (`Range: bytes=0-65535`, up to `2 MiB`) on `/stream.mp4` now return genuine **`HTTP/1.1 206 Partial Content`** with valid `ftyp + moov (mvhd/mehd)` + initial fragment and stop encoding immediately.
  - Eliminated multi-step cold-start stalls: single-connection MKV streaming at `t=0` (skips redundant `HEAD` + reconnect), 2-second fragment flushing (instead of waiting for 10 s AV1 GOPs), `systemd-run --collect --no-block`, and `stopUnitOnly()` retry without wiping pre-staged `/tmp/vetro-spatial-bridge`.

## 0.2.0-beta.1 (2026-12-16) — Phase 1.5 Real-Time Movie Decoders & Live Feedback Fixes

- Added 0-KB in-process P/Invoke decoders (GStreamer `ffdec_truehd`/`ffdec_dca`/`ffdec_eac3`/`ffdec_ac3` + `libavcodec.so.60` fallback), MKV lacing + header-stripping + `Cues` seek, MP4 demuxer + `stss` seek, 3 spatial height modes, remote D-pad UI focus, and stale `audio-bridge: failed` coexistence normalization.

## 0.1.0-beta.1 (2026-12-16)

- Initial MVP standalone Vetro Shard (`spatial-bridge`) verified live on Samsung S95H + HW-Q995GH ("Eclipsa Audio" / `PT Format[PS IAMF]`).
