namespace Eve.Services.Space.Scanning;

/// <summary>A probe as a scan sees it: where it is, the range it scans at, its strength there, the deviation its range allows, and whether it can scan ships
/// (a combat probe, SDE attribute 1413).</summary>
public sealed record ScanProbe(long ProbeId, double[] Position, double ScanRangeMeters, double StrengthAtStep, double MaxDeviationMeters, bool CombatCapable);

/// <summary>Something a probe scan can find: its id, type and scan group, where it is, the signal strength it needs, and whether it is a cosmic signature (which
/// id of its result) and the facts of its dungeon.</summary>
public sealed record ScanTargetSite(
    long TargetId, int TypeId, int GroupId, int ScanGroupId, double[] Position, double RequiredStrength, bool IsSignature, int StrengthAttributeId = 0,
    string? Code = null, int? DungeonId = null, int? DungeonNameId = null, int? ArchetypeId = null, int? FactionId = null, int Difficulty = 1);

/// <summary>A result of a scan, as the client's rows carry it. <see cref="Perfect"/> is a result at 100%: its position is the target's own.</summary>
public sealed record ScanResultRow(
    long Id, int ScanGroupId, int GroupId, int TypeId, int StrengthAttributeId, long ItemId, double Certainty, double[] Position, double DeviationMeters,
    bool Perfect, string? Code = null, int? DungeonId = null, int? DungeonNameId = null, int? ArchetypeId = null, int? FactionId = null, int Difficulty = 1)
{
    /// <summary>What the client calls the result and a warp names it by: the code of a cosmic site, else the id.</summary>
    public string Key => Code ?? ItemKey(Id);

    internal static string ItemKey(long id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    internal ProbeGeometry? Geometry { get; init; }
}

internal abstract record ProbeGeometry;
internal sealed record ProbeSphere(double[] Center, double Radius) : ProbeGeometry;
internal sealed record ProbeCircle(double[] Center, double[] Normal, double Radius) : ProbeGeometry;
internal sealed record ProbePoints(double[] First, double[] Second) : ProbeGeometry;
internal sealed record ProbePoint(double[] Position) : ProbeGeometry;

/// <summary>What a scan found: the results, the targets that were looked for and not reached (the client drops them), and the results at 100%.</summary>
public sealed record ProbeScanOutcome(IReadOnlyList<ScanResultRow> Results, IReadOnlyList<long> AbsentTargets);

/// <summary>
/// the probes that reach it give a certainty (<see cref="ProbeScanMath.Certainty"/> times the spread of the probes); a target that no probe reaches is absent when
/// "the deviation of your scan will always be less than the distance shown").
/// </summary>
public static class ProbeScanEngine
{
    public static ProbeScanOutcome Compute(IReadOnlyList<ScanProbe> probes, IReadOnlyList<ScanTargetSite> targets, Random random)
    {
        var results = new List<ScanResultRow>();
        var absent = new List<long>();
        foreach (var target in targets)
        {
            var reaching = probes
                .Where(probe => target.IsSignature || probe.CombatCapable)
                .Select(probe => (probe, Coverage: ProbeScanMath.Coverage(
                    ProbeScanMath.Distance(probe.Position, target.Position), probe.ScanRangeMeters, probe.StrengthAtStep, target.RequiredStrength)))
                .Where(reach => reach.Coverage > 0)
                .ToList();
            var certainty = ProbeScanMath.Certainty(reaching.Select(reach => reach.Coverage).ToList())
                * ProbeScanMath.FormationQuality(reaching.Select(reach => (reach.probe.Position, reach.probe.ScanRangeMeters, reach.Coverage)).ToList());
            if (certainty <= 0)
            {
                if (!target.IsSignature)
                {
                    absent.Add(target.TargetId);
                }
                continue;
            }
            certainty = Math.Clamp(certainty, 0, 1);
            var strongest = reaching.OrderByDescending(reach => reach.Coverage).First().probe;
            if (certainty >= ProbeScanMath.ResultPerfect)
            {
                results.Add(Row(target, 1, target.Position, 0, true));
                continue;
            }
            // off the target by a random direction, by at most the maximum deviation, less the stronger the result
            var direction = RandomDirection(random);
            var reach = strongest.MaxDeviationMeters * (1 - certainty);
            double[] position = [target.Position[0] + direction[0] * reach, target.Position[1] + direction[1] * reach, target.Position[2] + direction[2] * reach];
            results.Add(Row(target, certainty, position, strongest.MaxDeviationMeters, false) with
            {
                Geometry = Measure(reaching.Select(reach => reach.probe.Position).ToArray(), position),
            });
        }
        return new ProbeScanOutcome(results, absent);
    }

    private static ScanResultRow Row(ScanTargetSite target, double certainty, double[] position, double deviation, bool perfect) => new(
        target.TargetId, target.ScanGroupId, target.GroupId, target.TypeId, target.StrengthAttributeId, target.TargetId, certainty, position, deviation, perfect,
        target.Code, target.DungeonId, target.DungeonNameId, target.ArchetypeId, target.FactionId, target.Difficulty);

    private static ProbeGeometry Measure(double[][] centers, double[] estimate)
    {
        if (centers.Length >= 4)
            return new ProbePoint(estimate);

        // Distances to one displaced estimate give consistent spheres even when the target is near their tangent.
        var origin = Point.Of(centers[0]);
        var offset = Point.Of(estimate) - origin;
        if (centers.Length == 1)
            return new ProbeSphere(centers[0], offset.Length);

        var axis = Point.Of(centers[1]) - origin;
        if (centers.Length == 3)
        {
            var other = Point.Of(centers[2]) - origin;
            if (other.Dot(other) > axis.Dot(axis))
                axis = other;
        }
        if (axis.Length <= 0.001)
            return new ProbeSphere(centers[0], offset.Length);

        var direction = axis / axis.Length;
        var projected = direction * offset.Dot(direction);
        var center = origin + projected;
        var radius = (offset - projected).Length;
        if (radius <= 0.001)
            return new ProbePoint(estimate);
        if (centers.Length == 3)
        {
            var plane = (Point.Of(centers[1]) - origin).Cross(Point.Of(centers[2]) - origin);
            if (plane.Length > 0.001 * axis.Length)
            {
                var normal = plane / plane.Length;
                var height = offset.Dot(normal);
                if (Math.Abs(height) > 0.001)
                    return new ProbePoints(estimate, (origin + offset - normal * (2 * height)).Coordinates());
                return new ProbePoint(estimate);
            }
        }
        return new ProbeCircle(center.Coordinates(), direction.Coordinates(), radius);
    }

    private readonly record struct Point(double X, double Y, double Z)
    {
        public static Point Of(double[] values) => new(values[0], values[1], values[2]);
        public double[] Coordinates() => [X, Y, Z];
        public double Dot(Point other) => X * other.X + Y * other.Y + Z * other.Z;
        public Point Cross(Point other) => new(Y * other.Z - Z * other.Y, Z * other.X - X * other.Z, X * other.Y - Y * other.X);
        public double Length => Math.Sqrt(Dot(this));
        public static Point operator +(Point a, Point b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Point operator -(Point a, Point b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Point operator *(Point a, double factor) => new(a.X * factor, a.Y * factor, a.Z * factor);
        public static Point operator /(Point a, double divisor) => new(a.X / divisor, a.Y / divisor, a.Z / divisor);
    }

    /// <summary>A unit vector in a random direction (uniform on the sphere).</summary>
    private static double[] RandomDirection(Random random)
    {
        var z = random.NextDouble() * 2 - 1;
        var angle = random.NextDouble() * 2 * Math.PI;
        var ring = Math.Sqrt(1 - z * z);
        return [ring * Math.Cos(angle), z, ring * Math.Sin(angle)];
    }
}
