# Lane 12 — Integration, CI, qualification and release

Status: IN_PROGRESS — executable CI harness, synthetic fixture generator, ownership and evidence gates implemented; initial harness/ownership verified; product tests pending.
Branch: lane/12-integration; target integration/v0.1; parent seed bab2e8a679e5b41adda58900e9521a31b8d61d56.

- build/marb_ci.py discovers real tracked .NET/web/mobile projects, runs bounded commands, captures logs and SHA-bound reports; checks PR ownership and source manifest.
- build/fixtures.py generates deterministic synthetic PNG, text, resumable transfer binary and WAV.
- build/qualification.py and release/gates.json fail closed on absent, mismatched or modified evidence; not a cryptographic attestation or production authorization.
- tests/integration/test_harness.py exercises ownership, fixtures, negative qualification.
- engineering/integration/README.md and toolchain.json record matrix and independently fetched upstream tag/action pins.

Initial integration/main at seed; core contracts/persistence advancing, contract issue #1 pending review. No lane PRs at initial inspection. Local clone failed DNS; local dotnet/flutter/docker absent. No local build or product test claim. Workflow activation, exact CI evidence, core review, cross-lane assembly, real provider tests, installer/restore, locks/SBOM, hardware qualification remain pending. No production licensing/signing/publication authorized.

## Evidence and second increment
PR #9 https://github.com/machi47/marb/pull/9; prior head 9d8a6ef6cb5235f234d2a9c4564389841074cee0. GitHub accepted active workflow. Push run 49001838278 preflight passed harness; PR run https://github.com/machi47/marb/actions/runs/49001850072 all five jobs success, including PR ownership and harness tests (preflight log job 150720219697). Actual PR merge checkout aa588fddd70f9808469f44415464a76c51d4315a; five report artifacts exist. No product source on that checkout: .NET, web and Android marked BLOCKED, not product test passes.
Core PR #6 reviewed at fc36c8be and c8a08be: explicit IMarbModule registration, fail-closed gate, migration/runtime, HTTP contract, executable xUnit v3 test fixture requiring fresh DB. Core SDK pin moved within lane ownership. Core remains draft/uncompiled. 
Added native xUnit XML runner and nonzero passed-count gate, per-project locked restore where lock exists, platform-aware builds, dependency graph command logs, reproducible-within-run source ZIP, opt-in disposable PostgreSQL 18.7 by verified linux/amd64 manifest digest (https://hub.docker.com/layers/library/postgres/18.7-alpine/images/sha256-21972f924ebcc8ab732377382b38f1c8e192ec060c4a6e52fe6f593ee9b52272; test-only, not production security qualification), independent real gateway process smoke tests including unauthenticated contract, DB outage/restart, gateway restart, production HTTP rejection. New code awaits CI at current PR head; no executed E2E claim.

## Integrated milestone and independent qualification
Infrastructure PR #9 merged by lane 12 at 596f24b2e8dedf80025a05803c098b92860b90a2, exact reviewed head e794429fd1c3dae68d031d956b11841260e21f9e, PR run https://github.com/machi47/marb/actions/runs/49002270630 all five jobs success. Preflight job 150721563219 verified ownership, harness tests and repeated source archive; checkout cdd3cab3095d86d865f6864346a05231103922ad. Seed product jobs BLOCKED. Main untouched. Integration push run 49002387151 initiated.
Lane 12 fast-forwarded non-destructively to merged infrastructure. New candidate workflow builds immutable peer head 6f7541ddb64dec6e5edf022e085bf6384ef88b5d (core #6) against 596f24b2e8dedf80025a05803c098b92860b90a2 on isolated Linux and Windows hosted runners using git merge-tree/commit-tree and temporary worktrees; no peer ref or integration mutation. Ownership validates each lane against base manifest; source SHA, tree and parent evidence recorded. Actual candidate results pending. engineering/integration/ledger.json records integrated milestone. Other peer PRs draft; no unreviewed merge.
