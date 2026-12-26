CREATE TABLE secure_containers (
    item_id bigint PRIMARY KEY REFERENCES items(id) ON DELETE CASCADE,
    configuration integer NOT NULL DEFAULT 0 CHECK (configuration BETWEEN 0 AND 31),
    audit_enabled boolean NOT NULL DEFAULT false
);

CREATE TABLE secure_container_passwords (
    item_id bigint NOT NULL REFERENCES secure_containers(item_id) ON DELETE CASCADE,
    password_type integer NOT NULL CHECK (password_type IN (1, 2)),
    verifier bytea NOT NULL CHECK (octet_length(verifier) = 48),
    revision uuid NOT NULL,
    password_owner_id bigint NOT NULL,
    PRIMARY KEY (item_id, password_type)
);

CREATE INDEX secure_container_general_passwords ON secure_container_passwords (item_id) WHERE password_type = 1;

CREATE TABLE secure_container_log (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    item_id bigint NOT NULL,
    time_ms bigint NOT NULL,
    inventory_location_id bigint NOT NULL,
    location_id bigint NOT NULL,
    flag integer NOT NULL,
    actor_id bigint NOT NULL,
    action integer NOT NULL,
    arg1 bigint NOT NULL,
    arg2 bigint NOT NULL,
    success boolean NOT NULL
);

CREATE INDEX secure_container_log_pages ON secure_container_log (item_id, id);

CREATE FUNCTION secure_container_protection(start_id bigint)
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
    FROM ancestors a JOIN secure_container_passwords p ON p.item_id = a.id
    WHERE p.password_type = 1
$$;

CREATE FUNCTION guard_secure_container_items()
RETURNS trigger
LANGUAGE plpgsql
SET search_path FROM CURRENT
AS $$
DECLARE
    source_id bigint;
    destination_id bigint;
    authorized text[];
    lock_target text;
    server_write boolean := current_setting('eve.secure_server_write', true) IS NOT DISTINCT FROM 'on';
BEGIN
    IF NOT server_write THEN
        IF TG_OP <> 'INSERT' AND OLD.flag = 63 AND EXISTS (
            SELECT 1 FROM secure_containers WHERE item_id = OLD.location_id
        ) THEN
            lock_target := current_setting('eve.secure_lock_target', true);
            IF TG_OP <> 'UPDATE' OR NOT (
                (lock_target IS NOT DISTINCT FROM OLD.location_id::text
                    AND NEW.location_id = OLD.location_id AND NEW.owner_id = OLD.owner_id
                    AND NEW.quantity = OLD.quantity AND NEW.flag = 64)
                -- A locked entry follows the ownership of its container without changing its contents or lock.
                OR (NEW.owner_id <> OLD.owner_id
                    AND to_jsonb(NEW) - 'owner_id' = to_jsonb(OLD) - 'owner_id'
                    AND EXISTS (SELECT 1 FROM items WHERE id = OLD.location_id AND owner_id = NEW.owner_id))
            ) THEN
                RAISE EXCEPTION USING ERRCODE = 'EVLCK', MESSAGE = 'Secure container item is locked';
            END IF;
        END IF;

        IF EXISTS (SELECT 1 FROM secure_container_passwords WHERE password_type = 1) THEN
            IF TG_OP <> 'INSERT' THEN
                source_id := OLD.location_id;
                IF TG_OP = 'DELETE' OR NEW.singleton IS DISTINCT FROM OLD.singleton
                    OR NEW.owner_id IS DISTINCT FROM OLD.owner_id OR NEW.type_id IS DISTINCT FROM OLD.type_id THEN
                    IF EXISTS (
                        SELECT 1 FROM secure_container_passwords WHERE item_id = OLD.id AND password_type = 1
                    ) THEN
                        source_id := OLD.id;
                    END IF;
                END IF;
            END IF;
            IF TG_OP <> 'DELETE' THEN
                destination_id := NEW.location_id;
            END IF;

            authorized := string_to_array(coalesce(current_setting('eve.secure_access', true), ''), ',');
            IF source_id IS NOT NULL AND EXISTS (
                SELECT 1 FROM secure_container_protection(source_id) p WHERE NOT p.revision::text = ANY(authorized)
            ) OR destination_id IS NOT NULL AND destination_id IS DISTINCT FROM source_id AND EXISTS (
                SELECT 1 FROM secure_container_protection(destination_id) p WHERE NOT p.revision::text = ANY(authorized)
            ) THEN
                RAISE EXCEPTION USING ERRCODE = 'EVPWD', MESSAGE = 'Secure container password required';
            END IF;
        END IF;
    END IF;

    -- Contract and asset safety custody use owners 1 and 0. Direct trade custody uses a reserved location.
    IF TG_OP = 'UPDATE' AND NEW.owner_id <> OLD.owner_id AND NEW.owner_id > 1
        AND NEW.location_id < 9000000000000000 THEN
        DELETE FROM secure_container_passwords WHERE item_id = OLD.id AND password_owner_id <> NEW.owner_id;
    END IF;

    IF NOT server_write AND (
        TG_OP <> 'UPDATE' OR OLD.location_id <> NEW.location_id
        OR OLD.custom_name IS DISTINCT FROM NEW.custom_name OR (OLD.singleton AND NOT NEW.singleton)
    ) AND nullif(current_setting('eve.secure_actor', true), '') IS NOT NULL THEN
        IF TG_OP = 'UPDATE' AND (OLD.custom_name IS DISTINCT FROM NEW.custom_name OR (OLD.singleton AND NOT NEW.singleton)) THEN
            INSERT INTO secure_container_log
                (item_id, time_ms, inventory_location_id, location_id, flag, actor_id, action, arg1, arg2, success)
            SELECT OLD.id, current_setting('eve.secure_time')::bigint, current_setting('eve.secure_place')::bigint,
                OLD.location_id, OLD.flag, current_setting('eve.secure_actor')::bigint,
                CASE WHEN OLD.singleton AND NOT NEW.singleton THEN 2 ELSE 3 END, 0, 0, true
            FROM secure_containers s WHERE s.item_id = OLD.id AND s.audit_enabled;
        END IF;
        IF TG_OP = 'DELETE' OR TG_OP = 'UPDATE' AND OLD.location_id <> NEW.location_id THEN
            INSERT INTO secure_container_log
                (item_id, time_ms, inventory_location_id, location_id, flag, actor_id, action, arg1, arg2, success)
            SELECT i.id, current_setting('eve.secure_time')::bigint, current_setting('eve.secure_place')::bigint,
                i.location_id, i.flag, current_setting('eve.secure_actor')::bigint, 4, OLD.type_id, OLD.quantity, true
            FROM secure_containers s JOIN items i ON i.id = s.item_id
            WHERE s.item_id = OLD.location_id AND s.audit_enabled;
        END IF;
        IF TG_OP = 'INSERT' OR TG_OP = 'UPDATE' AND OLD.location_id <> NEW.location_id THEN
            INSERT INTO secure_container_log
                (item_id, time_ms, inventory_location_id, location_id, flag, actor_id, action, arg1, arg2, success)
            SELECT i.id, current_setting('eve.secure_time')::bigint, current_setting('eve.secure_place')::bigint,
                i.location_id, i.flag, current_setting('eve.secure_actor')::bigint, 6, NEW.type_id, NEW.quantity, true
            FROM secure_containers s JOIN items i ON i.id = s.item_id
            WHERE s.item_id = NEW.location_id AND s.audit_enabled;
        END IF;
    END IF;

    IF TG_OP = 'DELETE' THEN
        RETURN OLD;
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER guard_secure_container_items
    BEFORE INSERT OR UPDATE OR DELETE ON items
    FOR EACH ROW EXECUTE FUNCTION guard_secure_container_items();
