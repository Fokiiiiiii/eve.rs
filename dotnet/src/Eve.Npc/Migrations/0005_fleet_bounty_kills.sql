-- Fleet members each see the kill in their payout, but it counts once as system activity.
ALTER TABLE pending_bounties ADD COLUMN secondary_fleet_kills integer NOT NULL DEFAULT 0;
