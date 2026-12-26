CREATE INDEX instances_pending_wormhole_relay ON instances (owner, id)
WHERE state IN ('active', 'completed')
  AND data->>'wormholeRelay' IN ('awaitingAttack', 'drifter', 'response');
