# Lane 08 integration contract and operational seam

Current branch lane/08-identity; PR #8 to integration/v0.1. Source consumes lane 01's typed contracts and MigrationRunner, lane 09's actual Gateway IPairingIdentity. Do not duplicate auth, quotas or grant database. All paths here are lane-owned; composition remains 01/12.

## Composition

Reference the three csproj files src/server/Marb.Modules.Identity, Marb.Modules.Authorization and Marb.Modules.Quotas. In explicit Program.Build module list: new IdentityModule(), new AuthorizationModule(), new QuotaModule(), then other feature modules. Lane 09 now owns its strongly typed IdentityPairingAuthority adapter in NetworkingModule; use that registration only. The older separate lane 08 adapter has been removed. Modules register their DatabaseMigration singleton IDs identity.001, identity.002-authorization, identity.003-provider-ownership, quotas.001; core runner lexically orders after core.001. Do not separately register duplicates. All use core NpgsqlDataSource and .NET 10 ASP.NET shared framework, Npgsql 10.0.4 inherited from Marb.Persistence. Verify database grants for marb_identity, marb_authorization, marb_quotas plus scoped read of marb_core.assets; separate migrator role owns schema and DDL, runtime least-privilege DML. No direct engine administrator accounts in gateway config.

Host installer service, under ACL-protected local control, must call IdentityService.BootstrapAsync(householdName,username,displayName,password,ct) exactly once and display/store RecoveryEnrollment.RecoveryCode securely once. No HTTP bootstrap or generic remote command execution. Integration must create the actual protected IPC/setup flow; bootstrap method alone is not an installer. Passwords/recovery not command-line args, not config or logs. Admin creates per-user/shared quota allocations; before enabling writes host/providers must reconcile complete actual usage. Do not turn on quotas with unverified storage.

## HTTP (relative to /api/v1)

| Method/path | Request | Response/notes |
|---|---|---|
| POST /auth/login | username,password,deviceName | SessionTokens; HTTPS only, anonymous |
| POST /auth/refresh | refreshToken | new SessionTokens, previous access invalid, single-use refresh; do not retry ambiguous outcome |
| POST /auth/invite/redeem | code,username,displayName,password | RecoveryEnrollment (user,recoveryCode); one-time, then login |
| POST /auth/recover | username,recoveryCode,newPassword | rotated RecoveryEnrollment, all sessions revoked |
| POST /auth/password | oldPassword,newPassword | authenticated, rotate recovery/all sessions; login again |
| POST /auth/logout | none | 204, revoke current session |
| GET /auth/me | none | UserInfo, no credential data |
| GET /users | none | household admins, bounded list |
| PUT /users/{id}/state | role,disabled | admin, role admin/member, last-admin guard; revoke affected sessions |
| POST /household/invites | role; UUID Idempotency-Key | admin; inviteId,code,expiresAt; same key conflicts rather than replay secret |
| GET /household/invites | none | admin, invite IDs/role/expiry/consumption only |
| DELETE /household/invites/{id} | none | admin; revoke one-time code |
| GET /household/audit?after=&limit= | none | admin, monotonic id cursor, max 100 |
| GET /shares | none | incoming/outgoing grants for caller |
| POST /shares | resourceId,granteeId,operation,lifetimeMinutes; UUID Idempotency-Key | owner, actual catalog asset, exact read grant; expiry 1m–30d |
| DELETE /shares/{id} | none | issuer revoke |
| GET /quotas | none | own private usage |
| GET /quotas/shared | none | household library usage |
| GET /quotas/users/{id} | none | self or household admin, aggregate usage only |
| PUT /quotas/users/{id}/limit | limitBytes | admin; no provider attestation |
| PUT /quotas/shared/limit | limitBytes | admin |

SessionTokens camelCase userId,householdId,deviceId,sessionId,accessToken,refreshToken,accessExpiresAt,refreshExpiresAt. 15m/30d absolute. Auth headers Authorization: Bearer token only; no cookies/query token. Response no-store. JSON max 16KiB, depth 8, unmapped properties rejected, 5s body timeout. 401 invalid/expired, 403 authorization, 409 conflict/replay as documented, 429 rate/quota, 503 missing verified provider/quota. Refresh and password/invite/recovery success responses contain new secrets and are deliberately not replayable; request loss requires explicit login/recovery, not credential storage in generic replay ledger. Shared idempotency store can be used for nonsecret feature mutations; no plaintext session or recovery response persistence.

Lane 09 comparison-code pairing remains its one-shot state machine. Lane 09 IdentityPairingAuthority consumes approved Enrollment and calls IdentityService.EnrollApprovedDeviceAsync with inviter principal, pairingId and label. DB transaction validates inviter, fences unique pairing ID and persists device/session. List/revoke delegates identity. Pairing adapter not a separate bearer scheme. Device credentials are scoped by server user/device/session but are not hardware-bound.

## Feature adapter requirements

Authorize each operation using ICurrentPrincipal and ModuleComposition.RequireScopeAsync. Scope derived from authenticated principal or canonical server resource mapping. Known operation list in Operations; unknown fail closed. 04 photos.upload/read/download/favorite/albums.write; 05 files.read/create/update/delete/share/restore/upload/write/move/copy/list/download; 06 imports.write/read, media keys; confirm exact keys in integration. Grant access uses actual canonical asset OwnerScope with resourceId, not Granted alias; owner-scoped query always required. Grantable reads only. Feature routes that derive scope solely from caller do not yet expose cross-user grant access. No fallback to provider admin keys. ProviderCredentialStore.ResolveAsync is internal only; returns account ref and secret to trusted adapter, never serializable gateway result. Before using the credential, constrain exact upstream resource by canonical catalog mapping. StoreAsync(admin,scope,provider,accountReference,secret,ct) requires protected cipher and unique provider account; RevokeAsync removes local mapping, actual provider revoke remains adapter duty. DataProtectionCredentialCipher.WithCertificate(path,cert) requires host-protected key ring directory + OS-restricted certificate. Credential cache must be disabled or revalidated before each operation. Missing mapping denies.

Trusted worker reauthorization through IResourceAuthorizer accepts the persisted real session tuple while absolute session remains live, even if short access expired; no synthetic admin claims. HTTP ICurrentPrincipal separately requires live access token. Revoke/disable/absolute expiry prevents future checks; worker must recheck before external side effects. Do not expose an API accepting Principal from a client.

## Quota service

Configure Marb:Quotas:Enabled only after host verifies all managed providers/stages/derivatives use the same exact mounted VolumeRoot and no bypass. MinimumFreeBytes default 10GiB; MaxOutstandingPerScope default 1024. No fake free-space probe in production. QuotaLedger.SetLimitAsync(admin,scope,limit,ct), then trusted ReconcileAsync(scope,ProviderUsageSnapshot(original,derivative,temp,UTC observedAt,coverageComplete),ct) while all writers quiesced. Missing/partial coverage disables reserves, no direct client attestation. Existing usage can exceed lowered quota; never delete user data to force compliance.

IQuotaReservations: ReserveAsync scoped key includes class/bytes/lifetime; retries must match; 1s–7d lifetime. Reservation.Bytes is reserved capacity (not actual) for all states; CommitAsync exact actual <= reserved, replay must match; ReleaseAsync only pending/expired after cleanup. Expired holds remain charged; ListExpiredAsync and RecoverCommittedAsync are trusted reconciliation entrypoints, not public HTTP. EnsurePendingAsync before external writes; actual provider fencing/cancellation mandatory. RecordDeletionAsync(scope,class,bytes,key,providerObservedAt,ct) only on verified permanent deletion; reject stale event at/before latest baseline; trash/versions still charged. ReconcileAsync snapshot cannot erase newer mutations or outstanding holds. Physical free checks conservatively subtract all pending/expired holds even if some bytes already staged. Scope/provider enforcement is not proven by a ledger alone; real provider scan, storage topology and lifecycle integration remain release gates.

## Dependencies and verification

.NET 10 ASP.NET Core Identity PasswordHasher (MIT), configured IdentityV3 PBKDF2; source docs https://learn.microsoft.com/en-us/aspnet/core/security/authentication/identity-configuration?view=aspnetcore-10.0. Npgsql 10.0.4 PostgreSQL license via lane 01 https://www.nuget.org/packages/Npgsql/10.0.4. xunit.v3 3.2.2 Apache-2.0 https://www.nuget.org/packages/xunit.v3/3.2.2. No vendor code copied, no production license chosen. Dependency lock files and real compile/test output pending CI. See tests/security/README.md for reproducible test procedure. Lane 12 must run the opt-in disposable real DB/TLS test; skipped tests are not qualification.

Provider ownership hardening: supported binding keys immich/nextcloud/jellyfin must match photos/files/media operation namespace respectively. Account references are immutable per provider and scope; rotation updates secret only. Revocation nulls encrypted credential but retains permanent ownership tombstone and uniqueness. Never reassign an upstream account to another Marb scope, or silently reinterpret existing provider references under a different upstream account. Actual account migration requires a separately qualified catalog/data migration. Provider-side revoke remains required.

## Protected local operator and runtime database role

See src/server/Marb.Modules.Identity/Operator/README.md. The new marb-security executable supports explicit server UUID confirmation, interactive masked-password bootstrap (no HTTP or redirected I/O), and post-migration security schema grant provisioning using the configured migration role. It refuses elevated/runtime-owner/member roles, applies exact DML and sequence rights, excludes audit mutation/delete/DDL and requires separately provisioned core schema USAGE/read grants. Lane 03's public-schema default privileges do not grant rights to module schemas; lane 01/03/12 must configure core grants and package/invoke this operator inside the protected host context. No public DB port or remote generic command route. New runtime-role regression connects as an actual non-owner synthetic PostgreSQL role, verifies login/audit/session operations and denied schema creation/audit mutation. Not yet executed.

Persistent protected key-ring configuration: see [KEY-RING.md](KEY-RING.md), register through AuthorizationModule Marb:Security:KeyRing only with explicitly provisioned certificate/key directory. No provider secret fallback. New identity.004-canonical-accounts migration rejects aliased upstream identities (Immich/Jellyfin UUID, Nextcloud ASCII case-insensitive username). Account references remain immutable; stored ciphertext purpose unchanged. Host 02/03 provision dedicated key directory/certificate/private ACL, backup 10 include required old certs/key ring in independently protected restore inventory.

Security runtime validation: after explicit migration/core/security grant provisioning, call SecurityDatabasePrivileges.VerifyRuntimeAsync(runtimeSource,expectedCanonicalServerId,ct) alongside core runtime verifier before opening ingress. It reads the actual connected role, rejects elevated roles, table/column/sequence privileges outside its exact manifest (including audit mutation), and requires all allowed grants. It never elevates or repairs a runtime connection. Restart/upgrade must recheck permissions. See the disposable non-owner role regression. Core follow-up owner notified.

Quota/provider coupling: new quotas.002-provider-coverage migration depends on quotas.001 and identity.004-canonical-accounts; it transactionally invalidates the relevant scope's verified quota baseline on provider binding insertion, credential update or revocation. It uses the existing quota serialization lock; no capacity or payload is released. The new provider state requires a fresh complete verified provider scan, observed strictly after the binding change. The upgrade invalidates old verified baselines once, retains all committed/held bytes, and does not silently adopt them. Operators must arrange a quiesced rescan; feature writers must call EnsurePendingAsync at each external-write boundary and remain fenced by provider/worker lifetime. No cross-engine automatic usage attestation is claimed.
