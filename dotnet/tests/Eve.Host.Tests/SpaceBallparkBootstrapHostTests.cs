using System.Buffers.Binary;
using System.Collections.Concurrent;
using Eve.Characters;
using Eve.Data;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Sde;
using Eve.Ships;
using Eve.Space;
using Npgsql;
using Xunit;

namespace Eve.Host.Tests;

public sealed partial class CharacterHostTests
{
    [RealAbyssalSimPgFact]
    public async Task Space_login_binds_a_ballpark_that_contains_the_ego_ship()
    {
        var start = new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("EVE_ABYSSAL_SIM_BINARY")!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        start.Environment["EVE_SIM_LISTEN"] = "127.0.0.1:0";
        start.Environment["EVE_SDE_DIR"] = Environment.GetEnvironmentVariable("EVE_ABYSSAL_SIM_SDE")!;
        using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("Simulation failed to start.");
        try
        {
            string? endpoint = null;
            using var ready = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (await process.StandardError.ReadLineAsync(ready.Token) is { } line)
                if (line.StartsWith("eve-sim: listening on ", StringComparison.Ordinal))
                {
                    endpoint = line["eve-sim: listening on ".Length..];
                    break;
                }
            Assert.NotNull(endpoint);
            _ = process.StandardError.ReadToEndAsync();
            _ = process.StandardOutput.ReadToEndAsync();

            await using var rig = await CharacterHostRig.CreateAsync(simSocket: $"tcp:{endpoint}");
            const long citadelId = 1_000_000_010_001;
            // Keep this docking fixture clear of the star at the system origin.
            const double citadelY = 150_000_000_000;
            await rig.AddStructureAsync(citadelId, y: citadelY, onlineServices: [Eve.Structures.StructureServiceIds.Medical]);
            await rig.WaitForSimulationConnectionAsync();
            var account = await rig.CreateAccountAsync();

            var selection = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("charUnboundMgr"));
            var inventory = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("invbroker"));
            var dockedCharacter = await rig.CreateCharacterAsync(accountId: account);
            var dockedShipId = await GiveItemAsync(rig, dockedCharacter, 587, rig.Station, ItemFlags.Hangar, singleton: true);
            await SetShipAsync(rig, dockedCharacter, dockedShipId);
            var turretId = await GiveItemAsync(rig, dockedCharacter, 3638, dockedShipId, ItemFlags.HiSlot0, singleton: true);
            var dockedPackets = new ConcurrentQueue<PyValue>();
            var dockedSession = new ClientSession(new RecordingPacketSink(packet => dockedPackets.Enqueue(packet)))
            {
                SessionId = 90_003,
                ClientId = 90_004,
                UserId = account,
            };
            var dockedAttributes = await rig.Space.GetSessionAttributesAsync(dockedSession, dockedCharacter, CancellationToken.None);
            Assert.Equal(new PyInt(rig.Station), dockedAttributes.Single(attribute => attribute.Name == "stationid").Value);
            await CallAsync(selection, "SelectCharacterID", dockedSession, new PyLong(dockedCharacter));
            dockedSession.RunAfterResponse();
            Assert.Equal(dockedShipId, dockedSession.GetInt("shipid"));
            Assert.Equal(rig.Station, dockedSession.GetInt("stationid"));
            var dispatcher = new PacketDispatcher(rig.Registry, () => rig.NowUnixMs);
            async Task<PyValue> DispatchForAsync(ClientSession target, ConcurrentQueue<PyValue> sent, PyValue request)
            {
                var before = sent.Count;
                Assert.True(await dispatcher.DispatchAsync(MarshalCodec.Decode(MarshalCodec.Encode(request)), target));
                var response = Assert.Single(sent.Skip(before), packet =>
                    PacketType(packet) is MachoMessage.CallRsp or MachoMessage.ErrorResponse);
                var macho = Assert.IsType<MachoPacket>(MachoPacket.Decode(response));
                if (macho.Type == MachoMessage.ErrorResponse)
                {
                    var callPacket = Assert.IsType<MachoPacket>(MachoPacket.Decode(request));
                    var call = Assert.IsType<CallRequest>(CallRequest.Decode(callPacket.Payload));
                    var body = Assert.IsType<PyTuple>(macho.Payload).Items;
                    var wrapped = Assert.IsType<PyTuple>(body[2]).Items;
                    var payload = Assert.IsAssignableFrom<PyValue>(Assert.IsType<PySubStream>(wrapped[0]).Decoded);
                    var error = new MachoError(checked((int)Assert.IsType<PyInt>(body[1]).Value), payload);
                    var detail = payload is PyObjectEx { Header: PyTuple { Items: [_, PyTuple args, ..] } }
                        ? string.Join(", ", args.Items.OfType<PyDict>().SelectMany(dict => dict.Entries)
                            .Select(entry => $"{entry.Key}={entry.Value}"))
                        : string.Empty;
                    Assert.Fail($"{callPacket.Service ?? "<bound>"}.{call.Method}: {error.ClassName} {error.UserErrorMessage} {detail}");
                }
                Assert.Equal(MachoMessage.CallRsp, macho.Type);
                var value = Assert.Single(Assert.IsType<PyTuple>(macho.Payload).Items);
                return value is PySubStream stream ? stream.Decoded! : value;
            }

            var dockedOpen = new SessionOpen((ulong)dockedSession.SessionId, (ulong)dockedSession.ClientId, (uint)account, 0, "", "EN", "US");
            Task<PyValue> DispatchDockedAsync(PyValue request) => DispatchForAsync(dockedSession, dockedPackets, request);
            var dockedCallId = 0;
            async Task<string> RebindAsync(string service, PyValue parameters)
            {
                async Task<BoundObjectRegistration> BindAsync() => Assert.Single(BoundObjects.Registrations(
                    await DispatchDockedAsync(Packets.Call(dockedOpen, ++dockedCallId, service, "MachoBindObject", parameters, PyNone.Instance))));

                var first = await BindAsync();
                var second = await BindAsync();
                var release = Packets.ReleaseBoundObject(dockedOpen, first);
                Assert.True(await dispatcher.DispatchAsync(MarshalCodec.Decode(MarshalCodec.Encode(release)), dockedSession));
                Assert.Null(rig.Registry.Lookup(first.Oid, dockedSession));
                Assert.NotNull(rig.Registry.Lookup(second.Oid, dockedSession));
                return second.Oid;
            }

            var planetOid = await RebindAsync("planetMgr", new PyLong(40_486_618));
            var warOid = await RebindAsync("warRegistry", Py.Tuple(new PyLong(dockedSession.GetInt("corpid")!.Value), PyBool.True));

            var hangarList = Py.Tuple(new PyStr("List"), Py.Tuple([]), new PyDict([]));
            var hangarBinding = Assert.IsType<PyTuple>(await CallAsync(inventory, "MachoBindObject", dockedSession,
                Py.Tuple(new PyLong(rig.Station), new PyInt(ItemFlags.Hangar)), hangarList));
            var hangarOid = BoundObjects.ExtractName(hangarBinding.Items[0]);
            Assert.NotNull(hangarOid);
            rig.Registry.RegisterBoundObjectForSession(hangarOid, inventory, dockedSession);
            var shipInventoryOid = BoundObjects.ExtractName(await CallAsync(inventory, "GetInventoryFromId", dockedSession, new PyLong(dockedShipId)));
            Assert.NotNull(shipInventoryOid);
            rig.Registry.RegisterBoundObjectForSession(shipInventoryOid, inventory, dockedSession);
            dockedSession.RunAfterResponse();
            Assert.Equal(dockedShipId, dockedSession.GetInt("shipid"));

            const int systemId = 30000142;
            var shipService = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("ship"));
            var undockPacketsBefore = dockedPackets.Count;
            var undock = Assert.IsType<PyTuple>(await CallAsync(shipService, "MachoBindObject", dockedSession,
                Py.Tuple(new PyLong(rig.Station), new PyInt(15)),
                Py.Tuple(new PyStr("Undock"), Py.Tuple(new PyLong(dockedShipId), PyBool.False), new PyDict([]))));
            Assert.IsType<PySubStruct>(undock.Items[0]);
            Assert.Equal(PyNone.Instance, undock.Items[1]);
            dockedSession.RunAfterResponse();
            Assert.Null(dockedSession.GetInt("stationid"));
            Assert.Equal(systemId, dockedSession.GetInt("solarsystemid"));
            var undockPackets = dockedPackets.Skip(undockPacketsBefore).ToArray();
            Assert.Equal(
                ["OnItemsChanged", "OnMachoObjectDisconnect", "$sessionchange", "OnInvulunOnUndockingUpdated"],
                undockPackets.Select(HostPacketName));
            Assert.Null(rig.Registry.Lookup(hangarOid, dockedSession));
            var resources = Assert.IsType<PyDict>(await DispatchDockedAsync(Packets.BoundCall(
                dockedOpen, ++dockedCallId, planetOid, "GetPlanetResourceInfo", Py.Tuple(), PyNone.Instance)));
            Assert.NotEmpty(resources.Entries);
            Assert.IsType<PyList>(await DispatchDockedAsync(Packets.BoundCall(
                dockedOpen, ++dockedCallId, warOid, "GetNegotiations", Py.Tuple(), PyNone.Instance)));
            var boundShipInventory = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup(shipInventoryOid, dockedSession));
            var slots = Assert.IsType<PyList>(await boundShipInventory.CallAsync(new ServiceCall
            {
                Method = "List",
                Args = [new PyInt(ItemFlags.HiSlot0)],
                Session = dockedSession,
                BoundObjectId = shipInventoryOid,
            }));
            Assert.Single(slots.Items, row => row is PyPackedRow packed && IntegerValue(packed.Values[0]) == turretId);
            var undockedShip = await new PgItemStore(rig.Source, rig.InventorySchema).GetAsync(dockedShipId);
            Assert.NotNull(undockedShip);
            Assert.Equal((systemId, CharacterShips.InSpaceFlag), (undockedShip.LocationId, undockedShip.Flag));
            var undockBindStart = dockedPackets.Count;
            var beyonce = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("beyonce"));
            Assert.NotSame(PyNone.Instance, await CallAsync(beyonce, "GetFormations", dockedSession));
            Assert.Equal(new PyInt(MachoMessage.ProxyNodeId), await CallAsync(beyonce, "MachoResolveObject", dockedSession, new PyInt(systemId)));
            var undockBallparkBind = Assert.IsType<PyTuple>(await CallAsync(beyonce, "MachoBindObject", dockedSession,
                Py.Tuple(new PyInt(systemId), new PyInt(5)), PyNone.Instance));
            Assert.IsType<PySubStruct>(undockBallparkBind.Items[0]);
            Assert.Equal(PyNone.Instance, undockBallparkBind.Items[1]);
            var undockBindPackets = dockedPackets.Skip(undockBindStart).ToArray();
            var undockBindNames = undockBindPackets.Select(NotificationName).ToArray();
            var undockDilation = Array.IndexOf(undockBindNames, "OnSetTimeDilation");
            var undockRebase = Array.IndexOf(undockBindNames, "DoSimClockRebase");
            var undockDestiny = Array.IndexOf(undockBindNames, "DoDestinyUpdate");
            Assert.True(undockDilation >= 0 && undockDilation < undockRebase && undockRebase < undockDestiny,
                $"Undock ballpark clock setup precedes Destiny updates: {string.Join(" | ", undockBindNames)}");
            var undockActions = DestinyActions(undockBindPackets).ToArray();
            Assert.Equal(["SetState"], undockActions.Select(action => action.Name));
            var undockState = Assert.IsType<PyObject>(Assert.Single(undockActions, action => action.Name == "SetState").Arguments.Items[0]);
            Assert.Equal(dockedShipId, IntegerValue(Field(undockState, "ego")));
            var undockStateBuffer = Assert.IsType<PyBuffer>(Field(undockState, "state")).Value.ToArray();
            var undockShipIdBytes = new byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(undockShipIdBytes, dockedShipId);
            Assert.True(undockStateBuffer.AsSpan().IndexOf(undockShipIdBytes) >= 0,
                "The undock SetState contains the ship that just left the station.");

            var character = await rig.CreateCharacterAsync(accountId: account);
            var shipId = await GiveItemAsync(rig, character, 587, systemId, CharacterShips.InSpaceFlag, singleton: true);
            await SetShipAsync(rig, character, shipId);
            var pilot = await rig.Characters.GetAsync(character) ?? throw new InvalidOperationException("Character was not persisted.");
            // Character creation writes this relation; the structure's docking access reads it.
            await using (var connection = await rig.Source.OpenConnectionAsync())
            await using (var membership = new NpgsqlCommand(
                $"INSERT INTO {rig.RelationsSchema}.relations(kind, subject, object, value, attrs, since_ms, until_ms, updated_ms) " +
                "VALUES ($1, $2, $3, 1, '{}'::jsonb, $4, NULL, $4)", connection))
            {
                membership.Parameters.AddWithValue(Eve.Relations.RelationKinds.CorporationMember.Name);
                membership.Parameters.AddWithValue(character);
                membership.Parameters.AddWithValue(pilot.CorporationId);
                membership.Parameters.AddWithValue(rig.NowUnixMs);
                await membership.ExecuteNonQueryAsync();
            }
            var shipType = await new ItemTypeCatalog(new SdeReader(rig.Source)).GetAsync(587)
                ?? throw new InvalidOperationException("The SDE has no type 587.");
            var shipRadius = (await new SdeReader(rig.Source).ReadAsync("types", [587])).Single().Doc
                .GetProperty("radius").GetDouble();
            var citadelRadius = (await new SdeReader(rig.Source).ReadAsync("types", [35832])).Single().Doc
                .GetProperty("radius").GetDouble();
            await new PgSpaceItemStore(rig.Source, rig.SpaceSchema).SaveAsync(new SpaceItem(
                shipId,
                systemId,
                [0, citadelY + citadelRadius + shipRadius + 500, 0],
                [0, 0, 1],
                shipRadius,
                shipType.GroupId,
                0,
                character,
                pilot.CorporationId,
                pilot.AllianceId ?? 0,
                0,
                rig.NowUnixMs + 3_600_000));

            var packets = new ConcurrentQueue<PyValue>();
            var session = new ClientSession(new RecordingPacketSink(packet => packets.Enqueue(packet)))
            {
                SessionId = 90_001,
                ClientId = 90_002,
                UserId = account,
            };
            Assert.Equal(shipId, pilot.ShipId);
            Assert.Equal(systemId, pilot.SolarSystemId);
            var persistedShip = await new PgItemStore(rig.Source, rig.InventorySchema).GetAsync(shipId);
            Assert.NotNull(persistedShip);
            Assert.Equal((systemId, CharacterShips.InSpaceFlag), (persistedShip.LocationId, persistedShip.Flag));
            var savedPose = await new PgSpaceItemStore(rig.Source, rig.SpaceSchema).GetAsync(shipId);
            Assert.NotNull(savedPose);
            Assert.Equal(systemId, savedPose.SolarSystemId);
            Assert.True(savedPose.ExpiresAtMs > rig.NowUnixMs);
            Assert.Equal(3, savedPose.Position.Count);
            Assert.Equal(3, savedPose.Direction.Count);
            var entryAttributes = await rig.Space.GetSessionAttributesAsync(session, character, CancellationToken.None);
            Assert.Equal(new PyInt(systemId), entryAttributes.Single(attribute => attribute.Name == "solarsystemid").Value);
            await CallAsync(selection, "SelectCharacterID", session, new PyLong(character));
            session.RunAfterResponse();
            Assert.Equal(systemId, session.GetInt("solarsystemid"));
            Assert.Null(session.GetInt("stationid"));
            var sessionChangeIndex = Array.FindIndex(packets.ToArray(), packet =>
                PacketType(packet) == MachoMessage.SessionChangeNotification);
            Assert.True(sessionChangeIndex >= 0, "Character selection sends its space session change before ballpark setup.");

            // The active-ship inventory request precedes Michelle's ballpark bind, so it must not emit ballpark bootstrap notifications.
            var inventoryList = Py.Tuple(new PyStr("List"), Py.Tuple([]), new PyDict([]));
            var beforeInventoryCount = packets.Count;
            Assert.True(sessionChangeIndex < beforeInventoryCount,
                "The space session change is sent before the active-ship inventory request can race ballpark binding.");
            var role = GameMasterRoles.Qa;
            session.Set("accountRole", new PyLong(role));
            var open = new SessionOpen((ulong)session.SessionId, (ulong)session.ClientId, (uint)account, (ulong)role, "", "EN", "US");
            Task<PyValue> DispatchAsync(PyValue request) => DispatchForAsync(session, packets, request);

            var inventoryBind = Assert.IsType<PyTuple>(await DispatchAsync(Packets.Call(open, 1, "invbroker",
                "MachoBindObject", Py.Tuple(new PyLong(shipId)), inventoryList)));
            var inventoryOid = BoundObjects.ExtractName(inventoryBind.Items[0]);
            Assert.NotNull(inventoryOid);
            var afterInventory = packets.Skip(beforeInventoryCount).ToArray();
            Assert.DoesNotContain(afterInventory, packet => NotificationName(packet) is "OnSetTimeDilation" or "DoSimClockRebase" or "DoDestinyUpdate");
            Assert.DoesNotContain(DestinyActions(afterInventory), action => action.Name == "AddBalls2");
            var beforeBindCount = packets.Count;
            var entryBeyonce = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("beyonce"));
            Assert.NotSame(PyNone.Instance, await CallAsync(entryBeyonce, "GetFormations", session));
            Assert.Equal(new PyInt(MachoMessage.ProxyNodeId), await CallAsync(entryBeyonce, "MachoResolveObject", session, new PyInt(systemId)));
            var bind = Assert.IsType<PyTuple>(await DispatchAsync(Packets.Call(open, 2, "beyonce",
                "MachoBindObject", new PyInt(systemId), PyNone.Instance)));
            var ballparkOid = BoundObjects.ExtractName(bind.Items[0]);
            Assert.NotNull(ballparkOid);
            var afterBindPackets = packets.Skip(beforeBindCount).ToArray();
            Assert.Contains(DestinyActions(afterBindPackets), action => action.Name == "SetState");
            var afterBindActions = DestinyActions(afterBindPackets).ToArray();
            var setState = Assert.Single(afterBindActions, action => action.Name == "SetState");
            var stateBag = Assert.IsType<PyObject>(Assert.Single(setState.Arguments.Items));
            Assert.Equal(shipId, IntegerValue(Field(stateBag, "ego")));
            var stateBuffer = Assert.IsType<PyBuffer>(Field(stateBag, "state")).Value.ToArray();
            Assert.Equal(0, stateBuffer[0]);
            var shipIdBytes = new byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(shipIdBytes, shipId);
            Assert.True(stateBuffer.AsSpan().IndexOf(shipIdBytes) >= 0, "SetState's full ball state contains the ego ship's Destiny ball.");
            Assert.Contains(Assert.IsType<PyList>(Field(stateBag, "slims")).Items,
                slim => IntegerValue(Field(slim, "itemID")) == shipId);
            Assert.DoesNotContain(afterBindActions, action => action.Name == "AddBalls2");
            var notificationNames = afterBindPackets.Select(NotificationName).ToArray();
            var dilation = Array.IndexOf(notificationNames, "OnSetTimeDilation");
            var rebase = Array.IndexOf(notificationNames, "DoSimClockRebase");
            var firstDestiny = Array.IndexOf(notificationNames, "DoDestinyUpdate");
            Assert.True(dilation >= 0 && dilation < rebase && rebase < firstDestiny,
                $"Clock setup precedes the bound SetState: {string.Join(" | ", notificationNames)}");
            Assert.Equal("SetState", afterBindActions.First().Name);

            var systemInventory = Assert.IsType<PyTuple>(await DispatchAsync(Packets.Call(open, 3, "invbroker",
                "MachoBindObject", Py.Tuple(new PyInt(systemId), new PyInt(5)), inventoryList)));
            var systemInventoryOid = BoundObjects.ExtractName(systemInventory.Items[0]);
            Assert.NotNull(systemInventoryOid);
            await rig.Space.PlaceStructuresAsync!(systemId, CancellationToken.None);
            Assert.IsType<PyNone>(await DispatchAsync(Packets.Call(open, 4, "structureDocking", "Dock",
                new PyLong(citadelId), new PyLong(shipId))));
            await WaitUntilAsync(() => session.GetInt("structureid") == citadelId);
            Assert.IsType<PyList>(await DispatchAsync(Packets.BoundCall(open, 5, systemInventoryOid, "List", Py.Tuple(), PyNone.Instance)));

            var beforeCitadelUndock = packets.Count;
            Assert.IsType<PyNone>(await DispatchAsync(Packets.Call(open, 6, "structureDocking", "Undock",
                new PyLong(citadelId), new PyLong(shipId))));
            Assert.Null(session.GetInt("structureid"));
            Assert.Contains(DestinyActions(packets.Skip(beforeCitadelUndock)), action => action.Name == "SetState");
            var beforeSteering = packets.Count;
            Assert.IsType<PyNone>(await DispatchAsync(Packets.BoundCall(open, 7, ballparkOid, "CmdGotoDirection",
                Py.Tuple(new PyReal(1), new PyReal(0), new PyReal(0)), PyNone.Instance)));
            await WaitUntilAsync(() => DestinyActions(packets.Skip(beforeSteering)).Any(action =>
                action.Name == "GotoDirection" && IntegerValue(action.Arguments.Items[0]) == shipId));

            const int destination = 30002544;
            var beforeMove = packets.Count;
            Assert.Equal("Moved to Pator.", JsSemantics.StringValue(await DispatchAsync(Packets.Call(open, 8,
                "publicQaToolsServer", "SlashCmd", new PyStr("/moveme Pator")))));
            var movePackets = packets.Skip(beforeMove).ToArray();
            var change = Array.FindIndex(movePackets, packet => PacketType(packet) == MachoMessage.SessionChangeNotification);
            var reply = Array.FindIndex(movePackets, packet => PacketType(packet) == MachoMessage.CallRsp);
            Assert.True(change >= 0 && change < reply);
            Assert.Equal(destination, session.GetInt("solarsystemid"));
            Assert.True(rig.Space.IsInPublicSystem(session, destination));
            Assert.Equal(destination, (await new PgItemStore(rig.Source, rig.InventorySchema).GetAsync(shipId))?.LocationId);
            Assert.IsType<PyList>(await DispatchAsync(Packets.BoundCall(open, 9, inventoryOid, "List", Py.Tuple(), PyNone.Instance)));

            var beforeDestinationBind = packets.Count;
            var destinationBind = Assert.IsType<PyTuple>(await DispatchAsync(Packets.Call(open, 10, "beyonce",
                "MachoBindObject", new PyInt(destination), PyNone.Instance)));
            var destinationOid = BoundObjects.ExtractName(destinationBind.Items[0]);
            Assert.NotNull(destinationOid);
            var destinationState = Assert.Single(DestinyActions(packets.Skip(beforeDestinationBind)), action => action.Name == "SetState");
            Assert.Equal(shipId, IntegerValue(Field(Assert.Single(destinationState.Arguments.Items), "ego")));
            var beforeDestinationSteering = packets.Count;
            Assert.IsType<PyNone>(await DispatchAsync(Packets.BoundCall(open, 11, destinationOid, "CmdGotoDirection",
                Py.Tuple(new PyReal(0), new PyReal(1), new PyReal(0)), PyNone.Instance)));
            await WaitUntilAsync(() => DestinyActions(packets.Skip(beforeDestinationSteering)).Any(action =>
                action.Name == "GotoDirection" && IntegerValue(action.Arguments.Items[0]) == shipId));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!condition())
            await Task.Delay(20, timeout.Token);
    }

    private static IEnumerable<(string Name, PyTuple Arguments)> DestinyActions(IEnumerable<PyValue> packets)
    {
        foreach (var packet in packets)
        {
            if (NotificationName(packet) != "DoDestinyUpdate")
                continue;
            var state = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(packet).Args).Items;
            var body = Assert.IsType<PyBuffer>(Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(state[4]).Items[0]).Items[1]);
            var notification = Assert.IsType<PyTuple>(MarshalCodec.Decode(body.Value.ToArray()));
            var args = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(notification.Items[1]).Items[1]);
            var actions = Assert.IsType<PyList>(args.Items[0]);
            foreach (var action in actions.Items)
            {
                var pair = Assert.IsType<PyTuple>(action);
                var payload = Assert.IsType<PyTuple>(pair.Items[1]);
                var name = payload.Items[0] switch
                {
                    PyBytes bytes => System.Text.Encoding.UTF8.GetString(bytes.Value.Span),
                    PyStr text => text.Value,
                    _ => throw new Xunit.Sdk.XunitException($"Unexpected Destiny action name type {payload.Items[0].GetType().Name}."),
                };
                yield return (name, Assert.IsType<PyTuple>(payload.Items[1]));
            }
        }
    }

    private static long IntegerValue(PyValue value) => value switch
    {
        PyInt integer => integer.Value,
        PyLong integer => integer.Value,
        _ => throw new Xunit.Sdk.XunitException($"Expected an integer, got {value.GetType().Name}."),
    };

    private static long? PacketType(PyValue packet) => packet is PyObject { Args: PyTuple state } &&
        state.Items.FirstOrDefault() is PyInt type
        ? type.Value
        : null;

    private static string? HostPacketName(PyValue packet) => PacketType(packet) == MachoMessage.SessionChangeNotification
        ? "$sessionchange"
        : NotificationName(packet);

    private static string? Text(PyValue value) => value switch
    {
        PyStr text => text.Value,
        PyBytes bytes => System.Text.Encoding.UTF8.GetString(bytes.Value.Span),
        _ => null,
    };
}
