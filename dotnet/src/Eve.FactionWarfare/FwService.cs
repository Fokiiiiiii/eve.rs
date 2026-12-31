using Eve.Wallet;
using Eve.Relations;
using Npgsql;

namespace Eve.FactionWarfare;

/// <summary>The outcome of an enlistment request: accepted (a change is pending or applied) or refused with the reason the client shows.</summary>
public enum EnlistOutcome
{
    Accepted,
    NotAnOccupier,
    AlreadyEnlisted,
    BelowStanding,
    NothingToWithdraw,
}

/// <summary>The outcome of a capture attempt.</summary>
public enum CaptureOutcome
{
    Captured,
    NotOccupied,
    NotVulnerable,
}

/// <summary>The outcome of an LP donation. <c>TaxChanged</c> names the tax now in percent, <c>PoolOverloaded</c> the LP that still fit, <c>BelowMinimum</c> the minimum.</summary>
public enum DonateOutcome
{
    Accepted,
    BelowMinimum,
    NotEnlisted,
    NotOccupied,
    TaxChanged,
    PoolOverloaded,
    InsufficientLp,
}

/// <summary>The result of a donation: the outcome, the system's pool after it, and the figure the outcome names.</summary>
public sealed record DonateResult(DonateOutcome Outcome, long Pool, long Figure);

/// <summary>A corporation's or alliance's faction status as the client reads it: 0 joining, 1 active, 2 leaving (the client's facwarCorporation* constants).</summary>
public sealed record FwStatus(int Status, long FactionId, long StartMs);

/// <summary>
/// The factional warfare rules applied in transactions: LP donations into system pools (debited from the militia's LP), corporation and alliance
/// enlistment with the downtime-deferred changes, and the system reads. Due enlistment changes are applied when they are read, so no job runs them.
/// </summary>
public sealed class FwService
{
    public event Action<long, long, long, long>? SolarSystemLpPoolChanged;
    public const int JoiningStatus = 0;
    public const int ActiveStatus = 1;
    public const int LeavingStatus = 2;

    private readonly FwStore _store;
    private readonly LoyaltyPointStore _loyalty;
    private readonly RelationStore _relations;
    private readonly object _terrainGate = new();
    private Task<IReadOnlyDictionary<long, (FwSystem System, IReadOnlyDictionary<long, int> Floors)>>? _terrainScores;

    public FwService(FwStore store, LoyaltyPointStore loyalty, RelationStore relations)
    {
        _store = store;
        _loyalty = loyalty;
        _relations = relations;
    }

    public Func<NpgsqlConnection, NpgsqlTransaction, long, long, int, CancellationToken, Task>? CorporationEnlistmentChangedAsync { get; set; }

    public FwStore Store => _store;

    /// <summary>The current occupation record, or null outside the warzones.</summary>
    public async Task<FwSystem?> ReadSystemAsync(long solarSystemId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _store.Source.OpenConnectionAsync(cancellationToken);
        return await _store.SystemAsync(connection, null, solarSystemId, false, cancellationToken);
    }

    /// <summary>The LP pool of a system (0 when it is not occupied): the client's <c>GetSolarSystemLPs</c>.</summary>
    public async Task<long> SolarSystemLpsAsync(long solarSystemId, CancellationToken cancellationToken = default) =>
        (await ReadSystemAsync(solarSystemId, cancellationToken))?.LpPool ?? 0;

    /// <summary>
    /// Donates LP to an occupied system. <paramref name="donatedLp"/> is debited from the donor's LP with the faction's militia corporation and
    /// <paramref name="hubLp"/> (what the hub's donation tax leaves) enters the pool. The tax is the client's formula on the faction's share of its
    /// warzone, and the caller must quote it: a stale quote is refused with the tax now.
    /// </summary>
    public async Task<DonateResult> DonateAsync(long solarSystemId, long characterId, long corporationId, long donorFactionId, long donatedLp, long hubLp, long nowMs,
        CancellationToken cancellationToken = default, string? operationId = null)
    {
        operationId ??= $"direct:{Guid.NewGuid():N}";
        if (string.IsNullOrWhiteSpace(operationId) || operationId.Length > 116)
            throw new ArgumentOutOfRangeException(nameof(operationId), "a donation operation id must have 1 to 116 characters");

        await using var connection = await _store.Source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await _store.LockDonationOperationAsync(connection, transaction, operationId, cancellationToken);
        if (await _store.DonationByOperationAsync(connection, transaction, operationId, cancellationToken) is { } receipt)
        {
            if (receipt.SolarSystemId != solarSystemId || receipt.CharacterId != characterId || receipt.CorporationId != corporationId
                || receipt.FactionId != donorFactionId || receipt.HubLp != hubLp || receipt.DonatedLp != donatedLp)
                throw new InvalidOperationException("a factional warfare donation operation id was reused for a different request");
            await transaction.CommitAsync(cancellationToken);
            return new DonateResult(DonateOutcome.Accepted, receipt.PoolAfter, 0);
        }

        if (donatedLp < FwRules.MinLpDonation)
            return new DonateResult(DonateOutcome.BelowMinimum, 0, FwRules.MinLpDonation);
        if (!FwFactions.IsOccupier(donorFactionId))
            return new DonateResult(DonateOutcome.NotEnlisted, 0, 0);
        var militiaCorporationId = FwFactions.MilitiaCorporationOf(donorFactionId);
        var system = await _store.SystemAsync(connection, transaction, solarSystemId, true, cancellationToken);
        if (system is null)
            return new DonateResult(DonateOutcome.NotOccupied, 0, 0);
        var taxRate = await DonationTaxAsync(connection, transaction, donorFactionId, cancellationToken);
        var expectedHubLp = (long)(donatedLp - donatedLp * taxRate);
        // Confirming a changed tax uses multiplication by the remaining share in the client.
        var confirmedHubLp = (long)(donatedLp * (1 - taxRate));
        if (hubLp != expectedHubLp && hubLp != confirmedHubLp)
            return new DonateResult(DonateOutcome.TaxChanged, system.LpPool, (long)Math.Round(taxRate * 100, MidpointRounding.AwayFromZero));
        if (system.LpPool + hubLp > FwRules.MaxLpPool)
            return new DonateResult(DonateOutcome.PoolOverloaded, system.LpPool, FwRules.MaxLpPool - system.LpPool);
        LoyaltyPointChange balanceChange;
        try
        {
            balanceChange = await _loyalty.ApplyAsync(connection, transaction, new LoyaltyHolder(LoyaltyHolderKind.Character, characterId),
                militiaCorporationId, -donatedLp, "fw.donation", $"fw-donation:{operationId}", cancellationToken)
                ?? throw new InvalidOperationException("a factional warfare donation wallet reference has no matching receipt");
        }
        catch (InsufficientLoyaltyPointsException)
        {
            return new DonateResult(DonateOutcome.InsufficientLp, system.LpPool, 0);
        }
        var pool = await _store.AddLpAsync(connection, transaction, solarSystemId, characterId, corporationId, donorFactionId, hubLp, donatedLp, operationId, nowMs,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        _loyalty.AnnounceCommitted(balanceChange);
        SolarSystemLpPoolChanged?.Invoke(solarSystemId, characterId, system.LpPool, pool);
        return new DonateResult(DonateOutcome.Accepted, pool, 0);
    }

    /// <summary>Every occupied system of the two warzones: the state the client reads as the warzone occupation.</summary>
    public async Task<IReadOnlyList<FwSystem>> OccupiedSystemsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _store.Source.OpenConnectionAsync(cancellationToken);
        return await _store.SystemsAsync(connection, null, cancellationToken);
    }

    public Func<CancellationToken, ValueTask<IReadOnlyDictionary<long, IReadOnlyCollection<long>>>>? ReadWarzoneNeighborsAsync { get; set; }

    public async Task<(FwSystem? System, IReadOnlyDictionary<long, int>? Floors)> ReadTerrainScoresAsync(long systemId, CancellationToken cancellationToken)
    {
        Task<IReadOnlyDictionary<long, (FwSystem System, IReadOnlyDictionary<long, int> Floors)>> terrain;
        lock (_terrainGate)
        {
            if (_terrainScores is null || _terrainScores.IsFaulted || _terrainScores.IsCanceled)
                _terrainScores = LoadTerrainScoresAsync();
            terrain = _terrainScores;
        }
        var systems = await terrain.WaitAsync(cancellationToken);
        return systems.TryGetValue(systemId, out var result) ? result : (null, null);
    }

    public void InvalidateTerrainScores()
    {
        lock (_terrainGate)
            _terrainScores = null;
    }

    private async Task<IReadOnlyDictionary<long, (FwSystem System, IReadOnlyDictionary<long, int> Floors)>> LoadTerrainScoresAsync()
    {
        var systems = await OccupiedSystemsAsync();
        var neighbors = ReadWarzoneNeighborsAsync is { } readNeighbors
            ? await readNeighbors(CancellationToken.None)
            : new Dictionary<long, IReadOnlyCollection<long>>();
        var scores = FwWarzones.TerrainScores(systems, neighbors);
        return systems.ToDictionary(system => system.SolarSystemId, system => (system, scores[system.SolarSystemId]));
    }

    /// <summary>
    /// Records a pilot's kill of an NPC of <paramref name="npcFactionId"/> in a warzone system, when that faction fights the pilot's war faction
    /// </summary>
    public async Task<bool> RecordNpcKillAsync(long characterId, long corporationId, long warFactionId, long npcFactionId, long solarSystemId, long nowMs,
        CancellationToken cancellationToken = default)
    {
        if (FwWarzones.WarzoneOf(solarSystemId) == 0 || !FwFactions.IsCombatEnemy(warFactionId, npcFactionId))
            return false;
        await RecordActivityAsync(characterId, corporationId, 1, 0, nowMs, cancellationToken, warFactionId);
        return true;
    }

    /// <summary>
    /// Records a pilot's kills and victory points for today, and the same on its corporation's row (a corporation of 0 is not recorded). The
    /// kill producer calls this; until one is connected to the simulation, the rows stay empty.
    /// </summary>
    public async Task RecordActivityAsync(long characterId, long corporationId, int kills, long victoryPoints, long nowMs,
        CancellationToken cancellationToken = default, long warFactionId = 0)
    {
        if (characterId <= 0 || kills < 0 || victoryPoints < 0)
            throw new ArgumentOutOfRangeException(nameof(characterId), "a pilot and non-negative counts are required");
        var day = FwRules.DayOf(nowMs);
        await using var connection = await _store.Source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await _store.AddPilotDailyAsync(connection, transaction, characterId, day, kills, victoryPoints, cancellationToken);
        if (corporationId > 0)
            await _store.AddCorporationDailyAsync(connection, transaction, corporationId, day, kills, victoryPoints, cancellationToken);
        if (FwFactions.IsWarfareFaction(warFactionId))
            await _store.AddFactionDailyAsync(connection, transaction, warFactionId, day, kills, victoryPoints, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<long, FwStatsWindow>> MilitiaStatsAsync(long nowMs, CancellationToken cancellationToken)
    {
        await using var connection = await _store.Source.OpenConnectionAsync(cancellationToken);
        var stats = new Dictionary<long, FwStatsWindow>();
        foreach (var faction in FwFactions.Occupiers)
            stats.Add(faction, await _store.FactionStatsAsync(connection, faction, FwRules.DayOf(nowMs), cancellationToken));
        return stats;
    }

    /// <summary>The window of every pilot (or corporation) with rows, at <paramref name="nowMs"/> (the statistics' top and all values, and the sums by faction and alliance).</summary>
    public async Task<IReadOnlyList<(long OwnerId, FwStatsWindow Window)>> OwnerWindowsAsync(bool corporations, long nowMs, CancellationToken cancellationToken = default)
    {
        await using var connection = await _store.Source.OpenConnectionAsync(cancellationToken);
        return await _store.OwnerWindowsAsync(connection, null, corporations, FwRules.DayOf(nowMs), cancellationToken);
    }

    /// <summary>The kills and victory points of a pilot over the client's windows, at <paramref name="nowMs"/>.</summary>
    public async Task<FwStatsWindow> PilotStatsAsync(long characterId, long nowMs, CancellationToken cancellationToken = default)
    {
        await using var connection = await _store.Source.OpenConnectionAsync(cancellationToken);
        return await _store.PilotStatsAsync(connection, null, characterId, FwRules.DayOf(nowMs), cancellationToken);
    }

    /// <summary>The kills and victory points of a corporation over the client's windows, at <paramref name="nowMs"/>.</summary>
    public async Task<FwStatsWindow> CorporationStatsAsync(long corporationId, long nowMs, CancellationToken cancellationToken = default)
    {
        await using var connection = await _store.Source.OpenConnectionAsync(cancellationToken);
        return await _store.CorporationStatsAsync(connection, null, corporationId, FwRules.DayOf(nowMs), cancellationToken);
    }

    /// <summary>
    /// Captures a vulnerable system: its occupier becomes the occupier's enemy (<see cref="FwFactions.OccupationEnemyOf"/>), and its attacker points and
    /// LP pool reset. Only a vulnerable system (at the vulnerability points) can change hands. The hub-destruction trigger is not connected yet
    /// </summary>
    public async Task<CaptureOutcome> CaptureAsync(long solarSystemId, long nowMs, CancellationToken cancellationToken = default)
    {
        await using var connection = await _store.Source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await _store.LockOccupationSitesAsync(connection, transaction, cancellationToken);
        var system = await _store.SystemAsync(connection, transaction, solarSystemId, true, cancellationToken);
        if (system is null)
            return CaptureOutcome.NotOccupied;
        if (FwRules.Contest(system.AttackerPoints) != ContestState.Vulnerable)
            return CaptureOutcome.NotVulnerable;
        var newOccupier = FwFactions.OccupationEnemyOf(system.OccupierId);
        if (newOccupier == 0)
            return CaptureOutcome.NotOccupied;
        await _store.SetOccupierAsync(connection, transaction, solarSystemId, newOccupier, nowMs, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        InvalidateTerrainScores();
        return CaptureOutcome.Captured;
    }

    /// <summary>
    /// Adds victory points to the attacking side of an occupied system and returns the system's new attacker points (null when the system is not
    /// occupied). The victory-point producer calls this; until one is connected, the points stay at their stored value.
    /// </summary>
    public async Task<long?> AddVictoryPointsAsync(long solarSystemId, long points, long nowMs, CancellationToken cancellationToken = default)
    {
        if (points <= 0)
            throw new ArgumentOutOfRangeException(nameof(points), "victory points are added in positive amounts");
        await using var connection = await _store.Source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var total = await _store.AddAttackerPointsAsync(connection, transaction, solarSystemId, points, nowMs, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (total is not null)
            VictoryPointsChanged?.Invoke();
        return total;
    }

    public event Action? VictoryPointsChanged;

    /// <summary>The donation tax of an occupier now: the client's formula on the faction's systems of its warzone, out of the warzone's systems.</summary>
    public async Task<double> DonationTaxAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long factionId, CancellationToken cancellationToken = default)
    {
        var warzoneId = FwWarzones.Ids.FirstOrDefault(id => FwWarzones.FactionsOf(id).Contains(factionId));
        if (warzoneId == 0)
            return 0.0;
        var systems = await _store.SystemsAsync(connection, transaction, cancellationToken);
        var held = systems.Count(system => system.WarzoneId == warzoneId && system.OccupierId == factionId);
        return FwRules.DonationTax(factionId, held, FwWarzones.SystemsOf(warzoneId).Count);
    }

    /// <summary>The enlistment of a corporation (kind 1) or an alliance (kind 2) at <paramref name="nowMs"/>, with a change now due applied.</summary>
    public async Task<FwEnlistment> EnlistmentAsync(int ownerKind, long ownerId, long nowMs, CancellationToken cancellationToken = default)
    {
        await using var connection = await _store.Source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var resolved = await ResolveAsync(connection, transaction, ownerKind, ownerId, nowMs, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return resolved;
    }

    /// <summary>The faction status of a corporation or alliance, or null when it is in no faction and no change is pending.</summary>
    public async Task<FwStatus?> StatusAsync(int ownerKind, long ownerId, long nowMs, CancellationToken cancellationToken = default)
    {
        var enlistment = await EnlistmentAsync(ownerKind, ownerId, nowMs, cancellationToken);
        if (enlistment.EffectiveMs > 0 && enlistment.NextFactionId != 0)
            return new FwStatus(JoiningStatus, enlistment.NextFactionId, enlistment.ChangedMs);
        if (enlistment.EffectiveMs > 0 && enlistment.FactionId != 0)
            return new FwStatus(LeavingStatus, enlistment.FactionId, enlistment.ChangedMs);
        if (enlistment.FactionId != 0)
            return new FwStatus(ActiveStatus, enlistment.FactionId, enlistment.ChangedMs);
        return null;
    }

    /// <summary>The faction a corporation or alliance is enlisted in at <paramref name="nowMs"/> (0: none).</summary>
    public async Task<long> FactionOfAsync(int ownerKind, long ownerId, long nowMs, CancellationToken cancellationToken = default) =>
        (await EnlistmentAsync(ownerKind, ownerId, nowMs, cancellationToken)).FactionId;

    /// <summary>The corporations enlisted in a faction at <paramref name="nowMs"/>.</summary>
    public async Task<IReadOnlyList<long>> CorporationsInFactionAsync(long factionId, long nowMs, CancellationToken cancellationToken = default)
    {
        await using var connection = await _store.Source.OpenConnectionAsync(cancellationToken);
        return await _store.CorporationsInFactionAsync(connection, null, factionId, nowMs, cancellationToken);
    }

    /// <summary>The alliances enlisted in a faction at <paramref name="nowMs"/>.</summary>
    public async Task<IReadOnlyList<long>> AlliancesInFactionAsync(long factionId, long nowMs, CancellationToken cancellationToken = default)
    {
        await using var connection = await _store.Source.OpenConnectionAsync(cancellationToken);
        return await _store.AlliancesInFactionAsync(connection, null, factionId, nowMs, cancellationToken);
    }

    /// <summary>Corporations with a current direct faction enlistment at <paramref name="nowMs"/>.</summary>
    public async Task<IReadOnlyList<long>> CorporationsWithActiveFactionAsync(long nowMs, CancellationToken cancellationToken = default)
    {
        await using var connection = await _store.Source.OpenConnectionAsync(cancellationToken);
        return await _store.CorporationsWithActiveFactionAsync(connection, null, nowMs, cancellationToken);
    }

    /// <summary>
    /// Requests that a corporation or an alliance join a warfare faction at <paramref name="standing"/>. The join takes effect at the next downtime.
    /// </summary>
    public async Task<EnlistOutcome> JoinAsync(int ownerKind, long ownerId, long factionId, double standing, long nowMs, CancellationToken cancellationToken = default)
    {
        if (!FwFactions.IsWarfareFaction(factionId))
            return EnlistOutcome.NotAnOccupier;
        if (!FwRules.MeetsEnlistmentStanding(standing))
            return EnlistOutcome.BelowStanding;
        await using var connection = await _store.Source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await _store.EnsureEnlistmentRowAsync(connection, transaction, ownerKind, ownerId, cancellationToken);
        var current = await ResolveAsync(connection, transaction, ownerKind, ownerId, nowMs, cancellationToken);
        if (current.FactionId != 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return EnlistOutcome.AlreadyEnlisted;
        }
        if (current.EffectiveMs > 0 && current.NextFactionId != 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return current.NextFactionId == factionId ? EnlistOutcome.Accepted : EnlistOutcome.AlreadyEnlisted;
        }
        await _store.SaveEnlistmentAsync(connection, transaction,
            current with { NextFactionId = factionId, EffectiveMs = FwRules.NextDowntimeMs(nowMs), ChangedMs = nowMs }, cancellationToken);
        await PublishCorporationEnlistmentAsync(connection, transaction, current, factionId, 81, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return EnlistOutcome.Accepted;
    }

    /// <summary>Requests that a corporation or an alliance leave its faction at the next downtime.</summary>
    public async Task<EnlistOutcome> LeaveAsync(int ownerKind, long ownerId, long nowMs, CancellationToken cancellationToken = default)
    {
        await using var connection = await _store.Source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var current = await ResolveAsync(connection, transaction, ownerKind, ownerId, nowMs, cancellationToken);
        if (current.FactionId == 0 || current.EffectiveMs > 0)
            return EnlistOutcome.NothingToWithdraw;
        await _store.SaveEnlistmentAsync(connection, transaction,
            current with { NextFactionId = 0, EffectiveMs = FwRules.NextDowntimeMs(nowMs), ChangedMs = nowMs }, cancellationToken);
        await PublishCorporationEnlistmentAsync(connection, transaction, current, current.FactionId, 82, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return EnlistOutcome.Accepted;
    }

    /// <summary>
    /// A game master's enlistment (<c>/fw enlist</c>): the corporation or alliance is in the occupier faction now, not at the next downtime, and no standing is asked
    /// (a QA tool; the client's join asks both). A corporation is in one faction: a join to another one is <see cref="EnlistOutcome.AlreadyEnlisted"/>, and a faction
    /// that does not occupy is <see cref="EnlistOutcome.NotAnOccupier"/>.
    /// </summary>
    public async Task<EnlistOutcome> GmEnlistAsync(int ownerKind, long ownerId, long factionId, long nowMs, CancellationToken cancellationToken = default)
    {
        if (!FwFactions.IsOccupier(factionId))
            return EnlistOutcome.NotAnOccupier;
        await using var connection = await _store.Source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var current = await ResolveAsync(connection, transaction, ownerKind, ownerId, nowMs, cancellationToken);
        if (current.FactionId != 0 && current.FactionId != factionId)
            return EnlistOutcome.AlreadyEnlisted;
        await _store.SaveEnlistmentAsync(connection, transaction,
            current with { FactionId = factionId, NextFactionId = 0, EffectiveMs = 0, ChangedMs = nowMs }, cancellationToken);
        await SetFactionMemberAsync(connection, transaction, ownerId, factionId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return EnlistOutcome.Accepted;
    }

    /// <summary>
    /// A game master's leave (<c>/fw leave</c>): the corporation or alliance is out of its faction now, with any pending join dropped. Refused with
    /// <see cref="EnlistOutcome.NothingToWithdraw"/> when it is in no faction.
    /// </summary>
    public async Task<EnlistOutcome> GmLeaveAsync(int ownerKind, long ownerId, long nowMs, CancellationToken cancellationToken = default)
    {
        await using var connection = await _store.Source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var current = await ResolveAsync(connection, transaction, ownerKind, ownerId, nowMs, cancellationToken);
        if (current.FactionId == 0)
            return EnlistOutcome.NothingToWithdraw;
        await _store.SaveEnlistmentAsync(connection, transaction,
            current with { FactionId = 0, NextFactionId = 0, EffectiveMs = 0, ChangedMs = nowMs }, cancellationToken);
        await SetFactionMemberAsync(connection, transaction, ownerId, 0, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return EnlistOutcome.Accepted;
    }

    /// <summary>Withdraws a pending join (the enlistment keeps its faction). Refused when no join is pending.</summary>
    public Task<EnlistOutcome> WithdrawJoinAsync(int ownerKind, long ownerId, long nowMs, CancellationToken cancellationToken = default) =>
        WithdrawAsync(ownerKind, ownerId, nowMs, pendingJoin: true, cancellationToken);

    /// <summary>Withdraws a pending leave (the enlistment keeps its faction). Refused when no leave is pending.</summary>
    public Task<EnlistOutcome> WithdrawLeaveAsync(int ownerKind, long ownerId, long nowMs, CancellationToken cancellationToken = default) =>
        WithdrawAsync(ownerKind, ownerId, nowMs, pendingJoin: false, cancellationToken);

    private async Task<EnlistOutcome> WithdrawAsync(int ownerKind, long ownerId, long nowMs, bool pendingJoin, CancellationToken cancellationToken)
    {
        await using var connection = await _store.Source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var current = await ResolveAsync(connection, transaction, ownerKind, ownerId, nowMs, cancellationToken);
        var pending = current.EffectiveMs > 0;
        var isJoin = current.NextFactionId != 0;
        if (!pending || isJoin != pendingJoin)
            return EnlistOutcome.NothingToWithdraw;
        await _store.SaveEnlistmentAsync(connection, transaction, current with { NextFactionId = 0, EffectiveMs = 0, ChangedMs = nowMs }, cancellationToken);
        await PublishCorporationEnlistmentAsync(connection, transaction, current,
            isJoin ? current.NextFactionId : current.FactionId, isJoin ? 83 : 84, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return EnlistOutcome.Accepted;
    }

    /// <summary>Reads the enlistment and applies a pending change that is due at <paramref name="nowMs"/> (written back in the same transaction).</summary>
    private async Task<FwEnlistment> ResolveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int ownerKind, long ownerId, long nowMs,
        CancellationToken cancellationToken)
    {
        var row = await _store.EnlistmentAsync(connection, transaction, ownerKind, ownerId, true, cancellationToken)
            ?? new FwEnlistment(ownerKind, ownerId, 0, 0, 0, 0);
        if (row.EffectiveMs <= 0 || row.EffectiveMs > nowMs)
        {
            await SetFactionMemberAsync(connection, transaction, ownerId, row.FactionId, cancellationToken);
            return row;
        }
        var applied = row with { FactionId = row.NextFactionId, NextFactionId = 0, EffectiveMs = 0, ChangedMs = row.EffectiveMs };
        await _store.SaveEnlistmentAsync(connection, transaction, applied, cancellationToken);
        await SetFactionMemberAsync(connection, transaction, ownerId, applied.FactionId, cancellationToken);
        var joined = applied.FactionId > 0;
        await PublishCorporationEnlistmentAsync(connection, transaction, row,
            joined ? applied.FactionId : row.FactionId, joined ? 58 : 59, cancellationToken);
        return applied;
    }

    private Task PublishCorporationEnlistmentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        FwEnlistment row, long factionId, int type, CancellationToken cancellationToken) =>
        row.OwnerKind == FwStore.CorporationKind && CorporationEnlistmentChangedAsync is { } publish
            ? publish(connection, transaction, row.OwnerId, factionId, type, cancellationToken)
            : Task.CompletedTask;

    private async Task SetFactionMemberAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long ownerId,
        long factionId,
        CancellationToken cancellationToken)
    {
        var current = await _relations.FromAsync(RelationKinds.FactionMember.Name, ownerId, connection, transaction, cancellationToken);
        if (factionId > 0)
        {
            if (current.Count == 1 && current[0].Object == factionId)
                return;
            await _relations.SetAsync(connection, transaction, RelationKinds.FactionMember.Name,
                ownerId, factionId, 1, "faction warfare enlistment", cancellationToken: cancellationToken);
            return;
        }

        foreach (var relation in current)
            await _relations.EndAsync(connection, transaction, RelationKinds.FactionMember.Name, ownerId, relation.Object,
                "faction warfare enlistment removed", cancellationToken);
    }
}
