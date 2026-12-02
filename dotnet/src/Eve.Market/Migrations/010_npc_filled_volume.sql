ALTER TABLE orders ADD COLUMN npc_filled_volume bigint NOT NULL DEFAULT 0 CHECK(npc_filled_volume >= 0);

-- A depleted snapshot can no longer reveal past fills from its remaining volume.
UPDATE orders AS o SET npc_filled_volume=history.quantity,
    vol_remaining=CASE WHEN o.state=0 THEN GREATEST(0,COALESCE(o.seed_volume_remaining,o.vol_entered)-history.quantity)
                       ELSE o.vol_remaining END
FROM (
    SELECT f.order_id, SUM(f.quantity)::bigint AS quantity
    FROM fills AS f JOIN orders AS npc ON npc.id=f.order_id AND npc.is_npc
    GROUP BY f.order_id
) AS history
WHERE o.id=history.order_id;
