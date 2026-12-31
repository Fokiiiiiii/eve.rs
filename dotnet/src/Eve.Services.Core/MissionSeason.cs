using Eve.Marshal;

namespace Eve.Services.Core;

public interface IMissionSeasonStore
{
    Task<MissionSeason?> ReadAsync(long character, long start, long end, CancellationToken token);
    Task<MissionSeason?> SelectAsync(long character, MissionSeason choice, CancellationToken token);
    Task<SeasonClaim?> ClaimAsync(long character, long account, MissionSeason run, long id, bool goal, long now, CancellationToken token);
}

public sealed record SeasonClaim(MissionSeason Previous, MissionSeason Current, bool Granted);
public sealed record SeasonReward(int TypeId, int Quantity);
public sealed record SeasonGoal(int Points, SeasonReward Reward);
public sealed record MissionTier(int TypeId, int NameId, int Count, int Points, SeasonReward? Reward);

public sealed record MissionSeason(int SeasonId, long Start, long End, long Received, int Claims = 0,
    int Count = 0, int Points = 0, long? ReadyAt = null, int ClaimedGoals = 0,
    int MiningClaims = 0, decimal Volume = 0, long? MiningReadyAt = null, long? MiningStarted = null)
{
    public const int Warpath = 9012360;
    public const int Election = 900128;
    public bool IsWarpath => SeasonId == Warpath;
    public int ChallengeId => (IsWarpath ? 98000000 : 93000000) + Claims;
    public bool HasChallenge => IsWarpath || Points < 1500;
    public int Maximum => IsWarpath ? Math.Max(Points, WarpathTiers.Sum(tier => tier.Points)) : 1500;

    // warpathMissionCatalog.js:7-19 and gallenteMissionCatalog.js:3-16. The final tier repeats.
    private static readonly MissionTier[] WarpathTiers =
    [
        new(3483, 1042656, 5, 40, new(93592, 30)),
        new(3484, 1042659, 7, 60, new(93592, 50)),
        new(3485, 1042662, 10, 90, new(93592, 70)),
        new(3486, 1042665, 15, 130, new(93592, 100)),
        new(3487, 1042668, 20, 180, new(44992, 10)),
        new(3488, 1042671, 6, 30, null),
    ];

    private static readonly MissionTier[] ElectionTiers =
    [
        new(93000000, 1900150000, 3, 50, new(92391, 10)),
        new(93000001, 1900150003, 4, 75, new(92391, 15)),
        new(93000002, 1900150006, 5, 100, new(92391, 20)),
        new(93000003, 1900150009, 6, 125, new(92391, 30)),
        new(93000004, 1900150012, 7, 150, new(92392, 1)),
        new(93000005, 1900150015, 3, 40, null),
    ];

    // gallenteMiningCatalog.js:8-29. Each target is in cubic metres.
    private static readonly MissionTier[] MiningTiers =
    [
        new(91000000, 1900130000, 30000, 50, new(92391, 10)),
        new(91000001, 1900130003, 45000, 75, new(92391, 15)),
        new(91000002, 1900130006, 60000, 100, new(92391, 20)),
        new(91000003, 1900130009, 75000, 125, new(92391, 30)),
        new(91000004, 1900130012, 90000, 150, new(92392, 1)),
        new(91000005, 1900130015, 50000, 30, null),
    ];

    public MissionTier MiningStep => MiningTiers[Math.Min(MiningClaims, 5)];
    public int MiningId => 91000000 + MiningClaims;
    public bool Contains(long id, long now)
    {
        if (!HasChallenge || now < Start) return false;
        if (id == ChallengeId) return now < End || ReadyAt < End;
        return !IsWarpath && id == MiningId && (now < End || MiningReadyAt < End);
    }

    public MissionSeason? Mine(long at, int faction, int typeId, long quantity, decimal unitVolume)
    {
        if (IsWarpath || !HasChallenge || MiningReadyAt is not null || at < (MiningStarted ?? Received) || at >= End ||
            faction != 500004 || quantity <= 0 || unitVolume <= 0 ||
            typeId is not (1228 or 17463 or 17464 or 46687 or 92373 or 1229 or 17865 or 17866 or 46679)) return null;
        var mined = decimal.Round(Volume + quantity * unitVolume, 6, MidpointRounding.AwayFromZero);
        var target = MiningStep.Count;
        return this with { Volume = Math.Min(mined, target), MiningReadyAt = mined >= target ? at : null };
    }

    // campaignTrailPayloads.js:15-25 and gallenteMissionCatalog.js:25-28.
    // These message IDs belong to the event and are absent from the client's built-in texts.
    internal static readonly PyTuple ElectionText = BuildElectionText();

    private static PyTuple BuildElectionText()
    {
        string[] ranks = ["Supporter", "Volunteer", "Contributor", "Benefactor", "Lobbyist", "Repeatable"];
        var messages = new List<KeyValuePair<PyValue, PyValue>>();
        for (var i = 0; i < ElectionTiers.Length; i++)
        {
            var step = ElectionTiers[i];
            var name = $"Gallente Security Missions - {ranks[i]}" + (i < 5 ? $" Tier ({i + 1}/5)" : "");
            var item = step.Reward is { } reward
                ? $" and {reward.Quantity} {(reward.TypeId == 92391 ? "Political Favors" : "Presidential Candidate Favor")}" : "";
            var description = $"Complete {step.Count} Gallente Security Missions. Earn {step.Points} points{item}. " +
                "Turn in combat assignments to ordinary Gallente security agents. Only the mission owner receives credit.";
            messages.Add(new(new PyInt(step.NameId), new PyWString(name)));
            messages.Add(new(new PyInt(step.NameId + 1), new PyWString(description)));
            messages.Add(new(new PyInt(step.NameId + 2), new PyWString(name)));

            var mining = MiningTiers[i];
            var miningName = $"Gallente Mining - {ranks[i]}" + (i < 5 ? $" Tier ({i + 1}/5)" : "");
            var miningText = FormattableString.Invariant(
                $"Mine {mining.Count:N0} m³ Scordite or Gneiss in Gallente space. Earn {mining.Points} points{item}.");
            messages.Add(new(new PyInt(mining.NameId), new PyWString(miningName)));
            messages.Add(new(new PyInt(mining.NameId + 1), new PyWString(miningText)));
            messages.Add(new(new PyInt(mining.NameId + 2), new PyWString(miningName + " (m³)")));
        }
        var text = new PyDict(messages);
        string[] languages = ["en-us", "de", "fr", "ru", "ja", "ko", "zh", "es"];
        var localized = new PyDict([.. languages.Select(language => new KeyValuePair<PyValue, PyValue>(new PyStr(language), text))]);
        return Py.Tuple(localized, new PyDict([]), new PyDict([]));
    }

    public MissionTier Step => (IsWarpath ? WarpathTiers : ElectionTiers)[Math.Min(Claims, 5)];

    // gallenteHistoricalRewards.json:6-26 and campaignTrailCatalog.js:22-37,143-147.
    private static readonly IReadOnlyDictionary<int, SeasonGoal[]> Tracks = new Dictionary<int, SeasonGoal[]>
    {
        [900129] = Track(92284), [900130] = Track(92283), [900131] = Track(92282),
    };

    private static SeasonGoal[] Track(int ship) =>
    [
        new(50, new(92181, 1)), new(90, new(92391, 15)), new(130, new(92375, 1)),
        new(170, new(92391, 25)), new(220, new(49756, 1)), new(270, new(92391, 35)),
        new(330, new(44992, 25)), new(370, new(92583, 2)), new(430, new(92391, 50)),
        new(480, new(49809, 1)), new(530, new(92181, 1)), new(590, new(92391, 75)),
        new(650, new(92161, 1)), new(730, new(44992, 50)), new(800, new(92391, 100)),
        new(1000, new(ship, 1)), new(1075, new(63824, 1)), new(1150, new(92391, 75)),
        new(1225, new(92581, 2)), new(1300, new(92391, 150)), new(1500, new(92392, 4)),
    ];

    public IReadOnlyList<SeasonGoal> Goals => Tracks.GetValueOrDefault(SeasonId) ?? [];
    public bool Claimed(int index) => (ClaimedGoals & (1 << index)) != 0;

    public MissionSeason? Complete(long now)
    {
        if (now < Received || now >= End || !HasChallenge || ReadyAt is not null) return null;
        return this with { Count = Count + 1, ReadyAt = Count + 1 == Step.Count ? now : null };
    }

    public MissionSeason? ClaimChallenge(long id, long now)
    {
        if (!Contains(id, now)) return null;
        if (id == MiningId)
        {
            if (MiningReadyAt is null || MiningReadyAt >= End || Volume < MiningStep.Count) return null;
            return this with
            {
                MiningClaims = MiningClaims + 1, MiningStarted = now, MiningReadyAt = null, Volume = 0,
                Points = Math.Min(Points + MiningStep.Points, Maximum),
            };
        }
        if (ReadyAt is not { } ready || ready >= End || Count < Step.Count) return null;
        var total = checked(Points + Step.Points);
        return this with
        {
            Claims = Claims + 1, Count = 0, ReadyAt = null, Received = IsWarpath ? now : Received,
            Points = IsWarpath ? total : Math.Min(total, Maximum),
        };
    }

    public MissionSeason? ClaimGoal(long index)
    {
        if (index < 0 || index >= Goals.Count || Points < Goals[(int)index].Points) return null;
        return Claimed((int)index) ? this : this with { ClaimedGoals = ClaimedGoals | (1 << (int)index) };
    }

    public PyDict Goal(int index)
    {
        var goal = Goals[index];
        return Py.Dict(("points_required", new PyInt(goal.Points)), ("reward_type_id", new PyInt(goal.Reward.TypeId)),
            ("reward_amount", new PyInt(goal.Reward.Quantity)), ("omega_only", PyBool.False),
            ("completed", Points >= goal.Points ? PyBool.True : PyBool.False),
            ("claimed", Claimed(index) ? PyBool.True : PyBool.False));
    }

    public PyDict Challenges(long characterId, long now)
    {
        var entries = new List<KeyValuePair<PyValue, PyValue>>();
        if (Contains(MiningId, now)) entries.Add(new(new PyInt(MiningId), Challenge(characterId, mining: true)));
        if (Contains(ChallengeId, now)) entries.Add(new(new PyInt(ChallengeId), Challenge(characterId)));
        return new PyDict(entries);
    }

    public PyValue Progress(long characterId, long now)
    {
        var goals = new PyDict([.. Goals.Select((_, i) => new KeyValuePair<PyValue, PyValue>(new PyInt(i), Goal(i)))]);
        var next = Goals.TakeWhile(goal => goal.Points <= Points).Count();
        return Py.KeyVal(("character_id", new PyLong(characterId)), ("season_id", new PyInt(SeasonId)),
            ("seasonal_points", new PyInt(Points)), ("max_seasonal_points", new PyInt(Maximum)),
            ("seasonal_goals", goals), ("next_seasonal_goal", next < Goals.Count ? Goal(next) : PyNone.Instance),
            ("last_seasonal_goal", Goals.Count > 0 ? Goal(Goals.Count - 1) : PyNone.Instance),
            ("challenges", Challenges(characterId, now)));
    }

    // seasons/common/challenge.py:41-79. ObjectEx2 restores the new-style object without invoking __init__.
    public PyValue Challenge(long characterId, bool mining = false)
    {
        var step = mining ? MiningStep : Step;
        var id = mining ? MiningId : ChallengeId;
        var index = mining ? MiningClaims : Claims;
        var readyAt = mining ? MiningReadyAt : ReadyAt;
        var next = IsWarpath ? WarpathTiers[Math.Min(Claims + 1, 5)].TypeId : id + 1;
        var fields = Py.Dict(
            ("challenge_id", new PyInt(id)), ("challenge_type_id", new PyInt(step.TypeId)),
            ("character_id", new PyLong(characterId)), ("season_id", new PyInt(SeasonId)),
            ("event_type", new PyStr(mining ? "mining" : IsWarpath ? "agentDungeonMissionCompleted" : "missionCompleted")),
            ("name", new PyInt(step.NameId)), ("message_text", new PyInt(step.NameId + (IsWarpath ? 2 : 1))),
            ("progress_text", new PyInt(step.NameId + (IsWarpath ? 1 : 2))),
            ("challenge_category", new PyStr(mining ? "Mining" : IsWarpath ? "PvE" : "Missions")),
            ("challenge_security", IsWarpath ? new PyStr("Any") : PyNone.Instance),
            ("progress", mining ? Py.Number((double)Volume) : new PyInt(Count)), ("max_progress", new PyInt(step.Count)),
            ("points_awarded", new PyInt(step.Points)), ("isk_awarded", new PyInt(0)),
            ("reward_type", step.Reward is { } item ? new PyInt(item.TypeId) : PyNone.Instance),
            ("reward_amount", new PyInt(step.Reward?.Quantity ?? 0)), ("reward_type_soul_bound", PyBool.False),
            ("received_date", new PyLong(Received)), ("start_date", new PyLong(Received)),
            ("expiration_date", PyNone.Instance), ("expiration_minutes", new PyInt(0)), ("finish_date", PyNone.Instance),
            ("reward_date", readyAt is { } ready ? new PyLong(ready) : PyNone.Instance),
            ("is_expired", PyBool.False), ("is_dormant", PyBool.False), ("is_coop", PyBool.False),
            ("should_be_active_on_season_start", index == 0 ? PyBool.True : PyBool.False),
            ("should_only_appear_once_per_season", index < 5 ? PyBool.True : PyBool.False),
            ("should_not_expire_at_downtime", PyBool.True),
            ("is_chained", IsWarpath && Claims == 0 ? PyBool.False : PyBool.True), ("next_challenge", new PyInt(next)));
        return new PyObjectEx(ObjectExKind.Ex2,
            Py.Tuple(Py.Tuple(new PyToken("seasons.common.challenge.Challenge")), fields), [], []);
    }
}
