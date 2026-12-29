CREATE TABLE customs_orbitals (
    planet_id bigint PRIMARY KEY,
    item_id bigint NOT NULL UNIQUE,
    position double precision[],
    destroyed boolean NOT NULL DEFAULT false,
    condition jsonb
);
