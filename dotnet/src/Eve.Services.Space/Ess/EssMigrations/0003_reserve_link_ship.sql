-- The ship a pilot linked to the Reserve Bank with; null for a link made before this column.
ALTER TABLE reserve_links ADD COLUMN ship_id bigint;
