ALTER TABLE characters
    ADD COLUMN air_graph jsonb,
    ADD COLUMN air_checkpoint integer CHECK (air_checkpoint > 0);
