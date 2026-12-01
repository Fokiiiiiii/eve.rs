ALTER TABLE missions ADD COLUMN legacy_cargo_tag boolean DEFAULT false,
    ADD COLUMN dungeon_instance_id bigint;

-- The old grant produced at most one cargo for each owner and template.
-- Keep that cargo usable by the earliest outstanding acceptance. Later copies
-- need their skipped acceptance grants replayed once at startup.
UPDATE missions m SET legacy_cargo_tag = CASE WHEN ranked.position = 1 THEN true END
FROM (SELECT character_id, agent_id, row_number() OVER
          (PARTITION BY character_id, mission_id ORDER BY accepted_at, agent_id) AS position
      FROM missions WHERE state = 2) ranked
WHERE m.character_id = ranked.character_id AND m.agent_id = ranked.agent_id;

CREATE INDEX missions_pending_cargo_repair ON missions (character_id, agent_id) WHERE legacy_cargo_tag IS NULL;
