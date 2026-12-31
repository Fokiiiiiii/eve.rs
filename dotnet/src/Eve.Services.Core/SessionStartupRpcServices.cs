using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Ships;
using System.Security.Cryptography;

namespace Eve.Services.Core;

[Service("chatAuthenticationService")]
public sealed partial class ChatAuthenticationService(
    Func<long, CancellationToken, ValueTask<string?>>? tokenByCharacter = null,
    Func<ClientSession, long, CancellationToken, ValueTask<string?>>? tokenProvider = null)
{
    [Method("GetAuthenticationToken")]
    public async ValueTask<PyValue> GetAuthenticationToken(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        if (call.Args.Count != 0 || call.Kwargs is not PyNone)
            throw MachoErrors.ThrowUserError("CHAT_AUTHENTICATION_ARGUMENTS_INVALID");
        var characterId = call.Session.CharacterId ?? 0;
        var token = tokenByCharacter is { } readToken
            ? await readToken(characterId, call.Cancellation)
            : null;
        if (string.IsNullOrEmpty(token)) token = StoredToken(call.Session, characterId);
        if (string.IsNullOrEmpty(token) && tokenProvider is { } provideToken)
            token = await provideToken(call.Session, characterId, call.Cancellation);
        if (string.IsNullOrEmpty(token) && characterId > 0)
        {
            token = Text(call.Session.Get("chatAuthenticationToken"));
            if (string.IsNullOrEmpty(token))
            {
                token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                call.Session.Set("chatAuthenticationToken", new PyStr(token));
            }
        }
        return string.IsNullOrEmpty(token) ? PyNone.Instance : new PyStr(token);
    }

    /// <summary>The token the session already holds for the character (issued earlier or configured on the session), or null. The XMPP login checks against it.</summary>
    public static string? StoredToken(ClientSession session, long characterId)
    {
        var token = Text(session.Get("chatAuthenticationToken"));
        if (string.IsNullOrEmpty(token)) token = Text(session.Get("xmppAuthenticationToken"));
        if (string.IsNullOrEmpty(token)) token = MapToken(session.Get("chatAuthenticationTokensByCharacterID"), characterId);
        if (string.IsNullOrEmpty(token)) token = MapToken(session.Get("xmppAuthenticationTokensByCharacterID"), characterId);
        return token;
    }

    private static string? Text(PyValue? value) =>
        value is null or PyNone ? null : JsSemantics.StringValue(value);

    private static string? MapToken(PyValue? value, long characterId)
    {
        if (characterId <= 0 || value is not PyDict dictionary)
            return null;
        var key = characterId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var (mapKey, mapValue) in dictionary.Entries)
            if (JsSemantics.StringValue(mapKey) == key)
                return Text(mapValue);
        return null;
    }
}

public sealed record JumpTimerState(long? JumpActivation, long? JumpFatigue, long? LastUpdated);

public delegate ValueTask<JumpTimerState?> ReadJumpTimersCallback(long characterId, CancellationToken cancellationToken);

[Service("jumpTimers")]
public sealed partial class JumpTimersService(ReadJumpTimersCallback? readTimers = null)
{
    [Method("GetTimers")]
    public async ValueTask<PyValue> GetTimers(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        if (call.Args.Count != 1 || call.Kwargs is not PyNone)
            throw MachoErrors.ThrowUserError("JUMP_TIMER_ARGUMENTS_INVALID");
        var requested = WireRead.Positive(call.Arg(0));
        var characterId = call.Session.CharacterId ?? 0;
        if (requested <= 0 || characterId <= 0 || requested != characterId)
            throw MachoErrors.ThrowUserError("JUMP_TIMER_CHARACTER_INVALID");
        var state = characterId > 0 && readTimers is { } read
            ? await read(characterId, call.Cancellation)
            : null;
        return Py.Tuple(Py.LongOrNone(state?.JumpActivation), Py.LongOrNone(state?.JumpFatigue), Py.LongOrNone(state?.LastUpdated));
    }
}

/// <summary>
/// A character's jump timers from the PostgreSQL fatigue store that the jumps write, the same values SpaceBridges sends in OnJumpTimersUpdated, so login and the
/// notice agree. A character with no row there falls back to the legacy reader.
/// </summary>
public static class JumpTimerReads
{
    public static ReadJumpTimersCallback Create(PgJumpFatigueStore fatigue, Func<long> nowUnixMs, ReadJumpTimersCallback? legacy = null) =>
        async (characterId, cancellationToken) =>
        {
            var state = await fatigue.GetAsync(characterId, cancellationToken);
            if (state != JumpFatigueState.None)
                return FromFatigue(state, nowUnixMs());
            return legacy is null ? null : await legacy(characterId, cancellationToken);
        };

    /// <summary>Each active timer's FILETIME and the time the jump created it. Older rows fall back to the read time.</summary>
    public static JumpTimerState? FromFatigue(JumpFatigueState state, long nowUnixMs)
    {
        var activation = state.CooldownUntilMs > nowUnixMs ? Py.FileTimeFromUnixMs(state.CooldownUntilMs) : (long?)null;
        var fatigue = state.FatigueUntilMs > nowUnixMs ? Py.FileTimeFromUnixMs(state.FatigueUntilMs) : (long?)null;
        return activation is null && fatigue is null
            ? null
            : new JumpTimerState(activation, fatigue, Py.FileTimeFromUnixMs(state.UpdatedAtMs > 0 ? state.UpdatedAtMs : nowUnixMs));
    }
}

public sealed record DynamicBountyState(double Output, bool DbsiIsActive);

public delegate ValueTask<DynamicBountyState?> ReadDynamicBountyCallback(long? solarSystemId, CancellationToken cancellationToken);

[Service("dynamicBountyMgr")]
public sealed partial class DynamicBountyMgrService(ReadDynamicBountyCallback? readOutput = null)
{
    [Method("GetOutputForClientSolarSystem")]
    public async ValueTask<PyValue> GetOutputForClientSolarSystem(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        if (call.Args.Count != 0 || call.Kwargs is not PyNone)
            throw MachoErrors.ThrowUserError("DYNAMIC_BOUNTY_ARGUMENTS_INVALID");
        var systemId = call.Session.GetInt("solarsystemid2") ?? call.Session.GetInt("solarsystemid");
        var result = readOutput is { } read
            ? await read(systemId, call.Cancellation)
            : null;
        return Py.Tuple(new PyReal(result?.Output ?? 1), result?.DbsiIsActive == true ? PyBool.True : PyBool.False);
    }
}

public sealed record SeasonClientEvent(PyValue EventType, PyValue ExtraData, PyValue Amount);

public delegate ValueTask ProcessSeasonClientEventCallback(
    SeasonClientEvent clientEvent,
    ClientSession session,
    CancellationToken cancellationToken);

[Service("seasonManager")]
public sealed partial class SeasonManagerService(
    ProcessSeasonClientEventCallback? processEvent = null,
    Action<ClientSession, IReadOnlyList<PyValue>>? auditReloadFsdData = null,
    string? seasonFile = null,
    IMissionSeasonStore? store = null,
    Func<long>? clock = null)
{

    private readonly object _reload = new();
    private volatile SeasonData[] _seasons = string.IsNullOrWhiteSpace(seasonFile) ? [] : Load(seasonFile);
    private long Now => clock?.Invoke() ?? DateTime.UtcNow.ToFileTimeUtc();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ClientSession, Observed> _observed = new();
    private sealed class Observed
    {
        public long Character;
        public int Challenge;
        public int Count;
        public int MiningId;
        public decimal Volume;
        public bool TextSent;
    }

    private sealed record SeasonData(int SeasonId, int TemplateId, int Title, int News, long StartTime, long EndTime,
        int MaxActiveChallenges, int MaxSeasonalPoints, string BackgroundNoLogo = "", string NavigationCardPicturePath = "",
        string ContentCardPicturePath = "", bool IsAutoClaimEnabled = false, int? AgencyCardHint = null);

    private static readonly System.Text.Json.JsonSerializerOptions SeasonJson = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };

    private static SeasonData[] Load(string path)
    {
        var json = File.ReadAllText(path);
        var entries = json.TrimStart().StartsWith('[')
            ? System.Text.Json.JsonSerializer.Deserialize<SeasonData[]>(json, SeasonJson)
            : [System.Text.Json.JsonSerializer.Deserialize<SeasonData>(json, SeasonJson)!];
        if (entries is not { Length: > 0 }) throw new InvalidDataException("Missing season.");
        foreach (var entry in entries) Validate(entry);
        var first = entries[0];
        if (entries.Length > 1 && (entries.Select(entry => entry.SeasonId).Distinct().Count() != entries.Length ||
            entries.Any(entry => entry.TemplateId != MissionSeason.Election || entry.SeasonId is < 900129 or > 900131 ||
                entry.StartTime != first.StartTime || entry.EndTime != first.EndTime)))
            throw new InvalidDataException("Expected distinct election choices sharing a single run window.");
        return entries;
    }

    private static void Validate(SeasonData data)
    {
        if (data is not { SeasonId: > 0, TemplateId: > 0, Title: > 0, News: > 0 })
            throw new InvalidDataException("Season, template, title and news IDs must be positive.");
        if (data.StartTime <= 0 || data.EndTime <= data.StartTime || data.EndTime > DateTime.MaxValue.ToFileTimeUtc())
            throw new InvalidDataException("Expected ordered start_time and end_time in FILETIME ticks.");
        if (data.MaxActiveChallenges < 0 || data.MaxSeasonalPoints <= 0 ||
            data.BackgroundNoLogo is null || data.NavigationCardPicturePath is null || data.ContentCardPicturePath is null)
            throw new InvalidDataException("Invalid season challenge count, point maximum or artwork path.");
    }

    private bool Active(SeasonData data)
    {
        var now = Now;
        return data.StartTime <= now && now < data.EndTime;
    }

    public MissionSeason? MissionRunAt(long at)
    {
        var entries = _seasons;
        if (store is null || entries.Length == 0) return null;
        var first = entries[0];
        if (at < first.StartTime || at >= first.EndTime) return null;
        return first.SeasonId == MissionSeason.Warpath || entries.Length > 1
            ? new MissionSeason(first.SeasonId, first.StartTime, first.EndTime, first.StartTime) : null;
    }

    private async Task<MissionSeason?> StateAsync(ServiceCall call, SeasonData[] entries)
    {
        if (entries.Length == 0 || call.Session.CharacterId is not { } character || store is null) return null;
        var first = entries[0];
        if (entries.Length == 1 && first.SeasonId != MissionSeason.Warpath || Now < first.StartTime) return null;
        var state = await store.ReadAsync(character, first.StartTime, first.EndTime, call.Cancellation);
        if (call.Session.CharacterId != character) return null;
        if (state is not null)
        {
            if (!entries.Any(entry => entry.SeasonId == state.SeasonId)) return null;
            return Active(first) || !state.IsWarpath || state.ReadyAt is not null ? state : null;
        }
        return first.SeasonId == MissionSeason.Warpath && Active(first)
            ? new MissionSeason(first.SeasonId, first.StartTime, first.EndTime, first.StartTime) : null;
    }

    private static long Argument(ServiceCall call) => call.Arg(0) switch
    {
        PyInt value => value.Value,
        PyLong value => value.Value,
        _ => -1,
    };

    private static PyValue Season(SeasonData data, bool multiple) =>
        Py.KeyVal(("season_id", new PyInt(data.SeasonId)), ("template_id", new PyInt(data.TemplateId)),
            ("title", new PyInt(data.Title)), ("news", new PyInt(data.News)),
            ("feature_tag_id", PyNone.Instance), ("agency_card_title", new PyInt(data.Title)),
            ("agency_card_description", PyNone.Instance), ("agency_card_hint", new PyInt(data.AgencyCardHint ?? data.Title)),
            ("start_time", new PyLong(data.StartTime)), ("end_time", new PyLong(data.EndTime)),
            ("multiple_season_running", multiple ? PyBool.True : PyBool.False), ("tracked_event_types", new PyList([])),
            ("is_auto_claim_enabled", !multiple && data.SeasonId != MissionSeason.Warpath && data.IsAutoClaimEnabled
                ? PyBool.True : PyBool.False),
            ("background_no_logo", new PyStr(data.BackgroundNoLogo)),
            ("navigation_card_picture_path", new PyStr(data.NavigationCardPicturePath)),
            ("content_card_picture_path", new PyStr(data.ContentCardPicturePath)));

    [Method("get_season_data_for_character")]
    public async ValueTask<PyValue> GetSeasonDataForCharacter(ServiceCall call)
    {
        var entries = _seasons;
        if (entries.Length == 0) return PyNone.Instance;
        if (await StateAsync(call, entries) is { } state)
        {
            if (!state.IsWarpath) PrimeElectionText(call.Session);
            return Season(entries.Single(entry => entry.SeasonId == state.SeasonId), entries.Length > 1);
        }
        if (!Active(entries[0]) || entries[0].SeasonId == MissionSeason.Warpath) return PyNone.Instance;
        if (entries.Length == 1) return Season(entries[0], false);
        if (store is null || call.Session.CharacterId is not > 0) return PyNone.Instance;
        PrimeElectionText(call.Session);
        return new PyList([.. entries.Select(entry => Season(entry, true))]);
    }

    [Method("select_season")]
    public async ValueTask<PyValue> SelectSeason(ServiceCall call)
    {
        var entries = _seasons;
        if (entries.Length == 0 || !Active(entries[0])) return PyNone.Instance;
        if (entries.Length == 1) return entries[0].SeasonId == MissionSeason.Warpath ? PyBool.False : PyNone.Instance;
        var selected = entries.FirstOrDefault(entry => entry.SeasonId == Argument(call));
        if (selected is null || call.Session.CharacterId is not { } character || store is null) return PyBool.False;
        var choice = new MissionSeason(selected.SeasonId, selected.StartTime, selected.EndTime, Now);
        if (await store.SelectAsync(character, choice, call.Cancellation) is not { } state) return PyBool.False;
        if (call.Session.CharacterId != character) return PyNone.Instance;
        Observe(call.Session, character, state);
        call.Session.SendNotification("OnSeasonSelected", "charid", new PyLong(character), Season(selected, true), state.Progress(character, Now));
        return PyNone.Instance;
    }

    [Method("get_season_end_time")]
    public async ValueTask<PyValue> GetSeasonEndTime(ServiceCall call)
    {
        var entries = _seasons;
        if (entries.Length == 0) return new PyLong(Now);
        return new PyLong(Active(entries[0]) || await StateAsync(call, entries) is not null ? entries[0].EndTime : Now);
    }

    [Method("get_max_active_challenges")]
    public async ValueTask<PyValue> GetMaxActiveChallenges(ServiceCall call)
    {
        var entries = _seasons;
        if (entries.Length == 0) return new PyInt(0);
        if (entries[0].SeasonId == MissionSeason.Warpath)
            return new PyInt(await StateAsync(call, entries) is null ? 0 : 1);
        if (!Active(entries[0])) return new PyInt(0);
        return new PyInt(entries.Length > 1 ? 8 : entries[0].MaxActiveChallenges);
    }

    [Method("get_challenge")]
    public async ValueTask<PyValue> GetChallenge(ServiceCall call) =>
        await StateAsync(call, _seasons) is { } state && state.Contains(Argument(call), Now)
            ? state.Challenge(call.Session.CharacterId!.Value, Argument(call) == state.MiningId) : PyNone.Instance;

    [Method("challenge_is_dormant")]
    public async ValueTask<PyValue> ChallengeIsDormant(ServiceCall call) =>
        await StateAsync(call, _seasons) is { } state && state.Contains(Argument(call), Now)
            ? PyBool.False : PyBool.True;

    [Method("get_challenge_expiration_date")]
    public PyValue GetChallengeExpirationDate(ServiceCall _) => PyNone.Instance;

    [Method("fill_up_and_return_challenges_for_character")]
    public async ValueTask<PyValue> FillUpAndReturnChallengesForCharacter(ServiceCall call)
    {
        if (await StateAsync(call, _seasons) is not { } state) return new PyDict([]);
        var character = call.Session.CharacterId!.Value;
        Observe(call.Session, character, state);
        return state.Challenges(character, Now);
    }

    [Method("get_loot_table_by_typeID")]
    public PyValue GetLootTableByTypeId(ServiceCall _) => new PyList([]);

    [Method("claim_challenge_rewards")]
    public ValueTask<PyValue> ClaimChallengeRewards(ServiceCall call) => ClaimAsync(call, false);

    [Method("claim_goal_reward")]
    public ValueTask<PyValue> ClaimGoalReward(ServiceCall call) => ClaimAsync(call, true);

    private async ValueTask<PyValue> ClaimAsync(ServiceCall call, bool goal)
    {
        var session = call.Session;
        if (store is null || session.CharacterId is not { } character || session.UserId is not { } account || account <= 0 ||
            await StateAsync(call, _seasons) is not { } run || session.CharacterId != character) return PyBool.False;
        var claim = await store.ClaimAsync(character, account, run, Argument(call), goal, Now, call.Cancellation);
        if (claim is null) return PyBool.False;
        var (previous, current, granted) = claim;
        if (previous == current || session.CharacterId != character) return PyBool.True;
        if (!goal)
        {
            var mining = previous.MiningId == Argument(call);
            var id = new PyInt(Argument(call));
            var replace = current.HasChallenge && Now < current.End;
            if (replace) Observe(session, character, current);
            session.SendNotification("OnSeasonalPointsUpdated", "charid", new PyInt(current.SeasonId), new PyInt(current.Points));
            session.SendNotification("OnChallengeCompleted", "charid", id);
            session.SendNotification("OnChallengeExpired", "charid", id, replace ? current.Challenge(character, mining) : PyNone.Instance);
            if (!current.HasChallenge)
                session.SendNotification("OnChallengeExpired", "charid",
                    new PyInt(mining ? previous.ChallengeId : previous.MiningId), PyNone.Instance);
        }
        if (granted) session.SendNotification("OnRedeemingQueueUpdated", "clientID");
        for (var i = 0; i < current.Goals.Count; i++)
        {
            var threshold = current.Goals[i].Points;
            if (previous.Points < threshold && current.Points >= threshold)
                session.SendNotification("OnSeasonalGoalCompleted", "charid", new PyInt(i), current.Goal(i));
        }
        return PyBool.True;
    }

    private void PrimeElectionText(ClientSession session)
    {
        var seen = _observed.GetOrCreateValue(session);
        lock (seen)
        {
            if (seen.TextSent) return;
            session.SendNotification("OnUpdateLocalizationTextCache", "charid", MissionSeason.ElectionText);
            seen.TextSent = true;
        }
    }

    private void Observe(ClientSession session, long character, MissionSeason state)
    {
        if (!state.IsWarpath) PrimeElectionText(session);
        var seen = _observed.GetOrCreateValue(session);
        lock (seen)
        {
            seen.Character = character;
            seen.Challenge = state.ChallengeId;
            seen.Count = state.Count;
            seen.MiningId = state.MiningId;
            seen.Volume = state.Volume;
        }
    }

    public void PublishMining(ClientSession session, long character, MissionSeason state)
    {
        if (!_observed.TryGetValue(session, out var seen)) return;
        lock (seen)
        {
            if (session.CharacterId != character || seen.Character != character ||
                seen.MiningId != state.MiningId || seen.Volume >= state.Volume) return;
            seen.Volume = state.Volume;
            session.SendNotification("OnChallengeProgressUpdate", "charid", new PyInt(state.MiningId), Py.Number((double)state.Volume));
            if (state.MiningReadyAt is not null)
                session.SendNotification("OnChallengeRewardsGranted", "charid", new PyInt(state.MiningId));
        }
    }

    public void PublishCompletion(ClientSession session, long character, MissionSeason state)
    {
        if (!_observed.TryGetValue(session, out var seen)) return;
        lock (seen)
        {
            if (session.CharacterId != character || seen.Character != character ||
                seen.Challenge != state.ChallengeId || seen.Count >= state.Count) return;
            seen.Count = state.Count;
            session.SendNotification("OnChallengeProgressUpdate", "charid", new PyInt(state.ChallengeId), new PyInt(state.Count));
            if (state.ReadyAt is not null)
                session.SendNotification("OnChallengeRewardsGranted", "charid", new PyInt(state.ChallengeId));
        }
    }

    [Method("get_character_progress_by_character_id")]
    public async ValueTask<PyValue> GetCharacterProgressByCharacterId(ServiceCall call)
    {
        var entries = _seasons;
        if (await StateAsync(call, entries) is { } state)
        {
            var character = call.Session.CharacterId!.Value;
            Observe(call.Session, character, state);
            return state.Progress(character, Now);
        }
        return Progress(call, entries.Length == 1 && Active(entries[0]) && entries[0].SeasonId != MissionSeason.Warpath
            ? entries[0] : null);
    }

    private static PyValue Progress(ServiceCall call, SeasonData? data) => Py.KeyVal(
        ("character_id", call.Session.CharacterId is { } characterId ? new PyLong(characterId) : PyNone.Instance),
        ("season_id", data is null ? PyNone.Instance : new PyInt(data.SeasonId)),
        ("seasonal_points", new PyInt(0)),
        ("max_seasonal_points", new PyInt(data?.MaxSeasonalPoints ?? 1)),
        ("seasonal_goals", new PyDict([])),
        ("next_seasonal_goal", PyNone.Instance),
        ("last_seasonal_goal", PyNone.Instance),
        ("challenges", new PyDict([])));

    [Method("process_client_event")]
    public async ValueTask<PyValue> ProcessClientEvent(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        // Both mission tracks are credited only by committed agent completions.
        if (MissionRunAt(Now) is not null || await StateAsync(call, _seasons) is not null) return PyNone.Instance;
        if (processEvent is not { } callback)
            throw new InvalidOperationException("The season progression provider is missing.");

        await callback(new SeasonClientEvent(
                call.Arg(0),
                call.Kwarg("extra_data") ?? PyNone.Instance,
                call.Kwarg("amount") ?? new PyInt(0)),
            call.Session,
            call.Cancellation);
        return PyNone.Instance;
    }

    [Method("reload_fsd_data")]
    public PyValue ReloadFsdData(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        GameMasterRoles.Require(call.Session, GameMasterRoles.Qa);
        auditReloadFsdData?.Invoke(call.Session, call.Args);
        if (string.IsNullOrWhiteSpace(seasonFile))
            return PyBool.False;
        try
        {
            lock (_reload)
                _seasons = Load(seasonFile);
            return PyBool.True;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            var reason = error is IOException or UnauthorizedAccessException ? "Cannot read the season file." : error.Message;
            Console.Error.WriteLine($"Season reload failed: {error.Message}");
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(reason)));
        }
    }
}
