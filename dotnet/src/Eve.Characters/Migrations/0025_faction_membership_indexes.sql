CREATE INDEX characters_live_corporation_idx ON characters (corporation_id) WHERE deleted_at IS NULL;
CREATE INDEX characters_live_direct_faction_idx ON characters (direct_faction_id)
    WHERE deleted_at IS NULL AND direct_faction_id IS NOT NULL;
