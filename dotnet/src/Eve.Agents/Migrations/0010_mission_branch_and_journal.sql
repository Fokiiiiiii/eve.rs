ALTER TABLE missions ADD COLUMN chosen_successor_id bigint;

CREATE INDEX journal_character_transitions ON journal (character_id, id)
    WHERE from_state <> to_state;
