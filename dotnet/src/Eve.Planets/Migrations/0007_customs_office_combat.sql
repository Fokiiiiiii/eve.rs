ALTER TABLE customs_offices
    ADD COLUMN combat_stage smallint NOT NULL DEFAULT 0,
    ADD COLUMN combat_start_ms bigint NOT NULL DEFAULT 0,
    ADD COLUMN combat_due_ms bigint NOT NULL DEFAULT 0,
    ADD COLUMN combat_checkpoint jsonb,
    ADD COLUMN destroyed_ms bigint NOT NULL DEFAULT 0;
