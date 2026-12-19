CREATE INDEX deployed_fleet_cyno_owner_idx ON deployed (owner_id, expires_at_ms)
    WHERE kind IN ('cyno_field', 'mobile_cyno_beacon');
