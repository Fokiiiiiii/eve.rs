-- The military and industrial development indices of the claimed systems (SovDevelopmentIndex).
CREATE TABLE development_indices (
    solar_system_id   integer PRIMARY KEY,
    military_points   bigint  NOT NULL CHECK (military_points >= 0),
    industrial_points bigint  NOT NULL CHECK (industrial_points >= 0),
    -- what was gained since the last daily loss: whether the client's arrow points up
    military_gained   bigint  NOT NULL CHECK (military_gained >= 0),
    industrial_gained bigint  NOT NULL CHECK (industrial_gained >= 0),
    -- the 11:00 UTC up to which the daily loss is taken off
    settled_ms        bigint  NOT NULL
);
