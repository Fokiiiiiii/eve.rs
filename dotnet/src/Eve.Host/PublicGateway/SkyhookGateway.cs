using Eve.Services;
using Eve.Host.MercenaryDens;
using Eve.Services.Space;

namespace Eve.Host.PublicGateway;

internal sealed class SkyhookGateway(SkyhookService skyhooks, CharacterSessions sessions, long build, Func<long> now, NoticeHub notices, SpaceSessions space)
{
    private const string Api = "eve_public.sovereignty.skyhook.api.";

    public void Register(Dictionary<string, GatewayHandler> handlers)
    {
        Add("Get", Get);
        Add("GetAllLocal", Local);
        Add("GetSolarSystemsWithTheftVulnerableSkyhooks", (_, _, _) => Vulnerable(null));
        Add("GetTheftVulnerableSkyhooksInSolarSystem", (_, payload, _) => Vulnerable(IdOf(payload)));
        Add("GetAllByCorporation", Corporation);
        Add("admin.ModifyReagents", ModifyReagents);
        Add("Activate", (character, payload, token) => SetActive(character, payload, true, token));
        Add("Deactivate", (character, payload, token) => SetActive(character, payload, false, token));

        void Add(string method, Func<long, byte[], CancellationToken, Task<(uint Status, byte[] Payload)>> handle)
        {
            handlers[Api + method + "Request"] = async (request, token) =>
            {
                var response = Api + method + "Response";
                if (request.CharacterId is not { } character || character <= 0)
                    return new GatewayAnswer(400, "no active character", response, []);
                try
                {
                    var (status, payload) = await handle(character, request.Payload, token);
                    return new GatewayAnswer(status, "", response, payload);
                }
                catch (FormatException)
                {
                    return new GatewayAnswer(400, "invalid skyhook request", response, []);
                }
            };
        }
    }

    private async Task<(uint, byte[])> Get(long character, byte[] payload, CancellationToken token)
    {
        if (skyhooks.Get(IdOf(payload)) is not { } hook)
            return (404, []);
        if (SystemOf(character) != hook.SolarSystemId && !await skyhooks.MayExtractAsync(character, hook, token))
            return (403, []);
        return (200, Encode(hook, 5, 5));
    }

    private Task<(uint, byte[])> Local(long character, byte[] payload, CancellationToken token)
    {
        var system = SystemOf(character);
        if (system is not > 0)
            return Task.FromResult<(uint, byte[])>((404, []));
        return Task.FromResult<(uint, byte[])>((200, List(skyhooks.In((int)system.Value), system)));
    }

    private async Task<(uint, byte[])> Corporation(long character, byte[] payload, CancellationToken token)
    {
        var corporation = IdOf(payload);
        if (corporation <= 0 || await skyhooks.CorporationOfAsync(character, token) != corporation)
            return (403, []);
        return (200, List(skyhooks.All.Where(hook => hook.CorporationId == corporation), null));
    }

    // sovereignty/skyhook/client/messenger.py:140-166 and sovereigntyGatewayService.js:1132-1175.
    private async Task<(uint, byte[])> ModifyReagents(long character, byte[] payload, CancellationToken token)
    {
        if (sessions.Of(character) is not { } session || !GameMasterRoles.Has(session, GameMasterRoles.Gml))
            return (403, []);
        if (skyhooks.Get(IdOf(payload)) is not { } hook)
            return (404, []);
        if (skyhooks.ReagentOf(hook) is not { } definition || ReadStock(payload, definition.TypeId, now()) is not { } stock)
            return (400, []);
        return (await skyhooks.SetReagentStockAsync(hook, character, stock, token), []);
    }

    internal static SkyhookReagentStock? ReadStock(ReadOnlyMemory<byte> payload, int type, long nowMs)
    {
        SkyhookReagentStock? stock = null;
        foreach (var entry in SkillPlanWire.Messages(payload, 2))
        {
            var reagent = SkillPlanWire.Message(entry, 6) ?? SkillPlanWire.Message(entry, 1);
            var secured = SkillPlanWire.VarintOf(entry, 2);
            var unsecured = SkillPlanWire.VarintOf(entry, 3);
            if (reagent is null || SkillPlanWire.VarintOf(reagent.Value, 1) != type ||
                secured is < 0 or > uint.MaxValue || unsecured is < 0 or > uint.MaxValue)
                return null;
            var cycle = nowMs;
            if (SkillPlanWire.Message(entry, 5) is { } timestamp)
            {
                var seconds = SkillPlanWire.VarintOf(timestamp, 1);
                var nanos = SkillPlanWire.VarintOf(timestamp, 2);
                if (seconds < 0 || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds() || nanos is < 0 or >= 1_000_000_000)
                    return null;
                cycle = seconds * 1000 + nanos / 1_000_000;
            }
            stock = new SkyhookReagentStock(secured, unsecured, cycle);
        }
        return stock;
    }

    private async Task<(uint, byte[])> SetActive(long character, byte[] payload, bool active, CancellationToken token)
    {
        if (skyhooks.Get(IdOf(payload)) is not { } hook)
            return (404, []);
        // 403 is the answer the client tells the pilot about; a skyhook that is still going online has nothing to switch
        if (!hook.Online || !await skyhooks.MaySetProductionAsync(character, hook, token))
            return (403, []);
        if (await skyhooks.SetProductionAsync(hook.ItemId, active, token))
        {
            var notice = new ProtoWriter();
            notice.Message(1, Id(hook.SolarSystemId));
            notice.Message(2, Id(hook.PlanetId));
            notice.Message(3, Id(hook.ItemId));
            notice.Uint(4, active ? 1UL : 0);
            Send(notices, space, hook.SolarSystemId, "ActivationNotice", notice.ToArray());
        }
        return (200, []);
    }

    private long? SystemOf(long character) => sessions.Of(character) is { } session
        ? session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid")
        : null;

    private static long IdOf(byte[] payload) => SkillPlanWire.Message(payload, 1) is { } id ? SkillPlanWire.VarintOf(id, 1) : 0;

    private byte[] List(IEnumerable<Skyhook> hooks, long? system)
    {
        var writer = new ProtoWriter();
        if (system is { } local)
            writer.Message(1, Id(local));
        foreach (var hook in hooks.OrderBy(hook => hook.ItemId))
            writer.Message(system.HasValue ? 2 : 1, Encode(hook, system.HasValue ? 5 : 1, system.HasValue ? 3 : 1));
        return writer.ToArray();
    }

    internal void PublishSystem(int system)
    {
        var writer = new ProtoWriter();
        foreach (var hook in skyhooks.In(system).OrderBy(hook => hook.ItemId))
            writer.Message(1, Encode(hook, 5, 6, workforceField: 9, versionField: 10));
        writer.Message(2, Id(system));
        Send(notices, space, system, "AllInSolarSystemNotice", writer.ToArray());
    }

    private byte[] Encode(Skyhook hook, int simulationId, int definitionId, int workforceField = 7, int versionField = 8)
    {
        hook = skyhooks.ReagentSnapshot(hook, now());
        var writer = new ProtoWriter();
        writer.Message(1, Id(hook.ItemId));
        writer.Uint(3, hook.Producing ? 1UL : 0);
        if (skyhooks.ReagentOf(hook) is { } definition)
        {
            var stock = hook.ReagentStock ?? new SkyhookReagentStock(0, 0, hook.OnlineAtMs);
            writer.Message(2, Simulation(stock, definition.TypeId, simulationId));
            var config = new ProtoWriter();
            config.Uint(1, (ulong)definition.PerCycle);
            config.Message(2, Id(definition.CycleSeconds));
            config.Uint(3, (ulong)definition.SecuredPercentage);
            config.Uint(4, (ulong)definition.SecuredCapacity);
            config.Uint(5, (ulong)definition.UnsecuredCapacity);
            var reagent = new ProtoWriter();
            reagent.Message(definitionId, Id(definition.TypeId));
            reagent.Message(2, config.ToArray());
            writer.Message(4, reagent.ToArray());
        }
        WriteWindow(writer, hook.Silo, now(), hook.Producing);
        var workforce = new ProtoWriter();
        if (hook.Workforce > 0)
            workforce.Uint(1, (ulong)hook.Workforce);
        else
            workforce.Uint(2, 1);
        writer.Message(workforceField, workforce.ToArray());
        writer.Message(versionField, Id(build));
        return writer.ToArray();
    }

    private Task<(uint, byte[])> Vulnerable(long? system)
    {
        var writer = new ProtoWriter();
        var at = now();
        var hooks = skyhooks.All.Where(hook => hook.Producing && hook.Silo is { } silo && silo.EndMs > at);
        if (system is null)
        {
            foreach (var id in hooks.Select(hook => hook.SolarSystemId).Distinct().Order())
                writer.Message(1, Id(id));
        }
        else
        {
            foreach (var hook in hooks.Where(hook => hook.SolarSystemId == system).OrderBy(hook => hook.ItemId))
            {
                var entry = new ProtoWriter();
                entry.Message(1, Id(hook.ItemId));
                entry.Message(2, Id(hook.PlanetId));
                entry.Message(3, ProtoWriter.Timestamp(hook.Silo!.EndMs));
                entry.Message(4, ProtoWriter.Timestamp(hook.Silo.StartMs));
                writer.Message(1, entry.ToArray());
            }
        }
        return Task.FromResult<(uint, byte[])>((200, writer.ToArray()));
    }

    internal static void WriteWindow(ProtoWriter writer, SkyhookSilo? silo, long at, bool active)
    {
        if (silo is null)
        {
            writer.Uint(6, 1);
            return;
        }
        var window = new ProtoWriter();
        window.Uint(1, active && silo.Open(at) ? 1UL : 0);
        window.Message(2, ProtoWriter.Timestamp(silo.StartMs));
        window.Message(3, ProtoWriter.Timestamp(silo.EndMs));
        writer.Message(5, window.ToArray());
    }

    internal static void PublishWindow(NoticeHub notices, SpaceSessions space, Skyhook hook, string transition)
    {
        var notice = new ProtoWriter();
        notice.Message(1, Id(hook.ItemId));
        if (hook.Silo is { } silo)
        {
            if (transition == "Scheduled")
            {
                notice.Message(2, ProtoWriter.Timestamp(silo.StartMs));
                notice.Message(3, ProtoWriter.Timestamp(silo.EndMs));
            }
            else if (transition == "Started")
                notice.Message(2, ProtoWriter.Timestamp(silo.EndMs));
        }
        Send(notices, space, hook.SolarSystemId, $"TheftVulnerabilityWindow{transition}Notice", notice.ToArray());
    }

    public static void Publish(NoticeHub notices, SpaceSessions space, Skyhook hook, SkyhookReagentDefinition definition)
    {
        if (hook.ReagentStock is not { } stock)
            return;
        var writer = new ProtoWriter();
        writer.Message(1, Id(hook.ItemId));
        writer.Message(2, Id(hook.PlanetId));
        writer.Message(3, Simulation(stock, definition.TypeId, 6));
        Send(notices, space, hook.SolarSystemId, "ReagentSimulationsNotice", writer.ToArray());
    }

    private static void Send(NoticeHub notices, SpaceSessions space, int system, string type, byte[] payload)
    {
        foreach (var session in space.SessionsInSystem(system))
            if (session.CharacterId is { } character)
                notices.Publish(Api + type, payload, character: character);
    }

    private static byte[] Simulation(SkyhookReagentStock stock, int type, int idField)
    {
        var simulation = new ProtoWriter();
        simulation.Uint(1, (ulong)stock.Secured);
        simulation.Uint(2, (ulong)stock.Unsecured);
        simulation.Message(3, ProtoWriter.Timestamp(stock.CycleAtMs));
        var writer = new ProtoWriter();
        writer.Message(idField, Id(type));
        writer.Message(4, simulation.ToArray());
        return writer.ToArray();
    }

    private static byte[] Id(long value) => ProtoWriter.Identifier(value);
}
