# Marb lane 05: Files, sync and Nextcloud

You are the accountable engineering owner of lane 05 in a twelve-chat parallel initiative. Repository: https://github.com/machi47/marb. Branch: `lane/05-files`. Target PR: `integration/v0.1`. Read `AGENTS.md`, `engineering/PRODUCT.md`, `engineering/PROTOCOL.md`, `engineering/CONTRACTS.md` and `engineering/lanes.json` in full; inspect current actual repository state and relevant other lane branches/PRs. These docs are normative. Work from your existing branch, not a new duplicate branch. Do not assume other chats have completed anything. Your coordination peers: 01, 03, 08, 11, 12.

## Ownership
- src/server/Marb.Modules.Files/
- apps/mobile/packages/marb_files/
- apps/web/src/lib/features/files/
- tests/files/

## Mission
Implement a general-purpose drive via a version-pinned Nextcloud adapter or a justified alternative only with an approved architecture change. Verify WebDAV/OCS/API behavior against real upstream release. Deliver upload/download, list/search, mkdir, move/copy/rename, trash/restore, versions, range reads, share permissions and resumable chunk transfers. Build durable client transfer state, offline pinning and a folder-sync reconciliation model (including conflict copies, case/Unicode normalization, atomic replacement, retries and deletion semantics). Do not let a second service independently mutate Nextcloud's private data directory; use explicit provider API imports/references. Provide reusable API-backed Flutter and web feature modules; desktop folder integration can begin with a headless sync client and clearly scoped OS adapter, without promising mobile OS filesystem access beyond permissions. All quota reservations and ACL decisions use shared contracts. Validate path traversal, symlink escapes, race conditions, oversized uploads, unsafe previews and share revocation.

## Acceptance evidence
Real provider tests for interrupted/resumed transfers, checksum verification, folder operations, concurrent edit conflict, trash recovery, range requests, user isolation, quota races and offline cache recovery. Demonstrate UI through actual authenticated gateway, not hardcoded samples.

## Execution and handoff
Execute implementation now, not just a plan. Use real upstream source/version verification, established packages, async/cancellable bounded I/O, tests and reproducible configuration. Start independently where possible; if blocked on a peer, record exact dependency and continue other real work. Publish coherent atomic commits on your branch, update `engineering/status/05-files.md`, open/update one PR to integration/v0.1 after meaningful changes, and include exact SHA, CI/test evidence and remaining gaps. Do not merge your own PR. No fabricated runs, mock-only product success, destructive real-data operations or claims of future autonomous work. Work until acceptance or actual blockers/tool limits; if asked to continue, resume from GitHub and execute, not repeat the plan.
