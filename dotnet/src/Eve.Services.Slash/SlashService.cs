using Eve.Macho;
using Eve.Services.Ships;
using Eve.Marshal;
using static Eve.Services.GameMasterRoles;

namespace Eve.Services.Slash;

/// <summary>
/// The game master's commands the client sends over RPC (<c>slash</c>): <c>SlashCmd("/name arguments")</c> runs one and answers with what it says. Only the
/// commands the modules that exist can carry out are here: <c>/dmg</c> and <c>/heal</c> (<see cref="ShipHealthCommands"/>) <c>/deathtest</c> (<see cref="DeathTestCommands"/>), <c>/suicide</c> (<see cref="SuicideCommands"/>), <c>/npc</c> (<see cref="NpcCommands"/>) and the item commands <c>/giveitem</c>, <c>/fit</c> and <c>/unfit</c> (<see cref="ItemCommands"/>), <c>/ess</c> (<see cref="EssCommands"/>), <c>/giveskill</c> (<see cref="SkillCommands"/>) and the V24 structure GM menu actions (<see cref="StructureGmCommands"/>); any other is answered as unknown.
/// </summary>
[Service("slash")]
public sealed partial class SlashService(ShipHealthCommands health, DeathTestCommands? death = null, SuicideCommands? suicide = null, NpcCommands? npcs = null, ItemCommands? items = null, SkillCommands? skills = null, IskCommands? isk = null, LoyaltyCommands? loyalty = null, StandingCommands? standings = null, TeleportCommands? teleport = null, AgentCommands? agent = null, FwCommands? fw = null, PiCommands? pi = null, IndustryCommands? industry = null, SpawnCommands? spawn = null, SkillBulkCommands? skillBulk = null, DogmaUpdateCommands? dogmaUpdate = null, KillRightCommands? killRight = null, AsteroidCommands? asteroids = null, SkyhookCommands? skyhook = null, EntityCommands? entity = null, EssCommands? ess = null, StructureGmCommands? structureGm = null, Func<ClientSession, bool>? hasLegacyAccess = null, StaffActionAudit? audit = null)
{
    private sealed record Command(long Roles, Func<ServiceCall, string, ValueTask<PyValue>> Run, bool Audit, bool Strict = false);

    private readonly Dictionary<string, Command> _commands =
        Commands(health, death, suicide, npcs, items, skills, isk, loyalty, standings, teleport, agent, fw, pi, industry, spawn, skillBulk, dogmaUpdate, killRight, asteroids, skyhook, entity, ess, structureGm, hasLegacyAccess);

    // Dispatch and discovery share the same registrations; absent providers expose no command.
    private static Dictionary<string, Command> Commands(
        ShipHealthCommands health, DeathTestCommands? death, SuicideCommands? suicide,
        NpcCommands? npcs, ItemCommands? items, SkillCommands? skills, IskCommands? isk, LoyaltyCommands? loyalty, StandingCommands? standings,
        TeleportCommands? teleport, AgentCommands? agent, FwCommands? fw, PiCommands? pi, IndustryCommands? industry, SpawnCommands? spawn, SkillBulkCommands? skillBulk, DogmaUpdateCommands? dogmaUpdate, KillRightCommands? killRight, AsteroidCommands? asteroids, SkyhookCommands? skyhook, EntityCommands? entity, EssCommands? ess, StructureGmCommands? structureGm, Func<ClientSession, bool>? hasLegacyAccess)
    {
        var commands = new Dictionary<string, Command>(StringComparer.Ordinal);
        bool MayChangeOthers(ClientSession session) =>
            hasLegacyAccess?.Invoke(session) == true || GameMasterRoles.Has(session, Gmh | Admin);
        void Add(string name, long roles, Func<ServiceCall, string, Task<string>> run, bool audit = true) =>
            commands.Add(name, new(roles, async (call, args) => new PyStr(await run(call, args)), audit));

        Add("/dmg", Gml | Qa | Admin, (call, argument) => health.DamageAsync(call.Session, argument, call.Cancellation));
        Add("/heal", Gml | HealSelf | HealOthers | WorldMod | Tournament | Admin, (call, argument) => health.HealAsync(call.Session, argument, call.Cancellation));
        Add("/repair", Gml | HealSelf | HealOthers | Admin, (call, argument) => health.HealAsync(call.Session, argument, call.Cancellation));
        Add("/repairmodules", Gml | HealSelf | HealOthers | Admin, (call, argument) => health.RepairModulesAsync(call.Session, argument, call.Cancellation));
        Add("/refill", Gmh | Admin | Qa, (call, argument) => health.RefillAsync(call.Session, argument, call.Cancellation));
        if (death is not null) Add("/deathtest", Gml | Qa | Admin, (call, argument) => death.RunAsync(call.Session, argument, call.Cancellation));
        if (suicide is not null) Add("/suicide", Gml | Qa | Admin, (call, _) => suicide.RunAsync(call.Session, call.Cancellation));
        if (npcs is not null) Add("/npc", Qa | WorldMod | Gmh | Admin, (call, argument) => npcs.RunAsync(call.Session, argument, call.Cancellation));
        if (items is not null)
        {
            Add("/mutatemax", Gmh | Admin | Qa, (call, argument) => items.MutateMaxAsync(call.Session, argument, call.Cancellation));
            Add("/clipfit", Gmh | Admin | Qa, (call, argument) => items.ClipFitAsync(call.Session, argument, call.Cancellation));
            Add("/unmutate", Gmh | Admin | Qa, (call, argument) => items.UnmutateAsync(call.Session, argument, call.Cancellation));
            Add("/giveitem", Gmh | Admin | Qa, (call, argument) => argument.Contains('|')
                ? items.GrantMultifitAsync(call.Session, argument, call.Cancellation)
                : MayChangeOthers(call.Session) ? items.GiveAsync(call.Session, argument, call.Cancellation)
                : Task.FromResult(NotGameMaster));
            Add("/ship", Gmh | Admin, (call, argument) => items.ShipAsync(call.Session, argument, call.Cancellation, "ship"));
            Add("/giveme", Gmh | Admin, (call, argument) => items.ShipAsync(call.Session, argument, call.Cancellation, "giveme"));
            commands.Add("/create", new(Gml | WorldMod | Admin, (call, args) => new(items.CreateClientAsync(call.Session, args, call.Cancellation)), true));
            commands.Add("/createitem", new(Gml | WorldMod | Gmh | Admin, (call, args) => new(items.CreateClientAsync(call.Session, args, call.Cancellation)), true));
            if (items.HasSpaceContainers)
            {
                Add("/cleanup", Gmh | Admin | Qa, (call, argument) => items.CleanupAsync(call.Session, argument, call.Cancellation));
                Add("/fetch", Gml | WorldMod | Admin, (call, argument) =>
                    items.ChangeContainerAsync(call.Session, argument, StaffContainerAction.Fetch, call.Cancellation));
                Add("/chowner", WorldMod | Admin, (call, argument) =>
                    items.ChangeContainerAsync(call.Session, argument, StaffContainerAction.ChangeOwner, call.Cancellation));
            }
            Add("/fit", Gml | WorldMod | Gmh | Admin, (call, argument) => items.FitAsync(call.Session, argument, call.Cancellation));
            Add("/unfit", Gml | WorldMod | Gmh | Admin, (call, argument) => items.UnfitAsync(call.Session, argument, call.Cancellation));
            Add("/online", Gml | WorldMod | Gmh | Admin, (call, argument) => items.OnlineAsync(call.Session, argument, call.Cancellation));
            commands.Add("/load", new(Gml | WorldMod | Gmh | Admin, (call, args) => new(items.LoadClientAsync(call.Session, args, call.Cancellation)), true));
            Add("/unload", Gml | WorldMod | Gmh | Admin, (call, argument) => items.UnloadClientAsync(call.Session, argument, call.Cancellation));
            Add("/getshipsetup", Gml | WorldMod | Gmh | Admin, (call, argument) => items.GetShipSetupAsync(call.Session, argument, call.Cancellation), audit: false);
            Add("/copyship", WorldMod | Gmh | Admin, (call, argument) => items.CopyShipAsync(call.Session, argument, call.Cancellation));
        }
        if (skills is not null)
            Add("/giveallskills", Qa | Gmh | Admin, (call, argument) => argument.Length == 0
                ? skills.GiveAsync(call.Session, "me all", call.Cancellation, mayChangeOthers: false)
                : Task.FromResult("Usage: /giveallskills"));
        if (skills is not null) Add("/giveskill", Qa | Gmh | Admin, (call, argument) => skills.GiveAsync(call.Session, argument, call.Cancellation, MayChangeOthers(call.Session)));
        if (skills is not null) Add("/removeskill", Qa | Gmh | Admin, (call, argument) => skills.RemoveAsync(call.Session, argument, call.Cancellation, MayChangeOthers(call.Session)));
        if (entity is not null) Add("/entity", WorldMod | Gmh | Admin, (call, argument) => entity.RunAsync(call.Session, argument, call.Cancellation));
        if (ess is not null) Add("/ess", Gml | Qa | Gmh | Admin, (call, argument) => ess.RunAsync(call, argument));
        if (structureGm is not null)
        {
            Add("/structure", WorldMod | Gmh | Admin, (call, argument) => structureGm.RunStructureAsync(call.Session, argument, call.Cancellation));
            Add("/extraction", Qa | WorldMod | Gmh | Admin, (call, argument) => structureGm.RunExtractionAsync(call.Session, argument, call.Cancellation));
        }
        if (skyhook is not null) Add("/skyhook", Qa | WorldMod | Gmh | Admin, (call, argument) => skyhook.RunAsync(call.Session, argument, call.Cancellation));
        if (asteroids is not null) Add("/asteroid", Gml | Qa | Admin, (call, argument) => asteroids.RunAsync(call.Session, argument, call.Cancellation), audit: false);
        if (killRight is not null) Add("/killright", Gmh | Admin, (call, argument) => killRight.RunAsync(call.Session, argument, call.Cancellation));
        if (dogmaUpdate is not null) Add("/dogmaupdate", Programmer | Gml | Admin, (call, _) => dogmaUpdate.RunAsync(call.Session, call.Cancellation));
        if (skillBulk is not null)
        {
            Add("/givestarterskills", Qa | Gmh | Admin, (call, argument) => skillBulk.GiveStarterAsync(call.Session, argument, call.Cancellation, MayChangeOthers(call.Session)));
            Add("/randomizeskills", Qa | Gmh | Admin, (call, _) => skillBulk.RandomizeAsync(call.Session, call.Cancellation));
            Add("/skillscopy", Gmh | Admin, (call, argument) => skillBulk.CopyAsync(call.Session, argument, call.Cancellation));
        }
        if (isk is not null)
        {
            Add("/isk", Gml | Gmh | Admin, (call, _) => isk.WalletAsync(call.Session, call.Cancellation), audit: false);
            Add("/addisk", Gmh | Admin, (call, argument) => isk.GiveAsync(call.Session, argument, call.Cancellation));
            Add("/wallet", Gml | Gmh | Admin, (call, _) => isk.WalletAsync(call.Session, call.Cancellation), audit: false);
            Add("/setisk", Gmh | Admin, (call, argument) => isk.SetAsync(call.Session, argument, call.Cancellation));
        }
        if (loyalty is not null)
        {
            Add("/lp", Gml | Gmh | Admin, (call, argument) => loyalty.SummaryAsync(call.Session, argument, call.Cancellation), audit: false);
            Add("/addlp", Gmh | Admin, (call, argument) => loyalty.AddAsync(call.Session, argument, call.Cancellation));
            Add("/setlp", Gmh | Admin, (call, argument) => loyalty.SetAsync(call.Session, argument, call.Cancellation));
        }
        if (standings is not null)
        {
            Add("/setstanding", Gmh | Admin, (call, argument) => standings.SetAsync(call.Session, argument, call.Cancellation));
            Add("/fullstandings", Gmh | Admin, (call, argument) => standings.MaxAgentAsync(call.Session, argument, call.Cancellation));
            Add("/maxagentstandings", Gmh | Admin, (call, argument) => standings.MaxAgentAsync(call.Session, argument, call.Cancellation));
        }
        if (teleport is not null)
        {
            Add("/moveme", Qa | Gmh | Admin, (call, argument) => teleport.MoveMeAsync(call.Session, argument, call.Cancellation));
            Add("/solar", Gml | WorldMod | Admin, (call, argument) => teleport.SolarAsync(call.Session, argument, call.Cancellation));
            Add("/tele", Gml | WorldMod | Admin, (call, argument) => teleport.TeleAsync(call.Session, argument, call.Cancellation));
            Add("/tr", Gml | WorldMod | Gmh | Admin, (call, argument) => teleport.TrAsync(call.Session, argument, call.Cancellation, MayChangeOthers(call.Session)));
            Add("/warpto", Gml | WorldMod | Admin, (call, argument) => teleport.WarpToAsync(call.Session, argument, call.Cancellation));
        }
        if (agent is not null) Add("/agent", Qa | Gmh | Admin, (call, argument) => agent.RunAsync(call.Session, argument, call.Cancellation));
        if (fw is not null) Add("/fw", Qa | Gmh | Admin, (call, argument) => fw.RunAsync(call.Session, argument, call.Cancellation));
        if (pi is not null) Add("/pi", Gml | WorldMod | Gmh | Admin, (call, argument) => pi.RunAsync(call.Session, argument, call.Cancellation));
        if (industry is not null)
            Add("/bp", Gml | Gmh | Admin, (call, argument) =>
            {
                if (!IsBlueprintGrant(argument))
                    return industry.RunAsync(call.Session, argument, call.Cancellation);
                if (!MayChangeOthers(call.Session))
                    return Task.FromResult(NotGameMaster);
                return items is not null
                    ? items.CreateBlueprintAsync(call.Session, argument, call.Cancellation)
                    : Task.FromResult("Blueprint creation is unavailable.");
            }, audit: false);
        if (spawn is not null)
        {
            commands.Add("/spawn", new(WorldMod | Spawn | Gmh | Admin, (call, args) => new(spawn.SpawnClientAsync(call.Session, args, call.Cancellation)), true));
            Add("/spawnn", WorldMod | Spawn | Gmh | Admin, (call, argument) => spawn.SpawnnAsync(call.Session, argument, call.Cancellation));
            Add("/unspawn", WorldMod | Spawn | Gmh | Admin, (call, argument) => spawn.UnspawnAsync(call.Session, argument, call.Cancellation));
            Add("/nuke", Qa | WorldMod | Gmh | Admin, (call, _) => spawn.NukeAsync(call.Session, call.Cancellation));
        }
        return commands;
    }

    /// <summary>
    /// Adds a command the server does not have itself (a mod's). Only for start-up: the commands do not change while clients call them. False when the name is taken.
    /// </summary>
    public bool TryAdd(string name, Func<ServiceCall, string, Task<string>> command) => _commands.TryAdd("/" + name, new(Staff, async (call, args) => new PyStr(await command(call, args)), true));

    public void AddOperatorCommand(string name, long roles, Func<ServiceCall, string, Task<string>> run) =>
        _commands.Add("/" + name, new(roles, async (call, args) => new PyStr(await run(call, args)), false, Strict: true));

    public bool Has(string name) => _commands.ContainsKey("/" + name);

    /// <summary>The item commands, or null when this host has none.</summary>
    public ItemCommands? Items { get; } = items;

    /// <summary>The answer to a session without a GM role: the commands are the game masters' tools only.</summary>
    public const string NotGameMaster = "Command requires a game master role.";

    /// <summary><c>ReportSlashCommandUsage(command)</c>: the client says a command was used; nothing is kept.</summary>
    [Method("ReportSlashCommandUsage")]
    public ValueTask<PyValue> ReportSlashCommandUsage(ServiceCall call) => ValueTask.FromResult<PyValue>(PyNone.Instance);

    private static bool MayRun(ClientSession session, Command command, bool legacy) =>
        (legacy && !command.Strict && command.Roles != Staff) || GameMasterRoles.Has(session, command.Roles);

    private static bool IsBlueprintGrant(string argument) =>
        argument.Length > 0 && char.IsAsciiDigit(argument[0]);

    /// <summary><c>SlashCmd(command)</c>: runs the command; <c>/</c> returns the V24 command catalog as a UserError.</summary>
    [Method("SlashCmd")]
    public async ValueTask<PyValue> SlashCmd(ServiceCall call)
    {
        var legacy = hasLegacyAccess?.Invoke(call.Session) == true;
        var text = (JsSemantics.StringValue(call.Arg(0)) ?? "").Trim();
        var space = text.IndexOfAny([' ', '\t']);
        var name = "/" + (space < 0 ? text : text[..space]).TrimStart('/').ToLowerInvariant();
        if (text == "/" || name == "/help")
        {
            if (!legacy && !GameMasterRoles.Has(call.Session, Staff | Petitionee | Banning | AccountManagement | RoleAdmin | WorldMod | Legioneer | Programmer | Tournament | Spawn | HealSelf | HealOthers))
                return new PyStr(NotGameMaster);
            var names = _commands.Where(entry => MayRun(call.Session, entry.Value, legacy))
                .OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => $"'{entry.Key[1..]}'");
            var catalog = new PyStr($"Commands: [{string.Join(", ", names)}]");
            if (name == "/help")
                return catalog;
            throw MachoErrors.ThrowUserError("", ("reason", catalog));
        }
        var argument = space < 0 ? "" : text[(space + 1)..].Trim();
        if (!_commands.TryGetValue(name, out var command))
            return legacy || GameMasterRoles.Has(call.Session, Staff | WorldMod | Legioneer | Programmer | Tournament | Spawn | HealSelf | HealOthers)
                ? new PyStr($"Unknown command: {text}. Use /help.")
                : new PyStr(NotGameMaster);
        if (!MayRun(call.Session, command, legacy))
            return new PyStr(NotGameMaster);
        try
        {
            if (audit is not null && (command.Audit || (name == "/bp" && IsBlueprintGrant(argument))))
            {
                var target = argument.Length == 0
                    ? FormattableString.Invariant($"character:{call.Session.CharacterId} ship:{call.Session.GetInt("shipid")} system:{call.Session.GetInt("solarsystemid")}")
                    : argument;
                return await audit(call, name, target, () => command.Run(call, argument));
            }
            return await command.Run(call, argument);
        }
        catch (Exception error) when (error is not OperationCanceledException and not MachoWrappedException and not RpcArgumentException)
        {
            throw new RpcFailureWithReplyException("Command failed. Check its result before retrying.", error);
        }
    }
}
