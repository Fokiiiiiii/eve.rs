-- Written before sending a spawn, including when the simulation outlives its host.
CREATE TABLE placed_npcs (
    ship_id bigint PRIMARY KEY DEFAULT nextval('npc_ship_id_seq'),
    solar_system_id integer NOT NULL,
    owner_key text NOT NULL
);
