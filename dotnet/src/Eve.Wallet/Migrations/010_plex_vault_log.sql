CREATE TABLE plex_vault_log (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    account_id bigint NOT NULL,
    timestamp_ms bigint NOT NULL,
    amount bigint NOT NULL CHECK (amount <> 0),
    resulting_balance bigint NOT NULL CHECK (resulting_balance >= 0)
);

CREATE INDEX plex_vault_log_account_id ON plex_vault_log (account_id, id DESC);
