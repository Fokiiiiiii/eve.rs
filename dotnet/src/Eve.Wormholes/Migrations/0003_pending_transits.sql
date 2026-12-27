ALTER TABLE wormhole_connections ADD COLUMN pending_transits integer NOT NULL DEFAULT 0 CHECK (pending_transits >= 0);
