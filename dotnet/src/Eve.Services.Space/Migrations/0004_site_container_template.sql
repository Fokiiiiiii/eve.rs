-- The site template a container belongs to: what is in the container depends on its site (null: a container placed before this, which has the plain loot).
ALTER TABLE site_containers ADD COLUMN template text;
