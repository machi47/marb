CREATE SCHEMA marb_quotas;
CREATE TABLE marb_quotas.accounts (
    household_id uuid NOT NULL REFERENCES marb_identity.household(id),
    scope_kind text NOT NULL CHECK(scope_kind IN ('PrivateUser','HouseholdLibrary')),
    scope_id uuid NOT NULL CHECK(scope_kind <> 'HouseholdLibrary' OR scope_id=household_id),
    limit_bytes bigint NOT NULL CHECK(limit_bytes>=0),
    original_bytes bigint NOT NULL DEFAULT 0 CHECK(original_bytes>=0),
    derivative_bytes bigint NOT NULL DEFAULT 0 CHECK(derivative_bytes>=0),
    temporary_bytes bigint NOT NULL DEFAULT 0 CHECK(temporary_bytes>=0),
    coverage_verified boolean NOT NULL DEFAULT false,
    reconciled_at timestamptz,
    PRIMARY KEY(household_id,scope_kind,scope_id)
);
CREATE TABLE marb_quotas.reservations (
    id uuid PRIMARY KEY,
    household_id uuid NOT NULL, scope_kind text NOT NULL, scope_id uuid NOT NULL,
    reserved_bytes bigint NOT NULL CHECK(reserved_bytes>=0),
    class text NOT NULL CHECK(class IN ('Original','Derivative','Temporary')),
    state text NOT NULL CHECK(state IN ('Pending','Committed','Released','Expired')),
    idempotency_key text NOT NULL,
    lifetime_ticks bigint NOT NULL CHECK(lifetime_ticks>0),
    expires_at timestamptz NOT NULL,
    actual_bytes bigint CHECK(actual_bytes>=0 AND actual_bytes<=reserved_bytes),
    updated_at timestamptz NOT NULL,
    UNIQUE(household_id,scope_kind,scope_id,idempotency_key),
    FOREIGN KEY(household_id,scope_kind,scope_id) REFERENCES marb_quotas.accounts(household_id,scope_kind,scope_id),
    CHECK((state='Committed' AND actual_bytes IS NOT NULL) OR (state<>'Committed' AND actual_bytes IS NULL))
);
CREATE INDEX quota_active ON marb_quotas.reservations(household_id,scope_kind,scope_id) WHERE state IN ('Pending','Expired');
CREATE INDEX quota_expiry ON marb_quotas.reservations(expires_at) WHERE state='Pending';
CREATE TABLE marb_quotas.deletions (
    household_id uuid NOT NULL,scope_kind text NOT NULL,scope_id uuid NOT NULL,
    idempotency_key text NOT NULL,class text NOT NULL CHECK(class IN ('Original','Derivative','Temporary')),
    bytes bigint NOT NULL CHECK(bytes>0),observed_at timestamptz NOT NULL,
    PRIMARY KEY(household_id,scope_kind,scope_id,idempotency_key),
    FOREIGN KEY(household_id,scope_kind,scope_id) REFERENCES marb_quotas.accounts(household_id,scope_kind,scope_id)
);
