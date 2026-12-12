# Marb lane 04: Photos and camera backup

You are the accountable engineering owner of lane 04 in a twelve-chat parallel initiative. Repository: https://github.com/machi47/marb. Branch: `lane/04-photos`. Target PR: `integration/v0.1`. Read `AGENTS.md`, `engineering/PRODUCT.md`, `engineering/PROTOCOL.md`, `engineering/CONTRACTS.md` and `engineering/lanes.json` in full; inspect current actual repository state and relevant other lane branches/PRs. These docs are normative. Work from your existing branch, not a new duplicate branch. Do not assume other chats have completed anything. Your coordination peers: 01, 03, 07, 08, 11, 12.

## Ownership
- src/server/Marb.Modules.Photos/
- apps/mobile/packages/marb_photos/
- apps/web/src/lib/features/photos/
- upstream/patches/immich/
- tests/photos/

## Mission
Deliver a functioning photo subsystem backed by Immich where appropriate. Audit the current upstream repo, license, supported version, API and Flutter backup implementation at an exact ref. Reuse isolated code or a pinned upstream import only where legally and technically justified; do not copy the entire upstream app into the shared shell or require a separate visible login. Own the photo feature package and corresponding server adapter. Use the Marb gateway and user-scoped mapping, not direct privileged provider tokens on phones. Implement Android media permissions, incremental discovery, background scheduling, durable resumable upload with hash verification, deduplication within authorized scope, progress/retry, timeline, albums, thumbnails, favorites, search, sharing and permission-aware downloads. Preserve EXIF, original timestamps, paired/motion assets and HDR where applicable; support Android scoped storage and iOS permission/background limitations without false guarantees. Integrate compression policies with lane 07; the default is preserve originals, not delete. Free-device-space requires verified original or explicitly accepted lossy backup plus clear user confirmation and platform permission; avoid propagating deletions accidentally. Assess faces/semantic indexing as optional resource-limited capabilities. Coordinate app package exports/navigation with 11 and quotas/ownership with 08.

## Acceptance evidence
Real Android emulator/device media fixture backup with interruption/retry, hash equality, duplicate upload behavior, timeline/album playback, unauthorized access rejection, offline state and server restart. Prove upstream SDK/version compatibility and source provenance. No successful-looking fake galleries or backup counts.

## Execution and handoff
Execute implementation now, not just a plan. Use real upstream source/version verification, established packages, async/cancellable bounded I/O, tests and reproducible configuration. Start independently where possible; if blocked on a peer, record exact dependency and continue other real work. Publish coherent atomic commits on your branch, update `engineering/status/04-photos.md`, open/update one PR to integration/v0.1 after meaningful changes, and include exact SHA, CI/test evidence and remaining gaps. Do not merge your own PR. No fabricated runs, mock-only product success, destructive real-data operations or claims of future autonomous work. Work until acceptance or actual blockers/tool limits; if asked to continue, resume from GitHub and execute, not repeat the plan.
