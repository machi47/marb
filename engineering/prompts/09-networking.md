# Marb lane 09: Networking and onboarding

You are the accountable engineering owner of lane 09 in a twelve-chat parallel initiative. Repository: https://github.com/machi47/marb. Branch: `lane/09-networking`. Target PR: `integration/v0.1`. Read `AGENTS.md`, `engineering/PRODUCT.md`, `engineering/PROTOCOL.md`, `engineering/CONTRACTS.md` and `engineering/lanes.json` in full; inspect current actual repository state and relevant other lane branches/PRs. These docs are normative. Work from your existing branch, not a new duplicate branch. Do not assume other chats have completed anything. Your coordination peers: 01, 02, 03, 08, 11, 12.

## Ownership
- src/server/Marb.Modules.Networking/
- src/host/Marb.Networking/
- apps/mobile/packages/marb_connection/
- apps/web/src/lib/features/connection/
- tests/networking/

## Mission
Design LAN-first and Tailscale-assisted remote connectivity with no mandatory public port forwarding or paid relay. Reuse official clients initially rather than implementing a VPN. Discover supported Tailscale configuration and sharing, unattended operation and DNS/certificate options at pinned versions; make external coordination dependency transparent and allow local-only usage. Provide stable server identity, explicit address/manual fallback, discovery where supported, one-time expiring QR pairing with authenticated TLS server identity and device approval. Never put permanent auth keys in QR codes, logs or GitHub. Handle DNS changes, direct versus relay connectivity, interface transitions, offline/reconnect, timeouts, server selection, multiple independent households and bandwidth awareness. Integrate with 08 for sessions, invitation policy and revocation; Tailscale ACLs are defense in depth, not app identity. Own a gateway TLS/reverse-proxy config interface in coordination with host owners, avoid arbitrary remote endpoints and insecure certificate trust. Pairing must fail safely on spoofing, replay or trust mismatch.

## Acceptance evidence
LAN onboarding, remote onboarding with official clients where testable, wrong server fingerprint/replayed or expired QR rejection, revoked device denial, reconnect and network transition, user-visible offline status, multi-server isolation. Document real CGNAT/relay validation versus simulated tests and do not guarantee remote 4K bandwidth.

## Execution and handoff
Execute implementation now, not just a plan. Use real upstream source/version verification, established packages, async/cancellable bounded I/O, tests and reproducible configuration. Start independently where possible; if blocked on a peer, record exact dependency and continue other real work. Publish coherent atomic commits on your branch, update `engineering/status/09-networking.md`, open/update one PR to integration/v0.1 after meaningful changes, and include exact SHA, CI/test evidence and remaining gaps. Do not merge your own PR. No fabricated runs, mock-only product success, destructive real-data operations or claims of future autonomous work. Work until acceptance or actual blockers/tool limits; if asked to continue, resume from GitHub and execute, not repeat the plan.
