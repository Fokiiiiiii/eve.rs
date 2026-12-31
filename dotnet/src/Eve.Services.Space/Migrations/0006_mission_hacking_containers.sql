ALTER TABLE site_containers
    ADD COLUMN mission_owner_id bigint NOT NULL DEFAULT 0,
    ADD COLUMN reward_type_id integer;
