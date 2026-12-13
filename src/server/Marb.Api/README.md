# Core gateway development

SDK 10.0.405, PostgreSQL 18.7, Npgsql 10.0.4, ASP.NET OpenAPI 10.0.16. Core database is separate from upstream engine databases. Use a disposable DB, never household data.

From src/server/Marb.Api, with the pinned SDK and a fresh disposable PostgreSQL database:

```sh
dotnet --version
dotnet build Marb.Api.csproj
ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:5080 ConnectionStrings__Marb='<synthetic DB connection string>' dotnet run --project Marb.Api.csproj --no-launch-profile
curl http://127.0.0.1:5080/health/live
curl http://127.0.0.1:5080/health/ready
curl http://127.0.0.1:5080/openapi/v1.json
curl -i http://127.0.0.1:5080/api/v1/server
```

PowerShell: set the corresponding environment variables before running. Last request must return 401 without a real session. Development OpenAPI is loopback-only; production plaintext is rejected. The standalone gateway has no fake identity, quota, provider, or host adapter. Core readiness does not prove real household/provider qualification.

For a disposable test PostgreSQL instance, use the CI-pinned postgres:18.7-alpine image digest recorded in lane 12's report; bind only loopback. Never expose PostgreSQL to the LAN or commit credentials. Bound Npgsql connection and command timeouts; do not enable parameter/sensitive logging.

## Actual assembled deployment

See [core host contract](../../../contracts/core-host.md) for the explicit module list, protected file configuration, private TLS ingress, database maintenance commands, runtime-only verification, host API, workload and lock evidence.

The default executable selects compile-time module references, not dynamic loading. Real lane 08 security trio is required by the feature references. Runtime module overrides cannot invent missing modules. Files/media require protected persistent key rings. Modules register their own migrations, and the core migration runner deduplicates identical definitions, rejecting divergent IDs/checksums/dependencies. Do not mutate applied scripts. Use a separate DDL role only in the host-local maintenance process; give the gateway only the restricted runtime connection and expected database UUID. Lane 08 owns bootstrap, lane 02/03 installer/host protection, lane 09 ingress policy, lane 12 final assembly qualification. No full deployment claimed from standalone tests.
