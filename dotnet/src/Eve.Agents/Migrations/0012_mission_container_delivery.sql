ALTER TABLE missions
    ADD COLUMN container_delivered boolean NOT NULL DEFAULT false,
    ADD COLUMN delivery_container_id bigint;
