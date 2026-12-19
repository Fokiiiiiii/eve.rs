ALTER TABLE jump_fatigue ADD COLUMN updated_at_ms bigint NOT NULL DEFAULT 0;
ALTER TABLE jump_spool ADD COLUMN prior_updated_at_ms bigint NOT NULL DEFAULT 0;
