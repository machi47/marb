CREATE SCHEMA marb_compression;

-- Module-owned intent/outbox. The authoritative job and quota ledgers remain in
-- the core and identity modules. No duplicate state is exposed as a public job.
CREATE TABLE marb_compression.admissions (
  id uuid PRIMARY KEY,
  household_id uuid NOT NULL,
  scope_kind text NOT NULL CHECK(scope_kind IN ('PrivateUser','HouseholdLibrary')),
  scope_id uuid NOT NULL CHECK(scope_kind <> 'HouseholdLibrary' OR scope_id=household_id),
  actor_id uuid NOT NULL,
  request_key text NOT NULL CHECK(length(request_key) BETWEEN 8 AND 128),
  fingerprint text NOT NULL CHECK(length(fingerprint)=64),
  payload jsonb NOT NULL,
  temporary_bytes bigint NOT NULL CHECK(temporary_bytes>0),
  derivative_bytes bigint NOT NULL CHECK(derivative_bytes>0),
  temporary_id uuid,
  derivative_id uuid,
  phase text NOT NULL DEFAULT 'Preparing' CHECK(phase IN ('Preparing','EnqueueRequested','Queued','Closed')),
  job_id uuid UNIQUE,
  created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  UNIQUE(household_id,scope_kind,scope_id,actor_id,request_key),
  CHECK(temporary_id IS NULL OR derivative_id IS NULL OR temporary_id<>derivative_id),
  CHECK(phase NOT IN ('EnqueueRequested','Queued') OR (temporary_id IS NOT NULL AND derivative_id IS NOT NULL)),
  CHECK(phase<>'Queued' OR job_id IS NOT NULL)
);
CREATE INDEX compression_pending_admission ON marb_compression.admissions(updated_at,id)
  WHERE phase<>'Closed';

CREATE TABLE marb_compression.attempts (
  id uuid PRIMARY KEY,
  admission_id uuid NOT NULL REFERENCES marb_compression.admissions(id),
  job_id uuid NOT NULL,
  attempt_number integer NOT NULL CHECK(attempt_number>0),
  worker_id uuid NOT NULL,
  fence bigint NOT NULL CHECK(fence>0),
  state text NOT NULL DEFAULT 'Active'
    CHECK(state IN ('Active','Abandoned','Cleaned','Committed','CommittedCleaned')),
  created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  UNIQUE(job_id,fence)
);
-- No next writer can begin until the previous physical attempt has been reconciled.
CREATE UNIQUE INDEX compression_one_unresolved_attempt ON marb_compression.attempts(admission_id)
  WHERE state IN ('Active','Abandoned','Committed');

CREATE TABLE marb_compression.publications (
  admission_id uuid PRIMARY KEY REFERENCES marb_compression.admissions(id),
  attempt_id uuid NOT NULL UNIQUE REFERENCES marb_compression.attempts(id),
  job_id uuid NOT NULL UNIQUE,
  provider_reference text NOT NULL UNIQUE,
  derivative_id uuid NOT NULL UNIQUE,
  accounted_bytes bigint NOT NULL CHECK(accounted_bytes>0),
  result jsonb NOT NULL,
  committed_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
