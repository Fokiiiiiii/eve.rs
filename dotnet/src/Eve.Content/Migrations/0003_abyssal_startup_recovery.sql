CREATE INDEX abyssal_startup_recovery ON instances (id)
WHERE kind = 'abyssal' AND (state = 'active' OR data->>'terminalCleanupCompletedAtMs' IS NULL);
