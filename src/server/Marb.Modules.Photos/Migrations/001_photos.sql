CREATE SCHEMA IF NOT EXISTS marb_photos;
CREATE TABLE marb_photos.stage_identity (
    singleton boolean PRIMARY KEY DEFAULT true CHECK(singleton),
    root_id uuid NOT NULL
);
-- The typed record is authoritative; the indexed columns are projections of the
-- same update. CHECKs guard accidental inconsistent projections and corrupt state.
CREATE TABLE marb_photos.transfers (
    household_id uuid NOT NULL,
    user_id uuid NOT NULL,
    id uuid NOT NULL,
    sha256 text NOT NULL CHECK(sha256 ~ '^[0-9a-f]{64}$'),
    size_bytes bigint NOT NULL CHECK(size_bytes > 0),
    capture_ticks bigint NOT NULL,
    name text NOT NULL,
    provider_user_id uuid NOT NULL,
    asset_id uuid,
    verified boolean NOT NULL,
    cancelled boolean NOT NULL,
    favorite boolean NOT NULL,
    expires_at timestamptz NOT NULL,
    cleanup_pending boolean NOT NULL,
    record jsonb NOT NULL,
    PRIMARY KEY(household_id,user_id,id),
    CHECK((record->>'id')::uuid = id AND (record->'input'->>'sha256') = sha256
      AND (record->'input'->>'size')::bigint = size_bytes
      AND (record->'input'->>'name') = name
      AND (record->>'providerUserId')::uuid = provider_user_id
      AND (record->>'catalogId')::uuid IS NOT DISTINCT FROM asset_id
      AND (record->>'verified')::boolean = verified
      AND (record->>'cancelled')::boolean = cancelled
      AND (record->>'favorite')::boolean = favorite),
    CHECK(NOT verified OR (asset_id IS NOT NULL AND NOT cancelled))
);
CREATE UNIQUE INDEX photos_active_digest ON marb_photos.transfers(household_id,user_id,sha256) WHERE NOT cancelled;
CREATE UNIQUE INDEX photos_asset ON marb_photos.transfers(household_id,user_id,asset_id) WHERE asset_id IS NOT NULL;
CREATE INDEX photos_timeline ON marb_photos.transfers(household_id,user_id,capture_ticks DESC,asset_id) WHERE verified;
CREATE INDEX photos_favorite ON marb_photos.transfers(household_id,user_id,capture_ticks DESC,asset_id) WHERE verified AND favorite;
CREATE INDEX photos_cleanup ON marb_photos.transfers(expires_at,household_id,user_id,id) WHERE cleanup_pending;
CREATE TABLE marb_photos.receipts (
    household_id uuid NOT NULL,
    user_id uuid NOT NULL,
    id uuid NOT NULL,
    transfer_id uuid NOT NULL,
    record jsonb NOT NULL,
    PRIMARY KEY(household_id,user_id,id),
    FOREIGN KEY(household_id,user_id,transfer_id) REFERENCES marb_photos.transfers(household_id,user_id,id)
);
CREATE TABLE marb_photos.albums (
    household_id uuid NOT NULL,
    user_id uuid NOT NULL,
    id uuid NOT NULL,
    name text NOT NULL,
    record jsonb NOT NULL,
    PRIMARY KEY(household_id,user_id,id)
);
CREATE INDEX photos_album_name ON marb_photos.albums(household_id,user_id,name,id);
