using Eve.Corporations;
using Eve.Data;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Host;
using Eve.Macho;
using Eve.Marshal;
using Eve.Sde;
using Eve.Services;
using Eve.Services.Core;
using Eve.Skills;
using Eve.Wallet;
using Npgsql;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [PgFact]
    public async Task Community_browser_reads_only_the_public_corporation_and_returns_cached_fitting_rows()
    {
        const long community = 1000282;
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var session = new ClientSession { CharacterId = await rig.CreateCharacterAsync() };
        var fittings = new PgSavedFittingStore(rig.Source, rig.FittingSchema);
        var draft = new FittingDraft(601, "Community fit", "Training", [new FittingItem(2046, 11, 1)]);
        var saved = await fittings.SaveManyAsync(FittingOwnerScope.Corporation, community, [draft], 10, 1);
        Assert.NotNull(saved);
        var id = Assert.Single(saved);
        await fittings.SaveManyAsync(FittingOwnerScope.Corporation, community + 1, [draft], 10, 1);
        var service = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("corpFittingMgr"));
        var cached = Assert.IsType<PyObject>(await service.CallAsync(new ServiceCall
        {
            Session = session, Method = "GetCommunityFittings", Args = [],
        }));
        var args = Assert.IsType<PyTuple>(cached.Args);
        var entry = Assert.Single(Assert.IsType<PyDict>(Assert.IsType<PySubStream>(args.Items[1]).Decoded).Entries);
        Assert.Equal(id, Assert.IsType<PyLong>(entry.Key).Value);
        var row = Assert.IsType<PyDict>(Assert.IsType<PyObject>(entry.Value).Args);
        var fields = row.Entries.ToDictionary(pair => Assert.IsType<PyStr>(pair.Key).Value, pair => pair.Value);
        Assert.Equal(community, Assert.IsType<PyLong>(fields["ownerID"]).Value);
        Assert.Equal(draft.Name, Assert.IsType<PyStr>(fields["name"]).Value);
        Assert.Single(Assert.IsType<PyList>(fields["fitData"]).Items);
    }

    [PgFact]
    public async Task Corporation_fitting_save_uses_current_director_and_title_roles()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var founder = await rig.CreateCharacterAsync();
        var pilot = await rig.CreateCharacterAsync();
        await rig.FundAsync(founder, 3_000_000_000m);
        await rig.SetSkillLevelAsync(founder, 3363, 1);
        var corporations = new CorporationStore(rig.Source, rig.Characters, new PgWalletStore(rig.Source, rig.WalletSchema),
            new WalletTransactions(rig.Source, rig.WalletSchema), new PgSkillStore(rig.Source, rig.SkillsSchema),
            () => rig.NowUnixMs, rig.CorporationsSchema);
        var corp = await corporations.CreateAsync(founder, new("Fitting Test", "FTST", "", "", 0), "fitting-test");
        var invite = await corporations.CreateInvitationAsync(pilot, corp.Id, founder);
        await corporations.RespondWithOutcomeAsync(pilot, invite.ApplicationId, 2, "", "");
        var member = Assert.IsType<Member>(await corporations.MemberAsync(pilot));
        var session = new ClientSession { CharacterId = pilot };
        session.Set("corpid", new PyLong(corp.Id));
        var service = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("corpFittingMgr"));
        Task<PyValue> Save(string name) => service.CallAsync(new ServiceCall
        {
            Session = session, Method = "SaveFitting",
            Args = [new PyLong(corp.Id), Py.KeyVal(("name", new PyStr(name)), ("description", new PyStr("")),
                ("shipTypeID", new PyInt(601)), ("fitData", new PyList([Py.Tuple(new PyInt(2046), new PyInt(11), new PyInt(1))])))],
        }).AsTask();

        await corporations.UpdateTitleAsync(founder, corp.Id, new(1, "Fitting Manager", new RoleMasks(1L << 59)));
        member = await corporations.UpdateMemberAsync(founder, member with { TitleMask = 1 });
        var titleFit = Assert.IsType<PyLong>(await Save("Title fit"));
        member = await corporations.UpdateMemberAsync(founder, member with { Masks = new RoleMasks(CorporationRoles.Director) });
        var directorFit = Assert.IsType<PyLong>(await Save("Director fit"));
        await corporations.UpdateMemberAsync(founder, member with { Masks = new RoleMasks() });
        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => Save("Unprivileged fit"));
        Assert.Equal("CustomNotify", refusal.Error.UserErrorMessage);

        var fittings = new PgSavedFittingStore(rig.Source, rig.FittingSchema);
        Assert.Equal(new[] { titleFit.Value, directorFit.Value },
            (await fittings.ListAsync(FittingOwnerScope.Corporation, corp.Id)).Select(f => f.FittingId));
    }

    [PgFact]
    public async Task Invalid_non_ship_fit_type_returns_its_SDE_name_through_the_registered_host_rpc()
    {
        const long characterId = 140_300_001;
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL");
        Assert.False(string.IsNullOrWhiteSpace(connectionString));
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(connectionString!));
        var sde = new SdeReader(source);
        Assert.NotNull(await sde.BuildAsync());
        var dogma = await DogmaStatic.LoadAsync(sde);
        var schema = "fitwire_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await PgModuleStateStore.MigrateAsync(source, schema);
            var store = new PgSavedFittingStore(source, schema);
            var calls = new FittingMgrCalls(store,
                new FittingHost(dogma, null!, new CharacterSessions()), () => FixedNowMs);
            var service = new CharFittingMgrService(calls);
            Start(
                configure: registry => registry.Register(service),
                sessionOpened: session =>
                {
                    session.CharacterId = characterId;
                    session.Set("charid", new PyInt(characterId));
                });
            var front = await Handshaken(await ConnectAsync());
            var open = Open();
            await front.SendAsync(open);
            _ = await front.ReceiveAsync();

            var fitting = Py.KeyVal(
                ("name", new PyStr("not a ship")),
                ("description", new PyStr("text")),
                ("shipTypeID", new PyInt(2046)),
                ("fitData", new PyList([Py.Tuple(new PyInt(2046), new PyInt(11), new PyInt(1))])));
            var kwargs = Py.Dict(("machoVersion", new PyInt(3396210)));
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
                Packets.CallWithKwargs(open, 1, "charFittingMgr", "SaveFitting",
                    new PyTuple([new PyInt(characterId), fitting]), kwargs))));

            var response = Assert.IsType<Send>(await front.ReceiveAsync());
            var packet = Assert.IsType<MachoPacket>(MachoPacket.Decode(MarshalCodec.Decode(response.Payload)));
            Assert.Equal(MachoMessage.ErrorResponse, packet.Type);
            var responsePayload = Assert.IsType<PyTuple>(packet.Payload);
            var wrapped = Assert.IsType<PyTuple>(responsePayload.Items[2]);
            var userError = Assert.IsType<PyObjectEx>(Assert.IsType<PySubStream>(Assert.Single(wrapped.Items)).Decoded);
            var error = new MachoError(MachoErrorType.WrappedException, userError);
            Assert.Equal("InvalidFittingDataShipNotShip", error.UserErrorMessage);
            var values = ((PyTuple)((PyTuple)userError.Header).Items[1]).Items;
            var arguments = ((PyDict)values[1]).Entries
                .ToDictionary(entry => JsSemantics.StringValue(entry.Key)!, entry => entry.Value);
            Assert.Equal("Damage Control I", JsSemantics.StringValue(arguments["typeName"]));
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
