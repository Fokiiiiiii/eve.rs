using Eve.Marshal;
using Eve.Npc;
using Eve.Services;
using Eve.Services.Space;

namespace Eve.Services.Space.Tests;

public sealed class DynamicResourceCacheMgrTests
{
    [Fact]
    public async Task Cache_manager_exposes_reference_methods_and_shapes_without_a_backend()
    {
        var service = (IService)new DynamicResourceCacheMgrService();
        string[] methods = ["GetDynamicResourceSettings", "GetDBSMapData", "GetESSAgencyData", "GetESSSystemDetails", "GetESSReserveBankKeys"];
        Assert.All(methods, method => Assert.True(service.HasMethod(method), method));
        Assert.False(service.HasMethod("Unknown"));
        var session = new ClientSession();

        var settings = Assert.IsType<PyDict>(await Call(service, session, "GetDynamicResourceSettings"));
        Assert.Equal(17, settings.Entries.Count);
        Assert.Equal(Py.Number((double)DynamicBountyRules.MinOutput), Value(settings, "minOutput"));
        Assert.Equal(Py.Number((double)DynamicBountyRules.MaxOutput), Value(settings, "maxOutput"));
        Assert.Equal(Py.Number((double)DynamicBountyRules.Equilibrium), Value(settings, "equilibriumValue"));
        Assert.Equal(new PyInt(DynamicBountyRules.TimeIntervalMs / 1000), Value(settings, "timeIntervalSeconds"));
        Assert.Equal(Py.Number((double)EssRules.MainBankShare), Value(settings, "bountiesCut"));
        Assert.Equal(new PyInt(EssRules.AutoPayIntervalMs / 1000), Value(settings, "autopaymentIntervalSeconds"));
        Assert.Equal(new PyInt(EssRules.LinkDurationMs / 1000), Value(settings, "bufferTimeSeconds"));
        Assert.Equal(new PyInt(EssRules.PulseIntervalMs / 1000), Value(settings, "reservePulseIntervalSeconds"));
        Assert.Equal(new PyReal(0.975), Value(settings, "mainBankPayRatio"));
        Assert.Equal(new PyDict([]), await Call(service, session, "GetDBSMapData"));
        Assert.Equal(new PyDict([]), await Call(service, session, "GetESSAgencyData"));
        Assert.Equal(
            new PyDict([
                new(new PyStr("autopaymentWindowState"), new PyInt(0)),
                new(new PyStr("activeLinks"), new PyInt(0)),
                new(new PyStr("totalPulses"), new PyInt(0)),
                new(new PyStr("reserveTimeWindowState"), new PyInt(0)),
                new(new PyStr("reserveTimeChosen"), new PyInt(0)),
            ]),
            await Call(service, session, "GetESSSystemDetails", new PyInt(30000142)));
        Assert.Equal(new PyList([]), await Call(service, session, "GetESSReserveBankKeys", new PyInt(30000142)));
    }

    [Fact]
    public async Task Cache_manager_returns_an_injected_backend_value()
    {
        var value = new PyDict([new(new PyStr("systems"), new PyList([new PyInt(30000142)]))]);
        var service = (IService)new DynamicResourceCacheMgrService((call, _) =>
            ValueTask.FromResult<PyValue?>(call.Method == "GetESSAgencyData" ? value : null));

        Assert.Same(value, await Call(service, new ClientSession(), "GetESSAgencyData"));
    }

    [Fact]
    public async Task Dbs_map_includes_equilibrium_valued_systems_from_its_reader()
    {
        var service = (IService)new DynamicResourceCacheMgrService(listDbsSystems: _ =>
            ValueTask.FromResult<IReadOnlyList<DynamicBountyMapEntry>>(
            [new(30_000_142, 1.5), new(30_000_143, 1.49)]));

        var map = Assert.IsType<PyDict>(await Call(service, new ClientSession(), "GetDBSMapData"));

        Assert.Equal(2, map.Entries.Count);
        Assert.Contains(map.Entries, entry => entry.Key == new PyInt(30_000_142) && entry.Value == new PyReal(1.5));
        Assert.Contains(map.Entries, entry => entry.Key == new PyInt(30_000_143) && entry.Value == new PyReal(1.49));
    }

    [Fact]
    public async Task Reserve_key_lists_only_check_whether_the_system_has_an_ess()
    {
        const int online = 30_000_142, offline = 30_000_143;
        var requested = new List<int>();
        var service = new DynamicResourceCacheMgrService(
            readSystem: (_, _) => throw new InvalidOperationException("full bank state is unnecessary"),
            quadrantOf: _ => "NW",
            isEssOnline: (system, _) =>
            {
                requested.Add(system);
                return Task.FromResult(system == online);
            });

        Assert.Equal(new PyList([new PyInt(57_714), new PyInt(57_715)]),
            await Call(service, new ClientSession(), "GetESSReserveBankKeys", new PyInt(online)));
        Assert.Equal(new PyList([]),
            await Call(service, new ClientSession(), "GetESSReserveBankKeys", new PyInt(offline)));
        Assert.Equal(new[] { online, offline }, requested);
    }

    private static Task<PyValue> Call(IService service, ClientSession session, string method, params PyValue[] args) =>
        service.CallAsync(new ServiceCall { Method = method, Args = args, Session = session }).AsTask();

    private static PyValue Value(PyDict dict, string key) =>
        dict.Entries.Single(entry => entry.Key == new PyStr(key)).Value;
}
