CREATE TABLE marb_core.idempotency (
  id uuid PRIMARY KEY,
  household_id uuid NOT NULL, scope_kind text NOT NULL CHECK(scope_kind IN ('PrivateUser','HouseholdLibrary','Granted')),
  scope_id uuid NOT NULL CHECK(scope_kind<>'HouseholdLibrary' OR scope_id=household_id),
  actor_id uuid NOT NULL, operation text NOT NULL, request_key text NOT NULL, fingerprint text NOT NULL,
  fence bigint NOT NULL DEFAULT 1 CHECK(fence>0),
  lease_expires_at timestamptz,
  response_status integer CHECK(response_status BETWEEN 200 AND 499),
  response_json text,
  created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  UNIQUE(household_id,scope_kind,scope_id,actor_id,operation,request_key),
  CHECK((response_status IS NULL AND lease_expires_at IS NOT NULL AND response_json IS NULL)
    OR (response_status IS NOT NULL AND lease_expires_at IS NULL))
);
