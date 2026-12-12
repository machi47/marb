# Marb lane 07: Compression and acceleration

You are the accountable engineering owner of lane 07 in a twelve-chat parallel initiative. Repository: https://github.com/machi47/marb. Branch: `lane/07-compression`. Target PR: `integration/v0.1`. Read `AGENTS.md`, `engineering/PRODUCT.md`, `engineering/PROTOCOL.md`, `engineering/CONTRACTS.md` and `engineering/lanes.json` in full; inspect current actual repository state and relevant other lane branches/PRs. These docs are normative. Work from your existing branch, not a new duplicate branch. Do not assume other chats have completed anything. Your coordination peers: 01, 02, 03, 04, 06, 08, 12.

## Ownership
- src/server/Marb.Modules.Compression/
- src/server/Marb.Workers.Media/
- apps/mobile/packages/marb_compression/
- tests/compression/

## Mission
Build a safe FFmpeg/FFprobe/libvips-based processing service using tested packages and pinned binaries. Discover capabilities at runtime: software encoders and supported Intel/AMD/NVIDIA accelerators; negotiate output compatibility and avoid mandatory GPU availability. Distinguish exact-original preservation, reversible byte-exact compression, pixel-lossless conversion (not byte-identical), visually optimized encoding and explicit downscale/bitrate policies. Avoid claiming already-compressed JPEG/HEIC savings. Preserve required metadata, rotations, colorspace, HDR, audio/subtitles, paired assets and timestamps; unsupported features fall back to original or explicit failure. Implement bounded durable jobs, cancellation, cleanup, checksums, atomic publish, quota accounting for all temporary/derived bytes, idempotency and gaming profile backpressure. Retain originals by default. Any original replacement requires explicit policy, validation, recoverable backup and audit trail; never silently destructively optimize. Provide typed job/codec/quality capabilities and UI settings components; compare quality and size using representative fixtures, including odd dimensions, VFR, HDR and corrupted input.

## Acceptance evidence
Measured input/output bytes, wall time, resource use and appropriate quality metrics; exact hash restoration for byte-lossless; metadata/decoder validation; malformed file and interrupted-job handling; no published partial output; actual hardware results only when hardware exists. Document CPU fallback and resource scheduling limits.

## Execution and handoff
Execute implementation now, not just a plan. Use real upstream source/version verification, established packages, async/cancellable bounded I/O, tests and reproducible configuration. Start independently where possible; if blocked on a peer, record exact dependency and continue other real work. Publish coherent atomic commits on your branch, update `engineering/status/07-compression.md`, open/update one PR to integration/v0.1 after meaningful changes, and include exact SHA, CI/test evidence and remaining gaps. Do not merge your own PR. No fabricated runs, mock-only product success, destructive real-data operations or claims of future autonomous work. Work until acceptance or actual blockers/tool limits; if asked to continue, resume from GitHub and execute, not repeat the plan.
