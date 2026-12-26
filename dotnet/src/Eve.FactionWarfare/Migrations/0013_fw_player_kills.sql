-- One destroyed hull can create several event deliveries, but only one kill and payout.
CREATE TABLE fw_player_kills (
    ship_id bigint PRIMARY KEY,
    victim_id bigint NOT NULL,
    final_blow_id bigint NOT NULL,
    occurred_ms bigint NOT NULL
);
