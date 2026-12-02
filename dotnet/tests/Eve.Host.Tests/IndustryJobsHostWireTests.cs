using System.Text.Json.Nodes;
using Eve.Host;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Xunit;

namespace Eve.Host.Tests;

public sealed class IndustryJobsHostWireTests
{
    private sealed class Capture : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    private sealed class JobOperations(JsonObject table) : IIndustryJobOperations
    {
        public IndustryJobInstallRequest? LastInstallRequest { get; private set; }
        public IndustryJobUserErrorException? InstallError { get; init; }

        public ValueTask<long> InstallJobAsync(IndustryJobInstallRequest request, CancellationToken cancellationToken)
        {
            LastInstallRequest = request;
            if (InstallError is not null)
                throw InstallError;
            table["jobs"]!["42004"] = Job(42004);
            return ValueTask.FromResult(42004L);
        }

        public ValueTask CompleteJobAsync(IndustryJobAction request, CancellationToken cancellationToken)
        {
            SetStatus(request.JobId, 100);
            return ValueTask.CompletedTask;
        }

        public ValueTask CompleteManyJobsAsync(IndustryJobBatch request, CancellationToken cancellationToken)
        {
            foreach (var job in request.Jobs) SetStatus(job.JobId, 100);
            return ValueTask.CompletedTask;
        }

        public ValueTask CancelJobAsync(IndustryJobAction request, CancellationToken cancellationToken)
        {
            SetStatus(request.JobId, 101);
            return ValueTask.CompletedTask;
        }

        private void SetStatus(long jobId, int status) =>
            table["jobs"]![jobId.ToString(System.Globalization.CultureInfo.InvariantCulture)]!["status"] = status;
    }

    private const long Now = 133000000000000000;
    private const long Start = 134000000000000001;
    private const long End = 134000000000000999;

    private static JsonObject Job(int id, int status = 1) => new()
    {
        ["activityID"] = 1, ["jobID"] = id, ["blueprintID"] = 10,
        ["blueprintTypeID"] = 681, ["blueprintCopy"] = false,
        ["blueprintLocationID"] = 20, ["blueprintLocationFlagID"] = 4,
        ["blueprintInventoryFlagID"] = 4, ["facilityID"] = 20,
        ["ownerID"] = 1001, ["status"] = status, ["installerID"] = 1001,
        ["completedCharacterID"] = 0, ["solarSystemID"] = 30, ["stationID"] = 20,
        ["startDate"] = Start, ["endDate"] = End, ["pauseDate"] = null,
        ["runs"] = 1, ["licensedRuns"] = 0, ["successfulRuns"] = 0,
        ["cost"] = 123456, ["timeInSeconds"] = 60, ["probability"] = 1,
        ["productTypeID"] = 34, ["optionalTypeID"] = 0, ["optionalTypeID2"] = 0,
        ["outputLocationID"] = 20, ["outputFlagID"] = 4,
    };

    private static JsonObject Table() => new()
    {
        ["jobs"] = new JsonObject
        {
            ["42001"] = Job(42001),
            ["42002"] = Job(42002),
            ["42003"] = Job(42003),
        },
    };

    private static PyValue ClientCallPacket(int callId, string method, PyValue[] args)
    {
        var source = new MachoAddress(AddressKind.Client, CallId: new PyInt(callId), ClientId: new PyInt(1));
        var destination = new MachoAddress(AddressKind.Node, Service: "industryManager",
            CallId: new PyInt(callId), NodeId: new PyInt(MachoMessage.ProxyNodeId));
        var kwargs = new PyDict([new KeyValuePair<PyValue, PyValue>(new PyStr("machoVersion"), new PyInt(1))]);
        var body = new PyTuple([PyNone.Instance, new PyStr(method), new PyTuple(args), kwargs]);
        var payload = new PyTuple([new PyTuple([PyBool.True, new PySubStream(body)])]);
        return new PyObject(
            new PyStr("carbon.common.script.net.machoNetPacket.CallReq"),
            new PyTuple([
                new PyInt(MachoMessage.CallReq), source.Encode(), destination.Encode(),
                new PyInt(7), payload, new PyDict([]),
                PyNone.Instance, PyNone.Instance, PyNone.Instance, PyNone.Instance,
                PyNone.Instance, PyNone.Instance, PyNone.Instance, PyNone.Instance,
            ]));
    }

    private static PyValue Result(PyValue response)
    {
        var packet = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(response).Args).Items;
        Assert.Equal(MachoMessage.CallRsp, Assert.IsType<PyInt>(packet[0]).Value);
        return Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(packet[4]).Items[0]).Decoded!;
    }

    private static PyValue Field(PyValue row, string name)
    {
        var fields = Assert.IsType<PyDict>(Assert.IsType<PyObject>(row).Args);
        return fields.Entries.Single(entry => Assert.IsType<PyStr>(entry.Key).Value == name).Value;
    }

    // Calls 277, 283 and 260 from the client capture. Character, corporation and item IDs are synthetic.
    internal const int FixtureCharacter = 1001;
    private const int FixtureCorporation = 1002;
    internal const int ManufacturingBlueprint = 42011;
    private const int ResearchBlueprint = 42012;

    internal static PyDict CapturedJob(int activity, int cost, double time)
    {
        var manufacturing = activity == 1;
        var facility = manufacturing ? 60015249 : 60000988;
        var system = manufacturing ? 30100032 : 30001401;
        PyObjectEx Location() => new(ObjectExKind.Ex2, Py.Tuple(
            Py.Tuple(new PyToken("industry.job.Location")),
            Py.Dict(
                ("itemID", new PyInt(facility)),
                ("typeID", new PyInt(manufacturing ? 92885 : 1529)),
                ("flagID", new PyInt(4)),
                ("canTake", PyBool.True),
                ("ownerID", new PyInt(FixtureCharacter)),
                ("solarSystemID", new PyInt(system)),
                ("canView", PyBool.True))), [], []);

        return Py.Dict(
            ("productTypeID", PyNone.Instance),
            ("outputLocation", manufacturing ? PyNone.Instance : Location()),
            ("facilityID", new PyInt(facility)),
            ("corporationID", new PyInt(FixtureCorporation)),
            ("runs", new PyInt(1)),
            ("tax", new PyInt(0)),
            ("account", Py.Tuple(new PyInt(FixtureCharacter), new PyInt(1000))),
            ("materials", manufacturing
                ? new PyDict([new(new PyInt(34), new PyInt(204)), new(new PyInt(35), new PyInt(17)), new(new PyInt(38), new PyInt(1))])
                : new PyDict([])),
            ("activityID", new PyInt(activity)),
            ("cost", new PyInt(cost)),
            ("blueprintTypeID", new PyInt(1137)),
            ("time", new PyReal(time)),
            ("blueprintID", new PyInt(manufacturing ? ManufacturingBlueprint : ResearchBlueprint)),
            ("solarSystemID", new PyInt(system)),
            ("inputLocation", Location()),
            ("characterID", new PyInt(FixtureCharacter)),
            ("licensedRuns", new PyInt(600)));
    }

    [Theory]
    [InlineData(4, 2, 67.0)]
    [InlineData(5, 991, 91800.0)]
    public async Task Captured_install_jobs_decode_both_client_hangar_locations(int activity, int cost, double time)
    {
        var operations = new JobOperations(Table());
        var (dispatcher, capture, session) = CapturedInstallDispatcher(operations);
        var packet = ClientCallPacket(1, "InstallJob", [CapturedJob(activity, cost, time)]);

        Assert.True(await dispatcher.DispatchAsync(MarshalCodec.Decode(MarshalCodec.Encode(packet)), session));
        Assert.Equal(new PyInt(42004), Result(Assert.Single(capture.Packets)));
        var job = Assert.IsType<IndustryJobInstallRequest>(operations.LastInstallRequest).Job;
        var hangar = new IndustryJobLocation(60000988, 4, OwnerId: FixtureCharacter);
        Assert.Equal(hangar, job.InputLocation);
        Assert.Equal(hangar, job.OutputLocation);
        Assert.Equal(new IndustryJobWallet(FixtureCharacter, 1000), job.Wallet);
        Assert.Equal(activity, job.ActivityId);
        Assert.Equal(1, job.Runs);
        Assert.Equal(600, job.LicensedRuns);
        Assert.Null(job.ProductTypeId);
    }

    [Fact]
    public async Task Captured_copy_request_returns_a_client_enum_for_an_invalid_licensed_run_count()
    {
        var operations = new JobOperations(Table())
        {
            InstallError = new IndustryJobUserErrorException(IndustryJobValidationCode.InvalidLicensedRuns, new PyInt(600)),
        };
        var (dispatcher, capture, session) = CapturedInstallDispatcher(operations);
        var packet = ClientCallPacket(1, "InstallJob", [CapturedJob(5, 991, 91800.0)]);

        Assert.True(await dispatcher.DispatchAsync(MarshalCodec.Decode(MarshalCodec.Encode(packet)), session));
        var reply = MarshalCodec.Decode(MarshalCodec.Encode(Assert.Single(capture.Packets)));
        var response = Assert.IsType<MachoPacket>(MachoPacket.Decode(reply));
        Assert.Equal(MachoMessage.ErrorResponse, response.Type);
        var payload = Assert.IsType<PyTuple>(response.Payload);
        Assert.Equal(new PyInt(MachoErrorType.WrappedException), payload.Items[1]);
        var exceptions = Assert.IsType<PyTuple>(payload.Items[2]);
        var wrapped = Assert.IsType<PyObjectEx>(Assert.IsType<PySubStream>(Assert.Single(exceptions.Items)).Decoded);
        var header = Assert.IsType<PyTuple>(wrapped.Header);
        Assert.Equal(new PyToken("eveexceptions.UserError"), header.Items[0]);
        var errorArgs = Assert.IsType<PyTuple>(header.Items[1]);
        Assert.Equal("IndustryValidationError", JsSemantics.StringValue(errorArgs.Items[0]));
        var details = Assert.IsType<PyDict>(errorArgs.Items[1]);
        var field = Assert.Single(details.Entries);
        Assert.Equal("errors", JsSemantics.StringValue(field.Key));
        var errors = Assert.IsType<PyList>(field.Value);
        Assert.Equal(Py.Tuple(MachoErrors.WrappedObject("industry.const.Error", [new PyInt(5)]), Py.Tuple(new PyInt(600))),
            Assert.Single(errors.Items));
    }

    private static (PacketDispatcher Dispatcher, Capture Capture, ClientSession Session) CapturedInstallDispatcher(JobOperations operations)
    {
        var registry = new ServiceRegistry();
        registry.Register(new IndustryJobsService((_, _) => ValueTask.FromResult<JsonObject?>(null), operations, () => Now));
        var capture = new Capture();
        var session = new ClientSession(capture) { SessionId = 42, UserId = 7, CharacterId = FixtureCharacter };
        session.Set("charid", new PyInt(FixtureCharacter));
        session.Set("corpid", new PyInt(FixtureCorporation));
        return (new PacketDispatcher(registry, () => Now), capture, session);
    }

    [Fact]
    public async Task Registered_industry_manager_routes_keep_client_shapes_and_accept_transport_kwargs()
    {
        var table = Table();
        var operations = new JobOperations(table);
        var service = new IndustryJobsService(
            (_, _) => ValueTask.FromResult<JsonObject?>(table),
            operations,
            () => Now);
        var registry = new ServiceRegistry();
        registry.Register(service);
        Assert.Same(service, registry.Lookup("industryManager"));
        Assert.False(service.HasMethod("get"));

        var capture = new Capture();
        var session = new ClientSession(capture)
        {
            SessionId = 42,
            UserId = 7,
            CharacterId = 1001,
        };
        session.Set("charid", new PyLong(1001));
        var dispatcher = new PacketDispatcher(registry, () => Now);
        var callId = 1;

        async Task<PyValue> Call(string method, params PyValue[] args)
        {
            capture.Packets.Clear();
            Assert.True(await dispatcher.DispatchAsync(ClientCallPacket(callId++, method, args), session));
            return Result(Assert.Single(capture.Packets));
        }

        var job = await Call("GetJob", new PyInt(42001));
        Assert.Equal(new PyInt(42001), Field(job, "jobID"));
        Assert.Equal(new PyInt(1), Field(job, "status"));

        var ownerJobs = Assert.IsType<PyList>(await Call("GetJobsByOwner", new PyInt(1001), PyBool.False));
        Assert.Equal([42001L, 42002L, 42003L], ownerJobs.Items.Select(row => Assert.IsType<PyInt>(Field(row, "jobID")).Value));

        var counts = Assert.IsType<PyDict>(await Call("GetJobCounts", new PyInt(1001)));
        Assert.Equal([1, 3, 4, 5, 8, 9], counts.Entries.Select(entry => Assert.IsType<PyInt>(entry.Key).Value));

        var install = Py.KeyVal(
            ("activityID", new PyInt(1)), ("blueprintID", new PyInt(11)),
            ("blueprintTypeID", new PyInt(681)), ("facilityID", new PyInt(20)),
            ("solarSystemID", new PyInt(30)), ("runs", new PyInt(1)));
        Assert.Equal(new PyInt(42004), await Call("InstallJob", install));

        var inputLocation = MachoErrors.WrappedObject("industry.job.Location", [],
        [
            new KeyValuePair<PyValue, PyValue>(new PyStr("itemID"), new PyLong(88)),
            new KeyValuePair<PyValue, PyValue>(new PyStr("flagID"), new PyInt(116)),
        ]);
        var outputLocation = new PyObject(new PyStr("industry.job.Location"), new PyDict([
            new KeyValuePair<PyValue, PyValue>(new PyStr("itemID"), new PyLong(89)),
            new KeyValuePair<PyValue, PyValue>(new PyStr("flagID"), new PyInt(117)),
        ]));
        Assert.Equal(new PyInt(42004), await Call("InstallJob", Py.KeyVal(
            ("activityID", new PyInt(1)), ("blueprintID", new PyInt(11)),
            ("blueprintTypeID", new PyInt(681)), ("facilityID", new PyInt(20)),
            ("solarSystemID", new PyInt(30)), ("runs", new PyInt(1)),
            ("inputLocation", inputLocation), ("outputLocation", outputLocation))));
        Assert.Equal(new IndustryJobLocation(88, 116), operations.LastInstallRequest!.Job.InputLocation);
        Assert.Equal(new IndustryJobLocation(89, 117), operations.LastInstallRequest.Job.OutputLocation);

        var dictionaryLocation = new PyDict([
            new KeyValuePair<PyValue, PyValue>(new PyStr("itemID"), new PyLong(98)),
            new KeyValuePair<PyValue, PyValue>(new PyStr("flagID"), new PyInt(118)),
        ]);
        Assert.Equal(new PyInt(42004), await Call("InstallJob", Py.KeyVal(
            ("activityID", new PyInt(1)), ("blueprintID", new PyInt(11)),
            ("blueprintTypeID", new PyInt(681)), ("facilityID", new PyInt(20)),
            ("solarSystemID", new PyInt(30)), ("runs", new PyInt(1)),
            ("inputLocation", dictionaryLocation), ("outputLocation", dictionaryLocation))));
        Assert.Equal(new IndustryJobLocation(98, 118), operations.LastInstallRequest!.Job.InputLocation);
        Assert.Equal(new IndustryJobLocation(98, 118), operations.LastInstallRequest.Job.OutputLocation);

        Assert.IsType<PyNone>(await Call("CompleteJob", new PyInt(42004), new PyInt(30)));
        Assert.Equal(new PyInt(100), Field(await Call("GetJob", new PyInt(42004)), "status"));

        Assert.IsType<PyNone>(await Call("CompleteManyJobs", new PyList([
            new PyTuple([new PyInt(42001), new PyInt(30)]),
        ])));
        Assert.Equal(new PyInt(100), Field(await Call("GetJob", new PyInt(42001)), "status"));

        Assert.IsType<PyNone>(await Call("CancelJob", new PyInt(42002), new PyInt(30)));
        Assert.Equal(new PyInt(101), Field(await Call("GetJob", new PyInt(42002)), "status"));

    }
}
