ALTER TABLE lp_store_purchases
    ADD COLUMN ak_cost bigint NOT NULL DEFAULT 0 CHECK (ak_cost >= 0);
