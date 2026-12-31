using System.Globalization;
using System.Text;
using Eve.Corporations;
using static Eve.Host.PublicGateway.CorporationProjectWire;
using static Eve.Host.PublicGateway.SkillPlanWire;

namespace Eve.Host.PublicGateway;

internal static class FreelanceProjectWire
{
    public const string Api = "eve_public.freelance.project.api.";
    public const string Definitions = "eve_public.freelance.contributionmethod.definition.api.";
    public const string Delivery = "eve_public.freelance.contributionmethod.itemdelivery.api.";
    internal static readonly byte[] Version = Write(w => w.Uint(1, 1));

    private sealed record Matcher(string Key, string Type, long Title, long Description, string Icon, params string[] Values);
    private sealed record Method(string Name, int Kind, long Title, long Description, long Progress, long Target,
        long Reward, string Icon, string Career, string Activity, params Matcher[] Matchers);

    // Localization message identifiers and selector vocabulary from the client's contribution method definitions.
    private static readonly Method[] Methods =
    [
        new("KillNPC", 31, 659195, 659196, 696251, 695569, 695568, "skull", "enforcer", "combat",
            new Matcher("location", "location", 659197, 659198, "location", "solarsystem", "constellation", "region")),
        new("CaptureFWComplex", 34, 665425, 665426, 696248, 695575, 695574, "attack_fw_complex", "soldier_of_fortune", "combat",
            new Matcher("empire_faction", "empire_faction", 676937, 676939, "mining", "faction"),
            new Matcher("location", "location", 656967, 676940, "location", "solarsystem", "constellation", "region"),
            new Matcher("factional_warfare_complex_type", "factional_warfare_complex_type", 676941, 676942, "fw_complex_type", "archetype")),
        new("DefendFWComplex", 35, 665427, 665428, 696250, 695577, 695576, "defend_fw_complex", "soldier_of_fortune", "combat",
            new Matcher("empire_faction", "empire_faction", 676943, 676944, "mining", "faction"),
            new Matcher("location", "location", 656967, 676945, "location", "solarsystem", "constellation", "region"),
            new Matcher("factional_warfare_complex_type", "factional_warfare_complex_type", 676941, 676947, "fw_complex_type", "archetype")),
        new("ManufactureItem", 14, 665394, 665412, 696246, 695579, 695578, "production", "industrialist", "manufacturing",
            new Matcher("item_type", "manufacturable_item_type", 676932, 676933, "inventory", "item_type"),
            new Matcher("facility_location", "corporation_office_location", 676935, 676936, "location", "station", "structure")),
        new("ShipInsurance", 30, 871409, 871847, 871942, 871710, 871943, "ship_insurance", "soldier_of_fortune", "combat",
            new Matcher("location", "location", 869418, 871850, "location", "solarsystem", "constellation", "region"),
            new Matcher("ship", "ship_type", 659206, 871852, "spaceship_command", "ship_type", "ship_class"),
            new Matcher("organization", "identity", 676930, 871851, "pilot_or_organization", "character", "corporation", "alliance", "faction")),
        new("MineOre", 25, 659218, 659219, 696247, 695566, 695565, "mining", "industrialist", "mining",
            new Matcher("location", "location", 659220, 659221, "location", "solarsystem", "constellation", "region"),
            new Matcher("ore", "mineable_ore_type", 659222, 659223, "mining", "ore_type", "ore_group")),
        new("DamageShip", 26, 659201, 659202, 696243, 695564, 695563, "damage", "soldier_of_fortune", "combat",
            new Matcher("location", "location", 869418, 659204, "location", "solarsystem", "constellation", "region"),
            new Matcher("ship", "ship_type", 659206, 659209, "spaceship_command", "ship_type", "ship_class"),
            new Matcher("organization", "identity", 676930, 659214, "pilot_or_organization", "character", "corporation", "alliance", "faction")),
        new("DeliverItem", 2, 659185, 695453, 696244, 695453, 695454, "delivery", "industrialist", "hauling"),
    ];

    private static byte[] Name(string name) => Write(w => w.String(1, name));
    public static byte[] Catalog() => Write(w =>
    {
        w.Message(1, Version);
        foreach (var method in Methods)
            w.Message(2, Write(entry =>
            {
                entry.Message(1, Name(method.Name));
                entry.Message(2, Write(a =>
                {
                    a.Message(1, ProtoWriter.Identifier(method.Title));
                    a.Message(2, ProtoWriter.Identifier(method.Description));
                    a.Message(3, ProtoWriter.Identifier(method.Progress));
                    a.Message(4, ProtoWriter.Identifier(method.Target));
                    a.Message(5, ProtoWriter.Identifier(method.Reward));
                    a.Message(6, Name(method.Icon));
                    a.Message(7, Name("career_path_" + method.Career));
                    a.Message(7, Name("activity_" + method.Activity));
                    if (method.Kind is 34 or 35) a.Message(7, Name("feature_factional_warfare"));
                    if (method.Kind == 30)
                    {
                        a.Message(12, InsuranceLimit(1014974, 1014917, true));
                        a.Message(14, InsuranceLimit(1014915, 1014914, false));
                        a.Message(16, InsuranceLimit(1014973, 1014975, false));
                        a.Message(11, InsuranceChoice("cover_implants", 895171, 895172, 895291, 895292));
                        a.Message(11, InsuranceChoice("conflict_type", 871832, 871849, 872230, 872229));
                    }
                    else
                    {
                        a.Bool(13, true);
                        a.Bool(15, true);
                        a.Bool(17, true);
                    }
                    if (method.Kind == 14) a.Message(11, OwnerParameter());
                    foreach (var matcher in method.Matchers)
                        a.Message(11, Write(p => p.Message(1, Write(m =>
                        {
                            m.String(1, matcher.Key);
                            m.String(2, matcher.Type);
                            m.Message(3, ProtoWriter.Identifier(matcher.Title));
                            m.Message(4, ProtoWriter.Identifier(matcher.Description));
                            m.Message(5, Name(matcher.Icon));
                            m.Message(6, ProtoWriter.Identifier(657073));
                            m.Bool(8, matcher.Key != "item_type");
                            m.Uint(9, method.Kind == 14 ? 1UL : 10UL);
                            foreach (var value in matcher.Values) m.String(10, value);
                        }))));
                    if (method.Kind == 2) a.Message(11, DeliveryParameter());
                }));
            }));
    });

    private static byte[] InsuranceLimit(long title, long description, bool multiplier) => Write(w =>
    {
        w.Message(1, Write(ui =>
        {
            ui.Message(2, Name("isk"));
            ui.Message(3, ProtoWriter.Identifier(title));
            ui.Message(4, ProtoWriter.Identifier(description));
            ui.Message(5, ProtoWriter.Identifier(multiplier ? 1014340 : 1011368));
        }));
        if (multiplier)
        {
            w.Double(2, 1);
            w.Double(4, 2);
            w.Double(5, 0.1);
        }
        else w.Bool(3, true);
    });

    private static byte[] InsuranceChoice(string key, long title, long description, long yes, long no) =>
        Write(p => p.Message(3, Write(w =>
        {
            w.String(1, key);
            w.Message(2, ProtoWriter.Identifier(title));
            w.Message(3, ProtoWriter.Identifier(description));
            w.Message(4, Name("person"));
            w.Message(5, ProtoWriter.Identifier(title));
            w.Message(6, Option(yes));
            w.Message(7, Option(no));
            static byte[] Option(long label) => Write(o =>
            {
                o.Message(1, ProtoWriter.Identifier(label));
                o.Message(2, ProtoWriter.Identifier(label));
            });
        })));

    private static byte[] OwnerParameter() => Write(p => p.Message(2, Write(w =>
    {
        w.String(1, "owner");
        w.Message(2, ProtoWriter.Identifier(676933));
        w.Message(3, ProtoWriter.Identifier(676934));
        w.Message(4, Name("user"));
        w.Uint(5, 1);
        foreach (var (key, label) in new[] { ("self", 676845), ("corp", 676844) })
            w.Message(6, Write(o =>
            {
                o.String(1, key);
                o.Message(2, ProtoWriter.Identifier(label));
                o.Message(3, ProtoWriter.Identifier(label));
            }));
        w.String(7, "self");
    })));

    private static byte[] DeliveryParameter() => Write(p => p.Message(4, Write(d =>
    {
        d.String(1, "corporation_item_delivery");
        d.Message(2, ProtoWriter.Identifier(1011314));
        d.Message(3, ProtoWriter.Identifier(1016567));
        d.Message(4, Name("personal"));
        d.Message(5, Part(1016567, 1016568, false, "item_type", "item_group"));
        d.Message(6, Part(659193, 1016569, true, "station", "structure"));
        static byte[] Part(long title, long description, bool location, params string[] types) => Write(w =>
        {
            w.Message(1, ProtoWriter.Identifier(title));
            w.Message(2, ProtoWriter.Identifier(description));
            w.Message(3, Name("inventory"));
            w.Message(4, ProtoWriter.Identifier(657073));
            if (location) w.Uint(6, 10);
            foreach (var type in types) w.String(location ? 7 : 6, type);
        });
    })));

    private static ProjectError Invalid() => new(400, "invalid freelance configuration");

    private static List<(int Field, long Id)> Values(ReadOnlyMemory<byte> matcher, string[] types)
    {
        var result = new List<(int, long)>();
        foreach (var entry in Messages(matcher, 1))
        {
            var index = Array.IndexOf(types, StringOf(entry, 1));
            if (index < 0) throw Invalid();
            foreach (var raw in Messages(entry, 2))
            {
                if (!long.TryParse(Encoding.UTF8.GetString(raw.Span), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                    id <= 0 || result.Count >= 10) throw Invalid();
                result.Add((index + 1, id));
            }
        }
        return result;
    }

    // Compile once into the existing corporation selectors. Keep the client's configuration for the reverse wire path.
    private static byte[] Compile(ReadOnlyMemory<byte> config, out long[] offices)
    {
        if (!Field(config, 2).Span.SequenceEqual(Version)) throw new ProjectError(400, "outdated contribution method");
        var name = StringOf(Field(config, 1), 1);
        var method = Methods.SingleOrDefault(m => m.Name == name) ?? throw Invalid();
        var parameters = Messages(config, 3);
        offices = [];
        if (method.Kind == 2)
        {
            if (parameters is not [var delivery] || StringOf(delivery, 1) != "corporation_item_delivery") throw Invalid();
            var value = Field(delivery, 5);
            if (Values(Field(value, 1), ["item_type", "item_group"]) is not [var item]) throw Invalid();
            offices = Values(Field(value, 2), ["station", "structure"]).Select(v => v.Id).ToArray();
            if (offices.Length == 0) throw Invalid();
            return Write(w => w.Message(37, Write(m =>
            {
                m.Message(1, Write(items => items.Message(2, Write(set =>
                    set.Message(3, Write(entry => entry.Message(item.Field, ProtoWriter.Identifier(item.Id))))))));
                // The locked rental and the project's office list decide where a delivery can land.
                m.Message(2, Write(location => location.Bool(1, true)));
            })));
        }
        var flags = new Dictionary<string, bool>();
        string? owner = null;
        var selectors = new Dictionary<string, List<(int Field, long Id)>>();
        foreach (var parameter in parameters)
        {
            var key = StringOf(parameter, 1);
            if (method.Kind == 30 && key is "cover_implants" or "conflict_type")
            {
                if (Message(parameter, 4) is not { } option || !flags.TryAdd(key, VarintOf(option, 1) == 1)) throw Invalid();
                continue;
            }
            if (method.Kind == 14 && key == "owner")
            {
                if (owner is not null || Messages(Field(parameter, 3), 1) is not [var selection]) throw Invalid();
                owner = Encoding.UTF8.GetString(selection.Span);
                if (owner is not ("self" or "corp")) throw Invalid();
                continue;
            }
            var def = method.Matchers.SingleOrDefault(m => m.Key == key) ?? throw Invalid();
            if (Message(parameter, 2) is not { } matcher || !selectors.TryAdd(key, Values(matcher, def.Values))) throw Invalid();
        }
        if (method.Kind == 14)
        {
            if (selectors.GetValueOrDefault("item_type") is not [var product]) throw Invalid();
            var locations = selectors.GetValueOrDefault("facility_location") ?? [];
            if (locations.Count > 1) throw Invalid();
            return Write(w => w.Message(14, Write(m => m.Message(3, Write(job =>
            {
                job.Message(2, Write(o => o.Bool(owner == "corp" ? 2 : 1, true)));
                job.Message(3, Write(f =>
                {
                    if (locations.Count == 0) f.Bool(1, true);
                    else f.Message(locations[0].Field + 1, ProtoWriter.Identifier(locations[0].Id));
                }));
                job.Message(4, Write(t => t.Message(2, ProtoWriter.Identifier(product.Id))));
            })))));
        }
        return Write(w => w.Message(method.Kind, Write(m =>
        {
            for (var i = 0; i < method.Matchers.Length; i++)
            {
                var selector = method.Matchers[i];
                var values = selectors.GetValueOrDefault(selector.Key) ?? [];
                var field = selector.Key switch { "location" => 4, "ore" or "ship" => 3, _ => 1 };
                m.Message(i + 1, Write(s =>
                {
                    if (values.Count == 0) s.Bool(1, true);
                    else s.Message(2, Write(set =>
                    {
                        foreach (var v in values)
                            set.Message(field, selector.Values.Length == 1 ? ProtoWriter.Identifier(v.Id)
                                : Write(option => option.Message(v.Field, ProtoWriter.Identifier(v.Id))));
                    }));
                }));
            }
            if (method.Kind == 30)
            {
                m.Message(4, Write(conflict => conflict.Bool(flags.GetValueOrDefault("conflict_type") ? 2 : 1, true)));
                m.Bool(5, flags.GetValueOrDefault("cover_implants"));
            }
        })));
    }

    internal static ProjectDraft Parse(ReadOnlyMemory<byte> data)
    {
        long? acl = Message(data, 12) is { } group ? VarintOf(group, 1) : null;
        if (acl is <= 0 || (acl is null) != (VarintOf(data, 13) == 1)) throw Invalid();
        var config = Field(data, 6);
        var compiled = Compile(config, out var offices);
        var kind = ProjectContribution.Validate(compiled);
        var modifiers = Field(data, 7);
        var restrictions = Field(data, 8);
        var age = Field(restrictions, 1);
        var systems = Messages(Field(data, 9), 1).Select(x => VarintOf(x, 1)).ToArray();
        var price = Currency(Field(Field(data, 10), 1));
        var target = VarintOf(data, 3);
        var cost = Field(data, 11);
        var deposit = checked(price * target);
        var fees = Currency(Field(cost, 1));
        var listing = Currency(Field(cost, 2));
        if (price != decimal.Round(price, 2) || Currency(Field(cost, 3)) != deposit || Currency(Field(cost, 4)) != fees + listing + deposit)
            throw new ProjectError(400, "outdated project cost");
        double? scalar = null;
        if (ProtoReader.Fields(modifiers).FirstOrDefault(f => f.Number == 6) is { Number: 6 } multiplier)
        {
            scalar = BitConverter.UInt64BitsToDouble(multiplier.Scalar);
            if (kind != 30 || multiplier.WireType != 1 || !double.IsFinite(scalar.Value) || scalar is < 0.1 or > 2) throw Invalid();
        }
        if (kind == 30 && price != 1 || Optional(modifiers, 4) > Optional(modifiers, 2)) throw Invalid();
        static long? Optional(ReadOnlyMemory<byte> bytes, int n) =>
            ProtoReader.Fields(bytes).Any(f => f.Number == n) ? VarintOf(bytes, n) : null;
        var terms = new FreelanceTerms(config.ToArray(), systems, checked((int)VarintOf(restrictions, 2)),
            Optional(age, 4), Optional(age, 2), fees, listing, offices, acl);
        return new(StringOf(data, 1), StringOf(data, 2), target, checked((int)VarintOf(data, 4)), compiled, price,
            Milliseconds(Field(data, 5)), Optional(modifiers, 2), Optional(modifiers, 4), scalar, Freelance: terms);
    }

    internal static byte[] Attributes(FreelanceView row) => Write(w =>
    {
        var p = row.Project;
        var d = p.Draft;
        var terms = d.Freelance!;
        w.Message(1, ProtoWriter.Identifier(p.CorporationId));
        w.Message(2, ProtoWriter.Identifier(p.CreatorId));
        w.Uint(3, (ulong)p.State);
        w.String(4, d.Name);
        w.String(5, d.Description);
        w.Uint(6, (ulong)d.Career);
        w.Message(7, Time(d.DueMs!.Value));
        w.Message(8, Time(p.CreatedMs));
        if (p.FinishedMs is { } at) w.Message(10, Time(at));
        else w.Bool(9, true);
        w.Uint(11, (ulong)d.Target);
        w.Uint(12, (ulong)p.Progress);
        Counts(w, row, 13);
        w.Message(16, Write(m =>
        {
            if (d.MemberLimit is { } limit) m.Uint(2, (ulong)limit);
            else m.Bool(1, true);
            if (d.ContributionLimit is { } quantity) m.Uint(4, (ulong)quantity);
            else m.Bool(3, true);
            if (d.Multiplier is { } scalar) m.Double(6, scalar);
            else m.Bool(5, true);
        }));
        w.Message(17, Write(r =>
        {
            r.Message(1, Age(terms));
            r.Uint(2, (ulong)terms.Capacity);
        }));
        w.Message(18, Write(b =>
        {
            foreach (var system in terms.Systems) b.Message(1, ProtoWriter.Identifier(system));
        }));
        w.Message(19, Write(r => r.Message(1, Money(d.UnitIsk))));
        w.Message(20, terms.Configuration);
    });

    internal static byte[] Admin(CorporationProject project) => Write(w =>
    {
        if (project.Draft.Freelance!.AccessList is { } group) w.Message(2, ProtoWriter.Identifier(group));
        else w.Bool(1, true);
    });

    internal static byte[] Age(FreelanceTerms terms) => Write(w =>
    {
        void Bound(int field, long? value)
        {
            if (value is null) w.Bool(field - 1, true);
            else
            {
                w.Tag(field, 0);
                w.Varint((ulong)value.Value);
            }
        }
        Bound(2, terms.MaxAge);
        Bound(4, terms.MinAge);
    });

    internal static void Counts(ProtoWriter w, FreelanceView row, int first)
    {
        w.Uint(first, (ulong)row.Committed);
        w.Uint(first + 1, (ulong)row.Total);
        w.Uint(first + 2, (ulong)row.Contributors);
    }
}
