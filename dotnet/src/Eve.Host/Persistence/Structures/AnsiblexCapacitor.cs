using System.Text.Json;
using Eve.Structures;
using Eve.Universe;

namespace Eve.Host;

internal sealed record AnsiblexComponent(int RestrictionTypeList, double[] ZoneMultipliers)
{
    internal static AnsiblexComponent? LoadConfigured()
    {
        var path = Environment.GetEnvironmentVariable("EVE_ANSIBLEX_COMPONENT_DATA");
        if (string.IsNullOrWhiteSpace(path))
            return null;
        using var file = File.OpenRead(path);
        var data = JsonSerializer.Deserialize<AnsiblexComponent>(file, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (data is not { RestrictionTypeList: > 0, ZoneMultipliers.Length: 5 } ||
            data.ZoneMultipliers.Any(value => !double.IsFinite(value) || value < 0))
            throw new InvalidDataException("Ansiblex component data must specify its restriction type list and five nonnegative zone multipliers.");
        return data;
    }

    internal double? Cost(double shipCost, SolarSystemCatalog systems, int? capital, int destination)
    {
        var zone = 4;
        if (capital is { } home)
        {
            // zone_modifier_util.py measures from the alliance capital to the destination using the client's LIGHTYEAR.
            if (systems.Get(home) is not { } a || systems.Get(destination) is not { } b)
                return null;
            var dx = a.X - b.X;
            var dy = a.Y - b.Y;
            var dz = a.Z - b.Z;
            var ly = Math.Sqrt(dx * dx + dy * dy + dz * dz) / 9_460_000_000_000_000d;
            zone = ly switch { <= 5 => 0, <= 10 => 1, <= 15 => 2, <= 20 => 3, _ => 4 };
        }
        var required = shipCost * ZoneMultipliers[zone];
        return double.IsFinite(required) && required >= 0 ? required : null;
    }
}

internal readonly record struct AnsiblexCapacitor(double Charge, long AtMs, long Revision)
{
    internal static AnsiblexCapacitor Read(StructureRecord record, double capacity, long atMs) =>
        record.Doc["ansiblexCapacitor"] is { } saved
            ? new(saved["charge"]!.GetValue<double>(), saved["at"]!.GetValue<long>(), saved["revision"]!.GetValue<long>())
            : new(capacity, atMs, 0);

    internal double ChargeAt(long now, double capacity, double rechargeMs)
    {
        if (capacity <= 0)
            return 0;
        var charge = Math.Clamp(Charge, 0, capacity);
        if (now <= AtMs || rechargeMs <= 0)
            return charge;
        // jumpBridgeContController.py uses recharge time / 5 and the square of the recovered charge root.
        var root = 1 + (Math.Sqrt(charge / capacity) - 1) * Math.Exp(-5 * (now - AtMs) / rechargeMs);
        return capacity * root * root;
    }
}
