using System.Globalization;
using Eve.Corporations;
using static Eve.Host.PublicGateway.SkillPlanWire;

namespace Eve.Host.PublicGateway;

internal static class CorporationProjectWire
{
    internal static byte[] Write(Action<ProtoWriter> fields)
    {
        var writer = new ProtoWriter();
        fields(writer);
        return writer.ToArray();
    }

    internal static ReadOnlyMemory<byte> Field(ReadOnlyMemory<byte> data, int number) => Message(data, number) ?? default;
    internal static byte[] Time(long ms) => GatewayEnvelope.Timestamp(DateTimeOffset.FromUnixTimeMilliseconds(ms));
    internal static long Milliseconds(ReadOnlyMemory<byte> timestamp) =>
        checked(VarintOf(timestamp, 1) * 1000 + VarintOf(timestamp, 2) / 1000000);

    public static bool InPeriod(ReadOnlyMemory<byte>? period, long at)
    {
        if (period is not { } span) return true;
        var start = Milliseconds(Field(span, 1));
        return at >= start && at < checked(start + Milliseconds(Field(span, 2)));
    }

    public static byte[] Page(IEnumerable<byte[]> rows, ReadOnlyMemory<byte>? page)
    {
        var size = int.MaxValue;
        var offset = 0;
        if (page is { } options)
        {
            if (VarintOf(options, 1) is > 0 and <= int.MaxValue and var requested) size = (int)requested;
            var token = StringOf(options, 2);
            if (token.Length != 0 && !int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out offset))
                throw new ProjectError(400, "invalid page token");
        }
        var writer = new ProtoWriter();
        using var entries = rows.Skip(offset).GetEnumerator();
        for (var i = 0; i < size; i++)
        {
            if (!entries.MoveNext()) return writer.ToArray();
            writer.Message(1, entries.Current);
        }
        if (entries.MoveNext())
            writer.Message(2, Write(next => next.String(1, ((long)offset + size).ToString(CultureInfo.InvariantCulture))));
        return writer.ToArray();
    }

    internal static decimal Currency(ReadOnlyMemory<byte> amount)
    {
        // eve_public.isk.Currency stores signed units and nanos with zigzag encoding.
        var units = VarintOf(amount, 1);
        var nanos = VarintOf(amount, 2);
        if (units < 0 || (units & 1) != 0 || nanos is < 0 or >= 2000000000 || (nanos & 1) != 0)
            throw new ProjectError(400, ProjectError.Reserve);
        return units / 2 + nanos / 2000000000m;
    }

    internal static byte[] Money(decimal amount) => Write(w =>
    {
        w.Uint(1, checked((ulong)amount * 2));
        w.Uint(2, (ulong)((amount % 1) * 2000000000m));
    });

    public static ProjectDraft Draft(ReadOnlyMemory<byte> data)
    {
        var configuration = Field(data, 4).ToArray();
        var method = ProjectContribution.Validate(configuration);
        if (method == 37) throw new ProjectError(400, "unsupported corporation delivery filter");
        var rewards = Messages(data, 8);
        if (rewards.Count > 1 || Message(data, 7) is not null || VarintOf(data, 5) != 0)
            throw new ProjectError(400, "unsupported rewards or initial progress");
        decimal unit = 0;
        if (rewards.Count == 1)
        {
            var amount = Field(Field(rewards[0], 2), 1);
            if (VarintOf(rewards[0], 1) != 1) throw new ProjectError(400, ProjectError.Reserve);
            unit = decimal.Round(Currency(amount), 2, MidpointRounding.AwayFromZero);
            if (unit <= 0) throw new ProjectError(400, ProjectError.Reserve);
        }
        double? multiplier = null;
        if (ProtoReader.Fields(data).FirstOrDefault(f => f.Number == 28) is { Number: 28 } scalar)
        {
            multiplier = BitConverter.UInt64BitsToDouble(scalar.Scalar);
            if (method != 30 || scalar.WireType != 1 || !double.IsFinite(multiplier.Value) || multiplier is < 0.1 or > 2)
                throw new ProjectError(400, "invalid coverage");
        }
        if (method == 30 && unit != 1) throw new ProjectError(400, ProjectError.Reserve);
        long? Limit(int field) => ProtoReader.Fields(data).Any(f => f.Number == field) ? VarintOf(data, field) : null;
        return new(StringOf(data, 1), StringOf(data, 2), VarintOf(data, 3), checked((int)VarintOf(data, 6)), configuration,
            unit, Message(data, 10) is { } due ? Milliseconds(due) : null, Limit(12), Limit(26), multiplier, method == 1);
    }

    public static byte[] Attributes(CorporationProject project) => Write(w =>
    {
        var draft = project.Draft;
        var organization = Write(o => o.Message(1, ProtoWriter.Identifier(project.CorporationId)));
        w.Message(1, Time(project.CreatedMs));
        w.String(2, draft.Name);
        w.Message(3, System.Text.Encoding.UTF8.GetBytes(draft.Description));
        w.Message(4, ProtoWriter.Identifier(project.CreatorId));
        w.Message(5, Write(p =>
        {
            p.Uint(1, (ulong)draft.Target);
            p.Uint(2, (ulong)project.Progress);
        }));
        w.Uint(6, (ulong)project.State);
        w.Message(7, draft.Configuration);
        w.Message(9, organization);
        if (project.FinishedMs is { } finished) w.Message(11, Time(finished));
        else w.Bool(10, true);
        w.Uint(12, (ulong)draft.Career);
        if (draft.UnitIsk > 0)
        {
            w.Message(13, Write(payment =>
            {
                payment.Message(1, EncodeIdentifier(project.Id));
                payment.Uint(2, 1);
                payment.Bool(4, true);
                payment.Message(5, organization);
                payment.Message(6, Write(capacity =>
                {
                    capacity.Uint(1, (ulong)draft.Target);
                    if (project.State == ProjectState.Active) capacity.Uint(2, (ulong)(draft.Target - project.Progress));
                }));
                payment.Message(7, Write(isk => isk.Message(1, Money(draft.UnitIsk))));
            }));
        }
        if (draft.DueMs is { } due) w.Message(15, Time(due));
        else w.Bool(14, true);
        w.Message(19, organization);
        w.Message(20, organization);
        if (draft.MemberLimit is { } limit) w.Uint(24, (ulong)limit);
        else w.Bool(23, true);
        if (draft.ContributionLimit is { } coverage) w.Uint(26, (ulong)coverage);
        else w.Bool(25, true);
        if (draft.Multiplier is { } scalar) w.Double(28, scalar);
        else w.Bool(27, true);
    });

    public static byte[] Summary(ProjectContributor contributor) => Write(w =>
    {
        w.Message(1, ProtoWriter.Identifier(contributor.CharacterId));
        w.Uint(2, (ulong)contributor.Progress);
        w.Message(3, EncodeIdentifier(contributor.ProjectId));
        if (contributor.Paid)
            w.Message(4, Write(earning => earning.Message(1, Write(quantity =>
            {
                quantity.Uint(1, (ulong)contributor.Unclaimed);
                quantity.Uint(2, (ulong)contributor.Redeemed);
            }))));
    });
}
