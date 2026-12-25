-- The daily goals of a character: a row for each goal it worked on in a period (11:00 UTC to 11:00 UTC). A goal without a row has no progress.
CREATE TABLE daily_goal_progress (
    character_id bigint NOT NULL,
    period_ms bigint NOT NULL,
    goal text NOT NULL,
    progress bigint NOT NULL DEFAULT 0 CHECK (progress >= 0),
    seen text[] NOT NULL DEFAULT '{}',
    completed_ms bigint,
    redeemed boolean NOT NULL DEFAULT false,
    paid boolean NOT NULL DEFAULT false,
    PRIMARY KEY (character_id, period_ms, goal)
);

-- The periods that count as a day of the monthly reward track.
CREATE TABLE monthly_goal_days (
    character_id bigint NOT NULL,
    month_ms bigint NOT NULL,
    period_ms bigint NOT NULL,
    PRIMARY KEY (character_id, period_ms)
);
CREATE INDEX monthly_goal_days_month ON monthly_goal_days (character_id, month_ms);

-- The milestones of the monthly reward track a character earned.
CREATE TABLE monthly_goal_rewards (
    character_id bigint NOT NULL,
    month_ms bigint NOT NULL,
    milestone text NOT NULL,
    earned_ms bigint NOT NULL,
    claimed_ms bigint,
    PRIMARY KEY (character_id, month_ms, milestone)
);
CREATE INDEX monthly_goal_rewards_open ON monthly_goal_rewards (character_id) WHERE claimed_ms IS NULL;
