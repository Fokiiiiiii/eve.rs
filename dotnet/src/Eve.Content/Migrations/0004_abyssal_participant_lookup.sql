CREATE INDEX abyssal_active_participants ON instances USING gin ((data->'participants') jsonb_path_ops)
WHERE kind = 'abyssal' AND state = 'active';
