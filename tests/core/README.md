# Lane 01 qualification

Run from tests/core with SDK 10.0.405:

```sh
dotnet run --project Marb.Core.Tests/Marb.Core.Tests.csproj
```

xUnit v3 3.2.2 (Apache-2.0; https://www.nuget.org/packages/xunit.v3/3.2.2), self-hosted executable runner; nonzero exit fails CI. Supply a fresh disposable PostgreSQL 18.7 DB named marb_core_test*, MARB_CORE_TEST_CONNECTION and MARB_CORE_TEST_DISPOSABLE=1. The synthetic role qualification requires a disposable cluster admin capable of creating and dropping temporary test login roles; NEVER grant those privileges to the actual runtime gateway. Never use household data. Fixture refuses pre-existing core schema. Tests use synthetic data only.

Coverage: concurrent migrations/ordering/checksums; real restricted DML role and denial of DDL/deletion/identity or schema-ledger mutations; exact read-only migration manifest; real Kestrel restricted-role runtime startup, DB UUID-change latch; protected connection file permissions/ambiguity, runtime-only credential exclusion, unknown and absent modules, persistent key configuration; durable idempotency and reconciliation fencing; concurrent enqueue/exclusive lease/restart/stale fencing, expiry/max-attempt/cancel, scoped catalog/version/keyset pagination/outbox; real loopback Kestrel authorization/denial, generated API inventory, no quota adapter honesty. Conditional host tests exercise a synthetic IPC adapter and explicit test principal when the peer project is present, not the real supervisor or production grant policy.

Latest tested code 27ef89a9cd39fb8f04c437b06ae6082ac2cd63f2, merge checkout fae15644bb03526df3c7e49c6537149ba15abfe6: run https://github.com/machi47/marb/actions/runs/49102305740, Linux artifact 16671372277, Windows artifact 16671431295. Five projects built on each OS; Linux xUnit 15 passed, 0 failed/errors/skipped, 3.025 seconds; independent core process smoke including database stop/restart recovery passed. Windows database tests intentionally blocked. Conditional peer composition, real providers/identity/host and release remain separate qualification. Authoring container has no local .NET/PG/Docker; no local execution claimed.
