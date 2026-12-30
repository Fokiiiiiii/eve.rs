using Eve.Services.Ships;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space;

public sealed partial class SpaceContainers
{

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, CleanupTarget> _cleanupPending = new();

    private async Task<bool> SynchronizeCleanupAsync(CleanupTarget target, int system, bool retry)
    {
        try
        {
            var synchronized = target.PlacementKind == SpaceItemKind.EjectedShip
                ? retry ? await _space.RetryRemoveCleanupHullAsync(target.ItemId, system)
                    : await _space.RemoveCleanupHullAsync(target.ItemId, system)
                : await RemoveCleanupWreckAsync(target.ItemId, system);
            if (synchronized) _cleanupPending.TryRemove(target.ItemId, out _);
            return synchronized;
        }
        catch (Exception error)
        {
            _log?.Invoke($"cleanup committed but runtime removal of {target.ItemId} needs reconciliation: {error.Message}");
            return false;
        }
    }

    private async Task<bool> RemoveCleanupWreckAsync(long itemId, int system)
    {
        if (!await _sim.QueueOneWayAsync(new SimRemoveWreck(itemId, 0), CancellationToken.None))
            return false;
        var request = new SimQueryTournamentWreck(SimClient.NextRequestId(), SimSceneKey.SolarSystem(system), itemId);
        var reply = await _sim.QueryTournamentWreckAsync(request, CancellationToken.None);
        return reply.RequestId == request.RequestId && reply.Scene == request.Scene && reply.ItemId == request.ItemId &&
            (reply.Error == "SCENE_NOT_LOADED" || reply.Error is null && !reply.Present);
    }

    private async Task RetryCleanupRuntimeAsync(CancellationToken token)
    {
        if (!_sim.IsConnected) return;
        foreach (var target in _cleanupPending.Values.OrderBy(target => target.ItemId))
        {
            token.ThrowIfCancellationRequested();
            using var gate = await _restoreGates.EnterAsync(target.LocationId, token);
            if (!_cleanupPending.ContainsKey(target.ItemId)) continue;
            if (await _items.GetAsync(target.ItemId, token) is not null ||
                await _spaceItems.GetAsync(target.ItemId, token) is not null)
            {
                _cleanupPending.TryRemove(target.ItemId, out _);
                continue;
            }
            await SynchronizeCleanupAsync(target, checked((int)target.LocationId), retry: true);
        }
    }

    private (long Owner, long Ship, long? Dock, int System)? CleanupContext(ClientSession session)
    {
        GameMasterRoles.Require(session, GameMasterRoles.Gmh | GameMasterRoles.Admin | GameMasterRoles.Qa);
        var dock = session.DockedLocationId;
        var system = session.GetInt(dock is null ? "solarsystemid" : "solarsystemid2");
        if (session.CharacterId is not > 0 || session.GetInt("shipid") is not > 0 ||
            system is not (> 0 and <= int.MaxValue) ||
            dock is null && !_space.IsInPublicSystem(session, system.Value))
            return null;
        return (session.CharacterId.Value, session.GetInt("shipid")!.Value, dock, (int)system.Value);
    }

    public async Task<IReadOnlyList<CleanupTarget>?> PreviewCleanupAsync(ClientSession session, CancellationToken token)
    {
        if (CleanupContext(session) is not { } context)
            return null;
        var targets = await _ships.PreviewCleanupAsync(context.Owner, context.Ship, context.Dock, context.System, _spaceItems, token);
        return targets?.Where(target => target.PlacementKind != SpaceItemKind.EjectedShip ||
            _space.IsCleanupHullUnpiloted(target.ItemId)).ToArray();
    }

    public async Task<CleanupOutcome?> ConfirmCleanupAsync(ClientSession session, IReadOnlyList<CleanupTarget> approved, CancellationToken token)
    {
        if (CleanupContext(session) is not { } context || approved.Count == 0 ||
            approved.Any(target => target.PlacementKind is not null) && !_sim.IsConnected)
            return null;
        using var restore = await _restoreGates.EnterAsync(context.System, token);
        var hullIds = approved.Where(target => target.PlacementKind == SpaceItemKind.EjectedShip)
            .Select(target => target.ItemId).Order().ToArray();
        return await _space.WithCleanupHullGatesAsync(hullIds, async () =>
        {
            if (CleanupContext(session) != context ||
                await PreviewCleanupAsync(session, token) is not { } preview || !preview.SequenceEqual(approved))
                return null;
            var removed = await _ships.ConfirmCleanupAsync(context.Owner, context.Ship, context.Dock,
                context.System, _spaceItems, approved, token);
            if (removed is null)
                return null;

            var pending = new List<long>();
            foreach (var removal in removed)
            {
                var target = removal.Target;
                if (target.PlacementKind is null) continue;
                _placed.TryRemove(target.ItemId, out _);
                _abandonedLoot.TryRemove(target.ItemId, out _);
                _cleanupPending[target.ItemId] = target;
                if (!await SynchronizeCleanupAsync(target, context.System, retry: false))
                    pending.Add(target.ItemId);
            }
            return new CleanupOutcome(removed, pending);
        }, token);
    }
}

public sealed partial class SpaceSessions
{
    internal bool IsCleanupHullUnpiloted(long itemId) =>
        !_pilots.Values.Any(pilot => pilot.ShipId == itemId) && !_dying.ContainsKey(itemId) && !_deaths.ContainsKey(itemId);

    internal async Task<CleanupOutcome?> WithCleanupHullGatesAsync(long[] ids,
        Func<Task<CleanupOutcome?>> action, CancellationToken token)
    {
        var leases = new List<CombatLogoffLocks.Lease>();
        try
        {
            foreach (var id in ids)
                leases.Add(await _combatLogoffGates.AcquireAsync(id, token));
            if (ids.Any(id => !IsCleanupHullUnpiloted(id))) return null;
            return await action();
        }
        finally
        {
            for (var i = leases.Count - 1; i >= 0; i--) leases[i].Dispose();
        }
    }

    internal async Task<bool> RetryRemoveCleanupHullAsync(long itemId, int system)
    {
        using var gate = await _combatLogoffGates.AcquireAsync(itemId, CancellationToken.None);
        return IsCleanupHullUnpiloted(itemId) && await RemoveCleanupHullAsync(itemId, system);
    }

    internal async Task<bool> RemoveCleanupHullAsync(long itemId, int system)
    {
        _ejectedShips.TryRemove(itemId, out _);
        var request = new SimRemoveUnpilotedShip(NextSpawnRequest(), SimSceneKey.SolarSystem(system), itemId);
        var reply = await _sim.RemoveUnpilotedShipAsync(request, CancellationToken.None);
        if (reply.RequestId != request.RequestId || reply.Scene != request.Scene || reply.ShipId != itemId)
            return false;
        if (reply.Error == "SCENE_NOT_LOADED" || reply.Removed && reply.Error is null)
            return true;
        if (reply.Error is not null || itemId > 9_007_199_254_740_992L ||
            !IsCleanupHullUnpiloted(itemId))
            return false;
        var observer = _pilots.Values.FirstOrDefault(pilot => IsInPublicSystem(pilot.Session, system));
        if (observer is null) return false;
        var position = await _sim.CommandAsync((ulong)observer.Session.SessionId, SimCommands.PositionOf,
            [itemId], CancellationToken.None);
        return IsInPublicSystem(observer.Session, system) && IsCleanupHullUnpiloted(itemId) &&
            !position.Accepted && position.Reason == "TARGET_NOT_FOUND";
    }
}
