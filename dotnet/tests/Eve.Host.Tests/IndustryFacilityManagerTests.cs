using Eve.Host;
using Eve.Marshal;
using Xunit;

namespace Eve.Host.Tests;

public sealed class IndustryFacilityManagerTests
{
    [Fact]
    public void Facility_lookup_reads_both_station_and_structure_ids_from_a_marshaled_python_set()
    {
        var ids = PyValue.PythonSet([new PyInt(60_000_001), new PyLong(1_000_000_000_007)]);
        Assert.Equal([60_000_001L, 1_000_000_000_007L],
            CharacterServicesComposition.RequestedFacilityIds(MarshalCodec.Decode(MarshalCodec.Encode(ids))));
        Assert.Empty(CharacterServicesComposition.RequestedFacilityIds(PyValue.PythonSet([])));
    }

    [Fact]
    public void Facility_lookup_reads_each_requested_id_once_in_first_seen_order()
    {
        var ids = new PyList([new PyLong(42), new PyInt(7), new PyInt(42), new PyLong(7)]);
        Assert.Equal([42L, 7L], CharacterServicesComposition.RequestedFacilityIds(ids));
    }

    [Fact]
    public void Max_activity_modifiers_include_each_client_activity_with_its_cost_index()
    {
        var indexes = new Dictionary<int, decimal>
        {
            [1] = 0.11m,
            [3] = 0.12m,
            [4] = 0.13m,
            [5] = 0.14m,
            [8] = 0.15m,
            [9] = 0.16m,
        };

        var response = Assert.IsType<PyDict>(CharacterServicesComposition.ActivityModifiersPayload(indexes));
        Assert.Equal(indexes.Count, response.Entries.Count);
        foreach (var (activityId, expected) in indexes)
        {
            var row = Assert.Single(response.Entries, entry => entry.Key is PyInt key && key.Value == activityId);
            Assert.Equal((double)expected, Assert.IsType<PyReal>(row.Value).Value);
        }
    }
}
