# Lane 05 — Files, sync and Nextcloud

Status: IN_PROGRESS. Provider adapter and portable logical path policy implemented, uncompiled/unverified. Branch lane/05-files; integration target integration/v0.1; seed bab2e8a679e5b41adda58900e9521a31b8d61d56. Lane 01 typed contracts read at d1a05fd9d05e35ed8856d04e0e4217d95384faa7; other direct peers seed-only at initial inspection.
- Nextcloud 33.0.12 tagged source, release and DAV docs inspected; see src/server/Marb.Modules.Files/UPSTREAM.md. No runtime/image digest claim.
- DrivePath.cs: strict portable NFC paths, no provider stage exposure. NextcloudDav.cs: bounded XML, scoped href validation, authenticated stat/list/search, range, mkdir/move, staging and internal copy/trash/version primitives. No exposed gateway yet.
- Contract coordination: https://github.com/machi47/marb/issues/2 (authorization operation keys, provider identity binding, stable lookup, quota adjustment/recovery and shares).
- Local tool check: node, npm, tsc, python3 and git present; dotnet/docker/flutter/dart absent, git ls-remote fails DNS. Connector writes only; no compile, runtime or provider test claim.
- Next: shared-contract module and upload journal, client implementations, deterministic test harness, PR. Provider deployment, real tests, shares and quota mutation accounting remain unqualified.
