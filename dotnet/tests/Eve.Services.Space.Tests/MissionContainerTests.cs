using Eve.Macho;
using Eve.Marshal;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space.Tests;

/// <summary>The container of a Homefront raid over the real items: it takes the freight and nothing else, and what is in it is taken away with its owner's name.</summary>
public sealed class MissionContainerTests
{
    private const int HolderProvidence = 77180, Freight = 77474, Tritanium = 34;
    private const long Site = 5_300_000_000_011;

    [PgFact]
    public async Task The_container_of_a_site_takes_freight_only_and_gives_back_who_brought_it()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var freight = (await rig.Ships.GrantAsync(character.CharacterId, Freight, 3, singleton: false))!.Single().After;
        var ore = (await rig.Ships.GrantAsync(character.CharacterId, Tritanium, 5, singleton: false))!.Single().After;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            foreach (var item in new[] { freight, ore })
                await rig.Items.MoveToOwnerAsync(connection, transaction, item.Id, character.CharacterId, character.ShipId, CharacterShips.CargoFlag);
            await transaction.CommitAsync();
        }
        var session = await rig.SessionAsync(character, 1);
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        await rig.BindBeyonceAsync(session);
        var system = rig.Space.SolarSystemOf(session)!.Value;

        var container = await rig.Containers.EnsureMissionContainerAsync(system, Site, HolderProvidence, [1.0e9, 2.0e8, -3.0e8]);
        Assert.Equal(container, await rig.Containers.EnsureMissionContainerAsync(system, Site, HolderProvidence, [0, 0, 0]));
        var body = rig.Sim.Heard.OfType<SimDeployed>().Last(placed => placed.DeployableId == container);
        Assert.Equal((HolderProvidence, 952, 550d, 1.0e9), (body.TypeId, body.GroupId, body.Radius, body.Position[0]));

        // a pilot who comes back to the system has it put back
        var before = rig.Sim.Heard.Count;
        await rig.Containers.RestoreSiteResourcesAsync(system, [Site]);
        Assert.Single(rig.Sim.Heard.Skip(before).OfType<SimDeployed>(), placed => placed.DeployableId == container);

        Assert.NotNull(await rig.Containers.OpenAsync(session, container, default));
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Containers.MoveAsync(session, ore.Id, character.ShipId, container, null, default));
        Assert.NotNull(await rig.Containers.MoveAsync(session, freight.Id, character.ShipId, container, 2, default));

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.Equal((character.CharacterId, 2L), Assert.Single(await rig.Containers.TakeDeliveredAsync(connection, transaction, container, Freight, default)));
            Assert.Empty(await rig.Containers.TakeDeliveredAsync(connection, transaction, container, Freight, default));
            await transaction.CommitAsync();
        }
        Assert.Equal(1, (await rig.Items.GetAsync(freight.Id))!.Quantity);

        // what is brought in the last moment goes with the container
        Assert.NotNull(await rig.Containers.MoveAsync(session, freight.Id, character.ShipId, container, null, default));
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Containers.RemoveSiteResourcesAsync(connection, transaction, system, Site);
            await transaction.CommitAsync();
        }
        Assert.Contains(rig.Sim.Heard, message => message is SimRemoveDeployed removed && removed.DeployableId == container);
        Assert.Null(await rig.Items.GetAsync(container));
        Assert.Null(await rig.Items.GetAsync(freight.Id));
    }
}
