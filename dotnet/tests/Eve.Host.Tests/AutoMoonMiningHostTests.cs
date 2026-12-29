using System.Text.Json.Nodes;
using Eve.Host;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Structures;
using Npgsql;
using Xunit;

namespace Eve.Host.Tests;

[Collection("host-composition")]
public sealed class AutoMoonMiningHostTests
{
    private const long CorporationId = 900_001_001;
    private const int MetenoxTypeId = 81_826;
    private const int ZeolitesTypeId = 45_490;
    private const int AtmosphericGasesTypeId = 16_634;
    private const int FuelBlockTypeId = 4_247;
    private const long MoonId = 40_000_001;
    private const long StructureId = 81_000_000_011;

    [PgFact]
    public async Task Auto_moon_mining_reads_authoritative_profile_and_inventory_over_registered_host_service()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var characterId = await rig.CreateCharacterAsync();
        await rig.AddCorporationMemberAsync(characterId);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var role = new NpgsqlCommand(
            $"UPDATE {rig.CorporationsSchema}.members SET roles = $2 WHERE character_id = $1", connection))
        {
            role.Parameters.Add(new NpgsqlParameter { Value = characterId });
            role.Parameters.Add(new NpgsqlParameter { Value = Eve.Corporations.CorporationRoles.StationManager });
            Assert.Equal(1, await role.ExecuteNonQueryAsync());
        }

        var now = rig.NowUnixMs;
        var structures = new StructureStore(rig.Source, rig.StructuresSchema);
        var inventory = new PgItemStore(rig.Source, rig.InventorySchema);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.True(await structures.CreateAsync(connection, transaction,
                new NewStructure(StructureId, MetenoxTypeId, 30_000_142, 0, 0, 0, 0,
                    CorporationId, 0, "Metenox test", "")));
            await structures.SetServiceAsync(connection, transaction, StructureId,
                StructureServiceIds.AutoMoonMining, ServiceState.Online, now);
            await inventory.CreateAsync(connection, transaction,
                new NewItem(FuelBlockTypeId, CorporationId, StructureId, 172, 4));
            await inventory.CreateAsync(connection, transaction,
                new NewItem(AtmosphericGasesTypeId, CorporationId, StructureId, 186, 8));
            var moonStore = new MoonExtractionStore(rig.Source, rig.StructuresSchema);
            var profile = new JsonObject
            {
                ["resourcesByStructureID"] = new JsonObject
                {
                    [StructureId.ToString()] = new JsonObject
                    {
                        ["moonID"] = MoonId,
                        ["solarSystemID"] = 30_000_142,
                        ["ownerID"] = CorporationId,
                        ["resources"] = new JsonObject { [ZeolitesTypeId.ToString()] = 0.4259 },
                    },
                },
            };
            Assert.Equal(1, await moonStore.ImportAsync(connection, transaction, profile));
            await transaction.CommitAsync();
        }

        var session = new ClientSession { CharacterId = characterId };
        session.Set("charid", new PyLong(characterId));
        var service = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("autoMoonMining"));
        Assert.True(service.HasMethod("RequestMiningDetails"));
        Assert.True(service.HasMethod("RequestMiningCycleOutput"));

        var details = Assert.IsType<PyDict>(await CallAsync(service,
            "RequestMiningDetails", session, new PyInt(30_000_142), new PyLong(StructureId)));
        Assert.Equal(new PyInt((int)MoonId), Field(details, "moonID"));
        Assert.Equal(new PyLong(Py.FileTimeFromUnixMs(now + 3_600_000)), Field(details, "nextHarvestTime"));
        Assert.Equal(new PyInt(4), Field(Assert.IsType<PyDict>(Field(details, "availableFuel")), "4247"));
        Assert.Equal(new PyInt(8), Field(Assert.IsType<PyDict>(Field(details, "outputMaterials")), "16634"));
        Assert.Equal(new PyReal(499_999.6), Field(details, "remainingOutputBayCapacity"));

        var cycle = Assert.IsType<PyDict>(await CallAsync(service,
            "RequestMiningCycleOutput", session, new PyInt(30_000_142), new PyLong(StructureId)));
        Assert.Equal(new PyInt(332), Field(cycle, "16634"));

        await rig.RestartAsync();
        service = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("autoMoonMining"));
        details = Assert.IsType<PyDict>(await CallAsync(service,
            "RequestMiningDetails", session, new PyInt(30_000_142), new PyLong(StructureId)));
        cycle = Assert.IsType<PyDict>(await CallAsync(service,
            "RequestMiningCycleOutput", session, new PyInt(30_000_142), new PyLong(StructureId)));
        Assert.Equal(new PyInt(8), Field(Assert.IsType<PyDict>(Field(details, "outputMaterials")), "16634"));
        Assert.Equal(new PyInt(332), Field(cycle, "16634"));
    }

    [PgFact]
    public async Task Auto_moon_mining_cycle_rolls_back_on_output_failure_and_pays_each_hour_only_once()
    {
        const long start = 1_800_000_000_000;
        const int magmaticGas = 81_143;
        const int moduleType = 82_941; // SDE Standup Metenox Moon Drill
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync(nowUnixMs: start);
        var structures = new StructureStore(rig.Source, rig.StructuresSchema);
        var inventory = new PgItemStore(rig.Source, rig.InventorySchema);
        var moons = new MoonExtractionStore(rig.Source, rig.StructuresSchema);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.True(await structures.CreateAsync(connection, transaction,
                new NewStructure(StructureId, MetenoxTypeId, 30_000_142, 0, 0, 0, 0,
                    CorporationId, 0, "Metenox cycle", "")));
            var structure = (await structures.GetAsync(connection, transaction, StructureId, true))!;
            await structures.SaveAsync(connection, transaction, structure.Snapshot with
            {
                State = StructureState.ShieldVulnerable, Upkeep = UpkeepState.FullPower,
                StateStartedMs = start, CoreInstalled = true,
            });
            await structures.SetServiceAsync(connection, transaction, StructureId,
                StructureServiceIds.AutoMoonMining, ServiceState.Online, start, manageFuelCycle: false);
            var moduleId = await inventory.CreateAsync(connection, transaction,
                new NewItem(moduleType, CorporationId, StructureId, StructureServiceIds.ServiceSlotFirst, 1, true));
            await new Eve.Fitting.PgModuleStateStore(rig.Source, rig.FittingSchema).SetAsync(connection, transaction, moduleId, Eve.Dogma.ItemState.Online);
            await structures.SetServiceModuleFuelCycleAsync(connection, transaction, StructureId, moduleId, moduleType,
                [StructureServiceIds.AutoMoonMining], start, start + StructureFuel.HourMs, 0);
            await inventory.CreateAsync(connection, transaction,
                new NewItem(FuelBlockTypeId, CorporationId, StructureId, ItemFlags.StructureFuel, 15));
            await inventory.CreateAsync(connection, transaction,
                new NewItem(magmaticGas, CorporationId, StructureId, ItemFlags.StructureFuel, 400));
            await inventory.CreateAsync(connection, transaction,
                new NewItem(AtmosphericGasesTypeId, CorporationId, StructureId, 186, 9_999_500));
            await moons.SeedProfileAsync(connection, transaction,
                new MoonResourceProfile(StructureId, MoonId, 30_000_142, CorporationId, 1,
                    new Dictionary<long, double> { [ZeolitesTypeId] = 0.4259 }), CancellationToken.None);
            await transaction.CommitAsync();
        }
        await rig.RestartAsync(); // recover the durable fuel job from its persisted cycle.
        // Stop the automatic runner so it cannot claim the same job ahead of this fake-clock test.
        await rig.Scheduler.StopAsync();
        var jobKey = $"structure:{StructureId}";
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var reject = new NpgsqlCommand($"""
            CREATE FUNCTION {rig.InventorySchema}.reject_moon_output() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.location_id = {StructureId} AND NEW.flag = 186 THEN
                    RAISE EXCEPTION 'forced output settlement failure';
                END IF;
                RETURN NEW;
            END; $$;
            CREATE TRIGGER reject_moon_output BEFORE INSERT OR UPDATE ON {rig.InventorySchema}.items
            FOR EACH ROW EXECUTE FUNCTION {rig.InventorySchema}.reject_moon_output();
            """, connection))
            await reject.ExecuteNonQueryAsync();

        rig.AdvanceTo(start + StructureFuel.HourMs);
        Assert.True(await rig.Scheduler.RunNowAsync(StructureFuel.JobKind, jobKey));
        Assert.Equal((15L, 400L, 9_999_500L, start + StructureFuel.HourMs), await SnapshotAsync());
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var failure = new NpgsqlCommand($"SELECT last_error FROM {rig.SchedulerSchema}.jobs WHERE kind = 'structure.fuel_hour' AND key = 'structure:{StructureId}'", connection))
            Assert.Contains("forced output settlement failure", Assert.IsType<string>(await failure.ExecuteScalarAsync()));
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var drop = new NpgsqlCommand($"DROP TRIGGER reject_moon_output ON {rig.InventorySchema}.items", connection))
            await drop.ExecuteNonQueryAsync();
        rig.AdvanceTo(start + StructureFuel.HourMs + 300_001);
        Assert.True(await rig.Scheduler.RunNowAsync(StructureFuel.JobKind, jobKey));
        Assert.Equal((10L, 200L, 9_999_832L, start + 2 * StructureFuel.HourMs), await SnapshotAsync());
        Assert.False(await rig.Scheduler.RunNowAsync(StructureFuel.JobKind, jobKey));
        Assert.Equal((10L, 200L, 9_999_832L, start + 2 * StructureFuel.HourMs), await SnapshotAsync());
        rig.AdvanceTo(start + 2 * StructureFuel.HourMs);
        Assert.True(await rig.Scheduler.RunNowAsync(StructureFuel.JobKind, jobKey));
        Assert.Equal((5L, 0L, 10_000_000L, start + 3 * StructureFuel.HourMs), await SnapshotAsync());
        rig.AdvanceTo(start + 3 * StructureFuel.HourMs);
        Assert.True(await rig.Scheduler.RunNowAsync(StructureFuel.JobKind, jobKey));
        Assert.Equal((5L, 0L, 10_000_000L, 0L), await SnapshotAsync());
        Assert.Null(await rig.Scheduler.FindAsync(StructureFuel.JobKind, jobKey));
        Assert.Equal(UpkeepState.LowPower, (await structures.GetAsync(StructureId))!.Snapshot.Upkeep);
        await using (var connection = await rig.Source.OpenConnectionAsync())
            Assert.Equal(ServiceState.Offline, (await structures.ServicesAsync(connection, null, StructureId))[StructureServiceIds.AutoMoonMining]);

        async Task<(long Blocks, long Gas, long Output, long Next)> SnapshotAsync()
        {
            var stock = await inventory.InContainerAsync(StructureId);
            await using var connection = await rig.Source.OpenConnectionAsync();
            var cycle = (await structures.ServiceModuleFuelCyclesAsync(connection, null, StructureId)).SingleOrDefault();
            return (stock.Where(item => item.TypeId == FuelBlockTypeId).Sum(item => item.Quantity),
                stock.Where(item => item.TypeId == magmaticGas).Sum(item => item.Quantity),
                stock.Where(item => item.TypeId == AtmosphericGasesTypeId).Sum(item => item.Quantity), cycle?.NextFuelCycleMs ?? 0);
        }
    }

    [PgFact]
    public async Task Structure_fuel_jettison_accepts_caretaker_or_station_manager_only_for_own_corporation()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var characterId = await rig.CreateCharacterAsync();
        await rig.AddCorporationMemberAsync(characterId);
        var store = new Eve.Corporations.CorporationStore(rig.Source, rig.Characters,
            new Eve.Wallet.PgWalletStore(rig.Source, rig.WalletSchema),
            new Eve.Wallet.WalletTransactions(rig.Source, rig.WalletSchema),
            new Eve.Skills.PgSkillStore(rig.Source, rig.SkillsSchema), () => rig.NowUnixMs, rig.CorporationsSchema);

        foreach (var (roles, allowed) in new[]
        {
            (0L, false),
            (Eve.Corporations.CorporationRoles.StarbaseCaretaker, true),
            (Eve.Corporations.CorporationRoles.StationManager, true),
            (Eve.Corporations.CorporationRoles.Director, true),
        })
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var update = new NpgsqlCommand(
                $"UPDATE {rig.CorporationsSchema}.members SET roles=$2 WHERE character_id=$1", connection);
            update.Parameters.Add(new NpgsqlParameter { Value = characterId });
            update.Parameters.Add(new NpgsqlParameter { Value = roles });
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
            Assert.Equal(allowed, await CharacterServicesComposition.CanJettisonStructureFuelAsync(
                store, characterId, CorporationId, CancellationToken.None));
        }
        Assert.False(await CharacterServicesComposition.CanJettisonStructureFuelAsync(
            store, characterId, CorporationId + 1, CancellationToken.None));
    }

    private static PyValue Field(PyValue value, string key) =>
        Assert.IsType<PyDict>(value).Entries.Single(entry =>
            JsSemantics.StringValue(entry.Key) == key ||
            long.TryParse(key, out var number) && entry.Key switch
            {
                PyInt integer => integer.Value == number,
                PyLong integer => integer.Value == number,
                _ => false,
            }).Value;

    private static ValueTask<PyValue> CallAsync(IService service, string method, ClientSession session, params PyValue[] args) =>
        service.CallAsync(new ServiceCall { Method = method, Args = args, Session = session });
}
