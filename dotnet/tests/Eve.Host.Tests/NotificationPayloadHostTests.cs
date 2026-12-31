using System.Text.Json.Nodes;
using Eve.Host.Persistence.Structures;
using Eve.Macho;
using Eve.Structures;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Xunit;

namespace Eve.Host.Tests;

public sealed class NotificationPayloadHostTests
{
    private const long RecipientId = 90_000_001;
    private const long SenderId = 3_009_400;
    private const long ClockMs = 1_700_000_000_000;
    private const long FileTime = 133_444_736_000_000_009;

    [Fact]
    public async Task Locator_result_uses_numeric_group_keys_in_live_and_reloaded_notifications()
    {
        var data = new JsonObject
        {
            ["characterID"] = RecipientId + 1,
            ["messageIndex"] = 0,
            ["agentLocation"] = new JsonObject { ["5"] = 30_000_001, ["15"] = 60_000_001 },
            ["targetLocation"] = new JsonObject { ["3"] = 10_000_002, ["4"] = 20_000_002, ["5"] = 30_000_002 },
        };
        var box = new JsonObject { ["byID"] = new JsonObject() };
        var table = new JsonObject { ["boxes"] = new JsonObject { ["90000001"] = box } };
        var sent = new List<PyValue[]>();
        var adapter = new PersistenceMailSendHostAdapter(
            _ => table,
            (_, path, record) =>
            {
                Assert.Equal("/boxes/90000001/byID/1", path);
                box["byID"]!["1"] = record!.DeepClone();
                return new Eve.GameStore.WriteResult(true, null);
            },
            (_, _) => Task.FromResult(1),
            (_, _) => Task.FromResult(table),
            (_, _, _) => throw new InvalidOperationException(),
            () => ClockMs,
            (recipient, args) =>
            {
                Assert.Equal(RecipientId, recipient);
                Assert.NotNull(box["byID"]!["1"]);
                sent.Add(args);
            },
            _ => Task.FromResult(1L));

        await adapter.WriteLocateNotificationAsync(RecipientId, SenderId, data, "locator-result", default);
        await adapter.WriteLocateNotificationAsync(RecipientId, SenderId, data, "locator-result", default);

        var packet = Assert.Single(sent);
        Assert.Equal(new PyInt(69), packet[1]);
        Assert.Equal(new PyLong(Py.FileTimeFromUnixMs(ClockMs)), packet[3]);
        AssertLocations(packet[4]);
        AssertLocations(await ReadDataAsync(box));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(90_000_123)]
    public async Task Final_blow_structure_notices_use_none_for_the_victim_character(int? victimId)
    {
        var data = new JsonObject
        {
            ["killMailID"] = 81,
            ["killMailHash"] = "test-report",
            ["victimShipTypeID"] = 35_832,
            ["victimID"] = JsonValue.Create(victimId),
        };
        PyValue expected = victimId is > 0 ? new PyInt(victimId.Value) : PyNone.Instance;

        Assert.Equal(expected, Field(NotificationMgrService.ToWireData(141, data), new PyStr("victimID")));
        Assert.Equal(expected, Field(await ReadDataAsync(Box(141, data)), new PyStr("victimID")));
    }

    [Theory]
    [InlineData(202)]
    [InlineData(204)]
    [InlineData(205)]
    [InlineData(206)]
    public async Task Moon_notification_uses_numeric_ore_type_keys(int typeId)
    {
        var data = new JsonObject
        {
            ["oreVolumeByType"] = new JsonObject { ["45492"] = 123.5, ["45493"] = 25 },
        };

        AssertOre(NotificationMgrService.ToWireData(typeId, data));
        AssertOre(await ReadDataAsync(Box(typeId, data)));

        static void AssertOre(PyValue value)
        {
            var ore = Field(value, new PyStr("oreVolumeByType"));
            Assert.Equal(new PyReal(123.5), Field(ore, new PyInt(45492)));
            Assert.Equal(new PyInt(25), Field(ore, new PyInt(45493)));
        }
    }

    [Theory]
    [InlineData(9, "dueDateTime")]
    [InlineData(10, "dueDate")]
    [InlineData(13, "paidDateTime")]
    [InlineData(12, "paidDateTime")]
    [InlineData(99, "startTime")]
    [InlineData(100, "startTime")]
    [InlineData(101, "startTime")]
    [InlineData(127, "time")]
    [InlineData(223, "timeDeclared")]
    public async Task Notification_timestamps_keep_exact_filetime_ticks(int typeId, string key)
    {
        var data = new JsonObject
        {
            [key] = new JsonObject { ["type"] = "long", ["value"] = "133444736000000009" },
        };
        var expected = new PyLong(FileTime);

        Assert.Equal(expected, Field(NotificationMgrService.ToWireData(typeId, data), new PyStr(key)));
        Assert.Equal(expected, Field(await ReadDataAsync(Box(typeId, data)), new PyStr(key)));
    }

    [Theory]
    [InlineData(9)]
    [InlineData(12)]
    public async Task Saved_character_bills_expose_the_due_date_required_by_the_client(int typeId)
    {
        var data = new JsonObject
        {
            ["dueDateTime"] = new JsonObject { ["type"] = "long", ["value"] = "133444736000000009" },
        };

        var wire = await ReadDataAsync(Box(typeId, data));

        Assert.Equal(new PyLong(FileTime), Field(wire, new PyStr("dueDate")));
        Assert.Equal(new PyLong(FileTime), Field(wire, new PyStr("dueDateTime")));
    }

    [Theory]
    [InlineData(false, 27)]
    [InlineData(true, 26)]
    public async Task Office_rent_identifies_the_rental_and_both_owners_on_the_wire(bool atStructure, int externalType)
    {
        var bill = new Eve.Corporations.CorporationOfficeRentBill(71, 81, RecipientId, 60_000_001,
            12345.67m, ClockMs, ClockMs + 123, 0, CreditorId: SenderId);
        var data = StructureOfficeRentDue.BillData(bill, SenderId, atStructure);
        var wire = await ReadDataAsync(Box(10, data));

        Assert.Equal(new PyInt(2), Field(wire, new PyStr("billTypeID")));
        Assert.Equal(new PyInt(SenderId), Field(wire, new PyStr("creditorID")));
        Assert.Equal(new PyInt(RecipientId), Field(wire, new PyStr("debtorID")));
        Assert.Equal(new PyInt(externalType), Field(wire, new PyStr("externalID")));
        Assert.Equal(new PyLong(Py.FileTimeFromUnixMs(ClockMs)), Field(wire, new PyStr("currentDate")));
        Assert.Equal(new PyInt(bill.StationId), Field(wire, new PyStr("externalID2")));
        Assert.Equal(new PyReal(12345.67), Field(wire, new PyStr("amount")));
        Assert.Equal(new PyLong(Py.FileTimeFromUnixMs(bill.DueAtMs)), Field(wire, new PyStr("dueDate")));
    }

    [Theory]
    [InlineData(0, "", 16)]
    [InlineData(2, "", 128)]
    [InlineData(3, "", 129)]
    [InlineData(4, "", 17)]
    [InlineData(4, "Response", 142)]
    [InlineData(6, "", 18)]
    [InlineData(7, "", 130)]
    [InlineData(8, "", 139)]
    [InlineData(1, "", 0)]
    [InlineData(5, "", 0)]
    public void Application_notices_distinguish_the_actor_and_custom_rejections(int status, string response, int type)
    {
        var application = new Eve.Corporations.Application(1, SenderId, RecipientId, "", status, ClockMs, ClockMs, response, false);
        Assert.Equal(type, CorporationInboxNotifications.ApplicationType(application));
    }

    [Theory]
    [InlineData(StructureState.AnchorVulnerable, StructureState.Anchoring, 182)]
    [InlineData(StructureState.OnliningVulnerable, StructureState.ShieldVulnerable, 185)]
    [InlineData(StructureState.ShieldVulnerable, StructureState.ArmorReinforce, 186)]
    [InlineData(StructureState.ShieldVulnerable, StructureState.HullReinforce, 186)]
    [InlineData(StructureState.ArmorVulnerable, StructureState.HullReinforce, 187)]
    public async Task Structure_transition_uses_vulnerability_durations_and_absolute_deadlines(int previous, int state, int type)
    {
        var change = new StructureStateChanged(71, 30_000_001, state, UpkeepState.FullPower,
            new StructureTimerInfo(ClockMs, ClockMs + 1234, 0), false, null, previous, UpkeepState.FullPower,
            OwnerCorporationId: SenderId, TypeId: 35832);
        Assert.Equal(type, Assert.Single(StructureLifecycleNotifications.Types(change)));
        Assert.Empty(StructureLifecycleNotifications.Types(change with { PreviousState = state }));
        var data = await ReadDataAsync(Box(type, StructureLifecycleNotifications.StateData(change, type, ClockMs)));
        Assert.Equal(new PyInt(71), Field(data, new PyStr("structureID")));
        if (type == 185) return;
        Assert.Equal(new PyLong(1234 * TimeSpan.TicksPerMillisecond), Field(data, new PyStr("timeLeft")));
        var minutes = state == StructureState.HullReinforce ? 30 : 15;
        Assert.Equal(new PyLong(minutes * TimeSpan.TicksPerMinute), Field(data, new PyStr("vulnerableTime")));
        if (type is 186 or 187)
            Assert.Equal(new PyLong(Py.FileTimeFromUnixMs(ClockMs + 1234)), Field(data, new PyStr("timestamp")));
    }

    [Fact]
    public void Unanchoring_power_changes_and_removal_only_notify_on_their_own_edges()
    {
        var change = new StructureStateChanged(71, 30_000_001, StructureState.ShieldVulnerable, UpkeepState.FullPower,
            new StructureTimerInfo(0, 0, 0), false, null, StructureState.ShieldVulnerable, UpkeepState.FullPower);
        var started = change with { UnanchorEndsMs = ClockMs + 5000 };
        Assert.Equal(183, Assert.Single(StructureLifecycleNotifications.Types(started)));
        Assert.Empty(StructureLifecycleNotifications.Types(started with { PreviousUnanchorEndsMs = started.UnanchorEndsMs }));
        Assert.Equal(207, Assert.Single(StructureLifecycleNotifications.Types(change with { Upkeep = UpkeepState.LowPower })));
        Assert.Equal(208, Assert.Single(StructureLifecycleNotifications.Types(change with { PreviousUpkeep = UpkeepState.LowPower })));
        Assert.Equal(188, Assert.Single(StructureLifecycleNotifications.Types(change with { Removal = "destroyed" })));
        Assert.Empty(StructureLifecycleNotifications.Types(change with { Removal = "unanchored" }));
    }

    [Fact]
    public void Claim_loss_uses_the_previous_owners_even_when_the_new_owner_has_another_hub()
    {
        var old = new JsonObject { ["allianceID"] = 91, ["corporationID"] = 81, ["infrastructureHubID"] = 71 };
        var before = new JsonObject { ["systems"] = new JsonObject { ["30000001"] = old } };
        var after = before.DeepClone().AsObject();
        after["systems"]!["30000001"]!["infrastructureHubID"] = 72;
        Assert.Empty(WarSovereigntyEvents.LostClaims(before, after));
        after["systems"]!["30000001"]!["allianceID"] = 92;
        after["systems"]!["30000001"]!["corporationID"] = 82;
        Assert.Equal(new WarSovereigntyEvents.ClaimLost(30_000_001, 81, 91), Assert.Single(WarSovereigntyEvents.LostClaims(before, after)));
    }

    [Fact]
    public async Task Previously_saved_lease_expiration_is_in_the_bills_group()
    {
        var box = Box(50, new JsonObject { ["stationID"] = 60_000_001 });
        box["byID"]!["1"]!["groupID"] = 3;
        var service = new NotificationMgrService((_, _) => ValueTask.FromResult<JsonObject?>(box), () => ClockMs);
        var session = new ClientSession { CharacterId = RecipientId };

        var bills = await ReadGroup(2);
        var notification = Assert.IsType<PyObject>(Assert.Single(bills.Items));
        Assert.Equal(new PyInt(50), Field(notification.Args, new PyStr("typeID")));
        Assert.Empty((await ReadGroup(3)).Items);

        async Task<PyList> ReadGroup(int groupId) =>
            Assert.IsType<PyList>(await service.CallAsync(new ServiceCall
            {
                Method = "GetByGroupID",
                Session = session,
                Args = [new PyInt(groupId)],
            }));
    }

    private static void AssertLocations(PyValue data)
    {
        var agent = Field(data, new PyStr("agentLocation"));
        var target = Field(data, new PyStr("targetLocation"));

        Assert.Equal(new PyInt(30_000_001), Field(agent, new PyInt(5)));
        Assert.Equal(new PyInt(60_000_001), Field(agent, new PyInt(15)));
        Assert.Equal(new PyInt(10_000_002), Field(target, new PyInt(3)));
        Assert.Equal(new PyInt(20_000_002), Field(target, new PyInt(4)));
        Assert.Equal(new PyInt(30_000_002), Field(target, new PyInt(5)));
        Assert.DoesNotContain(Assert.IsType<PyDict>(target).Entries, entry => entry.Key == new PyInt(15));
    }

    private static JsonObject Box(int typeId, JsonObject data) => new()
    {
        ["byID"] = new JsonObject
        {
            ["1"] = new JsonObject
            {
                ["typeID"] = typeId,
                ["data"] = data.DeepClone(),
            },
        },
    };

    private static async Task<PyValue> ReadDataAsync(JsonObject box)
    {
        var persisted = JsonNode.Parse(box.ToJsonString())!.AsObject();
        var service = new NotificationMgrService((_, _) => ValueTask.FromResult<JsonObject?>(persisted), () => ClockMs);
        var registry = new ServiceRegistry();
        registry.Register(service);
        var capture = new PacketCapture();
        var session = new ClientSession(capture) { SessionId = 101, ClientId = 102, UserId = 103, CharacterId = RecipientId };
        var open = new SessionOpen(101, 102, 103, 0, "127.0.0.1", "EN", "GB");
        var request = Packets.CallWithKwargs(open, 1, "notificationMgr", "GetAllNotifications",
            Py.Tuple(new PyInt(0)), Py.Dict(("machoVersion", new PyInt(1))));
        var dispatcher = new PacketDispatcher(registry);
        Assert.True(await dispatcher.DispatchAsync(MarshalCodec.Decode(MarshalCodec.Encode(request)), session));

        var reply = MarshalCodec.Decode(MarshalCodec.Encode(Assert.Single(capture.Sent)));
        var packet = Assert.IsType<MachoPacket>(MachoPacket.Decode(reply));
        Assert.Equal(MachoMessage.CallRsp, packet.Type);
        var payload = Assert.IsType<PyTuple>(packet.Payload);
        var result = Assert.IsType<PySubStream>(Assert.Single(payload.Items)).Decoded;
        var row = Assert.IsType<PyObject>(Assert.Single(Assert.IsType<PyList>(result).Items));
        return Field(row.Args, new PyStr("data"));
    }

    private static PyValue Field(PyValue value, PyValue key) =>
        Assert.Single(Assert.IsType<PyDict>(value).Entries, entry => entry.Key == key ||
            entry.Key is PyBytes bytes && key is PyStr text &&
            bytes.Value.Span.SequenceEqual(System.Text.Encoding.UTF8.GetBytes(text.Value))).Value;

    private sealed class PacketCapture : IPacketSink
    {
        public List<PyValue> Sent { get; } = [];
        public void Send(PyValue packet) => Sent.Add(packet);
    }
}
