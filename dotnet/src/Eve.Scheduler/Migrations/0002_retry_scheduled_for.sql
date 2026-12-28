-- A retry can become eligible later than the deadline the handler is settling.
ALTER TABLE jobs ADD COLUMN retry_scheduled_for_ms bigint;
