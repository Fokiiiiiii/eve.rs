-- What the offered items held when the first pilot accepted (a digest); null while nobody has accepted.
ALTER TABLE sessions ADD COLUMN accepted_contents text;
UPDATE sessions SET initiator_accepted = false, target_accepted = false WHERE status = 'open';
