using Eve.Data;
using Eve.GameStore;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.CharacterInfo;
using Eve.Universe;
using Npgsql;

namespace Eve.Host.Tests;

public sealed class DuelChallengeRefusalTests
{
    private const long A = 90_000_001, B = 90_000_002, C = 90_000_003, Corporation = 98_000_001;

    [PgFact]
    public async Task A_challenge_that_cannot_be_offered_names_its_reason()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = $"duel_{Guid.NewGuid():N}"[..17];
        try
        {
            await using var store = new PersistenceStore(source, schema);
            await store.EnsureSchemaAsync();
            await using var owner = await OwnerSession.StartAsync(store, PersistenceRoles.World, schema);
            await using var cache = new GameStoreCache(store, owner,
                new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World, FlushDelay = TimeSpan.FromHours(1) });
            await cache.RecoverAsync();
            await cache.LoadAsync("crimewatchRuntime");
            var sessions = new CharacterSessions();
            var now = 1_800_000_000_000L;
            var region = 10_000_002;
            var personal = CharMgrPersonalData.Empty;
            foreach (var character in new[] { A, B, C })
            {
                var session = new ClientSession { SessionId = character, CharacterId = character };
                session.Set("corpid", new PyLong(Corporation));
                session.Set("solarsystemid", new PyInt(30_000_142));
                session.Set("solarsystemid2", new PyInt(30_000_142));
                sessions.Enter(character, session);
            }
            var callbacks = new PersistenceCrimewatchCallbacks(null!, store, cache, sessions,
                (_, _) => Task.FromResult(new Eve.Relations.Affiliation(Corporation, null, null)), () => now,
                (_, _) => ValueTask.FromResult<CharMgrPersonalData?>(personal),
                id => new SolarSystemInfo(id, "Jita", 20_000_020, region, 0.9));
            Task<long?> Offer(long from, long to) => callbacks.StartDuelChallengeAsync(from, to, Corporation, 0, default);
            async Task<string?> Refusal(long from, long to) =>
                (await Assert.ThrowsAsync<MachoWrappedException>(() => Offer(from, to))).Error.UserErrorMessage;

            sessions.Of(B)!.Set("structureid", new PyLong(1_990_000_001));
            Assert.Equal("DuelChallengeFailNoSesssionForTarget", await Refusal(A, B));
            sessions.Of(B)!.Set("structureid", PyNone.Instance);

            region = 10_001_004;
            Assert.Null(await Offer(A, B));
            region = 10_000_002;

            personal = CharMgrPersonalData.Empty with { BlockedSenders = [A] };
            Assert.Equal("DuelChallengeFailBlockedByTarget", await Refusal(A, B));
            personal = CharMgrPersonalData.Empty with
            {
                CharacterSettings = new Dictionary<string, PyValue> { ["autoRejectDuelInvitations"] = new PyStr("1") },
            };
            Assert.Equal("DuelChallengeFailBlockedByTarget", await Refusal(A, B));
            personal = CharMgrPersonalData.Empty;

            Assert.NotNull(await Offer(A, B));
            Assert.Equal("DuelChallengeFailTooManyOutgoingRequests", await Refusal(A, C));
            Assert.Equal("DuelChallengeFailTooManyIncomingRequests", await Refusal(C, B));
            now += 120_000;
            Assert.NotNull(await Offer(C, B));
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
