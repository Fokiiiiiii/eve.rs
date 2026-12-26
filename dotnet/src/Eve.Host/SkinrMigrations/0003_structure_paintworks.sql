CREATE TABLE structure_paintworks (
    structure_id bigint PRIMARY KEY,
    license_id uuid UNIQUE NOT NULL,
    corporation_id bigint NOT NULL,
    activator_id bigint NOT NULL,
    solar_system_id integer NOT NULL,
    issued_ms bigint NOT NULL,
    duration_seconds bigint NOT NULL CHECK (duration_seconds > 0),
    expires_ms bigint NOT NULL,
    paintwork bytea NOT NULL
);

CREATE INDEX structure_paintworks_system ON structure_paintworks (solar_system_id);
CREATE INDEX structure_paintworks_corporation ON structure_paintworks (corporation_id);
CREATE INDEX structure_paintworks_expiry ON structure_paintworks (expires_ms);
