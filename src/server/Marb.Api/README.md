# Core gateway development
SDK 10.0.405, PostgreSQL 18.7, Npgsql 10.0.4, ASP.NET OpenAPI 10.0.16. Versions verified against official release/NuGet listings 2026-12-12. Core DB separate from upstream engine databases. Use a disposable DB; do not run tests on real household data. No global build files changed (12 owns them).
From src/server/Marb.Api, run with the pinned SDK and an existing fresh PostgreSQL database:
  dotnet --version
  dotnet build Marb.Api.csproj
  ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:5080 ConnectionStrings__Marb='<synthetic DB connection string>' dotnet run --project Marb.Api.csproj --no-launch-profile
PowerShell: set the same variables via $env:NAME before dotnet run.
For a disposable local database: docker run --rm --name marb-core-dev -e POSTGRES_DB=marb_dev -e POSTGRES_USER=marb_dev -e POSTGRES_PASSWORD=<generated-test-only-password> -p 127.0.0.1:55432:5432 postgres:18.7. Image tag specified, digest not verified; 03/12 own deployment manifest/digest. No real credentials in tracked config. Do not expose PostgreSQL on the LAN. Configure ConnectionStrings__Marb with Host=127.0.0.1;Port=55432;Database=marb_dev;Username=marb_dev;Password=<test password>;Timeout=5;Command Timeout=15.
  curl http://127.0.0.1:5080/health/live
  curl http://127.0.0.1:5080/health/ready
  curl http://127.0.0.1:5080/openapi/v1.json
  curl -i http://127.0.0.1:5080/api/v1/server
Last command must return 401 without a real session. Standalone core readiness covers migrations and DB, not household onboarding or provider qualification. Optional providers missing => unavailable. Identity and quota adapters are mandatory before real user traffic. No credentials, fake principal or fake engine.
Production: provision real TLS certificate and HTTPS listener; direct plaintext is rejected outside Development loopback. Trusted proxy termination requires explicit reviewed configuration with lane 09/12. Set ConnectionStrings__MarbMigrations to a separate DDL-capable role when runtime role is limited; grant runtime only needed table/sequence permissions (no DDL). Bound timeout via Npgsql connection config. Disable parameter logging; never enable sensitive logs. Deployment role provisioning, secrets and certs are not part of this local setup.
Module assembly: supply explicit IMarbModule list to Program.Build and register all real adapters before fallback; lane 12 owns assembly wiring. Modules use DatabaseMigration records with namespaced sortable IDs. Core applies known scripts transactionally with a database-wide advisory lock; do not mutate applied scripts. Provider module migration dependencies must be declared and coordinated, not inferred from arbitrary filenames.
