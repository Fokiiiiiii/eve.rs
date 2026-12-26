ALTER TABLE deployed
    ADD COLUMN shield_fraction double precision NOT NULL DEFAULT 1 CHECK (shield_fraction BETWEEN 0 AND 1),
    ADD COLUMN armor_fraction double precision NOT NULL DEFAULT 1 CHECK (armor_fraction BETWEEN 0 AND 1),
    ADD COLUMN hull_fraction double precision NOT NULL DEFAULT 1 CHECK (hull_fraction BETWEEN 0 AND 1);
UPDATE deployed SET shield_fraction = 0.25 WHERE kind = 'mobile_depot' AND reinforced_until_ms > 0;
