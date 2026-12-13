-- Existing attempts have no proof they followed the managed local writer protocol.
-- Do not relabel or automatically reclaim legacy/native workspaces.
ALTER TABLE marb_compression.attempts
  ADD COLUMN writer_protocol text NOT NULL DEFAULT 'legacy'
  CHECK(writer_protocol IN ('legacy','host-v1','managed-archive-v1'));
