using Eve.Dungeons;
using Eve.FactionWarfare;
using Eve.Services.Space;
using Eve.Space;
using Eve.Marshal;
using Eve.Wallet;
using Eve.Services;
using Eve.Services.Core;
using Eve.Host.Persistence.FactionWarfare;
using Npgsql;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private FwStore factionWarfareStore = default!;
    private FwService factionWarfare = default!;
    private FwCharacterAffiliationWriter fwCharacterAffiliations = default!;
    private FactionWarfareControlBunkers? fwControlBunkers;
    private FwRpcResultCache fwVictoryPointCache = default!;
    private FwRpcResultCache fwOccupationCache = default!;

    private async ValueTask<long?> ReadControlBunkerIdAsync(long solarSystemId, CancellationToken cancellationToken)
    {
        if (solarSystemId is <= 0 or > int.MaxValue || fwControlBunkers is not { } bunkers)
            return null;
        return await bunkers.ReadLiveControlBunkerIdAsync((int)solarSystemId, cancellationToken);
    }

    /// <summary>
    /// The factional warfare state (schema <c>factionwarfare</c>): the store, and on the first start the occupied systems of the two warzones, seeded
    /// from the warzone map and the SDE faction of each system (<see cref="FwWarzones.InitialOccupier"/>). Later starts keep the stored state. The
    /// facWarMgr service and the donation tax read this state.
    /// </summary>
    /// <summary>
    /// The sovereignty snapshot with its factional warfare occupations replaced by the factionwarfare state: the client's warzone occupation reads

    /// </summary>
    private async ValueTask<Eve.Services.Core.SovFwReadSnapshot> FactionWarfareSnapshotAsync(Eve.Services.ServiceCall call)
    {
        var snapshot = await sovereigntyReadModel.ReadSnapshotAsync(call);
        var occupied = await factionWarfare.OccupiedSystemsAsync(call.Cancellation);
        return snapshot with
        {
            FwOccupationStates = occupied.Select(system => new Eve.Services.Core.FwOccupationRecord(
                system.WarzoneId, system.SolarSystemId, system.OccupierId, system.OccupiedSinceMs)).ToArray(),
        };
    }

    private async ValueTask<SovFwReadSnapshot> OccupationSnapshotAsync(CancellationToken cancellationToken) =>
        SovFwReadSnapshot.Empty with
        {
            FwOccupationStates = (await factionWarfare.OccupiedSystemsAsync(cancellationToken))
                .Select(system => new FwOccupationRecord(system.WarzoneId, system.SolarSystemId, system.OccupierId, system.OccupiedSinceMs)).ToArray(),
        };

    /// <summary>
    /// map.GetFacWarZoneInfo: the points a faction holds in its warzone (the systems it occupies), the warzone's size (the points that make 100
    /// percent, which the hub donation tax reads) and the upgrade level of each system it holds. Null for a non-occupier (the caller's fallback).
    /// </summary>
    private async ValueTask<PyValue?> FactionWarfareZoneInfoAsync(long factionId, CancellationToken cancellationToken)
    {
        if (!FwFactions.IsOccupier(factionId))
            return null;
        var warzoneId = FwWarzones.Ids.First(id => FwWarzones.FactionsOf(id).Contains(factionId));
        var held = (await factionWarfare.OccupiedSystemsAsync(cancellationToken))
            .Where(system => system.WarzoneId == warzoneId && system.OccupierId == factionId)
            .ToArray();
        var levels = held.Select(system => new KeyValuePair<PyValue, PyValue>(new PyInt(system.SolarSystemId), new PyInt(FwRules.UpgradeLevel(system.LpPool))));
        return Py.KeyVal(
            ("factionID", new PyInt(factionId)),
            ("factionPoints", new PyInt(held.Length)),
            ("maxWarZonePoints", new PyInt(FwWarzones.SystemsOf(warzoneId).Count)),
            ("systemUpgradeLevel", new PyDict([.. levels])));
    }

    /// <summary>
    /// The factional warfare upgrade level of a system for a character's market orders: the system's LP pool, unless its occupier is an enemy of the
    /// character's war faction (the direct enlistment, else the corporation's). Read in the caller's transaction.
    /// </summary>
    /// <summary>
    /// The corporation of a character and its loyalty point tax rate, for the member credits of the LP payouts (0 and 0 when the character is unknown).
    /// </summary>
    private async ValueTask<(long CorporationId, decimal TaxRate)> MemberLpTermsAsync(long characterId, CancellationToken cancellationToken)
    {
        var character = await characters.GetAsync(characterId, cancellationToken);
        if (character is null)
            return (0, 0m);
        var corporation = await corporations.GetAsync(character.CorporationId, cancellationToken);
        return corporation is null ? (0, 0m) : (corporation.Id, corporation.LoyaltyPointTaxRate);
    }

    /// <summary>
    /// A pilot's kill of an NPC of a faction that fights the pilot's war faction, in a warzone system, is one kill on the pilot's and its corporation's

    /// recorded (DEVIATIONS "Factional warfare"). The check is the client's IsCombatEnemyFaction.
    /// </summary>
    private void RecordFactionWarfareNpcKill(Eve.Services.Space.NpcKill kill)
    {
        if (kill.FinalBlowCharacterId <= 0 || kill.Profile.FactionId <= 0 || FwWarzones.WarzoneOf(kill.SolarSystemId) == 0)
            return;
        RecordFactionWarfareNpcKillAsync(kill.FinalBlowCharacterId, kill.Profile.FactionId, kill.SolarSystemId, CancellationToken.None).GetAwaiter().GetResult();
    }

    private async Task RecordFactionWarfareNpcKillAsync(long characterId, long npcFactionId, long solarSystemId, CancellationToken cancellationToken)
    {
        var warFaction = await WarFactionOfAsync(characterId, cancellationToken);
        var character = await characters.GetAsync(characterId, cancellationToken);
        if (character is null)
            return;
        await factionWarfare.RecordNpcKillAsync(characterId, character.CorporationId, warFaction, npcFactionId, solarSystemId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            cancellationToken);
    }

    /// <summary>The war faction of a character: its direct enlistment, else its corporation's or alliance's active faction (0: none, or no such character).</summary>
    private async ValueTask<long> WarFactionOfAsync(long characterId, CancellationToken cancellationToken)
    {
        var character = await characters.GetAsync(characterId, cancellationToken);
        if (character is null)
            return 0;
        return character.DirectFactionId is > 0 and var direct ? direct
            : await ReadCorporationWarFactionAsync(character.CorporationId, cancellationToken) ?? 0;
    }

    private async ValueTask<long?> WarFactionSessionOfAsync(long characterId, CancellationToken cancellationToken)
    {
        var character = await characters.GetAsync(characterId, cancellationToken);
        if (character is null)
            return null;
        var directFactionId = character.DirectFactionId is > 0 ? character.DirectFactionId : null;
        long militiaFaction = FwFactions.FactionOfMilitiaCorporation(character.CorporationId);
        await fwCharacterAffiliations.ReconcileAsync(characterId,
            militiaFaction > 0 ? militiaFaction : directFactionId, cancellationToken);
        if (directFactionId is > 0)
            return directFactionId;
        var corporationFactionId = await ReadCorporationWarFactionAsync(character.CorporationId, cancellationToken);
        return corporationFactionId;
    }

    private async ValueTask<long?> ReadCorporationWarFactionAsync(long corporationId, CancellationToken cancellationToken)
    {
        if (corporationId <= 0)
            return null;
        if (FwFactions.FactionOfMilitiaCorporation(corporationId) is > 0 and var militiaFaction)
            return militiaFaction;
        var nowMs = now();
        var corporationFactionId = await factionWarfare.FactionOfAsync(FwStore.CorporationKind, corporationId, nowMs, cancellationToken);
        if (corporationFactionId > 0)
            return corporationFactionId;
        var corporation = await corporations.GetAsync(corporationId, cancellationToken);
        var allianceFactionId = corporation?.AllianceId is long allianceId && allianceId > 0
            ? await factionWarfare.FactionOfAsync(FwStore.AllianceKind, allianceId, nowMs, cancellationToken)
            : 0;
        return allianceFactionId > 0 ? allianceFactionId : null;
    }

    private async ValueTask<long?> ReadPendingCorporationWarFactionAsync(long corporationId, CancellationToken cancellationToken)
    {
        if (corporationId <= 0)
            return null;
        var nowMs = now();
        var status = await factionWarfare.StatusAsync(FwStore.CorporationKind, corporationId, nowMs, cancellationToken);
        if (status is null && (await corporations.GetAsync(corporationId, cancellationToken))?.AllianceId is > 0 and var allianceId)
            status = await factionWarfare.StatusAsync(FwStore.AllianceKind, allianceId, nowMs, cancellationToken);
        return status is { Status: FwService.JoiningStatus } ? status.FactionId : null;
    }

    private async ValueTask<(bool InAllianceOrApplying, long? LastDepartureMs)> ReadCorporationAllianceEligibilityAsync(
        long corporationId, CancellationToken cancellationToken)
    {
        var corporation = await corporations.GetAsync(corporationId, cancellationToken);
        if (corporation?.AllianceId is > 0 ||
            (await corporations.AllianceApplicationsForCorporationAsync(corporationId, cancellationToken)).Any(application => !application.Archived))
            return (true, null);

        var history = await corporations.CorporationAllianceHistoryAsync(corporationId, cancellationToken);
        var lastDepartureMs = history.Where(row => row.AllianceId is null && !row.Deleted)
            .Select(row => (long?)row.StartedMs).FirstOrDefault();
        return (false, lastDepartureMs);
    }

    private async ValueTask<Action> PrepareOrganizationEnlistmentNoticeAsync(int ownerKind, long ownerId, CancellationToken cancellationToken)
    {
        var affected = ownerKind == FwStore.CorporationKind
            ? characterSessions.OfCorporation(ownerId)
            : characterSessions.All().Where(session => session.GetInt("allianceid") == ownerId).ToArray();
        var notices = new List<(ClientSession Session, long CharacterId, long CorporationId, PyValue Effective, PyValue Direct, PyValue Organization)>();
        foreach (var group in affected.GroupBy(session => session.GetInt("corpid") ?? 0))
        {
            var active = await ReadCorporationWarFactionAsync(group.Key, cancellationToken);
            var organization = active ?? await ReadPendingCorporationWarFactionAsync(group.Key, cancellationToken);
            foreach (var session in group)
            {
                if (session.CharacterId is not { } id || await characters.GetAsync(id, cancellationToken) is not { } character)
                    continue;
                var direct = character.DirectFactionId is > 0 ? character.DirectFactionId : null;
                notices.Add((session, id, group.Key, FactionValue(direct ?? active), FactionValue(direct), FactionValue(organization)));
            }
        }
        return () =>
        {
            foreach (var notice in notices)
                if (notice.Session.CharacterId == notice.CharacterId && notice.Session.GetInt("corpid") == notice.CorporationId)
                    notice.Session.SendNotification("OnEnlistmentStateUpdated", "charid", notice.Effective, notice.Direct, notice.Organization);
        };

        static PyValue FactionValue(long? id) => id is > 0 ? new PyInt(id.Value) : PyNone.Instance;
    }

    private async Task<FwComplexPilot> FwPilotOfCharacterAsync(long characterId, CancellationToken cancellationToken)
    {
        var character = await characters.GetAsync(characterId, cancellationToken);
        if (character is null)
            return new FwComplexPilot(characterId, 0);
        long faction = character.DirectFactionId is > 0 and var direct ? direct
            : await ReadCorporationWarFactionAsync(character.CorporationId, cancellationToken) ?? 0;
        return new FwComplexPilot(characterId, faction, character.CorporationId);
    }

    private async ValueTask<int> FactionWarfareUpgradeLevelAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, long solarSystemId,
        CancellationToken cancellationToken)
    {
        var warFaction = await WarFactionOfAsync(characterId, cancellationToken);
        var system = await factionWarfareStore.SystemAsync(connection, transaction, solarSystemId, false, cancellationToken);
        return system is null ? 0 : FwRules.EffectiveUpgradeLevel(system.LpPool, system.OccupierId, warFaction);
    }

    /// <summary>
    /// The members of a war faction for the faction statistics: the characters whose war faction it is, the members of its militia corporation, and the
    /// largest enlisted corporation's members (characters per corporation).
    /// </summary>
    private async ValueTask<IReadOnlyDictionary<long, Eve.Services.Core.FwFactionMembers>> FactionMembersAsync(
        IReadOnlyDictionary<long, IReadOnlyList<long>> enlisted, CancellationToken cancellationToken)
    {
        var corps = enlisted.Values.SelectMany(ids => ids).Concat(enlisted.Keys.Select(FwFactions.MilitiaCorporationOf)).Distinct().ToArray();
        var counts = await characters.CountFactionMembershipsAsync([.. enlisted.Keys], corps, cancellationToken);
        var byCorporation = counts.Where(row => row.CorporationId.HasValue)
            .GroupBy(row => row.CorporationId.GetValueOrDefault()).ToDictionary(group => group.Key, group => group.Sum(row => row.Count));
        var byDirectFaction = counts.Where(row => row.DirectFactionId.HasValue)
            .GroupBy(row => row.DirectFactionId.GetValueOrDefault()).ToDictionary(group => group.Key, group => group.Sum(row => row.Count));
        var byCorporationWithoutDirect = counts.Where(row => row.CorporationId.HasValue && row.DirectFactionId is null)
            .ToDictionary(row => row.CorporationId.GetValueOrDefault(), row => row.Count);
        var results = new Dictionary<long, Eve.Services.Core.FwFactionMembers>();
        foreach (var (faction, corporations) in enlisted)
        {
            var total = byDirectFaction.GetValueOrDefault(faction) + corporations.Distinct().Sum(corp => byCorporationWithoutDirect.GetValueOrDefault(corp));
            var militia = byCorporation.GetValueOrDefault(FwFactions.MilitiaCorporationOf(faction));
            var top = corporations.Select(corp => byCorporation.GetValueOrDefault(corp)).DefaultIfEmpty(0).Max();
            results[faction] = new(total, militia, top);
        }
        return results;
    }

    /// <summary>The alliance affiliation of each corporation that is in an alliance now (the alliance statistics group the corporations by it).</summary>
    private async ValueTask<IReadOnlyList<(long CorporationId, long AllianceId)>> AffiliationsAsync(CancellationToken cancellationToken) =>
        await corporations.CurrentAllianceAffiliationsAsync(cancellationToken);

    private FwComplexAnomalies? fwComplexAnomalies;

    private sealed record CorporationEnlistmentNotice(long CorporationId, long FactionId, int Type);

    private async Task FactionWarfare()
    {
        var schema = Env("EVE_FACTIONWARFARE_SCHEMA", FwStore.DefaultSchema);
        await FwStore.MigrateAsync(source, schema);
        factionWarfareStore = new FwStore(source, schema);
        fwCharacterAffiliations = new FwCharacterAffiliationWriter(source, characters, foundations.Relations);
        corporations.CorporationMoveWriter = fwCharacterAffiliations.UpdateMilitiaMembershipAsync;
        factionWarfare = new FwService(factionWarfareStore, loyaltyPoints, foundations.Relations);
        const string enlistmentTopic = "factionwarfare.corporation-enlistment-changed";
        factionWarfare.CorporationEnlistmentChangedAsync = async (connection, transaction, corporationId, factionId, type, token) =>
        {
            await foundations.Events.PublishInTransactionAsync(connection, transaction, enlistmentTopic,
                new CorporationEnlistmentNotice(corporationId, factionId, type), $"corporation:{corporationId}", token);
        };
        foundations.Events.Subscribe("factionwarfare.corporation-enlistment-inbox", [enlistmentTopic], async (context, token) =>
        {
            var notice = context.Event.Payload<CorporationEnlistmentNotice>()!;
            var recipients = await corporations.ActiveMemberCharacterIdsAsync(context.Connection, context.Transaction, notice.CorporationId, token);
            await notificationMailbox!.WriteNotificationsAsync(notice.FactionId, notice.Type, 8, recipients,
                $"factionwarfare:enlistment:{context.Event.Id}", new System.Text.Json.Nodes.JsonObject
                {
                    ["corpID"] = notice.CorporationId,
                    ["factionID"] = notice.FactionId,
                }, token, context);
        });
        // The client describes the payout notification but supplies no valuation formula.
        // EVE_FW_KILL_LP is the gross pool per destroyed enemy hull (default 1000 LP, zero disables payment).
        if (!int.TryParse(Env("EVE_FW_KILL_LP", "1000"), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var killLp))
            throw new InvalidOperationException("EVE_FW_KILL_LP must be a non-negative integer.");
        new FactionWarfareKillProducer(factionWarfareStore, characters, loyaltyPoints, MemberLpTermsAsync,
            () => notificationMailbox, async (typeId, token) =>
            {
                if (killLp == 0) return 0;
                await dogma.EnsureTypesAsync([typeId], token);
                return dogma.Type(typeId) is { CategoryId: 6, GroupId: not Eve.Ships.CharacterShips.CapsuleGroupId } ? killLp : 0;
            }).Subscribe(foundations.Events);
        factionWarfare.ReadWarzoneNeighborsAsync = ReadFwWarzoneNeighborsAsync;
        fwVictoryPointCache = new FwRpcResultCache(now);
        fwOccupationCache = new FwRpcResultCache(now);
        factionWarfare.VictoryPointsChanged += () => InvalidateFactionWarfareList(fwVictoryPointCache, "fwVictoryPointMgr", "GetAllVictoryPointStates");
        if (spaceSessions is { } shipSessions)
            shipSessions.ReadCorporationWarFactionAsync = ReadCorporationWarFactionAsync;
        var lpPoolNotifications = new SolarSystemLpPoolNotifications(characterSessions);
        factionWarfare.SolarSystemLpPoolChanged += lpPoolNotifications.OnPoolChanged;
        var systems = new List<FwSystem>();
        foreach (var warzoneId in FwWarzones.Ids)
        {
            foreach (var systemId in FwWarzones.SystemsOf(warzoneId))
            {
                var faction = (long)(solarSystems.Get((int)systemId)?.FactionId ?? 0);
                var occupier = FwWarzones.InitialOccupier(warzoneId, faction);
                if (occupier != 0)
                    systems.Add(new FwSystem(systemId, warzoneId, occupier, 0, 0, 0));
            }
        }
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await factionWarfareStore.SeedSystemsAsync(connection, transaction, systems);
        await transaction.CommitAsync();

        if (spaceSessions is not null && sim is not null)
            fwControlBunkers = new FactionWarfareControlBunkers(source, factionWarfareStore, foundations.Scheduler, foundations.Events,
                sim, spaceSessions, dogma, sde, message => Console.Error.WriteLine($"eve-host: factional warfare: {message}"));
        foundations.Events.Subscribe("factionwarfare.bunker-capture-notices", [FactionWarfareControlBunkers.CaptureCompletedTopic],
            async (context, cancellationToken) =>
            {
                var transition = context.Event.Payload<FwControlBunkerTransition>()!;
                if (!transition.Captured)
                    return;
                factionWarfare.InvalidateTerrainScores();
                InvalidateFactionWarfareList(fwOccupationCache, "fwWarzoneSolarsystem", "GetAllWarzonesOccupationStates");
                InvalidateFactionWarfareList(fwVictoryPointCache, "fwVictoryPointMgr", "GetAllVictoryPointStates");
                var neighbors = await ReadFwWarzoneNeighborsAsync(cancellationToken);
                var systems = await factionWarfareStore.SystemsAsync(context.Connection, context.Transaction, cancellationToken);
                NotifyControlBunkerCapture(transition);
                NotifyOccupationAfterCapture(characterSessions, transition.Current.SolarSystemId, systems, neighbors);
            });

        if (dungeonWavesDirector is null || spaceSessions is not { } fwSpace)
        {
            Console.Error.WriteLine("eve-host: factional warfare complexes need the space runtime; none are started");
            return;
        }
        var fwDungeons = DungeonCatalog.LoadEmbedded();
        if (spaceContainers is { } containers)
        {
            fwComplexAnomalies = new(source, factionWarfareStore, foundations.Content, fwDungeons,
                dungeonWavesDirector.GateRadii, containers.PlaceAccelerationGateAsync, now, DungeonNameIdsAsync);
            dungeonWavesDirector.ClearedSharedSitesAsync = fwComplexAnomalies.ClearedOpenSitesAsync;
        }
        var hullRestrictions = (await sde.ReadAsync("dungeons", FwComplexVariants.ByDungeon.Keys.ToArray()))
            .Where(row => row.Doc.TryGetProperty("allowedShipsList", out _))
            .ToDictionary(row => row.Key, row => row.Doc.GetProperty("allowedShipsList").EnumerateArray()
                .Select(value => value.GetInt64()).ToArray());
        var hullLists = (await sde.ReadAsync("typeLists", hullRestrictions.Values.SelectMany(ids => ids).Distinct().ToArray()))
            .ToDictionary(row => row.Key, row => Eve.Sde.SdeTypeList.Of(row.Doc));
        var sites = new FwComplexSites(dungeonWavesDirector, fwDungeons, foundations.Content, fwSpace, foundations.Events,
            fwSpace.SessionsInSystem,
            (session, cancellationToken) => spaceSessions is { } space && space.ShipIdOf(session) is > 0 and var ship
                ? space.PositionOfAsync(session, ship, cancellationToken)
                : Task.FromResult<WarpCoordinates?>(null),
            FwPilotOfCharacterAsync,
            session => spaceSessions is { } space && !space.IsWarping(session) && !space.IsCloaked(session)
                && space.ShipTypeIdOf(session) is { } hull && dogma.Type(hull) is { GroupId: not (29 or 328) },
            (session, dungeonId) => !hullRestrictions.TryGetValue(dungeonId, out var lists) || lists.Length == 0 ||
                (fwSpace.ShipTypeIdOf(session) is { } typeId && dogma.Type(typeId) is { } type &&
                    lists.Any(id => hullLists.TryGetValue(id, out var list) && list.Names(typeId, type.GroupId, type.CategoryId))));
        await using (var reconcileConnection = await source.OpenConnectionAsync())
        await using (var reconcileTransaction = await reconcileConnection.BeginTransactionAsync())
        {
            await FwComplexSites.ReconcileOrphanedComplexesAsync(reconcileConnection, reconcileTransaction, factionWarfareStore, foundations.Content, CancellationToken.None);
            await reconcileTransaction.CommitAsync();
        }
        foundations.Events.Wake();
        var captureTypes = (await sde.ReadAsync("types", new long[] { 500001, 500002, 500003, 500004 }.Select(ComplexCaptureTypeOf)))
            .ToDictionary(type => type.Key);
        foundations.Events.Subscribe("factionwarfare.complex-capture", [FwComplexDirector.CaptureStateTopic],
            (context, cancellation) => NotifyComplexCaptureAsync(sites, captureTypes, context.Event.Payload<FwComplexCaptureState>()!, cancellation));
        var complexes = new FwComplexDirector(factionWarfareStore, foundations.Scheduler, foundations.Events, sites,
            new FwLoyaltyRewards(() => loyaltyPoints, MemberLpTermsAsync), loyaltyPoints)
        {
            ReadWarzoneNeighborsAsync = ReadFwWarzoneNeighborsAsync,
        };
        await complexes.AttachAsync();
        foundations.Events.Subscribe("factionwarfare.complex-notices", [FwComplexDirector.ResolvedTopic],
            (context, cancellation) =>
            {
                return NotifyComplexResolvedAsync(context.Event.Payload<FwComplexResolution>()!, cancellation);
            });
        foundations.Events.Subscribe("factionwarfare.battlefield-balls", [FwComplexDirector.BattlefieldStateTopic],
            (context, cancellation) =>
            {
                NotifyBattlefieldState(context.Event.Payload<FwBattlefieldState>()!);
                return Task.CompletedTask;
            });
        foundations.Events.Subscribe("factionwarfare.battlefield-notices", [FwComplexDirector.BattlefieldWonTopic],
            (context, cancellation) =>
            {
                return NotifyBattlefieldWonAsync(context.Event.Payload<FwBattlefieldWon>()!, cancellation);
            });
    }

    // These are the four 30 km faction capture point types in the SDE (group 922).
    private static long ComplexCaptureTypeOf(long occupierId) => occupierId switch
    {
        500001 => 29421,
        500002 => 29423,
        500003 => 29311,
        500004 => 29422,
        _ => 0,
    };

    private async Task NotifyComplexCaptureAsync(FwComplexSites sites, IReadOnlyDictionary<long, Eve.Sde.SdeRow> types, FwComplexCaptureState state,
        CancellationToken cancellationToken)
    {
        if (sim is not { } simulation)
            return;
        long pointId = 4_310_000_000_000_000 + state.InstanceId;
        if (!state.Closed)
        {
            var position = await sites.CapturePointPositionAsync(state.InstanceId, cancellationToken);
            if (position is null)
            {
                simulation.RemoveDeployed(pointId);
                return;
            }
            if (!types.TryGetValue(ComplexCaptureTypeOf(state.OccupierId), out var type))
                return;
            simulation.PlaceCapturePoint(new SimPlaceCapturePoint(pointId, (int)state.SolarSystemId, Eve.Sde.SdeReader.English(type.Doc.GetProperty("name")),
                (int)type.Key, 922, position, type.Doc.GetProperty("radius").GetDouble(), (int)state.AttackerId, (int)state.OccupierId, 0));
        }

        if (state.Closed)
        {
            simulation.RemoveDeployed(pointId);
            return;
        }
        if (state.OccupationChanged)
            simulation.SetSlimField(pointId, "component_fwCapturePoint_factionInfo",
                new SimSlimTuple([new SimSlimInt(state.AttackerId), new SimSlimInt(state.OccupierId)]));
        PublishComplexCaptureProgress(simulation, pointId, state);
    }

    internal static void PublishComplexCaptureProgress(ISimulation simulation, long pointId, FwComplexCaptureState state)
    {
        long signedProgress = state.ActiveFactionId == 0 ? Math.Abs(state.ProgressMs)
            : state.ActiveFactionId == state.AttackerId ? state.ProgressMs : -state.ProgressMs;
        SimSlimValue captureId = state.ActiveFactionId == 0
            ? new SimSlimText("contested") : new SimSlimInt(state.ActiveFactionId);
        var value = new SimSlimDict([
            ("captureID", captureId),
            ("lastIncident", new SimSlimInt(DateTimeOffset.FromUnixTimeMilliseconds(state.UpdatedMs).UtcDateTime.ToFileTimeUtc())),
            ("points", new SimSlimReal(signedProgress / (10d * state.CaptureSeconds))),
            ("captureTime", new SimSlimReal(state.CaptureSeconds / 60d)),
            ("lastCapturing", new SimSlimInt(state.ProgressMs > 0 ? state.AttackerId : state.OccupierId)),
        ]);
        simulation.SetSlimField(pointId, "capturePoint", value);
    }

    /// <summary>
    /// A battlefield's balls after a tick: each point and the scoreboard are placed (the simulation keeps the first placement), a point's next tick and the
    /// scoreboard's score are set, and a closed battlefield's balls are taken out.
    /// </summary>
    private void NotifyBattlefieldState(FwBattlefieldState state)
    {
        if (spaceContainers is not { } space)
            return;
        if (state.Closed)
        {
            foreach (var point in state.Points)
                space.RemoveBattlefieldBall(point.PointId);
            space.RemoveBattlefieldBall(state.ScoreboardId);
            return;
        }
        foreach (var point in state.Points)
        {
            space.PlaceBattlefieldPoint(point.PointId, (int)state.SolarSystemId, point.Name, point.TypeId, FwBattlefields.PointGroupId, point.Position,
                FwBattlefields.PointRadiusMeters, state.AttackerId, state.OccupierId);
            space.SetBattlefieldPointNextTick(point.PointId, point.NextTickMs == 0 ? 0 : DateTimeOffset.FromUnixTimeMilliseconds(point.NextTickMs).UtcDateTime.ToFileTimeUtc());
        }
        space.PlaceBattlefieldScoreboard(state.ScoreboardId, (int)state.SolarSystemId, state.ScoreboardName, state.ScoreboardTypeId, FwBattlefields.ScoreboardGroupId,
            state.Points[0].Position);
        space.SetBattlefieldScore(state.ScoreboardId, state.Score);
    }

    /// <summary>A battlefield won: the pilots in its system get OnFwScoreboardWon (the client's hero notice: the winning faction), and the system's victory points.</summary>
    private async Task NotifyBattlefieldWonAsync(FwBattlefieldWon win, CancellationToken cancellationToken)
    {
        if (win.PreviousAttackerPoints != win.AttackerPoints)
            InvalidateFactionWarfareList(fwVictoryPointCache, "fwVictoryPointMgr", "GetAllVictoryPointStates");
        if (fwControlBunkers is { } bunkers)
            await bunkers.UpdateVulnerabilityAsync(win.SolarSystemId, win.AttackerPoints, cancellationToken);
        SendAtSystems([win.SolarSystemId], "OnFwScoreboardWon", new PyInt(win.SolarSystemId), new PyInt(win.ScoreboardId), new PyInt(win.WinnerId));
        SendAtSystems([win.SolarSystemId], "OnVictoryPointStateUpdated", new PyInt(win.SolarSystemId),
            Eve.Services.Core.FwVictoryPointMgrService.StatePayload(new Eve.Services.Core.FwVictoryPointState(win.AttackerPoints)));
        NotifyBunkerVulnerabilityChange(win.SolarSystemId, win.AttackerId, win.PreviousAttackerPoints, win.AttackerPoints);
    }

    /// <summary>
    /// The loyalty points of a battlefield or a complex won, credited in the ticking transaction through the loyalty store: the member's corporation takes its tax
    /// (the insurgency payout's rule), and the winning side's militia is the issuer.
    /// </summary>
    private sealed class FwLoyaltyRewards(Func<LoyaltyPointStore> loyalty, Func<long, CancellationToken, ValueTask<(long CorporationId, decimal TaxRate)>> termsOf) : IFwRewards
    {
        public async Task<LoyaltyMemberCredit> CreditLpAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, long issuerCorpId, long amount, string reason, string reference,
            CancellationToken cancellationToken)
        {
            var (corporationId, taxRate) = await termsOf(characterId, cancellationToken);
            return await loyalty().CreditMemberAsync(connection, transaction, characterId, corporationId, taxRate, issuerCorpId, amount, reason, reference,
                cancellationToken);
        }
    }

    /// <summary>The victory point state of every occupied system (the client's fwVictoryPointMgr: the attacker points against the vulnerability threshold).</summary>
    private async ValueTask<IReadOnlyDictionary<long, Eve.Services.Core.FwVictoryPointState>> VictoryPointStatesAsync(CancellationToken cancellationToken) =>
        (await factionWarfare.OccupiedSystemsAsync(cancellationToken))
            .ToDictionary(system => system.SolarSystemId, system => new Eve.Services.Core.FwVictoryPointState(system.AttackerPoints));

    /// <summary>
    /// A complex resolved: the pilots in its system get OnFacWarDungeonCompleted (the client's hero notice: the side that conquered it, or the side that defended it),
    /// and the system's victory point state is updated for them.
    /// </summary>
    private async Task NotifyComplexResolvedAsync(FwComplexResolution resolution, CancellationToken cancellationToken)
    {
        if (resolution.PreviousAttackerPoints != resolution.AttackerPoints)
            InvalidateFactionWarfareList(fwVictoryPointCache, "fwVictoryPointMgr", "GetAllVictoryPointStates");
        if (fwControlBunkers is { } bunkers)
            await bunkers.UpdateVulnerabilityAsync(resolution.SolarSystemId, resolution.AttackerPoints, cancellationToken);
        long faction = resolution.AttackersWon ? resolution.AttackerId : resolution.OccupierId;
        SendAtSystems([resolution.SolarSystemId], "OnFacWarDungeonCompleted", resolution.AttackersWon ? PyBool.True : PyBool.False, new PyInt(faction));
        SendAtSystems([resolution.SolarSystemId], "OnVictoryPointStateUpdated", new PyInt(resolution.SolarSystemId),
            Eve.Services.Core.FwVictoryPointMgrService.StatePayload(new Eve.Services.Core.FwVictoryPointState(resolution.AttackerPoints)));
        NotifyBunkerVulnerabilityChange(resolution.SolarSystemId, resolution.AttackerId, resolution.PreviousAttackerPoints, resolution.AttackerPoints);
    }

    private void InvalidateFactionWarfareList(FwRpcResultCache cache, string service, string method)
    {
        cache.Invalidate();
        foreach (var session in characterSessions.All())
            if (!session.IsClosed && session.ClientId > 0)
                session.Send(ClientCallRequest.Build(session.ClientId, session.UserId ?? 0,
                    "objectCaching", "InvalidateCachedMethodCall", [new PyStr(service), new PyStr(method)], ClientCallRequest.NextCallId()));
    }

    private void NotifyBunkerVulnerabilityChange(long solarSystemId, long attackerId, long previousPoints, long nextPoints)
    {
        var before = FwRules.Contest(previousPoints);
        var after = FwRules.Contest(nextPoints);
        if (before != ContestState.Vulnerable && after == ContestState.Vulnerable)
            SendAtSystems([solarSystemId], "OnFacWarBunkerVulnerable", new PyInt(attackerId));
        else if (before == ContestState.Vulnerable && after != ContestState.Vulnerable)
            SendAtSystems([solarSystemId], "OnFacWarBunkerNonVulnerable", new PyInt(attackerId));
    }

    private void NotifyControlBunkerCapture(FwControlBunkerTransition transition)
    {
        var formerAttacker = FwFactions.OccupationEnemyOf(transition.Previous.OccupierId);
        SendAtSystems([transition.Current.SolarSystemId], "OnVictoryPointStateUpdated", new PyInt(transition.Current.SolarSystemId),
            FwVictoryPointMgrService.StatePayload(new FwVictoryPointState(transition.Current.AttackerPoints)));
        SendAtSystems([transition.Current.SolarSystemId], "OnFacWarBunkerNonVulnerable", new PyInt(formerAttacker));
    }

    internal static void NotifyOccupationAfterCapture(CharacterSessions sessions, long capturedSystemId,
        IReadOnlyList<FwSystem> occupied, IReadOnlyDictionary<long, IReadOnlyCollection<long>> neighbors)
    {
        var captured = occupied.FirstOrDefault(system => system.SolarSystemId == capturedSystemId);
        if (captured is null)
            return;
        var warzone = captured.WarzoneId;
        var factions = FwWarzones.FactionsOf(warzone);
        var systems = occupied.Where(system => system.WarzoneId == warzone && factions.Contains(system.OccupierId))
            .ToDictionary(system => system.SolarSystemId);
        var adjacency = FwWarzones.AdjacencyStates(warzone, systems.ToDictionary(pair => pair.Key, pair => pair.Value.OccupierId), neighbors);

        // A flip changes frontline status within one jump and second-line status within two.
        // Send current state so clients can also converge when several capture jobs commit together.
        var affected = new HashSet<long> { capturedSystemId };
        foreach (var neighbor in neighbors.GetValueOrDefault(capturedSystemId) ?? [])
        {
            if (!systems.ContainsKey(neighbor))
                continue;
            affected.Add(neighbor);
            affected.UnionWith(neighbors.GetValueOrDefault(neighbor) ?? []);
        }
        foreach (var session in sessions.All())
        {
            if (session.CharacterId is null || (session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid")) is not { } id ||
                !affected.Contains(id) || !systems.TryGetValue(id, out var system))
                continue;
            session.SendNotification("OnWarzoneOccupationStateUpdated", "charid", new PyInt(id),
                FwWarzoneSolarsystemService.OccupationPayload(
                    new FwOccupationRecord(warzone, id, system.OccupierId, system.OccupiedSinceMs), adjacency[id]));
        }
    }
}
