ALTER TABLE commands ADD COLUMN expiry_notice_pending boolean NOT NULL DEFAULT false;
CREATE INDEX commands_pending_expiry ON commands(time_ms,operation_key) WHERE expiry_notice_pending;
