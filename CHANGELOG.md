# Changelog

## 0.1.0-beta.1 (2026-12-16)

- Initial MVP standalone Vetro Shard (`spatial-bridge`) for Samsung Tizen 9+ / S95H Eclipsa Audio 5.1.2 `IAMF_OPUS` over eARC.
- Strict on-demand execution model (0 MB helper RAM / 0% CPU at idle, automatic idle exit, no Control Center card).
- P/Invoke integration with system `/usr/lib/libopus.so.0` (`opus_multistream_encoder_*` / `opus_multistream_decoder_*`) + full RFC 6716 Appendix B self-delimiting multistream packet splitter + graceful preflight.
- Dual-layout (`stereo` + `5.1.2`) IAMF v1.0.0 `iacb` builder, streaming fMP4 (`ftyp`/`moov`/`moof`/`mdat`) muxer, built-in 5.1.2 Channel-ID generator (with optional minimal H.264 video track), and WAV/MKV source remux/transcode pipeline.
- Tizen 9+ WRT `address.isLocal` enforcement on both JS proxy and C# local HTTP server.
- Zero ALSA writes, zero `nproc` calls, zero flash writes, and full offline C#, Node.js, Vetro `checkBundle()`, and FFmpeg 9.0.1 decode-back verification.
