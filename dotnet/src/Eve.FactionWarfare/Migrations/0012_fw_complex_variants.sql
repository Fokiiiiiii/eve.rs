-- a complex is one of the client's dungeons; the complexes opened before that are closed without a capture (the next tick opens others)
DELETE FROM fw_complexes WHERE closed_ms IS NULL;
ALTER TABLE fw_complexes ADD COLUMN dungeon_id bigint NOT NULL DEFAULT 0;
ALTER TABLE fw_complexes DROP CONSTRAINT fw_complexes_size_check;
ALTER TABLE fw_complexes ADD CONSTRAINT fw_complexes_size_check CHECK (size BETWEEN 1 AND 6);

CREATE TABLE fw_complex_guards (
    complex_id bigint  NOT NULL REFERENCES fw_complexes (complex_id) ON DELETE CASCADE,
    faction_id bigint  NOT NULL,
    slot       integer NOT NULL,
    ship_id    bigint  NOT NULL,
    deaths     integer NOT NULL DEFAULT 0,
    back_ms    bigint  NOT NULL DEFAULT 0,
    PRIMARY KEY (complex_id, faction_id, slot)
);
CREATE INDEX fw_complex_guards_ship ON fw_complex_guards (ship_id) WHERE ship_id <> 0;
