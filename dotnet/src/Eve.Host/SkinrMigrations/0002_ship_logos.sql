CREATE TABLE ship_logo_entitlements (
    character_id bigint NOT NULL,
    ship_type_id integer NOT NULL,
    kind integer NOT NULL CHECK (kind IN (1, 2)),
    PRIMARY KEY (character_id, ship_type_id, kind)
);

CREATE TABLE ship_logo_fittings (
    ship_id bigint NOT NULL,
    slot integer NOT NULL CHECK (slot >= 0),
    character_id bigint NOT NULL,
    ship_type_id integer NOT NULL,
    kind integer NOT NULL,
    PRIMARY KEY (ship_id, slot),
    FOREIGN KEY (character_id, ship_type_id, kind)
        REFERENCES ship_logo_entitlements ON DELETE CASCADE
);

CREATE INDEX ship_logo_fittings_entitlement
    ON ship_logo_fittings (character_id, ship_type_id, kind);
