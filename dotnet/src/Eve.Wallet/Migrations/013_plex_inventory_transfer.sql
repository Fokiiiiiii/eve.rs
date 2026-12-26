ALTER TABLE plex_vault_log
    ADD COLUMN inventory_session_id bigint,
    ADD COLUMN inventory_call_id bigint,
    ADD COLUMN inventory_arguments text,
    ADD COLUMN inventory_item_id bigint;

CREATE UNIQUE INDEX plex_vault_log_inventory_request
    ON plex_vault_log (account_id, inventory_session_id, inventory_call_id)
    WHERE inventory_session_id IS NOT NULL;
