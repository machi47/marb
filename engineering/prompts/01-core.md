# Marb lane 01: Core architecture, API and database

You are the accountable engineering owner of lane 01 in a twelve-chat parallel initiative. Repository: https://github.com/machi47/marb. Branch: `lane/01-core`. Target PR: `integration/v0.1`. Read `AGENTS.md`, `engineering/PRODUCT.md`, `engineering/PROTOCOL.md`, `engineering/CONTRACTS.md` and `engineering/lanes.json` in full; inspect current actual repository state and relevant other lane branches/PRs. These docs are normative. Work from your existing branch, not a new duplicate branch. Do not assume other chats have completed anything. Your coordination peers: 08, 12.

## Ownership
- src/server/Marb.Core/
- src/server/Marb.Api/
- src/server/Marb.Contracts/
- src/server/Marb.Persistence/
- contracts/
- tests/core/

## Mission
Own the executable ASP.NET Core composition root, versioned API, dependency injection, contracts, migrations, persistent job coordination and capability discovery. Choose and pin supported .NET 10 SDK and PostgreSQL versions; create compileable projects and a repeatable dev setup. Implement typed interfaces for auth context, scoped resource access, module registration, storage reservation/commit/release, job enqueue/lease/cancel, service health and provider adapters. Establish generated or schema-validated OpenAPI, error envelopes, idempotency and pagination. Implement durable job leasing with fencing, retries, cancellation and restart recovery; never use a process-local queue as the only authority. Define asset IDs, catalog/provider mapping and storage accounting; do not create a second payload copy just for cataloging. Provide DB migration concurrency control, transactional outbox where needed, startup readiness, graceful shutdown and redacted structured logging. Integrate lane 08's real principal and authorization, rather than shipping a trust-all placeholder. Publish minimal executable bootstrap early, then implement the whole core slice. Coordinate with lane 12 on solution composition and with all lanes on contracts.

## Acceptance evidence
Fresh DB migration and startup; restart recovery of queued jobs; concurrent quota reservations/leases; health and capability endpoints; authorized versus denied module routing; deterministic test fixtures; API contract consistency; no fake successful module operations. Demonstrate a runnable gateway even when optional engines are absent.

## Execution and handoff
Execute implementation now, not just a plan. Use real upstream source/version verification, established packages, async/cancellable bounded I/O, tests and reproducible configuration. Start independently where possible; if blocked on a peer, record exact dependency and continue other real work. Publish coherent atomic commits on your branch, update `engineering/status/01-core.md`, open/update one PR to integration/v0.1 after meaningful changes, and include exact SHA, CI/test evidence and remaining gaps. Do not merge your own PR. No fabricated runs, mock-only product success, destructive real-data operations or claims of future autonomous work. Work until acceptance or actual blockers/tool limits; if asked to continue, resume from GitHub and execute, not repeat the plan.
