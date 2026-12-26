ALTER TABLE achievement_trackers ADD COLUMN first_warp_ms bigint CHECK (first_warp_ms >= 0);

CREATE TABLE achievement_title_claims (
    character_id bigint NOT NULL REFERENCES characters(id),
    source_kind smallint NOT NULL CHECK (source_kind IN (1, 2)),
    source_id uuid NOT NULL,
    milestone_id uuid NOT NULL,
    reward_id uuid NOT NULL,
    PRIMARY KEY (character_id, source_kind, source_id, milestone_id, reward_id)
);
