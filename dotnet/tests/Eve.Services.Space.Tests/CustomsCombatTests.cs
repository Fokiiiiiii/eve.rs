using Eve.Inventory;
using Eve.Planets;
using Eve.Scheduler;
using Eve.Services.Planets;
using Eve.Space;

namespace Eve.Services.Space.Tests;

public sealed class CustomsCombatTests
{
    private const long Planet = 40_013_231;
    private const long InterBus = 1_000_148;
    private const long Corporation = 98_000_001;

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Customs_combat_uses_SDE_health_and_persists_reinforcement_or_destruction(bool playerOwned)
    {
        await using var rig = await Rig.CreateAsync();
        var schema = "office_" + Guid.NewGuid().ToString("N")[..12];
        rig.KeepSchemas([schema]);
        await PlanetStore.MigrateAsync(rig.Source, schema);
        var catalog = await PlanetCatalogLoader.LoadAsync(rig.Source);
        var planet = Assert.Single(await PlanetCatalogLoader.PlanetsAsync(rig.Source, [Planet]));
        var character = await rig.NewCharacterAsync();
        var id = Customs.OfficeId(Planet);
        var system = checked((int)planet.SolarSystemId);
        var planets = Start(rig.Scheduler, rig.Sim);
        Assert.NotNull(await planets.TaxRateAsync(id, character.CharacterId, CancellationToken.None));
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveToOwnerAsync(connection, transaction, id, playerOwned ? Corporation : InterBus, system, ItemFlags.InSpace);
            await transaction.CommitAsync();
        }
        rig.Sim.Heard.Clear();
        await planets.PlaceOfficesAsync(system);
        var initial = Assert.Single(rig.Sim.Heard.OfType<SimPlaceStructure>());
        var type = rig.Statics.Type(Customs.OfficeTypeId)!;
        Assert.Equal(type.Attributes[263], initial.Health.ShieldCapacity);
        Assert.Equal(type.Attributes[265], initial.Health.ArmorHp);
        Assert.Equal(type.Attributes[9], initial.Health.StructureHp);
        Assert.True(initial.Health.StructureHp > 0);

        await using var restartedScheduler = new DurableScheduler(rig.Source, () => rig.Now, null, rig.SchedulerSchema);
        var restartedSim = new FakeSim();
        var restarted = Start(restartedScheduler, restartedSim);
        if (playerOwned)
        {
            await planets.ApplyCustomsDamageAsync(new SimStructureDamaged(id, 1, false,
                Checkpoint: new SimStructureCheckpoint(initial.Status.State, Eve.Services.Py.FileTimeFromUnixMs(rig.Now),
                    new SimCondition(0, 0, 0.25, 1), 0, 0, 0)));
            await restarted.PlaceOfficesAsync(system);
            var reinforced = Assert.Single(restartedSim.Heard.OfType<SimPlaceStructure>());
            Assert.Equal(211, reinforced.Status.State);
            Assert.Equal(0.25, reinforced.Checkpoint!.Condition.ShieldCharge);
            var ends = DateTimeOffset.FromFileTime(reinforced.Status.Timer!.Value.End).ToUnixTimeMilliseconds();
            Assert.InRange(ends - rig.Now, 23 * 3_600_000L, 49 * 3_600_000L);

            await restarted.ApplyCustomsDamageAsync(Lethal(reinforced.Status.State));
            Assert.NotNull(await rig.Items.GetAsync(id));
            rig.Now = ends;
            await restartedScheduler.RunDueAsync();
            restartedSim.Heard.Clear();
            await restarted.PlaceOfficesAsync(system);
            var exposed = Assert.Single(restartedSim.Heard.OfType<SimPlaceStructure>());
            Assert.Equal(212, exposed.Status.State);
            await restarted.ApplyCustomsDamageAsync(Lethal(exposed.Status.State));
        }
        else
        {
            await planets.ApplyCustomsDamageAsync(Lethal(initial.Status.State));
        }
        Assert.Null(await rig.Items.GetAsync(id));
        restartedSim.Heard.Clear();
        await restartedScheduler.RunDueAsync();
        Assert.Contains(restartedSim.Heard.OfType<SimRemoveStructure>(), remove => remove.StructureId == id);
        Assert.Null(await restarted.TaxRateAsync(id, character.CharacterId, CancellationToken.None));
        await restarted.PlaceOfficesAsync(system);
        Assert.Empty(restartedSim.Heard.OfType<SimPlaceStructure>());

        PlanetMgrService Start(DurableScheduler scheduler, FakeSim simulation)
        {
            var service = new PlanetMgrService(rig.Source, new PlanetStore(rig.Source, schema), catalog,
                new DeterministicResourceField(), rig.Items, rig.WalletTransactions, rig.Skills,
                () => rig.Now, (_, _) => Task.CompletedTask, _ => Task.CompletedTask,
                rig.InventorySchema, simulation, rig.SpaceItems, rig.Statics);
            service.RegisterJobs(scheduler);
            service.EnableCustomsCombat((connection, transaction, office, token) =>
                rig.Ships.RemoveContainerAsync(connection, transaction, office, withContents: true, token));
            return service;
        }

        SimStructureDamaged Lethal(int state) => new(id, 3, false, Checkpoint:
            new SimStructureCheckpoint(state, Eve.Services.Py.FileTimeFromUnixMs(rig.Now), new SimCondition(1, 1, 0, 1), 0, 0, 0));
    }
}
