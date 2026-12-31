using Eve.Dogma;
using Eve.Inventory;
using Eve.Skills;
using Npgsql;

namespace Eve.Ships.Tests;

public class PilotAugmentationTests
{
    private const int Memory = 166;
    private const int ImplantSlot = 89;

    /// <summary>Memory Augmentation - Basic (SDE 9941): memoryBonus 3, an ItemModifier on the pilot's memory.</summary>
    private const int MemoryAugmentationBasic = 9941;

    [PgFact]
    public async Task An_implant_plugged_into_the_pilot_changes_the_attribute_dogma_reads_until_it_is_removed()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        var memoryBefore = (await rig.Ships.LoadAsync(c.CharacterId))!.World.Get(c.CharacterId, Memory);

        var implant = await rig.GiveAsync(c.CharacterId, MemoryAugmentationBasic, location: c.CharacterId, flag: ImplantSlot);
        var plugged = await rig.Ships.LoadAsync(c.CharacterId);
        Assert.Equal(memoryBefore + 3, plugged!.World.Get(c.CharacterId, Memory), 9);
        Assert.Contains(plugged.World.Items, item => item.Id == implant && item.FlagId == ImplantSlot);

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveAsync(connection, transaction, implant, Rig.Station, ItemFlags.Hangar, CancellationToken.None);
            await transaction.CommitAsync();
        }
        var removed = await rig.Ships.LoadAsync(c.CharacterId);
        Assert.Equal(memoryBefore, removed!.World.Get(c.CharacterId, Memory), 9);
    }

    [PgFact]
    public async Task The_pinned_blue_pill_applies_only_the_rolled_side_effects()
    {
        const int bluePill = 10156, rifter = 587, shieldBooster = 399;
        const long pilot = 100, hull = 200, module = 300, booster = 400;
        await using var rig = await Rig.CreateAsync();
        var statics = rig.Statics;
        await statics.EnsureTypesAsync([bluePill, rifter, shieldBooster]);
        Assert.Equal(1089, statics.Effect(2737)!.ChanceAttributeId);
        Assert.Equal(1090, statics.Effect(2745)!.ChanceAttributeId);

        var world = new DogmaWorld(statics, pilot, hull);
        world.Add(new DogmaItem(pilot, 1373, pilot, hull));
        world.Add(new DogmaItem(hull, rifter, pilot, 0));
        world.Add(new DogmaItem(module, shieldBooster, pilot, hull, 19, ItemState.Online));
        var item = new Item(booster, bluePill, pilot, pilot, PilotAugmentations.BoosterFlag, 1, true, null);
        var active = new StoredSkillBooster(pilot, booster, bluePill, long.MaxValue, []);
        world.Add(PilotAugmentations.ModelOf(statics, item, pilot, new Dictionary<long, StoredSkillBooster> { [booster] = active })!);

        Assert.Equal(33.8, world.Get(module, 68), 9);
        Assert.Equal(450, world.Get(hull, 263), 9);
        Assert.Equal(250, world.Get(hull, 482), 9);

        world.Add(PilotAugmentations.ModelOf(statics, item, pilot,
            new Dictionary<long, StoredSkillBooster> { [booster] = active with { SideEffectIds = [2737] } })!);
        Assert.Equal(33.8, world.Get(module, 68), 9);
        Assert.Equal(315, world.Get(hull, 263), 9);
        Assert.Equal(250, world.Get(hull, 482), 9);
    }

    [PgFact]
    public async Task An_item_in_the_implant_slot_that_is_not_an_implant_does_not_act_on_the_pilot()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        var memoryBefore = (await rig.Ships.LoadAsync(c.CharacterId))!.World.Get(c.CharacterId, Memory);

        await rig.GiveAsync(c.CharacterId, Rig.Railgun, location: c.CharacterId, flag: ImplantSlot);
        var snapshot = await rig.Ships.LoadAsync(c.CharacterId);
        Assert.Equal(memoryBefore, snapshot!.World.Get(c.CharacterId, Memory), 9);
    }
}
