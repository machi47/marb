CREATE SCHEMA IF NOT EXISTS marb_core;
CREATE TABLE marb_core.server_identity (
  singleton boolean PRIMARY KEY DEFAULT true CHECK(singleton),
  id uuid NOT NULL
);
CREATE TABLE marb_core.jobs (
  id uuid PRIMARY KEY,
  household_id uuid NOT NULL, scope_kind text NOT NULL CHECK(scope_kind IN ('PrivateUser','HouseholdLibrary','Granted')),
  scope_id uuid NOT NULL CHECK(scope_kind <> 'HouseholdLibrary' OR scope_id=household_id),
  type text NOT NULL, payload jsonb NOT NULL,
  idempotency_key text NOT NULL, request_hash text NOT NULL,
  state text NOT NULL DEFAULT 'Queued' CHECK(state IN ('Queued','Running','Succeeded','Failed','Cancelled')),
  attempt integer NOT NULL DEFAULT 0 CHECK(attempt >= 0),
  max_attempts integer NOT NULL CHECK(max_attempts BETWEEN 1 AND 20),
  available_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  worker_id uuid, fence bigint NOT NULL DEFAULT 0 CHECK(fence >= 0), lease_expires_at timestamptz,
  cancellation_requested boolean NOT NULL DEFAULT false,
  progress double precision CHECK(progress BETWEEN 0 AND 1),
  safe_error_code text, created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  UNIQUE(household_id,scope_kind,scope_id,type,idempotency_key),
  CHECK(attempt <= max_attempts),
  CHECK((state='Running' AND worker_id IS NOT NULL AND lease_expires_at IS NOT NULL)
     OR (state<>'Running' AND worker_id IS NULL AND lease_expires_at IS NULL))
);
CREATE INDEX jobs_claim ON marb_core.jobs(type,available_at,id) WHERE state='Queued';
CREATE INDEX jobs_recover ON marb_core.jobs(lease_expires_at,id) WHERE state='Running';
CREATE INDEX jobs_scope ON marb_core.jobs(household_id,scope_kind,scope_id,id);
CREATE TABLE marb_core.assets (
  id uuid PRIMARY KEY,
  household_id uuid NOT NULL, scope_kind text NOT NULL CHECK(scope_kind IN ('PrivateUser','HouseholdLibrary','Granted')),
  scope_id uuid NOT NULL CHECK(scope_kind <> 'HouseholdLibrary' OR scope_id=household_id),
  kind text NOT NULL, provider text NOT NULL, provider_reference text NOT NULL,
  logical_size_bytes bigint NOT NULL CHECK(logical_size_bytes >= 0),
  state text NOT NULL, content_hash text, version bigint NOT NULL DEFAULT 1 CHECK(version>0),
  created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  UNIQUE(household_id,scope_kind,scope_id,provider,provider_reference)
);
CREATE INDEX assets_scope ON marb_core.assets(household_id,scope_kind,scope_id,id);
CREATE TABLE marb_core.outbox (
  id uuid PRIMARY KEY, topic text NOT NULL, aggregate_id uuid NOT NULL,
  payload jsonb NOT NULL, created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  fence bigint NOT NULL DEFAULT 0 CHECK(fence>=0), lease_expires_at timestamptz,
  delivered_at timestamptz
);
CREATE INDEX outbox_pending ON marb_core.outbox(topic,created_at,id) WHERE delivered_at IS NULL;
