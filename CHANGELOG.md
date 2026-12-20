# Changelog

## 0.5.0-beta.3 (2026-12-20) — 7.1.4 Ceiling Front/Rear Isolation, Live 7.1.4 `iacb` (121 B), Post-Seek `truehd-oamd` Stabilization & Zero-GC OAMD/12ch Peak Telemetry

- **Fix #1A — Exact Dolby Atmos 7.1.4 Ceiling Front/Rear Isolation (`SpatialAudioRenderer.cs`):**
  - Updated `Spatial512PanMath.ComputeDamfTo714Gains` ceiling pan from `(yc + 1f) * 0.5f` to `Math.Clamp(yc + 0.5f, 0f, 1f)`, matching Dolby Atmos 7.1.4 Top-Front (`RawPosY = 0.25`, `DamfY = +0.50`) and Top-Rear (`RawPosY = 0.75`, `DamfY = -0.50`) coordinates with 100% isolated `TFL`/`TFR` and `TBL`/`TBR` (0 front/rear bleed), exact `-3 dB` overhead split at `Y = 0`, `+6.9 dB` stronger interior rear separation (`RawPosY = 0.67`), and exact constant power `sum(g^2) = 1.0`.
- **Fix #1B — Live 7.1.4 `iacb` (`121 B`) for `layoutMode == "auto-714"` (`LocalHttpServer.cs`, `SpatialShmSidecar.cs`):**
  - Passed `_sidecar.IacbBytes714` (`121 B`, byte-for-byte parity with `03a_V2_iamf_714_opus.mp4`, `<= HDR_IACB_MAX = 136 B`) to `SystemWidePatcher.ApplyLive(...)` (both initial apply and watcher re-apply) and `SpatialShmProtocol.InitializeHeader(...)` when `layoutMode == "auto-714"` (zero ARM32 cave changes; preserves per-TU raw Descriptor OBUs + `0x20 0x00` TD).
- **Fix #2 — Stabilized Post-Seek `truehd-oamd` (`SpatialAudioRenderer.cs`, `SpatialShmSidecar.cs`):**
  - Moved `_telemetry.RecordFrame(...)` **before** `RenderOamdFrame` / `EmitBedFallbackFrame` so the very first emitted TU always reports the true `spatialMode`.
  - Added zero-allocation `TrueHdOamd512Pipeline.ResetForSeek()`, same-`streamGen` seek pipeline reuse in `SpatialShmSidecar.ProcessSingleRequest`, OAMD lock hold (up to 64 AUs / ~53.3 ms on Atmos streams carrying objects; instant fallback on plain non-OAMD TrueHD), and `OnDroppedPreOamdSamples` PTS advancement for 0.000 ms A/V drift across seeks.
- **Fix #3 — Zero-GC OAMD + 12ch Output Peak Diagnostic Telemetry (`SpatialAudioRenderer.cs`, `SpatialShmSidecar.cs`, `LocalHttpServer.cs`):**
  - Added zero-allocation scalar OAMD & 12ch peak tracking (`beds`, `dyn`, `bedMaskHex`, `heightObjs`, `heightMinY`, `heightMaxY`, `heightMaxZ`, `out12MaskHex`, `out12Peaks`), exposed via `/internal/system-wide-status` (`oamdTelemetry`) and logged once per `streamGen` on first OAMD lock.

## 0.5.0-beta.2 (2026-12-18) — Fix Phase 2c `hookEntered=0` (6/6 MMF+FFmpeg Demuxer Unlock + Cold-Start Pre-Warm + S95H DTS Caps) & Smart-Auto `native-710-iamf` / Explicit `force-710-iamf`

- **Root Cause #1 Fix — Phase 2c System-Wide `hookEntered=0` (Run 9 Forensics):**
  - Run 9 showed that `phase2c` with 0 `libgstffmpeg.so` patches left Samsung's `libgstffmpeg.so` `matroskademux` / codec-registration gate blocking TrueHD and DTS before `decodebin` ever created an `audiobin` pad (`hookEntered=0`, `totalRequests=0`, `AE STOP` after ~65 ms).
  - Restored the 3 `libgstffmpeg.so` demuxer/codec-unlock patches (`ff_truehd`, `ff_dts_1`, `ff_dts_2`) alongside the 3 `libmmfplayer.so.0.0.0` Phase 2c patches (**6/6 patches total**, zero changes to the `2,636 / 2,888 B` ARM32 `r-xp` cave), updated `ExpectedPatchCountForProfile`, `ApplyLive`, `RestoreLiveToStock`, `RunVerifySystemWide`, and `RunSystemWideWatcherAsync` (`6` expected patches).
  - Pre-warmed `AudioDecoderFactory.Preflight()` in `StartSystemWideSidecarAndPatch` **before** `ApplyLive()` to eliminate >200 ms cold-start `dlopen`/`gst_init` stalls inside the SHM futex window on the first `CODEC_DTS_ES` packet.
  - Updated `NativeGstAudioDecoder` (`Arch A2`) for `dts` to try S95H's `ffdec_dca` sink pad template caps (`audio/x-dts,framed=(boolean)true,stream-format=(boolean)false`) first, falling back cleanly to `audio/x-dts`.
- **Root Cause #2 Fix — Smart-Auto `native-710-iamf` + Explicit `force-710-iamf`:**
  - In Phase 2b fallback (`CODEC_PCM_S16LE`, decoded 8ch PCM without OAMD/XLL-X object metadata), default `plain71Mode=native-710-iamf` no longer strips height channels / `"Eclipsa Audio"` from TrueHD Atmos: it now activates `7.1.0 + ALSA WM=0` automatically **only** when bitstream metadata confirms plain 7.1 without 3D objects (Phase 2c / Phase 1.5), and safely stays on `5.1.2` (`WM=1` untouched, 0 ALSA writes) on ambiguous Phase 2b 8ch PCM.
  - Added explicit opt-in **`force-710-iamf`** across `config.js`, `ui.js`, `SourceDemuxer.cs`, `Mp4Demuxer.cs`, `LocalHttpServer.cs`, and `SpatialShmSidecar.cs` to force `7.1.0 + ALSA WM=0` even on Phase 2b 8ch PCM when desired.

## 0.5.0-beta.1 (2026-12-17) — Full 7.1.4 IAMF Opus, Default Discrete 7.1.0 (`plain71Mode`) & Phase 2c System-Wide True 3D (Atmos OAMD + Opt-In DTS:X)

- **Full 7.1.4 IAMF Opus (`layoutMode`: `auto-714` default / `dual-512-stereo`):**
  - Renders true 3D object tracks (Dolby TrueHD Atmos OAMD & opt-in DTS:X XLL-X / D0–D4) to full **7.1.4 IAMF** (12 channels, 4 discrete heights `TFL`/`TFR`/`TBL`/`TBR`, 7 Opus substreams with automatic bitrate scaling & 12-ch accumulator safety).
  - Fixes `>512 KiB` 4K IDR MKV 3D stream peek, 7.1.0 `ForceBedOnly` guard, and mixed block-DSP / native-512 transitions + EOS flush.
- **Default Discrete 7.1.0 IAMF for Plain 7.1 (`plain71Mode`):**
  - Promotes **`native-710-iamf`** to default (discrete 7.1.0 IAMF without height bleed, using a reversible `AlsaWatermarkGuard` lease on `"iamf watermark enable"` that releases automatically on EOS, 3 s idle, or shutdown and falls back cleanly with 0 ALSA writes to `diffuse-height` if the control is absent).
  - Full opt-out via **`plain71Mode`** (`diffuse-height` V5b 0-GC DSP or `purist-510` 5.1.2 with silent heights — zero ALSA watermark toggles).
- **Phase 2c System-Wide True 3D (`Arch C2`, 3 MMF Patches):**
  - Unifies system-wide interception in `muse-server` to tap raw `audio/x-true-hd` and `audio/x-dts` bitstreams directly (only **3** `libmmfplayer.so.0.0.0` patches, keeping Phase 2b selectable), enabling real **3D TrueHD Atmos OAMD** and opt-in **DTS:X** objects system-wide across USB, Nuvio, Plex, and Jellyfin.

## 0.4.0-beta.1 (2026-12-17) — Unified Live-Verified Phase 2b Eclipsa Audio + True 3D TrueHD Atmos OAMD & DTS:X XLL-X (`VetroDcaXll.dll`)

- **Phase 2b System-Wide Eclipsa Audio (Live-Verified on S95H + HW-Q995GH in Run 7):**
  - Preserves the Run 7 live-verified `SpatialShmSidecar.cs` fix (126 B in-band IAMF Descriptor OBUs + `0x20 0x00` TD on every TU) and single-page `2,868 / 2,888 B` ARM32 `r-xp` cave untouched (`"Eclipsa Audio"` on HW-Q995GH, real height channels, `31,292` frames continuous at 50/s, ~0.1 s seek & pause/resume recovery, 0 crashes).
- **Phase 1.5 True 3D Object Spatial Audio (`feat/dtsx-xllx-3d` merged cleanly):**
  - Added full pure-C# **Dolby TrueHD Atmos OAMD** parser/decoder (`helper/TrueHd/*` + `SpatialAudioRenderer.cs`) rendering true 3D height objects into 5.1.2 IAMF (`TFL`/`TFR` real height extraction, 0 B pipeline GC).
  - Added standalone LGPL-2.1 **`VetroDcaXll.dll`** (`vetro-dca-xll/*`, packaged as bundle file `#9/20`, `THIRD_PARTY_NOTICES.md`) implementing **DTS:X XLL-X / D0–D4** metadata parsing, bare XLL channel-set decoding, and X-mode 0 fold rendering alongside hardened `libavcodec` F0 ABI (`Arch A1` `avcodec_send_packet`/`avcodec_receive_frame`) & PBR F0 gating.

## 0.3.6-beta.1 (2026-12-17) — Emit 126 B In-Band IAMF Descriptor OBUs on EVERY Temporal Unit (`0 B` Cave Change)

- **Root Cause Fix for Run 6 (`omxSrcCaps=2, omxSrcBuffers=4` → `OMX_NO_OUTPUT_FRAME_DONE > 600` → `AE STOP` / E-AC-3 fallback):**
  - Run 6 proved an exact **4-for-4 vs 0-for-1400** correlation: all 4 IAMF Temporal Units carrying the leading 126 B raw Descriptor OBUs (`FirstFeed` sizes `1745, 1748, 3262, 1746 B` across the 4 stream/flush starts) decoded cleanly (`omxSrcBuffers=4`), opened `sdp_compress_rendering_open++`, switched `avocd` to `MCH PCM (7)` → `8CH_OUTPUT` → `EARC OUT Format[PCM MC] CH[8]`, emitted `1st Rendering PLength[3840]`, and completed `All unMute`.
  - All 1,400 subsequent TUs without leading 126 B Descriptor OBUs (`[0x20 0x00 TD] + [ID0..ID4]`) produced **0 decoded PCM frames** because `sdp_compress_feed` wraps each `write()` to `comprC2D1` in its own 16-byte PES packet. After 600 consecutive input TUs without output, `libgstomx.so` (`OMX_NO_OUTPUT_FRAME_DONE > 600`) triggered `repair_thread` → `AE STOP` → `main out mute: ON` and handed E-AC-3 fallback a `PTS=12.25 s` offset.
  - Updated `SpatialShmSidecar.EmitEncodedFrame` to prepend the raw 126 B Descriptor OBUs (`_descriptorObus`) + `OBU_IA_TEMPORAL_DELIMITER` (`0x20 0x00`) + `OBU_IA_AUDIO_FRAME_ID0..4` on **every** IAMF Temporal Unit (`TU #0..N`), logging `inBandDescEveryTu=126B` once per `streamGen`/`flushGen` transition in `helper.log`.
  - **Zero changes to ARM32 cave** (`SystemWidePatcher.cs` untouched at `2868 / 2888 B`).
- **Offline Verification:**
  - Updated `TestSpatialShmSidecarProtocol` and `TestIamfElementaryStreamInBandDescriptors` to assert 126 B raw Descriptor OBUs + `0x20 0x00` TD + `ID0..4` on every TU (including `TU #0..N`, 24×40-sample TrueHD chunks, post-`FlushGen` `TU #0/#1`, and post-`StreamGen` `TU #0/#1`) and verified the concatenated 10-TU stream with FFmpeg 9.0.1 `-f iamf` demux + 5-substream decode (`0` errors).

## 0.3.5-beta.1 (2026-12-17) — Emit In-Band IAMF Descriptor OBUs (126 B) + Temporal Delimiter in Phase 2b Sidecar (`0 B` Cave Change)

- **Root Cause Fix for Run 5 (`getResourceRet=1`, `capsPushRet=1`, `FirstFeed Size[1619]` → `AE STOP` at `PTS=6,000,000 us` / `"audio file not supported"`):**
  - Run 5 confirmed Resource Manager reservation (`getResourceRet=1`), `audio/x-iamf` caps push (`capsPushRet=1`), `lldAe_SetIAMFParam`, and `sdp_compress_decoder_write First Decoding. Ae Start`, but `dmesg` proved `FirstFeed Size[1619]` (= 1600 B Opus substreams + 19 B `OBU_IA_AUDIO_FRAME_ID0..4` headers = `0` descriptor bytes).
  - Binary analysis of the S95H OMX/SDP IAMF stack (`libgstomx` → `libSEC_OMX_Adec` → `libOMX.SDP.AUDIO.DECODER.INST` → `libSDP.API` → `sdp_alsa_5.4.261.ko`) showed that for IAMF (`0x3b`), out-of-band ISOBMFF `codec_data` (`iacb`) is **never** forwarded to the DSP (`sdp_compr_set_extra_decoder_info` skips `extra_data_copy()`, and `lldAe_SetIAMFParam` only consumes the 11 integer parameters). Without in-band raw IAMF Descriptor OBUs (`OBU_IA_SEQUENCE_HEADER` / `CODEC_CONFIG("Opus")` / `AUDIO_ELEMENT(5.1.2)` / `MIX_PRESENTATION`), the DSP stayed unconfigured for 301 writes (`0x12d`, ~2 s preroll), triggered `AE STOP` at write #300 (`PTS=6,000,000 us`), returned `-0x60` → `OMX_EventError(0x90000010)` without consuming the buffer, aborted `prepare_async` with `0x80000413` (`"audio file not supported"`), and left `omx_audiodec:src` with `omxSrcCaps=0, omxSrcBuffers=0, omxSrcLastEvent=0x460e (GST_EVENT_SEGMENT), pushErrors=2`.
  - Added `Iamf512Builder.PackTemporalUnitForElementaryStream(substreamPackets, descriptorObusPrefix, includeTemporalDelimiter)` (keeping `PackTemporalUnitForIsobmff` untouched for Phase 1 / 1.5 fMP4).
  - Updated `SpatialShmSidecar` to prepend the raw 126 B Descriptor OBUs (`BuildDualLayout512DescriptorObus`, without the 2-byte `0x01 0x7E` ISOBMFF `iacb` prefix) + `OBU_IA_TEMPORAL_DELIMITER` (`0x20 0x00`) + `OBU_IA_AUDIO_FRAME_ID0..4` on TU #0 and after every `streamGen`/`flushGen` transition (emitting only `0x20 0x00` + `ID0..4` on subsequent TUs), logging `inBandDesc=126B tuBytes=...` in `helper.log` (`FirstFeed Size[~1747]` expected on Run 6).
  - **Zero changes to ARM32 cave** (`SystemWidePatcher.cs` untouched at `2868 / 2888 B`).
- **Offline Verification:**
  - Added `TestIamfElementaryStreamInBandDescriptors` verifying exact 10-OBU framing (`[31,0,1,2,4,6,7,8,9,10]`), no `iacb` header leak, `FlushGen`/`StreamGen` re-injection, no redundant descriptors on TU #1..N, and FFmpeg 9.0.1 `-f iamf` demux + decode validation of the concatenated elementary stream.

## 0.3.4-beta.1 (2026-12-17) — Allocate `RM_CATEGORY_AUDIO_DECODER` (`IAMF_OPUS`) for `omx_audiodec` + `omx_audiodec:src` & Push-Return Breadcrumbs

- **Root Cause Fix for Run 4 (`probePushes=303`, `AVOC co[UNKNOWN:LPCM]`, `"audio file not supported"`):**
  - Forensic analysis of Run 4's `dmesg-omx-avoc.txt` against S95H `sdp_alsa_5.4.261.ko` (`sdp_compress_set_extra_dec_info`), `libgstomx.so`, and `libmmfplayer.so.0.0.0` showed **zero** `extra_dec_info->nChannels` `KERN_ERR` lines despite `omx_audiodec` loading cleanly and receiving 303 IAMF Temporal Units (`6.06 s`), proving `omx_audiodec` failed on TU #1 before `sdp_set_extra_info()` and then silently dropped subsequent buffers.
  - Because `decodebin` selected SW `ffdec_truehd`/`ffdec_dca`, Samsung's `autoplug_select` never ran `__mmplayer_get_resource(player, omx_audiodec, iamf_caps)` (`0x08956c`) to reserve `RM_CATEGORY_AUDIO_DECODER` (`"IAMF_OPUS"`) in the Resource Manager or set `*(player + 0x46cc) = 1`.
  - `DiscoverMmfPatches` now dynamically discovers and prologue-verifies `__mmplayer_get_resource` (OTA-safe `BL` decode right after `hookContOff`), and `SpatialAudiobinHook` calls `__mmplayer_get_resource(r4, omx_audiodec, iamf_caps)` + sets `*(r4 + 0x46cc) = 1` on success before attaching probes.
- **Full Downstream X-Ray Breadcrumbs (`SpatialOmxSrcProbe` + Push Return Telemetry):**
  - Added zero-call passive observer `SpatialOmxSrcProbe` (`BUFFER | EVENT_DOWNSTREAM = 0x50`) on `omx_audiodec:src` tracking `omxSrcCaps`, `omxSrcBuffers`, and `omxSrcLastEvent` (`0x14C..0x157`).
  - Recorded `getResourceRet` (`0x13C`), `capsPushRet` (`0x140`), `lastPushFlow` (`0x144`), and `pushErrors` (`0x148`) in SHM breadcrumbs, exposed in `/internal/system-wide-status`, Web UI, and `helper.log`.
  - Tightly packed cave string table (`CODE_START_REL = 0x240`) to keep the entire single-page `r-xp` cave well within `2888 B`.

## 0.3.3-beta.1 (2026-12-17) — Fix `identity:src -> omx_audiodec:sink` GStreamer Linking (`SpatialSrcProbe` `0x400`), Direct `gst_pad_push_event` CAPS Push & Mount-Namespace Cleanup

- **Root Cause Fix for `hookAttached=8, probeCaps=0` (`SpatialSrcProbe` on `identity:src`):**
  - When `audiobin` ran `gst_element_link(identity, omx_audiodec)`, GStreamer 1.22 sent `GST_QUERY_CAPS` **upstream** (`GST_PAD_PROBE_TYPE_QUERY_UPSTREAM = 0x400`) on `identity:src`. Because only `identity:sink` had a probe (`0x350`), `identity` forwarded the query upstream to `caps_48k` (`audio/x-raw, format=S16LE, rate=48000`), which does not intersect `omx_audiodec:sink` (`audio/x-iamf`) → `GST_PAD_LINK_NOFORMAT (-4)` before any `CAPS` event could flow (`probeCaps = 0`).
  - Added `SpatialSrcProbe` (`0x400`) on `identity:src` answering `GST_QUERY_CAPS` with `audio/x-iamf, rate=48000, channels=8, iamf-codec-id="opus", codec_data=<iacb>` (via shared `BuildIamfCaps` cave subroutine and independent `SrcState` cleaned up safely by `SpatialProbeDestroy`), plus `srcQ` breadcrumb (`OFF_BC_SRC_QUERIES = 0x138`) while letting `DURATION`/`POSITION`/`SEEKING`/`LATENCY` pass upstream untouched.
  - Updated `SpatialPadProbe` `GST_EVENT_CAPS` handler to push `new_ev = gst_event_new_caps(iamf_caps)` directly onto `state->srcpad` via `gst_pad_push_event` and return `GST_PAD_PROBE_DROP` (returning `TRUE` upstream while bypassing `identity`'s `GstBaseTransform` `setcaps`).
- **Stale Mount-Namespace Cleanup (`pp-whitelist.js`):**
  - `buildInstallFromBase64Command`, `buildUninstallCommand`, and `buildExecStopPostSnippet` now unmount `plusplayer_whitelist_conf.ini` in **both** PID 1 (`/proc/1/mountinfo` via `nsenter -t 1 -m`) and the current/Vetro mount namespace (`/proc/self/mountinfo` with `umount || umount -l`) before removing the staging file, eliminating stale `//deleted` bind mounts.

## 0.3.2-beta.1 (2026-12-17) — Fix S95H `.plt` Thumb-Veneer Crash (`strstr@plt`), Pre-Write `/proc/mem` Cross-Check, Circuit Breaker, SHM Breadcrumbs & Bisect

- **Root Cause Fix — Exact ARM `.plt` GOT Decoder (`strstr@plt = 0x22888` vs buggy `0x22870`):**
  - Forensic disassembly of S95H `libmmfplayer.so.0.0.0` proved that `.plt` contains 4-byte Thumb-to-ARM veneers (`0x4778 0xe7fd` starting at `0x22474`), shifting `strstr@plt` by `+24 B` from `0x22870` to `0x22888`. The old fixed-stride `pltAddr + 20 + i*12` calculation landed inside `_mmplayer_unrealize_pd_downloader@plt` (`add ip, ip, ...; ldr pc, [ip, #0x238]!`), causing `mmf_autoplug_truehd_noini` to crash `muse-server` on every `omx_*` pad (including muted HEVC video-only `omx_videodec` aerials and DD 5.1 streams).
  - Replaced fixed-stride `.plt` lookup in `Elf32Mini` with a full ARM `.plt` stub decoder that skips 4-byte Thumb veneers and matches each stub's decoded GOT target against `.rel.plt`, PLUS a fail-closed cross-check against the stock `blx strstr@plt` at `apOff + 0x18` (`0x0b85a4`).
  - Hardened `mmf_autoplug_truehd_noini` to null-check `r5` and match `"omx_a"` (so `omx_videodec` / video-only streams skip `strstr` completely).
- **Safe Cave Retirement & Pre-Write `/proc/<pid>/mem` Cross-Check:**
  - `SpatialPadProbe` now safely drops raw PCM `BUFFER`s (instead of removing the probe and leaking raw PCM into `omx_audiodec(audio/x-iamf)`) while letting teardown events/queries pass cleanly when `HDR_RETIRED != 0`.
  - Added pre-write `/proc/<pid>/mem` first-4-bytes verification for all 30 resolved runtime symbols against the on-disk ELF binaries before writing a single byte (fail-closed `OtaBlocked = true` on any mismatch).
- **Crash-Loop Circuit Breaker, SHM Breadcrumbs & Bisect Profiles:**
  - Added `SystemWideCircuitBreaker` (`LocalHttpServer.cs` + `index.js` monitor): if `muse-server` restarts `>= 2` times within 120 s of patching, the helper refuses further re-patching, restores stock, exits cleanly, and the Node shard automatically persists `systemWideMode = false` and unmounts `plusplayer_whitelist_conf.ini`.
  - Added 6 SHM breadcrumb counters (`OFF_BC_LAST_STAGE`..`OFF_BC_PROBE_PUSHES` at `0x120..0x137`) written by `SpatialAudiobinHook` & `SpatialPadProbe`, surfaced in `/internal/system-wide-status`, Web UI telemetry, and `helper.log`.
  - Added optional bisect patch profiles (`full`, `mmf-only`, `ff-only`, `mmf-no-autoplug`) selectable in the Phase 2b UI card and via `--system-wide-profile`.

## 0.3.1-beta.1 (2026-12-16) — S95H Prelinked `libc-2.30.so` Symbol Resolver, Bounded `helper.log` & Atomic Rollback

- **Prelinked glibc (`libc-2.30.so`) Symbol Resolver + Exact Load-Bias & Fail-Closed VMA Guards (`SystemWidePatcher.cs`):**
  - Fixed runtime symbol lookup for S95H `/proc/<muse_pid>/maps`, which maps versioned glibc libraries (`/usr/lib/libc-2.30.so`, `/usr/lib/libpthread-2.30.so`, `/usr/lib/libdl-2.30.so`) instead of `libc.so.6`, using strict family matching (`libc-2.30.so` / `libc.so*` with zero false matches on `libcap`/`libcrypt`/`libcapi`/`libcairo`/`libcrypto`/`libcynara`/`libcurl`).
  - Caught & fixed **prelinked ELF load-bias**: S95H's `libc-2.30.so` has `PT_LOAD[rxp].p_vaddr = 0x42e10000` (non-zero!). Runtime symbol addresses are now computed via exact `map.Start + ((symVaddr - elf.RxpVAddr) + elf.RxpOffset - map.FileOff) | thumbBit` with strict `[map.Start, map.End)` VMA bounds validation and fail-closed `STT_GNU_IFUNC` rejection.
  - Verified all 8 libc runtime symbols (`open`, `close`, `mmap`, `munmap`, `syscall`, `memcpy`, `strcmp`, `strstr`) against real S95H `muse-server-maps.txt` + `libc-2.30.so` (`0xf7bdf000..0xf7d0a000`) with exact Capstone-verified ARM32 entry points.
- **Bounded RAM Helper Log (`/tmp/vetro-spatial-bridge/helper.log`) for Journal-less Tizen 9+:**
  - Added `HelperLogger.cs` (`--log-file /tmp/vetro-spatial-bridge/helper.log`, atomic 64 KiB rotation with single `.1` backup <= 128 KiB in tmpfs), logging patch discovery, resolved libraries + `rxp_vaddr`, applied/restored sites, sidecar first-frame/flush transitions, and errors.
  - Preserved `helper.log` across `Disable & Restore Stock` and appended `=== HELPER_LOG_TAIL ===` (last 120 lines) to `diagnostics/report`.
- **Atomic Fail-Closed Rollback & Coexistence Mount Isolation:**
  - `POST /system-wide/enable` now inspects `health.body.systemWide.patch.ok` and automatically rolls back the `/dev/shm` sidecar, `plusplayer_whitelist_conf.ini` bind mount, and `systemWideMode = false` if `muse-server` patching is refused.
  - Excluded `vetro-spatial-bridge`'s own `plusplayer_whitelist` bind mount from the `vetro-audio-bridge` mount check (and fixed `|| echo` newline duplication in `systemctl is-active` / `grep -c` probes) so enabling Phase 2b no longer flips the Audio Bridge coexistence chip to `failed`.

## 0.3.0-beta.1 (2026-12-16) — Phase 2b System-Wide Eclipsa Audio (S95H Opt-In) + Preserved Phase 1.5 Proxy

- **Phase 2b System-Wide Eclipsa Audio for Samsung S95H (`muse-server` COW + `/dev/shm` `.NET` Opus/IAMF Sidecar):**
  - Opt-in (`systemWideMode: false` by default, keeping `0 MB / 0%` on-demand proxy behavior untouched until explicitly enabled).
  - Routes TrueHD / Dolby TrueHD Atmos / DTS / DTS-HD MA / DTS:X decoded by `ffdec_truehd` / `ffdec_dca` through `audioconvert -> capsfilter(S16LE) -> audioresample -> capsfilter(48k) -> identity(SpatialPadProbe) -> omx_audiodec(audio/x-iamf) -> mmaudiosink -> avocd` (`encode_type = 0x25` -> `spdif out format = 7` / `"Eclipsa Audio"`), while leaving AC-3, E-AC-3 Atmos, AAC, and YouTube IAMF 100% untouched on stock HW OMX.
  - Lock-free `256 KiB` `/dev/shm/vetro_spatial_shm` shared-futex (`SYS_futex = 240`) RPC protocol (`SpatialShmProtocol.cs` + `SpatialShmSidecar.cs`) reusing the live-verified `/usr/lib/libopus.so.0` + `Iamf512Builder` + `PcmTo512FrameAccumulator` pipeline with clean `FlushGen`/`StreamGen` seek/track-switch reset.
  - Self-verifying ARM32 Thumb-2 cave (`2286 B` inside S95H's single-page `2888 B` `r-xp` zero slack `0x139260..0x139da8`), fail-closed OTA SHA-256 + signature guard (`SystemWidePatcher.cs`), lazy `libgstffmpeg.so` + `muse-server` restart watcher, live probe retirement + byte-for-byte stock restore on Disable/Stop, and `ExecStopPost` safety cleanup.
  - Reversible RAM bind-mount helper (`pp-whitelist.js`) for S95H `/etc/multimedia/models/plusplayer_whitelist_conf.ini` (`pp_allow_all_HTTP_apps = false`) so Plex, Jellyfin, and Nuvio route through `muse-server` natively.
  - Strict coexistence guard refusing to enable System-Wide mode while `vetro-audio-bridge.service` is active, plus version-stamped tmpfs DLL staging (`version.txt`) to avoid post-upgrade cold-start delays.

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
