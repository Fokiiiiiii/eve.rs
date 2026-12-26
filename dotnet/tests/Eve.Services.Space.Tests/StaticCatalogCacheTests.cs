using Eve.Dogma;
using Eve.Inventory;
using Eve.Sde;
using Eve.Ships;
using Npgsql;

namespace Eve.Services.Space.Tests;

public sealed class StaticCatalogCacheTests
{
    [Fact]
    public async Task Definition_factory_keeps_lazy_types_and_the_reader_local_to_each_session()
    {
        await using var source = NpgsqlDataSource.Create("Host=localhost");
        var seed = new TypeDef(Rig.Cockroach, 1, 1, new Dictionary<int, double>(), []);
        var attribute = new AttributeDef(1, "sample", 0, true, false, 1);
        var definitions = new DogmaStatic([attribute], [], [seed]);
        var create = definitions.CreateSessionFactory();
        var first = create(new SdeReader(source));
        var second = create(new SdeReader(source));

        Assert.Same(attribute, first.Attribute(1));
        Assert.Same(attribute, second.Attribute(1));
        Assert.Same(seed, definitions.Type(Rig.Cockroach));
        Assert.NotSame(first, second);
        Assert.NotSame(definitions, first);
        Assert.Null(first.Type(Rig.Cockroach));
        Assert.Null(second.Type(Rig.Cockroach));
    }

    [Fact]
    public void Fresh_schema_batch_preserves_item_migrations_and_uses_only_the_requested_suffix()
    {
        var sql = Rig.SchemaSql("abc123");
        Assert.DoesNotContain("_rigsuffix", sql);
        Assert.Equal(10, sql.Split("CREATE SCHEMA ").Length - 1);
        Assert.Contains("CREATE SCHEMA \"pi_abc123\";", sql);
        Assert.DoesNotContain("pi_abc123", Rig.SchemaSql("def456"));
        Assert.Throws<ArgumentException>(() => Rig.SchemaSql("bad-name"));
        foreach (var migration in PgSpaceItemStore.MigrationSet().Concat(PgItemStore.MigrationSet()))
        {
            Assert.Contains(migration.Sql, sql);
            Assert.Contains($"VALUES ('{migration.Name}')", sql);
        }
    }

    [PgFact]
    public async Task Rigs_share_catalogs_but_not_loaded_types_characters_or_schema_lifetimes()
    {
        await using var second = await Rig.CreateAsync();
        await using (var first = await Rig.CreateAsync())
        {
            Assert.Same(first.Stations, second.Stations);
            Assert.Same(first.Systems, second.Systems);
            Assert.NotSame(first.Statics, second.Statics);
            Assert.NotEqual(first.InventorySchema, second.InventorySchema);
            var created = await first.NewCharacterAsync();
            Assert.NotNull(first.Statics.Type(Rig.Cockroach));
            Assert.Null(second.Statics.Type(Rig.Cockroach));
            Assert.Null(await second.Items.GetAsync(created.ShipId));
        }

        Assert.Empty(await PgItemStore.MigrateAsync(second.Source, second.InventorySchema));
        Assert.Empty(await PgSpaceItemStore.MigrateAsync(second.Source, second.SpaceSchema));
        var other = await second.NewCharacterAsync();
        Assert.NotNull(await second.Items.GetAsync(other.ShipId));
    }
}
