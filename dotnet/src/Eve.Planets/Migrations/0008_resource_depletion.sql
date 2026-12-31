CREATE TABLE resource_depletion (
    planet_id bigint PRIMARY KEY,
    events jsonb NOT NULL
);
