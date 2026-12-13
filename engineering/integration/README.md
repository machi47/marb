# Integration qualification

Development CI is not release qualification. The matrix checks actual tracked projects; absent projects are BLOCKED in report.json, command failures fail the job, and --strict also fails blocked checks. PR ownership checks use the base commit manifest and immutable base/head SHAs. Checkout source manifests and artifacts have SHA-256 digests. No deployment or production signing occurs.

Run from repository root with Python 3.11+ and Git:
- python -m unittest discover -s tests/integration -v
- python build/marb_ci.py preflight --output /tmp/marb-preflight
- python build/marb_ci.py dotnet --output /tmp/marb-dotnet
- python build/marb_ci.py web --output /tmp/marb-web
- python build/marb_ci.py android --output /tmp/marb-android
- python build/fixtures.py /tmp/marb-fixtures

Use fresh output directories, especially for packaged artifacts. Hosted Linux and Windows jobs build available projects; WSL lifecycle, reboot, GPU/gaming behavior and physical Android are separate gates. Flutter APK is debug-only. Restore dependency locks and real provider images must be supplied by their owners before claiming reproducibility. No release gate is waived because of a successful development job.

Integration order: 12 infrastructure, 01 core/contract issue review, 08 identity/security, 03/02 host, 09 pairing, 04/05/06 real-provider vertical slices, 07 processing, 10 restore, 11 end-to-end clients. Review exact diffs and handoffs; merge only reviewed, passing applicable checks at expected head SHA. Incomplete or unverified PRs stay drafts. Revalidate the assembled SHA, not just individual lane tips. Integration owner coordinates cross-lane contract changes and records actual evidence.

For release review, create an external evidence ledger using release/gates.json. Each gate entry requires gate, state, sourceSha, procedure, reviewedBy, environment and evidence [{path,sha256}]. Evidence paths must be relative to the evidence root. Run python build/qualification.py --ledger LEDGER --evidence-root EVIDENCE --source-sha SHA. This only verifies shape and file integrity, not authenticity, factual success, reviewer authority or signature; independently inspect original CI runs/device results. Never commit secret-bearing logs or real data. No production artifacts without authorization and license review.

### Core runtime qualification
Linux CI sets MARB_CI_EPHEMERAL_DB=1. The fixture creates an isolated, uniquely labeled PostgreSQL 18.7 container, binds only loopback on a dynamically allocated port, generates ephemeral synthetic credentials, runs xUnit native XML tests with a nonzero passed count, then removes only its labeled container and its anonymous volumes. The separate process test creates a new DB and verifies contract, denial, readiness during a real DB stop, DB and gateway restart, and production HTTP rejection. Local execution is opt-in; never point this at real data. Windows hosted CI compiles but marks DB runtime tests BLOCKED; that is not WSL qualification. The PostgreSQL 18.7 image is a test fixture, not a production selection or a vulnerability clearance; reconcile with lane 03 PG16 deployment and run compatible DB matrix before release. Source ZIP repetition is only within one Git runtime, not full reproducible builds. Dependency graph logs are not a complete SBOM.

### Independent lane candidate review
Update engineering/integration/candidate.json with exact current integration base and ordered peer head SHA(s), after review and ownership checks. Lane 12's push-only candidate workflow uses immutable commits and builds an ephemeral merge tree, preserving base/head/tree/SHA in candidate.json; it cannot update branch refs. The report contains candidate preflight/.NET subreports and is explicitly not release qualification. Re-check current PR head and base, then merge only after applicable independent gates; re-run CI on actual integrated SHA. Candidate workflow currently focuses .NET, not web/mobile or deployment. Maintain engineering/integration/ledger.json for observed runs and merge provenance. No automatic merge or release.

### Host qualification
The host-candidate workflow assembles exact 02/03/10 snapshots without merging, then runs PowerShell AST parsing, Bash syntax, static service isolation/digest inspection, .NET host builds, pinned Go 1.23.2 test/builds and the actual Restic 0.18.1 test using independently verified GitHub release asset digest. Restic is test-only and downloaded into disposable runner storage; test replaces physical disk proof, not the Restic executable. Windows build is compile-only, not native WSL or two-disk backup qualification. Repeat build hashes apply only within one runner/toolchain. Installer/rollback, runtime provider images, physical disk/Windows/Android and source-compliance gates remain separate. The PostgreSQL fixture now publishes an explicit loopback port and checks that it survives stop/start; an isolated test independently verifies row persistence before interpreting gateway recovery failures.
