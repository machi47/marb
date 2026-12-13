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

## Windows SCM composition (PR27 follow-up)

The canonical Marb.Api.exe supports the exact host-owned registration contract (lane 02):

```text
--Marb:Host:WindowsServiceEnabled=true --Marb:Host:WindowsConfigurationPath=<actual CommonApplicationData>/Marb/gateway/runtime.json
```

The real SCM command quotes the second argument as a single argument. The path must equal WindowsGatewayDeployment.DefaultPath and both arguments must be exact; no additional flags. Requires actual Windows SCM context and the configured NT SERVICE\\MarbGateway virtual account. No alternate explicit module composition or ambient appsettings/environment service mode; production builder uses the immutable executable directory, clears ambient configuration and accepts only the peer descriptor's fixed configuration values. AddWindowsService uses MarbGateway service name. The host-owned runtime descriptor and separate ingress binding must agree on server UUID and SID. The actual nonexportable machine TLS leaf is loaded by WindowsIngressCertificateStore; host validates separately escrowed key-encryption PFX digest/key, and the gateway uses lane 08's checked persistent provider and locator rings. No runtime migration secret, no auto-start/registration by the gateway. Schema v1 does not carry provider origins/storage policy; those capabilities remain unavailable until a qualified protected topology configuration is supplied. Do not pass arbitrary provider config by SCM CLI/env. Host installer owns ACLs and actual activation, lane12 qualifies service boot. Linux direct PFX ingress and maintenance commands remain separate.

## Actual module-owned database privilege participants

RuntimePrivilegeParticipant in Marb.Persistence has Id, GrantAsync(NpgsqlDataSource, expectedServerId, role, ct) and VerifyAsync(NpgsqlDataSource, expectedServerId, ct). The actual default composition and maintenance operator register the same selected modules, order core first, identity second, then feature IDs ordinal. Identity uses lane08 SecurityDatabasePrivileges actual methods; photos use lane04 PhotoDatabasePrivileges; compression registers its actual lane07 CompressionDatabasePrivileges participant (required when selected). Duplicates or conflicting owner implementations fail. Each participant owns only its schema and uses its own transaction; partial grant failures require explicit operator repair, not a claim of atomic multi-schema DDL. The actual running restricted login must pass read-only verification before readiness. No broad DML, no immutable audit/identity/ledger writes, no role escalation. Runtime-only startup and feature grants require matching migration manifest, actual selected modules and fixed UUID. The gateway's injected IJobExecutionGate checks CoreRuntime.ProbeAsync for job operations; no work is leased while not ready, renewal/completion refuse, and lookup throws 503 instead of reporting nonexistent jobs. Trusted direct persistence tests may construct queue without gateway gate; production DI never does.

PR27 qualification must use exact assembled current peer revisions. Actual restricted-role tests exercise missing grants -> blocked readiness/queue -> owner provisioning -> TLS authentication, then conditional real host admin/member routes using only synthetic IPC. Windows actual service-manager execution, machine key ACL and real providers require independent integration tests.
