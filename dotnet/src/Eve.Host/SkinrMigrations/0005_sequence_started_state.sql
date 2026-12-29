ALTER TABLE skinr_sequencing_jobs DROP CONSTRAINT skinr_sequencing_jobs_state_check;
ALTER TABLE skinr_sequencing_jobs ADD CONSTRAINT skinr_sequencing_jobs_state_check
    CHECK (state IN ('pending', 'running', 'completed', 'failed'));
ALTER TABLE skinr_sequencing_jobs ADD COLUMN started_ms bigint;
UPDATE skinr_sequencing_jobs SET state = 'running', started_ms = created_ms WHERE state = 'pending';
DROP INDEX skinr_sequencing_jobs_due;
CREATE INDEX skinr_sequencing_jobs_due ON skinr_sequencing_jobs (due_ms, job_id)
    WHERE state IN ('pending', 'running');
