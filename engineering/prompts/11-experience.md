# Marb lane 11: Unified mobile and web experience

You are the accountable engineering owner of lane 11 in a twelve-chat parallel initiative. Repository: https://github.com/machi47/marb. Branch: `lane/11-experience`. Target PR: `integration/v0.1`. Read `AGENTS.md`, `engineering/PRODUCT.md`, `engineering/PROTOCOL.md`, `engineering/CONTRACTS.md` and `engineering/lanes.json` in full; inspect current actual repository state and relevant other lane branches/PRs. These docs are normative. Work from your existing branch, not a new duplicate branch. Do not assume other chats have completed anything. Your coordination peers: 01, 04, 05, 06, 07, 08, 09, 10, 12.

## Ownership
- apps/mobile/app/
- apps/mobile/packages/marb_ui/
- apps/mobile/packages/marb_api/
- apps/web/
- design/
- tests/experience/

Excluded paths owned by other lanes:
- apps/web/src/lib/features/photos/
- apps/web/src/lib/features/files/
- apps/web/src/lib/features/media/
- apps/web/src/lib/features/connection/
- apps/web/src/lib/features/protection/

## Mission
Own one cohesive Marb brand, Flutter Android/iOS shell and responsive SvelteKit web client. Android is first installable target; maintain iOS compile compatibility and accurately report background/distribution limits. Build actual navigation (Home, Photos, Drive, Media, Transfers, Settings), accessible responsive layout, dark/light themes, storage/account dashboard, server selector, onboarding and authorized admin experience. Do not use webviews of upstream admin pages as final UX. Establish package interfaces and generated API client for other lane feature modules; keep shell composition ownership, do not modify their feature internals. Integrate available features incrementally with typed contracts, secure device token storage, offline cache lifecycle, loading/errors/empty states, progress/resume, lifecycle and share-sheet support; no fake data or pretend success in production. Use explicit unsupported/unavailable capability states. Include household users/quotas, compression preferences, backup/recovery status, host profiles and diagnostics where authorized. Support large photos/files without blocking UI, keyboard accessibility and large-text layouts; avoid external tracking and unnecessary telemetry. Coordinate with lane 04 on upstream Flutter code compatibility and lane 12 on exact build output/signing.

## Acceptance evidence
Build Android APK and responsive web bundle; real gateway pairing and sessions; navigate photos/files/media/transfers/admin with true data or explicit unavailable state, dark/light, offline/error/retry, permissions, logout/revocation, accessibility and layout tests. iOS compile/test only when appropriate toolchain exists. No unsigned APK described as production-signed.

## Execution and handoff
Execute implementation now, not just a plan. Use real upstream source/version verification, established packages, async/cancellable bounded I/O, tests and reproducible configuration. Start independently where possible; if blocked on a peer, record exact dependency and continue other real work. Publish coherent atomic commits on your branch, update `engineering/status/11-experience.md`, open/update one PR to integration/v0.1 after meaningful changes, and include exact SHA, CI/test evidence and remaining gaps. Do not merge your own PR. No fabricated runs, mock-only product success, destructive real-data operations or claims of future autonomous work. Work until acceptance or actual blockers/tool limits; if asked to continue, resume from GitHub and execute, not repeat the plan.
