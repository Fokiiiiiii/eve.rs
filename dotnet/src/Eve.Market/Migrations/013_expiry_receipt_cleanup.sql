CREATE INDEX commands_expiry_cleanup ON commands(time_ms,operation_key)
    WHERE NOT expiry_notice_pending AND operation_key LIKE 'expiry:%';
