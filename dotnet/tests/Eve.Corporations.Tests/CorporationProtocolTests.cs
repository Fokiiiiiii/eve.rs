using System.Numerics;
using Eve.Marshal;
using Eve.Sde;
using Eve.Services;
using Eve.Services.Corporations;

namespace Eve.Corporations.Tests;

public sealed class WarsInfoMgrServiceTests
{
    private const string WarRowsetName = "carbon.common.script.sys.crowset.CRowset";
    private const string CachedMethodCallName = "carbon.common.script.net.objectCaching.CachedMethodCallResult";

    [Eve.Corporations.Tests.PgFact]
    public async Task Owner_lookups_and_public_info_preserve_the_reference_wire_shapes()
    {
        await using var rig = await WarRig.CreateAsync();
        await rig.SetAsync("war", 1001, 1002, attrs: new
        {
            mutual = false,
            openForAllies = true,
            warHQID = 4001L,
            timeDeclared = 1_700_000_000_000L,
            timeStarted = 1_700_000_086_400L,
            reasonStarted = 7,
            reward = 123.5
        });
        var war = Assert.Single(await rig.Relations.ListAsync("war"));
        await rig.SetAsync("war.ally", 1003, war.Id, attrs: new { side = "defender" });

        var service = new Eve.Services.Corporations.WarsInfoMgrService(rig.Relations, () => rig.Now);
        var byOwner = AssertRowset(UnwrapCached(await service.GetWarsByOwnerID(Call("GetWarsByOwnerID", new Eve.Marshal.PyLong(1003)))));
        var row = Assert.IsType<Eve.Marshal.PyPackedRow>(Assert.Single(byOwner.List));
        Assert.Equal(17, row.Values.Count);
        Assert.Equal(war.Id, Number(row.Values[0]));
        Assert.Equal(1001, Number(row.Values[1]));
        Assert.Equal(1002, Number(row.Values[2]));
        Assert.Equal(Eve.Services.Py.FileTimeFromUnixMs(1_700_000_000_000L), Number(row.Values[3]));
        Assert.Equal(Eve.Services.Py.FileTimeFromUnixMs(1_700_000_086_400L), Number(row.Values[7]));
        Assert.Equal(1, Number(row.Values[15]));

        var byOwners = Assert.IsType<Eve.Marshal.PyDict>(await service.GetWarsByOwners(Call(
            "GetWarsByOwners",
            new Eve.Marshal.PyList([new Eve.Marshal.PyLong(1001), new Eve.Marshal.PyLong(1003), new Eve.Marshal.PyLong(9999)]))));
        Assert.Collection(byOwners.Entries, _ => { }, _ => { }, _ => { });
        Assert.Contains(byOwners.Entries, entry => Number(entry.Key) == 1003 && Assert.IsType<Eve.Marshal.PyDict>(entry.Value).Entries.Count == 1);

        var publicInfo = Assert.IsType<Eve.Marshal.PyList>(await service.GetPublicWarInfo(Call(
            "GetPublicWarInfo",
            new Eve.Marshal.PyList([new Eve.Marshal.PyLong(war.Id), new Eve.Marshal.PyLong(long.MaxValue)]))));
        var fields = KeyValFields(Assert.Single(publicInfo.Items));
        Assert.Equal(war.Id, Number(fields["warID"]));
        Assert.Equal(4001, Number(fields["warHQ"]));
        Assert.Single(Assert.IsType<Eve.Marshal.PyDict>(fields["allies"]).Entries);
        Assert.Empty(Assert.IsType<Eve.Marshal.PyList>(await service.GetPublicWarInfo(
            Call("GetPublicWarInfo", new Eve.Marshal.PyList([new Eve.Marshal.PyLong(long.MaxValue)])))).Items);
        Assert.Empty(Assert.IsType<Eve.Marshal.PyList>(await service.GetPublicWarInfo(
            Call("GetPublicWarInfo", new Eve.Marshal.PyList([])))).Items);

        var structureWars = Assert.IsType<Eve.Marshal.PyList>(await service.GetWarsForStructure(Call("GetWarsForStructure", new Eve.Marshal.PyLong(4001))));
        Assert.Equal(war.Id, Number(KeyValFields(Assert.Single(structureWars.Items))["warID"]));
    }

    [Eve.Corporations.Tests.PgFact]
    public async Task Character_selection_wars_are_active_and_grouped_by_corporation_or_alliance_owner()
    {
        await using var rig = await WarRig.CreateAsync();
        const long corporationId = 3101;
        const long allianceId = 3201;
        await rig.SetAsync("war", corporationId, 9101, new
        {
            timeStarted = Eve.Services.Py.FileTimeFromUnixMs(rig.Now - 1_000),
            mutual = true,
        });
        await rig.SetAsync("war", allianceId, 9102, new
        {
            timeStarted = Eve.Services.Py.FileTimeFromUnixMs(rig.Now - 1_000),
        });
        await rig.SetAsync("war", corporationId, 9103, new
        {
            timeStarted = Eve.Services.Py.FileTimeFromUnixMs(rig.Now + 60_000),
        });
        await rig.SetAsync("war", corporationId, 9104, new
        {
            timeStarted = Eve.Services.Py.FileTimeFromUnixMs(rig.Now - 60_000),
            timeFinished = Eve.Services.Py.FileTimeFromUnixMs(rig.Now - 1_000),
        });

        var service = new Eve.Services.Corporations.WarsInfoMgrService(rig.Relations, () => rig.Now);
        Assert.Empty(await service.GetCharacterSelectionWarsAsync([(103L, 9999L, (long?)null)]));
        var rows = await service.GetCharacterSelectionWarsAsync(
        [
            (101L, corporationId, (long?)null),
            (102L, corporationId, allianceId),
        ]);

        Assert.Equal(2, rows.Count);
        var corporationWar = KeyValFields(rows[0]);
        var allianceWar = KeyValFields(rows[1]);
        Assert.IsType<Eve.Marshal.PyInt>(corporationWar["characterID"]);
        Assert.Equal(101, Number(corporationWar["characterID"]));
        Assert.Equal(corporationId, Number(corporationWar["declaredByID"]));
        Assert.Equal(9101, Number(corporationWar["againstID"]));
        Assert.IsType<Eve.Marshal.PyInt>(corporationWar["warID"]);
        Assert.IsType<Eve.Marshal.PyLong>(corporationWar["timeStarted"]);
        Assert.Equal(new Eve.Marshal.PyInt(1), corporationWar["mutual"]);
        Assert.IsType<Eve.Marshal.PyDict>(corporationWar["allies"]);
        Assert.Equal(102, Number(allianceWar["characterID"]));
        Assert.Equal(allianceId, Number(allianceWar["declaredByID"]));
        Assert.Equal(9102, Number(allianceWar["againstID"]));
    }

    [Eve.Corporations.Tests.PgFact]
    public async Task Assistance_lookup_is_public_unless_a_defender_is_requested()
    {
        await using var rig = await WarRig.CreateAsync();
        await rig.SetAsync("war", 1101, 1201, attrs: new { openForAllies = true });
        await rig.SetAsync("war", 1102, 1201, attrs: new { openForAllies = false });
        await rig.SetAsync("war", 1201, 1301, attrs: new { openForAllies = true });
        var service = new Eve.Services.Corporations.WarsInfoMgrService(rig.Relations, () => rig.Now);

        var session = new Eve.Services.ClientSession();
        session.Set("allianceID", new Eve.Marshal.PyLong(1401));
        var bySession = Assert.IsType<Eve.Marshal.PyList>(await service.GetWarsRequiringAssistance(Call("GetWarsRequiringAssistance", session: session)));
        Assert.Equal(new long[] { 1101, 1201 },
            bySession.Items.Select(row => Number(KeyValFields(row)["declaredByID"])).Order());

        var byDefender = Assert.IsType<Eve.Marshal.PyList>(await service.GetWarsRequiringAssistance(Call("GetWarsRequiringAssistance", new Eve.Marshal.PyLong(1201))));
        Assert.Single(byDefender.Items);
        var byAttacker = Assert.IsType<Eve.Marshal.PyList>(await service.GetWarsRequiringAssistance(Call("GetWarsRequiringAssistance", new Eve.Marshal.PyLong(1101))));
        Assert.Empty(byAttacker.Items);
    }

    [Eve.Corporations.Tests.PgFact]
    public async Task Top50_uses_descending_exclusive_cursor_and_structure_rows_sort_by_declaration_time()
    {
        await using var rig = await WarRig.CreateAsync();
        for (var index = 0; index < 51; index++)
        {
            await rig.SetAsync("war", 20000 + index, 30000 + index);
        }
        await rig.SetAsync("war", 41001, 41002, attrs: new { warHQID = 7000L, timeDeclared = 2_000L });
        await rig.SetAsync("war", 42001, 42002, attrs: new { warHQID = 7000L, timeDeclared = 1_000L });

        var service = new Eve.Services.Corporations.WarsInfoMgrService(rig.Relations, () => rig.Now);
        var top50 = AssertRowset(UnwrapCached(await service.GetTop50(Call("GetTop50"))));
        Assert.Equal(50, top50.List.Count);
        var ids = top50.List.Cast<Eve.Marshal.PyPackedRow>().Select(row => Number(row.Values[0])).ToArray();
        Assert.Equal(ids.OrderByDescending(id => id), ids);
        Assert.Equal(17, ((Eve.Marshal.PyPackedRow)top50.List[0]).Values.Count);
        var cursor = ids[0];
        var nextPage = AssertRowset(UnwrapCached(await service.GetTop50(Call("GetTop50", new Eve.Marshal.PyLong(cursor)))));
        Assert.True(Number(((Eve.Marshal.PyPackedRow)nextPage.List[0]).Values[0]) < cursor);

        var structureWars = Assert.IsType<Eve.Marshal.PyList>(await service.GetWarsForStructure(Call("GetWarsForStructure", new Eve.Marshal.PyLong(7000))));
        Assert.Equal(2, structureWars.Items.Count);
        var declaredTimes = structureWars.Items.Select(item => Number(KeyValFields(item)["timeDeclared"])).ToArray();
        Assert.True(declaredTimes[0] > declaredTimes[1]);
    }

    [Eve.Corporations.Tests.PgFact]
    public async Task War_declaration_storage_is_visible_to_wars_info_with_its_bill_and_spoolup()
    {
        await using var corporationRig = await Rig.CreateAsync();
        await using var relationRig = await WarRig.CreateAsync();
        var founder = await corporationRig.CharacterAsync("War Persistence Founder", 200_000_000m);
        var defender = await corporationRig.CharacterAsync("War Persistence Defender");
        var corporation = await corporationRig.Store.CreateAsync(founder,new("War Persistence Works","WPR","","",0.05m),"corp-war-persistence");
        var target = await corporationRig.Store.CreateAsync(defender,new("War Persistence Target","WPT","","",0.05m),"corp-war-persistence-target");
        await corporationRig.Transactions.TransferAndCommitAsync(new Eve.Wallet.WalletAccount(founder),
            new Eve.Wallet.WalletAccount(corporation.Id), 100_000_000m, 10, "War fee funding",
            corporationRig.Now, "war-persistence-funding", "test");
        var declaredAt = Assert.IsType<PyLong>(CorporationWire.Time(corporationRig.Now)).Value;
        var startedAt = declaredAt+864_000_000_000L;
        var created = await corporationRig.Store.CreateWarDeclarationAsync(
            corporation.Id,founder,target.Id,null,declaredAt,startedAt,declaredAt+6_048_000_000_000L,
            4,100_000_000m,1000125,"war-persistence",
            async (connection,transaction,billId,token) =>
            {
                if (await relationRig.Relations.GetAsync("war",corporation.Id,target.Id,connection,transaction,token,forUpdate:true) is not null)
                    throw new Eve.Corporations.CorporationError("WAR_ALREADY_DECLARED");
                var attrs = new
                {
                    declaredByCharacterID=founder,
                    timeDeclared=declaredAt.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    timeStarted=startedAt.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    timeFinished=(string?)null,
                    retracted=(string?)null,
                    retractedBy=(long?)null,
                    billID=billId,
                    mutual=0,
                    fightingLegalNotified=0,
                    openForAllies=0,
                    createdFromWarID=(long?)null,
                    warHQID=(long?)null,
                    warHQ=(long?)null,
                    reasonEnded=0,
                    reasonStarted=0,
                    reward=0
                };
                var change = await relationRig.Relations.SetAsync(connection,transaction,"war",corporation.Id,target.Id,
                    1.0,"declared",attrs,cancellationToken:token);
                return change?.RelationId ?? 0;
            });

        var persisted = await relationRig.Relations.GetAsync("war",corporation.Id,target.Id);
        Assert.Equal(created.WarId,persisted!.Id);
        using var attributes = System.Text.Json.JsonDocument.Parse(persisted.AttrsJson);
        Assert.Equal(created.BillId,attributes.RootElement.GetProperty("billID").GetInt64());
        Assert.Equal(startedAt.ToString(System.Globalization.CultureInfo.InvariantCulture),attributes.RootElement.GetProperty("timeStarted").GetString());
        var wars = new Eve.Services.Corporations.WarsInfoMgrService(relationRig.Relations,() => relationRig.Now);
        var result = AssertRowset(UnwrapCached(await wars.GetWarsByOwnerID(Call("GetWarsByOwnerID",new Eve.Marshal.PyInt(corporation.Id)))));
        var war = Assert.IsType<Eve.Marshal.PyPackedRow>(Assert.Single(result.List));
        Assert.Equal(created.WarId,Number(war.Values[0]));
    }

    [Eve.Corporations.Tests.PgFact]
    public async Task Mutual_war_invites_and_blocking_are_read_from_persisted_relations_after_restart()
    {
        await using var rig = await WarRig.CreateAsync();
        var initial = new Eve.Services.Corporations.MutualWarInviteRuntimeState(
            rig.Source, rig.Relations, null, () => rig.Now, (_, _, _) => Task.FromResult(true));
        var rpc = new MutualWarInviteMgrService(
            initial.ReadPendingInvitesAsync,
            initial.ReadInvitesBlockedAsync,
            initial.SendInviteByPlayerAsync,
            initial.WithdrawInviteByPlayerAsync,
            initial.RespondToInviteByPlayerAsync,
            initial.SetInvitesBlockedByPlayerAsync);
        var sender = new Eve.Services.ClientSession { CharacterId = 101 };
        sender.Set("corpid", new Eve.Marshal.PyLong(1001));
        var recipient = new Eve.Services.ClientSession { CharacterId = 201 };
        recipient.Set("corpid", new Eve.Marshal.PyLong(2001));
        var blocked = new Eve.Services.ClientSession { CharacterId = 202 };
        blocked.Set("corpid", new Eve.Marshal.PyLong(2002));

        Assert.IsType<Eve.Marshal.PyNone>(await rpc.SendInviteByPlayer(Call("SendInviteByPlayer", sender, new Eve.Marshal.PyInt(2001))));
        Assert.IsType<Eve.Marshal.PyNone>(await rpc.SetInvitesBlockedByPlayer(Call("SetInvitesBlockedByPlayer", blocked, Eve.Marshal.PyBool.True)));

        var (_, _, relations) = rig.Reopen();
        var afterRestart = new Eve.Services.Corporations.MutualWarInviteRuntimeState(
            rig.Source, relations, null, () => rig.Now, (_, _, _) => Task.FromResult(true));
        var restartedRpc = new MutualWarInviteMgrService(
            afterRestart.ReadPendingInvitesAsync,
            afterRestart.ReadInvitesBlockedAsync,
            afterRestart.SendInviteByPlayerAsync,
            afterRestart.WithdrawInviteByPlayerAsync,
            afterRestart.RespondToInviteByPlayerAsync,
            afterRestart.SetInvitesBlockedByPlayerAsync);

        var outgoing = Assert.IsType<Eve.Marshal.PyList>(await restartedRpc.GetPendingInvitesForSession(
            Call("GetPendingInvitesForSession", sender)));
        var incoming = Assert.IsType<Eve.Marshal.PyList>(await restartedRpc.GetPendingInvitesForSession(
            Call("GetPendingInvitesForSession", recipient)));
        Assert.Single(outgoing.Items);
        Assert.Single(incoming.Items);
        var invite = Assert.Single(outgoing.Items);
        var fields = KeyValFields(invite);
        Assert.Equal(new Eve.Marshal.PyInt(1001), fields["fromOwnerID"]);
        Assert.Equal(new Eve.Marshal.PyInt(2001), fields["toOwnerID"]);
        Assert.Equal(new Eve.Marshal.PyLong(Eve.Services.Py.FileTimeFromUnixMs(rig.Now)), fields["sentDate"]);
        Assert.Equal(new Eve.Marshal.PyInt(1), await restartedRpc.IsCorpInvitesBlockedPlayer(
            Call("IsCorpInvitesBlockedPlayer", blocked)));

        var expiry = rig.Now + (long)TimeSpan.FromDays(7).TotalMilliseconds;
        var persistedInvite = (await relations.GetAsync("war.mutual_invite", 1001, 2001))!;
        Assert.Equal(expiry, persistedInvite.UntilMs);
        await rig.SetAsync("war.mutual_invite", 1001, 2001,
            new { sentDate = Eve.Services.Py.FileTimeFromUnixMs(rig.Now).ToString(System.Globalization.CultureInfo.InvariantCulture) });
        var expired = new MutualWarInviteRuntimeState(rig.Source, relations, null, () => expiry,
            (_, _, _) => Task.FromResult(true));
        Assert.Empty(await expired.ReadPendingInvitesAsync(2001, default));
        await expired.RespondToInviteByPlayerAsync(Call("RespondToInviteByPlayer", recipient), 1001, 2001, true, default);
        Assert.Null(await relations.GetAsync("war", 1001, 2001));
    }

    [PgFact]
    public async Task War_negotiation_details_are_readable_by_a_party_without_director_roles()
    {
        await using var rig = await Rig.CreateAsync();
        await using var warRig = await WarRig.CreateAsync();
        var store = new Eve.Corporations.WarNegotiationStore(rig.Source, rig.CorporationSchema);
        long negotiationId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var offer = await store.CreateAsync(connection, transaction, 101, 2, 1001, 1002, 1003, 1002,
                100m, 1000, "", 42, Py.FileTimeFromUnixMs(rig.Now));
            negotiationId = offer.Id;
            await transaction.CommitAsync();
        }
        var service = new WarRegistryService(rig.Source, warRig.Relations, store, rig.Transactions, null,
            () => rig.Now, (_, _, _) => Task.FromResult(false));
        var member = new ClientSession { CharacterId = 43 };
        member.Set("corpid", new PyInt(1002));
        var read = Call("GetWarNegotiation", member, new PyLong(negotiationId));
        Assert.Equal(negotiationId, Number(KeyValFields(await service.GetWarNegotiation(read))["warNegotiationID"]));
        Assert.Empty(Assert.IsType<PyList>(await service.GetNegotiations(Call("GetNegotiations", member))).Items);

        member.Set("corpid", new PyInt(1003));
        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => service.GetWarNegotiation(read).AsTask());
        Assert.Equal("CrpAccessDenied", refusal.Error.UserErrorMessage);
    }

    private static Eve.Services.ServiceCall Call(string method, params Eve.Marshal.PyValue[] args) =>
        Call(method, args, new Eve.Services.ClientSession());

    private static Eve.Services.ServiceCall Call(string method, Eve.Services.ClientSession session, params Eve.Marshal.PyValue[] args) =>
        Call(method, args, session);

    private static Eve.Services.ServiceCall Call(string method, Eve.Marshal.PyValue[] args, Eve.Services.ClientSession session) =>
        new() { Method = method, Args = args, Session = session };

    private static Eve.Marshal.PyValue UnwrapCached(Eve.Marshal.PyValue result)
    {
        var wrapper = Assert.IsType<Eve.Marshal.PyObject>(result);
        Assert.Equal(CachedMethodCallName, Assert.IsType<Eve.Marshal.PyStr>(wrapper.Name).Value);
        var args = Assert.IsType<Eve.Marshal.PyTuple>(wrapper.Args);
        return Assert.IsType<Eve.Marshal.PySubStream>(args.Items[1]).Decoded!;
    }

    private static Eve.Marshal.PyObjectEx AssertRowset(Eve.Marshal.PyValue value)
    {
        var rowset = Assert.IsType<Eve.Marshal.PyObjectEx>(value);
        Assert.Equal(Eve.Marshal.ObjectExKind.Ex2, rowset.Kind);
        var header = Assert.IsType<Eve.Marshal.PyTuple>(rowset.Header);
        var classHeader = Assert.IsType<Eve.Marshal.PyTuple>(header.Items[0]);
        Assert.Equal(WarRowsetName, Assert.IsType<Eve.Marshal.PyToken>(classHeader.Items[0]).Value);
        return rowset;
    }

    private static IReadOnlyDictionary<string, Eve.Marshal.PyValue> KeyValFields(Eve.Marshal.PyValue value)
    {
        var keyVal = Assert.IsType<Eve.Marshal.PyObject>(value);
        Assert.Equal("util.KeyVal", Assert.IsType<Eve.Marshal.PyStr>(keyVal.Name).Value);
        var dict = Assert.IsType<Eve.Marshal.PyDict>(keyVal.Args);
        return dict.Entries.ToDictionary(entry => Assert.IsType<Eve.Marshal.PyStr>(entry.Key).Value, entry => entry.Value);
    }

    private static long Number(Eve.Marshal.PyValue value) => value switch
    {
        Eve.Marshal.PyInt integer => integer.Value,
        Eve.Marshal.PyLong integer => integer.Value,
        _ => throw new Xunit.Sdk.XunitException($"Expected a marshal integer but received {value.GetType().Name}.")
    };

    private sealed class WarRig : IAsyncDisposable
    {
        private readonly string[] _schemas;
        private WarRig(Npgsql.NpgsqlDataSource source, string[] schemas, long now)
        {
            Source = source;
            _schemas = schemas;
            Now = now;
            Scheduler = new Eve.Scheduler.DurableScheduler(source, () => Now, new Eve.Scheduler.SchedulerOptions { Concurrency = 1 }, schemas[0]);
            Bus = new Eve.Events.EventBus(source, Scheduler, null, schemas[1]);
            Relations = new Eve.Relations.RelationStore(source, Scheduler, Bus, schemas[2]);
        }

        public Npgsql.NpgsqlDataSource Source { get; }
        public Eve.Scheduler.DurableScheduler Scheduler { get; }
        public Eve.Events.EventBus Bus { get; }
        public Eve.Relations.RelationStore Relations { get; }
        public long Now { get; }

        public static async Task<WarRig> CreateAsync()
        {
            var source = Npgsql.NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(Eve.Corporations.Tests.Rig.Url!));
            var id = Guid.NewGuid().ToString("N")[..12];
            string[] schemas = ["war_sched_" + id, "war_events_" + id, "war_rel_" + id];
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 10000;
            await Eve.Scheduler.DurableScheduler.MigrateAsync(source, schemas[0]);
            await Eve.Events.EventBus.MigrateAsync(source, schemas[1]);
            await Eve.Relations.RelationStore.MigrateAsync(source, schemas[2]);
            return new WarRig(source, schemas, now);
        }

        public async Task SetAsync(string kind, long subject, long obj, object? attrs = null)
        {
            await using var connection = await Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await Relations.SetAsync(connection, transaction, kind, subject, obj, 0, "wars read test", attrs);
            await transaction.CommitAsync();
        }

        public (Eve.Scheduler.DurableScheduler Scheduler, Eve.Events.EventBus Bus, Eve.Relations.RelationStore Relations) Reopen()
        {
            var scheduler = new Eve.Scheduler.DurableScheduler(
                Source, () => Now, new Eve.Scheduler.SchedulerOptions { Concurrency = 1 }, _schemas[0]);
            var bus = new Eve.Events.EventBus(Source, scheduler, null, _schemas[1]);
            return (scheduler, bus, new Eve.Relations.RelationStore(Source, scheduler, bus, _schemas[2]));
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var schema in _schemas)
            {
                await using var command = Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
                await command.ExecuteNonQueryAsync();
            }
            await Source.DisposeAsync();
        }
    }
}

public class CorporationProtocolTests
{
    private const string WarRowsetName = "carbon.common.script.sys.crowset.CRowset";

    private sealed class PacketSink : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    private static ServiceCall Call(ClientSession session,string method,params PyValue[] args) => new() { Session=session,Method=method,Args=args };

    [Fact]
    public void Character_entry_time_survives_repeat_presence_registration()
    {
        var sessions = new CharacterSessions();
        var session = new ClientSession { CharacterId = 1 };
        Assert.Null(session.CharacterEnteredFiletime);
        var before = DateTimeOffset.UtcNow.ToFileTime();
        sessions.Enter(1,session);
        var entered = Assert.IsType<long>(sessions.Of(1)?.CharacterEnteredFiletime);
        Assert.InRange(entered,before,DateTimeOffset.UtcNow.ToFileTime());
        sessions.Enter(1,session);
        Assert.Equal(entered,sessions.Of(1)?.CharacterEnteredFiletime);
        sessions.Leave(1,session);
        Assert.Null(sessions.Of(1));
    }

    [PgFact]
    public async Task Title_rowset_grants_application_notifications_to_an_online_title_holder()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var officer = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var applicant = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var corp = await rig.Store.CreateAsync(founder,new("Title Works","TITLE","","",0m),"titles");
        var join = await rig.Store.ApplyAsync(officer,corp.Id,"");
        await rig.Store.RespondAsync(founder,join,6,"","");
        await rig.Store.RespondAsync(officer,join,2,"","");
        var sink = new PacketSink();
        var sessions = new CharacterSessions();
        var officerSession = new ClientSession(sink) { CharacterId = officer, ClientId = officer };
        officerSession.Set("corpid",new PyInt(corp.Id));
        sessions.Enter(officer,officerSession);
        var registry = new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now,sessions);
        var founderSession = new ClientSession { CharacterId = founder };
        await registry.UpdateTitles(Call(founderSession,"UpdateTitles",TitleUpdateBatch()));
        var title = Assert.Single(await rig.ReopenStore().TitlesAsync(corp.Id),t => t.Id == 1);
        Assert.Equal("Recruitment",title.Name);
        Assert.Equal(CorporationRoles.PersonnelManager,title.Masks.Roles);
        var member = (await rig.Store.MemberAsync(officer))!;
        await rig.Store.UpdateMemberAsync(founder,member with { TitleMask = 1 });
        var submitter = new ClientSession { CharacterId = applicant };
        await registry.InsertApplication(Call(submitter,"InsertApplication",new PyInt(corp.Id),new PyWString("")));
        submitter.RunAfterResponse();
        AssertApplicationNotice(Assert.Single(sink.Packets,p => NotificationName(p) == "OnCorporationApplicationChanged"),
            corp.Id,applicant,0);
    }

    private static PyValue TitleUpdateBatch(bool omitLastValue = false)
    {
        var columns = new[] { "titleID","titleName","roles","grantableRoles","rolesAtHQ","grantableRolesAtHQ",
            "rolesAtBase","grantableRolesAtBase","rolesAtOther","grantableRolesAtOther" };
        var row = new PyList([new PyInt(1),new PyWString("Recruitment"),new PyLong(CorporationRoles.PersonnelManager),
            .. Enumerable.Repeat<PyValue>(new PyLong(0),omitLastValue ? 6 : 7)]);
        var batch = new PyObject(new PyStr("eve.common.script.sys.rowset.Rowset"),Py.Dict(
            ("header",new PyList(columns.Select(s => (PyValue)new PyStr(s)).ToArray())),("lines",new PyList([row]))));
        return MarshalCodec.Decode(MarshalCodec.Encode(batch));
    }

    [Fact]
    public void Title_batch_reads_the_client_rowset_and_rejects_truncated_rows()
    {
        var title = Assert.Single(CorpRegistryService.ParseTitleUpdates(TitleUpdateBatch()));
        Assert.Equal(new CorporationTitle(1,"Recruitment",new RoleMasks(CorporationRoles.PersonnelManager)),title);
        Assert.Equal("CORPORATION_BULK_ARGUMENT_INVALID",Assert.Throws<CorporationError>(
            () => CorpRegistryService.ParseTitleUpdates(TitleUpdateBatch(omitLastValue:true))).Code);
    }

    [PgFact]
    public async Task Corporation_can_revoke_direct_and_accepted_invitations()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var candidate = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var corp = await rig.Store.CreateAsync(founder,new("Offer Works","OFFER","","",0m),"offers");
        var registry = new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now);
        var applicant = new ClientSession { CharacterId = candidate };
        var officer = new ClientSession { CharacterId = founder };
        foreach (var direct in new[] { false,true })
        {
            var id = await rig.Store.ApplyAsync(candidate,corp.Id,"",direct,founder);
            if (!direct) await rig.Store.RespondAsync(founder,id,6,"","");
            await registry.UpdateApplicationOffer(Call(officer,"UpdateApplicationOffer",new PyInt(id),new PyInt(candidate),
                new PyInt(corp.Id),new PyWString(""),new PyInt(4),new PyWString("Revoked")));
            Assert.Empty(Assert.IsType<PyList>(await registry.GetMyOpenInvitations(Call(applicant,"GetMyOpenInvitations"))).Items);
            var archived = Assert.Single(await rig.Store.ApplicationsAsync(corporation:corp.Id,archived:true),a => a.Id == id);
            Assert.Equal(4,archived.Status);
            await Assert.ThrowsAsync<CorporationError>(() => rig.Store.RespondAsync(candidate,id,2,"",""));
        }
    }

    [PgFact]
    public async Task Division_rename_notifies_another_member_once_with_the_committed_change()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var other = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var corp = await rig.Store.CreateAsync(founder,new("Division Works","DIVIS","","",0m),"divisions");
        var application = await rig.Store.ApplyAsync(other,corp.Id,"");
        await rig.Store.RespondAsync(founder,application,6,"","");
        await rig.Store.RespondAsync(other,application,2,"","");
        var sink = new PacketSink();
        var sessions = new CharacterSessions();
        var viewer = new ClientSession(sink) { CharacterId = other,ClientId = other };
        viewer.Set("corpid",new PyInt(corp.Id));
        sessions.Enter(other,viewer);
        var registry = new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now,sessions);
        var editor = new ClientSession { CharacterId = founder };
        var rename = Call(editor,"UpdateDivisionNames",new PyStr("Assembly"));
        await registry.UpdateDivisionNames(rename);
        Assert.Empty(sink.Packets);
        editor.RunAfterResponse();
        var notice = Assert.Single(sink.Packets);
        Assert.Equal("OnCorporationChanged",NotificationName(notice));
        var field = Assert.Single(Assert.IsType<PyDict>(NotificationArgs(notice)[1]).Entries);
        Assert.Equal(new PyBytes(System.Text.Encoding.UTF8.GetBytes("division1")),field.Key);
        Assert.Equal(new PyValue[] { new PyBytes(System.Text.Encoding.UTF8.GetBytes("Division 1")),new PyBytes(System.Text.Encoding.UTF8.GetBytes("Assembly")) },Assert.IsType<PyList>(field.Value).Items);
        await registry.UpdateDivisionNames(rename);
        editor.RunAfterResponse();
        Assert.Single(sink.Packets);
    }

    [PgFact]
    public async Task Wallet_division_rename_announces_the_wallet_division_column()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var corp = await rig.Store.CreateAsync(founder,new("Wallet Names","WNAME","","",0m),"wallet-names");
        var sink = new PacketSink();
        var sessions = new CharacterSessions();
        var viewer = new ClientSession(sink) { CharacterId = founder,ClientId = founder };
        viewer.Set("corpid",new PyInt(corp.Id));
        sessions.Enter(founder,viewer);
        var registry = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now,sessions);
        var editor = new ClientSession { CharacterId = founder };
        // The client sends fourteen slots: seven hangars, the read-only master wallet, then six editable wallet divisions.
        var names = Enumerable.Range(1,14)
            .Select(i => (PyValue)new PyStr(i <= 7 ? $"Division {i}" : i == 8 ? "Master Wallet" : $"Wallet Division {i-7}")).ToArray();
        names[9] = new PyStr("Reactions");
        await registry.CallAsync(Call(editor,"UpdateDivisionNames",names));
        editor.RunAfterResponse();
        // The master wallet label differs from the stored default, so it is announced alongside the renamed division.
        var changes = Assert.IsType<PyDict>(NotificationArgs(Assert.Single(sink.Packets))[1]).Entries;
        var renamed = new PyBytes(System.Text.Encoding.UTF8.GetBytes("walletDivision3"));
        var field = Assert.Single(changes,change => change.Key.Equals(renamed));
        Assert.Equal(new PyBytes(System.Text.Encoding.UTF8.GetBytes("Reactions")),Assert.IsType<PyList>(field.Value).Items[1]);
        var reopened = (await rig.ReopenStore().GetAsync(corp.Id))!;
        Assert.Equal("Reactions",reopened.Settings.GetProperty("divisionNames").GetProperty("10").GetString());
    }

    [PgFact]
    public async Task Accountants_read_the_corporation_share_registers()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var member = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var corp = await rig.Store.CreateAsync(founder,new("Register Works","REGST","","",0m),"share-register");
        var application = await rig.Store.ApplyAsync(member,corp.Id,"");
        await rig.Store.RespondAsync(founder,application,6,"","");
        await rig.Store.RespondAsync(member,application,2,"","");
        var registry = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now);
        var session = new ClientSession { CharacterId = member };
        ValueTask<PyValue> CompanyShares() => registry.CallAsync(Call(session,"GetSharesByShareholder",new PyInt(1)));
        ValueTask<PyValue> Shareholders() => registry.CallAsync(Call(session,"GetShareholders",new PyInt(corp.Id)));

        await Assert.ThrowsAsync<CorporationError>(() => CompanyShares().AsTask());
        await Assert.ThrowsAsync<CorporationError>(() => Shareholders().AsTask());

        foreach (var role in new[] { CorporationRoles.Accountant,CorporationRoles.JuniorAccountant })
        {
            var persisted = (await rig.Store.MemberAsync(member))!;
            await rig.Store.UpdateMemberAsync(founder,persisted with { Masks = new RoleMasks(role) });
            Assert.IsNotType<PyNone>(await CompanyShares());
            Assert.IsNotType<PyNone>(await Shareholders());
            var reopenedRegistry = (IService)new CorpRegistryService(rig.ReopenStore(),rig.Characters,() => rig.Now);
            Assert.IsNotType<PyNone>(await reopenedRegistry.CallAsync(Call(session,"GetSharesByShareholder",new PyInt(1))));
            Assert.IsNotType<PyNone>(await reopenedRegistry.CallAsync(Call(session,"GetShareholders",new PyInt(corp.Id))));
            // Reading the registers does not let an accountant move company shares.
            await Assert.ThrowsAsync<CorporationError>(() => registry.CallAsync(Call(session,"MoveCompanyShares",
                new PyInt(corp.Id),new PyInt(member),new PyInt(1))).AsTask());
        }
    }

    [PgFact]
    public async Task Corporation_detail_and_logo_edits_refresh_members_and_reject_impossible_tax_rates()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var corp = await rig.Store.CreateAsync(founder,new("Detail Works","DETAL","","",0m),"detail-edits");
        var sink = new PacketSink();
        var sessions = new CharacterSessions();
        var viewer = new ClientSession(sink) { CharacterId = founder,ClientId = founder };
        viewer.Set("corpid",new PyInt(corp.Id));
        sessions.Enter(founder,viewer);
        var registry = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now,sessions);
        var editor = new ClientSession { CharacterId = founder };
        string[] Changed(PyValue notice)
        {
            Assert.Equal("OnCorporationChanged",NotificationName(notice));
            return Assert.IsType<PyDict>(NotificationArgs(notice)[1]).Entries
                // Strings in the marshal string table decode as PyStr, the others as PyBytes.
                .Select(entry => entry.Key is PyStr text ? text.Value
                    : System.Text.Encoding.UTF8.GetString(Assert.IsType<PyBytes>(entry.Key).Value.ToArray()))
                .Order(StringComparer.Ordinal).ToArray();
        }
        ValueTask<PyValue> Update(double tax,int recruiting,double loyaltyTax) => registry.CallAsync(Call(editor,
            "UpdateCorporation",new PyStr("About us"),new PyStr(""),Py.Number(tax),new PyInt(recruiting),Py.Number(loyaltyTax)));

        await Update(0.1,0,0.05);
        editor.RunAfterResponse();
        Assert.Equal(["applicationsEnabled","description","isRecruiting","loyaltyPointTaxRate","taxRate"],
            Changed(Assert.Single(sink.Packets)));
        await Update(0.1,0,0.05);
        editor.RunAfterResponse();
        Assert.Single(sink.Packets);

        foreach (var (tax,loyaltyTax) in new[] { (-0.1,0d),(1.5,0d),(0d,-0.1),(0d,1.5) })
        {
            var error = await Assert.ThrowsAsync<CorporationError>(() => Update(tax,0,loyaltyTax).AsTask());
            Assert.Equal("CORPORATION_TAX_RATE_INVALID",error.Code);
        }
        var stored = (await rig.Store.GetAsync(corp.Id))!;
        Assert.Equal((0.1m,0.05m),(stored.TaxRate,stored.LoyaltyPointTaxRate));

        await registry.CallAsync(Call(editor,"UpdateLogo",new PyInt(501),new PyInt(502),new PyInt(503),
            new PyInt(11),new PyInt(12),new PyInt(13),new PyInt(14)));
        editor.RunAfterResponse();
        Assert.Equal(["color1","color2","color3","shape1","shape2","shape3","typeface"],Changed(sink.Packets[^1]));
        Assert.Equal(2,sink.Packets.Count);
        var reopened = (await rig.ReopenStore().GetAsync(corp.Id))!;
        Assert.Equal(("About us",0.1m,0.05m),(reopened.Description,reopened.TaxRate,reopened.LoyaltyPointTaxRate));
        Assert.Equal(501,reopened.Settings.GetProperty("shape1").GetInt64());
    }

    [PgFact]
    public async Task Corporation_creation_rejects_tax_rates_outside_the_client_range()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var invalidRates = new[] { (-0.1m,0m),(1.5m,0m),(0m,-0.1m),(0m,1.5m) };
        var attempt = 0;
        foreach (var (taxRate,loyaltyPointTaxRate) in invalidRates)
        {
            var error = await Assert.ThrowsAsync<CorporationError>(async () =>
            {
                _ = await rig.Store.CreateAsync(founder,
                    new($"Invalid Tax {attempt}",$"IT{attempt}","","",taxRate,loyaltyPointTaxRate),
                    $"invalid-tax-{attempt++}");
            });
            Assert.Equal("CORPORATION_TAX_RATE_INVALID",error.Code);
        }
    }

    [PgFact]
    public async Task Detailed_tracking_uses_character_entry_and_recorded_logoff_times()
    {
        await using var rig = await Rig.CreateAsync();
        var actor = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        await rig.Store.CreateAsync(actor,new("Tracking Works","TRACK","","",0m),"tracking");
        var previous = DateTimeOffset.FromUnixTimeMilliseconds(rig.Now-86_400_000);
        await rig.Characters.SetLastLogoffAsync(actor,previous);
        var sessions = new CharacterSessions();
        var session = new ClientSession { CharacterId = actor };
        sessions.Enter(actor,session);
        var entered = Assert.IsType<long>(session.CharacterEnteredFiletime);
        var registry = new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now,sessions);
        for (var i = 0; i < 2; i++)
        {
            var rows = CheckCRowset(await registry.GetMemberTrackingInfo(Call(session,"GetMemberTrackingInfo")));
            var row = Assert.IsType<PyPackedRow>(Assert.Single(rows.List));
            Assert.Equal(new PyLong(entered),MemberTrackingField(row,"logonDateTime"));
            Assert.Equal(new PyLong(previous.ToFileTime()),MemberTrackingField(row,"logoffDateTime"));
            rig.Now += 3_600_000;
            sessions.Enter(actor,session);
        }
    }
    [PgFact]
    public async Task Detailed_tracking_shows_docked_locations_and_the_current_system_in_space()
    {
        await using var rig = await Rig.CreateAsync();
        var actor = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        await rig.Store.CreateAsync(actor,new("Location Tracking","LOCT","","",0m),"location-tracking");
        var character = (await rig.Characters.GetAsync(actor))!;
        var stationId = character.StationId;
        const long structureId = 1_000_000_000_001;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var ship = await rig.Items.CreateAsync(connection,transaction,
                new Eve.Inventory.NewItem(587,actor,stationId,Eve.Inventory.ItemFlags.Hangar,Singleton:true));
            await rig.Characters.SetShipAsync(connection,transaction,actor,ship);
            await transaction.CommitAsync();
        }

        var sessions = new CharacterSessions();
        var session = new ClientSession { CharacterId = actor };
        var registry = new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now,sessions,rig.Items);
        async Task<PyValue> LocationAsync(string method)
        {
            var response = CheckCRowset(await ((IService)registry).CallAsync(Call(session,method)));
            var row = Assert.IsType<PyPackedRow>(Assert.Single(response.List));
            return MemberTrackingField(row,"locationID");
        }

        Assert.Equal(new PyLong(stationId),await LocationAsync("GetMemberTrackingInfo"));
        sessions.Enter(actor,session);
        session.Set("stationid",new PyLong(stationId));
        Assert.Equal(new PyLong(stationId),await LocationAsync("GetMemberTrackingInfo"));
        session.Set("stationid",PyNone.Instance);
        Assert.Equal(new PyLong(character.SolarSystemId),await LocationAsync("GetMemberTrackingInfo"));
        session.Set("structureid",new PyLong(structureId));
        Assert.Equal(new PyLong(structureId),await LocationAsync("GetMemberTrackingInfo"));
        Assert.Same(PyNone.Instance,await LocationAsync("GetMemberTrackingInfoSimple"));

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Characters.SetStructureAsync(connection,transaction,actor,structureId);
            await transaction.CommitAsync();
        }
        sessions.Leave(actor,session);
        Assert.Equal(new PyLong(structureId),await LocationAsync("GetMemberTrackingInfo"));
    }

    private static PyValue Field(PyValue value,string key) => Assert.IsType<PyDict>(Assert.IsType<PyObject>(value).Args).Entries.Single(e => e.Key == new PyStr(key)).Value;

    private static (IReadOnlyList<PyValue> Header, IReadOnlyList<PyValue> Values) DecodeRow(PyValue value)
    {
        var row = Assert.IsType<PyObjectEx>(MarshalCodec.Decode(MarshalCodec.Encode(value)));
        Assert.Equal(ObjectExKind.Ex2, row.Kind);
        var constructor = Assert.IsType<PyTuple>(row.Header).Items;
        Assert.Equal(2, constructor.Count);
        Assert.Equal(new PyToken("carbon.common.script.sys.row.Row"), Assert.Single(Assert.IsType<PyTuple>(constructor[0]).Items));
        var args = Assert.IsType<PyTuple>(constructor[1]).Items;
        Assert.Equal(2, args.Count);
        var header = Assert.IsType<PyList>(args[0]).Items;
        var values = Assert.IsType<PyList>(args[1]).Items;
        Assert.Equal(header.Count, values.Count);
        return (header, values);
    }

    private static PyValue RowField(PyValue value, string key)
    {
        var (header, values) = DecodeRow(value);
        var index = header.Select((field, index) => (field, index))
            .Single(pair => Eve.Macho.JsSemantics.StringValue(pair.field) == key).index;
        return values[index];
    }

    private static PyObjectEx CheckCRowset(PyValue value)
    {
        var decoded = Assert.IsType<PyObjectEx>(MarshalCodec.Decode(MarshalCodec.Encode(value)));
        Assert.Equal(ObjectExKind.Ex2, decoded.Kind);
        var header = Assert.IsType<PyTuple>(decoded.Header).Items;
        Assert.Equal(new PyToken(WarRowsetName), Assert.Single(Assert.IsType<PyTuple>(header[0]).Items));
        var state = Assert.IsType<PyDict>(header[1]);
        var descriptor = Descriptor.FromHeader(Assert.Single(state.Entries,
            entry => Eve.Macho.JsSemantics.StringValue(entry.Key) == "header").Value);
        Assert.All(decoded.List, row => Assert.Equal(descriptor.Columns.ToArray(), Assert.IsType<PyPackedRow>(row).Descriptor.Columns.ToArray()));
        var original = Assert.IsType<PyObjectEx>(value);
        Assert.Equal(original.List.Count, decoded.List.Count);
        return original;
    }

    private static IReadOnlyList<PyValue> Lines(PyValue rowset) =>
        rowset is PyObjectEx ? CheckCRowset(rowset).List : Assert.IsType<PyList>(Field(rowset, "lines")).Items;

    private static Dictionary<long,PyPackedRow> ShareholderRows(PyValue value)
    {
        var rowset = Assert.IsType<PyObjectEx>(MarshalCodec.Decode(MarshalCodec.Encode(value)));
        var header = Assert.IsType<PyTuple>(rowset.Header).Items;
        Assert.Equal(new PyToken("carbon.common.script.sys.crowset.CIndexedRowset"),
            Assert.Single(Assert.IsType<PyTuple>(header[0]).Items));
        var state = Assert.IsType<PyDict>(header[1]);
        Assert.Equal("shareholderID",Eve.Macho.JsSemantics.StringValue(Assert.Single(state.Entries,
            entry => Eve.Macho.JsSemantics.StringValue(entry.Key) == "idName").Value));
        return rowset.Dict.ToDictionary(entry => Assert.IsType<PyInt>(entry.Key).Value,
            entry => Assert.IsType<PyPackedRow>(entry.Value));
    }

    private static Dictionary<long,long> ShareholderBalances(PyValue value) =>
        ShareholderRows(value).ToDictionary(entry => entry.Key,entry => entry.Value.Values[3] is PyLong wide
            ? wide.Value : Assert.IsType<PyInt>(entry.Value.Values[3]).Value);

    private static IReadOnlyList<PyValue> RowValues(PyValue row) => row switch
    {
        PyList list => list.Items,
        PyPackedRow packed => packed.Values,
        _ => Assert.IsType<PyPackedRow>(MarshalCodec.Decode(MarshalCodec.Encode(row))).Values
    };

    private static PyValue CachedPayload(PyValue value) =>
        Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(Assert.IsType<PyObject>(value).Args).Items[1]).Decoded!;

    [Fact]
    public void Corporation_row_changes_reach_other_corporations_after_the_reply()
    {
        var sessions = new CharacterSessions();
        var memberSink = new PacketSink();
        var observerSink = new PacketSink();
        var member = new ClientSession(memberSink) { CharacterId = 10 };
        var observer = new ClientSession(observerSink) { CharacterId = 11 };
        member.Set("corpid", new PyInt(100));
        observer.Set("corpid", new PyInt(200));
        sessions.Enter(10, member);
        sessions.Enter(11, observer);

        var call = Call(member, "UpdateCorporationAbilities");
        CorporationNotificationAdapter.CorporationChanged(sessions, call, 100, "memberLimit", new PyInt(20), new PyInt(100));
        Assert.Empty(memberSink.Packets);
        Assert.Empty(observerSink.Packets);
        member.RunAfterResponse();
        CorporationNotificationAdapter.CorporationChanged(sessions, 100, "ceoID", new PyInt(10), new PyInt(12));

        foreach (var sink in new[] { memberSink, observerSink })
        {
            Assert.Equal(2, sink.Packets.Count);
            Assert.All(sink.Packets, packet =>
            {
                Assert.Equal("OnCorporationChanged", NotificationName(packet));
                Assert.Equal("clientID", NotificationAddress(packet).IdType);
                Assert.Equal(new PyInt(100), NotificationArgs(packet)[0]);
            });
            var change = Assert.Single(Assert.IsType<PyDict>(NotificationArgs(sink.Packets[0])[1]).Entries);
            Assert.Equal("memberLimit", Eve.Macho.JsSemantics.StringValue(change.Key));
            Assert.Equal(new PyValue[] { new PyInt(20), new PyInt(100) }, Assert.IsType<PyList>(change.Value).Items);
        }

        observerSink.Packets.Clear();
        CorporationNotificationAdapter.CorporationChanged(sessions, call, 100, "restrictCorpMails", new PyInt(0), new PyInt(1));
        member.RunAfterResponse();
        Assert.Empty(observerSink.Packets);
    }

    [Fact]
    public void Corporation_and_alliance_changes_send_positional_arguments_to_the_client()
    {
        const long corp = 101, alliance = 202, character = 303;
        var sink = new PacketSink();
        var session = new ClientSession(sink) { CharacterId = character };
        session.Set("corpid", new PyInt(corp));
        var sessions = new CharacterSessions();
        sessions.Enter(character, session);
        var call = Call(session, "Update");
        CorporationNotificationAdapter.CorporationChanged(sessions, call, corp, "stationID", new PyInt(1), new PyInt(2));
        CorporationNotificationAdapter.TitleChanged(sessions, call, corp, null, new CorporationTitle(4, "Director", new RoleMasks()));
        CorporationNotificationAdapter.RecruitmentAdChanged(sessions, call);
        CorporationNotificationAdapter.WarChanged(sessions, call, corp, alliance,
            Py.KeyVal(("warID", new PyInt(5)), ("billID", new PyInt(6))));
        CorporationNotificationAdapter.AllianceApplicationChanged(sessions, call, alliance, corp, null,
            new AllianceApplication(6, alliance, corp, "", 1, 1, 1, false, null), [character]);
        session.RunAfterResponse();

        PyValue[] Args(string name) => NotificationArgs(Assert.Single(sink.Packets, p => NotificationName(p) == name));
        Assert.Collection(Args("OnCorporationChanged"), id => Assert.Equal(new PyInt(corp), id), change => Assert.IsType<PyDict>(change));
        Assert.Collection(Args("OnTitleChanged"), id => Assert.Equal(new PyInt(corp), id), title => Assert.Equal(new PyInt(4), title),
            change => Assert.IsType<PyDict>(change));
        Assert.Empty(Args("OnCorporationRecruitmentAdChanged"));
        Assert.Collection(Args("OnWarChanged"), war =>
            {
                var fields = Assert.IsType<PyDict>(Assert.IsType<PyObject>(war).Args);
                Assert.Equal(new PyInt(6), fields.Entries.Single(entry => Eve.Macho.JsSemantics.StringValue(entry.Key) == "billID").Value);
            },
            owners => Assert.Equal(new PyValue[] { new PyInt(corp), new PyInt(alliance) }, Assert.IsType<PyList>(PyValue.PythonSetItems(owners)).Items),
            change => Assert.IsType<PyDict>(change));
        Assert.Collection(Args("OnAllianceApplicationChanged"), id => Assert.Equal(new PyInt(alliance), id),
            applicant => Assert.Equal(new PyInt(corp), applicant), change => Assert.IsType<PyDict>(change));
    }

    private static PyValue[] NotificationArgs(PyValue packet)
    {
        var state = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(packet).Args).Items;
        var stream = Assert.IsType<PyBuffer>(Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(state[4]).Items[0]).Items[1]);
        var decoded = Assert.IsType<PyTuple>(MarshalCodec.Decode(stream.Value.ToArray()));
        return Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(decoded.Items[1]).Items[1]).Items.ToArray();
    }

    private static Eve.Macho.MachoAddress NotificationAddress(PyValue packet)
    {
        var envelope = Assert.IsType<PyObject>(packet);
        return Eve.Macho.MachoAddress.Decode(Assert.IsType<PyTuple>(envelope.Args).Items[2]);
    }

    private static string? NotificationName(PyValue packet)
    {
        if (packet is not PyObject { Name: PyStr name, Args: PyTuple args } ||
            !name.Value.EndsWith("Notification",StringComparison.Ordinal)) return null;
        return Eve.Macho.MachoAddress.Decode(args.Items[2]).BroadcastId;
    }

    private static PyPackedRow AssertApplicationNotice(PyValue notice,long corporationId,long applicantId,int status)
    {
        Assert.Equal("OnCorporationApplicationChanged",NotificationName(notice));
        Assert.Equal("clientID",NotificationAddress(notice).IdType);
        var packet = Eve.Macho.MachoPacket.Decode(notice)!;
        var payload = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyTuple>(packet.Payload).Items));
        var inner = Assert.IsType<PyTuple>(MarshalCodec.Decode(Assert.IsType<PyBuffer>(payload.Items[1]).Value));
        var args = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(inner.Items[1]).Items[1]).Items;
        Assert.Equal(4,args.Count);
        var application = Assert.IsType<PyPackedRow>(args[3]);
        Assert.Equal(new PyInt(corporationId),args[0]);
        Assert.Equal(new PyInt(applicantId),args[1]);
        Assert.Equal(application.Values[0],args[2]);
        Assert.Equal(args[0],application.Values[1]);
        Assert.Equal(args[1],application.Values[2]);
        Assert.Equal(new PyInt(status),application.Values[4]);
        return application;
    }

    [PgFact]
    public async Task Direct_invitation_updates_an_open_applications_cache_and_can_be_accepted_or_rejected()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Recruiter");
        var corporation = await rig.Store.CreateAsync(founder,new("Recruitment Lab","RCLAB","","",0m),"found");
        var founderSession = new ClientSession { CharacterId = founder };
        founderSession.Set("charid",new PyInt(founder));
        var sessions = new CharacterSessions();
        var registry = new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now,characterSessions:sessions);

        foreach (var status in new[] { 2, 3 })
        {
            var invitee = await rig.CharacterAsync($"Candidate {status}");
            var sink = new PacketSink();
            var session = new ClientSession(sink) { CharacterId = invitee, ClientId = invitee };
            session.Set("charid",new PyInt(invitee));
            sessions.Enter(invitee,session);
            Assert.Empty(Assert.IsType<PyDict>(await registry.GetMyApplications(Call(session,"GetMyApplications"))).Entries);

            _ = await registry.InsertInvitation(Call(founderSession,"InsertInvitation",new PyInt(invitee)));
            Assert.Empty(sink.Packets);
            founderSession.RunAfterResponse();
            var application = AssertApplicationNotice(Assert.Single(sink.Packets),corporation.Id,invitee,8);
            var applications = Assert.IsType<PyDict>(await registry.GetMyApplications(Call(session,"GetMyApplications")));
            var group = Assert.Single(applications.Entries);
            Assert.Equal(new PyInt(corporation.Id),group.Key);
            Assert.Equal(application.Values[0],Assert.IsType<PyPackedRow>(Assert.Single(Assert.IsType<PyList>(group.Value).Items)).Values[0]);

            sink.Packets.Clear();
            await registry.UpdateApplicationOffer(Call(session,"UpdateApplicationOffer",application.Values[0],new PyInt(invitee),
                new PyInt(corporation.Id),new PyWString(""),new PyInt(status),new PyStr(""),PyNone.Instance));
            Assert.DoesNotContain(sink.Packets,p => NotificationName(p) == "OnCorporationApplicationChanged");
            session.RunAfterResponse();
            var response = AssertApplicationNotice(Assert.Single(sink.Packets,p => NotificationName(p) == "OnCorporationApplicationChanged"),
                corporation.Id,invitee,status);
            Assert.Equal(application.Values[0],response.Values[0]);
            Assert.Empty(Assert.IsType<PyDict>(await registry.GetMyApplications(Call(session,"GetMyApplications"))).Entries);
            Assert.Empty(Assert.IsType<PyList>(await registry.GetMyOpenInvitations(Call(session,"GetMyOpenInvitations"))).Items);
            var history = Assert.IsType<PyList>(await registry.GetMyOldApplications(Call(session,"GetMyOldApplications")));
            Assert.Equal(new PyInt(status),Assert.IsType<PyPackedRow>(Assert.Single(history.Items)).Values[4]);
            Assert.Equal(status,Assert.Single(await rig.ReopenStore().ApplicationsAsync(character:invitee,archived:true)).Status);
            Assert.Equal(status == 2,(await rig.Characters.GetAsync(invitee))!.CorporationId == corporation.Id);
        }
    }

    [PgFact]
    public async Task Submitting_withdrawing_and_rejecting_an_application_notify_both_sides_with_four_arguments()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Test recruiter");
        var applicant = await rig.CharacterAsync("Test applicant");
        var corp = await rig.Store.CreateAsync(founder,new("Test Recruitment","TRCR","","",0m),"test-recruitment");
        var sessions = new CharacterSessions();
        var founderSink = new PacketSink();
        var applicantSink = new PacketSink();
        var founderSession = new ClientSession(founderSink) { CharacterId = founder };
        var applicantSession = new ClientSession(applicantSink) { CharacterId = applicant };
        sessions.Enter(founder,founderSession);
        sessions.Enter(applicant,applicantSession);
        var registry = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now,characterSessions:sessions);

        void AssertAfterReply(ClientSession actor,PyValue applicationId,int status)
        {
            Assert.Empty(applicantSink.Packets);
            Assert.Empty(founderSink.Packets);
            actor.RunAfterResponse();
            foreach (var sink in new[] { applicantSink,founderSink })
            {
                var row = AssertApplicationNotice(Assert.Single(sink.Packets),corp.Id,applicant,status);
                Assert.Equal(applicationId,row.Values[0]);
                sink.Packets.Clear();
            }
        }

        foreach (var (actor,status) in new[] { (applicantSession,7),(founderSession,4) })
        {
            var id = await registry.CallAsync(Call(applicantSession,"InsertApplication",new PyInt(corp.Id),new PyWString("")));
            AssertAfterReply(applicantSession,id,0);
            await registry.CallAsync(Call(actor,"UpdateApplicationOffer",id,new PyInt(applicant),new PyInt(corp.Id),
                new PyWString(""),new PyInt(status),new PyStr(""),PyNone.Instance));
            AssertAfterReply(actor,id,status);
        }
    }

    [PgFact]
    public async Task UpdateMembers_accepts_the_client_role_management_rowset_and_persists_division_access()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Test director");
        var member = await rig.CharacterAsync("Test member");
        var corp = await rig.Store.CreateAsync(founder,new("Test Roles","TROL","","",0m),"test-roles");
        var application = await rig.Store.ApplyAsync(member,corp.Id,"");
        await rig.Store.RespondAsync(founder,application,6,"","");
        await rig.Store.RespondAsync(member,application,2,"","");
        var session = new ClientSession { CharacterId = founder };
        var registry = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now);
        var before = (await rig.Store.MemberAsync(member))!;
        var none = PyNone.Instance;
        var zero = new PyInt(0);
        string[] header = ["characterID","title","divisionID","squadronID","roles","grantableRoles",
            "rolesAtHQ","grantableRolesAtHQ","rolesAtBase","grantableRolesAtBase","rolesAtOther",
            "grantableRolesAtOther","baseID","titleMask"];
        const long divisionOneAccess = 1056768;
        PyValue Rowset(IEnumerable<string> columns,Func<string,PyValue>? text = null)
        {
            text ??= name => new PyStr(name);
            return new PyObject(text("eve.common.script.sys.rowset.Rowset"),new PyDict([
            new(text("header"),new PyList([.. columns.Select(text)])),
            new(text("RowClass"),new PyToken("carbon.common.script.sys.row.Row")),
            new(text("lines"),new PyList([new PyList([
                new PyInt(member),none,none,none,zero,zero,new PyInt(divisionOneAccess),
                zero,zero,zero,zero,zero,none,none
            ])]))]));
        }
        var args = Assert.IsType<PyTuple>(MarshalCodec.Decode(MarshalCodec.Encode(Py.Tuple(Rowset(header)))));
        var decodedRowset = Assert.IsType<PyObject>(Assert.Single(args.Items));
        Assert.IsType<PyBytes>(decodedRowset.Name);
        var state = Assert.IsType<PyDict>(decodedRowset.Args);
        Assert.All(state.Entries,field => Assert.IsType<PyStr>(field.Key));
        Assert.IsType<PyNone>(await registry.CallAsync(Call(session,"UpdateMembers",args.Items.ToArray())));
        var expected = before with { Masks = before.Masks with { AtHq = divisionOneAccess } };
        Assert.Equal(expected,await rig.Store.MemberAsync(member));
        Assert.Equal(expected,await rig.ReopenStore().MemberAsync(member));

        var unicodeArgs = Assert.IsType<PyTuple>(MarshalCodec.Decode(MarshalCodec.Encode(
            Py.Tuple(Rowset(header,name => new PyWString(name))))));
        Assert.IsType<PyNone>(await registry.CallAsync(Call(session,"UpdateMembers",unicodeArgs.Items.ToArray())));

        (header[6],header[8]) = (header[8],header[6]);
        var invalidArgs = Assert.IsType<PyTuple>(MarshalCodec.Decode(MarshalCodec.Encode(Py.Tuple(Rowset(header)))));
        var invalid = await Assert.ThrowsAsync<CorporationError>(() =>
            registry.CallAsync(Call(session,"UpdateMembers",invalidArgs.Items.ToArray())).AsTask());
        Assert.Equal("CORPORATION_BULK_ARGUMENT_INVALID",invalid.Code);
        Assert.Equal(expected,await rig.Store.MemberAsync(member));
    }

    [PgFact]
    public async Task Npc_reseed_repairs_static_fields_without_rewriting_unchanged_or_player_rows()
    {
        await using var rig = await Rig.CreateAsync();
        var sde = new SdeReader(rig.Source);
        var ids = (await sde.ReadAsync("npcCorporations")).Take(2).Select(row => row.Key).ToArray();
        await rig.Store.SeedNpcAsync(sde);
        var npc = (await rig.Store.GetAsync(ids[0]))!;

        async Task<string> Versions(long id)
        {
            await using var command = rig.Source.CreateCommand($"""
                SELECT o.xmin::text || ':' || c.xmin::text FROM {rig.CorporationSchema}.owner_names o
                JOIN {rig.CorporationSchema}.corporations c ON c.id=o.owner_id WHERE c.id=$1
                """);
            command.Parameters.AddWithValue(id);
            return Assert.IsType<string>(await command.ExecuteScalarAsync());
        }

        async Task EditAsync(string sql)
        {
            await using var edit = rig.Source.CreateCommand(sql);
            edit.Parameters.AddWithValue(ids[0]);
            edit.Parameters.AddWithValue(ids[1]);
            await edit.ExecuteNonQueryAsync();
        }
        await EditAsync($"""
            UPDATE {rig.CorporationSchema}.owner_names SET ticker_key='seed-test', is_npc=(owner_id<>$2)
            WHERE owner_id IN ($1,$2)
            """);
        await EditAsync($"""
            UPDATE {rig.CorporationSchema}.corporations SET ticker='seed-test',description='preserved',
                is_npc=(id<>$2),member_limit=CASE WHEN id=$2 THEN 1 ELSE -1 END WHERE id IN ($1,$2)
            """);
        var playerVersions = await Versions(ids[1]);
        rig.Now++;
        await rig.ReopenStore().SeedNpcAsync(sde);
        var refreshed = (await rig.Store.GetAsync(npc.Id))!;
        Assert.Equal(npc.Ticker, refreshed.Ticker);
        Assert.Equal(npc.CreatedMs, refreshed.CreatedMs);
        Assert.Equal("preserved", refreshed.Description);
        Assert.Equal(-1, refreshed.MemberLimit);
        await using var owner = rig.Source.CreateCommand($"SELECT ticker_key FROM {rig.CorporationSchema}.owner_names WHERE owner_id=$1");
        owner.Parameters.AddWithValue(npc.Id);
        Assert.Equal(npc.Ticker.Normalize().Trim().ToLowerInvariant(), await owner.ExecuteScalarAsync());
        Assert.Equal(playerVersions, await Versions(ids[1]));
        var npcVersions = await Versions(npc.Id);
        await rig.Store.SeedNpcAsync(sde);
        Assert.Equal(npcVersions, await Versions(npc.Id));
    }

    [PgFact]
    public async Task Npc_catalog_membership_and_departure_keep_the_character_faction()
    {
        await using var rig = await Rig.CreateAsync();
        var sde = new SdeReader(rig.Source);
        await rig.Store.SeedNpcAsync(sde);
        var npc = (await rig.Store.GetAsync(1000044))!;
        Assert.True(npc.IsNpc);
        Assert.Equal(-1,npc.MemberLimit);
        await rig.Store.SeedNpcAsync(sde); // static refresh is idempotent
        var founder = await rig.CharacterAsync("Founder One");
        var member = await rig.CharacterAsync("Member One");
        Assert.Equal(2,(await rig.Store.MembersAsync(npc.Id)).Count);
        Assert.Equal(new RoleMasks(),(await rig.Store.MemberAsync(founder))!.Masks);
        var corp = await rig.Store.CreateAsync(founder,new("Orbital Works","ORBIT","","",0.05m),"first");
        var app = await rig.Store.ApplyAsync(member,corp.Id,"Join");
        await rig.Store.RespondAsync(founder,app,6,"Join","");
        await rig.Store.RespondAsync(member,app,2,"Join","");
        await rig.Store.LeaveAsync(member,npc.Id);
        Assert.Equal(npc.Id,(await rig.Characters.GetAsync(member))!.CorporationId);
        Assert.Equal(npc.Settings.GetProperty("factionID").GetInt64(),(await rig.Characters.GetAsync(member))!.FactionId);
        Assert.Equal(3,(await rig.Store.EmploymentAsync(member)).Count);
        await Assert.ThrowsAsync<CorporationError>(() => rig.Store.CreateAsync(member,new("Other Works",npc.Ticker,"","",0),"claimed-npc"));
        Assert.Equal(5000000m,(await rig.Wallets.GetAsync(member))!.Isk);
    }

    [PgFact]
    public async Task Public_rows_packed_members_titles_login_and_bind_are_native_client_shapes()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Founder One");
        var corp = await rig.Store.CreateAsync(founder,new("Orbital Works","ORBIT","","",0.05m),"first");
        var session = new ClientSession { SessionId=7 };
        session.Set("charid",new PyInt(founder));
        session.Set("stationid",new PyInt(corp.StationId));
        session.Set("corpid",new PyInt(123)); // canonical database affiliation wins
        var hook = new CorporationLoginHook(rig.Store,rig.Characters);
        await hook.OnCharacterEnteredAsync(session,founder,default);
        Assert.Equal(corp.Id,session.GetInt("corpid"));
        Assert.Equal(new PyLong(CorporationRoles.All),session.Get("corprole"));
        var registry = new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now);
        var row = await registry.GetCorporation(Call(session,"GetCorporation"));
        var (header, line) = DecodeRow(row);
        Assert.Equal(51,header.Count);
        Assert.Equal("corporationID", Eve.Macho.JsSemantics.StringValue(header[0]));
        Assert.Equal(new PyInt(corp.Id),line[0]);
        var memberWire = MarshalCodec.Encode(await registry.GetMember(Call(session,"GetMember",new PyInt(founder))));
        var decoded = MarshalCodec.Decode(memberWire);
        var packed = Assert.IsType<PyPackedRow>(decoded);
        Assert.Equal(20,packed.Descriptor.Columns.Count);
        Assert.Equal("roles",packed.Descriptor.Columns[5].Name);
        Assert.Equal(64,packed.Descriptor.Columns[5].DbType);
        Assert.Equal(new PyInt(1),packed.Values[5]); // Packed numeric decoding normalizes small integers.
        var longLookup = await registry.GetMember(Call(session,"GetMember",new PyLong(founder)));
        Assert.Equal(memberWire, MarshalCodec.Encode(longLookup));
        var outside = await rig.CharacterAsync("Outside Member");
        var outsiderSession = new ClientSession { CharacterId = outside };
        Assert.Same(PyNone.Instance, await registry.GetMember(Call(outsiderSession,"GetMember",new PyLong(founder))));
        var titles = Assert.IsType<PyObjectEx>(MarshalCodec.Decode(MarshalCodec.Encode(await registry.GetTitles(Call(session,"GetTitles")))));
        Assert.Equal(16,titles.Dict.Count);
        var local = Assert.IsType<PyList>(registry.GetLocationalRoles(Call(session,"GetLocationalRoles")));
        Assert.Equal(CorporationRoles.Locational,local.Items.Cast<PyLong>().Aggregate(0L,(mask,item) => mask | item.Value));
        var bound = Assert.IsType<PyTuple>(await registry.MachoBindObject(Call(session,"MachoBindObject",
            new PyInt(corp.Id),Py.Tuple(new PyStr("GetCorporation"),Py.Tuple(),PyNone.Instance))));
        Assert.IsType<PySubStruct>(bound.Items[0]);
        Assert.Equal(MarshalCodec.Encode(row),MarshalCodec.Encode(bound.Items[1]));
        var publicInfo = await new CorpMgrService(rig.Store,rig.Characters).GetPublicInfo(Call(session,"GetPublicInfo",new PyInt(corp.Id)));
        Assert.Equal(new PyInt(1),Field(publicInfo,"memberCount"));
        var history = await new CorporationService(rig.Store,rig.Characters).GetEmploymentRecord(Call(session,"GetEmploymentRecord",new PyInt(founder)));
        Assert.Equal(2,Assert.IsType<PyList>(Field(history,"lines")).Items.Count);
    }

    [PgFact]
    public async Task Get_entry_types_returns_the_cached_v24_metadata_rows()
    {
        await using var rig = await Rig.CreateAsync();
        var service = new Eve.Services.Wallet.AccountService(rig.Wallets, rig.Store, rig.Transactions);
        var session = new ClientSession();
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var cached = Assert.IsType<PyObject>(await service.GetEntryTypes(Call(session, "GetEntryTypes")));
        var after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        Assert.Equal(new PyStr("carbon.common.script.net.objectCaching.CachedMethodCallResult"), cached.Name);
        var args = Assert.IsType<PyTuple>(cached.Args).Items;
        Assert.Equal(3, args.Count);
        var details = Assert.IsType<PyDict>(args[0]);
        var detail = Assert.Single(details.Entries);
        Assert.Equal("versionCheck", Eve.Macho.JsSemantics.StringValue(detail.Key));
        Assert.Equal("run", Eve.Macho.JsSemantics.StringValue(detail.Value));
        var rows = Assert.IsType<PyList>(Assert.IsType<PySubStream>(args[1]).Decoded);
        Assert.Equal(218, rows.Items.Count);
        var version = Assert.IsType<PyList>(args[2]);
        Assert.InRange(Assert.IsType<PyLong>(version.Items[0]).Value,
            Py.FileTimeFromUnixMs(before), Py.FileTimeFromUnixMs(after));
        Assert.Equal(new PyInt(Eve.Services.Checksums.SignedAdler32(MarshalCodec.Encode(rows))),
            version.Items[1]);

        var donation = Assert.IsType<PyObject>(Assert.Single(rows.Items,
            row => row is PyObject item && HasTransactionField(item, "entryTypeID", new PyInt(10))));
        AssertTransactionField(donation, "entryTypeName", new PyStr("Player Donation"));
        AssertTransactionField(donation, "entryTypeNameID", new PyInt(59802));
        AssertTransactionField(donation, "entryJournalMessageID", new PyInt(234508));

        var officeRent = Assert.IsType<PyObject>(Assert.Single(rows.Items,
            row => row is PyObject item && HasTransactionField(item, "entryTypeID", new PyInt(13))));
        AssertTransactionField(officeRent, "entryTypeNameID", new PyInt(59_805));
        AssertTransactionField(officeRent, "entryJournalMessageID", new PyInt(234_512));

        var lpStorePayment = Assert.IsType<PyObject>(Assert.Single(rows.Items,
            row => row is PyObject item && HasTransactionField(item, "entryTypeID", new PyInt(26))));
        AssertTransactionField(lpStorePayment, "entryTypeName", new PyStr("LP Store"));
        AssertTransactionField(lpStorePayment, "entryTypeNameID", new PyInt(59818));
        AssertTransactionField(lpStorePayment, "entryJournalMessageID", new PyInt(234_618));

        foreach (var expected in new (int Id, int NameMessageId, int JournalMessageId)[]
        {
            (63, 59_855, 234_594),
            (67, 59_859, 234_598),
            (73, 59_865, 234_604),
            (82, 59_874, 234_615),
            (92, 59_884, 234_554),
        })
        {
            var row = Assert.IsType<PyObject>(Assert.Single(rows.Items,
                candidate => candidate is PyObject item &&
                    HasTransactionField(item, "entryTypeID", new PyInt(expected.Id))));
            AssertTransactionField(row, "entryTypeNameID", new PyInt(expected.NameMessageId));
            AssertTransactionField(row, "entryJournalMessageID", new PyInt(expected.JournalMessageId));
        }
    }

    [PgFact]
    public async Task Get_transactions_returns_persisted_rows_and_enforces_division_read_access()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Founder One");
        var member = await rig.CharacterAsync("Member One");
        var corp = await rig.Store.CreateAsync(founder, new("Orbital Works", "ORBIT", "", "", 0.05m), "first");
        var application = await rig.Store.ApplyAsync(member, corp.Id, "Join");
        await rig.Store.RespondAsync(founder, application, 6, "Join", "");
        await rig.Store.RespondAsync(member, application, 2, "Join", "");

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Transactions.TransferAsync(connection, transaction, new Eve.Wallet.WalletAccount(founder),
                new Eve.Wallet.WalletAccount(corp.Id, 1006), 123.45m, 10, "Deposit", rig.Now, "deposit", "test");
            await transaction.CommitAsync();
        }

        var service = new Eve.Services.Wallet.AccountService(rig.Wallets, rig.Store, rig.Transactions);
        var session = new ClientSession();
        session.Set("charid", new PyInt(founder));
        session.Set("corpid", new PyInt(corp.Id));
        var date = DateTimeOffset.FromUnixTimeMilliseconds(rig.Now);
        var corporateCall = Call(session, "GetTransactions", new PyInt(1006), new PyInt(date.Year), new PyInt(date.Month), PyBool.True);
        var corporateRows = Assert.IsType<PyList>(await service.GetTransactions(corporateCall));
        var corporateRow = Assert.IsType<PyObject>(Assert.Single(corporateRows.Items));
        AssertTransactionField(corporateRow, "accountKey", new PyInt(1006));
        AssertTransactionField(corporateRow, "entryTypeID", new PyInt(10));
        AssertTransactionField(corporateRow, "ownerID1", new PyLong(founder));
        AssertTransactionField(corporateRow, "ownerID2", new PyLong(corp.Id));
        AssertTransactionField(corporateRow, "amount", new PyReal(123.45));
        AssertTransactionField(corporateRow, "description", new PyStr("Deposit"));
        AssertTransactionField(corporateRow, "currency", new PyInt(1));
        AssertTransactionField(corporateRow, "sortValue", new PyInt(1));
        AssertTransactionField(corporateRow, "transactionDate", new PyLong(date.UtcDateTime.ToFileTimeUtc()));

        var personalCall = Call(session, "GetTransactions", new PyInt(1000), new PyInt(date.Year), new PyInt(date.Month), PyBool.False);
        var personalRows = Assert.IsType<PyList>(await service.GetTransactions(personalCall));
        var personalRow = Assert.IsType<PyObject>(Assert.Single(personalRows.Items, item => item is PyObject row && HasTransactionField(row, "amount", new PyReal(-123.45))));
        AssertTransactionField(personalRow, "accountKey", new PyInt(1000));
        AssertTransactionField(personalRow, "ownerID1", new PyLong(founder));
        AssertTransactionField(personalRow, "ownerID2", new PyLong(corp.Id));
        AssertTransactionField(personalRow, "amount", new PyReal(-123.45));

        session.Set("charid", new PyInt(member));
        await Assert.ThrowsAsync<MachoWrappedException>(async () => await service.GetTransactions(
            Call(session, "GetTransactions", new PyInt(1006), new PyInt(date.Year), new PyInt(date.Month), PyBool.True)));

        var persisted = (await rig.Store.MemberAsync(member))!;
        await rig.Store.UpdateMemberAsync(founder, persisted with { Masks = new RoleMasks(CorporationRoles.WalletTakeRole(1006)) });
        var memberRows = Assert.IsType<PyList>(await service.GetTransactions(
            Call(session, "GetTransactions", new PyInt(1006), new PyInt(date.Year), new PyInt(date.Month), PyBool.True)));
        Assert.Single(memberRows.Items);
    }

    [PgFact]
    public async Task Unfunded_dividend_reports_the_locked_balance_and_does_not_pay_members()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var corp = await rig.Store.CreateAsync(founder, new("Dividend Test", "DIV", "", "", 0m), "dividend-test");
        var account = new Eve.Wallet.WalletAccount(corp.Id);
        await rig.Transactions.TransferAndCommitAsync(new Eve.Wallet.WalletAccount(founder), account,
            25m, 10, "Deposit", rig.Now, "dividend-deposit", "test");
        var before = (await rig.Wallets.GetAsync(founder))!.Isk;
        var service = (IService)new CorpRegistryService(rig.Store, rig.Characters, () => rig.Now);
        var session = new ClientSession { CharacterId = founder };
        var error = await Assert.ThrowsAsync<MachoWrappedException>(async () => await service.CallAsync(
            Call(session, "PayoutDividend", PyBool.False, new PyInt(100))));

        Assert.Equal("NotEnoughMoney", error.Error.UserErrorMessage);
        var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(error.Error.Payload).Header);
        var values = Assert.IsType<PyDict>(Assert.IsType<PyTuple>(header.Items[1]).Items[1]);
        Assert.Contains(values.Entries, e => e.Key.Equals(new PyStr("amount")) && e.Value.Equals(new PyReal(100)));
        Assert.Contains(values.Entries, e => e.Key.Equals(new PyStr("balance")) && e.Value.Equals(new PyReal(25)));
        Assert.Equal(25m, await rig.Transactions.AccountBalanceAsync(account));
        Assert.Equal(before, (await rig.Wallets.GetAsync(founder))!.Isk);
    }

    [PgFact]
    public async Task Dividend_payout_requires_master_wallet_take_role()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Founder One");
        var member = await rig.CharacterAsync("Member One");
        var corp = await rig.Store.CreateAsync(founder, new("Orbital Works", "ORBIT", "", "", 0.05m), "first");
        var application = await rig.Store.ApplyAsync(member, corp.Id, "Join");
        await rig.Store.RespondAsync(founder, application, 6, "Join", "");
        await rig.Store.RespondAsync(member, application, 2, "Join", "");

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Transactions.TransferAsync(connection, transaction, new Eve.Wallet.WalletAccount(founder),
                new Eve.Wallet.WalletAccount(corp.Id, 1000), 1000m, 10, "Deposit", rig.Now, "dividend-deposit", "test");
            await transaction.CommitAsync();
        }

        var service = new CorpRegistryService(rig.Store, rig.Characters, () => rig.Now);
        var session = new ClientSession();
        session.Set("charid", new PyInt(member));
        session.Set("corpid", new PyInt(corp.Id));
        var before = (await rig.Wallets.GetAsync(corp.Id))!.Isk;
        var memberBefore = (await rig.Wallets.GetAsync(member))!.Isk;
        Assert.IsType<PyNone>(await service.PayoutDividend(Call(session, "PayoutDividend", PyBool.False, new PyInt(100))));
        Assert.Equal(before, (await rig.Wallets.GetAsync(corp.Id))!.Isk);
        Assert.Equal(memberBefore, (await rig.Wallets.GetAsync(member))!.Isk);

        var persisted = (await rig.Store.MemberAsync(member))!;
        await rig.Store.UpdateMemberAsync(founder, persisted with { Masks = new RoleMasks(CorporationRoles.WalletTakeRole(1000)) });
        Assert.IsType<PyNone>(await service.PayoutDividend(Call(session, "PayoutDividend", PyBool.False, new PyInt(100))));
        Assert.Equal(before - 100m, (await rig.Wallets.GetAsync(corp.Id))!.Isk);
        Assert.Equal(memberBefore + 50m, (await rig.Wallets.GetAsync(member))!.Isk);
    }

    private static void AssertTransactionField(PyObject row, string name, PyValue expected) =>
        Assert.Contains(Assert.IsType<PyDict>(row.Args).Entries,
            entry => entry.Key.Equals(new PyStr(name)) && entry.Value.Equals(expected));

    private static bool HasTransactionField(PyObject row, string name, PyValue expected) =>
        Assert.IsType<PyDict>(row.Args).Entries.Any(entry =>
            entry.Key.Equals(new PyStr(name)) && entry.Value.Equals(expected));

    [PgFact]
    public async Task Wallet_division_info_lists_persisted_readable_balances()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Founder One");
        var member = await rig.CharacterAsync("Member One");
        var corp = await rig.Store.CreateAsync(founder, new("Orbital Works", "ORBIT", "", "", 0.05m), "first");
        var application = await rig.Store.ApplyAsync(member, corp.Id, "Join");
        await rig.Store.RespondAsync(founder, application, 6, "Join", "");
        await rig.Store.RespondAsync(member, application, 2, "Join", "");

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Transactions.TransferAsync(connection, transaction, new Eve.Wallet.WalletAccount(founder),
                new Eve.Wallet.WalletAccount(corp.Id, 1006), 123.45m, 10, "Deposit", rig.Now, "deposit", "test");
            await transaction.CommitAsync();
        }

        var service = new Eve.Services.Wallet.AccountService(rig.Wallets, rig.Store, rig.Transactions);
        var session = new ClientSession();
        session.Set("charid", new PyInt(founder));
        session.Set("corpid", new PyInt(corp.Id));
        var founderRows = Assert.IsType<PyList>(await service.GetWalletDivisionsInfo(Call(session, "GetWalletDivisionsInfo")));
        Assert.Equal(7, founderRows.Items.Count);
        Assert.Equal(WalletDivisionRow(1006, 123.45), founderRows.Items[6]);

        session.Set("charid", new PyInt(member));
        var memberRows = Assert.IsType<PyList>(await service.GetWalletDivisionsInfo(Call(session, "GetWalletDivisionsInfo")));
        Assert.Empty(memberRows.Items);

        var persisted = (await rig.Store.MemberAsync(member))!;
        await rig.Store.UpdateMemberAsync(founder, persisted with { Masks = new RoleMasks(CorporationRoles.WalletTakeRole(1006)) });
        memberRows = Assert.IsType<PyList>(await service.GetWalletDivisionsInfo(Call(session, "GetWalletDivisionsInfo")));
        Assert.Single(memberRows.Items);
        Assert.Equal(WalletDivisionRow(1006, 123.45), memberRows.Items[0]);
    }

    private static PyValue WalletDivisionRow(int key, double balance) => Py.KeyVal([
        new KeyValuePair<PyValue, PyValue>(new PyStr("key"), new PyInt(key)),
        new KeyValuePair<PyValue, PyValue>(new PyStr("balance"), new PyReal(balance)),
    ]);

    [PgFact]
    public async Task Corporate_balances_use_the_selected_division_and_persisted_read_and_take_roles()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Founder One");
        var member = await rig.CharacterAsync("Member One");
        var corp = await rig.Store.CreateAsync(founder,new("Orbital Works","ORBIT","","",0.05m),"first");
        var app = await rig.Store.ApplyAsync(member,corp.Id,"Join");
        await rig.Store.RespondAsync(founder,app,6,"Join","");
        await rig.Store.RespondAsync(member,app,2,"Join","");
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var tx = await connection.BeginTransactionAsync())
        {
            await rig.Transactions.TransferAsync(connection,tx,new Eve.Wallet.WalletAccount(founder),new Eve.Wallet.WalletAccount(corp.Id,1006),
                123.45m,10,"Deposit",rig.Now,"deposit","test");
            await tx.CommitAsync();
        }
        var service = new Eve.Services.Wallet.AccountService(rig.Wallets,rig.Store,rig.Transactions);
        var session = new ClientSession();
        session.Set("charid",new PyInt(founder));
        Assert.Equal(new PyReal(123.45),await service.GetCashBalance(Call(session,"GetCashBalance",new PyInt(1),new PyInt(1006))));
        Assert.Equal(new PyReal(0),await service.GetCashBalance(Call(session,"GetCashBalance",new PyInt(1),new PyInt(1000))));
        session.Set("charid",new PyInt(member));
        session.Set("corpid",new PyInt(corp.Id));
        session.Set("corprole",new PyLong(CorporationRoles.All)); // cached masks cannot confer authority
        await Assert.ThrowsAsync<MachoWrappedException>(async () => await service.GetCashBalance(Call(session,"GetCashBalance",new PyInt(1),new PyInt(1006))));
        var original = (await rig.Store.MemberAsync(member))!;
        var junior = await rig.Store.UpdateMemberAsync(founder,original with { Masks=new RoleMasks(CorporationRoles.JuniorAccountant) });
        Assert.Equal(new PyReal(123.45),await service.GetCashBalance(new ServiceCall { Session=session,Method="GetCashBalance",Args=[],
            Kwargs=Py.Dict(("isCorpWallet",PyBool.True),("accountKey",new PyInt(1006))) }));
        await Assert.ThrowsAsync<CorporationError>(() => rig.Store.WalletAccountAsync(member,1006,true));
        await rig.Store.UpdateMemberAsync(founder,junior with { Masks=new RoleMasks(CorporationRoles.WalletTakeRole(1006)) });
        Assert.Equal(new Eve.Wallet.WalletAccount(corp.Id,1006),await rig.Store.WalletAccountAsync(member,1006,true));
        Assert.Equal(new PyReal(123.45),await service.GetCashBalance(Call(session,"GetCashBalance",new PyInt(1),new PyStr("cash7"))));
        await Assert.ThrowsAsync<MachoWrappedException>(async () => await service.GetCashBalance(Call(session,"GetCashBalance",new PyInt(1),new PyInt(1000))));
    }

    [PgFact]
    public async Task Archived_application_replays_require_authority_and_do_not_emit_notifications()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Replay Founder");
        var applicant = await rig.CharacterAsync("Replay Applicant");
        var outsider = await rig.CharacterAsync("Replay Outsider");
        var corp = await rig.Store.CreateAsync(founder,new("Replay Works","RPLAY","","",0.05m),"replay");
        var applicationId = await rig.Store.ApplyAsync(applicant,corp.Id,"Join");
        await rig.Store.RespondAsync(founder,applicationId,6,"Join","");
        var sessions = new CharacterSessions();
        var applicantSink = new PacketSink();
        var outsiderSink = new PacketSink();
        var applicantSession = new ClientSession(applicantSink) { SessionId = applicant, CharacterId = applicant };
        var outsiderSession = new ClientSession(outsiderSink) { SessionId = outsider, CharacterId = outsider };
        sessions.Enter(applicant,applicantSession);
        sessions.Enter(outsider,outsiderSession);
        var service = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now,characterSessions:sessions);
        ValueTask<PyValue> Update(ClientSession session,int status,string text = "Join") =>
            service.CallAsync(Call(session,"UpdateApplicationOffer",new PyInt(applicationId),new PyInt(applicant),
                new PyInt(corp.Id),new PyStr(text),new PyInt(status),new PyStr("")));
        Assert.IsType<PyNone>(await Update(applicantSession,2));
        applicantSession.RunAfterResponse();
        Assert.NotEmpty(applicantSink.Packets);
        applicantSink.Packets.Clear();
        var original = Assert.Single(await rig.Store.ApplicationsAsync(corporation:corp.Id,character:applicant,archived:true));
        var member = await rig.Store.MemberAsync(applicant);

        var unauthorized = await Assert.ThrowsAsync<CorporationError>(() => rig.Store.RespondAsync(outsider,applicationId,2,"Join",""));
        Assert.Equal("CORPORATION_ACCESS_DENIED",unauthorized.Code);
        await Assert.ThrowsAsync<CorporationError>(() => rig.Store.RespondAsync(applicant,applicationId,7,"Join",""));
        await Assert.ThrowsAsync<CorporationError>(() => rig.Store.RespondAsync(applicant,applicationId,2,"Changed",""));
        var replay = await rig.Store.RespondWithOutcomeAsync(applicant,applicationId,2,"Join","");
        Assert.False(replay.Changed);
        Assert.Equal(original,replay.Application);
        Assert.IsType<PyNone>(await Update(outsiderSession,2));
        Assert.IsType<PyNone>(await Update(applicantSession,2));
        applicantSession.RunAfterResponse();
        outsiderSession.RunAfterResponse();
        Assert.Empty(applicantSink.Packets);
        Assert.Empty(outsiderSink.Packets);
        Assert.Equal(original,Assert.Single(await rig.Store.ApplicationsAsync(corporation:corp.Id,character:applicant,archived:true)));
        Assert.Equal(member,await rig.Store.MemberAsync(applicant));
        Assert.Equal(corp.Id,applicantSession.GetInt("corpid"));
        Assert.Null(outsiderSession.GetInt("corpid"));
    }

    [PgFact]
    public async Task Corp_registry_membership_rpcs_preserve_application_invitation_and_authority_contracts()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Founder One");
        var applicant = await rig.CharacterAsync("Applicant One");
        var invitee = await rig.CharacterAsync("Invitee One");
        var secondInvitee = await rig.CharacterAsync("Invitee Two");
        var applicantDecliner = await rig.CharacterAsync("Applicant Decliner");
        var corporationDecliner = await rig.CharacterAsync("Corporation Decliner");
        var corp = await rig.Store.CreateAsync(founder,new("Orbital Works","ORBIT","","",0.05m),"first");
        var registry = new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now);
        var service = (IService)registry;
        ClientSession Session(long character)
        {
            var session = new ClientSession();
            session.Set("charid",new PyInt(character));
            return session;
        }
        ValueTask<PyValue> Rpc(ClientSession session,string method,params PyValue[] args) =>
            service.CallAsync(Call(session,method,args));
        PyPackedRow GroupedRow(PyValue result,long owner,long application)
        {
            var grouped = Assert.IsType<PyDict>(result);
            var rows = Assert.IsType<PyList>(grouped.Entries.Single(e => e.Key == new PyInt(owner)).Value);
            return Assert.IsType<PyPackedRow>(rows.Items.Select(row => Assert.IsType<PyPackedRow>(
                MarshalCodec.Decode(MarshalCodec.Encode(row)))).Single(row => row.Values[0] == new PyInt(application)));
        }

        var founderSession = Session(founder);
        var applicantSession = Session(applicant);
        var rejectedApplication = await Assert.ThrowsAsync<CorporationError>(() => Rpc(applicantSession,"InsertApplication",
            new PyInt(corp.Id),new PyStr(new string('x',1001))).AsTask());
        Assert.Equal("CORPORATION_APPLICATION_TEXT_TOO_LONG",rejectedApplication.Code);
        Assert.Empty(await rig.Store.ApplicationsAsync(character:applicant));
        var applicationId = Assert.IsType<PyInt>(await Rpc(applicantSession,"InsertApplication",
            new PyInt(corp.Id),new PyStr("Please consider my application."))).Value;
        var storedApplication = Assert.Single(await rig.Store.ApplicationsAsync(corporation:corp.Id,character:applicant));

        var ownApplications = await Rpc(applicantSession,"GetMyApplications");
        var application = GroupedRow(ownApplications,corp.Id,applicationId);
        Assert.Equal(new[] { "applicationID","corporationID","characterID","applicationText","status","applicationDateTime","deleted","responseText" },
            application.Descriptor.Columns.Select(column => column.Name));
        Assert.Equal(new long[] { 3,3,3,130,3,64,11,130 },application.Descriptor.Columns.Select(column => column.DbType));
        Assert.Equal(new PyInt(applicationId),application.Values[0]);
        Assert.Equal(new PyInt(corp.Id),application.Values[1]);
        Assert.Equal(new PyInt(applicant),application.Values[2]);
        Assert.Equal(new PyWString("Please consider my application."),application.Values[3]);
        var applicationFileTime = Assert.IsType<PyBigUnsigned>(application.Values[5]);
        Assert.Equal(
            new BigInteger(Py.FileTimeFromUnixMs(storedApplication.CreatedMs)),
            new BigInteger(applicationFileTime.Bytes, isUnsigned: true, isBigEndian: false));
        Assert.Equal(new PyInt(0),application.Values[4]);
        Assert.Equal(PyBool.False,application.Values[6]);
        Assert.Equal(PyNone.Instance,application.Values[7]);

        var oversizedUpdate = await Assert.ThrowsAsync<CorporationError>(() => Rpc(founderSession,"UpdateApplicationOffer",
            new PyInt(applicationId),new PyInt(applicant),new PyInt(corp.Id),new PyStr(new string('x',1001)),new PyInt(5),new PyStr("")).AsTask());
        Assert.Equal("CORPORATION_APPLICATION_TEXT_TOO_LONG",oversizedUpdate.Code);
        var oversizedResponse = await Assert.ThrowsAsync<CorporationError>(() => Rpc(founderSession,"UpdateApplicationOffer",
            new PyInt(applicationId),new PyInt(applicant),new PyInt(corp.Id),new PyStr(""),new PyInt(5),new PyStr(new string('x',1001))).AsTask());
        Assert.Equal("CORPORATION_APPLICATION_RESPONSE_TOO_LONG",oversizedResponse.Code);
        Assert.Equal(new PyWString("Please consider my application."),
            GroupedRow(await Rpc(applicantSession,"GetMyApplications"),corp.Id,applicationId).Values[3]);

        var managedApplications = Assert.IsType<PyDict>(await Rpc(founderSession,"GetApplications"));
        Assert.Equal(applicant,Assert.IsType<PyInt>(managedApplications.Entries.Single().Key).Value);
        Assert.Equal(new PyInt(0),GroupedRow(managedApplications,applicant,applicationId).Values[4]);

        Assert.IsType<PyNone>(await Rpc(applicantSession,"UpdateApplicationOffer",
            new PyInt(applicationId),new PyInt(applicant),new PyInt(corp.Id+1),new PyStr("Wrong corporation"),new PyInt(6),new PyStr("")));
        await Assert.ThrowsAsync<CorporationError>(async () => await Rpc(founderSession,"UpdateApplicationOffer",
            new PyInt(applicationId),new PyInt(invitee),new PyInt(corp.Id),new PyStr("Wrong character"),new PyInt(6),new PyStr("")));
        await Assert.ThrowsAsync<CorporationError>(async () => await Rpc(Session(applicant),"UpdateApplicationOffer",
            new PyInt(applicationId),new PyInt(applicant),new PyInt(corp.Id),new PyStr("Forged manager"),new PyInt(6),new PyStr("")));

        Assert.IsType<PyNone>(await Rpc(founderSession,"UpdateApplicationOffer",
            new PyInt(applicationId),new PyInt(applicant),new PyInt(corp.Id),new PyStr("Let's discuss"),new PyInt(5),new PyStr("Please revise.")));
        Assert.Equal(new PyInt(5),GroupedRow(await Rpc(applicantSession,"GetMyApplications"),corp.Id,applicationId).Values[4]);
        Assert.IsType<PyNone>(await Rpc(applicantSession,"UpdateApplicationOffer",
            new PyInt(applicationId),new PyInt(applicant),new PyInt(corp.Id),new PyStr("Revised application"),new PyInt(1),new PyStr("")));
        Assert.IsType<PyNone>(await Rpc(founderSession,"UpdateApplicationOffer",
            new PyInt(applicationId),new PyInt(applicant),new PyInt(corp.Id),new PyStr("Offer"),new PyInt(6),new PyStr("Welcome.")));
        var openOffer = Assert.IsType<PyList>(await Rpc(applicantSession,"GetMyOpenInvitations"));
        Assert.Equal(new PyInt(6),Field(openOffer.Items.Single(),"status"));
        Assert.IsType<PyNone>(await Rpc(applicantSession,"UpdateApplicationOffer",
            new PyInt(applicationId),new PyInt(applicant),new PyInt(corp.Id),new PyStr("Offer accepted"),new PyInt(2),new PyStr("")));
        Assert.Equal(corp.Id,(await rig.Characters.GetAsync(applicant))!.CorporationId);
        Assert.Equal(corp.Id,applicantSession.GetInt("corpid"));
        var unauthorizedApplicationProbe = await Assert.ThrowsAsync<CorporationError>(() => Rpc(applicantSession,"UpdateApplicationOffer",
            new PyInt(long.MaxValue),new PyInt(applicant),new PyInt(corp.Id),new PyStr("Probe"),new PyInt(5),new PyStr("")).AsTask());
        Assert.Equal("CORPORATION_ACCESS_DENIED",unauthorizedApplicationProbe.Code);
        var ownHistory = Assert.IsType<PyList>(await Rpc(applicantSession,"GetMyOldApplications"));
        Assert.Equal(new PyInt(2),Assert.IsType<PyPackedRow>(MarshalCodec.Decode(MarshalCodec.Encode(ownHistory.Items.Single()))).Values[4]);

        var invitationReceipt = Assert.IsType<PyInt>(await Rpc(founderSession,"InsertInvitation",new PyInt(invitee)));
        Assert.True(invitationReceipt.Value > 0);
        var inviteeSession = Session(invitee);
        var inviteeApplications = Assert.IsType<PyDict>(await Rpc(inviteeSession,"GetMyApplications"));
        var invitationApplications = Assert.IsType<PyList>(inviteeApplications.Entries.Single(e => e.Key == new PyInt(corp.Id)).Value);
        var invitationApplication = Assert.IsType<PyPackedRow>(MarshalCodec.Decode(MarshalCodec.Encode(invitationApplications.Items.Single())));
        var invitationApplicationId = Assert.IsType<PyInt>(invitationApplication.Values[0]).Value;
        Assert.NotEqual(invitationReceipt.Value,invitationApplicationId); // InsertInvitation returns the distinct invitationID.
        var invitations = Assert.IsType<PyList>(await Rpc(inviteeSession,"GetMyOpenInvitations"));
        Assert.Equal(new PyInt(invitationApplicationId),Field(invitations.Items.Single(),"invitationID"));
        Assert.Equal(new PyInt(corp.Id),Field(invitations.Items.Single(),"corporationID"));
        Assert.Equal(new PyInt(8),Field(invitations.Items.Single(),"status"));
        Assert.IsType<PyLong>(Field(invitations.Items.Single(),"invitationDateTime"));
        Assert.IsType<PyNone>(await Rpc(inviteeSession,"UpdateApplicationOffer",
            new PyInt(invitationApplicationId),new PyInt(invitee),new PyInt(corp.Id),new PyStr(""),new PyInt(2),new PyStr("")));
        Assert.Equal(corp.Id,(await rig.Characters.GetAsync(invitee))!.CorporationId);
        Assert.Equal(corp.Id,inviteeSession.GetInt("corpid"));
        inviteeSession.Set("corpid",new PyInt(corp.Id));
        await Assert.ThrowsAsync<CorporationError>(async () => await Rpc(inviteeSession,"GetApplications"));
        await Assert.ThrowsAsync<CorporationError>(async () => await Rpc(inviteeSession,"InsertInvitation",new PyInt(applicantDecliner)));

        var secondApplicationId = Assert.IsType<PyInt>(await Rpc(Session(secondInvitee),"InsertApplication",
            new PyInt(corp.Id),new PyStr("Application before invite."))).Value;
        var nextInvitation = await rig.ReopenStore().CreateInvitationAsync(secondInvitee,corp.Id,founder);
        Assert.Equal(invitationReceipt.Value+1,nextInvitation.InvitationId);
        Assert.NotEqual(nextInvitation.InvitationId,nextInvitation.ApplicationId);
        var secondInviteeSession = Session(secondInvitee);
        var secondApps = Assert.IsType<PyDict>(await Rpc(secondInviteeSession,"GetMyApplications"));
        var secondRows = Assert.IsType<PyList>(secondApps.Entries.Single(e => e.Key == new PyInt(corp.Id)).Value);
        Assert.Equal(2,secondRows.Items.Count);
        Assert.Contains(secondRows.Items, row => Assert.IsType<PyInt>(Assert.IsType<PyPackedRow>(MarshalCodec.Decode(MarshalCodec.Encode(row))).Values[0]).Value == secondApplicationId);
        Assert.Contains(secondRows.Items, row => Assert.IsType<PyInt>(Assert.IsType<PyPackedRow>(MarshalCodec.Decode(MarshalCodec.Encode(row))).Values[0]).Value == nextInvitation.ApplicationId);
        var nextOpen = Assert.IsType<PyList>(await Rpc(secondInviteeSession,"GetMyOpenInvitations"));
        var nextApplicationId = Assert.IsType<PyInt>(Field(nextOpen.Items.Single(),"invitationID")).Value;
        Assert.Equal(nextInvitation.ApplicationId,nextApplicationId);
        Assert.Equal(new PyInt(8),Field(nextOpen.Items.Single(),"status"));
        Assert.IsType<PyNone>(await Rpc(secondInviteeSession,"UpdateApplicationOffer",
            new PyInt(nextApplicationId),new PyInt(secondInvitee),new PyInt(corp.Id),new PyStr(""),new PyInt(2),new PyStr("")));
        Assert.Equal(corp.Id,(await rig.Characters.GetAsync(secondInvitee))!.CorporationId);
        Assert.Equal(corp.Id,secondInviteeSession.GetInt("corpid"));

        var declineApplicationId = Assert.IsType<PyInt>(await Rpc(Session(applicantDecliner),"InsertApplication",
            new PyInt(corp.Id),new PyStr("I may withdraw."))).Value;
        Assert.IsType<PyNone>(await Rpc(Session(applicantDecliner),"UpdateApplicationOffer",
            new PyInt(declineApplicationId),new PyInt(applicantDecliner),new PyInt(corp.Id),new PyStr(""),new PyInt(3),new PyStr("")));
        var rejectedApplicationId = Assert.IsType<PyInt>(await Rpc(Session(corporationDecliner),"InsertApplication",
            new PyInt(corp.Id),new PyStr("Please review."))).Value;
        Assert.IsType<PyNone>(await Rpc(founderSession,"UpdateApplicationOffer",
            new PyInt(rejectedApplicationId),new PyInt(corporationDecliner),new PyInt(corp.Id),new PyStr(""),new PyInt(4),new PyStr("No vacancy.")));
        var corpHistory = Assert.IsType<PyList>(await Rpc(founderSession,"GetOldApplications"));
        var oldStatuses = corpHistory.Items.Select(item => Assert.IsType<PyInt>(Assert.IsType<PyPackedRow>(
            MarshalCodec.Decode(MarshalCodec.Encode(item))).Values[4]).Value).Order().ToArray();
        Assert.Equal(new long[] { 2,2,2,3,4,7 },oldStatuses);
    }

    [PgFact]
    public async Task Corporation_migrations_upgrade_invitations_and_medal_awards()
    {
        await using var rig = await Rig.CreateAsync();
        var schema = $"corp_invite_upgrade_{Guid.NewGuid():N}";
        try
        {
            var legacyMigrations = CorporationStore.MigrationSet().Take(3).ToArray();
            var initial = await Eve.Data.Migrations.ApplyAsync(rig.Source,schema,legacyMigrations);
            Assert.Equal(new[] { "001_corporations","002_npc_corporations","003_alliance_governance" },initial);

            await using (var connection = await rig.Source.OpenConnectionAsync())
            {
                async Task Execute(string sql)
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = sql;
                    await command.ExecuteNonQueryAsync();
                }

                await Execute($"INSERT INTO {schema}.owner_names(owner_id,name_key,ticker_key) VALUES (1,'legacy corporation','legacy')");
                await Execute($"""
                    INSERT INTO {schema}.corporations(
                        id,name,ticker,ceo_id,creator_id,station_id,solar_system_id,
                        tax_rate,lp_tax_rate,description,url,member_limit,created_ms)
                    VALUES (1,'Legacy Corporation','LEG',2,2,60003760,30000142,0,0,'','',20,1)
                    """);
                await Execute($"INSERT INTO {schema}.owner_names(owner_id,name_key,ticker_key) VALUES (2,'legacy alliance','la')");
                await Execute($"ALTER TABLE {schema}.alliances ADD COLUMN current_prime_hour smallint NOT NULL DEFAULT 17 CHECK (current_prime_hour BETWEEN 0 AND 23)");
                await Execute($"""
                    INSERT INTO {schema}.alliances(
                        id,name,short_name,description,url,executor_corporation_id,
                        creator_corporation_id,creator_character_id,created_ms,founding_key)
                    VALUES (2,'Legacy Alliance','LA','legacy','',1,1,2,1,'legacy-alliance')
                    """);
                await Execute($"""
                    INSERT INTO {schema}.applications(
                        id,corporation_id,character_id,text,status,created_ms,updated_ms,response,archived)
                    OVERRIDING SYSTEM VALUE
                    VALUES (42,1,2,'',8,1,1,'',false),(99,1,3,'',0,1,1,'',false)
                    """);
                await Execute($"""
                    INSERT INTO {schema}.medals(
                        id,corporation_id,creator_id,title,description,data,created_ms)
                    OVERRIDING SYSTEM VALUE
                    VALUES (7,1,9,'Legacy medal','',jsonb_build_object(),10)
                    """);
                await Execute($"INSERT INTO {schema}.medal_awards(medal_id,character_id,issuer_id,reason,created_ms) VALUES (7,8,9,'legacy',10)");
            }

            var applied = await Eve.Data.Migrations.ApplyAsync(rig.Source,schema,CorporationStore.MigrationSet());
            Assert.Equal(new[] {
                "004_invitation_ids",
                "005_medal_award_occurrences",
                "006_alliance_shares_votes",
                "007_corporation_welcome_mail",
                "008_corporation_recruitment_ads",
                "009_corporation_social",
                "010_corporation_war_bills",
                "011_alliance_registry_state",
                "012_alliance_bill_lifecycle",
                "013_item_locks",
                "014_nullable_contact_label_colors",
                "015_skill_based_member_limits",
                "016_war_negotiations",
                "017_peace_treaties",
                "018_medal_award_visibility",
                "019_character_bills",
                "020_alliance_contact_label_masks",
                "021_corporation_welcome_mail_metadata",
                "022_vote_resolution_details",
                "023_fractional_contact_standings",
                "024_corporation_projects",
                "024_pending_corporation_kicks", "025_freelance_projects", "026_freelance_delivery_item_change",
                "027_member_audit"
            },applied);

            await using var read = await rig.Source.OpenConnectionAsync();
            await using (var backfill = read.CreateCommand())
            {
                backfill.CommandText = $"SELECT invitation_id FROM {schema}.applications WHERE id=42";
                Assert.Equal(42L,(long)(await backfill.ExecuteScalarAsync())!);
            }
            await using (var next = read.CreateCommand())
            {
                next.CommandText = $"SELECT nextval('{schema}.invitation_ids')";
                Assert.Equal(100L,(long)(await next.ExecuteScalarAsync())!);
            }
            await using (var award = read.CreateCommand())
            {
                award.CommandText = $"SELECT status FROM {schema}.medal_awards WHERE medal_id=7 AND character_id=8";
                Assert.Equal(3,(int)(await award.ExecuteScalarAsync())!);
            }
            await using (var medalStatus = read.CreateCommand())
            {
                medalStatus.CommandText = $"SELECT data->>'status' FROM {schema}.medals WHERE id=7";
                Assert.Equal("3",(string)(await medalStatus.ExecuteScalarAsync())!);
            }
            await using (var awardId = read.CreateCommand())
            {
                awardId.CommandText = $"SELECT award_id FROM {schema}.medal_awards WHERE medal_id=7 AND character_id=8";
                Assert.True((long)(await awardId.ExecuteScalarAsync())! > 0);
            }
            await using (var ceoState = read.CreateCommand())
            {
                ceoState.CommandText = $"SELECT ceo_roles_suspended FROM {schema}.corporations WHERE id=1";
                Assert.False((bool)(await ceoState.ExecuteScalarAsync())!);
            }
            await using (var allianceState = read.CreateCommand())
            {
                allianceState.CommandText = $"SELECT current_prime_hour,current_capital_system_id,new_capital_system_id,new_capital_system_valid_after_filetime FROM {schema}.alliances WHERE id=2";
                await using var state = await allianceState.ExecuteReaderAsync();
                Assert.True(await state.ReadAsync());
                Assert.Equal((short)17,state.GetInt16(0));
                Assert.True(state.IsDBNull(1));
                Assert.True(state.IsDBNull(2));
                Assert.Equal(0L,state.GetInt64(3));
            }
        }
        finally
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var drop = connection.CreateCommand();
            drop.CommandText = $"DROP SCHEMA IF EXISTS {schema} CASCADE";
            await drop.ExecuteNonQueryAsync();
        }
    }

[PgFact]
    public async Task Update_corporation_abilities_no_arg_recomputes_member_limit_and_notifies_after_reply()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Member Limit RPC Founder");
        var member = await rig.CharacterAsync("Member Limit RPC Member");
        var corporation = await rig.Store.CreateAsync(founder,new("Member Limit RPC","MLRPC","","",0.05m),"member-limit-rpc");
        var application = await rig.Store.ApplyAsync(member,corporation.Id,"");
        await rig.Store.RespondAsync(founder,application,6,"","");
        await rig.Store.RespondAsync(member,application,2,"","");
        await rig.Store.UpdateSettingsAsync(founder,corporation.Id,"{\"applicationsEnabled\":false}");
        await rig.SetSkillAsync(founder,Rig.CorporationManagementSkillId,5);

        var sessions = new CharacterSessions();
        var founderSink = new PacketSink();
        var founderSession = new ClientSession(founderSink) { SessionId = founder,CharacterId = founder };
        founderSession.Set("corpid",new PyInt(corporation.Id));
        var memberSink = new PacketSink();
        var memberSession = new ClientSession(memberSink) { SessionId = member,CharacterId = member };
        memberSession.Set("corpid",new PyInt(corporation.Id));
        sessions.Enter(founder,founderSession);
        sessions.Enter(member,memberSession);
        var registry = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now,characterSessions:sessions);
        ValueTask<PyValue> Rpc(ClientSession session,string method,params PyValue[] args) =>
            registry.CallAsync(Call(session,method,args));

        Assert.Same(PyBool.True,await Rpc(founderSession,"UpdateCorporationAbilities"));
        Assert.Equal(100,(await rig.Store.GetAsync(corporation.Id))!.MemberLimit);
        Assert.False((await rig.Store.GetAsync(corporation.Id))!.Settings.GetProperty("applicationsEnabled").GetBoolean());
        var corporationRow = await Rpc(founderSession,"GetCorporation");
        Assert.Equal(new PyInt(100),RowField(corporationRow,"memberLimit"));
        Assert.Equal(new PyInt(2),RowField(corporationRow,"memberCount"));
        Assert.Empty(founderSink.Packets);
        Assert.Empty(memberSink.Packets);

        founderSession.RunAfterResponse();
        var founderNotice = Assert.Single(founderSink.Packets,p => NotificationName(p) == "OnCorporationChanged");
        var memberNotice = Assert.Single(memberSink.Packets,p => NotificationName(p) == "OnCorporationChanged");
        Assert.Equal("clientID",NotificationAddress(founderNotice).IdType);
        Assert.Equal("clientID",NotificationAddress(memberNotice).IdType);
        void AssertMemberLimitChange(PyValue packet)
        {
            var payload = NotificationArgs(packet);
            Assert.Equal(2, payload.Length);
            Assert.Equal(new PyInt(corporation.Id),payload[0]);
            var changes = Assert.IsType<PyDict>(payload[1]);
            var change = Assert.Single(changes.Entries);
            Assert.Equal(new PyBytes(System.Text.Encoding.UTF8.GetBytes("memberLimit")),change.Key);
            var pair = Assert.IsType<PyList>(change.Value);
            Assert.Equal(new PyValue[] { new PyInt(20),new PyInt(100) },pair.Items);
        }
        AssertMemberLimitChange(founderNotice);
        AssertMemberLimitChange(memberNotice);

        founderSink.Packets.Clear();
        memberSink.Packets.Clear();
        var denied = await Assert.ThrowsAsync<CorporationError>(() => Rpc(memberSession,"UpdateCorporationAbilities").AsTask());
        Assert.Equal("CORPORATION_ACCESS_DENIED",denied.Code);
        Assert.Equal(100,(await rig.Store.GetAsync(corporation.Id))!.MemberLimit);
        Assert.Empty(founderSink.Packets);
        Assert.Empty(memberSink.Packets);
    }

[PgFact]
    public async Task Corp_member_update_refuses_negative_and_out_of_range_division_and_squadron_values()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Field Range Founder");
        var member = await rig.CharacterAsync("Field Range Member");
        var corp = await rig.Store.CreateAsync(founder,new("Field Range Works","FRW","","",0.05m),"field-range");
        var application = await rig.Store.ApplyAsync(member,corp.Id,"");
        await rig.Store.RespondAsync(founder,application,6,"","");
        await rig.Store.RespondAsync(member,application,2,"","");
        var session = new ClientSession { CharacterId = founder };
        session.Set("corporationID",new PyInt(corp.Id));
        var registry = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now);
        var original = await rig.Store.MemberAsync(member);

        var divisionError = await Assert.ThrowsAsync<CorporationError>(() => registry.CallAsync(
            Call(session,"UpdateMember",new PyInt(member),PyNone.Instance,new PyLong((long)int.MaxValue+1),
                new PyInt(0),PyNone.Instance)).AsTask());
        Assert.Equal("CORPORATION_INTEGER_OUT_OF_RANGE",divisionError.Code);
        var squadronError = await Assert.ThrowsAsync<CorporationError>(() => registry.CallAsync(
            Call(session,"UpdateMember",new PyInt(member),PyNone.Instance,new PyInt(0),
                new PyLong((long)int.MinValue-1),PyNone.Instance)).AsTask());
        Assert.Equal("CORPORATION_INTEGER_OUT_OF_RANGE",squadronError.Code);
        var negativeError = await Assert.ThrowsAsync<CorporationError>(() => registry.CallAsync(
            Call(session,"UpdateMember",new PyInt(member),PyNone.Instance,new PyInt(-1),
                new PyInt(0),PyNone.Instance)).AsTask());
        Assert.Equal("CORPORATION_INVALID_MEMBER_FIELD",negativeError.Code);
        Assert.Equal(original,await rig.Store.MemberAsync(member));
    }

    [PgFact]
    public async Task Corporation_core_and_role_rpcs_preserve_public_fields_and_role_contracts()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Role Founder");
        var member = await rig.CharacterAsync("Role Member");
        var kickCandidate = await rig.CharacterAsync("Role Kick Candidate");
        var corp = await rig.Store.CreateAsync(founder,new("Role Works","ROLE","","",0.05m),"roles");
        var application = await rig.Store.ApplyAsync(member,corp.Id,"");
        await rig.Store.RespondAsync(founder,application,6,"","");
        await rig.Store.RespondAsync(member,application,2,"","");
        var kickApplication = await rig.Store.ApplyAsync(kickCandidate,corp.Id,"");
        await rig.Store.RespondAsync(founder,kickApplication,6,"","");
        await rig.Store.RespondAsync(kickCandidate,kickApplication,2,"","");
        var registry = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now);
        var manager = (IService)new CorpMgrService(rig.Store,rig.Characters);
        var founderSession = new ClientSession();
        founderSession.CharacterId = founder;
        founderSession.Set("corporationID",new PyInt(corp.Id));
        var memberSession = new ClientSession();
        memberSession.CharacterId = member;
        memberSession.Set("corpid",new PyInt(corp.Id));
        ValueTask<PyValue> CorpRpc(string method,params PyValue[] args) => registry.CallAsync(Call(founderSession,method,args));
        ValueTask<PyValue> ManagerRpc(string method,params PyValue[] args) => manager.CallAsync(Call(founderSession,method,args));
        Assert.Equal(new PyInt(1),await CorpRpc("CanBeKickedOut",new PyInt(member)));
        Assert.Equal(new PyInt(1),await CorpRpc("CanBeKickedOut",new PyInt(kickCandidate)));
        Assert.Equal(new PyInt(0),await registry.CallAsync(Call(memberSession,"CanBeKickedOut",new PyInt(kickCandidate))));
        Assert.Equal(new PyInt(1),await registry.CallAsync(Call(memberSession,"CanBeKickedOut",new PyInt(member))));
        var memberTracking = CheckCRowset(await registry.CallAsync(Call(memberSession,"GetMemberTrackingInfoSimple")));
        Assert.Equal(3,memberTracking.List.Count);
        Assert.All(memberTracking.List, entry =>
        {
            var row = Assert.IsType<PyPackedRow>(entry);
            foreach (var column in new[] { "logonDateTime", "logoffDateTime", "locationID", "shipTypeID", "factionID",
                         "rolesAtHQ", "grantableRolesAtHQ", "rolesAtBase", "grantableRolesAtBase", "rolesAtOther", "grantableRolesAtOther" })
                Assert.Same(PyNone.Instance, MemberTrackingField(row,column));
        });
        async Task<PyPackedRow> MemberRow() => Assert.IsType<PyPackedRow>(MarshalCodec.Decode(MarshalCodec.Encode(
            await ((IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now)).CallAsync(Call(memberSession,"GetMember",new PyInt(member))))));

        var bulkMemberIds = new PyList(Enumerable.Range(1, 500).Select(id => (PyValue)new PyInt(id))
            .Append(new PyInt(member)).ToArray());
        var bulkMemberRows = Assert.IsType<PyList>(await CorpRpc("GetMembersByIds", bulkMemberIds));
        var bulkMemberRow = Assert.IsType<PyPackedRow>(MarshalCodec.Decode(MarshalCodec.Encode(
            Assert.Single(bulkMemberRows.Items))));
        Assert.Equal((await MemberRow()).Values, bulkMemberRow.Values);
        Assert.Empty(Assert.IsType<PyList>(await CorpRpc("GetMembersByIds",new PyStr("not-a-list"))).Items);
        var malformedActions = await Assert.ThrowsAsync<CorporationError>(async () =>
            await CorpRpc("ExecuteActions",new PyList([new PyInt(member)]),new PyStr("not-a-list")));
        Assert.Equal("CORPORATION_BULK_ARGUMENT_INVALID",malformedActions.Code);
        var tooManyMemberUpdates = new PyList(Enumerable.Range(0, 501).Select(_ => (PyValue)new PyList([])).ToArray());
        var updateLimitError = await Assert.ThrowsAsync<CorporationError>(async () => await CorpRpc("UpdateMembers", tooManyMemberUpdates));
        Assert.Equal("CORPORATION_ACCESS_DENIED", updateLimitError.Code);
        var oversizedActionTargets = new PyList(Enumerable.Range(1, 501).Select(id => (PyValue)new PyInt(id)).ToArray());
        var actionTargetLimitError = await Assert.ThrowsAsync<CorporationError>(async () =>
            await CorpRpc("ExecuteActions", oversizedActionTargets, new PyList([])));
        Assert.Equal("CORPORATION_ACCESS_DENIED", actionTargetLimitError.Code);
        var oversizedActions = new PyList(Enumerable.Range(0, 501).Select(_ => (PyValue)new PyList([])).ToArray());
        var actionLimitError = await Assert.ThrowsAsync<CorporationError>(async () =>
            await CorpRpc("ExecuteActions", new PyList([new PyInt(member)]), oversizedActions));
        Assert.Equal("CORPORATION_ACCESS_DENIED", actionLimitError.Code);
        var oversizedMemberQuery = new PyList(Enumerable.Range(0, 101).Select(_ => (PyValue)new PyList([])).ToArray());
        Assert.Empty(Assert.IsType<PyList>(await CorpRpc("GetMemberIDsByQuery", oversizedMemberQuery)).Items);
        var longMemberQuery = new PyList([new PyList([new PyStr("characterID"), new PyInt(9), new PyStr(new string('x', 257))])]);
        Assert.IsType<PyList>(await CorpRpc("GetMemberIDsByQuery", longMemberQuery));
        var duplicateMemberUpdates = new PyList([
            new PyList([new PyInt(member)]), new PyList([new PyInt(member)])
        ]);
        var duplicateUpdateError = await Assert.ThrowsAsync<CorporationError>(async () => await CorpRpc("UpdateMembers", duplicateMemberUpdates));
        Assert.Equal("CORPORATION_ACCESS_DENIED", duplicateUpdateError.Code);

        var emptyKick = Assert.IsType<PyDict>(await CorpRpc("KickOutMembers",new PyList([])));
        Assert.Empty(Assert.IsType<PyList>(emptyKick.Entries.Single(e => e.Key == new PyStr("kicked")).Value).Items);
        Assert.Empty(Assert.IsType<PyList>(emptyKick.Entries.Single(e => e.Key == new PyStr("notKicked")).Value).Items);
        Assert.IsType<PyNone>(await ManagerRpc("GetCorporationIDForCharacter",new PyLong(long.MaxValue)));
        Assert.IsType<PyNone>(await CorpRpc("UpdateCorporation",new PyStr("Updated description"),new PyStr("https://corp.example"),
            Py.Number(0.12),new PyInt(1),Py.Number(0.03)));
        var publicInfo = await ManagerRpc("GetPublicInfo",new PyInt(corp.Id));
        Assert.Equal(new PyStr("Updated description"),Field(publicInfo,"description"));
        Assert.Equal(new PyStr("https://corp.example"),Field(publicInfo,"url"));
        Assert.Equal(Py.Number(0.12),Field(publicInfo,"taxRate"));
        Assert.Equal(new PyInt(1),Field(publicInfo,"applicationsEnabled"));
        Assert.Equal(new PyInt(1),Field(publicInfo,"isRecruiting"));
        Assert.IsType<PyNone>(await CorpRpc("UpdateLogo",new PyInt(501),new PyInt(502),new PyInt(503),
            new PyInt(11),new PyInt(12),new PyInt(13),new PyInt(14)));
        var afterLogo = await rig.Store.GetAsync(corp.Id);
        Assert.Equal(501,afterLogo!.Settings.GetProperty("shape1").GetInt32());
        Assert.IsType<PyNone>(await CorpRpc("UpdateDivisionNames",new PyStr("Ship Hangar")));
        var afterDivisions = await rig.Store.GetAsync(corp.Id);
        Assert.Equal("Ship Hangar",afterDivisions!.Settings.GetProperty("divisionNames").GetProperty("1").GetString());
        Assert.Same(PyBool.True,await CorpRpc("UpdateCorporationAbilities"));
        publicInfo = await ManagerRpc("GetPublicInfo",new PyInt(corp.Id));
        Assert.Equal(new PyInt(1),Field(publicInfo,"applicationsEnabled"));
        Assert.Equal(new PyInt(1),Field(publicInfo,"isRecruiting"));
        Assert.Equal(PyBool.True,await CorpRpc("SetAccountKey",new PyStr("cash2")));
        Assert.Equal(1001,(await rig.Store.MemberAsync(founder))!.AccountKey);
        Assert.Equal(1001,founderSession.GetInt("corpAccountKey"));

        var memberUpdate = new PyValue[] { new PyInt(member),new PyStr("Quartermaster"),new PyInt(7),new PyInt(8),
            new PyLong(CorporationRoles.PersonnelManager) };
        Assert.IsType<PyNone>(await CorpRpc("UpdateMember",memberUpdate));
        var updated = await MemberRow();
        Assert.Equal(new PyInt(7),updated.Values[2]);
        Assert.Equal(new PyInt(8),updated.Values[3]);
        Assert.Equal(new PyWString("Quartermaster"),updated.Values[4]);
        Assert.Equal(new PyInt(CorporationRoles.PersonnelManager),updated.Values[5]);
        var activeLeave = Assert.IsType<PyTuple>(await registry.CallAsync(Call(memberSession,"CanLeaveCurrentCorporation")));
        Assert.Equal(new PyInt(0),activeLeave.Items[0]);
        Assert.Equal(new PyStr("general roles"),Assert.Single(Assert.IsType<PyDict>(activeLeave.Items[2]).Entries).Value);
        Assert.Equal(new PyInt(0),await CorpRpc("CanBeKickedOut",new PyInt(member)));

        var removeRoles = new PyValue[] { new PyInt(member),PyNone.Instance,PyNone.Instance,PyNone.Instance,new PyLong(0) };
        Assert.IsType<PyNone>(await CorpRpc("UpdateMember",removeRoles));
        Assert.True((await rig.Store.MemberAsync(member))!.StasisUntilMs > rig.Now);
        Assert.Equal(new PyInt(1),Assert.IsType<PyTuple>(await registry.CallAsync(Call(memberSession,"CanLeaveCurrentCorporation"))).Items[0]);
        Assert.Equal(new PyInt(1),await registry.CallAsync(Call(memberSession,"CanBeKickedOut",new PyInt(member))));
        Assert.IsType<PyNone>(await CorpRpc("UpdateMember",memberUpdate));

        var title = new PyValue[] { new PyInt(32768),new PyStr("Recruiter"),new PyLong(0),new PyLong(0),new PyLong(0),
            new PyLong(0),new PyLong(0),new PyLong(0),new PyLong(0),new PyLong(0) };
        Assert.IsType<PyNone>(await CorpRpc("UpdateTitle",title));
        Assert.Contains(await rig.Store.TitlesAsync(corp.Id),t => t.Id == 32768 && t.Name == "Recruiter");
        var titleMaskUpdate = Enumerable.Repeat<PyValue>(PyNone.Instance,14).ToArray();
        titleMaskUpdate[0] = new PyInt(member);
        titleMaskUpdate[13] = new PyInt(32768);
        Assert.IsType<PyNone>(await CorpRpc("UpdateMember",titleMaskUpdate));
        Assert.Equal(new PyInt(32768),(await MemberRow()).Values[15]);

        var bulkPlaceholders = new PyList([new PyList([new PyInt(member),new PyInt(0),new PyInt(0),new PyInt(0)])]);
        Assert.IsType<PyNone>(await CorpRpc("UpdateMembers",bulkPlaceholders));
        updated = await MemberRow();
        Assert.Equal(new PyInt(7),updated.Values[2]);
        Assert.Equal(new PyInt(8),updated.Values[3]);
        Assert.Equal(new PyWString("Quartermaster"),updated.Values[4]);

        var batchTitles = new PyList([
            new PyList([new PyInt(2),new PyStr("Operations"),.. Enumerable.Repeat<PyValue>(new PyLong(0),8)]),
            new PyList([new PyInt(4),new PyStr("Security"),.. Enumerable.Repeat<PyValue>(new PyLong(0),8)])
        ]);
        Assert.IsType<PyNone>(await CorpRpc("UpdateTitles",batchTitles));
        Assert.Contains(await rig.Store.TitlesAsync(corp.Id),t => t.Id == 2 && t.Name == "Operations");
        Assert.Contains(await rig.Store.TitlesAsync(corp.Id),t => t.Id == 4 && t.Name == "Security");
        Assert.IsType<PyNone>(await CorpRpc("DeleteTitle",new PyInt(32768)));
        Assert.Equal(0,(await rig.Store.MemberAsync(member))!.TitleMask);
        Assert.True((await rig.Store.MemberAsync(member))!.StasisUntilMs > rig.Now);
        Assert.Contains(await rig.Store.TitlesAsync(corp.Id),t => t.Id == 32768 && t.Name == "");

        var candidates = Assert.IsType<PyList>(await CorpRpc("ResignFromCEO"));
        var confirmationCandidates = Assert.IsType<PyList>(await CorpRpc("GetNumberOfPotentialCEOs"));
        Assert.Equal(new PyValue[] { new PyInt(member), new PyInt(kickCandidate) }, candidates.Items);
        Assert.Equal(candidates.Items.ToArray(), confirmationCandidates.Items.ToArray());
        Assert.IsType<PyNone>(await CorpRpc("ResignFromCEO",new PyInt(member)));
        var afterHandover = await rig.Store.MemberAsync(member);
        Assert.Equal(member,(await rig.Store.GetAsync(corp.Id))!.CeoId);
        Assert.NotEqual(0,afterHandover!.Masks.Roles & CorporationRoles.Director);
    }

    [PgFact]
    public async Task Corporate_batches_preserve_contact_removal_and_per_member_kick_results()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Bulk Contact Founder");
        var session = new ClientSession { SessionId = 2090 };
        session.CharacterId = founder;
        var service = new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now);
        await ((IService)service).CallAsync(new ServiceCall
        {
            Method = "AddCorporation",Session = session,CallId = new PyInt(74),
            Args = [new PyStr("Bulk Contact Corp"),new PyStr("BCCC"),new PyStr("Bulk contact test"),new PyStr("https://bulk.example"),
                Py.Number(0.05),new PyInt(419),PyNone.Instance,PyNone.Instance,new PyInt(1),new PyInt(2),new PyInt(3),
                new PyStr("Verdana"),new PyInt(1),PyBool.True,Py.Number(0.02)]
        });
        var requested = new PyList(Enumerable.Range(1,501).Select(id => (PyValue)new PyInt(id)).ToArray());

        Assert.IsType<PyNone>(await service.RemoveCorporateContacts(new ServiceCall
        {
            Method = "RemoveCorporateContacts",Session = session,Args = [requested]
        }));
        var kick = Assert.IsType<PyDict>(await service.KickOutMembers(new ServiceCall
        {
            Method = "KickOutMembers",Session = session,Args = [requested]
        }));
        Assert.Equal(requested.Items,
            Assert.IsType<PyList>(kick.Entries.Single(entry => entry.Key == new PyStr("notKicked")).Value).Items);
        var titleError = await Assert.ThrowsAsync<CorporationError>(async () => await service.UpdateTitles(new ServiceCall
        {
            Method = "UpdateTitles",Session = session,Args = [requested]
        }));
        Assert.Equal("CORPORATION_ACCESS_DENIED",titleError.Code);
        var recruiters = new PyList(Enumerable.Range(1,101).Select(id => (PyValue)new PyInt(id)).ToArray());
        var recruitment = new CorpRecruitmentProxyService(rig.Store,rig.Characters,() => rig.Now);
        var recruitmentError = await Assert.ThrowsAsync<CorporationError>(async () => await recruitment.CreateRecruitmentAd(new ServiceCall
        {
            Method = "CreateRecruitmentAd",Session = session,
            Args = [new PyInt(1),new PyInt(0),new PyInt(0),new PyWString("Recruitment test"),recruiters,
                new PyWString("Recruiters"),new PyLong(0),new PyInt(0),new PyLong(0)]
        }));
        Assert.Equal("CORPORATION_BULK_LIMIT_EXCEEDED",recruitmentError.Code);
    }

    [PgFact]
    public async Task Add_corporation_rpc_uses_the_call_id_as_the_founding_receipt()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("RPC Founder");
        var session = new ClientSession { SessionId = 2048 };
        session.CharacterId = founder;
        var service = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now);
        var call = new ServiceCall
        {
            Method = "AddCorporation",Session = session,CallId = new PyInt(73),
            Args = [new PyStr("RPC Founded 日本"),new PyStr("RPCFD"),new PyStr("Founded 日本"),new PyStr("https://rpc.example"),
                Py.Number(0.05),new PyInt(419),PyNone.Instance,PyNone.Instance,new PyInt(1),new PyInt(2),new PyInt(3),
                new PyStr("Verdana"),new PyInt(1),PyBool.True,Py.Number(0.02)]
        };
        var first = await service.CallAsync(call);
        var corporationId = Assert.IsType<PyInt>(RowField(first,"corporationID")).Value;
        Assert.Equal(new PyWString("RPC Founded 日本"), RowField(first,"corporationName"));
        Assert.Equal(new PyWString("Founded 日本"), RowField(first,"description"));
        Assert.Equal(new PyBytes(System.Text.Encoding.UTF8.GetBytes("RPCFD")), RowField(first,"ticker"));
        Assert.Equal(corporationId,(await rig.Store.MemberAsync(founder))!.CorporationId);
        var manager = (IService)new CorpMgrService(rig.Store,rig.Characters);
        var publicRow = await manager.CallAsync(Call(session,"GetCorporations",new PyInt(corporationId)));
        Assert.Equal(new PyInt(1),RowField(publicRow,"memberCount"));

        var replay = await service.CallAsync(call);
        Assert.Equal(new PyInt(corporationId),RowField(replay,"corporationID"));
        Assert.Single(await rig.Store.MembersAsync(corporationId));
    }

    [PgFact]
    public async Task Medal_fees_quote_and_settle_once_for_eligible_recipients()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12], 30_000_000m);
        var member = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var corp = await rig.Store.CreateAsync(founder, new("Medal Fees", "MDF", "", "", 0), "medal-fees");
        var other = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        foreach (var recipient in new[] { member, other })
        {
            var application = await rig.Store.ApplyAsync(recipient, corp.Id, "");
            await rig.Store.RespondAsync(founder, application, 6, "", "");
            await rig.Store.RespondAsync(recipient, application, 2, "", "");
        }
        var account = new Eve.Wallet.WalletAccount(corp.Id);
        var service = (IService)new CorporationService(rig.Store, rig.Characters);

        Task<PyValue> Invoke(string method, params PyValue[] args) =>
            service.CallAsync(Call(new ClientSession { CharacterId = founder }, method, args)).AsTask();
        Task<PyValue> Create(params PyValue[] confirmation) => Invoke("CreateMedal",
            [new PyWString("Service"), new PyWString("Service award"), new PyList([]), .. confirmation]);
        Task<PyValue> Award(long medal, long[] recipients, params PyValue[] confirmation) => Invoke("GiveMedalToCharacters",
            [new PyInt(medal), new PyList(recipients.Select(id => (PyValue)new PyInt(id)).ToArray()),
                new PyWString("Service"), .. confirmation]);
        async Task<PyDict> Error(Task<PyValue> request, string message)
        {
            var error = await Assert.ThrowsAsync<MachoWrappedException>(() => request);
            Assert.Equal(message, error.Error.UserErrorMessage);
            var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(error.Error.Payload).Header);
            return Assert.IsType<PyDict>(Assert.IsType<PyTuple>(header.Items[1]).Items[1]);
        }

        static void Amount(PyDict values, string key, double expected) =>
            Assert.Equal(new PyReal(expected), values.Entries.Single(entry => entry.Key.Equals(new PyStr(key))).Value);

        Amount(await Error(Create(), "ConfirmCreatingMedal"), "cost", 5_000_000);
        var insufficient = await Error(Create(PyBool.True), "NotEnoughMoney");
        Amount(insufficient, "amount", 5_000_000);
        Amount(insufficient, "balance", 0);
        Assert.Empty(await rig.Store.MedalsAsync(corp.Id));
        Assert.Empty(await rig.Transactions.JournalAsync(corp.Id));
        Assert.Equal(0m, await rig.Transactions.AccountBalanceAsync(account));

        await rig.Transactions.TransferAndCommitAsync(new Eve.Wallet.WalletAccount(founder), account,
            21_000_000m, 10, "Deposit", rig.Now, "medal-fee-deposit", "test");
        var results = await Task.WhenAll(Create(PyBool.True), Create(PyBool.True));
        var medal = Assert.IsType<PyInt>(results[0]).Value;
        Assert.Equal(results[0], results[1]);
        Assert.Single(await rig.Store.MedalsAsync(corp.Id));
        var created = Assert.Single(await rig.Transactions.JournalAsync(corp.Id), entry => entry.RefTypeId == 87);
        Assert.Equal((corp.Id, 1000, 2L, -5_000_000m, 16_000_000m, (long?)medal),
            (created.OwnerId, created.AccountKey, created.CounterpartyId, created.Amount, created.Balance, created.ReferenceId));

        Amount(await Error(Award(medal, [founder, member]), "ConfirmGivingMedal"), "cost", 10_000_000);
        Assert.Empty(await rig.Store.MedalRecipientsAsync(corp.Id, medal));
        Assert.Equal(16_000_000m, await rig.Transactions.AccountBalanceAsync(account));

        await Award(medal, [founder], PyBool.True);
        Amount(await Error(Award(medal, [founder, member, other]), "ConfirmGivingMedal"), "cost", 10_000_000);
        await Task.WhenAll(Award(medal, [founder, member, other], PyBool.True), Award(medal, [member, other], PyBool.True));
        Assert.Equal(3, (await rig.Store.MedalRecipientsAsync(corp.Id, medal)).Count);
        var issued = (await rig.Transactions.JournalAsync(corp.Id)).Where(entry => entry.RefTypeId == 88).ToArray();
        Assert.Equal([-10_000_000m, -5_000_000m], issued.Select(entry => entry.Amount).Order());
        Assert.All(issued, entry => Assert.Equal((corp.Id, 1000, 2L, (long?)medal),
            (entry.OwnerId, entry.AccountKey, entry.CounterpartyId, entry.ReferenceId)));
        Assert.Equal(1_000_000m, await rig.Transactions.AccountBalanceAsync(account));

        await rig.Store.SetMedalStatusesAsync(member, [(medal, 1)]);
        Amount(await Error(Award(medal, [member], PyBool.True), "NotEnoughMoney"), "amount", 5_000_000);
        Assert.Equal(3, (await rig.Store.MedalRecipientsAsync(corp.Id, medal)).Count);
        Assert.Equal(1_000_000m, await rig.Transactions.AccountBalanceAsync(account));
    }

    [PgFact]
    public async Task Publishing_a_reissued_medal_only_exposes_the_new_award()
    {
        await using var rig = await Rig.CreateAsync();
        var recipient = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12], 25_000_000m);
        var viewer = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var corp = await rig.Store.CreateAsync(recipient, new("Awards", "AWD", "", "", 0), "awards");
        await rig.Transactions.TransferAndCommitAsync(new Eve.Wallet.WalletAccount(recipient), new Eve.Wallet.WalletAccount(corp.Id),
            15_000_000m, 10, "Deposit", rig.Now, "medal-reissue-fund", "test");
        var (medal, _) = await rig.Store.CreateMedalAsync(corp.Id, recipient, "Service", "", [], confirmed: true);
        var service = new CorporationService(rig.Store, rig.Characters);
        var owner = new ClientSession { CharacterId = recipient };
        var observer = new ClientSession { CharacterId = viewer };
        async Task SetStatus(int status) => await service.SetMedalStatus(Call(owner, "SetMedalStatus",
            new PyDict([new(new PyLong(medal), new PyInt(status))])));
        await rig.Store.AwardMedalAsync(corp.Id, medal, [recipient], recipient, "Original", confirmed: true);
        await SetStatus(1);
        rig.Now += 1000;
        await rig.Store.AwardMedalAsync(corp.Id, medal, [recipient], recipient, "Reissued", confirmed: true);
        await SetStatus(2);
        await SetStatus(3);
        var received = Assert.IsType<PyTuple>(await service.GetMedalsReceived(
            Call(observer, "GetMedalsReceived", new PyLong(recipient))));
        var row = Assert.IsType<PyList>(Assert.Single(Lines(received.Items[0])));
        Assert.Equal(new PyWString("Reissued"), row.Items[4]);
        Assert.Equal(CorporationWire.Time(rig.Now), row.Items[5]);
    }

    [PgFact]
    public async Task Awarding_a_medal_refreshes_the_count_for_another_corporation_member()
    {
        await using var rig = await Rig.CreateAsync();
        var issuer = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12], 25_000_000m);
        var viewer = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var corp = await rig.Store.CreateAsync(issuer, new("Awards", "AWD", "", "", 0), "award-count");
        var application = await rig.Store.ApplyAsync(viewer, corp.Id, "");
        await rig.Store.RespondAsync(issuer, application, 6, "", "");
        await rig.Store.RespondAsync(viewer, application, 2, "", "");
        await rig.Transactions.TransferAndCommitAsync(new Eve.Wallet.WalletAccount(issuer), new Eve.Wallet.WalletAccount(corp.Id),
            10_000_000m, 10, "Deposit", rig.Now, "medal-count-fund", "test");
        var (medal, _) = await rig.Store.CreateMedalAsync(corp.Id, issuer, "Service", "", [], confirmed: true);
        var sessions = new CharacterSessions();
        var sink = new PacketSink();
        var observer = new ClientSession(sink) { CharacterId = viewer };
        observer.Set("corpid", new PyInt(corp.Id));
        sessions.Enter(viewer, observer);
        var manager = new ClientSession { CharacterId = issuer };
        var service = new CorporationService(rig.Store, rig.Characters, sessions);
        async Task<long> ReadCount()
        {
            var all = Assert.IsType<PyTuple>(CachedPayload(await service.GetAllCorpMedals(
                Call(observer, "GetAllCorpMedals", new PyInt(corp.Id)))));
            var row = Assert.IsType<PyPackedRow>(Assert.Single(Assert.IsType<PyObjectEx>(all.Items[0]).List));
            return Assert.IsType<PyInt>(row.Values[6]).Value;
        }
        Assert.Equal(0, await ReadCount());
        await service.GiveMedalToCharacters(Call(manager, "GiveMedalToCharacters",
            new PyLong(medal), new PyLong(issuer), new PyWString("Award"), PyBool.True));
        Assert.Empty(sink.Packets);
        manager.RunAfterResponse();
        Assert.Equal("OnCorporationMedalAdded", NotificationName(Assert.Single(sink.Packets)));
        Assert.Equal(1, await ReadCount());
    }

    [PgFact]
    public async Task All_501_medal_permissions_change_together()
    {
        await using var rig = await Rig.CreateAsync();
        var recipient = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var corp = await rig.Store.CreateAsync(recipient, new("Awards", "AWD", "", "", 0), "bulk-awards");
        await using var seed = rig.Source.CreateCommand($"""
            WITH medals AS (
                INSERT INTO {rig.CorporationSchema}.medals(corporation_id,creator_id,title,description,data,created_ms)
                SELECT $1,$2,'Service','',jsonb_build_object(),1 FROM generate_series(1,501) RETURNING id
            )
            INSERT INTO {rig.CorporationSchema}.medal_awards(medal_id,character_id,issuer_id,reason,created_ms)
            SELECT id,$2,$2,'Award',1 FROM medals
            """);
        seed.Parameters.AddWithValue(corp.Id);
        seed.Parameters.AddWithValue(recipient);
        Assert.Equal(501, await seed.ExecuteNonQueryAsync());
        var ids = (await rig.Store.MedalsReceivedAsync(recipient)).Select(r => r.Medal.Id).ToArray();
        Assert.Equal(501, ids.Distinct().Count());
        var service = new CorporationService(rig.Store, rig.Characters);
        var sink = new PacketSink();
        var owner = new ClientSession(sink) { CharacterId = recipient };
        async Task SetAll(IEnumerable<long> medals, int status) => await service.SetMedalStatus(Call(owner, "SetMedalStatus",
            new PyDict(medals.Select(id => new KeyValuePair<PyValue, PyValue>(new PyLong(id), new PyInt(status))).ToArray())));
        await SetAll(ids, 2);
        Assert.Empty(sink.Packets);
        owner.RunAfterResponse();
        var changed = Assert.Single(sink.Packets);
        Assert.Equal("OnMedalStatusChanged", NotificationName(changed));
        Assert.Empty(NotificationArgs(changed));
        sink.Packets.Clear();
        await SetAll(ids, 2);
        await Assert.ThrowsAsync<CorporationError>(() => SetAll(ids.Append(long.MaxValue), 3));
        owner.RunAfterResponse();
        Assert.Empty(sink.Packets);
        async Task AssertStatuses(int expected)
        {
            var awards = await rig.Store.MedalsReceivedAsync(recipient);
            Assert.Equal(501, awards.Count);
            Assert.All(awards, r => Assert.Equal(expected, r.Award.Status));
        }
        await AssertStatuses(2);
        await SetAll(ids, 3);
        await AssertStatuses(3);
    }

    [PgFact]
    public async Task Corporation_medal_rpcs_enforce_manager_roles_and_member_recipients()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Medal Founder", 30_000_000m);
        var member = await rig.CharacterAsync("Medal Member");
        var outsider = await rig.CharacterAsync("Medal Outsider");
        var corp = await rig.Store.CreateAsync(founder, new("Medal Works", "MEDAL", "", "", 0.05m), "medals");
        await rig.Transactions.TransferAndCommitAsync(new Eve.Wallet.WalletAccount(founder),
            new Eve.Wallet.WalletAccount(corp.Id), 25_000_000m, 10, "Deposit", rig.Now,
            "medal-protocol-funding", "test");
        var application = await rig.Store.ApplyAsync(member, corp.Id, "");
        await rig.Store.RespondAsync(founder, application, 6, "", "");
        await rig.Store.RespondAsync(member, application, 2, "", "");
        Assert.Equal(0L, (await rig.Store.MemberAsync(member))!.Masks.Roles);

        var service = (IService)new CorporationService(rig.Store, rig.Characters);
        var memberSession = new ClientSession();
        memberSession.CharacterId = member;
        memberSession.Set("corporationID", new PyInt(corp.Id));
        memberSession.Set("role", new PyLong(CorporationRoles.PersonnelManager));
        memberSession.Set("rolesAtAll", new PyLong(CorporationRoles.PersonnelManager));
        var founderSession = new ClientSession();
        founderSession.CharacterId = founder;
        founderSession.Set("corpid", new PyInt(corp.Id));
        ValueTask<PyValue> MemberRpc(string method, params PyValue[] args) => service.CallAsync(Call(memberSession, method, args));
        ValueTask<PyValue> FounderRpc(string method, params PyValue[] args) => service.CallAsync(Call(founderSession, method, args));

        var graphics = new PyList([Py.Tuple(new PyInt(1), new PyWString("emblem.42"), new PyInt(7))]);
        await Assert.ThrowsAsync<CorporationError>(async () => await MemberRpc("CreateMedal",
            new PyWString("Denied"), new PyWString("Forged role"), graphics));
        var founderMedalId = Assert.IsType<PyInt>(await FounderRpc("CreateMedal",
            new PyWString("Founder"), new PyWString("For service"), graphics, PyBool.True)).Value;
        var privateFounderMedal = new PyDict([new(new PyInt(founderMedalId), new PyInt(2))]);
        await Assert.ThrowsAsync<CorporationError>(async () => await FounderRpc("SetMedalStatus", privateFounderMedal));
        Assert.IsType<PyNone>(await FounderRpc("GiveMedalToCharacters", new PyInt(founderMedalId),
            new PyInt(founder), new PyWString("Founder award"), PyBool.True));
        Assert.IsType<PyNone>(await FounderRpc("SetMedalStatus", privateFounderMedal));
        var outsiderSession = new ClientSession { CharacterId = outsider };
        ValueTask<PyValue> OutsiderRpc(string method, params PyValue[] args) =>
            service.CallAsync(Call(outsiderSession, method, args));
        var outsiderMedals = Assert.IsType<PyTuple>(CachedPayload(await OutsiderRpc(
            "GetAllCorpMedals", new PyInt(corp.Id))));
        Assert.Single(Assert.IsType<PyObjectEx>(outsiderMedals.Items[0]).List);
        Assert.Single(Assert.IsType<PyList>(Field(await OutsiderRpc(
            "GetMedalDetails", new PyInt(founderMedalId)), "info")).Items);
        Assert.Empty(Lines(await OutsiderRpc("GetRecipientsOfMedal", new PyInt(founderMedalId))));

        var forgedStatus = new PyDict([new(new PyInt(founderMedalId), new PyInt(2))]);
        await Assert.ThrowsAsync<CorporationError>(async () => await MemberRpc("SetMedalStatus", forgedStatus));
        await Assert.ThrowsAsync<CorporationError>(async () => await MemberRpc("GiveMedalToCharacters",
            new PyInt(founderMedalId), new PyList([new PyInt(founder)]), new PyWString("Unauthorized")));

        var memberRecord = await rig.Store.MemberAsync(member);
        await rig.Store.UpdateMemberAsync(founder, memberRecord! with { Masks = new RoleMasks(CorporationRoles.PersonnelManager) });
        var titleError = await Assert.ThrowsAsync<CorporationError>(async () => await MemberRpc("CreateMedal",
            new PyWString(new string('T', 101)), new PyWString("For service"), graphics));
        Assert.Equal("MEDAL_TITLE_TOO_LONG", titleError.Code);
        var descriptionError = await Assert.ThrowsAsync<CorporationError>(async () => await MemberRpc("CreateMedal",
            new PyWString("Service"), new PyWString(new string('D', 1001)), graphics));
        Assert.Equal("MEDAL_DESCRIPTION_TOO_LONG", descriptionError.Code);
        var graphicsError = await Assert.ThrowsAsync<CorporationError>(async () => await MemberRpc("CreateMedal",
            new PyWString("Service"), new PyWString("For service"),
            new PyList(Enumerable.Range(0, 33).Select(index => (PyValue)Py.Tuple(
                new PyInt(index), new PyWString("emblem.42"), new PyInt(7))).ToArray())));
        Assert.Equal("MEDAL_GRAPHICS_LIMIT_EXCEEDED", graphicsError.Code);
        var medalId = Assert.IsType<PyInt>(await MemberRpc("CreateMedal",
            new PyWString("Service"), new PyWString("For service"), graphics, PyBool.True)).Value;
        var oversizedRecipients = new PyList(Enumerable.Repeat((PyValue)new PyInt(founder), 501).ToArray());
        var recipientLimitError = await Assert.ThrowsAsync<CorporationError>(async () =>
            await MemberRpc("GiveMedalToCharacters", new PyInt(medalId), oversizedRecipients, new PyWString("Bulk")));
        Assert.Equal("MEDAL_BULK_LIMIT_EXCEEDED", recipientLimitError.Code);
        var duplicateRecipientError = await Assert.ThrowsAsync<CorporationError>(async () =>
            await MemberRpc("GiveMedalToCharacters", new PyInt(medalId),
                new PyList([new PyInt(founder), new PyInt(founder)]), new PyWString("Duplicate")));
        Assert.Equal("MEDAL_RECIPIENT_DUPLICATE", duplicateRecipientError.Code);
        var reasonError = await Assert.ThrowsAsync<CorporationError>(async () =>
            await MemberRpc("GiveMedalToCharacters", new PyInt(medalId), new PyInt(founder),
                new PyWString(new string('R', 201))));
        Assert.Equal("MEDAL_REASON_TOO_LONG", reasonError.Code);
        var all = Assert.IsType<PyTuple>(CachedPayload(await MemberRpc("GetAllCorpMedals", new PyInt(corp.Id))));
        var medalRows = Assert.IsType<PyObjectEx>(all.Items[0]).List.Select(value => Assert.IsType<PyPackedRow>(value)).ToArray();
        Assert.Equal(2, medalRows.Length);
        var medalRow = Assert.Single(medalRows, row => Assert.IsType<PyInt>(row.Values[0]).Value == medalId);
        Assert.Equal(new PyInt(corp.Id), medalRow.Values[1]);
        Assert.Equal(new PyWString("Service"), medalRow.Values[3]);
        Assert.Equal(new PyWString("For service"), medalRow.Values[4]);
        Assert.IsType<PyLong>(medalRow.Values[5]);
        Assert.Equal(new PyInt(0), medalRow.Values[6]);
        var graphicRow = Assert.Single(Assert.IsType<PyObjectEx>(all.Items[1]).List.Select(value => Assert.IsType<PyPackedRow>(value)),
            row => Assert.IsType<PyInt>(row.Values[0]).Value == medalId);
        Assert.Equal(new PyWString("emblem.42"), graphicRow.Values[3]);
        var emptyDetails = await MemberRpc("GetMedalDetails", new PyInt(medalId));
        var emptyDetail = Assert.Single(Assert.IsType<PyList>(Field(emptyDetails, "info")).Items);
        Assert.Equal(new PyInt(0), Field(emptyDetail, "numberOfRecipients"));

        var status = new PyDict([new(new PyInt(medalId), new PyInt(2))]);
        await Assert.ThrowsAsync<CorporationError>(async () => await MemberRpc("SetMedalStatus", status));
        await Assert.ThrowsAsync<CorporationError>(async () => await MemberRpc("GiveMedalToCharacters",
            new PyInt(medalId), new PyList([new PyInt(founder), new PyInt(outsider)]), new PyWString("Partial award")));
        Assert.IsType<PyNone>(await MemberRpc("GiveMedalToCharacters",
            new PyInt(medalId), new PyList([new PyInt(founder)]), new PyWString("Service award"), PyBool.True));
        Assert.IsType<PyNone>(await MemberRpc("GiveMedalToCharacters",
            new PyInt(medalId), new PyList([new PyInt(founder)]), new PyWString("Repeat award"), PyBool.True));
        Assert.IsType<PyNone>(await FounderRpc("SetMedalStatus", status));

        var recipientRows = Lines(await MemberRpc("GetRecipientsOfMedal", new PyInt(medalId)));
        Assert.Empty(recipientRows);
        var recipientRowsAsRecipient = Lines(await FounderRpc("GetRecipientsOfMedal", new PyInt(medalId)));
        Assert.Single(recipientRowsAsRecipient);
        var firstRecipient = Assert.IsType<PyList>(recipientRowsAsRecipient[0]);
        Assert.Equal(new PyInt(founder), firstRecipient.Items[1]);
        Assert.Equal(new PyInt(member), firstRecipient.Items[2]);
        Assert.Equal(new PyWString("Service award"), firstRecipient.Items[3]);
        Assert.IsType<PyLong>(firstRecipient.Items[4]);
        var received = Assert.IsType<PyTuple>(await FounderRpc("GetMedalsReceived"));
        var receivedRows = Lines(received.Items[0]).Select(value => Assert.IsType<PyList>(value))
            .Where(row => Assert.IsType<PyInt>(row.Items[0]).Value == medalId).ToArray();
        var receivedRow = Assert.Single(receivedRows);
        Assert.Equal(new PyWString("Service award"), receivedRow.Items[4]);
        Assert.Equal(new PyInt(2), receivedRow.Items[3]);
        Assert.Equal(2, Assert.IsType<PyObjectEx>(received.Items[1]).List.Count);
        var crossCharacterReceived = Assert.IsType<PyTuple>(await MemberRpc("GetMedalsReceived", new PyInt(founder)));
        Assert.Empty(Lines(crossCharacterReceived.Items[0]));

        var details = await MemberRpc("GetMedalDetails", new PyInt(medalId));
        var detail = Assert.Single(Assert.IsType<PyList>(Field(details, "info")).Items);
        Assert.Equal(new PyInt(medalId), Field(detail, "medalID"));
        Assert.Equal(new PyInt(corp.Id), Field(detail, "ownerID"));
        Assert.Equal(new PyInt(member), Field(detail, "creatorID"));
        Assert.Equal(new PyInt(1), Field(detail, "numberOfRecipients"));
        Assert.Single(Assert.IsType<PyObjectEx>(Field(details, "graphics")).List);
        Assert.Empty(Assert.IsType<PyList>(Field(await MemberRpc("GetMedalDetails", new PyInt(long.MaxValue)), "info")).Items);
    }

    [PgFact]
    public async Task Corp_info_returns_reference_activity_rows_for_existing_corporations()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Corp Info Founder");
        var corp = await rig.Store.CreateAsync(founder, new("Info Works", "INFO", "", "", 0.05m), "corp-info");
        var service = (IService)new CorporationService(rig.Store, rig.Characters);
        var session = new ClientSession();
        session.CharacterId = founder;

        var activity = await service.CallAsync(Call(session, "GetCorpInfo", new PyInt(corp.Id)));
        Assert.Empty(Assert.IsType<PyList>(activity).Items);
        Assert.IsType<PyNone>(await service.CallAsync(Call(session, "GetCorpInfo", new PyInt(long.MaxValue))));
    }

    [PgFact]
    public async Task Corporation_membership_role_and_medal_notifications_run_after_commit()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Notice Founder", 30_000_000m);
        var member = await rig.CharacterAsync("Notice Member");
        var corp = await rig.Store.CreateAsync(founder,new("Notice Works","NOTICE","","",0.05m),"notice-corp");
        await rig.Transactions.TransferAndCommitAsync(new Eve.Wallet.WalletAccount(founder),
            new Eve.Wallet.WalletAccount(corp.Id), 15_000_000m, 10, "Deposit", rig.Now,
            "notice-medal-funding", "test");

        var sessions = new CharacterSessions();
        var founderSink = new PacketSink();
        var founderSession = new ClientSession(founderSink);
        founderSession.CharacterId = founder;
        founderSession.Set("corpid",new PyInt(corp.Id));
        var memberSink = new PacketSink();
        var memberSession = new ClientSession(memberSink);
        memberSession.CharacterId = member;
        memberSession.Set("corpid",new PyInt(1000044));
        sessions.Enter(founder,founderSession);
        sessions.Enter(member,memberSession);
        var registry = new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now,sessions);
        var medals = new CorporationService(rig.Store,rig.Characters,sessions);
        var affiliationWrites = new List<(long CorporationId,long? AllianceId,bool SameTransaction)>();
        var memberAffiliationWrites = new List<(long CharacterId,long CorporationId,bool SameTransaction)>();
        rig.Store.CorporationMemberAffiliationWriter = (connection,transaction,characterId,corporationId,token) =>
        {
            memberAffiliationWrites.Add((characterId,corporationId,ReferenceEquals(connection,transaction.Connection)));
            return Task.CompletedTask;
        };
        registry.AllianceAffiliationWriter = (connection,transaction,corporationId,allianceId,token) =>
        {
            affiliationWrites.Add((corporationId,allianceId,ReferenceEquals(connection,transaction.Connection)));
            return Task.CompletedTask;
        };

        var application = await rig.Store.ApplyAsync(member,corp.Id,"Join");
        await registry.UpdateApplicationOffer(Call(founderSession,"UpdateApplicationOffer",new PyInt(application),new PyInt(member),
            new PyInt(corp.Id),new PyWString("Join"),new PyInt(6),new PyWString("Welcome")));
        founderSession.RunAfterResponse();
        Assert.Empty(affiliationWrites);
        var founderApplication = Assert.Single(founderSink.Packets,p => NotificationName(p) == "OnCorporationApplicationChanged");
        var memberApplication = Assert.Single(memberSink.Packets,p => NotificationName(p) == "OnCorporationApplicationChanged");
        Assert.Equal("clientID",NotificationAddress(founderApplication).IdType);
        Assert.Equal("clientID",NotificationAddress(memberApplication).IdType);
        founderSink.Packets.Clear();
        memberSink.Packets.Clear();
        Assert.Equal(1000044,(await rig.Characters.GetAsync(member))!.CorporationId);
        await registry.UpdateApplicationOffer(Call(memberSession,"UpdateApplicationOffer",new PyInt(application),new PyInt(member),
            new PyInt(corp.Id),new PyWString("Join"),new PyInt(2),new PyWString("Accepted")));
        Assert.Equal(corp.Id,(await rig.Characters.GetAsync(member))!.CorporationId);
        Assert.Empty(affiliationWrites);
        Assert.Equal((member,corp.Id,true),Assert.Single(memberAffiliationWrites));
        Assert.DoesNotContain(founderSink.Packets,p => NotificationName(p) == "OnCorporationApplicationChanged");
        Assert.DoesNotContain(memberSink.Packets,p => NotificationName(p) == "OnCorporationApplicationChanged");
        Assert.DoesNotContain(founderSink.Packets,p => NotificationName(p) == "OnCorporationMemberChanged");
        Assert.DoesNotContain(memberSink.Packets,p => NotificationName(p) == "OnCorporationMemberChanged");
        memberSession.RunAfterResponse();
        var founderApplicationAccepted = Assert.Single(founderSink.Packets,p => NotificationName(p) == "OnCorporationApplicationChanged");
        var memberApplicationAccepted = Assert.Single(memberSink.Packets,p => NotificationName(p) == "OnCorporationApplicationChanged");
        Assert.Equal("clientID",NotificationAddress(founderApplicationAccepted).IdType);
        Assert.Equal("clientID",NotificationAddress(memberApplicationAccepted).IdType);
        var founderJoin = Assert.Single(founderSink.Packets,p => NotificationName(p) == "OnCorporationMemberChanged");
        var memberJoin = Assert.Single(memberSink.Packets,p => NotificationName(p) == "OnCorporationMemberChanged");
        Assert.Equal("corpid",NotificationAddress(founderJoin).IdType);
        Assert.Equal("corpid",NotificationAddress(memberJoin).IdType);

        founderSink.Packets.Clear();
        memberSink.Packets.Clear();
        await registry.UpdateMember(Call(founderSession,"UpdateMember",new PyInt(member),PyNone.Instance,PyNone.Instance,PyNone.Instance,
            new PyLong(CorporationRoles.JuniorAccountant)));
        Assert.Equal(CorporationRoles.JuniorAccountant,(await rig.Store.MemberAsync(member))!.Masks.Roles);
        Assert.Equal(CorporationRoles.JuniorAccountant,memberSession.GetInt("rolesAtAll") ?? 0);
        Assert.DoesNotContain(founderSink.Packets,p => NotificationName(p) == "OnCorporationMemberChanged");
        Assert.DoesNotContain(memberSink.Packets,p => NotificationName(p) == "OnCorporationMemberChanged");
        founderSession.RunAfterResponse();
        var founderRole = Assert.Single(founderSink.Packets,p => NotificationName(p) == "OnCorporationMemberChanged");
        var memberRole = Assert.Single(memberSink.Packets,p => NotificationName(p) == "OnCorporationMemberChanged");
        Assert.Equal("corpid",NotificationAddress(founderRole).IdType);
        Assert.Equal("corpid",NotificationAddress(memberRole).IdType);

        await registry.UpdateMember(Call(founderSession,"UpdateMember",new PyInt(member),PyNone.Instance,PyNone.Instance,PyNone.Instance,
            new PyLong(CorporationRoles.Director)));
        Assert.NotEqual(0,(memberSession.GetInt("rolesAtAll") ?? 0) & CorporationRoles.Director);
        await registry.UpdateMember(Call(founderSession,"UpdateMember",new PyInt(member),PyNone.Instance,PyNone.Instance,PyNone.Instance,
            new PyLong(0)));
        Assert.Equal(0,memberSession.GetInt("rolesAtAll") ?? -1);
        founderSession.RunAfterResponse();

        founderSink.Packets.Clear();
        memberSink.Packets.Clear();
        await registry.UpdateTitle(Call(founderSession,"UpdateTitle",new PyInt(1),new PyWString("Quartermaster"),
            new PyLong(CorporationRoles.Accountant),new PyLong(0),new PyLong(0),new PyLong(0),new PyLong(0),new PyLong(0),new PyLong(0),new PyLong(0)));
        Assert.DoesNotContain(founderSink.Packets,p => NotificationName(p) == "OnTitleChanged");
        Assert.DoesNotContain(memberSink.Packets,p => NotificationName(p) == "OnTitleChanged");
        founderSession.RunAfterResponse();
        var founderTitle = Assert.Single(founderSink.Packets,p => NotificationName(p) == "OnTitleChanged");
        var memberTitle = Assert.Single(memberSink.Packets,p => NotificationName(p) == "OnTitleChanged");
        Assert.Equal("corpid",NotificationAddress(founderTitle).IdType);
        Assert.Equal("corpid",NotificationAddress(memberTitle).IdType);
        await registry.UpdateMember(Call(founderSession,"UpdateMember",new PyInt(member),PyNone.Instance,PyNone.Instance,PyNone.Instance,
            new PyLong(0),PyNone.Instance,PyNone.Instance,PyNone.Instance,PyNone.Instance,PyNone.Instance,PyNone.Instance,PyNone.Instance,PyNone.Instance,
            new PyInt(1)));
        Assert.Equal(CorporationRoles.Accountant,memberSession.GetInt("rolesAtAll") ?? 0);
        founderSession.RunAfterResponse();
        founderSink.Packets.Clear();
        memberSink.Packets.Clear();
        await registry.DeleteTitle(Call(founderSession,"DeleteTitle",new PyInt(1)));
        Assert.Equal(0,(await rig.Store.MemberAsync(member))!.TitleMask);
        Assert.DoesNotContain(memberSink.Packets,p => NotificationName(p) == "OnCorporationMemberChanged");
        founderSession.RunAfterResponse();
        foreach (var sink in new[] { founderSink, memberSink })
        {
            var reset = Assert.Single(sink.Packets,p => NotificationName(p) == "OnTitleChanged");
            var fields = Assert.IsType<PyDict>(NotificationArgs(reset)[2]).Entries;
            var name = Assert.Single(fields,pair => Eve.Macho.JsSemantics.StringValue(pair.Key) == "titleName");
            Assert.Equal("",Eve.Macho.JsSemantics.StringValue(Assert.IsType<PyList>(name.Value).Items[1]));
            var changed = Assert.Single(sink.Packets,p => NotificationName(p) == "OnCorporationMemberChanged");
            var args = NotificationArgs(changed);
            Assert.Equal(new PyInt(member),args[1]);
            var mask = Assert.Single(Assert.IsType<PyDict>(args[2]).Entries);
            Assert.Equal("titleMask",Eve.Macho.JsSemantics.StringValue(mask.Key));
            Assert.Equal(new PyValue[] { new PyInt(1),new PyInt(0) },Assert.IsType<PyList>(mask.Value).Items);
        }
        Assert.Equal(0,memberSession.GetInt("rolesAtAll") ?? -1);

        founderSink.Packets.Clear();
        memberSink.Packets.Clear();
        var medalId = Assert.IsType<PyInt>(await medals.CreateMedal(Call(founderSession,"CreateMedal",
            new PyWString("Notice"),new PyWString("Award"),new PyList([]),PyBool.True))).Value;
        founderSession.RunAfterResponse();
        founderSink.Packets.Clear();
        memberSink.Packets.Clear();
        await medals.GiveMedalToCharacters(Call(founderSession,"GiveMedalToCharacters",new PyInt(medalId),
            new PyList([new PyInt(member)]),new PyWString("Awarded"),PyBool.True));
        Assert.DoesNotContain(memberSink.Packets,p => NotificationName(p) == "OnMedalIssued");
        founderSession.RunAfterResponse();
        Assert.DoesNotContain(founderSink.Packets,p => NotificationName(p) is "OnMedalIssued" or "OnCorporationMedalAdded");
        Assert.DoesNotContain(memberSink.Packets,p => NotificationName(p) == "OnCorporationMedalAdded");
        var medalNotice = Assert.Single(memberSink.Packets,p => NotificationName(p) == "OnMedalIssued");
        Assert.Equal("clientID",NotificationAddress(medalNotice).IdType);
        Assert.Empty(NotificationArgs(medalNotice));
        await registry.ResignFromCEO(Call(founderSession,"ResignFromCEO",new PyInt(member)));
        Assert.Empty(affiliationWrites);
        Assert.Single(memberAffiliationWrites);
        founderSession.RunAfterResponse();
        foreach (var sink in new[] { founderSink, memberSink })
        {
            var notice = Assert.Single(sink.Packets,p => NotificationName(p) == "OnCorporationChanged");
            var ceo = Assert.Single(Assert.IsType<PyDict>(NotificationArgs(notice)[1]).Entries,
                pair => Eve.Macho.JsSemantics.StringValue(pair.Key) == "ceoID");
            Assert.Equal(new PyValue[] { new PyInt(founder),new PyInt(member) },Assert.IsType<PyList>(ceo.Value).Items);
        }
    }

    [PgFact]
    public async Task Accepting_another_corporations_offer_notifies_both_rosters_once()
    {
        await using var rig = await Rig.CreateAsync();
        var oldCeo = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var newCeo = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var member = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var oldCorp = await rig.Store.CreateAsync(oldCeo,new("Transfer Origin","TRORG","","",0m),"transfer-origin");
        var newCorp = await rig.Store.CreateAsync(newCeo,new("Transfer Destination","TRDST","","",0m),"transfer-destination");
        var previous = await rig.Store.ApplyAsync(member,oldCorp.Id,"");
        await rig.Store.RespondAsync(oldCeo,previous,6,"","");
        await rig.Store.RespondAsync(member,previous,2,"","");
        var offer = await rig.Store.ApplyAsync(member,newCorp.Id,"");
        await rig.Store.RespondAsync(newCeo,offer,6,"","");

        var sessions = new CharacterSessions();
        var sinks = new[] { new PacketSink(),new PacketSink(),new PacketSink() };
        ClientSession Enter(long character,long corporation,PacketSink sink)
        {
            var session = new ClientSession(sink) { CharacterId = character };
            session.Set("corpid",new PyInt(corporation));
            sessions.Enter(character,session);
            return session;
        }
        _ = Enter(oldCeo,oldCorp.Id,sinks[0]);
        _ = Enter(newCeo,newCorp.Id,sinks[1]);
        var applicant = Enter(member,oldCorp.Id,sinks[2]);
        var service = new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now,sessions);
        var accept = Call(applicant,"UpdateApplicationOffer",new PyInt(offer),new PyInt(member),
            new PyInt(newCorp.Id),new PyWString(""),new PyInt(2),new PyWString(""));
        Assert.IsType<PyNone>(await service.UpdateApplicationOffer(accept));
        applicant.RunAfterResponse();
        Assert.Equal(newCorp.Id,applicant.GetInt("corpid"));
        Assert.Equal(newCorp.Id,(await rig.ReopenStore().MemberAsync(member))!.CorporationId);
        foreach (var sink in sinks)
        {
            var notice = Assert.Single(sink.Packets,p => NotificationName(p) == "OnCorporationMemberChanged");
            var fields = Assert.IsType<PyDict>(NotificationArgs(notice)[2]);
            var pair = Assert.Single(fields.Entries,x => Eve.Macho.JsSemantics.StringValue(x.Key) == "corporationID");
            Assert.Equal(new PyValue[] { new PyInt(oldCorp.Id),new PyInt(newCorp.Id) },Assert.IsType<PyList>(pair.Value).Items);
        }
    }

    [PgFact]
    public async Task Role_blocking_and_base_clearing_preserve_other_member_fields()
    {
        await using var rig = await Rig.CreateAsync();
        var ceo = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var member = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var corp = await rig.Store.CreateAsync(ceo,new("Member Settings","MBSET","","",0m),"member-settings");
        var application = await rig.Store.ApplyAsync(member,corp.Id,"");
        await rig.Store.RespondAsync(ceo,application,6,"","");
        await rig.Store.RespondAsync(member,application,2,"","");
        var before = (await rig.Store.MemberAsync(member))! with
        {
            BaseId = 60_000_002, Masks = new RoleMasks(CorporationRoles.Accountant), TitleMask = 1
        };
        await rig.Store.UpdateMemberAsync(ceo,before);
        var sessions = new CharacterSessions();
        var ceoSession = new ClientSession { CharacterId = ceo };
        var memberSession = new ClientSession { CharacterId = member };
        sessions.Enter(member,memberSession);
        var service = new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now,sessions);
        var toggle = Enumerable.Repeat<PyValue>(PyNone.Instance,15).ToArray();
        toggle[0] = new PyInt(member);
        foreach (var blocked in new[] { true,false })
        {
            toggle[14] = new PyInt(blocked ? 1 : 0);
            Assert.IsType<PyNone>(await service.UpdateMember(Call(memberSession,"UpdateMember",toggle)));
            Assert.Equal(before with { BlockRoles = blocked },await rig.ReopenStore().MemberAsync(member));
            Assert.Equal(before.BaseId,memberSession.GetInt("baseID"));
        }
        PyValue[] edit = [new PyInt(member),PyNone.Instance,PyNone.Instance,PyNone.Instance,
            new PyLong(CorporationRoles.Accountant),.. Enumerable.Repeat<PyValue>(new PyLong(0),7),
            PyNone.Instance,PyNone.Instance];
        Assert.IsType<PyNone>(await service.UpdateMember(Call(ceoSession,"UpdateMember",edit)));
        Assert.Null(memberSession.GetInt("baseID"));
        Assert.Equal(before with { BaseId = null },await rig.ReopenStore().MemberAsync(member));
        await rig.Store.UpdateMemberAsync(ceo,before);
        Assert.IsType<PyNone>(await service.UpdateMembers(Call(ceoSession,"UpdateMembers",new PyList([new PyList(edit)]))));
        Assert.Equal(before with { BaseId = null },await rig.ReopenStore().MemberAsync(member));

        var director = (await rig.Store.UpdateMemberAsync(ceo,before with { Masks = new RoleMasks(CorporationRoles.Director) }));
        edit[4] = new PyLong(CorporationRoles.Director);
        edit[12] = new PyInt(before.BaseId!.Value);
        edit[13] = new PyInt(1);
        Assert.IsType<PyNone>(await service.UpdateMembers(Call(ceoSession,"UpdateMembers",new PyList([new PyList(edit)]))));
        Assert.Equal(director with { TitleMask = 1 },await rig.ReopenStore().MemberAsync(member));
    }

    [Fact]
    public async Task Standing_manager_reads_character_rows_corporation_averages_history_and_npc_relations()
    {
        await using var rig = await Rig.CreateAsync();
        var schema = "standing_" + Guid.NewGuid().ToString("N")[..12];
        var relationSchema = schema + "_relations";
        var schedulerSchema = schema + "_scheduler";
        var eventsSchema = schema + "_events";
        var staticSchema = schema + "_sde";
        try
        {
            await Eve.Scheduler.DurableScheduler.MigrateAsync(rig.Source, schedulerSchema);
            await Eve.Events.EventBus.MigrateAsync(rig.Source, eventsSchema);
            await Eve.Relations.RelationStore.MigrateAsync(rig.Source, relationSchema);
            await using (var seedSde = rig.Source.CreateCommand($"""
                CREATE SCHEMA {staticSchema};
                CREATE TABLE {staticSchema}."npcCorporations" (key text PRIMARY KEY, doc jsonb NOT NULL);
                CREATE TABLE {staticSchema}.factions (key text PRIMARY KEY, doc jsonb NOT NULL);
                INSERT INTO {staticSchema}."npcCorporations"(key, doc)
                    VALUES ('1000001', jsonb_build_object('factionID', 500001, 'enemyID', 1000002, 'friendID', 1000002)),
                           ('1000002', jsonb_build_object('factionID', 500002, 'enemyID', 1000001));
                INSERT INTO {staticSchema}.factions(key, doc)
                    VALUES ('500001', jsonb_build_object('corporationID', 1000001)),
                           ('500002', jsonb_build_object('corporationID', 1000002));
                """))
            {
                await seedSde.ExecuteNonQueryAsync();
            }

            var scheduler = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, schema: schedulerSchema);
            var events = new Eve.Events.EventBus(rig.Source, scheduler, schema: eventsSchema);
            var relations = new Eve.Relations.RelationStore(rig.Source, scheduler, events, relationSchema);
            var reads = new Eve.ReadSide.ReadSide(rig.Source, new Dictionary<string, string>
            {
                ["relations"] = relationSchema,
                ["sde"] = staticSchema,
            });
            var founder = await rig.CharacterAsync("Standing Founder");
            var member = await rig.CharacterAsync("Standing Member");
            var corporation = await rig.Store.CreateAsync(
                founder, new("Standing Works", "STAND", "", "", 0.05m), "standing-corp");
            await relations.SetAsync(Eve.Relations.RelationKinds.CorporationMember.Name, founder, corporation.Id, 0, "test");
            await relations.SetAsync(Eve.Relations.RelationKinds.CorporationMember.Name, member, corporation.Id, 0, "test");
            await relations.SetAsync(Eve.Relations.RelationKinds.Standing.Name, 500001, founder, 1.25,
                """{"eventTypeID":65,"eventDateTime":"134000000000000000","modification":0.125,"msg":"standing changed"}""");
            await relations.SetAsync(Eve.Relations.RelationKinds.Standing.Name, 500002, founder, -0.5, "test");
            await relations.SetAsync(Eve.Relations.RelationKinds.Standing.Name, 500001, member, 2.75, "test");

            var service = new StandingMgrService(reads, rig.Store, () => rig.Now);
            var characterSession = new ClientSession { CharacterId = founder };
            var characterRows = Lines(await service.GetCharStandings(Call(characterSession, "GetCharStandings")));
            Assert.Equal(2, characterRows.Count);
            var firstCharacterRow = Assert.IsType<PyList>(characterRows[0]).Items;
            Assert.Equal(new PyInt(500001), firstCharacterRow[0]);
            Assert.Equal(new PyReal(1.25), firstCharacterRow[1]);

            var corporationSession = new ClientSession();
            corporationSession.Set("corporationID", new PyInt(corporation.Id));
            var corporationRows = Lines(await service.GetCorpStandings(Call(corporationSession, "GetCorpStandings")));
            Assert.Equal(2, corporationRows.Count);
            var firstCorporationRow = Assert.IsType<PyList>(corporationRows[0]).Items;
            Assert.Equal(new PyInt(500001), firstCorporationRow[0]);
            Assert.Equal(new PyReal(2.0), firstCorporationRow[1]);
            await relations.SetAsync(Eve.Relations.RelationKinds.Standing.Name, 500001, corporation.Id, 4.5, "corporation override");
            var explicitCorporationRows = Lines(await service.GetCorpStandings(Call(corporationSession, "GetCorpStandings")));
            Assert.Equal(2, explicitCorporationRows.Count);
            Assert.Equal(new PyValue[] { new PyInt(500002), new PyReal(-0.5) },
                Assert.IsType<PyList>(explicitCorporationRows[1]).Items);
            var explicitCorporationRow = Assert.IsType<PyList>(explicitCorporationRows[0]).Items;
            Assert.Equal(new PyReal(4.5), explicitCorporationRow[1]);

            var npcRows = Lines(await service.GetNPCNPCStandings(Call(characterSession, "GetNPCNPCStandings")));
            Assert.Equal(8, npcRows.Count);
            var combinedNpcRelation = npcRows
                .Select(row => Assert.IsType<PyList>(row).Items)
                .Single(values => values[0] == new PyInt(1000001) && values[1] == new PyInt(1000002));
            Assert.Equal(new PyReal(1.0), combinedNpcRelation[2]);

            var transactions = Assert.IsType<PyList>(await service.GetStandingTransactions(
                Call(characterSession, "GetStandingTransactions", new PyInt(500001), new PyInt(founder))));
            Assert.Single(transactions.Items);
            Assert.Equal(new PyInt(65), Field(transactions.Items[0], "eventTypeID"));
            Assert.Equal(new PyLong(134000000000000000), Field(transactions.Items[0], "eventDateTime"));
            Assert.Equal(new PyReal(0.125), Field(transactions.Items[0], "modification"));

            var compositionPayload = CachedPayload(await service.GetStandingCompositions(
                Call(characterSession, "GetStandingCompositions", new PyInt(500001), new PyInt(corporation.Id))));
            var compositionRowset = Assert.IsType<PyObjectEx>(compositionPayload);
            Assert.Equal(ObjectExKind.Ex2, compositionRowset.Kind);
            Assert.Equal(2, compositionRowset.List.Count);
            Assert.Empty(compositionRowset.Dict);
            var compositionRows = compositionRowset.List.Select(row => Assert.IsType<PyPackedRow>(row)).ToArray();
            Assert.Equal([("standing", 5L), ("ownerID", 3L)], compositionRows[0].Descriptor.Columns
                .Select(column => (column.Name, column.DbType)));
            Assert.Equal([new PyReal(2.75), new PyInt(member)], compositionRows[0].Values);
            Assert.Equal([new PyReal(1.25), new PyInt(founder)], compositionRows[1].Values);
            var encodedCompositionRowset = Assert.IsType<PyObjectEx>(MarshalCodec.DecodeExact(
                MarshalCodec.Encode(compositionRowset)));
            Assert.Equal(2, encodedCompositionRowset.List.Count);
            Assert.All(encodedCompositionRowset.List, row => Assert.IsType<PyPackedRow>(row));
        }
        finally
        {
            foreach (var cleanupSchema in new[] { staticSchema, eventsSchema, schedulerSchema, relationSchema })
            {
                await using var drop = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {cleanupSchema} CASCADE");
                await drop.ExecuteNonQueryAsync();
            }
        }
    }

    [Fact]
    public void Standing_manager_service_exposes_the_reference_read_methods()
    {
        var type = typeof(CorporationService).Assembly.GetType("Eve.Services.Corporations.StandingMgrService");
        Assert.NotNull(type);
        var methods = type!.GetMethods()
            .Where(method => Attribute.IsDefined(method, typeof(MethodAttribute)))
            .Select(method => method.Name)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Subset(methods, new HashSet<string>
        {
            "GetNPCNPCStandings", "GetCharStandings", "GetCorpStandings",
            "GetStandingTransactions", "GetStandingCompositions"
        });
        Assert.Contains("GetCharStandings", methods);
    }

    [Fact]
    public void Corp_mgr_exposes_every_reference_rpc()
    {
        var service = (IService)new CorpMgrService(null!, null!);
        foreach (var method in new[]
        {
            "AuditMember", "GetAggressionSettings", "GetAggressionSettingsForCorps",
            "GetAssetInventory", "GetAssetInventoryForLocation", "GetCorporationIDForCharacter", "SearchAssets"
        }) Assert.True(service.HasMethod(method), method);
    }

    [PgFact]
    public async Task Corp_mgr_aggression_and_asset_rpcs_use_login_corporation_and_inventory_data()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Corp RPC Founder");
        var corporation = await rig.Store.CreateAsync(
            founder, new NewCorporation("RPC Assets", "RPCAS", "", "", 0.05m),
            "corp-rpc-assets-" + Guid.NewGuid().ToString("N"));
        var sde = new SdeReader(rig.Source);
        Assert.NotNull(await sde.BuildAsync());
        var itemTypes = new Eve.Inventory.ItemTypeCatalog(sde);
        var tritanium = await itemTypes.GetAsync(34)
            ?? throw new InvalidOperationException("The SDE does not contain Tritanium.");
        const long stationId = 60000001;
        long itemId;
        long deliveryItemId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            itemId = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(34, corporation.Id, stationId, Eve.Inventory.ItemFlags.CorpSAG3,
                    5, CustomName: "corporate stack"));
            deliveryItemId = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(34, corporation.Id, stationId, 62, 2, CustomName: "delivery"));
            await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(35, corporation.Id, stationId + 1, Eve.Inventory.ItemFlags.CorpSAG3,
                    7, CustomName: "second location"));
            await transaction.CommitAsync();
        }

        var service = new CorpMgrService(
            rig.Store, rig.Characters, rig.Items, itemTypes, rig.OfficeStore,
            resolveAssetLocation: id => id == stationId || id == stationId + 1 ? (30000142L, (int?)1531) : null,
            readAggressionSettings: (id, _) => ValueTask.FromResult<CorpMgrAggressionSettings?>(
                id == corporation.Id ? new CorpMgrAggressionSettings(987654321, null) : null));
        var session = new ClientSession { CharacterId = founder };
        await new CorporationLoginHook(rig.Store, rig.Characters)
            .OnCharacterEnteredAsync(session, founder, default);
        Assert.Equal(corporation.Id, session.GetInt("corpid"));
        Assert.NotEqual(0, (session.GetInt("corprole") ?? 0) & CorporationRoles.Director);
        Assert.Equal(new PyInt(corporation.Id), await service.GetCorporationIDForCharacter(Call(
            session, "GetCorporationIDForCharacter", new PyInt(founder))));

        var aggression = await service.GetAggressionSettings(Call(
            session, "GetAggressionSettings", new PyInt(corporation.Id)));
        Assert.Equal(new PyLong(987654321), Field(aggression, "_enableAfter"));
        Assert.IsType<PyNone>(Field(aggression, "_disableAfter"));
        var aggressionByCorporation = Assert.IsType<PyDict>(await service.GetAggressionSettingsForCorps(Call(
            session, "GetAggressionSettingsForCorps", new PyList([new PyInt(corporation.Id)]))));
        Assert.Equal(new PyLong(987654321), Field(Assert.Single(aggressionByCorporation.Entries).Value, "_enableAfter"));

        var locations = CheckCRowset(CachedPayload(await service.GetAssetInventory(Call(
            session, "GetAssetInventory", new PyInt(corporation.Id), new PyStr("property")))));
        var locationRows = Lines(locations);
        Assert.Equal(2, locationRows.Count());
        Assert.Contains(locationRows, row => RowValues(row)[0] == new PyLong(stationId));
        var locationValues = RowValues(locationRows.First(row => RowValues(row)[0] == new PyLong(stationId)));
        Assert.Equal(new PyLong(stationId), locationValues[0]);
        Assert.Equal(new PyLong(30000142), locationValues[1]);
        Assert.Equal(new PyInt(1531), locationValues[2]);

        var inventory = CheckCRowset(CachedPayload(await service.GetAssetInventoryForLocation(Call(
            session, "GetAssetInventoryForLocation",
            new PyInt(corporation.Id), new PyLong(stationId), new PyStr("property")))));
        var itemValues = RowValues(Assert.Single(Lines(inventory)));
        Assert.Equal(new PyLong(itemId), itemValues[0]);
        Assert.Equal(new PyInt(34), itemValues[1]);
        Assert.Equal(new PyInt(corporation.Id), itemValues[2]);
        Assert.Equal(new PyLong(stationId), itemValues[3]);
        Assert.Equal(new PyInt(Eve.Inventory.ItemFlags.CorpSAG3), itemValues[4]);
        Assert.Equal(new PyInt(5), itemValues[5]);
        Assert.Equal(new PyInt(tritanium.GroupId), itemValues[6]);
        Assert.Equal(new PyInt(tritanium.CategoryId), itemValues[7]);
        Assert.Equal(new PyWString("corporate stack"), itemValues[8]);

        var search = CheckCRowset(CachedPayload(await service.SearchAssets(Call(
            session, "SearchAssets", new PyStr("property"), new PyInt(0), new PyInt(0),
            new PyInt(34), new PyInt(3)))));
        Assert.Equal(new PyLong(stationId), RowValues(Assert.Single(Lines(search)))[0]);
        var secondLocationSearch = CheckCRowset(CachedPayload(await service.SearchAssets(Call(
            session, "SearchAssets", new PyStr("property"), new PyInt(0), new PyInt(0),
            new PyInt(35), new PyInt(7)))));
        Assert.Equal(new PyLong(stationId + 1), RowValues(Assert.Single(Lines(secondLocationSearch)))[0]);

        var deliveries = CheckCRowset(CachedPayload(await service.GetAssetInventory(Call(
            session, "GetAssetInventory", new PyInt(corporation.Id), new PyStr("deliveries")))));
        var deliveryLocation = RowValues(Assert.Single(Lines(deliveries)));
        Assert.Equal(new PyLong(stationId), deliveryLocation[0]);
        Assert.Equal(new PyInt(1), deliveryLocation[3]);
        var deliveryItems = CheckCRowset(CachedPayload(await service.GetAssetInventoryForLocation(Call(
            session, "GetAssetInventoryForLocation",
            new PyInt(corporation.Id), new PyLong(stationId), new PyStr("deliveries")))));
        Assert.Equal(new PyLong(deliveryItemId), RowValues(Assert.Single(Lines(deliveryItems)))[0]);

        var attacker = await rig.CharacterAsync("Corp RPC Attacker");
        var forgedRoles = new ClientSession { CharacterId = attacker };
        forgedRoles.Set("corpid", new PyInt(corporation.Id));
        forgedRoles.Set("corprole", new PyInt(CorporationRoles.Accountant));
        await Assert.ThrowsAsync<CorporationError>(async () => await service.GetAssetInventory(Call(
            forgedRoles, "GetAssetInventory", new PyInt(corporation.Id), new PyStr("property"))));

        var mismatched = new ClientSession { CharacterId = founder };
        mismatched.Set("corpid", new PyInt(corporation.Id + 1));
        await Assert.ThrowsAsync<CorporationError>(async () => await service.GetAssetInventory(Call(
            mismatched, "GetAssetInventory", new PyInt(corporation.Id), new PyStr("property"))));

        var member = await rig.CharacterAsync("Corp RPC Member");
        var registry = new CorpRegistryService(rig.Store, rig.Characters, () => rig.Now);
        var memberSession = new ClientSession { CharacterId = member };
        var applicationId = Assert.IsType<PyInt>(await registry.InsertApplication(Call(
            memberSession, "InsertApplication", new PyInt(corporation.Id), new PyStr("Please consider my application.")))).Value;
        await registry.UpdateApplicationOffer(Call(
            session, "UpdateApplicationOffer", new PyInt(applicationId), new PyInt(member),
            new PyInt(corporation.Id), new PyStr(""), new PyInt(6), new PyStr("")));
        await registry.UpdateApplicationOffer(Call(
            memberSession, "UpdateApplicationOffer", new PyInt(applicationId), new PyInt(member),
            new PyInt(corporation.Id), new PyStr(""), new PyInt(2), new PyStr("")));
        await new CorporationLoginHook(rig.Store, rig.Characters)
            .OnCharacterEnteredAsync(memberSession, member, default);
        Assert.Equal(corporation.Id, memberSession.GetInt("corpid"));
        await Assert.ThrowsAsync<CorporationError>(async () => await service.GetAssetInventory(Call(
            memberSession, "GetAssetInventory", new PyInt(corporation.Id), new PyStr("property"))));
    }

    [PgFact]
    public async Task Member_audit_reads_employment_and_locational_role_changes_from_storage()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var target = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var corp = await rig.Store.CreateAsync(founder,new("Audit Access","AUDAC","","",0m),"audit-access");
        var application = await rig.Store.ApplyAsync(target,corp.Id,"");
        rig.Now += 1000;
        await rig.Store.RespondAsync(founder,application,6,"","");
        await rig.Store.RespondAsync(target,application,2,"","");
        var joined = Py.FileTimeFromUnixMs(rig.Now);
        rig.Now += 1000;
        var targetMember = (await rig.Store.MemberAsync(target))!;
        const long query = 1L << 20;
        const long take = 1L << 13;
        await rig.Store.UpdateMemberAsync(founder,targetMember with
        {
            Masks = new RoleMasks(AtHq:query,GrantableOther:take)
        });
        var changed = Py.FileTimeFromUnixMs(rig.Now);
        var ceo = new ClientSession { CharacterId = founder };
        ceo.Set("corpid",new PyInt(corp.Id));
        var audit = new CorpMgrService(rig.ReopenStore(),rig.Characters);
        async Task<PyTuple> Read(long from,long to) => Assert.IsType<PyTuple>(await audit.AuditMember(Call(
            ceo,"AuditMember",new PyInt(target),new PyLong(from),new PyLong(to),new PyInt(10))));

        var history = await Read(joined,changed + 10_000);
        var notice = RowValues(Assert.Single(Lines(history.Items[0])));
        Assert.Equal(new PyLong(joined),notice[1]);
        Assert.Equal(new PyInt(44),notice[2]);
        Assert.Equal(new PyInt(corp.Id),notice[4]);
        var roles = Lines(history.Items[1]).Select(RowValues).ToArray();
        Assert.Equal(2,roles.Length);
        Assert.Contains(roles,row => row[3] == PyBool.False && row[4] == new PyLong(0) && row[5] == new PyLong(query));
        Assert.Contains(roles,row => row[3] == PyBool.True && row[4] == new PyLong(0) && row[5] == new PyLong(take));
        Assert.All(roles,row =>
        {
            Assert.Equal(new PyLong(changed),row[2]);
            Assert.Equal(new PyInt(founder),row[6]);
        });
        Assert.Empty(Lines((await Read(joined + 1,changed + 1)).Items[0]));
    }

    [PgFact]
    public async Task Member_audit_reads_departures_even_when_the_join_is_outside_the_page()
    {
        await using var rig = await Rig.CreateAsync();
        const long npcCorporationId = 1000044;
        await rig.SeedNpcCorporationAsync(npcCorporationId);
        var founder = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var target = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var corporation = await rig.Store.CreateAsync(founder, new("Departure Audit", "DEPAU", "", "", 0m), "departure-audit");
        var application = await rig.Store.ApplyAsync(target, corporation.Id, "");
        rig.Now += 1000;
        await rig.Store.RespondAsync(founder, application, 6, "", "");
        await rig.Store.RespondAsync(target, application, 2, "", "");
        var joined = Py.FileTimeFromUnixMs(rig.Now);

        rig.Now += 1000;
        await rig.Store.LeaveAsync(target, npcCorporationId);
        var left = Py.FileTimeFromUnixMs(rig.Now);
        var session = new ClientSession { CharacterId = founder };
        session.Set("corpid", new PyInt(corporation.Id));
        var manager = (IService)new CorpMgrService(rig.ReopenStore(), rig.Characters);

        async Task<IReadOnlyList<PyValue>> Read(long from, long to, int count)
        {
            var result = Assert.IsType<PyTuple>(await manager.CallAsync(Call(session, "AuditMember",
                new PyInt(target), new PyLong(from), new PyLong(to), new PyInt(count))));
            return Lines(result.Items[0]).ToArray();
        }

        var departureOnly = RowValues(Assert.Single(await Read(joined + 1, left + 1, 10)));
        Assert.Equal(new PyLong(left), departureOnly[1]);
        Assert.Equal(new PyInt(14), departureOnly[2]);
        Assert.Equal(new PyInt(corporation.Id), departureOnly[4]);

        var history = await Read(joined, left + 1, 10);
        Assert.Equal(2, history.Count);
        Assert.Equal(new PyInt(14), RowValues(history[0])[2]);
        Assert.Equal(new PyInt(44), RowValues(history[1])[2]);
        Assert.NotEqual(RowValues(history[0])[0], RowValues(history[1])[0]);
        Assert.Equal(new PyInt(14), RowValues(Assert.Single(await Read(joined, left + 1, 1)))[2]);
        Assert.Empty(await Read(joined + 1, left, 10));
    }

    [PgFact]
    public async Task Member_audit_merges_application_and_ceo_events_after_reopening()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var target = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var corporation = await rig.Store.CreateAsync(founder, new("Audit History", "AUDHI", "", "", 0m), "audit-history");
        var founderSession = new ClientSession { CharacterId = founder };
        founderSession.Set("corpid", new PyInt(corporation.Id));
        var successorSession = new ClientSession { CharacterId = target };
        successorSession.Set("corpid", new PyInt(corporation.Id));

        await rig.Store.CreateInvitationAsync(target, corporation.Id, founder);
        rig.Now += 1000;
        var application = await rig.Store.ApplyAsync(target, corporation.Id, "Application");
        var applied = Py.FileTimeFromUnixMs(rig.Now);
        rig.Now += 1000;
        Assert.Equal(application, await rig.Store.ApplyAsync(target, corporation.Id, "Updated application"));
        await rig.Store.RespondAsync(founder, application, 6, "", "");
        await rig.Store.RespondAsync(target, application, 2, "", "");
        var joined = Py.FileTimeFromUnixMs(rig.Now);

        rig.Now += 1000;
        var appointed = Py.FileTimeFromUnixMs(rig.Now);
        await rig.Store.ResignAsync(founder, target);
        await Assert.ThrowsAsync<CorporationError>(() => rig.Store.ResignAsync(founder, target));
        var manager = (IService)new CorpMgrService(rig.ReopenStore(), rig.Characters);

        async Task<PyValue[][]> Read(ClientSession viewer, long subject, long from, long to, int count)
        {
            var result = Assert.IsType<PyTuple>(await manager.CallAsync(Call(viewer, "AuditMember",
                new PyInt(subject), new PyLong(from), new PyLong(to), new PyInt(count))));
            return Lines(result.Items[0]).Select(row => RowValues(row).ToArray()).ToArray();
        }

        var rows = await Read(successorSession, target, 0, 0, 10);
        Assert.Collection(rows,
            row => { Assert.Equal(new PyInt(16), row[2]); Assert.Equal(new PyLong(appointed), row[1]); },
            row => { Assert.Equal(new PyInt(44), row[2]); Assert.Equal(new PyLong(joined), row[1]); },
            row => { Assert.Equal(new PyInt(15), row[2]); Assert.Equal(new PyLong(applied), row[1]); });
        Assert.Equal(rows.Length, rows.Select(row => row[0]).Distinct().Count());
        Assert.All(rows, row =>
        {
            Assert.Equal(new PyInt(target), row[3]);
            Assert.Equal(new PyInt(corporation.Id), row[4]);
        });

        var leftCeo = Assert.Single(await Read(successorSession, founder, appointed, appointed + 1, 10));
        Assert.Equal(new PyInt(17), leftCeo[2]);
        Assert.Equal(new PyLong(appointed), leftCeo[1]);
        Assert.Equal(new PyInt(44), Assert.Single(await Read(successorSession, target, applied, appointed, 1))[2]);
        Assert.Equal(new PyInt(15), Assert.Single(await Read(successorSession, target, applied, joined, 1))[2]);
        Assert.Empty(await Read(successorSession, target, applied + 1, joined, 10));
        Assert.Empty(await Read(founderSession, target, applied, 0, 10));
    }

    [PgFact]
    public async Task Corporation_lookup_reads_the_requested_owner_for_both_integer_types()
    {
        await using var rig = await Rig.CreateAsync();
        const long currentId = 1000044;
        const long requestedId = 1000045;
        await rig.SeedNpcCorporationAsync(currentId);
        await rig.SeedNpcCorporationAsync(requestedId);
        var character = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var session = new ClientSession { CharacterId = character };
        var manager = (IService)new CorpMgrService(rig.Store, rig.Characters);

        foreach (var argument in new PyValue[] { new PyInt(requestedId), new PyLong(requestedId) })
        {
            var row = await manager.CallAsync(Call(session, "GetCorporations", argument));
            Assert.Equal(new PyInt(requestedId), RowField(row, "corporationID"));
            var info = await manager.CallAsync(Call(session, "GetPublicInfo", argument));
            Assert.Equal(new PyInt(requestedId), Field(info, "corporationID"));
        }
        var current = await manager.CallAsync(Call(session, "GetPublicInfo"));
        Assert.Equal(new PyInt(currentId), Field(current, "corporationID"));
    }

    [PgFact]
    public async Task Corp_mgr_audit_member_uses_login_roles_and_stored_role_history()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Audit RPC Founder");
        var memberId = await rig.CharacterAsync("Audit RPC Member");
        var corporation = await rig.Store.CreateAsync(
            founder, new NewCorporation("RPC Audit", "RPCAU", "", "", 0.05m),
            "corp-rpc-audit-" + Guid.NewGuid().ToString("N"));
        var application = await rig.Store.ApplyAsync(memberId, corporation.Id, "Join");
        await rig.Store.RespondAsync(founder, application, 6, "Join", "");
        await rig.Store.RespondAsync(memberId, application, 2, "Join", "");

        var member = (await rig.Store.MemberAsync(memberId))!;
        await rig.Store.UpdateMembersAsync(founder,
            [member with { Masks = member.Masks with { Roles = CorporationRoles.Accountant } }]);

        var auditReads = 0;
        var service = new CorpMgrService(
            rig.Store, rig.Characters,
            readAuditEvents: (corpId, targetId, _, _, _, _) =>
            {
                auditReads++;
                IReadOnlyList<CorpMgrAuditEvent> events =
                [
                    new CorpMgrAuditEvent(77, Py.FileTimeFromUnixMs(rig.Now), 3, targetId, corpId)
                ];
                return ValueTask.FromResult(events);
            });
        var login = new CorporationLoginHook(rig.Store, rig.Characters);
        var founderSession = new ClientSession { CharacterId = founder };
        await login.OnCharacterEnteredAsync(founderSession, founder, default);

        var response = Assert.IsType<PyTuple>(await service.AuditMember(Call(
            founderSession, "AuditMember", new PyInt(memberId), new PyLong(0), new PyLong(0), new PyInt(10))));
        var eventsRowset = response.Items[0];
        var eventValues = RowValues(Assert.Single(Lines(eventsRowset)));
        Assert.Equal(new PyLong(77), eventValues[0]);
        Assert.Equal(new PyInt(3), eventValues[2]);
        Assert.Equal(new PyInt(memberId), eventValues[3]);
        Assert.Equal(new PyInt(corporation.Id), eventValues[4]);

        var roleValues = RowValues(Assert.Single(Lines(response.Items[1])));
        Assert.Equal(new PyInt(memberId), roleValues[0]);
        Assert.Equal(new PyInt(corporation.Id), roleValues[1]);
        Assert.Equal(PyBool.False, roleValues[3]);
        Assert.Equal(new PyLong(0), roleValues[4]);
        Assert.Equal(new PyLong(CorporationRoles.Accountant), roleValues[5]);
        Assert.Equal(new PyInt(founder), roleValues[6]);

        var memberSession = new ClientSession { CharacterId = memberId };
        await login.OnCharacterEnteredAsync(memberSession, memberId, default);
        var denied = Assert.IsType<PyTuple>(await service.AuditMember(Call(
            memberSession, "AuditMember", new PyInt(memberId), new PyLong(0), new PyLong(0), new PyInt(10))));
        Assert.Empty(Lines(denied.Items[0]));
        Assert.Empty(Lines(denied.Items[1]));
        Assert.Equal(1, auditReads);
    }


    [PgFact]
    public async Task Corp_mgr_audit_member_rechecks_persisted_auditor_role_after_login()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Audit role Founder");
        var auditorId = await rig.CharacterAsync("Audit role Member");
        var targetId = await rig.CharacterAsync("Audit role Target");
        var corporation = await rig.Store.CreateAsync(
            founder, new NewCorporation("Audit role", "AUDIT", "", "", 0.05m),
            "corp-audit-role-" + Guid.NewGuid().ToString("N"));

        foreach (var characterId in new[] { auditorId, targetId })
        {
            var application = await rig.Store.ApplyAsync(characterId, corporation.Id, "Join");
            await rig.Store.RespondAsync(founder, application, 6, "Join", "");
            await rig.Store.RespondAsync(characterId, application, 2, "Join", "");
        }

        var auditor = (await rig.Store.MemberAsync(auditorId))!;
        await rig.Store.UpdateMembersAsync(founder,
            [auditor with { Masks = auditor.Masks with { Roles = 4096 } }]);
        var login = new CorporationLoginHook(rig.Store, rig.Characters);
        var session = new ClientSession { CharacterId = auditorId };
        await login.OnCharacterEnteredAsync(session, auditorId, default);
        Assert.NotEqual(0L, (session.GetInt("corprole") ?? 0) & 4096);

        var auditReads = 0;
        var service = new CorpMgrService(rig.Store, rig.Characters,
            readAuditEvents: (_, _, _, _, _, _) =>
            {
                auditReads++;
                return ValueTask.FromResult<IReadOnlyList<CorpMgrAuditEvent>>([]);
            });
        var authorized = await service.AuditMember(Call(
            session, "AuditMember", new PyInt(targetId), new PyLong(0), new PyLong(0), new PyInt(10)));
        Assert.Empty(Lines(Assert.IsType<PyTuple>(authorized).Items[0]));
        Assert.Equal(1, auditReads);

        auditor = (await rig.Store.MemberAsync(auditorId))!;
        await rig.Store.UpdateMembersAsync(founder,
            [auditor with { Masks = auditor.Masks with { Roles = 0 } }]);

        var refused = await service.AuditMember(Call(
            session, "AuditMember", new PyInt(targetId), new PyLong(0), new PyLong(0), new PyInt(10)));
        Assert.Empty(Lines(Assert.IsType<PyTuple>(refused).Items[0]));
        Assert.Equal(1, auditReads);
    }

    [Fact]
    public async Task Aggression_settings_accept_the_set_of_uncached_corporations()
    {
        var service = new CorpMgrService(null!, null!, readAggressionSettings: (_, _) =>
            ValueTask.FromResult<CorpMgrAggressionSettings?>(new(0, null)));
        var response = await service.GetAggressionSettingsForCorps(Call(new ClientSession(),
            "GetAggressionSettingsForCorps", PyValue.PythonSet([new PyInt(41), new PyLong(42)])));
        Assert.Equal(new PyValue[] { new PyLong(41), new PyLong(42) },
            Assert.IsType<PyDict>(response).Entries.Select(entry => entry.Key));
    }

    [Fact]
    public async Task Corp_mgr_aggression_reads_every_requested_corporation_and_validates_identifiers()
    {
        var service = new CorpMgrService(null!, null!, readAggressionSettings: (_, _) =>
            ValueTask.FromResult<CorpMgrAggressionSettings?>(new(0, null)));
        var ids = Enumerable.Range(1, 501).Select(id => (PyValue)new PyLong(id)).ToArray();
        var result = Assert.IsType<PyDict>(await service.GetAggressionSettingsForCorps(
            Call(new ClientSession(), "GetAggressionSettingsForCorps", PyValue.PythonSet(ids))));

        Assert.Equal(ids, result.Entries.Select(entry => entry.Key));
        var malformedShape = await Assert.ThrowsAsync<CorporationError>(() => service.GetAggressionSettingsForCorps(
            Call(new ClientSession(),"GetAggressionSettingsForCorps",new PyStr("not-a-list"))).AsTask());
        Assert.Equal("CORPMGR_BULK_ARGUMENT_INVALID",malformedShape.Code);
        var malformedId = await Assert.ThrowsAsync<CorporationError>(() => service.GetAggressionSettingsForCorps(
            Call(new ClientSession(),"GetAggressionSettingsForCorps",new PyList([new PyInt(1),new PyReal(2.0)]))).AsTask());
        Assert.Equal("CORPMGR_CORPORATION_ID_INVALID",malformedId.Code);
        var negativeId = await Assert.ThrowsAsync<CorporationError>(() => service.GetAggressionSettingsForCorps(
            Call(new ClientSession(),"GetAggressionSettingsForCorps",new PyList([new PyInt(-1)]))).AsTask());
        Assert.Equal("CORPMGR_CORPORATION_ID_INVALID",negativeId.Code);
    }

    [Fact]
    public async Task Mutual_war_invite_mgr_exposes_reference_routes_and_callback_shapes()
    {
        long pendingOwner = 0;
        (long From, long To)? sent = null;
        (long From, long To)? withdrawn = null;
        (long From, long To, bool Accepts)? response = null;
        (long Owner, bool Blocked)? blockChange = null;
        var service = new MutualWarInviteMgrService(
            readPendingInvites: (owner, _) =>
            {
                pendingOwner = owner;
                IReadOnlyList<MutualWarInvite> invites =
                [
                    new MutualWarInvite(8001, owner, 10),
                    new MutualWarInvite(8002, owner, 20)
                ];
                return ValueTask.FromResult(invites);
            },
            readInvitesBlocked: (owner, _) => ValueTask.FromResult(owner is 7001 or 8002),
            sendInvite: (_, from, to, _) =>
            {
                sent = (from, to);
                return ValueTask.CompletedTask;
            },
            withdrawInvite: (_, from, to, _) =>
            {
                withdrawn = (from, to);
                return ValueTask.CompletedTask;
            },
            respondToInvite: (_, from, to, accepts, _) =>
            {
                response = (from, to, accepts);
                return ValueTask.CompletedTask;
            },
            setInvitesBlocked: (_, owner, blocked, _) =>
            {
                blockChange = (owner, blocked);
                return ValueTask.CompletedTask;
            });
        var rpc = (IService)service;
        foreach (var method in new[]
        {
            "GetPendingInvitesForSession", "IsCorpInvitesBlockedPlayer", "RespondToInviteByPlayer",
            "SendInviteByPlayer", "SetInvitesBlockedByPlayer", "WithdrawInviteByPlayer"
        }) Assert.True(rpc.HasMethod(method), method);

        var session = new ClientSession();
        session.Set("allianceID", new PyLong(7001));
        session.Set("allianceid", new PyLong(7002));
        session.Set("corpid", new PyLong(7003));

        var invites = Assert.IsType<PyList>(await service.GetPendingInvitesForSession(
            Call(session, "GetPendingInvitesForSession")));
        Assert.Equal(7001, pendingOwner);
        Assert.Equal(2, invites.Items.Count);
        Assert.Equal(new PyInt(8002), Field(invites.Items[0], "fromOwnerID"));
        Assert.Equal(new PyLong(20), Field(invites.Items[0], "sentDate"));
        Assert.Equal(new PyInt(1), await service.IsCorpInvitesBlockedPlayer(
            Call(session, "IsCorpInvitesBlockedPlayer")));

        Assert.IsType<PyNone>(await service.SendInviteByPlayer(
            Call(session, "SendInviteByPlayer", new PyInt(8002))));
        Assert.Null(sent);
        Assert.IsType<PyNone>(await service.SendInviteByPlayer(
            Call(session, "SendInviteByPlayer", new PyInt(8003))));
        Assert.Equal((7001L, 8003L), sent);

        Assert.IsType<PyNone>(await service.WithdrawInviteByPlayer(
            Call(session, "WithdrawInviteByPlayer", new PyInt(8004))));
        Assert.Equal((7001L, 8004L), withdrawn);
        Assert.IsType<PyNone>(await service.RespondToInviteByPlayer(
            Call(session, "RespondToInviteByPlayer", new PyInt(8005), PyBool.True)));
        Assert.Equal((8005L, 7001L, true), response);
        Assert.IsType<PyNone>(await service.SetInvitesBlockedByPlayer(
            Call(session, "SetInvitesBlockedByPlayer", PyBool.True)));
        Assert.Equal((7001L, true), blockChange);

        var unconfigured = new MutualWarInviteMgrService();
        foreach (var method in new[] { "GetPendingInvitesForSession", "IsCorpInvitesBlockedPlayer" })
        {
            var unavailable = await Assert.ThrowsAsync<InvalidOperationException>(async () => await ((IService)unconfigured).CallAsync(
                Call(session, method)));
            Assert.Equal("The mutual war invitation provider is missing.", unavailable.Message);
        }
        foreach (var method in new[] { "SendInviteByPlayer", "WithdrawInviteByPlayer", "RespondToInviteByPlayer", "SetInvitesBlockedByPlayer" })
        {
            var unavailable = await Assert.ThrowsAsync<InvalidOperationException>(async () => await ((IService)unconfigured).CallAsync(
                Call(session, method, new PyInt(8002), PyBool.True)));
            Assert.Equal("The mutual war invitation provider is missing.", unavailable.Message);
        }

        var sendAttempted = false;
        var sendWithoutBlockReader = new MutualWarInviteMgrService(sendInvite: (_, _, _, _) =>
        {
            sendAttempted = true;
            return ValueTask.CompletedTask;
        });
        var missingBlockCheck = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await sendWithoutBlockReader.SendInviteByPlayer(Call(session, "SendInviteByPlayer", new PyInt(8002))));
        Assert.Equal("The mutual war invitation provider is missing.", missingBlockCheck.Message);
        Assert.False(sendAttempted);
    }

    [Fact]
    public void Corporation_service_exposes_reference_methods()
    {
        var service = (IService)new CorporationService(null!, null!);
        foreach (var method in new[]
        {
            "CreateMedal", "SetMedalStatus", "GetAllCorpMedals", "GetRecipientsOfMedal",
            "GiveMedalToCharacters", "GetMedalDetails", "GetMedalsReceived", "GetCorpInfo",
            "GetEmployementRecordAndCharacterTransfers", "GetEmploymentRecord"
        }) Assert.True(service.HasMethod(method), method);
    }

    [PgFact]
    public async Task Corporation_employment_and_transfer_rpc_returns_the_history_rowset_and_empty_transfers()
    {
        await using var rig = await Rig.CreateAsync();
        var characterId = await rig.CharacterAsync("Employment RPC Character");
        var session = new ClientSession { CharacterId = characterId };
        var service = new CorporationService(rig.Store, rig.Characters);

        var result = Assert.IsType<PyTuple>(await service.GetEmployementRecordAndCharacterTransfers(
            Call(session, "GetEmployementRecordAndCharacterTransfers", new PyInt(characterId))));

        Assert.Single(Lines(result.Items[0]));
        Assert.Empty(Assert.IsType<PyList>(result.Items[1]).Items);
    }

    [Fact]
    public async Task Wars_info_manager_returns_reference_wire_shapes_from_relations()
    {
        await using var rig = await Rig.CreateAsync();
        var schema = "wars_" + Guid.NewGuid().ToString("N")[..12];
        var relationSchema = schema + "_relations";
        var schedulerSchema = schema + "_scheduler";
        var eventsSchema = schema + "_events";
        try
        {
            await Eve.Scheduler.DurableScheduler.MigrateAsync(rig.Source, schedulerSchema);
            await Eve.Events.EventBus.MigrateAsync(rig.Source, eventsSchema);
            await Eve.Relations.RelationStore.MigrateAsync(rig.Source, relationSchema);

            var scheduler = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, schema: schedulerSchema);
            var events = new Eve.Events.EventBus(rig.Source, scheduler, schema: eventsSchema);
            var relations = new Eve.Relations.RelationStore(rig.Source, scheduler, events, relationSchema);

            const long attacker = 990001;
            const long defender = 990002;
            const long secondDefender = 990003;
            const long ally = 990004;
            const long ownerWithoutWars = 990005;
            const long structure = 990006;
            const long legacyOwner = 990007;
            const long legacyDefender = 990008;
            const long legacyStructure = 990009;
            var now = rig.Now;
            var firstDeclared = now - 20_000;
            var firstStarted = now - 10_000;
            var secondDeclared = now - 5_000;

            await using (var connection = await rig.Source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                var first = await relations.SetAsync(connection, transaction, Eve.Relations.RelationKinds.War.Name,
                    attacker, defender, 25, "test",
                    attrs: new
                    {
                        timeDeclared = firstDeclared,
                        timeStarted = firstStarted,
                        mutual = false,
                        openForAllies = true,
                        warHQID = structure,
                        billID = 77,
                        reasonStarted = 1,
                    });
                Assert.NotNull(first);

                var second = await relations.SetAsync(connection, transaction, Eve.Relations.RelationKinds.War.Name,
                    attacker, secondDefender, 50, "test",
                    attrs: new
                    {
                        timeDeclared = secondDeclared,
                        timeStarted = now,
                        timeFinished = now + 1_000,
                        mutual = true,
                        openForAllies = false,
                        warHQID = structure,
                        reasonEnded = 4,
                    });
                Assert.NotNull(second);

                await relations.SetAsync(connection, transaction, Eve.Relations.RelationKinds.WarAlly.Name,
                    ally, first!.RelationId, 0, "test",
                    attrs: new { side = "defender" });

                var legacy = await relations.SetAsync(connection, transaction, Eve.Relations.RelationKinds.War.Name,
                    legacyOwner, legacyDefender, 0, "test",
                    attrs: new { warHQ = legacyStructure, timeDeclared = now - 2_000, timeStarted = now });
                Assert.NotNull(legacy);

                await transaction.CommitAsync();
            }

            var service = new WarsInfoMgrService(relations, () => rig.Now);
            var attackerSession = new ClientSession();
            var ownerResult = CachedPayload(await service.GetWarsByOwnerID(
                Call(attackerSession, "GetWarsByOwnerID", new PyInt(attacker))));
            var rowset = Assert.IsType<PyObjectEx>(ownerResult);
            Assert.Equal(ObjectExKind.Ex2, rowset.Kind);
            var ownerRows = rowset.List.Select(row => Assert.IsType<PyPackedRow>(row)).ToArray();
            Assert.Equal(2, ownerRows.Length);
            Assert.Equal(17, ownerRows[0].Values.Count);
            Assert.Equal(new PyInt(0), ownerRows[0].Values[9]);
            Assert.Equal(new PyInt(1), ownerRows[0].Values[11]);
            Assert.Equal(new PyInt(1), ownerRows[0].Values[12]);
            Assert.Equal(new PyInt(1), ownerRows[0].Values[15]);
            Assert.Equal(PyValue.None, ownerRows[0].Values[4]);
            Assert.Equal(new PyInt(1), ownerRows[1].Values[9]);
            Assert.Equal(new PyInt(0), ownerRows[1].Values[11]);
            Assert.Equal(new PyInt(0), ownerRows[1].Values[12]);
            Assert.Equal(new PyLong(Eve.Services.Py.FileTimeFromUnixMs(firstDeclared)), ownerRows[0].Values[3]);
            Assert.Equal(new PyLong(Eve.Services.Py.FileTimeFromUnixMs(firstStarted)), ownerRows[0].Values[7]);

            var alliesByOwner = Assert.IsType<PyDict>(await service.GetWarsByOwners(
                Call(attackerSession, "GetWarsByOwners",
                    new PyList([new PyInt(attacker), new PyInt(ally), new PyInt(ownerWithoutWars)]))));
            var attackerWars = Assert.IsType<PyDict>(alliesByOwner.Entries.Single(entry => entry.Key == new PyInt(attacker)).Value);
            Assert.Equal(2, attackerWars.Entries.Count);
            var allyWars = Assert.IsType<PyDict>(alliesByOwner.Entries.Single(entry => entry.Key == new PyInt(ally)).Value);
            Assert.Single(allyWars.Entries);
            Assert.Empty(Assert.IsType<PyDict>(alliesByOwner.Entries.Single(entry => entry.Key == new PyInt(ownerWithoutWars)).Value).Entries);
            var negativeOwnerWars = Assert.IsType<PyDict>(await service.GetWarsByOwners(
                Call(attackerSession, "GetWarsByOwners", new PyList([new PyInt(-1)]))));
            Assert.Empty(Assert.IsType<PyDict>(Assert.Single(negativeOwnerWars.Entries).Value).Entries);

            var defenderSession = new ClientSession();
            defenderSession.Set("corporationID", new PyInt(defender));
            var assistance = Assert.IsType<PyList>(await service.GetWarsRequiringAssistance(
                Call(defenderSession, "GetWarsRequiringAssistance")));
            var assistanceWar = Assert.Single(assistance.Items);
            Assert.Equal(new PyInt(1), Field(assistanceWar, "openForAllies"));
            Assert.Empty(Assert.IsType<PyList>(await service.GetWarsRequiringAssistance(
                Call(defenderSession, "GetWarsRequiringAssistance", new PyInt(-1)))).Items);

            long Id(PyValue value) => value switch
            {
                PyInt integer => integer.Value,
                PyLong integer => integer.Value,
                _ => throw new Xunit.Sdk.XunitException($"Unexpected ID value type: {value.GetType().Name}"),
            };
            var top50 = CachedPayload(await service.GetTop50(
                Call(attackerSession, "GetTop50", new PyInt(Id(ownerRows[1].Values[0]) + 1))));
            var topRows = Assert.IsType<PyObjectEx>(top50).List.Select(row => Assert.IsType<PyPackedRow>(row)).ToArray();
            Assert.Equal(2, topRows.Length);
            Assert.Equal(ownerRows[1].Values[0], topRows[0].Values[0]);
            var negativeTop50 = CachedPayload(await service.GetTop50(
                Call(attackerSession, "GetTop50", new PyInt(-1))));
            Assert.Empty(Assert.IsType<PyObjectEx>(negativeTop50).List);

            var publicInfos = Assert.IsType<PyList>(await service.GetPublicWarInfo(
                Call(attackerSession, "GetPublicWarInfo", new PyList([ownerRows[0].Values[0]]))));
            var publicInfo = Assert.Single(publicInfos.Items);
            Assert.Equal(new PyStr("util.KeyVal"), Assert.IsType<PyObject>(publicInfo).Name);
            Assert.Equal(ownerRows[0].Values[0], Field(publicInfo, "warID"));
            Assert.Empty(Assert.IsType<PyList>(await service.GetPublicWarInfo(
                Call(attackerSession, "GetPublicWarInfo", new PyList([new PyInt(long.MaxValue)])))).Items);

            var structureWars = Assert.IsType<PyList>(await service.GetWarsForStructure(
                Call(attackerSession, "GetWarsForStructure", new PyInt(structure))));
            Assert.Equal(2, structureWars.Items.Count);
            Assert.Equal(ownerRows[1].Values[0], Field(structureWars.Items[0], "warID"));

            var legacyRows = Assert.IsType<PyObjectEx>(CachedPayload(await service.GetWarsByOwnerID(
                Call(attackerSession, "GetWarsByOwnerID", new PyInt(legacyOwner)))));
            var legacyRow = Assert.IsType<PyPackedRow>(Assert.Single(legacyRows.List));
            Assert.Equal(new PyInt(legacyStructure), legacyRow.Values[14]);
            var legacyInfo = Assert.Single(Assert.IsType<PyList>(await service.GetPublicWarInfo(
                Call(attackerSession, "GetPublicWarInfo", new PyList([legacyRow.Values[0]])))).Items);
            Assert.Equal(PyValue.None, Field(legacyInfo, "warHQID"));
            Assert.Equal(new PyInt(legacyStructure), Field(legacyInfo, "warHQ"));
            Assert.Empty(Assert.IsType<PyList>(await service.GetWarsForStructure(
                Call(attackerSession, "GetWarsForStructure", new PyInt(legacyStructure)))).Items);
        }
        finally
        {
            foreach (var cleanupSchema in new[] { eventsSchema, schedulerSchema, relationSchema })
            {
                await using var drop = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {cleanupSchema} CASCADE");
                await drop.ExecuteNonQueryAsync();
            }
        }
    }

    [Fact]
    public void Wars_info_manager_exposes_the_six_reference_methods()
    {
        var type = typeof(CorporationService).Assembly.GetType("Eve.Services.Corporations.WarsInfoMgrService");
        Assert.NotNull(type);
        var methods = type!.GetMethods()
            .Where(method => Attribute.IsDefined(method, typeof(MethodAttribute)))
            .Select(method => method.Name)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Equal(new HashSet<string>
        {
            "GetWarsByOwnerID", "GetWarsByOwners", "GetWarsRequiringAssistance",
            "GetTop50", "GetPublicWarInfo", "GetWarsForStructure",
        }, methods);
    }

    [PgFact]
    public async Task Vote_manager_replaces_ballots_and_uses_live_share_weight()
    {
        await using var rig = await Rig.CreateAsync();
        var schema = "vote_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await CorporationStore.MigrateAsync(rig.Source,schema);

            var store = new CorporationStore(rig.Source,rig.Characters,rig.Wallets,rig.Transactions,rig.Skills,() => rig.Now,schema);
            var founder = await rig.CharacterAsync("Vote Founder");
            var member = await rig.CharacterAsync("Vote Member");
            await rig.SetSkillAsync(member,Rig.CorporationManagementSkillId,0);
            var corporation = await store.CreateAsync(founder,new("Vote Works","VOTE","","",0m),"vote-manager");
            var application = await store.ApplyAsync(member,corporation.Id,"");
            await store.RespondAsync(founder,application,6,"","");
            await store.RespondAsync(member,application,2,"","");

            var service = new VoteManagerService(store);
            var resolvedVotes = new List<long>();
            store.VoteCaseResolved += (_,voteCaseId) => resolvedVotes.Add(voteCaseId);
            var founderSession = new ClientSession { CharacterId = founder };
            founderSession.Set("corporationID",new PyInt(corporation.Id));
            founderSession.Set("corpid",new PyInt(corporation.Id));
            var memberSession = new ClientSession { CharacterId = member };
            memberSession.Set("corporationID",new PyInt(corporation.Id));
            memberSession.Set("corpid",new PyInt(corporation.Id));
            ValueTask<PyValue> Rpc(ClientSession session,string method,params PyValue[] args)
            {
                var call = Call(session,method,args);
                return method switch
                {
                    "GetVoteCasesByCorporation" => service.GetVoteCasesByCorporation(call),
                    "GetVoteCase" => service.GetVoteCase(call),
                    "GetVoteCaseOptions" => service.GetVoteCaseOptions(call),
                    "GetVotes" => service.GetVotes(call),
                    "CanViewVotes" => service.CanViewVotes(call),
                    "CanRunForCEO" => service.CanRunForCEO(call),
                    "InsertVoteCase" => service.InsertVoteCase(call),
                    "InsertVote" => service.InsertVote(call),
                    "GetCorpSanctionedActions" => service.GetCorpSanctionedActions(call),
                    "ActivateSanctionedAction" => service.ActivateSanctionedAction(call),
                    _ => throw new Xunit.Sdk.XunitException($"Unexpected vote RPC: {method}"),
                };
            }
            ValueTask<PyValue> FounderRpc(string method,params PyValue[] args) => Rpc(founderSession,method,args);
            ValueTask<PyValue> MemberRpc(string method,params PyValue[] args) => Rpc(memberSession,method,args);
            var registry = (IService)new CorpRegistryService(store,rig.Characters,() => rig.Now);
            ValueTask<PyValue> SharesRpc(ClientSession session,string method,params PyValue[] args) =>
                registry.CallAsync(Call(session,method,args));
            var initialCompanyShares = Assert.Single(Lines(await SharesRpc(founderSession,"GetSharesByShareholder",new PyInt(1))));
            Assert.Equal(new PyInt(1000),RowValues(initialCompanyShares)[2]);
            Assert.IsType<PyNone>(await SharesRpc(founderSession,"MoveCompanyShares",
                new PyInt(corporation.Id),new PyInt(founder),new PyInt(1000)));

            var caseId = Assert.IsType<PyInt>(await FounderRpc("InsertVoteCase",
                new PyWString("General vote"),new PyWString("Choose"),new PyInt(4),
                new PyList([new PyWString("For"),new PyWString("Against"),new PyWString("Abstain")]),new PyInt(1))).Value;

            async Task AssertVoteInputRefused(string expectedCode, params PyValue[] args)
            {
                var error = await Assert.ThrowsAsync<CorporationError>(async () =>
                    await FounderRpc("InsertVoteCase", args));
                Assert.Equal(expectedCode, error.Code);
            }
            await AssertVoteInputRefused("CORPORATION_INVALID_VOTE_ARGUMENT",
                new PyWString(new string('T', 501)),new PyWString("Description"),new PyInt(4),
                new PyList([new PyWString("For"),new PyWString("Against")]),new PyInt(1));
            await AssertVoteInputRefused("CORPORATION_INVALID_VOTE_ARGUMENT",
                new PyWString("Title"),new PyWString(new string('D', 1001)),new PyInt(4),
                new PyList([new PyWString("For"),new PyWString("Against")]),new PyInt(1));
            await AssertVoteInputRefused("CORPORATION_INVALID_VOTE_OPTIONS",
                new PyWString("Title"),new PyWString("Description"),new PyInt(4),
                new PyList([new PyWString(new string('O', 101)),new PyWString("Against")]),new PyInt(1));

            Assert.IsType<PyNone>(await SharesRpc(founderSession,"MovePrivateShares",
                new PyInt(corporation.Id),new PyInt(member),new PyInt(400)));
            var memberShares = Assert.Single(Lines(await SharesRpc(memberSession,"GetSharesByShareholder",new PyInt(0))));
            Assert.Equal(new PyInt(member),RowValues(memberShares)[0]);
            Assert.Equal(new PyInt(400),RowValues(memberShares)[2]);
            var shareholderBalances = ShareholderBalances(await SharesRpc(founderSession,"GetShareholders",new PyInt(corporation.Id)));
            Assert.Equal(1000,shareholderBalances.Values.Sum());
            Assert.Equal(600,shareholderBalances[founder]);
            Assert.Equal(400,shareholderBalances[member]);
            Assert.Equal(PyBool.False,await MemberRpc("CanRunForCEO"));
            await using (var skillConnection = await rig.Source.OpenConnectionAsync())
            await using (var skillTransaction = await skillConnection.BeginTransactionAsync())
            {
                await rig.Skills.GrantAsync(skillConnection,skillTransaction,member,
                    [new Eve.Skills.CharacterSkill(3363,1,250)]);
                await skillTransaction.CommitAsync();
            }
            Assert.Equal(PyBool.True,await MemberRpc("CanViewVotes",new PyInt(corporation.Id)));
            Assert.Equal(PyBool.True,await MemberRpc("CanRunForCEO"));
            Assert.Equal(PyBool.False,await FounderRpc("CanRunForCEO"));
            var memberCaseId = Assert.IsType<PyInt>(await MemberRpc("InsertVoteCase",
                new PyWString("Member vote"),new PyWString("Shareholder can create"),new PyInt(4),
                new PyList([new PyWString("For"),new PyWString("Against")]),new PyInt(1))).Value;
            Assert.True(memberCaseId > 0);
            var cases = Assert.IsType<PyDict>(await MemberRpc("GetVoteCasesByCorporation",new PyInt(corporation.Id)));
            Assert.Equal(2,cases.Entries.Count);
            var openByStatus = Assert.IsType<PyDict>(await MemberRpc("GetVoteCasesByCorporation",new PyInt(corporation.Id),new PyInt(2)));
            var openEntry = Assert.Single(openByStatus.Entries);
            Assert.Equal(new PyInt(2),openEntry.Key);
            Assert.Equal(2,Lines(openEntry.Value).Count);
            var closedByStatus = Assert.IsType<PyDict>(await MemberRpc("GetVoteCasesByCorporation",new PyInt(corporation.Id),new PyInt(1)));
            var closedEntry = Assert.Single(closedByStatus.Entries);
            Assert.Equal(new PyInt(1),closedEntry.Key);
            Assert.Empty(Lines(closedEntry.Value));
            Assert.Equal(new PyInt(caseId),RowField(await MemberRpc("GetVoteCase",new PyInt(corporation.Id),new PyInt(caseId)),"voteCaseID"));
            var generalOptions = Lines(await MemberRpc("GetVoteCaseOptions",new PyInt(corporation.Id),new PyInt(caseId)));
            Assert.Equal(3,generalOptions.Count);
            Assert.Equal(new PyInt(0),Assert.IsType<PyList>(generalOptions[0]).Items[1]);
            Assert.Equal(new PyInt(1),Assert.IsType<PyList>(generalOptions[1]).Items[1]);

            Assert.IsType<PyNone>(await MemberRpc("InsertVote",new PyInt(corporation.Id),new PyInt(caseId),new PyInt(0)));
            Assert.IsType<PyNone>(await SharesRpc(memberSession,"MovePrivateShares",
                new PyInt(corporation.Id),new PyInt(founder),new PyInt(100)));
            Assert.IsType<PyNone>(await MemberRpc("InsertVote",new PyInt(corporation.Id),new PyInt(caseId),new PyInt(1)));
            Assert.Equal((1L,300L),await ReadBallot(member));
            Assert.IsType<PyNone>(await FounderRpc("InsertVote",new PyInt(corporation.Id),new PyInt(caseId),new PyInt(0)));
            Assert.Equal((0L,700L),await ReadBallot(founder));
            var personalBallot = Assert.IsType<PyList>(Assert.Single(Lines(await MemberRpc("GetVotes",new PyInt(caseId)))));
            Assert.Equal(new PyInt(1),personalBallot.Items[0]);

            async Task<(long OptionId,long VotingPower)> ReadBallot(long shareholderId)
            {
                await using var query = rig.Source.CreateCommand($"SELECT option_id,voting_power FROM {schema}.vote_ballots WHERE vote_case_id=$1 AND shareholder_id=$2");
                query.Parameters.AddWithValue(caseId);
                query.Parameters.AddWithValue(shareholderId);
                await using var reader = await query.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                return (reader.GetInt64(0),reader.GetInt64(1));
            }

            var itemId = 987654321L;
            const long typeId = 15001;
            var unlockId = Assert.IsType<PyInt>(await FounderRpc("InsertVoteCase",
                new PyWString("Unlock blueprint"),new PyWString("Unlock"),new PyInt(6),
                Py.Tuple(
                    Py.Tuple(new PyWString("UI/Corporations/CorporationWindow/Politics/UnlockItem"),
                        Py.Dict(("item",new PyInt(typeId)))),
                    Py.Tuple(new PyWString("UI/Corporations/CorporationWindow/Politics/DontUnlockItem"),
                        Py.Dict(("item",new PyInt(typeId)))),
                    new PyInt(itemId),new PyInt(typeId),new PyInt(60000001)),
                new PyInt(1))).Value;
            var optionRows = Lines(await MemberRpc("GetVoteCaseOptions",new PyInt(corporation.Id),new PyInt(unlockId)));
            Assert.Equal(2,optionRows.Count);
            Assert.Equal(new PyInt(itemId),Assert.IsType<PyList>(optionRows[0]).Items[3]);
            Assert.Equal(new PyInt(0),Assert.IsType<PyList>(optionRows[1]).Items[3]);
            Assert.IsType<PyNone>(await MemberRpc("InsertVote",new PyInt(corporation.Id),new PyInt(unlockId),new PyInt(0)));

            Assert.IsType<PyNone>(await SharesRpc(founderSession,"MovePrivateShares",
                new PyInt(corporation.Id),new PyInt(member),new PyInt(50)));
            rig.Now += 86_400_001L;
            async Task<PyValue[]> ClosedTallies()
            {
                var response = await MemberRpc("GetVoteCaseOptions",new PyInt(corporation.Id),new PyInt(caseId));
                var header = Assert.IsType<PyList>(Field(response,"header"));
                var tallyIndex = header.Items.ToList().FindIndex(column => Eve.Macho.JsSemantics.StringValue(column) == "votesFor");
                Assert.True(tallyIndex >= 0);
                return Lines(response).Select(row => Assert.IsType<PyList>(row).Items[tallyIndex]).ToArray();
            }
            var expectedTallies = new PyValue[] { new PyReal(650),new PyReal(350),new PyReal(0) };
            Assert.Equal(expectedTallies,await ClosedTallies());
            var weights = (await ClosedTallies()).Select(value => Assert.IsType<PyReal>(value).Value).ToArray();
            Assert.Equal(65, weights[0] / weights.Sum() * 100, 8);
            Assert.Equal(35, weights[1] / weights.Sum() * 100, 8);
            Assert.IsType<PyNone>(await SharesRpc(founderSession,"MovePrivateShares",
                new PyInt(corporation.Id),new PyInt(member),new PyInt(25)));
            Assert.Equal(expectedTallies,await ClosedTallies());
            Assert.Single(resolvedVotes,id => id == caseId);
            await using (var legacyResolution = rig.Source.CreateCommand(
                $"UPDATE {schema}.vote_case_resolutions SET option_weights=NULL WHERE vote_case_id=$1"))
            {
                legacyResolution.Parameters.AddWithValue(caseId);
                Assert.Equal(1,await legacyResolution.ExecuteNonQueryAsync());
            }
            Assert.Equal(new PyValue[] { new PyReal(700),new PyReal(300),new PyReal(0) },await ClosedTallies());

            var pending = Assert.IsType<PyDict>(await MemberRpc("GetCorpSanctionedActions"));
            var action = Assert.Single(pending.Entries,entry => entry.Key.Equals(new PyInt(unlockId))).Value;
            Assert.Equal(new PyInt(6),Field(action,"voteType"));
            Assert.Equal(new PyInt(itemId),Field(action,"parameter"));
            Assert.Equal(new PyInt(0),Field(action,"inEffect"));
            var unapplied = Assert.Single(
                Assert.IsType<PyDict>(await FounderRpc("GetCorpSanctionedActions")).Entries,
                entry => entry.Key.Equals(new PyInt(unlockId))).Value;
            Assert.Equal(new PyInt(0),Field(unapplied,"inEffect"));

            await using (var seedClosed = rig.Source.CreateCommand($"""
                INSERT INTO {schema}.vote_cases
                    (corporation_id,creator_id,vote_case_text,description,vote_type,options_payload,option_count,
                     start_filetime,end_filetime,sanction_in_effect,sanction_expires_filetime)
                SELECT $1,$2,'Closed test case','',4,$3,2,0,1,false,0 FROM generate_series(1,21)
                """))
            {
                seedClosed.Parameters.AddWithValue(corporation.Id);
                seedClosed.Parameters.AddWithValue(founder);
                seedClosed.Parameters.AddWithValue(new byte[] { 0 });
                await seedClosed.ExecuteNonQueryAsync();
            }
            var cappedClosed = Assert.IsType<PyDict>(await MemberRpc(
                "GetVoteCasesByCorporation",new PyInt(corporation.Id),new PyInt(1)));
            Assert.Equal(20,Lines(Assert.Single(cappedClosed.Entries).Value).Count);
            var (openPage,closedPage) = await store.VoteCasePageAsync(corporation.Id,member,true);
            Assert.Empty(openPage);
            Assert.Equal(20,closedPage.Count);
            Assert.All(closedPage,vote => Assert.True(vote.EndDateTime <= store.VoteNowFiletime));
            Assert.Equal(closedPage.OrderByDescending(vote => vote.VoteCaseId),closedPage.AsEnumerable());
        }
        finally
        {
            await using var drop = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public void Vote_manager_exposes_the_fixed_client_rpc_names()
    {
        var type = typeof(CorporationService).Assembly.GetType("Eve.Services.Corporations.VoteManagerService");
        Assert.NotNull(type);
        var expectedMethods = new HashSet<string>(StringComparer.Ordinal)
        {
            "GetVoteCasesByCorporation","GetVoteCase","GetVoteCaseOptions","GetVotes","CanViewVotes",
            "CanRunForCEO","InsertVoteCase","InsertVote","GetCorpSanctionedActions","ActivateSanctionedAction"
        };
        Assert.Equal(expectedMethods,type!.GetMethods().Where(method => Attribute.IsDefined(method,typeof(MethodAttribute)))
            .Select(method => method.Name).ToHashSet(StringComparer.Ordinal));

        var service = (IService)new VoteManagerService(null!);
        Assert.All(new[]
        {
            "GetVoteCasesByCorporation","GetVoteCaseOptions","GetVotes",
            "CanViewVotes","CanRunForCEO","InsertVoteCase",
        },method => Assert.True(service.HasMethod(method),method));
    }

    [PgFact]
    public async Task Corporation_share_rpcs_move_company_and_private_shares_without_changing_supply()
    {
        await using var rig = await Rig.CreateAsync();
        var ceo = await rig.CharacterAsync("Share CEO");
        var recipient = await rig.CharacterAsync("Share Recipient");
        var otherCeo = await rig.CharacterAsync("Other Share CEO");
        var nonManager = await rig.CharacterAsync("Share Non Manager");
        var corporation = await rig.Store.CreateAsync(ceo,new("Share Works","SHARE","","",0m),"share-rpc-" + Guid.NewGuid().ToString("N"));
        var otherCorporation = await rig.Store.CreateAsync(otherCeo,new("Other Shares","OSHARE","","",0m),"other-share-rpc-" + Guid.NewGuid().ToString("N"));
        var memberApplication = await rig.Store.ApplyAsync(nonManager,corporation.Id,"");
        await rig.Store.RespondAsync(ceo,memberApplication,6,"","");
        await rig.Store.RespondAsync(nonManager,memberApplication,2,"","");
        var registry = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now);
        var registryMethods = typeof(CorpRegistryService).GetMethods()
            .Where(method => Attribute.IsDefined(method,typeof(MethodAttribute)))
            .Select(method => method.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("GetSharesByShareholder",registryMethods);
        Assert.Contains("GetShareholders",registryMethods);
        Assert.Contains("MoveCompanyShares",registryMethods);
        Assert.Contains("MovePrivateShares",registryMethods);
        var session = new ClientSession { CharacterId=ceo };
        session.Set("corporationID",new PyInt(corporation.Id));
        session.Set("corpid",new PyInt(corporation.Id));
        ValueTask<PyValue> Rpc(string method,params PyValue[] args) => registry.CallAsync(Call(session,method,args));
        var otherSession = new ClientSession { CharacterId=otherCeo };
        otherSession.Set("corporationID",new PyInt(otherCorporation.Id));
        otherSession.Set("corpid",new PyInt(otherCorporation.Id));
        ValueTask<PyValue> OtherCorpRpc(string method,params PyValue[] args) => registry.CallAsync(Call(otherSession,method,args));

        var companyShares = Assert.Single(Lines(await Rpc("GetSharesByShareholder",PyBool.True)));
        Assert.Equal(new PyInt(corporation.Id),RowValues(companyShares)[0]);
        Assert.Equal(new PyInt(corporation.Id),RowValues(companyShares)[1]);
        Assert.Equal(new PyInt(1000),RowValues(companyShares)[2]);
        Assert.Single(ShareholderRows(await Rpc("GetShareholders",new PyInt(corporation.Id))));

        Assert.IsType<PyNone>(await Rpc("MoveCompanyShares",new PyInt(corporation.Id),new PyInt(ceo),new PyInt(300)));
        Assert.IsType<PyNone>(await Rpc("MovePrivateShares",new PyInt(corporation.Id),new PyInt(recipient),new PyInt(100)));
        Assert.IsType<PyNone>(await OtherCorpRpc("MoveCompanyShares",new PyInt(otherCorporation.Id),new PyInt(ceo),new PyInt(150)));
        var personalShares = Lines(await Rpc("GetSharesByShareholder",PyBool.False));
        var personalByCorporation = personalShares.Select(RowValues).ToDictionary(
            row => Assert.IsType<PyInt>(row[1]).Value,
            row => Assert.IsType<PyInt>(row[2]).Value);
        Assert.Equal(2,personalByCorporation.Count);
        Assert.Equal(200,personalByCorporation[corporation.Id]);
        Assert.Equal(150,personalByCorporation[otherCorporation.Id]);
        var remainingCompanyShares = Assert.Single(Lines(await Rpc("GetSharesByShareholder",new PyInt(1))));
        Assert.Equal(new PyInt(corporation.Id),RowValues(remainingCompanyShares)[1]);
        Assert.Equal(new PyInt(700),RowValues(remainingCompanyShares)[2]);

        // Another issuer transfers real shares to this corporation. The owning
        // corporation must see those shares and its CEO can inspect the issuer.
        Assert.IsType<PyNone>(await OtherCorpRpc("MoveCompanyShares",new PyInt(otherCorporation.Id),new PyInt(corporation.Id),new PyInt(125)));
        var companyPortfolio = Lines(await Rpc("GetSharesByShareholder",new PyInt(1))).Select(RowValues)
            .ToDictionary(row => Assert.IsType<PyInt>(row[1]).Value,row => Assert.IsType<PyInt>(row[2]).Value);
        Assert.Equal(700,companyPortfolio[corporation.Id]);
        Assert.Equal(125,companyPortfolio[otherCorporation.Id]);
        var otherShareholders = ShareholderBalances(await Rpc("GetShareholders",new PyInt(otherCorporation.Id)));
        Assert.Single(otherShareholders);
        Assert.Equal(125,otherShareholders[corporation.Id]);
        var nonManagerSession = new ClientSession { CharacterId=nonManager };
        nonManagerSession.Set("corporationID",new PyInt(corporation.Id));
        nonManagerSession.Set("corpid",new PyInt(corporation.Id));
        await Assert.ThrowsAnyAsync<Exception>(async () => await registry.CallAsync(
            Call(nonManagerSession,"GetShareholders",new PyInt(otherCorporation.Id))));
        await Assert.ThrowsAnyAsync<Exception>(async () => await OtherCorpRpc("GetShareholders",new PyInt(corporation.Id)));
        await Assert.ThrowsAnyAsync<Exception>(async () => await registry.CallAsync(
            Call(nonManagerSession,"GetSharesByShareholder",new PyInt(1))));
        await Assert.ThrowsAnyAsync<Exception>(async () => await registry.CallAsync(
            Call(nonManagerSession,"MoveCompanyShares",new PyInt(corporation.Id),new PyInt(recipient),new PyInt(1))));
        await Assert.ThrowsAnyAsync<Exception>(async () => await OtherCorpRpc(
            "MoveCompanyShares",new PyInt(corporation.Id),new PyInt(otherCeo),new PyInt(1)));
        await Assert.ThrowsAnyAsync<Exception>(async () => await Rpc(
            "MovePrivateShares",new PyInt(corporation.Id),new PyInt(recipient),new PyInt(-1)));

        var roster = await Rpc("GetShareholders",new PyInt(corporation.Id));
        var ceoRow = ShareholderRows(roster)[ceo];
        Assert.Equal("shareholderCorporationID",ceoRow.Descriptor.Columns[2].Name);
        Assert.Equal(new PyInt(corporation.Id),ceoRow.Values[2]);
        var balances = ShareholderBalances(roster);
        Assert.Equal(1000,balances.Values.Sum());
        Assert.Equal(700,balances[corporation.Id]);
        Assert.Equal(200,balances[ceo]);
        Assert.Equal(100,balances[recipient]);
    }

    [PgFact]
    public async Task Private_share_rpc_retry_is_idempotent_and_changed_arguments_conflict()
    {
        await using var rig = await Rig.CreateAsync();
        var schema = "share_retry_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await CorporationStore.MigrateAsync(rig.Source,schema);
            var store = new CorporationStore(rig.Source,rig.Characters,rig.Wallets,rig.Transactions,rig.Skills,() => rig.Now,schema);
            var owner = await rig.CharacterAsync("Retry Share Owner");
            var recipient = await rig.CharacterAsync("Retry Share Recipient");
            var corporation = await store.CreateAsync(owner,new("Retry Shares","RTRY","","",0m),
                "share-retry-" + Guid.NewGuid().ToString("N"));
            await store.MoveCompanySharesAsync(corporation.Id,owner,owner,1000,"share-retry-seed");

            var registry = (IService)new CorpRegistryService(store,rig.Characters,() => rig.Now);
            var session = new ClientSession { CharacterId=owner };
            session.Set("corporationID",new PyInt(corporation.Id));
            session.Set("corpid",new PyInt(corporation.Id));
            ServiceCall Retry(long amount) => new()
            {
                Session=session,
                Method="MovePrivateShares",
                Args=[new PyInt(corporation.Id),new PyInt(recipient),new PyInt(amount)],
                CallId=new PyInt(812345)
            };
            var ownerBefore = Assert.Single(await store.SharesByShareholderAsync(owner,corporation.Id)).Shares;

            Assert.IsType<PyNone>(await registry.CallAsync(Retry(25)));
            Assert.IsType<PyNone>(await registry.CallAsync(Retry(25)));

            var ownerAfter = Assert.Single(await store.SharesByShareholderAsync(owner,corporation.Id)).Shares;
            var recipientAfter = Assert.Single(await store.SharesByShareholderAsync(recipient,corporation.Id)).Shares;
            Assert.Equal(ownerBefore - 25,ownerAfter);
            Assert.Equal(25,recipientAfter);

            var conflict = await Assert.ThrowsAsync<Eve.Corporations.CorporationError>(async () =>
                await registry.CallAsync(Retry(26)));
            Assert.Equal("CORPORATION_OPERATION_CONFLICT",conflict.Code);
            Assert.Equal(ownerAfter,Assert.Single(await store.SharesByShareholderAsync(owner,corporation.Id)).Shares);
            Assert.Equal(recipientAfter,Assert.Single(await store.SharesByShareholderAsync(recipient,corporation.Id)).Shares);
        }
        finally
        {
            await using var drop = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Execute_actions_give_cash_and_move_shares_through_the_share_rpc_with_short_wallet_rollback()
    {
        await using var rig = await Rig.CreateAsync();
        var ceo = await rig.CharacterAsync("Grant CEO");
        var first = await rig.CharacterAsync("Grant First");
        var second = await rig.CharacterAsync("Grant Second");
        var corporation = await rig.Store.CreateAsync(ceo,new("Grant Works","GRANT","","",0m),"grant-" + Guid.NewGuid().ToString("N"));
        foreach (var member in new[] { first,second })
        {
            var application = await rig.Store.ApplyAsync(member,corporation.Id,"");
            await rig.Store.RespondAsync(ceo,application,6,"","");
            await rig.Store.RespondAsync(member,application,2,"","");
        }

        var registry = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now);
        var session = new ClientSession { CharacterId=ceo };
        session.Set("corporationID",new PyInt(corporation.Id));
        session.Set("corpid",new PyInt(corporation.Id));
        session.Set("corpAccountKey",new PyInt(1000));
        ValueTask<PyValue> Rpc(string method,params PyValue[] args) => registry.CallAsync(Call(session,method,args));
        var fromCorpWallet = new Eve.Wallet.WalletAccount(corporation.Id,1000);
        var firstWallet = new Eve.Wallet.WalletAccount(first);
        var secondWallet = new Eve.Wallet.WalletAccount(second);
        async Task FundAsync(decimal amount,string operationKey)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await rig.Transactions.TransferAsync(connection,transaction,new Eve.Wallet.WalletAccount(ceo),fromCorpWallet,
                amount,10,"Share grant test",rig.Now,operationKey,"test");
            await transaction.CommitAsync();
        }
        async Task<Dictionary<long,long>> ShareBalancesAsync()
        {
            return ShareholderBalances(await Rpc("GetShareholders",new PyInt(corporation.Id)));
        }

        var cashActions = new PyList([
            Py.Tuple(new PyInt(4),new PyInt(6),new PyInt(10))
        ]);
        var mixedActions = new PyList([
            Py.Tuple(new PyInt(4),new PyInt(6),new PyInt(10)),
            Py.Tuple(new PyInt(4),new PyInt(7),new PyInt(100))
        ]);
        await FundAsync(15m,"share-grant-short-" + Guid.NewGuid().ToString("N"));
        var beforeCorp = await rig.Transactions.AccountBalanceAsync(fromCorpWallet);
        var beforeFirst = await rig.Transactions.AccountBalanceAsync(firstWallet);
        var beforeSecond = await rig.Transactions.AccountBalanceAsync(secondWallet);
        var targets = new PyList([new PyInt(first),new PyInt(second)]);

        var emptyTargetError = await Assert.ThrowsAsync<Eve.Corporations.CorporationError>(async () =>
            await Rpc("ExecuteActions",new PyList([]),cashActions));
        Assert.Equal("CORPORATION_INVALID_MEMBER_GRANT",emptyTargetError.Code);
        Assert.Equal(beforeCorp,await rig.Transactions.AccountBalanceAsync(fromCorpWallet));
        Assert.Equal(beforeFirst,await rig.Transactions.AccountBalanceAsync(firstWallet));
        Assert.Equal(beforeSecond,await rig.Transactions.AccountBalanceAsync(secondWallet));

        await Assert.ThrowsAsync<Eve.Wallet.InsufficientFundsException>(async () =>
            await Rpc("ExecuteActions",targets,mixedActions));
        Assert.Equal(beforeCorp,await rig.Transactions.AccountBalanceAsync(fromCorpWallet));
        Assert.Equal(beforeFirst,await rig.Transactions.AccountBalanceAsync(firstWallet));
        Assert.Equal(beforeSecond,await rig.Transactions.AccountBalanceAsync(secondWallet));
        var beforeRejectedShares = await ShareBalancesAsync();
        Assert.Equal(1000,beforeRejectedShares.Values.Sum());
        Assert.Equal(1000,beforeRejectedShares[corporation.Id]);
        Assert.DoesNotContain(first,beforeRejectedShares.Keys);
        Assert.DoesNotContain(second,beforeRejectedShares.Keys);

        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await Rpc("ExecuteActions",targets,cashActions));
        Assert.Equal(beforeCorp,await rig.Transactions.AccountBalanceAsync(fromCorpWallet));
        Assert.Equal(beforeFirst,await rig.Transactions.AccountBalanceAsync(firstWallet));
        Assert.Equal(beforeSecond,await rig.Transactions.AccountBalanceAsync(secondWallet));
        var afterRollback = await ShareBalancesAsync();
        Assert.Equal(1000,afterRollback.Values.Sum());
        Assert.Equal(1000,afterRollback[corporation.Id]);
        Assert.DoesNotContain(first,afterRollback.Keys);
        Assert.DoesNotContain(second,afterRollback.Keys);

        await FundAsync(100m,"share-grant-fund-" + Guid.NewGuid().ToString("N"));
        var afterFundingCorp = await rig.Transactions.AccountBalanceAsync(fromCorpWallet);
        var afterFundingFirst = await rig.Transactions.AccountBalanceAsync(firstWallet);
        var afterFundingSecond = await rig.Transactions.AccountBalanceAsync(secondWallet);
        Assert.IsType<PyNone>(await Rpc("ExecuteActions",targets,cashActions));
        Assert.Equal(beforeCorp + 80m,await rig.Transactions.AccountBalanceAsync(fromCorpWallet));
        Assert.Equal(beforeFirst + 10m,await rig.Transactions.AccountBalanceAsync(firstWallet));
        Assert.Equal(beforeSecond + 10m,await rig.Transactions.AccountBalanceAsync(secondWallet));
        Assert.Equal(afterFundingCorp - 20m,await rig.Transactions.AccountBalanceAsync(fromCorpWallet));
        Assert.Equal(afterFundingFirst + 10m,await rig.Transactions.AccountBalanceAsync(firstWallet));
        Assert.Equal(afterFundingSecond + 10m,await rig.Transactions.AccountBalanceAsync(secondWallet));

        Assert.IsType<PyNone>(await Rpc("MoveCompanyShares",
            new PyInt(corporation.Id),new PyInt(first),new PyInt(100)));
        Assert.IsType<PyNone>(await Rpc("MoveCompanyShares",
            new PyInt(corporation.Id),new PyInt(second),new PyInt(100)));
        var afterGrant = await ShareBalancesAsync();
        Assert.Equal(1000,afterGrant.Values.Sum());
        Assert.Equal(800,afterGrant[corporation.Id]);
        Assert.Equal(100,afterGrant[first]);
        Assert.Equal(100,afterGrant[second]);
    }

    [PgFact]
    public async Task Vote_access_is_restricted_and_unauthorized_reads_do_not_resolve_votes()
    {
        await using var rig = await Rig.CreateAsync();
        var schema = "vote_access_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await CorporationStore.MigrateAsync(rig.Source,schema);
            var store = new CorporationStore(rig.Source,rig.Characters,rig.Wallets,rig.Transactions,rig.Skills,
                () => rig.Now,schema);
            await store.SeedNpcAsync(new Eve.Sde.SdeReader(rig.Source));
            var ceo = await rig.CharacterAsync("Vote Access CEO");
            var member = await rig.CharacterAsync("Vote Access Member");
            var corporation = await store.CreateAsync(ceo,new("Vote Access","VACC","","",0m),
                "vote-access-" + Guid.NewGuid().ToString("N"));
            var application = await store.ApplyAsync(member,corporation.Id,"");
            await store.RespondAsync(ceo,application,6,"","");
            await store.RespondAsync(member,application,2,"","");
            var memberState = (await store.MemberAsync(member))!;
            await store.UpdateMemberAsync(ceo,memberState with
            {
                Masks = new RoleMasks(CorporationRoles.PersonnelManager)
            });

            var service = (IService)new VoteManagerService(store);
            ClientSession Session(long characterId)
            {
                var session = new ClientSession { CharacterId = characterId };
                session.Set("corporationID",new PyInt(corporation.Id));
                session.Set("corpid",new PyInt(corporation.Id));
                return session;
            }
            ValueTask<PyValue> VoteRpc(ClientSession session,string method,params PyValue[] args) =>
                service.CallAsync(Call(session,method,args));
            var ceoSession = Session(ceo);
            var session = Session(member);
            var voteArguments = new PyValue[]
            {
                new PyWString("Manager vote"),
                new PyWString(""),
                new PyInt(4),
                new PyList([new PyWString("For"),new PyWString("Against")]),
                new PyInt(1)
            };

            var voteCaseId = Assert.IsType<PyInt>(await VoteRpc(ceoSession,"InsertVoteCase",voteArguments)).Value;
            Assert.True(voteCaseId > 0);
            rig.Now += 86_400_001L;

            Assert.Equal(PyBool.False,await VoteRpc(session,"CanViewVotes",new PyInt(corporation.Id)));
            var deniedCases = Assert.IsType<PyDict>(await VoteRpc(session,"GetVoteCasesByCorporation",new PyInt(corporation.Id)));
            Assert.All(deniedCases.Entries,entry => Assert.Empty(Lines(entry.Value)));
            async Task<long> ResolutionCountAsync()
            {
                await using var command = rig.Source.CreateCommand(
                    $"SELECT COUNT(*) FROM {schema}.vote_case_resolutions WHERE vote_case_id=$1");
                command.Parameters.AddWithValue(voteCaseId);
                return Convert.ToInt64(await command.ExecuteScalarAsync());
            }
            Assert.Equal(0,await ResolutionCountAsync());
            Assert.IsType<PyNone>(await VoteRpc(session,"GetVoteCase",new PyInt(corporation.Id),new PyInt(voteCaseId)));
            Assert.Empty(Lines(await VoteRpc(session,"GetVoteCaseOptions",new PyInt(corporation.Id),new PyInt(voteCaseId))));
            Assert.Empty(Lines(await VoteRpc(session,"GetVotes",new PyInt(voteCaseId))));
            Assert.Equal(0,await ResolutionCountAsync());
            await Assert.ThrowsAsync<CorporationError>(async () =>
            {
                _ = await VoteRpc(session,"InsertVote",new PyInt(corporation.Id),new PyInt(voteCaseId),new PyInt(0));
            });
            await Assert.ThrowsAsync<CorporationError>(async () =>
            {
                _ = await VoteRpc(session,"InsertVoteCase",voteArguments);
            });
            Assert.Equal(0,await ResolutionCountAsync());

            await store.UpdateMemberAsync(ceo,memberState with
            {
                Masks = new RoleMasks(CorporationRoles.Director | CorporationRoles.PersonnelManager)
            });
            Assert.Equal(PyBool.True,await VoteRpc(session,"CanViewVotes",new PyInt(corporation.Id)));
            var allowedCases = Assert.IsType<PyDict>(await VoteRpc(session,"GetVoteCasesByCorporation",new PyInt(corporation.Id)));
            var closedCases = Assert.Single(allowedCases.Entries,entry => entry.Key == new PyInt(1)).Value;
            Assert.Equal(new PyInt(voteCaseId),RowValues(Assert.Single(Lines(closedCases)))[0]);
            Assert.Equal(1,await ResolutionCountAsync());
            Assert.True(Assert.IsType<PyInt>(await VoteRpc(session,"InsertVoteCase",voteArguments)).Value > 0);
        }
        finally
        {
            await using var command = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Corporation_votes_apply_official_sanctions_and_restore_roles_after_failed_votes()
    {
        await using var rig = await Rig.CreateAsync();
        var schema = "vote_effects_" + Guid.NewGuid().ToString("N")[..12];
        var blueprintEffects = new List<(long CorporationId,long ItemId,long TypeId,long LocationId,bool Locked)>();
        Task RecordBlueprintLock(Npgsql.NpgsqlConnection connection,Npgsql.NpgsqlTransaction transaction,
            long corporationId,long itemId,long typeId,long locationId,bool locked,CancellationToken cancellationToken)
        {
            Assert.NotNull(connection);
            Assert.NotNull(transaction);
            cancellationToken.ThrowIfCancellationRequested();
            blueprintEffects.Add((corporationId,itemId,typeId,locationId,locked));
            return Task.CompletedTask;
        }

        try
        {
            await CorporationStore.MigrateAsync(rig.Source,schema);
            var store = new CorporationStore(rig.Source,rig.Characters,rig.Wallets,rig.Transactions,rig.Skills,
                () => rig.Now,schema,RecordBlueprintLock);
            await store.SeedNpcAsync(new Eve.Sde.SdeReader(rig.Source));
            var ceo = await rig.CharacterAsync("Vote CEO");
            var candidate = await rig.CharacterAsync("Vote Candidate");
            var target = await rig.CharacterAsync("Vote Target");
            var targetCharacter = (await rig.Characters.GetAsync(target))!;
            var expectedNpcCorporationId = Eve.Characters.CreationCatalog
                .ResolveSchool(targetCharacter.SchoolId,targetCharacter.RaceId)!.CorporationId;
            var corporation = await store.CreateAsync(ceo,new("Vote Effects","VEFX","","",0m),"vote-effects-" + Guid.NewGuid().ToString("N"));
            foreach (var member in new[] { candidate,target })
            {
                var application = await store.ApplyAsync(member,corporation.Id,"");
                await store.RespondAsync(ceo,application,6,"","");
                await store.RespondAsync(member,application,2,"","");
            }
            var targetRecord = (await store.MemberAsync(target))!;
            await store.UpdateMemberAsync(ceo,targetRecord with { Masks=new RoleMasks(CorporationRoles.PersonnelManager) });
            await using (var connection = await rig.Source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await rig.Skills.GrantAsync(connection,transaction,candidate,[new Eve.Skills.CharacterSkill(3363,1,250)]);
                await transaction.CommitAsync();
            }

            var registry = (IService)new CorpRegistryService(store,rig.Characters,() => rig.Now);
            var sessions = new CharacterSessions();
            var login = new CorporationLoginHook(store,rig.Characters);
            var votes = (IService)new VoteManagerService(store,sessions,rig.Characters,login);
            store.CeoVoteResolved += (corpId,change) => VoteManagerService.NotifyCeoVoteResolvedAsync(sessions,login,corpId,change);
            var sinks = new Dictionary<long,PacketSink>();
            ClientSession Session(long characterId)
            {
                var sink = new PacketSink();
                sinks.Add(characterId,sink);
                var session = new ClientSession(sink) { CharacterId=characterId };
                session.Set("corporationID",new PyInt(corporation.Id));
                session.Set("corpid",new PyInt(corporation.Id));
                sessions.Enter(characterId,session);
                return session;
            }
            var ceoSession = Session(ceo);
            var candidateSession = Session(candidate);
            var targetSession = Session(target);
            ValueTask<PyValue> ShareRpc(ClientSession session,string method,params PyValue[] args) =>
                registry.CallAsync(Call(session,method,args));
            ValueTask<PyValue> VoteRpc(ClientSession session,string method,params PyValue[] args) =>
                votes.CallAsync(Call(session,method,args));
            async Task<long> CreateVote(ClientSession session,string title,int voteType,PyValue options)
            {
                var result = await VoteRpc(session,"InsertVoteCase",new PyWString(title),new PyWString(title),
                    new PyInt(voteType),options,new PyInt(1));
                return Assert.IsType<PyInt>(result).Value;
            }
            async Task CastVote(ClientSession session,long voteCaseId,long optionId)
            {
                Assert.IsType<PyNone>(await VoteRpc(session,"InsertVote",new PyInt(corporation.Id),
                    new PyInt(voteCaseId),new PyInt(optionId)));
            }
            async Task CloseVote(ClientSession session)
            {
                rig.Now += 86_400_001L;
                _ = await VoteRpc(session,"GetVoteCasesByCorporation",new PyInt(corporation.Id));
            }
            async Task<Dictionary<long,long>> SharesAsync(ClientSession session)
            {
                return ShareholderBalances(await ShareRpc(session,"GetShareholders",new PyInt(corporation.Id)));
            }

            var createShares = await CreateVote(ceoSession,"Create shares",2,Py.Tuple(
                Py.Tuple(new PyWString("UI/Corporations/CorporationWindow/Politics/CreateShares"),
                    Py.Dict(("shares",new PyInt(200)))),
                Py.Tuple(new PyWString("UI/Corporations/CorporationWindow/Politics/DoNotCreateShares")),
                new PyInt(200),PyNone.Instance,PyNone.Instance));
            await CastVote(ceoSession,createShares,0);
            await CloseVote(ceoSession);
            var pendingShares = Assert.IsType<PyDict>(await VoteRpc(ceoSession,"GetCorpSanctionedActions"));
            Assert.Contains(pendingShares.Entries,entry => entry.Key.Equals(new PyInt(createShares)));
            var pendingCreateShares = Assert.Single(pendingShares.Entries,
                entry => entry.Key.Equals(new PyInt(createShares))).Value;
            Assert.Equal(new PyInt(2),Field(pendingCreateShares,"voteType"));
            Assert.Equal(new PyInt(0),Field(pendingCreateShares,"inEffect"));
            Assert.Equal(new PyInt(0),Field(pendingCreateShares,"actedUpon"));
            Assert.IsType<PyNone>(Field(pendingCreateShares,"timeActedUpon"));
            Assert.IsType<PyNone>(Field(pendingCreateShares,"timeRescended"));
            var appliedAt = store.VoteNowFiletime;
            Assert.IsType<PyNone>(await VoteRpc(ceoSession,"ActivateSanctionedAction",new PyInt(createShares)));
            ceoSession.RunAfterResponse();
            var issued = await ShareRpc(ceoSession,"GetCorporation");
            Assert.Equal(new PyInt(1200),RowField(issued,"shares"));
            var shareNotice = Assert.Single(sinks[target].Packets,p => NotificationName(p) == "OnCorporationChanged");
            var shareChange = Assert.IsType<PyDict>(NotificationArgs(shareNotice)[1]);
            Assert.Equal(new PyValue[] { new PyInt(1000),new PyInt(1200) },Assert.IsType<PyList>(
                Assert.Single(shareChange.Entries,entry => Eve.Macho.JsSemantics.StringValue(entry.Key) == "shares").Value).Items);
            var appliedShares = Assert.IsType<PyDict>(await VoteRpc(ceoSession,"GetCorpSanctionedActions"));
            var appliedCreateShares = Assert.Single(appliedShares.Entries,
                entry => entry.Key.Equals(new PyInt(createShares))).Value;
            Assert.Equal(new PyInt(1),Field(appliedCreateShares,"inEffect"));
            Assert.Equal(new PyInt(1),Field(appliedCreateShares,"actedUpon"));
            Assert.Equal(new PyLong(appliedAt),Field(appliedCreateShares,"timeActedUpon"));
            Assert.IsType<PyNone>(Field(appliedCreateShares,"timeRescended"));
            var afterIssue = await SharesAsync(ceoSession);
            Assert.Equal(1200,afterIssue.Values.Sum());
            Assert.Equal(1200,afterIssue[corporation.Id]);

            Assert.IsType<PyNone>(await ShareRpc(ceoSession,"MoveCompanyShares",new PyInt(corporation.Id),new PyInt(candidate),new PyInt(100)));
            Assert.IsType<PyNone>(await ShareRpc(ceoSession,"MoveCompanyShares",new PyInt(corporation.Id),new PyInt(target),new PyInt(700)));
            Assert.IsType<PyNone>(await ShareRpc(ceoSession,"MoveCompanyShares",new PyInt(corporation.Id),new PyInt(ceo),new PyInt(100)));
            Assert.Equal(100L,(await store.ShareholdersAsync(corporation.Id)).Single(share => share.ShareholderId==ceo).Shares);
            Assert.Equal(PyBool.True,await VoteRpc(candidateSession,"CanRunForCEO"));
            var ceoRolesBefore = (await store.MemberAsync(ceo))!.Masks;
            async Task AssertCeoVoteSuspendsIncumbent()
            {
                var duringVote = (await store.GetAsync(corporation.Id))!;
                Assert.Equal(ceo,duringVote.CeoId);
                Assert.True(duringVote.CeoRolesSuspended);
                var incumbent = (await store.MemberAsync(ceo))!;
                Assert.Equal(0L,incumbent.Masks.Roles);
                Assert.Equal(0L,incumbent.Masks.GrantableRoles);
                Assert.Equal(0L,incumbent.Masks.AtHq);
                Assert.Equal(0L,incumbent.Masks.GrantableHq);
                Assert.Equal(0L,incumbent.Masks.AtBase);
                Assert.Equal(0L,incumbent.Masks.GrantableBase);
                Assert.Equal(0L,incumbent.Masks.AtOther);
                Assert.Equal(0L,incumbent.Masks.GrantableOther);
                Assert.Equal(0,incumbent.TitleMask);
                await Assert.ThrowsAnyAsync<Exception>(async () => await ShareRpc(ceoSession,"UpdateCorporation",
                    new PyWString("Suspended CEO must not edit"),new PyWString(""),Py.Number(0.05),new PyInt(1),Py.Number(0)));
            }
            PyValue CEOOptions() => Py.Tuple(
                Py.Tuple(new PyWString("UI/Corporations/CorporationWindow/Politics/SomeoneForCEO"),
                    Py.Dict(("char",new PyInt(candidate)))),
                Py.Tuple(new PyWString("UI/Corporations/CorporationWindow/Politics/DontChangeCEO")),
                new PyInt(candidate),PyNone.Instance,PyNone.Instance);
            var audit = (IService)new CorpMgrService(store,rig.Characters);
            async Task<PyValue[]> ReadLeadershipChanges(ClientSession session, long characterId)
            {
                var response = Assert.IsType<PyTuple>(await audit.CallAsync(Call(session,"AuditMember",
                    new PyInt(characterId),new PyLong(0),new PyLong(0),new PyInt(10))));
                return Lines(response.Items[0]).Select(RowValues)
                    .Where(row => row[2] == new PyInt(16) || row[2] == new PyInt(17))
                    .Select(row => row[2]).ToArray();
            }

            var failedCeoVote = await CreateVote(candidateSession,"Failed CEO vote",0,CEOOptions());
            await AssertCeoVoteSuspendsIncumbent();
            Assert.Equal(0,(await store.MemberAsync(ceo))!.Masks.Roles);
            await CastVote(candidateSession,failedCeoVote,0);
            await CastVote(ceoSession,failedCeoVote,1);
            await CloseVote(candidateSession);
            var afterFailedCeoVote = (await store.GetAsync(corporation.Id))!;
            Assert.Equal(ceo,afterFailedCeoVote.CeoId);
            Assert.False(afterFailedCeoVote.CeoRolesSuspended);
            Assert.Equal(ceoRolesBefore,(await store.MemberAsync(ceo))!.Masks);
            Assert.Empty(await ReadLeadershipChanges(ceoSession,candidate));
            Assert.Empty(await ReadLeadershipChanges(ceoSession,ceo));
            var ceoOptions = Lines(await VoteRpc(candidateSession,"GetVoteCaseOptions",new PyInt(corporation.Id),new PyInt(failedCeoVote)));
            var candidateName = (await rig.Characters.GetAsync(candidate))!.Name;
            Assert.Contains(candidateName,Assert.IsType<PyWString>(RowValues(ceoOptions[0])[2]).Value);
            Assert.IsType<PyWString>(RowValues(ceoOptions[1])[2]);
            Assert.Equal(new PyReal(100),RowValues(ceoOptions[0])[6]);
            Assert.Equal(new PyReal(100),RowValues(ceoOptions[1])[6]);
            Assert.IsType<PyNone>(await ShareRpc(ceoSession,"UpdateCorporation",
                new PyWString("CEO restored after failed vote"),new PyWString(""),Py.Number(0.05),new PyInt(1),Py.Number(0)));

            var passedCeoVote = await CreateVote(candidateSession,"Successful CEO vote",0,CEOOptions());
            await AssertCeoVoteSuspendsIncumbent();
            await CastVote(candidateSession,passedCeoVote,0);
            foreach (var sink in sinks.Values) sink.Packets.Clear();
            await CloseVote(candidateSession);
            var afterPassedCeoVote = (await store.GetAsync(corporation.Id))!;
            Assert.Equal(candidate,afterPassedCeoVote.CeoId);
            Assert.False(afterPassedCeoVote.CeoRolesSuspended);
            Assert.Equal(new PyInt(16),Assert.Single(await ReadLeadershipChanges(candidateSession,candidate)));
            Assert.Equal(new PyInt(17),Assert.Single(await ReadLeadershipChanges(candidateSession,ceo)));
            Assert.Equal(0,(ceoSession.GetInt("corprole") ?? 0) & CorporationRoles.Director);
            Assert.Equal(CorporationRoles.Director,(candidateSession.GetInt("corprole") ?? 0) & CorporationRoles.Director);
            foreach (var sink in sinks.Values)
                Assert.Single(sink.Packets,p => NotificationName(p) == "OnCorporationChanged");
            await Assert.ThrowsAnyAsync<Exception>(async () => await ShareRpc(ceoSession,"UpdateCorporation",
                new PyWString("Former CEO must not retain authority"),new PyWString(""),Py.Number(0.05),new PyInt(1),Py.Number(0)));
            Assert.IsType<PyNone>(await ShareRpc(candidateSession,"UpdateCorporation",
                new PyWString("New CEO has authority"),new PyWString(""),Py.Number(0.05),new PyInt(1),Py.Number(0)));

            const long blueprintId = 987654321;
            const long blueprintTypeId = 15001;
            const long officeId = 60000001;
            PyValue BlueprintOptions(bool unlock) => Py.Tuple(
                Py.Tuple(new PyWString(unlock
                    ? "UI/Corporations/CorporationWindow/Politics/UnlockItem"
                    : "UI/Corporations/CorporationWindow/Politics/LockdownItem"),
                    Py.Dict(("item",new PyInt(blueprintTypeId)))),
                Py.Tuple(new PyWString(unlock
                    ? "UI/Corporations/CorporationWindow/Politics/DontUnlockItem"
                    : "UI/Corporations/CorporationWindow/Politics/DontLockdownItem"),
                    Py.Dict(("item",new PyInt(blueprintTypeId)))),
                new PyInt(blueprintId),new PyInt(blueprintTypeId),new PyInt(officeId));
            var lockVote = await CreateVote(candidateSession,"Lock blueprint",5,BlueprintOptions(false));
            Assert.Equal((corporation.Id,blueprintId,blueprintTypeId,officeId,true),Assert.Single(blueprintEffects));
            await CastVote(candidateSession,lockVote,0);
            await CloseVote(candidateSession);
            Assert.Equal((corporation.Id,blueprintId,blueprintTypeId,officeId,true),Assert.Single(blueprintEffects));
            var lockActions = Assert.IsType<PyDict>(await VoteRpc(candidateSession,"GetCorpSanctionedActions"));
            var lockAction = Assert.Single(lockActions.Entries,entry => entry.Key.Equals(new PyInt(lockVote))).Value;
            Assert.Equal(new PyInt(5),Field(lockAction,"voteType"));
            Assert.Equal(new PyInt(blueprintId),Field(lockAction,"parameter"));
            Assert.Equal(new PyInt(1),Field(lockAction,"inEffect"));
            Assert.Equal(new PyInt(1),Field(lockAction,"actedUpon"));
            Assert.IsType<PyNone>(Field(lockAction,"timeRescended"));

            var unlockVote = await CreateVote(candidateSession,"Unlock blueprint",6,BlueprintOptions(true));
            await CastVote(candidateSession,unlockVote,0);
            await CloseVote(candidateSession);
            var pendingUnlock = Assert.IsType<PyDict>(await VoteRpc(candidateSession,"GetCorpSanctionedActions"));
            Assert.Contains(pendingUnlock.Entries,entry => entry.Key.Equals(new PyInt(unlockVote)));
            Assert.Equal(new PyInt(1),Field(Assert.Single(pendingUnlock.Entries,
                entry => entry.Key.Equals(new PyInt(lockVote))).Value,"inEffect"));
            var rescindedAt = store.VoteNowFiletime;
            Assert.IsType<PyNone>(await VoteRpc(candidateSession,"ActivateSanctionedAction",new PyInt(unlockVote)));
            Assert.Equal(new[] { (corporation.Id,blueprintId,blueprintTypeId,officeId,true),(corporation.Id,blueprintId,blueprintTypeId,officeId,false) },blueprintEffects);
            var unlocked = Assert.IsType<PyDict>(await VoteRpc(candidateSession,"GetCorpSanctionedActions"));
            var rescindedLock = Assert.Single(unlocked.Entries,entry => entry.Key.Equals(new PyInt(lockVote))).Value;
            Assert.Equal(new PyInt(0),Field(rescindedLock,"inEffect"));
            Assert.Equal(new PyInt(1),Field(rescindedLock,"actedUpon"));
            Assert.Equal(Field(lockAction,"timeActedUpon"),Field(rescindedLock,"timeActedUpon"));
            Assert.Equal(new PyLong(rescindedAt),Field(rescindedLock,"timeRescended"));
            Assert.Equal(new PyLong(rescindedAt),Field(rescindedLock,"expires"));

            var expelOptions = Py.Tuple(
                Py.Tuple(new PyWString("UI/Corporations/CorporationWindow/Politics/ExpelFromCorporation"),
                    Py.Dict(("char",new PyInt(target)))),
                Py.Tuple(new PyWString("UI/Corporations/CorporationWindow/Politics/DontExpelFromCorporation"),
                    Py.Dict(("memberName",new PyWString("Vote Target")))),
                new PyInt(target),PyNone.Instance,PyNone.Instance);
            var targetRoles = (await store.MemberAsync(target))!.Masks;
            var expelCandidates = Assert.IsType<PyList>(await ShareRpc(candidateSession,"GetMemberIDsWithMoreThanAvgShares"));
            Assert.Equal(new PyValue[] { new PyInt(target) },expelCandidates.Items);
            var failedExpel = await CreateVote(candidateSession,"Failed expel",3,expelOptions);
            Assert.Equal(0,(await store.MemberAsync(target))!.Masks.Roles);
            await CastVote(candidateSession,failedExpel,0);
            await CastVote(targetSession,failedExpel,1);
            await CloseVote(candidateSession);
            Assert.Equal(targetRoles,(await store.MemberAsync(target))!.Masks);

            var passedExpel = await CreateVote(candidateSession,"Passed expel",3,expelOptions);
            await CastVote(candidateSession,passedExpel,0);
            await CloseVote(candidateSession);
            foreach (var sink in sinks.Values) sink.Packets.Clear();
            Assert.IsType<PyNone>(await VoteRpc(candidateSession,"ActivateSanctionedAction",new PyInt(passedExpel)));
            candidateSession.RunAfterResponse();
            Assert.Equal(expectedNpcCorporationId,targetSession.GetInt("corpid"));
            Assert.Single(sinks[ceo].Packets,p => NotificationName(p) == "OnCorporationMemberChanged");
            Assert.Single(sinks[target].Packets,p => NotificationName(p) == "OnCorporationMemberChanged");
            var expelled = await store.MemberAsync(target);
            Assert.NotNull(expelled);
            Assert.Equal(expectedNpcCorporationId,expelled.CorporationId);
            Assert.True((await store.GetAsync(expectedNpcCorporationId))!.IsNpc);
            Assert.Equal(700,(await SharesAsync(candidateSession))[target]);
        }
        finally
        {
            await using var drop = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Mixed_member_actions_commit_roles_and_shares_once_and_roll_back_on_failure()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var target = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var corp = await rig.Store.CreateAsync(founder,new("Member Grants","MBGRT","","",0m),"member-grants");
        var application = await rig.Store.ApplyAsync(target,corp.Id,"");
        await rig.Store.RespondAsync(founder,application,6,"","");
        await rig.Store.RespondAsync(target,application,2,"","");
        var registry = new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now);
        var session = new ClientSession { CharacterId = founder };
        ValueTask<PyValue> Execute(long callId,long roles,long shares) => registry.ExecuteActions(new ServiceCall
        {
            Session = session, Method = "ExecuteActions", CallId = new PyInt(callId),
            Args = [new PyList([new PyInt(target)]),new PyList([
                Py.Tuple(new PyInt(1),new PyStr("roles"),new PyLong(roles)),
                Py.Tuple(new PyInt(4),new PyInt(7),new PyLong(shares))
            ])]
        });

        Assert.IsType<PyNone>(await Execute(1,CorporationRoles.Accountant,1));
        Assert.IsType<PyNone>(await Execute(1,CorporationRoles.Accountant,1));
        await Assert.ThrowsAsync<CorporationError>(() => Execute(2,CorporationRoles.PersonnelManager,1000).AsTask());
        await Assert.ThrowsAsync<CorporationError>(() => Execute(3,CorporationRoles.Locational,1).AsTask());
        var reopened = rig.ReopenStore();
        Assert.Equal(CorporationRoles.Accountant,(await reopened.MemberAsync(target))!.Masks.Roles);
        var shares = (await reopened.ShareholdersAsync(corp.Id)).ToDictionary(row => row.ShareholderId,row => row.Shares);
        Assert.Equal(999,shares[corp.Id]);
        Assert.Equal(1,shares[target]);
    }

    [PgFact]
    public async Task Outside_corporation_shareholders_can_read_and_vote_using_the_case_corporation_ledger()
    {
        await using var rig = await Rig.CreateAsync();
        var schema = "external_vote_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await CorporationStore.MigrateAsync(rig.Source,schema);
            var store = new CorporationStore(rig.Source,rig.Characters,rig.Wallets,rig.Transactions,rig.Skills,() => rig.Now,schema);
            var founder = await rig.CharacterAsync("Issuer CEO");
            var outsideShareholder = await rig.CharacterAsync("Outside Shareholder");
            var issuer = await store.CreateAsync(founder,new("Issuer Corp","ISSUE","","",0m),"issuer-" + Guid.NewGuid().ToString("N"));
            var shareholderCorp = await store.CreateAsync(outsideShareholder,new("Shareholder Corp","SHOLD","","",0m),"holder-" + Guid.NewGuid().ToString("N"));

            var registry = (IService)new CorpRegistryService(store,rig.Characters,() => rig.Now);
            var sessions = new CharacterSessions();
            var issuerSink = new PacketSink();
            var holderSink = new PacketSink();
            var votes = (IService)new VoteManagerService(store,sessions);
            var founderSession = new ClientSession(issuerSink) { CharacterId=founder };
            founderSession.Set("corporationID",new PyInt(issuer.Id));
            founderSession.Set("corpid",new PyInt(issuer.Id));
            sessions.Enter(founder,founderSession);
            var founderVotes = votes.CallAsync(Call(founderSession,"InsertVoteCase",new PyWString("External holder vote"),
                new PyWString("All shareholders may vote"),new PyInt(4),
                new PyList([new PyWString("For"),new PyWString("Against")]),new PyInt(1)));
            var voteCaseId = Assert.IsType<PyInt>(await founderVotes).Value;
            Assert.IsType<PyNone>(await registry.CallAsync(Call(founderSession,"MoveCompanyShares",
                new PyInt(issuer.Id),new PyInt(outsideShareholder),new PyInt(1000))));

            var outsideSession = new ClientSession(holderSink) { CharacterId=outsideShareholder };
            outsideSession.Set("corporationID",new PyInt(shareholderCorp.Id));
            outsideSession.Set("corpid",new PyInt(shareholderCorp.Id));
            sessions.Enter(outsideShareholder,outsideSession);
            ValueTask<PyValue> VoteRpc(string method,params PyValue[] args) => votes.CallAsync(Call(outsideSession,method,args));
            var nonShareholder = await rig.CharacterAsync("Non Shareholder");
            var nonShareholderSession = new ClientSession { CharacterId=nonShareholder };
            nonShareholderSession.Set("corporationID",new PyInt(shareholderCorp.Id));
            nonShareholderSession.Set("corpid",new PyInt(shareholderCorp.Id));
            Assert.Equal(PyBool.False,await votes.CallAsync(Call(nonShareholderSession,"CanViewVotes",new PyInt(issuer.Id))));
            Assert.Equal(PyBool.True,await VoteRpc("CanViewVotes",new PyInt(issuer.Id)));
            var openCases = Assert.IsType<PyDict>(await VoteRpc("GetVoteCasesByCorporation",new PyInt(issuer.Id),new PyInt(2)));
            Assert.NotEmpty(Lines(Assert.Single(openCases.Entries).Value));
            Assert.Equal(new PyInt(voteCaseId),RowField(await VoteRpc("GetVoteCase",new PyInt(issuer.Id),new PyInt(voteCaseId)),"voteCaseID"));
            Assert.Equal(2,Lines(await VoteRpc("GetVoteCaseOptions",new PyInt(issuer.Id),new PyInt(voteCaseId))).Count);

            Assert.IsType<PyNone>(await VoteRpc("InsertVote",new PyInt(issuer.Id),new PyInt(voteCaseId),new PyInt(0)));
            Assert.Empty(holderSink.Packets);
            outsideSession.RunAfterResponse();
            var holderNotice = Assert.Single(holderSink.Packets,p => NotificationName(p) == "OnVoteCast");
            Assert.Equal("clientID",NotificationAddress(holderNotice).IdType);
            Assert.Single(issuerSink.Packets,p => NotificationName(p) == "OnVoteCast");
            rig.Now += 86_400_001L;
            Assert.IsType<PyNone>(await VoteRpc("InsertVote",new PyInt(issuer.Id),new PyInt(voteCaseId),new PyInt(1)));
            outsideSession.RunAfterResponse();
            Assert.Single(holderSink.Packets,p => NotificationName(p) == "OnVoteCast");
            Assert.Single(issuerSink.Packets,p => NotificationName(p) == "OnVoteCast");
            var ownVotes = Lines(await VoteRpc("GetVotes",new PyInt(voteCaseId)));
            var ballot = Assert.IsType<PyList>(Assert.Single(ownVotes));
            Assert.Equal(new PyInt(0),ballot.Items[0]);
            await using var query = rig.Source.CreateCommand($"SELECT shareholder_id,voting_power FROM {schema}.vote_ballots WHERE vote_case_id=$1");
            query.Parameters.AddWithValue(voteCaseId);
            await using var reader = await query.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(outsideShareholder,reader.GetInt64(0));
            Assert.Equal(1000,reader.GetInt64(1));
            Assert.False(await reader.ReadAsync());
        }
        finally
        {
            await using var drop = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Corporation_store_persists_welcome_mail_per_corporation()
    {
        await using var rig = await Rig.CreateAsync();
        var schema = "corp_welcome_mail_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await CorporationStore.MigrateAsync(rig.Source,schema);
            var store = new CorporationStore(rig.Source,rig.Characters,rig.Wallets,rig.Transactions,rig.Skills,() => rig.Now,schema);
            var founder = await rig.CharacterAsync("Welcome Mail Founder");
            var otherFounder = await rig.CharacterAsync("Other Welcome Mail Founder");
            var corporation = await store.CreateAsync(founder,new("Welcome Mail","WMAIL","","",0m),"welcome-" + Guid.NewGuid().ToString("N"));
            var otherCorporation = await store.CreateAsync(otherFounder,new("Other Welcome Mail","OWML","","",0m),"welcome-other-" + Guid.NewGuid().ToString("N"));
            const string welcomeMail = "Welcome, capsuleer! <b>Fly safe.</b>";

            await store.SetCorpWelcomeMailAsync(founder,corporation.Id,welcomeMail,(long)((PyLong)CorporationWire.Time(rig.Now)).Value);

            Assert.Equal(welcomeMail,(await store.GetCorpWelcomeMailAsync(corporation.Id)).WelcomeMail);
            Assert.Equal(string.Empty,(await store.GetCorpWelcomeMailAsync(otherCorporation.Id)).WelcomeMail);
            var reopened = new CorporationStore(rig.Source,rig.Characters,rig.Wallets,rig.Transactions,rig.Skills,() => rig.Now,schema);
            var persisted = await reopened.GetCorpWelcomeMailAsync(corporation.Id);
            Assert.Equal(welcomeMail,persisted.WelcomeMail);
            Assert.Equal(founder,persisted.CharacterId);
            Assert.Equal((long)((PyLong)CorporationWire.Time(rig.Now)).Value,persisted.ChangeFiletime);

            var outsider = await rig.CharacterAsync("Welcome Mail Outsider");
            await Assert.ThrowsAnyAsync<Exception>(() =>
                store.SetCorpWelcomeMailAsync(outsider,corporation.Id,"unauthorized",(long)((PyLong)CorporationWire.Time(rig.Now)).Value));
            Assert.Equal(welcomeMail,(await store.GetCorpWelcomeMailAsync(corporation.Id)).WelcomeMail);
        }
        finally
        {
            await using var drop = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Corp_registry_welcome_mail_rpc_returns_metadata_and_requires_personnel_manager_to_set()
    {
        await using var rig = await Rig.CreateAsync();
        var schema = "corp_welcome_rpc_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await CorporationStore.MigrateAsync(rig.Source,schema);
            var store = new CorporationStore(rig.Source,rig.Characters,rig.Wallets,rig.Transactions,rig.Skills,() => rig.Now,schema);
            var ceo = await rig.CharacterAsync("Welcome RPC CEO");
            var personnelManager = await rig.CharacterAsync("Welcome RPC Manager");
            var ordinaryMember = await rig.CharacterAsync("Welcome RPC Member");
            var corporation = await store.CreateAsync(ceo,new("Welcome RPC","WRPC","","",0m),"welcome-rpc-" + Guid.NewGuid().ToString("N"));
            foreach (var character in new[] { personnelManager,ordinaryMember })
            {
                var application = await store.ApplyAsync(character,corporation.Id,"");
                await store.RespondAsync(ceo,application,6,"","");
                await store.RespondAsync(character,application,2,"","");
            }
            var manager = (await store.MemberAsync(personnelManager))!;
            await store.UpdateMemberAsync(ceo,manager with { Masks=new RoleMasks(CorporationRoles.PersonnelManager) });

            var sessions = new CharacterSessions();
            var sinks = new Dictionary<long,PacketSink>();
            var registry = (IService)new CorpRegistryService(store,rig.Characters,() => rig.Now,characterSessions:sessions);
            Assert.True(registry.HasMethod("GetCorpWelcomeMail"));
            Assert.True(registry.HasMethod("SetCorpWelcomeMail"));
            ClientSession Session(long characterId)
            {
                var sink = new PacketSink();
                sinks[characterId] = sink;
                var session = new ClientSession(sink) { CharacterId=characterId };
                session.Set("corporationID",new PyInt(corporation.Id));
                session.Set("corpid",new PyInt(corporation.Id));
                sessions.Enter(characterId,session);
                return session;
            }

            var managerSession = Session(personnelManager);
            var emptyMail = await registry.CallAsync(Call(managerSession,"GetCorpWelcomeMail"));
            Assert.Equal("",Assert.IsType<PyWString>(Field(emptyMail,"welcomeMail")).Value);
            Assert.Same(PyNone.Instance,Field(emptyMail,"characterID"));
            Assert.Equal(new PyLong(0),Field(emptyMail,"changeDate"));
            const string welcomeMail = "Welcome to <i>New Eden</i>, capsuleer!";
            Assert.IsType<PyNone>(await registry.CallAsync(Call(managerSession,"SetCorpWelcomeMail",new PyWString(welcomeMail))));
            var savedMail = await registry.CallAsync(Call(managerSession,"GetCorpWelcomeMail"));
            Assert.Equal(welcomeMail,Assert.IsType<PyWString>(Field(savedMail,"welcomeMail")).Value);
            Assert.Equal(personnelManager,Assert.IsType<PyInt>(Field(savedMail,"characterID")).Value);
            Assert.Equal((long)((PyLong)CorporationWire.Time(rig.Now)).Value,Assert.IsType<PyLong>(Field(savedMail,"changeDate")).Value);
            Assert.Empty(sinks[personnelManager].Packets);
            managerSession.RunAfterResponse();
            Assert.Single(sinks[personnelManager].Packets,p => NotificationName(p) == "OnCorporationWelcomeMailChanged");

            var maximumWelcomeMail = new string('x',10_000);
            Assert.IsType<PyNone>(await registry.CallAsync(Call(managerSession,"SetCorpWelcomeMail",new PyWString(maximumWelcomeMail))));
            Assert.Equal(maximumWelcomeMail,Assert.IsType<PyWString>(Field(await registry.CallAsync(Call(managerSession,"GetCorpWelcomeMail")),"welcomeMail")).Value);
            var oversized = await Assert.ThrowsAsync<CorporationError>(async () =>
                await registry.CallAsync(Call(managerSession,"SetCorpWelcomeMail",new PyWString(maximumWelcomeMail + "x"))));
            Assert.Equal("CORPORATION_WELCOME_MAIL_LIMIT_EXCEEDED",oversized.Code);
            Assert.Equal(maximumWelcomeMail,Assert.IsType<PyWString>(Field(await registry.CallAsync(Call(managerSession,"GetCorpWelcomeMail")),"welcomeMail")).Value);
            Assert.IsType<PyNone>(await registry.CallAsync(Call(managerSession,"SetCorpWelcomeMail",new PyWString(welcomeMail))));

            var ordinarySession = Session(ordinaryMember);
            Assert.Equal(welcomeMail,Assert.IsType<PyWString>(Field(await registry.CallAsync(Call(ordinarySession,"GetCorpWelcomeMail")),"welcomeMail")).Value);
            await Assert.ThrowsAnyAsync<Exception>(async () =>
                await registry.CallAsync(Call(ordinarySession,"SetCorpWelcomeMail",new PyWString("unauthorized"))));
            Assert.Equal(welcomeMail,Assert.IsType<PyWString>(Field(await registry.CallAsync(Call(managerSession,"GetCorpWelcomeMail")),"welcomeMail")).Value);
        }
        finally
        {
            await using var drop = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Corp_registry_member_query_ignores_empty_queries_and_returns_matching_persisted_members()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Query Founder");
        var member = await rig.CharacterAsync("Query Member");
        var corp = await rig.Store.CreateAsync(founder,new("Query Works","QUERY","","",0.05m),"member-query");
        var application = await rig.Store.ApplyAsync(member,corp.Id,"");
        await rig.Store.RespondAsync(founder,application,6,"","");
        await rig.Store.RespondAsync(member,application,2,"","");

        var session = new ClientSession();
        session.CharacterId = founder;
        var service = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now,items:rig.Items);
        async Task<long[]> Query(IService target,PyValue criteria,bool includeImplied = false) => Assert.IsType<PyList>(await target.CallAsync(
            Call(session,"GetMemberIDsByQuery",criteria,includeImplied ? PyBool.True : PyBool.False,PyBool.False))).Items
            .Select(value => Assert.IsType<PyInt>(value).Value)
            .Order()
            .ToArray();

        Assert.Empty(await Query(service,new PyList([])));
        Assert.Empty(await Query(service,new PyList([new PyList([])])));
        var search = new PyList([
            new PyList([PyNone.Instance,new PyStr("characterID"),new PyInt(10),new PyStr("Query M*")]),
            new PyList([new PyInt(2),new PyStr("corporationID"),new PyInt(1),new PyInt(corp.Id)])
        ]);
        Assert.Equal(new[] { member },await Query(service,search));
        var reopenedService = (IService)new CorpRegistryService(rig.ReopenStore(),rig.Characters,() => rig.Now);
        Assert.Equal(new[] { member },await Query(reopenedService,search));

        var memberState = (await rig.Store.MemberAsync(member))!;
        var roleSearch = new PyList([new PyList([new PyStr("roles"),new PyInt(7),new PyLong(CorporationRoles.Accountant)])]);
        await rig.Store.UpdateMemberAsync(founder,memberState with { Masks = new RoleMasks(CorporationRoles.Director) });
        Assert.DoesNotContain(member,await Query(service,roleSearch));
        Assert.Contains(member,await Query(service,roleSearch,includeImplied:true));
        await rig.Store.UpdateMemberAsync(founder,memberState);
        await rig.Store.UpdateTitleAsync(founder,corp.Id,new CorporationTitle(2,"Tracking",
            new RoleMasks(CorporationRoles.Accountant,CorporationRoles.PersonnelManager)));
        await rig.Store.UpdateMemberAsync(founder,memberState with { TitleMask = 2 });
        const int shipType = 587;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var ship = await rig.Items.CreateAsync(connection,transaction,new Eve.Inventory.NewItem(shipType,member,60000001,4,Singleton:true));
            await rig.Characters.SetShipAsync(connection,transaction,member,ship);
            await transaction.CommitAsync();
        }
        var simple = CheckCRowset(await service.CallAsync(Call(session,"GetMemberTrackingInfoSimple")));
        var simpleRows = simple.List.Select(row => Assert.IsType<PyPackedRow>(row)).ToArray();
        Assert.Equal(2,simpleRows.Length);
        Assert.All(simpleRows,row => Assert.Equal(19,row.Values.Count));
        var tracked = Assert.Single(simpleRows,row => MemberTrackingField(row,"characterID") == new PyInt(member));
        Assert.Equal(new PyInt(corp.Id),MemberTrackingField(tracked,"corporationID"));
        Assert.IsType<PyWString>(MemberTrackingField(tracked,"title"));
        Assert.Equal(new PyLong(CorporationRoles.Accountant),MemberTrackingField(tracked,"roles"));
        Assert.Equal(new PyLong(CorporationRoles.PersonnelManager),MemberTrackingField(tracked,"grantableRoles"));
        Assert.IsType<PyNone>(MemberTrackingField(tracked,"shipTypeID"));
        Assert.Equal(new RoleMasks(),(await rig.Store.MemberAsync(member))!.Masks);
        var detailed = await service.CallAsync(Call(session,"GetMemberTrackingInfo"));
        Assert.Equal(2, CheckCRowset(detailed).List.Count);
        var detailedMember = Assert.Single(CheckCRowset(detailed).List.Cast<PyPackedRow>(),
            row => MemberTrackingField(row,"characterID") == new PyInt(member));
        Assert.Equal(new PyInt(shipType),MemberTrackingField(detailedMember,"shipTypeID"));
        await rig.Store.UpdateMemberAsync(founder,memberState);

        await rig.Store.SetVoteShareholderAsync(corp.Id,corp.Id,6);
        await rig.Store.SetVoteShareholderAsync(corp.Id,member,4);
        var aboveAverage = Assert.IsType<PyList>(await service.CallAsync(Call(session,"GetMemberIDsWithMoreThanAvgShares")));
        Assert.Empty(aboveAverage.Items);

        await rig.Store.UpdateTitleAsync(founder,corp.Id,new CorporationTitle(1,"Private title scheme",new RoleMasks()));
        var info = await service.CallAsync(Call(session,"GetInfoWindowDataForChar",new PyInt(member)));
        Assert.Equal(new PyInt(corp.Id),Field(info,"corpID"));
        Assert.Equal(new PyWString(""),Field(info,"title"));
        Assert.Same(PyNone.Instance,Field(info,"title1"));
        Assert.All(Enumerable.Range(2,15),index => Assert.Same(PyNone.Instance,Field(info,$"title{index}")));
        var suggestions = Assert.IsType<PyList>(await service.CallAsync(Call(session,"GetSuggestedTickerNames",new PyWString("Sample Works"))));
        var ticker = Assert.IsType<PyStr>(Field(suggestions.Items.Single(),"tickerName")).Value;
        Assert.Equal("SAMPL",ticker);
        Assert.Empty(Assert.IsType<PyList>(await service.CallAsync(
            Call(session,"GetSuggestedTickerNames",new PyWString("Query Works")))).Items);
    }

    private static PyValue MemberTrackingField(PyPackedRow row,string name) =>
        row.Values[Array.FindIndex(row.Descriptor.Columns.ToArray(),column => column.Name == name)];

    [PgFact]
    public async Task Corp_member_pagination_clamps_huge_page_before_offset_arithmetic()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Paged Founder");
        var corp = await rig.Store.CreateAsync(founder,new("Paged Works","PAGED","","",0.05m),"paged-members");
        var session = new ClientSession { CharacterId=founder };
        session.Set("corpid",new PyInt(corp.Id));
        var registry = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now);

        static PyTuple PageData(PyValue value)
        {
            var response = Assert.IsType<PyObjectEx>(value);
            var envelope = Assert.IsType<PyTuple>(response.Header);
            return Assert.IsType<PyTuple>(envelope.Items[1]);
        }

        var firstPage = PageData(await registry.CallAsync(Call(session,"GetMembersPaged",new PyInt(1))));
        Assert.Single(Assert.IsType<PyList>(firstPage.Items[0]).Items);
        Assert.Equal(new PyInt(1),firstPage.Items[1]);

        var other = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var join = await rig.Store.ApplyAsync(other,corp.Id,"");
        await rig.Store.RespondAsync(founder,join,6,"","");
        await rig.Store.RespondAsync(other,join,2,"","");
        var owners = Assert.IsType<PyList>(await registry.CallAsync(Call(session,"GetEveOwners")));
        Assert.Equal(new[] { founder,other },owners.Items.Select(v => Assert.IsType<PyInt>(Assert.IsType<PyPackedRow>(v).Values[0]).Value));
        var second = await rig.Store.MemberPageAsync(corp,1,1,default);
        Assert.Equal(2,second.Total);
        Assert.Equal(other,Assert.Single(second.Rows).Member.CharacterId);

        var npcMember = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]);
        var npcId = (await rig.Characters.GetAsync(npcMember))!.CorporationId;
        await rig.SeedNpcCorporationAsync(npcId);
        var npcSession = new ClientSession { CharacterId = npcMember };
        var npcOwners = Assert.IsType<PyList>(await registry.CallAsync(Call(npcSession,"GetEveOwners")));
        Assert.Equal(new PyInt(npcMember),Assert.IsType<PyPackedRow>(Assert.Single(npcOwners.Items)).Values[0]);
        var npcPage = PageData(await registry.CallAsync(Call(npcSession,"GetMembersPaged",new PyInt(1))));
        Assert.Equal(new PyInt(1),npcPage.Items[1]);
        Assert.Equal(new PyInt(npcMember),Assert.IsType<PyPackedRow>(Assert.Single(Assert.IsType<PyList>(npcPage.Items[0]).Items)).Values[0]);

        var nextPage = PageData(await registry.CallAsync(Call(session,"GetMembersPaged",new PyLong(2))));
        Assert.Empty(Assert.IsType<PyList>(nextPage.Items[0]).Items);
        Assert.Equal(new PyInt(2),nextPage.Items[1]);
        Assert.Equal(new PyInt(1),nextPage.Items[2]);

        var hugePage = PageData(await registry.CallAsync(Call(session,"GetMembersPaged",new PyInt(long.MaxValue))));
        Assert.Empty(Assert.IsType<PyList>(hugePage.Items[0]).Items);
        Assert.Equal(new PyInt(2),hugePage.Items[1]);
        Assert.Equal(new PyInt(long.MaxValue-1),hugePage.Items[2]);
    }

    [PgFact]
    public async Task Corp_registry_structure_and_mail_settings_are_role_gated_and_persisted()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Settings Founder");
        var outsider = await rig.CharacterAsync("Settings Outsider");
        var corp = await rig.Store.CreateAsync(founder,new("Settings Works","SET","","",0.05m),"corp-settings");
        var service = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now);
        var session = new ClientSession();
        session.CharacterId = founder;
        ValueTask<PyValue> Rpc(ClientSession actor,string method,params PyValue[] args) =>
            service.CallAsync(Call(actor,method,args));

        Assert.Equal(new PyInt(0),await Rpc(session,"DoesMyCorpAcceptStructures"));
        Assert.Equal(new PyInt(0),await Rpc(session,"DoesCorpRestrictCorpMails"));
        var defaultReinforce = Assert.IsType<PyTuple>(await Rpc(session,"GetStructureReinforceDefault"));
        Assert.Equal(new PyInt(255),defaultReinforce.Items[0]);
        Assert.Equal(new PyInt(20),defaultReinforce.Items[1]);

        Assert.IsType<PyNone>(await Rpc(session,"RegisterNewAcceptStructureSettings",PyBool.True));
        Assert.IsType<PyNone>(await Rpc(session,"RegisterNewCorpMailRestrictionSettings",PyBool.True));
        Assert.IsType<PyNone>(await Rpc(session,"SetStructureReinforceDefault",new PyInt(7)));
        Assert.Equal(new PyInt(1),await Rpc(session,"DoesMyCorpAcceptStructures"));
        Assert.Equal(new PyInt(1),await Rpc(session,"DoesCorpRestrictCorpMails"));
        var updated = Assert.IsType<PyTuple>(await Rpc(session,"GetStructureReinforceDefault"));
        Assert.Equal(new PyInt(255),updated.Items[0]);
        Assert.Equal(new PyInt(7),updated.Items[1]);

        var persisted = await rig.ReopenStore().GetAsync(corp.Id);
        Assert.True(persisted!.Settings.GetProperty("acceptStructures").GetBoolean());
        Assert.True(persisted.Settings.GetProperty("restrictCorpMails").GetBoolean());
        Assert.Equal(7,persisted.Settings.GetProperty("structureReinforceDefault").GetInt32());
        await Assert.ThrowsAsync<CorporationError>(async () => await Rpc(session,"SetStructureReinforceDefault",new PyInt(24)));
        await Assert.ThrowsAsync<CorporationError>(async () =>
            await Rpc(session,"SetStructureReinforceDefault",new PyReal(7.5)));
        var afterMalformed = await rig.ReopenStore().GetAsync(corp.Id);
        Assert.Equal(7,afterMalformed!.Settings.GetProperty("structureReinforceDefault").GetInt32());

        var outsiderSession = new ClientSession();
        outsiderSession.CharacterId = outsider;
        await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await Rpc(outsiderSession,"RegisterNewAcceptStructureSettings",PyBool.False));
    }

    [PgFact]
    public async Task Corp_recruitment_ads_persist_filter_notify_and_replay_by_call_id()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Recruit Founder");
        var corp = await rig.Store.CreateAsync(founder,new("Recruit Works","RECRUIT","","",0.05m),"recruit-corp");
        var sessions = new CharacterSessions();
        var sink = new PacketSink();
        var session = new ClientSession(sink);
        session.CharacterId = founder;
        session.Set("corpid",new PyInt(corp.Id));
        sessions.Enter(founder,session);
        var service = (IService)new CorpRecruitmentProxyService(rig.Store,rig.Characters,() => rig.Now,sessions);
        var createArgs = new PyValue[]
        {
            new PyInt(7),new PyInt(3),new PyInt(4),new PyWString("New pilots welcome"),
            new PyList([new PyInt(founder)]),new PyWString("Join Recruit Works"),
            new PyInt(8),new PyInt(100),new PyInt(16)
        };
        ServiceCall CreateCall() => new()
        {
            Session=session,Method="CreateRecruitmentAd",Args=createArgs,CallId=new PyInt(776)
        };

        var oversizedDescription = createArgs.ToArray();
        oversizedDescription[3] = new PyWString(new string('D',1001));
        var descriptionError = await Assert.ThrowsAsync<CorporationError>(async () =>
            await service.CallAsync(Call(session,"CreateRecruitmentAd",oversizedDescription)));
        Assert.Equal("CORPORATION_INVALID_RECRUITMENT_AD",descriptionError.Code);
        var oversizedTitle = createArgs.ToArray();
        oversizedTitle[5] = new PyWString(new string('T',41));
        var titleError = await Assert.ThrowsAsync<CorporationError>(async () =>
            await service.CallAsync(Call(session,"CreateRecruitmentAd",oversizedTitle)));
        Assert.Equal("CORPORATION_INVALID_RECRUITMENT_AD",titleError.Code);
        var excessiveDuration = createArgs.ToArray();
        excessiveDuration[0] = new PyInt(29);
        var durationError = await Assert.ThrowsAsync<CorporationError>(async () =>
            await service.CallAsync(Call(session,"CreateRecruitmentAd",excessiveDuration)));
        Assert.Equal("CORPORATION_INVALID_RECRUITMENT_DURATION",durationError.Code);

        var adId = Assert.IsType<PyInt>(await service.CallAsync(CreateCall())).Value;
        Assert.Empty(sink.Packets);
        var persisted = await rig.ReopenStore().RecruitmentAdsAsync(corp.Id);
        var stored = Assert.Single(persisted);
        Assert.Equal(adId,stored.Id);
        Assert.Equal("Join Recruit Works",stored.Title);
        Assert.Equal(new[] { founder },stored.Recruiters);
        session.RunAfterResponse();
        var createNotice = Assert.Single(sink.Packets);
        Assert.Equal("OnCorporationRecruitmentAdChanged",NotificationName(createNotice));
        Assert.Equal("ownerid",NotificationAddress(createNotice).IdType);

        var replayId = Assert.IsType<PyInt>(await service.CallAsync(CreateCall())).Value;
        Assert.Equal(adId,replayId);
        Assert.Single(await rig.ReopenStore().RecruitmentAdsAsync(corp.Id));

        var ads = Assert.IsType<PyList>(await service.CallAsync(Call(session,"GetRecruitmentAdsForCorporation")));
        var (header, line) = DecodeRow(Assert.Single(ads.Items));
        Assert.Equal(14,header.Count);
        Assert.Equal("adID", Eve.Macho.JsSemantics.StringValue(header[0]));
        Assert.Equal(new PyInt(adId),line[0]);
        Assert.Equal(new PyWString("Join Recruit Works"),line[7]);
        Assert.Equal(new PyInt(1),line[13]);
        var selectedAd = await service.CallAsync(Call(session,"GetRecruitmentAd",new PyInt(corp.Id),new PyInt(adId)));
        Assert.Equal(new PyInt(adId), RowField(selectedAd, "adID"));

        var searchArgs = new PyValue[]
        {
            new PyInt(2),new PyInt(4),PyBool.False,PyBool.False,new PyInt(0),new PyInt(0),
            new PyInt(10),Py.Number(0.1),Py.Number(0.1),new PyInt(8),new PyInt(16)
        };
        var matches = Assert.IsType<PyList>(await service.CallAsync(Call(session,"SearchCorpAds",searchArgs)));
        var match = Assert.IsType<PyTuple>(Assert.Single(matches.Items));
        Assert.Equal(2, match.Items.Count);
        Assert.Same(PyNone.Instance, match.Items[0]);
        Assert.Equal(new PyInt(adId), RowField(match.Items[1], "adID"));
        var viewer = new ClientSession { CharacterId = await rig.CharacterAsync(Guid.NewGuid().ToString("N")[..12]) };
        var recruiters = await service.CallAsync(Call(viewer,"GetRecruiters",new PyInt(adId)));
        Assert.Equal(new PyInt(founder), Assert.Single(Assert.IsType<PyList>(recruiters).Items));
        searchArgs[0] = new PyInt(8);
        Assert.Empty(Assert.IsType<PyList>(await service.CallAsync(Call(session,"SearchCorpAds",searchArgs))).Items);

        var beforeExpiry = stored.ExpiryFiletime;
        var excessiveExtension = await Assert.ThrowsAsync<CorporationError>(async () =>
            await service.CallAsync(Call(session,"UpdateRecruitmentAd",new PyInt(adId),PyNone.Instance,
                PyNone.Instance,PyNone.Instance,PyNone.Instance,PyNone.Instance,new PyInt(22))));
        Assert.Equal("CORPORATION_INVALID_RECRUITMENT_DURATION",excessiveExtension.Code);
        var oversizedUpdate = await Assert.ThrowsAsync<CorporationError>(async () =>
            await service.CallAsync(Call(session,"UpdateRecruitmentAd",new PyInt(adId),PyNone.Instance,
                PyNone.Instance,new PyWString(new string('D',1001)),PyNone.Instance,PyNone.Instance,
                new PyInt(3))));
        Assert.Equal("CORPORATION_INVALID_RECRUITMENT_AD",oversizedUpdate.Code);
        Assert.IsType<PyNone>(await service.CallAsync(Call(session,"UpdateRecruitmentAd",
            new PyInt(adId),new PyInt(4),new PyInt(8),new PyWString("Updated details"),
            new PyList([new PyInt(founder)]),new PyWString("Updated title"),new PyInt(3),
            new PyInt(4),new PyInt(200),new PyInt(32))));
        var updated = Assert.Single(await rig.ReopenStore().RecruitmentAdsAsync(corp.Id));
        Assert.Equal(4,updated.TypeMask);
        Assert.Equal(8,updated.LangMask);
        Assert.Equal("Updated details",updated.Description);
        Assert.Equal("Updated title",updated.Title);
        Assert.Equal(200,updated.MinSP);
        Assert.Equal(32,updated.OtherMask);
        Assert.Equal(beforeExpiry+3*864_000_000_000L,updated.ExpiryFiletime);

        Assert.IsType<PyNone>(await service.CallAsync(Call(session,"DeleteRecruitmentAd",new PyInt(adId))));
        Assert.Empty(await rig.ReopenStore().RecruitmentAdsAsync(corp.Id));
        Assert.IsType<PyNone>(await service.CallAsync(Call(session,"GetRecruitmentAd",new PyInt(corp.Id),new PyInt(adId))));
    }

    [PgFact]
    public async Task Corporation_recruitment_ad_enumeration_refuses_more_than_5000_rows()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Recruit Limit Founder");
        var corp = await rig.Store.CreateAsync(founder,new("Recruit Limit Works","RLW","","",0.05m),"recruit-limit-corp");
        await using (var command = rig.Source.CreateCommand($"""
            INSERT INTO {rig.CorporationSchema}.corporation_recruitment_ads
                (corporation_id,create_filetime,expiry_filetime)
            SELECT $1,1,2 FROM generate_series(1,5001)
            """))
        {
            command.Parameters.AddWithValue(corp.Id);
            await command.ExecuteNonQueryAsync();
        }

        var error = await Assert.ThrowsAsync<CorporationError>(async () =>
            await rig.Store.RecruitmentAdsAsync(token:CancellationToken.None));
        Assert.Equal("CORPORATION_RECRUITMENT_AD_LIMIT_EXCEEDED",error.Code);

        var service = (IService)new CorpRecruitmentProxyService(rig.Store,rig.Characters,() => rig.Now);
        var session = new ClientSession { CharacterId = founder };
        var searchError = await Assert.ThrowsAsync<CorporationError>(async () =>
            await service.CallAsync(Call(session,"SearchCorpAds")));
        Assert.Equal("CORPORATION_RECRUITMENT_AD_LIMIT_EXCEEDED",searchError.Code);
    }

    [PgFact]
    public async Task Corp_registry_contacts_labels_and_bulletins_persist_and_enforce_roles()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Social Founder");
        var contactId = await rig.CharacterAsync("Social Contact");
        var memberId = await rig.CharacterAsync("Social Member");
        var outsider = await rig.CharacterAsync("Social Outsider");
        var corp = await rig.Store.CreateAsync(founder,new("Social Works","SOCIAL","","",0.05m),"corp-social");
        var application = await rig.Store.ApplyAsync(memberId,corp.Id,"Join");
        await rig.Store.RespondAsync(founder,application,6,"","");
        await rig.Store.RespondAsync(memberId,application,2,"","");

        var session = new ClientSession();
        session.CharacterId = founder;
        var service = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now);
        ValueTask<PyValue> Rpc(ClientSession actor,string method,params PyValue[] args) =>
            service.CallAsync(Call(actor,method,args));
        long Integer(PyValue value) => value switch
        {
            PyInt number => number.Value,
            PyLong number => number.Value,
            _ => throw new Xunit.Sdk.XunitException($"expected integer, got {value.GetType().Name}")
        };

        Assert.Empty(Assert.IsType<PyDict>(await Rpc(session,"GetCorporateContacts")).Entries);
        Assert.IsType<PyNone>(await Rpc(session,"AddCorporateContact",new PyInt(contactId),new PyInt(-5)));
        var contacts = Assert.IsType<PyDict>(await Rpc(session,"GetContactList"));
        var contact = contacts.Entries.Single(entry => Integer(entry.Key) == contactId).Value;
        Assert.Equal(new PyInt(contactId),Field(contact,"contactID"));
        Assert.Equal(new PyInt(-5),Field(contact,"relationshipID"));
        Assert.Equal(new PyInt(0),Field(contact,"inWatchlist"));

        var labelId = Assert.IsType<PyInt>(await Rpc(session,"CreateLabel",new PyWString("Diplomats"),new PyInt(0x123456)));
        Assert.Equal(1,labelId.Value);
        var secondLabelId = Assert.IsType<PyInt>(await Rpc(session,"CreateLabel",new PyWString("Executives"),new PyInt(0x654321)));
        Assert.Equal(2,secondLabelId.Value);
        Assert.IsType<PyNone>(await Rpc(session,"AssignLabels",new PyList([new PyInt(contactId)]),labelId));
        Assert.IsType<PyNone>(await Rpc(session,"AssignLabels",new PyList([new PyInt(contactId)]),secondLabelId));
        var labels = Assert.IsType<PyDict>(await Rpc(session,"GetLabels"));
        Assert.Equal(2,labels.Entries.Count);
        var diplomat = labels.Entries.Single(entry => Integer(entry.Key) == labelId.Value).Value;
        Assert.Equal(new PyWString("Diplomats"),Field(diplomat,"name"));
        Assert.Equal(new PyInt(0x123456),Field(diplomat,"color"));
        Assert.IsType<PyNone>(await Rpc(session,"EditLabel",labelId,new PyWString("Diplomacy"),new PyInt(0x111111)));
        var editedDiplomat = Assert.IsType<PyDict>(await Rpc(session,"GetLabels")).Entries.Single(entry => Integer(entry.Key) == labelId.Value).Value;
        Assert.Equal(new PyWString("Diplomacy"),Field(editedDiplomat,"name"));
        Assert.Equal(new PyInt(0x111111),Field(editedDiplomat,"color"));
        var oversizedLabel = await Assert.ThrowsAsync<CorporationError>(async () =>
            await ((CorpRegistryService)service).CreateLabel(Call(session,"CreateLabel",new PyWString(new string('x',41)),new PyInt(0))));
        Assert.Equal("CORPORATION_CONTACT_LABEL_NAME_LIMIT_EXCEEDED",oversizedLabel.Code);
        var maxLabelName = new string('M',40);
        var maxLabelId = Assert.IsType<PyInt>(await Rpc(session,"CreateLabel",new PyWString(maxLabelName),new PyInt(0)));
        Assert.Equal(new PyWString(maxLabelName),Field(Assert.IsType<PyDict>(await Rpc(session,"GetLabels"))
            .Entries.Single(entry => Integer(entry.Key) == maxLabelId.Value).Value,"name"));
        var oversizedLabelEdit = await Assert.ThrowsAsync<CorporationError>(async () =>
            await ((CorpRegistryService)service).EditLabel(Call(session,"EditLabel",labelId,new PyWString(new string('x',41)),PyNone.Instance)));
        Assert.Equal("CORPORATION_CONTACT_LABEL_NAME_LIMIT_EXCEEDED",oversizedLabelEdit.Code);
        var diplomatAfterRefusal = Assert.IsType<PyDict>(await Rpc(session,"GetLabels")).Entries
            .Single(entry => Integer(entry.Key) == labelId.Value).Value;
        Assert.Equal(new PyWString("Diplomacy"),Field(diplomatAfterRefusal,"name"));
        Assert.Equal(PyNone.Instance,await Rpc(session,"EditLabel",maxLabelId,new PyWString(maxLabelName),PyNone.Instance));
        Assert.IsType<PyNone>(await Rpc(session,"DeleteLabel",maxLabelId));
        Assert.Equal(3,Integer(Field(Assert.IsType<PyDict>(await Rpc(session,"GetCorporateContacts"))
            .Entries.Single().Value,"labelMask")));

        var longBulletinTitle = await Assert.ThrowsAsync<CorporationError>(async () =>
            await Rpc(session,"AddBulletin",new PyWString(new string('T',101)),new PyWString("Body")));
        Assert.Equal("CORPORATION_BULLETIN_LIMIT_EXCEEDED",longBulletinTitle.Code);
        var longBulletinBody = await Assert.ThrowsAsync<CorporationError>(async () =>
            await Rpc(session,"AddBulletin",new PyWString("Title"),new PyWString(new string('B',4_001))));
        Assert.Equal("CORPORATION_BULLETIN_LIMIT_EXCEEDED",longBulletinBody.Code);
        Assert.Empty(await rig.Store.CorporationBulletinsAsync(corp.Id));
        var maxBulletinId = Assert.IsType<PyInt>(await Rpc(session,"AddBulletin",new PyWString(new string('T',100)),new PyWString(new string('B',4_000))));
        var maxBulletin = Assert.Single(await rig.Store.CorporationBulletinsAsync(corp.Id));
        Assert.Equal(new string('T',100),maxBulletin.Title);
        Assert.Equal(new string('B',4_000),maxBulletin.Body);
        Assert.IsType<PyNone>(await Rpc(session,"DeleteBulletin",maxBulletinId));
        var bulletinId = Assert.IsType<PyInt>(await Rpc(session,"AddBulletin",new PyWString("Ops"),new PyWString("Docking window")));
        var namedBulletinUpdate = Assert.IsType<PyInt>(await service.CallAsync(new ServiceCall
        {
            Session = session,
            Method = "AddBulletin",
            Args = [new PyWString("Ops updated"),new PyWString("Docking window updated")],
            Kwargs = Py.Dict(("bulletinID",bulletinId),("editDateTime",new PyLong(rig.Now + 1)))
        }));
        Assert.Equal(bulletinId,namedBulletinUpdate);
        Assert.Single(await rig.Store.CorporationBulletinsAsync(corp.Id));
        var bulletinRows = CheckCRowset(await Rpc(session,"GetBulletins"));
        Assert.Single(bulletinRows.List);
        Assert.IsType<PyPackedRow>(await Rpc(session,"GetBulletin",bulletinId));
        Assert.Equal(MarshalCodec.Encode(bulletinRows),MarshalCodec.Encode(await Rpc(session,"GetBulletinEntries")));
        var reopened = (IService)new CorpRegistryService(rig.ReopenStore(),rig.Characters,() => rig.Now);
        Assert.Single(Assert.IsType<PyDict>(await reopened.CallAsync(Call(session,"GetCorporateContacts"))).Entries);
        Assert.Single(CheckCRowset(await reopened.CallAsync(Call(session,"GetBulletins"))).List);
        var extraBulletinIds = new List<PyInt>();
        for (var index = 1; index < 9; index++)
        {
            var added = Assert.IsType<PyInt>(await Rpc(session,"AddBulletin",new PyWString($"Bulletin {index}"),new PyWString("Body")));
            extraBulletinIds.Add(added);
        }
        var concurrentAdds = await Task.WhenAll(Enumerable.Range(0,2).Select(async index =>
        {
            try
            {
                var id = await rig.Store.AddCorporationBulletinAsync(corp.Id,founder,$"Concurrent {index}","Body",null,rig.Now,rig.Now);
                return (Id:(long?)id,Code:(string?)null);
            }
            catch (CorporationError error)
            {
                return (Id:(long?)null,Code:error.Code);
            }
        }));
        var acceptedConcurrentAdd = Assert.Single(concurrentAdds,result => result.Id is not null);
        Assert.Equal("CORPORATION_BULLETIN_COUNT_EXCEEDED",Assert.Single(concurrentAdds,result => result.Code is not null).Code);
        extraBulletinIds.Add(new PyInt(acceptedConcurrentAdd.Id!.Value));
        var tooManyBulletins = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await Rpc(session,"AddBulletin",new PyWString("Eleventh"),new PyWString("Body")));
        Assert.Equal("CorpTooManyBulletins",tooManyBulletins.Error.UserErrorMessage);
        Assert.Equal(10,(await rig.Store.CorporationBulletinsAsync(corp.Id)).Count);
        await Rpc(session,"UpdateBulletin",bulletinId,new PyWString("Updated at limit"),new PyWString("Body"));
        await Rpc(session,"DeleteBulletin",extraBulletinIds[0]);
        var replacementBulletinId = Assert.IsType<PyInt>(await Rpc(session,"AddBulletin",new PyWString("Replacement"),new PyWString("Body")));
        Assert.Equal(10,(await rig.Store.CorporationBulletinsAsync(corp.Id)).Count);
        foreach (var extraBulletinId in extraBulletinIds.Skip(1).Append(replacementBulletinId))
            await Rpc(session,"DeleteBulletin",extraBulletinId);

        Assert.IsType<PyNone>(await Rpc(session,"EditCorporateContact",new PyInt(contactId),new PyInt(2)));
        var directContact = Assert.Single(await rig.Store.CorporationContactsAsync(corp.Id));
        Assert.Equal(2,directContact.RelationshipId);
        Assert.Equal(new PyInt(2),Field(Assert.IsType<PyDict>(await Rpc(session,"GetCorporateContacts"))
            .Entries.Single().Value,"relationshipID"));
        Assert.IsType<PyNone>(await Rpc(session,"EditContactsRelationshipID",new PyList([new PyInt(contactId)]),new PyInt(10)));
        Assert.Equal(new PyInt(10),Field(Assert.IsType<PyDict>(await Rpc(session,"GetCorporateContacts"))
            .Entries.Single().Value,"relationshipID"));
        Assert.IsType<PyNone>(await Rpc(session,"AssignLabels",new PyList([new PyInt(contactId)]),labelId));
        Assert.IsType<PyNone>(await Rpc(session,"AssignLabels",new PyList([new PyInt(contactId)]),secondLabelId));
        Assert.Equal(3,Integer(Field(Assert.IsType<PyDict>(await Rpc(session,"GetCorporateContacts"))
            .Entries.Single().Value,"labelMask")));
        Assert.IsType<PyNone>(await Rpc(session,"RemoveLabels",new PyList([new PyInt(contactId)]),labelId));
        Assert.Equal(new PyInt(2),Field(Assert.IsType<PyDict>(await Rpc(session,"GetCorporateContacts"))
            .Entries.Single().Value,"labelMask"));
        Assert.IsType<PyNone>(await Rpc(session,"DeleteLabel",secondLabelId));
        Assert.Equal(new PyInt(0),Field(Assert.IsType<PyDict>(await Rpc(session,"GetCorporateContacts"))
            .Entries.Single().Value,"labelMask"));
        Assert.IsType<PyNone>(await Rpc(session,"DeleteLabel",labelId));
        Assert.Empty(Assert.IsType<PyDict>(await Rpc(session,"GetLabels")).Entries);
        Assert.IsType<PyInt>(await Rpc(session,"UpdateBulletin",bulletinId,new PyWString("Ops updated"),new PyWString("Complete")));
        Assert.IsType<PyNone>(await Rpc(session,"UpdateBulletinOrder",new PyList([bulletinId])));
        Assert.IsType<PyNone>(await Rpc(session,"DeleteBulletin",bulletinId));
        Assert.Empty(CheckCRowset(await Rpc(session,"GetBulletins")).List);
        Assert.IsType<PyNone>(await Rpc(session,"RemoveCorporateContacts",new PyList([new PyInt(contactId)])));
        Assert.Empty(Assert.IsType<PyDict>(await Rpc(session,"GetCorporateContacts")).Entries);
        Assert.Empty(Assert.IsType<PyList>(await Rpc(session,"GetPendingAutoKicks")).Items);

        var memberSession = new ClientSession();
        memberSession.CharacterId = memberId;
        await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await Rpc(memberSession,"AddCorporateContact",new PyInt(contactId),new PyInt(1)));
        await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await Rpc(memberSession,"AddBulletin",new PyWString("Denied"),new PyWString("No role")));
        var memberRecord = await rig.Store.MemberAsync(memberId);
        await rig.Store.UpdateMemberAsync(founder,memberRecord! with
        {
            Masks=memberRecord.Masks with { Roles=CorporationRoles.Diplomat }
        });
        Assert.IsType<PyNone>(await Rpc(memberSession,"AddCorporateContact",new PyInt(contactId),new PyInt(1)));
        await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await Rpc(memberSession,"AddBulletin",new PyWString("Denied"),new PyWString("Still no chat role")));
        memberRecord = await rig.Store.MemberAsync(memberId);
        await rig.Store.UpdateMemberAsync(founder,memberRecord! with
        {
            Masks=memberRecord.Masks with { Roles=CorporationRoles.Diplomat | CorporationRoles.ChatManager }
        });
        Assert.IsType<PyInt>(await Rpc(memberSession,"AddBulletin",new PyWString("Manager"),new PyWString("Can post")));

        var outsiderSession = new ClientSession();
        outsiderSession.CharacterId = outsider;
        await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await Rpc(outsiderSession,"AddCorporateContact",new PyInt(contactId),new PyInt(1)));
        Assert.Equal(corp.Id,(await rig.Store.GetAsync(corp.Id))?.Id);
    }

    [PgFact]
    public async Task Corp_registry_dividends_settle_once_for_shareholders_and_members()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Dividend Founder");
        var member = await rig.CharacterAsync("Dividend Member");
        var corp = await rig.Store.CreateAsync(founder,new("Dividend Works","DIV","","",0.05m),"corp-dividend");
        var application = await rig.Store.ApplyAsync(member,corp.Id,"");
        await rig.Store.RespondAsync(founder,application,6,"","");
        await rig.Store.RespondAsync(member,application,2,"","");
        await rig.Store.SetVoteShareholderAsync(corp.Id,corp.Id,0);
        await rig.Store.SetVoteShareholderAsync(corp.Id,member,100);

        var session = new ClientSession();
        session.CharacterId = founder;
        var service = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now);
        await rig.Transactions.TransferAndCommitAsync(new Eve.Wallet.WalletAccount(founder),
            new Eve.Wallet.WalletAccount(corp.Id,1000),100m,10,"Dividend funding",rig.Now,"dividend-fund","fund");
        var memberBefore = (await rig.Wallets.GetAsync(member))!.Isk;

        ServiceCall Dividend(bool shareholders,long amount,int callId) => new()
        {
            Session=session,Method="PayoutDividend",
            Args=[shareholders ? PyBool.True : PyBool.False,new PyReal(amount)],
            CallId=new PyInt(callId)
        };
        Assert.IsType<PyNone>(await service.CallAsync(Dividend(true,100,9001)));
        Assert.Equal(0m,await rig.Transactions.AccountBalanceAsync(new Eve.Wallet.WalletAccount(corp.Id,1000)));
        Assert.Equal(memberBefore+100m,(await rig.Wallets.GetAsync(member))!.Isk);
        Assert.IsType<PyNone>(await service.CallAsync(Dividend(true,100,9001)));
        Assert.Equal(memberBefore+100m,(await rig.Wallets.GetAsync(member))!.Isk);

        await rig.Transactions.TransferAndCommitAsync(new Eve.Wallet.WalletAccount(founder),
            new Eve.Wallet.WalletAccount(corp.Id,1000),20m,10,"Dividend funding",rig.Now,"dividend-fund-members","fund");
        var founderBefore = (await rig.Wallets.GetAsync(founder))!.Isk;
        memberBefore = (await rig.Wallets.GetAsync(member))!.Isk;
        Assert.IsType<PyNone>(await service.CallAsync(Dividend(false,20,9002)));
        Assert.Equal(founderBefore+10m,(await rig.Wallets.GetAsync(founder))!.Isk);
        Assert.Equal(memberBefore+10m,(await rig.Wallets.GetAsync(member))!.Isk);

        var outgoing = (await rig.Transactions.JournalAsync(corp.Id)).Where(row => row.Reason == "Dividend").ToArray();
        Assert.Equal([-100m, -20m], outgoing.Select(row => row.Amount).Order());
        Assert.All(outgoing, row => Assert.Equal((2L, 38), (row.CounterpartyId, row.RefTypeId)));
        var incoming = (await rig.Transactions.JournalAsync(member)).Where(row => row.Reason == "Dividend").ToArray();
        Assert.Equal(2, incoming.Length);
        Assert.All(incoming, row =>
        {
            Assert.Equal((corp.Id, (long?)corp.Id, 38), (row.CounterpartyId, row.ReferenceId, row.RefTypeId));
        });
    }

    [PgFact]
    public async Task Corp_registry_recent_kill_and_loss_routes_return_crowsets()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Kill Report Founder");
        await rig.Store.CreateAsync(founder,new("Kill Report Works","KILL","","",0.05m),"corp-kill-report");
        var session = new ClientSession();
        session.CharacterId = founder;
        var service = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now);

        Assert.Empty(CheckCRowset(await service.CallAsync(Call(session,"GetRecentKills",new PyInt(10)))).List);
        Assert.Empty(CheckCRowset(await service.CallAsync(Call(session,"GetRecentLosses",new PyInt(10)))).List);
    }

    [PgFact]
    public async Task Corp_registry_recent_kill_rows_keep_the_fixed_client_columns_and_cursor()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Killmail Founder");
        var corp = await rig.Store.CreateAsync(founder,new("Killmail Works","KMAIL","","",0.05m),"corp-killmail");
        var session = new ClientSession();
        session.CharacterId = founder;
        var requests = new List<(long CorporationId,bool Losses,int Limit,long? StartKillId)>();
        var record = new PyDict([
            new(new PyStr("killID"),new PyLong(7001)),
            new(new PyStr("solarSystemID"),new PyInt(30000142)),
            new(new PyStr("victimCharacterID"),new PyInt(90000001)),
            new(new PyStr("victimCorporationID"),new PyInt(98000001)),
            new(new PyStr("finalCharacterID"),new PyInt(founder)),
            new(new PyStr("finalCorporationID"),new PyInt(corp.Id)),
            new(new PyStr("killBlob"),new PyStr("serialized")),
            new(new PyStr("killTime"),new PyLong(133700000000000000L)),
            new(new PyStr("finalSecurityStatus"),new PyReal(0.5)),
            new(new PyStr("iskLost"),new PyReal(1234.5))
        ]);
        ValueTask<IReadOnlyList<PyValue>> Read(long corporationId,bool losses,int limit,long? startKillId,CancellationToken token)
        {
            requests.Add((corporationId,losses,limit,startKillId));
            return ValueTask.FromResult<IReadOnlyList<PyValue>>([record]);
        }
        var service = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now,
            readRecentCorporationKillmails:Read);

        var tooMany = await Assert.ThrowsAsync<CorporationError>(() => service.CallAsync(
            Call(session,"GetRecentKills",new PyInt(26))).AsTask());
        Assert.Equal("CORPORATION_KILLMAIL_PAGE_LIMIT_EXCEEDED",tooMany.Code);
        var negative = await Assert.ThrowsAsync<CorporationError>(() => service.CallAsync(
            Call(session,"GetRecentLosses",new PyInt(-1))).AsTask());
        Assert.Equal("CORPORATION_KILLMAIL_PAGE_LIMIT_EXCEEDED",negative.Code);
        Assert.Empty(requests);

        var kills = CheckCRowset(await service.CallAsync(Call(session,"GetRecentKills",new PyInt(10),new PyInt(8000))));
        var kill = Assert.IsType<PyPackedRow>(Assert.Single(kills.List));
        Assert.Equal(25,kill.Values.Count);
        Assert.Equal(new PyInt(7001),kill.Values[0]);
        Assert.Equal(new PyInt(corp.Id),kill.Values[8]);
        Assert.Equal(new PyWString("serialized"),kill.Values[13]);
        Assert.Equal(new PyLong(133700000000000000L),kill.Values[14]);

        var losses = CheckCRowset(await service.CallAsync(Call(session,"GetRecentLosses",new PyInt(5),new PyInt(7000))));
        Assert.Single(losses.List);
        Assert.Equal(new[]
        {
            (corp.Id,false,10,(long?)8000),
            (corp.Id,true,5,(long?)7000)
        },requests);
    }

    [PgFact]
    public async Task Corp_registry_aggression_settings_schedule_and_persist()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Aggression Founder");
        var outsider = await rig.CharacterAsync("Aggression Outsider");
        var corp = await rig.Store.CreateAsync(founder,new("Aggression Works","AGGR","","",0.05m),"corp-aggression");
        var session = new ClientSession { CharacterId = founder };
        session.Set("corpid", new PyInt(corp.Id));
        var sessions = new CharacterSessions();
        sessions.Enter(founder, session);
        var member = new PacketSink();
        var memberSession = new ClientSession(member) { CharacterId = outsider + 1 };
        memberSession.Set("corpid", new PyInt(corp.Id));
        sessions.Enter(outsider + 1, memberSession);
        var other = new PacketSink();
        var outsiderSession = new ClientSession(other) { CharacterId = outsider };
        sessions.Enter(outsider, outsiderSession);
        var service = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now, characterSessions: sessions);
        ValueTask<PyValue> Rpc(ClientSession actor,string method,params PyValue[] args) =>
            service.CallAsync(Call(actor,method,args));

        var defaults = await Rpc(session,"GetAggressionSettings");
        Assert.Equal(new PyLong(0),Field(defaults,"_enableAfter"));
        Assert.IsType<PyNone>(Field(defaults,"_disableAfter"));
        var scheduled = await Rpc(session,"RegisterNewAggressionSettings",PyBool.False);
        Assert.Equal(new PyLong(0),Field(scheduled,"_enableAfter"));
        var due = Assert.IsType<PyLong>(Field(scheduled,"_disableAfter")).Value;
        Assert.Equal(864_000_000_000L+Assert.IsType<PyLong>(CorporationWire.Time(rig.Now)).Value,due);
        Assert.True((await rig.Store.GetAsync(corp.Id))!.FriendlyFire);
        var reopened = (IService)new CorpRegistryService(rig.ReopenStore(),rig.Characters,() => rig.Now);
        Assert.Equal(MarshalCodec.Encode(scheduled),MarshalCodec.Encode(await reopened.CallAsync(Call(session,"GetAggressionSettings"))));

        var notice = Assert.Single(member.Packets, packet => NotificationName(packet) == "OnCorpAggressionSettingsChange");
        var scheduledOnWire = MarshalCodec.Decode(MarshalCodec.Encode(scheduled));
        Assert.Equal(MarshalCodec.Encode(scheduledOnWire), MarshalCodec.Encode(Assert.Single(NotificationArgs(notice))));
        await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await Rpc(outsiderSession,"RegisterNewAggressionSettings",PyBool.True));
        Assert.Empty(other.Packets);
        Assert.Single(member.Packets, packet => NotificationName(packet) == "OnCorpAggressionSettingsChange");
    }

    [PgFact]
    public async Task Corp_registry_ally_base_cost_uses_the_reference_fallback()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Ally Cost Founder");
        await rig.Store.CreateAsync(founder,new("Ally Cost Works","ALLY","","",0.05m),"corp-ally-cost");
        var session = new ClientSession();
        session.CharacterId = founder;
        var service = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now);

        Assert.Equal(new PyInt(10_000_000),await service.CallAsync(Call(session,"CharGetAllyBaseCost")));
        long? measuredCharacter = null;
        var configured = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now,
            readCharacterAllyBaseCost:(characterId,token) =>
            {
                measuredCharacter=characterId;
                return ValueTask.FromResult(12_345_678L);
            });
        Assert.Equal(new PyInt(12_345_678),await configured.CallAsync(Call(session,"CharGetAllyBaseCost")));
        Assert.Equal(founder,measuredCharacter);

        var unselected = new ClientSession();
        Assert.Equal(new PyInt(10_000_000),await configured.CallAsync(Call(unselected,"CharGetAllyBaseCost",new PyLong(founder))));
        Assert.Equal(founder,measuredCharacter);
    }

    [PgFact]
    public async Task Corporation_war_replay_keeps_original_times_and_does_not_renotify()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Replay War Founder", 600_000_000m);
        var defender = await rig.CharacterAsync("Replay War Defender");
        var corp = await rig.Store.CreateAsync(founder,new("Replay War Works","RWRK","","",0.05m),"replay-war");
        var target = await rig.Store.CreateAsync(defender,new("Replay Target","RTGT","","",0.05m),"replay-war-target");
        var sessions = new CharacterSessions();
        var sink = new PacketSink();
        var session = new ClientSession(sink) { CharacterId = founder };
        session.Set("corpid",new PyInt(corp.Id));
        sessions.Enter(founder,session);
        var created = 0;
        async ValueTask<CorpWarDeclarationResult> Declare(CorpWarDeclarationRequest request,CancellationToken token)
        {
            var result = await rig.Store.CreateWarDeclarationWithOutcomeAsync(request.CorporationId,
                request.DeclaredByCharacterId,request.AgainstId,request.WarHQId,request.TimeDeclaredFiletime,
                request.TimeStartedFiletime,request.DueFiletime,request.BillTypeId,request.BillAmount,
                request.CreditorId,request.OperationKey,(_,_,_,_) => { created++; return Task.FromResult(9001L); },token);
            return new CorpWarDeclarationResult(result.WarId,result.BillId,result.DueFiletime,result.Replayed);
        }
        var service = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now,
            characterSessions:sessions,declareWar:Declare,
            validateWarHQ:(_,owner,hq,_) => ValueTask.FromResult(owner == corp.Id && hq == 60000001));
        ServiceCall DeclareCall() => new()
        {
            Session=session,Method="DeclareWarAgainst",Args=[new PyInt(target.Id),new PyInt(60000001)],CallId=new PyInt(9911)
        };
        var denied = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(DeclareCall()).AsTask());
        Assert.Equal("NotEnoughMoneyCorp", denied.Error.UserErrorMessage);
        Assert.Empty(await rig.Store.CorporationBillsAsync(corp.Id));
        Assert.DoesNotContain(await rig.Transactions.JournalAsync(corp.Id), entry => entry.RefTypeId == 49);
        session.RunAfterResponse();
        Assert.Empty(sink.Packets);

        await rig.Transactions.TransferAndCommitAsync(new Eve.Wallet.WalletAccount(founder),
            new Eve.Wallet.WalletAccount(corp.Id), 500_000_005m, 10, "War fee funding", rig.Now,
            "replay-war-funding", "test");
        var first = Assert.IsType<PyObject>(await service.CallAsync(DeclareCall()));
        session.RunAfterResponse();
        Assert.Single(sink.Packets);
        rig.Now += 1000;
        var replay = Assert.IsType<PyObject>(await service.CallAsync(DeclareCall()));
        session.RunAfterResponse();
        Assert.Equal(Field(first,"timeDeclared"),Field(replay,"timeDeclared"));
        Assert.Equal(Field(first,"timeStarted"),Field(replay,"timeStarted"));
        Assert.Single(sink.Packets);
        Assert.Equal(2, created); // The first attempt reached the relation writer before its transaction rolled back.
        var bill = Assert.Single(await rig.Store.CorporationBillsAsync(corp.Id));
        Assert.False(bill.Paid);
        Assert.Equal(Field(first, "billID"), Py.Number(bill.BillId));
        Assert.Equal(5m, await rig.Transactions.AccountBalanceAsync(new Eve.Wallet.WalletAccount(corp.Id)));
        var fee = Assert.Single(await rig.Transactions.JournalAsync(corp.Id), entry => entry.RefTypeId == 49);
        Assert.Equal((1000, -500_000_000m, 5m, (long?)target.Id),
            (fee.AccountKey, fee.Amount, fee.Balance, fee.ReferenceId));
        Assert.Equal(new PyInt(1), Field(first, "canBeRetracted"));
        Assert.Equal(new PyInt(0), Field(first, "reasonEnded"));
        Assert.Equal(new PyInt(0), Field(first, "reasonStarted"));
        Assert.Equal(new PyInt(0), Field(first, "noOfAllies"));
    }

    [PgFact]
    public async Task Corp_registry_declare_war_persists_a_bill_and_replays_by_call_id()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("War Founder", 200_000_000m);
        var defender = await rig.CharacterAsync("War Defender");
        var corp = await rig.Store.CreateAsync(founder,new("War Works","WAR","","",0.05m),"corp-war");
        var target = await rig.Store.CreateAsync(defender,new("Defender Works","DEF","","",0.05m),"corp-war-target");
        var ordinaryMember = await rig.CharacterAsync("War Ordinary Member");
        var application = await rig.Store.ApplyAsync(ordinaryMember,corp.Id,"");
        await rig.Store.RespondAsync(founder,application,6,"","");
        await rig.Store.RespondAsync(ordinaryMember,application,2,"","");
        var sessions = new CharacterSessions();
        var sink = new PacketSink();
        var session = new ClientSession(sink);
        session.CharacterId = founder;
        session.Set("corpid",new PyInt(corp.Id));
        sessions.Enter(founder,session);

        CorpWarDeclarationRequest? received = null;
        ValueTask<CorpWarDeclarationResult> Declare(CorpWarDeclarationRequest request,CancellationToken token)
        {
            received=request;
            return ValueTask.FromResult(new CorpWarDeclarationResult(7001,8001));
        }
        var service = (IService)new CorpRegistryService(rig.Store,rig.Characters,() => rig.Now,
            characterSessions:sessions,declareWar:Declare,
            validateWarHQ:(_,ownerId,structureId,_) => ValueTask.FromResult(ownerId == corp.Id && structureId == 60000001));
        ServiceCall DeclareCall(long warHqId = 60000001) => new()
        {
            Session=session,Method="DeclareWarAgainst",Args=[new PyInt(target.Id),new PyInt(warHqId)],CallId=new PyInt(9003)
        };
        var ordinarySession = new ClientSession { CharacterId=ordinaryMember };
        ordinarySession.Set("corpid",new PyInt(corp.Id));
        sessions.Enter(ordinaryMember,ordinarySession);
        await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(new ServiceCall
        {
            Session=ordinarySession,Method="DeclareWarAgainst",Args=[new PyInt(target.Id),new PyInt(60000001)],CallId=new PyInt(9004)
        }).AsTask());
        Assert.Null(received);
        await Assert.ThrowsAsync<CorporationError>(() => service.CallAsync(new ServiceCall
        {
            Session=session,Method="DeclareWarAgainst",Args=[new PyInt(target.Id),PyNone.Instance],CallId=new PyInt(9005)
        }).AsTask());
        await Assert.ThrowsAsync<CorporationError>(() => service.CallAsync(DeclareCall(60000002)).AsTask());
        await Assert.ThrowsAsync<CorporationError>(() => service.CallAsync(DeclareCall(-1)).AsTask());
        Assert.Null(received);

        var declaration = Assert.IsType<PyObject>(await service.CallAsync(DeclareCall()));
        Assert.Empty(sink.Packets);
        session.RunAfterResponse();
        var warChanged = Assert.Single(sink.Packets,p => NotificationName(p) == "OnWarChanged");
        Assert.Equal("ownerid",NotificationAddress(warChanged).IdType);
        Assert.Equal(new PyInt(7001),Field(declaration,"warID"));
        Assert.Equal(new PyInt(corp.Id),Field(declaration,"declaredByID"));
        Assert.Equal(new PyInt(target.Id),Field(declaration,"againstID"));
        Assert.Equal(new PyInt(60000001),Field(declaration,"warHQID"));
        Assert.Equal(new PyInt(8001),Field(declaration,"billID"));
        Assert.Equal(corp.Id,received!.CorporationId);
        Assert.Equal(founder,received.DeclaredByCharacterId);
        Assert.Equal(target.Id,received.AgainstId);
        Assert.Equal(4,received.BillTypeId);
        Assert.Equal(500_000_000m,received.BillAmount);
        Assert.Equal(1000125,received.CreditorId);

        var declaredAt = 1_337_000_000_000_000_000L;
        await rig.Transactions.TransferAndCommitAsync(new Eve.Wallet.WalletAccount(founder),
            new Eve.Wallet.WalletAccount(corp.Id), 100_000_000m, 10, "War fee funding", rig.Now,
            "war-declare-pg-funding", "test");
        var requestKey = "war-declare-pg-retry";
        var first = await rig.Store.CreateWarDeclarationAsync(corp.Id,founder,target.Id,60000001,declaredAt,
            declaredAt+864_000_000_000L,declaredAt+6_048_000_000_000L,4,100_000_000m,1000125,requestKey,
            static (_,_,_,_) => Task.FromResult(9001L));
        var replay = await rig.Store.CreateWarDeclarationAsync(corp.Id,founder,target.Id,60000001,declaredAt,
            declaredAt+864_000_000_000L,declaredAt+6_048_000_000_000L,4,100_000_000m,1000125,requestKey,
            static (_,_,_,_) => throw new Xunit.Sdk.XunitException("a replay must not create another relation"));
        Assert.Equal(first,replay);
        Assert.Equal(first, await rig.Store.CreateWarDeclarationAsync(corp.Id,founder,target.Id,60000001,declaredAt,
            declaredAt+864_000_000_000L,declaredAt+6_048_000_000_000L,4,500_000_000m,1000125,requestKey,
            static (_,_,_,_) => throw new Xunit.Sdk.XunitException("a fee change must not create another relation")));
        var bill = Assert.Single(await rig.Store.CorporationBillsAsync(corp.Id));
        Assert.Equal(first.BillId,bill.BillId);
        Assert.Equal(first.WarId,bill.WarId);
        Assert.Equal(100_000_000m,bill.AmountIsk);
        await Assert.ThrowsAsync<CorporationError>(() => rig.Store.CreateWarDeclarationAsync(corp.Id,founder,target.Id,60000001,
            declaredAt,declaredAt+864_000_000_000L,declaredAt+6_048_000_000_000L,4,90_000_000m,1000125,requestKey,
            static (_,_,_,_) => Task.FromResult(9002L)));
    }

    [PgFact]
    public async Task Corporation_bill_list_reads_stop_after_the_session_member_leaves()
    {
        await using var rig = await Rig.CreateAsync();
        const long npcCorporationId = 1000125;
        await rig.SeedNpcCorporationAsync(npcCorporationId);
        var founder = await rig.CharacterAsync("Bill Read Founder");
        var member = await rig.CharacterAsync("Bill Read Member");
        var corporation = await rig.Store.CreateAsync(founder, new("Bill Read Works", "BRW", "", "", 0.05m), "bill-read");
        var application = await rig.Store.ApplyAsync(member, corporation.Id, "");
        await rig.Store.RespondAsync(founder, application, 6, "", "");
        await rig.Store.RespondAsync(member, application, 2, "", "");
        await using (var roles = rig.Source.CreateCommand($"UPDATE {rig.CorporationSchema}.members SET roles=$2 WHERE character_id=$1"))
        {
            roles.Parameters.AddWithValue(member);
            roles.Parameters.AddWithValue(CorporationRoles.JuniorAccountant);
            await roles.ExecuteNonQueryAsync();
        }
        var debtorReads = 0;
        var creditorReads = 0;
        var service = new BillMgrService(rig.Store, rig.OfficeStore, rig.Transactions, _ => null, () => rig.Now,
            new BillMgrRpcCallbacks(
                GetCorporationBillsAsync: (ownerId, _) =>
                {
                    Assert.Equal(corporation.Id, ownerId);
                    debtorReads++;
                    return ValueTask.FromResult<IReadOnlyList<PyValue>>([new PyInt(1)]);
                },
                GetCorporationBillsReceivableAsync: (ownerId, _) =>
                {
                    Assert.Equal(corporation.Id, ownerId);
                    creditorReads++;
                    return ValueTask.FromResult<IReadOnlyList<PyValue>>([new PyInt(2)]);
                }));
        var session = new ClientSession { CharacterId = member };
        session.Set("corpid", new PyInt(corporation.Id));

        Assert.Single(Assert.IsType<PyList>(await service.CallAsync(Call(session, "GetCorporationBills"))).Items);
        Assert.Single(Assert.IsType<PyList>(await service.CallAsync(Call(session, "GetCorporationBillsReceivable"))).Items);
        Assert.Equal(1, debtorReads);
        Assert.Equal(1, creditorReads);

        var refusal = await Assert.ThrowsAsync<CorporationError>(() => rig.Store.LeaveAsync(member, npcCorporationId));
        Assert.Equal("CORPORATION_ROLES_MUST_BE_DROPPED", refusal.Code);
        var membership = Assert.IsType<Member>(await rig.Store.MemberAsync(member));
        await rig.Store.UpdateMemberAsync(founder, membership with { Masks = new RoleMasks(), TitleMask = 0 });
        await rig.Store.LeaveAsync(member, npcCorporationId);
        Assert.Equal(npcCorporationId, (await rig.Characters.GetAsync(member))!.CorporationId);
        Assert.Empty(Assert.IsType<PyList>(await service.CallAsync(Call(session, "GetCorporationBills"))).Items);
        Assert.Empty(Assert.IsType<PyList>(await service.CallAsync(Call(session, "GetCorporationBillsReceivable"))).Items);
        Assert.Equal(1, debtorReads);
        Assert.Equal(1, creditorReads);
    }

    [PgFact]
    public async Task Corporation_war_bills_are_listed_and_paid_once_through_bill_manager()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.SeedNpcCorporationAsync(1000125);
        var founder = await rig.CharacterAsync("War Bill Founder",300_000_000m);
        var corp = await rig.Store.CreateAsync(founder,new("War Bill Works","WBILL","","",0.05m),"corp-war-bill");
        var nowFiletime = Assert.IsType<PyLong>(CorporationWire.Time(rig.Now)).Value;
        await rig.Transactions.TransferAndCommitAsync(new Eve.Wallet.WalletAccount(founder),
            new Eve.Wallet.WalletAccount(corp.Id), 100_000_000m, 10, "War fee funding", rig.Now,
            "war-bill-declaration-funding", "test");
        var declaration = await rig.Store.CreateWarDeclarationAsync(corp.Id,founder,98000002,null,nowFiletime,
            nowFiletime+864_000_000_000L,nowFiletime+6_048_000_000_000L,4,100_000_000m,1000125,"war-bill-payment",
            static (_,_,_,_) => Task.FromResult(9001L));
        var bill = Assert.Single(await rig.Store.CorporationBillsAsync(corp.Id));
        Assert.Equal(declaration.BillId,bill.BillId);

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Wallets.OpenAsync(connection,transaction,1000125,0m,0);
            await transaction.CommitAsync();
        }
        await rig.Transactions.TransferAndCommitAsync(new Eve.Wallet.WalletAccount(founder),
            new Eve.Wallet.WalletAccount(corp.Id,1000),100_000_000m,10,"War bill funding",rig.Now,"war-bill-fund","fund");

        var billService = new BillMgrService(rig.Store,rig.OfficeStore,rig.Transactions,_ => null,() => rig.Now);
        var session = new ClientSession();
        session.CharacterId = founder;
        session.Set("corpid",new PyInt(corp.Id));
        session.Set("corpAccountKey",new PyInt(1000));
        var payable = Assert.IsType<PyList>(await billService.CallAsync(Call(session,"GetCorporationBills")));
        var billRow = Assert.IsType<PyObject>(Assert.Single(payable.Items));
        Assert.Equal(new PyInt(4),Field(billRow,"billTypeID"));
        Assert.Equal(new PyInt(corp.Id),Field(billRow,"debtorID"));
        Assert.Equal(new PyInt(1000125),Field(billRow,"creditorID"));

        var concordSession = new ClientSession();
        concordSession.Set("corpid",new PyInt(1000125));
        await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await billService.CallAsync(Call(concordSession,"GetCorporationBillsReceivable")));
        Assert.Single(await rig.Store.CorporationBillsReceivableAsync(1000125));
        Assert.IsType<PyNone>(await billService.CallAsync(new ServiceCall
        {
            Session=session,Method="PayCorporationBill",Args=[new PyLong(bill.BillId),new PyInt(1000)]
        }));
        Assert.Empty(await rig.Store.CorporationBillsAsync(corp.Id));
        Assert.Equal(0m,await rig.Transactions.AccountBalanceAsync(new Eve.Wallet.WalletAccount(corp.Id,1000)));
        Assert.Equal(100_000_000m,await rig.Transactions.AccountBalanceAsync(new Eve.Wallet.WalletAccount(1000125,1000)));
        var warFees = (await rig.Transactions.JournalAsync(corp.Id)).Where(entry => entry.RefTypeId == 49).ToArray();
        Assert.Equal(2, warFees.Length);
        Assert.All(warFees, fee =>
        {
            Assert.Equal(1_000_125L, fee.CounterpartyId);
            Assert.Equal((long?)98_000_002L, fee.ReferenceId);
        });

        await rig.Transactions.TransferAndCommitAsync(new Eve.Wallet.WalletAccount(1000125),
            new Eve.Wallet.WalletAccount(corp.Id, 1000), 2_000_000m, 10, "War bill funding", rig.Now,
            "war-bill-background-funding", "test");
        var automaticBill = await rig.Store.CreateWarDeclarationAsync(corp.Id, founder, 98_000_003, null, nowFiletime,
            nowFiletime + 864_000_000_000L, nowFiletime + 6_048_000_000_000L, 4, 1_000_000m, 1000125,
            "war-bill-background-payment", static (_, _, _, _) => Task.FromResult(9002L));
        Assert.True(await rig.Store.PayCorporationWarBillAsync(automaticBill.BillId, corp.Id, 1000, rig.Now));
        var automaticFees = (await rig.Transactions.JournalAsync(corp.Id))
            .Where(entry => entry.RefTypeId == 49 && entry.ReferenceId == 98_000_003).ToArray();
        Assert.Equal(2, automaticFees.Length);
        Assert.All(automaticFees, fee => Assert.Equal(1_000_125L, fee.CounterpartyId));
    }
}
