ALTER TABLE space_items
    ADD COLUMN anchor_state integer NOT NULL DEFAULT 0,
    ADD COLUMN anchor_completes_at_ms bigint NOT NULL DEFAULT 0,
    ADD CONSTRAINT container_anchor_state_valid CHECK (
        anchor_state BETWEEN 0 AND 4 AND
        CASE WHEN anchor_state IN (2, 4) THEN anchor_completes_at_ms > 0 ELSE anchor_completes_at_ms = 0 END
    );
