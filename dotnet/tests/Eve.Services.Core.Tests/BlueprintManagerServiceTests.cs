using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Services.Core.Tests;

public sealed class BlueprintManagerServiceTests
{
    private const long Owner = 90000200;
    private const long Corporation = 98000200;
    private const long Station = 60000001;

    private static readonly BlueprintRecord Original = new(1_000_000_000_001, 681, Owner, Station, 1529, 4, false, null, 10, 20, 30000142, false, Station);
    private static readonly BlueprintRecord Copy = new(1_000_000_000_002, 681, Owner, Station, 1529, 4, true, 5, 3, 4, 30000142, false, Station);
    private static readonly BlueprintRecord CorpOwned = new(
        1_000_000_000_003, 681, Corporation, 1_000_000_000_004, 27, 116, false, null, 0, 0, 30000142, false, Station,
        ClientLocationId: 1_000_000_000_005);

    [Fact]
    public async Task The_limit_is_the_reference_number()
    {
        var limit = Assert.IsType<PyDict>(await Service().CallAsync(Call("GetLimits", Session(Owner))));
        Assert.Equal(new PyInt(500), Assert.Single(limit.Entries).Value);
    }

    [Fact]
    public async Task A_blueprint_is_an_original_or_a_copy_by_its_quantity_and_carries_its_job()
    {
        var service = Service(job: (Original.ItemId, 77));

        var original = Fields(await service.CallAsync(Call("GetBlueprintData", Session(Owner), new PyLong(Original.ItemId))));
        Assert.Equal(new PyInt(-1), original["quantity"]);
        Assert.Equal(new PyInt(-1), original["runs"]);
        Assert.Equal(InventoryWire.Id(77), original["jobID"]);
        Assert.Equal(InventoryWire.Id(Station), original["facilityID"]);
        Assert.Equal(PyValue.Of(true), original["original"]);

        var copy = Fields(await service.CallAsync(Call("GetBlueprintData", Session(Owner), new PyLong(Copy.ItemId))));
        Assert.Equal(new PyInt(-2), copy["quantity"]);
        Assert.Equal(new PyInt(5), copy["runs"]);
        Assert.Equal(PyNone.Instance, copy["jobID"]);
        Assert.Equal(PyValue.Of(false), copy["original"]);
    }

    [Fact]
    public async Task A_blueprint_the_caller_does_not_hold_is_the_clients_own_not_found_error()
    {
        var error = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await Service().CallAsync(Call("GetBlueprintData", Session(Owner + 1), new PyLong(Original.ItemId))));
        Assert.Equal("IndustryBlueprintNotFound", error.Error.UserErrorMessage);
    }

    [Fact]
    public async Task The_owners_listing_and_facility_filter_include_station_blueprints()
    {
        var service = Service();

        var listing = Assert.IsType<PyTuple>(await service.CallAsync(Call("GetBlueprintDataByOwner", Session(Owner), new PyLong(Owner), PyNone.Instance)));
        Assert.Equal(2, listing.Items.Count);
        Assert.Equal(2, Assert.IsType<PyList>(listing.Items[0]).Items.Count);
        var counts = Assert.IsType<PyDict>(listing.Items[1]);
        Assert.Equal(new PyInt(2), Assert.Single(counts.Entries).Value);
        Assert.Equal(InventoryWire.Id(Station), Assert.Single(counts.Entries).Key);

        var inFacility = Assert.IsType<PyTuple>(await service.CallAsync(Call("GetBlueprintDataByOwner", Session(Owner), new PyLong(Owner), new PyLong(Station))));
        Assert.Equal(2, Assert.IsType<PyList>(inFacility.Items[0]).Items.Count);
        var elsewhere = Assert.IsType<PyTuple>(await service.CallAsync(Call("GetBlueprintDataByOwner", Session(Owner), new PyLong(Owner), new PyLong(Station + 1))));
        Assert.Empty(Assert.IsType<PyList>(elsewhere.Items[0]).Items);
    }

    [Fact]
    public async Task Facility_listing_includes_blueprints_after_the_first_500()
    {
        var blueprints = Enumerable.Range(0, 501).Select(index => Original with { ItemId = Original.ItemId + index }).ToArray();
        IService service = new BlueprintManagerService(
            (id, _) => ValueTask.FromResult(blueprints.FirstOrDefault(blueprint => blueprint.ItemId == id)),
            (_, _) => ValueTask.FromResult<IReadOnlyList<BlueprintRecord>>(blueprints),
            (_, _) => ValueTask.FromResult<IReadOnlyDictionary<long, long>>(new Dictionary<long, long>()),
            (_, _, _, _) => ValueTask.FromResult<Eve.Corporations.SessionRoles?>(null));

        var listing = Assert.IsType<PyTuple>(await service.CallAsync(Call("GetBlueprintDataByOwner", Session(Owner), new PyLong(Owner), new PyLong(Station))));
        var rows = Assert.IsType<PyList>(listing.Items[0]).Items;
        Assert.Equal(501, rows.Count);
        Assert.Equal(InventoryWire.Id(Original.ItemId + 500), Fields(rows[^1])["itemID"]);
        Assert.Equal(new PyInt(501), Assert.Single(Assert.IsType<PyDict>(listing.Items[1]).Entries).Value);
    }

    [Fact]
    public async Task The_corporation_sees_its_own_blueprints_and_not_another_corporations()
    {
        var service = Service(corporationRoles: CorporationRoles(1L << 21));
        var session = Session(Owner);
        session.Set("corpid", new PyInt(Corporation));
        session.Set("corprole", new PyLong(Eve.Corporations.CorporationRoles.FactoryManager));
        session.Set("rolesAtOther", new PyLong(1L << 21));

        var own = Assert.IsType<PyTuple>(await service.CallAsync(Call("GetBlueprintDataByOwner", session, new PyLong(Corporation), PyNone.Instance)));
        Assert.Single(Assert.IsType<PyList>(own.Items[0]).Items);

        var other = Assert.IsType<PyTuple>(await service.CallAsync(Call("GetBlueprintDataByOwner", session, new PyLong(Corporation + 1), PyNone.Instance)));
        Assert.Empty(Assert.IsType<PyList>(other.Items[0]).Items);
    }

    [Fact]
    public async Task Corporation_office_blueprints_use_the_client_office_location()
    {
        var service = Service(corporationRoles: CorporationRoles(1L << 21));
        var session = Session(Owner);
        session.Set("corpid", new PyInt(Corporation));
        session.Set("corprole", new PyLong(Eve.Corporations.CorporationRoles.FactoryManager));

        var result = Assert.IsType<PyTuple>(await service.CallAsync(Call("GetBlueprintDataByOwner", session,
            new PyLong(Corporation), PyNone.Instance)));
        var blueprint = Fields(Assert.Single(Assert.IsType<PyList>(result.Items[0]).Items));

        Assert.Equal(InventoryWire.Id(CorpOwned.ClientLocationId!.Value), blueprint["locationID"]);
        Assert.Equal(new PyInt(27), blueprint["locationTypeID"]);
        Assert.Equal(InventoryWire.Id(Station), blueprint["facilityID"]);
    }

    [Theory]
    [InlineData(1024L)]
    [InlineData(1L << 50)]
    [InlineData(1L << 51)]
    public async Task Corporation_blueprint_reads_allow_the_factory_manager_without_a_division_query_role(long role)
    {
        var service = Service();
        var session = Session(Owner);
        session.Set("corpid", new PyInt(Corporation));
        session.Set("corprole", new PyLong(role));
        session.Set("rolesAtOther", new PyLong(1L << 21));

        var noRole = Assert.IsType<PyTuple>(await service.CallAsync(Call("GetBlueprintDataByOwner", session, new PyLong(Corporation), PyNone.Instance)));
        Assert.Empty(Assert.IsType<PyList>(noRole.Items[0]).Items);
        await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await service.CallAsync(Call("GetBlueprintData", session, new PyLong(CorpOwned.ItemId))));

        var noHangarService = Service(corporationRoles: CorporationRoles(0) with { CorpRole = role });
        var noHangarAccess = Assert.IsType<PyTuple>(await noHangarService.CallAsync(Call("GetBlueprintDataByOwner", session, new PyLong(Corporation), PyNone.Instance)));
        if (role == Eve.Corporations.CorporationRoles.FactoryManager)
        {
            Assert.Single(Assert.IsType<PyList>(noHangarAccess.Items[0]).Items);
            Assert.IsType<PyObject>(await noHangarService.CallAsync(Call("GetBlueprintData", session, new PyLong(CorpOwned.ItemId))));
        }
        else
        {
            Assert.Empty(Assert.IsType<PyList>(noHangarAccess.Items[0]).Items);
            await Assert.ThrowsAsync<MachoWrappedException>(async () =>
                await noHangarService.CallAsync(Call("GetBlueprintData", session, new PyLong(CorpOwned.ItemId))));
        }

        var accessibleService = Service(corporationRoles: CorporationRoles(1L << 21) with { CorpRole = role });
        var accessible = Assert.IsType<PyTuple>(await accessibleService.CallAsync(Call("GetBlueprintDataByOwner", session, new PyLong(Corporation), PyNone.Instance)));
        Assert.Single(Assert.IsType<PyList>(accessible.Items[0]).Items);
        Assert.IsType<PyObject>(await accessibleService.CallAsync(Call("GetBlueprintData", session, new PyLong(CorpOwned.ItemId))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Office_blueprint_visibility_uses_the_roles_at_the_containing_station(bool canQueryHq)
    {
        const long query = 1L << 21;
        var service = Service(corporationRoles: CorporationRoles(canQueryHq ? 0 : query) with
            { CorpRole = Eve.Corporations.CorporationRoles.RentFactorySlot, HqId = Station, AtHq = canQueryHq ? query : 0 });
        var session = Session(Owner);
        session.Set("corpid", new PyLong(Corporation));
        var result = Assert.IsType<PyTuple>(await service.CallAsync(Call("GetBlueprintDataByOwner", session,
            new PyLong(Corporation), new PyLong(Station))));
        var rows = Assert.IsType<PyList>(result.Items[0]).Items;
        if (canQueryHq)
            Assert.Equal(InventoryWire.Id(CorpOwned.ClientLocationId!.Value), Fields(Assert.Single(rows))["locationID"]);
        else
            Assert.Empty(rows);
    }

    private static IService Service((long Blueprint, long Job)? job = null, Eve.Corporations.SessionRoles? corporationRoles = null)
    {
        var all = new[] { Original, Copy, CorpOwned };
        var jobs = job is { } entry ? new Dictionary<long, long> { [entry.Blueprint] = entry.Job } : new Dictionary<long, long>();
        return new BlueprintManagerService(
            (id, _) => ValueTask.FromResult(all.FirstOrDefault(blueprint => blueprint.ItemId == id)),
            (owner, _) => ValueTask.FromResult<IReadOnlyList<BlueprintRecord>>(all.Where(blueprint => blueprint.OwnerId == owner).ToArray()),
            (_, _) => ValueTask.FromResult<IReadOnlyDictionary<long, long>>(jobs),
            (characterId, corporationId, _, _) => ValueTask.FromResult(
                characterId == Owner && corporationId == Corporation ? corporationRoles : null));
    }

    private static Eve.Corporations.SessionRoles CorporationRoles(long rolesAtOther) =>
        new(Eve.Corporations.CorporationRoles.FactoryManager, 0, 0, 0, rolesAtOther, null, null, 1000);

    private static ClientSession Session(long characterId) => new() { CharacterId = characterId };

    private static ServiceCall Call(string method, ClientSession session, params PyValue[] args) => new()
    {
        Method = method,
        Args = args,
        Session = session,
    };

    private static Dictionary<string, PyValue> Fields(PyValue keyVal)
    {
        var dict = Assert.IsType<PyDict>(Assert.IsType<PyObject>(keyVal).Args);
        return dict.Entries.ToDictionary(entry => ((PyStr)entry.Key).Value, entry => entry.Value);
    }
}
