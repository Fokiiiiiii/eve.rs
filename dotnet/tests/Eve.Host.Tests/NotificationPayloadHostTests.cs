using System.Text.Json.Nodes;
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
        var result = await service.CallAsync(new ServiceCall
        {
            Session = new ClientSession { CharacterId = RecipientId },
            Method = "GetAllNotifications",
            Args = [new PyInt(0)],
        });
        var row = Assert.IsType<PyObject>(Assert.Single(Assert.IsType<PyList>(result).Items));
        return Field(row.Args, new PyStr("data"));
    }

    private static PyValue Field(PyValue value, PyValue key) =>
        Assert.Single(Assert.IsType<PyDict>(value).Entries, entry => entry.Key == key).Value;
}
