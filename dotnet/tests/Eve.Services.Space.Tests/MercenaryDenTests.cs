using System.Numerics;
using System.Reflection;
using System.Text.Json.Nodes;
using Eve.Content;
using Eve.Corporations;
using Eve.Dungeons;
using Eve.Host;
using Eve.Host.MercenaryDens;
using Eve.Host.PublicGateway;
using Eve.Marshal;
using Eve.Npc;
using Eve.Planets;
using Eve.Scheduler;
using Eve.Services.Space.Waves;
using Eve.Ships;
using Eve.Skills;
using Eve.Space;

namespace Eve.Services.Space.Tests;

/// <summary>The orbital skyhooks and the mercenary dens: what time, hits and operations do to them, and their life from the hold of a ship to the wreck.</summary>
public sealed class MercenaryDenTests
{
    private const long T0 = 1_800_000_000_000, Hour = 3_600_000, Level = 17_280_000;
    private const double Recharge = 86_400_000;
    private static readonly DenOperation[] Operations = [new(12367, 10, -20, 350), new(12368, 10, -20, 350), new(12369, 10, -20, 350)];

    private static Skyhook Hook(int state = 0) => new(1, 30000021, 40, 11, 98, 0, [0, 0, 0], 45_000, T0, 8_860) { State = state };

    private static MercenaryDen Den() =>
        new(2, 85230, 30000021, 40, 11, 1, 140, 98, 0, [0, 0, 0], T0, 8_860, T0 + 6 * Hour) { ShieldAtMs = T0 };

    [Fact]
    public async Task Damage_write_drain_waits_only_for_the_named_item()
    {
        var writes = new StructureDamagePersistence();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = writes.Enqueue(1, () =>
        {
            started.SetResult();
            return release.Task;
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(writes.DrainAsync(1).IsCompleted);
        Assert.True(writes.DrainAsync(2).IsCompleted);
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(writes.DrainAsync(1).IsCompleted);
    }

    [Fact]
    public void A_skyhook_is_reinforced_once_and_repairs_itself_when_it_is_left_alone()
    {
        Assert.False(SkyhookRules.Advance(Hook(), T0 - 1).Online);
        var online = SkyhookRules.Advance(Hook(), T0);
        Assert.Equal(OrbitalState.ShieldVulnerable, online.State);
        Assert.Same(online, SkyhookRules.Advance(online, T0 + 100 * Hour));

        var reinforced = SkyhookRules.Hit(online, 1, T0, 12, 0.5);
        Assert.Equal(OrbitalState.ArmorReinforce, reinforced.State);
        Assert.InRange(reinforced.TimerEndMs, T0 + SkyhookRules.ReinforceMs, T0 + SkyhookRules.ReinforceMs + 24 * Hour);
        Assert.Equal(12, DateTimeOffset.FromUnixTimeMilliseconds(reinforced.TimerEndMs).Hour);
        Assert.Same(reinforced, SkyhookRules.Hit(reinforced, 2, T0 + 1, 12, 0.5));

        var open = SkyhookRules.Advance(reinforced, reinforced.TimerEndMs);
        Assert.Equal(OrbitalState.ArmorVulnerable, open.State);
        var hull = SkyhookRules.Hit(open, 2, reinforced.TimerEndMs + 1000, 12, 0.5);
        Assert.Equal(OrbitalState.HullVulnerable, hull.State);
        Assert.Same(hull, SkyhookRules.Advance(hull, hull.QuietSinceMs + SkyhookRules.RepairMs - 1));
        Assert.Equal(OrbitalState.ShieldVulnerable, SkyhookRules.Advance(hull, hull.QuietSinceMs + SkyhookRules.RepairMs).State);
        var checkpoint = new SimStructureCheckpoint(OrbitalState.ShieldVulnerable, T0, new SimCondition(0, 0, 0.8, 1), 0, 0, 0);
        Assert.Null(SkyhookRules.Hit(online with { DamageCheckpoint = checkpoint }, 1, T0, 12, 0.5).DamageCheckpoint);
        Assert.Null(SkyhookRules.Advance(hull with { DamageCheckpoint = checkpoint }, hull.QuietSinceMs + SkyhookRules.RepairMs).DamageCheckpoint);
    }

    [Fact]
    public void A_den_grows_five_levels_a_day_and_makes_infomorphs_every_hour()
    {
        Assert.Same(Den().Activities, MercenaryDenRules.Advance(Den(), T0 - 1, Operations).Activities);
        Assert.False(MercenaryDenRules.Advance(Den(), T0 - 1, Operations).Active);

        var day = MercenaryDenRules.Advance(Den(), T0 + 24 * Hour, Operations);
        Assert.Equal((5, 5, T0 + 5 * Level, false), (day.Development, day.Anarchy, day.DevelopmentAtMs, day.Paused));
        Assert.InRange(day.Infomorphs, 24 * 65, 24 * 100);
        Assert.Equal(T0 + 24 * Hour, day.InfomorphTickMs);
        // the same however often it is looked at
        var steps = Den();
        for (var hour = 0; hour <= 24; hour++)
            steps = MercenaryDenRules.Advance(steps, T0 + hour * Hour, Operations);
        Assert.Equal((day.Development, day.DevelopmentAtMs, day.Infomorphs), (steps.Development, steps.DevelopmentAtMs, steps.Infomorphs));

        var old = MercenaryDenRules.Advance(Den(), T0 + 400 * 24 * Hour, Operations);
        Assert.Equal((100, 100, (long)MercenaryDenRules.InfomorphCapacity), (old.Development, old.Anarchy, old.Infomorphs));
        Assert.Equal([1, 1, 2, 4, 5], new[] { 0, 19, 20, 99, 100 }.Select(MercenaryDenRules.StageOf));
        Assert.Equal([0L, 0, 886, 1772, 3544], Enumerable.Range(1, 5).Select(stage => MercenaryDenRules.WorkforceTaken(8_860, stage)));
        Assert.Equal((78, 120), MercenaryDenRules.InfomorphBand(5));
    }

    [Fact]
    public void A_reinforced_den_stops_growing_and_starts_over_when_its_shield_is_whole_again()
    {
        var den = MercenaryDenRules.Advance(Den(), T0 + Level + 1000, Operations);
        var scratched = MercenaryDenRules.Hit(den, false, 0.6, Recharge, T0 + Level + 1000, 0.5);
        Assert.Equal((OrbitalState.ShieldVulnerable, 0.6), (scratched.State, scratched.Shield));
        Assert.InRange(MercenaryDenRules.ShieldAt(scratched, Recharge, T0 + Level + Hour), 0.61, 0.99);

        var at = T0 + 2 * Level - 1000;
        var reinforced = MercenaryDenRules.Hit(MercenaryDenRules.Advance(scratched, at, Operations), true, 0, Recharge, at, 0.5);
        Assert.Equal((OrbitalState.ArmorReinforce, at + 24 * Hour, true, 1), (reinforced.State, reinforced.TimerEndMs, reinforced.Paused, reinforced.Development));
        Assert.Same(reinforced, MercenaryDenRules.Hit(reinforced, true, 0, Recharge, at + 1, 0.5));

        // a second before the next level when it was paused, so a second after it goes on
        var open = MercenaryDenRules.Advance(reinforced, reinforced.TimerEndMs, Operations);
        Assert.Equal((OrbitalState.ArmorVulnerable, false, 1), (open.State, open.Paused, open.Development));
        Assert.Equal(2, MercenaryDenRules.Advance(open, reinforced.TimerEndMs + 1000, Operations).Development);
        Assert.Equal(OrbitalState.ArmorVulnerable, MercenaryDenRules.Hit(open, true, 0, Recharge, reinforced.TimerEndMs + 1, 0.5).State);
        Assert.Equal(OrbitalState.ArmorReinforce, MercenaryDenRules.Hit(open, true, 0, Recharge, reinforced.TimerEndMs + 72 * Hour, 0.5).State);
    }

    [Fact]
    public void A_den_offers_three_operations_and_a_cleared_one_changes_it_once()
    {
        var den = MercenaryDenRules.Advance(Den(), T0 + 6 * Hour, Operations);
        Assert.Equal([12367, 12368, 12369], den.Activities.Select(activity => activity.DungeonId));
        Assert.Equal(T0 + 12 * Hour, den.NextActivitiesMs);
        Assert.Empty(MercenaryDenRules.Advance(den, T0 + 9 * Hour, Operations).Activities);

        var id = den.Activities[0].Id;
        Assert.Null(MercenaryDenRules.Complete(den, id, T0 + 6 * Hour, Operations));
        var started = den with { Anarchy = 15, Activities = [den.Activities[0] with { Started = true }, .. den.Activities[1..]] };
        var done = MercenaryDenRules.Complete(started, id, T0 + 6 * Hour, Operations)!.Value;
        Assert.Equal(new DenOperation(12367, 10, -15, 0), done.Applied);
        Assert.Equal((started.Development + 10, 0, 2), (done.Den.Development, done.Den.Anarchy, done.Den.Activities.Length));
        Assert.Null(MercenaryDenRules.Complete(done.Den, id, T0 + 6 * Hour, Operations));
        Assert.Equal(new DenOperation(12367, 0, -15, 350), MercenaryDenRules.Complete(started with { Development = 100 }, id, T0 + 6 * Hour, Operations)!.Value.Applied);
    }

    [Fact]
    public void The_client_names_an_operation_by_the_number_of_its_uuid()
    {
        var id = Guid.Parse("f1e2d3c4-b5a6-4978-8a9b-0c1d2e3f4a5b");
        static PyValue Instance(string name, params (string, PyValue)[] state) =>
            new PyObjectEx(ObjectExKind.Ex2, PyTuple.Of(PyTuple.Of(new PyToken(name)), new PyDict([.. state.Select(entry => KeyValuePair.Create<PyValue, PyValue>(new PyStr(entry.Item1), entry.Item2))])), [], []);
        PyValue Identifier(string mode, PyValue number) => Instance("evedungeons.common.instance_identifier.DungeonInstanceIdentifier",
            ("_mode", new PyStr(mode)), ("_value", Instance("uuid.UUID", ("int", number))));
        var number = new BigInteger(id.ToByteArray(bigEndian: true), isUnsigned: true, isBigEndian: true);

        Assert.Equal(id, BeyonceService.ExternalActivity(Identifier("_MODE_EXTERNAL_ACTIVITY", new PyBigInteger(number))));
        Assert.Equal(Guid.Parse("00000000-0000-0000-0000-000000000007"), BeyonceService.ExternalActivity(Identifier("_MODE_EXTERNAL_ACTIVITY", new PyInt(7))));
        Assert.Null(BeyonceService.ExternalActivity(Identifier("_MODE_PERMANENT", new PyBigInteger(number))));
        Assert.Null(BeyonceService.ExternalActivity(Identifier("_MODE_EXTERNAL_ACTIVITY", new PyBigInteger(number << 8))));
        Assert.Null(BeyonceService.ExternalActivity(Identifier("_MODE_EXTERNAL_ACTIVITY", new PyInt(-1))));
        Assert.Null(BeyonceService.ExternalActivity(new PyInt(7)));
    }

    [Fact]
    public void The_operation_of_the_real_clients_bytes_is_read()
    {
        // what the client's own marshaller writes for DungeonInstanceIdentifier.create_external_activity_instance_id: its names are buffers
        var bytes = Convert.FromHexString("7E00000000232C25024065766564756E67656F6E732E636F6D6D6F6E2E696E7374616E63655F6964656E7469666965722E44756E67656F6E496E7374616E63654964656E7469666965721602232C250209757569642E5555494416012F10C9E59119FC0BA2BE264916901CCAD0101303696E742D2D13065F76616C756513175F4D4F44455F45585445524E414C5F414354495649545913055F6D6F64652D2D");
        Assert.Equal(Guid.Parse("10d0ca1c-9016-4926-bea2-0bfc1991e5c9"), BeyonceService.ExternalActivity(MarshalCodec.DecodeInbound(bytes)));
    }

    [PgFact]
    public async Task A_skyhook_and_a_den_live_from_the_hold_to_the_wreck()
    {
        const int system = 30000021, peerSystem = system + 1;
        await using var rig = await Rig.CreateAsync();
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var (corporationSchema, sovereigntySchema) = ($"dc_{suffix}", $"ds_{suffix}");
        string[] waveSchemas = [$"dj_{suffix}", $"dt_{suffix}", $"dw_{suffix}"];
        rig.KeepSchemas([corporationSchema, sovereigntySchema, .. waveSchemas]);
        await rig.UseBusAsync();
        await CorporationStore.MigrateAsync(rig.Source, corporationSchema);
        await SovDevelopmentIndex.MigrateAsync(rig.Source, sovereigntySchema);
        var corporations = new CorporationStore(rig.Source, rig.Characters, rig.Wallets, rig.WalletTransactions, rig.Skills, () => rig.Now, corporationSchema);

        var created = await rig.NewCharacterAsync();
        var (character, ship) = (created.CharacterId, created.ShipId);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Skills.GrantAsync(connection, transaction, character, [new CharacterSkill(MercenaryDenRules.SkillTypeId, 1, 1_000), new CharacterSkill(3363, 1, 1_000)]);
            var place = rig.Systems.Get(system)!;
            await rig.Characters.SetLocationAsync(connection, transaction, character, system, place.ConstellationId, place.RegionId);
            await transaction.CommitAsync();
        }
        var items = new List<long>();
        foreach (var type in new[] { SkyhookRules.TypeId, 85230, 85230 })
        {
            Assert.NotNull(await rig.Ships.CreateInShipCargoAsync(character, ship, type, 1));
            items.Add((await rig.Items.InContainerAsync(ship)).Where(item => item.TypeId == type).Max(item => item.Id));
        }
        var session = await rig.SessionAsync(created);
        await rig.ShipCallAsync(session, "Undock", await rig.BindShipAsync(session), new PyLong(ship), PyBool.False);
        session.Set("solarsystemid", new PyInt(system));
        await rig.BindBeyonceAsync(session);

        var notices = new List<(int Type, long[] To)>();
        var records = new List<(int State, bool Destroyed)>();
        Task Notify(long sender, int type, IEnumerable<long> to, string key, JsonObject data, CancellationToken token)
        {
            lock (notices)
                notices.Add((type, [.. to]));
            return Task.CompletedTask;
        }
        var world = new OrbitalWorld(rig.Sim, rig.Space, rig.Statics, rig.Ships, rig.Characters, corporations, () => rig.Now, rig.Log.Add);
        var hookStore = new OrbitalStore<Skyhook>(rig.Source, sovereigntySchema, "skyhooks");
        var denStore = new OrbitalStore<MercenaryDen>(rig.Source, sovereigntySchema, "mercenary_dens");
        await using var projectionStore = new Eve.GameStore.PersistenceStore(rig.Source, sovereigntySchema);
        await projectionStore.EnsureSchemaAsync();
        await using var projectionOwner = await Eve.GameStore.OwnerSession.StartAsync(projectionStore, Eve.GameStore.PersistenceRoles.World, suffix);
        await using var projectionCache = new Eve.GameStore.GameStoreCache(projectionStore, projectionOwner,
            new Eve.GameStore.GameStoreCacheOptions { ProcessRole = Eve.GameStore.PersistenceRoles.World });
        await projectionCache.LoadAsync("sovereignty");
        Assert.True(projectionCache.Write("sovereignty", null, new JsonObject
        {
            ["skyhooks"] = new JsonObject(), ["systems"] = new JsonObject(),
        }).Success);
        await projectionCache.FlushTableAndWaitAsync("sovereignty");
        using var sovereigntyGate = new SemaphoreSlim(1, 1);
        var definitions = await PersistenceSovHubGateway.LoadDefinitionsAsync(new Eve.Sde.SdeReader(rig.Source));
        var resourceChanges = new List<Eve.Host.PublicGateway.SovHubView>();
        PersistenceSovHubGateway Accounting(Eve.GameStore.GameStoreCache snapshot) => new(rig.Source, projectionStore, projectionOwner, snapshot,
            sovereigntyGate, rig.Items, definitions, new Eve.Universe.StargateGraph([(system, peerSystem)]), () => rig.Now,
            (_, _) => ValueTask.FromResult((0L, 0L)), (_, _, _, _) => ValueTask.FromResult(false),
            (_, _, _, _) => Task.FromResult(0L), (_, _) => { }, (_, _, view) => resourceChanges.Add(view), events: rig.Events);
        var accounting = Accounting(projectionCache);
        var planet = new PlanetBody(40_001_415, 11, system, 6_000_000, 1, 1e11, 0, 0);
        var failProduction = false;
        var skyhooks = new SkyhookService(hookStore, world, new SkyhookSources((_, _) => Task.FromResult<IReadOnlyList<PlanetBody>>([planet]), (_, _) => Task.FromResult(false),
            (_, _) => Task.FromResult<long?>(null), (_, _) => Task.FromResult(8_860L),
            (hook, destroyed, _) =>
            {
                records.Add((hook.State, destroyed));
                return Task.CompletedTask;
            }, Notify)
        {
            SovereigntyGate = sovereigntyGate,
            StageProductionAsync = async (connection, transaction, before, after, at, token) =>
            {
                var committed = await accounting.StageSkyhookProductionAsync(connection, transaction, before, after, at, token);
                if (failProduction)
                    throw new InvalidOperationException();
                return committed;
            },
        });
        var dens = new MercenaryDenService(denStore, world, skyhooks, new MercenaryDenSources(Operations,
            async (who, skill, token) =>
            {
                await using var connection = await rig.Source.OpenConnectionAsync(token);
                await using var transaction = await connection.BeginTransactionAsync(token);
                return await rig.Skills.LevelAsync(connection, transaction, who, skill, token);
            }, (_, _) => Task.FromResult<IReadOnlyList<double[]>>([]), Notify, rig.CharacterSessions.Of));
        rig.Containers.LaunchOrbital = (who, item, type, group, token) =>
            group == SkyhookRules.GroupId ? skyhooks.DeployAsync(who, item, token) : dens.DeployAsync(who, item, type, token);
        Task<long?> Launch(long item) => rig.Containers.LaunchFromShipAsync(session, item, CancellationToken.None);

        // a member of an NPC corporation has no right to a skyhook, the CEO of a player corporation has
        rig.Sim.PositionAnswers[ship] = [planet.X, 0, -2 * planet.Radius - 50_000];
        await Assert.ThrowsAsync<MachoWrappedException>(() => Launch(items[0]));
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.WalletTransactions.AdjustAsync(connection, transaction, character, 1_000_000_000m, 0, 10, "", rig.Now, $"test:{character}");
            await transaction.CommitAsync();
        }
        var corporation = await corporations.CreateAsync(character, new NewCorporation("Skyhook Test", "SKYT", "", "", 0), $"found:{character}");
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var reject = new Npgsql.NpgsqlCommand($"ALTER TABLE {sovereigntySchema}.skyhooks ADD CONSTRAINT reject_deployment CHECK (false) NOT VALID", connection))
            await reject.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Launch(items[0]));
        var retained = Assert.IsType<Eve.Inventory.Item>(await rig.Items.GetAsync(items[0]));
        Assert.Equal((character, ship, CharacterShips.CargoFlag), (retained.OwnerId, retained.LocationId, retained.Flag));
        var failedRestart = new OrbitalStore<Skyhook>(rig.Source, sovereigntySchema, "skyhooks");
        await failedRestart.LoadAsync();
        Assert.Null(failedRestart.Get(items[0]));
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var allow = new Npgsql.NpgsqlCommand($"ALTER TABLE {sovereigntySchema}.skyhooks DROP CONSTRAINT reject_deployment", connection))
            await allow.ExecuteNonQueryAsync();
        var hookId = Assert.IsType<long>(await Launch(items[0]));
        var deployedRestart = new OrbitalStore<Skyhook>(rig.Source, sovereigntySchema, "skyhooks");
        await deployedRestart.LoadAsync();
        Assert.Equal(corporation.Id, deployedRestart.Get(hookId)!.CorporationId);
        var placed = Assert.Single(rig.Sim.Heard.OfType<SimPlaceStructure>(), body => body.StructureId == hookId);
        Assert.Equal((SkyhookRules.GroupId, corporation.Id, 45_000d, 0), (placed.GroupId, placed.OwnerId, placed.Radius, placed.Status.State));
        Assert.Equal([planet.X, 0, -2 * planet.Radius], placed.Position);

        // no den at a skyhook that is not online yet
        Assert.Null(await Launch(items[1]));
        rig.Now += 1_800_000;
        await skyhooks.SettleAsync();
        Assert.Equal((OrbitalState.ShieldVulnerable, false), Assert.Single(records));
        const int suppression = 81_619;
        const long hubId = 1_000_200_001;
        var upgrade = definitions[suppression];
        Assert.True(upgrade.HourlyFuel > 0 && upgrade.Workforce <= 5_860 &&
            upgrade.Power <= Eve.Services.Core.SovUpgradeBudget.FallbackStarPower);
        var startingFuel = checked((long)upgrade.HourlyFuel * 10);
        var hookKey = hookId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var systemKey = system.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var fuelKey = upgrade.FuelTypeId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(projectionCache.Write("sovereignty", $"/skyhooks/{hookKey}", new JsonObject
        {
            ["itemID"] = hookId, ["typeID"] = SkyhookRules.TypeId, ["solarSystemID"] = system,
            ["corporationID"] = corporation.Id, ["productionActive"] = true, ["workforce"] = 8_860,
        }).Success);
        Assert.True(projectionCache.Write("sovereignty", $"/systems/{systemKey}", new JsonObject
        {
            ["infrastructureHubID"] = hubId, ["corporationID"] = corporation.Id, ["allianceID"] = 99_000_001,
            ["workforceConfiguration"] = new JsonObject { ["mode"] = "export", ["destinationSystemID"] = peerSystem, ["amount"] = 3_000 },
            ["hubReagents"] = new JsonObject { [fuelKey] = startingFuel },
            ["hubReagentsSettledMs"] = rig.Now - Hour,
            ["hubStartupPaid"] = new JsonArray(JsonValue.Create(suppression)),
            ["hubUpgradeConfiguration"] = new JsonArray(new JsonObject { ["typeID"] = suppression, ["online"] = true }),
        }).Success);
        Assert.True(projectionCache.Write("sovereignty", $"/systems/{peerSystem}", new JsonObject
        {
            ["infrastructureHubID"] = hubId + 1, ["corporationID"] = corporation.Id, ["allianceID"] = 99_000_001,
            ["workforceConfiguration"] = new JsonObject
            {
                ["mode"] = "import", ["sourceSystemIDs"] = new JsonArray(JsonValue.Create(system)),
            },
        }).Success);
        await projectionCache.FlushTableAndWaitAsync("sovereignty");
        var activationNotices = new NoticeHub();
        var activationSubscriber = activationNotices.Subscribe(null);
        activationSubscriber.Character = character;
        var activationGateway = new SkyhookGateway(skyhooks, rig.CharacterSessions, 3_396_210, () => rig.Now, activationNotices, rig.Space);
        var activationRoutes = new Dictionary<string, GatewayHandler>();
        activationGateway.Register(activationRoutes);
        var identifier = new ProtoWriter();
        identifier.Message(1, SkillPlanWire.EncodeTypeId(hookId));
        Task<GatewayAnswer> SwitchProduction(bool active)
        {
            var type = $"eve_public.sovereignty.skyhook.api.{(active ? "Activate" : "Deactivate")}Request";
            return activationRoutes[type](new GatewayRequest([], type, identifier.ToArray(), character), CancellationToken.None);
        }
        Assert.True(projectionCache.Write("sovereignty", $"/skyhooks/{hookKey}/corporationID", JsonValue.Create(corporation.Id + 1)).Success);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SwitchProduction(false));
        Assert.True(hookStore.Get(hookId)!.Producing);
        Assert.True(projectionCache.Write("sovereignty", $"/skyhooks/{hookKey}/corporationID", JsonValue.Create(corporation.Id)).Success);
        failProduction = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => SwitchProduction(false));
        var failedProductionRestart = new OrbitalStore<Skyhook>(rig.Source, sovereigntySchema, "skyhooks");
        await failedProductionRestart.LoadAsync();
        Assert.True(failedProductionRestart.Get(hookId)!.Producing);
        Assert.True(projectionCache.Read("sovereignty", $"/skyhooks/{hookKey}/productionActive").Data!.GetValue<bool>());
        await using (var failedProjection = new Eve.GameStore.GameStoreCache(projectionStore, projectionOwner,
            new Eve.GameStore.GameStoreCacheOptions { ProcessRole = Eve.GameStore.PersistenceRoles.World }))
        {
            await failedProjection.LoadAsync("sovereignty");
            Assert.True(failedProjection.Read("sovereignty", $"/skyhooks/{hookKey}/productionActive").Data!.GetValue<bool>());
        }
        Assert.Empty(resourceChanges);
        failProduction = false;
        Assert.Equal(200u, (await SwitchProduction(false)).StatusCode);
        Assert.True(activationSubscriber.Frames.Reader.TryRead(out var deactivatedNotice));
        Assert.NotNull(deactivatedNotice);
        var deactivatedPayload = SkillPlanWire.Message(deactivatedNotice.AsMemory(5), 5)!.Value;
        Assert.EndsWith("ActivationNotice", System.Text.Encoding.UTF8.GetString(SkillPlanWire.Message(deactivatedPayload, 1)!.Value.Span));
        Assert.Equal(0, SkillPlanWire.VarintOf(SkillPlanWire.Message(deactivatedPayload, 2)!.Value, 4));
        Assert.Equal(2, resourceChanges.Count);
        Assert.Equal(Eve.Services.Core.SovUpgradeBudget.PowerStateLow,
            Assert.Single(Assert.Single(resourceChanges, view => view.SystemId == system).Upgrades).PowerState);
        Assert.Equal(0UL, Assert.Single(resourceChanges, view => view.SystemId == peerSystem).TotalWorkforce);
        await using (var reopened = new Eve.GameStore.GameStoreCache(projectionStore, projectionOwner,
            new Eve.GameStore.GameStoreCacheOptions { ProcessRole = Eve.GameStore.PersistenceRoles.World }))
        {
            await reopened.LoadAsync("sovereignty");
            Assert.False(reopened.Read("sovereignty", $"/skyhooks/{hookKey}/productionActive").Data!.GetValue<bool>());
            Assert.Equal(Eve.Services.Core.SovUpgradeBudget.PowerStateLow, Assert.Single(Accounting(reopened).ReadSystem(system)!.Upgrades).PowerState);
            Assert.Equal(0UL, Accounting(reopened).ReadSystem(peerSystem)!.TotalWorkforce);
            Assert.Equal(startingFuel - upgrade.HourlyFuel,
                long.Parse(reopened.Read("sovereignty", $"/systems/{systemKey}/hubReagents/{fuelKey}").Data!.ToString(),
                    System.Globalization.CultureInfo.InvariantCulture));
        }
        var pausedRestart = new OrbitalStore<Skyhook>(rig.Source, sovereigntySchema, "skyhooks");
        await pausedRestart.LoadAsync();
        Assert.True(pausedRestart.Get(hookId)!.ProductionPaused);
        rig.Now += Hour;
        Assert.Equal(200u, (await SwitchProduction(true)).StatusCode);
        Assert.True(activationSubscriber.Frames.Reader.TryRead(out var activatedNotice));
        Assert.NotNull(activatedNotice);
        var activatedPayload = SkillPlanWire.Message(activatedNotice.AsMemory(5), 5)!.Value;
        Assert.EndsWith("ActivationNotice", System.Text.Encoding.UTF8.GetString(SkillPlanWire.Message(activatedPayload, 1)!.Value.Span));
        Assert.Equal(1, SkillPlanWire.VarintOf(SkillPlanWire.Message(activatedPayload, 2)!.Value, 4));
        Assert.Equal(4, resourceChanges.Count);
        Assert.Equal(Eve.Services.Core.SovUpgradeBudget.PowerStateOnline,
            Assert.Single(resourceChanges.Last(view => view.SystemId == system).Upgrades).PowerState);
        Assert.Equal(3_000UL, resourceChanges.Last(view => view.SystemId == peerSystem).TotalWorkforce);
        await using (var reopened = new Eve.GameStore.GameStoreCache(projectionStore, projectionOwner,
            new Eve.GameStore.GameStoreCacheOptions { ProcessRole = Eve.GameStore.PersistenceRoles.World }))
        {
            await reopened.LoadAsync("sovereignty");
            Assert.True(reopened.Read("sovereignty", $"/skyhooks/{hookKey}/productionActive").Data!.GetValue<bool>());
            Assert.Equal(Eve.Services.Core.SovUpgradeBudget.PowerStateOnline, Assert.Single(Accounting(reopened).ReadSystem(system)!.Upgrades).PowerState);
            Assert.Equal(3_000UL, Accounting(reopened).ReadSystem(peerSystem)!.TotalWorkforce);
            Assert.Equal(startingFuel - upgrade.HourlyFuel,
                long.Parse(reopened.Read("sovereignty", $"/systems/{systemKey}/hubReagents/{fuelKey}").Data!.ToString(),
                    System.Globalization.CultureInfo.InvariantCulture));
        }
        var resumedRestart = new OrbitalStore<Skyhook>(rig.Source, sovereigntySchema, "skyhooks");
        await resumedRestart.LoadAsync();
        Assert.False(resumedRestart.Get(hookId)!.ProductionPaused);
        var denId = Assert.IsType<long>(await Launch(items[1]));
        Assert.Null(await Launch(items[2]));
        var den = Assert.Single(dens.OwnedBy(character));
        Assert.Equal((denId, hookId, 8_860L, false), (den.ItemId, den.SkyhookId, den.PlanetWorkforce, den.Active));
        Assert.True(den.Position[2] < rig.Sim.PositionAnswers[ship][2]);

        var hookPlacements = rig.Sim.Heard.OfType<SimPlaceStructure>().Count(body => body.StructureId == hookId);
        var denPlacements = rig.Sim.Heard.OfType<SimPlaceStructure>().Count(body => body.StructureId == denId);
        var failedPlacement = 0;
        rig.Sim.StructurePlacementAnswer = body =>
            body.StructureId != hookId || Interlocked.Increment(ref failedPlacement) > 1;
        var entered = (Action<int>)typeof(SpaceSessions).GetField("SystemEntered", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rig.Space)!;
        entered(system);
        await Rig.UntilAsync(() => failedPlacement >= 2
            && rig.Sim.Heard.OfType<SimPlaceStructure>().Count(body => body.StructureId == hookId) > hookPlacements
            && rig.Sim.Heard.OfType<SimPlaceStructure>().Count(body => body.StructureId == denId) > denPlacements);
        rig.Sim.StructurePlacementAnswer = null;

        // it works after ten minutes; a restart finds it again
        rig.Now += 600_000 + 3 * Hour;
        await dens.SettleAsync();
        var again = new OrbitalStore<MercenaryDen>(rig.Source, sovereigntySchema, "mercenary_dens");
        await again.LoadAsync();
        Assert.Equal((true, den.Position[0]), (again.Get(denId)!.Active, again.Get(denId)!.Position[0]));
        var have = dens.Of(character, denId)!.Infomorphs;
        Assert.InRange(have, 195, 300);

        // the owner takes some of what it made
        rig.Sim.PositionAnswers[denId] = [.. rig.Sim.PositionAnswers[ship]];
        await Assert.ThrowsAsync<MachoWrappedException>(() => dens.ExtractAsync(session, denId, CharacterShips.CargoFlag, have + 1));
        Assert.Equal(100, await dens.ExtractAsync(session, denId, CharacterShips.CargoFlag, 100));
        Assert.Equal(have - 100, dens.Of(character, denId)!.Infomorphs);
        Assert.Equal(100, (await rig.Items.InContainerAsync(ship)).Single(item => item.TypeId == MercenaryDenRules.InfomorphTypeId).Quantity);

        // the client reads it, and an operation is started only once
        var handlers = MercenaryDenGateway.Handlers(dens);
        rig.Now += 3 * Hour;
        await dens.SettleAsync();
        var activity = dens.Of(character, denId)!.Activities[1];
        Assert.Equal(DenAnswer.NotFound, (await dens.StartActivityAsync(character + 1, activity.Id)).Answer);
        Assert.Equal(DenAnswer.Done, (await dens.StartActivityAsync(character, activity.Id)).Answer);
        Assert.Equal(DenAnswer.AlreadyStarted, (await dens.StartActivityAsync(character, activity.Id)).Answer);
        async Task<GatewayAnswer> Ask(string name, long who, byte[] payload) =>
            await handlers["eve_public.sovereignty.mercenaryden." + name](new GatewayRequest([], name, payload, who), CancellationToken.None);
        var identified = new ProtoWriter();
        identified.Message(1, SkillPlanWire.EncodeTypeId(denId));
        var owned = await Ask("api.GetAsOwnerRequest", character, identified.ToArray());
        Assert.Equal(200u, owned.StatusCode);
        var evolution = SkillPlanWire.Message(SkillPlanWire.Message(owned.Payload, 3)!.Value, 2)!.Value;
        Assert.Equal((0L, 1L), (SkillPlanWire.VarintOf(evolution, 1), SkillPlanWire.VarintOf(evolution, 2)));
        Assert.Equal(1, SkillPlanWire.VarintOf(owned.Payload, 5));
        Assert.Equal(404u, (await Ask("api.GetAsOwnerRequest", character + 1, identified.ToArray())).StatusCode);
        Assert.Equal(3, SkillPlanWire.Messages((await Ask("activity.api.GetAllRequest", character, [])).Payload, 1).Count);
        Assert.Equal(denId, SkillPlanWire.VarintOf(Assert.Single(SkillPlanWire.Messages((await Ask("api.GetAllOwnedRequest", character, [])).Payload, 1)), 1));

        // the site of the started operation: an astronomical unit away, a gate, and four waves behind it
        await DurableScheduler.MigrateAsync(rig.Source, waveSchemas[0]);
        await ContentRuntime.MigrateAsync(rig.Source, waveSchemas[1]);
        await DungeonWaveDirector.MigrateAsync(rig.Source, waveSchemas[2]);
        var scheduler = new DurableScheduler(rig.Source, () => rig.Now, null, waveSchemas[0]);
        var content = new ContentRuntime(rig.Source, scheduler, rig.Bus!, waveSchemas[1]);
        var waves = new DungeonWaveDirector(rig.Source, content, scheduler, rig.Bus!, DungeonCatalog.LoadEmbedded(), WaveRules.LoadEmbedded(),
            new NpcSelector(NpcAuthority.Load()), new SpaceDungeonNpcs(rig.Space), waveSchemas[2]) { GateRadii = new Dictionary<long, double> { [17831] = 500 } };
        await waves.AttachAsync();
        var operations = new MercenaryOperations(rig.Source, content, waves, dens, rig.Space, () => rig.Now, rig.Log.Add);
        operations.Attach(rig.Bus!);
        await content.AttachAsync();
        await rig.Bus!.PumpAsync();
        Assert.Null(await operations.SiteAsync(session, dens.Of(character, denId)!.Activities[0].Id, system));
        var at = rig.Sim.PositionAnswers[ship];
        var site = await operations.SiteAsync(session, activity.Id, system);
        Assert.Equal(new WarpCoordinates(system, at[0] + MercenaryOperations.DistanceMeters, at[1], at[2]), site);
        rig.Sim.PositionAnswers[ship] = [at[0] + 5_000, at[1], at[2]];
        Assert.Equal(site, await operations.SiteAsync(session, activity.Id, system));
        rig.Sim.PositionAnswers[ship] = at;
        var pocket = Assert.Single(await waves.ActivePocketsAsync());
        Assert.Equal((2, "room:30618"), (pocket.Layout!.Rooms.Count, pocket.Layout.Gates.Single().ClearanceRoomKey ?? pocket.Layout.Gates.Single().SourceRoomKey));
        Assert.Contains("room:30618", await waves.ClearedRoomKeysAsync(pocket.InstanceId));

        var before = dens.Of(character, denId)!;
        var shot = 0;
        foreach (var amount in new[] { 2, 3, 4, 1 })
        {
            Assert.Contains(dens.Of(character, denId)!.Activities, known => known.Id == activity.Id);
            await RunAsync();
            var wave = rig.Sim.Heard.OfType<SimSpawn>().Skip(shot).ToList();
            Assert.Equal(amount, wave.Count);
            shot += amount;
            foreach (var enemy in wave)
                rig.Sim.Report(new SimDestroyed((ulong)session.SessionId, enemy.Ship.ShipId, 0, [0, 0, 0], [1, 0, 0], 1, 0));
        }
        await RunAsync();
        var after = dens.Of(character, denId)!;
        Assert.Equal((before.Development + 10, Math.Max(0, before.Anarchy - 20), before.Activities.Length - 1), (after.Development, after.Anarchy, after.Activities.Length));
        Assert.Null(await operations.SiteAsync(session, activity.Id, system));

        async Task RunAsync()
        {
            await rig.Space.QuiesceAsync();
            for (var round = 0; round < 8; round++)
            {
                await scheduler.RunDueAsync();
                await rig.Bus!.PumpAsync();
            }
        }

        // shot: reinforced, open a day later, destroyed
        rig.Sim.Report(new SimStructureDamaged(denId, 1, false, new SimStructureAttack(character, 210, 0, 1, 1)));
        await Rig.UntilAsync(() => dens.Of(character, denId)!.State == OrbitalState.ArmorReinforce);
        await Assert.ThrowsAsync<MachoWrappedException>(() => dens.ExtractAsync(session, denId, CharacterShips.CargoFlag, 1));
        rig.Now += 31 * Hour;
        await dens.SettleAsync();
        Assert.Equal(OrbitalState.ArmorVulnerable, dens.Of(character, denId)!.State);
        rig.Sim.Report(new SimStructureDamaged(denId, 3, false, new SimStructureAttack(character, 212, 0, 0, 0)));
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimPlaceWreck>().Any(wreck => wreck.Kind.TypeId == MercenaryDenRules.WreckTypeId));
        Assert.Empty(dens.OwnedBy(character));
        Assert.Contains(notices, notice => notice.Type == 286 && notice.To.SequenceEqual([character]));
        Assert.Contains(notices, notice => notice.Type == 281);

        foreach (var (state, condition) in new[]
        {
            (OrbitalState.ShieldVulnerable, new SimCondition(0, 0, 0.8, 1)),
            (OrbitalState.ArmorVulnerable, new SimCondition(0, 0.2, 0, 1)),
            (OrbitalState.HullVulnerable, new SimCondition(0.3, 1, 0, 1)),
        })
        {
            if (skyhooks.Get(hookId)!.State != state)
                Assert.True(await skyhooks.SetStateAsync(hookId, state));
            var checkpoint = new SimStructureCheckpoint(state, Eve.Services.Py.FileTimeFromUnixMs(rig.Now), condition, 0, 0, 0);
            rig.Sim.Report(new SimStructureDamaged(hookId, 0, false, Checkpoint: checkpoint));
            await skyhooks.RestoreAsync(system);
            Assert.Equal(checkpoint, rig.Sim.Heard.OfType<SimPlaceStructure>().Last(body => body.StructureId == hookId).Checkpoint);
            var restartedStore = new OrbitalStore<Skyhook>(rig.Source, sovereigntySchema, "skyhooks");
            await restartedStore.LoadAsync();
            Assert.Equal(checkpoint, restartedStore.Get(hookId)!.DamageCheckpoint);
            var restartedSim = new FakeSim();
            var restartedWorld = new OrbitalWorld(restartedSim, rig.Space, rig.Statics, rig.Ships, rig.Characters, corporations, () => rig.Now, rig.Log.Add);
            var restartedSkyhooks = new SkyhookService(restartedStore, restartedWorld, new SkyhookSources(
                (_, _) => Task.FromResult<IReadOnlyList<PlanetBody>>([planet]), (_, _) => Task.FromResult(false),
                (_, _) => Task.FromResult<long?>(null), (_, _) => Task.FromResult(8_860L),
                (_, _, _) => Task.CompletedTask, Notify));
            await restartedSkyhooks.RestoreAsync(system);
            Assert.Equal(checkpoint, Assert.Single(restartedSim.Heard.OfType<SimPlaceStructure>(), body => body.StructureId == hookId).Checkpoint);
        }
        Assert.DoesNotContain(rig.Log, line => line.Contains("was not applied"));
    }
}
