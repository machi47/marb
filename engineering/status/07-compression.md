# Lane 07 — Compression and acceleration

Status: IN_PROGRESS — standalone engine and native codec source implemented, no .NET compile yet.
Branch: lane/07-compression; target integration/v0.1. Previous engine commit 1a8cdc2126101482ae0a3035ab11c78b28cdb815. Contract source: lane 01 d1a05fd9d05e35ed8856d04e0e4217d95384faa7, issue #1.

Engine: bounded source copy and hash verification, explicit policy distinctions, immutable original, Brotli reversible archive and exact restoration validation, pinned native tools. NativeCodec: strict metadata-free P6-to-PNG with RGB hash comparison (optional Linux vips, CPU FFmpeg fallback); restricted SDR MP4 H.264 quality/bitrate/downscale with format/protocol restrictions, metadata and color checks, frame timestamp checks, copied AAC/mov_text packet comparison, decode validation, device smoke and software fallback. Unsupported HDR, rotation, paired media transforms, unverified metadata/stream changes fail closed. No original replacement. Ordinary JPEG/HEIC transcoding not implemented. See UPSTREAM.md.

Local environment: Debian FFmpeg/FFprobe 7.1.5, no dotnet/Flutter/libvips or GPU. Exploratory fixture showed empty_moov shifted frame PTS by ~21 ms with AAC; delay_moov fixed video PTS but AAC duration changed by ~21 ms (strict validator rejects rather than silently loses timing). No application compile or full test claim. Upstream FFmpeg 7.1.6 and libvips 8.18.8 release references verified; production artifact pins/host sandbox still required.

Next: shared job/quota/module and durable publish coordination, typed mobile settings, reproducible local fixtures and .NET tests, draft PR and evidence.
