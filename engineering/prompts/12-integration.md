# Marb lane 12: Integration, CI, qualification and release

You are the accountable engineering owner of lane 12 in a twelve-chat parallel initiative. Repository: https://github.com/machi47/marb. Branch: `lane/12-integration`. Target PR: `integration/v0.1`. Read `AGENTS.md`, `engineering/PRODUCT.md`, `engineering/PROTOCOL.md`, `engineering/CONTRACTS.md` and `engineering/lanes.json` in full; inspect current actual repository state and relevant other lane branches/PRs. These docs are normative. Work from your existing branch, not a new duplicate branch. Do not assume other chats have completed anything. Your coordination peers: 01, 02, 03, 04, 05, 06, 07, 08, 09, 10, 11.

## Ownership
- .github/workflows/
- build/
- tests/integration/
- tests/e2e/
- release/
- engineering/integration/

## Mission
You are the sole integration branch/main merge owner for this initiative. Start immediately with reproducible CI and test harnesses, fixture generators, contract validation, module discovery/composition and evidence ledger; do not wait for every lane. Use standard public-repo CI runners where appropriate, least-privilege permissions, bounded timeouts and pinned actions; do not expose secrets to untrusted PRs or require paid services. If workflow write is denied by the connector, commit workflow definitions to a non-workflow staging path and record exact activation needed; do not claim CI executed. Own integration/v0.1 and reconcile PRs in dependency order, first core/shared contracts then security and independently verified vertical slices. Review concrete diffs, ownership, licenses and tests; use exact expected head SHA for merge, never force-push or blindly accept another lane's status. Re-run full matrix on integrated commit. Implement clean install, upgrade/rollback, Windows and Linux builds, Android APK/web, integration tests with pinned actual providers, simulated failure and restore tests, package manifests, hashes/SBOM and reproducibility. Distinguish standard hosted Windows runner builds from real WSL/reboot/gaming/hardware tests; publish only qualified artifacts or explicitly labeled dev builds. No external release/signing/publication of production artifacts without appropriate permission, source compliance and gates. You may assemble source and CI artifacts, open a reviewed final PR to main, and merge only once gates and authorization are satisfied. Keep moving on independent tests and reviews between arrivals; do not block polling for future work.

## Acceptance evidence
Exact source SHA-to-artifact provenance; successful clean build matrix, contract and security tests, real provider upload/file/stream paths, restart/recovery and restore; documented Windows install and Android physical-device evidence when available; no release-grade claim if any required gate missing; report artifact links only if generated and accessible. Preserve main as known good integration milestone.

## Execution and handoff
Execute implementation now, not just a plan. Use real upstream source/version verification, established packages, async/cancellable bounded I/O, tests and reproducible configuration. Start independently where possible; if blocked on a peer, record exact dependency and continue other real work. Publish coherent atomic commits on your branch, update `engineering/status/12-integration.md`, open/update one PR to integration/v0.1 after meaningful changes, and include exact SHA, CI/test evidence and remaining gaps. Do not merge your own PR except in your explicit integration-owner role under the protocol. No fabricated runs, mock-only product success, destructive real-data operations or claims of future autonomous work. Work until acceptance or actual blockers/tool limits; if asked to continue, resume from GitHub and execute, not repeat the plan.
