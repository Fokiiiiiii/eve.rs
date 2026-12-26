CREATE INDEX orders_npc_station_quotes ON orders(station_id, type_id, bid)
    WHERE is_npc AND seed_key IS NOT NULL AND state = 0 AND vol_remaining > 0;
