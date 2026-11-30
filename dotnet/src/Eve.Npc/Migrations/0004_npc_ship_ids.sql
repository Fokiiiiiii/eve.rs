-- Reserve a range above legacy process-local NPC IDs and below wreck IDs.
CREATE SEQUENCE npc_ship_id_seq AS bigint
    MINVALUE 4110000000000000 MAXVALUE 4119999999999999;
