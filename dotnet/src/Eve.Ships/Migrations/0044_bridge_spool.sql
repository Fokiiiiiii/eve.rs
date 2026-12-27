-- A bridge charges another ship for the passenger's jump. Existing drive spools pay for themselves.
ALTER TABLE jump_spool
    ADD COLUMN bridge_owner_id bigint NOT NULL DEFAULT 0,
    ADD COLUMN bridge_ship_id bigint NOT NULL DEFAULT 0;
