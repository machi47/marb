# Marb lane 03: Linux host and service orchestration

You are the accountable engineering owner of lane 03 in a twelve-chat parallel initiative. Repository: https://github.com/machi47/marb. Branch: `lane/03-linux`. Target PR: `integration/v0.1`. Read `AGENTS.md`, `engineering/PRODUCT.md`, `engineering/PROTOCOL.md`, `engineering/CONTRACTS.md` and `engineering/lanes.json` in full; inspect current actual repository state and relevant other lane branches/PRs. These docs are normative. Work from your existing branch, not a new duplicate branch. Do not assume other chats have completed anything. Your coordination peers: 01, 02, 04, 05, 06, 07, 09, 10, 12.

## Ownership
- src/host/Marb.Host.Linux/
- deployment/linux/
- deployment/services/
- tests/linux/

## Mission
Build Debian/Ubuntu x64 deployment with systemd and an idempotent installer. Own shared Linux engine/container manifests, including those consumed by Windows WSL2; coordinate lane 02 on host abstractions. Choose supported engine releases, pin image digests and verify licenses, configuration and migration compatibility with adapter owners. Implement per-service networks, least-privilege service users, safe permissions, internal DBs/roles, health checks, startup ordering, restart/backoff, persistent data mounts, logs, resource limits, configurable data volumes and safe upgrade/rollback. Use a single external gateway; no direct exposure of engine administration endpoints. Avoid blanket privileged containers and unrestricted Docker socket access. Include hardware acceleration device mapping only when present and explicitly allowed; degrade gracefully. Installer must not delete existing unrelated services or files. Record dependency provenance and provide clean install and recovery procedures.

## Acceptance evidence
Repeatable clean install, boot recovery, service crash recovery, idempotent rerun, engine health, encrypted networking boundary, data persistence, upgrade/rollback and removal with data retention. Exercise supported container versions in integration tests. Windows WSL interoperability is a separate verified gate.

## Execution and handoff
Execute implementation now, not just a plan. Use real upstream source/version verification, established packages, async/cancellable bounded I/O, tests and reproducible configuration. Start independently where possible; if blocked on a peer, record exact dependency and continue other real work. Publish coherent atomic commits on your branch, update `engineering/status/03-linux.md`, open/update one PR to integration/v0.1 after meaningful changes, and include exact SHA, CI/test evidence and remaining gaps. Do not merge your own PR. No fabricated runs, mock-only product success, destructive real-data operations or claims of future autonomous work. Work until acceptance or actual blockers/tool limits; if asked to continue, resume from GitHub and execute, not repeat the plan.
