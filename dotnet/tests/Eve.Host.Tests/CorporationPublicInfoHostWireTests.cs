using Eve.Characters;
using Eve.Corporations;
using Eve.Data;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.CharacterInfo;
using Eve.Services.Corporations;
using Eve.Sde;
using Eve.Skills;
using Eve.Wallet;
using Npgsql;
using Xunit;

namespace Eve.Host.Tests;

public sealed class CorporationPublicInfoHostWireTests
{
    [PgFact]
    public async Task Corporation_identity_and_row_reads_use_persisted_records_through_registered_host()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL is required.");
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var corpSchema = $"cpi_c_{suffix}";
        var characterSchema = $"cpi_h_{suffix}";
        var walletSchema = $"cpi_w_{suffix}";
        var skillSchema = $"cpi_s_{suffix}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        try
        {
            await PgCharacterStore.MigrateAsync(source, characterSchema);
            await PgWalletStore.MigrateAsync(source, walletSchema);
            await PgSkillStore.MigrateAsync(source, skillSchema);
            await CorporationStore.MigrateAsync(source, corpSchema);

            var characters = new PgCharacterStore(source, characterSchema);
            var sde = new SdeReader(source);
            var npcRows = await sde.ReadAsync("npcCharacters");
            var npcCharacterCorporations = npcRows
                .Where(row => row.Doc.TryGetProperty("corporationID", out var corporationId) &&
                    corporationId.TryGetInt64(out var value) && value > 0)
                .ToDictionary(row => row.Key, row => row.Doc.GetProperty("corporationID").GetInt64());
            var npc = npcRows.First(row => npcCharacterCorporations.ContainsKey(row.Key) &&
                !row.Doc.TryGetProperty("agentTypeID", out _));
            var wallets = new PgWalletStore(source, walletSchema);
            var skills = new PgSkillStore(source, skillSchema);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var store = new CorporationStore(source, characters, wallets,
                new WalletTransactions(source, walletSchema), skills, () => now, corpSchema);
            long founder;
            long member;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                founder = await characters.InsertAsync(connection, transaction, new NewCharacter(1,
                    $"Identity Pilot {Guid.NewGuid():N}", 0, 1, 1, 1, 11, 1376, 1000044, null,
                    60000001, 30000001, 20000001, 10000001, null, null));
                await skills.GrantAsync(connection, transaction, founder, [new CharacterSkill(3363, 1, 0)]);
                member = await characters.InsertAsync(connection, transaction, new NewCharacter(1,
                    $"Identity Member {Guid.NewGuid():N}", 0, 1, 1, 1, 11, 1376, 1000044, null,
                    60000001, 30000001, 20000001, 10000001, null, null));
                await wallets.OpenAsync(connection, transaction, founder, 5_000_000m, 10);
                await transaction.CommitAsync();
            }

            var corporation = await store.CreateAsync(founder,
                new NewCorporation("Identity Corporation", "IDENT", "Persisted description", "", 0.05m),
                $"identity:{founder}");
            var application = await store.ApplyAsync(member, corporation.Id, "");
            await store.RespondAsync(founder, application, 6, "", "");
            await store.RespondAsync(member, application, 2, "", "");
            var service = (IService)new CorpMgrService(store, characters,
                npcCharacterCorporations: npcCharacterCorporations);
            var registry = new ServiceRegistry();
            registry.Register(service);
            Assert.Same(service, registry.Lookup("corpmgr"));

            var capture = new Capture();
            var session = new ClientSession(capture) { SessionId = 43, CharacterId = founder };
            session.Set("corpid", new PyLong(corporation.Id));
            var dispatcher = new PacketDispatcher(registry, () => now);

            Assert.True(await dispatcher.DispatchAsync(ClientCallPacket(
                "GetCorporationIDForCharacter", new PyInt(member)), session));
            Assert.Equal(new PyInt(corporation.Id), Result(capture.Packets[^1]));

            Assert.True(await dispatcher.DispatchAsync(ClientCallPacket(
                "GetCorporationIDForCharacter", new PyLong(npc.Key)), session));
            Assert.Equal(new PyInt(npc.Doc.GetProperty("corporationID").GetInt32()), Result(capture.Packets[^1]));

            Assert.True(await dispatcher.DispatchAsync(ClientCallPacket(
                "GetCorporationIDForCharacter", new PyLong(long.MaxValue)), session));
            Assert.IsType<PyNone>(Result(capture.Packets[^1]));

            Assert.True(await dispatcher.DispatchAsync(ClientCallPacket(
                "GetCorporations", new PyInt(corporation.Id)), session));
            var (header, values) = ClientRow.Decode(Result(capture.Packets[^1]));
            int Column(string name) => header.Items.Select((value, index) => (value, index))
                .Single(entry => Eve.Macho.JsSemantics.StringValue(entry.value) == name).index;
            Assert.Equal(new PyInt(corporation.Id), values.Items[Column("corporationID")]);
            Assert.Equal("Identity Corporation", Eve.Macho.JsSemantics.StringValue(values.Items[Column("corporationName")]));
            Assert.Equal(new PyInt(1), values.Items[Column("memberCount")]);

            Assert.True(await dispatcher.DispatchAsync(ClientCallPacket(
                "GetCorporations", new PyInt(corporation.Id + 999)), session));
            Assert.IsType<PyNone>(Result(capture.Packets[^1]));
        }
        finally
        {
            foreach (var schema in new[] { corpSchema, characterSchema, walletSchema, skillSchema })
            {
                await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
                await command.ExecuteNonQueryAsync();
            }
        }
    }

    [PgFact]
    public async Task Corporation_public_info_returns_persisted_client_fields_through_registered_host()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL is required.");
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var corpSchema = $"cpi_c_{suffix}";
        var characterSchema = $"cpi_h_{suffix}";
        var walletSchema = $"cpi_w_{suffix}";
        var skillSchema = $"cpi_s_{suffix}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        try
        {
            await PgCharacterStore.MigrateAsync(source, characterSchema);
            await PgWalletStore.MigrateAsync(source, walletSchema);
            await PgSkillStore.MigrateAsync(source, skillSchema);
            await CorporationStore.MigrateAsync(source, corpSchema);

            var characters = new PgCharacterStore(source, characterSchema);
            var wallets = new PgWalletStore(source, walletSchema);
            var skills = new PgSkillStore(source, skillSchema);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var store = new CorporationStore(source, characters, wallets,
                new WalletTransactions(source, walletSchema), skills, () => now, corpSchema);
            var sde = new SdeReader(source);
            const int npcCorporationId = 1_000_044;
            const int polarisCorporationId = 1_000_173;
            await store.SeedNpcAsync(sde);
            var npcCorporation = Assert.Single(await sde.ReadAsync("npcCorporations", [npcCorporationId]));
            var npcCeoId = npcCorporation.Doc.GetProperty("ceoID").GetInt64();
            var npcRows = await sde.ReadAsync("npcCharacters");
            var npcCeo = Assert.Single(npcRows, row => row.Key == npcCeoId);
            long founder;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                founder = await characters.InsertAsync(connection, transaction, new NewCharacter(1,
                    $"Public Info Pilot {Guid.NewGuid():N}", 0, 1, 1, 1, 11, 1376, npcCorporationId, null,
                    60000001, 30000001, 20000001, 10000001, null, null));
                await skills.GrantAsync(connection, transaction, founder, [new CharacterSkill(3363, 1, 0)]);
                await wallets.OpenAsync(connection, transaction, founder, 5_000_000m, 10);
                await transaction.CommitAsync();
            }

            var service = (IService)new CorpMgrService(store, characters);
            var registry = new ServiceRegistry();
            registry.Register(service);
            registry.Register(new CorpRegistryService(store, characters, () => now));
            registry.Register(new CorporationService(store, characters));
            registry.Register(new ConfigService(characters, store, null!, null!,
                agentOwners: AgentCatalog.BuildOwners(npcRows)));
            Assert.Same(service, registry.Lookup("corpmgr"));

            var capture = new Capture();
            var session = new ClientSession(capture) { SessionId = 42, CharacterId = founder };
            session.Set("corpid", new PyInt(npcCorporationId));
            var dispatcher = new PacketDispatcher(registry, () => now);

            async Task<PyValue> Call(string serviceName, string method, params PyValue[] args)
            {
                var request = ClientCallPacketTo(serviceName, method, args);
                Assert.True(await dispatcher.DispatchAsync(MarshalCodec.Decode(MarshalCodec.Encode(request)), session));
                return Result(capture.Packets[^1]);
            }

            var expectedCeo = new PyInt(npcCeoId);
            var expectedCreator = npcCorporation.Doc.TryGetProperty("creatorID", out var creator) &&
                creator.TryGetInt64(out var creatorId) && creatorId > 0 ? new PyInt(creatorId) : expectedCeo;
            foreach (var npcReply in new[]
            {
                await Call("corpmgr", "GetPublicInfo", new PyInt(npcCorporationId)),
                await Call("corporationSvc", "GetMyCorporationInfo"),
            })
            {
                Assert.Equal(expectedCeo, Field(npcReply, "ceoID"));
                Assert.Equal(expectedCreator, Field(npcReply, "creatorID"));
            }
            foreach (var npcReply in new[]
            {
                await Call("corpmgr", "GetCorporations", new PyInt(npcCorporationId)),
                await Call("corpRegistry", "GetCorporation"),
            })
            {
                var (header, values) = ClientRow.Decode(npcReply);
                var fields = header.Items.Zip(values.Items)
                    .ToDictionary(pair => JsSemantics.StringValue(pair.First)!, pair => pair.Second);
                Assert.Equal(expectedCeo, fields["ceoID"]);
                Assert.Equal(expectedCreator, fields["creatorID"]);
            }

            var owners = Assert.IsType<PyTuple>(await Call("config", "GetMultiOwnersEx",
                new PyList([.. new[] { expectedCeo, expectedCreator }.Distinct()])));
            var rows = Assert.IsType<PyTuple>(owners.Items[1]).Items.Select(row => Assert.IsType<PyTuple>(row)).ToArray();
            var ceoOwner = Assert.Single(rows, row => row.Items[0] == expectedCeo);
            Assert.Equal(SdeReader.English(npcCeo.Doc.GetProperty("name")), JsSemantics.StringValue(ceoOwner.Items[1]));
            Assert.All(rows, row => Assert.Equal(new PyInt(1373), row.Items[2]));

            // Polaris has no CEO on the corporation record; npcCharacters designates its CEO.
            var polarisCeo = Assert.Single(npcRows, row =>
                row.Doc.TryGetProperty("ceo", out var isCeo) && isCeo.ValueKind == System.Text.Json.JsonValueKind.True &&
                row.Doc.TryGetProperty("corporationID", out var corpId) && corpId.GetInt32() == polarisCorporationId);
            var polaris = await Call("corpmgr", "GetPublicInfo", new PyInt(polarisCorporationId));
            Assert.Equal(new PyInt(polarisCeo.Key), Field(polaris, "ceoID"));
            Assert.Equal(new PyInt(polarisCeo.Key), Field(polaris, "creatorID"));

            var corporation = await store.CreateAsync(founder,
                new NewCorporation("Wire Corporation", "WIRE", "Public description", "https://corp.example", 0.05m),
                $"public-info:{founder}");
            session.Set("corpid", new PyLong(corporation.Id));
            capture.Packets.Clear();
            Assert.True(await dispatcher.DispatchAsync(ClientCallPacket("GetPublicInfo", new PyInt(corporation.Id)), session));
            var response = Result(Assert.Single(capture.Packets));
            Assert.Equal(new PyInt(corporation.Id), Field(response, "corporationID"));
            Assert.Equal(new PyStr("Wire Corporation"), Field(response, "corporationName"));
            Assert.Equal(new PyInt(founder), Field(response, "ceoID"));
            Assert.Equal(new PyInt(founder), Field(response, "creatorID"));
            Assert.Equal(new PyStr("Public description"), Field(response, "description"));
            Assert.IsType<PyNone>(Field(response, "allianceID"));
            Assert.Equal(PyBool.False, Field(response, "allowWar"));
            Assert.Equal(new PyInt(0), Field(response, "memberCount"));

            Assert.True(await dispatcher.DispatchAsync(ClientCallPacket("GetPublicInfo", new PyInt(corporation.Id + 999)), session));
            Assert.IsType<PyNone>(Result(capture.Packets[^1]));
        }
        finally
        {
            foreach (var schema in new[] { corpSchema, characterSchema, walletSchema, skillSchema })
            {
                await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
                await command.ExecuteNonQueryAsync();
            }
        }
    }

    private sealed class Capture : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    private static PyValue ClientCallPacket(string method, params PyValue[] arguments) =>
        ClientCallPacketTo("corpmgr", method, arguments);

    private static PyValue ClientCallPacketTo(string service, string method, params PyValue[] arguments)
    {
        var source = new MachoAddress(AddressKind.Client, CallId: new PyInt(1), ClientId: new PyInt(1));
        var destination = new MachoAddress(AddressKind.Node, Service: service,
            CallId: new PyInt(1), NodeId: new PyInt(MachoMessage.ProxyNodeId));
        var kwargs = new PyDict([new KeyValuePair<PyValue, PyValue>(new PyStr("machoVersion"), new PyInt(1))]);
        var body = new PyTuple([PyNone.Instance, new PyStr(method), new PyTuple(arguments), kwargs]);
        var payload = new PyTuple([new PyTuple([PyBool.True, new PySubStream(body)])]);
        return new PyObject(
            new PyStr("carbon.common.script.net.machoNetPacket.CallReq"),
            new PyTuple([
                new PyInt(MachoMessage.CallReq), source.Encode(), destination.Encode(),
                new PyInt(7), payload, new PyDict([]),
                PyNone.Instance, PyNone.Instance, PyNone.Instance, PyNone.Instance,
                PyNone.Instance, PyNone.Instance, PyNone.Instance, PyNone.Instance,
            ]));
    }

    private static PyValue Result(PyValue response)
    {
        var packet = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(response).Args).Items;
        Assert.Equal(MachoMessage.CallRsp, Assert.IsType<PyInt>(packet[0]).Value);
        return Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(packet[4]).Items[0]).Decoded!;
    }

    private static PyValue Field(PyValue value, string name) =>
        Assert.IsType<PyDict>(Assert.IsType<PyObject>(value).Args).Entries
            .Single(entry => entry.Key == new PyStr(name)).Value;
}
