ALTER TABLE plex_vault_log ADD COLUMN invoice_id uuid;
ALTER TABLE plex_vault_log ADD COLUMN invoice_category integer;
ALTER TABLE plex_vault_log ADD COLUMN invoice_summary integer;
ALTER TABLE plex_vault_log ADD COLUMN invoice_character bigint;
ALTER TABLE plex_vault_log ADD CONSTRAINT plex_vault_invoice_complete CHECK (
    (invoice_id IS NULL AND invoice_category IS NULL AND invoice_summary IS NULL AND invoice_character IS NULL)
    OR (invoice_id IS NOT NULL AND invoice_category IS NOT NULL AND invoice_category > 0
        AND invoice_summary IS NOT NULL AND invoice_summary > 0 AND invoice_character IS NOT NULL AND invoice_character > 0)
);
