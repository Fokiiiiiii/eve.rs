-- The named values of the mods (IModStorage).
CREATE TABLE mod_values (
    mod_id     text        NOT NULL,
    key        text        NOT NULL,
    value      jsonb       NOT NULL,
    updated_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (mod_id, key)
);
