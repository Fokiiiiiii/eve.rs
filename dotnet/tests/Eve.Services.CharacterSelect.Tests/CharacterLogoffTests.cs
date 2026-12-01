using Eve.Characters;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Services.CharacterSelect.Tests;

/// <summary>
/// Logging the character off to the selection screen (<c>userSvc.UserLogOffCharacter</c>): the session drops the character
/// without sending a session change, the logoff time is recorded, the character is no longer online, the entry hooks give up their
/// state first, and the connection stays open to select a character again.
/// </summary>
public class CharacterLogoffTests
{
    private static readonly PyValue Doll = new PyDict([new(new PyStr("recorded"), new PyInt(1))]);
    private static readonly PyValue Portrait = new PyDict([new(new PyStr("recorded"), new PyInt(2))]);

    /// <summary>Records what each hook saw: the character, and whether the session still held it when the hook ran.</summary>
    private sealed class LeavingRecorder : ICharacterEntryHook
    {
        public List<(long Character, long? SessionCharacter)> Leaving { get; } = [];

        public ValueTask OnCharacterLeavingAsync(ClientSession session, long characterId, CancellationToken cancellationToken)
        {
            Leaving.Add((characterId, session.CharacterId));
            return ValueTask.CompletedTask;
        }

        public ValueTask OnCharacterEnteredAsync(ClientSession session, long characterId, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    private static async Task<long> CreateAsync(Harness h, ClientSession session, string name)
    {
        var id = await h.CallAsync(session, "CreateCharacterWithDoll",
            new PyStr(name), new PyInt(1), new PyInt(1), new PyInt(1), new PyInt(10), Doll, Portrait, new PyInt(35), PyNone.Instance, PyNone.Instance);
        return ((PyInt)id).Value;
    }

    private static CharacterLogoff LogoffFor(Harness h, IReadOnlyList<ICharacterEntryHook> hooks) =>
        new(h.Characters, h.Online, hooks, () => Harness.ClockUnixMs);

    [PgFact]
    public async Task Logging_off_clears_the_server_session_without_sending_a_session_change()
    {
        await using var h = await Harness.CreateAsync();
        var (session, sink) = await h.LoginAsync("logoff-pilot");
        var id = await CreateAsync(h, session, "Logoff Pilot");
        await h.CallAsync(session, "SelectCharacterID", new PyInt(id));
        string[] roleMasks = ["corprole", "rolesAtAll", "rolesAtHQ", "rolesAtBase", "rolesAtOther"];
        foreach (var roleMask in roleMasks)
            session.Set(roleMask, new PyLong(8));
        var userId = session.UserId;
        Assert.NotNull(session.GetInt("stationid"));
        Assert.NotNull(session.GetInt("solarsystemid2"));
        var observed = new List<(long? CharacterId, long? StationId, IReadOnlyList<string> Names)>();
        session.AttributesChanged += (changed, names) =>
            observed.Add((changed.CharacterId, changed.GetInt("stationid"), names));
        sink.Sent.Clear();

        Assert.True(await LogoffFor(h, []).LogOffAsync(session, CancellationToken.None));

        Assert.Null(session.CharacterId);
        Assert.Null(session.GetInt("stationid"));
        Assert.Null(session.GetInt("solarsystemid2"));
        Assert.Equal(userId, session.UserId);
        Assert.False(h.Online.IsOnline(id));
        Assert.Empty(sink.Sent);
        var change = Assert.Single(observed);
        Assert.Null(change.CharacterId);
        Assert.Null(change.StationId);
        Assert.Contains("charid", change.Names);
        Assert.Contains("solarsystemid2", change.Names);
        Assert.DoesNotContain("userid", change.Names);
        foreach (var roleMask in roleMasks)
            Assert.Equal(new PyLong(0), session.Get(roleMask));
        var saved = await h.Characters.GetAsync(id);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(Harness.ClockUnixMs), saved!.LastLogoffAt);
    }

    [PgFact]
    public async Task The_connection_stays_open_and_the_character_can_be_selected_again()
    {
        await using var h = await Harness.CreateAsync();
        var (session, _) = await h.LoginAsync("again-pilot");
        var id = await CreateAsync(h, session, "Again Pilot");
        await h.CallAsync(session, "SelectCharacterID", new PyInt(id));
        await LogoffFor(h, []).LogOffAsync(session, CancellationToken.None);

        await h.CallAsync(session, "SelectCharacterID", new PyInt(id));

        Assert.Equal(id, session.CharacterId);
        Assert.True(h.Online.IsOnline(id));
    }

    [PgFact]
    public async Task Entry_hooks_see_the_character_still_in_the_session_before_it_is_unbound()
    {
        var recorder = new LeavingRecorder();
        await using var h = await Harness.CreateAsync(entryHooks: [recorder]);
        var (session, _) = await h.LoginAsync("hook-pilot");
        var id = await CreateAsync(h, session, "Hook Pilot");
        await h.CallAsync(session, "SelectCharacterID", new PyInt(id));

        await LogoffFor(h, [recorder]).LogOffAsync(session, CancellationToken.None);

        var leaving = Assert.Single(recorder.Leaving);
        Assert.Equal((id, (long?)id), leaving);
        Assert.Null(session.CharacterId);
    }

    [PgFact]
    public async Task A_session_without_a_character_logs_off_as_done_and_sends_nothing()
    {
        await using var h = await Harness.CreateAsync();
        var (session, sink) = await h.LoginAsync("nobody");

        Assert.True(await LogoffFor(h, []).LogOffAsync(session, CancellationToken.None));

        Assert.Empty(sink.Sent);
    }
}
