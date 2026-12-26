CREATE TABLE pending_auto_kicks (
    character_id bigint PRIMARY KEY REFERENCES members(character_id) ON DELETE CASCADE,
    corporation_id bigint NOT NULL REFERENCES corporations(id) ON DELETE CASCADE,
    requested_by bigint NOT NULL,
    npc_corporation_id bigint NOT NULL REFERENCES corporations(id)
);
CREATE INDEX pending_auto_kicks_corporation ON pending_auto_kicks (corporation_id, character_id);
