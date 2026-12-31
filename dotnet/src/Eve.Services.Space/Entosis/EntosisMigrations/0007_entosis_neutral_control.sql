-- Neutral progress belongs to a scoring alliance. A pre-existing neutral bar has no known controller.
ALTER TABLE hubs ADD COLUMN neutral_controlling_alliance_id bigint CHECK (neutral_controlling_alliance_id > 0);
