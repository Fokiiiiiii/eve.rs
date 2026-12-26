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
        var requested = Positive(call.Arg(0));
        var characterId = call.Session.CharacterId ?? 0;
        if (requested <= 0 || characterId <= 0 || requested != characterId)
            throw MachoErrors.ThrowUserError("JUMP_TIMER_CHARACTER_INVALID");
        var state = characterId > 0 && readTimers is { } read
            ? await read(characterId, call.Cancellation)
            : null;
        return Py.Tuple(Long(state?.JumpActivation), Long(state?.JumpFatigue), Long(state?.LastUpdated));
    }

    private static long Positive(PyValue value) => value switch
    {
        PyInt number when number.Value > 0 => number.Value,
        PyLong number when number.Value > 0 => number.Value,
        _ => 0,
    };

    private static PyValue Long(long? value) => value is { } ticks ? new PyLong(ticks) : PyNone.Instance;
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
    string? seasonFile = null)
{

    private readonly object _reload = new();
    private volatile SeasonData? _season = string.IsNullOrWhiteSpace(seasonFile) ? null : Load(seasonFile);

    private sealed record SeasonData(int SeasonId, int TemplateId, int Title, int News, long StartTime, long EndTime,
        int MaxActiveChallenges, int MaxSeasonalPoints, string BackgroundNoLogo = "", string NavigationCardPicturePath = "",
        string ContentCardPicturePath = "", bool IsAutoClaimEnabled = false);

    private static readonly System.Text.Json.JsonSerializerOptions SeasonJson = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };

    private static SeasonData Load(string path)
    {
        var data = System.Text.Json.JsonSerializer.Deserialize<SeasonData>(File.ReadAllText(path), SeasonJson);
        if (data is not { SeasonId: > 0, TemplateId: > 0, Title: > 0, News: > 0 })
            throw new InvalidDataException("Season, template, title and news IDs must be positive.");
        if (data.StartTime <= 0 || data.EndTime <= data.StartTime || data.EndTime > DateTime.MaxValue.ToFileTimeUtc())
            throw new InvalidDataException("Expected ordered start_time and end_time in FILETIME ticks.");
        if (data.MaxActiveChallenges < 0 || data.MaxSeasonalPoints <= 0 ||
            data.BackgroundNoLogo is null || data.NavigationCardPicturePath is null || data.ContentCardPicturePath is null)
            throw new InvalidDataException("Invalid season challenge count, point maximum or artwork path.");
        return data;
    }

    private SeasonData? ActiveSeason
    {
        get
        {
            var now = DateTime.UtcNow.ToFileTimeUtc();
            return _season is { } data && data.StartTime <= now && now < data.EndTime ? data : null;
        }
    }

    [Method("get_season_data_for_character")]
    public PyValue GetSeasonDataForCharacter(ServiceCall _) => ActiveSeason is { } data
        ? Py.KeyVal(("season_id", new PyInt(data.SeasonId)), ("template_id", new PyInt(data.TemplateId)),
            ("title", new PyInt(data.Title)), ("news", new PyInt(data.News)),
            ("start_time", new PyLong(data.StartTime)), ("end_time", new PyLong(data.EndTime)),
            ("multiple_season_running", PyBool.False), ("tracked_event_types", new PyList([])),
            ("is_auto_claim_enabled", data.IsAutoClaimEnabled ? PyBool.True : PyBool.False),
            ("background_no_logo", new PyStr(data.BackgroundNoLogo)),
            ("navigation_card_picture_path", new PyStr(data.NavigationCardPicturePath)),
            ("content_card_picture_path", new PyStr(data.ContentCardPicturePath)))
        : PyNone.Instance;


    [Method("select_season")]
    public PyValue SelectSeason(ServiceCall _) => PyNone.Instance;

    [Method("get_season_end_time")]
    public PyValue GetSeasonEndTime(ServiceCall _) => new PyLong(ActiveSeason?.EndTime ?? DateTime.UtcNow.ToFileTimeUtc());

    [Method("get_max_active_challenges")]
    public PyValue GetMaxActiveChallenges(ServiceCall _) => new PyInt(ActiveSeason?.MaxActiveChallenges ?? 0);

    [Method("get_challenge")]
    public PyValue GetChallenge(ServiceCall _) => PyNone.Instance;

    [Method("challenge_is_dormant")]
    public PyValue ChallengeIsDormant(ServiceCall _) => PyBool.True;

    [Method("get_challenge_expiration_date")]
    public PyValue GetChallengeExpirationDate(ServiceCall _) => PyNone.Instance;

    [Method("fill_up_and_return_challenges_for_character")]
    public PyValue FillUpAndReturnChallengesForCharacter(ServiceCall call) => ActiveSeason is { } data ? Progress(call, data) : new PyDict([]);

    [Method("get_loot_table_by_typeID")]
    public PyValue GetLootTableByTypeId(ServiceCall _) => new PyList([]);

    [Method("claim_challenge_rewards")]
    public PyValue ClaimChallengeRewards(ServiceCall _) => PyBool.False;

    [Method("claim_goal_reward")]
    public PyValue ClaimGoalReward(ServiceCall _) => PyBool.False;


    [Method("get_character_progress_by_character_id")]
    public PyValue GetCharacterProgressByCharacterId(ServiceCall call) => Progress(call, ActiveSeason);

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
        if (processEvent is not { } callback)
            throw MachoErrors.ThrowUserError(
                "CustomInfo", ("info", new PyStr("Season progression is unavailable.")));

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
                _season = Load(seasonFile);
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
