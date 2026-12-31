using System.Text.Json.Nodes;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Host.Tests;

public sealed class PersistenceStructureHangarViewRpcTests
{
    [Fact]
    public async Task A_profile_that_structures_use_is_not_deleted()
    {
        static JsonObject Structure(bool destroyed) => new()
        {
            ["ownerCorpID"] = 98_000_001, ["profileID"] = 7, ["destroyedAt"] = destroyed ? 1 : 0,
        };
        Task<JsonObject> ReadTable(string table, CancellationToken _) => Task.FromResult(table == "structures"
            ? new JsonObject { ["1"] = Structure(false), ["2"] = Structure(false), ["3"] = Structure(true) }
            : new JsonObject { ["profilesByID"] = new JsonObject { ["7"] = new JsonObject { ["profileID"] = 7, ["corporationID"] = 98_000_001 } } });

        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            new PersistenceStructureProfilesRpcBackend(ReadTable, null!, null!).DeleteProfileAsync(98_000_001, 7, default).AsTask());

        Assert.Equal(MachoErrors.UserErrorPayload("CannotDeleteStructureProfileInUse", [new(new PyStr("numStructures"), new PyInt(2))]),
            refused.Error.Payload);
    }

    [Fact]
    public async Task Hangar_view_service_returns_the_persisted_state_through_its_callback()
    {
        const long structureId = 30_000_142;
        var reads = new List<string>();
        Task<JsonObject> ReadTable(string table, CancellationToken _)
        {
            reads.Add(table);
            return Task.FromResult(table == "structures"
                ? new JsonObject
                {
                    [structureId.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
                    {
                        ["state"] = 1,
                        ["upkeepState"] = 2,
                    },
                }
                : new JsonObject());
        }

        var backend = new PersistenceStructureProfilesRpcBackend(ReadTable, null!, null!);
        var callbacks = new StructureRpcCallbacks
        {
            GetMyHangarViewStateAsync = (call, id) =>
                backend.GetMyHangarViewStateAsync(id, call.Cancellation),
        };
        var service = new StructureRpcService("structureHangarViewMgr", callbacks);
        var session = new ClientSession();
        session.Set("structureid", new PyInt(structureId));

        var result = Assert.IsType<PyObjectEx>(await ((IService)service).CallAsync(new ServiceCall
        {
            Method = "GetMyHangarViewState",
            Args = [],
            Session = session,
            Cancellation = CancellationToken.None,
        }));

        Assert.Equal(ObjectExKind.Ex2, result.Kind);
        Assert.Equal(["structures"], reads);
    }
}
