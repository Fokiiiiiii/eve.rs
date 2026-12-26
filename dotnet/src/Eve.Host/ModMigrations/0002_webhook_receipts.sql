CREATE TABLE webhook_receipts (
    mod_id text NOT NULL,
    endpoint text NOT NULL,
    delivery_id uuid NOT NULL,
    received_ms bigint NOT NULL,
    PRIMARY KEY (mod_id, endpoint, delivery_id)
);
CREATE INDEX webhook_receipts_age ON webhook_receipts (received_ms);
