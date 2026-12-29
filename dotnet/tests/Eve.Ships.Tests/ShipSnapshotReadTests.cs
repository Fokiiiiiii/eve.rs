using System.Collections.Concurrent;
using System.Diagnostics;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;

namespace Eve.Ships.Tests;

public sealed class ShipSnapshotReadTests
{
    [PgFact]
    public async Task Fitting_snapshot_loads_modules_weapon_banks_and_hull_damage_in_one_database_execution()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var ship = character.ShipId;
        var master = ship + 1;
        var online = ship + 2;
        var offline = ship + 3;
        var damaged = new ModuleCondition(0.3, 0.2, 0.7, true);
        var hull = new ShipCondition(0.4, 0.3, 0.2, 0.1, false);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Modules.SetAsync(connection, transaction, online, ItemState.Online);
            await rig.Modules.SetAsync(connection, transaction, offline, ItemState.Offline);
            await transaction.CommitAsync();
        }
        await rig.Modules.SetModuleConditionsAsync(new Dictionary<long, ModuleCondition> { [offline] = damaged });
        await rig.Modules.SetShipConditionAsync(ship, hull);
        await rig.Modules.UpdateWeaponBanksAsync(ship, _ => new Dictionary<long, IReadOnlyList<long>>
        {
            [master] = [offline, online],
        });

        long[] moduleIds = [master, online, offline, offline];
        var (_, separateCommands) = await ObserveCommandsAsync(async () => (
            await rig.Modules.StatesAsync(moduleIds),
            await rig.Modules.ModuleConditionsAsync(moduleIds),
            await rig.Modules.WeaponBanksAsync(ship),
            await rig.Modules.ShipConditionAsync(ship)));
        Assert.Equal(4, separateCommands.Length);

        var (result, commands) = await ObserveCommandsAsync(() => rig.Modules.ReadShipFittingAsync(ship, moduleIds));
        var (states, conditions, banks, condition) = result;
        Assert.Single(commands);
        Assert.Equal(3, states.Count);
        Assert.Equal(ItemState.Online, states[online]);
        Assert.Equal(ItemState.Offline, states[offline]);
        Assert.Equal(offline, Assert.Single(conditions).Key);
        Assert.Equal(damaged, conditions[offline]);
        Assert.Equal(new[] { online, offline }, banks[master]);
        Assert.Equal(hull, condition);

        var (withoutModules, emptyCommands) = await ObserveCommandsAsync(() => rig.Modules.ReadShipFittingAsync(ship, []));
        Assert.Single(emptyCommands);
        Assert.Empty(withoutModules.States);
        Assert.Empty(withoutModules.ModuleConditions);
        Assert.Equal(new[] { online, offline }, withoutModules.WeaponBanks[master]);
        Assert.Equal(hull, withoutModules.Condition);
    }

    [PgFact]
    public async Task Snapshot_reads_ship_contents_and_pilot_items_in_one_location_query()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var other = await rig.NewCharacterAsync("Second Pilot", account: 2);
        const int implantType = 9941;
        var implant = await rig.GiveAsync(character.CharacterId, implantType,
            location: character.CharacterId, flag: PilotAugmentations.ImplantFlag);
        var foreignImplant = await rig.GiveAsync(other.CharacterId, implantType,
            location: character.CharacterId, flag: PilotAugmentations.ImplantFlag);
        var foreignModule = await rig.GiveAsync(other.CharacterId, Rig.Railgun,
            location: character.ShipId, flag: 27);

        var (loaded, commands) = await ObserveCommandsAsync(() => rig.Ships.LoadAsync(character.CharacterId));
        var snapshot = Assert.IsType<ShipSnapshot>(loaded);
        Assert.Single(commands, IsLocationRead);
        Assert.Contains(snapshot.World.Items, item => item.Id == implant && item.LocationId == character.CharacterId);
        Assert.All(snapshot.Fitted, item => Assert.Equal(character.CharacterId, item.OwnerId));
        Assert.DoesNotContain(snapshot.World.Items, item => item.Id == foreignImplant || item.Id == foreignModule);

        var (overrideLoaded, overrideCommands) = await ObserveCommandsAsync(() => ShipSnapshot.LoadAsync(
            rig.Statics, rig.Characters, rig.Items, rig.Skills, rig.Modules, character.CharacterId,
            null, CancellationToken.None, other.ShipId, other.CharacterId));
        var overrideSnapshot = Assert.IsType<ShipSnapshot>(overrideLoaded);
        Assert.Equal(2, overrideCommands.Count(IsLocationRead));
        Assert.NotEmpty(overrideSnapshot.Fitted);
        Assert.All(overrideSnapshot.Fitted, item => Assert.Equal(other.CharacterId, item.OwnerId));
        Assert.Contains(overrideSnapshot.World.Items, item => item.Id == implant);
        Assert.DoesNotContain(overrideSnapshot.World.Items, item => item.Id == foreignImplant);
    }

    [PgFact]
    public async Task Snapshot_reads_booster_expiry_only_when_the_pilot_holds_a_booster_item()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var (_, beforeCommands) = await ObserveCommandsAsync(() => rig.Ships.LoadAsync(pilot.CharacterId));
        Assert.DoesNotContain(beforeCommands, IsBoosterRead);

        const int boosterType = 98134;
        var booster = await rig.GiveAsync(pilot.CharacterId, boosterType,
            location: pilot.CharacterId, flag: PilotAugmentations.BoosterFlag);
        var expired = await rig.GiveAsync(pilot.CharacterId, boosterType,
            location: pilot.CharacterId, flag: PilotAugmentations.BoosterFlag);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var now = DateTime.UtcNow;
            Assert.True(await rig.Skills.TryPersistActiveBoosterAsync(connection, transaction,
                pilot.CharacterId, booster, boosterType, now.AddHours(1).ToFileTimeUtc(), []));
            Assert.True(await rig.Skills.TryPersistActiveBoosterAsync(connection, transaction,
                pilot.CharacterId, expired, boosterType, now.AddHours(-1).ToFileTimeUtc(), []));
            await transaction.CommitAsync();
        }

        var (loaded, commands) = await ObserveCommandsAsync(() => rig.Ships.LoadAsync(pilot.CharacterId));
        var snapshot = Assert.IsType<ShipSnapshot>(loaded);
        Assert.Single(commands, IsBoosterRead);
        Assert.Equal(ItemState.Active, snapshot.World.Item(booster)?.State);
        Assert.Null(snapshot.World.Item(expired));
    }

    private static bool IsBoosterRead(string query) =>
        query.Contains(".active_skill_boosters", StringComparison.OrdinalIgnoreCase);

    private static bool IsLocationRead(string query) =>
        query.Contains(".items ", StringComparison.OrdinalIgnoreCase) &&
        (query.Contains("WHERE location_id =", StringComparison.OrdinalIgnoreCase) ||
         query.Contains("ON location_id = root_id", StringComparison.OrdinalIgnoreCase));

    private static async Task<(T Result, string[] Commands)> ObserveCommandsAsync<T>(Func<Task<T>> read)
    {
        using var scope = new Activity("read ship snapshot").Start();
        var commands = new ConcurrentQueue<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.ParentId == scope.Id && activity.Kind == ActivityKind.Client)
                    commands.Enqueue(activity.GetTagItem("db.query.text") as string ?? "");
            },
        };
        ActivitySource.AddActivityListener(listener);
        var result = await read();
        return (result, commands.ToArray());
    }
}
