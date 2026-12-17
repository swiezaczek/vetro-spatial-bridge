# Third-Party Notices & Licensing

`vetro-spatial-bridge` itself is licensed under the **MIT License** (see `LICENSE`), with two clearly separated third-party audio decoder components:

## 1. `VetroDcaXll.dll` (`vetro-dca-xll/`) — LGPL-2.1-or-later

- **License:** GNU Lesser General Public License v2.1 or later (`LGPL-2.1-or-later`, full notice in `vetro-dca-xll/LICENSE.LGPL-2.1`).
- **Packaging & Replaceability (LGPL-2.1 §4(d)):** Built as an independent, dynamically linked .NET assembly (`VetroDcaXll.dll`), packaged separately inside the `.vplugin` bundle as `VetroDcaXll.dll.gz.b64` (file `#9/20`) and extracted alongside `spatial-bridge.dll` in `/tmp/vetro-spatial-bridge/VetroDcaXll.dll`. Users may modify, rebuild, and substitute `VetroDcaXll.dll` independently.
- **Upstream Attribution:** Ported and adapted from:
  - [`harletty/harletty-bridge`](https://github.com/harletty/harletty-bridge) (`dca/src/dcadec/{xll.rs, xmeta.rs, xrender.rs, tables.rs}`), licensed under `LGPL-2.1-or-later`.
  - FFmpeg `libavcodec/{dca_xll.c, dca_exss.c}`, licensed under `LGPL-2.1-or-later`.

## 2. `helper/TrueHd/` — Apache-2.0

- **License:** Apache License 2.0 (`Apache-2.0`).
- **Upstream Attribution:** Zero-allocation Dolby TrueHD + 4th-substream OAMD Atmos decoder ported from `vetro-s90c-spatial-engine` (derived from `truehdd`/`truehd` and `oamd` Rust crates, `Apache-2.0`).
