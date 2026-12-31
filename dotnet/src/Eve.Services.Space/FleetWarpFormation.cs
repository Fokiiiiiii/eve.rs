using Eve.Macho;
using Eve.Marshal;
using Eve.Space;

namespace Eve.Services.Space;

internal static class FleetWarpFormation
{
    internal const int FormationSkillTypeId = 57317;
    internal const int FormationDistanceSkillTypeId = 57318;

    internal static FleetFormationSettings? Parse(PyValue? value)
    {
        var fields = value switch
        {
            PyDict dictionary => dictionary.Entries,
            PyObjectEx objectEx => objectEx.Dict,
            _ => null,
        };
        double? Field(string name)
        {
            if (fields is null) return null;
            foreach (var entry in fields)
            {
                if (JsSemantics.PlainText(entry.Key) == name)
                {
                    return entry.Value switch
                    {
                        PyInt integer => integer.Value,
                        PyLong integer => integer.Value,
                        PyReal real => real.Value,
                        _ => null,
                    };
                }
            }
            return null;
        }

        var rawType = Field("formationType");
        if (fields is null || rawType is not { } type || !double.IsFinite(type)
            || type != Math.Truncate(type) || type is < 0 or > 5)
        {
            return null;
        }

        var spacing = Spacing(Field("formationSpacing"));
        var size = Size(Field("formationSize"));
        return new FleetFormationSettings(
            (int)type,
            spacing,
            size,
            spacing == 10_000 ? 5 : (int)(spacing / 1_000) - 1,
            size == 100_000 ? 5 : (int)(size / 10_000) - 1);
    }

    internal static WarpCoordinates? Destination(
        FleetFormationSettings settings,
        int followerIndex,
        int followerCount,
        WarpCoordinates commanderStart,
        WarpCoordinates landingPoint,
        WarpCoordinates? followerStart)
    {
        if (settings.Type == 5)
        {
            if (followerStart is not { } current) return null;
            var relativeOffset = new Vector(
                current.X - commanderStart.X,
                current.Y - commanderStart.Y,
                current.Z - commanderStart.Z);
            var distance = Length(relativeOffset);
            if (distance > 200_000)
                relativeOffset = Scale(relativeOffset, 200_000 / distance);
            return Add(landingPoint, relativeOffset);
        }
        if (followerCount <= 0 || followerIndex < 0 || followerIndex >= followerCount)
        {
            return null;
        }

        if (settings.Type == 0)
            return PointDestinations(followerCount, commanderStart, landingPoint, commanderStart.Radius ?? 0, 0)[followerIndex];

        var (right, up, forward) = Basis(commanderStart, landingPoint);
        var spacing = settings.SpacingMeters;
        Vector layoutOffset = settings.Type switch
        {
            1 => SphereOffset(followerIndex, followerCount, settings.SizeMeters),
            2 => GridOffset(followerIndex, followerCount, spacing, wall: false),
            3 => GridOffset(followerIndex, followerCount, spacing, wall: true),
            4 => ArrowOffset(followerIndex, spacing),
            _ => default,
        };
        var worldOffset = Add(Add(Scale(right, layoutOffset.X), Scale(up, layoutOffset.Y)), Scale(forward, layoutOffset.Z));
        return Add(landingPoint, worldOffset);
    }

    private static double Spacing(double? raw) => raw switch
    {
        100 => 1_000,
        101 => 2_000,
        102 => 3_000,
        103 => 4_000,
        104 => 5_000,
        20 => 10_000,
        { } metres when metres == 10_000 || metres is >= 1_000 and <= 5_000 && metres % 1_000 == 0 => metres,
        { } kilometres when kilometres is 1 or 2 or 3 or 4 or 5 or 10 => kilometres * 1_000,
        _ => 1_000,
    };

    private static double Size(double? raw) => raw switch
    {
        20 => 10_000,
        21 => 20_000,
        22 => 30_000,
        105 => 40_000,
        106 => 50_000,
        107 => 100_000,
        { } metres when metres == 100_000 || metres is >= 10_000 and <= 50_000 && metres % 10_000 == 0 => metres,
        { } kilometres when kilometres is 10 or 30 or 40 or 50 or 100 => kilometres * 1_000,
        _ => 10_000,
    };

    internal static bool Available(
        FleetFormationSettings settings,
        int formationSkillLevel,
        int distanceSkillLevel)
    {
        formationSkillLevel = Math.Clamp(formationSkillLevel, 0, 5);
        distanceSkillLevel = Math.Clamp(distanceSkillLevel, 0, 5);
        return settings.Type is >= 0 and <= 5
            && settings.Type <= formationSkillLevel
            && (settings.Type is not (>= 1 and <= 4) || settings.SizeSkillLevel <= distanceSkillLevel)
            && (settings.Type is not (>= 2 and <= 4) || settings.SpacingSkillLevel <= distanceSkillLevel);
    }

    private static Vector SphereOffset(int index, int count, double radius)
    {
        var latitude = Math.Asin(1 - (2.0 * index + 1) / count);
        var longitude = index * Math.PI * (3 - Math.Sqrt(5));
        return Scale(new Vector(Math.Cos(latitude) * Math.Cos(longitude), Math.Sin(latitude),
            Math.Cos(latitude) * Math.Sin(longitude)), radius);
    }

    internal static WarpCoordinates[] PointDestinations(int count, WarpCoordinates origin, WarpCoordinates landing,
        double largestHullRadius, double rotation)
    {
        if (count <= 0) return [];
        int extent = (int)Math.Ceiling((Math.Sqrt(count + 1.0) - 1) / 2);
        var axis = Enumerable.Range(-extent, 2 * extent + 1);
        var slots =
            from y in axis
            from x in axis
            where x != 0 || y != 0
            orderby Math.Max(Math.Abs(x), Math.Abs(y)), x * x + y * y, y, x
            select (x, y);

        var (right, up, _) = Basis(origin, landing);
        double cosine = Math.Cos(rotation);
        double sine = Math.Sin(rotation);
        double spacing = Math.Max(500, 2 * largestHullRadius + 100);
        return slots.Take(count).Select(slot => Add(landing,
            Add(Scale(right, (slot.x * cosine - slot.y * sine) * spacing),
                Scale(up, (slot.x * sine + slot.y * cosine) * spacing)))).ToArray();
    }

    private static (Vector Right, Vector Up, Vector Forward) Basis(WarpCoordinates origin, WarpCoordinates landing)
    {
        var forward = Unit(new Vector(landing.X - origin.X, landing.Y - origin.Y, landing.Z - origin.Z)) ?? new Vector(1, 0, 0);
        var worldUp = Math.Abs(forward.Y) <= 0.99 ? new Vector(0, 1, 0) : new Vector(1, 0, 0);
        var right = Unit(Cross(worldUp, forward)) ?? new Vector(1, 0, 0);
        return (right, Cross(forward, right), forward);
    }

    private static Vector GridOffset(
        int index,
        int count,
        double spacing,
        bool wall)
    {
        var width = (int)Math.Ceiling(Math.Sqrt(count));
        var row = Math.DivRem(index, width, out var column);
        var horizontal = spacing * (column - (width - 1) * 0.5);
        var vertical = row * spacing;
        return wall ? new Vector(horizontal, vertical, 0) : new Vector(horizontal, 0, vertical);
    }

    private static Vector ArrowOffset(int index, double spacing)
    {
        var leg = (1 + index / 2) * spacing;
        return new Vector((index & 1) == 0 ? leg : -leg, 0, -leg);
    }

    private static WarpCoordinates Add(WarpCoordinates point, Vector offset) =>
        point with { X = point.X + offset.X, Y = point.Y + offset.Y, Z = point.Z + offset.Z };

    private static Vector Add(Vector left, Vector right) =>
        new(left.X + right.X, left.Y + right.Y, left.Z + right.Z);

    private static double Length(Vector value) =>
        Math.Sqrt(value.X * value.X + value.Y * value.Y + value.Z * value.Z);

    private static Vector? Unit(Vector value)
    {
        var length = Length(value);
        return length == 0 || !double.IsFinite(length)
            ? null
            : new Vector(value.X / length, value.Y / length, value.Z / length);
    }

    private static Vector Cross(Vector a, Vector b) =>
        new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

    private static Vector Scale(Vector value, double factor) =>
        new(value.X * factor, value.Y * factor, value.Z * factor);

    private readonly record struct Vector(double X, double Y, double Z);
}
