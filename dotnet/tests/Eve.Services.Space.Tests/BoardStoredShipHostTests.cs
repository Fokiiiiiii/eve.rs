using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space.Tests;

public sealed class BoardStoredShipHostTests
{
    [PgFact]
    public async Task BoardStoredShip_through_the_registered_ship_route_swaps_hulls_and_returns_activation_state()
    {
        await using var rig = await Rig.CreateAsync();
        rig.UseShipInventoryService();
        var scenario = await PrepareAsync(rig, CharacterShips.CapsuleTypeId);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>(["concord_pursuit"]);
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.RegisteredCallAsync(scenario.Session, scenario.Bound,
            "BoardStoredShip", new PyLong(scenario.SourceId), new PyLong(scenario.StoredShipId)));
        Assert.Equal("CustomNotify", refused.Error.UserErrorMessage);
        Assert.Equal(scenario.PreviousShipId, scenario.Session.GetInt("shipid"));
        Assert.Equal(scenario.SourceId, (await rig.Items.GetAsync(scenario.StoredShipId))!.LocationId);

        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        Events.Of(scenario.Session);

        var reply = Assert.IsType<PyTuple>(await rig.RegisteredCallAsync(scenario.Session, scenario.Bound,
            "BoardStoredShip", new PyLong(scenario.SourceId), new PyLong(scenario.StoredShipId)));

        Assert.Equal(4, reply.Items.Count);
        var state = Assert.IsType<PyDict>(reply.Items[0]);
        Assert.Contains(state.Entries, entry => Events.Number(entry.Key) == scenario.StoredShipId);
        Assert.Contains(state.Entries, entry => Events.Number(entry.Key) == scenario.CharacterId);
        Assert.Equal(scenario.StoredShipId, scenario.Session.GetInt("shipid"));
        var stored = (await rig.Items.GetAsync(scenario.StoredShipId))!;
        Assert.Equal((scenario.CharacterId, scenario.SystemId, CharacterShips.InSpaceFlag),
            (stored.OwnerId, stored.LocationId, stored.Flag));
        var previous = (await rig.Items.GetAsync(scenario.PreviousShipId))!;
        Assert.Equal((scenario.CharacterId, scenario.SystemId, CharacterShips.InSpaceFlag),
            (previous.OwnerId, previous.LocationId, previous.Flag));
        var shipChange = Assert.Single(Sequence.LastChange(scenario.Session), change => change.Name == "shipid");
        Assert.Equal(scenario.StoredShipId, Events.Number(shipChange.New));
        Assert.Equal(1, Events.Of(scenario.Session).Count(notification => notification.Name == "OnItemChange"));
        Assert.Contains(rig.Sim.Heard.OfType<SimRespawn>(), spawn => spawn.Ship.ShipId == scenario.StoredShipId);
        Assert.Contains(rig.Sim.Heard.OfType<SimLeave>(), leave =>
            leave.SessionId == (ulong)scenario.Session.SessionId && leave.Why == LeaveWhy.Boarded);
    }

    [PgFact]
    public async Task BoardStoredShip_stores_the_previous_non_capsule_hull_in_the_same_maintenance_bay()
    {
        await using var rig = await Rig.CreateAsync();
        rig.UseShipInventoryService();
        var scenario = await PrepareAsync(rig, 587);
        var sourcePose = (await rig.SpaceItems.GetAsync(scenario.SourceId))!;
        await rig.SpaceItems.SaveAsync(sourcePose with { ItemId = scenario.PreviousShipId, Kind = SpaceItemKind.ActiveShip });
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        Events.Of(scenario.Session);

        var result = await rig.RegisteredCallAsync(scenario.Session, scenario.Bound,
            "BoardStoredShip", new PyLong(scenario.SourceId), new PyLong(scenario.StoredShipId));

        Assert.IsType<PyTuple>(result);
        Assert.Equal(scenario.StoredShipId, scenario.Session.GetInt("shipid"));
        var stored = (await rig.Items.GetAsync(scenario.StoredShipId))!;
        Assert.Equal((scenario.CharacterId, scenario.SystemId, CharacterShips.InSpaceFlag),
            (stored.OwnerId, stored.LocationId, stored.Flag));
        var previous = (await rig.Items.GetAsync(scenario.PreviousShipId))!;
        Assert.Equal((scenario.CharacterId, scenario.SourceId, CharacterShips.ShipMaintenanceBayFlag),
            (previous.OwnerId, previous.LocationId, previous.Flag));
        Assert.Equal(2, Events.Of(scenario.Session).Count(notification => notification.Name == "OnItemChange"));
        Assert.Contains(rig.Sim.Heard.OfType<SimLeave>(), leave =>
            leave.SessionId == (ulong)scenario.Session.SessionId && leave.Why == LeaveWhy.Stored);
        Assert.Null(await rig.SpaceItems.GetAsync(scenario.PreviousShipId));
    }

    [PgFact]
    public async Task StoreVessel_stores_the_active_hull_and_returns_the_new_capsule_id()
    {
        await using var rig = await Rig.CreateAsync();
        rig.UseShipInventoryService();
        var scenario = await PrepareAsync(rig, 587);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        Events.Of(scenario.Session);

        var result = await rig.RegisteredCallAsync(scenario.Session, scenario.Bound, "StoreVessel", new PyLong(scenario.SourceId));

        var capsuleId = Assert.IsType<PyLong>(result).Value;
        Assert.Equal(capsuleId, scenario.Session.GetInt("shipid"));
        Assert.Equal(CharacterShips.CapsuleTypeId, (await rig.Items.GetAsync(capsuleId))!.TypeId);
        var previous = (await rig.Items.GetAsync(scenario.PreviousShipId))!;
        Assert.Equal((scenario.CharacterId, scenario.SourceId, CharacterShips.ShipMaintenanceBayFlag),
            (previous.OwnerId, previous.LocationId, previous.Flag));
        Assert.Null(await rig.SpaceItems.GetAsync(scenario.PreviousShipId));
        Assert.Single(Events.Of(scenario.Session), notification => notification.Name == "OnItemChange");
        Assert.Contains(rig.Sim.Heard.OfType<SimLeave>(), leave =>
            leave.SessionId == (ulong)scenario.Session.SessionId && leave.Why == LeaveWhy.Stored);
        Assert.Contains(rig.Sim.Heard.OfType<SimRespawn>(), spawn => spawn.Ship.ShipId == capsuleId);

        Assert.Same(PyNone.Instance, await rig.RegisteredCallAsync(
            scenario.Session, scenario.Bound, "StoreVessel", new PyLong(scenario.SourceId)));
        Assert.Single(rig.Sim.Heard.OfType<SimRespawn>(), spawn => spawn.Ship.ShipId == capsuleId);
    }

    [PgTheory]
    [InlineData("cargo", "That ship contains cargo which is not permitted in a ship maintenance bay.")]
    [InlineData("range", "You are too far away from the ship maintenance bay.")]
    [InlineData("capacity", "There is not enough room in the ship maintenance bay.")]
    public async Task StoreVessel_explains_why_storage_failed_and_keeps_the_pilot_in_the_hull(string cause, string notice)
    {
        await using var rig = await Rig.CreateAsync();
        rig.UseShipInventoryService();
        var scenario = await PrepareAsync(rig, 587);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        if (cause == "range")
        {
            rig.Sim.MeasureAnswer = 10_000;
        }
        else
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            if (cause == "cargo")
            {
                await rig.Items.CreateAsync(connection, transaction,
                    new NewItem(34, scenario.CharacterId, scenario.PreviousShipId, CharacterShips.CargoFlag, 1, false));
            }
            else
            {
                // Two assembled Drakes exceed the Orca's ship maintenance bay capacity.
                for (var i = 0; i < 2; i++)
                    await rig.Items.CreateAsync(connection, transaction,
                        new NewItem(24_692, scenario.CharacterId, scenario.SourceId, CharacterShips.ShipMaintenanceBayFlag, 1, true));
            }
            await transaction.CommitAsync();
        }
        Events.Of(scenario.Session);
        var before = rig.Sim.Heard.Count;

        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.RegisteredCallAsync(
            scenario.Session, scenario.Bound, "StoreVessel", new PyLong(scenario.SourceId)));
        Assert.Equal("CustomNotify", refusal.Error.UserErrorMessage);
        var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(refusal.Error.Payload).Header);
        var args = Assert.IsType<PyTuple>(header.Items[1]);
        Assert.Equal(new PyStr(notice),
            Assert.Single(Assert.IsType<PyDict>(args.Items[1]).Entries).Value);

        Assert.Equal(scenario.PreviousShipId, scenario.Session.GetInt("shipid"));
        var hull = (await rig.Items.GetAsync(scenario.PreviousShipId))!;
        Assert.Equal((scenario.SystemId, CharacterShips.InSpaceFlag), (hull.LocationId, hull.Flag));
        Assert.DoesNotContain(Events.Of(scenario.Session), notification => notification.Name == "OnItemChange");
        Assert.DoesNotContain(rig.Sim.Heard.Skip(before), message => message is SimLeave or SimRespawn);
    }

    [PgFact]
    public async Task StoreVessel_reports_CONCORD_pursuit_before_moving_the_hull()
    {
        await using var rig = await Rig.CreateAsync();
        rig.UseShipInventoryService();
        var scenario = await PrepareAsync(rig, 587);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>(["concord_pursuit"]);

        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.RegisteredCallAsync(
            scenario.Session, scenario.Bound, "StoreVessel", new PyLong(scenario.SourceId)));

        Assert.Equal("CustomNotify", refusal.Error.UserErrorMessage);
        Assert.Equal(scenario.PreviousShipId, scenario.Session.GetInt("shipid"));
        var hull = (await rig.Items.GetAsync(scenario.PreviousShipId))!;
        Assert.Equal((scenario.SystemId, CharacterShips.InSpaceFlag), (hull.LocationId, hull.Flag));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimLeave>(), leave => leave.Why == LeaveWhy.Stored);
    }

    private static async Task<Scenario> PrepareAsync(Rig rig, int activeShipTypeId)
    {
        const int orcaTypeId = 28_606;
        const int storedShipTypeId = 603;
        await rig.Statics.EnsureTypesAsync([orcaTypeId, activeShipTypeId, storedShipTypeId]);
        var character = await rig.NewCharacterAsync("Stored ship pilot", shipTypeId: activeShipTypeId);
        var session = await rig.SessionAsync(character);
        var bound = await rig.BindShipAsync(session);
        Assert.Same(PyNone.Instance, await rig.ShipCallAsync(session, "Undock", bound,
            new PyLong(session.GetInt("shipid")!.Value), PyBool.False));
        await rig.BindBeyonceAsync(session);
        bound = await rig.BindShipInSpaceAsync(session);
        var systemId = checked((int)session.GetInt("solarsystemid")!.Value);
        var sourcePosition = new double[] { 100, 0, 0 };
        var sourceDirection = new double[] { 1, 0, 0 };
        long sourceId;
        long storedShipId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Skills.GrantAsync(connection, transaction, character.CharacterId,
                Eve.Fitting.FittingRules.RequiredSkills(rig.Statics.Type(storedShipTypeId)!)
                    .Select(skill => new Eve.Skills.CharacterSkill(skill.Skill, skill.Level, 0)));
            sourceId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(orcaTypeId, character.CharacterId, systemId, CharacterShips.InSpaceFlag, 1, Singleton: true));
            storedShipId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(storedShipTypeId, character.CharacterId, sourceId, CharacterShips.ShipMaintenanceBayFlag, 1, Singleton: true));
            var sourceType = rig.Statics.Type(orcaTypeId)!;
            await rig.SpaceItems.SaveAsync(connection, transaction, new SpaceItem(
                sourceId, systemId, sourcePosition, sourceDirection,
                sourceType.Attributes.GetValueOrDefault(162), sourceType.GroupId,
                character.ShipId, character.CharacterId, 0, 0, 0, long.MaxValue,
                Kind: SpaceItemKind.LaunchedShip));
            await transaction.CommitAsync();
        }
        rig.Sim.PositionAnswers[sourceId] = sourcePosition;
        Assert.True(await rig.Space.PlaceLaunchedShipAsync(sourceId, character.CharacterId, systemId,
            rig.Statics.Type(orcaTypeId)!, sourcePosition, sourceDirection, CancellationToken.None));
        var service = Assert.IsAssignableFrom<Eve.Services.IService>(rig.Registry.Lookup("ship"));
        Assert.True(service.HasMethod("BoardStoredShip"));
        return new Scenario(rig, session, bound, character.CharacterId, systemId,
            character.ShipId, sourceId, storedShipId);
    }

    private sealed record Scenario(
        Rig Rig,
        ClientSession Session,
        string Bound,
        long CharacterId,
        int SystemId,
        long PreviousShipId,
        long SourceId,
        long StoredShipId);
}
