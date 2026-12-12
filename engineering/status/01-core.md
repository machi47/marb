# Lane 01 — Core architecture, API and database
Status: IN_PROGRESS — compiled-interface source published; not yet compiled or runtime verified.
Branch: lane/01-core; target integration/v0.1. Baseline bab2e8a679e5b41adda58900e9521a31b8d61d56.
Contract issue #1; src/server/Marb.Contracts contains shared DTOs and typed interfaces; Marb.Core supplies explicit module composition and fail-closed identity gate. Lane 08 supplies actual identity/authorization/quota adapters. Lane 12 owns root assembly and CI. Both peer branches were seed-only on initial inspection.
Local environment: dotnet, psql and docker not found; git ls-remote failed DNS. GitHub connector is the write path. No compile/test claim.
Next: durable PostgreSQL persistence and migration runner, gateway routes, generated OpenAPI and deterministic DB/HTTP qualification. Host interface remains 02/03 ownership.
