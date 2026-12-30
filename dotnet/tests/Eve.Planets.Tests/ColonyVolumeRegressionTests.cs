using System.Reflection;
using Eve.Planets;

namespace Eve.Planets.Tests;

public sealed class ColonyVolumeRegressionTests
{
    private static readonly MethodInfo UsedVolume = typeof(Colony).GetMethod("UsedVolume", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("UsedVolume method not found");

    private static double Volume(Colony colony, Pin pin) => (double)UsedVolume.Invoke(colony, new object?[] { pin })!;

    private static Pin PinOf(int typeId) => new()
    {
        Id = 2,
        TypeId = typeId,
        Kind = PinKind.Launchpad,
        OwnerId = TestCatalog.ColonyOwner,
        State = 1,
    };

    private static PlanetCatalog Catalog(params double[] volumes) => new(
        volumes.Select((volume, i) => new Eve.Planets.TypeInfo(i + 1, 1, volume, 0, 10000, new Dictionary<int, double>()))
            .ToDictionary(t => t.TypeId),
        new Dictionary<int, Schematic>());

    [Fact]
    public void Used_volume_preserves_the_original_ordered_floating_point_sum_and_input_contents()
    {
        var catalog = Catalog(1e16, 1, -1e16, 0.005, 0.19, -0.0,
            BitConverter.Int64BitsToDouble(unchecked((long)0x7ff8000000001234UL)),
            double.PositiveInfinity, double.NegativeInfinity, 1e-300, 1e300);
        var colony = Fixtures.NewColony(catalog: catalog);
        var cases = new Dictionary<int, long>[]
        {
            new(),
            new() { [1] = 1, [2] = 1, [3] = 1 },
            new() { [1] = 1, [3] = 1, [2] = 1 },
            new() { [4] = 1_961_999, [5] = 1_000 },
            new() { [6] = 1 },
            new() { [7] = 1, [8] = 1, [9] = 1 },
            new() { [8] = 1, [9] = 1 },
            new() { [10] = long.MaxValue, [11] = long.MinValue },
        };
        var reinserted = new Dictionary<int, long> { [1] = 1, [2] = 1, [3] = 1 };
        reinserted.Remove(2);
        reinserted.Add(2, 1);

        foreach (var contents in cases.Append(reinserted))
        {
            var pin = PinOf(1);
            pin.Contents = contents;
            var before = contents.ToArray();
            var expected = contents.Sum(kv => catalog.Type(kv.Key).Volume * kv.Value);
            var actual = Volume(colony, pin);
            Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(actual));
            Assert.Same(contents, pin.Contents);
            Assert.Equal(before, pin.Contents.ToArray());
        }
    }

    [Fact]
    public void Used_volume_keeps_the_first_missing_type_and_null_source_errors()
    {
        var catalog = Catalog(0.005);
        var colony = Fixtures.NewColony(catalog: catalog);
        var pin = PinOf(1);
        pin.Contents = new() { [1] = 10, [999] = 1, [1000] = 1 };
        var missing = Assert.Throws<TargetInvocationException>(() => { _ = Volume(colony, pin); });
        var refusal = Assert.IsType<PlanetRefusal>(missing.InnerException);
        Assert.Equal("InvalidPinType", refusal.Key);
        Assert.Equal("unknown type 999", refusal.Message);

        pin.Contents = null!;
        var nullSource = Assert.Throws<TargetInvocationException>(() => { _ = Volume(colony, pin); });
        Assert.Equal("source", Assert.IsType<ArgumentNullException>(nullSource.InnerException).ParamName);
    }

    [Fact]
    public void Mixed_commodity_capacity_accepts_the_last_unit_and_refuses_the_next_without_mutating_stock()
    {
        var colony = Fixtures.NewColony();
        var pin = PinOf(TestCatalog.Launchpad);
        colony.Pins.Add(pin.Id, pin);

        colony.ImportToLaunchpad(pin.Id, TestCatalog.Water, 1_000);
        colony.ImportToLaunchpad(pin.Id, TestCatalog.AqueousLiquids, 1_961_999);
        colony.ImportToLaunchpad(pin.Id, TestCatalog.AqueousLiquids, 1);
        Assert.Equal(1_000L, pin.Contents[TestCatalog.Water]);
        Assert.Equal(1_962_000L, pin.Contents[TestCatalog.AqueousLiquids]);
        var before = pin.Contents.ToArray();
        Assert.Equal("CannotImportCapacityExceeded", Assert.Throws<PlanetRefusal>(() =>
            colony.ImportToLaunchpad(pin.Id, TestCatalog.AqueousLiquids, 1)).Key);
        Assert.Equal("CannotImportCapacityExceeded", Assert.Throws<PlanetRefusal>(() =>
            colony.ImportToLaunchpad(pin.Id, TestCatalog.Water, 1)).Key);
        Assert.Equal(before, pin.Contents.ToArray());
    }
}
