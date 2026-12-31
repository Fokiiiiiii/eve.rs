namespace Eve.Structures;

/// <summary>
/// The timeline of an Upwell structure as a pure function: (snapshot, rules, event, clock) gives the next snapshot and its next deadline. It reads no database and no clock;
/// <see cref="StructureTimers"/> loads the snapshot, applies an event, saves, announces and schedules the deadline in one transaction.
/// </summary>
public static class StructureStateMachine
{
    private const int MaxSteps = 64;

    /// <summary>
    /// Applies <paramref name="e"/> at <paramref name="now"/>. <paramref name="roll"/> (0 to below 1) places an exit time inside its jitter window; the caller supplies the randomness.
    /// </summary>
    public static StructureTransition Apply(StructureSnapshot s, StructureRules rules, StructureEvent e, long now, double roll = 0.5)
    {
        if (s.DestroyedMs > 0)
        {
            return Refuse(s, "STRUCTURE_GONE");
        }
        var next = ApplyPendingReinforceTime(s, now);
        var transition = e switch
        {
            AnchorPlaced => s.State == StructureState.Unanchored
                ? Moved(next, StartDeployment(next, rules, now) with
                {
                    Upkeep = UpkeepState.LowPower,
                    LowPowerSinceMs = now,
                    AbandonAtMs = rules.CanBeAbandoned ? now + StructureTimes.AbandonDelayMs(roll) : 0,
                })
                : Refuse(s, "ALREADY_ANCHORED"),
            Damaged damaged => OnDamaged(next, rules, damaged, now, roll),
            TimerDue => Advance(next, rules, now, roll),
            CoreInserted => Moved(next, OnCoreInserted(next, now)),
            CoreRemoved => Moved(next, next with
            {
                CoreInstalled = false,
                StateEndsMs = next.State == StructureState.OnliningVulnerable ? 0 : next.StateEndsMs,
            }),
            ServiceOnline => Moved(next, OnServiceOnline(next, now)),
            ServiceOffline => Moved(next, OnServicesLost(next, rules, now, roll)),
            FuelOut fuel => Moved(next, OnServicesLost(next, rules, fuel.AtMs ?? now, roll)),
            UnanchorStarted => OnUnanchorStarted(next, rules, now),
            UnanchorCancelled => next.UnanchorEndsMs > 0 ? Moved(next, next with { UnanchorEndsMs = 0 }) : Refuse(s, "NOT_UNANCHORING"),
            ReinforceTimeRequested request => OnReinforceTimeRequested(next, request, now),
            FobDeployed => s.State == StructureState.Unanchored && rules.Size == StructureSize.Fob
                ? Moved(next, Enter(next, StructureState.FobInvulnerable, now, 0) with { Upkeep = UpkeepState.FullPower })
                : Refuse(s, "NOT_A_FOB"),
            FobExposed => s.State == StructureState.FobInvulnerable
                ? Moved(next, Enter(next, StructureState.ShieldVulnerable, now, 0))
                : Refuse(s, "NOT_INVULNERABLE"),
            FobDespawned => rules.Size == StructureSize.Fob
                ? new StructureTransition(next with { DestroyedMs = now, StateEndsMs = 0, PendingEffectiveMs = 0, UnanchorEndsMs = 0 }, true, Removal: StructureRemoval.Destroyed)
                : Refuse(s, "NOT_A_FOB"),
            _ => throw new ArgumentException($"unknown structure event {e.GetType().Name}", nameof(e)),
        };
        // a refusal returns the snapshot as it came in; the lazily applied reinforcement time is part of a successful event only
        return transition.Refusal is null ? transition with { Changed = !transition.Next.Equals(s) } : transition;
    }

    /// <summary>The next time something is due for the structure, or 0 when nothing is (a destroyed structure, or one that waits for a core or a service).</summary>
    public static long NextDue(StructureSnapshot s, StructureRules rules)
    {
        if (s.DestroyedMs > 0)
        {
            return 0;
        }
        var due = 0L;
        void Offer(long at) => due = at > 0 && (due == 0 || at < due) ? at : due;
        Offer(s.StateEndsMs);
        Offer(DeploymentDue(s));
        Offer(RepairResumesAt(s));
        if (CanApplyPendingReinforceTime(s))
        {
            Offer(s.PendingEffectiveMs);
        }
        Offer(s.UnanchorEndsMs);
        Offer(AbandonAt(s, rules));
        return due;
    }

    /// <summary>Finds the next occurrence of the configured hour after the base duration, then applies exit jitter.</summary>
    public static long ExitTime(long baseMs, int hour, long jitterMs, double roll)
    {
        var day = baseMs / StructureTimes.Day;
        var timeOfDay = Math.Clamp(hour, 0, 23) * StructureTimes.Hour;
        if (day * StructureTimes.Day + timeOfDay <= baseMs)
        {
            day++;
        }
        var jitterSeconds = jitterMs / StructureTimes.Second;
        var jitter = (long)(Math.Clamp(roll, 0, Math.BitDecrement(1d)) * (2 * jitterSeconds + 1)) - jitterSeconds;
        return day * StructureTimes.Day + timeOfDay + jitter * StructureTimes.Second;
    }

    // ---- events ---------------------------------------------------------------------------------------------------------------------------------

    private static StructureSnapshot StartDeployment(StructureSnapshot s, StructureRules rules, long now) =>
        rules.Size == StructureSize.Flex
            ? Enter(s, StructureState.DeployVulnerable, now, 0) with
            {
                DeployStartedMs = now,
                DeployEndsMs = now + StructureTimes.FlexDeployingMs,
            }
            : Enter(s, StructureState.AnchorVulnerable, now, now + StructureTimes.RepairMs);

    private static StructureTransition OnDamaged(StructureSnapshot s, StructureRules rules, Damaged hit, long now, double roll)
    {
        if (!StructureState.IsVulnerable(s.State))
        {
            return Refuse(s, "NOT_VULNERABLE");
        }
        var n = s;
        // a hit starts the repair countdown of the shield, armor and hull stages when none runs, and a hard hit holds it
        if (n.StateEndsMs == 0 && (n.DeployEndsMs > 0 && n.State == StructureState.DeployVulnerable && hit.Layer == StructureLayer.Hull ||
            n.State is (StructureState.ShieldVulnerable or StructureState.ArmorVulnerable or StructureState.HullVulnerable) && Repairs(rules, n.State)))
        {
            n = n with { StateEndsMs = now + RepairTime(n.State), StateStartedMs = now };
        }
        if (hit.PausesRepair && n.StateEndsMs > 0)
        {
            var oldHoldEnd = n.TimerPausedMs > 0 ? n.TimerPausedMs + StructureTimes.RepairResumeMs : 0;
            n = n with { StateEndsMs = n.StateEndsMs + now + StructureTimes.RepairResumeMs - Math.Max(oldHoldEnd, now), TimerPausedMs = now };
        }
        if (!hit.Depleted)
        {
            return Moved(s, n);
        }
        switch (hit.Layer)
        {
            case StructureLayer.Shield when n.State == StructureState.ShieldVulnerable:
                if (rules.CanArmorReinforce(n.Upkeep))
                {
                    var fighting = n with { FightWeekday = n.ReinforceWeekday, FightHour = n.ReinforceHour };
                    return Moved(s, Enter(fighting, StructureState.ArmorReinforce, now, ExitTime(now + rules.ArmorReinforceMs, fighting.FightHour, rules.ExitJitterMs, roll)));
                }
                return Moved(s, Enter(n, StructureState.ArmorVulnerable, now, Repairs(rules, StructureState.ArmorVulnerable) ? now + StructureTimes.RepairMs : 0));
            case StructureLayer.Armor when n.State == StructureState.ArmorVulnerable:
                if (rules.CanHullReinforce(n.Upkeep))
                {
                    var hour = n.FightHour >= 0 ? n.FightHour : n.ReinforceHour;
                    return Moved(s, Enter(n, StructureState.HullReinforce, now, ExitTime(now + rules.HullReinforceMs, hour, rules.ExitJitterMs, roll)));
                }
                return Moved(s, Enter(n, StructureState.HullVulnerable, now, Repairs(rules, StructureState.HullVulnerable) ? now + StructureTimes.HullRepairMs : 0));
            case StructureLayer.Hull when n.State is StructureState.AnchorVulnerable or StructureState.DeployVulnerable or StructureState.OnliningVulnerable
                    or StructureState.ArmorVulnerable or StructureState.HullVulnerable:
                return new StructureTransition(n with { DestroyedMs = now, StateEndsMs = 0, PendingEffectiveMs = 0, UnanchorEndsMs = 0 }, true, Removal: StructureRemoval.Destroyed);
            default:
                return Moved(s, n);
        }
    }

    /// <summary>Applies every deadline that has passed, in the order they fell due (a structure that was down when its deadline came catches up from the deadline, not from now).</summary>
    private static StructureTransition Advance(StructureSnapshot s, StructureRules rules, long now, double roll)
    {
        var n = s;
        var repaired = false;
        for (var step = 0; step < MaxSteps; step++)
        {
            var abandonAt = AbandonAt(n, rules);
            var pendingAt = CanApplyPendingReinforceTime(n) ? n.PendingEffectiveMs : 0;
            var resumeAt = RepairResumesAt(n);
            var deployAt = DeploymentDue(n);
            var at = new[] { pendingAt, n.UnanchorEndsMs, abandonAt, n.StateEndsMs, deployAt, resumeAt }.Where(t => t > 0 && t <= now).DefaultIfEmpty(0).Min();
            if (at == 0)
            {
                break;
            }
            if (pendingAt == at)
            {
                n = ApplyPendingReinforceTime(n, at);
            }
            else if (n.UnanchorEndsMs == at)
            {
                return new StructureTransition(
                    n with { State = StructureState.Unanchored, StateStartedMs = at, StateEndsMs = 0, UnanchorEndsMs = 0, PendingEffectiveMs = 0, DestroyedMs = at },
                    true, Repaired: repaired, Removal: StructureRemoval.Unanchored);
            }
            else if (abandonAt == at)
            {
                n = n with { Upkeep = UpkeepState.Abandoned, LowPowerSinceMs = 0, AbandonAtMs = 0 };
            }
            else if (resumeAt == at)
            {
                n = n with { TimerPausedMs = 0 };
            }
            else if (deployAt == at)
            {
                n = Enter(n, StructureState.ShieldVulnerable, at, 0);
                if (n.OnlineServices > 0)
                    n = OnServiceOnline(n, at);
                repaired = true;
            }
            else
            {
                (n, var healed) = OnStateTimer(n, rules, at);
                repaired |= healed;
            }
        }
        return new StructureTransition(n, !n.Equals(s), Repaired: repaired);
    }

    private static (StructureSnapshot Next, bool Repaired) OnStateTimer(StructureSnapshot s, StructureRules rules, long at)
    {
        switch (s.State)
        {
            case StructureState.AnchorVulnerable:
                return (Enter(s, StructureState.Anchoring, at, at + rules.AnchoringMs), false);
            case StructureState.Anchoring:
                return (Enter(s, StructureState.OnliningVulnerable, at, s.CoreInstalled ? at + StructureTimes.RepairMs : 0), false);
            case StructureState.OnliningVulnerable:
                if (!s.CoreInstalled)
                    return (s with { StateEndsMs = 0, TimerPausedMs = 0 }, false);
                // Completing the core repair opens the shield; fueled services determine upkeep separately.
                var online = Enter(s, StructureState.ShieldVulnerable, at, 0) with { FightWeekday = -1, FightHour = -1 };
                return s.OnlineServices > 0
                    ? (online with { Upkeep = UpkeepState.FullPower, LowPowerSinceMs = 0, AbandonAtMs = 0 }, true)
                    : (online, true);
            case StructureState.DeployVulnerable when s.DeployEndsMs > 0:
                return (Enter(s, StructureState.DeployVulnerable, at, 0), true);
            case StructureState.ArmorReinforce:
                return (Enter(s, StructureState.ArmorVulnerable, at, Repairs(rules, StructureState.ArmorVulnerable) ? at + StructureTimes.RepairMs : 0), false);
            case StructureState.HullReinforce:
                return (Enter(s, StructureState.HullVulnerable, at, at + StructureTimes.HullRepairMs), false);
            default:
                // a repair countdown that ran out: the structure is whole again and vulnerable at its shield
                return (Enter(s, StructureState.ShieldVulnerable, at, 0) with { FightWeekday = -1, FightHour = -1 }, true);
        }
    }

    private static StructureSnapshot OnCoreInserted(StructureSnapshot s, long now) =>
        s.State == StructureState.OnliningVulnerable && s.StateEndsMs == 0
            ? s with { CoreInstalled = true, StateStartedMs = now, StateEndsMs = now + StructureTimes.RepairMs }
            : s with { CoreInstalled = true };

    private static StructureSnapshot OnServiceOnline(StructureSnapshot s, long now)
    {
        if (s.OnlineServices <= 0 || s.State is StructureState.Unanchored or StructureState.AnchorVulnerable or StructureState.Anchoring or StructureState.DeployVulnerable)
        {
            return s;
        }
        var n = s with { Upkeep = UpkeepState.FullPower, LowPowerSinceMs = 0, AbandonAtMs = 0 };
        // a structure whose onlining repair is done and that waited for a service becomes a working one
        return n.State == StructureState.OnliningVulnerable && n.CoreInstalled && n.StateEndsMs == 0
            ? Enter(n, StructureState.ShieldVulnerable, now, 0)
            : n;
    }

    private static StructureSnapshot OnServicesLost(StructureSnapshot s, StructureRules rules, long now, double roll) =>
        s.OnlineServices > 0 || s.Upkeep != UpkeepState.FullPower || s.State is StructureState.Unanchored or StructureState.AnchorVulnerable or StructureState.Anchoring
            ? s
            : s with
            {
                Upkeep = UpkeepState.LowPower,
                LowPowerSinceMs = now,
                AbandonAtMs = rules.CanBeAbandoned ? now + StructureTimes.AbandonDelayMs(roll) : 0,
            };

    private static StructureTransition OnUnanchorStarted(StructureSnapshot s, StructureRules rules, long now) =>
        s.UnanchorEndsMs > 0 ? Refuse(s, "ALREADY_UNANCHORING")
        : StructureState.CancelsUnanchor(s.State) ? Refuse(s, "UNANCHOR_NOT_ALLOWED")
        : Moved(s, s with { UnanchorEndsMs = now + rules.UnanchoringMs });

    private static StructureTransition OnReinforceTimeRequested(StructureSnapshot s, ReinforceTimeRequested r, long now)
    {
        if (r.Hour is < 0 or > 23 || r.Weekday != StructureTimes.NoReinforceWeekday && r.Weekday is < 0 or > 6)
        {
            return Refuse(s, "INVALID_REINFORCE_TIME");
        }
        if (r.Weekday == s.ReinforceWeekday && r.Hour == s.ReinforceHour)
        {
            return Moved(s, s with { PendingWeekday = -1, PendingHour = -1, PendingEffectiveMs = 0 });
        }
        if (s.PendingEffectiveMs > 0 && r.Weekday == s.PendingWeekday && r.Hour == s.PendingHour)
        {
            return Moved(s, s);
        }
        return Moved(s, s with { PendingWeekday = r.Weekday, PendingHour = r.Hour, PendingEffectiveMs = now + StructureTimes.ReinforceChangeDelayMs });
    }

    // ---- helpers --------------------------------------------------------------------------------------------------------------------------------

    private static StructureSnapshot ApplyPendingReinforceTime(StructureSnapshot s, long now) =>
        CanApplyPendingReinforceTime(s) && s.PendingEffectiveMs > 0 && s.PendingEffectiveMs <= now
            ? s with { ReinforceWeekday = s.PendingWeekday, ReinforceHour = s.PendingHour, PendingWeekday = -1, PendingHour = -1, PendingEffectiveMs = 0 }
            : s;

    private static bool CanApplyPendingReinforceTime(StructureSnapshot s) =>
        s.State == StructureState.ShieldVulnerable && s.StateEndsMs == 0 && s.TimerPausedMs == 0;

    /// <summary>Enters a state: the timer starts at <paramref name="at"/> and ends at <paramref name="ends"/> (0 for none); an unanchoring in progress is called off in the states that cancel it.</summary>
    private static StructureSnapshot Enter(StructureSnapshot s, int state, long at, long ends) =>
        s with
        {
            State = state,
            StateStartedMs = at,
            StateEndsMs = ends,
            DeployStartedMs = state == StructureState.DeployVulnerable ? s.DeployStartedMs : 0,
            DeployEndsMs = state == StructureState.DeployVulnerable ? s.DeployEndsMs : 0,
            TimerPausedMs = 0,
            UnanchorEndsMs = StructureState.CancelsUnanchor(state) ? 0 : s.UnanchorEndsMs,
        };

    private static long AbandonAt(StructureSnapshot s, StructureRules rules) =>
        s.Upkeep == UpkeepState.LowPower && rules.CanBeAbandoned ? s.AbandonAtMs : 0;

    private static long DeploymentDue(StructureSnapshot s) =>
        s.State == StructureState.DeployVulnerable && s.DeployEndsMs > 0 && s.StateEndsMs == 0
            ? Math.Max(s.DeployEndsMs, s.StateStartedMs)
            : 0;

    private static long RepairResumesAt(StructureSnapshot s) =>
        s.TimerPausedMs > 0 ? s.TimerPausedMs + StructureTimes.RepairResumeMs : 0;

    /// <summary>Whether a stage has a repair countdown. A FOB has none after its shield: its reinforcement is the only chance, and it does not heal.</summary>
    private static bool Repairs(StructureRules rules, int state) => rules.Size != StructureSize.Fob || state == StructureState.ShieldVulnerable;

    private static long RepairTime(int state) => state == StructureState.HullVulnerable ? StructureTimes.HullRepairMs : StructureTimes.RepairMs;

    private static StructureTransition Moved(StructureSnapshot before, StructureSnapshot after) => new(after, !after.Equals(before));

    private static StructureTransition Refuse(StructureSnapshot s, string refusal) => new(s, false, refusal);
}
