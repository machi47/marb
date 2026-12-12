# Lane 07 — Compression and acceleration

Status: IN_PROGRESS — standalone engine source written; native codec, job/publication and UI integration next. Not yet compiled.

Branch: lane/07-compression; target integration/v0.1. Baseline bab2e8a679e5b41adda58900e9521a31b8d61d56. Consuming lane 01 contracts published at d1a05fd9d05e35ed8856d04e0e4217d95384faa7 (issue #1); integration was seed-only at inspection. Do not merge peer lane directly.

Implemented under src/server/Marb.Workers.Media: typed policies and limits, verified source snapshot, bounded async I/O, Brotli byte-exact archive with hash-checked restoration and no-savings rejection, safe original-preserving staging, SHA-256 receipt, pinned executable verification and injectable process runner. LocalDevelopmentProcessRunner is NOT a security sandbox. Production must use host isolation. Original replacement is explicitly rejected.

Environment: FFmpeg/FFprobe 7.1.5 Debian installed; .NET SDK, Flutter, libvips absent. No tests or compilation claimed yet. No upstream binary is bundled.

Next: native allowlisted codecs, strict validation and qualification fixtures; shared lease/quota/job endpoint adapter, publication seam and persistent staging; typed mobile settings; PR and evidence.
