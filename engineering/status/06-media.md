# Lane 06 — Media, playback and imports
Status: IN_PROGRESS — first implementation slice; not compiled.
Branch lane/06-media; target integration/v0.1; prior seed bab2e8a679e5b41adda58900e9521a31b8d61d56.
- Imports project: public-only HTTP(S) transport (DNS checked at socket connect, redirect checks, no proxy/cookies), bounded streamed download, signature classification, SHA-256, staged immutable output, scoped API, real shared quota/job/catalog/workload interfaces, cooperative cancellation and bounded retries.
- Verified lane 01 source: Marb.Contracts/Interfaces.cs and Models.cs; Marb.Core/Module.cs; PostgresAssetCatalog.RegisterAsync is idempotent by scoped provider reference. Shared signature issue #1; composition pending integration.
- Not claimed: full codec validation, file imports, user-selected transcoding, Jellyfin scanning, offline clients, crash reconciliation, physical-disk enforcement, runtime authorization or integration tests. Quota commit/register/job completion are separate; published orphans need reconciliation, queued cancellations rely on quota expiry; worker auth must revalidate session/grants with lane 08 (no synthetic privileges).
- Environment: dotnet, Docker, Dart, Flutter absent; git ls-remote failed DNS. Connector Git data API used. No compile/run claim.
- Next: Jellyfin scoped proxy + negotiation + HLS, client features, synthetic and real fixture qualification scripts; coordinate import mounts, worker reauthorization and quota semantics.
