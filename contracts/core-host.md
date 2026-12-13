# Core executable host composition and local database operator

Status: implementation on lane 01, standalone qualification 49102305740; conditional peer composition must be qualified at the exact assembled revision by lane 12.

## Composition and ownership

The default `Marb.Api` executable is the single composition root. No dynamic plugin discovery or second gateway. Security trio (identity, authorization, quotas) is compiled together when present. Feature references require that trio. Actual module constructors are explicit in BuiltInModules. Compile switches in Marb.Api.csproj select available projects; setting a switch true with an absent project fails build. Runtime `Marb:Modules:{photos,files,media,imports,compression,networking,protection,host}` boolean overrides control registration; unknown keys and explicitly requested absent modules fail startup. Compiled features default enabled except host and protected-locator features. Files/media require complete protected key configuration; absent configuration disables them, explicit enable without it fails. An explicit IMarbModule list passed to Program.Build is a test/integration seam, not an alternate production executable. Lane 12 qualifies the actual assembled graph; lane 08 owns real identity, grants, quota, and security operator. Lane 02 owns Windows host IPC and platform policy; lane 03 owns Linux host; lane 09 owns pairing and private ingress.

## Protected configuration

All filesystem paths must be host-provisioned absolute existing paths. Secret files contain only the UTF-8 value (optional trailing CR/LF), no embedded control characters. Unix files and immediate secret directories must disallow group/other permissions; symlink/reparse ancestors rejected. Windows protected ACL ownership and deployment identity remain an installer requirement, not proven by path validation alone. Secrets are not CLI arguments, not tracked config. Runtime DB connection file max 16 KiB; certificate password file max 4 KiB. Bind only explicitly approved private addresses.

| Key | Meaning |
|---|---|
| Marb:Database:RuntimeConnectionFile | Runtime-only DML PostgreSQL connection string file |
| Marb:Database:MigrationConnectionFile | DDL connection string file, operator process only |
| Marb:Database:RuntimeOnly | true in provisioned runtime mode; migration settings forbidden |
| Marb:Database:ExpectedServerId | Required nonempty server UUID in runtime-only mode |
| Marb:Security:ProviderKeyRingPath | Separate credential-encryption key ring directory |
| Marb:Security:LocatorKeyRingPath | Separate ASP.NET Data Protection key ring directory |
| Marb:Security:KeyEncryptionCertificatePath | RSA private-key PKCS#12, currently valid |
| Marb:Security:KeyEncryptionPasswordFile | Optional password file |
| Marb:Ingress:Origin | Canonical HTTPS origin, validated by lane 09 |
| Marb:Ingress:Addresses | Explicit array of private IP addresses |
| Marb:Ingress:CertificatePath | TLS PKCS#12 with private key, distinct from encryption key |
| Marb:Ingress:PasswordFile | Optional password file |
| Marb:Ingress:ExpectedServerId | Optional pairing UUID fence; configure same expected DB UUID |
| Marb:Host:WindowsPipeEnabled | Opt-in real lane 02 Windows supervisor adapter |

Use environment key separator double underscore; e.g. Marb__Database__RuntimeOnly=true. ASP.NET inline ConnectionStrings:Marb / ConnectionStrings:MarbMigrations remain development-compatible alternatives to the corresponding file, never both. Production must not pass a migration credential to the gateway. No plaintext key-ring fallback or surprise certificates. Lane 09 validates actual ingress certificate/address policy. Lane 02/03 provision directories/certificates and back up persistent key rings securely; losing the keys can make credentials/locators unusable. Rotation and recovery are not yet qualified.

## Local provisioning sequence

Provision the isolated database and two distinct database roles using trusted host tooling; core does not create roles. Stop writers before schema operations. Set the same module configuration for maintenance and runtime so their migration manifests agree. Only in the protected maintenance process, supply Marb__Database__MigrationConnectionFile. Run from the executable directory, with the selected build:

```sh
dotnet Marb.Api.dll db-migrate --fresh
# On an already provisioned database, use this instead, never --fresh:
dotnet Marb.Api.dll db-migrate --server-id SERVER_UUID
dotnet Marb.Api.dll db-grants --server-id SERVER_UUID --runtime-role RUNTIME_ROLE
```

Replace placeholders with the actual UUID and existing restricted login role. Fresh mode refuses an existing core schema; existing mode checks UUID under the migration lock before applying any SQL. Record the printed server UUID. Core grants exactly SELECT for immutable server_identity/schema_migrations; SELECT/INSERT/UPDATE for jobs/assets/outbox/idempotency, no DELETE/DDL or grant option. The compiled security trio calls the actual lane 08 security grant operator after core grants; other module tables/grants must be owned and coordinated by their modules. A failed later grant step does not imply earlier core grants rolled back. Do not substitute superuser credentials to bypass failed qualification. Exit codes: 0 success, 1 failure, 2 invalid arguments. No network listener is started by these commands.

The running gateway receives only the restricted runtime connection file, RuntimeOnly=true and ExpectedServerId. It verifies exact migration IDs/checksums read-only and verifies core privileges/UUID. Liveness is process health, readiness is database health, not household/provider acceptance. A detected DB UUID change latches fail-closed until deliberate controlled restart; never accept a different household DB as transient recovery. Normal same-UUID database interruption can recover. Lane 08's local marb-security operator owns household bootstrap; never expose bootstrap/DDL over HTTP.

## Host API and workload

Routes under /api/v1 are registered only with the host module. Both require a real current principal and explicit household-admin authorization from lane 08 for canonical household scope. Unimplemented grant policy denies. GET /host/status uses host.read; PUT /host/profile uses host.manage with exactly one Idempotency-Key, JSON {"profile":"Gaming"} (max body 4096). Allowed case-sensitive profiles: Auto, Balanced, Gaming, Paused. A 200 response projects observedAt, ready, diskWritable, freeBytes, totalBytes, requestedProfile, effectiveProfile, gameDetected, detectionAvailable, backgroundConcurrency; unavailable disk capacity is null. No raw pipe proxy, commands, paths or diagnostic secrets. Stale/unavailable host or unconfirmed profile returns 503; malformed input 400; missing/denied identity 401/403; idempotency conflict/ambiguous effect 409. Replay is actor/scope/operation-key fenced, same request returns saved response; interrupted effects require reconciliation, not blind re-execution. Request time is bounded. Host status snapshots must be initialized and fresh. Host capability reflects actual adapter health.

Windows opt-in installs the actual WindowsHostPipeClient and CoreWorkloadPolicy; marb.jobs and compression map to CpuBackground, media.url_import to DiskBackground, media.playback.transcode to Transcode. Compression gets a real continuation signal. Linux policy adapter and real host permission/runtime qualification remain lane 03/12 dependencies. No permissive fallback. Capability availability is not proof a provider operation works.

## Lock evidence

Three invariant projects have actual generated NuGet lockfiles from Linux stage-security artifact 16669969985, with matching dependency JSON from Windows stage-host artifact 16671226781 (CRLF differs), run https://github.com/machi47/marb/actions/runs/49101641578. The committed files are Linux bytes; SHA-256:
- Marb.Contracts: a29c6aa8cfb81874ff8bb78dc369d7416f28c9b8cc47e99592bfc019b20c41eb
- Marb.Core: a201c94d5d89f0202575c18d46327dd533220463ca34501c6cec469aa292d614
- Marb.Persistence: 80bbc8915f256bfffa16f90a8c1155e9e01b07f03b3ff6a934ec8755efbd6fa1

API and test project graphs differ between composition stages. Do not reuse those differing locks or invent hashes; lane 12 must generate and qualify locks for the final assembled profile and coordinate a profile-specific approach if standalone graph remains supported.
