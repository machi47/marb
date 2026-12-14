ALTER TABLE marb_photos.transfers ADD COLUMN next_cleanup_at timestamptz NOT NULL DEFAULT '-infinity';
CREATE INDEX photos_cleanup_due ON marb_photos.transfers(next_cleanup_at,expires_at,household_id,user_id,id)
    WHERE cleanup_pending;
