-- A consumed crate may no longer have an item row. Each opening of a stack earns its own claims.
CREATE TABLE pending_crate_rewards (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    character_id bigint NOT NULL,
    crate_id bigint NOT NULL,
    kind text NOT NULL CHECK (kind IN ('item', 'skill', 'fitting')),
    reward_id bigint NOT NULL,
    destination_id bigint NOT NULL,
    destination_flag integer NOT NULL,
    bundle text
);

CREATE INDEX pending_crate_rewards_owner ON pending_crate_rewards (character_id, kind, reward_id, crate_id, id);
