using Eve.Corporations;
using static Eve.Host.PublicGateway.SkillPlanWire;
using static Eve.Host.PublicGateway.CorporationProjectWire;

namespace Eve.Host.PublicGateway;

// The activity and its matchers have no wallet, membership or reward policy.
internal sealed record ProjectContribution(int Method, long Amount, long System = 0, long Type = 0, long Group = 0,
    long Character = 0, long Corporation = 0, long Alliance = 0, long Faction = 0, long Constellation = 0,
    long Region = 0, long Facility = 0, long OfficeFolder = 0, bool Corporate = false, bool Capsule = false, long AttackingFaction = 0)
{
    private static ProjectError Invalid() => new(400, "unsupported contribution method or filter");

    public static int Validate(byte[] configuration)
    {
        var fields = ProtoReader.Fields(configuration);
        if (fields is not [{ WireType: 2 } method]) throw Invalid();
        if (method.Number == 1 && method.Bytes.IsEmpty) return 1;
        // Evaluate every selector, including all alternatives of a set, before accepting the project.
        _ = new ProjectContribution(method.Number, 0).Matches(method);
        return method.Number;
    }

    internal static int Kind(byte[] configuration) => Kind(ProtoReader.Fields(configuration).Single().Number);

    private static int Kind(int field) => field switch { 5 => 25, 6 => 27, 9 => 32, 10 => 33, 17 => 29, 31 => 3, 34 => 7, 35 => 8, 37 => 2, _ => field };

    public long Count(ProjectDraft draft)
    {
        var config = ProtoReader.Fields(draft.Configuration).Single();
        var kind = Kind(config.Number);
        if (kind != Method || !Matches(config)) return 0;
        return Method == 30 ? (long)Math.Min(long.MaxValue, decimal.Floor(Amount * (decimal)(draft.Multiplier ?? 1))) : Amount;
    }

    private static bool Choice(ReadOnlyMemory<byte> data, int any, params long[] values)
    {
        if (ProtoReader.Fields(data) is not [var field]) throw Invalid();
        if (field.Number == any && field is { WireType: 0, Scalar: 1 }) return true;
        var index = field.Number - any - 1;
        if (index < 0 || index >= values.Length || field.WireType != 2 || VarintOf(field.Bytes, 1) is not > 0)
            throw Invalid();
        return values[index] == VarintOf(field.Bytes, 1);
    }

    private static bool Set(ReadOnlyMemory<byte> data, int repeated, params long[] values)
    {
        if (ProtoReader.Fields(data) is not [var option]) throw Invalid();
        if (option is { Number: 1, WireType: 0, Scalar: 1 }) return true;
        if (option is not { Number: 2, WireType: 2 }) throw Invalid();
        var entries = Messages(option.Bytes, repeated);
        if (entries.Count == 0) throw Invalid();
        var matched = false;
        foreach (var entry in entries)
        {
            if (values.Length == 1)
            {
                var id = VarintOf(entry, 1);
                if (id <= 0) throw Invalid();
                matched |= values[0] == id;
            }
            else matched |= Choice(entry, 0, values);
        }
        return matched;
    }

    private bool Matches(ProtoField config)
    {
        var data = config.Bytes;
        ReadOnlyMemory<byte> Single(int number) => Messages(data, number) is [var item] ? item : throw Invalid();
        bool Systems() => Set(Field(data, 1), 4, System, Constellation, Region);
        bool Ships() => Systems() & Set(Field(data, 2), 3, Type, Group) & Set(Field(data, 3), 1, Character, Corporation, Alliance, Faction);
        bool SingleShip(ReadOnlyMemory<byte> item) => Choice(Field(item, 1), 1, System) & Choice(Field(item, 2), 1, Type)
            & Choice(Field(item, 3), 1, Character, Corporation, Alliance, Faction);
        switch (config.Number)
        {
            case 2:
                var delivery = Single(1);
                var item = VarintOf(Field(delivery, 1), 1);
                if (item <= 0) throw Invalid();
                if (VarintOf(delivery, 2) == 1 && Message(delivery, 3) is null) return item == Type;
                var office = VarintOf(Field(delivery, 3), 1);
                if (office <= 0 || VarintOf(delivery, 2) != 0) throw Invalid();
                return item == Type && (office == Facility || office == OfficeFolder);
            case 3: return Choice(Single(1), 3, System);
            case 5:
                var ore = Single(1);
                return Choice(Write(w => CopyChoice(w, ore, 1, 2)), 1, System) & Choice(Write(w => CopyChoice(w, ore, 3, 4)), 3, Type);
            case 6:
            case 9:
            case 10: return SingleShip(Single(4));
            case 7:
            case 8:
                var complex = Single(4);
                return Choice(Field(complex, 1), 1, Faction) & Choice(Field(complex, 2), 1, System) & Choice(Field(complex, 3), 1, Type);
            case 12:
                var signature = Single(3);
                return Choice(Field(signature, 1), 1, Type) & Choice(Field(signature, 2), 1, System);
            case 14:
                var job = Single(3);
                var owner = ProtoReader.Fields(Field(job, 2)) switch
                {
                    [{ Number: 1, Scalar: 1 }] => !Corporate,
                    [{ Number: 2, Scalar: 1 }] => Corporate,
                    _ => throw Invalid(),
                };
                return owner & Choice(Field(job, 3), 1, Facility, Facility) & Choice(Field(job, 4), 1, Type);
            case 16: return Choice(Field(Single(1), 1), 1, System);
            case 17: return Choice(Field(Single(1), 1), 1, Corporation);
            case 18: return SingleShip(Single(1));
            case 37: return Set(Field(data, 1), 3, Type, Group) & Set(Field(data, 2), 1, Facility, Facility);
            case 31: return Systems();
            case 34:
            case 35:
                return Set(Field(data, 1), 1, config.Number == 34 ? AttackingFaction : Faction)
                    & Set(Field(data, 2), 4, System, Constellation, Region) & Set(Field(data, 3), 1, Type);
            case 25: return Systems() & Set(Field(data, 2), 3, Type, Group);
            case 26:
            case 27:
            case 32:
            case 33: return Ships();
            case 29: return Set(Field(data, 1), 1, Corporation);
            case 30:
                var conflict = ProtoReader.Fields(Field(data, 4)) switch
                {
                    [{ Number: 1, Scalar: 1 }] => true,
                    [{ Number: 2, Scalar: 1 }] => Character > 0,
                    [{ Number: 3, Scalar: 1 }] => Character == 0,
                    _ => throw Invalid(),
                };
                return Ships() & conflict & (!Capsule || VarintOf(data, 5) != 0);
            default: throw Invalid();
        }
    }

    private static void CopyChoice(ProtoWriter writer, ReadOnlyMemory<byte> source, int any, int specific)
    {
        writer.Uint(any, (ulong)VarintOf(source, any));
        if (Message(source, specific) is { } id) writer.Message(specific, id.ToArray());
    }
}
