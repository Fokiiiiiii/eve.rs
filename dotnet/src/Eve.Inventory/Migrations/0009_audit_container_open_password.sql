CREATE OR REPLACE FUNCTION secure_container_protection(start_id bigint)
RETURNS TABLE (container_id bigint, revision uuid)
LANGUAGE sql
SET search_path FROM CURRENT
AS $$
    WITH RECURSIVE ancestors(id, location_id, seen) AS (
        SELECT i.id, i.location_id, ARRAY[i.id] FROM items i WHERE i.id = start_id
        UNION ALL
        SELECT p.id, p.location_id, a.seen || p.id
        FROM ancestors a JOIN items p ON p.id = a.location_id WHERE NOT p.id = ANY(a.seen)
    )
    SELECT p.item_id, p.revision
    FROM ancestors a
    JOIN secure_container_passwords p ON p.item_id = a.id
    JOIN secure_containers s ON s.item_id = p.item_id
    WHERE p.password_type = 1 AND (NOT s.audit_enabled OR (s.configuration & 1) <> 0)
$$;
