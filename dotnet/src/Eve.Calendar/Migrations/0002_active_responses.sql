CREATE INDEX responses_active_event_character ON responses (event_id, character_id) WHERE status <> 0;
