CREATE SCHEMA marb_identity;
CREATE TABLE marb_identity.household (
    singleton boolean PRIMARY KEY DEFAULT true CHECK(singleton),
    id uuid UNIQUE NOT NULL, display_name text NOT NULL
);
CREATE TABLE marb_identity.users (
    id uuid PRIMARY KEY, household_id uuid NOT NULL REFERENCES marb_identity.household(id),
    username text NOT NULL UNIQUE, display_name text NOT NULL,
    role text NOT NULL CHECK(role IN ('admin','member')),
    password_hash text NOT NULL, recovery_hash bytea NOT NULL UNIQUE CHECK(octet_length(recovery_hash)=32),
    disabled boolean NOT NULL DEFAULT false,
    UNIQUE(household_id,id)
);
CREATE TABLE marb_identity.devices (
    id uuid PRIMARY KEY, household_id uuid NOT NULL, user_id uuid NOT NULL,
    display_name text NOT NULL, created_at timestamptz NOT NULL, revoked_at timestamptz,
    FOREIGN KEY(household_id,user_id) REFERENCES marb_identity.users(household_id,id),
    UNIQUE(household_id,user_id,id)
);
CREATE TABLE marb_identity.sessions (
    id uuid PRIMARY KEY, household_id uuid NOT NULL, user_id uuid NOT NULL, device_id uuid NOT NULL,
    access_hash bytea NOT NULL UNIQUE CHECK(octet_length(access_hash)=32),
    refresh_hash bytea NOT NULL UNIQUE CHECK(octet_length(refresh_hash)=32),
    access_expires_at timestamptz NOT NULL, absolute_expires_at timestamptz NOT NULL,
    revoked_at timestamptz, CHECK(access_expires_at<=absolute_expires_at),
    FOREIGN KEY(household_id,user_id,device_id) REFERENCES marb_identity.devices(household_id,user_id,id)
);
CREATE INDEX sessions_device ON marb_identity.sessions(device_id);
CREATE INDEX sessions_user ON marb_identity.sessions(user_id);
CREATE TABLE marb_identity.used_refresh (
    token_hash bytea PRIMARY KEY CHECK(octet_length(token_hash)=32),
    session_id uuid NOT NULL REFERENCES marb_identity.sessions(id) ON DELETE CASCADE
);
CREATE TABLE marb_identity.invites (
    id uuid PRIMARY KEY,
    token_hash bytea UNIQUE NOT NULL CHECK(octet_length(token_hash)=32),
    household_id uuid NOT NULL, issuer_id uuid NOT NULL,
    role text NOT NULL CHECK(role IN ('admin','member')),
    expires_at timestamptz NOT NULL, consumed_at timestamptz,
    FOREIGN KEY(household_id,issuer_id) REFERENCES marb_identity.users(household_id,id)
);
CREATE TABLE marb_identity.approved_enrollments (
    pairing_id uuid PRIMARY KEY,
    issuer_session_id uuid NOT NULL REFERENCES marb_identity.sessions(id),
    enrolled_device_id uuid NOT NULL REFERENCES marb_identity.devices(id),
    consumed_at timestamptz NOT NULL
);
CREATE TABLE marb_identity.rate_buckets (
    bucket integer PRIMARY KEY CHECK(bucket BETWEEN 0 AND 8192),
    minute bigint NOT NULL, attempts integer NOT NULL CHECK(attempts BETWEEN 1 AND 1001)
);
CREATE TABLE marb_identity.audit (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, occurred_at timestamptz NOT NULL,
    household_id uuid NOT NULL REFERENCES marb_identity.household(id),
    actor_id uuid, target_id uuid, action text NOT NULL
);
CREATE INDEX audit_household ON marb_identity.audit(household_id,id);
