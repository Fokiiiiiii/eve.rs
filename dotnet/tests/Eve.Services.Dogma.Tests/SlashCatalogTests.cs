using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Slash;

namespace Eve.Services.Dogma.Tests;

/// <summary>The V24 slash client reads UserError.args[1]["reason"], then matches bare command names.</summary>
public class SlashCatalogTests
{
    // Catalog discovery must not touch any store or simulation. Null collaborators are tripwires;
    // the real command handlers still enforce their normal argument/session guards when dispatched.
    private static SlashService Service(bool death = false, bool suicide = false, bool npcs = false, bool items = false, bool skills = false, bool ess = false, Action? essLinkAttempted = null) =>
        new(new ShipHealthCommands(null!, null!, () => 0),
            death ? new DeathTestCommands(null!, null!) : null,
            suicide ? new SuicideCommands(null!) : null,
            npcs ? new NpcCommands(null!) : null,
            items ? new ItemCommands(null!, null!, null!, () => 0) : null,
            skills ? new SkillCommands(null!, null!, null!, null!, null!) : null,
            ess: ess ? new EssCommands(null!, null!, null!, (_, _) =>
            {
                essLinkAttempted?.Invoke();
                return ValueTask.FromResult<PyValue>(PyNone.Instance);
            }) : null);

    private static ClientSession Gm(ClientSession session)
    {
        session.Set("accountRole", new PyLong(GameMasterRoles.Admin));
        return session;
    }

    private static async Task<PyValue> CallAsync(SlashService service, string command, ClientSession? session = null) =>
        await ((IService)service).CallAsync(new ServiceCall
        {
            Method = "SlashCmd",
            Args = [new PyStr(command)],
            Session = session ?? Gm(new ClientSession()),
            CallId = new PyInt(1),
        });

    private static async Task<string> CatalogAsync(SlashService service, string command = "/")
    {
        var error = await Assert.ThrowsAsync<MachoWrappedException>(async () => await CallAsync(service, command));
        Assert.Equal(MachoErrorType.WrappedException, error.Error.ErrorCode);
        Assert.Equal(MachoErrors.UserErrorClass, error.Error.ClassName);
        var payload = Assert.IsType<PyObjectEx>(error.Error.Payload);
        Assert.Equal(ObjectExKind.Ex1, payload.Kind);
        var header = Assert.IsType<PyTuple>(payload.Header);
        var arguments = Assert.IsType<PyTuple>(header.Items[1]);
        Assert.Equal(2, arguments.Items.Count);
        Assert.Equal("", Assert.IsType<PyStr>(arguments.Items[0]).Value);
        var values = Assert.IsType<PyDict>(arguments.Items[1]);
        var reason = Assert.Single(values.Entries);
        Assert.Equal("reason", Assert.IsType<PyStr>(reason.Key).Value);
        return Assert.IsType<PyStr>(reason.Value).Value;
    }

    [Theory]
    [InlineData("/")]
    [InlineData(" \t/ ")]
    public async Task Catalog_uses_the_clients_user_error_reason_and_bare_names(string command)
    {
        Assert.Equal("Commands: ['dmg', 'heal', 'refill', 'repair', 'repairmodules']", await CatalogAsync(Service(), command));
    }

    [Theory]
    [InlineData("/help")]
    [InlineData("  /HELP  ")]
    [InlineData("help")]
    public async Task Help_lists_the_callers_available_commands(string command)
    {
        var session = new ClientSession();
        session.Set("accountRole", new PyLong(GameMasterRoles.HealSelf));
        var help = Assert.IsType<PyStr>(await CallAsync(Service(items: true), command, session));
        Assert.Equal("Commands: ['heal', 'repair', 'repairmodules']", help.Value);
    }

    [Fact]
    public async Task Catalog_lists_only_commands_with_wired_handlers()
    {
        var service = Service(death: true, suicide: true, npcs: true, items: true, skills: true);
        Assert.Equal("Commands: ['clipfit', 'copyship', 'create', 'createitem', 'deathtest', 'dmg', 'fit', 'getshipsetup', 'giveallskills', 'giveitem', 'giveme', 'giveskill', 'heal', 'load', 'mutatemax', 'npc', 'online', 'refill', 'removeskill', 'repair', 'repairmodules', 'ship', 'suicide', 'unfit', 'unload', 'unmutate']",
            await CatalogAsync(service));
    }

    [Theory]
    [InlineData(true, false, false, false, false, "Commands: ['deathtest', 'dmg', 'heal', 'refill', 'repair', 'repairmodules']")]
    [InlineData(false, true, false, false, false, "Commands: ['dmg', 'heal', 'refill', 'repair', 'repairmodules', 'suicide']")]
    [InlineData(false, false, true, false, false, "Commands: ['dmg', 'heal', 'npc', 'refill', 'repair', 'repairmodules']")]
    [InlineData(false, false, false, true, false, "Commands: ['clipfit', 'copyship', 'create', 'createitem', 'dmg', 'fit', 'getshipsetup', 'giveitem', 'giveme', 'heal', 'load', 'mutatemax', 'online', 'refill', 'repair', 'repairmodules', 'ship', 'unfit', 'unload', 'unmutate']")]
    [InlineData(false, false, false, false, true, "Commands: ['dmg', 'giveallskills', 'giveskill', 'heal', 'refill', 'removeskill', 'repair', 'repairmodules']")]
    public async Task Catalog_follows_each_optional_registration(bool death, bool suicide, bool npcs, bool items, bool skills, string expected)
    {
        Assert.Equal(expected, await CatalogAsync(Service(death, suicide, npcs, items, skills)));
    }

    [Theory]
    [InlineData("/npc")]
    [InlineData("/deathtest")]
    [InlineData("/suicide")]
    [InlineData("/giveitem")]
    [InlineData("/fit")]
    [InlineData("/unfit")]
    [InlineData("/giveskill")]
    [InlineData("")]
    public async Task Unwired_and_unimplemented_commands_still_answer_unknown(string command)
    {
        Assert.Equal($"Unknown command: {command}. Use /help.",
            Assert.IsType<PyStr>(await CallAsync(Service(), command)).Value);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/dmg heavy")]
    [InlineData("/giveskill me all 5")]
    public async Task A_session_without_a_game_master_role_is_refused(string command)
    {
        Assert.Equal(SlashService.NotGameMaster, Assert.IsType<PyStr>(await CallAsync(Service(skills: true), command, new ClientSession())).Value);
    }

    [Theory]
    [InlineData(GameMasterRoles.Gmh)]
    [InlineData(GameMasterRoles.Admin)]
    [InlineData(GameMasterRoles.Qa)]
    public async Task Mutate_max_is_listed_and_server_gated_to_the_item_giving_roles(long role)
    {
        var denied = Assert.IsType<PyStr>(await CallAsync(Service(items: true), "/mutatemax", new ClientSession()));
        Assert.Equal(SlashService.NotGameMaster, denied.Value);

        var session = new ClientSession();
        session.Set("accountRole", new PyLong(role));
        var help = Assert.IsType<PyStr>(await CallAsync(Service(items: true), "/help", session));
        Assert.Contains("'mutatemax'", help.Value);
        Assert.Contains("'unmutate'", help.Value);
        Assert.Contains("'refill'", help.Value);
        var restoreDenied = Assert.IsType<PyStr>(await CallAsync(Service(items: true), "/unmutate", new ClientSession()));
        Assert.Equal(SlashService.NotGameMaster, restoreDenied.Value);
    }

    [Fact]
    public async Task Every_registered_command_is_refused_to_a_session_without_a_staff_role()
    {
        var service = Service(death: true, suicide: true, npcs: true, items: true, skills: true);
        var catalog = await CatalogAsync(service);
        var names = catalog["Commands: [".Length..^1]
            .Split(", ", StringSplitOptions.RemoveEmptyEntries)
            .Select(name => "/" + name.Trim('\'', ' '));

        foreach (var name in names)
        {
            Assert.Equal(SlashService.NotGameMaster,
                Assert.IsType<PyStr>(await CallAsync(service, name, new ClientSession())).Value);
        }
    }

    [Theory]
    [InlineData("dmg Heavy")]
    [InlineData("/DMG Heavy")]
    [InlineData("  dmg   Heavy  ")]
    public async Task Bare_and_slashed_names_dispatch_alike(string command)
    {
        Assert.Equal("Select a character before using /dmg.", Assert.IsType<PyStr>(await CallAsync(Service(), command)).Value);
    }

    [Fact]
    public async Task Registered_commands_keep_the_existing_dispatch_guards()
    {
        var service = Service(skills: true);
        Assert.Equal("Select a character before using /dmg.",
            Assert.IsType<PyStr>(await CallAsync(service, "/DMG Heavy")).Value);
    }

    [Theory]
    [InlineData(GameMasterRoles.Gml, "/dmg", "Select a character before using /dmg.")]
    [InlineData(GameMasterRoles.Gml, "/giveitem", SlashService.NotGameMaster)]
    [InlineData(GameMasterRoles.Gmh, "/giveitem", "Usage: /giveitem <item name|typeID> [amount]")]
    [InlineData(GameMasterRoles.Gmh, "/create", SlashService.NotGameMaster)]
    [InlineData(GameMasterRoles.WorldMod, "/giveitem", SlashService.NotGameMaster)]
    [InlineData(GameMasterRoles.WorldMod, "/online", "Select a character before using /online.")]
    [InlineData(GameMasterRoles.Qa, "/giveskill", "Usage: /giveskill <target> <skill name|typeID|all|super> [level]")]
    [InlineData(GameMasterRoles.Content, "/giveskill", SlashService.NotGameMaster)]
    [InlineData(GameMasterRoles.Legioneer, "/giveitem", SlashService.NotGameMaster)]
    public async Task Command_role_is_evaluated_from_the_login_account(long role, string command, string expected)
    {
        var session = new ClientSession();
        session.Set("accountRole", new PyLong(role));
        session.Set("role", new PyLong(GameMasterRoles.Admin));
        Assert.Equal(new PyStr(expected), await CallAsync(Service(items: true, skills: true), command, session));
    }

    [Fact]
    public async Task Operator_granted_legacy_access_preserves_commands_and_mod_staff_rules()
    {
        var service = new SlashService(new ShipHealthCommands(null!, null!, () => 0),
            items: new ItemCommands(null!, null!, null!, () => 0), hasLegacyAccess: session => session.UserId == 3);
        Assert.True(service.TryAdd("example", (_, _) => Task.FromResult("mod result")));

        var legacy = new ClientSession { UserId = 3 };
        legacy.Set("accountRole", new PyLong(GameMasterRoles.Qa));
        Assert.Equal(new PyStr("Usage: /giveitem <item name|typeID> [amount]"), await CallAsync(service, "/giveitem", legacy));
        Assert.Equal(new PyStr("mod result"), await CallAsync(service, "/example", legacy));
        var ordinaryQa = new ClientSession { UserId = 4 };
        ordinaryQa.Set("accountRole", new PyLong(GameMasterRoles.Qa));
        Assert.Equal(new PyStr(SlashService.NotGameMaster), await CallAsync(service, "/giveitem", ordinaryQa));
        ordinaryQa.Set("accountRole", new PyLong(GameMasterRoles.WorldMod));
        Assert.Equal(new PyStr(SlashService.NotGameMaster), await CallAsync(service, "/example", ordinaryQa));
    }

    [Fact]
    public async Task Ess_link_command_is_staff_gated_and_dispatches_the_normal_link_operation()
    {
        var attempts = 0;
        var service = Service(ess: true, essLinkAttempted: () => attempts++);
        Assert.Equal(SlashService.NotGameMaster,
            Assert.IsType<PyStr>(await CallAsync(service, "/ess link", new ClientSession())).Value);
        Assert.Equal(0, attempts);

        Assert.Equal("ESS main-bank link request sent. Check the ESS status notification for the result.",
            Assert.IsType<PyStr>(await CallAsync(service, "/ess link", Gm(new ClientSession()))).Value);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task Unexpected_command_exceptions_keep_the_cause_and_use_a_non_refusal_reply()
    {
        foreach (var error in new Exception[]
        {
            new ArgumentException("Sequence contains no elements."),
            new InvalidOperationException("Sequence contains no elements."),
            new Exception("database details"),
        })
        {
            var service = Service();
            Assert.True(service.TryAdd("failure", (_, _) => throw error));

            var failure = await Assert.ThrowsAsync<RpcFailureWithReplyException>(() => CallAsync(service, "/failure"));

            Assert.Equal("Command failed. Check its result before retrying.", failure.Reply);
            Assert.Same(error, failure.InnerException);
            Assert.DoesNotContain(error.Message, failure.Reply);
        }
    }

    [Fact]
    public async Task User_errors_argument_refusals_and_cancellation_pass_through_unchanged()
    {
        var service = Service();
        var userError = MachoErrors.ThrowUserError("CommandRefused");

        Assert.Same(userError, await Assert.ThrowsAsync<MachoWrappedException>(() =>
        {
            Assert.True(service.TryAdd("failure", (_, _) => Task.FromException<string>(userError)));
            return CallAsync(service, "/failure");
        }));

        var cancelled = new OperationCanceledException();
        Assert.Same(cancelled, await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
        {
            var canceledService = Service();
            Assert.True(canceledService.TryAdd("cancel", (_, _) => Task.FromException<string>(cancelled)));
            return CallAsync(canceledService, "/cancel");
        }));

        var argument = new RpcArgumentException("Pilot-readable input error.");
        var argumentService = Service();
        Assert.True(argumentService.TryAdd("argument", (_, _) => Task.FromException<string>(argument)));
        Assert.Same(argument, await Assert.ThrowsAsync<RpcArgumentException>(() => CallAsync(argumentService, "/argument")));
    }
}
