CREATE TABLE fw_faction_daily (
    faction_id bigint NOT NULL,
    day integer NOT NULL,
    kills bigint NOT NULL DEFAULT 0,
    victory_points bigint NOT NULL DEFAULT 0,
    PRIMARY KEY (faction_id, day)
);
