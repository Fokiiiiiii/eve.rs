using Eve.Characters;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.CharacterInfo;

namespace Eve.Services.CharacterInfo.Tests;

public sealed class PersonalContactRegressionTests
{
    [Fact]
    public async Task AddContact_and_EditContact_save_the_contact_but_skip_notification_when_the_recipient_blocks_the_sender()
    {
        const long sender = 90_000_001;
        const long recipient = 90_000_002;
        var character = new Character(sender, 1, "", 0, 0, 0, 0, 0, 0, 0, null, null, 0, 0,
            0, 0, 0, null, DateTimeOffset.UnixEpoch, null, null);
        var senderData = CharMgrPersonalData.Empty;
        var recipientData = CharMgrPersonalData.Empty with { BlockedSenders = [sender] };
        var sent = new List<int>();
        IService service = new CharMgrService(null!, null!, null!, null!, null!, null!,
            readPersonalData: (id, _) => ValueTask.FromResult<CharMgrPersonalData?>(id == recipient ? recipientData : senderData),
            updatePersonalData: (_, update, _) => ValueTask.FromResult<CharMgrPersonalData?>(senderData = update(senderData)),
            writeContactNotification: (_, _, type, _, _, _) => { sent.Add(type); return ValueTask.CompletedTask; },
            readCharacterById: (id, _) => ValueTask.FromResult<Character?>(character with { Id = id }));
        var session = new ClientSession { CharacterId = sender };
        Task<PyValue> Call(string method, int relationshipId) => service.CallAsync(new ServiceCall
        {
            Method = method,
            Session = session,
            Args = [new PyLong(recipient), new PyInt(relationshipId), PyBool.False, PyBool.True, new PyStr("Contact notice")],
        }).AsTask();

        await Call("AddContact", 5);
        await Call("EditContact", 10);
        Assert.Equal(10, Assert.Single(senderData.Contacts).RelationshipId);
        Assert.Empty(sent);

        recipientData = CharMgrPersonalData.Empty;
        await Call("EditContact", -5);
        Assert.Equal(90, Assert.Single(sent));
    }

    [Fact]
    public async Task CreateLabel_wraps_to_an_unused_bit_and_reports_actual_exhaustion()
    {
        const long characterId = 90_000_001;
        const long highestBit = 1L << 62;
        var character = new Character(characterId, 1, "", 0, 0, 0, 0, 0, 0, 0, null, null, 0, 0,
            0, 0, 0, null, DateTimeOffset.UnixEpoch, null, null);
        var state = CharMgrPersonalData.Empty with
        {
            Labels = new Dictionary<long, CharMgrContactLabel> { [1] = new("First", null), [highestBit] = new("Last", null) },
            NextContactLabelId = highestBit,
        };
        IService service = new CharMgrService(
            characters: null!, homeStations: null!,
            readRecentShipKillmailPage: (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<PyValue>>([]),
            readCharacterDescription: (_, _) => ValueTask.FromResult<string?>(null),
            writeCharacterDescription: (_, _, _) => ValueTask.CompletedTask,
            readCharacterSecurityStatus: (_, _) => ValueTask.FromResult(0d),
            updatePersonalData: (_, update, _) => ValueTask.FromResult<CharMgrPersonalData?>(state = update(state)),
            readCharacterById: (_, _) => ValueTask.FromResult<Character?>(character));
        Task<PyValue> Create() => service.CallAsync(new ServiceCall
        {
            Method = "CreateLabel",
            Session = new ClientSession { CharacterId = characterId },
            Args = [new PyStr("New label"), PyNone.Instance],
        }).AsTask();

        Assert.Equal(new PyInt(2), await Create());
        Assert.Equal("New label", state.Labels[2].Name);
        state = state with
        {
            Labels = Enumerable.Range(0, 63).ToDictionary(bit => 1L << bit, _ => new CharMgrContactLabel("Used", null)),
        };
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(Create);
        Assert.Equal(MachoErrors.UserErrorClass, refused.Error.ClassName);
        var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(refused.Error.Payload).Header);
        Assert.Equal(new PyStr("CustomNotify"), Assert.IsType<PyTuple>(header.Items[1]).Items[0]);
        Assert.Equal(63, state.Labels.Count);
    }
}
