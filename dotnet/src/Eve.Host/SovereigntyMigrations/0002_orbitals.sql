-- The orbital skyhooks and the mercenary dens the pilots deployed (OrbitalStore): what each is, as its service keeps it.
CREATE TABLE skyhooks (
    item_id         bigint  PRIMARY KEY,
    solar_system_id integer NOT NULL,
    data            jsonb   NOT NULL
);
CREATE TABLE mercenary_dens (
    item_id         bigint  PRIMARY KEY,
    solar_system_id integer NOT NULL,
    data            jsonb   NOT NULL
);
