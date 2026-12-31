using Eve.Corporations;
using Eve.Host.MercenaryDens;
using Eve.Host.PublicGateway;
using Eve.Host;
using Eve.Marshal;
using Eve.Planets;
using Eve.Services.Planets;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space.Tests;

public sealed class SkyhookReagentTests
{
    private const int SystemId = 30_000_021;
    private const int Reagent = 81_144;
    private const long Planet = 40_013_231;
    private static readonly SkyhookReagentDefinition Definition = new(Reagent, 3600, 41, 59_860, 59_860);

    [Fact]
    public void Theft_window_is_half_open_and_the_gateway_uses_timestamps_instead_of_unknown()
    {
        const long start = 1_800_000_000_123;
        var silo = new SkyhookSilo(42, start);
        Assert.False(silo.Open(start - 1));
        Assert.True(silo.Open(start));
        Assert.True(silo.Open(start + 3_599_999));
        Assert.False(silo.Open(start + 3_600_000));
        var writer = new ProtoWriter();
        SkyhookGateway.WriteWindow(writer, silo, start, true);
        var bytes = writer.ToArray();
        Assert.Equal(0, SkillPlanWire.VarintOf(bytes, 6));
        var theft = SkillPlanWire.Message(bytes, 5)!.Value;
        Assert.Equal(1, SkillPlanWire.VarintOf(theft, 1));
        var from = SkillPlanWire.Message(theft, 2)!.Value;
        Assert.Equal(start / 1000, SkillPlanWire.VarintOf(from, 1));
        Assert.Equal(123_000_000, SkillPlanWire.VarintOf(from, 2));
        Assert.Equal(start / 1000 + 3600, SkillPlanWire.VarintOf(SkillPlanWire.Message(theft, 3)!.Value, 1));
        var paused = new ProtoWriter();
        SkyhookGateway.WriteWindow(paused, silo, start, false);
        Assert.Equal(0, SkillPlanWire.VarintOf(SkillPlanWire.Message(paused.ToArray(), 5)!.Value, 1));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(6, false)]
    public void Skyhook_stock_request_keeps_both_bays_and_the_cycle_time(int idField, bool useNow)
    {
        const long at = 1_800_000_000_123;
        var request = ModifyStock(42, idField, useNow ? null : at);
        Assert.Equal(new SkyhookReagentStock(12, 35, useNow ? at + 1000 : at),
            SkyhookGateway.ReadStock(request, Reagent, at + 1000));
        Assert.Null(SkyhookGateway.ReadStock(request, Reagent + 1, at));
    }

    [Fact]
    public async Task Skyhook_stock_changes_require_a_connected_game_master()
    {
        var routes = new Dictionary<string, GatewayHandler>();
        var sessions = new CharacterSessions();
        sessions.Enter(42, new ClientSession { CharacterId = 42 });
        new SkyhookGateway(null!, sessions, 3_396_210, () => 0, new NoticeHub(), null!).Register(routes);
        var answer = await routes[ModifyRequest](new GatewayRequest([], ModifyRequest, ModifyStock(55, 1, null), 42), default);
        Assert.Equal(403u, answer.StatusCode);
        Assert.Equal("eve_public.sovereignty.skyhook.api.admin.ModifyReagentsResponse", answer.ResponseTypeName);
    }

    private const string ModifyRequest = "eve_public.sovereignty.skyhook.api.admin.ModifyReagentsRequest";

    private static byte[] ModifyStock(long id, int idField, long? timestamp)
    {
        var entry = new ProtoWriter();
        entry.Message(idField, ProtoWriter.Identifier(Reagent));
        entry.Uint(2, 12);
        entry.Uint(3, 35);
        if (timestamp is { } at)
            entry.Message(5, ProtoWriter.Timestamp(at));
        else
            entry.Bool(4, true);
        var request = new ProtoWriter();
        request.Message(1, ProtoWriter.Identifier(id));
        request.Message(2, entry.ToArray());
        return request.ToArray();
    }

    [Fact]
    public void Harvest_carries_rounding_across_updates_and_spills_into_the_other_bay()
    {
        const long cycle = 3_600_000;
        var start = new SkyhookReagentStock(0, 0, cycle);
        Assert.Same(start, start.Advance(Definition, cycle * 2 - 1));
        var once = start.Advance(Definition, cycle * 2);
        Assert.Equal((20L, 21L), (once.Secured, once.Unsecured));
        Assert.Equal(start.Advance(Definition, cycle * 3), once.Advance(Definition, cycle * 3));

        var nearCapacity = start with { Secured = 59_858, Unsecured = 100 };
        var after = nearCapacity.Advance(Definition, cycle * 2);
        Assert.Equal((59_860L, 139L), (after.Secured, after.Unsecured));
    }

    [PgFact]
    public async Task Silo_link_breaks_on_warp_and_range_then_only_one_thief_receives_the_committed_surplus()
    {
        await using var rig = await Rig.CreateAsync();
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var corpSchema = $"rc_{suffix}";
        var schema = $"rs_{suffix}";
        rig.KeepSchemas([corpSchema, schema]);
        await CorporationStore.MigrateAsync(rig.Source, corpSchema);
        await SovDevelopmentIndex.MigrateAsync(rig.Source, schema);
        var corporations = new CorporationStore(rig.Source, rig.Characters, rig.Wallets, rig.WalletTransactions, rig.Skills, () => rig.Now, corpSchema);
        var owner = await rig.NewCharacterAsync();
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Skills.GrantAsync(connection, transaction, owner.CharacterId, [new Eve.Skills.CharacterSkill(3363, 1, 1_000)]); // Corporation Management
            await rig.WalletTransactions.AdjustAsync(connection, transaction, owner.CharacterId, 1_000_000_000m, 0, 10, "", rig.Now, $"raid:{owner.CharacterId}");
            await transaction.CommitAsync();
        }
        var corporation = await corporations.CreateAsync(owner.CharacterId, new NewCorporation("Silo Test", "SLT", "", "", 0), $"found:{owner.CharacterId}");
        var collector = await rig.SessionAsync(owner);
        await Undock(collector);
        var first = await rig.SessionAsync(await rig.NewCharacterAsync("Pilot " + suffix[..5], 2), 2);
        var second = await rig.SessionAsync(await rig.NewCharacterAsync("Pilot " + suffix[5..10], 3), 3);
        await Undock(first);
        await Undock(second);
        var system = rig.Space.SolarSystemOf(first)!.Value;
        var store = new OrbitalStore<Skyhook>(rig.Source, schema, "skyhooks");
        const long id = 1_000_002_000_000;
        const long siloId = id + 1;
        var start = rig.Now;
        var hook = new Skyhook(id, system, Planet, 11, corporation.Id, 0, [0, 0, 0], 45_000, start, 0)
        {
            State = OrbitalState.ShieldVulnerable,
            ReagentStock = new SkyhookReagentStock(30, 71, start),
            Silo = new SkyhookSilo(siloId, start),
        };
        await store.AddAsync(hook);
        var world = new OrbitalWorld(rig.Sim, rig.Space, rig.Statics, rig.Ships, rig.Characters, corporations, () => rig.Now, rig.Log.Add);
        var windows = new List<string>();
        var sources = new SkyhookSources((_, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException(), (_, _, _) => Task.CompletedTask,
            (_, _, _, _, _, _) => Task.CompletedTask)
        {
            Reagents = new Dictionary<long, SkyhookReagentDefinition> { [Planet] = Definition },
            WindowChanged = (_, change) => windows.Add(change),
            HasOmega = _ => true,
            LinkableHull = (_, _) => Task.FromResult(true),
        };
        var service = new SkyhookService(store, world, sources);
        await service.StartAsync();
        await service.RestoreAsync(system);
        Assert.Contains(rig.Sim.Heard.OfType<SimPlaceStructure>(), body => body.StructureId == siloId && body.TypeId == SkyhookSilo.TypeId);
        Assert.Equal(["Started"], windows);
        rig.Beyonce.InitiateBeaconLink = async (session, item) => Assert.True(await service.TryLinkAsync(session, item, CancellationToken.None));
        var bound = await rig.BindBeyonceAsync(first);
        Task<PyValue> Start() => rig.BeyonceCallAsync(first, "CallComponentFromClient", bound,
            new PyLong(siloId), new PyStr("linkWithShip"), new PyStr("InitiateLink"));
        await Assert.ThrowsAsync<MachoWrappedException>(Start);
        rig.Sim.Deliver(new SimStructureDamaged(siloId, 0, false, new SimStructureAttack(first.CharacterId!.Value, 210, 0.1, 1, 1)));
        await Rig.UntilAsync(() => service.Get(id)?.Silo?.Shield == 0.1);
        await MobileWarpDisruptorHostTests.RejectFirstShieldUpdateAsync(rig, schema, "skyhooks");
        rig.Sim.Deliver(new SimStructureDamaged(siloId, 1, false));
        await Rig.UntilAsync(() => service.Get(id)?.Silo?.Shield == 0);
        await Start();
        Assert.Equal(new SimSlimInt(2), State().Items[1]);
        Assert.Equal(new SimSlimInt(OrbitalWorld.FileTime(start + 600_000)), State().Items[2]);
        rig.Sim.Deliver(new SimAccepted((ulong)first.SessionId, SimCommands.WarpTo, 0));
        rig.Sim.Deliver(new SimWarpExited((ulong)first.SessionId));
        await service.SettleAsync();
        Assert.Equal(new SimSlimInt(1), State().Items[1]);
        await Start();
        rig.Sim.PositionAnswers[siloId] = [100_000, 0, 0];
        await service.SettleAsync();
        Assert.Equal(new SimSlimInt(1), State().Items[1]);
        rig.Sim.PositionAnswers[siloId] = [0, 0, 0];
        var admissions = await Task.WhenAll(Compete(first), Compete(second));
        Assert.Single(admissions, accepted => accepted);
        rig.Now += 599_999;
        await service.SettleAsync();
        Assert.Empty(rig.Sim.Heard.OfType<SimPlaceWreck>());
        rig.Now++;
        var collect = service.ExtractReagentsAsync(collector, id, CharacterShips.CargoFlag, 13, CancellationToken.None);
        await Task.WhenAll(service.SettleAsync(), service.SettleAsync(), collect);
        Assert.Equal(13, await collect);
        Assert.Equal(new SimSlimInt(3), State().Items[1]);
        var can = Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>());
        Assert.Equal(71, Assert.Single(await rig.Items.InContainerAsync(can.WreckId)).Quantity);
        Assert.Equal(0, (await rig.SpaceItems.GetAsync(can.WreckId))!.CharacterId);
        Assert.Equal(["Started", "Ended", "Scheduled"], windows);
        var reloaded = new OrbitalStore<Skyhook>(rig.Source, schema, "skyhooks");
        await reloaded.LoadAsync();
        var restarted = new SkyhookService(reloaded, world, sources);
        await restarted.StartAsync();
        await restarted.SettleAsync();
        Assert.Equal(new SkyhookReagentStock(17, 0, start), restarted.Get(id)!.ReagentStock);
        Assert.True(restarted.Get(id)!.Silo!.StartMs > rig.Now);
        Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>());

        SimSlimTuple State() => Assert.IsType<SimSlimTuple>(rig.Sim.Heard.OfType<SimSetSlimField>()
            .Last(field => field.ItemId == siloId && field.FieldName == "component_linkWithShip").Value);
        async Task Undock(ClientSession session) =>
            await rig.ShipCallAsync(session, "Undock", await rig.BindShipAsync(session), new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        async Task<bool> Compete(ClientSession session)
        {
            try { return await service.TryLinkAsync(session, siloId, CancellationToken.None); }
            catch (MachoWrappedException) { return false; }
        }
    }

    [PgFact]
    public async Task Skyhook_destruction_retries_its_projection_and_inventory_in_one_transaction()
    {
        await using var rig = await Rig.CreateAsync();
        var schema = "skyhook_" + Guid.NewGuid().ToString("N")[..12];
        rig.KeepSchemas([schema]);
        await SovDevelopmentIndex.MigrateAsync(rig.Source, schema);
        var store = new OrbitalStore<Skyhook>(rig.Source, schema, "skyhooks");
        const long owner = 98_000_001;
        long id;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            id = await rig.Items.CreateAsync(connection, transaction, new Eve.Inventory.NewItem(
                SkyhookRules.TypeId, owner, SystemId, CharacterShips.InSpaceFlag, 1, true));
            await transaction.CommitAsync();
        }
        await store.AddAsync(new Skyhook(id, SystemId, Planet, 11, owner, 0, [10_000, 0, 0], 45_000, rig.Now, 0)
        {
            State = OrbitalState.HullVulnerable,
        });

        await using (var command = rig.Source.CreateCommand($"""
            CREATE SEQUENCE {schema}.skyhook_delete_attempt;
            CREATE TABLE {schema}.destroyed_projection (item_id bigint PRIMARY KEY);
            CREATE FUNCTION {schema}.fail_skyhook_delete_once() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF nextval('{schema}.skyhook_delete_attempt') = 1 THEN
                    RAISE EXCEPTION 'temporary skyhook deletion failure' USING ERRCODE = '40001';
                END IF;
                RETURN OLD;
            END;
            $$;
            CREATE CONSTRAINT TRIGGER fail_skyhook_delete_once AFTER DELETE ON {schema}.skyhooks
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION {schema}.fail_skyhook_delete_once();
            """))
            await command.ExecuteNonQueryAsync();

        var corporations = new CorporationStore(rig.Source, rig.Characters, rig.Wallets, rig.WalletTransactions, rig.Skills, () => rig.Now);
        var world = new OrbitalWorld(rig.Sim, rig.Space, rig.Statics, rig.Ships, rig.Characters, corporations, () => rig.Now, rig.Log.Add);
        var notice = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var projectionAttempts = 0;
        var committedWreck = new TaskCompletionSource<SimPlaceWreck>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gate = new SemaphoreSlim(1, 1);
        var service = new SkyhookService(store, world, new SkyhookSources(
            (_, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException(),
            (_, _, _) => Task.CompletedTask,
            (_, type, _, _, _, _) =>
            {
                notice.SetResult(type);
                return Task.CompletedTask;
            })
        {
            SovereigntyGate = gate,
            StageDestructionAsync = async (connection, transaction, hook, _, wreck, token) =>
            {
                projectionAttempts++;
                await using var command = new Npgsql.NpgsqlCommand(
                    $"INSERT INTO {schema}.destroyed_projection (item_id) VALUES ($1)", connection, transaction);
                command.Parameters.AddWithValue(hook.ItemId);
                await command.ExecuteNonQueryAsync(token);
                if (projectionAttempts == 1)
                    throw new TimeoutException();
                return () => committedWreck.TrySetResult(wreck);
            },
        });

        // the game master's /skyhook state changes the deployed skyhook, with the timer a reinforcement needs
        Assert.Null(await service.SetStateAsync(id + 1, OrbitalState.ShieldVulnerable));
        Assert.False(await service.SetStateAsync(id, OrbitalState.HullVulnerable));
        Assert.True(await service.SetStateAsync(id, OrbitalState.ArmorReinforce));
        Assert.True(service.Get(id)!.TimerEndMs >= rig.Now + SkyhookRules.ReinforceMs);
        Assert.True(await service.SetStateAsync(id, OrbitalState.HullVulnerable));
        Assert.Equal((OrbitalState.HullVulnerable, 0L), (service.Get(id)!.State, service.Get(id)!.TimerEndMs));

        var before = service.Get(id)!;
        rig.Sim.Report(new SimStructureDamaged(id, 3, false, new SimStructureAttack(0, 0, 0, 0, 0)));
        var savedWreck = await committedWreck.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.FinishDestructionAsync(before, 0, savedWreck);
        Assert.Equal(284, await notice.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(3, projectionAttempts);
        await using var read = rig.Source.CreateCommand($"SELECT item_id FROM {schema}.destroyed_projection");
        Assert.Equal(id, Assert.IsType<long>(await read.ExecuteScalarAsync()));
        Assert.Null(service.Get(id));
        Assert.Null(await rig.Items.GetAsync(id));
        var reloaded = new OrbitalStore<Skyhook>(rig.Source, schema, "skyhooks");
        await reloaded.LoadAsync();
        Assert.Null(reloaded.Get(id));
        var wreck = Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>());
        Assert.Equal(SkyhookRules.WreckTypeId, wreck.Kind.TypeId);
        Assert.Equal(wreck.WreckId, Assert.Single(await rig.SpaceItems.InSystemAsync(SystemId)).ItemId);
    }

    [PgFact]
    public async Task Legacy_skyhook_cleanup_removes_the_hull_and_placement_on_commit_and_keeps_one_wreck_on_retry()
    {
        await using var rig = await Rig.CreateAsync();
        await Eve.Structures.StructureStore.MigrateAsync(rig.Source, rig.StructureSchema);
        var structures = new Eve.Structures.StructureStore(rig.Source, rig.StructureSchema);
        const long owner = 98_000_001;
        long id;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            id = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(SkyhookRules.TypeId, owner, SystemId, CharacterShips.InSpaceFlag, 1, true));
            await structures.CreateAsync(connection, transaction,
                new Eve.Structures.NewStructure(id, SkyhookRules.TypeId, SystemId, 100, 200, 300, 0, owner, 0, "Test Skyhook", ""));
            await rig.SpaceItems.SaveAsync(connection, transaction,
                new SpaceItem(id, SystemId, [100, 200, 300], [1, 0, 0], 45_000, SkyhookRules.GroupId, owner, 0, 0, 0, 0, long.MaxValue));
            await transaction.CommitAsync();
        }
        var world = new OrbitalWorld(rig.Sim, rig.Space, rig.Statics, rig.Ships, rig.Characters,
            new CorporationStore(rig.Source, rig.Characters, rig.Wallets, rig.WalletTransactions, rig.Skills, () => rig.Now),
            () => rig.Now, rig.Log.Add);
        var row = new System.Text.Json.Nodes.JsonObject
        {
            ["typeID"] = SkyhookRules.TypeId, ["solarSystemID"] = SystemId, ["planetID"] = Planet,
            ["ownerCorpID"] = owner,
        };
        var fail = true;
        var projections = new List<SimPlaceWreck>();
        var cleanup = new LegacySkyhookCleanup(rig.Source, rig.Items, structures, rig.SpaceItems, world,
            (_, _) => Task.FromResult<IReadOnlyList<PlanetBody>>([]),
            async (connection, transaction, hook, _, wreck, token) =>
            {
                var record = (await structures.GetAsync(connection, transaction, hook.ItemId, true, token))!;
                await structures.SaveAsync(connection, transaction, record.Snapshot with { DestroyedMs = rig.Now }, token);
                if (fail)
                    throw new InvalidOperationException("Test interruption before the cleanup commits.");
                return () =>
                {
                    row["destroyed"] = true;
                    if (wreck is not null)
                        projections.Add(wreck);
                };
            });

        await Assert.ThrowsAsync<InvalidOperationException>(() => cleanup.DestroyAsync(id, row, 0, CancellationToken.None));
        Assert.NotNull(await rig.Items.GetAsync(id));
        Assert.NotNull(await rig.SpaceItems.GetAsync(id));
        Assert.Equal(0, (await structures.GetAsync(id))!.Snapshot.DestroyedMs);
        Assert.Empty(projections);

        fail = false;
        Assert.True(await cleanup.DestroyAsync(id, row, 0, CancellationToken.None));
        Assert.True(await cleanup.DestroyAsync(id, row, 0, CancellationToken.None));
        var wreck = Assert.Single(projections);
        Assert.Equal(SkyhookRules.WreckTypeId, wreck.Kind.TypeId);
        Assert.Equal(new[] { 100d, 200d, 300d }, wreck.Position);
        Assert.Null(await rig.Items.GetAsync(id));
        Assert.Null(await rig.SpaceItems.GetAsync(id));
        Assert.Equal(wreck.WreckId, Assert.Single(await rig.SpaceItems.InSystemAsync(SystemId)).ItemId);
        Assert.True((await new Eve.Structures.StructureStore(rig.Source, rig.StructureSchema).GetAsync(id))!.Snapshot.DestroyedMs > 0);
    }

    [PgFact]
    public async Task An_ordinary_corporation_deploys_configures_and_extracts_from_the_same_skyhook()
    {
        await using var rig = await Rig.CreateAsync();
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var (corporationSchema, sovereigntySchema) = ($"sdc_{suffix}", $"sds_{suffix}");
        rig.KeepSchemas([corporationSchema, sovereigntySchema]);
        await CorporationStore.MigrateAsync(rig.Source, corporationSchema);
        await SovDevelopmentIndex.MigrateAsync(rig.Source, sovereigntySchema);
        var corporations = new CorporationStore(rig.Source, rig.Characters, rig.Wallets, rig.WalletTransactions, rig.Skills,
            () => rig.Now, corporationSchema);
        var created = await rig.NewCharacterAsync();
        var (character, ship) = (created.CharacterId, created.ShipId);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var system = rig.Systems.Get(SystemId)!;
            await rig.Characters.SetLocationAsync(connection, transaction, character, SystemId, system.ConstellationId, system.RegionId);
            await rig.Skills.GrantAsync(connection, transaction, character, [new Eve.Skills.CharacterSkill(3363, 1, 1_000)]);
            await rig.WalletTransactions.AdjustAsync(connection, transaction, character, 1_000_000_000m, 0, 10, "", rig.Now, $"deploy:{character}");
            await transaction.CommitAsync();
        }

        var corporation = await corporations.CreateAsync(character, new NewCorporation("Deployment Test", "DPLY", "", "", 0), $"found:{character}");
        Assert.NotNull(await rig.Ships.CreateInShipCargoAsync(character, ship, SkyhookRules.TypeId, 1));
        var item = (await rig.Items.InContainerAsync(ship)).Single(value => value.TypeId == SkyhookRules.TypeId).Id;
        var session = await rig.SessionAsync(created);
        await rig.ShipCallAsync(session, "Undock", await rig.BindShipAsync(session), new PyLong(ship), PyBool.False);
        session.Set("solarsystemid", new PyInt(SystemId));
        session.Set("solarsystemid2", new PyInt(SystemId));
        var shipBound = await rig.BindShipInSpaceAsync(session);
        var parkBound = await rig.BindBeyonceAsync(session);

        var planet = new PlanetBody(Planet, 12, SystemId, 6_000_000, 1, 1e11, 0, 0);
        rig.Sim.PositionAnswers[ship] = [planet.X, 0, -2 * planet.Radius - 50_000];
        var store = new OrbitalStore<Skyhook>(rig.Source, sovereigntySchema, "skyhooks");
        var world = new OrbitalWorld(rig.Sim, rig.Space, rig.Statics, rig.Ships, rig.Characters, corporations, () => rig.Now, rig.Log.Add);
        var hub = new NoticeHub();
        var subscriber = hub.Subscribe(null);
        subscriber.Character = character;
        SkyhookGateway gateway = null!;
        var service = new SkyhookService(store, world, new SkyhookSources(
            (_, _) => Task.FromResult<IReadOnlyList<PlanetBody>>([planet]), (_, _) => Task.FromResult(false),
            (_, _) => Task.FromResult<long?>(null), (_, _) => Task.FromResult(0L), (_, _, _) => Task.CompletedTask,
            (_, _, _, _, _, _) => Task.CompletedTask)
        {
            Reagents = new Dictionary<long, SkyhookReagentDefinition> { [Planet] = Definition },
            SystemChanged = system => gateway.PublishSystem(system),
        });
        var routes = new Dictionary<string, GatewayHandler>();
        gateway = new SkyhookGateway(service, rig.CharacterSessions, 3_396_210, () => rig.Now, hub, rig.Space);
        gateway.Register(routes);
        rig.Containers.LaunchOrbital = (who, id, _, _, token) => service.DeployAsync(who, id, token);
        rig.Beyonce.CallSkyhook = (who, id, method, args, token) =>
            CharacterServicesComposition.CallSkyhookComponentAsync(service, who, id, method, args, token);
        await PlanetStore.MigrateAsync(rig.Source, rig.InventorySchema);
        var planets = new PlanetMgrService(rig.Source, new PlanetStore(rig.Source, rig.InventorySchema),
            await PlanetCatalogLoader.LoadAsync(rig.Source), new DeterministicResourceField(), rig.Items,
            rig.WalletTransactions, rig.Skills, () => rig.Now, (_, _) => Task.CompletedTask,
            _ => Task.CompletedTask, rig.InventorySchema);
        rig.Registry.Register(new PlanetOrbitalRegistryService(planets, () => rig.Now,
            (id, _) => Task.FromResult(service.GetOrbitalSettings(id)), service.UpdateOrbitalSettingsAsync,
            (_, _, _) => Task.FromResult(false)));

        Assert.DoesNotContain(ProtoReader.Fields((await GetLocal()).Payload), field => field.Number == 2);
        var dropped = Assert.IsType<PyDict>(await rig.RegisteredCallAsync(session, shipBound, "Drop", new PyList([new PyLong(item)])));
        var id = (long)Assert.IsType<PyLong>(Assert.Single(Assert.IsType<PyList>(Assert.Single(dropped.Entries).Value).Items)).Value;
        Assert.Equal(corporation.Id, service.Get(id)!.CorporationId);
        Assert.True(subscriber.Frames.Reader.TryRead(out var frame));
        Assert.NotNull(frame);
        var notice = SkillPlanWire.Message(frame.AsMemory(5), 5)!.Value;
        Assert.EndsWith("AllInSolarSystemNotice",
            System.Text.Encoding.UTF8.GetString(SkillPlanWire.Message(notice, 1)!.Value.Span));
        var snapshot = SkillPlanWire.Message(notice, 2)!.Value;
        Assert.Equal(SystemId, SkillPlanWire.VarintOf(SkillPlanWire.Message(snapshot, 2)!.Value, 1));
        var announced = SkillPlanWire.Message(snapshot, 1)!.Value;
        Assert.Equal(id, SkillPlanWire.VarintOf(SkillPlanWire.Message(announced, 1)!.Value, 1));
        Assert.Equal(Reagent, SkillPlanWire.VarintOf(SkillPlanWire.Message(SkillPlanWire.Message(announced, 4)!.Value, 6)!.Value, 1));

        var pending = await LocalRow();
        Assert.Equal(id, SkillPlanWire.VarintOf(SkillPlanWire.Message(pending, 1)!.Value, 1));
        Assert.Equal(0, SkillPlanWire.VarintOf(pending, 3));
        Assert.Equal(Reagent, SkillPlanWire.VarintOf(SkillPlanWire.Message(SkillPlanWire.Message(pending, 4)!.Value, 3)!.Value, 1));

        const string registry = "planetOrbitalRegistryBroker";
        var bind = Assert.IsType<PyTuple>(await rig.WireCallAsync(session, registry, "MachoBindObject",
            [new PyInt(SystemId), Py.Tuple(new PyStr("GetSettingsInfo"), Py.Tuple(new PyLong(id)), PyNone.Instance)]));
        var oid = Rig.OidOf(bind.Items[0]);
        var settings = Assert.IsType<PyTuple>(bind.Items[1]);
        Assert.Equal(6, settings.Items.Count);
        var taxRates = new PyObject(new PyStr("utillib.KeyVal"), Assert.IsType<PyObject>(settings.Items[1]).Args);
        Assert.Same(PyNone.Instance, await rig.WireCallAsync(session, registry, "UpdateSettings",
            [new PyLong(id), new PyInt(17), taxRates, settings.Items[2], settings.Items[3], settings.Items[4], settings.Items[5]],
            oid: oid));
        var updatedSettings = Assert.IsType<PyTuple>(
            await rig.WireCallAsync(session, registry, "GetSettingsInfo", [new PyLong(id)], oid: oid));
        Assert.Equal(new PyInt(17), updatedSettings.Items[0]);

        rig.Now += 1_800_000 + 3_600_000;
        await service.SettleAsync();
        Assert.Equal(1, SkillPlanWire.VarintOf(await LocalRow(), 3));
        rig.Sim.PositionAnswers[ship] = service.Get(id)!.Position;
        rig.Sim.PositionAnswers[id] = service.Get(id)!.Position;
        Assert.Same(PyBool.True, await rig.RegisteredCallAsync(session, parkBound, "CallComponentFromClient",
            new PyLong(id), new PyStr("orbitalSkyhook"), new PyStr("IsCharacterAuthorised")));
        Assert.Equal(new PyInt(3), await rig.RegisteredCallAsync(session, parkBound, "CallComponentFromClient",
            new PyLong(id), new PyStr("orbitalSkyhook"), new PyStr("ExtractReagentsToShip"), new PyInt(CharacterShips.CargoFlag), new PyInt(3)));
        Assert.Equal(3, (await rig.Items.InContainerAsync(ship)).Single(value => value.TypeId == Reagent).Quantity);
        Assert.Equal(17, service.Get(id)!.ReagentStock!.Secured);

        var reloaded = new OrbitalStore<Skyhook>(rig.Source, sovereigntySchema, "skyhooks");
        await reloaded.LoadAsync();
        Assert.Equal(17, reloaded.Get(id)!.Settings!.ReinforceHour);
        Assert.Equal(17, reloaded.Get(id)!.ReagentStock!.Secured);

        Task<GatewayAnswer> GetLocal()
        {
            const string request = "eve_public.sovereignty.skyhook.api.GetAllLocalRequest";
            return routes[request](new GatewayRequest([], request, [], character), CancellationToken.None);
        }

        async Task<ReadOnlyMemory<byte>> LocalRow()
        {
            var answer = await GetLocal();
            Assert.Equal(200u, answer.StatusCode);
            return SkillPlanWire.Message(answer.Payload, 2)!.Value;
        }
    }

    [PgFact]
    public async Task Concurrent_skyhook_extraction_grants_only_committed_stock_and_keeps_the_cycle_after_restart()
    {
        await using var rig = await Rig.CreateAsync();
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var (corporationSchema, sovereigntySchema) = ($"src_{suffix}", $"srs_{suffix}");
        rig.KeepSchemas([corporationSchema, sovereigntySchema]);
        await CorporationStore.MigrateAsync(rig.Source, corporationSchema);
        await SovDevelopmentIndex.MigrateAsync(rig.Source, sovereigntySchema);
        var corporations = new CorporationStore(rig.Source, rig.Characters, rig.Wallets, rig.WalletTransactions, rig.Skills, () => rig.Now, corporationSchema);
        var created = await rig.NewCharacterAsync();
        var (character, ship) = (created.CharacterId, created.ShipId);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var system = rig.Systems.Get(SystemId)!;
            await rig.Characters.SetLocationAsync(connection, transaction, character, SystemId, system.ConstellationId, system.RegionId);
            await rig.Skills.GrantAsync(connection, transaction, character, [new Eve.Skills.CharacterSkill(3363, 1, 1_000)]); // Corporation Management
            await rig.WalletTransactions.AdjustAsync(connection, transaction, character, 1_000_000_000m, 0, 10, "", rig.Now, $"skyhook:{character}");
            await transaction.CommitAsync();
        }

        var corporation = await corporations.CreateAsync(character, new NewCorporation("Reagent Test", "RGT", "", "", 0), $"found:{character}");
        var session = await rig.SessionAsync(created);
        await rig.ShipCallAsync(session, "Undock", await rig.BindShipAsync(session), new PyLong(ship), PyBool.False);
        session.Set("solarsystemid", new PyInt(SystemId));
        var store = NewStore();
        const long skyhookId = 1_000_002_000_000;
        var initial = rig.Now;
        var hook = new Skyhook(skyhookId, SystemId, Planet, 11, corporation.Id, 0, [10_000, 0, 0], 45_000, initial, 0)
            { State = OrbitalState.ShieldVulnerable };
        await store.AddAsync(hook);
        rig.Sim.PositionAnswers[ship] = hook.Position;
        rig.Sim.PositionAnswers[skyhookId] = hook.Position;
        var world = new OrbitalWorld(rig.Sim, rig.Space, rig.Statics, rig.Ships, rig.Characters, corporations, () => rig.Now, rig.Log.Add);
        var notices = new System.Collections.Concurrent.ConcurrentQueue<SkyhookReagentStock>();
        var sources = new SkyhookSources((_, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException(), (_, _, _) => Task.CompletedTask,
            (_, _, _, _, _, _) => Task.CompletedTask)
        {
            Reagents = new Dictionary<long, SkyhookReagentDefinition> { [Planet] = Definition },
            ReagentsChanged = changed => notices.Enqueue(changed.ReagentStock!),
        };
        var service = new SkyhookService(store, world, sources);
        rig.Now += 3_600_000;
        await service.SettleAsync();
        Assert.Equal((20L, 21L), (service.Get(skyhookId)!.ReagentStock!.Secured, service.Get(skyhookId)!.ReagentStock!.Unsecured));
        Assert.Single(notices);

        var taken = await Task.WhenAll(Take(), Take());
        Assert.Contains(15L, taken);
        Assert.Contains(0L, taken);
        Assert.Equal(15, (await rig.Items.InContainerAsync(ship)).Single(item => item.TypeId == Reagent).Quantity);
        Assert.Equal(2, notices.Count);

        var reloaded = NewStore();
        await reloaded.LoadAsync();
        var restarted = new SkyhookService(reloaded, world, sources);
        Assert.Equal(new SkyhookReagentStock(5, 21, initial + 3_600_000, 50), restarted.Get(skyhookId)!.ReagentStock);
        rig.Now += 3_600_000;
        await restarted.SettleAsync();
        Assert.Equal(new SkyhookReagentStock(26, 41, initial + 7_200_000), restarted.Get(skyhookId)!.ReagentStock);
        var gateway = new Dictionary<string, GatewayHandler>();
        new SkyhookGateway(restarted, rig.CharacterSessions, 3_396_210, () => rig.Now, new NoticeHub(), rig.Space).Register(gateway);
        var payload = new ProtoWriter();
        payload.Message(1, ProtoWriter.Identifier(skyhookId));
        const string request = "eve_public.sovereignty.skyhook.api.GetRequest";
        var answer = await gateway[request](new GatewayRequest([], request, payload.ToArray(), character), CancellationToken.None);
        Assert.Equal(200u, answer.StatusCode);
        var stock = SkillPlanWire.Message(SkillPlanWire.Message(answer.Payload, 2)!.Value, 4)!.Value;
        Assert.Equal((26L, 41L), (SkillPlanWire.VarintOf(stock, 1), SkillPlanWire.VarintOf(stock, 2)));

        session.Set("accountRole", new PyLong(GameMasterRoles.Gml));
        var modify = new GatewayRequest([], ModifyRequest, ModifyStock(skyhookId, 1, rig.Now), character);
        var updated = await gateway[ModifyRequest](modify, default);
        Assert.Equal(200u, updated.StatusCode);
        var changed = new SkyhookReagentStock(12, 35, rig.Now);
        Assert.Equal(changed, notices.Last());
        var afterEdit = NewStore();
        await afterEdit.LoadAsync();
        Assert.Equal(changed, afterEdit.Get(skyhookId)!.ReagentStock);
        rig.Now += 3_600_000;
        await restarted.SettleAsync();
        Assert.Equal(new SkyhookReagentStock(32, 56, rig.Now, 50), restarted.Get(skyhookId)!.ReagentStock);

        async Task<long> Take()
        {
            try
            {
                return await service.ExtractReagentsAsync(session, skyhookId, CharacterShips.CargoFlag, 15, CancellationToken.None);
            }
            catch (MachoWrappedException)
            {
                return 0;
            }
        }

        OrbitalStore<Skyhook> NewStore() => new(rig.Source, sovereigntySchema, "skyhooks");
    }
}
