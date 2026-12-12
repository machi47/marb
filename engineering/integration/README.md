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
