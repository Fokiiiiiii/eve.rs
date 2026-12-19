CREATE INDEX character_jump_clones_structure_idx ON character_jump_clones (location_id)
    WHERE location_kind = 'structure';
