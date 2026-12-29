ALTER TABLE mining_ledger_entries
    DROP CONSTRAINT mining_ledger_entries_pkey,
    ADD PRIMARY KEY (owner_kind, owner_id, entry_id);
