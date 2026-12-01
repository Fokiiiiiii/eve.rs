CREATE INDEX character_jump_clones_ship_idx ON character_jump_clones (location_id, jump_clone_id)
    WHERE location_kind = 'ship';
