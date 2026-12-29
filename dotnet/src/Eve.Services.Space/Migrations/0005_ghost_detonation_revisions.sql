CREATE TABLE ghost_detonation_revisions (
    site_id bigint PRIMARY KEY,
    captured_ms bigint NOT NULL,
    revisions jsonb NOT NULL
);
