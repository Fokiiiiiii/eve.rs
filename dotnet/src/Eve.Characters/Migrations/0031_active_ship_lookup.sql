CREATE INDEX characters_active_ship_idx ON characters (ship_id) WHERE ship_id IS NOT NULL;
