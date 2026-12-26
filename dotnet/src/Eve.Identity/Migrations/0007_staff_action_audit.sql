CREATE TABLE staff_action_audit (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    occurred_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    account_id bigint NOT NULL,
    character_id bigint,
    command text NOT NULL,
    target text NOT NULL,
    result text NOT NULL
);
