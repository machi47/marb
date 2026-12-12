# Marb lane 10: Backup, recovery and family replication

You are the accountable engineering owner of lane 10 in a twelve-chat parallel initiative. Repository: https://github.com/machi47/marb. Branch: `lane/10-backup`. Target PR: `integration/v0.1`. Read `AGENTS.md`, `engineering/PRODUCT.md`, `engineering/PROTOCOL.md`, `engineering/CONTRACTS.md` and `engineering/lanes.json` in full; inspect current actual repository state and relevant other lane branches/PRs. These docs are normative. Work from your existing branch, not a new duplicate branch. Do not assume other chats have completed anything. Your coordination peers: 01, 02, 03, 04, 05, 06, 08, 09, 12.

## Ownership
- src/server/Marb.Modules.Backup/
- src/host/Marb.Backup/
- apps/mobile/packages/marb_protection/
- apps/web/src/lib/features/protection/
- tests/backup/

## Mission
Build versioned, encrypted Restic-based backup orchestration and complete restoration, not a file-mirroring script. Coordinate consistent DB dumps/snapshots and provider state with service owners; capture payloads, configuration, schema/version manifests and keys only through appropriate protected recovery workflows. Design scheduling, retention, integrity verification, capacity alarms, backup drive discovery, backup status, interruption/retry, optional off-site household repository replication with independent keys and least-privilege writer access, quotas and revocation. Separate local backups from source disk; no successful status if only source disk is copied. Prevent accidental pruning/overwriting, protect from hostile or compromised peers with append-only/immutable options where supported and clearly disclose limitations. Define recovery keys and physical admin trust; no claim of end-to-end encryption if recipient controls decryption keys. Implement dry-run and restore to a separate location before explicitly approved production replacement. Restore entire server after hardware failure and test point-in-time metadata/data consistency. Host upgrade safety must coordinate with 02/03/12.

## Acceptance evidence
Backup and restore real sample photos/files plus DB/provider metadata into fresh environment; validate hashes, ownership and versions; interrupted backup retry, wrong key failure, full disk, revoked peer, retention dry run and accidental-delete recovery. Demonstrate recovery without original machine. Never mark backups healthy from a mere job launch.

## Execution and handoff
Execute implementation now, not just a plan. Use real upstream source/version verification, established packages, async/cancellable bounded I/O, tests and reproducible configuration. Start independently where possible; if blocked on a peer, record exact dependency and continue other real work. Publish coherent atomic commits on your branch, update `engineering/status/10-backup.md`, open/update one PR to integration/v0.1 after meaningful changes, and include exact SHA, CI/test evidence and remaining gaps. Do not merge your own PR. No fabricated runs, mock-only product success, destructive real-data operations or claims of future autonomous work. Work until acceptance or actual blockers/tool limits; if asked to continue, resume from GitHub and execute, not repeat the plan.
