ALTER TABLE space_items ADD COLUMN replenish_at_ms bigint NOT NULL DEFAULT 0;
ALTER TABLE space_work_cycles ADD COLUMN depleted_units bigint NOT NULL DEFAULT 0;
