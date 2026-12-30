using Npgsql;

namespace Eve.Characters.Tests;

public sealed class CharacterTitleConcurrencyTests
{
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly PgSchemas schemas;
        public NpgsqlDataSource Source => schemas.Source;
        public string Schema => schemas.CharactersSchema;
        public CharacterTitleStore Store => new(Source, Schema);
        public long First { get; private set; }
        public long Second { get; private set; }
        private Fixture(PgSchemas schemas) => this.schemas = schemas;
        public static async Task<Fixture> CreateAsync(CancellationToken ct)
        {
            var f = new Fixture(await PgSchemas.CreateAsync());
            try
            {
                await using var c = await f.Source.OpenConnectionAsync(ct);
                await using var tx = await c.BeginTransactionAsync(ct);
                f.First = await f.schemas.Characters.InsertAsync(c, tx, Pilot("Title Local First"), ct);
                f.Second = await f.schemas.Characters.InsertAsync(c, tx, Pilot("Title Local Second"), ct);
                await tx.CommitAsync(ct);
                return f;
            }
            catch
            {
                await f.DisposeAsync();
                throw;
            }
        }
        private static NewCharacter Pilot(string name) =>
            new(1, name, Gender: 1, RaceId: 1, BloodlineId: 1, AncestryId: 10, SchoolId: 35, TypeId: 1373,
                CorporationId: 1000006, FactionId: 500001, StationId: 60000610, SolarSystemId: 30002775,
                ConstellationId: 20000406, RegionId: 10000033, DollInfo: null, PortraitInfo: null);
        public ValueTask DisposeAsync() => schemas.DisposeAsync();
    }

    private static async Task Run(NpgsqlConnection c, NpgsqlTransaction? tx, string sql, CancellationToken ct, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, c, tx);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<int> WaitForBlock(Fixture f, int blocker, Task pending, CancellationToken ct)
    {
        await using var c = await f.Source.OpenConnectionAsync(ct);
        while (true)
        {
            await using var cmd = new NpgsqlCommand("SELECT pid FROM pg_stat_activity WHERE $1 = ANY(pg_blocking_pids(pid)) LIMIT 1", c);
            cmd.Parameters.AddWithValue(blocker);
            if (await cmd.ExecuteScalarAsync(ct) is int pid) return pid;
            Assert.False(pending.IsCompleted, "Operation completed before expected lock wait");
            await Task.Delay(20, ct);
        }
    }

    [PgFact]
    public async Task Revoke_first_returns_false_without_foreign_key_error()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        await using var f = await Fixture.CreateAsync(ct);
        var store = f.Store;
        var target = Guid.NewGuid();
        var previous = Guid.NewGuid();
        Assert.True(await store.GrantAsync(f.First, target, 1, ct));
        Assert.True(await store.GrantAsync(f.First, previous, 1, ct));
        Assert.True(await store.GrantAsync(f.Second, target, 1, ct));
        Assert.True(await store.EquipAsync(f.First, previous, ct));
        Assert.True(await store.EquipAsync(f.Second, target, ct));
        await using var c = await f.Source.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await Run(c, tx, $"DELETE FROM {f.Schema}.character_titles WHERE character_id = $1 AND title_id = $2", ct, f.First, target);
        var equip = store.EquipAsync(f.First, target, ct);
        try { await WaitForBlock(f, c.ProcessID, equip, ct); }
        finally { await tx.CommitAsync(CancellationToken.None); }
        Assert.False(await equip);
        Assert.Equal(previous, await store.EquippedAsync(f.First, ct));
        Assert.Equal(target, await store.EquippedAsync(f.Second, ct));
        Assert.Equal(new[]{previous}, await store.OwnedAsync(f.First, 0, 10, ct));
    }

    [PgFact]
    public async Task Equip_first_then_revoke_cascades_only_target()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        await using var f = await Fixture.CreateAsync(ct);
        var store = f.Store;
        var target = Guid.NewGuid();
        var other = Guid.NewGuid();
        Assert.False(await store.EquipAsync(f.First, target, ct));
        Assert.True(await store.GrantAsync(f.First, target, 1, ct));
        Assert.True(await store.GrantAsync(f.First, other, 1, ct));
        Assert.True(await store.GrantAsync(f.Second, target, 1, ct));
        Assert.True(await store.EquipAsync(f.First, target, ct));
        Assert.True(await store.EquipAsync(f.Second, target, ct));
        Assert.Equal((true,true), await store.RevokeWithEquipmentAsync(f.First, target, ct));
        Assert.Null(await store.EquippedAsync(f.First, ct));
        Assert.Equal(target, await store.EquippedAsync(f.Second, ct));
        Assert.Equal(new[]{other}, await store.OwnedAsync(f.First, 0, 10, ct));
        Assert.True(await store.EquipAsync(f.First, other, ct));
    }

    [PgFact]
    public async Task In_progress_equip_then_revoke_reports_cascade_consistently()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        await using var f = await Fixture.CreateAsync(ct);
        var store = f.Store;
        var target = Guid.NewGuid();
        var before = Guid.NewGuid();
        Assert.True(await store.GrantAsync(f.First, target, 1, ct));
        Assert.True(await store.GrantAsync(f.First, before, 1, ct));
        Assert.True(await store.EquipAsync(f.First, before, ct));
        await using var gate = await f.Source.OpenConnectionAsync(ct);
        var key = BitConverter.ToInt64(Guid.NewGuid().ToByteArray());
        await Run(gate, null, $"""
            CREATE FUNCTION {f.Schema}.gate_equip() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN PERFORM pg_advisory_xact_lock({key}::bigint); RETURN NEW; END; $$;
            CREATE TRIGGER zz_gate_equip AFTER INSERT OR UPDATE ON {f.Schema}.character_equipped_titles
            FOR EACH ROW EXECUTE FUNCTION {f.Schema}.gate_equip();
            """, ct);
        await using var gateTx = await gate.BeginTransactionAsync(ct);
        await Run(gate, gateTx, "SELECT pg_advisory_xact_lock($1)", ct, key);
        var equip = store.EquipAsync(f.First, target, ct);
        Task<(bool Removed,bool WasEquipped)>? revoke = null;
        try
        {
            var equipPid = await WaitForBlock(f, gate.ProcessID, equip, ct);
            revoke = store.RevokeWithEquipmentAsync(f.First, target, ct);
            await WaitForBlock(f, equipPid, revoke, ct);
        }
        finally { await gateTx.CommitAsync(CancellationToken.None); }
        Assert.True(await equip);
        Assert.Equal((true,true), await revoke!);
        Assert.Null(await store.EquippedAsync(f.First, ct));
        Assert.Equal(new[]{before}, await store.OwnedAsync(f.First, 0, 10, ct));
    }


    [PgFact]
    public async Task Cancelled_wait_does_not_remove_title_or_block_unrelated_title()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        await using var f = await Fixture.CreateAsync(ct);
        var store = f.Store;
        var target = Guid.NewGuid();
        var other = Guid.NewGuid();
        Assert.True(await store.GrantAsync(f.First, target, 1, ct));
        Assert.True(await store.GrantAsync(f.Second, other, 1, ct));
        Assert.True(await store.EquipAsync(f.First, target, ct));
        await using var c = await f.Source.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await Run(c, tx, $"SELECT 1 FROM {f.Schema}.character_titles WHERE character_id = $1 AND title_id = $2 FOR UPDATE", ct, f.First, target);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var revoke = store.RevokeWithEquipmentAsync(f.First, target, cancel.Token);
        try
        {
            await WaitForBlock(f, c.ProcessID, revoke, ct);
            Assert.True(await store.EquipAsync(f.Second, other, ct));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await revoke);
        }
        finally { await tx.RollbackAsync(CancellationToken.None); }
        Assert.Equal(target, await store.EquippedAsync(f.First, ct));
        Assert.Equal(other, await store.EquippedAsync(f.Second, ct));
        Assert.Equal(new[]{target}, await store.OwnedAsync(f.First, 0, 10, ct));
        Assert.Equal((false,false), await store.RevokeWithEquipmentAsync(f.First, Guid.NewGuid(), ct));
        Assert.Equal(target, await store.EquippedAsync(f.First, ct));
    }

}
