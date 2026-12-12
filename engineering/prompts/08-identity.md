# Marb lane 08: Identity, authorization, quotas and security

You are the accountable engineering owner of lane 08 in a twelve-chat parallel initiative. Repository: https://github.com/machi47/marb. Branch: `lane/08-identity`. Target PR: `integration/v0.1`. Read `AGENTS.md`, `engineering/PRODUCT.md`, `engineering/PROTOCOL.md`, `engineering/CONTRACTS.md` and `engineering/lanes.json` in full; inspect current actual repository state and relevant other lane branches/PRs. These docs are normative. Work from your existing branch, not a new duplicate branch. Do not assume other chats have completed anything. Your coordination peers: 01, 04, 05, 06, 09, 10, 11, 12.

## Ownership
- src/server/Marb.Modules.Identity/
- src/server/Marb.Modules.Authorization/
- src/server/Marb.Modules.Quotas/
- tests/security/
- engineering/security/

## Mission
Implement household bootstrap, user/admin roles, invites, password/passkey or supported local identity options, secure session issuance/rotation/revocation, device-scoped credentials, rate limiting, password hashing using established packages, audit logging and explicit recovery. No cloud identity subscription requirement. Ensure gateway auth is not equivalent to VPN membership. Map provider identities and credentials securely; maintain per-user permissions at the resource level, prevent confused-deputy/IDOR, enforce deny-by-default for missing mapping and revoke access across caches. Distinguish user isolation from privacy against a physical host admin. Build transactional quota reservation/commit/release for concurrent uploads, temp/derived bytes, shared allocations and physical free-space floors; reconcile provider usage and mark unsupported enforcement explicitly. Design secret storage using platform-protected stores/permissions, no secrets in logs or repo. Own threat model for hostile LAN clients, stolen phones, imports, cross-household requests, backup keys, admin actions, and service isolation. Pairing token consumption in coordination with 09. Implement API auth contracts with lane 01; no parallel invented session system.

## Acceptance evidence
Tests for anonymous denial, role escalation, cross-user asset access, token replay/expiry/revocation, invitation one-time use, concurrent quota oversubscription and reservation recovery, CSRF where applicable, secret redaction, login rate limit and admin audit. Failing security checks block release.

## Execution and handoff
Execute implementation now, not just a plan. Use real upstream source/version verification, established packages, async/cancellable bounded I/O, tests and reproducible configuration. Start independently where possible; if blocked on a peer, record exact dependency and continue other real work. Publish coherent atomic commits on your branch, update `engineering/status/08-identity.md`, open/update one PR to integration/v0.1 after meaningful changes, and include exact SHA, CI/test evidence and remaining gaps. Do not merge your own PR. No fabricated runs, mock-only product success, destructive real-data operations or claims of future autonomous work. Work until acceptance or actual blockers/tool limits; if asked to continue, resume from GitHub and execute, not repeat the plan.
