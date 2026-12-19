namespace Eve.Dogma.Tests;

public sealed class SystemEnvironmentTests
{
    [Theory]
    [InlineData(30844, 267, 0.4, 0.54)] // C1 Pulsar, armor EM
    [InlineData(30849, 274, 0.8, 0.08)] // C1 Wolf Rayet, shield thermal
    public void A_rifter_uses_the_beacons_resonance_operation(int beaconId, int resonance, double baseResonance, double expectedResistance)
    {
        const int hull = 587, ship = 10, module = 11;
        var effect = new EffectDef(1, "systemResistance", EffectDef.System,
            [new Modifier(ModifierFunc.Item, "shipID", Operation.PostPercent, resonance, 900)]);
        var statics = new DogmaStatic([], [effect],
        [
            new TypeDef(hull, 25, 6, new Dictionary<int, double> { [resonance] = baseResonance }, []),
            new TypeDef(900, 1, 7, new Dictionary<int, double> { [resonance] = baseResonance }, []),
            new TypeDef(beaconId, 920, 2, new Dictionary<int, double> { [900] = 15 }, [effect.Id]),
        ]);
        var world = new DogmaWorld(statics, shipId: ship);
        world.Add(new DogmaItem(ship, hull, 1, 0));
        world.Add(new DogmaItem(module, 900, 1, ship));
        world.SetBuffs(ship, [Assert.IsType<EffectDef>(SystemEnvironment.EffectOf(statics, beaconId))]);

        Assert.Equal(expectedResistance, 1 - world.Get(ship, resonance), 9);
        Assert.Equal(baseResonance, world.Get(module, resonance));
        world.SetBuffs(ship, []);
        Assert.Equal(baseResonance, world.Get(ship, resonance));
    }

    [Fact]
    public void A_drakes_scourge_heavy_missile_gets_the_black_hole_missile_multiplier()
    {
        const int drake = 24698, launcher = 501, missile = 209, beacon = 30845;
        const int pilot = 1, ship = 10, module = 11, charge = 12, velocity = 37, missileOperation = 3319;
        var role = new EffectDef(6175, "battlecruiserMissileRange", EffectDef.Passive,
            [new Modifier(ModifierFunc.OwnerRequiredSkill, "charID", Operation.PostPercent, velocity, 2043, SkillTypeId: missileOperation)]);
        var chargeBonus = new EffectDef(4002, "systemMissileVelocity", EffectDef.System,
            [new Modifier(ModifierFunc.OwnerRequiredSkill, "charID", Operation.PostMul, velocity, 1469, SkillTypeId: missileOperation)]);
        var shipBonus = new EffectDef(4003, "systemMaxVelocity", EffectDef.System,
            [new Modifier(ModifierFunc.Item, "shipID", Operation.PostMul, velocity, 1470)]);
        var statics = new DogmaStatic([], [role, chargeBonus, shipBonus],
        [
            new TypeDef(drake, 419, 6, new Dictionary<int, double> { [velocity] = 150, [2043] = 25 }, [role.Id]),
            new TypeDef(launcher, 510, 7, new Dictionary<int, double> { [182] = 3324, [183] = missileOperation }, []),
            new TypeDef(missile, 385, 8, new Dictionary<int, double> { [velocity] = 4300, [182] = 3324, [183] = missileOperation }, []),
            new TypeDef(beacon, 920, 2, new Dictionary<int, double> { [1469] = 1.15, [1470] = 1.30 }, [chargeBonus.Id, shipBonus.Id]),
        ]);
        var world = new DogmaWorld(statics, pilot, ship);
        world.Add(new DogmaItem(pilot, 0, pilot, 0));
        world.Add(new DogmaItem(ship, drake, pilot, 0));
        world.Add(new DogmaItem(module, launcher, pilot, ship, 11, ItemState.Online));
        world.Add(new DogmaItem(charge, missile, pilot, ship, 11));
        world.SetBuffs(ship, [Assert.IsType<EffectDef>(SystemEnvironment.EffectOf(statics, beacon))]);

        Assert.Equal(195, world.Get(ship, velocity), 9);
        Assert.Equal(6181.25, world.Get(charge, velocity), 9);
        world.SetBuffs(ship, []);
        Assert.Equal(5375, world.Get(charge, velocity), 9);
    }

    [PgFact]
    public async Task Pinned_sde_beacons_apply_to_the_rifter_and_drake_fits()
    {
        var statics = await DogmaStatic.LoadAsync(await PgFactAttribute.SdeAsync());
        await statics.EnsureTypesAsync([587, 24698, 501, 209, 30844, 30845, 30849]);
        const long pilot = 1, ship = 10, charge = 12;
        var world = new DogmaWorld(statics, pilot, ship);
        world.Add(new DogmaItem(pilot, 0, pilot, 0));
        world.Add(new DogmaItem(ship, 587, pilot, 0));
        world.SetBuffs(ship, [Assert.IsType<EffectDef>(SystemEnvironment.EffectOf(statics, 30844))]);
        Assert.Equal(0.54, 1 - world.Get(ship, 267), 9);
        world.SetBuffs(ship, [Assert.IsType<EffectDef>(SystemEnvironment.EffectOf(statics, 30849))]);
        Assert.Equal(0.08, 1 - world.Get(ship, 274), 9);

        world.Add(new DogmaItem(ship, 24698, pilot, 0));
        world.Add(new DogmaItem(11, 501, pilot, ship, 11, ItemState.Online));
        world.Add(new DogmaItem(charge, 209, pilot, ship, 11));
        world.SetBuffs(ship, [Assert.IsType<EffectDef>(SystemEnvironment.EffectOf(statics, 30845))]);
        Assert.Equal(6181.25, world.Get(charge, 37), 9);
    }
}
