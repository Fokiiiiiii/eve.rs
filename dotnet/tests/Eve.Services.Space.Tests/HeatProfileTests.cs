using System.Buffers;
using Eve.Dogma;
using Eve.Services;
using Eve.Fitting;
using Eve.Macho;
using Eve.Marshal;
using Eve.Skills;
using Eve.Space;

namespace Eve.Services.Space.Tests;

public sealed class HeatProfileTests
{
    private const int Rifter = 587, RigA = 31378, RigB = 31372;

    [Fact]
    public async Task A_heat_notification_is_decoded_once_for_persistence_and_client_forwarding()
    {
        const long sessionId = 1, characterId = 2, ship = 3, module = 4;
        var sim = new FakeSim();
        using var space = new SpaceSessions(sim, null!, null!, null!, null!, () => 0);
        var session = new ClientSession { SessionId = sessionId, CharacterId = characterId, Sink = new Sink() };
        space.EnterPilotForTest(session, characterId, ship, Rifter, 30000142);
        var written = new TaskCompletionSource<(long Character, long Ship, double Damage)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        space.HeatWriter = (owner, hull, damage) =>
        {
            written.SetResult((owner, hull, damage[module]));
            return Task.CompletedTask;
        };
        const long when = 134_351_688_000_000_000;
        var changes = new PyList([Py.Tuple(new PyStr("OnModuleAttributeChange"), new PyInt(characterId),
            new PyLong(module), new PyInt(3), new PyLong(when), new PyReal(0.5), new PyReal(0.25), new PyLong(when))]);
        using var payload = new ReadCountingPayload(MarshalCodec.Encode(Py.Tuple(changes)));
        var memory = payload.Payload;
        MarshalCodec.Decode(memory);
        var oneDecode = payload.Reads;
        Assert.True(oneDecode > 0);

        sim.Say(new SimNotify(sessionId, "OnModuleAttributeChanges", "clientID", memory));

        Assert.Equal(oneDecode, payload.Reads - oneDecode);
        Assert.Equal((characterId, ship, 0.25), await written.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        var notice = Assert.Single(Events.Of(session));
        Assert.Equal("OnModuleAttributeChanges", notice.Name);
        Assert.Equal(changes, Assert.Single(notice.Args));
    }

    private sealed class ReadCountingPayload(byte[] bytes) : MemoryManager<byte>
    {
        public ReadOnlyMemory<byte> Payload => CreateMemory(bytes.Length);
        public int Reads { get; private set; }

        public override Span<byte> GetSpan()
        {
            Reads++;
            return bytes;
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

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

        await rig.Modules.SetModuleConditionsAsync(new Dictionary<long, ModuleCondition> { [gun] = new(1, 0, 1, false) });
        Assert.Equal(ModuleResult.Done, await rig.Space.OverloadAsync(session, gun, overload, false, CancellationToken.None));
        Assert.Contains(rig.Sim.Heard.OfType<SimSetModuleOverheat>(), order => order.ModuleId == gun && !order.Active);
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
