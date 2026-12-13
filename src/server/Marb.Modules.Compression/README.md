# Compression module v0.1

Register CompressionModule in lane 01/12's explicit module composition. References exact
Marb.Contracts and Marb.Core source at lane 01 c8a08be4d90bde20220617eab5a19e6ed0b1327a.
No shared paths or schema changed. Worker uses IJobQueue and IWorkloadPolicy; no private job queue.

- GET /api/v1/compression/capabilities: modes, current native encoder smoke outcomes,
  size/duration limits, original retention and supported source format profile. No device paths.
- POST /api/v1/compression/jobs: scoped asset UUID + policy, Idempotency-Key (8–128 token chars).
  Example body: {"scope":{"householdId":"uuid","kind":"PrivateUser","scopeId":"uuid"},"assetId":"uuid","policy":{"mode":"ReversibleArchive","maxOutputBytes":1048576}}.
  PreserveOriginal returns the original UUID and no job. Other modes return HTTP 202 only
  after the coordinator has admitted quota + durable shared job. No replacement endpoint.
- GET /api/v1/compression/jobs/{jobId}/result?householdId=uuid&kind=PrivateUser&scopeId=uuid
  returns public job and committed result; authorize original and derivative separately.
- Existing shared /api/v1/jobs routes control job status/cancellation.
- Permission keys compression.create and compression.read are proposals in issue #10;
  lane 08 must map them to current resource/session grants. No wildcard authorization.

Storage: Compression:Storage:RootPath must be a pre-created private service-owned directory.
No public static serving. Same-filesystem stage/objects; random object references, not path
parameters. Sealing atomically renames a complete payload+manifest directory; only the
coordinator can expose a committed catalog reference. Journal persists reservations/fence
before payload writes, object intent before rename. Recovery deletes only after coordinator
proves abandonment, keeps committed object, retains uncertain objects and reservations.
A lost directory write at power loss, invalid journal, reservation created before journal,
or ambiguous DB/filesystem commit needs provider/host reconciliation; no claimed fsync
or multi-host qualification. Root must be protected from symlinks and untrusted writers.

Coordination required (#10):
- 04/06/05 source readers implement ICompressionSource; verify immutable source version,
  logical bytes, SHA, format, timestamps and paired flags.
- 01/08 implement ICompressionCoordinator using real quota/catalog/job services and an
  atomic DB transaction or durable recoverable outbox. Admit before enqueue, worker
  reauthorize and verify fence, commit derivative idempotently, resolve ambiguous effects, and serialize job completion
  and cancellation with the commit or a durable commit-intent barrier.
  Account for the temporary snapshot, maximum derivative, receipt and journal budget.
  Reserve derivative separately before enqueue (conservative double accounting while staged).
  Quota commit includes the persistent manifest overhead or its actual allocated bytes;
  logical asset size remains payload bytes. Release temp only after deletion. Reconcile
  abandoned attempt reservations, expired pending jobs and filesystem orphan bytes.
  The durable lane-owned coordinator now implements admission, attempt reservations,
  scoped replay, and terminal cleanup; the atomic publication and host quiescence
  adapters are still required. Missing adapters keep transformations unavailable.
- 02/03 inject IWorkloadPolicy and ICompressionWorkloadSignal using the same host policy.
  Worker acquires one permit and checks authoritative policy every five seconds; on Gaming
  it cancels the process and retries later. It cannot promise zero interference.
  Native tools require restricted INativeProcessRunner and verified immutable binary pins;
  do not register LocalDevelopmentProcessRunner in production.
- 12 register module, configure private storage, wire adapters, qualify exact artifacts,
  build worker/tests on Windows and Linux, run device fixtures only on available hardware.

Native qualification profiles are intentionally narrow: strict P6 RGB image to PNG, SDR
H.264/MPEG4 MP4 to standard H.264 MP4 with a hard-cap seekable host runner, or fragmented
video-only MP4 through a bounded pipe. AAC and mov_text copy require the seekable runner
and exact packet, timing and metadata checks. A Linux synthetic prlimit test demonstrated
that the seekable path preserves AAC priming and subtitle packet timing; see test evidence.
Host runner must enforce hard file-size AND aggregate workspace limits, not FFmpeg -fs.
Generic unregistered encoder SEI may be regenerated; unknown specialized frame side data
is rejected. The source original is always retained. HDR, rotations, unknown metadata, paired transforms, unsupported
geometry, and timing/metadata changes fail without touching originals. No JPEG/HEIC savings
claim; reversible Brotli rejects non-savings. No destructive replacement, no source deletion.

## Continuation: source and derivative seams

Provider-owned readers may register ICompressionProviderSource (one per approved provider);
CatalogCompressionSource checks actual scope, source version/hash, current compression.create
and provider-specific read permission, resolves the internal reference via lane 01's
IProviderAssetResolver, validates the returned immutable snapshot and rechecks catalog and
authorization. It passes the actual original requesting actor (empty permissions; lane 08
checks real session/user/device), not a synthetic admin. Providers must still implement their
own original reader and paired classification. ICompressionSource.OpenAsync now takes that
actor, and SourceSnapshot optionally owns a disposable provider response.

GET /api/v1/compression/jobs/{jobId}/artifact?householdId=...&kind=...&scopeId=...:
only a Succeeded shared job plus matching committed receipt, separately authorized source
and derivative, matching ready compression catalog asset and resolved provider reference
can return verified immutable bytes. Attachment, no-store/nosniff, SHA-256 ETag, byte ranges.
No publicly exposed filesystem path. Provider identifier is exactly "compression". A mismatch
between committed result and shared terminal state returns 503 instead of publishing early.

## Durable coordinator checkpoint

`compression.001` is a lane-owned migration, depends on core.001, registered by
CompressionModule. No core, identity or quota schema writes from the coordinator.
DurableCompressionCoordinator uses the actual shared IJobQueue/IQuotaReservations/
IAssetCatalog/IResourceAuthorizer. It creates a module-owned admission intent first,
reserves temporary + derivative bytes with deterministic keys, checkpoints each,
persists an enqueue intent before idempotent enqueue, and binds ambiguous enqueue
success when the leased worker begins. Retries keep both reservations; no overlapping
unresolved writers. Budget lasts one day, attempt must have remaining timeout + cleanup.
Terminal noncommit releases both holds only after all attempts are cleaned. Committed
publication charges exact derivative payload + manifest bytes; temporary release only
after deletion. Closed intents are retained for retry semantics. No automatic release
of ambiguous enqueue; needs non-creating queue lookup or worker binding. The private
object UUID now equals the durable attempt UUID: even a crash before intent.json or
its loss can be recovered by the database sweeper at an exact known address, but
only after host-enforced quiescence. Reconstructed intents never authorize arbitrary paths.

The required ICompressionPublicationTransaction adapter must call
CompressionPublicationJournal.LockForPublicationAsync before peer row locks, verify
current authorization/source/fence/cancellation, atomically commit actual derivative
quota, catalog/outbox, RecordAsync and shared Succeeded state in the same PostgreSQL
transaction. Do not wire sequential calls to the public quota/catalog/queue APIs as
a pretend transaction. ICompressionWorkspaceFence must prevent stale workers/native
children from reopening or modifying an attempt before abandonment. No default
implementation for either boundary. Module activation is fail-closed without both.

## Integrated core transaction APIs

As of integrated core/identity tree 1cdfc59918359a8ca47eb63851f9d778cd4ebcc2,
the coordinator uses IJobRequestLookup for exact non-creating enqueue recovery.
An existing terminal job can be bound even before any worker lease, releasing
its reservations only after terminal/attempt reconciliation. Negative lookup
still retains ambiguous holds: it is not proof an interrupted RPC could not
complete.

PostgresCompressionPublisher now orchestrates a real caller-owned PostgreSQL
transaction using core's LockActiveForPublicationAsync, GetForUpdateAsync,
RegisterWithinAsync and CompletePublicationAsync. It requires an
ICompressionPublicationSecurity participant supplied by lane 08 (transactional
authorization and derivative quota conversion; same connection/transaction).
The journal, quota charge, catalog/outbox, and terminal success must commit
together. Do not register a participant that calls the independently committed
public quota API. Exact replay checks attempt/reference/receipt/result identity.
Lock order: compression admission/attempt -> identity -> quota -> job -> source
asset -> derivative; no provider I/O under these locks. Issue #10 tracks approval.

Host-local db-grants must call CompressionDatabasePrivileges.GrantAsync with the
migration source, expected server UUID and runtime login when compression is
enabled. Runtime readiness should call VerifyRuntimeAsync with the actual runtime
source. Grants are limited to schema USAGE, SELECT/INSERT/UPDATE admissions and
attempts, SELECT/INSERT immutable publications; no DELETE/DDL/role creation.
Core owner must wire these hooks. No production database mutation from this lane.

Core follow-up c0b7647 introduces RuntimePrivilegeParticipant; the module automatically registers its exact grant/verifier when that source file exists in the assembled tree. The owner-approved lock order (#10) is journal → actual job → security → source → quota → derivative catalog/outbox → journal result → reauthorization → terminal job → commit. The actual queue lookup now also resolves cancelled queued jobs whose admission reply was lost before any worker leased them. Preparing admission cleanup uses noncreating owner quota lookup when supplied and never reserves capacity just to discover a prior receipt.

## Managed archive-only local deployment
Set `Compression:Storage:ManagedArchiveOnly=true` only on a protected, host-attested local filesystem after previous workers are stopped. This opt-in enables the actual managed Brotli archive path without a native child-process runner or a host-specific native-process fence. A root-wide persistent OS lock is held by the cooperating worker/reconciler from before durable attempt creation through every write and cleanup. A durable writer-protocol column distinguishes new managed attempts from old/native attempts; managed recovery refuses legacy/host attempts. The lock file is never deleted or replaced. Native capabilities and native jobs remain disabled in this mode; no claim about recovering surviving native children, NFS/shared filesystems, or external writers. Physical host provisioning and multi-process qualification remain required.
