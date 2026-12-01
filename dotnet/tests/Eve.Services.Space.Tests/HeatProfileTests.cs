using Eve.Dogma;
using Eve.Fitting;
using Eve.Macho;
using Eve.Marshal;
using Eve.Skills;
using Eve.Space;

namespace Eve.Services.Space.Tests;

public sealed class HeatProfileTests
{
    private const int Rifter = 587, RigA = 31378, RigB = 31372;

    [PgFact]
    public async Task Overloading_sends_saved_module_damage_and_dogmas_thermodynamics_adjusted_heat_damage()
    {
        const int RailgunI = 10678, Thermodynamics = 28164, HitPoints = 9, HeatDamage = 1211;
        const double damageFraction = 0.5;
        await using var rig = await Rig.CreateAsync();
        var (session, character, gun) = await AmmoHostTests.ArmedInSpaceAsync(rig, loaded: true);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Skills.GrantAsync(connection, transaction, character.CharacterId, [new CharacterSkill(Thermodynamics, 5, 0)]);
            await transaction.CommitAsync();
        }
        await rig.Modules.SetModuleConditionsAsync(new Dictionary<long, ModuleCondition> { [gun] = new(damageFraction, 0, 1, false) });
        var type = rig.Statics.Type(RailgunI)!;
        var overload = type.EffectIds.Select(rig.Statics.Effect).Single(effect => effect is { Category: EffectDef.Overload })!.Id;
        var profilesBefore = rig.Sim.Heard.OfType<SimSetHeatProfile>().Count();

        Assert.Equal(ModuleResult.Done, await rig.Space.OverloadAsync(session, gun, overload, true, CancellationToken.None));

        var profile = Assert.Single(rig.Sim.Heard.OfType<SimSetHeatProfile>().Skip(profilesBefore)).Profile;
        var module = Assert.Single(profile.Modules, module => module.ModuleId == gun);
        Assert.Equal(type.Attributes[HitPoints] * damageFraction, module.DamageHp);
        Assert.Equal(type.Attributes[HeatDamage] * 0.75, module.HeatDamageHp, 9);
        Assert.Equal(5, profile.ThermodynamicsLevel);
        Assert.Equal(1.0, profile.DamageMultiplier);
    }

    [PgFact]
    public async Task Fitted_rigs_remain_on_the_ship_but_are_not_heat_rack_modules()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync(shipTypeId: Rifter);
        await rig.Statics.EnsureTypesAsync([Rifter, RigA, RigB]);

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.CreateAsync(connection, transaction, new Eve.Inventory.NewItem(RigA, character.CharacterId, character.ShipId, 92, 1, true));
            await rig.Items.CreateAsync(connection, transaction, new Eve.Inventory.NewItem(RigA, character.CharacterId, character.ShipId, 93, 1, true));
            await rig.Items.CreateAsync(connection, transaction, new Eve.Inventory.NewItem(RigB, character.CharacterId, character.ShipId, 94, 1, true));
            await transaction.CommitAsync();
        }

        var session = await rig.SessionAsync(character);
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(character.ShipId), PyBool.False);

        var enter = Assert.Single(rig.Sim.Heard.OfType<SimEnter>());
        var heat = Assert.Single(rig.Sim.Heard.OfType<SimSetHeatProfile>());
        var fittedRigs = enter.Ship.Modules.Where(module => module.Flag is >= 92 and <= 94).OrderBy(module => module.Flag).ToArray();
        Assert.Equal(new[] { 92, 93, 94 }, fittedRigs.Select(module => module.Flag));
        Assert.Equal(new[] { RigA, RigA, RigB }, fittedRigs.Select(module => module.TypeId));
        Assert.DoesNotContain(heat.Profile.Modules, module => module.Flag is >= 92 and <= 99);
        Assert.Equal(enter.Ship.Modules.Where(module => module.Flag is >= 11 and <= 34).Select(module => (module.ItemId, module.Flag)).OrderBy(module => module.ItemId),
            heat.Profile.Modules.Select(module => (module.ModuleId, module.Flag)).OrderBy(module => module.ModuleId));
    }
}
