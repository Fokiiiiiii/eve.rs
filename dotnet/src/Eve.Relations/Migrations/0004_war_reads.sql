CREATE INDEX relations_kind_id ON relations (kind, id DESC);
CREATE INDEX war_relations_by_headquarters ON relations ((COALESCE(NULLIF(attrs->>'warHQID', '0'), attrs->>'warHQ')))
    WHERE kind = 'war';
CREATE INDEX ended_wars_subject ON relation_history (subject)
    WHERE kind = 'war' AND new_value IS NULL AND old_attrs IS NOT NULL;
CREATE INDEX ended_wars_object ON relation_history (object)
    WHERE kind = 'war' AND new_value IS NULL AND old_attrs IS NOT NULL;
CREATE INDEX ended_wars_relation ON relation_history (relation_id)
    WHERE kind = 'war' AND new_value IS NULL AND old_attrs IS NOT NULL;
