-- Existing link rows used the Entosis Link I cycle by default. A new settlement stores the duration of the running module.
ALTER TABLE links ADD COLUMN duration_ms bigint NOT NULL DEFAULT 300000 CHECK (duration_ms > 0);
