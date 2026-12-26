using Eve.Corporations;
using Eve.Host.MercenaryDens;
using Eve.Host.PublicGateway;
using Eve.Host;
using Eve.Marshal;
using Eve.Ships;

namespace Eve.Services.Space.Tests;

public sealed class SkyhookReagentTests
{
    private const int SystemId = 30_000_021;
    private const int Reagent = 81_144;
    private const long Planet = 40_013_231;
    private static readonly SkyhookReagentDefinition Definition = new(Reagent, 3600, 41, 59_860, 59_860);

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
        payload.Message(1, SkillPlanWire.EncodeTypeId(skyhookId));
        const string request = "eve_public.sovereignty.skyhook.api.GetRequest";
        var answer = await gateway[request](new GatewayRequest([], request, payload.ToArray(), character), CancellationToken.None);
        Assert.Equal(200u, answer.StatusCode);
        var stock = SkillPlanWire.Message(SkillPlanWire.Message(answer.Payload, 2)!.Value, 4)!.Value;
        Assert.Equal((26L, 41L), (SkillPlanWire.VarintOf(stock, 1), SkillPlanWire.VarintOf(stock, 2)));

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
