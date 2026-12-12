# Core v1 HTTP contract — implemented route source, unqualified runtime
Generated from minimal API endpoints using Microsoft.AspNetCore.OpenApi 10.0.16; development export /openapi/v1.json (not production exposed). Lane 12 should generate and validate the document against this inventory. No static speculative feature route schema.
Public: GET /health/live (200), GET /health/ready (200 or 503). No identifiers or diagnostics. All /api/v1 routes require real session unless explicitly reviewed AllowAnonymous metadata. Missing identity fails closed.
GET /api/v1/server -> Server
GET /api/v1/capabilities -> Capability[]
GET /api/v1/jobs -> Page<Job>
GET /api/v1/jobs/{id} -> Job
POST /api/v1/jobs/{id}/cancel -> Job (naturally state-idempotent; not an arbitrary submission API)
GET /api/v1/storage -> StorageSummary (scope, catalog, quota nullable, enforcementAvailable)
GET /api/v1/storage/assets -> Page<Asset>
GET /api/v1/storage/assets/{id} -> Asset
Scoped routes: optional scopeKind (PrivateUser default, HouseholdLibrary, Granted) and scopeId (private defaults principal user, household defaults principal household, granted requires explicit ID). Household derived from principal, not user input. RequireResource checks operation and ID. All list queries: limit default 50 max 100, cursor returned as opaque UUID keyset. New insertions earlier in sort order may require refreshing pagination; not a snapshot. No raw provider references, job payloads or lease tokens in responses.
Error envelope application/problem+json: type,title,status,code,correlationId,detail. X-Correlation-Id generated server-side. No error messages from DB/provider exceptions exposed. Missing session 401, denied scope 403, absent authorized row 404, version/idempotency conflict 409, invalid input 400, oversized payload 413, unavailable persistence/provider 503. Feature mutations require persisted scoped Idempotency-Key behavior; core enqueue is internal and stores a request hash + job ID; repeated identical input returns same job (current state), different exact JSON bytes/max attempts conflict. Core cancel uses naturally state-idempotent transition and does not require request replay storage. Generic module mutation replay store not yet implemented; coordinate with 08/feature lanes. No raw provider metadata as authority.
