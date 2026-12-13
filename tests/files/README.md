# Lane 05 qualification

Run component tests from repository root with Node 22+:
```
node tests/files/planner.test.mjs
node tests/files/local.test.mjs
```
The latter writes only a fresh temporary synthetic fixture. These tests cover planner decisions, recovery names, symlink refusal, authenticated encryption, scope isolation and tamper rejection. They are not live gateway/provider tests.

After lane 01/core + lane 08/auth/quota + lane 05/files are composed:
```
dotnet run --project tests/files/Marb.Files.Tests/Marb.Files.Tests.csproj -- --report-xunit results.xml
```
Use the repository's integration runner if its invocation differs. Boundary tests use a synthetic HttpMessageHandler and must not count as live provider qualification.

Run real acceptance against a disposable, isolated Nextcloud 33.0.12 stack with Marb gateway configured through lane 03/08. Two distinct `marb-test-*` users in same household; separate provider accounts, active protected keyring, verified quota baseline and server session identities. Do not use production household data.
```
python3 tests/files/qualify_gateway.py
```
Inject via protected fixture runner: MARB_DISPOSABLE_FIXTURE=YES, MARB_TEST_ORIGIN (trusted HTTPS), MARB_TEST_SERVER_ID, MARB_TEST_USER_A/B, MARB_TEST_TOKEN_A/B. Optional MARB_TEST_QUOTA_RACE_BYTES is only valid when fixture remaining allocation is deliberately sized so one but not two paired reservations fit. Otherwise quota test is BLOCKED. Do not print environment secrets. Unique synthetic folder remains for fixture teardown, not permanent deletion through gateway. The harness exits 2 for any blocked acceptance; 1 for failed check. It cannot currently certify full acceptance because historical restore-as-copy needs a seeded fixture, full UI composition remains unqualified, in-place rollback is not implemented.

Tests must be recorded against exact assembled source/tree SHA, actual provider image digest, host OS/filesystem, quota policy and gateway config. Real provider integration still required; no mocked success, no direct mutation of Nextcloud storage.

Continuation: run `node tests/files/gateway.test.mjs` for actual headless executor + local encrypted journal with synthetic HTTP injection. Real gateway harness also checks grant/revoke, private locator isolation, recycle/restoration and folder move. To check native historical recovery, seed a synthetic provider file with at least one previous version in the disposable account; supply MARB_TEST_VERSIONED_FILE_LOCATOR (Marb protected locator of current file) and MARB_TEST_VERSION_SHA256 (expected SHA-256 of latest listed historical revision). Otherwise version case is explicitly BLOCKED. No real fixture was run in this continuation. Historical raw-tag validation and hidden collection boundary tests added to xUnit project; not executed.

Dec 13 continuation: `node tests/files/web-management.test.mjs` compiles the actual file feature TypeScript against the lane 11 shared types, then executes ten synthetic transport regression scenarios. Requires assembled apps/web/src/lib/api/types.ts and either tsc on PATH or apps/web/node_modules/typescript/bin/tsc. Node 22.16.0 pass observed using exact earlier source artifact and committed test bytes. Add this command to assembled candidate checks, not standalone lane seed. New UploadRecoveryPolicyTests.cs covers unknown quota receipts, legacy unknown provider write intent, verified staging and terminal/charged states; authored but not yet executed at new head. Prior exact 2fa75393 assembled Linux module/test build and 17 xUnit cases passed in run 49102578916. No current-head live-provider or Svelte/Flutter qualification.

## Canonical fixture extension (integration owner)

Use the lane 12 canonical disposable Nextcloud fixture rather than create a parallel provider stack. Lane 05 supplies `fixture_scenarios.py` with reusable scenarios against lane 12's real authenticated GatewayClient. Requires `MARB_NEXTCLOUD_FIXTURE=1` and `MARB_CI_EPHEMERAL_DB=1`, verified server identity, and two distinct synthetic `marb-test-*` accounts. With the fixture's actual client, sessions A and B and server ID, call:

1. `intent = begin_large_upload(client, a, b, server_id)`: upload the first full 4 MiB chunk, replay it, verify wrong-offset and private-access denial and persisted pending state.
2. Stop and restart the actual canonical gateway without deleting its durable data or changing keyrings, then obtain fresh authenticated sessions for those same identities. `entry = finish_large_upload(client, a, b, intent)`: verify resume and replay, finish, read full bytes and exact range, assert quota delta.
3. `qualify_grants_and_recycle(client, a, b, intent, entry)`: exercise actual read/download grants, revocation, trash, retained quota and restored content/identity.
4. `qualify_quota_race(client, a, b, server_id)`: use B's separate empty disposable account; two concurrent 1024-byte reservations compete under a 2048-byte limit. Require one admission and release of winner's uncharged holds.

Import from the assembled tree's `tests/files` directory. These are scenario functions, not a runner: lane 12 owns gateway and provider startup, health, actual restart, keyrings, independently verified volume/byte accounting and teardown. Record the actual image digest, source SHA and results. No provider test has been reported passing merely because these functions compile. The earlier standalone live-test experiment is removed to avoid competing provisioning logic. `qualify_gateway.py` remains the independent authenticated endpoint qualification harness, including native historical restore when a fixture is explicitly seeded.
