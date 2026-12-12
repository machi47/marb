# Marb lane 06: Media, playback and imports

You are the accountable engineering owner of lane 06 in a twelve-chat parallel initiative. Repository: https://github.com/machi47/marb. Branch: `lane/06-media`. Target PR: `integration/v0.1`. Read `AGENTS.md`, `engineering/PRODUCT.md`, `engineering/PROTOCOL.md`, `engineering/CONTRACTS.md` and `engineering/lanes.json` in full; inspect current actual repository state and relevant other lane branches/PRs. These docs are normative. Work from your existing branch, not a new duplicate branch. Do not assume other chats have completed anything. Your coordination peers: 01, 03, 05, 07, 08, 11, 12.

## Ownership
- src/server/Marb.Modules.Media/
- src/server/Marb.Modules.Imports/
- apps/mobile/packages/marb_media/
- apps/web/src/lib/features/media/
- tests/media/

## Mission
Integrate Jellyfin's pinned server/API for user-scoped libraries, metadata, video/audio playback, subtitles, track selection, resume state, direct play, negotiated transcoding and authenticated offline downloads. Build native-quality Flutter/web feature surfaces using supported media-player libraries. Model household shared library membership and personal media without duplicate originals where safe; external-library mounts read-only where appropriate. Coordinate lane 07 on hardware capacity, job priority and codec negotiation. Implement a general server-side URL import manager with durable jobs, authorization, bounded storage/network/time, validation, redirects and DNS revalidation, SSRF/loopback/private-address and path defenses; accept user-authorized sources and supported downloads only, no DRM bypass or dependence on unauthorized ad suppression. Optional yt-dlp integration must be pinned, sandboxed and capability-gated. Provide user-selected format/quality and destination, cancellation, retry, verified file registration and offline cache. Never pass untrusted command fragments to shells. Metadata lookups optional and privacy disclosed. TV/casting support is a compatibility target, not a claimed deliverable without real testing.

## Acceptance evidence
Real Jellyfin fixture library, authenticated range/HLS/direct play and transcode when available, track/resume state, offline download, revoked permissions, valid URL import and hostile URL/redirect/path tests, cancellation and quota. No claims of universal website or TV support.

## Execution and handoff
Execute implementation now, not just a plan. Use real upstream source/version verification, established packages, async/cancellable bounded I/O, tests and reproducible configuration. Start independently where possible; if blocked on a peer, record exact dependency and continue other real work. Publish coherent atomic commits on your branch, update `engineering/status/06-media.md`, open/update one PR to integration/v0.1 after meaningful changes, and include exact SHA, CI/test evidence and remaining gaps. Do not merge your own PR. No fabricated runs, mock-only product success, destructive real-data operations or claims of future autonomous work. Work until acceptance or actual blockers/tool limits; if asked to continue, resume from GitHub and execute, not repeat the plan.
