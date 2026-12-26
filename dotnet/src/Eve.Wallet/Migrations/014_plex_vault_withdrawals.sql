ALTER TABLE plex_vault_log ADD COLUMN withdrawal_request text;
ALTER TABLE plex_vault_log ADD COLUMN withdrawal_item_id bigint;
CREATE UNIQUE INDEX plex_vault_log_withdrawal_request
    ON plex_vault_log (account_id, withdrawal_request) WHERE withdrawal_request IS NOT NULL;
