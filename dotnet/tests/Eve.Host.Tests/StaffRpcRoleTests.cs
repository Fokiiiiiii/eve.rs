using Eve.Characters;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.CharacterSelect;
using Eve.Services.Core;
using Eve.Services.Slash;

namespace Eve.Host.Tests;

public sealed class StaffRpcRoleTests
{
    [Theory]
    [InlineData("DEGetArchetypes")]
    [InlineData("DEGetDungeons")]
    [InlineData("DEGetFactions")]
    [InlineData("DEGetRooms")]
    [InlineData("DEGetRoomObjectPaletteData")]
    public async Task Dungeon_catalog_requires_content_before_reading(string method)
    {
        var reads = 0;
        IService service = new DungeonService(_ =>
        {
            reads++;
            return ValueTask.FromResult(DungeonEditorCatalog.Empty);
        });
        await RejectAsync(service, method, GameMasterRoles.Qa);
        Assert.Equal(0, reads);
        await service.CallAsync(Call(method, GameMasterRoles.Content));
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task Qa_role_is_required_to_read_starter_systems_and_request_a_season_reload()
    {
        var catalog = new CreationCatalog([], [], [new StarterLocation(1000045, null, 60000610, 30002775, 20000406, 10000033)]);
        IService select = new CharUnboundMgrService(null!, null!, null!, null!, null!, null!, catalog, null!, [], new Random(1));
        await RejectAsync(select, "GetQAStarterSystemIDs", GameMasterRoles.Programmer);
        var ids = Assert.IsType<PyList>(await select.CallAsync(Call("GetQAStarterSystemIDs", GameMasterRoles.Qa)));
        Assert.Equal(new PyInt(30002775), Assert.Single(ids.Items));
        Assert.IsType<PyList>(await select.CallAsync(Call("GetCohortsForUser", 0)));

        var reloads = 0;
        IService season = new SeasonManagerService(auditReloadFsdData: (_, _) => reloads++);
        await RejectAsync(season, "reload_fsd_data", GameMasterRoles.Gml);
        Assert.Equal(0, reloads);
        Assert.Equal(PyBool.False, await season.CallAsync(Call("reload_fsd_data", GameMasterRoles.Qa)));
        Assert.Equal(1, reloads);
    }

    [Fact]
    public async Task Season_reload_swaps_only_valid_snapshots_and_requires_qa()
    {
        var path = Path.GetTempFileName();
        try
        {
            const string json = """
                {"season_id":7,"template_id":8,"title":9,"news":10,"start_time":1,"end_time":2650467743999999999,
                 "max_active_challenges":3,"max_seasonal_points":500}
                """;
            File.WriteAllText(path, json);
            IService service = new SeasonManagerService(seasonFile: path);
            async Task<PyValue> Read() => await service.CallAsync(Call("get_max_active_challenges", 0));
            Assert.Equal(new PyInt(3), await Read());
            // seasonservice.py:364-365,377-378 assigns the reply directly to .challenges.
            Assert.Empty(Assert.IsType<PyDict>(await service.CallAsync(
                Call("fill_up_and_return_challenges_for_character", 0))).Entries);
            File.WriteAllText(path, json.Replace(":3,", ":5,"));
            await RejectAsync(service, "reload_fsd_data", GameMasterRoles.Content);
            Assert.Equal(new PyInt(3), await Read());
            Assert.Equal(PyBool.True, await service.CallAsync(Call("reload_fsd_data", GameMasterRoles.Qa)));
            Assert.Equal(new PyInt(5), await Read());
            foreach (var invalid in new[] { "{", json.Replace(":3,", ":-1,"), "{}" })
            {
                File.WriteAllText(path, invalid);
                await Assert.ThrowsAsync<MachoWrappedException>(async () =>
                    await service.CallAsync(Call("reload_fsd_data", GameMasterRoles.Qa)));
                Assert.Equal(new PyInt(5), await Read());
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Jump_clone_reset_reaches_the_staff_action_only_for_staff()
    {
        var actions = 0;
        IService clones = new JumpCloneService(() => 0, spaceLink: new JumpCloneSpaceLink
        {
            StaffAudit = (_, command, target, _) =>
            {
                Assert.Equal("jumpCloneSvc.ResetLastCloneJumpTime", command);
                Assert.Equal("character:42", target);
                actions++;
                return ValueTask.FromResult<PyValue>(PyNone.Instance);
            },
        });
        Assert.Same(PyNone.Instance, await clones.CallAsync(Call("ResetLastCloneJumpTime", 0)));
        Assert.Equal(0, actions);
        Assert.Same(PyNone.Instance, await clones.CallAsync(Call("ResetLastCloneJumpTime", GameMasterRoles.Qa)));
        Assert.Equal(1, actions);
    }

    [Theory]
    [InlineData("GiveSkin")]
    [InlineData("RemoveSkin")]
    [InlineData("GMExpireSkinLicense")]
    public async Task Skin_license_admin_requires_gml_but_license_reads_are_public(string method)
    {
        var actions = 0;
        IService cosmetics = new ShipCosmeticsMgrRpcService(staffAudit: (_, _, _, _) =>
        {
            actions++;
            return ValueTask.FromResult<PyValue>(PyNone.Instance);
        });
        await RejectAsync(cosmetics, method, GameMasterRoles.Gmh, new PyInt(12), new PyInt(42));
        Assert.Equal(0, actions);
        Assert.Same(PyNone.Instance,
            await cosmetics.CallAsync(Call(method, GameMasterRoles.Gml, [new PyInt(12), new PyInt(42)])));
        Assert.Equal(1, actions);
        Assert.IsType<PyList>(await cosmetics.CallAsync(Call("GetLicencedSkins", 0)));
    }

    [Theory]
    [InlineData("GetTourneySetup")]
    [InlineData("GetPotentialMatches")]
    [InlineData("GetAllCurrentSeriesMatchDetails")]
    [InlineData("QueryTournamentDetails")]
    public async Task Referee_queries_require_tournament_and_participant_ship_rules_stay_public(string method)
    {
        var result = new PyDict([]);
        IService service = new TourneyMgrService((_, _) => ValueTask.FromResult<PyValue?>(result));
        await RejectAsync(service, method, GameMasterRoles.Gml, new PyInt(1));
        Assert.Same(result, await service.CallAsync(Call(method, GameMasterRoles.Tournament, [new PyInt(1)])));
        Assert.Same(result, await service.CallAsync(Call("QueryShipList", 0, [new PyInt(1)])));
    }

    [Theory]
    [InlineData("GetMatchSystem")]
    [InlineData("GetActiveMatchForCamera")]
    [InlineData("GetTeamMembers")]
    [InlineData("GetFancyDetails")]
    public async Task Bound_tournament_camera_checks_the_session_role(string method)
    {
        var data = new PyList([new PyInt(79)]);
        IService service = new TourneyMgrService(matches: new TourneyMatchCallbacks(
            (_, _) => throw new InvalidOperationException(), (_, _) => ValueTask.CompletedTask,
            ActiveCameraAsync: (_, _, _) => ValueTask.FromResult<PyValue>(data),
            CameraDetailsAsync: (_, _, _, _, _) => ValueTask.FromResult<PyValue>(data)));
        var args = method is "GetTeamMembers" or "GetFancyDetails" ? Py.Tuple(new PyInt(79)) : new PyTuple([]);
        var request = Call("MachoBindObject", GameMasterRoles.Gml,
            [new PyInt(30002775), Py.Tuple(new PyStr(method), args)]);
        request.Session.Set("solarsystemid", new PyInt(30002775));
        await Assert.ThrowsAsync<MachoWrappedException>(async () => await service.CallAsync(request));

        request.Session.Set("accountRole", new PyLong(GameMasterRoles.Tournament));
        var response = Assert.IsType<PyTuple>(await service.CallAsync(request));
        if (method == "GetMatchSystem")
            Assert.Equal(new PyInt(30002775), response.Items[1]);
        else
            Assert.Same(data, response.Items[1]);
    }

    [Theory]
    [InlineData("ClaimPetition")]
    [InlineData("ClosePetition")]
    [InlineData("EscalatePetition")]
    [InlineData("GetClaimedPetitions")]
    [InlineData("GetLog")]
    [InlineData("GetPetitionQueue")]
    [InlineData("GetQueues")]
    [InlineData("PetitioneeChat")]
    [InlineData("UnClaimPetition")]
    public async Task Ticket_staff_routes_check_petitionee_and_preserve_player_routes(string method)
    {
        var result = new PyInt(7);
        IService service = new PetitionerService(_ => ValueTask.FromResult<PyValue?>(result));
        await RejectAsync(service, method, GameMasterRoles.Gml);
        Assert.Same(result, await service.CallAsync(Call(method, GameMasterRoles.Petitionee)));
        Assert.Same(result, await service.CallAsync(Call("GetPetitionMessages", 0)));
        Assert.Same(result, await service.CallAsync(Call("GetUnreadMessages", 0)));
    }

    [Theory]
    [InlineData(GameMasterRoles.Gml, "/giveitem", SlashService.NotGameMaster)]
    [InlineData(GameMasterRoles.Gmh, "/giveitem", "Usage: /giveitem <item name|typeID> [amount]")]
    [InlineData(0L, "/setstanding", SlashService.NotGameMaster)]
    [InlineData(GameMasterRoles.Gmh, "/setstanding", StandingCommands.Usage)]
    [InlineData(GameMasterRoles.Content, "/online", SlashService.NotGameMaster)]
    [InlineData(GameMasterRoles.WorldMod, "/online", "Select a character before using /online.")]
    public async Task Slash_roles_distinguish_item_grants_from_gm_menu_operations(long role, string command, string expected)
    {
        IService service = new SlashService(new ShipHealthCommands(null!, null!, () => 0),
            items: new ItemCommands(null!, null!, null!, () => 0), standings: new StandingCommands(null!, null!));
        var call = Call("SlashCmd", role, [new PyStr(command)]);
        call.Session.CharacterId = null;
        Assert.Equal(new PyStr(expected), await service.CallAsync(call));
    }

    [Theory]
    [InlineData("GenerateAbyssEncounterContent")]
    [InlineData("GenerateContentFromExistingPlan")]
    [InlineData("GetContentDetailsForShipLocation")]
    [InlineData("generate_abyss_npc_spawn_report")]
    public async Task Abyssal_devtools_require_qa(string method)
    {
        var report = new PyDict([]);
        IService service = new AbyssalContentManagerService((_, _) => ValueTask.FromResult<PyValue?>(report));
        PyValue[] args = [new PyInt(172), new PyInt(40), new PyInt(1)];
        await RejectAsync(service, method, GameMasterRoles.Gml, args);
        var result = await service.CallAsync(Call(method, GameMasterRoles.Qa, args));
        Assert.Same(method == "generate_abyss_npc_spawn_report" ? (PyValue)report : PyNone.Instance, result);
    }

    [Theory]
    [InlineData("qa_subscribe")]
    [InlineData("qa_unsubscribe")]
    [InlineData("qa_start_node_graph")]
    [InlineData("qa_stop_node_graph")]
    [InlineData("qa_start_node")]
    [InlineData("qa_stop_node")]
    [InlineData("qa_stop_active_nodes")]
    public async Task Node_graph_qa_operations_dispatch_only_with_qa_role(string method)
    {
        var calls = 0;
        IService service = new NodeGraphService((_, _) =>
        {
            calls++;
            return ValueTask.CompletedTask;
        });
        await service.CallAsync(Call(method, 0));
        await service.CallAsync(Call(method, GameMasterRoles.Gml));
        Assert.Equal(0, calls);
        await service.CallAsync(Call(method, GameMasterRoles.Qa));
        Assert.Equal(1, calls);
        await service.CallAsync(Call("process_client_blackboard_request", 0));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Staff_menu_commands_reject_an_ordinary_account_before_accessing_state()
    {
        IService service = new SlashService(new ShipHealthCommands(null!, null!, () => 0),
            items: new ItemCommands(null!, null!, null!, () => 0, containers: new HostServerTests.WireContainers()),
            skills: new SkillCommands(null!, null!, null!, null!, null!), teleport: new TeleportCommands(null!),
            spawn: new SpawnCommands(null!, null!));
        foreach (var command in new[]
        {
            "/getshipsetup 7", "/copyship 7 1", "/create 601 1", "/createitem 601 1", "/fit me 123",
            "/online 7", "/unfit me all", "/load me 123 4", "/unload me 123", "/heal 7 0",
            "/repairmodules 7", "/fetch 7", "/chowner 7 42", "/spawn \"Cargo Container\"",
            "/giveitem 601|1,123|4", "/giveallskills", "/moveme",
        })
            Assert.Equal(new PyStr(SlashService.NotGameMaster),
                await service.CallAsync(Call("SlashCmd", 0, [new PyStr(command)])));
        Assert.Equal(new PyStr(SlashService.NotGameMaster),
            await service.CallAsync(Call("SlashCmd", GameMasterRoles.HealSelf, [new PyStr("/repairmodules 7")])));
        Assert.Equal(new PyStr(SlashService.NotGameMaster),
            await service.CallAsync(Call("SlashCmd", GameMasterRoles.Gml, [new PyStr("/chowner 7 42")])));
    }

    [Fact]
    public async Task Public_qa_exposes_only_the_callers_character_id_to_an_ordinary_session()
    {
        var attempts = 0;
        IService service = new PublicQaToolsServerService(new PublicQaToolsRpcCallbacks(
            SlashCmdAsync: (_, _) =>
            {
                attempts++;
                return ValueTask.FromResult<PyValue?>(PyNone.Instance);
            }));
        Assert.Equal(new PyInt(42), await service.CallAsync(Call("SlashCmd", 0, [new PyStr("/mycharid")])));
        Assert.Same(PyNone.Instance, await service.CallAsync(Call("SlashCmd", 0, [new PyStr("/giveitem 601")])));
        Assert.Equal(0, attempts);
    }

    private static async Task RejectAsync(IService service, string method, long wrongRole, params PyValue[] args)
    {
        foreach (var role in new[] { 0, wrongRole })
            await Assert.ThrowsAsync<MachoWrappedException>(async () => await service.CallAsync(Call(method, role, args)));
    }

    private static ServiceCall Call(string method, long role, PyValue[]? args = null)
    {
        var session = new ClientSession { CharacterId = 42 };
        session.Set("accountRole", new PyLong(role));
        session.Set("role", new PyLong(long.MaxValue));
        return new ServiceCall { Method = method, Args = args ?? [], Session = session };
    }
}
