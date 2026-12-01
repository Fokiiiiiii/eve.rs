using Eve.Services.Core;

namespace Eve.Host.PublicGateway;

internal enum SovHubAction { ReadUpgrades, Configure, ReadFuel, AddFuel, ReadResources }

internal sealed record SovHubCommand(SovHubAction Action, long CharacterId, long HubId,
    long[] NewItems, SovHubUpgradeState[] Configuration, long FuelItemId, uint FuelAmount);

internal sealed record SovHubUpgradeDefinition(int TypeId, ulong Power, ulong Workforce, int FuelTypeId,
    uint HourlyFuel, uint StartupFuel, string ExclusiveGroup, ulong ProducedPower, ulong ProducedWorkforce);

internal sealed record SovHubUpgradeView(SovHubUpgradeDefinition Definition, int PowerState);

internal sealed record SovHubView(long HubId, long SystemId, long CorporationId, long AllianceId,
    IReadOnlyList<SovHubUpgradeView> Upgrades, long UpgradesUpdatedMs, IReadOnlyDictionary<int, uint> Fuel, long FuelUpdatedMs,
    ulong LocalPower, ulong LocalWorkforce, ulong TotalPower, ulong TotalWorkforce, ulong AllocatedPower, ulong AllocatedWorkforce);

internal sealed record SovHubResult(uint Status, string Error = "", SovHubView? State = null);

internal sealed class SovHubGateway(
    IReadOnlyDictionary<int, SovHubUpgradeDefinition> definitions,
    Func<SovHubCommand, CancellationToken, Task<SovHubResult>> execute)
{
    private const string Prefix = "eve_public.sovereignty.hub.";
    private const string UpgradeApi = Prefix + "upgrade.api.";
    private const string FuelApi = Prefix + "fuel.api.";
    private const string HubApi = Prefix + "api.";
    internal const string ConfiguredNotice = UpgradeApi + "HubUpgradesConfiguredNotice";
    internal const string SimulatedNotice = UpgradeApi + "HubUpgradesSimulatedNotice";

    public IReadOnlyDictionary<string, GatewayHandler> Handlers() => new Dictionary<string, GatewayHandler>(StringComparer.Ordinal)
    {
        [UpgradeApi + "GetDefinitionsRequest"] = (_, _) =>
        {
            if (definitions.Count == 0)
                return Task.FromResult(Error(503, "sovereignty upgrade definitions are not loaded"));
            var payload = new ProtoWriter();
            foreach (var definition in definitions.Values)
                payload.Message(1, Definition(definition));
            return Task.FromResult(new GatewayAnswer(200, "", UpgradeApi + "GetDefinitionsResponse", payload.ToArray()));
        },
        [UpgradeApi + "GetHubUpgradesRequest"] = Handle(SovHubAction.ReadUpgrades, UpgradeApi + "GetHubUpgradesResponse"),
        [UpgradeApi + "ProcessConfigurationRequest"] = Handle(SovHubAction.Configure, UpgradeApi + "ProcessConfigurationResponse"),
        [FuelApi + "GetRequest"] = Handle(SovHubAction.ReadFuel, FuelApi + "GetResponse"),
        [FuelApi + "AddRequest"] = Handle(SovHubAction.AddFuel, FuelApi + "AddResponse"),
        [HubApi + "GetResourcesRequest"] = Handle(SovHubAction.ReadResources, HubApi + "GetResourcesResponse"),
    };

    private GatewayHandler Handle(SovHubAction action, string responseType) => async (request, token) =>
    {
        if (request.CharacterId is not > 0)
            return Error(400, "no active character");
        SovHubCommand command;
        try
        {
            var fields = ProtoReader.Fields(request.Payload);
            var hub = IdentifierOf(fields.LastOrDefault(field =>
                field.Number == (action is SovHubAction.Configure or SovHubAction.AddFuel ? 3 : 1) && field.WireType == 2));
            var newItems = action == SovHubAction.Configure
                ? fields.Where(field => field.Number == 1 && field.WireType == 2).Select(IdentifierOf).ToArray()
                : [];
            var configuration = action == SovHubAction.Configure
                ? fields.Where(field => field.Number == 2 && field.WireType == 2).Select(field => ConfigurationOf(field.Bytes)).ToArray()
                : [];
            var fuelItem = action == SovHubAction.AddFuel
                ? IdentifierOf(fields.LastOrDefault(field => field.Number == 1 && field.WireType == 2))
                : 0;
            var amount = action == SovHubAction.AddFuel
                ? checked((uint)fields.LastOrDefault(field => field.Number == 2 && field.WireType == 0).Scalar)
                : 0;
            if (hub <= 0 || (action == SovHubAction.AddFuel && (fuelItem <= 0 || amount == 0)) ||
                newItems.Any(id => id <= 0) || configuration.Any(state => state.TypeId is <= 0 or > int.MaxValue))
                return Error(400, "invalid sovereignty hub request");
            command = new(action, request.CharacterId.Value, hub, newItems, configuration, fuelItem, amount);
        }
        catch (Exception error) when (error is FormatException or OverflowException or ArgumentOutOfRangeException)
        {
            return Error(400, "invalid sovereignty hub request");
        }

        var result = await execute(command, token);
        if (result.Status != 200)
            return Error(result.Status, result.Error);
        var payload = action switch
        {
            SovHubAction.ReadUpgrades or SovHubAction.Configure => Upgrades(result.State!),
            SovHubAction.ReadFuel => Fuel(result.State!),
            SovHubAction.ReadResources => Resources(result.State!),
            _ => [],
        };
        return new GatewayAnswer(200, "", responseType, payload);
    };

    private static GatewayAnswer Error(uint status, string reason) => new(status, reason, "", []);

    private static long IdentifierOf(ProtoField field) => checked((long)ProtoReader.Fields(field.Bytes)
        .LastOrDefault(value => value.Number == 1 && value.WireType == 0).Scalar);

    private static SovHubUpgradeState ConfigurationOf(ReadOnlyMemory<byte> message)
    {
        var fields = ProtoReader.Fields(message);
        return new(IdentifierOf(fields.LastOrDefault(field => field.Number == 1 && field.WireType == 2)),
            fields.LastOrDefault(field => field.Number == 2 && field.WireType == 0).Scalar != 0);
    }

    private static byte[] Identifier(long id)
    {
        var writer = new ProtoWriter();
        writer.Uint(1, (ulong)id);
        return writer.ToArray();
    }

    private static byte[] Definition(SovHubUpgradeDefinition definition)
    {
        var writer = new ProtoWriter();
        writer.Message(1, Identifier(definition.TypeId));
        writer.Uint(2, definition.Power);
        writer.Uint(3, definition.Workforce);
        if (definition.FuelTypeId > 0)
            writer.Message(4, Identifier(definition.FuelTypeId));
        writer.Uint(5, definition.HourlyFuel);
        writer.Uint(6, definition.StartupFuel);
        writer.String(7, definition.ExclusiveGroup);
        writer.Uint(8, definition.ProducedPower);
        writer.Uint(9, definition.ProducedWorkforce);
        return writer.ToArray();
    }

    internal static byte[] Upgrades(SovHubView state)
    {
        var hub = new ProtoWriter();
        hub.Message(1, Identifier(state.HubId));
        foreach (var upgrade in state.Upgrades)
        {
            var id = new ProtoWriter();
            id.Message(1, Identifier(state.HubId));
            id.Message(2, Identifier(upgrade.Definition.TypeId));
            id.Message(3, Identifier(upgrade.Definition.TypeId));
            var attributes = new ProtoWriter();
            attributes.Message(1, Definition(upgrade.Definition));
            attributes.Uint(2, (ulong)upgrade.PowerState);
            var row = new ProtoWriter();
            row.Message(1, id.ToArray());
            row.Message(2, attributes.ToArray());
            hub.Message(2, row.ToArray());
        }
        hub.Message(3, Timestamp(state.UpgradesUpdatedMs));
        var payload = new ProtoWriter();
        payload.Message(1, hub.ToArray());
        return payload.ToArray();
    }

    private static byte[] Fuel(SovHubView state)
    {
        var payload = new ProtoWriter();
        foreach (var (type, amount) in state.Fuel)
        {
            var row = new ProtoWriter();
            row.Message(1, Identifier(type));
            row.Uint(2, amount);
            payload.Message(1, row.ToArray());
        }
        payload.Message(2, Timestamp(state.FuelUpdatedMs));
        return payload.ToArray();
    }

    private static byte[] Resources(SovHubView state)
    {
        var payload = new ProtoWriter();
        payload.Message(1, Resource(state.TotalPower, state.AllocatedPower, state.LocalPower));
        payload.Message(2, Resource(state.TotalWorkforce, state.AllocatedWorkforce, state.LocalWorkforce));
        return payload.ToArray();
    }

    private static byte[] Resource(ulong total, ulong allocated, ulong local)
    {
        var writer = new ProtoWriter();
        writer.Uint(1, total);
        writer.Uint(2, allocated);
        writer.Uint(3, local);
        return writer.ToArray();
    }

    private static byte[] Timestamp(long milliseconds)
    {
        var writer = new ProtoWriter();
        writer.Uint(1, (ulong)(milliseconds / 1000));
        writer.Uint(2, (ulong)(milliseconds % 1000) * 1_000_000);
        return writer.ToArray();
    }
}
