using Eve.Dogma;
using Eve.Data;
using Eve.Sde;
using Eve.Services.Slash;
using Npgsql;

namespace Eve.Services.Dogma.Tests;

/// <summary>
/// <c>/dogmaupdate</c>: the reload reads the SDE again and the tables stay usable (the rig's SDE is the host's SDE). Without an SDE attached it says so.
/// </summary>
public class DogmaUpdateCommandTests
{
    [PgFact]
    public async Task Dogma_update_reloads_the_sde_tables_and_the_types_still_resolve()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Statics.EnsureTypesAsync([Rig.Cockroach]);
        var attributesBefore = rig.Statics.AttributeCount;
        var effectsBefore = rig.Statics.EffectCount;
        Assert.NotNull(rig.Statics.Type(Rig.Cockroach));

        var reply = await rig.SlashAsync(Rig.Session(null), "/dogmaupdate");

        Assert.Equal($"Dogma reloaded from the SDE: {attributesBefore} attributes, {effectsBefore} effects.", reply);
        Assert.NotNull(rig.Statics.Type(Rig.Cockroach));
        Assert.Equal(attributesBefore, rig.Statics.AttributeCount);
        Assert.NotNull(rig.Statics.Attribute(4));
    }

    [Fact]
    public async Task Dogma_update_refreshes_the_callers_cached_ship_attributes_after_reloading()
    {
        var session = Rig.Session(1001);
        var reloaded = false;
        long? refreshedCharacter = null;
        var commands = new DogmaUpdateCommands(
            new DogmaStatic([], [], []),
            (caller, character, _) =>
            {
                Assert.Same(session, caller);
                Assert.True(reloaded);
                refreshedCharacter = character;
                return Task.CompletedTask;
            },
            _ =>
            {
                reloaded = true;
                return Task.FromResult((12, 3));
            });

        var reply = await commands.RunAsync(session, CancellationToken.None);

        Assert.Equal("Dogma reloaded from the SDE: 12 attributes, 3 effects.", reply);
        Assert.Equal(1001, refreshedCharacter);
    }

    [PgFact]
    public async Task Dogma_update_changes_the_buff_definition_and_launcher_groups_used_after_reload()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Rig.Url!));
        var schema = $"dogma_reload_{Guid.NewGuid():N}";
        await using var create = source.CreateCommand($"CREATE SCHEMA {schema}");
        await create.ExecuteNonQueryAsync();
        try
        {
            foreach (var table in new[] { "dogmaAttributes", "dogmaEffects", "groups", "categories", "factions",
                "types", "typeDogma", "dbuffCollections", "typeLists" })
            {
                await using var setup = source.CreateCommand($"""CREATE TABLE {schema}."{table}" (ord bigint GENERATED ALWAYS AS IDENTITY, key text, doc jsonb)""");
                await setup.ExecuteNonQueryAsync();
            }
            await using var insert = source.CreateCommand($$"""
                INSERT INTO {{schema}}."dbuffCollections" (key, doc) VALUES
                    ('1', '{"operationName":"PostPercent","itemModifiers":[{"dogmaAttributeID":4}]}');
                INSERT INTO {{schema}}."dogmaEffects" (key, doc) VALUES
                    ('9001', '{"name":"useMissiles"}'), ('9002', '{"name":"missileLaunching"}');
                INSERT INTO {{schema}}."groups" (key, doc) VALUES
                    ('11', '{"categoryID":7}'), ('12', '{"categoryID":8}');
                INSERT INTO {{schema}}."types" (key, doc) VALUES
                    ('101', '{"groupID":11}'), ('102', '{"groupID":12}');
                INSERT INTO {{schema}}."typeDogma" (key, doc) VALUES
                    ('101', '{"dogmaEffects":[{"effectID":9001}],"dogmaAttributes":[{"attributeID":604,"value":12}]}'),
                    ('102', '{"dogmaEffects":[{"effectID":9002,"isDefault":true}]}');
                """);
            await insert.ExecuteNonQueryAsync();
            var statics = await DogmaStatic.LoadAsync(new SdeReader(source, schema));
            Assert.Equal(4, Assert.Single(statics.BuffCollections[1].ModifiersFor(10)).ModifiedAttributeId);
            Assert.Contains(11, statics.MissileLauncherGroups);

            await using var update = source.CreateCommand($$"""
                UPDATE {{schema}}."dbuffCollections" SET doc =
                    '{"operationName":"PostPercent","itemModifiers":[{"dogmaAttributeID":38}]}' WHERE key = '1';
                DELETE FROM {{schema}}."typeDogma" WHERE key = '101';
                """);
            await update.ExecuteNonQueryAsync();
            var reply = await new DogmaUpdateCommands(statics).RunAsync(Rig.Session(null), CancellationToken.None);

            Assert.StartsWith("Dogma reloaded from the SDE:", reply);
            Assert.Equal(38, Assert.Single(statics.BuffCollections[1].ModifiersFor(10)).ModifiedAttributeId);
            Assert.Empty(statics.MissileLauncherGroups);
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Dogma_update_without_an_sde_says_so()
    {
        var reply = await new DogmaUpdateCommands(new DogmaStatic([], [], [])).RunAsync(Rig.Session(null), CancellationToken.None);

        Assert.Equal("Dogma cannot be reloaded: the dogma tables were not loaded from an SDE.", reply);
    }
}
