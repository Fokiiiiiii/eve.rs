CREATE TABLE mission_seasons (
    character_id bigint NOT NULL,
    starts_at bigint NOT NULL,
    ends_at bigint NOT NULL,
    season_id integer NOT NULL,
    received_at bigint NOT NULL,
    claims integer NOT NULL DEFAULT 0,
    progress integer NOT NULL DEFAULT 0,
    points integer NOT NULL DEFAULT 0,
    ready_at bigint,
    claimed_goals integer NOT NULL DEFAULT 0,
    mining_claims integer NOT NULL DEFAULT 0,
    volume numeric(12,6) NOT NULL DEFAULT 0,
    mining_ready_at bigint,
    mining_started bigint,
    PRIMARY KEY (character_id, starts_at, ends_at)
);
