using Eve.Macho;
using Eve.Marshal;

namespace Eve.Services.Dogma.Tests;

/// <summary>The calls that start and stop a module's effect in space: what they pass on, what they answer and the messages of a refusal.</summary>
public class ModuleOrderTests
{
    private const long System = 30100032;
    private const long Module = 9988400002220, Target = 9988400002215;

    [Fact]
    public void Activating_a_warp_blocked_module_uses_the_client_dialog()
    {
        var (name, values) = UserError(ModuleRefusals.Of(ModuleResult.Refusal("MODULE_WARP_BLOCKED"), starting: true));

        Assert.Equal("DeniedActivateInWarp", name);
        Assert.Empty(values);
    }

    [Fact]
    public async Task Battery_lifecycle_effects_bypass_firing_dispatch()
    {
        var session = new ClientSession { CharacterId = 20 };
        session.Set("solarsystemid", new PyInt(System));
        var modules = new FakeModules();
        var targeting = new UncontrolledBattery();
        var service = new DogmaIMService(new Eve.Dogma.DogmaStatic([], [], []), null!, () => 0,
            (_, _, _, _, _, _) => ValueTask.FromResult<bool?>(null), space: targeting, modules: modules);
        var bind = Assert.IsType<PyTuple>(await service.MachoBindObject(new ServiceCall
        {
            Method = "MachoBindObject",
            Args = [Py.Tuple(new PyLong(System), new PyInt(5)), PyNone.Instance],
            Session = session,
        }));
        var oid = Assert.IsType<string>(BoundObjects.ExtractName(bind.Items[0]));
        async Task<PyValue> Call(string method, params PyValue[] args) => await ((IService)service).CallAsync(new ServiceCall
        {
            Method = method, Args = args, Session = session, BoundObjectId = oid,
        });

        Assert.Equal(new PyInt(1), await Call("Activate", new PyLong(Module), new PyInt(901)));
        Assert.Equal(new PyInt(1), await Call("Deactivate", new PyLong(Module), new PyInt(901)));
        Assert.Equal(new PyInt(1), await Call("Activate", new PyLong(Module), new PyInt(1023)));
        Assert.Equal([$"activate {Module} 901 0 1", $"deactivate {Module} 901", $"activate {Module} 1023 0 1"], modules.Asked);
        Assert.Empty(targeting.Effects);

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            Call("Activate", new PyLong(Module), new PyStr("projectileFire"), new PyLong(Target)));
        var (name, values) = UserError(error);
        Assert.Equal("CustomNotify", name);
        Assert.Equal(new PyStr("You must assume control of this starbase battery before operating it."), values["notify"]);
        Assert.Equal("projectileFire", Assert.Single(targeting.Effects));
        Assert.Equal(3, modules.Asked.Count);
    }

    [Fact]
    public async Task Overload_orders_return_the_module_id_and_use_the_overload_refusals()
    {
        var session = new ClientSession { CharacterId = 20 };
        session.Set("solarsystemid", new PyInt(System));
        var modules = new FakeModules();
        var service = new DogmaIMService(new Eve.Dogma.DogmaStatic([], [], []), null!, () => 0,
            (_, _, _, _, _, _) => ValueTask.FromResult<bool?>(null), space: new FakeTargeting(), modules: modules);
        var bind = Assert.IsType<PyTuple>(await service.MachoBindObject(new ServiceCall
        {
            Method = "MachoBindObject",
            Args = [Py.Tuple(new PyLong(System), new PyInt(5)), PyNone.Instance],
            Session = session,
        }));
        var oid = Assert.IsType<string>(BoundObjects.ExtractName(bind.Items[0]));

        Task<PyValue> Order(string method) => ((IService)service).CallAsync(new ServiceCall
        {
            Method = method, Args = [new PyLong(Module), new PyInt(1)], Session = session, BoundObjectId = oid,
        }).AsTask();

        Assert.Equal(new PyLong(Module), await Order("Overload"));
        Assert.Equal(new PyLong(Module), await Order("StopOverload"));

        modules.Answer = ModuleResult.Refusal("MODULE_INCAPACITATED", moduleName: "Test Module");
        var (overloadError, overloadValues) = UserError(await Assert.ThrowsAsync<MachoWrappedException>(() => Order("Overload")));
        Assert.Equal("CustomNotify", overloadError);
        Assert.Equal(new PyStr("Test Module is too damaged to overload."), overloadValues["notify"]);

        modules.Answer = ModuleResult.Refusal("MODULE_NOT_ONLINE", moduleName: "Test Module");
        var (stopError, stopValues) = UserError(await Assert.ThrowsAsync<MachoWrappedException>(() => Order("StopOverload")));
        Assert.Equal("CustomNotify", stopError);
        Assert.Equal(new PyStr("Test Module is offline."), stopValues["notify"]);
    }

    private sealed class UncontrolledBattery : ISpaceTargeting
    {
        public List<string> Effects { get; } = [];

        public Task<TargetingResult?> OrderAsync(ClientSession session, TargetingOrder order, IReadOnlyList<long> targets,
            CancellationToken cancellationToken) => Task.FromResult<TargetingResult?>(null);

        public Task<TargetingResult?> BatteryFireAsync(ClientSession session, long batteryId, bool on, string effectName, long target,
            CancellationToken cancellationToken)
        {
            Effects.Add(effectName);
            return Task.FromResult<TargetingResult?>(TargetingResult.Refusal("NO_CONTROL_GRANT"));
        }
    }

    private static async Task<(Rig Rig, ClientSession Session, string Oid)> InSpaceAsync(
        SkillBoosterActivationHandler? activateBooster = null)
    {
        var rig = await Rig.CreateAsync(activateBooster);
        var character = await rig.NewCharacterAsync();
        var session = Rig.Session(character.CharacterId, station: null);
        session.Set("solarsystemid", new PyInt(System));
        return (rig, session, await rig.BindInSpaceAsync(session, System));
    }

    private static (string Name, Dictionary<string, PyValue> Values) UserError(MachoWrappedException error)
    {
        var arguments = ((PyTuple)((PyTuple)((PyObjectEx)error.Error.Payload).Header).Items[1]).Items;
        return (((PyStr)arguments[0]).Value, ((PyDict)arguments[1]).Entries.ToDictionary(e => ((PyStr)e.Key).Value, e => e.Value));
    }

    private static async Task<(string Name, Dictionary<string, PyValue> Values)> RefusedAsync(Rig rig, ClientSession session, string oid, ModuleResult refusal, bool starting = true)
    {
        rig.SpaceModules.Answer = refusal;
        var error = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
        {
            _ = starting
                ? await rig.CallAsync(session, "Activate", oid, new PyLong(Module), new PyStr("moduleBonusAfterburner"), PyNone.Instance, new PyInt(1000))
                : await rig.CallAsync(session, "Deactivate", oid, new PyLong(Module), new PyStr("moduleBonusAfterburner"));
        });
        return UserError(error);
    }

    [PgFact]
    public async Task Starting_an_effect_passes_on_the_module_the_effect_the_target_and_the_cycles_and_answers_one()
    {
        var (rig, session, oid) = await InSpaceAsync();
        await using var _ = rig;
        Assert.Equal(new PyInt(1), await rig.CallAsync(session, "Activate", oid, new PyLong(Module), new PyStr("moduleBonusAfterburner"), PyNone.Instance, new PyInt(1000)));
        Assert.Equal(new PyInt(1), await rig.CallAsync(session, "Activate", oid, new PyLong(Module), new PyStr("targetAttack"), new PyLong(Target), new PyInt(5)));
        // no cycles asked for is one
        await rig.CallAsync(session, "Activate", oid, new PyLong(Module), new PyStr("miningLaser"), new PyLong(Target), PyNone.Instance);
        // and a number of cycles that is not one is one
        await rig.CallAsync(session, "Activate", oid, new PyLong(Module), new PyStr("miningLaser"), new PyLong(Target), new PyInt(0));
        Assert.Equal(
            [$"activate {Module} moduleBonusAfterburner 0 1000", $"activate {Module} targetAttack {Target} 5", $"activate {Module} miningLaser {Target} 1", $"activate {Module} miningLaser {Target} 1"],
            rig.SpaceModules.Asked);
    }

    [PgFact]
    public async Task Client_activate_routes_boosters_to_the_skills_callback_before_module_orders()
    {
        (long CharacterId, long ItemId, string EffectName, long? StationId, long? ShipId)? called = null;
        var (rig, session, oid) = await InSpaceAsync((characterId, itemId, effectName, stationId, shipId, _) =>
        {
            called = (characterId, itemId, effectName, stationId, shipId);
            return ValueTask.FromResult<bool?>(true);
        });
        await using var _ = rig;
        const long boosterItemId = 7000001;

        Assert.Equal(new PyInt(1), await rig.CallAsync(
            session, "Activate", oid, new PyLong(boosterItemId), new PyStr("boosterPrimary"), PyNone.Instance, new PyInt(1)));
        Assert.Equal((session.CharacterId!.Value, boosterItemId, "boosterPrimary", (long?)null, (long?)null), called);
        Assert.Empty(rig.SpaceModules.Asked);
    }

    [PgFact]
    public async Task Stopping_an_effect_passes_on_the_module_and_the_effect_and_answers_one()
    {
        var (rig, session, oid) = await InSpaceAsync();
        await using var _ = rig;
        Assert.Equal(new PyInt(1), await rig.CallAsync(session, "Deactivate", oid, new PyLong(Module), new PyStr("moduleBonusAfterburner")));
        Assert.Equal([$"deactivate {Module} moduleBonusAfterburner"], rig.SpaceModules.Asked);
    }

    [PgFact]
    public async Task A_call_with_no_bound_object_the_session_was_given_or_no_ship_in_space_is_a_denied_ship_change()
    {
        var (rig, session, oid) = await InSpaceAsync();
        await using var _ = rig;
        var unbound = await Assert.ThrowsAsync<MachoWrappedException>(async () => await rig.CallAsync(session, "Activate", "N=65450:99999", new PyLong(Module), new PyStr("x"), PyNone.Instance, new PyInt(1)));
        Assert.Equal("DeniedShipChanged", UserError(unbound).Name);
        rig.SpaceModules.Answer = null;
        var noShip = await Assert.ThrowsAsync<MachoWrappedException>(async () => await rig.CallAsync(session, "Deactivate", oid, new PyLong(Module), new PyStr("x")));
        Assert.Equal("DeniedShipChanged", UserError(noShip).Name);
        Assert.DoesNotContain(rig.SpaceModules.Asked, a => a.Contains("99999"));
    }

    [PgFact]
    public async Task An_effect_that_is_running_is_the_error_that_names_the_module_by_its_type()
    {
        var (rig, session, oid) = await InSpaceAsync();
        await using var _ = rig;
        // as recorded: the 1MN Civilian Afterburner
        var (name, values) = await RefusedAsync(rig, session, oid, ModuleResult.Refusal("MODULE_ALREADY_ACTIVE", 21857, "1MN Civilian Afterburner"));
        Assert.Equal(("EffectAlreadyActive2", new PyTuple([new PyInt(4), new PyInt(21857)])), (name, values["modulename"]));
    }

    [PgFact]
    public async Task What_the_reference_says_of_an_effect_that_cannot_be_started_is_what_the_client_shows()
    {
        var (rig, session, oid) = await InSpaceAsync();
        await using var _ = rig;
        async Task<string> Said(string reason, string module = "1MN Civilian Afterburner")
        {
            var (name, values) = await RefusedAsync(rig, session, oid, ModuleResult.Refusal(reason, 21857, module));
            Assert.Equal("CustomNotify", name);
            return ((PyStr)values["notify"]).Value;
        }
        Assert.Equal("You need an active target to activate that module.", await Said("TARGET_REQUIRED"));
        Assert.Equal("1MN Civilian Afterburner is offline.", await Said("MODULE_NOT_ONLINE"));
        Assert.Equal("You do not have enough capacitor to activate that module.", await Said("NOT_ENOUGH_CAPACITOR"));
        // a cloak the ship cannot take is the client's own UserError, as the client raises it itself (FakeCloaking.PreStartChecks)
        Assert.Equal("CantCloakTooShipUnsuitable", (await RefusedAsync(rig, session, oid, ModuleResult.Refusal("CLOAK_SHIP_UNSUITABLE", 21857, "1MN Civilian Afterburner"))).Name);
        Assert.Equal("CantCloak", (await RefusedAsync(rig, session, oid, ModuleResult.Refusal("CLOAK_DISALLOWED", 21857, "1MN Civilian Afterburner"))).Name);
        // a module a running one blocks (activationBlocked 1349): the client's own ModuleIsBlocked, named by the module's type
        var (blocked, blockedValues) = await RefusedAsync(rig, session, oid, ModuleResult.Refusal("MODULE_BLOCKED", 21857, "1MN Civilian Afterburner"));
        Assert.Equal("ModuleIsBlocked", blocked);
        Assert.True(blockedValues.ContainsKey("moduleName"));

        Assert.Equal("An active industrial core is required to activate that module.", await Said("ACTIVE_INDUSTRIAL_CORE_REQUIRED"));
        // the reference's wording (moduleOperation.js): the microwarpdrive is held by a scrambler, and a module too damaged to start says so
        Assert.Equal("That module cannot be activated while you are warp scrambled.", await Said("MICROWARPDRIVE_BLOCKED"));
        Assert.Equal("1MN Civilian Afterburner is too damaged to activate.", await Said("MODULE_INCAPACITATED"));
        // a module that burns fuel the ship does not have is refused with the reference's wording; a fuel refusal the host gives for another reason is refused as a whole
        Assert.Equal("You do not have enough fuel to activate that module.", await Said("NO_FUEL"));
        Assert.Equal("1MN Civilian Afterburner cannot be activated.", await Said("FUEL_REFUSED"));
        Assert.Equal("Failed to activate 1MN Civilian Afterburner: SafetyActivated.", await Said("SafetyActivated"));
        Assert.Equal("Failed to activate module: BAD_EFFECT.", await Said("BAD_EFFECT", ""));
        foreach (var reason in new[] { "NOT_IN_SPACE", "NO_SHIP_IN_SPACE", "MODULE_NOT_FOUND" })
        {
            Assert.Equal("DeniedShipChanged", (await RefusedAsync(rig, session, oid, ModuleResult.Refusal(reason))).Name);
        }
    }

    [Theory]
    [InlineData("UNSUPPORTED_EFFECT")]
    [InlineData("EFFECT_NOT_IMPLEMENTED")]
    [InlineData("MODULE_NOT_PUBLISHED")]
    [InlineData("UNSUPPORTED_MODULE")]
    [InlineData("DEFENDER_LAUNCHER_NOT_IMPLEMENTED")]
    [InlineData("BOMB_LAUNCHER_NOT_IMPLEMENTED")]
    public void Unsupported_activation_uses_the_generic_rpc_failure_path(string reason)
    {
        Assert.Throws<InvalidOperationException>(() => ModuleRefusals.Of(ModuleResult.Refusal(reason), starting: true));
    }

    [Theory]
    [InlineData("MODULE_WARP_BLOCKED", "DeniedActivateInWarp")]
    [InlineData("DISALLOWED_IN_HIGH_SEC", "CantInHighSecSpace")]
    public void Activation_restrictions_use_the_client_dialog(string reason, string expected)
    {
        var (key, values) = UserError(ModuleRefusals.Of(ModuleResult.Refusal(reason), starting: true));
        Assert.Equal(expected, key);
        Assert.Empty(values);
    }

    [Theory]
    [InlineData("TARGET_RESISTS_SCAN", "That ship is resistant to your scan.")]
    [InlineData("VELOCITY_TOO_HIGH", "You are moving too fast to activate that module.")]
    [InlineData("JUMP_DISRUPTED", "That module cannot be activated while your ship is immobilized.")]
    [InlineData("MICRO_JUMP_DRIVE_BLOCKED", "That module cannot be activated while you are warp scrambled.")]
    [InlineData("ABYSSAL_CLOAK_RESTRICTED", "You cannot cloak inside Abyssal Deadspace.")]
    [InlineData("ANALYZER_TARGET_INVALID", "That target cannot be hacked with this analyzer.")]
    [InlineData("ANALYZER_TYPE_MISMATCH", "That analyzer is not compatible with this container.")]
    [InlineData("ANALYZER_TARGET_BUSY", "That container is already being hacked.")]
    [InlineData("ANALYZER_RANGE_UNAVAILABLE", "Unable to determine this analyzer's activation range.")]
    public void Activation_notices_use_the_reference_text_instead_of_internal_reasons(string reason, string text)
    {
        var (key, values) = UserError(ModuleRefusals.Of(ModuleResult.Refusal(reason), starting: true));
        Assert.Equal("CustomNotify", key);
        Assert.Equal(new PyStr(text), Assert.Single(values).Value);
        Assert.Contains("notify", values.Keys);
    }

    [Fact]
    public void Crowded_out_names_the_module_type_and_the_active_count()
    {
        var refusal = ModuleResult.Refusal("MAX_GROUP_ACTIVE", 21857) with { ActiveGroupCount = 2 };
        var (key, values) = UserError(ModuleRefusals.Of(refusal, starting: true));

        Assert.Equal("EffectCrowdedOut", key);
        Assert.Equal(2, values.Count);
        Assert.Equal(new PyInt(21857), values["module"]);
        Assert.Equal(new PyInt(2), values["count"]);
    }

    [Fact]
    public void Activating_a_module_while_cloaked_uses_the_clients_activation_error()
    {
        var (name, values) = UserError(ModuleRefusals.Of(ModuleResult.Refusal("MODULE_CLOAKED"), starting: true));

        Assert.Equal("DeniedActivateCloaked", name);
        Assert.Empty(values);
    }

    [Fact]
    public void Activation_errors_carry_the_blocking_module_and_the_simulation_cooldown()
    {
        var cloak = ModuleResult.Refusal("CLOAK_MODULE_ACTIVE", 11577) with { CloakBlockingModuleType = 21857 };
        var (cloakKey, cloakValues) = UserError(ModuleRefusals.Of(cloak, starting: true));
        Assert.Equal("CantCloakModuleActive", cloakKey);
        Assert.Equal(Py.Tuple(new PyInt(4), new PyInt(21857)), Assert.Single(cloakValues).Value);
        Assert.Contains("module", cloakValues.Keys);

        var cooldown = ModuleResult.Refusal("MODULE_REACTIVATING", 11577) with { Reactivation = (Module, 12_500, 17_000) };
        var (cooldownKey, cooldownValues) = UserError(ModuleRefusals.Of(cooldown, starting: true));
        Assert.Equal("ModuleReactivationDelayed2", cooldownKey);
        Assert.Equal(4, cooldownValues.Count);
        Assert.Equal(Py.Tuple(new PyInt(4), new PyInt(11577)), cooldownValues["item"]);
        Assert.Equal(new PyReal(17), cooldownValues["delay"]);
        Assert.Equal(new PyLong(Module), cooldownValues["itemID"]);
        Assert.Equal(new PyLong(12_500), cooldownValues["timeSinceLastStop"]);
    }

    [PgFact]
    public async Task Unclassified_stop_failures_keep_their_existing_wire_errors()
    {
        var (rig, session, oid) = await InSpaceAsync();
        await using var _ = rig;
        var (other, otherValues) = await RefusedAsync(rig, session, oid, ModuleResult.Refusal("SOMETHING", 21857, "1MN Civilian Afterburner"), starting: false);
        Assert.Equal(("CustomNotify", "Failed to deactivate 1MN Civilian Afterburner."), (other, ((PyStr)otherValues["notify"]).Value));
        Assert.Equal("DeniedShipChanged", (await RefusedAsync(rig, session, oid, ModuleResult.Refusal("MODULE_NOT_FOUND"), starting: false)).Name);
    }
}
