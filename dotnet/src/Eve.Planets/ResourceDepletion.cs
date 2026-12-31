namespace Eve.Planets;

/// <summary>The shared pressure a successfully installed extractor program leaves on its resource layer.</summary>
public sealed record DepletionEvent(int ResourceTypeId, long ExpiryTime, double Radius, double Strength, Head[] Heads);

/// <summary>A planet's resource field at one simulation time, including pressure from every colony.</summary>
public sealed class ResourceDepletion(IResourceField baseline, long planetId, long time) : IResourceField
{
    private const double RecoveryTime = 96d * PlanetRules.Hour;
    private const int LayerHistory = 24;
    private const double PressureScale = 412.224;
    private readonly List<DepletionEvent> _events = [];
    private readonly Dictionary<int, List<(double Strength, double Spread, double X, double Y, double Z)>> _layers = [];

    public bool Changed { get; private set; }
    public IReadOnlyList<DepletionEvent> Events => _events;

    public void Load(IEnumerable<DepletionEvent> events)
    {
        foreach (var entry in events)
            if (Remaining(entry) >= 0.01)
                _events.Add(entry);
        Rebuild();
    }

    internal void Record(Pin ecu, TypeInfo type)
    {
        if (ecu.ProgramType is not { } resource || ecu.ExpiryTime is not { } expiry || ecu.Heads.Count == 0)
            return;

        Add(resource, expiry, ecu.HeadRadius, ecu.QtyPerCycle, [.. ecu.Heads], type);
        Changed = true;
        Rebuild();
    }

    /// <summary>
    /// Staff simulation: one head at each point extracts <c>Amount</c> per program, program after program, over the whole duration,
    /// which ends now.
    /// </summary>
    public void Simulate(int resource, TypeInfo extractor, long totalDuration, IEnumerable<(Head Head, double Amount, long Duration, double HeadRadius)> points)
    {
        var programs = new List<(long Expiry, Head Head, double Amount, double HeadRadius)>();
        foreach (var (head, amount, duration, headRadius) in points)
        {
            var count = totalDuration / duration;
            // only the last ones can stay in the layer's history
            for (var left = Math.Min(count, LayerHistory) - 1; left >= 0; left--)
                programs.Add((time - totalDuration % duration - left * duration, head, amount, headRadius));
        }
        foreach (var program in programs.OrderBy(program => program.Expiry))
        {
            Add(resource, program.Expiry, program.HeadRadius, program.Amount, [program.Head], extractor);
            Changed = true;
        }
        Rebuild();
    }

    private void Add(int resource, long expiry, double headRadius, double quantity, Head[] heads, TypeInfo type)
    {
        var radius = Math.Clamp(headRadius * Math.Max(1, type.Attr(PlanetAttr.ExtractorDepletionRange, 5)), headRadius, 0.45);
        var rate = Math.Max(0.1, type.Attr(PlanetAttr.ExtractorDepletionRate, 1));
        var capacity = Math.Max(1, PressureScale * type.Attr(PlanetAttr.EcuMaxVolume) * heads.Length);
        var strength = Math.Clamp(0.16 * rate * quantity / capacity, 0.01, 0.2);
        _events.Add(new(resource, expiry, radius, strength, heads));
        var excess = _events.Count(entry => entry.ResourceTypeId == resource) - LayerHistory;
        for (var i = 0; excess > 0 && i < _events.Count; i++)
        {
            if (_events[i].ResourceTypeId != resource) continue;
            _events.RemoveAt(i--);
            excess--;
        }
    }

    private double Remaining(DepletionEvent entry) => Math.Exp(-Math.Max(0d, time - (double)entry.ExpiryTime) / RecoveryTime);

    private void Rebuild()
    {
        _layers.Clear();
        foreach (var entry in _events)
        {
            if (!_layers.TryGetValue(entry.ResourceTypeId, out var layer))
                _layers[entry.ResourceTypeId] = layer = [];
            var strength = entry.Strength * Remaining(entry);
            foreach (var head in entry.Heads)
            {
                var (x, y, z) = new SurfacePoint(1, Math.Tau - head.Longitude, head.Latitude).Vector();
                layer.Add((strength, 2 * entry.Radius * entry.Radius, x, y, z));
            }
        }
    }

    public double PressureAt(long planet, int resource, double theta, double phi)
    {
        if (planet != planetId || !_layers.TryGetValue(resource, out var layer))
            return 0;

        var (x, y, z) = new SurfacePoint(1, theta, phi).Vector();
        var pressure = 0d;
        foreach (var head in layer)
        {
            var angle = Math.Acos(Math.Clamp(x * head.X + y * head.Y + z * head.Z, -1, 1));
            pressure += head.Strength * Math.Exp(-angle * angle / head.Spread);
        }
        return pressure;
    }

    public double ValueAt(long planet, int resource, double theta, double phi) =>
        Math.Max(0, baseline.ValueAt(planet, resource, theta, phi) - PressureAt(planet, resource, theta, phi));
}
