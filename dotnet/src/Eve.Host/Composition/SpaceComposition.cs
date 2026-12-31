using System.Net;
using System.Net.Sockets;
using Eve.Characters;
using Eve.Data;
using Eve.Host;
using Eve.Host.Persistence.Killmails;
using Eve.Identity;
using Eve.Dogma;
using Eve.Fitting;
using Eve.GameStore;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Inventory;
using Eve.Ships;
using Eve.Marshal;
using Eve.Npc;
using Eve.Sde;
using Eve.Skills;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;
using Sentry;
using Eve.Services;
using Eve.Services.CharacterSelect;
using Eve.Services.Core;
using Eve.Services.Dogma;
using Eve.Services.Inventory;
using Eve.Services.CharacterInfo;
using Eve.Services.Skills;
using Eve.Services.Slash;
using Eve.Services.Space;
using Eve.Services.Space.Sites;
using Eve.Space;
using Eve.Services.Station;
using Eve.Services.Wallet;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private Eve.Services.Space.Scanning.ICosmicSiteSource? scanBookmarkSites;
    private Eve.Services.Space.Sites.SdeSiteAnchors? _siteAnchors;
    private async Task EnsureSitesAsync(int solarSystemId)
    {
        try
        {
            PutInSpaceAgents(solarSystemId);
            if (cosmicSites is { } director)
                await director.EnsureAsync(solarSystemId);
            // the containers the fill has just placed go into the scene at once (a pilot's entry restores the rest)
            if (spaceContainers is { } placed)
                await placed.RestoreSiteContainersAsync(solarSystemId);
            // the resources of the gas and ore sites (their clouds and rocks) are put back in the scene for the pilot who came
            if (spaceContainers is { } resources && cosmicSites is { } sitesOfResources)
                await resources.RestoreSiteResourcesAsync(solarSystemId, [.. (await sitesOfResources.ActiveAsync(solarSystemId)).Select(site => site.InstanceId)]);
            if (spaceContainers is { } rocks && homefront is { } operations)
                await rocks.RestoreSiteResourcesAsync(solarSystemId, [.. (await operations.ActiveAsync(solarSystemId)).Select(site => site.InstanceId)]);
            // a pilot in the system brings its sites' first waves (a scene is made for the pilot; a wave already in it is not made twice)
            if (siteNpcs is { } npcs)
                await npcs.SpawnForSystemAsync(solarSystemId);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"eve-host: the sites of system {solarSystemId} could not be made: {error.Message}");
        }
    }

    /// <summary>

    /// a handler for, so a penalty scheduled by one process is settled by any process that has the handler.
    /// </summary>
    private UndockContraband customs = default!;

    private async Task LoadCustomsPenaltyAsync()
    {
        var contrabandSchema = Env("EVE_CONTRABAND_SCHEMA", UndockContraband.DefaultSchema);
        await UndockContraband.MigrateAsync(source, contrabandSchema);
        // the pilot's smuggling chance is the attribute 445 of its implants and skills (EVE.js resolveCharacterSmugglingChance)
        customs = await UndockContraband.LoadAsync(sde, items, solarSystems, source, economyWallets,
            scheduler: foundations.Scheduler, relations: foundations.Relations,
            smugglingChance: (character, token) => SkillHandlerService.SmugglingChanceAsync(items, dogma, skills, character, token),
            nowMs: now, schema: contrabandSchema, standingCommitted: change =>
                StandingSetNotification.SendModified(characterSessions.Of(change.Object), change));
    }

    /// <summary>The player bounty payouts: their job is registered with the shared scheduler whether or not the simulation runs (a process runs the kinds it has a handler for).</summary>
    private Eve.Services.Crimewatch.PlayerBountyKills? playerBountyKills;

    private void LoadPlayerBounties()
    {
        // a pilot's kill claims the bounties on the victim (pilot, corporation, alliance); the payout is credited by its own job, once
        playerBountyKills = new Eve.Services.Crimewatch.PlayerBountyKills(
            new Eve.Crimewatch.PlayerBountyStore(source, crimewatchSchema), crimewatchSchema, economyWallets,
            ReadBasePricesAsync,
            async (characterId, token) => await characters.GetAsync(characterId, token) is { } character
                ? (character.CorporationId, character.AllianceId ?? 0)
                : null);
        foundations.Scheduler.Register(Eve.Services.Crimewatch.PlayerBountyKills.PayoutJobKind, async (context, token) =>
        {
            var settlement = await playerBountyKills.SettlePayoutAsync(context.Connection, context.Transaction,
                context.Payload<Eve.Services.Crimewatch.PlayerBountyPayoutDue>()!.PayoutId, now(), token);
            if (settlement is not { Replayed: false }) return;
            foreach (var credit in settlement.Entries.Where(entry => entry.Amount > 0))
                await foundations.Events.PublishInTransactionAsync(context.Connection, context.Transaction,
                    "player-bounty.paid", credit, settlement.OperationKey, token);
            context.AfterCommit(_ =>
            {
                economyWallets.AnnounceSettlements(settlement);
                return Task.CompletedTask;
            });
        });
        foundations.Events.Subscribe("player-bounty.inbox", ["player-bounty.paid"], async (context, token) =>
        {
            var credit = context.Event.Payload<Eve.Wallet.JournalEntry>()!;
            await notificationMailbox!.WriteNotificationsAsync(1_000_125, 14, 10, [credit.OwnerId],
                $"bounty-paid:{credit.Id}", new JsonObject
                {
                    ["victimID"] = credit.CounterpartyId, ["amount"] = (double)credit.Amount,
                    ["bounty"] = (double)credit.Amount,
                }, token, context);
        });
    }

    private async Task<IReadOnlyDictionary<long, decimal>> ReadBasePricesAsync(IReadOnlyList<long> typeIds, CancellationToken cancellationToken)
    {
        var prices = new Dictionary<long, decimal>();
        foreach (var row in await sde.ReadAsync("types", typeIds, cancellationToken))
        {
            if (row.Doc.ValueKind == System.Text.Json.JsonValueKind.Object && row.Doc.TryGetProperty("basePrice", out var price) && price.TryGetDecimal(out var value))
                prices[row.Key] = value;
        }
        return prices;
    }

    private void RegisterDynamicBountyJobs()
    {
        DynamicBountyJobs.Register(foundations.Scheduler,
            _dynamicBounty ?? throw new InvalidOperationException("The DBS store is not wired."),
            systemId => characterSessions?.InSolarSystem(systemId) ?? [],
            message => Console.Error.WriteLine($"eve-host: {message}"));
    }

    private async Task ScheduleDynamicBountyProcessAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, int systemId, long nextAtMs, CancellationToken cancellationToken) =>
        await DynamicBountyJobs.ScheduleProcessAsync(foundations.Scheduler, connection, transaction, systemId, nextAtMs, cancellationToken);

    private async Task RecordDynamicBountyPaidInTransactionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, int systemId, decimal grossAmount, long nowMs, CancellationToken cancellationToken)
    {
        var update = await (_dynamicBounty ?? throw new InvalidOperationException("The DBS store is not wired."))
            .RecordPaidAsync(connection, transaction, systemId, grossAmount, nowMs, cancellationToken);
        if (update is { Activated: true })
            await ScheduleDynamicBountyProcessAsync(connection, transaction, systemId, update.NextAtMs, cancellationToken);
    }

    private async Task RecordDynamicBountyLossInTransactionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ShipLoss loss, CancellationToken cancellationToken)
    {
        if (loss.Cause != ShipLossCause.Player || loss.KillerCharacterId <= 0 || loss.KillerCharacterId == loss.CharacterId)
            return;
        await dogma.EnsureTypesAsync([loss.ShipTypeId], cancellationToken);
        if (dogma.Type(loss.ShipTypeId) is not { CategoryId: 6 } ship || ship.GroupId == 29)
            return;

        var contents = (loss.Contents ?? []).Select(item => (item.TypeId, item.Quantity)).ToArray();
        var typeIds = contents.Select(item => (long)item.TypeId).Append(loss.ShipTypeId).Distinct().ToArray();
        var prices = await ReadBasePricesAsync(typeIds, cancellationToken);
        var iskLost = Eve.Services.Crimewatch.PlayerBountyKills.LossValueOf(loss.ShipTypeId, contents, prices);
        var update = await (_dynamicBounty ?? throw new InvalidOperationException("The DBS store is not wired."))
            .RecordLossAsync(connection, transaction, loss.SolarSystemId, loss.ShipId, iskLost, now(), cancellationToken);
        if (update is { Activated: true })
            await ScheduleDynamicBountyProcessAsync(connection, transaction, loss.SolarSystemId, update.NextAtMs, cancellationToken);
    }

    private async Task<double[]?> ReadExpeditionStarAsync(int system, CancellationToken token)
    {
        var stars = await sde.ReadByFieldAsync("mapStars", "solarSystemID", [system], token);
        if (stars.FirstOrDefault()?.Doc is not { } star || !star.TryGetProperty("position", out var position) ||
            !position.TryGetProperty("x", out var x) || !position.TryGetProperty("y", out var y) ||
            !position.TryGetProperty("z", out var z))
            return null;
        return [x.GetDouble(), y.GetDouble(), z.GetDouble()];
    }

    private async Task SpaceSimulation()
    {
        await Eve.Services.Space.Beacons.AnalysisBeaconStore.MigrateAsync(source, spaceSchema);
        interferenceStore = new Eve.Services.Space.Beacons.AnalysisBeaconStore(source, spaceSchema);
        _siteAnchors ??= new Eve.Services.Space.Sites.SdeSiteAnchors(sde);
        _dynamicBounty = new PgDynamicBountyStore(source,
            solarSystems.Systems.Select(system => new DynamicBountySystem(system.Id, system.RegionId, system.Security)), npcSchema);
        RegisterDynamicBountyJobs();
        await LoadCustomsPenaltyAsync();
        LoadPlayerBounties();
        // A new simulation session starts without drone balls; settle persisted in-space drone rows before sessions can enter it.
        await ships.RecoverStrandedDronesAfterSimulationLossAsync();
        sim = null;
        spaceSessions = null;
        spaceContainers = null;
        spaceDrones = null;
        cosmicSites = null;
        siteNpcs = null;
        var npcAuthority = NpcAuthority.Load();
        pirateRegions = npcAuthority;
          var npcTypeIds = npcAuthority.Profiles.Select(profile => profile.ShipTypeId).Distinct().ToArray();
          var securityStatusKillBonusAttributeId = dogma.AttributeId("entitySecurityStatusKillBonus")
              ?? throw new InvalidOperationException("The SDE is missing entitySecurityStatusKillBonus.");
          await dogma.EnsureTypesAsync(npcTypeIds);
          if (npcTypeIds.Any(typeId => dogma.Type(typeId) is null))
          {
              throw new InvalidOperationException("The NPC profiles contain ship types missing from the SDE.");
          }
        var securityRecovery = new Eve.Services.Crimewatch.NpcSecurityStatusRecoverySubscriber(
            new Eve.Crimewatch.PgCrimewatchStore(source, crimewatchSchema),
            foundations.Scheduler,
            foundations.Events,
            foundations.Relations,
              profile => npcAuthority.Profile(profile) is { } npc
                  ? new Eve.Services.Crimewatch.NpcSecurityStatusProfile(
                      npc.Bounty, npc.CorporationId, npc.FactionId, npc.ShipTypeId,
                      Eve.Npc.NpcSecurityStatusRecovery.IsEligibleFaction(npc.FactionId),
                      dogma.Type(npc.ShipTypeId)!.Attributes.GetValueOrDefault(securityStatusKillBonusAttributeId))
                  : null,
            async (connection, transaction, characterId, token) =>
                1.0 + ((await skills.LevelAsync(connection, transaction, characterId, 3358, token)) * 0.05),
              (previous, killBonusPercent, fastTalk) => Eve.Npc.NpcSecurityStatusRecovery.TryNext(killBonusPercent, previous, fastTalk));
        securityRecovery.Register();
        foundations.Events.Subscribe("npc.security-status-notifications", ["npc.security_status.recovered"],
            (context, _) =>
            {
                var notice = context.Event.Json();
                if (notice.TryGetProperty("characterId", out var character) &&
                    character.TryGetInt64(out var characterId) && characterId > 0 &&
                    notice.TryGetProperty("status", out var status) &&
                    status.TryGetDouble(out var securityStatus) && double.IsFinite(securityStatus))
                {
                    characterSessions.Of(characterId)?.SendNotification("OnSecurityStatusUpdate", "charid", Py.Number(securityStatus));
                }
                return Task.CompletedTask;
            });
        if (Env("EVE_SIM", "on") is not ("off" or "0" or "false"))
        {
            var socket = Env("EVE_SIM_SOCKET", DefaultSimSocket(OperatingSystem.IsWindows()));
            sim = socket.StartsWith("tcp:", StringComparison.Ordinal)
                ? SimClient.ToTcpSocket(socket["tcp:".Length..], message => Console.Error.WriteLine($"eve-host: {message}"))
                : SimClient.ToUnixSocket(socket, message => Console.Error.WriteLine($"eve-host: {message}"));
            sim.Start();
            // a mining cycle's ledger entry: written in the event's transaction, so a replayed event writes nothing (the entry id is the event id)
            // the mining ledger is a table of the space schema (MiningLedgerStore), read through the rowset read side; the rows the game store held before are copied once
            // (the copy adds only the entries that are not there, so a second start adds none)
            await using (var ledgerConnection = await source.OpenConnectionAsync())
            await using (var ledgerTransaction = await ledgerConnection.BeginTransactionAsync())
            {
                await Eve.Ships.MiningLedgerStore.ImportAsync(ledgerConnection, ledgerTransaction, spaceSchema,
                    (await mailStore.LoadTableAsync("miningLedger")) as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject(),
                    Eve.Ships.MiningLedgerStore.FileTimeOf(now()));
                await ledgerTransaction.CommitAsync();
            }
            var miningLedger = new MiningLedgerRecorder(spaceSchema);
            foundations.Events.Subscribe("mining.ledger", [Eve.Ships.OreMinedEvent.Topic, Eve.Ships.MoonMiningObserverEvent.Topic], (context, token) => miningLedger.RecordAsync(context, token));
            // the containers of the sites: their rows are kept in the sites schema. The type of a container is the static data's type of its name in the
            // container groups (306 Spawn, 314, 1207 Scatter); a name the static data does not have falls back to the lowest type id of the kind's group
            var siteContainers = new Eve.Services.Space.SiteContainerStore(source);
            await Eve.Services.Space.SiteContainerStore.MigrateAsync(source);
            // Hacking windows live in this Host's memory. Any active reservation from its previous process has no board to resume.
            await siteContainers.ResetActiveHackAttemptsAsync(now());
            var containerRows = (await sde.ReadByFieldAsync("types", "groupID", new long[] { 306, 314, 1207 }))
                .Select(row => (Name: row.Doc.GetProperty("name").GetProperty("en").GetString() ?? "", TypeId: (int)row.Key, GroupId: row.Doc.GetProperty("groupID").GetInt32(),
                    Published: row.Doc.TryGetProperty("published", out var published) && published.ValueKind == System.Text.Json.JsonValueKind.True))
                .ToList();
            // a name several types share (the static data has such names) resolves to one of them, with a warning for the others (SiteContainerTypes)
            var containerTypes = Eve.Services.Space.Sites.SiteContainerTypes.ByName(
                containerRows.Select(row => new Eve.Services.Space.Sites.SiteContainerType(row.Name, row.TypeId, row.GroupId, row.Published)),
                message => Console.Error.WriteLine($"eve-host: {message}"));
            (int TypeId, int GroupId) FallbackOf(int group) => containerRows.Where(row => row.GroupId == group).OrderBy(row => row.TypeId).Select(row => (row.TypeId, row.GroupId)).First();
            var fallbackData = FallbackOf(306);
            var fallbackRelic = FallbackOf(1207);
            // Only use names that resolve back to the same scatter container at placement.
            var scatterIds = containerTypes.Values.Where(type => type.GroupId == 1207).Select(type => type.TypeId).ToArray();
            await dogma.EnsureTypesAsync(scatterIds);
            var dungeonCatalog = Eve.Dungeons.DungeonCatalog.LoadEmbedded();
            var ice = (await sde.ReadAsync("dungeons", [SiteTemplates.ShatteredIceDungeon])).SingleOrDefault();
            var templates = SiteTemplates.Load().WithHackableContainers(scatterIds.Select(dogma.Type).OfType<TypeDef>())
                .WithShatteredIce(dungeonCatalog, ice is not null && ice.Doc.TryGetProperty("dungeonNameID", out var nameId)
                    && nameId.ValueKind == JsonValueKind.Number && nameId.TryGetInt32(out var iceNameId) ? iceNameId : null);
            // the sites of J-space: each wormhole system's class from the committed data (its plan is WormholeSites, the wormhole templates)
            var jSpaceClasses = Eve.Universe.JSpaceSystems.Load().ToDictionary(system => system.Id, system => system.WormholeClass);
            var siteAnchors = _siteAnchors ??= new Eve.Services.Space.Sites.SdeSiteAnchors(sde);
            cosmicSites = new Eve.Services.Space.Sites.CosmicSiteDirector(
                source, foundations.Content, foundations.Scheduler, templates, siteAnchors, solarSystems,
                message => Console.Error.WriteLine($"eve-host: {message}"), system => spaceSessions?.HasPilotsIn(system) ?? false,
                system => jSpaceClasses.TryGetValue(system, out var wormholeClass) ? wormholeClass : null);
            cosmicSites.Attach(foundations.Content, foundations.Events);
            cosmicSites.PiratesOf = system => solarSystems.Get(system) is { } place ? npcAuthority.PirateOfRegion(place.RegionId) : null;
            cosmicSites.Containers = siteContainers;
            cosmicSites.NewContainerAsync = (connection, transaction, typeId, system) =>
                items.CreateAsync(connection, transaction, new Eve.Inventory.NewItem(typeId, 0, system, Eve.Ships.CharacterShips.InSpaceFlag, 1, true));
            cosmicSites.ContainerType = (name, relic) => containerTypes.TryGetValue(name, out var found) ? found : relic ? fallbackRelic : fallbackData;
            var npcWrecks = new NpcWrecks(npcAuthority, () => NpcLoot.LoadAsync(sde), ships);
            spaceSessions = new SpaceSessions(sim, ships, dogma, stations, solarSystems, now, message => Console.Error.WriteLine($"eve-host: space: {message}"), localTimers: foundations.LocalTimers, spaceItems: spaceItemStore) { RookieShipOfRace = race => catalog.Race(race)?.ShipTypeId, Npcs = new NpcSelector(npcAuthority), NpcWrecks = npcWrecks, BeltRats = new BeltRats(npcAuthority, BeltRatConfig.FromEnvironment(Environment.GetEnvironmentVariable), type => NpcHull.HasHitPoints(dogma.Type(type)), type => dogma.Type(type) is { } hull ? NpcDropper.HullClassOf(dogma.GroupName(hull.GroupId)) : null), AutoReloadUsers = AutoReloadUserIds(Env("EVE_AUTO_RELOAD_ACCOUNTS", "")), WarpAcceptedAsync = (characterId, token) => AchievementTracker.RecordWarpAsync(characterId, now(), token) };
            WireKillRightCallbacks();
            spaceSessions.ReadKillMarksAsync = (shipId, token) =>
                Eve.Host.Persistence.Killmails.PersistenceShipKillMarks.ReadCountAsync(mailStore, shipId, token);
            spaceSessions.PodLearningChanged = announcer.AnnounceLearningChangedAsync;
            if (shipLogos is { } logos)
                spaceSessions.ReadShipLogos = logos.FittingsAsync;
            dogmaSync.RefreshSpaceShip = (session, token) => spaceSessions.RefreshShipAsync(session, token);
            dogmaSync.PrepareSpaceDogma = spaceSessions.PrepareSpaceDogmaAsync;
            spaceSessions.TimedActions = foundations.Scheduler;
            spaceSessions.RegisterEmanationExpiry(foundations.Scheduler);
            foundations.Scheduler.Register(Eve.Services.Space.SpaceSessions.ShipSelfDestructJobKind, spaceSessions.CompleteShipSelfDestructAsync);
            // the stargate lists and tolls: the embedded client data, or the export named by EVE_CLIENT_SDE_DIR where it holds the file
            var clientDirectory = Env(Eve.Universe.ClientStaticData.DirectoryVariable, "");
            spaceSessions.GateRules = await Eve.Services.Space.Gates.GateRules.LoadAsync(sde, clientDirectory);
            spaceSessions.AcademyDeclined = (character, reason) =>
                notices.Publish("eve_public.academy.ships.api.DeclinedNotice", PublicGateway.ProtoWriter.Identifier((int)reason), character);
            spaceSessions.EnforcedNpcFlags = await Eve.Universe.ClientStaticData.EnforcedNpcFlagsAsync(clientDirectory);

            var beaconEffects = await Eve.Universe.WormholeEffects.LoadAsync(sde);
            await dogma.EnsureTypesAsync(beaconEffects.Values.Select(beacon => beacon.TypeId));
            var beaconModifiers = beaconEffects.Values.ToDictionary(beacon => beacon.TypeId,
                beacon => Eve.Dogma.SystemEnvironment.EffectOf(dogma, beacon.TypeId));
            var environments = new Dictionary<int, IReadOnlyList<Eve.Dogma.EffectDef>>();
            foreach (var system in Eve.Universe.JSpaceSystems.Load())
            {
                if (system.Effect is { } effectName && system.EffectClass is int effectClass
                    && beaconEffects.TryGetValue((effectName, effectClass), out var beacon)
                    && beaconModifiers[beacon.TypeId] is { } environment)
                {
                    environments[system.Id] = [environment];
                }
            }
            spaceSessions.SystemEnvironment = id =>
            {
                var storms = roamingWeather?.EffectsFor(id) ?? [];
                return environments.TryGetValue(id, out var environment) ? [.. environment, .. storms] : storms;
            };

            // (embedded; EVE_WORMHOLES=off turns the wormholes off). The ends of a system are placed with its scene (SpaceSessions); a collapse or an opening is published to it
            if (Env("EVE_WORMHOLES", "on") is not ("off" or "0" or "false"))
            {
                var wormholeSchema = Env("EVE_WORMHOLE_SCHEMA", Eve.Wormholes.WormholeStore.DefaultSchema);
                await Eve.Wormholes.WormholeWorld.MigrateAsync(source, wormholeSchema);
                var wormholes = new Eve.Wormholes.WormholeWorld(source, foundations.Scheduler, wormholeSchema,
                    await Eve.Universe.WormholeTypeCatalog.LoadAsync(sde),
                    await Eve.Universe.WormholeSystemClasses.LoadAllAsync(clientDirectory),
                    Eve.Universe.JSpaceSystems.Load(),
                    solarSystems.Systems.ToDictionary(system => system.Id, system => system.NebulaTypeId));
                await wormholes.EnsureWorldAsync(ulong.Parse(Env("EVE_WORMHOLE_SEED", "20261012"), System.Globalization.CultureInfo.InvariantCulture), now());
                wormholes.RegisterJobs();
                spaceSessions.BindWormholes(wormholes);
            }

            WireGateTolls(spaceSessions, source, economyWallets, foundations.Scheduler);
            spaceSessions.InspectUndockContrabandAsync = customs.InspectAsync;
            spaceSessions.ApplyContrabandPenaltyAsync = customs.ApplyAsync;
            npcWrecks.Warm();
            // the periodic work of the space features is jobs of the shared scheduler, not timers of their own
            bountyStore = new PgBountyStore(source, economyWallets, npcSchema, message => Console.Error.WriteLine($"eve-host: bounty: {message}"),
                async (characterId, token) =>   // the member's corporation and its ISK tax rate, read when the bounty is paid
                {
                    var member = await corporations.MemberAsync(characterId, token);
                    var corporation = member is null ? null : await corporations.GetAsync(member.CorporationId, token);
                    return corporation is null ? null : new BountyTaxTerms(corporation.Id, corporation.IsNpc, corporation.TaxRate);
                });
            spaceSessions.UseBounties(bountyStore);
            await spaceSessions.RestorePlacementCleanupAsync(foundations.Scheduler);
            spaceSessions.ReadBountySharersAsync = FleetSharersAsync;
            spaceSessions.ReservePlayerBountyAsync = ReservePlayerBountyAsync;
            spaceSessions.Ess = Ess;   // the Main Bank share of a bounty earned in an ESS system
            spaceSessions.PrepareSolarSystemForEntryAsync = (systemId, token) => PlaceEssBallAsync(sim, systemId, token);
            spaceSessions.DynamicBounties = _dynamicBounty;
            spaceSessions.RecordDynamicBountyPaidInTransactionAsync = RecordDynamicBountyPaidInTransactionAsync;
            spaceSessions.RecordDynamicBountyLossInTransactionAsync = RecordDynamicBountyLossInTransactionAsync;
            spaceSessions.Events = foundations.Events;   // what happens in space is announced on the bus as well
            spaceSessions.BuffStore = new Eve.Ships.PgShipBuffStore(source, spaceSchema);   // the buffs a restart keeps (track C8)
            ships.TransitionEventWriter = spaceSessions.Transitions.WriteEventAsync;
            spaceSessions.SafetyLevelOf = (character, token) => crimewatchStore.SafetyOfAsync(character, token);   // the ship safety the pilot has set
            spaceSessions.Aggression = async (request, token) => await crimewatchRuntime.RecordAggressionAsync(request, token);   // timers and flag changes for an attack
            spaceSessions.ModuleAggression = async (request, moduleId, token) => await crimewatchRuntime.RecordModuleAggressionAsync(request, moduleId, token);
            spaceSessions.NpcModuleAggression = crimewatchRuntime.RecordNpcModuleAggressionAsync;
            spaceSessions.ModuleCombatActivityEnded = crimewatchRuntime.EndModuleCombatActivityAsync;
            spaceSessions.ModuleCombatActivityUpdated = crimewatchRuntime.RefreshModuleCombatActivityAsync;
            spaceSessions.PilotCombatActivitiesEnded = crimewatchRuntime.EndModuleCombatActivitiesOfAsync;
            spaceSessions.SecurityStatusOf = securityStatusOf;   // the ship in space shows it
            spaceSessions.TriglavianStandingOf = async (character, token) => await foundations.Relations.ValueAsync(
                Eve.Relations.RelationKinds.Standing.Name, Eve.Services.Space.Pochven.PochvenRules.TriglavianFactionId, character, cancellationToken: token);
            spaceSessions.CrimewatchStateOf = crimewatchRuntime.StateOfAsync;
            spaceSessions.RecordNpcTimerAsync = crimewatchRuntime.RecordNpcTimerAsync;
              spaceSessions.PilotEnteredSystem = crimewatchRuntime.OnSystemEnteredAsync;
            spaceSessions.LifecycleBlockers = async (action, session, _, token) =>
            {
                if (session.CharacterId is not { } characterId || characterId <= 0)
                    return Array.Empty<string>();
                var blockers = new List<string>();
                var state = await crimewatchRuntime.StateOfAsync(characterId, token);
                var currentTime = now();
                if ((action is Eve.Services.Space.ShipLifecycleAction.Board or Eve.Services.Space.ShipLifecycleAction.Eject) &&
                    state.IsCriminal(currentTime) && state.SolarSystemId is > 0 and <= int.MaxValue &&
                    solarSystems.Get((int)state.SolarSystemId)?.Security >= 0.5)
                    blockers.Add("concord_pursuit");
                if (action != Eve.Services.Space.ShipLifecycleAction.Board && state.HasWeaponsTimer(currentTime))
                    blockers.Add("weapon_timer");
                if (action == Eve.Services.Space.ShipLifecycleAction.SafeLogoff &&
                    (state.PvpUntilMs > currentTime || state.NpcUntilMs > currentTime))
                    blockers.Add("combat_timer");
                return blockers;
            };
            spaceSessions.InvalidateInsuranceForBoarding = async (boarded, token) =>
            {
                await insuranceService.InvalidateShipAsync(new Eve.Services.Core.InsuranceInvalidationRequest(
                    boarded.ShipId, Eve.Services.Core.InsuranceInvalidationReason.Boarded,
                    boarded.BoardedAtFileTime, boarded.ActorCharacterId,
                    boarded.ActorCorporationId > 0 ? boarded.ActorCorporationId : null), token);
            };
            spaceSessions.QueueInsuranceSettlementAsync = (connection, transaction, loss, token) =>
                InsuranceSettlementJob.ScheduleAsync(foundations.Scheduler, connection, transaction, loss, now(), token);
            var npcFactionStanding = new Eve.Services.Space.NpcFactionStanding(foundations.Relations, now);
            spaceSessions.NpcDestroyed += RecordFactionWarfareNpcKill;
            spaceSessions.NpcDestroyed += kill =>
            {
                if (kill.FinalBlowCharacterId <= 0 || kill.Profile.FactionId <= 0)
                    return;
                try
                {

                    var standing = npcFactionStanding.ApplyAsync(kill.FinalBlowCharacterId, kill.Profile.FactionId, kill.SolarSystemId,
                        CancellationToken.None, kill.Profile.CorporationId, kill.NpcTypeId).GetAwaiter().GetResult();
                    if (standing is { } changed)
                    {
                        StandingSetNotification.SendModified(characterSessions.Of(changed.Object), changed);
                    }
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"eve-host: faction standing of the kill of ship {kill.ShipId} could not be applied: {error}");
                }
            };
            WireConcordResponseCallback(crimewatchRuntime, spaceSessions);
            crimewatchRuntime.Aggressed += result =>
            {
                const string pvpTimer = "UI/Inflight/SafeLogoff/SafeLogoffCantHavePvpTimerBody";
                var currentTime = now();
                if (result.Outcome.Attacker.PvpUntilMs > currentTime &&
                    characterSessions.Of(result.Request.Attacker) is { } attacker)
                    spaceSessions.CancelSafeLogoff(attacker, reasonCode: null, failedConditions: [pvpTimer]);
                if (result.Outcome.Target is { } target && target.PvpUntilMs > currentTime &&
                    result.Request.Target != result.Request.Attacker &&
                    characterSessions.Of(result.Request.Target) is { } recipient)
                    spaceSessions.CancelSafeLogoff(recipient, reasonCode: null, failedConditions: [pvpTimer]);
                return Task.CompletedTask;
            };
            var weaponSafetyReadModel = new PersistenceWeaponTargetContextReadModel(
                AffiliationOfAsync,
                async (attacker, target, at, token) => crimewatchRuntime.Legal is { } legal && await legal(attacker, target, at, token),
                crimewatchRuntime.StateOfAsync,
                securityStatusOf,
                ReadGameStoreTableAsync,
                now);
            spaceSessions.WeaponTargetContextOf = weaponSafetyReadModel.ReadAsync;
            SetStructureWeaponTargetContext(weaponSafetyReadModel.ReadStructureAsync);
            SetStructureDamageTargetCorporationContext(weaponSafetyReadModel.ReadStructureCorporationAsync);
            crimewatchRuntime.AttackPolicyFactsOf = async (request, _, token) =>
            {
                var facts = Eve.Services.Space.WeaponSafety.PolicyFactsOf(
                    await weaponSafetyReadModel.ReadAsync(request.Attacker, request.Target, token));
                return facts with { TargetIsCapsule = request.TargetIsCapsule };
            };
            spaceSessions.RemoteAssistancePolicyOf = crimewatchRuntime.EvaluateRemoteAssistanceAsync;
            spaceSessions.RecordRemoteAssistance = crimewatchRuntime.RecordRemoteAssistanceAsync;
            // a crime costs security status: written to the relation, told to the pilot, shown on the ship in space
            new Eve.Services.Crimewatch.SecurityStatusPenalties(
                crimewatchRuntime,
                characterSessions,
                securityStatusOf,
                async (request, token) =>
                    (await items.GetAsync(request.TargetShipId, token))?.TypeId,
                  async (change, connection, transaction, token) =>
                {
                    var attrs = new Dictionary<string, object?>
                    {
                        ["eventTypeID"] = change.EventTypeID,
                        ["otherOwnerID"] = change.OtherOwnerID,
                        ["otherTypeID"] = change.OtherTypeID,
                        ["locationID"] = change.LocationID,
                        ["modification"] = change.Modification,
                        ["targetShipItemID"] = change.TargetShipItemId,
                    };
                    await foundations.Relations.SetAsync(
                        connection, transaction,
                        Eve.Relations.RelationKinds.SecurityStatus.Name,
                        change.CharacterId, Eve.Relations.RelationStore.World, change.NextStatus,
                        change.Reason, attrs, cancellationToken: token);
                },
                now,
                async (character, token) => await spaceSessions.AffiliationChangedAsync(character, token)).Attach();
            crimewatchRuntime.Aggressed += result =>
            {
                if (result.Action == Eve.Crimewatch.PolicyAction.Attack &&
                    result.Outcome.Reason is Eve.Crimewatch.AggressionReason.Criminal or Eve.Crimewatch.AggressionReason.Suspect)
                    spaceSessions?.ReportEmpireSentryOffense(result.Request.Attacker, result.Request.SolarSystemId);
                return Task.CompletedTask;
            };
            var bounties = spaceSessions;
            foundations.Scheduler.Register("space.bounty.pay", async (_, token) => await bounties.PayBountiesAsync(token));
            await foundations.Scheduler.EnsureRecurringAsync("space.bounty.pay", "pay", TimeSpan.FromSeconds(10));
            foundations.Scheduler.Register("space.ess.tick", async (_, token) => await TickEssAsync(token));
            await RegisterEssReservePulsesAsync();
            await foundations.Scheduler.EnsureRecurringAsync("space.ess.tick", "tick", TimeSpan.FromSeconds(10));
            deployedStore = new PgDeployedStore(source, spaceSchema);
            spaceSessions.DeployedRecords = deployedStore;
            spaceContainers = new SpaceContainers(sim, ships, items, new PgSpaceItemStore(source, spaceSchema), new PgWorkCycleLedger(source, spaceSchema), new Eve.Services.Space.EventBusFacts(foundations.Events), dogma, spaceSessions, now, message => Console.Error.WriteLine($"eve-host: cans: {message}"), deployed: deployedStore, scheduler: foundations.Scheduler, source: source);
            skillHandler.CanUseSpaceContainerAsync = async (session, expected, token) =>
            {
                var opened = await spaceContainers.OpenAsync(session, expected.Id, token);
                return opened == expected && await spaceContainers.MayTakeFromAsync(session, expected, token);
            };
            spaceContainers.CharacterSessions = characterSessions;
            spaceContainers.CrimewatchStore = crimewatchStore;
            spaceContainers.SyncCrimewatchAsync = crimewatchRuntime.SyncAsync;
            // the sentry's facts about a pilot: the same affiliation, security, war and contact sources the weapon rules read
            spaceContainers.SentryPilotFactsOf = async (request, token) =>
            {
                var affiliation = await AffiliationOfAsync(request.CharacterId, token);
                if (affiliation.Corporation is not { } corporationId)
                    return null;
                var allianceId = affiliation.Alliance ?? 0;
                var standings = new Dictionary<long, double>();
                if (request.UseAllianceStandings && request.OwnerAllianceId > 0)
                    foreach (var contact in await corporations.AllianceContactsAsync(request.OwnerAllianceId, token))
                        standings[contact.ContactId] = contact.RelationshipId;
                else
                    foreach (var contact in await corporations.CorporationContactsAsync(request.OwnerCorporationId, token))
                        standings[contact.ContactId] = contact.RelationshipId;
                // a pilot entry overrides its corporation, then its alliance; a pilot with no contact is at 0 (starbaseAccessRuntime, EveJS)
                var standing = 0.0;
                foreach (var identity in new[] { request.CharacterId, corporationId, allianceId })
                {
                    if (identity > 0 && standings.TryGetValue(identity, out var relationship))
                    {
                        standing = relationship;
                        break;
                    }
                }
                var securityStatus = await securityStatusOf(request.CharacterId, token);
                var war = await weaponSafetyReadModel.ReadStructureAsync(request.OwnerCorporationId, request.CharacterId, token);
                return new Eve.Services.Space.SpaceContainers.SentryPilotFacts(corporationId, allianceId, securityStatus, standing, war.ActiveWar);
            };
            // a tower owner's alliance admission is the live one, resolved as EVE.js getTowerAllianceID does: the owner corporation is in a living alliance that still lists it
            spaceContainers.AllianceOfCorporationAsync = async (corporationId, token) =>
            {
                var corporation = await corporations.GetAsync(corporationId, token);
                if (corporation is null || corporation.Deleted || corporation.AllianceId is not { } allianceId || allianceId <= 0)
                    return 0;
                var alliance = await corporations.AllianceAsync(allianceId, token);
                if (alliance is null || alliance.Deleted)
                    return 0;
                var members = await corporations.AllianceMembersAsync(allianceId, token);
                return members.Any(member => member.CorporationId == corporationId) ? allianceId : 0;
            };
            new Eve.Services.Space.ControlTowerFuelNotifications(characterSessions, dogma).Subscribe(foundations.Events);
            SubscribeControlTowerFuelCalendar();

            // Tournament beacons are durable deployed items; restore them when their system scene opens.
            var tournamentSimulation = sim ?? throw new InvalidOperationException("Tournament beacon restoration requires simulation.");
            var tournamentTypes = new ItemTypeCatalog(sde);
            spaceContainers.RegisterDeployedKind(Eve.Host.Persistence.PersistenceTournamentArenas.BeaconKind,
                _ => Task.FromException(new InvalidOperationException("Tournament arena beacons have no timed expiry.")),
                async (record, _) =>
                {
                    var item = await items.GetAsync(record.DeployableId);
                    var type = await tournamentTypes.GetAsync(record.TypeId);
                    var rows = await sde.ReadAsync("types", [record.TypeId]);
                    if (item is null || item.TypeId != record.TypeId || item.LocationId != record.SolarSystemId ||
                        item.OwnerId != record.OwnerId || item.CustomName != record.Name || !item.Singleton || item.Quantity != 1 || record.ExpiresAtMs != long.MaxValue ||
                        type is not { CategoryId: 2, GroupId: 310 } || record.GroupId != type.GroupId || rows.Count != 1 ||
                        !rows[0].Doc.TryGetProperty("graphicID", out var graphic) || !graphic.TryGetInt32(out var graphicId) || graphicId <= 0)
                        throw new InvalidOperationException($"Tournament beacon {record.DeployableId} is inconsistent with inventory or SDE.");
                    var requestId = SimClient.NextRequestId();
                    var error = await tournamentSimulation.EnsureTournamentBeaconAsync(new SimEnsureTournamentBeacon(requestId,
                        SimSceneKey.SolarSystem(record.SolarSystemId), record.DeployableId, record.TypeId, record.GroupId,
                        type.CategoryId, record.OwnerId, graphicId, record.Name, record.Position, record.Radius));
                    if (error is not null) throw new InvalidOperationException($"Tournament beacon restoration failed: {error}");
                });

            spaceContainers.SiteContainers = siteContainers;
            var siteDirector = cosmicSites;
            var siteSessions = spaceSessions;
            var sitePlacement = spaceContainers;
            foundations.Events.Subscribe("site.container.placed", ["content.signature.started", "content.anomaly.started"], (context, _) =>
            {
                var started = context.Event.Json();
                if (started.TryGetProperty("definition", out var definition) &&
                    definition.GetString() is { } id && id.StartsWith(CosmicSiteDirector.DefinitionPrefix, StringComparison.Ordinal) &&
                    siteDirector.Templates.ById(id[CosmicSiteDirector.DefinitionPrefix.Length..]) is { } template &&
                    template.Containers.Any(container => container.Types.Count > 0) &&
                    started.TryGetProperty("owner", out var owner) && owner.TryGetInt32(out var system) &&
                    started.TryGetProperty("instanceId", out var instance) && instance.TryGetInt64(out var site))
                {
                    context.AfterCommit(token => siteSessions.HasPilotsIn(system)
                        ? sitePlacement.RestoreSiteContainersAsync(system, site, token)
                        : Task.CompletedTask);
                }
                return Task.CompletedTask;
            });
            // a Mobile Observatory keeps 1 000 km from the stations, stargates and Upwell structures of its system (EVE.js collectPlacementBlockers)
            var observatoryLandmarks = new ObservatoryLandmarkSource(source, structureStore, stations, await ObservatoryLandmarkSource.LoadStargatesAsync(sde),
                typeId => dogma.Type(typeId)?.GroupId ?? 0);
            spaceContainers.ReadObservatoryLandmarks = observatoryLandmarks.ReadAsync;
            spaceContainers.ReadControlTowers = observatoryLandmarks.ReadControlTowersAsync;

            spaceContainers.ReadDeadspaceAnchors = async (system, token) => cosmicSites is { } sites
                ? (IReadOnlyList<double[]>)(await sites.ActiveAsync(system, token)).Select(site => site.Position).ToArray()
                : [];
            // a container clears when its loot is taken: every move is announced in its transaction, and the container's hacks hear the moves it loses
            items.Events = foundations.Events;
            var siteContainerHacks = new Eve.Services.Space.SiteContainerHacks(source, siteContainers, items, foundations.Events,
                () => foundations.Scheduler.Now, id => spaceContainers.RemoveSiteContainer(id), dogma);
            Task<SiteCanLoot>? canLoot = null;
            siteContainerHacks.Loot = () => canLoot is null or { IsFaulted: true } or { IsCanceled: true } ? canLoot = SiteCanLoot.LoadAsync(sde) : canLoot;
            siteContainerHacks.CanOf = record => record.Template is { } id && templates.ById(id) is { } site
                ? new SiteCan(site, containerRows.FirstOrDefault(row => row.TypeId == record.TypeId).Name ?? "", record.Role, record.Relic,
                    cosmicSites?.BandOf(record.SolarSystemId), cosmicSites?.WormholeClassOf(record.SolarSystemId) ?? 0)
                : null;
            siteContainerHacks.AttachGhostDetonations(foundations.Scheduler, async (job, site, system, positions, token) =>
            {
                if (!sim.IsConnected)
                    return false;
                var revisions = await siteContainers.GhostRevisionsAsync(checked((long)site), job.NowMs, async cancellation =>
                {
                    var captured = new Dictionary<long, long>();
                    foreach (var session in siteSessions.SessionsInSystem(system))
                        if (siteSessions.ShipIdOf(session) is > 0 and var shipId)
                            captured[shipId] = await modules.ShipConditionRevisionAsync(shipId, cancellation);
                    return captured;
                }, token);

                var reply = await sim.DetonateGhostSiteAsync(site, system, positions, token);
                foreach (var survivor in reply.Survivors.OrderBy(ship => ship.ShipId))
                {
                    if (!revisions.TryGetValue(survivor.ShipId, out var revision))
                        continue;
                    var condition = survivor.Condition;
                    await modules.TrySetShipConditionAsync(job.Connection, job.Transaction, survivor.ShipId, revision,
                        new ShipCondition(condition.Damage, condition.Charge, condition.ShieldCharge, condition.ArmorDamage, false), token);
                }
                return true; // not applied means that no pilot was in the system
            });
            cosmicSites.GhostSpace = spaceSessions;
            cosmicSites.GhostHacks = siteContainerHacks;
            spaceSessions.HackableContainers = siteContainerHacks;
            foundations.Events.Subscribe("site.container.emptied", [Eve.Inventory.PgItemStore.ItemMovedTopic], siteContainerHacks.OnItemLeftAsync);
            foundations.Scheduler.Register(Eve.Services.Space.SpaceContainers.ControlTowerFuelJob, async (context, token) =>
            {
                var towerId = context.Payload<Eve.Services.Space.SpaceContainers.ControlTowerFuelDue>()!.DeployableId;
                if (await spaceContainers.ControlTowerFuelAsync(context.Connection, context.Transaction,
                    towerId, context.ScheduledForMs, token))
                {
                    await ReconcileControlTowerFuelCalendarAsync(context.Connection, context.Transaction, towerId,
                        context.Id, context.AfterCommit, token);
                    context.AfterCommit(async afterCommitToken =>
                    {
                        await spaceContainers.SynchronizeControlTowerSlimStateAsync(towerId, afterCommitToken);
                        foundations.Events.Wake();
                    });
                }
            });
            foundations.Scheduler.Register(Eve.Services.Space.SpaceContainers.ControlTowerProductionCycleJob,
                async (context, token) => await spaceContainers.RunScheduledProductionCycleAsync(context, token));
            await spaceContainers.RestoreProductionCyclesAsync();
            foundations.Scheduler.Register(Eve.Services.Space.SpaceContainers.ControlTowerOnlineJob, async (context, token) =>
            {
                var due = context.Payload<Eve.Services.Space.SpaceContainers.ControlTowerOnlineDue>()!;
                if (await spaceContainers.CompleteControlTowerOnlineAsync(context.Connection, context.Transaction, due.DeployableId, due.StartedAtMs, token))
                {
                    await ReconcileControlTowerFuelCalendarAsync(context.Connection, context.Transaction, due.DeployableId,
                        null, context.AfterCommit, token);
                    context.AfterCommit(async afterCommitToken =>
                    {
                        await spaceContainers.SynchronizeControlTowerSlimStateAsync(due.DeployableId, afterCommitToken);
                        foundations.Events.Wake();
                    });
                }
            });
            foundations.Scheduler.Register(Eve.Services.Space.SpaceContainers.StarbaseModuleOnlineJob, async (context, token) =>
            {
                var due = context.Payload<Eve.Services.Space.SpaceContainers.StarbaseModuleOnlineDue>()!;
                if (await spaceContainers.CompleteStarbaseModuleOnlineAsync(context.Connection, context.Transaction, due, token) is { } online)
                    context.AfterCommit(ct => spaceContainers.PublishStarbaseModuleOnlineStateAsync(due.DeployableId, online, ct));
            });
            foundations.Scheduler.Register(Eve.Services.Space.SpaceContainers.ControlTowerUnanchorJob, async (context, token) =>
                await spaceContainers.CompleteControlTowerUnanchorAsync(context.Payload<Eve.Services.Space.SpaceContainers.ControlTowerUnanchorDue>()!.DeployableId,
                    context.Connection, context.Transaction, foundations.Events, token,
                    afterCommit: publish => context.AfterCommit(_ => publish())));
            spaceSessions.ControlTowerUnanchor = spaceContainers.UnanchorControlTowerAsync;
            spaceSessions.ControlTowerAnchor = spaceContainers.AnchorControlTowerAsync;
            spaceSessions.ControlTowerModuleOperation = async (session, towerId, online, ct) =>
            {
                var result = await spaceContainers.ControlTowerModuleOperationAsync(session, towerId, online, ct);
                if (!online && result is not null)
                    await RefreshControlTowerFuelCalendarAsync(towerId, ct);
                return result;
            };
            spaceSessions.PosMgrControlTowerOperation = spaceContainers.PosMgrControlTowerOperationAsync;
            spaceSessions.ReleaseBatteryControl = spaceContainers.ReleaseBatteryControlAsync;
            foundations.Scheduler.Register(Eve.Services.Space.SpaceContainers.AnchorJob, async (context, token) =>
            {
                var id = context.Payload<Eve.Services.Space.SpaceContainers.DisruptorAnchorDue>()!.DeployableId;
                await spaceContainers.AnchorAsync(id, token);
                await spaceContainers.PublishControlTowerAnchoredAsync(context.Connection, context.Transaction, foundations.Events, id, token);
            });
            foundations.Scheduler.Register(Eve.Services.Space.SpaceContainers.TractorJob, spaceContainers.TractorCycleAsync);
            foundations.Scheduler.Register(Eve.Services.Space.SpaceContainers.ObservatoryPingJob, async (context, token) =>
            await spaceContainers.PingObservatoryAsync(context.Payload<Eve.Services.Space.SpaceContainers.ObservatoryPingDue>()!.DeployableId, token));
            var containers = spaceContainers;
            var probes = new Eve.Services.Space.SpaceProbes(ships, dogma, new Eve.Ships.PgProbeStore(source, spaceSchema), spaceSessions, sim, now, message => Console.Error.WriteLine($"eve-host: probes: {message}"));
            spaceSessions.Probes = probes;
            var scanSites = new Eve.Services.Space.Sites.ContentCosmicSites(cosmicSites);
            scanBookmarkSites = scanSites;
            var probeScans = new Eve.Services.Space.SpaceProbeScans(spaceSessions, sim, dogma, new Eve.Ships.PgProbeStore(source, spaceSchema), foundations.Scheduler, probes, now,
                sites: scanSites);
            var missionScanner = new MissionScannerSites(agentMissionStore, foundations.Content, dungeonCatalog, DungeonNameIdsAsync, now,
                ReadMissionCharacterAsync, id => mailCache.Read("dungeonRuntimeState",
                    FormattableString.Invariant($"/instancesByID/{id}")).Data as JsonObject);
            probeScans.PrivateMissionSites = missionScanner.ReadAsync;
            // a signature counts once in a period, however often it is scanned
            probeScans.SignatureResolved = (character, system, signature, type) =>
                _ = dailyGoals.RecordScanAsync(corporations, character, system, signature, type);
            // a system a pilot comes to has its sites (a restart or a system nobody has scanned yet)
            cosmicSites.PlaceResources = (connection, transaction, system, site, template, origin) =>
                template.Id == SiteTemplates.ShatteredIceId
                    ? containers.StoreIceFieldAsync(connection, transaction, system, site, template, origin)
                    : containers.PlaceSiteResourcesAsync(system, site, template, origin);
            foundations.Events.Subscribe("site.ice-placement", ["content.anomaly.started"], (context, _) =>
            {
                var started = context.Event.Json();
                if (started.TryGetProperty("definition", out var definition) &&
                    definition.GetString() == CosmicSiteDirector.DefinitionPrefix + SiteTemplates.ShatteredIceId)
                {
                    var system = started.GetProperty("owner").GetInt32();
                    var site = started.GetProperty("instanceId").GetInt64();
                    if (spaceSessions?.HasPilotsIn(system) == true)
                        context.AfterCommit(_ => containers.RestoreSiteResourcesAsync(system, [site]));
                }
                return Task.CompletedTask;
            });
            if (cosmicSites is { } endingSites)
                endingSites.RemoveResources = (connection, transaction, system, site) => spaceContainers!.RemoveSiteResourcesAsync(connection, transaction, system, site);
            var oreSites = cosmicSites;
            var oreSiteSpace = spaceSessions;
            foundations.Scheduler.Register("space.npc.occupied-ore",
                (_, token) => oreSiteSpace.CheckOccupiedOreSitesAsync(oreSites, token));
            await foundations.Scheduler.EnsureRecurringAsync("space.npc.occupied-ore", "check", TimeSpan.FromSeconds(30));
            spaceSessions.SystemEntered += system => _ = EnsureSitesAsync(system);
            // the NPC waves of the dungeons (A-W1): the host runs their sweep and kill subscriber; a feature starts a dungeon through DungeonWaveDirector.StartAsync
            await Eve.Services.Space.Waves.DungeonWaveDirector.MigrateAsync(source, spaceSchema);
            var dungeonWaves = new Eve.Services.Space.Waves.DungeonWaveDirector(source, foundations.Content, foundations.Scheduler, foundations.Events,
                dungeonCatalog, Eve.Dungeons.WaveRules.LoadEmbedded(), new NpcSelector(npcAuthority),
                new Eve.Services.Space.SpaceDungeonNpcs(spaceSessions), spaceSchema, message => Console.Error.WriteLine($"eve-host: space: {message}"));

            // every type of the gate group (ancient gates, rifts): a gate whose type is not here is not placed, and the rooms behind it cannot be entered
            dungeonWaves.GateRadii = (await sde.ReadByFieldAsync("types", "groupID", [Eve.Dungeons.DungeonRoomLayout.AccelerationGateGroupId]))
                .Where(row => row.Doc.TryGetProperty("radius", out _)).ToDictionary(row => row.Key, row => row.Doc.GetProperty("radius").GetDouble());
            dungeonWaves.DamageableMissionTypesAsync = async (types, token) =>
            {
                await dogma.EnsureTypesAsync(types, token);
                return types.Where(type => NpcHull.HasHitPoints(dogma.Type(type))).ToHashSet();
            };
            dungeonWaves.EditorProtectionAsync = async (sessionId, shipId, instanceId, seconds, token) =>
                (await sim.CommandAsync((ulong)sessionId, SimCommands.EditorProtection, [shipId, instanceId, seconds], token)).Accepted;
            dungeonWaves.KnownTypesAsync = async (ids, token) =>
                (await sde.ReadAsync("types", ids.Select(id => (long)id).ToArray(), token)).Select(row => (int)row.Key).ToHashSet();
            await dungeonWaves.AttachAsync();
            dungeonWavesDirector = dungeonWaves;
            await StartHomefrontAsync(spaceSessions, spaceContainers!, siteAnchors, dungeonWaves.GateRadii, npcAuthority);
            var otherCargo = npcWrecks.CargoOf;
            npcWrecks.CargoOf = async (system, ship, token) =>
            {
                if (await dungeonWaves.DataOfShipAsync(ship, token) is { Design: { } design })
                    return [.. design.Loot.Select(item => new WreckContent(item.TypeId, item.Quantity, false))];
                return otherCargo is null ? [] : await otherCargo(system, ship, token);
            };
            var dedSites = templates.All.Where(site => site.Rating is not null).ToLookup(site => (long)site.DungeonId);
            npcWrecks.PlaceOf = async (system, ship, token) =>
            {
                var ded = await dungeonWaves.DungeonOfShipAsync(ship, token) is { } dungeon ? dedSites[dungeon].FirstOrDefault() : null;
                return new NpcDeathPlace(cosmicSites?.BandOf(system) ?? "wormhole", ded?.Rating, ded?.Pirates switch { "angels" => "angel", "sanshas" => "sansha", var pirates => pirates });
            };
            if (cosmicSites is { } gatedSites)
                gatedSites.Rooms = new Eve.Services.Space.Sites.SiteRooms(dungeonWaves);
            static Eve.Services.Space.Gates.ShipClass ShipClassOf(int typeId, int groupId, int categoryId, System.Text.Json.JsonElement type)
            {
                int? Number(string field) => type.TryGetProperty(field, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.Number ? value.GetInt32() : null;
                return new Eve.Services.Space.Gates.ShipClass(groupId, Number("raceID") ?? 0)
                {
                    TypeId = typeId, BattlefieldAllowed = Eve.Services.Space.Gates.SpaceAccelerationGates.IsBattlefieldAllowed(categoryId, Number("metaGroupID"), Number("factionID")),
                };
            }
            // read when the first gate refuses a hull
            var publishedHulls = new Lazy<Task<IReadOnlyList<(string Name, Eve.Services.Space.Gates.ShipClass Ship)>>>(async () =>
            {
                const int ships = 6;
                var groups = (await sde.ReadByFieldAsync("groups", "categoryID", [ships])).Select(row => (int)row.Key).ToHashSet();
                var hulls = (await sde.ReadTypeSummariesAsync()).Where(type => type.Published && groups.Contains(type.GroupId)).ToDictionary(type => (long)type.TypeId);
                return [.. (await sde.ReadAsync("types", hulls.Keys)).Select(row => hulls[row.Key] is var hull ? (hull.Name, ShipClassOf(hull.TypeId, hull.GroupId, ships, row.Doc)) : default)];
            });
            // the acceleration gates of the dungeon rooms (keeper.ActivateAccelerationGate): a pilot walks the gate of its room into the room it leads to
            accelerationGates = new Eve.Services.Space.Gates.SpaceAccelerationGates(GatedPocketsAsync,
                spaceSessions.SolarSystemOf,
                ClearedRoomsAsync,
                async (session, token) =>
                {
                    if (spaceSessions.ShipTypeIdOf(session) is not { } typeId)
                    {
                        return null;
                    }
                    await dogma.EnsureTypesAsync([typeId], token);
                    return dogma.Type(typeId) is { } type && (await sde.ReadAsync("types", [typeId], cancellationToken: token)).SingleOrDefault() is { } row
                        ? ShipClassOf(typeId, type.GroupId, type.CategoryId, row.Doc) : null;
                },
                (session, gateId, point, token) => spaceSessions.AccelerationGateTransitAsync(session, gateId, point, token),
                WriteCurrentRoomAsync, _ => publishedHulls.Value,
                async (listId, token) => (await sde.ReadAsync("typeLists", [listId], token)).SingleOrDefault() is { } list ? Eve.Sde.SdeTypeList.Of(list.Doc) : null,
                async (session, token) => session.CharacterId is { } pilot && spaceSessions.ShipIdOf(session) is { } shipId
                    ? [.. (await ships.FittedModulesAsync(pilot, shipId, token)).Select(module => dogma.Type(module.TypeId)!).Select(type => (type.TypeId, type.GroupId, type.CategoryId))]
                    : [])
            {
                RefusalAsync = homefront!.RefusalAsync, EnteredAsync = homefront.EnteredAsync,
                TellRestrictionRoom = spaceSessions.TellGateRestrictionRoomAsync,
                PrepareHomefrontArrival = (session, pocket, lobby, destination) =>
                {
                    if (session.CharacterId is { } characterId)
                        spaceSessions.PrepareHomefrontGateArrival(session, () => homefront.GateArrived(characterId, pocket, lobby, destination));
                },
            };
            // the CONCORD Rogue Analysis Beacon (CRAB, D-L1 and D-S1): deployed from the hold, linked, scanned, expired by its own record kind
            var beacons = new Eve.Services.Space.Beacons.AnalysisBeaconDirector(
                source, spaceSchema, Eve.Services.Space.Beacons.AnalysisBeaconRules.LoadEmbedded(), foundations.Scheduler, foundations.Events, sim, ships, items, dogma,
                spaceSessions, deployedStore, new Eve.Services.Space.SpaceDungeonNpcs(spaceSessions), new NpcSelector(npcAuthority), now,
                message => Console.Error.WriteLine($"eve-host: {message}"),
                initialCharacterEnergy: (characterId, nowMs) => Eve.Services.Space.Beacons.CharacterEnergyState.FromGameStore(
                    mailCache.Read("characterEnergyState", $"/characters/{characterId}").Data as JsonObject, nowMs),
                characterEnergyChanged: (session, state) => session.SendNotification(
                    "OnCharacterEnergyChanged", "charid", new PyInt(session.CharacterId ?? 0), state.ToClientValue(now())))
            {
                InterferenceChanged = NotifyInterferenceChanged,
            };
            await beacons.AttachAsync();
            spaceContainers.RegisterDeployedKind(Eve.Services.Space.Beacons.AnalysisBeaconDirector.Kind, beacons.ExpireAsync, beacons.RestoreAsync);
            spaceContainers.LaunchAnalysisBeacon = beacons.LaunchAsync;
            spaceContainers.AnalysisBeaconDamagedAsync = beacons.ApplyDamageAsync;
            analysisBeacons = beacons;
            // the Sansha incursions (B-L1): their lifecycle, and their staging sites on the dungeon waves (B-S1); the map and the rewards read them
            await Eve.Services.Space.Incursions.IncursionDirector.MigrateAsync(source, spaceSchema);
            stargateGraph ??= await Eve.Universe.StargateGraph.LoadAsync(sde);
            var incursions = new Eve.Services.Space.Incursions.IncursionDirector(source, foundations.Content, foundations.Scheduler, dungeonWaves, foundations.Events, solarSystems,
                stargateGraph, spaceSchema, ReadIncursionCelestialEdgesAsync) { Rewards = IncursionPayout(spaceSchema) };
            await incursions.AttachAsync();
            incursionDirector = incursions;
            var incursionNotices = new IncursionNotices(characterSessions, incursions.ReadActiveAsync,
                message => Console.Error.WriteLine($"eve-host: {message}"),
                session => session.GetInt("solarsystemid") is > 0 && spaceSessions.IsInSpace(session));
            characterEntryHooks.Add(incursionNotices);
            spaceSessions.NotifyIncursionEntryAsync = incursionNotices.RefreshEntryAsync;
            bool PublishIncursionPenalty(int system, double penalty)
            {
                sim.SetIncursionPenalty(system, penalty);
                return spaceSessions.SetIncursionPenalty(system, penalty);
            }
            async Task RefreshIncursionPenaltiesAsync(IEnumerable<int> systems, CancellationToken token)
            {
                var changed = new HashSet<int>();
                await incursions.ApplyPenaltiesAsync(systems, (system, penalty) =>
                {
                    if (PublishIncursionPenalty(system, penalty))
                        changed.Add(system);
                }, token);
                foreach (var (sessionId, shipId) in spaceSessions.PilotsForSystemEnvironment(changed))
                    await spaceSessions.RefreshSystemEnvironmentAsync(sessionId, shipId, token);
            }
            incursions.NotifyChangedAsync = async (systems, ended, token) =>
            {
                await incursionNotices.OnChangedAsync(systems, ended, token);
                await RefreshIncursionPenaltiesAsync(systems, token);
            };
            spaceSessions.RefreshIncursionAsync = (system, token) =>
                incursions.ApplyPenaltiesAsync([system], (id, penalty) => PublishIncursionPenalty(id, penalty), token);
            const string refreshPenalties = "incursion.combat";
            foundations.Scheduler.Register(refreshPenalties, (_, token) =>
                RefreshIncursionPenaltiesAsync(spaceSessions.OccupiedSystems(), token));
            await foundations.Scheduler.EnsureRecurringAsync(refreshPenalties, "decay", TimeSpan.FromMinutes(1));
            spaceContainers.SiteBeaconsChangedAsync = (systems, token) => incursionNotices.OnChangedAsync(systems, null, token, influenceChanged: false);
            spaceSessions.ReadIncursionBountyMultiplierAsync = incursions.BountyMultiplierAsync;
            spaceSessions.NpcDeathSettlingAsync = incursions.OnNpcDeathAsync;
            if (cosmicSites is { } sitesOfWaves)
            {
                // the NPC waves of the sites: a kill of a site's NPC is counted by the content runtime; the next wave starts when one is done
                var waves = new Eve.Services.Space.Sites.SiteNpcs(sitesOfWaves, foundations.Content, spaceSessions);
                siteNpcs = waves;
                waves.Register(foundations.Events);
                var expeditions = new SiteExpeditions(foundations.Content, dungeonWaves, templates, dungeonCatalog,
                    stargateGraph, solarSystems, ReadExpeditionStarAsync, DungeonNameIdsAsync, now, (owner, instance, transmission) =>
                    {
                        var session = characterSessions.Of(owner);
                        session?.SendNotification("OnEscalatingPathChange", "charid");
                        if (instance is { } id)
                            session?.SendNotification("OnEscalatingPathMessage", "charid", new PyLong(id));
                        else if (transmission is not null)
                            session?.SendNotification("OnIncomingTransmission", "charid", transmission);
                    });
                expeditions.Register(foundations.Events);
                spaceSessions.Expeditions = expeditions;
                var escalations = new Eve.Services.Space.Sites.SiteEscalations(source, sitesOfWaves, foundations.Content, spaceSessions,
                    Eve.Services.Space.Sites.SiteEscalationRules.Load());
                escalations.Register(foundations.Events);
                foundations.Scheduler.Register(Eve.Services.Space.Sites.SiteEscalations.SubscriberName, (_, token) => escalations.WatchCapitalsAsync(token));
                await foundations.Scheduler.EnsureRecurringAsync(Eve.Services.Space.Sites.SiteEscalations.SubscriberName, "watch", Eve.Services.Space.Sites.SiteEscalations.Watch);
            }
            probeScans.Register();
            spaceSessions.ProbeScans = probeScans;
            spaceSessions.DirectionalScans = new Eve.Services.Space.Scanning.SpaceDirectionalScans(spaceSessions, sim, dogma);
            foundations.Scheduler.Register("scanMgr.signal-tracker.refresh", async (_, token) =>
                await signalTrackerRegistrationProvider.RefreshAsync(token));
            await foundations.Scheduler.EnsureRecurringAsync("scanMgr.signal-tracker.refresh", "refresh", TimeSpan.FromSeconds(5));
            foundations.Scheduler.Register("space.probes.sweep", (_, token) => probes.SweepAsync(token));
            await foundations.Scheduler.EnsureRecurringAsync("space.probes.sweep", "sweep", TimeSpan.FromSeconds(30));
            spaceDrones = new SpaceDrones(sim, ships, dogma, spaceSessions, now, message => Console.Error.WriteLine($"eve-host: {message}"), characters.DroneSettingsAsync);
            spaceSessions.WaitForDroneScoopsAsync = spaceDrones.WaitForPendingScoopsAsync;
            foundations.Scheduler.Register("space.containers.sweep", (_, token) => containers.SweepAsync(token));
            await foundations.Scheduler.EnsureRecurringAsync("space.containers.sweep", "sweep", TimeSpan.FromSeconds(30));
            // the pockets of the running dungeons follow the dungeons: placed when one runs, taken out when it does not (every ten seconds)
            if (dungeonWavesDirector is not null)
            {
                foundations.Scheduler.Register("space.deadspace.pockets", async (_, token) =>
                    await spaceContainers.ReconcileDeadspacePocketsAsync(await GatedPocketsAsync(token), token));
                await foundations.Scheduler.EnsureRecurringAsync("space.deadspace.pockets", "reconcile", TimeSpan.FromSeconds(10));
            }
            Console.Error.WriteLine($"eve-host: the space simulation is expected at {socket}");
        }
        await crimewatchRuntime.ResumeAsync();
    }

    /// <summary>The characters that share a kill's bounty: the killer's fleet (all its members), or the killer alone when it has no fleet.</summary>
    private Task<IReadOnlyList<long>> FleetSharersAsync(long killerCharacterId, CancellationToken cancellationToken) =>
        fleetStore?.BountySharersAsync(killerCharacterId, cancellationToken)
            ?? Task.FromResult<IReadOnlyList<long>>([killerCharacterId]);

    private async Task<ShipKillmailEvent> ReservePlayerBountyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ShipKillmailEvent loss, CancellationToken token)
    {
        var (hunter, _) = PersistenceShipKillmailRecorder.SummarizeAttackers(loss);
        if (loss.CharacterId is not > 0 || hunter?.CharacterId is not > 0 ||
            hunter.CharacterId == loss.CharacterId || await characters.GetAsync(hunter.CharacterId.Value, token) is null)
            return loss with { BountyClaimed = 0m };

        var types = new HashSet<long> { loss.ShipTypeId };
        PersistenceShipKillmailRecorder.AddItemTypes(loss.Items, types);
        var prices = await ReadBasePricesAsync([.. types], token);
        var claimed = await PersistenceShipKillmailRecorder.ClaimBountyAsync(playerBountyKills!, connection, transaction, loss,
            hunter, prices, loss.BountySharers, SchedulePlayerBountyPayoutAsync, token);
        return loss with { BountyClaimed = claimed ?? 0m };
    }

    private Task SchedulePlayerBountyPayoutAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string payoutId, CancellationToken cancellationToken) =>
        foundations.Scheduler.ScheduleAsync(connection, transaction,
            new Eve.Scheduler.JobSpec(Eve.Services.Crimewatch.PlayerBountyKills.PayoutJobKind, now())
            {
                Key = $"player-bounty:{payoutId}",
                Payload = new Eve.Services.Crimewatch.PlayerBountyPayoutDue(payoutId),
            }, cancellationToken);

    private sealed record GateTollRefund(long CharacterId, decimal Amount);

    internal static void WireGateTolls(SpaceSessions space, NpgsqlDataSource source, WalletTransactions wallets,
        Eve.Scheduler.DurableScheduler scheduler)
    {
        const string kind = "space.gate_toll.refund";
        const int reference = Eve.Services.Space.Gates.GateRules.AlignmentBasedGateTollRefType;
        space.ChargeGateToll = async (character, amount, key, token) =>
        {
            await using var connection = await source.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            (decimal Balance, bool Replayed) settlement;
            try
            {
                settlement = await wallets.AdjustWithReceiptAsync(connection, transaction, character, -amount, 0,
                    reference, "Gate toll", scheduler.Now, key, token);
            }
            catch (InsufficientFundsException)
            {
                return false;
            }
            if (!settlement.Replayed)
                await scheduler.ScheduleAsync(connection, transaction, new Eve.Scheduler.JobSpec(kind, scheduler.Now + SpaceJumpDrive.SpoolGraceMs)
                {
                    Key = key + ":refund",
                    Payload = new GateTollRefund(character, amount),
                }, token);
            await transaction.CommitAsync(token);
            if (!settlement.Replayed)
                wallets.AnnounceCommitted(new(character, 1000, settlement.Balance));
            return true;
        };

        space.SettleGateToll = (connection, transaction, key, token) =>
            scheduler.CancelAsync(connection, transaction, kind, key + ":refund", token);
        space.RefundGateToll = async (character, amount, key, token) =>
        {
            await using var connection = await source.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            if (!await scheduler.CancelAsync(connection, transaction, kind, key, token)) return;
            var settlement = await wallets.AdjustWithReceiptAsync(connection, transaction, character, amount, 0,
                reference, "Gate toll refund", scheduler.Now, key, token);
            await transaction.CommitAsync(token);
            if (!settlement.Replayed)
                wallets.AnnounceCommitted(new(character, 1000, settlement.Balance));
        };
        scheduler.Register(kind, async (job, token) =>
        {
            var refund = job.Payload<GateTollRefund>();
            if (refund is not { CharacterId: > 0, Amount: > 0 } || job.Key is not { } key)
                throw new InvalidDataException("Invalid gate toll payment.");
            var settlement = await wallets.AdjustWithReceiptAsync(job.Connection, job.Transaction, refund.CharacterId,
                refund.Amount, 0, reference, "Gate toll refund", job.NowMs, key, token);
            job.AfterCommit(_ =>
            {
                if (!settlement.Replayed)
                    wallets.AnnounceCommitted(new(refund.CharacterId, 1000, settlement.Balance));
                space.ExpireJumpReservation(refund.CharacterId, key);
                return Task.CompletedTask;
            });
        });
    }

    internal static void WireConcordResponseCallback(
        Eve.Services.Crimewatch.CrimewatchRuntime crimewatchRuntime,
        Eve.Services.Space.SpaceSessions? spaceSessions)
    {
        if (spaceSessions is not null)
            crimewatchRuntime.ReuseNearbyConcord = request => spaceSessions.TryReuseNearbyConcordAsync(
                request.AttackerCharacterId, request.SolarSystemId, request.AttackerShipId);
        crimewatchRuntime.ConcordResponseDue += async request =>
            spaceSessions is not null && await spaceSessions.RespondToCriminalAsync(
                request.AttackerCharacterId, request.SolarSystemId, request.AttackerShipId).ConfigureAwait(false);
    }
}
