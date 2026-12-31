using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Host;
using Eve.Host.PublicGateway;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Ships;
using Eve.Universe;
using Microsoft.AspNetCore.Http;

namespace Eve.Services.Space.Tests;

public sealed class AcademyShipServiceTests
{
    private static DogmaStatic Catalog() => new([], [], [
        new(10, 1, 6, new Dictionary<int, double> { [14] = 2 }, []),
        new(11, 1, 6, new Dictionary<int, double> { [14] = 2 }, []),
        new(12, 2, 18, new Dictionary<int, double>(), []),
        new(13, 3, 7, new Dictionary<int, double> { [604] = 4 }, [12]),
        new(14, 3, 7, new Dictionary<int, double> { [604] = 4 }, [12]),
        new(15, 4, 8, new Dictionary<int, double>(), []),
    ], academyTypeIds: new HashSet<int> { 10, 12, 13, 15 });

    [Theory]
    [InlineData("GET", "/msdk/evalx/contexts/local", false)]
    [InlineData("REPORT", "/sdk/latest-all", false)]
    [InlineData("GET", "///meval/local", true)]
    [InlineData("GET", "/flags", true)]
    public async Task LocalEvaluationsExposeTheLobbyAndTutorialTogether(string verb, string path, bool stream)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = verb;
        context.Request.Path = path;
        context.Request.Host = new HostString("localhost", 443);
        if (path == "/flags")
            context.Request.Headers.Accept = "text/event-stream";
        using var body = new MemoryStream();
        context.Response.Body = body;
        using var stop = new CancellationTokenSource();
        context.RequestAborted = stop.Token;
        var response = PublicGatewayServer.AcademyFlags(context, true);
        Assert.NotNull(response);
        if (stream)
        {
            Assert.False(response.IsCompleted);
            await stop.CancelAsync();
        }
        await response;
        var text = Encoding.UTF8.GetString(body.ToArray());
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
        if (stream)
        {
            Assert.Equal("text/event-stream", context.Response.ContentType);
            Assert.StartsWith("event: put\ndata: ", text);
            Assert.EndsWith("\n\n", text);
            text = text.Split('\n')[1]["data: ".Length..];
        }
        using var flags = JsonDocument.Parse(text);
        foreach (var key in new[] { "academy_ships_enabled", "academy_ships_tutorial_enabled" })
        {
            var flag = flags.RootElement.GetProperty(key);
            Assert.True(flag.GetProperty("value").GetBoolean());
            Assert.Equal(1, flag.GetProperty("flagVersion").GetInt32());
            Assert.False(flag.GetProperty("trackEvents").GetBoolean());
        }
    }

    [Theory]
    [InlineData("OPTIONS", "///msdk/evalx/contexts/local", 204)]
    [InlineData("POST", "/events/bulk", 202)]
    [InlineData("POST", "/diagnostic", 202)]
    [InlineData("POST", "/mobile", 202)]
    [InlineData("POST", "/bulk", 202)]
    public async Task LocalFeatureSdkAcceptsPreflightAndEventRequests(string verb, string path, int status)
    {
        // express/server.js:190-201, 329-341.
        var context = new DefaultHttpContext();
        context.Request.Method = verb;
        context.Request.Path = path;
        context.Request.Host = new HostString("localhost");
        var response = PublicGatewayServer.AcademyFlags(context, true);
        Assert.NotNull(response);
        await response;
        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
        context.Request.Path = "/other";
        Assert.Null(PublicGatewayServer.AcademyFlags(context, true));
    }

    [Fact]
    public void FlagsRequireOffersAndALocalEvaluationPath()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/flags";
        context.Request.Host = new HostString("example.org");
        Assert.Null(PublicGatewayServer.AcademyFlags(context, true));
        context.Request.Host = new HostString("127.0.0.1");
        Assert.Null(PublicGatewayServer.AcademyFlags(context, false));
        context.Request.Path = "/flags-other";
        Assert.Null(PublicGatewayServer.AcademyFlags(context, true));
        context.Request.Path = "/eve_public.gateway.Requests/Ping";
        Assert.Null(PublicGatewayServer.AcademyFlags(context, true));
    }

    [Fact]
    public async Task HostJoinsOnlyListedFittings()
    {
        using var keys = Export("""{"_key":41}""");
        using var rows = Export("""
            {"_key":40}
            {"_key":41,"shipTypeID":10,"shouldOnlineModules":true,"modules":[{"typeID":13,"amount":2}],"cargo":[{"typeID":15,"amount":120}]}
            """);
        var offer = Assert.Single(await CharacterServicesComposition.ReadAcademyOffersAsync(keys, rows)).Value;
        Assert.Equal(41, offer.FittingId);
        Assert.Equal(10, offer.ShipTypeId);
        Assert.True(offer.ShouldOnlineModules);
        Assert.Equal(new AcademyItem(13, 2), Assert.Single(offer.Modules));
        Assert.Equal(new AcademyItem(15, 120), Assert.Single(offer.Cargo));
    }

    [Fact]
    public async Task SetupExportJoinsPlainJsonLinesByNumericFittingId()
    {
        // project-setup-datasets.py:31-38,115-126 normalizes both tables' keys before joining them.
        using var keys = new MemoryStream("""{"_key":"41"}"""u8.ToArray());
        using var rows = new MemoryStream("""
            {"_key":"40","shipTypeID":11}
            {"_key":41,"shipTypeID":10,"modules":[{"typeID":13,"amount":1}],"cargo":[{"typeID":15,"amount":120}]}
            """u8.ToArray());
        var offer = Assert.Single(await CharacterServicesComposition.ReadAcademyOffersAsync(keys, rows, compressed: false)).Value;
        Assert.Equal(41, offer.FittingId);
        Assert.Equal(10, offer.ShipTypeId);
        Assert.Equal(new AcademyItem(13, 1), Assert.Single(offer.Modules));
        Assert.Equal(new AcademyItem(15, 120), Assert.Single(offer.Cargo));
    }

    private static MemoryStream Export(string text)
    {
        var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionMode.Compress, leaveOpen: true))
            gzip.Write(Encoding.UTF8.GetBytes(text));
        stream.Position = 0;
        return stream;
    }

    [Theory]
    [InlineData("""{"_key":42,"shipTypeID":10}""")]
    [InlineData("""{"_key":42,"modules":[{"typeID":13,"amount":1}]}""")]
    [InlineData("""{"_key":43,"shipTypeID":11,"modules":[{"typeID":14,"amount":1}]}""")]
    public async Task MissingOrIncompleteListedFittingCannotEnableAPartialCatalogue(string secondRow)
    {
        // repository.py:55-57 builds all cards from the client's list, independently of the server.
        using var keys = Export("{\"_key\":41}\n{\"_key\":42}");
        using var rows = Export("""
            {"_key":41,"shipTypeID":10,"modules":[{"typeID":13,"amount":1}]}
            """ + "\n" + secondRow);
        Assert.Empty(await CharacterServicesComposition.ReadAcademyOffersAsync(keys, rows));
    }

    [Fact]
    public async Task DisabledLoansDoNotEmitAFailureOrReturnAStateObject()
    {
        // academyShipService.js:68-70 and academyShipRuntime.js:480-482.
        var service = new AcademyShipService(null!, Catalog(), new StationCatalog([]), new Dictionary<int, AcademyOffer>());
        var session = new ClientSession(new Sink()) { CharacterId = 7 };
        session.Set("shipid", new PyLong(2));
        Assert.Equal(PyNone.Instance, await service.State(new ServiceCall { Session = session, Method = "get_academy_ship_state", Args = [] }));
        Assert.Equal(PyBool.False, await service.Return(new ServiceCall { Session = session, Method = "return_academy_ship", Args = [] }));
        Assert.Empty(Events.Of(session));
    }

    [Fact]
    public async Task ClientFittingDefaultsAllowMissingCargoAndOnlineFlag()
    {
        using var keys = Export("""
            {"_key":41}
            {"_key":42}
            """);
        using var rows = Export("""
            {"_key":41,"shipTypeID":10,"modules":[{"typeID":13,"amount":1}]}
            {"_key":42,"shipTypeID":10,"shouldOnlineModules":1,"modules":[{"typeID":13,"amount":2}],"cargo":null}
            """);
        var offers = await CharacterServicesComposition.ReadAcademyOffersAsync(keys, rows);
        Assert.False(offers[41].ShouldOnlineModules);
        Assert.Empty(offers[41].Cargo);
        Assert.True(offers[42].ShouldOnlineModules);
        Assert.Empty(offers[42].Cargo);
    }

    [Fact]
    public async Task ClientAcademyExportKeepsTheFittingIdDroneBayAndChargeStacks()
    {
        using var stream = new MemoryStream("""
            {"offers":[{"fittingID":41,"shipTypeID":10,"shouldOnlineModules":true,
              "modules":[{"typeID":13,"amount":2},{"typeID":12,"amount":3}],
              "cargo":[{"typeID":15,"amount":120}]}]}
            """u8.ToArray());
        var offers = await CharacterServicesComposition.ReadAcademyAuthorityAsync(stream);
        var offer = Assert.Single(offers).Value;
        Assert.Equal(41, offer.FittingId);
        Assert.Equal(10, offer.ShipTypeId);
        Assert.True(offer.ShouldOnlineModules);
        Assert.Equal([new AcademyItem(13, 2), new AcademyItem(12, 3)], offer.Modules);
        Assert.Equal(new AcademyItem(15, 120), Assert.Single(offer.Cargo));
    }

    [Theory]
    [InlineData("""{"fittingID":42,"shipTypeID":11,"modules":[{"typeID":14,"amount":0}]}""")]
    [InlineData("""{"fittingID":41,"shipTypeID":10,"modules":[{"typeID":13,"amount":1}]}""")]
    [InlineData("null")]
    public async Task InvalidAuthorityCannotMaskTheNextSource(string invalidRow)
    {
        var json = """
            {"offers":[{"fittingID":41,"shipTypeID":10,"modules":[{"typeID":13,"amount":1}]},
            """ + invalidRow + "]}";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        Assert.Empty(await CharacterServicesComposition.ReadAcademyAuthorityAsync(stream));
    }

    [Fact]
    public void AuthorityRowsAcceptNumericOnlineFlagsAndPreserveStacks()
    {
        var data = JsonNode.Parse("""
            {"fittingID":41,"shipTypeID":10,"shouldOnlineModules":1,"modules":[{"typeID":13,"amount":2}],"cargo":[{"typeID":15,"amount":120}]}
            """);
        var offer = CharacterServicesComposition.ReadAcademyOffer(data!.AsObject());
        Assert.Equal(41, offer.FittingId);
        Assert.True(offer.ShouldOnlineModules);
        Assert.Equal(new AcademyItem(13, 2), Assert.Single(offer.Modules));
        Assert.Equal(new AcademyItem(15, 120), Assert.Single(offer.Cargo));
    }

    [Fact]
    public void StoredOffersKeepTheirWebJsonFieldNames()
    {
        var original = new AcademyOffer(41, 10, true, [new(13, 2)], []);
        var data = JsonSerializer.SerializeToNode(original, JsonSerializerOptions.Web);
        var offer = CharacterServicesComposition.ReadAcademyOffer(data!.AsObject());
        Assert.Equal(original.FittingId, offer.FittingId);
        Assert.Equal(original.ShipTypeId, offer.ShipTypeId);
        Assert.Equal(original.Modules, offer.Modules);
    }

    [Fact]
    public void StateUsesTheWhitelistedClassAndFourPositionalArguments()
    {
        var empty = AcademyShipService.StateObject(null);
        Assert.Equal(ObjectExKind.Ex1, empty.Kind);
        Assert.Equal(Py.Tuple(new PyToken("academyships.common.types.AcademyShipState"),
            Py.Tuple(PyNone.Instance, PyNone.Instance, PyNone.Instance, PyNone.Instance)), empty.Header);
        var unknownFit = AcademyShipService.StateObject(new(2, 10, null, 60000001));
        Assert.Equal(PyNone.Instance, Events.Items(Events.Items(unknownFit.Header)[1])[2]);
        var state = AcademyShipService.StateObject(new(4_000_000_000, 10, 41, 60000001));
        var args = Events.Items(Events.Items(state.Header)[1]);
        Assert.Equal([4_000_000_000L, 10, 41, 60000001], args.Select(Events.Number));
    }

    [Fact]
    public async Task InvalidOfferAndOutsideStationReturnFalseWithoutASecondDialog()
    {
        var offer = new AcademyOffer(41, 10, true, [new(13, 1)], []);
        var service = new AcademyShipService(null!, Catalog(), new StationCatalog([]),
            new Dictionary<int, AcademyOffer> { [41] = offer });
        var session = new ClientSession(new Sink()) { CharacterId = 7 };
        var registry = new ServiceRegistry();
        registry.Register(service);
        var registered = Assert.IsType<AcademyShipService>(registry.Lookup("academy_ship"));
        Assert.All(new[] { "get_academy_ship_state", "borrow_academy_ship", "return_academy_ship" },
            method => Assert.True(((IService)registered).HasMethod(method)));
        foreach (var fitting in new[] { 41, 42 })
            Assert.Equal(PyBool.False, await service.Borrow(new ServiceCall
            {
                Session = session, Method = "borrow_academy_ship", Args = [new PyInt(fitting)],
            }));
        Assert.Empty(Events.Of(session));
    }

    [Fact]
    public void BorrowPrimesInventoryBeforeSwitchAndSendsOneCompletion()
    {
        var session = new ClientSession(new Sink()) { CharacterId = 7, UserId = 8 };
        session.Set("shipid", new PyLong(1));
        var hull = new Item(2, 10, 7, 3, ItemFlags.Hangar, 1, true, null);
        var module = new Item(4, 13, 7, 2, ItemFlags.HiSlot0, 1, true, null);
        AcademyShipService.Publish(session, Catalog(), new(hull,
            [new(hull, 0, 0, 0), new(module, 0, 0, 0)], []), true);
        Assert.Equal(["OnItemChange", "OnItemChange", "$sessionchange", "OnAcademyShipBorrowed"],
            Sequence.Of(session, clear: false));
        Assert.Equal(2, session.GetInt("shipid"));
        var borrowed = Events.Of(session).Last();
        Assert.Equal("charid", borrowed.IdType);
        Assert.Equal([2L, 10], borrowed.Args.Select(Events.Number));
        AcademyShipService.Publish(session, Catalog(), new(null, [], []), false);
        var returned = Assert.Single(Events.Of(session));
        Assert.Equal("OnAcademyShipReturned", returned.Name);
        Assert.Empty(returned.Args);
    }

    [Fact]
    public void ReturningTheActiveLoanReplacesShipMetadataBeforeTheCompletion()
    {
        var session = new ClientSession(new Sink()) { CharacterId = 7, UserId = 8 };
        session.Set("shipid", new PyLong(2));
        session.Set("shipTypeID", new PyInt(10));
        session.Set("shipName", new PyStr("Previous hull"));
        var capsule = new Item(5, CharacterShips.CapsuleTypeId, 7, 3, ItemFlags.Hangar, 1, true, "Capsule");
        var removed = new Item(2, 10, 7, CharacterShips.JunkLocation, ItemFlags.Hangar, 1, true, null);
        AcademyShipService.Publish(session, Catalog(), new(capsule,
            [new(capsule, 0, 0, 0)], [new(removed, 3, ItemFlags.Hangar, 1)]), false);
        Assert.Equal(["OnItemChange", "$sessionchange", "OnItemChange", "OnAcademyShipReturned"],
            Sequence.Of(session, clear: false));
        Assert.Equal(5, session.GetInt("shipid"));
        Assert.Equal(CharacterShips.CapsuleTypeId, session.GetInt("shipTypeID"));
        Assert.Equal(new PyStr("Capsule"), session.Get("shipName"));
    }

    [Theory]
    [InlineData("no_ship_to_return")]
    [InlineData("grant_failed")]
    public void FailureRefreshesStateWithoutSwitchingShips(string key)
    {
        var session = new ClientSession(new Sink()) { CharacterId = 7 };
        session.Set("shipid", new PyLong(1));
        AcademyShipService.Publish(session, Catalog(), new(null, [], [], key), false);
        var failed = Assert.Single(Events.Of(session));
        Assert.Equal("OnAcademyShipBorrowFailed", failed.Name);
        Assert.Equal(key, Eve.Macho.JsSemantics.StringValue(Assert.Single(failed.Args)));
        Assert.Equal(1, session.GetInt("shipid"));
    }

    [Theory]
    [InlineData(AcademyDecline.Travel, 1)]
    [InlineData(AcademyDecline.Undock, 2)]
    [InlineData(AcademyDecline.Warp, 3)]
    public void ExitChecksRespectExordiumAndAbyssalBoundaries(AcademyDecline reason, int wire)
    {
        var catalog = Catalog();
        Assert.Equal(wire, (int)reason);
        Assert.True(AcademySpace.Blocks(catalog, 10, reason, 30000001, 10000001));
        Assert.False(AcademySpace.Blocks(catalog, 11, reason, 30000001, 10000001));
        Assert.False(AcademySpace.Blocks(catalog, 10, reason, 30000001, 10001004));
        Assert.False(AcademySpace.Blocks(catalog, 10, reason, 32000000));
        Assert.False(AcademySpace.Blocks(catalog, 10, reason, 32999999));
        Assert.True(AcademySpace.Blocks(catalog, 10, reason, 33000000, 10000001));
    }

    [Fact]
    public async Task WarpStopsBeforeSimulationAndDeclinesOnlyOnce()
    {
        var session = new ClientSession(new Sink()) { CharacterId = 7, SessionId = 8 };
        session.Set("shipid", new PyLong(2));
        using var space = new SpaceSessions(new FakeSim(), null!, Catalog(), new StationCatalog([]),
            new SolarSystemCatalog([new(30000001, "", 1, 10000001, 1)]), () => 0);
        space.EnterPilotForTest(session, 7, 2, 10, 30000001);
        var notices = new List<(long, int)>();
        space.AcademyDeclined = (character, reason) => notices.Add((character, (int)reason));
        Assert.False(await space.TryWarpAsync(session, 3, 0, default));
        Assert.Equal([(7L, 3)], notices);
        Assert.Empty(Events.Of(session));
    }

    [Fact]
    public void EjectionAndDroneRestrictionsDependOnTheActiveHull()
    {
        var catalog = Catalog();
        Assert.Equal(4, (int)AcademyDecline.Eject);
        Assert.Equal(5, (int)AcademyDecline.Drone);
        Assert.True(AcademySpace.Blocks(catalog, 10, AcademyDecline.Eject));
        Assert.False(AcademySpace.Blocks(catalog, 11, AcademyDecline.Eject));
        Assert.True(AcademySpace.Blocks(catalog, 11, AcademyDecline.Drone, droneTypeId: 12));
        Assert.False(AcademySpace.Blocks(catalog, 10, AcademyDecline.Drone, droneTypeId: 12));
        Assert.False(AcademySpace.Blocks(catalog, 11, AcademyDecline.Drone, droneTypeId: 99));
    }

    [Fact]
    public void AcademySkillModifiersDoNotBecomeLaunchOrFittingPrerequisites()
    {
        // dogma/required_skills.py: academy types keep the modifier skill even without a training requirement.
        var attributes = new Dictionary<int, double> { [182] = 3300 };
        var drone = new TypeDef(12, 2, 18, attributes, []);
        var ordinary = new TypeDef(16, 2, 18, attributes, []);
        var catalog = new DogmaStatic([], [], [drone, ordinary], academyTypeIds: new HashSet<int> { 12 });
        var world = new DogmaWorld(catalog, 7, 1);
        Assert.Contains(3300, drone.RequiredSkills);
        Assert.Null(FittingRules.MissingSkill(world, 7, drone));
        Assert.Equal(FitError.SkillRequired, FittingRules.MissingSkill(world, 7, ordinary)?.Error);
    }

    [Fact]
    public void AcademyModuleAndChargeRequireCompatibleEquipment()
    {
        var catalog = Catalog();
        var world = new DogmaWorld(catalog, 7, 1);
        world.Add(new DogmaItem(1, 11, 7, 3));
        var module = new DogmaItem(2, 13, 7, 1, 27);
        Assert.Equal(FitError.InvalidShipType, FittingRules.Check(world, catalog, 1, module, 27)?.Error);
        Assert.Null(FittingRules.FirstFreeSlot(world, catalog, 1, module));
        Assert.Equal(0, AmmoRules.Capacity(catalog, catalog.Type(14)!, catalog.Type(15)!));
        Assert.Equal(1, AmmoRules.Capacity(catalog, catalog.Type(13)!, catalog.Type(15)!));
    }

    [Fact]
    public void StarterShipcasterDeclinesOnlyTravelOutOfAcademySpace()
    {
        var session = new ClientSession(new Sink()) { CharacterId = 7, SessionId = 8 };
        session.Set("shipid", new PyLong(2));
        using var space = new SpaceSessions(new FakeSim(), null!, Catalog(), new StationCatalog([]),
            new SolarSystemCatalog([new(30000001, "", 1, 10001004, 1), new(30000002, "", 2, 10000001, 1)]), () => 0);
        var notices = new List<(long, AcademyDecline)>();
        space.AcademyDeclined = (character, reason) => notices.Add((character, reason));
        space.EnterPilotForTest(session, 7, 2, 10, 30000001);
        Assert.False(space.DeclineAcademyTravel(session, 30000001));
        Assert.True(space.DeclineAcademyTravel(session, 30000002));
        space.EnterPilotForTest(session, 7, 2, 11, 30000001);
        Assert.False(space.DeclineAcademyTravel(session, 30000002));
        Assert.Equal([(7L, AcademyDecline.Travel)], notices);
        Assert.Empty(Events.Of(session));
    }

    [Fact]
    public async Task EjectionAndOutboundGateSendOnlyTheMatchingDecline()
    {
        var session = new ClientSession(new Sink()) { CharacterId = 7, SessionId = 8 };
        session.Set("shipid", new PyLong(2));
        using var space = new SpaceSessions(new FakeSim(), null!, Catalog(), new StationCatalog([]),
            new SolarSystemCatalog([new(30000001, "", 1, 10001004, 1), new(30000002, "", 2, 10000001, 1)]), () => 0);
        space.GateRules = new Gates.GateRules(new Dictionary<long, int>(), new Dictionary<int, IReadOnlySet<int>>(),
            new Dictionary<long, long> { [21] = 22 }, new Dictionary<long, int>(), new Dictionary<int, AlignmentToll>(),
            systemOfGate: new Dictionary<long, int> { [22] = 30000002 });
        space.EnterPilotForTest(session, 7, 2, 10, 30000001);
        var notices = new List<(long, int)>();
        space.AcademyDeclined = (character, reason) => notices.Add((character, (int)reason));
        Assert.Equal(PyNone.Instance, await space.LeaveShipAsync(session, 99, default));
        Assert.Empty(notices);
        Assert.Equal(PyNone.Instance, await space.LeaveShipAsync(session, 2, default));
        Assert.Equal([(7L, 4)], notices);
        Assert.Equal(PyNone.Instance, await space.EjectAsync(session, default));
        Assert.Equal(PyNone.Instance, await space.JumpAsync(session, 21, 22, 2, null, default));
        Assert.Equal([(7L, 4), (7L, 4), (7L, 1)], notices);
        Assert.Equal(2, session.GetInt("shipid"));
        Assert.Empty(Events.Of(session));
    }

    [Fact]
    public async Task ContainerRejectsOnlyRestrictedTypesAndNamesThemOnce()
    {
        var catalog = Catalog().WithFixtures([
            new TypeDef(CharacterShips.CargoContainerTypeId, 12, 2, new Dictionary<int, double>(), []),
        ]);
        var ships = new CharacterShips(null!, catalog, null!, null!, null!, null!);
        var refusal = await ships.ContainerNestingRefusalAsync([13, 13, 11, 10], CharacterShips.CargoContainerTypeId);
        Assert.NotNull(refusal);
        Assert.Equal([10, 13], refusal.RestrictedTypes);
        Assert.Equal("CannotAddItemListToThatLocation", Eve.Services.Ships.ShipErrors.Of(refusal, catalog).Error.UserErrorMessage);
        Assert.Null(await ships.ContainerNestingRefusalAsync([11, 14], CharacterShips.CargoContainerTypeId));
        Assert.Null(await ships.ContainerNestingRefusalAsync([13], 10));
    }

    [Fact]
    public void RestrictedContractTypesAreDistinctAndOrdinaryTypesRemainAvailable()
    {
        var catalog = Catalog();
        Eve.Host.Persistence.PersistenceContractWriteModel.CheckAcademyItems([11, 14], catalog.IsAcademyType);
        var error = Assert.Throws<Eve.Services.Core.ContractUserErrorException>(() =>
            Eve.Host.Persistence.PersistenceContractWriteModel.CheckAcademyItems([13, 11, 10, 13], catalog.IsAcademyType));
        Assert.Equal("CannotTradeNonTradable", error.Message);
        var entry = Assert.Single(error.Values);
        Assert.Equal("itemList", entry.Name);
        Assert.Equal(Py.Tuple(new PyInt(29), new PyList([new PyInt(10), new PyInt(13)])), entry.Value);
    }

    [Fact]
    public void InvalidChargeUsesTheClientDialog()
    {
        var catalog = Catalog();
        Assert.True(AmmoRules.NeedsAcademyModule(catalog, 14, 15));
        Assert.False(AmmoRules.NeedsAcademyModule(catalog, 13, 15));
        Assert.False(AmmoRules.NeedsAcademyModule(catalog, 14, 99));
        var error = Eve.Services.Ships.ShipErrors.Of(new ShipRefused(ShipRefusal.AcademyChargeNeedsAcademyModule), catalog);
        Assert.Equal("AcademyChargeNeedsAcademyModule", error.Error.UserErrorMessage);
    }
    [PgFact]
    public async Task BorrowReplacesAnUnregisteredHangarLoanAndResolvesItsClientFitting()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(pilot);
        var old = Assert.Single((await rig.Ships.GrantAsync(pilot.CharacterId, 95860, 1, singleton: true))!).After;
        var station = Assert.IsType<Eve.Universe.Station>(rig.Stations.Get(Rig.Station));
        var stations = new StationCatalog([station with { RegionId = 10001004 }]);
        var offers = new Dictionary<int, AcademyOffer> { [41] = new(41, 95860, true, [new(95863, 1)], []) };
        rig.Registry.Register(new AcademyShipService(rig.Ships, rig.Statics, stations, offers));
        var state = Assert.IsType<PyObjectEx>(await rig.RegisteredCallAsync(session, "academy_ship", "get_academy_ship_state"));
        Assert.Equal([old.Id, 95860, 41, Rig.Station], Events.Items(Events.Items(state.Header)[1]).Select(Events.Number));
        Assert.Equal(PyBool.True, await rig.RegisteredCallAsync(session, "academy_ship", "borrow_academy_ship", new PyInt(41)));
        Assert.Null(await rig.Items.GetAsync(old.Id));
        var loan = Assert.IsType<AcademyLoan>(await rig.Items.AcademyLoanAsync(pilot.CharacterId));
        Assert.Equal(session.GetInt("shipid"), loan.ShipId);
        Assert.Equal("OnAcademyShipBorrowed", Events.Of(session).Last().Name);
    }

    [PgFact]
    public async Task RegisteredBorrowStateAndReturnUseThePersistedHull()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(pilot);
        var catalog = Catalog();
        var ships = new CharacterShips(rig.Source, catalog, rig.Characters, rig.Items, rig.Skills, rig.Modules);
        var station = Assert.IsType<Eve.Universe.Station>(rig.Stations.Get(Rig.Station));
        var stations = new StationCatalog([station with { RegionId = 10001004 }]);
        var offers = new Dictionary<int, AcademyOffer> { [41] = new(41, 10, true, [new(13, 2), new(12, 1)], [new(15, 120)]) };
        rig.Registry.Register(new AcademyShipService(ships, catalog, stations, offers));
        Assert.Equal(PyBool.True, await rig.RegisteredCallAsync(session, "academy_ship", "borrow_academy_ship", new PyInt(41)));
        var hull = session.GetInt("shipid")!.Value;
        Assert.NotEqual(pilot.ShipId, hull);
        Assert.Equal("OnAcademyShipBorrowed", Events.Of(session).Last().Name);
        var state = Assert.IsType<PyObjectEx>(await rig.RegisteredCallAsync(session, "academy_ship", "get_academy_ship_state"));
        Assert.Equal([hull, 10, 41, Rig.Station], Events.Items(Events.Items(state.Header)[1]).Select(Events.Number));
        Assert.Equal(PyBool.True, await rig.RegisteredCallAsync(session, "academy_ship", "return_academy_ship"));
        Assert.Equal("OnAcademyShipReturned", Events.Of(session).Last().Name);
        Assert.Null(await rig.Items.GetAsync(hull));
        Assert.Equal(CharacterShips.CapsuleTypeId, (await rig.Items.GetAsync(session.GetInt("shipid")!.Value))?.TypeId);
        Assert.Equal(AcademyShipService.StateObject(null),
            await rig.RegisteredCallAsync(session, "academy_ship", "get_academy_ship_state"));
    }
    [PgFact]
    public async Task PinnedAcademyTypesCannotBeTradedInsuredReprocessedOrRepackaged()
    {
        await using var rig = await Rig.CreateAsync();
        var sde = new Eve.Sde.SdeReader(rig.Source);
        var list = Assert.Single(await sde.ReadAsync("typeLists", [992L]));
        var ids = list.Doc.GetProperty("includedTypeIDs").EnumerateArray().Select(id => id.GetInt32()).ToArray();
        Assert.Equal(77, ids.Length);
        var types = new ItemTypeCatalog(sde);
        var catalog = await types.GetAsync(ids);
        Assert.Equal(13, catalog.Values.Count(type => type.CategoryId == 6));
        foreach (var id in ids)
        {
            Assert.True(rig.Statics.IsAcademyType(id));
            Assert.False(await types.IsTradableAsync(id));
        }
        var insurance = new PersistenceInsuranceReadModel(rig.Source, null!, types);
        Assert.Empty(await insurance.GetInsurancePricesCentsAsync(ids.Select(id => (long)id).ToArray(), default));
        var recycling = new Eve.Services.Station.SdeReprocessingData(sde, null!);
        var inputs = await recycling.TypesAsync(ids, default);
        Assert.All(inputs.Values, input =>
        {
            Assert.Empty(input.Materials);
            Assert.Null(input.RangedOutput);
        });
        var pilot = await rig.NewCharacterAsync();
        var hull = Assert.Single((await rig.Ships.GrantAsync(pilot.CharacterId, 95859, 1, singleton: true))!).After;
        var result = await rig.Ships.RepackageItemsAsync(pilot.CharacterId,
            [new(hull.Id, Rig.Station, pilot.CharacterId, Rig.Station, ItemFlags.Hangar)], false, 0);
        Assert.Empty(result.Changes);
        Assert.Empty(result.ConfirmationItemIds);
        Assert.True((await rig.Items.GetAsync(hull.Id))!.Singleton);
    }
}
