CREATE TABLE academy_loans (
    character_id bigint PRIMARY KEY,
    ship_id bigint NOT NULL UNIQUE REFERENCES items(id) ON DELETE CASCADE,
    fitting_id integer NOT NULL CHECK (fitting_id > 0)
);
