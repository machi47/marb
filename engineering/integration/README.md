# Canonical development and release qualification

All twelve lanes have been consolidated into main. New builds qualify the single canonical checkout, not a separately assembled set of branches. Historical locks and lane commits are preserved in Git history and the evidence ledger.

The normal development workflow on main builds and tests actual .NET projects on Linux/Windows, web and Android. Android uses its committed, solver-generated dependency lock. The .NET and web jobs use disposable lock-resolution overlays when the composed graph needs updated locks, and preserve exact tested SHA, generated lock hashes and original source SHA. Those overlays are qualification evidence, not alternate products or production signing. Commit accepted lock files to the canonical source as evidence becomes available.

Provider, host, package and recovery qualification remains separate. Existing fixture workflows run on main and use canonical checkout mode. A development APK or framework-dependent package is not a claim of a working household installer. Keep production deployment, physical Windows reboot/WSL, GPU contention, live provider integration, device background behavior, and complete recovery gates explicit.

Run from the repository root with the pinned toolchain:
- python -m unittest discover -s tests/integration -v
- python build/marb_ci.py preflight --output /tmp/marb-preflight
- python build/canonical_qualify.py --group dotnet --output /tmp/marb-dotnet
- python build/canonical_qualify.py --group web --output /tmp/marb-web
- python build/marb_ci.py android --output /tmp/marb-android

Use fresh output directories and synthetic test accounts. Linux CI uses the disposable PostgreSQL fixture, never a household database. Check release/gates.json and exact source-bound evidence before any production signing or distribution. No release gate is waived by merging development source.
