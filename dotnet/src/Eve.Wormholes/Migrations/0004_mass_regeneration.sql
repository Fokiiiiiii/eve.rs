ALTER TABLE wormhole_connections
    ADD COLUMN mass_updated_ms bigint NOT NULL DEFAULT 0,
    ADD COLUMN mass_regen_remainder_kg double precision NOT NULL DEFAULT 0;

-- Older rows have no dependable last transit time. Begin their regeneration at migration.
UPDATE wormhole_connections
SET mass_updated_ms = floor(extract(epoch FROM statement_timestamp()) * 1000)::bigint
WHERE active AND mass_kg < max_stable_mass_kg;
