ALTER TABLE plex_vault_log ADD COLUMN invoice_quantity bigint;
ALTER TABLE plex_vault_log ADD COLUMN invoice_name text;
ALTER TABLE plex_vault_log ADD COLUMN invoice_other_character bigint;
ALTER TABLE plex_vault_log ADD COLUMN invoice_duration_seconds bigint;
