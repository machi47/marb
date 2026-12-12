# Lane 08 — Identity, authorization, quotas and security

Status: IN_PROGRESS — first PostgreSQL identity slice implemented, not compiled or runtime-qualified.
Branch: lane/08-identity. Integration target: integration/v0.1. Seed bab2e8a679e5b41adda58900e9521a31b8d61d56.
Consumes lane 01 contracts d1a05fd9d05e35ed8856d04e0e4217d95384faa7 and migration API 8ed7f7591788b37b010fa828b2acfc2218b54ca0. Coordination issue #1.

Identity module: host-only household bootstrap, admin/member, local password hashing (ASP.NET Identity V3 210k PBKDF2), hashed 256-bit opaque access/refresh/invite/recovery/pairing secrets, 15-minute access / 30-day absolute session lifetime, one-time refresh rotation with replay revocation, device revocation, user role/disable updates with last-admin guard, one-time recovery, DB rate buckets, structured audit and bearer-only HTTPS endpoints. Pairing service available to 09; no independent pairing endpoints. Host integration, authorization, quotas, provider credential protection and qualification remain in progress.

Environment: dotnet/psql/docker absent; direct git DNS failed. GitHub connector used for atomic commits. No compile/test claim. Next: authorization/permission and provider credential mapping; quota ledger; integration/security test harness and threat model. Lane 01/12 must register module + migration and wire protected bootstrap. No merges by lane 08.
