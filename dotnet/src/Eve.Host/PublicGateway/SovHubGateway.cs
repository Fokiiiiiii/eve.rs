using Eve.Services.Core;

namespace Eve.Host.PublicGateway;

internal enum SovHubAction { ReadUpgrades, Configure, ReadFuel, AddFuel, ReadResources, Uninstall, ConfigureWorkforce, ReadNetworkableHubs }

internal sealed record SovHubCommand(SovHubAction Action, long CharacterId, long HubId,
    long[] NewItems, SovHubUpgradeState[] Configuration, long FuelItemId, uint FuelAmount, int UninstallTypeId = 0, SovWorkforceConfiguration? Workforce = null);

internal sealed record SovHubUpgradeDefinition(int TypeId, ulong Power, ulong Workforce, int FuelTypeId,
    uint HourlyFuel, uint StartupFuel, string ExclusiveGroup, ulong ProducedPower, ulong ProducedWorkforce);

internal sealed record SovHubUpgradeView(SovHubUpgradeDefinition Definition, int PowerState);

internal sealed record SovHubView(long HubId, long SystemId, long CorporationId, long AllianceId,
    IReadOnlyList<SovHubUpgradeView> Upgrades, long UpgradesUpdatedMs, IReadOnlyDictionary<int, uint> Fuel, long FuelUpdatedMs,
    ulong LocalPower, ulong LocalWorkforce, ulong TotalPower, ulong TotalWorkforce, ulong AllocatedPower, ulong AllocatedWorkforce);

internal sealed record SovHubResult(uint Status, string Error = "", SovHubView? State = null,
    IReadOnlyList<SovNetworkableHub>? NetworkableHubs = null);

internal sealed record SovWorkforceConfiguration(string Mode, long? Destination, long Amount, long[] Sources);
internal sealed record SovNetworkableHub(long HubId, long SystemId, SovWorkforce Workforce);

internal sealed record SovWorkforce(string Mode, long? Destination, ulong Amount, bool Connected, ulong Reserved,
    IReadOnlyDictionary<long, ulong> Sources);

internal sealed class SovHubGateway(
    IReadOnlyDictionary<int, SovHubUpgradeDefinition> definitions,
    Func<SovHubCommand, CancellationToken, Task<SovHubResult>> execute,
    Func<long, long, bool>? mayDiagnose = null, Func<long, SovWorkforce?>? readWorkforce = null,
    Func<long, long, bool>? mayReadAccount = null)
{
    private const string Prefix = "eve_public.sovereignty.hub.";
    private const string UpgradeApi = Prefix + "upgrade.api.";
    private const string FuelApi = Prefix + "fuel.api.";
    private const string HubApi = Prefix + "api.";
    private const string WorkforceApi = Prefix + "workforce.api.";
    internal const string ConfiguredNotice = UpgradeApi + "HubUpgradesConfiguredNotice";
    internal const string SimulatedNotice = UpgradeApi + "HubUpgradesSimulatedNotice";
    internal const string ResourcesSimulatedNotice = HubApi + "ResourcesSimulatedNotice";
    internal const string WorkforceConfiguredNotice = "eve_public.sovereignty.resource.transfer.workforce.api.ConfiguredNotice";
    internal const string WorkforceStateChangedNotice = "eve_public.sovereignty.resource.transfer.workforce.api.StateChangedNotice";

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
        [UpgradeApi + "UninstallRequest"] = Handle(SovHubAction.Uninstall, UpgradeApi + "UninstallResponse"),
        [UpgradeApi + "ProcessConfigurationRequest"] = Handle(SovHubAction.Configure, UpgradeApi + "ProcessConfigurationResponse"),
        [FuelApi + "GetRequest"] = Handle(SovHubAction.ReadFuel, FuelApi + "GetResponse"),
        [FuelApi + "AddRequest"] = Handle(SovHubAction.AddFuel, FuelApi + "AddResponse"),
        [HubApi + "GetResourcesRequest"] = Handle(SovHubAction.ReadResources, HubApi + "GetResourcesResponse"),
        [WorkforceApi + "GetConfigurationRequest"] = Workforce(false),
        [WorkforceApi + "GetStateRequest"] = Workforce(true),
        [WorkforceApi + "ConfigureRequest"] = Handle(SovHubAction.ConfigureWorkforce, WorkforceApi + "ConfigureResponse"),
        [WorkforceApi + "GetNetworkableHubsRequest"] = Handle(SovHubAction.ReadNetworkableHubs, WorkforceApi + "GetNetworkableHubsResponse"),
    };

    private GatewayHandler Workforce(bool state) => async (request, token) =>
    {
        if (request.AuthenticatedAccountId is not > 0 || request.CharacterId is not > 0)
            return Error(403, "workforce diagnostics require PROGRAMMER");
        var diagnostic = mayDiagnose?.Invoke(request.AuthenticatedAccountId.Value, request.CharacterId.Value) == true;
        if (!diagnostic && mayReadAccount?.Invoke(request.AuthenticatedAccountId.Value, request.CharacterId.Value) != true)
            return Error(403, "workforce diagnostics require PROGRAMMER");
        long hub;
        try
        {
            hub = IdentifierOf(ProtoReader.Fields(request.Payload).LastOrDefault(f => f.Number == 1 && f.WireType == 2));
        }
        catch (Exception error) when (error is FormatException or OverflowException or ArgumentOutOfRangeException)
        {
            return Error(400, "invalid hub");
        }
        if (hub <= 0) return Error(400, "invalid hub");
        if (!diagnostic)
        {
            var access = await execute(new(SovHubAction.ReadResources, request.CharacterId.Value, hub, [], [], 0, 0), token);
            if (access.Status != 200)
                return Error(access.Status, access.Error);
        }
        if (readWorkforce?.Invoke(hub) is not { } view) return Error(404, "hub not found");
        var response = new ProtoWriter();
        response.Message(1, WorkforceMode(view, state));
        var type = WorkforceApi + (state ? "GetStateResponse" : "GetConfigurationResponse");
        return new GatewayAnswer(200, "", type, response.ToArray());
    };

    private static byte[] WorkforceMode(SovWorkforce view, bool state)
    {
        var mode = new ProtoWriter();
        if (view.Mode == "import")
        {
            var imports = new ProtoWriter();
            foreach (var (system, amount) in view.Sources)
            {
                var source = new ProtoWriter();
                source.Message(1, Identifier(system));
                if (state) source.Uint(2, amount);
                imports.Message(1, source.ToArray());
            }
            mode.Message(2, imports.ToArray());
        }
        else if (view.Mode == "export")
        {
            var export = new ProtoWriter();
            if (state)
            {
                var link = new ProtoWriter();
                if (view.Connected && view.Destination is { } destination)
                {
                    link.Message(1, Identifier(destination));
                    link.Uint(2, view.Reserved);
                    export.Message(5, link.ToArray());
                }
                else
                {
                    link.Uint(1, view.Reserved);
                    export.Message(6, link.ToArray());
                }
            }
            else
            {
                export.Uint(2, view.Amount);
                if (view.Destination is { } destination) export.Message(3, Identifier(destination));
                else export.Bool(4, true);
            }
            mode.Message(3, export.ToArray());
        }
        else if (view.Mode == "transit" && state) mode.Message(4, []);
        else mode.Bool(view.Mode == "transit" ? 4 : 1, true);
        return mode.ToArray();
    }

    private static SovWorkforceConfiguration ParseWorkforce(ReadOnlyMemory<byte> message)
    {
        var fields = ProtoReader.Fields(message);
        if (fields.Count != 1)
            throw new FormatException();
        var mode = fields[0];
        if (mode.WireType == 0 && mode.Scalar == 1 && mode.Number is 1 or 4)
            return new(mode.Number == 1 ? "inactive" : "transit", null, 0, []);
        if (mode.WireType != 2)
            throw new FormatException();
        var nested = ProtoReader.Fields(mode.Bytes);
        if (mode.Number == 2)
        {
            var sources = nested.Where(row => row.Number == 1 && row.WireType == 2)
                .Select(row => IdentifierOf(ProtoReader.Fields(row.Bytes).LastOrDefault(id => id.Number == 1 && id.WireType == 2))).ToArray();
            if (sources.Any(id => id <= 0) || sources.Distinct().Count() != sources.Length)
                throw new FormatException();
            return new("import", null, 0, sources);
        }
        if (mode.Number != 3)
            throw new FormatException();
        var amount = checked((long)nested.LastOrDefault(field => field.Number == 2 && field.WireType == 0).Scalar);
        var destination = IdentifierOf(nested.LastOrDefault(field => field.Number == 3 && field.WireType == 2));
        var noDestination = nested.LastOrDefault(field => field.Number == 4 && field.WireType == 0).Scalar == 1;
        if ((destination > 0) == noDestination)
            throw new FormatException();
        return new("export", destination > 0 ? destination : null, amount, []);
    }

    private static byte[] Networkable(IReadOnlyList<SovNetworkableHub> hubs)
    {
        var payload = new ProtoWriter();
        foreach (var hub in hubs)
        {
            var row = new ProtoWriter();
            row.Message(1, Identifier(hub.HubId));
            row.Message(2, Identifier(hub.SystemId));
            row.Message(3, WorkforceMode(hub.Workforce, false));
            row.Message(4, WorkforceMode(hub.Workforce, true));
            payload.Message(1, row.ToArray());
        }
        return payload.ToArray();
    }

    internal static byte[] WorkforceNotice(SovHubView hub, SovWorkforce before, SovWorkforce after, bool state)
    {
        var payload = new ProtoWriter();
        payload.Message(1, Identifier(hub.SystemId));
        payload.Message(2, WorkforceMode(before, state));
        payload.Message(3, WorkforceMode(after, state));
        payload.Message(4, Identifier(hub.HubId));
        return payload.ToArray();
    }

    private GatewayHandler Handle(SovHubAction action, string responseType) => async (request, token) =>
    {
        if (request.CharacterId is not > 0)
            return Error(400, "no active character");
        if (action is (SovHubAction.ConfigureWorkforce or SovHubAction.ReadNetworkableHubs) &&
            (request.AuthenticatedAccountId is not > 0 ||
             mayReadAccount?.Invoke(request.AuthenticatedAccountId.Value, request.CharacterId.Value) != true))
            return Error(403, "sovereignty hub access denied");
        SovHubCommand command;
        try
        {
            var fields = ProtoReader.Fields(request.Payload);
            var uninstall = action == SovHubAction.Uninstall
                ? ProtoReader.Fields(fields.LastOrDefault(field => field.Number == 1 && field.WireType == 2).Bytes)
                : fields;
            var hub = IdentifierOf(uninstall.LastOrDefault(field =>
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
            var uninstallTypeId = action == SovHubAction.Uninstall
                ? checked((int)IdentifierOf(uninstall.LastOrDefault(field => field.Number == 3 && field.WireType == 2)))
                : 0;
            if (hub <= 0 || action == SovHubAction.Uninstall && uninstallTypeId <= 0 || (action == SovHubAction.AddFuel && (fuelItem <= 0 || amount == 0)) ||
                newItems.Any(id => id <= 0) || configuration.Any(state => state.TypeId is <= 0 or > int.MaxValue))
                return Error(400, "invalid sovereignty hub request");
            var workforce = action == SovHubAction.ConfigureWorkforce
                ? ParseWorkforce(fields.LastOrDefault(field => field.Number == 2 && field.WireType == 2).Bytes)
                : null;
            command = new(action, request.CharacterId.Value, hub, newItems, configuration, fuelItem, amount, uninstallTypeId, workforce);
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
            SovHubAction.ReadNetworkableHubs => Networkable(result.NetworkableHubs!),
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
            var hourly = state.Upgrades.Where(upgrade => upgrade.PowerState == SovUpgradeBudget.PowerStateOnline &&
                upgrade.Definition.FuelTypeId == type).Sum(upgrade => (long)upgrade.Definition.HourlyFuel);
            row.Uint(3, checked((uint)hourly));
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

    internal static byte[] ResourcesNotice(SovHubView state)
    {
        var payload = new ProtoWriter();
        payload.Message(1, Identifier(state.HubId));
        payload.Message(2, Identifier(state.SystemId));
        payload.Message(3, Resource(state.TotalPower, state.AllocatedPower, state.LocalPower));
        payload.Message(4, Resource(state.TotalWorkforce, state.AllocatedWorkforce, state.LocalWorkforce));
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
